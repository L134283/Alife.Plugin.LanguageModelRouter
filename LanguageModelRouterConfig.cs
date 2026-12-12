using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>自定义命令的动作类型。</summary>
public enum CommandAction
{
    /// <summary>重新生成：删掉上一轮的 AI 回复，并把那条用户消息重新发一遍。</summary>
    Regenerate = 0,

    /// <summary>删除最新一轮对话：从上下文里删掉上一轮（AI 回复 + 用户消息），本轮不请求模型。</summary>
    DeleteLastRound = 1,

    /// <summary>关闭所有 QQ 群聊的消息接收（不影响私聊）。</summary>
    MuteAllGroups = 2,

    /// <summary>关闭指定 QQ 群的消息接收（群号取命令后缀；没有后缀时取当前群）。</summary>
    MuteGroup = 3,

    /// <summary>恢复所有 QQ 群聊的消息接收。</summary>
    UnmuteAllGroups = 4,

    /// <summary>恢复指定 QQ 群的消息接收（群号取命令后缀；没有后缀时取当前群）。</summary>
    UnmuteGroup = 5
}

/// <summary>一条自定义命令。</summary>
public class CommandRule
{
    /// <summary>触发词（含前缀，如 /重新生成）。</summary>
    public string Trigger { get; set; } = "";

    /// <summary>动作类型。</summary>
    public CommandAction Action { get; set; } = CommandAction.Regenerate;

    public bool Enabled { get; set; } = true;
}

/// <summary>单个渠道组配置</summary>
public class GroupChannel
{
    public string GroupName { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string? ReasoningEffort { get; set; }
    /// <summary>采样温度（可选，对齐官方 OpenAI 语言模型的 temperature）：null=不发送该参数（使用服务端默认）；官方插件默认 0.6，可按需填写</summary>
    public double? Temperature { get; set; }
    public string? ExtraHeaders { get; set; }
    public string? ExtraBody { get; set; }
    public string? ExtraBodyNotThinking { get; set; } // 非思考模式请求体（对齐官方 extraBodyNotThinking，默认 {"thinking":{"type":"disabled"}}）

    // === 原生多模态（每组独立开关，对齐官方 OpenAI 语言模型多模态支持）===
    // 开启后本组视为支持 OpenAI 兼容原生多模态协议：对话中的图片/视频等媒体内容将按
    // 原生 content parts（image_url / video_url）随消息发送给模型（模型真正"看"得到），
    // 同时向 AI 开放 LoadImage / LoadVideo 查看函数（注册需在开启后重载一次插件）。
    // 纯文本模型（如 deepseek-chat）请保持关闭，避免把图片塞给不支持多模态的上游。
    // 注意：v4.7.4 起对齐官方 4.5.0，已移除"文件"多模态；音频见下方独立开关。
    public bool EnableNativeMultimodal { get; set; } = false;

    // === 音频输入（每组独立开关，对齐官方 4.5.0 新增的音频多模态）===
    // 独立于上面的"原生多模态"总开关：开启后本组可在对话中携带音频（input_audio）内容。
    // 支持音频输入的模型较少，默认关闭。
    public bool EnableAudioMultimodal { get; set; } = false;

    // === 媒体保留轮数（v5.0.3，每组独立，默认关闭 = 一切照旧）===
    // 关闭（默认）：当轮媒体照发；AI 用 persistent=true 的常驻图片每轮都随请求发送，直到这段对话被记忆压缩归档；
    //            临时查看（未传 persistent）在该轮结束后即移除消息。= 与旧版本完全一致。
    // 开启后：媒体最多保留 MediaKeepRounds 轮，到期在序列化阶段自动剥离为占位文本（只读判定，不改写对话历史），
    //        常驻媒体同样受这个上限约束；临时查看也不再立刻删消息，留满轮数后自然过期。
    public bool MediaKeepRoundsEnabled { get; set; } = false;

    /// <summary>媒体保留轮数（0~50）：仅 <see cref="MediaKeepRoundsEnabled"/> 开启时生效。0 = 只发当轮。</summary>
    public int MediaKeepRounds { get; set; } = 2;

    // === 智能思考/非思考切换（每组独立）===
    // 开启后本组默认非思考：回复更快、token 更省；当 AI 需要调用工具、处理群消息、
    // 主动监听等复杂任务时自动切回思考。需要稳定推理的组可保持关闭（默认恒思考）。
    public bool SmartThinkingEnabled { get; set; } = false;

    /// <summary>是否具备可用渠道（Endpoint 与 ApiKey 均非空）</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(ApiKey);
}

public class LanguageModelRouterConfig
{
    public const int MinGroups = 1;
    public const int MaxGroups = 12;

