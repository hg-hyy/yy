namespace Core.Services;

/// <summary>一类上下文占用的估算结果（2026-12-08）。</summary>
public sealed record ContextUsageItem(string Key, string Label, long Tokens, double Ratio);

/// <summary>上下文用量快照（估算）。</summary>
public sealed record ContextUsageSnapshot(
    int CapacityTokens,
    long UsedTokens,
    double Ratio,
    IReadOnlyList<ContextUsageItem> Items,
    string Note);

/// <summary>
/// 上下文用量**快速估算**（2026-12-08，UI 面板用）。
///
/// <para><b>为什么是估算不是精确</b>：精确计数要在每个 ContextProvider / 工具装配处插桩，
/// 改动面大且会拖慢每轮请求。这里用统一的"字符数 ÷ 系数"折算，
/// 中文按 1 token/字、ASCII 按 4 字符/token 的混合规则 —— 数字用于**看趋势**，
/// 不用于判定是否溢出（溢出判定仍在 <c>AiModelLimits</c> 与模型的真实报错）。</para>
///
/// <para><b>为什么单独抽成纯函数</b>：端点只是"把五个字符串拼起来"，
/// 真正的判据（零分母、超容量、百分比）必须能单测。</para>
/// </summary>
public static class ContextUsageEstimator
{
    /// <summary>ASCII 每 4 个字符约 1 token；非 ASCII（中/日/韩）按 1 字符约 1 token 估。</summary>
    public static long EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        long ascii = 0, nonAscii = 0;
        foreach (var c in text)
        {
            if (c <= 0x7F) ascii++;
            else nonAscii++;
        }

        return (long)Math.Ceiling(ascii / 4.0) + nonAscii;
    }

    /// <summary>
    /// 汇总五类文本。空文本也算一项（Tokens=0），UI 才能画出完整的图例。
    /// <paramref name="labels"/> 缺失时用 key 本身。
    /// </summary>
    public static ContextUsageSnapshot Build(
        int capacityTokens,
        IEnumerable<(string Key, string? Text)> parts,
        IReadOnlyDictionary<string, string>? labels = null)
    {
        var cap = Math.Max(1, capacityTokens);
        var items = new List<ContextUsageItem>();
        long used = 0;

        foreach (var (key, text) in parts ?? [])
        {
            var tokens = EstimateTokens(text);
            used += tokens;
            items.Add(new ContextUsageItem(
                Key: key,
                Label: labels is not null && labels.TryGetValue(key, out var label) ? label : key,
                Tokens: tokens,
                Ratio: tokens == 0 ? 0 : (double)tokens / cap));
        }

        return new ContextUsageSnapshot(
            CapacityTokens: cap,
            UsedTokens: used,
            Ratio: used == 0 ? 0 : (double)used / cap,
            Items: items,
            Note: "估算值：中文按 1 token/字、ASCII 按 4 字符/token 折算；仅用于观察趋势，不判定溢出");
    }
}
