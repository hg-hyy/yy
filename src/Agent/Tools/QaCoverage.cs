using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>
/// 需求 → 用例覆盖的**纯逻辑**（2026-12-08，QA-ICM 第一个门禁）。
///
/// <para><b>为什么先做这一个</b>：方案里"需求覆盖率 100%"是每个阶段验收的核心数字，
/// 而现在这个数字只能靠人回忆。它又是唯一一个**不需要 JUnit、不需要 CI** 就能算的门禁 ——
/// 只要需求文档里有 <c>REQ-###</c>、用例上有 <c>RequirementIds</c>。</para>
///
/// <para><b>为什么不新建 <c>records/cases</c> 卡片</b>：产品的用例是结构化 JSON
/// （<c>TestCase</c>，<c>TestCaseSteps</c> 是唯一真源）。另建 frontmatter 卡片就是第三套用例表示 ——
/// 本项目刚把 <c>RawData["元数据"]</c> 那份第二真源清掉，不能再造一个。</para>
/// </summary>
public sealed record QaCoverageReport(
    int RequirementCount,
    int CoveredCount,
    IReadOnlyList<string> Uncovered,
    IReadOnlyList<string> Dangling,
    int CaseCount,
    int LinkedCaseCount)
{
    /// <summary>需求覆盖率（有 ≥1 条用例引用的需求 / 全部需求）。</summary>
    public double Rate => RequirementCount == 0 ? 0 : (double)CoveredCount / RequirementCount;

    /// <summary>
    /// 是否通过。<b>需求为 0 时不通过</b> —— "没有需求"不是"全覆盖"，
    /// 那是"这一轮压根没做需求分析"，放过去等于给空周期发绿灯。
    /// </summary>
    public bool Passed => RequirementCount > 0 && Uncovered.Count == 0 && Dangling.Count == 0;
}

