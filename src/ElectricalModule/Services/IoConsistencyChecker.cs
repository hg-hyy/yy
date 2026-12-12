using Core.Models;
using System.Text.RegularExpressions;

namespace ElectricalModule.Services.Plc;

/// <summary>
/// 图纸 IO 清单 与 外部 IO 表（TIA 变量表导出等）的一致性核对。
/// 这一步本身就能发现不少图纸或变量表的错误：地址对不上、同一设备在两边位置不同、名称或类型冲突。
/// </summary>
public static class IoConsistencyChecker
{
    public static List<IoIssue> Compare(IoList drawing, IReadOnlyList<ExternalIoRow> external)
    {
        var issues = new List<IoIssue>();

        // ───── 外部表自身 ─────
        var extByAddr = new Dictionary<string, ExternalIoRow>(StringComparer.Ordinal);
        var skippedWord = 0;

        foreach (var row in external)
        {
            if (IoAddress.IsWordAddress(row.Address)) { skippedWord++; continue; }          // 模拟量/字地址：本工具不处理
            if (!IoAddress.TryParseBit(row.Address, out var addr))
            {
                if (row.Address.Length > 0)
                    issues.Add(new IoIssue(IssueSeverity.Info, "EXT_ADDR_UNKNOWN", $"外部表无法识别的地址「{row.Address}」（{row.Source}），已忽略"));
                continue;
            }

            if (extByAddr.TryGetValue(addr.Text, out var first))
                issues.Add(new IoIssue(IssueSeverity.Error, "EXT_ADDR_DUP",
                    $"外部表中地址 {addr.Text} 重复：「{first.Name}」与「{row.Name}」", addr.Text));
            else
                extByAddr[addr.Text] = row;
        }

        foreach (var g in external.Where(r => r.Name.Length > 0).GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            issues.Add(new IoIssue(IssueSeverity.Error, "EXT_NAME_DUP", $"外部表中名称「{g.Key}」重复", null, g.Key));

        if (skippedWord > 0)
            issues.Add(new IoIssue(IssueSeverity.Info, "EXT_WORD_SKIPPED", $"外部表中有 {skippedWord} 个字/双字地址（如 %IW、%QW），未参与核对"));

        // ───── 图纸 → 外部表 ─────
        var matchedAddrs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in drawing.Active)
        {
            if (!IoAddress.TryParseBit(p.Address, out var addr)) continue;                   // 地址本身的问题由 IoListValidator 报告

            if (!extByAddr.TryGetValue(addr.Text, out var ext))
            {
                var suspect = FindByDevice(p.Device, external);
                if (suspect != null && IoAddress.TryParseBit(suspect.Address, out var other) && other.Text != addr.Text)
                    issues.Add(new IoIssue(IssueSeverity.Warning, "ADDR_MISMATCH",
                        $"设备 {p.Device} 在图纸中接 {addr.Text}（{p.Symbol}），但外部表里它在 {other.Text}（{suspect.Name}）：地址不一致", addr.Text, p.Symbol));
                else
                    issues.Add(new IoIssue(IssueSeverity.Warning, "NOT_IN_EXT",
                        $"图纸使用的 {addr.Text}（{p.Symbol}，{p.Device}）在外部 IO 表中不存在", addr.Text, p.Symbol));
                continue;
            }

            matchedAddrs.Add(addr.Text);

            // 数据类型：位地址必须是 Bool
            if (ext.DataType.Length > 0 && !ext.DataType.Equals("Bool", StringComparison.OrdinalIgnoreCase))
                issues.Add(new IoIssue(IssueSeverity.Error, "TYPE_MISMATCH",
                    $"{addr.Text} 在外部表中的数据类型是 {ext.DataType}，位地址应为 Bool", addr.Text, p.Symbol));

            // 名称
            if (ext.Name.Length > 0 && !string.Equals(ext.Name, p.Symbol, StringComparison.OrdinalIgnoreCase))
            {
                if (p.NameSource == IoNameSource.Auto)
                    issues.Add(new IoIssue(IssueSeverity.Info, "NAME_SUGGEST",
                        $"{addr.Text} 外部表名称为「{ext.Name}」，当前草稿名「{p.Symbol}」，可一键采用外部名称", addr.Text, p.Symbol));
                else
                    issues.Add(new IoIssue(IssueSeverity.Warning, "NAME_MISMATCH",
                        $"{addr.Text} 名称不一致：图纸清单「{p.Symbol}」≠ 外部表「{ext.Name}」，请确认以哪个为准", addr.Text, p.Symbol));
            }

            // 说明里是否提到该设备（只是线索，不是结论）
            if (p.Device.Length > 0 && ext.Comment.Length > 0 && !Contains(ext.Comment + " " + ext.Name, p.Device))
                issues.Add(new IoIssue(IssueSeverity.Info, "COMMENT_DEVICE",
                    $"{addr.Text} 图纸接的是 {p.Device}，外部表注释「{ext.Comment}」未提到该设备，请确认两边指的是同一个设备", addr.Text, p.Symbol));
        }

        // ───── 外部表 → 图纸 ─────
        var unused = extByAddr.Where(kv => !matchedAddrs.Contains(kv.Key)).Select(kv => kv.Value).ToList();
        if (unused.Count > 0)
        {
            var sample = string.Join("、", unused.Take(8).Select(r => $"{r.Address}({r.Name})"));
            issues.Add(new IoIssue(IssueSeverity.Info, "EXT_UNUSED",
                $"外部表中有 {unused.Count} 个位地址在图纸中没有接线：{sample}{(unused.Count > 8 ? " …" : "")}（备用点位可忽略）"));
        }

        return issues;
    }

    /// <summary>用外部表的名称替换“程序自动起的草稿名”。用户手工改过的名称不会被覆盖。返回采用的数量。</summary>
    public static int AdoptExternalNames(IoList drawing, IReadOnlyList<ExternalIoRow> external)
    {
        var extByAddr = new Dictionary<string, ExternalIoRow>(StringComparer.Ordinal);
        foreach (var row in external)
            if (IoAddress.TryParseBit(row.Address, out var a) && !extByAddr.ContainsKey(a.Text))
                extByAddr[a.Text] = row;

        var taken = new HashSet<string>(drawing.Points.Select(p => p.Symbol), StringComparer.OrdinalIgnoreCase);
        var count = 0;

        foreach (var p in drawing.Active.Where(p => p.NameSource == IoNameSource.Auto))
        {
            if (!IoAddress.TryParseBit(p.Address, out var addr) || !extByAddr.TryGetValue(addr.Text, out var ext)) continue;
            if (ext.Name.Length == 0 || string.Equals(ext.Name, p.Symbol, StringComparison.OrdinalIgnoreCase)) continue;
            if (taken.Contains(ext.Name)) continue;                                           // 会造成重名，留给用户处理

            taken.Remove(p.Symbol);
            p.Assign(ext.Name, IoNameSource.External);
            taken.Add(ext.Name);
            count++;
        }
        return count;
    }

    private static ExternalIoRow? FindByDevice(string device, IReadOnlyList<ExternalIoRow> rows)
    {
        if (device.Length < 2) return null;
        var hits = rows.Where(r => Contains(r.Name + " " + r.Comment, device)).Take(2).ToList();
        return hits.Count == 1 ? hits[0] : null;                                              // 恰好一个候选才有提示价值
    }

    private static bool Contains(string text, string token)
        => Regex.IsMatch(text, $@"(?<![A-Za-z0-9]){Regex.Escape(token)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
}
