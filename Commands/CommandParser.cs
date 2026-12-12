using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 斜杠命令的纯解析层（不依赖 Alife 框架，便于单测）。
/// 负责：在一整条消息里找出"单独成行的命令"，并带出该行说话人的 QQ 号。
/// </summary>
/// <remarks>
/// 消息形态参考（命令判定必须能容忍下面这些框架/插件追加的外壳）：
/// ① 桌面：[源(ChatWindow)]/重新生成
/// ② 桌面带时间戳：[时间(2026-11-06 08:00:00)]\n[源(ChatWindow)]/重新生成
/// ③ 桌面带通用提示词：[源(ChatWindow)]/重新生成\n(回复时请保持发言简洁…)
/// ④ 桌面带系统推送（Poke）：[源(ChatWindow)]/重新生成\n\n[系统推送消息]\n[源(Xxx)]事件提醒
/// ⑤ 桌宠输入框（InteractiveModule/Interactor 的发言方标记）：消息来源:[DeskPetService]/r
///    也可能是 `消息来源:[DeskPetService]\n/r`，两种都要能认
/// ⑥ QQ 私聊：[私聊消息(123,昵称)]\n[123(昵称)]:/重新生成\n(回复请保持1-20字)
/// ⑦ QQ 群聊（一轮多条）：[群聊消息(456,群名)]\n[111(甲)]:/重新生成\n[222(乙)]:哈哈哈\n(回复保持简短)
/// </remarks>
public static class CommandParser
{
    /// <summary>解析结果。Argument：紧跟在触发词后面的纯数字后缀（如「/关闭群聊信息接收123456」里的 123456），没有则为 null。</summary>
    public readonly record struct Result(bool Success, string? Trigger, string? SenderQq, bool IsQqContext, string? Argument = null);

    /// <summary>桌面端可能带的自定义"说话人标签"前缀，如「主人：/重新生成」「User:/r」。
    /// 聊天窗口的发言方标记可由用户自定义，形状不可穷举，因此只认"不含空格的短标签 + 冒号"这一种。</summary>
    static readonly Regex DesktopLabelPrefixRegex = new(@"^[^\s:：\[\]（）()]{1,24}\s*[:：]\s*", RegexOptions.Compiled);

    /// <summary>该动作是否允许在触发词后带数字参数（群聊免打扰指令用群号后缀指定目标群）。</summary>
    public static bool AcceptsNumericArgument(CommandAction action)
        => action is CommandAction.MuteGroup or CommandAction.UnmuteGroup or CommandAction.MuteAllGroups or CommandAction.UnmuteAllGroups;

    /// <summary>一条解析出来的正文行：Qq=说话人（QQ 环境），Content=去掉外壳后的正文。</summary>
    readonly record struct ContentLine(string? Qq, string Content);

    /// <summary>消息来源（用于把提示发回原处）：非 QQ / 私聊 / 群聊 + 目标号。</summary>
    public readonly record struct SourceTarget(bool IsQq, bool IsGroup, long Id);

    /// <summary>
    /// 框架系统推送块标记的兜底值。运行时优先用调用方传入的 <c>ChatBot.PokeMessageTag</c>
    /// （框架改了这个常量时自动跟随，不再需要改本插件）。
    /// ChatBot 会把积压的 Poke 以 "\n\n[系统推送消息]\n……" 追加到用户消息末尾，
    /// 这些内容不是用户说的话，命令判定必须先把它们整块砍掉。
    /// </summary>
    const string DefaultPokeBlockTag = "[系统推送消息]";

    /// <summary>面板「附加外壳规则」里用这个前缀区分正则（其余按文本处理）。</summary>
    const string RegexRulePrefix = "re:";

    /// <summary>QQ 说话人行：[123456(昵称)]:内容 / [123456]:内容。</summary>
    static readonly Regex SenderLineRegex = new(
        @"^\[(?<qq>\d{5,15})(\((?<name>[^\)]*)\))?\]\s*[:：]\s*(?<content>.*)$",
        RegexOptions.Compiled);

