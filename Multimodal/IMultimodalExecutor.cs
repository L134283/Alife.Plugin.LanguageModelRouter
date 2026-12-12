namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 供内容类型处理器使用的多模态执行器：回答"当前即将服务的渠道组是否能用该内容类型"。
/// 由 <see cref="LanguageModelRouter"/> 实现。
/// </summary>
/// <remarks>
/// 4.7.4 起对齐官方 4.5.0：不再提供"临时补全"接口——临时查看改为把媒体作为一条正常对话消息发出、
/// 由 AI 自身直接回答（见 <see cref="AlifeContentUtility"/>），避免二次转述失真并省 token。
/// </remarks>
public interface IMultimodalExecutor
{
    /// <summary>
    /// 当前渠道组能否使用该协议类型的内容（input_audio 看"音频输入"，其余看"原生多模态"）。
    /// 可用返回 null；不可用返回给用户看的原因（未开启 / 刚被上游拒绝的冷却期）。
    /// </summary>
    string? GetContentBlockReason(string protocolTypeName);

    /// <summary>
    /// 当前渠道组的"媒体保留轮数"：null = 该组未开启限制（临时查看一轮后移除消息，旧行为）；
    /// N = 开启限制，临时查看也不立刻删除，而是留满 N 轮后由序列化层自动剥离。
    /// </summary>
    int? GetMediaKeepRounds();

    /// <summary>
    /// 本轮的用户消息原文（用于判断用户是否在本轮重新发送了某个媒体链接/路径）。
    /// 取不到时返回 null。
    /// </summary>
    string? GetCurrentUserMessageText();

    /// <summary>
    /// 把一条待查看媒体加入"本轮待查看"队列：同一轮里的多个 Load 调用会在本轮结束时
    /// 合并成一条消息一次性发送，模型可同时看到多张图/多段内容（v5.1.0）。
    /// </summary>
    void EnqueueMedia(PendingMedia media);
}