public static class QaCoverage
{
    /// <summary>
    /// 需求 ID 形态：<c>REQ-014</c>。三位数字是刻意的 —— 允许 <c>REQ-14</c> 会让
    /// "REQ-014" 与 "REQ-14" 变成两条需求，追溯当场失效。
    /// </summary>
    private static readonly Regex RequirementIdPattern = new(
        @"\bREQ-\d{3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 从一段 Markdown 里抽需求 ID（frontmatter 的 <c>id: REQ-014</c>、标题、表格、正文都认）。
    /// 归一成大写并去重排序 —— 大小写混写不该变成两条需求。
    /// </summary>
    public static IReadOnlyList<string> ExtractRequirementIds(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return Array.Empty<string>();

        return RequirementIdPattern.Matches(markdown)
            .Select(m => m.Value.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 从一个目录里收集需求 ID（递归读 <c>*.md</c>）。抽出来是为了能对**真实文件**做端到端测试 ——
    /// 工具本体依赖 <c>_storage</c>/<c>_appContext</c> 两个静态注入点，单测很难碰。
    /// </summary>
    public static IReadOnlyList<string> CollectRequirementIds(string? requirementDir)
    {
        if (string.IsNullOrWhiteSpace(requirementDir) || !Directory.Exists(requirementDir))
            return Array.Empty<string>();

        var ids = new List<string>();
        foreach (var file in Directory.EnumerateFiles(requirementDir, "*.md", SearchOption.AllDirectories))
        {
            try { ids.AddRange(ExtractRequirementIds(File.ReadAllText(file))); }
            catch (IOException) { /* 单个文件读不了不该让整个门禁失效 */ }
        }

        return ids;
    }

    /// <summary>
    /// 解析"用例关联需求"的输入串（逗号/空格/顿号分隔均可），并分成**合法**与**非法**两组。
    ///
    /// <para>非法不等于忽略：<c>REQ-14</c>（两位）会被明确报出来 —— 静默丢弃会让用户
    /// 以为"关联上了"，而覆盖率一点没涨。</para>
    /// </summary>
    public static (IReadOnlyList<string> Valid, IReadOnlyList<string> Invalid) ParseRequirementIdList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (Array.Empty<string>(), Array.Empty<string>());

        var valid = new List<string>();
        var invalid = new List<string>();

        foreach (var token in raw.Split([',', '，', ';', '；', ' ', '\t', '、', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            var id = token.Trim();
            if (id.Length == 0) continue;
            if (RequirementIdPattern.IsMatch(id) && id.ToUpperInvariant().StartsWith("REQ-", StringComparison.Ordinal))
                valid.Add(id.ToUpperInvariant());
            else
                invalid.Add(id);
        }

        return (valid.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                invalid.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// 算覆盖。两条判据：
    /// ① 每条需求至少被一条用例引用（否则"未覆盖"）；
    /// ② 用例引用的需求必须存在（否则"悬空引用"—— 需求被删了但用例还指着它，
    ///    这种脏数据会让覆盖率**虚高**，所以必须单列并判失败）。
    /// </summary>
    public static QaCoverageReport Compute(
        IEnumerable<string> requirementIds,
        IEnumerable<(string CaseName, IEnumerable<string> RequirementIds)> cases)
    {
        var requirements = new HashSet<string>(
            (requirementIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
                                  .Select(id => id.Trim().ToUpperInvariant()),
            StringComparer.Ordinal);

        var covered = new HashSet<string>(StringComparer.Ordinal);
        var dangling = new List<string>();
        int caseCount = 0, linkedCaseCount = 0;

        foreach (var (caseName, reqs) in cases ?? [])
        {
            caseCount++;
            var mine = (reqs ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
                                   .Select(id => id.Trim().ToUpperInvariant())
                                   .Distinct(StringComparer.Ordinal)
                                   .ToList();
            if (mine.Count > 0) linkedCaseCount++;

            foreach (var id in mine)
            {
                if (requirements.Contains(id)) covered.Add(id);
                else dangling.Add($"{caseName} → {id}");
            }
        }

        var uncovered = requirements.Where(id => !covered.Contains(id))
                                    .OrderBy(id => id, StringComparer.Ordinal)
                                    .ToList();

        return new QaCoverageReport(
            RequirementCount: requirements.Count,
            CoveredCount: covered.Count,
            Uncovered: uncovered,
            Dangling: dangling.Distinct(StringComparer.Ordinal).ToList(),
            CaseCount: caseCount,
            LinkedCaseCount: linkedCaseCount);
    }

    /// <summary>人读 + 模型读的报告。结论一行必须能直接照抄进 check.md。</summary>
    public static string Format(QaCoverageReport report, string scope)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### 需求覆盖门禁（{scope}）");
        sb.AppendLine($"需求 {report.RequirementCount} 条 ｜ 已覆盖 {report.CoveredCount}（{report.Rate:P1}）"
                    + $" ｜ 未覆盖 {report.Uncovered.Count} ｜ 悬空引用 {report.Dangling.Count}");
        sb.AppendLine($"用例 {report.CaseCount} 条，其中关联了需求 {report.LinkedCaseCount} 条"
                    + (report.CaseCount > 0 && report.LinkedCaseCount == 0
                        ? "（⚠ 一条都没关联需求：给用例填 requirementIds，或在用例里写 REQ-###）"
                        : ""));

        if (report.RequirementCount == 0)
            sb.AppendLine("⚠ 需求文档里没有找到任何 REQ-### —— 先做 01_requirements，再谈覆盖率。");
        if (report.Uncovered.Count > 0)
            sb.AppendLine("未覆盖：" + string.Join("、", report.Uncovered));
        if (report.Dangling.Count > 0)
            sb.AppendLine("悬空引用（用例指向了不存在的需求）：" + string.Join("、", report.Dangling.Take(10))
                        + (report.Dangling.Count > 10 ? $"…（共 {report.Dangling.Count} 条）" : ""));

        // ★ 诚实标注：产品 TestCase 没有 priority 字段，P0 覆盖现在算不出来。
        //   写"P0 覆盖 100%"就是假绿 —— 宁可让它显式缺失。
        sb.AppendLine("P0 覆盖：未建模（TestCase 无 priority 字段；需要时先加字段再做 P0 门禁）");

        sb.AppendLine(report.Passed
            ? "结论：通过（每条需求都有用例，且无悬空引用）"
            : "结论：**未通过** —— " + BuildFailReason(report));
        return sb.ToString().TrimEnd();
    }

    private static string BuildFailReason(QaCoverageReport report)
    {
        var reasons = new List<string>();
        if (report.RequirementCount == 0) reasons.Add("没有需求");
        if (report.Uncovered.Count > 0) reasons.Add($"{report.Uncovered.Count} 条需求没有用例");
        if (report.Dangling.Count > 0) reasons.Add($"{report.Dangling.Count} 条悬空引用");
        return reasons.Count == 0 ? "未知原因" : string.Join("；", reasons);
    }
}
