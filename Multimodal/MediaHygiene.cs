using System;
using System.Collections.Generic;
using Alife.Framework;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using ChatMessageContent = Microsoft.SemanticKernel.ChatMessageContent;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 媒体"该不该随请求发送"的判定层。
/// 设计原则（重要）：**只读判定，绝不改写历史**。
/// 记忆压缩会用一批与真实上下文共享消息对象的快照调用语言模型，任何就地改写都会伤到真实对话与记忆，
/// 因此"过期媒体降级为占位文本"放在序列化阶段完成（见 <see cref="NativeMultimodalProtocol"/>）。
/// </summary>
public static class MediaHygiene
{
    /// <summary>常驻标记的元数据键。</summary>
    public const string PersistentKey = "lmsr.persistent";

    /// <summary>常驻媒体的元数据（构造内容时通过 Metadata 初始化器写入，插件重载后依然有效）。</summary>
    public static readonly IReadOnlyDictionary<string, object?> PersistentMetadata =
        new Dictionary<string, object?>(StringComparer.Ordinal) { [PersistentKey] = true };

    /// <summary>临时媒体的元数据（空）。</summary>
    public static readonly IReadOnlyDictionary<string, object?> TemporaryMetadata =
        new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>该内容是否被标记为常驻上下文。</summary>
    public static bool IsPersistent(KernelContent content)
    {
        return content?.Metadata is { } metadata
            && metadata.TryGetValue(PersistentKey, out object? value)
            && value is bool persistent && persistent;
    }

    /// <summary>该内容是否为媒体（图片/视频/音频），文本内容返回 false。</summary>
    public static bool IsMedia(KernelContent content)
    {
        if (content == null)
            return false;

        IAlifeContentType? handler = AlifeContentRegistry.Find(content);
        return handler != null
            && string.Equals(handler.ProtocolTypeName, "text", StringComparison.OrdinalIgnoreCase) == false;
    }

    /// <summary>媒体类型对应的可读占位名。</summary>
    public static string PlaceholderFor(KernelContent content)
    {
        return content switch
        {
            ImageContent => "[图片]",
            VideoUrlContent => "[视频]",
            AudioContent => "[音频]",
            _ => "（媒体内容）"
        };
    }

    /// <summary>媒体来源（原始路径 / 网址）的元数据键：用来识别"到期被剥离的媒体"，防止 AI 又把它加载回来。</summary>
    public const string SourceKey = "lmsr.source";

    /// <summary>把媒体来源写进元数据（保留原有键，如常驻标记）。</summary>
    public static IReadOnlyDictionary<string, object?> WithSource(IReadOnlyDictionary<string, object?>? metadata, string source)
    {
        Dictionary<string, object?> merged = new(StringComparer.Ordinal);
        if (metadata != null)
        {
            foreach (KeyValuePair<string, object?> pair in metadata)
                merged[pair.Key] = pair.Value;
        }
        merged[SourceKey] = NormalizeSource(source);
        return merged;
    }

    /// <summary>取媒体来源（没有记录返回 null）。</summary>
    public static string? GetSource(KernelContent content)
    {
        if (content?.Metadata is { } metadata
            && metadata.TryGetValue(SourceKey, out object? value)
            && value is string source && source.Length > 0)
        {
            return source;
        }
        return null;
    }

    /// <summary>来源归一化：去首尾空白，QQ 消息里的 &amp; 还原成 &，便于和聊天文本比对。</summary>
    public static string NormalizeSource(string? source)
        => (source ?? "").Trim().Replace("&amp;", "&", StringComparison.Ordinal);

    /// <summary>到期记录上限：超过后整体清空（只影响"是否阻止重复加载"的判断，不影响主流程）。</summary>
    const int MaxExpiredSources = 300;

    static readonly HashSet<string> expiredSources = new(StringComparer.Ordinal);
    static readonly object expiredLock = new();

    /// <summary>
    /// 记录"已被保留策略从上下文剥离"的媒体来源。
    /// 聊天记录里往往还留着图片链接，AI 看到占位后可能又调用 LoadImage 把同一张图加载回来，
    /// 这等于图片从未被移除；记下来源后，加载入口可以拒绝这种自动重载（用户重新发送的除外）。
    /// </summary>
    public static void NoteExpired(string? source)
    {
        string key = NormalizeSource(source);
        if (key.Length == 0)
            return;

        lock (expiredLock)
        {
            if (expiredSources.Count >= MaxExpiredSources)
                expiredSources.Clear();
            expiredSources.Add(key);
        }
    }

    /// <summary>该来源的媒体是否已被保留策略移除。</summary>
    public static bool IsExpired(string? source)
    {
        string key = NormalizeSource(source);
        if (key.Length == 0)
            return false;

        lock (expiredLock)
            return expiredSources.Contains(key);
    }

    /// <summary>
    /// 媒体保留窗口：为每条消息计算"距今几轮"，等于它后面还有几条用户消息。
    /// 本轮消息为 0、上一轮的为 1……用户消息即"一轮"的分界，群聊/工具调用混排时同样成立。
    /// </summary>
    public static int[] ComputeRoundsAgo(ChatHistory history)
    {
        int[] roundsAgo = new int[history.Count];
        int seenUserMessages = 0;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            roundsAgo[i] = seenUserMessages;
            if (history[i].Role == AuthorRole.User)
                seenUserMessages++;
        }
        return roundsAgo;
    }

    /// <summary>
    /// 该媒体是否仍应随本次请求发送（"保留 N 轮后自动去除"的判定核心）。
    /// <para>
    /// keepRounds = null（该组未开启「限制媒体保留轮数」，一切照旧）：
    /// 本轮消息里的媒体照发；历史媒体只有"常驻 + 面板允许常驻"才继续发送，即常驻图片每轮都带、直到记忆压缩。
    /// </para>
    /// <para>
    /// keepRounds = N（开关已开启）：媒体在其后 N 轮内发送，超出后一律剥离（常驻媒体同样受此上限约束），
    /// 从而避免 persistent 图片永久占上下文、越聊越贵。
    /// </para>
    /// </summary>
    public static bool ShouldSendMedia(KernelContent content, int roundsAgo, int? keepRounds, bool allowPersistentMedia)
    {
        if (keepRounds is int window)
            return roundsAgo <= Math.Max(0, window);

        // 未开启保留轮数：旧规则原样保留（当轮 + 常驻）
        return roundsAgo == 0 || (allowPersistentMedia && IsPersistent(content));
    }

    /// <summary>统计历史里仍携带媒体的消息条数（仅用于日志/诊断）。</summary>
    public static int CountMediaMessages(ChatHistory history)
    {
        int count = 0;
        foreach (ChatMessageContent message in history)
        {
            foreach (KernelContent item in message.Items)
            {
                if (IsMedia(item))
                {
                    count++;
                    break;
                }
            }
        }
        return count;
    }
}
