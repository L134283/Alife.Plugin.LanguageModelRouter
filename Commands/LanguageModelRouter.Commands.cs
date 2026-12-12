using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using ChatMessageContent = Microsoft.SemanticKernel.ChatMessageContent;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 自定义斜杠命令：/重新生成、/删除最新一轮对话。
/// 实现要点：
/// ① 拦截点是 ChatBot.ChatSend（消息进历史之前、且在历史锁之外），因此在里面同步改历史不会打乱框架的索引；
/// ② 命令轮不经过模型、不消耗 token，命令文本也不会留在上下文里；
/// ③ 长期记忆保护：只删普通对话消息，遇到 [记忆存档(...)] / System / Tool 一律整体放弃，宁可漏删不可误删。
/// </summary>
public partial class LanguageModelRouter
{
    /// <summary>单条命令最多允许删除的消息条数（硬上限，防止误删大段上下文）。</summary>
    const int MaxCommandDeleteMessages = 8;

    /// <summary>框架的「系统推送消息」标记：运行时取框架常量，框架哪天改了名字也不用改插件。</summary>
    static string PokeTag => Alife.Framework.ChatBot.PokeMessageTag;

    /// <summary>
    /// 命令轮的"占位输出"：只在 ChatResult 里返回，不写历史、不发给上游。
    /// 官方「消息过滤」插件的「调用丢失验证」规则要求输出里含 &lt;...&gt;，
    /// 用空的 &lt;!----&gt; 表示"本次不调用任何函数"，避免被判定格式错误后 Poke 触发多余的一轮对话。
    /// </summary>
    const string NoOpAIMessage = "<!---->";

    bool commandInterceptorSubscribed;

    /// <summary>待处理命令（0=无；CommandAction+1），由 ChatSend 设置、ChatStreamingAsync 取走。</summary>
    int pendingCommandRaw;

    // ──── 订阅 ────

    void SubscribeCommandInterceptor()
    {
        if (commandInterceptorSubscribed)
            return;

        ChatBot.ChatSend += OnChatSendCommandFilter;
        commandInterceptorSubscribed = true;
    }

    void UnsubscribeCommandInterceptor()
    {
        if (commandInterceptorSubscribed == false)
            return;

        try { ChatBot.ChatSend -= OnChatSendCommandFilter; } catch { }
        commandInterceptorSubscribed = false;
    }

    void SetPendingCommand(CommandAction action) => Interlocked.Exchange(ref pendingCommandRaw, (int)action + 1);

    CommandAction? TakePendingCommand()
    {
        int value = Interlocked.Exchange(ref pendingCommandRaw, 0);
        return value == 0 ? null : (CommandAction)(value - 1);
    }

    void ClearPendingCommand() => Interlocked.Exchange(ref pendingCommandRaw, 0);

    /// <summary>待静默标记：本轮消息来自"已关闭接收"的群，由 ChatSend 设置、ChatStreamingAsync 取走。</summary>
    int pendingSilentGroupRound;

    void SetPendingSilentGroupRound() => Interlocked.Exchange(ref pendingSilentGroupRound, 1);

    bool TakePendingSilentGroupRound() => Interlocked.Exchange(ref pendingSilentGroupRound, 0) == 1;

    void ClearPendingSilentGroupRound() => Interlocked.Exchange(ref pendingSilentGroupRound, 0);

    // ──── 拦截 ────