    /// <summary>行首方括号标签，如 [源(ChatWindow)]、[时间(...)]、[系统推送消息]。</summary>
    static readonly Regex LeadingTagRegex = new(@"^\[[^\]]*\]", RegexOptions.Compiled);

    /// <summary>
    /// 行首的「消息来源」前缀：`消息来源:[DeskPetService]内容`、`消息来源:[DeskPetService]\n内容`。
    /// 老版本框架（InteractiveModule）与部分模块用它标记发言方，桌宠输入框走的就是这条路。
    /// 它既不是用户说的话，也会让命令判定失效，必须先剥掉。
    /// </summary>
    static readonly Regex SourcePrefixRegex = new(
        @"^消息来源\s*[:：]\s*(\[[^\]]*\])?", RegexOptions.Compiled);

    /// <summary>时间戳标签行：[时间(2026-11-16 10:00:00)]（重发时要去掉，避免 AI 看到过期时间）。</summary>
    const string TimestampTag = "[时间(";

    /// <summary>QQ 插件附在消息头部的来源标签：[私聊消息(123,昵称)] / [群聊消息(456,群名)]。</summary>
    static readonly Regex SourceTagRegex = new(
        @"\[(?<kind>私聊|群聊)消息\((?<id>\d{1,20})", RegexOptions.Compiled);

    /// <summary>解析消息来源（用于把命令提示发回原处：私聊发私聊、群聊发该群）。</summary>
    public static SourceTarget ParseSourceTarget(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return new SourceTarget(false, false, 0);

        Match match = SourceTagRegex.Match(message);
        if (match.Success && long.TryParse(match.Groups["id"].Value, out long id) && id > 0)
            return new SourceTarget(true, match.Groups["kind"].Value == "群聊", id);

        return new SourceTarget(false, false, 0);
    }

    /// <summary>
    /// 砍掉框架追加在末尾的「系统推送消息」块（Poke）。
    /// 块内是各个模块推给 AI 的通知，既不是用户正文，也不该参与命令的"只能单独成行"判定。
    /// pokeTag 传 <c>ChatBot.PokeMessageTag</c>；不传则用兜底常量。
    /// </summary>
    public static string StripPokeBlock(string? message, string? pokeTag = null)
    {
        if (string.IsNullOrEmpty(message))
            return message ?? "";

        string tag = string.IsNullOrWhiteSpace(pokeTag) ? DefaultPokeBlockTag : pokeTag;
        int index = message.IndexOf(tag, StringComparison.Ordinal);
        return index < 0 ? message : message[..index];
    }

    /// <summary>
    /// 应用面板里的「附加外壳规则」（每行一条）。
    /// `re:正则` 按正则删除；其余按文本原样删除。
    /// 用途：框架/插件又给用户消息加了新外壳时，用户当天补一条规则即可，不必等插件发版。
    /// 规则写错（正则非法）只跳过该条，不影响命令功能。
    /// </summary>
    public static string StripExtraRules(string message, IEnumerable<string>? extraRules)
    {
        if (string.IsNullOrEmpty(message) || extraRules == null)
            return message;

        foreach (string? raw in extraRules)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string rule = raw.Trim();
            try
            {
                if (rule.Length > RegexRulePrefix.Length
                    && rule.StartsWith(RegexRulePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string pattern = rule[RegexRulePrefix.Length..].Trim();
                    if (pattern.Length > 0)
                        message = Regex.Replace(message, pattern, "\n", RegexOptions.None, TimeSpan.FromMilliseconds(200));
                    continue;
                }

                if (rule.Length >= 2 && message.Contains(rule, StringComparison.Ordinal))
                    message = message.Replace(rule, "\n", StringComparison.Ordinal);
            }
            catch
            {
                // 非法正则/超时：跳过这条规则
            }
        }

        return message;
    }

