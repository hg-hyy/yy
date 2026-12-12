using System.Security.Cryptography;
using System.Text;
using Core.Models;
using Newtonsoft.Json;

namespace Core.Reporting;

/// <summary>
/// ★ 实机取证基线的**版本化存储**（2026-10-29）。
///
/// 为什么要有版本：
///   基线是"某一时刻的页面事实"，页面一改基线就过期。若只有一份 baseline.json，
///   就无法回答"这份用例是按哪一版实机写的""这条断言当时对不对"。
///   因此：每次采集存一版（v1、v2…），另存 current 指针；用例/方案产物里记录所用基线版本。
/// </summary>
public static class EvidenceBaselineStore
{
    /// <summary>基线目录名（放在工作区的脚本目录下）。</summary>
    public const string FolderName = "evidence";

    /// <summary>
    /// 保存一个新版本并更新 current 指针。返回保存路径与版本号。
    /// </summary>
    /// <param name="dir">基线根目录（&lt;工作区&gt;/&lt;产品&gt;/&lt;版本&gt;/evidence）。</param>
    public static (string path, int version) SaveVersioned(string dir, SutEvidenceBaseline baseline)
    {
        Directory.CreateDirectory(dir);

        int next = 1;
        foreach (var d in Directory.GetDirectories(dir, "v*"))
        {
            if (int.TryParse(d.Substring(dir.Length + 1).TrimStart('v'), out int v) && v >= next)
                next = v + 1;
        }

        baseline.Version = next;
        baseline.Hash = ComputeHash(baseline);

        string versionDir = Path.Combine(dir, $"v{next}");
        Directory.CreateDirectory(versionDir);
        string path = Path.Combine(versionDir, "baseline.json");
        File.WriteAllText(path, JsonConvert.SerializeObject(baseline, Formatting.Indented),
            new UTF8Encoding(false));

        // current 指针（同时保留一份扁平副本，便于"取当前版"的简单读取）
        File.WriteAllText(Path.Combine(dir, "current.json"),
            JsonConvert.SerializeObject(new { version = next, hash = baseline.Hash, path, collectedAt = baseline.CollectedAt }, Formatting.Indented),
            new UTF8Encoding(false));
        File.Copy(path, Path.Combine(dir, "baseline.json"), true);

        return (path, next);
    }

    /// <summary>读取当前版本基线（没有则返回 null）。</summary>
    public static SutEvidenceBaseline? LoadCurrent(string dir)
    {
        string file = Path.Combine(dir, "baseline.json");
        if (!File.Exists(file)) return null;
        try
        {
            return JsonConvert.DeserializeObject<SutEvidenceBaseline>(File.ReadAllText(file));
        }
        catch { return null; }
    }

    /// <summary>读取指定版本。</summary>
    public static SutEvidenceBaseline? LoadVersion(string dir, int version)
    {
        string file = Path.Combine(dir, $"v{version}", "baseline.json");
        if (!File.Exists(file)) return null;
        try { return JsonConvert.DeserializeObject<SutEvidenceBaseline>(File.ReadAllText(file)); }
        catch { return null; }
    }

    /// <summary>列出已存版本（新→旧）。</summary>
    public static List<(int version, DateTime at, int pages, string hash)> ListVersions(string dir)
    {
        var list = new List<(int, DateTime, int, string)>();
        if (!Directory.Exists(dir)) return list;

        foreach (var d in Directory.GetDirectories(dir, "v*"))
        {
            if (!int.TryParse(d.Substring(dir.Length + 1).TrimStart('v'), out int v)) continue;
            string file = Path.Combine(d, "baseline.json");
            if (!File.Exists(file)) continue;
            try
            {
                var b = JsonConvert.DeserializeObject<SutEvidenceBaseline>(File.ReadAllText(file));
                list.Add((v, b?.CollectedAt ?? DateTime.MinValue, b?.Pages?.Count ?? 0, b?.Hash ?? ""));
            }
            catch { }
        }

        return list.OrderByDescending(x => x.Item1).ToList();
    }

    /// <summary>内容指纹（页面文案变化即变；用来判断"基线是否过期"）。</summary>
    public static string ComputeHash(SutEvidenceBaseline baseline)
    {
        var sb = new StringBuilder();
        foreach (var p in baseline.Pages ?? new List<EvidencePage>())
            sb.Append(p.MenuPath).Append('|').Append(p.TextSnapshot).Append('\n');

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary>
    /// ★ A4：用例绑定的基线版本 vs 当前生效版本的一致性判定。
    ///
    /// 三种情况都要能区分，否则差异定性会跑偏：
    /// ① 当前没有生效基线（collected 但都没生效 / 根本没采）→ 差异只能靠人工；
    /// ② 用例混用多版基线 → 结论不可横向比较；
    /// ③ 用例绑定的版本 ≠ 当前版本 → 差异可能是**断言过期**，不是产品退化。
    /// </summary>
    public sealed class BaselineConsistency
    {
        public string CurrentVersion { get; set; } = "";
        public List<string> BoundVersions { get; } = new();
        public List<string> StaleVersions { get; } = new();
        public bool CurrentMissing => CurrentVersion.Length == 0;
        public bool IsMixed => BoundVersions.Count > 1;
        public bool AnyBound => BoundVersions.Count > 0;
        /// <summary>存在"绑定版本 != 当前版本"的用例。</summary>
        public bool HasStale => StaleVersions.Count > 0;
        /// <summary>可放行：有绑定、不混版、且全部与当前一致。</summary>
        public bool IsConsistent => AnyBound && !IsMixed && !HasStale && !CurrentMissing;

        public BaselineConsistency Of(IEnumerable<string> boundVersions, int? currentVersion)
        {
            CurrentVersion = currentVersion is > 0 ? $"v{currentVersion}" : "";
            foreach (var raw in boundVersions ?? Enumerable.Empty<string>())
            {
                string v = (raw ?? "").Trim();
                if (v.Length == 0) continue;
                if (!BoundVersions.Contains(v, StringComparer.OrdinalIgnoreCase))
                    BoundVersions.Add(v);
            }
            if (CurrentVersion.Length > 0)
            {
                foreach (var v in BoundVersions)
                    if (!string.Equals(v, CurrentVersion, StringComparison.OrdinalIgnoreCase))
                        StaleVersions.Add(v);
            }
            return this;
        }
    }

    /// <summary>判定用例绑定版本与当前基线的一致性（纯逻辑，便于单测）。</summary>
    public static BaselineConsistency Check(IEnumerable<string> boundVersions, int? currentVersion)
        => new BaselineConsistency().Of(boundVersions, currentVersion);
}

/// <summary>★ 站点适配配置的持久化（Core/Reporting 之外的通用能力，放这里方便 TestModule/Agent 共用）。</summary>
public static class SiteProfileStore
{
    public const string FileName = "site-profile.json";

    /// <summary>保存站点配置到目录（返回路径）。</summary>
    public static string Save(string dir, SiteProfile profile)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, FileName);
        File.WriteAllText(path, JsonConvert.SerializeObject(profile, Formatting.Indented),
            new UTF8Encoding(false));
        return path;
    }

    /// <summary>读取站点配置（没有则返回默认）。</summary>
    public static SiteProfile Load(string dir)
    {
        string path = Path.Combine(dir, FileName);
        if (!File.Exists(path)) return new SiteProfile();
        try
        {
            var p = JsonConvert.DeserializeObject<SiteProfile>(File.ReadAllText(path));
            return p ?? new SiteProfile();
        }
        catch { return new SiteProfile(); }
    }
}