    /// <summary>密文标记前缀（区分 DPAPI 密文与旧明文配置）</summary>
    public const string ProtectedPrefix = "dpapi:v1:";

    /// <summary>DPAPI 熵值：绑定插件身份，防止其他程序直接解密本插件密文</summary>
    static readonly byte[] SecretEntropy =
        Encoding.UTF8.GetBytes("Alife.Plugin.LanguageModelRouter.ApiKey.v1");

    /// <summary>动态渠道组列表（列表顺序即容灾顺序，第 1 个即主组）</summary>
    public List<GroupChannel> Groups { get; set; } = new();

    // === 旧版固定字段（v4.0.0 及之前，仅用于迁移旧配置，新配置不再写入）===
    public string GroupName1 { get; set; } = "";
    public string Endpoint1 { get; set; } = "";
    public string ModelId1 { get; set; } = "";
    public string ApiKey1 { get; set; } = "";
    public string? ReasoningEffort1 { get; set; }
    public string? ExtraHeaders1 { get; set; }
    public string? ExtraBody1 { get; set; }

    public string GroupName2 { get; set; } = "";
    public string? Endpoint2 { get; set; }
    public string? ModelId2 { get; set; }
    public string? ApiKey2 { get; set; }
    public string? ReasoningEffort2 { get; set; }
    public string? ExtraHeaders2 { get; set; }
    public string? ExtraBody2 { get; set; }

    public string GroupName3 { get; set; } = "";
    public string? Endpoint3 { get; set; }
    public string? ModelId3 { get; set; }
    public string? ApiKey3 { get; set; }
    public string? ReasoningEffort3 { get; set; }
    public string? ExtraHeaders3 { get; set; }
    public string? ExtraBody3 { get; set; }

    public string GroupName4 { get; set; } = "";
    public string? Endpoint4 { get; set; }
    public string? ModelId4 { get; set; }
    public string? ApiKey4 { get; set; }
    public string? ReasoningEffort4 { get; set; }
    public string? ExtraHeaders4 { get; set; }
    public string? ExtraBody4 { get; set; }

    // === 旧版排序（仅迁移用）===
    public int[] GroupOrder { get; set; } = new[] { 0, 1, 2, 3 };

    // === 容灾设置 ===
    public string? ErrorKeywords { get; set; } // 逗号分隔；额外错误关键字。429/402/401/403/5xx、超时、网络错误、
                                              // 内容审查类（data_inspection_failed 等）与额度不足类（insufficient_quota/积分不足等）已内置
    public int RetryDelayMs { get; set; } = 1000;
    public int RequestTimeoutMs { get; set; } = 30000; // 单次渠道请求超时（毫秒）：渠道挂起/无响应时按此超时视为失败并触发容灾，避免长时间卡住
    public int StreamIdleTimeoutMs { get; set; } = 0; // SSE 流空闲超时（毫秒）：已建立连接但长时间未收到任何数据（含 keep-alive 注释行）视为异常，0=关闭
    public bool PriorityMainChannel { get; set; } = false; // 优先主渠道：每次请求先试主渠道，全程静默容灾
    public bool ShowThinkingChain { get; set; } = true; // 是否把 reasoning/thinking 推送到对话的思考过程区（关闭=只显示正文，思考仍计入统计）