    /// <summary>
    /// 在消息中查找命令。
    /// 命中条件（严格模式，避免误触发）：
    /// ① 某一行的内容**整行等于**触发词（前后可以有空白，不能有任何附加文字，允许全角斜杠）；
    /// ② 该行必须是说话人这一条消息的全部内容 —— 桌面消息里不能同时有别的正文；
    ///    群聊里同一位说话人不能在此轮还发了别的话（其他人的发言不影响，由主人校验负责）。
    /// 系统推送块、发言方标记（消息来源:\[Xxx\]）与已知的追加提示词会先被剔除，不计入正文判定。
    /// </summary>
    public static Result Find(
        string? message,
        IReadOnlyList<string>? triggers,
        IEnumerable<string>? wrapperTexts = null,
        string? pokeTag = null,
        IEnumerable<string>? extraRules = null)
    {
        if (string.IsNullOrWhiteSpace(message) || triggers == null || triggers.Count == 0)
            return new Result(false, null, null, false);

        message = StripPokeBlock(message, pokeTag);
        message = StripKnownWrapperTexts(message, wrapperTexts);
        message = StripExtraRules(message, extraRules);

        bool isQq = IsQqContext(message);

        // 先拆出所有"真正的正文行"（跳过来源标签、时间戳、发言方标记、QQ 附加的括号/方括号说明块等包装）
        List<ContentLine> lines = ExtractContentLines(message);

        for (int index = 0; index < lines.Count; index++)
        {
            ContentLine line = lines[index];

            string normalized = line.Content.Replace('／', '/').Trim();

            // 桌面端：命令前面可能带着用户自定义的说话人标签（如「主人：/r」），先把这种短标签剥掉
            if (line.Qq == null && normalized.Length > 0 && normalized[0] != '/')
            {
                string unlabeled = DesktopLabelPrefixRegex.Replace(normalized, "");
                if (unlabeled != normalized)
                    normalized = unlabeled.Trim();
            }

            if (TryMatchTrigger(normalized, triggers, out string? matched, out string? argument) == false)
                continue;

            // 严格校验：这条消息里不能还有别的内容
            if (line.Qq == null)
            {
                // 桌面/其他来源：命令必须是整条消息的第一行正文。
                // 其后如果还有内容，一律当作框架/插件追加的说明（形状不可穷举），不影响命令识别——
                // 桌面端命令"不被判定为指令"多半就是这些追加文案造成的。QQ 环境仍保持严格。
                if (index != 0 && lines.Count != 1)
                    continue;
            }
            else
            {
                // QQ：同一说话人这一轮只说这一句（其他人的发言不受影响）
                bool sameSenderSpokeMore = false;
                for (int other = 0; other < lines.Count; other++)
                {
                    if (other == index)
                        continue;
                    if (string.Equals(lines[other].Qq, line.Qq, StringComparison.Ordinal))
                    {
                        sameSenderSpokeMore = true;
                        break;
                    }
                }

                if (sameSenderSpokeMore)
                    continue;
            }

            return new Result(true, matched, line.Qq, isQq, argument);
        }

        return new Result(false, null, null, isQq);
    }

