namespace Core.Services;

/// <summary>
/// 检索/注入排序的三个正交增益（2026-12-11，Hindsight v1.3.2 search/reranking.py）。
///
/// <para><b>公式</b>（原文 201-206 行）：</para>
/// <code>
/// recency_boost     = 1 + recency_alpha     * (recency     - 0.5)   # ±10%
/// temporal_boost    = 1 + temporal_alpha    * (temporal    - 0.5)   # ±10%
/// proof_count_boost = 1 + proof_count_alpha * (proof_norm  - 0.5)   # ±5%
/// combined_score    = base * recency_boost * temporal_boost * proof_count_boost
/// </code>
///
/// <para><b>为什么乘法不是加法</b>：增益要相对基础相关度成比例，否则一个高分项被时间
/// 加 0.1 和一个低分项被加 0.1 的效果完全不同，跨模型/跨打分口径不可比。</para>
///
/// <para><b>为什么信号都是 0..1 且 0.5 中性</b>：缺失的信号取 0.5 ⇒ boost 正好 1.0，
/// 退化成不加。这让我们能在只有部分元数据的条目上安全启用（比如 RAG 段落没有时间）。</para>
///
/// <para><b>当前接入</b>：工作记忆注入（有 MentionedAt + Proof）。RAG 段落目前只有
/// Source/Text/Section/Score，没有时间与证据数 —— 不编造信号，留接口等索引补元数据。</para>
/// </summary>
public static class RelevanceBoost
{
    public const double RecencyAlpha = 0.2;
    public const double TemporalAlpha = 0.2;
    public const double ProofAlpha = 0.1;

    /// <summary>中性信号：缺失时用，使对应 boost 恒为 1。</summary>
    public const double Neutral = 0.5;

    /// <summary>三因子一起乘。任一信号传 null 即按中性处理。</summary>
    public static double Apply(
        double baseScore,
        double? recency = null,
        double? temporal = null,
        double? proof = null)
    {
        var r = 1 + RecencyAlpha * ((recency ?? Neutral) - Neutral);
        var t = 1 + TemporalAlpha * ((temporal ?? Neutral) - Neutral);
        var p = 1 + ProofAlpha * ((proof ?? Neutral) - Neutral);
        return baseScore * r * t * p;
    }

    /// <summary>
    /// 时间新鲜度：线性衰减到 0.1 下限（Hindsight 默认 linear/365 天）。
    /// <para>未来时间（时钟偏差）钳到 1.0，不惩罚。</para>
    /// </summary>
    public static double Recency(DateTime at, DateTime now, double windowDays = 365)
    {
        var days = (now - at).TotalDays;
        if (days <= 0) return 1.0;
        if (windowDays <= 0) windowDays = 365;
        return Math.Max(0.1, Math.Min(1.0, 1.0 - days / windowDays));
    }

    /// <summary>
    /// 证据数 → 0..1 的对数曲线（Hindsight：proof=1 → 0.5 中性，proof≥150 → 1.0）。
    /// <para>增益上限只有 ±5%，别让一条被刷了一百次的结论压过所有新事实。</para>
    /// </summary>
    public static double Proof(int proof)
    {
        if (proof <= 1) return Neutral;
        var normalized = Math.Log(Math.Max(1, proof)) / Math.Log(150);
        return Math.Min(1.0, Neutral + normalized * Neutral);
    }
}