    // === 智能思考/非思考切换（对齐官方 OpenAILanguageModel 机制）===
    public bool SmartThinkingEnabled { get; set; } = false; // 独立开关：启用后默认非思考，AI 需要深度思考时自动切回思考
    public bool IgnorePersistentThinking { get; set; } = false; // 忽略框架"隐式功能激活中"类永久占用：只响应当次任务真正需要思考的信号（如即将调用工具、函数出错等），
                                                                // 使历史中调用过工具的角色日常闲聊也能走非思考（默认关闭，保持官方行为）
    public string? ThinkingTriggerKeywords { get; set; } // 自定义关键词触发思考（逗号分隔）：用户消息命中任一关键词时强制走思考模式，
                                                         // 即使在默认非思考模式下也会临时切回思考（适合需要深度推理的场景）

    // === 多模态加固（v5.0.1）===
    public bool EnablePersistentMedia { get; set; } = true;   // 允许 AI 用 persistent=true 把媒体常驻上下文（对齐官方 enabledPersistentContentTypes，默认开）
    public bool MediaRetryWithoutMedia { get; set; } = true;  // 媒体被上游拒绝时，剥离媒体后在同一组重试一次（默认开，避免一张坏图废掉整轮）
    public int MediaCooldownMinutes { get; set; } = 10;       // 媒体被拒后该组临时不发媒体的时长（分钟）；0=不冷却
    public int MediaMaxMegabytes { get; set; } = 10;          // 单个媒体文件上限（MB），超过直接拒绝发送，避免 413
    public bool DebugLogPayload { get; set; } = false;        // 调试日志：打印请求摘要与上游原始错误体（默认关）

    // === 看图防卡死（v5.0.2）===
    /// <summary>
    /// 网络内容（图片/视频/音频链接）下载超时（秒）：超时立刻放弃并告诉 AI/用户，不再无限期挂住。
    /// 0 = 退回旧的 180 秒兜底。QQ 图片链接偶发不响应时，这条是"看个图把桌宠卡死"的第一道保险。
    /// </summary>
    public int MediaLoadTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// 带媒体的模型请求超时（秒）：覆盖"等待响应头"与"响应流空闲"两个阶段，两者都配置时取更严格的。
    /// 0 = 不额外限制（沿用 RequestTimeoutMs / StreamIdleTimeoutMs）。上游接了图却不吐数据时，靠它退出卡死。
    /// </summary>
    public int MediaRequestTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// 同一链接的本地缓存复用时长（分钟）：期间重复查看/重试直接读本地文件，不再联网。
    /// 0 = 每次重新下载。
    /// </summary>
    public int MediaCacheMinutes { get; set; } = 10;

    /// <summary>
    /// 链接加载失败（超时/断网）后的暂停重试时长（秒）：期间同一链接直接拒绝，避免反复卡在同一张图。
    /// 0 = 不禁用重试。
    /// </summary>
    public int MediaFailureCooldownSeconds { get; set; } = 120;

    // === 自定义命令（v5.0.1，默认关闭）===
    public bool EnableCustomCommands { get; set; } = false;   // 总开关，默认关闭
    public List<CommandRule> CommandRules { get; set; } = new(); // 命令表；为空时使用默认两条
    public bool CommandEcho { get; set; } = true;             // 命令执行后用对话气泡回显一行结果（仅 UI 提示，不进上下文）
    public string OwnerQq { get; set; } = "";                 // 主人 QQ 号：QQ 环境只允许该号触发命令
    public bool RequireOwnerQq { get; set; } = true;          // 是否强制校验主人 QQ（默认开）

    /// <summary>
    /// 附加外壳规则（每行一条，v5.1.0）：框架/插件给用户消息套了新外壳、命令认不出来时，
    /// 在这里补一条即可，不必等插件更新。`re:` 开头按正则删除，其余按文本原样删除；`//` 开头是注释。
    /// </summary>
    public string ExtraWrapperRules { get; set; } = "";

    /// <summary>默认指令是否已补齐过。只在升级后补一次，之后用户改名/删除默认指令都不会被重新加回来。</summary>
    public bool CommandDefaultsMigrated { get; set; } = false;

