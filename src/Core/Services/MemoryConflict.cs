namespace Core.Services;

/// <summary>
/// 工作记忆的冲突判定（2026-12-11，Hindsight 冲突四型的保守版）。
///
/// <para><b>为什么需要</b>：现在 <c>WorkingMemoryService.Append</c> 只合并**完全相同**的文本。
/// "登录超时已修复" 和 "登录仍超时" 会作为两条并存，模型只能猜哪条新 —— 这是静默错误。
/// Hindsight 把这种情况判为 <c>changes</c>：新结论取代旧结论，按 <c>mentioned_at</c> 判新旧。</para>
///
/// <para><b>为什么保守</b>：误判的代价是把两条独立事实合并（丢信息），漏判的代价只是多留一条。
/// 所以只在"同主题 + 结论明确相反"时才判冲突，宁可漏不可误。不做 LLM 裁决（Hindsight
/// 的实体解析也不用 LLM，桌面端更没有那个预算）。</para>
/// </summary>
public static class MemoryConflict
{
    /// <summary>
    /// 显式结束宣告：出现即判 <c>ended</c>。
    /// <para>★ 不含"已修复/已解决"—— 它们通常带着主题结论（"登录已修复"），
    /// 语义是**取代**旧的"仍失败"，应走 <c>changes</c> 而不是仅仅标记结束。
    /// 只有"不再适用/已废弃"这类**不提供新结论**的才判 ended。</para>
    /// </summary>
    private static readonly string[] EndMarkers =
        ["已结束", "不再适用", "已废弃", "已取消", "问题关闭", "已作废"];

    /// <summary>
    /// 对抗词对：同一主题下出现互斥结论才算 <c>changes</c>。
    /// <para>每对的两个词必须**都出现**（分别在两条文本里）才算冲突；只出现一个不算。</para>
    /// </summary>
    private static readonly (string A, string B)[] Opposites =
    [
        ("已修复", "仍失败"), ("已修复", "仍超时"), ("已修复", "仍存在"),
        ("已解决", "仍存在"), ("已解决", "仍失败"),
        ("成功", "失败"), ("通过", "不通过"), ("可用", "不可用"),
        ("支持", "不支持"), ("启用", "未启用"), ("有", "无"),
        ("正常", "异常"), ("是", "不是"), ("可以", "不可以"),
    ];

    /// <summary>判定一条新记忆相对旧记忆的关系。</summary>
    public static ConflictKind Classify(string newText, string oldText)
    {
        var n = Normalize(newText);
        var o = Normalize(oldText);
        if (n.Length == 0 || o.Length == 0) return ConflictKind.Unrelated;

        // 完全相同由 Append 的 Proof++ 路径处理，这里不重复
        if (n == o) return ConflictKind.Repeats;

        if (HasEndMarker(n)) return ConflictKind.Ends;

        // 同主题才可能冲突：用对抗词命中 + bigram 相似度双条件
        if (!SameTopic(n, o)) return ConflictKind.Unrelated;
        if (HasOppositePair(n, o)) return ConflictKind.Changes;

        return ConflictKind.Unrelated;
    }

    /// <summary>新文本是否显式声明"这件事结束了"。</summary>
    public static bool HasEndMarker(string text)
        => EndMarkers.Any(m => text.Contains(m, StringComparison.Ordinal));

    /// <summary>
    /// 同主题：中文 bigram 有 **≥2 个共同片段**，或 Jaccard ≥ 0.5。
    /// <para>★ 不能用单一阈值 0.6：短中文句（"登录超时已修复" vs "登录仍超时"）
    /// 去词后 bigram 只有 3~4 个，Jaccard 天然低，会把真冲突漏掉。
    /// 两条独立规则兼顾短句（共同片段）与长句（比例）。</para>
    /// <para>必须**不去**对抗词就算：去了之后"登录超时已修复"只剩"登录超时"、
    /// "登录仍超时"只剩"登录仍"，反而判不出同主题。</para>
    /// </summary>
    internal static bool SameTopic(string a, string b)
    {
        var ta = TopicTokens(a);
        var tb = TopicTokens(b);
        if (ta.Count == 0 || tb.Count == 0) return false;

        var intersection = ta.Intersect(tb, StringComparer.Ordinal).Count();
        if (intersection >= 2) return true;

        var union = ta.Union(tb, StringComparer.Ordinal).Count();
        return union > 0 && (double)intersection / union >= 0.5;
    }

    private static HashSet<string> TopicTokens(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var clean = new System.Text.StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) clean.Append(char.ToLowerInvariant(c));
            else clean.Append(' ');
        }
        var parts = clean.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        foreach (var p in parts)
        {
            if (p.Length > 1 && p.All(char.IsAsciiLetterOrDigit))
            {
                set.Add(p);                       // 西文整词
                continue;
            }
            for (int i = 0; i + 1 < p.Length; i++) set.Add(p[i..(i + 2)]);   // 中文 bigram
            if (p.Length == 1) set.Add(p);
        }
        return set;
    }

    private static string StripOpposites(string text)
    {
        foreach (var (a, b) in Opposites)
            text = text.Replace(a, "").Replace(b, "");
        return text;
    }

    private static bool HasOppositePair(string a, string b)
        => Opposites.Any(p =>
            (a.Contains(p.A, StringComparison.Ordinal) && b.Contains(p.B, StringComparison.Ordinal))
            || (a.Contains(p.B, StringComparison.Ordinal) && b.Contains(p.A, StringComparison.Ordinal)));

    private static string Normalize(string s)
        => string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
}

/// <summary>Hindsight 四型（本实现只产出其中三型 + unrelated）。</summary>
public enum ConflictKind
{
    Unrelated,
    Repeats,
    Changes,
    Ends,
}