    /// <summary>
    /// ChatSend 过滤器：命中命令就改写这条消息的内容（或返回原命令文本），从来不让命令文本进入模型上下文。
    /// 消息来自"已关闭接收"的群时，除命令（用于恢复）外一律静默：本轮不请求模型、不进上下文。
    /// 任何异常都退化为"当普通文本处理"，绝不因为命令功能影响正常对话。
    /// </summary>
    string OnChatSendCommandFilter(string message)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(message))
                return message;

            LanguageModelRouterConfig cfg = Configuration;
            if (cfg == null)
                return message;

            cfg.EnsureCommandRules();

            // 被关闭接收的群：先照常走命令识别（这样在群里发 /开启群聊信息接收 仍能恢复），其余消息静默
            bool mutedGroup = cfg.EnableGroupMute
                && CommandParser.ParseGroupId(message) is { } mutedId
                && cfg.IsGroupMuted(mutedId);

            if (cfg.EnableCustomCommands == false)
                return PassThrough(mutedGroup, message);

            List<string> triggers = CollectTriggers(cfg);

            // 只有消息里出现斜杠才值得去读"已知追加文案"（反射有开销，普通聊天不走这条路）
            IReadOnlyList<string>? wrapperTexts =
                message.Contains('/') || message.Contains('／') ? GetKnownWrapperTexts() : null;

            CommandParser.Result match = CommandParser.Find(
                message, triggers, wrapperTexts, PokeTag, GetExtraWrapperRules());
            if (match.Success == false || match.Trigger == null)
            {
                LogCommandMiss(message, triggers);
                return PassThrough(mutedGroup, message);
            }

            CommandRule? rule = FindRule(cfg, match.Trigger);
            if (rule == null)
                return PassThrough(mutedGroup, message);

            // 带了数字后缀、但这个动作不接参数（如 /重新生成123）：不是命令，当普通文本
            if (match.Argument != null && CommandParser.AcceptsNumericArgument(rule.Action) == false)
                return PassThrough(mutedGroup, message);

            if (IsCommandSenderAllowed(cfg, match.IsQqContext, match.SenderQq) == false)
                return PassThrough(mutedGroup, message); // 非主人 / 未配置主人 QQ：当普通文本交给 AI，不执行

            if (ChatBot.IsChatHistoryOccupied)
            {
                Console.WriteLine("[灵枢] 命令已跳过：对话历史正被其它环节占用，请稍后再试");
                return PassThrough(mutedGroup, message);
            }

            if (IsGroupMuteAction(rule.Action))
                return ApplyGroupMuteCommand(cfg, rule, match, message);

            if (rule.Action == CommandAction.DeleteLastRound)
            {
                int removed = DeleteLastRound(out string? reason);
                if (removed <= 0)
                {
                    Console.WriteLine($"[灵枢] {rule.Trigger} 未执行：{reason}");
                    return PassThrough(mutedGroup, message);
                }

                SetPendingCommand(CommandAction.DeleteLastRound);
                SetCommandNotice(ParseCommandNotice(message), CommandAction.DeleteLastRound);
                Console.WriteLine($"[灵枢] {rule.Trigger} 已从上下文删除最新一轮（{removed} 条消息；记忆存档未受影响）");
                return rule.Trigger; // 仅用于对话看板显示，随后在 ChatStreamingAsync 移除
            }

            string? resend = PrepareRegenerate(wrapperTexts, out string? why);
            if (resend == null)
            {
                Console.WriteLine($"[灵枢] {rule.Trigger} 未执行：{why}");
                return PassThrough(mutedGroup, message);
            }

            SetCommandNotice(ParseCommandNotice(message), CommandAction.Regenerate);
            Console.WriteLine($"[灵枢] {rule.Trigger} 已删除上一轮回复，重新发送上一次的用户消息");
            return resend;
        }
        catch (Exception e)
        {
            Console.WriteLine($"[灵枢] 命令处理失败，已按普通消息处理：{e.Message}");
            return message;
        }
    }

    /// <summary>命令未命中/未执行时的出口：来自已关闭接收的群就静默，否则原样放行。</summary>
    string PassThrough(bool mutedGroup, string message)
    {
        if (mutedGroup == false)
            return message;

        SetPendingSilentGroupRound();
        return message;
    }

    /// <summary>
    /// 移除"已关闭接收的群"这一轮的消息，保证它不进入上下文。
    /// 只在 pendingSilentGroupRound 已设置时调用；末尾不是群聊用户消息（或属于受保护内容）时为避免误删一律保留。
    /// </summary>
    void RemoveTrailingMutedGroupMessage(ChatHistory history)
    {
        if (history.Count == 0)
            return;

        ChatMessageContent last = history[^1];
        if (last.Role != AuthorRole.User || IsProtectedMessage(last))
        {
            Console.WriteLine("[灵枢][群聊免打扰] 本轮消息未能确认是可移除的群聊消息，为避免误删已保留");
            return;
        }

        if (CommandParser.ParseGroupId(last.Content) == null)
        {
            Console.WriteLine("[灵枢][群聊免打扰] 本轮消息不是群聊消息，未移除");
            return;
        }

        history.RemoveAt(history.Count - 1);
        Console.WriteLine($"[灵枢] 已忽略被关闭接收的群的消息（本轮不请求模型）：{CommandParser.ParseGroupId(last.Content)}");
    }

    // ──── 群聊消息免打扰 ────

    static bool IsGroupMuteAction(CommandAction action)
        => action is CommandAction.MuteAllGroups or CommandAction.MuteGroup or CommandAction.UnmuteAllGroups or CommandAction.UnmuteGroup;

    /// <summary>
    /// /关闭群聊信息接收[群号]、/开启群聊信息接收[群号]：改状态、落盘，并把本轮标记为纯命令轮（不请求模型）。
    /// 带群号 → 只作用于该群；不带群号时，在群里发出的命令作用于当前群，私聊/桌面则作用于所有群。
    /// </summary>
    string ApplyGroupMuteCommand(LanguageModelRouterConfig cfg, CommandRule rule, CommandParser.Result match, string rawMessage)
    {
        if (cfg.EnableGroupMute == false)
        {
            Console.WriteLine("[灵枢] 群聊消息免打扰未开启，命令未执行（可在面板「群聊消息免打扰」里开启）");
            return rawMessage;
        }

        bool mute = rule.Action is CommandAction.MuteAllGroups or CommandAction.MuteGroup;

        string? groupId = match.Argument;
        if (string.IsNullOrEmpty(groupId) && rule.Action is CommandAction.MuteGroup or CommandAction.UnmuteGroup)
            groupId = CommandParser.ParseGroupId(rawMessage);

        string result = ApplyGroupMute(cfg, mute, groupId);
        Console.WriteLine($"[灵枢] {rule.Trigger}{match.Argument} → {result}");

        SetPendingCommand(rule.Action);
        SetCommandNotice(ParseCommandNotice(rawMessage), rule.Action, result);
        return rule.Trigger + (match.Argument ?? ""); // 仅用于对话看板显示，随后在 ChatStreamingAsync 移除
    }

    /// <summary>
    /// 修改群聊接收状态并落盘，返回给用户看的结果文案。groupId 为空 = 所有群。
    /// 关闭"所有群"后想单独恢复某个群是不可能的（整体处于关闭），此时提示先整体恢复。
    /// </summary>
    string ApplyGroupMute(LanguageModelRouterConfig cfg, bool mute, string? groupId)
    {
        string id = CommandParser.NormalizeQq(groupId);
        cfg.MutedGroupIds ??= new List<string>();

        if (id.Length == 0)
        {
            cfg.MuteAllGroups = mute;
            if (mute == false)
                cfg.MutedGroupIds.Clear(); // 恢复所有群 = 连同单独关闭的一起恢复

            SaveConfig();
            OnGroupMuteChanged?.Invoke();
            return mute ? "✅已关闭所有群聊的消息接收（私聊不受影响）" : "✅已恢复所有群聊的消息接收";
        }

        if (mute)
        {
            if (cfg.MutedGroupIds.Contains(id) == false)
                cfg.MutedGroupIds.Add(id);
        }
        else
        {
            cfg.MutedGroupIds.Remove(id);
            if (cfg.MuteAllGroups)
            {
                SaveConfig();
                OnGroupMuteChanged?.Invoke();
                return $"⚠️当前处于「关闭所有群聊」状态，单独恢复群 {id} 不会生效，请先发送 /开启群聊信息接收";
            }
        }

        SaveConfig();
        OnGroupMuteChanged?.Invoke();
        return mute ? $"✅已关闭群 {id} 的消息接收" : $"✅已恢复群 {id} 的消息接收";
    }

    static List<string> CollectTriggers(LanguageModelRouterConfig cfg)
    {
        List<string> triggers = new();
        foreach (CommandRule rule in cfg.CommandRules)
        {
            if (rule == null || rule.Enabled == false || string.IsNullOrWhiteSpace(rule.Trigger))
                continue;
            triggers.Add(rule.Trigger);
        }
        return triggers;
    }

    static CommandRule? FindRule(LanguageModelRouterConfig cfg, string trigger)
    {
        foreach (CommandRule rule in cfg.CommandRules)
        {
            if (rule == null || rule.Enabled == false)
                continue;
            if (string.Equals(rule.Trigger, trigger, StringComparison.OrdinalIgnoreCase))
                return rule;
        }
        return null;
    }

    // ──── 历史操作 ────

    /// <summary>
    /// /重新生成：删除尾部这一轮的 AI 回复 + 那条用户消息，并把用户消息文本返回给调用方重新发送。
    /// 重发的是"清理过的正文"——历史里那条消息可能带着时间戳、[源(...)]、系统推送块和追加提示词，
    /// 原样重发会让这些外壳层层累积（也让 AI 看到过期时间）。失败返回 null（不修改历史）。
    /// </summary>
    string? PrepareRegenerate(IReadOnlyList<string>? wrapperTexts, out string? reason)
    {
        string? resend = null;
        string? failure = null;

        ChatBot.EditChatHistory(thread =>
        {
            ChatHistory history = thread.ChatHistory;
            if (history.Count < 2)
            {
                failure = "上下文太短，没有可重新生成的内容";
                return;
            }

            int index = history.Count - 1;
            while (index >= 0 && history[index].Role == AuthorRole.Assistant && IsProtectedMessage(history[index]) == false)
                index--;

            if (index < 0)
            {
                failure = "找不到可重发的用户消息";
                return;
            }

            if (history[index].Role != AuthorRole.User)
            {
                failure = "最近一轮不是普通对话（可能是记忆存档或系统消息），已取消以保护长期记忆";
                return;
            }

            if (IsProtectedMessage(history[index]))
            {
                failure = "最近的用户消息属于受保护内容，已取消以保护长期记忆";
                return;
            }

            string? text = history[index].Content;
            if (string.IsNullOrWhiteSpace(text))
            {
                failure = "最近一条用户消息内容为空（可能是媒体占位），无法重发";
                return;
            }

            if (text.Contains("[多模态内容(", StringComparison.Ordinal))
            {
                failure = "最近一轮只是媒体占位消息，没有可重发的文字";
                return;
            }

            if (history.Count - index > MaxCommandDeleteMessages)
            {
                failure = $"最近一轮包含 {history.Count - index} 条消息，超出安全上限，已取消";
                return;
            }

            // 重发正文：剔除时间戳、[源(...)]、系统推送块与已知追加提示词；清理后若为空则退回原文
            resend = CommandParser.ExtractUserText(text, wrapperTexts, PokeTag, GetExtraWrapperRules()) ?? text.Trim();
            history.RemoveRange(index, history.Count - index);
        }, "灵枢：重新生成");

        reason = failure;
        return resend;
    }

    /// <summary>
    /// /删除最新一轮对话：删除尾部这一轮的 AI 回复 + 那条用户消息。返回删除条数（0=未执行）。
    /// </summary>
    int DeleteLastRound(out string? reason)
    {
        int removed = 0;
        string? failure = null;

        ChatBot.EditChatHistory(thread =>
        {
            ChatHistory history = thread.ChatHistory;
            if (history.Count < 2)
            {
                failure = "上下文太短，没有可删除的对话";
                return;
            }

            int index = history.Count - 1;
            while (index >= 0 && history[index].Role == AuthorRole.Assistant && IsProtectedMessage(history[index]) == false)
                index--;

            if (index < 0)
            {
                failure = "找不到可删除的对话";
                return;
            }

            if (history[index].Role != AuthorRole.User)
            {
                failure = "最近一轮不是普通对话（可能是记忆存档或系统消息），已取消以保护长期记忆";
                return;
            }

            if (IsProtectedMessage(history[index]))
            {
                failure = "最近一轮属于受保护内容，已取消以保护长期记忆";
                return;
            }

            int count = history.Count - index;
            if (count > MaxCommandDeleteMessages)
            {
                failure = $"最近一轮包含 {count} 条消息，超出安全上限，已取消";
                return;
            }

            history.RemoveRange(index, count);
            removed = count;
        }, "灵枢：删除最新一轮对话");

        reason = failure;
        return removed;
    }

    /// <summary>
    /// 受保护消息：系统提示、工具消息、以及持久记忆写入上下文的 [记忆存档(等级-名称)] 存档消息。
    /// 这类内容一律不参与命令删除（宁可漏删，不可误删）。
    /// </summary>
    static bool IsProtectedMessage(ChatMessageContent message)
    {
        if (message == null)
            return true;

        if (message.Role == AuthorRole.System || message.Role == AuthorRole.Tool)
            return true;

        string? text = message.Content;
        if (string.IsNullOrEmpty(text))
            return false;

        // 持久记忆（Alife.Function.Memory）的存档消息格式：[记忆存档(等级-名称)] + 摘要
        return text.StartsWith("[记忆存档(", StringComparison.Ordinal);
    }

    /// <summary>
    /// 移除命令轮留下的那条消息（内容为命令触发词），确保命令文本不进入上下文。
    /// 只在 pendingCommand 已设置时调用，因此不会误删用户真正的同名消息。
    /// </summary>
    void RemoveTrailingCommandMessage(ChatHistory history)
    {
        if (history.Count == 0)
            return;

        ChatMessageContent last = history[^1];
        if (last.Role != AuthorRole.User)
            return;

        LanguageModelRouterConfig? cfg = Configuration;
        if (cfg == null)
            return;

        // 消息进历史前可能已被其它过滤器追加时间戳/提示词，判定时要把这些已知文案一并剔除，
        // 否则命令轮会把自己的命令文本留在上下文里。
        IReadOnlyList<string>? wrapperTexts =
            last.Content?.Contains('/') == true ? GetKnownWrapperTexts() : null;

        if (CommandParser.Find(
            last.Content, CollectTriggers(cfg), wrapperTexts, PokeTag, GetExtraWrapperRules()).Success == false)
        {
            string environment = CommandParser.IsQqContext(last.Content ?? "") ? "QQ" : "桌面";
            Console.WriteLine($"[灵枢][命令诊断] 命令轮的消息未能确认是命令，为避免误删已保留（{environment}）");
            return;
        }

        history.RemoveAt(history.Count - 1);
        Console.WriteLine("[灵枢] 已移除命令轮的消息，命令不会进入上下文");
    }

    // ──── 附加外壳规则（面板可配） ────

    /// <summary>
    /// 面板「附加外壳规则」拆成行。框架/插件又给用户消息加新壳时，用户补一条规则即可，
    /// 不必等插件发版：`re:正则` 走正则，其余按文本原样删除。
    /// </summary>
    List<string>? GetExtraWrapperRules()
    {
        string raw = Configuration?.ExtraWrapperRules ?? "";
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        List<string> rules = new();
        foreach (string line in raw.Split('\n'))
        {
            string rule = line.Trim().TrimEnd('\r');
            if (rule.Length > 0 && rule.StartsWith("//", StringComparison.Ordinal) == false)
                rules.Add(rule);
        }

        return rules.Count > 0 ? rules : null;
    }

    /// <summary>
    /// 命令识别失败的诊断日志：只在"消息里明明出现了命令字样"时打印一行，
    /// 用来看清框架/插件到底往消息里加了什么外壳（命令行本身必须单独成行）。
    /// 同时把原文留存到 Temp 下的 lmr-command-miss.log，面板可查看，方便框架换壳后按数据修。
    /// </summary>
    static void LogCommandMiss(string message, List<string> triggers)
    {
        if (CommandParser.ContainsTriggerText(message, triggers) == false)
            return;

        string preview = message.Length <= 400 ? message : message[..400] + "…";
        preview = preview.Replace("\r", "").Replace("\n", "\\n");
        Console.WriteLine($"[灵枢][命令诊断] 消息里出现了命令字样但未被识别（命令必须单独成行）：{preview}");
        CommandMissLog.Append(message);
    }

    // ──── 发起人校验 ────

    /// <summary>
    /// 命令发起人校验：QQ 环境下必须是主人 QQ（群聊里其他人的 /命令 一律忽略），
    /// 未配置主人 QQ 时一律拒绝（安全默认）；桌面等非 QQ 环境直接放行。
    /// </summary>
    bool IsCommandSenderAllowed(LanguageModelRouterConfig cfg, bool isQqContext, string? senderQq)
    {
        if (isQqContext == false)
            return true;

        if (cfg.RequireOwnerQq == false)
            return true;

        string owner = CommandParser.NormalizeQq(cfg.OwnerQq);
        if (owner.Length == 0)
        {
            Console.WriteLine("[灵枢] 命令未执行：消息来自 QQ，但未填写「主人 QQ」，为安全起见已忽略（可在面板「自定义命令」里填写）");
            return false;
        }

        if (string.Equals(CommandParser.NormalizeQq(senderQq), owner, StringComparison.Ordinal) == false)
        {
            Console.WriteLine($"[灵枢] 命令未执行：发起者 QQ={senderQq ?? "未知"} 不是主人 QQ（群聊防误触发）");
            return false;
        }

        return true;
    }
}