    // === QQ 群聊消息免打扰（v5.0.4，默认关闭）===
    // 开启后：① AI 可调用 SetGroupMute 函数关闭/恢复群聊消息接收（"关闭所有群聊消息""关闭 xx 群的消息"）；
    //        ② /关闭群聊信息接收、/关闭群聊信息接收<群号>、/开启群聊信息接收、/开启群聊信息接收<群号> 指令可用；
    //        ③ 被关闭的群，其消息不再进入上下文、不请求模型、不回复（私聊不受影响）。
    public bool EnableGroupMute { get; set; } = false;
    public bool MuteAllGroups { get; set; } = false;         // 关闭所有群聊消息接收
    public List<string> MutedGroupIds { get; set; } = new(); // 单独关闭的群号（字符串，兼容前导零/大号）

    /// <summary>某群是否已被关闭消息接收（群号为空时只看"全部关闭"）。</summary>
    public bool IsGroupMuted(string? groupId)
    {
        if (EnableGroupMute == false)
            return false;
        if (MuteAllGroups)
            return true;

        string id = (groupId ?? "").Trim();
        return id.Length > 0 && MutedGroupIds != null && MutedGroupIds.Contains(id);
    }

    // === 运行时状态（每个桌宠独立，随配置持久化）===
    public int ForcedGroupIndex { get; set; } = -1; // -1=自动容灾, >=0=强制使用 Groups 索引
    public bool AutoFailoverEnabled { get; set; } = true; // 是否启用自动容灾切换

    // === 安全设置 ===
    public bool EncryptApiKeys { get; set; } = true; // 是否加密 API Key 存储：开启=Windows DPAPI 密文（仅当前系统用户可解密）；关闭=明文保存于配置文件（与官方语言模型插件一致）
    public bool IgnoreSslCertificate { get; set; } = true; // 忽略 TLS 证书校验错误：默认开启以兼容自签名/证书异常的渠道；关闭后走系统证书校验，可防中间人攻击（自签名证书渠道将无法连接）

    /// <summary>
    /// 确保 Groups 可用：迁移旧扁平字段、保证至少 1 组、截断上限。
    /// 旧配置（Endpoint1~4 等）在首次加载时按旧 GroupOrder 顺序迁移为 Groups。
    /// </summary>
    public void EnsureGroups()
    {
        Groups ??= new List<GroupChannel>();

        if (Groups.Count == 0 && HasLegacyConfig())
            Groups = MigrateFromLegacy();

        if (Groups.Count == 0)
            Groups.Add(new GroupChannel());

        if (Groups.Count > MaxGroups)
            Groups = Groups.Take(MaxGroups).ToList();

        // 修正强制锁定索引：越界、指向已删除组、或指向未配置组时复位为自动容灾，
        // 避免 UI 显示"强制锁定某组"但实际请求仍从主组开始的不一致
        if (ForcedGroupIndex >= Groups.Count || (ForcedGroupIndex >= 0 && !Groups[ForcedGroupIndex].IsConfigured))
            ForcedGroupIndex = -1;

        // 迁移旧版全局"智能思考开关"（v4.7.2 及之前为全局配置）到各组：一次性分摊到所有组后复位全局标记。
        // 幂等：迁移后全局标记为 false，后续调用不再触发。
        if (SmartThinkingEnabled)
        {
            foreach (var channel in Groups)
                channel.SmartThinkingEnabled = true;
            SmartThinkingEnabled = false;
        }

        EnsureApiKeysProtected();
        EnsureCommandRules();
    }

    /// <summary>默认命令表（首次使用或用户清空时补齐）。</summary>
    public static List<CommandRule> CreateDefaultCommandRules() =>
    [
        new CommandRule { Trigger = "/重新生成", Action = CommandAction.Regenerate, Enabled = true },
        new CommandRule { Trigger = "/删除最新一轮对话", Action = CommandAction.DeleteLastRound, Enabled = true },
        new CommandRule { Trigger = "/关闭群聊信息接收", Action = CommandAction.MuteAllGroups, Enabled = true },
        new CommandRule { Trigger = "/开启群聊信息接收", Action = CommandAction.UnmuteAllGroups, Enabled = true }
    ];

