using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Alife.Plugin.LanguageModelRouter;

/// <summary>
/// 「命令没被识别」的原文留存。
/// 框架/官方插件的消息外壳（时间戳、[源(...)]、来源标签、追加提示词…）一直在变，
/// 与其等用户反馈再猜，不如把没识别出来的原文留一份，面板里直接看，按数据补规则或改判定。
/// 只保留最近若干条，文件固定大小，不会无限增长。
/// </summary>
public static class CommandMissLog
{
    const int MaxEntries = 20;
    const int MaxBytes = 128 * 1024;
    const int MaxMessageLength = 4000;

    static readonly object Gate = new();

    /// <summary>日志文件路径（面板里提示用户；解析不到 Alife 目录时落在系统临时目录）。</summary>
    public static string FilePath => Path.Combine(ResolveDirectory(), "lmr-command-miss.log");

    /// <summary>记录一条"出现命令字样但未被识别"的原始消息。</summary>
    public static void Append(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        string text = message.Length <= MaxMessageLength ? message : message[..MaxMessageLength] + "…";

        try
        {
            lock (Gate)
            {
                List<string> entries = ReadEntries();
                StringBuilder sb = new();
                sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] 未识别的命令消息:\n");
                sb.Append(text.Replace("\r", "")).Append("\n----\n");
                entries.Add(sb.ToString());

                if (entries.Count > MaxEntries)
                    entries.RemoveRange(0, entries.Count - MaxEntries);

                string content = string.Concat(entries);
                if (content.Length > MaxBytes)
                    content = content[^MaxBytes..];

                File.WriteAllText(FilePath, content, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 写不进去不影响命令功能
        }
    }

    /// <summary>读取最近若干条（面板展示用）。没有记录时返回空字符串。</summary>
    public static string ReadRecent(int maxEntries = 6)
    {
        try
        {
            lock (Gate)
            {
                List<string> entries = ReadEntries();
                int skip = Math.Max(0, entries.Count - Math.Max(1, maxEntries));
                StringBuilder sb = new();
                for (int i = skip; i < entries.Count; i++)
                    sb.Append(entries[i]);
                return sb.ToString().Trim();
            }
        }
        catch
        {
            return "";
        }
    }

    static List<string> ReadEntries()
    {
        List<string> entries = new();
        try
        {
            if (File.Exists(FilePath) == false)
                return entries;

            string all = File.ReadAllText(FilePath);
            foreach (string part in all.Split(new[] { "\n----\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0)
                    entries.Add(trimmed + "\n----\n");
            }
        }
        catch
        {
            // 读取失败按"没有记录"处理
        }

        return entries;
    }

    /// <summary>优先落到 Alife 自己的 Temp（与 alife.log 同目录，用户好找），否则用系统临时目录。</summary>
    static string ResolveDirectory()
    {
        try
        {
            DirectoryInfo? baseDir = new(AppContext.BaseDirectory);
            DirectoryInfo? root = baseDir.Parent;
            if (root != null)
            {
                string temp = Path.Combine(root.FullName, "Temp");
                if (Directory.Exists(temp))
                    return temp;
            }
        }
        catch
        {
            // 忽略，退回临时目录
        }

        return Path.GetTempPath();
    }
}
