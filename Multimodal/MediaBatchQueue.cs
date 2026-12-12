using System;
using System.Collections.Generic;
using Microsoft.SemanticKernel;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 一条"已通过校验、但还没下载/读取"的媒体（一次 LoadImage/LoadVideo/LoadAudio 调用产生一条）。
/// 下载与读文件推迟到本轮结束统一做：既保住"不阻塞当轮对话"，又能把同一轮里的多个内容合并成一次查看。
/// </summary>
public sealed record PendingMedia(
    string Source,
    bool Persistent,
    int? KeepRounds,
    string ProtocolTypeName,
    Func<string, bool, KernelContent> ToContent)
{
    /// <summary>给用户/日志看的中文类型名。</summary>
    public string Kind => ProtocolTypeName switch
    {
        "input_audio" => "音频",
        "video_url" => "视频",
        _ => "图片"
    };
}

/// <summary>
/// 每个角色一份的"本轮待查看媒体"队列（对齐官方 AlifeContentQueue 的合并思路）。
/// 同一轮对话里的多次 Load 调用会被合并成一条消息一次性发送，模型因此能同时看到多张图
/// （便于对比/连贯理解），而不是一张一张各开一轮让人等半天。
/// </summary>
public sealed class MediaBatchQueue
{
    readonly List<PendingMedia> pending = new();
    readonly object gate = new();

    /// <summary>当前排队数量。</summary>
    public int Count
    {
        get { lock (gate) return pending.Count; }
    }

    /// <summary>加入一条待查看媒体（Load 系函数在校验通过后调用）。</summary>
    public void Add(PendingMedia media)
    {
        if (media == null)
            return;

        lock (gate)
            pending.Add(media);
    }

    /// <summary>取走当前全部条目（本轮结束时触发）。没有条目时返回空数组。</summary>
    public PendingMedia[] Drain()
    {
        lock (gate)
        {
            if (pending.Count == 0)
                return [];

            PendingMedia[] items = pending.ToArray();
            pending.Clear();
            return items;
        }
    }

    /// <summary>清空未处理的条目（插件卸载/角色切换时调用，避免媒体跑到下一个角色的上下文里）。</summary>
    public void Clear()
    {
        lock (gate)
            pending.Clear();
    }
}
