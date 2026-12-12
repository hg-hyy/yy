using Core.Helpers;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Agent.Middlewares;

/// <summary>
/// ★★ 2026-11-16(借鉴 TokenEconomizer 的 token 经济学):把 token 数折算成**钱**.
///
/// <para><b>为什么要它</b>:现在的账本只有三个数量(入 / 出 / 其中缓存命中),回答不了
/// "这次委派值不值""压缩省了多少""哪个 Provider 段最贵"——这三问的答案都是金额,
/// 而输入与输出的单价通常差 4 倍,按 token 总数比较会得出相反的结论.</para>
///
/// <para><b>★★★ 刻意不按 cached_tokens 折省钱</b>:2026-11-15 实测,端点自报
/// <c>cached_tokens=13,824</c> 而官方账单里"缓存Token数"全是 0,费用按全价计.
/// 拿自报字段算"省了多少"会得到一个与账单打架的数——那比不算更糟.所以:
/// 主口径 = 入×入价 + 出×出价;缓存只在 <see cref="CacheDiscountMicros"/> 里给一个
/// **明确标注"仅供参考"**的假设值.</para>
///
/// <para><b>价格是会过期的数据,不是逻辑</b>:默认表只是量级参考(用于相对归因);
/// 要精确对账就在 <c>logs/model-prices.txt</c> 里按 <c>模型前缀=入价,出价,缓存价</c> 覆盖,
/// 进程内只读一次.未知模型回落到默认表并标 <c>*</c>——宁可标"猜的",也不假装知道.</para>
/// </summary>
internal static class ModelPricing
{
    /// <summary>¥ / 百万 token.金额用"微元"(1e-6 元)整数累加,避免 double 末位漂移.</summary>
    public readonly record struct Price(double InputPerMillion, double OutputPerMillion,
        double CachedInputPerMillion, bool IsKnown)
    {
        /// <summary>把一次用量折成微元.★ 公式化简后就是 <c>tokens × 单价</c>:
        /// tokens × (¥/1e6 tokens) × 1e6 微元 = tokens × 单价.</summary>
        public long Micros(long input, long output)
            => (long)Math.Round(Math.Max(0, input) * InputPerMillion
                                + Math.Max(0, output) * OutputPerMillion,
                MidpointRounding.AwayFromZero);

        /// <summary>假设"自报的 cached 真按缓存价计费"能省多少微元.**不是账单口径**.</summary>
        public long CacheDiscountMicros(long input, long cached)
        {
            var hit = Math.Min(Math.Max(0, cached), Math.Max(0, input));
            var delta = Math.Max(0, InputPerMillion - CachedInputPerMillion);
            return (long)Math.Round(hit * delta, MidpointRounding.AwayFromZero);
        }
    }

    /// <summary>
    /// 默认表:(模型前缀, 入价, 出价, 缓存入价).**顺序即优先级,长的前缀写前面**.
    /// 数字是量级参考(2026-11 公开价),不是财务口径——要精确请用覆盖文件.
    /// </summary>
    private static readonly (string Prefix, double In, double Out, double Cached)[] Defaults =
    [
        ("deepseek-reasoner", 4.0, 16.0, 1.0),
        ("deepseek-chat", 2.0, 8.0, 0.5),
        ("deepseek", 2.0, 8.0, 0.5),
        ("glm-4.6", 4.0, 16.0, 1.0),
        ("glm-4.5", 4.0, 16.0, 1.0),
        ("glm", 4.0, 16.0, 1.0),
        ("qwen", 2.0, 6.0, 0.5),
        ("gpt-4o-mini", 1.1, 4.4, 0.55),
        ("gpt-4o", 18.0, 72.0, 9.0),
        ("gpt", 18.0, 72.0, 9.0),
        ("claude", 22.0, 108.0, 11.0),
    ];

    /// <summary>未知模型的兜底(量级取中档).<c>IsKnown=false</c> ⇒ 界面上带 <c>*</c>.</summary>
    private static readonly Price Fallback = new(3.0, 12.0, 0.8, false);

    private static Lazy<Dictionary<string, (double In, double Out, double Cached)>> _overrides =
        new(LoadOverrides, isThreadSafe: true);

    private static string? _overridePathForTests;

    /// <summary>测试用:把覆盖文件指到临时路径(并在下次读取时重载).传 null 复位.</summary>
    internal static void SetOverridePathForTests(string? path)
    {
        _overridePathForTests = path;
        _overrides = new Lazy<Dictionary<string, (double In, double Out, double Cached)>>(LoadOverrides, isThreadSafe: true);
    }

    /// <summary>覆盖文件:<c>&lt;logs&gt;/model-prices.txt</c>,每行 <c>模型前缀=入,出,缓存</c>.</summary>
    private static string OverridePath
        => _overridePathForTests
           ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "model-prices.txt");

    /// <summary>取单价.模型名做去空 + 子串匹配(端点常带 <c>xxx/deepseek-chat</c> 前缀).</summary>
    public static Price For(string? model)
    {
        var name = (model ?? "").Trim().ToLowerInvariant();
        if (name.Length == 0) return Fallback;

        foreach (var (prefix, inP, outP, cachedP) in Enumerate())
            if (name.Contains(prefix, StringComparison.Ordinal))
                return new Price(inP, outP, cachedP, IsKnown: true);

        return Fallback;
    }

    /// <summary>覆盖优先,默认其次——顺序稳定,测试可预期.</summary>
    private static IEnumerable<(string Prefix, double In, double Out, double Cached)> Enumerate()
    {
        Dictionary<string, (double In, double Out, double Cached)> overrides;
        try { overrides = _overrides.Value; } catch { overrides = []; }

        // ★★★ 2026-11-17:**长前缀先试**.`For` 用 `Contains` 匹配,短前缀会抢先命中:
        //   用户同时写了 `glm=1,2` 与 `glm-4.6=3,4` 时,按字典序 `glm` 排在前面 ⇒
        //   glm-4.6 永远用不到自己那行(注释承诺"长的前缀写前面",实现却是字母序).
        foreach (var kv in overrides.OrderByDescending(k => k.Key.Length)
                                    .ThenBy(k => k.Key, StringComparer.Ordinal))
            yield return (kv.Key, kv.Value.In, kv.Value.Out, kv.Value.Cached);

        foreach (var row in Defaults) yield return row;
    }

    private static Dictionary<string, (double In, double Out, double Cached)> LoadOverrides()
    {
        var map = new Dictionary<string, (double, double, double)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = OverridePath;
            if (!File.Exists(path)) return map;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim().ToLowerInvariant();
                var parts = line[(eq + 1)..].Split(',', StringSplitOptions.TrimEntries);
                if (key.Length == 0 || parts.Length < 2) continue;

                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var inP)) continue;
                if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var outP)) continue;
                double cachedP = inP;
                if (parts.Length >= 3 &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var c)) cachedP = c;

                if (inP < 0 || outP < 0 || cachedP < 0) continue;
                map[key] = (inP, outP, cachedP);
            }
        }
        catch { /* 覆盖文件坏了就只用默认表:这是旁路数据,绝不能影响计价之外的东西 */ }

        return map;
    }

    /// <summary>
    /// 微元 → 便于阅读的人民币文本.★ 阈值取 1 元而不是 0.01:
    /// 单轮对话通常只有几分钱,按两位小数会全部显示成 <c>¥0.03</c>,看不出压缩前后的差别.
    /// </summary>
    public static string FormatYuan(long micros)
    {
        var yuan = micros / 1_000_000.0;
        return yuan >= 1 ? $"¥{yuan:0.00}" : $"¥{yuan:0.0000}";
    }
}
