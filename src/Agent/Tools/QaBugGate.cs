namespace Agent.Tools;

/// <summary>一张缺陷卡（`records/bugs/BUG-*.md` 的 frontmatter）。</summary>
public sealed record QaBugCard(
    string Id,
    string? Severity,
    string? Priority,
    string? Status,
    string? Case,
    string? Run,
    string? Requirement,
    string? Jira,
    string? VerifiedRun = null,
    string? ReproRuns = null);

/// <summary>
/// 失败分诊门禁（2026-12-08，Phase 2 第二个门禁）。
///
/// <para><b>它回答的问题</b>：这一轮跑完，**每一条失败**是不是都有人接手了？
/// 没有 Bug 也没豁免的失败，就是"跑完就没人管"——线上逃逸缺陷的常见来源。</para>
///
/// <para><b>为什么失败要按"用例名"匹配而不是按 Id</b>：JUnit 的 <c>testcase@name</c>
/// 是 <c>DisplayName</c>（含 <c>[TC_xxx]</c> 前缀），而缺陷卡记的是用例 Id 或名字。
/// 所以匹配规则是"缺陷卡的 <c>case</c> 字段出现在失败用例名里，或与之相等"，
/// 两边任一命中即算归属 —— 过严会把正常分诊判成漏单。</para>
/// </summary>
public static class QaBugGate
{
    private static readonly string[] Severities = ["S1", "S2", "S3", "S4"];
    private static readonly string[] Statuses =
        ["new", "confirmed", "fixed", "verified", "closed", "reopened", "rejected"];

    /// <summary>从 Markdown 卡片解析缺陷（frontmatter 标量）。</summary>
    public static QaBugCard ParseBugCard(string markdown)
    {
        var fm = QaRunReconcile.ParseFrontmatter(markdown);
        string? Get(string key) => fm.TryGetValue(key, out var v) && v.Length > 0 ? v : null;

        return new QaBugCard(
            Id: Get("id") ?? "",
            Severity: Get("severity"),
            Priority: Get("priority"),
            Status: Get("status"),
            Case: Get("case"),
            Run: Get("run"),
            Requirement: Get("requirement"),
            Jira: Get("jira"),
            VerifiedRun: Get("verified_run"),
            ReproRuns: Get("repro_runs"));
    }