    /// <summary>
    /// 规范化命令表：表为空时写入默认命令，把全角斜杠统一成半角。
    /// 旧配置缺失的新默认指令只在升级后补一次（CommandDefaultsMigrated），
    /// 之后不再按触发词比对——否则用户改名或删除某条默认指令后，面板一刷新它就会被重新加回来。
    /// 不做删除/去重（面板里正在编辑的空行不能被打断），空触发词在匹配时自动跳过。
    /// </summary>
    public void EnsureCommandRules()
    {
        if (CommandRules == null || CommandRules.Count == 0)
        {
            CommandRules = CreateDefaultCommandRules();
            CommandDefaultsMigrated = true;
            return;
        }

        foreach (CommandRule rule in CommandRules)
        {
            if (rule == null)
                continue;

            if (rule.Trigger == null)
                rule.Trigger = "";

            if (rule.Trigger.IndexOf('／') >= 0)
                rule.Trigger = rule.Trigger.Replace('／', '/');
        }

        if (CommandDefaultsMigrated)
            return;

        // 一次性补齐：只补"用户没有同触发词命令"的默认项
        HashSet<string> existing = new(StringComparer.OrdinalIgnoreCase);
        foreach (CommandRule rule in CommandRules)
        {
            if (rule?.Trigger != null && rule.Trigger.Trim().Length > 0)
                existing.Add(rule.Trigger.Trim());
        }

        foreach (CommandRule rule in CreateDefaultCommandRules())
        {
            if (existing.Contains(rule.Trigger.Trim()) == false)
                CommandRules.Add(new CommandRule { Trigger = rule.Trigger, Action = rule.Action, Enabled = rule.Enabled });
        }

        CommandDefaultsMigrated = true;
    }

    /// <summary>是否存在至少一组开启了任意"多模态"（原生多模态或音频输入）的已配置渠道
    /// （Load 系函数注册与原生 parts 序列化的总开关）。</summary>
    public bool HasAnyMultimodalGroup()
    {
        if (Groups == null || Groups.Count == 0)
            return false;
        return Groups.Any(ch => ch.IsConfigured && (ch.EnableNativeMultimodal || ch.EnableAudioMultimodal));
    }

    bool HasLegacyConfig()
        => !string.IsNullOrWhiteSpace(Endpoint1)
        || !string.IsNullOrWhiteSpace(Endpoint2)
        || !string.IsNullOrWhiteSpace(Endpoint3)
        || !string.IsNullOrWhiteSpace(Endpoint4)
        || !string.IsNullOrWhiteSpace(ApiKey1)
        || !string.IsNullOrWhiteSpace(ApiKey2)
        || !string.IsNullOrWhiteSpace(ApiKey3)
        || !string.IsNullOrWhiteSpace(ApiKey4);

    List<GroupChannel> MigrateFromLegacy()
    {
        var legacy = new List<GroupChannel>
        {
            new() { GroupName = GroupName1, Endpoint = Endpoint1, ModelId = ModelId1, ApiKey = ApiKey1, ReasoningEffort = ReasoningEffort1, ExtraHeaders = ExtraHeaders1, ExtraBody = ExtraBody1 },
            new() { GroupName = GroupName2, Endpoint = Endpoint2 ?? "", ModelId = ModelId2 ?? "", ApiKey = ApiKey2 ?? "", ReasoningEffort = ReasoningEffort2, ExtraHeaders = ExtraHeaders2, ExtraBody = ExtraBody2 },
            new() { GroupName = GroupName3, Endpoint = Endpoint3 ?? "", ModelId = ModelId3 ?? "", ApiKey = ApiKey3 ?? "", ReasoningEffort = ReasoningEffort3, ExtraHeaders = ExtraHeaders3, ExtraBody = ExtraBody3 },
            new() { GroupName = GroupName4, Endpoint = Endpoint4 ?? "", ModelId = ModelId4 ?? "", ApiKey = ApiKey4 ?? "", ReasoningEffort = ReasoningEffort4, ExtraHeaders = ExtraHeaders4, ExtraBody = ExtraBody4 },
        };

        var order = GroupOrder ?? new[] { 0, 1, 2, 3 };
        var used = new HashSet<int>();
        var ordered = new List<GroupChannel>();
        foreach (int v in order)
        {
            if (v >= 0 && v < legacy.Count && used.Add(v))
                ordered.Add(legacy[v]);
        }
        for (int i = 0; i < legacy.Count; i++)
        {
            if (used.Add(i))
                ordered.Add(legacy[i]);
        }
        return ordered;
    }

