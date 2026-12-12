using System.Collections.Concurrent;

namespace WeComBot.Streaming;

/// <summary>
/// "摘要 + 按需展开"的回复缓存（2026-12-11）。
///
/// <para><b>要解决什么</b>：企微手机端长回复会重叠/截断（Markdown 半截渲染），
/// 而官方 Markdown 没有折叠语法。既然不能折叠，就**默认只发短摘要**，
/// 用户回「详细」时再补发全文 —— 把长内容从"默认刷屏"变成"按需展开"。</para>
///
/// <para><b>为什么缓存而不重新问模型</b>：重新问会得到不一致的答案（模型有随机性），
/// 而且贵。全文是上一次刚生成的，缓存它最可靠。</para>
///
/// <para><b>为什么按会话隔离</b>：两个群同时聊天，A 群回「详细」不能展开 B 群的上次回复。
/// key 用 Gateway 的 session key（已含 tenant 与群/人）。</para>
///
/// <para><b>TTL + 容量上限</b>：缓存是"刚才那轮"的便利，不是知识库。过期或超量就丢 ——
/// 用户翻到很久以前的「详细」时，提示"没有可展开的回复"比展开一段过期内容更诚实。</para>
/// </summary>
public sealed class ReplyDigestStore
{
    private sealed record Entry(string FullText, DateTimeOffset At);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>缓存有效期。10 分钟足够"看完摘要再追问"，又不会把旧回复当当前的。</summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>最多缓存多少个会话。超了按最旧的丢，防止群多时内存无限涨。</summary>
    public int MaxEntries { get; init; } = 200;

    /// <summary>摘要最多取几行。3 行是手机端一屏能读完的长度。</summary>
    public int DigestLines { get; init; } = 3;

    /// <summary>超过这个字数的回复才做摘要；短回复直接全文发，不必多一次交互。</summary>
    public int DigestThreshold { get; init; } = 300;

    /// <summary>摘要里单行最长多少字。★ 单行长回复（如一段 400 字不换行的输出）
    /// 必须也截，否则"取前 N 行"等于把全文原样发出去，摘要形同虚设。</summary>
    public int MaxDigestLineChars { get; init; } = 120;

    /// <summary>触发词（大小写不敏感、去空白后精确匹配）。</summary>
    public static readonly string[] DetailTriggers =
        ["详细", "展开", "全文", "detail", "full", "more", "展开全文"];

    /// <summary>是不是"请求展开"的消息。</summary>
    public static bool IsDetailRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = text.Trim().TrimEnd('。', '！', '?', '？', '~').ToLowerInvariant();
        return DetailTriggers.Contains(clean, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 为一次回复生成"发出去的内容"并缓存全文。
    /// <returns>（发出去的内容, 是否做了摘要）。短回复原文返回、不缓存。</returns>
    /// </summary>
    public (string ToSend, bool Digested) Prepare(string sessionKey, string fullText, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return (fullText, false);

        // 短回复：直接发，也不占缓存
        if (fullText.Length <= DigestThreshold)
        {
            _entries.TryRemove(sessionKey, out _);   // 上次的长回复已失效，别留着误展开
            return (fullText, false);
        }

        _entries[sessionKey] = new Entry(fullText, now);
        Trim(now);
        return (Digest(fullText, DigestLines, MaxDigestLineChars) + "\n\n回复「详细」展开完整内容。", true);
    }

    /// <summary>取出该会话最近一次可展开的全文；没有/过期返回 null。</summary>
    public string? TakeFull(string sessionKey, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(sessionKey, out var entry)) return null;
        if (now - entry.At > Ttl || entry.At - now > TimeSpan.FromMinutes(1))
        {
            _entries.TryRemove(sessionKey, out _);
            return null;
        }
        return entry.FullText;
    }

    /// <summary>取前几行当摘要：跳过空行与纯 Markdown 结构行，保留正文/编号。</summary>
    public static string Digest(string text, int maxLines, int maxLineChars = 120)
    {
        var lines = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line && lines.Count < maxLines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            // 代码块围栏/表格分隔线/标题井号不适合放在摘要里
            if (trimmed.StartsWith("```", StringComparison.Ordinal)) continue;
            if (trimmed.All(c => c is '-' or '|' or ' ')) continue;
            if (trimmed.StartsWith("#", StringComparison.Ordinal))
                trimmed = trimmed.TrimStart('#').TrimStart();
            if (trimmed.Length == 0) continue;
            // ★ 单行太长也要截 —— 否则一段不换行的长输出会让"取前 3 行"等于发全文
            if (trimmed.Length > maxLineChars)
                trimmed = trimmed[..maxLineChars] + "…";
            lines.Add(trimmed);
        }
        return string.Join("\n", lines);
    }

    private void Trim(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
            if (now - entry.At > Ttl || entry.At - now > TimeSpan.FromMinutes(1))
                _entries.TryRemove(key, out _);

        while (_entries.Count > MaxEntries)
        {
            var oldest = _entries.MinBy(kv => kv.Value.At.Ticks);
            if (oldest.Key is null) break;
            _entries.TryRemove(oldest.Key, out _);
        }
    }
}
