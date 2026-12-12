using System;
using System.Collections.Generic;
using System.Linq;
using Core.Models;

namespace Core.Services;

/// <summary>报告输入(方案 + 执行结果)的解析结果.<see cref="Error"/> 非空即不可用.</summary>
public sealed record ReportInputSelection(
    TestPlan? Plan,
    List<TestCase> Results,
    string Source,
    string? Error)
{
    public bool IsUsable => Error is null && Plan is not null && Results.Count > 0;

    /// <summary>给模型/日志看的一句话:用了哪批数据.</summary>
    public string Describe()
        => Error is not null
            ? "输入不可用：" + Error
            : $"方案《{Plan!.Name}》｜执行结果 {Results.Count} 份｜来源：{Source}";
}

/// <summary>
/// 从"选中项 / 显式参数 / 存储里的最新一批"里决定报告用哪份输入(2026-11-18,L2 第 4 项).
///
/// <para><b>它解决的问题</b>:报告过去只认 UI 选择集(<c>Selection.RunnedTestCases</c>),
/// 而那个集合只有生成面板会写.于是"跑完直接出报告"在无人值守时必须有人先点两下——
/// 数据其实已经在存储里(每次执行结束都会落一份),只是没人把它递给报告.</para>
///
/// <para><b>优先级</b>:显式 <c>runIds</c> &gt; UI 选择 &gt; <c>latest</c>(最新一批).
/// 显式优先是因为"我要这份报告说的是哪次执行"必须能指定;选择集其次是为了不改变现有交互;
/// latest 是无人值守的兜底.**三者都没有就报错并说清怎么修**,绝不猜.</para>
///
/// <para><b>方案怎么配</b>:显式 <c>planName</c> &gt; UI 选中 &gt; 执行结果里记录的 TestPlanId &gt; 最新方案.
/// 先认执行结果引用的方案,是因为"报告写的是那次执行的结论",用错方案会让章节结构对不上.</para>
/// </summary>
public static class ReportInputResolver
{
    private static readonly char[] IdSeparators = [',', '，', ';', '；', ' ', '\t', '\r', '\n'];

    public static ReportInputSelection Resolve(
        TestPlan? selectedPlan,
        IEnumerable<TestCase>? selectedResults,
        IReadOnlyList<TestPlan> availablePlans,
        IReadOnlyList<TestCase> availableResults,
        string? planName = null,
        string? runIds = null,
        bool latest = false)
    {
        availablePlans ??= Array.Empty<TestPlan>();
        availableResults ??= Array.Empty<TestCase>();

        var (results, resultSource, resultError) =
            ResolveResults(selectedResults, availableResults, runIds, latest);

        if (resultError is not null)
            return new ReportInputSelection(null, results, resultSource, resultError);

        var (plan, planSource, planError) =
            ResolvePlan(selectedPlan, availablePlans, results, planName, latest);

        if (planError is not null)
            return new ReportInputSelection(null, results, resultSource, planError);

        return new ReportInputSelection(plan, results, $"{resultSource}／{planSource}", null);
    }

    // ── 执行结果 ────────────────────────────────────────────────────────────