    /// <summary>
    /// 从 <c>_meta/waivers.md</c> 解析豁免。约定每行一条：
    /// <c>- RUN-xxx / TC-xxx：理由（批准人，到期 yyyy-MM-dd）</c>，只要求能取到 <c>RUN-</c> 与 <c>TC-</c> 片段。
    /// </summary>
    public static IReadOnlyList<(string Run, string Case, string Line)> ParseWaivers(string? markdown)
    {
        var list = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(markdown)) return list;

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("-", StringComparison.Ordinal)) continue;
            if (!line.Contains("RUN-", StringComparison.OrdinalIgnoreCase)) continue;

            var run = ExtractToken(line, "RUN-");
            // ★ 用例 Id 两种写法都要认：方案里是 `TC-102`，产品里是 `TC_LOCK_001`（下划线）。
            //   只认连字符会让"明明写了豁免却判未分诊"——实测踩过。
            var testCase = ExtractToken(line, "TC-") ?? ExtractToken(line, "TC_");
            if (run is not null && testCase is not null) list.Add((run, testCase, line));
        }

        return list;
    }

    /// <summary>取 `RUN-20261208-01` / `TC-102` 这种 token（到空白或标点为止）。</summary>
    private static string? ExtractToken(string text, string prefix)
    {
        var i = text.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;

        var end = i;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '-' or '_')) end++;
        return text[i..end];
    }

    /// <summary>
    /// 判定。返回 (是否通过, 问题列表)。
    ///
    /// <para>三类问题：① 失败用例既无 Bug 也无豁免；② 缺陷卡字段非法（severity/status 枚举）；
    /// ③ 缺陷卡指向不存在的用例/运行（追溯断了）。</para>
    /// </summary>
    /// <summary>缺陷卡里的复跑运行列表（`repro_runs: RUN-1, RUN-2`）。</summary>
    public static IReadOnlyList<string> ParseReproRuns(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split([',', '，', ';', '；', ' '], StringSplitOptions.RemoveEmptyEntries)
                 .Select(x => x.Trim().ToUpperInvariant())
                 .Distinct(StringComparer.OrdinalIgnoreCase)
                 .ToList();

    public static (bool Passed, IReadOnlyList<string> Problems) Evaluate(
        IEnumerable<QaRunCase> failures,
        string runId,
        IEnumerable<QaBugCard> bugs,
        IEnumerable<(string Run, string Case, string Line)> waivers,
        IReadOnlySet<string>? knownRuns = null,
        Func<string, IReadOnlyList<QaRunCase>?>? runOutcomes = null)
    {
        var problems = new List<string>();
        var bugList = bugs?.ToList() ?? [];
        var waiverList = waivers?.ToList() ?? [];
        var failureList = failures?.ToList() ?? [];

        foreach (var failure in failureList)
        {
            var coveredByBug = bugList.Any(b => !string.IsNullOrWhiteSpace(b.Case) && Matches(b.Case!, failure.Name));
            var coveredByWaiver = waiverList.Any(w =>
                Matches(w.Case, failure.Name) &&
                string.Equals(w.Run, runId, StringComparison.OrdinalIgnoreCase));

            if (!coveredByBug && !coveredByWaiver)
                problems.Add($"失败未分诊：{failure.Name}（没有 BUG-*，也没有 _meta/waivers.md 里的豁免）");
        }

        foreach (var bug in bugList)
        {
            if (string.IsNullOrWhiteSpace(bug.Id))
                problems.Add("有缺陷卡缺 id");

            if (bug.Severity is not null && !Severities.Contains(bug.Severity, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{bug.Id}：severity={bug.Severity} 不在 S1~S4 里");

            if (bug.Status is not null && !Statuses.Contains(bug.Status, StringComparer.OrdinalIgnoreCase))
                problems.Add($"{bug.Id}：status={bug.Status} 不在枚举里");

            if (string.IsNullOrWhiteSpace(bug.Case))
                problems.Add($"{bug.Id}：缺 case（缺陷必须能追到用例）");

            if (string.IsNullOrWhiteSpace(bug.Run))
                problems.Add($"{bug.Id}：缺 run（缺陷必须能追到发现它的运行）");

            // 复跑记录里的每条运行都必须真实存在（复跑不是嘴上说的）
            if (knownRuns is not null)
            {
                foreach (var repro in ParseReproRuns(bug.ReproRuns))
                    if (!knownRuns.Contains(repro))
                        problems.Add($"{bug.Id}：repro_runs 里的 {repro} 在 records/runs 里不存在");
            }

            // ★ 2026-12-08：**不许空口关闭**。`verified`/`closed` 意味着"复跑过、问题没了"，
            //   那就必须有一条 `verified_run`，而且这条运行得真的存在。
            //   没有这一条，谁都能把状态改成 closed —— 报告上看起来"已修复"，
            //   实际一次复跑都没做（这正是"数字对得上 ≠ 真的验证过"）。
            var status = bug.Status?.Trim().ToLowerInvariant();
            if (status is "verified" or "closed")
            {
                if (string.IsNullOrWhiteSpace(bug.VerifiedRun))
                {
                    problems.Add($"{bug.Id}：状态是 {bug.Status} 但没有 verified_run（复跑证据缺失）");
                }
                else if (knownRuns is not null && !knownRuns.Contains(bug.VerifiedRun!))
                {
                    problems.Add($"{bug.Id}：verified_run={bug.VerifiedRun} 在 records/runs 里不存在");
                }
                else if (runOutcomes is not null && !string.IsNullOrWhiteSpace(bug.Case))
                {
                    // ★ 更强的一步：复跑运行里**这条用例必须是通过的**。
                    //   只查"运行存在"仍然能被糊弄——拿一条失败的运行当复跑证据，
                    //   报告上照样显示 verified。实测：用失败的 -02 冒充复跑必须判红。
                    var cases = runOutcomes(bug.VerifiedRun!);
                    var mine = cases?.FirstOrDefault(c => Matches(bug.Case!, c.Name));

                    if (cases is null)
                        problems.Add($"{bug.Id}：读不到 verified_run={bug.VerifiedRun} 的证据");
                    else if (mine is null)
                        problems.Add($"{bug.Id}：verified_run={bug.VerifiedRun} 里找不到用例 {bug.Case}");
                    else if (!string.Equals(mine.Outcome, "passed", StringComparison.OrdinalIgnoreCase))
                        problems.Add($"{bug.Id}：复跑运行 {bug.VerifiedRun} 里 {bug.Case} 仍是 {mine.Outcome}，不能判 verified");
                }
            }
        }

        return (problems.Count == 0, problems);
    }

    /// <summary>缺陷卡里的用例 Id/名字是否对得上 JUnit 的 testcase 名（含 <c>[Id]</c> 前缀写法）。</summary>
    private static bool Matches(string caseToken, string testCaseName)
    {
        var token = caseToken.Trim();
        if (token.Length == 0) return false;

        return testCaseName.Contains(token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, testCaseName, StringComparison.OrdinalIgnoreCase);
    }

    public static string Format(string runId, int failureCount, int bugCount, int waiverCount,
                               IReadOnlyList<string> problems)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"### 失败分诊门禁（{runId}）");
        sb.AppendLine($"失败 {failureCount} 条 ｜ 缺陷卡 {bugCount} 张 ｜ 豁免 {waiverCount} 条");

        if (failureCount == 0)
            sb.AppendLine("本轮没有失败用例，无需分诊。");

        if (problems.Count > 0)
        {
            sb.AppendLine("问题：");
            foreach (var p in problems.Take(15)) sb.AppendLine("  - " + p);
            if (problems.Count > 15) sb.AppendLine($"  …（共 {problems.Count} 条）");
        }

        sb.AppendLine(problems.Count == 0
            ? "结论：通过（每条失败都有 Bug 或批准豁免）"
            : "结论：**未通过** —— 先补缺陷卡或豁免，再写执行汇总");
        return sb.ToString().TrimEnd();
    }
}
