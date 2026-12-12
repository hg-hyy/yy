using System.Text.Json;
using Core.Models;

namespace Core.Services;

/// <summary>基线里的一条：某个页面上次的实测值。只留能判"变慢"的三个数。</summary>
public sealed class PerfBaselineEntry
{
    public long LoadMs { get; set; }
    public double LcpMs { get; set; }
    public double Cls { get; set; }
    public double TbtMs { get; set; }
}

/// <summary>一台产品/版本/网络档对应的一份基线文件。</summary>
public sealed class PerfBaselineFile
{
    public string Product { get; set; } = "";
    public string Version { get; set; } = "";
    public string NetworkProfile { get; set; } = "off";
    public int ThresholdMs { get; set; }
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public Dictionary<string, PerfBaselineEntry> Entries { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>一条回归：同名页面同一指标比上次慢了超过阈值。</summary>
public sealed class PerfRegression
{
    public string Name { get; set; } = "";
    public string Metric { get; set; } = "";
    public double Previous { get; set; }
    public double Current { get; set; }

    public double DeltaPercent => Previous <= 0 ? 0 : (Current - Previous) / Previous * 100;

    public string Text()
        => Metric == "LCP"
            ? $"{Name}  LCP {Previous:F0}ms → {Current:F0}ms  (+{DeltaPercent:F0}%)"
            : $"{Name}  {Previous:F0}ms → {Current:F0}ms  (+{DeltaPercent:F0}%)";
}

/// <summary>
/// 性能基线：把每次跑的逐页结果落盘，下一次跑完**自动比**，只报"变慢超过 10%"的。
///
/// <para><b>没有它的话</b>：<c>LoadTimeMs</c> 只能告诉你"哪几页慢"，答不了"比上次慢了多少"。
/// 而回归判断恰恰是性能测试最常被问的那一句——没有基线，每次都得人肉翻上次的报告。</para>
///
/// <para><b>为什么按 产品+版本+网络档 分文件</b>：跨版本比没有意义（功能本身变了），
/// 跨网络档比更没意义（限速不同，时长必然不同）。宁可"没基线"，也不要"错的基线"。</para>
/// </summary>
public static class PerfBaselineStore
{
    /// <summary>超过这个比例才算回归。10% 是常见噪声上界（同机同版本复跑的波动远小于它）。</summary>
    public const double RegressionRatio = 1.10;

    /// <summary>绝对增量下限（ms）：60→66ms 也算 +10%，但那是噪声，不该报。</summary>
    public const double MinDeltaMs = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Root =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "perf", "baseline");

    /// <summary>基线文件路径。<paramref name="root"/> 只给测试用（默认真实根目录）。</summary>
    public static string PathOf(string product, string version, string profile, string? root = null)
        => Path.Combine(root ?? Root, $"{Safe(product)}_{Safe(version)}_{Safe(profile)}.json");

    public static PerfBaselineFile? Load(string product, string version, string profile, string? root = null)
    {
        try
        {
            var path = PathOf(product, version, profile, root);
            if (!File.Exists(path)) return null;

            var file = JsonSerializer.Deserialize<PerfBaselineFile>(File.ReadAllText(path), JsonOptions);
            if (file is null) return null;

            // 反序列化后的字典丢了 Ordinal 比较器，重挂一次（页面名含全角/大小写差异时很关键）
            file.Entries = new Dictionary<string, PerfBaselineEntry>(
                file.Entries ?? new(), StringComparer.Ordinal);
            return file;
        }
        catch
        {
            // 基线坏了只影响"能不能比"，绝不能拦住本次结果——当没有基线继续
            return null;
        }
    }

    public static bool Save(PerfBaselineFile file, string? root = null)
    {
        if (file is null) return false;

        try
        {
            var path = PathOf(file.Product, file.Version, file.NetworkProfile, root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // 原子写：半截 JSON 在 Load 侧会被当成"没有基线"，静默丢历史
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, JsonOptions));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>由一次运行结果构造基线（出错页不写进基线：它的时长没有意义）。</summary>
    public static PerfBaselineFile FromResult(
        PerformanceTestResult result, string product, string version, string profile, int thresholdMs)
    {
        var file = new PerfBaselineFile
        {
            Product = product ?? "",
            Version = version ?? "",
            NetworkProfile = NormalizeProfile(profile),
            ThresholdMs = thresholdMs,
            SavedAt = DateTime.Now,
        };

        foreach (var r in result?.Records ?? new List<PerformanceRecord>())
        {
            if (r.Status == PerformanceStatus.Error) continue;
            if (string.IsNullOrWhiteSpace(r.MenuName)) continue;

            file.Entries[r.MenuName] = new PerfBaselineEntry
            {
                LoadMs = r.LoadTimeMs,
                LcpMs = r.Vitals?.LcpMs ?? 0,
                Cls = r.Vitals?.Cls ?? 0,
                TbtMs = r.Vitals?.TbtMs ?? 0,
            };
        }

        return file;
    }

    /// <summary>
    /// 与基线对比，返回回归清单（按超出比例降序）。
    /// <para>只比 <c>LoadMs</c> 与 <c>LCP</c>：CLS/TBT 的绝对值小、噪声大，用来做 10% 判据会天天报警。</para>
    /// </summary>
    public static List<PerfRegression> Compare(
        PerfBaselineFile? baseline, IEnumerable<PerformanceRecord> current)
    {
        var list = new List<PerfRegression>();
        if (baseline is null || current is null) return list;

        foreach (var r in current)
        {
            if (r.Status == PerformanceStatus.Error || string.IsNullOrWhiteSpace(r.MenuName)) continue;
            if (!baseline.Entries.TryGetValue(r.MenuName, out var old) || old is null) continue;

            if (IsRegression(old.LoadMs, r.LoadTimeMs, out var loadDelta))
                list.Add(new PerfRegression
                {
                    Name = r.MenuName,
                    Metric = "加载",
                    Previous = old.LoadMs,
                    Current = r.LoadTimeMs,
                });

            double lcp = r.Vitals?.LcpMs ?? 0;
            // LCP 为 0 = 没采到，不能当成"变快了"，更不能参与回归判定
            if (lcp > 0 && old.LcpMs > 0 && IsRegression(old.LcpMs, lcp, out _))
                list.Add(new PerfRegression
                {
                    Name = r.MenuName,
                    Metric = "LCP",
                    Previous = old.LcpMs,
                    Current = lcp,
                });

            _ = loadDelta;
        }

        return list.OrderByDescending(x => x.DeltaPercent).ToList();
    }

    /// <summary>判定单个指标：比例超 10% **且** 绝对增量超 50ms。</summary>
    public static bool IsRegression(double previous, double current, out double delta)
    {
        delta = current - previous;
        if (previous <= 0 || current <= 0) return false;
        return current >= previous * RegressionRatio && delta >= MinDeltaMs;
    }

    public static string NormalizeProfile(string? profile)
        => string.IsNullOrWhiteSpace(profile) ? "off" : profile.Trim().ToLowerInvariant();

    private static string Safe(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "_";
        var chars = s.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
