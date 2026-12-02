using System;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.SemanticKernel;
using ChatMessageContent = Microsoft.SemanticKernel.ChatMessageContent;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 灵枢侧的多模态对话协议序列化层：把 SK 消息 Items 中的媒体内容转成 OpenAI 兼容的 content parts。
/// 与官方 OpenAI 语言模型的差异：媒体是否保留由"本次请求的目标渠道组"的两个开关决定
/// （image_url / video_url 看「原生多模态」，input_audio 看「音频输入」），
/// 因此可以在同一次对话里按组切换，而不需要事后重写请求体。
/// </summary>
public static class NativeMultimodalProtocol
{
    /// <summary>历史里媒体消息自带的占位文本前缀（由 Load 系函数写入，不能当成正文发给上游）。</summary>
    const string MediaPlaceholderTag = "[多模态内容(";

    /// <summary>
    /// 尝试把一条消息序列化为"含媒体"的 content parts 数组。
    /// 仅当消息确实携带（且本组允许的）媒体时返回数组；否则返回 null，调用方回退到纯文本通道。
    /// 文本部分会清理旧版思维链前缀与媒体占位文本，避免污染上游上下文。
    /// <para>
    /// 媒体卫生规则（只读判定，不改写历史）：媒体只在"保留窗口"内随请求发送——
    /// keepRounds = null（该组未开启限制）：当轮 + 常驻媒体；
    /// keepRounds = N（该组开启限制）：其后 N 轮内一律发送，超出后连同常驻媒体一起剥离。
    /// 这样即便某次临时媒体没能及时清理，也绝不会在之后每一轮里反复发送、反复被上游拒绝。
    /// hadExpiredMedia：本条消息里是否有媒体因超出保留窗口被剥离（调用方据此给模型一个明确的"已移除"占位）。
    /// </para>
    /// </summary>
    public static JsonArray? TrySerializeWithMedia(
        ChatMessageContent message, bool allowImageVideo, bool allowAudio, bool allowPersistentMedia,
        int roundsAgo, int? keepRounds, out bool hadExpiredMedia)
    {
        hadExpiredMedia = false;
        JsonArray parts = new();
        bool hasMedia = false;
        bool hasTextPart = false;

        foreach (KernelContent item in message.Items)
        {
            if (item is TextContent text)
            {
                string value = CleanText(text.Text);
                if (value.Length == 0)
                    continue;
                parts.Add(new JsonObject {
                    ["type"] = "text",
                    ["text"] = value
                });
                hasTextPart = true;
                continue;
            }

            IAlifeContentType? handler = AlifeContentRegistry.Find(item);
            if (handler == null || IsAllowed(handler.ProtocolTypeName, allowImageVideo, allowAudio) == false)
                continue;

            // 保留窗口之外的历史媒体：不再随请求发送（降级为占位文本由纯文本通道处理）
            if (MediaHygiene.ShouldSendMedia(item, roundsAgo, keepRounds, allowPersistentMedia) == false)
            {
                // 历史媒体到期被剥离：记下来源。聊天记录里往往还留着图片链接，
                // 不记的话 AI 看到占位后会再次 LoadImage 把同一张图加载回来，等于从未移除。
                if (roundsAgo > 0)
                {
                    MediaHygiene.NoteExpired(MediaHygiene.GetSource(item));
                    hadExpiredMedia = true;
                }
                continue;
            }

            try
            {
                parts.Add(handler.SerializeContent(item));
                hasMedia = true;
            }
            catch
            {
                // 单条内容序列化失败（如媒体数据损坏）不应拖垮整轮请求
            }
        }

        if (hasMedia == false)
            return null;

        // 媒体常以 Items 承载、文字放在 Content 上（如 ChatMessageContent(role, [content])），
        // 此时 Items 里没有 TextContent，需要把 Content 补成文本 part，否则指令文字会被丢掉
        if (hasTextPart == false && TryGetRealText(message.Content) is { } contentText)
        {
            parts.Insert(0, new JsonObject {
                ["type"] = "text",
                ["text"] = contentText
            });
        }

        return parts;
    }

    /// <summary>清理文本：去旧版思维链前缀、去媒体占位行（如 [多模态内容(ImageContent)]）。</summary>
    static string CleanText(string? text)
    {
        return StripMediaPlaceholder(OpenAIChatProtocol.StripThinkPrefix(text)).Trim();
    }

    /// <summary>剔除媒体占位行后的真实文本（没有则返回 null）。</summary>
    static string? TryGetRealText(string? text)
    {
        string value = CleanText(text);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>
    /// 纯文本通道下的媒体占位回退：消息携带媒体但没有任何真实文本时，返回占位标记（如 [图片]），
    /// 避免把 ImageContent 之类的内部类型名发给上游。存在真实文本或没有媒体时返回 null。
    /// </summary>
    public static string? MediaTextPlaceholder(ChatMessageContent message, string? plainText)
    {
        string? placeholder = null;

        foreach (KernelContent item in message.Items)
        {
            if (item is TextContent text)
            {
                if (string.IsNullOrWhiteSpace(CleanText(text.Text)) == false)
                    return null; // 已有真实文本，无需占位
                continue;
            }

            if (MediaHygiene.IsMedia(item))
                placeholder ??= MediaHygiene.PlaceholderFor(item);
        }

        if (placeholder == null)
            return null; // 没有媒体，维持原文本逻辑

        // Items 无文本，但消息显式 Content 若为真实文本，应保留而非用占位覆盖
        if (string.IsNullOrWhiteSpace(CleanText(plainText)) == false)
            return null;

        return placeholder;
    }

    /// <summary>
    /// 媒体到期被剥离后、消息本身没有任何正文时使用的占位：明确告诉模型"图已经不在了"，
    /// 避免它把普通的 [图片] 误当成"还能看到"而去描述甚至重新加载。
    /// </summary>
    public static string ExpiredMediaPlaceholder(string placeholder)
        => $"{placeholder}已从上下文移除，现在无法查看；需要时请让用户重新发送";

    /// <summary>媒体到期被剥离、但消息里还有其它正文时追加在末尾的说明。</summary>
    public const string ExpiredMediaSuffix = "\n（这条消息里的图片/视频/音频已从上下文移除，现在无法查看）";

    /// <summary>按协议名判断该媒体类型在目标组是否被允许：音频独立开关，其余看原生多模态总开关。</summary>
    public static bool IsAllowed(string protocolTypeName, bool allowImageVideo, bool allowAudio)
    {
        return string.Equals(protocolTypeName, "input_audio", System.StringComparison.OrdinalIgnoreCase)
            ? allowAudio
            : allowImageVideo;
    }

    /// <summary>
    /// 移除文本中的媒体占位行。
    /// Load 系函数会把消息 Content 写成 "[多模态内容(ImageContent)]"，且可能被时间戳等过滤器加了前缀行，
    /// 这些都不是给模型看的正文。
    /// </summary>
    public static string StripMediaPlaceholder(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        if (text.Contains(MediaPlaceholderTag, StringComparison.Ordinal) == false)
            return text;

        StringBuilder builder = new();
        foreach (string line in text.Split('\n'))
        {
            if (line.Contains(MediaPlaceholderTag, StringComparison.Ordinal))
                continue;
            builder.AppendLine(line);
        }
        return builder.ToString().TrimEnd('\r', '\n', ' ', '\t');
    }
}
