using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using ChatMessageContent = Microsoft.SemanticKernel.ChatMessageContent;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 多模态的"失败自愈"部分：识别上游拒绝媒体的错误、同组去图重试、以及该组短时冷却。
/// 目标是：任何一张图出问题，都只影响它自己那一轮，绝不能污染后续全部对话。
/// </summary>
public partial class LanguageModelRouter
{
    /// <summary>上游把"媒体不被接受"表达出来的常见特征（仅在请求确实带了媒体时才会用到）。</summary>
    static readonly string[] MediaRejectMarkers =
    [
        "image_url", "invalid image", "unsupported image", "not support image", "image is not supported",
        "vision", "multimodal", "input_audio", "video_url", "content type", "media type",
        "图片", "图像", "多模态", "音频输入", "音频格式", "不支持", "重开对话"
    ];

    /// <summary>上游"200 但正文其实是错误"的强特征（宽松匹配会误杀正常回复，所以只认这些固定说法）。</summary>
    static readonly string[] UpstreamErrorReplyMarkers =
    [
        "请重开对话", "请重新开对话", "重开对话后重试", "重开对话再试",
        "invalid image", "image_url is not supported", "does not support image",
        "不支持图片", "不支持图像", "不支持该图片", "图片格式不支持", "无法解析图片",
        "invalid_request_error"
    ];

    /// <summary>本轮请求体里是否真的带了媒体（用于识别"错误被当正文"的情况）。</summary>
    bool lastRequestIncludedMedia;

    /// <summary>各渠道组的媒体冷却截止时间（瞬态，随实例销毁复位，不写入配置）。</summary>
    readonly Dictionary<int, DateTime> mediaCooldownUntil = new();

    /// <summary>本轮"待查看"媒体队列（每个角色一份）：同一轮里的多次 Load 会合并成一条消息，模型可同时看多张图。</summary>
    readonly MediaBatchQueue mediaBatch = new();

    /// <summary>是否已订阅 <see cref="ChatBot.ChatFinished"/>（仅在注册了 Load 系函数时才需要）。</summary>
    bool mediaBatchSubscribed;

    /// <summary>该组当前是否可以随请求发送媒体（开关 + 冷却）。</summary>
    bool IsMediaAllowedForGroup(FallbackGroup group)
    {
        if (group.EnableNativeMultimodal == false && group.EnableAudioMultimodal == false)
            return false;

        return IsMediaCoolingDown(group.Slot, out _) == false;
    }

    /// <summary>该组是否处于"刚被上游拒绝过媒体"的冷却期。</summary>
    bool IsMediaCoolingDown(int slot, out int remainMinutes)
    {
        remainMinutes = 0;
        if (mediaCooldownUntil.TryGetValue(slot, out DateTime until) == false)
            return false;

        TimeSpan remain = until - DateTime.Now;
        if (remain <= TimeSpan.Zero)
        {
            mediaCooldownUntil.Remove(slot);
            return false;
        }

        remainMinutes = Math.Max(1, (int)Math.Ceiling(remain.TotalMinutes));
        return true;
    }

    /// <summary>标记某组进入媒体冷却期。</summary>
    void MarkMediaCooldown(int slot, int minutes)
    {
        if (slot < 0 || minutes <= 0)
            return;

        mediaCooldownUntil[slot] = DateTime.Now.AddMinutes(Math.Min(minutes, 24 * 60));
    }

