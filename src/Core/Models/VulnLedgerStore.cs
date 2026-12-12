using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Models;

/// <summary>
/// 漏洞台账的落盘（2026-11-19）。
///
/// <para><b>按 scope 分文件</b>（一个扫描目标一个文件）：只扫了 A 机却把 B 机的漏洞标成
/// "已修复"，是最容易被当成"干了活"的错误 —— 比不做糟得多。scope 用目标名 + 目标 ID 派生，
/// 换名字但同 ID 仍算同一个资产。</para>
///
/// <para><b>原子写</b>：`tmp + File.Move(overwrite)`。写一半损坏的后果是"整批漏洞重新变成新增"，
/// 而人看到的只是"漏洞数突然变多"。</para>
/// </summary>
public sealed class VulnLedgerStore
{
    /// <summary>测试用：改掉落盘目录。</summary>
    public static string? RootOverride { get; set; }

    private static string Root => RootOverride ?? Path.Combine(
        Core.Services.DataRoot.Resolve(), "logs", "security", "vuln-ledger");

    /// <summary>最近一次落盘失败原因（成功为空）；由调用方写日志（Core 不认识 Shared）。</summary>
    public string LastError { get; private set; } = "";

    private readonly object _sync = new();

    /// <summary>scope → 文件路径。scope 里可能有路径不允许的字符，全部替换掉。</summary>
    public static string FileFor(string scope)
    {
        string safe = string.Concat((scope ?? "").Where(ch =>
            char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'));
        if (safe.Length == 0) safe = "default";
        if (safe.Length > 80) safe = safe[..80];
        return Path.Combine(Root, safe + ".json");
    }

    public List<VulnLedgerEntry> Load(string scope)
    {
        lock (_sync)
        {
            try
            {
                string path = FileFor(scope);
                if (!File.Exists(path)) return [];

                var list = JsonSerializer.Deserialize<List<VulnLedgerEntry>>(File.ReadAllText(path));
                return (list ?? []).Where(e => !string.IsNullOrEmpty(e.DedupKey)).ToList();
            }
            catch
            {
                // 读坏不抛：当成空台账（结果只是"这一轮全标新增"），但把坏文件留证据
                try
                {
                    string path = FileFor(scope);
                    if (File.Exists(path))
                        File.Move(path, path + ".bad-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true);
                }
                catch { }
                return [];
            }
        }
    }

    public void Save(string scope, IEnumerable<VulnLedgerEntry> entries)
    {
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(Root);

                var opts = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                };

                string json = JsonSerializer.Serialize(entries.ToList(), opts);
                string path = FileFor(scope);
                string tmp = path + ".tmp";

                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
                LastError = "";
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }
    }

    /// <summary>
    /// 一轮扫描的完整处理：读旧台账 → 比对 → 并回 → 存盘，返回差异。
    /// <para><b>空报告不参与比对</b>：没有扫到任何主机（扫描失败/未完成）时直接返回空差异，
    /// 否则整批漏洞会被标成"已修复"。</para>
    /// </summary>
    public (List<VulnLedgerEntry> New, List<VulnLedgerEntry> StillOpen, List<VulnLedgerEntry> Fixed)
        Update(string scope, IReadOnlyList<GvmNvtResult> current, bool hasScanScope, DateTime now)
    {
        if (!hasScanScope)
            return ([], [], []);

        var previous = Load(scope);
        var diff = VulnLedger.Compare(current, previous, now);

        var merged = VulnLedger.Merge(previous, diff);
        Save(scope, merged);

        return diff;
    }
}