    /// <summary>
    /// 在一行正文里定位命令。判定不依赖"外壳叫什么"，只看它的**字符类别**：
    /// ① 命令前面允许残留任何"元数据"——方括号/圆括号块（块内文字随便）、空白、数字、冒号逗号等标点；
    ///    一旦出现真正的用户正文（汉字/字母）就拒绝，避免「我也想 /重新生成 一下」被误判；
    /// ② 命令后面只允许空白或收尾括号（壳剥离不彻底时的残留），别的文字一律不认；
    /// ③ 支持「触发词 + 纯数字」参数写法（如 /关闭群聊信息接收123456）。
    /// 这样框架把 [源(X)] 改名、或再套一层新括号壳，都不用改代码。
    /// </summary>
    static bool TryMatchTrigger(string line, IReadOnlyList<string> triggers, out string? matched, out string? argument)
    {
        matched = null;
        argument = null;

        for (int slash = 0; slash < line.Length; slash++)
        {
            if (line[slash] != '/')
                continue;

            if (IsShellOnly(line[..slash]) == false)
                continue;

            string candidate = line[slash..];
            foreach (string trigger in triggers)
            {
                if (string.IsNullOrWhiteSpace(trigger))
                    continue;

                string trimmedTrigger = trigger.Trim();
                if (candidate.StartsWith(trimmedTrigger, StringComparison.OrdinalIgnoreCase) == false)
                    continue;

                string tail = candidate[trimmedTrigger.Length..].Trim();

                // 「触发词 + 纯数字」：如 /关闭群聊信息接收123456，数字部分作为参数交给动作处理
                if (IsAllDigits(tail))
                {
                    matched = trigger;
                    argument = tail;
                    return true;
                }

                if (IsClosingOnly(tail))
                {
                    matched = trigger;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 这段文字是否只由"壳"构成：先整块删掉方括号/圆括号内容（块内是元数据，随便写），
    /// 剩下的只能是空白、数字与常见标点；出现汉字/字母即视为用户正文。
    /// 括号没闭合时直接判否（宁可漏判，不可误判）。
    /// </summary>
    static bool IsShellOnly(string text)
    {
        if (text.Length == 0)
            return true;

        StringBuilder rest = new(text.Length);
        int index = 0;
        while (index < text.Length)
        {
            char c = text[index];
            if (c is '[' or '【' or '(' or '（')
            {
                char closer = c switch
                {
                    '[' => ']',
                    '【' => '】',
                    '(' => ')',
                    _ => '）'
                };

                int end = text.IndexOf(closer, index + 1);
                if (end < 0)
                    return false;

                index = end + 1;
                continue;
            }

            rest.Append(c);
            index++;
        }

        foreach (char c in rest.ToString())
        {
            if (char.IsWhiteSpace(c) || char.IsDigit(c))
                continue;

            if (c is ':' or '：' or ',' or '，' or '、' or '-' or '_' or '.' or '。' or '|' or '#' or '*' or '·' or '→' or '>' or '、' or ';' or '；')
                continue;

            return false;
        }

        return true;
    }

    /// <summary>只剩收尾括号（壳剥离不彻底时的残留）也放行，例如 `[源(X)]/r]`。</summary>
    static bool IsClosingOnly(string text)
    {
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
                continue;

            if (c is ']' or ')' or '）' or '】' or '>' or '》')
                continue;

            return false;
        }

        return true;
    }

    /// <summary>解析群聊消息头部的群号：[群聊消息(123456,群名)]，不是群聊消息返回 null。</summary>
    public static string? ParseGroupId(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return null;

        Match match = SourceTagRegex.Match(message);
        if (match.Success == false || match.Groups["kind"].Value != "群聊")
            return null;

        string id = match.Groups["id"].Value;
        return id.Length > 0 ? id : null;
    }

    static bool IsAllDigits(string value)
    {
        if (value.Length == 0)
            return false;

        foreach (char c in value)
        {
            if (c < '0' || c > '9')
                return false;
        }
        return true;
    }

    /// <summary>
    /// 提取"要重发的用户正文"（/重新生成 用）：只剔除三样东西——系统推送块（Poke）、已知的追加提示词、
    /// 过期的时间戳标签行；**其余原样保留**（含 `[源(Xxx)]`、`消息来源:[Xxx]`、QQ 说话人标签）。
    /// 保留发言方标记很关键：DeskPet/QChat 的"必须用 Speak/QChat 标签回复"规则是靠匹配用户消息里的标记生效的，
    /// 剥掉标记会让重发那一轮不要求标签，于是桌宠没有气泡、QQ 也不发消息。
    /// 没有正文时返回 null。
    /// </summary>
    public static string? ExtractUserText(
        string? message,
        IEnumerable<string>? wrapperTexts = null,
        string? pokeTag = null,
        IEnumerable<string>? extraRules = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return null;

        string cleaned = StripPokeBlock(message, pokeTag);
        cleaned = StripKnownWrapperTexts(cleaned, wrapperTexts);
        cleaned = StripExtraRules(cleaned, extraRules);

        List<string> kept = new();
        bool hasContent = false;
        foreach (string rawLine in cleaned.Split('\n'))
        {
            string line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0)
                continue;

            // 过期时间戳：重发时框架会加新的，留着只会让 AI 看到旧时间
            if (line.StartsWith(TimestampTag, StringComparison.Ordinal))
                continue;

            // 整行被括号包住的追加提示词（默认 MessageAppend 就是这种形状）：不是用户正文
            if ((line[0] == '(' || line[0] == '（') && (line.EndsWith(")", StringComparison.Ordinal) || line.EndsWith("）", StringComparison.Ordinal)))
                continue;

            kept.Add(line);

            if (hasContent == false && HasContent(line))
                hasContent = true;
        }

        if (kept.Count == 0 || hasContent == false)
            return null;

        return string.Join("\n", kept);
    }

    /// <summary>这一行去掉各种外壳后是否还有正文（纯标签行、纯发言方标记行不算）。</summary>
    static bool HasContent(string line)
    {
        string value = StripSourcePrefix(line);
        value = StripLeadingTags(value);
        return value.Length > 0;
    }

    /// <summary>消息里是否出现了某个命令触发词（仅用于诊断日志：出现了却没被识别，值得记一笔）。</summary>
    public static bool ContainsTriggerText(string? message, IReadOnlyList<string>? triggers)
    {
        if (string.IsNullOrEmpty(message) || triggers == null)
            return false;

        foreach (string trigger in triggers)
        {
            if (string.IsNullOrWhiteSpace(trigger) || trigger.Length < 2)
                continue;
            if (message.Contains(trigger, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 剔除"已知的追加文案"（QQ 插件配置里的私聊/群聊提示词原文、框架「消息过滤」的通用提示词等）。
    /// 这是最可靠的一层：不依赖用户把提示词写成括号/引号/【】等任何形状，只要是我们拿到原文就整段删掉。
    /// </summary>
    public static string StripKnownWrapperTexts(string message, IEnumerable<string>? wrapperTexts)
    {
        if (string.IsNullOrEmpty(message) || wrapperTexts == null)
            return message;

        foreach (string? text in wrapperTexts)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length < 2)
                continue;

            if (message.Contains(text, StringComparison.Ordinal) == false)
                continue;

            message = message.Replace(text, "\n", StringComparison.Ordinal);
        }

        return message;
    }

    /// <summary>
    /// 拆出"真正的正文行"，把框架/QQ 插件加的外壳全部剔除：
    /// ① 行首的 [源(...)]、[时间(...)]、[系统推送消息]、[群聊消息(...)] 等方括号标签；
    /// ② 行首的「消息来源:[Xxx]」发言方标记（桌宠输入框）；
    /// ③ 以 ( 或 （ 开头的说明块（可能跨多行，直到出现 ) / ） 结尾，例如
    ///    QQ 的 "(此消息来自QQ私聊，回复需要使用消息格式，示例:&lt;QChat ...&gt; ...)"；
    /// ④ 跨行的方括号说明块。
    /// 剩下的才是"用户/说话人真正说的话"。
    /// </summary>
    static List<ContentLine> ExtractContentLines(string message)
    {
        List<ContentLine> lines = new();
        string[] rawLines = message.Split('\n');

        // QQ 私聊的消息本身不带说话人标签（说话人只在头部 [私聊消息(id,昵称)] 里），
        // 因此私聊里的无标签正文统一归属该 id；群聊每行自带 [qq(昵称)]: 标签，不做归属推断。
        SourceTarget source = ParseSourceTarget(message);
        string? privateChatSender = source is { IsQq: true, IsGroup: false, Id: > 0 }
            ? source.Id.ToString()
            : null;

        for (int i = 0; i < rawLines.Length; i++)
        {
            string line = rawLines[i].Trim().TrimEnd('\r');
            if (line.Length == 0)
                continue;

            // 「消息来源:[Xxx]」发言方标记先剥掉（桌宠输入框、交互事件走这条路）
            line = StripSourcePrefix(line);
            if (line.Length == 0)
                continue;

            // 括号说明块（QQ 插件的"私聊/群聊提示词"，用户可自定义，可能跨行）：
            // 一直吞到以 ) / ） 结尾的那一行；但遇到下一个块开始（[ 标签行 / 说话人行）就停，
            // 避免把真正的群聊消息也吞掉。
            if (line[0] == '(' || line[0] == '（')
            {
                int guard = 0;
                while (ClosesParenthesis(line) == false && guard++ < 12 && i + 1 < rawLines.Length)
                {
                    string next = rawLines[i + 1].Trim();
                    if (next.Length > 0 && (next[0] == '[' || SenderLineRegex.IsMatch(next)))
                        break;

                    i++;
                    line = next;
                }

                // 括号块后面可能还跟着正文（提示词和命令粘在同一行）：保留「最后一个右括号」之后的部分继续判定
                int close = line.LastIndexOfAny([')', '）']);
                line = close < 0 ? "" : line[(close + 1)..].Trim();
                if (line.Length == 0)
                    continue;
            }

            // 方括号说明块：单行 [..] 由后面的 StripLeadingTags 处理；跨行的先吞掉
            if (line[0] == '[' && line.Contains(']') == false)
            {
                while (line.Contains(']') == false && i + 1 < rawLines.Length)
                {
                    i++;
                    line = rawLines[i].Trim();
                }
                continue;
            }

            string? qq = null;
            string content;

            Match sender = SenderLineRegex.Match(line);
            if (sender.Success)
            {
                qq = sender.Groups["qq"].Value;
                content = sender.Groups["content"].Value.Trim();
            }
            else
            {
                content = StripLeadingTags(line);
            }

            if (content.Length == 0)
                continue;

            lines.Add(new ContentLine(qq ?? privateChatSender, content));
        }

        return lines;

        static bool ClosesParenthesis(string text)
            => text.EndsWith(")", StringComparison.Ordinal) || text.EndsWith("）", StringComparison.Ordinal);
    }

    /// <summary>消息是否来自 QQ（私聊/群聊标签，或含 [QQ号(昵称)]: 说话人行）。</summary>
    public static bool IsQqContext(string message)
    {
        if (string.IsNullOrEmpty(message))
            return false;

        if (message.Contains("[群聊消息(", StringComparison.Ordinal)
            || message.Contains("[私聊消息(", StringComparison.Ordinal))
            return true;

        foreach (string rawLine in message.Split('\n'))
        {
            if (SenderLineRegex.IsMatch(rawLine.Trim()))
                return true;
        }
        return false;
    }

    /// <summary>只保留数字（用于比对 QQ 号，容忍空格；全角数字统一转半角）。</summary>
    public static string NormalizeQq(string? qq)
    {
        if (string.IsNullOrWhiteSpace(qq))
            return "";

        Span<char> buffer = stackalloc char[qq.Length];
        int length = 0;
        foreach (char c in qq)
        {
            if (c >= '0' && c <= '9')
                buffer[length++] = c;
            else if (c >= '０' && c <= '９')
                buffer[length++] = (char)(c - '０' + '0');
        }
        return new string(buffer[..length]);
    }

    /// <summary>剥掉行首的「消息来源:[Xxx]」前缀（含其后的方括号标签），剩余即正文。</summary>
    static string StripSourcePrefix(string line)
    {
        if (line.StartsWith("消息来源", StringComparison.Ordinal) == false)
            return line;

        return SourcePrefixRegex.Replace(line, "").Trim();
    }

    /// <summary>反复剥离行首的方括号标签。</summary>
    static string StripLeadingTags(string line)
    {
        string value = line;
        while (value.Length > 0 && value[0] == '[')
        {
            Match tag = LeadingTagRegex.Match(value);
            if (tag.Success == false)
                break;

            value = value[tag.Length..].TrimStart();
        }
        return value;
    }
}
