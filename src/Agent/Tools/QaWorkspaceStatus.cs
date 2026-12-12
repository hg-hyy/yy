using System.Text;

namespace Agent.Tools;

/// <summary>一个周期在磁盘上的样子（供状态汇总用）。</summary>
public sealed record QaCycleSnapshot(
    string Id,
    IReadOnlyList<(string Stage, string CheckStatus)> Stages);

/// <summary>一张缺陷卡的轻量状态。</summary>
public sealed record QaBugSnapshot(string Id, string? Severity, string? Status);

/// <summary>
/// 工作区状态汇总（2026-12-08，Phase 3 起步）。
///
/// <para><b>只做"汇总"，不做"看板"</b>：数字从磁盘算出来，一次生成一个 <c>status.md</c>，
/// 不搞实时刷新 —— 实时看板会诱导人盯着数字，而不是去修失败的用例。</para>
///
/// <para><b>为什么"未通过"的阶段要单独列</b>：周期最容易出现的错觉是"我做了 01-07，
/// 所以做完了"。`check.md` 首行不是 <c>pass</c> 就是没做完，必须显式暴露。</para>
/// </summary>
public static class QaWorkspaceStatus
{
    /// <summary>读 `check.md` 首行作为阶段状态（`pass` / `todo` / 其它原文）。</summary>
    public static string ReadCheckStatus(string? checkMarkdown)
    {
        // ★ 区分 null 与空串：null = 文件不存在（missing），空串 = 文件在但没写（empty）。
        //   合并成一个状态会让"建了但没写"看起来像"没建"。
        if (checkMarkdown is null) return "missing";
        var first = checkMarkdown.Replace("\r\n", "\n").Split('\n')
                                 .Select(l => l.Trim())
                                 .FirstOrDefault(l => l.Length > 0);
        if (string.IsNullOrEmpty(first)) return "empty";

        // ★ 只取**第一个词**：实测 agent 会把 check.md 写成 `pass | 检查人：X | 日期：Y` 一行。
        //   整行拿来比 "pass" 会判成未通过（而且竖线还会撑坏表格），
        //   于是"明明写了 pass 却显示 0/7"。
        var token = first.Split([' ', '\t', '|', '：', ':'], StringSplitOptions.RemoveEmptyEntries)
                         .FirstOrDefault();
        return string.IsNullOrEmpty(token) ? "empty" : token;
    }

    /// <summary>缺陷是否还算"未关闭"。</summary>
    public static bool IsOpen(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return true;
        var s = status.Trim().ToLowerInvariant();
        return s is not ("closed" or "rejected");
    }

    public static string Build(
        string cycleFilter,
        IReadOnlyList<QaCycleSnapshot> cycles,
        IReadOnlyDictionary<string, QaRunDeclared> runs,
        IReadOnlyList<QaBugSnapshot> bugs,
        QaCoverageReport? coverage)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# QA 工作区状态（{DateTime.Now:yyyy-MM-dd HH:mm}）");
        sb.AppendLine();

        // ── 周期 ──
        sb.AppendLine("## 周期");
        sb.AppendLine();
        if (cycles.Count == 0)
        {
            sb.AppendLine("（还没有周期。用 `InitQaCycle` 建一个。）");
        }
        else
        {
            sb.AppendLine("| 周期 | 阶段完成 | 未通过阶段 |");
            sb.AppendLine("|---|---|---|");
            foreach (var cycle in cycles)
            {
                var passed = cycle.Stages.Count(s => s.CheckStatus.Equals("pass", StringComparison.OrdinalIgnoreCase));
                var notPassed = cycle.Stages
                    .Where(s => !s.CheckStatus.Equals("pass", StringComparison.OrdinalIgnoreCase))
                    .Select(s => $"{s.Stage}({s.CheckStatus.Replace("|", "\\|")})")
                    .ToList();

                sb.AppendLine($"| {cycle.Id} | {passed}/{cycle.Stages.Count} | "
                            + (notPassed.Count == 0 ? "—" : string.Join("、", notPassed)) + " |");
            }
        }
        sb.AppendLine();

        // ── 运行 ──
        var runTotal = runs.Values.Where(r => r.Total is not null).Sum(r => r.Total!.Value);
        var runFailed = runs.Values.Where(r => r.Failed is not null).Sum(r => r.Failed!.Value);
        sb.AppendLine("## 运行");
        sb.AppendLine();
        sb.AppendLine($"共 {runs.Count} 条 ｜ 用例合计 {runTotal} ｜ 失败合计 {runFailed}");
        if (runs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("| 运行 | total | passed | failed | skipped |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var (id, d) in runs.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"| {id} | {Show(d.Total)} | {Show(d.Passed)} | {Show(d.Failed)} | {Show(d.Skipped)} |");
        }
        sb.AppendLine();

        // ── 缺陷 ──
        var open = bugs.Where(b => IsOpen(b.Status)).ToList();
        sb.AppendLine("## 缺陷");
        sb.AppendLine();
        sb.AppendLine($"共 {bugs.Count} 张 ｜ 未关闭 {open.Count} 张");
        if (open.Count > 0)
        {
            sb.AppendLine();
            foreach (var bug in open.OrderBy(b => b.Severity ?? "S9").ThenBy(b => b.Id))
                sb.AppendLine($"- {bug.Id}（{bug.Severity ?? "?"}，{bug.Status ?? "?"}）");
        }
        sb.AppendLine();

        // ── 覆盖 ──
        sb.AppendLine("## 需求覆盖");
        sb.AppendLine();
        if (coverage is null)
        {
            sb.AppendLine("（没有读到需求/用例，无法计算。）");
        }
        else
        {
            sb.AppendLine($"需求 {coverage.RequirementCount} 条 ｜ 已覆盖 {coverage.CoveredCount}（{coverage.Rate:P1}）"
                        + $" ｜ 未覆盖 {coverage.Uncovered.Count} ｜ 悬空引用 {coverage.Dangling.Count}");
            if (coverage.Uncovered.Count > 0)
                sb.AppendLine("未覆盖：" + string.Join("、", coverage.Uncovered));
        }

        sb.AppendLine();
        sb.AppendLine($"> 生成命令：`QaStatus(cycle: \"{cycleFilter}\")`。数字由磁盘复算，不要手改本文件。");
        return sb.ToString().TrimEnd();

        static string Show(int? v) => v is null ? "—" : v.ToString()!;
    }
}