    /// <summary>新增一个空组，返回是否成功（达到上限返回 false）</summary>
    public bool AddGroup()
    {
        EnsureGroups();
        if (Groups.Count >= MaxGroups)
            return false;
        Groups.Add(new GroupChannel());
        return true;
    }

    /// <summary>删除指定索引的组（主组不可删，至少保留 1 组），并修正强制锁定索引</summary>
    public bool RemoveGroup(int zeroBasedIndex)
    {
        EnsureGroups();
        if (Groups.Count <= MinGroups)
            return false;
        if (zeroBasedIndex < 0 || zeroBasedIndex >= Groups.Count)
            return false;
        // 不允许删主组（第 1 组）
        if (zeroBasedIndex == 0)
            return false;

        Groups.RemoveAt(zeroBasedIndex);
        if (ForcedGroupIndex == zeroBasedIndex)
            ForcedGroupIndex = -1;
        else if (ForcedGroupIndex > zeroBasedIndex)
            ForcedGroupIndex--;
        return true;
    }

    /// <summary>
    /// 按 EncryptApiKeys 开关统一处理所有 Key，幂等：
    /// - 开启：明文 Key（含旧版扁平字段）原地迁移为当前 Windows 用户可解密的 DPAPI 密文；
    /// - 关闭：密文解密回明文保存（与官方语言模型插件一致），便于跨机器迁移/直观查看。
    /// </summary>
    public void EnsureApiKeysProtected()
    {
        if (Groups != null)
        {
            foreach (var ch in Groups)
                ch.ApiKey = EncryptApiKeys
                    ? (ProtectSecret(ch.ApiKey) ?? "")
                    : (UnprotectSecret(ch.ApiKey) ?? "");
        }

        // 旧版扁平字段迁移进 Groups 后不再使用，但随开关一并处理，避免明文残留或密文无意义
        ApiKey1 = EncryptApiKeys ? (ProtectSecret(ApiKey1) ?? "") : UnprotectSecret(ApiKey1);
        ApiKey2 = EncryptApiKeys ? ProtectSecret(ApiKey2) : UnprotectSecret(ApiKey2);
        ApiKey3 = EncryptApiKeys ? ProtectSecret(ApiKey3) : UnprotectSecret(ApiKey3);
        ApiKey4 = EncryptApiKeys ? ProtectSecret(ApiKey4) : UnprotectSecret(ApiKey4);
    }

    /// <summary>加密机密：空值或已加密（带前缀）原样返回，其余用 DPAPI（CurrentUser）加密。</summary>
    public static string? ProtectSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            return value;

        try
        {
            byte[] encrypted = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(value), SecretEntropy, DataProtectionScope.CurrentUser);
            return ProtectedPrefix + Convert.ToBase64String(encrypted);
        }
        catch (Exception ex)
        {
            // DPAPI 不可用（如非 Windows 平台）时保持明文可用，不让加密拖垮请求链路
            Console.WriteLine($"[灵枢] API Key 加密失败，暂以明文保存：{ex.Message}");
            return value;
        }
    }

    /// <summary>解密机密：空值返回空串；无前缀视为旧明文配置原样返回（首次迁移前兼容）；
    /// 解密失败（密文来自其他 Windows 用户或已损坏）按未配置处理，避免泄漏或误发。</summary>
    public static string UnprotectSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        if (!value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            return value;

        try
        {
            byte[] encrypted = Convert.FromBase64String(value[ProtectedPrefix.Length..]);
            byte[] plain = ProtectedData.Unprotect(
                encrypted, SecretEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }
}
