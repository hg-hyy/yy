namespace Agent.Tools;

/// <summary>
/// 报告审计门禁（2026-12-08，Phase 2 第三个门禁）。
///
/// <para><b>它回答的问题</b>：报告里的每个结论、每个数字，能不能追到证据？
/// 三类问题最容易出：① 引用了不存在的 run/bug（断链）；② 数字与 run 记录对不上（手抄错）；
/// ③ 没有任何证据却写"全部通过"。</para>
///
/// <para>这里**不判**"结论对不对"（那是人评审的事），只判"能不能复算"。</para>
/// </summary>
public static class QaReportAudit
{
    /// <summary>从正文里抽 `RUN-*` / `BUG-*` 引用（去重、排序）。</summary>
    public static IReadOnlyList<string> ExtractRefs(string? markdown, string prefix)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return Array.Empty<string>();

        var found = new List<string>();
        var i = 0;
        while (true)
        {
            var at = markdown.IndexOf(prefix, i, StringComparison.OrdinalIgnoreCase);
            if (at < 0) break;

            var end = at;
            while (end < markdown.Length && (char.IsLetterOrDigit(markdown[end]) || markdown[end] is '-' or '_')) end++;
            var token = markdown[at..end].ToUpperInvariant();
            if (token.Length > prefix.Length) found.Add(token);

            i = end > at ? end : at + prefix.Length;
        }

        return found.Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList();
    }

    /// <summary>逗号/顿号/空格分隔的 id 列表。</summary>
    public static IReadOnlyList<string> SplitIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        return raw.Split([',', '，', '、', ';', '；', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                  .Select(x => x.Trim().ToUpperInvariant())
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .ToList();
    }

    /// <summary>
    /// 审计。
    /// </summary>
    /// <param name="reportMarkdown">报告正文（含 frontmatter）。</param>
    /// <param name="knownRuns">已知运行 → 其声明值（用于复算与存在性校验）。</param>
    /// <param name="knownBugs">已知缺陷 Id。</param>
    public static (bool Passed, IReadOnlyList<string> Problems) Audit(
        string? reportMarkdown,
        IReadOnlyDictionary<string, QaRunDeclared> knownRuns,
        IEnumerable<string> knownBugs,
        IReadOnlyDictionary<string, string?>? runCycles = null)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(reportMarkdown))
            return (false, ["报告是空的"]);

        var fm = QaRunReconcile.ParseFrontmatter(reportMarkdown);
        var sourceRuns = SplitIds(fm.GetValueOrDefault("source_runs"));
        var sourceBugs = SplitIds(fm.GetValueOrDefault("source_bugs"));
        var bugSet = new HashSet<string>(knownBugs ?? [], StringComparer.OrdinalIgnoreCase);

        if (sourceRuns.Count == 0)
            problems.Add("frontmatter 缺 source_runs（报告必须能指到运行记录）");

        foreach (var run in sourceRuns)
            if (!knownRuns.ContainsKey(run))
                problems.Add($"source_runs 里的 {run} 不存在");

        foreach (var bug in sourceBugs)
            if (!bugSet.Contains(bug))
                problems.Add($"source_bugs 里的 {bug} 不存在");

        // 正文里提到的 run/bug 也必须存在（否则是断链）
        foreach (var run in ExtractRefs(reportMarkdown, "RUN-"))
            if (!knownRuns.ContainsKey(run))
                problems.Add($"正文引用了不存在的运行 {run}");

        foreach (var bug in ExtractRefs(reportMarkdown, "BUG-"))
            if (!bugSet.Contains(bug))
                problems.Add($"正文引用了不存在的缺陷 {bug}");

        // 数字复算：报告声明了 total/passed/failed/skipped 时，必须等于 source_runs 之和
        int? Num(string key) => int.TryParse(fm.GetValueOrDefault(key), out var n) ? n : null;

        if (sourceRuns.Count > 0 && sourceRuns.All(knownRuns.ContainsKey))
        {
            var sums = new (int? Total, int? Passed, int? Failed, int? Skipped)[]
            {
                (Sum(r => r.Total), Sum(r => r.Passed), Sum(r => r.Failed), Sum(r => r.Skipped)),
            };

            void Check(string label, int? declared, int? actual)
            {
                if (declared is int d && actual is int a && d != a)
                    problems.Add($"{label}：报告写 {d} ≠ source_runs 合计 {a}");
            }

            Check("total", Num("total"), sums[0].Total);
            Check("passed", Num("passed"), sums[0].Passed);
            Check("failed", Num("failed"), sums[0].Failed);
            Check("skipped", Num("skipped"), sums[0].Skipped);
        }

        // ★ 漏报检测：**同一个周期的运行必须被引用**。
        //   只查"引用的存在"会漏掉反向问题——报告只写了一条 run，另一条同周期的运行被静默忽略，
        //   数字看起来自洽，实际少报了一轮（实测：报告只引 -01，-02 是同一周期却没进报告）。
        var reportCycle = fm.GetValueOrDefault("cycle");
        if (runCycles is not null && !string.IsNullOrWhiteSpace(reportCycle))
        {
            foreach (var (runId, cycle) in runCycles)
            {
                if (!string.Equals(cycle, reportCycle, StringComparison.OrdinalIgnoreCase)) continue;
                if (sourceRuns.Contains(runId, StringComparer.OrdinalIgnoreCase)) continue;
                if (ExtractRefs(reportMarkdown, "RUN-").Contains(runId, StringComparer.OrdinalIgnoreCase)) continue;

                problems.Add($"同周期的运行 {runId} 没有被报告引用（漏报一轮）");
            }
        }

        // 空话检测：写着"全部通过"但合计有失败
        var totalFailed = sourceRuns.Where(knownRuns.ContainsKey)
                                    .Sum(r => knownRuns[r].Failed ?? 0);
        if (totalFailed > 0 && reportMarkdown.Contains("全部通过", StringComparison.Ordinal))
            problems.Add($"报告写「全部通过」，但 source_runs 合计有 {totalFailed} 条失败");

        return (problems.Count == 0, problems);

        int? Sum(Func<QaRunDeclared, int?> pick)
        {
            int total = 0;
            foreach (var run in sourceRuns)
            {
                if (!knownRuns.TryGetValue(run, out var d)) return null;
                var v = pick(d);
                if (v is null) return null;
                total += v.Value;
            }
            return total;
        }
    }

    public static string Format(string scope, IReadOnlyList<string> sourceRuns,
                               IReadOnlyList<string> sourceBugs, IReadOnlyList<string> problems)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"### 报告审计（{scope}）");
        sb.AppendLine($"引用：运行 {sourceRuns.Count} 个 ｜ 缺陷 {sourceBugs.Count} 个");

        if (problems.Count > 0)
        {
            sb.AppendLine("问题：");
            foreach (var p in problems.Take(15)) sb.AppendLine("  - " + p);
            if (problems.Count > 15) sb.AppendLine($"  …（共 {problems.Count} 条）");
        }

        sb.AppendLine(problems.Count == 0
            ? "结论：通过（引用都存在，数字可由 source_runs 复算）"
            : "结论：**未通过** —— 修引用或数字，不要改历史记录");
        return sb.ToString().TrimEnd();
    }
}
