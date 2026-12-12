using System.Text;
using System.Xml;
using Core.Enums;
using Core.Models;

namespace Core.Reporting;

/// <summary>
/// 测试执行结果的标准报告导出（2026-10-29）。
///
/// 为什么需要：
///   * 之前**全仓没有任何标准报告导出**（JUnit / HTML 都没有）→ 接 CI 只能自己解析日志；
///   * 报告里"人工跳过"与"通过"视觉上无法区分（假绿）；
///   * 失败原因只有自由文本，无法按类别聚合统计。
///
/// 本导出器把这三件事一次解决：
///   1) JUnit XML —— CI（Jenkins/GitLab/GitHub Actions）可直接消费；
///   2) HTML 摘要 —— 人看，含失败分类聚合；
///   3) 三态区分 —— passed / failed / skipped，绝不把跳过记成通过。
/// </summary>
public static class TestReportExporter
{
    /// <summary>导出 JUnit XML（每个用例一条 testcase；跳过记为 skipped，不记 failure）。</summary>
    /// <param name="coverage">
    /// 需求覆盖矩阵（可选）。传入后：① 每个 testcase 带 <c>requirement</c> 属性（来自用例「来源需求」），
    /// CI 侧可按需求聚合；② testsuite 的 properties 带覆盖率与"未覆盖需求"清单。
    /// </param>
    public static string ExportJUnit(IEnumerable<TestCaseItem> items, string outputPath,
                                     string? suiteName = null, string? targetUrl = null,
                                     CoverageMatrix? coverage = null)
    {
        var list = (items ?? Enumerable.Empty<TestCaseItem>()).ToList();
        var suite = string.IsNullOrWhiteSpace(suiteName) ? "TestStudio 自动化测试" : suiteName!;

        var sb = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            Indent = true,
            Encoding = new UTF8Encoding(false),
        };

