using System.Text;
using Core.Enums;
using Newtonsoft.Json;

namespace Core.Models;

/// <summary>
/// ★ 「需求 ↔ 用例」覆盖矩阵（2026-10-29）。
///
/// 为什么要有：
///   测试报告只列"跑了多少条用例"看不出**需求是否被覆盖**；而本次校订架构文档时，
///   16 条文档/实机差异里有 5 条正是"文档写了、实机没有"——这类条目要么补功能，
///   要么明确标注"本期不实现"，否则它会永远躺在文档里没人认领。
///   矩阵把「需求条目 × 用例 × 执行结果 × 缺陷」摆在一张表里，缺口一目了然。
/// </summary>
public class CoverageMatrix
{
    /// <summary>矩阵条目。</summary>
    [JsonProperty("rows")]
    public List<CoverageRow> Rows { get; set; } = new();

    /// <summary>未覆盖的需求条目（没有用例，或全部跳过）。</summary>
    [JsonIgnore]
    public List<CoverageRow> Uncovered => Rows
        .Where(r => r.CaseCount == 0 || r.PassedCount + r.FailedCount + r.SkippedCount == 0)
        .ToList();

    /// <summary>有失败用例的需求条目。</summary>
    [JsonIgnore]
    public List<CoverageRow> WithFailures => Rows.Where(r => r.FailedCount > 0).ToList();

    /// <summary>总需求条目数。</summary>
    [JsonIgnore]
    public int TotalRequirements => Rows.Count;

    /// <summary>已被用例覆盖的需求条目数。</summary>
    [JsonIgnore]
    public int CoveredRequirements => Rows.Count(r => r.CaseCount > 0);

    /// <summary>需求覆盖率（0~1）。</summary>
    [JsonIgnore]
    public double CoverageRate => TotalRequirements == 0 ? 0 : (double)CoveredRequirements / TotalRequirements;

    /// <summary>渲染成给 AI 用的提示词块（测试报告生成时注入）。</summary>
    public string ToPromptBlock(int maxRows = 60)
    {
        if (Rows.Count == 0)
        {
            return @"【需求覆盖矩阵】暂无数据（用例未标注来源需求，或未关联需求文档）。";
        }

        var sb = new StringBuilder();
        sb.AppendLine("【需求覆盖矩阵】");
        sb.AppendLine($"需求条目 {TotalRequirements} 项，已覆盖 {CoveredRequirements} 项（覆盖率 {CoverageRate:P0}）。");
        if (Uncovered.Count > 0)
            // ★ 2026-11-04：旧文案要求"必须在报告的遗留问题里列出"——遗留问题是缺陷表
            //   （编号/Bug标题/严重程度/备注），未覆盖需求不是缺陷，塞进去和公司报告模板对不上。
            //   按样本报告的口径：在「测试评价」点名，在「风险」说明影响。
            sb.AppendLine($"⚠ 未覆盖/未验证的需求条目（{Uncovered.Count} 项，必须在「3. 测试评价」里点名，并在「5. 风险」说明影响）："
                + string.Join("、", Uncovered.Take(12).Select(r => r.Requirement)));
        sb.AppendLine();
        sb.AppendLine("| 需求条目 | 用例数 | 通过 | 失败 | 跳过 | 关联缺陷 |");
        sb.AppendLine("|---|---|---|---|---|---|");

        foreach (var r in Rows.Take(maxRows))
            sb.AppendLine($"| {r.Requirement} | {r.CaseCount} | {r.PassedCount} | {r.FailedCount} | {r.SkippedCount} | {r.BugIds} |");

        if (Rows.Count > maxRows)
            sb.AppendLine($"（其余 {Rows.Count - maxRows} 行略）");

        return sb.ToString();
    }

    /// <summary>从"需求条目清单 + 用例集合"构建矩阵。</summary>
    /// <param name="requirements">需求条目（标题/编号）。</param>
    /// <param name="cases">用例集合（含执行状态与缺陷关联）。</param>
    public static CoverageMatrix Build(IEnumerable<string> requirements,
                                       IEnumerable<TestCaseItem> cases,
                                       Func<TestCaseItem, IEnumerable<string>>? requirementOf = null)
    {
        var matrix = new CoverageMatrix();
        var caseList = (cases ?? Enumerable.Empty<TestCaseItem>()).ToList();
        requirementOf ??= DefaultRequirementOf;

        var rows = new Dictionary<string, CoverageRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var req in requirements ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(req)) continue;
            rows[req] = new CoverageRow { Requirement = req.Trim() };
        }

        foreach (var c in caseList)
        {
            foreach (var req in requirementOf(c))
            {
                if (string.IsNullOrWhiteSpace(req)) continue;
                if (!rows.TryGetValue(req.Trim(), out var row))
                {
                    row = new CoverageRow { Requirement = req.Trim() };
                    rows[req.Trim()] = row;
                }

                row.CaseCount++;
                switch (c.Status)
                {
                    case TestCaseStatus.Passed: row.PassedCount++; break;
                    case TestCaseStatus.Failed: row.FailedCount++; break;
                    case TestCaseStatus.Skipped: row.SkippedCount++; break;
                }

                // 缺陷号可能落在 BugId 属性，也可能在 RawData["关联Bug"]（建单时两处都写）
                string bug = !string.IsNullOrEmpty(c.BugId) ? c.BugId
                    : (c.RawData.TryGetValue("关联Bug", out var bv) ? bv?.ToString() ?? "" : "");
                if (!string.IsNullOrEmpty(bug) && !row.BugIds.Contains(bug))
                    row.BugIds += (row.BugIds.Length > 0 ? "，" : "") + bug;
            }
        }

        matrix.Rows = rows.Values.OrderByDescending(r => r.CaseCount).ThenBy(r => r.Requirement).ToList();
        return matrix;
    }

    /// <summary>默认的需求归属推导：读用例 RawData 里的"来源需求"/"需求条目"/"覆盖需求"。</summary>
    public static IEnumerable<string> DefaultRequirementOf(TestCaseItem item)
    {
        foreach (var key in new[] { "来源需求", "需求条目", "覆盖需求", "需求" })
        {
            if (item.RawData.TryGetValue(key, out var v))
            {
                var s = v?.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    foreach (var part in s.Split(new[] { '、', ',', '，', ';' }, StringSplitOptions.RemoveEmptyEntries))
                        yield return part.Trim();
                }
            }
        }
    }
}

/// <summary>覆盖矩阵的一行（一个需求条目）。</summary>
public class CoverageRow
{
    [JsonProperty("requirement")]
    public string Requirement { get; set; } = "";

    [JsonProperty("caseCount")]
    public int CaseCount { get; set; }

    [JsonProperty("passed")]
    public int PassedCount { get; set; }

    [JsonProperty("failed")]
    public int FailedCount { get; set; }

    [JsonProperty("skipped")]
    public int SkippedCount { get; set; }

    [JsonProperty("bugs")]
    public string BugIds { get; set; } = "";
}