    private static (List<TestCase> Results, string Source, string? Error) ResolveResults(
        IEnumerable<TestCase>? selected, IReadOnlyList<TestCase> available, string? runIds, bool latest)
    {
        var selectedList = (selected ?? Array.Empty<TestCase>()).Where(r => r is not null).ToList();

        var terms = SplitTerms(runIds);
        if (terms.Count > 0)
        {
            var picked = new List<TestCase>();
            var missing = new List<string>();

            foreach (var term in terms)
            {
                // 先按 Id 精确(runId 是 Guid),再按名称包含 —— 名称来自 ListAvailableResources,
                // 模型手里通常只有名称,不该逼它去拿 Guid.
                var hit = available.FirstOrDefault(r =>
                              string.Equals(r.Id, term, StringComparison.OrdinalIgnoreCase))
                          ?? available.FirstOrDefault(r =>
                              (r.Name ?? "").Contains(term, StringComparison.OrdinalIgnoreCase));

                if (hit is null) missing.Add(term);
                else if (picked.All(p => !string.Equals(p.Id, hit.Id, StringComparison.OrdinalIgnoreCase)))
                    picked.Add(hit);
            }

            if (missing.Count > 0)
            {
                var hint = available.Count == 0
                    ? "当前产品/版本下还没有任何执行结果：先跑一次用例。"
                    : "可用：" + string.Join("、", available.Take(5).Select(r => r.Name))
                      + (available.Count > 5 ? $" 等 {available.Count} 份" : "");

                return (picked, "runIds", $"找不到执行结果：{string.Join("、", missing)}。{hint}");
            }

            return (picked, "runIds", null);
        }

        if (selectedList.Count > 0)
            return (selectedList, "UI 选择", null);

        if (latest)
        {
            // 一次执行落一份结果(Id=runId,内含全部用例项),所以"最新一批"= 最新那一份.
            var newest = available
                .OrderByDescending(r => r.LastModifiedDate)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .FirstOrDefault();

            if (newest is null)
                return ([], "latest", "当前产品/版本下还没有执行结果：先跑一次用例，或显式传 runIds。");

            return ([newest], "latest（最新一批）", null);
        }

        return ([], "none",
            "没有可用的执行结果：传 latest=true 取最新一批、传 runIds 指定批次，"
            + "或在生成面板里选中执行结果。");
    }

    // ── 方案 ────────────────────────────────────────────────────────────────

    private static (TestPlan? Plan, string Source, string? Error) ResolvePlan(
        TestPlan? selected, IReadOnlyList<TestPlan> available, List<TestCase> results,
        string? planName, bool latest)
    {
        var name = (planName ?? "").Trim();
        if (name.Length > 0)
        {
            var exact = available.FirstOrDefault(p =>
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

            if (exact is not null) return (exact, "指定方案", null);

            var fuzzy = available
                .Where(p => (p.Name ?? "").Contains(name, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (fuzzy.Count == 1) return (fuzzy[0], "指定方案（模糊匹配）", null);

            if (fuzzy.Count > 1)
                return (null, "指定方案",
                    $"方案名「{name}」匹配到多份，请说全名：{string.Join("、", fuzzy.Take(5).Select(p => p.Name))}");

            return (null, "指定方案",
                available.Count == 0
                    ? $"没有可用方案：先生成方案，再出报告（找不到「{name}」）。"
                    : $"找不到方案「{name}」。可用：{string.Join("、", available.Take(5).Select(p => p.Name))}");
        }

        if (selected is not null) return (selected, "UI 选择", null);

        // 执行结果里记了它属于哪份方案:报告写的是那次执行的结论,用错方案会导致章节结构对不上
        var referencedId = results.Select(r => r.TestPlanId)
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

        if (!string.IsNullOrWhiteSpace(referencedId))
        {
            var referenced = available.FirstOrDefault(p =>
                string.Equals(p.Id, referencedId, StringComparison.OrdinalIgnoreCase));

            if (referenced is not null) return (referenced, "执行结果关联的方案", null);
        }

        if (latest)
        {
            var newest = available
                .OrderByDescending(p => p.LastModifiedDate)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .FirstOrDefault();

            if (newest is null)
                return (null, "latest", "没有可用测试方案：先生成方案，或显式传 planName。");

            return (newest, "latest（最新方案）", null);
        }

        return (null, "none", "没有可用的测试方案：传 planName、或先在生成面板里选中方案。");
    }

    private static List<string> SplitTerms(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split(IdSeparators, StringSplitOptions.RemoveEmptyEntries)
                 .Select(t => t.Trim())
                 .Where(t => t.Length > 0)
                 .Distinct(StringComparer.OrdinalIgnoreCase)
                 .ToList();
}