        using (var sw = new Utf8StringWriter(sb))
        using (var writer = XmlWriter.Create(sw, settings))
        {
            writer.WriteStartElement("testsuites");
            writer.WriteAttributeString("name", suite);
            writer.WriteAttributeString("tests", list.Count.ToString());
            writer.WriteAttributeString("failures", list.Count(i => EffStatus(i) == TestCaseStatus.Failed).ToString());
            writer.WriteAttributeString("skipped", list.Count(i => EffStatus(i) == TestCaseStatus.Skipped).ToString());
            writer.WriteAttributeString("errors", "0");
            writer.WriteAttributeString("time", "0");

            writer.WriteStartElement("testsuite");
            writer.WriteAttributeString("name", suite);
            writer.WriteAttributeString("tests", list.Count.ToString());
            writer.WriteAttributeString("failures", list.Count(i => EffStatus(i) == TestCaseStatus.Failed).ToString());
            writer.WriteAttributeString("skipped", list.Count(i => EffStatus(i) == TestCaseStatus.Skipped).ToString());
            writer.WriteAttributeString("errors", "0");
            writer.WriteAttributeString("timestamp", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"));
            if (!string.IsNullOrWhiteSpace(targetUrl))
                writer.WriteAttributeString("hostname", targetUrl!);

            // ★ 需求覆盖率 + 取证基线进 properties（CI 可用 xpath 直接取值；未覆盖需求单列，便于卡口）
            var evidence = EvidenceOf(list);
            if ((coverage is not null && coverage.Rows.Count > 0) || evidence.Any)
            {
                writer.WriteStartElement("properties");
                if (coverage is not null && coverage.Rows.Count > 0)
                {
                    WriteProperty(writer, "coverage.requirements", coverage.TotalRequirements.ToString());
                    WriteProperty(writer, "coverage.covered", coverage.CoveredRequirements.ToString());
                    WriteProperty(writer, "coverage.rate", coverage.CoverageRate.ToString("P0",
                        System.Globalization.CultureInfo.InvariantCulture));
                    var uncovered = coverage.Uncovered.Select(r => r.Requirement).ToList();
                    if (uncovered.Count > 0)
                        WriteProperty(writer, "coverage.uncovered", string.Join("、", uncovered));
                }
                // ★ A4：结论要能回溯到"当时实机长什么样"；混用多版基线时必须显式暴露
                if (evidence.Any)
                {
                    WriteProperty(writer, "evidence.baseline", string.Join(",", evidence.Versions));
                    if (evidence.Hashes.Count > 0)
                        WriteProperty(writer, "evidence.fingerprint", string.Join(",", evidence.Hashes));
                    if (evidence.UnboundCases > 0)
                        WriteProperty(writer, "evidence.unbound", evidence.UnboundCases.ToString());
                    if (evidence.IsMixed)
                        WriteProperty(writer, "evidence.mixed", "true");
                }
                writer.WriteEndElement(); // properties
            }

            foreach (var item in list)
            {
                writer.WriteStartElement("testcase");
                writer.WriteAttributeString("name", item.DisplayName);
                writer.WriteAttributeString("classname", item.Name ?? "TestCase");
                writer.WriteAttributeString("time", "0");

                // ★ 反查入口：用例声明的来源需求直接挂在 testcase 上（JUnit 扩展属性，标准消费方忽略即可）
                var reqs = RequirementsOf(item);
                if (reqs.Count > 0)
                    writer.WriteAttributeString("requirement", string.Join("、", reqs));

                switch (EffStatus(item))
                {
                    case TestCaseStatus.Failed:
                        writer.WriteStartElement("failure");
                        writer.WriteAttributeString("message", FirstError(item) ?? "用例失败");
                        writer.WriteAttributeString("type", FailureType(item));
                        string bugId = BugIdOf(item);
                        if (!string.IsNullOrEmpty(bugId))
                            writer.WriteAttributeString("bug", bugId);
                        writer.WriteCData(Detail(item));
                        writer.WriteEndElement();
                        break;

                    case TestCaseStatus.Skipped:
                        writer.WriteStartElement("skipped");
                        writer.WriteAttributeString("message", "用例含被跳过步骤，需人工复核");
                        writer.WriteEndElement();
                        break;
                }

                writer.WriteEndElement(); // testcase
            }

            writer.WriteEndElement(); // testsuite
            writer.WriteEndElement(); // testsuites
        }

        var full = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, sb.ToString(), new UTF8Encoding(false));
        return full;
    }

    /// <summary>导出 HTML 摘要报告（人看：统计 + 失败分类聚合 + 需求覆盖矩阵 + 步骤明细）。</summary>
    public static string ExportHtml(IEnumerable<TestCaseItem> items, string outputPath,
                                    string? suiteName = null, string? targetUrl = null,
                                    string? productName = null, string? versionName = null,
                                    CoverageMatrix? coverage = null)
    {
        var list = (items ?? Enumerable.Empty<TestCaseItem>()).ToList();
        var suite = string.IsNullOrWhiteSpace(suiteName) ? "TestStudio 自动化测试" : suiteName!;

        int passed = list.Count(i => EffStatus(i) == TestCaseStatus.Passed);
        int failed = list.Count(i => EffStatus(i) == TestCaseStatus.Failed);
        int skipped = list.Count(i => EffStatus(i) == TestCaseStatus.Skipped);
        int totalSteps = list.Sum(i => i.TestCaseSteps.Count);
        int passSteps = list.Sum(i => i.TestCaseSteps.Count(s => s.Status == TestStepStatus.Finish));
        int skipSteps = list.Sum(i => i.TestCaseSteps.Count(s => s.Status == TestStepStatus.Skipped));
        int failSteps = list.Sum(i => i.TestCaseSteps.Count(s => s.Status == TestStepStatus.Blocked));

        // ★ 失败分类聚合（结构化失败码）
        var byCategory = list
            .SelectMany(i => i.TestCaseSteps)
            .Where(s => s.Status == TestStepStatus.Blocked || s.Status == TestStepStatus.Skipped)
            .GroupBy(s => string.IsNullOrEmpty(s.FailureCategory) ? "未分类" : s.FailureCategory)
            .OrderByDescending(g => g.Count())
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine($"<title>{Esc(suite)} - 测试报告</title><style>");
        sb.AppendLine("body{font-family:'Microsoft YaHei',Segoe UI,sans-serif;margin:24px;color:#1f2937;background:#f8fafc}");
        sb.AppendLine("h1{font-size:20px;margin:0 0 4px}h2{font-size:16px;margin:28px 0 10px}");
        sb.AppendLine(".cards{display:flex;gap:12px;flex-wrap:wrap;margin:16px 0}");
        sb.AppendLine(".card{background:#fff;border:1px solid #e5e7eb;border-radius:8px;padding:12px 16px;min-width:120px}");
        sb.AppendLine(".num{font-size:22px;font-weight:600}.lbl{font-size:12px;color:#6b7280}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;background:#fff;font-size:13px}");
        sb.AppendLine("th,td{border:1px solid #e5e7eb;padding:6px 8px;text-align:left;vertical-align:top}");
        sb.AppendLine("th{background:#f1f5f9}.pass{color:#16a34a}.fail{color:#dc2626}.skip{color:#d97706}");
        sb.AppendLine("details{margin:4px 0}summary{cursor:pointer;color:#1d4ed8}");
        sb.AppendLine(".meta{color:#6b7280;font-size:12px}");
        sb.AppendLine(".warn{background:#fffbeb;border:1px solid #f59e0b;color:#92400e;padding:8px 12px;"
            + "border-radius:6px;margin:12px 0;font-size:13px}</style></head><body>");

        sb.AppendLine($"<h1>{Esc(suite)}</h1>");
        var evidenceHtml = EvidenceOf(list);
        sb.AppendLine($"<div class=\"meta\">生成时间 {DateTime.Now:yyyy-MM-dd HH:mm:ss}"
            + (string.IsNullOrWhiteSpace(targetUrl) ? "" : $" ｜ 目标 {Esc(targetUrl!)}")
            + (string.IsNullOrWhiteSpace(productName) ? "" : $" ｜ 产品 {Esc(productName!)}")
            + (string.IsNullOrWhiteSpace(versionName) ? "" : $" / {Esc(versionName!)}")
            + $" ｜ 取证基线 {Esc(EvidenceSummary(evidenceHtml))}"
            + "</div>");

        // ★ A4：混用多版基线 / 完全未绑基线，都要在报告顶部说清，避免"拿旧基线的结论评新系统"
        if (evidenceHtml.IsMixed)
        {
            sb.AppendLine($"<div class=\"warn\">⚠ 本批次用例来自 <b>{evidenceHtml.Versions.Count}</b> 个不同取证基线"
                + $"（{Esc(string.Join("、", evidenceHtml.Versions))}）——被测系统在期间发生过变化，"
                + "结论不可直接横向比较，请按基线版本分组复跑。</div>");
        }
        else if (!evidenceHtml.Any)
        {
            sb.AppendLine("<div class=\"warn\">⚠ 本批次用例<b>未绑定取证基线</b>——无法回溯"
                + "\"断言依据的是哪一版实机\"，出现差异时需重新取证再判定。</div>");
        }

        sb.AppendLine("<div class=\"cards\">");
        sb.AppendLine($"<div class=\"card\"><div class=\"num\">{list.Count}</div><div class=\"lbl\">用例总数</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num pass\">{passed}</div><div class=\"lbl\">通过</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num fail\">{failed}</div><div class=\"lbl\">失败</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num skip\">{skipped}</div><div class=\"lbl\">含跳过</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num\">{totalSteps}</div><div class=\"lbl\">步骤总数</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num pass\">{passSteps}</div><div class=\"lbl\">步骤通过</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num fail\">{failSteps}</div><div class=\"lbl\">步骤失败</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"num skip\">{skipSteps}</div><div class=\"lbl\">步骤跳过</div></div>");
        sb.AppendLine("</div>");

        if (byCategory.Count > 0)
        {
            sb.AppendLine("<h2>失败 / 跳过分类聚合</h2><table><tr><th>分类</th><th>次数</th><th>可重试</th></tr>");
            foreach (var g in byCategory)
            {
                bool retryable = g.Any(s => s.IsRetryableFailure);
                sb.AppendLine($"<tr><td>{Esc(g.Key)}</td><td>{g.Count()}</td><td>{(retryable ? "是" : "否")}</td></tr>");
            }
            sb.AppendLine("</table>");
        }

        // ★ 缺陷清单（贯通"用例 → 缺陷单"）
        var bugged = list.Where(i => !string.IsNullOrEmpty(BugIdOf(i))).ToList();
        if (bugged.Count > 0)
        {
            sb.AppendLine("<h2>关联缺陷单</h2><table><tr><th>用例</th><th>缺陷编号</th><th>失败分类</th></tr>");
            foreach (var i in bugged)
            {
                var fs = i.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Blocked);
                sb.AppendLine($"<tr><td>{Esc(i.DisplayName)}</td><td><b>{Esc(BugIdOf(i))}</b></td>"
                    + $"<td>{Esc(fs?.FailureCategory ?? "")}</td></tr>");
            }
            sb.AppendLine("</table>");
        }

        // ★ 需求 ↔ 用例覆盖矩阵（回答"需求有没有被验证、漏了哪些"）
        var reqAnchor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var caseAnchor = new Dictionary<TestCaseItem, string>(ReferenceEqualityComparer.Instance);
        for (int ci = 0; ci < list.Count; ci++) caseAnchor[list[ci]] = $"case-{ci + 1}";

        if (coverage is not null && coverage.Rows.Count > 0)
        {
            for (int ri = 0; ri < coverage.Rows.Count; ri++)
                reqAnchor[coverage.Rows[ri].Requirement] = $"req-{ri + 1}";

            sb.AppendLine("<h2 id=\"coverage\">需求 ↔ 用例覆盖矩阵</h2>");
            sb.AppendLine($"<div class=\"meta\">需求条目 {coverage.TotalRequirements} 项 ｜ 已覆盖 {coverage.CoveredRequirements} 项 ｜ "
                + $"覆盖率 <b>{coverage.CoverageRate:P0}</b> ｜ 未覆盖/未验证 {coverage.Uncovered.Count} 项</div>");
            sb.AppendLine("<table><tr><th>#</th><th>需求条目</th><th>用例数</th><th>通过</th><th>失败</th><th>跳过</th><th>关联缺陷</th><th>涉及用例</th></tr>");
            for (int ri = 0; ri < coverage.Rows.Count; ri++)
            {
                var r = coverage.Rows[ri];
                var caseLinks = list
                    .Where(c => RequirementsOf(c).Contains(r.Requirement, StringComparer.OrdinalIgnoreCase))
                    .Select(c => $"<a href=\"#{caseAnchor[c]}\">{Esc(c.DisplayName)}</a>")
                    .ToList();
                string reqCls = r.CaseCount == 0 ? "skip" : r.FailedCount > 0 ? "fail" : "pass";
                sb.AppendLine($"<tr id=\"req-{ri + 1}\"><td>{ri + 1}</td><td class=\"{reqCls}\">{Esc(r.Requirement)}</td>"
                    + $"<td>{r.CaseCount}</td><td>{r.PassedCount}</td>"
                    + $"<td class=\"{(r.FailedCount > 0 ? "fail" : "")}\">{r.FailedCount}</td>"
                    + $"<td class=\"{(r.SkippedCount > 0 ? "skip" : "")}\">{r.SkippedCount}</td>"
                    + $"<td>{Esc(r.BugIds)}</td>"
                    + $"<td>{(caseLinks.Count == 0 ? "<span class=\"skip\">无用例覆盖</span>" : string.Join("、", caseLinks))}</td></tr>");
            }
            sb.AppendLine("</table>");

            if (coverage.Uncovered.Count > 0)
            {
                sb.AppendLine("<div class=\"meta skip\">⚠ 未覆盖/未验证需求（需排期或明确标注「本期不实现」）："
                    + Esc(string.Join("、", coverage.Uncovered.Select(r => r.Requirement))) + "</div>");
            }
        }

        sb.AppendLine("<h2>用例明细</h2>");
        foreach (var item in list)
        {
            // ★ 有效状态：因失败被"跳过"的用例必须按失败呈现（否则报告一片绿）
            var eff = EffStatus(item);
            string cls = eff switch
            {
                TestCaseStatus.Passed => "pass",
                TestCaseStatus.Failed => "fail",
                TestCaseStatus.Skipped => "skip",
                _ => ""
            };
            string mark = eff switch
            {
                TestCaseStatus.Passed => "✅",
                TestCaseStatus.Failed => "❌",
                TestCaseStatus.Skipped => "⏭",
                _ => "·"
            };
            string statusText = eff == item.Status ? item.Status.ToString()
                                                  : $"{item.Status}→{eff}（因失败被跳过）";
            string bugCell = string.IsNullOrEmpty(BugIdOf(item))
                ? ""
                : $" <span class=\"fail\">[{Esc(BugIdOf(item))}]</span>";
            // ★ 反查入口：用例 → 来源需求（点回矩阵对应行）
            var caseReqs = RequirementsOf(item);
            string reqCell = caseReqs.Count == 0
                ? " <span class=\"meta\">（未标注来源需求）</span>"
                : " <span class=\"meta\">需求："
                  + string.Join("、", caseReqs.Select(q => reqAnchor.TryGetValue(q, out var aid)
                        ? $"<a href=\"#{aid}\">{Esc(q)}</a>" : Esc(q)))
                  + "</span>";
            sb.AppendLine($"<details id=\"{caseAnchor[item]}\"><summary>{mark} {Esc(item.DisplayName)} <span class=\"{cls}\">[{statusText}]</span>{bugCell}{reqCell}</summary>");
            sb.AppendLine("<table><tr><th>#</th><th>步骤</th><th>工具</th><th>状态</th><th>分类</th><th>实际结果</th></tr>");
            foreach (var st in item.TestCaseSteps)
            {
                string s2 = st.Status switch
                {
                    TestStepStatus.Finish => "<span class=\"pass\">通过</span>",
                    TestStepStatus.Blocked => "<span class=\"fail\">失败</span>",
                    TestStepStatus.Skipped => "<span class=\"skip\">跳过</span>",
                    _ => "未运行"
                };
                sb.AppendLine($"<tr><td>{st.StepNumber}</td><td>{Esc(st.StepAction)}</td><td><code>{Esc(st.ToolName)}</code></td>"
                    + $"<td>{s2}</td><td>{Esc(st.FailureCategory)}</td><td>{Esc(Trunc(st.ActualResult, 300))}</td></tr>");
            }
            sb.AppendLine("</table></details>");
        }

        sb.AppendLine("</body></html>");

        var full = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, sb.ToString(), new UTF8Encoding(false));
        return full;
    }

    /// <summary>让 XML 声明里的编码与实际写出的字节一致（否则 XDocument.Load 会报编码不匹配）。</summary>
    private sealed class Utf8StringWriter : StringWriter
    {
        private readonly StringBuilder _builder;

        public Utf8StringWriter(StringBuilder builder) : base() => _builder = builder;

        public override Encoding Encoding => new UTF8Encoding(false);

        public override void Write(char value) => _builder.Append(value);
        public override void Write(string? value) => _builder.Append(value);
        public override void Write(char[] buffer, int index, int count) => _builder.Append(buffer, index, count);
    }

    /// <summary>取用例声明「来源需求」的唯一来源（用例 RawData 里 来源需求/需求条目/覆盖需求/需求）。</summary>
    private static List<string> RequirementsOf(TestCaseItem item)
        => CoverageMatrix.DefaultRequirementOf(item)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// 有效状态：把"因为失败才被跳过"的用例还原成 **失败**。
    ///
    /// 为什么：无人值守跑批时，某步断言失败 → 执行链自动跳过该步续跑 → 用例最终记为
    /// <see cref="TestCaseStatus.Skipped"/>（"含跳过"）。如果报告直接按 Skipped 导出，
    /// JUnit 会把它算成 skipped → **CI 一片绿，实际有 9 条真实失败**（2026-10-29 实测）。
    /// 判据：跳过的步骤里带 `原始失败`（MarkStepSkipped 会写入原始原因）。
    /// </summary>
    private static TestCaseStatus EffStatus(TestCaseItem item)
    {
        if (item.Status != TestCaseStatus.Skipped) return item.Status;

        bool failedThenSkipped = item.TestCaseSteps.Any(s =>
            s.Status == TestStepStatus.Skipped
            && (s.ActualResult ?? "").Contains("原始失败"));

        return failedThenSkipped ? TestCaseStatus.Failed : TestCaseStatus.Skipped;
    }

    private static void WriteProperty(XmlWriter writer, string name, string value)
    {
        writer.WriteStartElement("property");
        writer.WriteAttributeString("name", name);
        writer.WriteAttributeString("value", value);
        writer.WriteEndElement();
    }

    /// <summary>取用例关联的缺陷单号（建单时回填到 BugId / RawData["关联Bug"]）。</summary>
    private static string BugIdOf(TestCaseItem item)
    {
        if (!string.IsNullOrEmpty(item.BugId)) return item.BugId;
        if (item.RawData.TryGetValue("关联Bug", out var v) && v?.ToString() is string s && s.Length > 0)
            return s;
        return "";
    }

    /// <summary>本批次用例绑定的取证基线（A4：结论必须能回溯到"当时实机长什么样"）。</summary>
    public sealed class EvidenceInfo
    {
        /// <summary>去重后的基线版本号（如 v1 / v2）；用例未绑定时为空。</summary>
        public List<string> Versions { get; } = new();
        /// <summary>去重后的基线指纹。</summary>
        public List<string> Hashes { get; } = new();
        /// <summary>未绑定基线的用例数。</summary>
        public int UnboundCases { get; set; }
        /// <summary>用例总数。</summary>
        public int TotalCases { get; set; }
        /// <summary>本批次混用了多个基线版本 → 结论不可直接横向比较。</summary>
        public bool IsMixed => Versions.Count > 1;
        /// <summary>有基线绑定（至少一条）。</summary>
        public bool Any => Versions.Count > 0;
    }

    /// <summary>从用例的 RawData（取证基线版本 / 取证基线指纹）聚合出批次级基线信息。</summary>
    public static EvidenceInfo EvidenceOf(IEnumerable<TestCaseItem> items)
    {
        var info = new EvidenceInfo();
        foreach (var item in items ?? Enumerable.Empty<TestCaseItem>())
        {
            info.TotalCases++;
            string ver = RawString(item, "取证基线版本");
            string hash = RawString(item, "取证基线指纹");
            if (ver.Length == 0 && hash.Length == 0) { info.UnboundCases++; continue; }
            if (ver.Length > 0 && !info.Versions.Contains(ver, StringComparer.OrdinalIgnoreCase))
                info.Versions.Add(ver);
            if (hash.Length > 0 && !info.Hashes.Contains(hash, StringComparer.OrdinalIgnoreCase))
                info.Hashes.Add(hash);
        }
        return info;
    }

    private static string RawString(TestCaseItem item, string key)
        => item.RawData.TryGetValue(key, out var v) ? (v?.ToString() ?? "").Trim() : "";

    /// <summary>基线的一句话描述（报告 meta 行 / JUnit 属性共用）。</summary>
    public static string EvidenceSummary(EvidenceInfo info)
    {
        if (!info.Any) return "未绑定取证基线";
        string ver = string.Join("/", info.Versions);
        string hash = info.Hashes.Count == 1 ? info.Hashes[0] : $"{info.Hashes.Count} 个指纹";
        string tail = info.UnboundCases > 0 ? $"（另有 {info.UnboundCases}/{info.TotalCases} 条未绑定）" : "";
        return $"{ver}（指纹 {hash}）{tail}";
    }

    private static string FirstError(TestCaseItem item)
        => item.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Blocked)?.ErrorMessage
           ?? item.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Skipped
                                                     && (s.ActualResult ?? "").Contains("原始失败"))?.ActualResult
           ?? item.ErrorMessage;

    private static string FailureType(TestCaseItem item)
        => item.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Blocked)?.FailureCategory
           ?? "失败";

    private static string Detail(TestCaseItem item)
    {
        var sb = new StringBuilder();
        sb.AppendLine(item.ErrorMessage ?? "");
        foreach (var st in item.TestCaseSteps.Where(s => s.Status != TestStepStatus.Finish))
        {
            sb.AppendLine($"步骤 {st.StepNumber} {st.StepAction} [{st.Status}/{st.FailureCategory}]");
            sb.AppendLine($"  期望：{(st.HasExpectedResult ? st.ExpectedResult : "（未声明，仅校验操作能完成）")}");
            sb.AppendLine($"  实际：{st.ActualResult}");
        }
        return sb.ToString();
    }

    private static string Trunc(string? s, int n)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
        return s.Length <= n ? s : s[..n] + "…";
    }

    private static string Esc(string? s)
        => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
