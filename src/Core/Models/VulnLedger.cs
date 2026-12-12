using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Core.Models;

/// <summary>
/// **漏洞台账的判据**（2026-11-19，口径对齐 test_daily_report 的 `dedup_key` + `sec_vuln_states`）。
///
/// <para><b>要回答的问题</b>：这次扫出来的漏洞，哪些是新的、哪些修好了、哪些还在。
/// 没有这一层，报告每次都只是一张"当前快照"，没人能说"上周那 7 个高危修了几个"。</para>
///
/// <para><b>去重键不含主机</b>：同一个漏洞在 5 台机器上应当算 1 条（并出"哪几台有"）。
/// 含主机就会变成 5 条，数字随机器台数膨胀，修一台只降 1 —— 那是"看起来干了活"。</para>
///
/// <para><b>但比对范围必须按资产划</b>：只扫了 A 机就把 B 机的漏洞标成"已修复"，
/// 比不做更糟。所以台账按 scope（目标名）分文件，跨 scope 不互相判定。</para>
/// </summary>
public static class VulnLedger
{
    private static readonly Regex Ws = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// 计算去重键：`名称 + 等级 + 首个CVE + 端口/路径定位`（**不含主机**）。
    /// <para>名称空时退回描述前 120 字：nmap/NVT 有相当一部分条目只有描述没有标题，
    /// 用等级兜底会把"弱证书"和"开放端口"挤成一条，数字凭空变少。</para>
    /// </summary>
    public static string DedupKey(GvmNvtResult r)
    {
        string name = (r.NvtName ?? "").Trim();
        if (name.Length == 0)
            name = Ws.Replace(r.Description ?? "", " ").Trim();

        if (name.Length > 120) name = name[..120];
        if (name.Length == 0) name = r.Severity.ToString();

        string cve = (r.CveIds ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
                                     .FirstOrDefault()?.Trim().ToUpperInvariant() ?? "";

        // 端口型给端口；没有端口就给 severity 档（"没有端口的通配条目"不能全都挤成一条）
        string locator = (r.Port ?? "").Trim().ToLowerInvariant();
        if (locator.Length == 0) locator = $"sev{(int)r.Severity}";

        string raw = string.Join("|", new[]
        {
            name.ToLowerInvariant(),
            r.Severity.ToString().ToLowerInvariant(),
            cve,
            locator,
        });

        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    /// <summary>
    /// 与上一轮比对。返回三个集合，**互不重叠**（拆开写清楚，避免"新增+已修复+仍存在 ≠ 总数"）。
    /// </summary>
    public static (List<VulnLedgerEntry> New, List<VulnLedgerEntry> StillOpen, List<VulnLedgerEntry> Fixed)
        Compare(IEnumerable<GvmNvtResult> current, IEnumerable<VulnLedgerEntry> previous, DateTime now)
    {
        var prevOpen = (previous ?? [])
            .Where(e => e.Status == VulnLedgerStatus.Open)
            .GroupBy(e => e.DedupKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new List<VulnLedgerEntry>();
        var still = new List<VulnLedgerEntry>();

        foreach (var r in current ?? [])
        {
            string key = DedupKey(r);
            if (!seen.Add(key)) continue;          // 同一漏洞在多台机器上只记一条

            if (prevOpen.TryGetValue(key, out var old))
            {
                old.Status = VulnLedgerStatus.Open;
                old.LastSeen = now;
                old.Hosts = MergeHosts(old.Hosts, r.Host);
                still.Add(old);
            }
            else
            {
                added.Add(new VulnLedgerEntry
                {
                    DedupKey = key,
                    Name = r.NvtName,
                    Severity = r.Severity.ToString(),
                    Cve = r.CveIds,
                    Port = r.Port,
                    Hosts = string.IsNullOrWhiteSpace(r.Host) ? "" : r.Host,
                    FirstSeen = now,
                    LastSeen = now,
                    Status = VulnLedgerStatus.Open,
                });
            }
        }

        // 上一轮 open、这一轮没出现的 = 已修复。
        // ★ 只在"本次确实扫到了内容"时才这么判：一份空报告（扫描失败/未完成）会把整批标成已修复，
        //   那是"凭空修完"——所以调用方必须先确认报告里有扫描范围（ScannedHosts 非空）。
        var fixedUp = prevOpen.Values
            .Where(e => !seen.Contains(e.DedupKey))
            .ToList();

        foreach (var e in fixedUp)
        {
            e.Status = VulnLedgerStatus.Fixed;
            e.FixedAt = now;
        }

        return (added, still, fixedUp);
    }

    private static string MergeHosts(string? oldHosts, string? host)
    {
        var set = (oldHosts ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(h => h.Trim())
            .Where(h => h.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(host)) set.Add(host.Trim());
        return string.Join(", ", set.OrderBy(h => h, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 把比对结果并回台账（已修复的保留历史，不删 —— "哪天修的"必须留得住）。
    /// </summary>
    public static List<VulnLedgerEntry> Merge(
        IEnumerable<VulnLedgerEntry> previous,
        (List<VulnLedgerEntry> New, List<VulnLedgerEntry> StillOpen, List<VulnLedgerEntry> Fixed) diff)
    {
        var map = new Dictionary<string, VulnLedgerEntry>(StringComparer.OrdinalIgnoreCase);

        // 上一轮的全部条目先占位（包含已修复的历史），本次的再覆盖
        foreach (var e in previous ?? [])
            if (e.DedupKey.Length > 0) map[e.DedupKey] = e;

        foreach (var e in diff.New.Concat(diff.StillOpen).Concat(diff.Fixed))
            map[e.DedupKey] = e;

        return map.Values
            .OrderBy(e => e.Status == VulnLedgerStatus.Open ? 0 : 1)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

public enum VulnLedgerStatus
{
    Open = 0,
    Fixed = 1,
}

/// <summary>台账里的一条漏洞（跨轮，不含"哪次扫描"，只记首末次）。</summary>
public sealed class VulnLedgerEntry
{
    public string DedupKey { get; set; } = "";
    public string Name { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Cve { get; set; } = "";
    public string Port { get; set; } = "";

    /// <summary>出现过它的主机（逗号分隔，跨轮累积）。</summary>
    public string Hosts { get; set; } = "";

    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public DateTime? FixedAt { get; set; }
    public VulnLedgerStatus Status { get; set; } = VulnLedgerStatus.Open;
}