    /// <summary>该响应是否是"媒体被上游拒绝"。</summary>
    static bool IsMediaRejection(HttpStatusCode status, string? body)
    {
        int code = (int)status;
        if (code != 400 && code != 413 && code != 415 && code != 422 && code != 500)
            return false;

        if (string.IsNullOrEmpty(body))
            return false;

        foreach (string marker in MediaRejectMarkers)
        {
            if (body.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 正文是否像上游的错误提示（用于"200 但正文是错误文案"）。
    /// 只在"本轮确实带了媒体"且文本很短时才会调用，避免误杀正常回复。
    /// </summary>
    static bool LooksLikeUpstreamErrorReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 300)
            return false;

        foreach (string marker in UpstreamErrorReplyMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 媒体被拒后的本地处置：该组进入冷却期（之后的请求不再向它发送媒体）。
    /// 注意：完全不改写历史——常驻图片只是暂时不发，冷却结束后仍可继续使用，也绝不删除任何对话消息。
    /// </summary>
    void HandleMediaRejectedLocally(ChatHistory history, string reason)
    {
        int slot = LastServedGroupIndex;
        if (slot >= 0)
            MarkMediaCooldown(slot, Configuration?.MediaCooldownMinutes ?? 10);

        Console.WriteLine($"[灵枢] {reason}：已短时停用该组媒体输入（历史内容不改动，常驻图片冷却后仍可用）。");
    }

    /// <summary>媒体相关的日志统一前缀，便于在 alife.log 里检索。</summary>
    static void LogMedia(string message)
    {
        Console.WriteLine($"[灵枢] {message}");
    }

    /// <summary>调试日志：打印本次请求的媒体摘要（不打印 base64 本体，避免日志爆炸）。</summary>
    void LogPayloadSummary(FallbackGroup group, ChatHistory history, bool mediaIncluded, bool allowImageVideo, bool allowAudio, int expiredMediaCount = 0)
    {
        StringBuilder sb = new();
        sb.Append($"[灵枢][诊断] 请求 → 第{group.Slot + 1}组 {group.Endpoint.Host} / {group.ModelId}");
        sb.Append($"; 消息 {history.Count} 条; 媒体 {(mediaIncluded ? "含" : "无")}");
        sb.Append($"(image_url={(allowImageVideo ? "开" : "关")}, input_audio={(allowAudio ? "开" : "关")})");

        // 到期剥离的数量：用来直接确认"几轮后剔除"是否生效
        if (expiredMediaCount > 0)
            sb.Append($"; 另有 {expiredMediaCount} 条消息里的媒体已到期剥离（本轮不发送）");

        if (mediaIncluded)
        {
            foreach (ChatMessageContent message in history)
            {
                foreach (KernelContent item in message.Items)
                {
                    if (MediaHygiene.IsMedia(item) == false)
                        continue;
                    sb.Append($"\n  · {MediaHygiene.PlaceholderFor(item)} {DescribeMedia(item)}");
                }
            }
        }

        Console.WriteLine(sb.ToString());
    }

    /// <summary>媒体的人类可读摘要（类型/大小/是否常驻），绝不输出 base64。</summary>
    static string DescribeMedia(KernelContent item)
    {
        return item switch
        {
            ImageContent image => $"{image.MimeType ?? "unknown"} {image.Data?.Length ?? 0}B" + (MediaHygiene.IsPersistent(image) ? "（常驻）" : ""),
            AudioContent audio => $"{audio.Format} {audio.Data.Length}B" + (MediaHygiene.IsPersistent(audio) ? "（常驻）" : ""),
            VideoUrlContent video => $"{video.Url.Length} chars" + (MediaHygiene.IsPersistent(video) ? "（常驻）" : ""),
            _ => item.GetType().Name
        };
    }

    // ──── 本轮媒体合并：多张图一次看完（v5.1.0）────

    /// <summary>
    /// 把一条待查看媒体排队：同一轮对话里的多个 LoadImage/LoadVideo/LoadAudio 会在本轮结束时
    /// 合并成一条消息一次性发送，模型因此能同时看到多张图（对比、连贯理解），
    /// 而不是一张一张各开一轮、让用户干等好几遍。
    /// </summary>
    void IMultimodalExecutor.EnqueueMedia(PendingMedia media)
    {
        mediaBatch.Add(media);

        // 少见情况：AI 用 #background 让 Load 在后台执行，它可能在本轮 ChatFinished 之后才入队，
        // 那时不会再触发"本轮结束"，这里直接自己发起一次合并查看。
        if (ChatBot is { IsChatOccupied: false })
            FlushMediaBatch(interrupted: false);
    }

    /// <summary>
    /// 本轮对话结束（Load 系函数已全部执行完）时统一取出队列并发送。
    /// 这里必须挂在 ChatFinished（同步事件）而不是 ChatFinishedAsync：XmlFunctionCaller 要等 EndFeeding
    /// 才真正执行 Load 系函数，多个异步事件之间的先后顺序没有保证，可能抢在函数入队之前把空队列取走。
    /// </summary>
    void OnChatFinishedFlushMedia(ChatContext context)
        => FlushMediaBatch(context.CancellationToken.IsCancellationRequested);

    /// <summary>取出队列并合并发送；本轮被打断时直接丢弃（不额外开一轮打扰用户）。</summary>
    void FlushMediaBatch(bool interrupted)
    {
        PendingMedia[] batch = mediaBatch.Drain();
        if (batch.Length == 0)
            return;

        if (interrupted)
        {
            Console.WriteLine($"[灵枢] 本轮被打断，已跳过 {batch.Length} 条内容的查看");
            return;
        }

        // 回调仍处于当前轮对话的信号量内，await 会死锁，因此只发起后台任务
        _ = SendMediaBatchAsync(batch);
    }

    /// <summary>
    /// 下载/读取本轮全部待查看媒体，合并成一条消息一次发出；临时内容在分析结束后从消息里剔除。
    /// 单条失败不影响其它条目（坏链接只丢自己，不会连累同批的图）。
    /// </summary>
    async Task SendMediaBatchAsync(PendingMedia[] batch)
    {
        ChatBot? bot = ChatBot;
        if (bot == null)
            return;

        List<(PendingMedia Media, KernelContent Content)> loaded = new(batch.Length);
        List<string> failures = new();

        foreach (PendingMedia media in batch)
        {
            try
            {
                KernelContent content = await AlifeContentUtility.ResolveContentAsync(
                    media, Configuration, DestroyCancellationToken);
                loaded.Add((media, content));
            }
            catch (OperationCanceledException)
            {
                // 插件卸载/角色销毁：放弃未处理的内容，不打扰用户
                return;
            }
            catch (Exception e)
            {
                failures.Add($"{media.Kind}（{AlifeContentUtility.ShortenSource(media.Source)}）：{e.Message}");
            }
        }

        if (failures.Count > 0)
        {
            SafePoke(bot, (loaded.Count > 0 ? "部分内容没能加载：" : "内容加载失败：")
                + string.Join("；", failures)
                + (loaded.Count > 0 ? "。其余内容已一并发送。" : "。可以让用户重新发送一次。"));
            LogMedia($"本轮 {batch.Length} 条内容，成功 {loaded.Count} 条，失败 {failures.Count} 条");
        }

        if (loaded.Count == 0)
            return;

        ChatMessageContentItemCollection items = new();
        foreach ((PendingMedia _, KernelContent content) in loaded)
            items.Add(content);

        // 一条消息携带全部内容：模型一次就能看到所有图（v5.1.0 核心改动）
        ChatMessageContent message = new(AuthorRole.User, items)
        {
            Content = BuildBatchPlaceholder(loaded)
        };

        LogMedia($"本轮合并查看 {loaded.Count} 条内容：{BuildBatchPlaceholder(loaded)}");

        ChatResult result;
        try
        {
            result = await bot.ChatAsync(message, false);
        }
        catch (Exception e)
        {
            result = new ChatResult { Exception = e };
        }

        if (result.Exception != null)
            SafePoke(bot, "多模态内容分析失败：" + result.Exception.Message);

        // 临时内容只保留这一轮：分析结束（或失败）后从消息里剔除；
        // 常驻内容与开启了「限制媒体保留轮数」的内容留下，后者由序列化层在 N 轮后自动剥离
        List<KernelContent> drop = new();
        foreach ((PendingMedia media, KernelContent content) in loaded)
        {
            bool keep = result.Exception == null && (media.Persistent || media.KeepRounds is > 0);
            if (keep == false)
                drop.Add(content);
        }

        if (drop.Count > 0)
            await RemoveMediaItemsAsync(bot, message, drop);
    }

    /// <summary>消息占位文本，如 "[多模态内容(图片×2、视频)]"：仅供界面与日志显示，发送前会被占位清理层剔除。</summary>
    static string BuildBatchPlaceholder(List<(PendingMedia Media, KernelContent Content)> loaded)
    {
        List<string> order = new();
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach ((PendingMedia media, _) in loaded)
        {
            if (counts.ContainsKey(media.Kind) == false)
                order.Add(media.Kind);
            counts[media.Kind] = counts.TryGetValue(media.Kind, out int count) ? count + 1 : 1;
        }

        List<string> parts = new(order.Count);
        foreach (string kind in order)
            parts.Add(counts[kind] > 1 ? $"{kind}×{counts[kind]}" : kind);

        return "[多模态内容(" + string.Join("、", parts) + ")]";
    }

    /// <summary>
    /// 剔除本轮临时媒体；消息里已没有其它媒体时整条移除（旧行为），仍有常驻媒体则只摘掉临时的那些。
    /// 失败重试一次，残留会被媒体卫生层在下一轮剥离。
    /// </summary>
    static async Task RemoveMediaItemsAsync(ChatBot bot, ChatMessageContent message, List<KernelContent> drop)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await bot.EditChatHistoryAsync(thread =>
                {
                    foreach (KernelContent content in drop)
                        message.Items.Remove(content);

                    if (message.Items.Any(item => MediaHygiene.IsMedia(item)) == false)
                        thread.ChatHistory.Remove(message);
                    return Task.CompletedTask;
                }, "移除多模态临时内容");
                return;
            }
            catch (Exception e)
            {
                if (attempt == 1)
                    Console.WriteLine($"[灵枢] 移除临时媒体失败（媒体卫生层会在下一轮剥离）：{e.Message}");
                else
                    await Task.Delay(200);
            }
        }
    }

    /// <summary>Poke 的安全包装：角色活动正在销毁时 ChatBot 可能已不可用，不能让它把后台任务搞崩。</summary>
    static void SafePoke(ChatBot bot, string message)
    {
        try { bot.Poke(message); } catch { }
    }
}
