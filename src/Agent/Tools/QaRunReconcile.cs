using System.Text;
using System.Xml.Linq;

namespace Agent.Tools;

/// <summary>JUnit 里的一条用例结果。</summary>
public sealed record QaRunCase(
    string Suite,
    string Name,
    string ClassName,
    string Outcome,
    string? Requirement,
    string? BugId,
    string? Message);

/// <summary>JUnit 汇总（实际值）。</summary>
public sealed record QaRunSummary(
    int Total,
    int Passed,
    int Failed,
    int Skipped,
    IReadOnlyList<QaRunCase> Failures);

/// <summary>运行记录里**声明的**数字（`run.md` frontmatter）。null = 没写。</summary>
public sealed record QaRunDeclared(
    int? Total,
    int? Passed,
    int? Failed,
    int? Skipped);

/// <summary>
/// 执行对账（2026-12-08，QA-ICM Phase 2 的第一个门禁）。
///
/// <para><b>为什么必须有</b>：报告里最容易出的错不是"结论写错"，而是**数字与证据对不上**——
/// 从 JUnit/Excel 手抄进报告，抄错一处整份报告就不可信。这里做的是"先对账再写结论"：
/// 声明值（<c>run.md</c>）与证据值（<c>junit.xml</c>）逐项比，不一致就 fail，
/// 不允许写"通过"。</para>
///
/// <para><b>为什么不复用 <c>TestReportExporter</c></b>：它是**写** JUnit 的
/// （`ExportJUnit`），没有解析入口；而这里要读 CI 产出的任意 JUnit（可能不是本产品生成的）。</para>
/// </summary>
public static class QaRunReconcile
{
    /// <summary>
    /// 解析 JUnit 里的**全部**用例（含通过的）。给"复跑验证"用：
    /// 判断某条用例在某次运行里是 passed 还是 failed，光看失败列表不够。
    /// </summary>
    public static IReadOnlyList<QaRunCase> ParseJUnitCases(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return Array.Empty<QaRunCase>();

        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new InvalidOperationException("JUnit 没有根节点");
        var suites = root.Name.LocalName == "testsuites"
            ? root.Elements().Where(e => e.Name.LocalName == "testsuite").ToList()
            : [root];

        var all = new List<QaRunCase>();
        foreach (var suite in suites)
        {
            var suiteName = (string?)suite.Attribute("name") ?? "";
            foreach (var testcase in suite.Elements().Where(e => e.Name.LocalName == "testcase"))
            {
                var failure = testcase.Elements().FirstOrDefault(e => e.Name.LocalName is "failure" or "error");
                var skip = testcase.Elements().FirstOrDefault(e => e.Name.LocalName == "skipped");

                all.Add(new QaRunCase(
                    suiteName,
                    (string?)testcase.Attribute("name") ?? "",
                    (string?)testcase.Attribute("classname") ?? "",
                    failure is not null ? "failed" : skip is not null ? "skipped" : "passed",
                    (string?)testcase.Attribute("requirement"),
                    failure is null ? null : (string?)failure.Attribute("bug"),
                    failure is null ? null : (string?)failure.Attribute("message")));
            }
        }

        return all;
    }

    /// <summary>解析 JUnit XML（`testsuites` 或单个 `testsuite` 都认）。</summary>
    public static QaRunSummary ParseJUnit(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return new QaRunSummary(0, 0, 0, 0, Array.Empty<QaRunCase>());

        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new InvalidOperationException("JUnit 没有根节点");

        var suites = root.Name.LocalName == "testsuites"
            ? root.Elements().Where(e => e.Name.LocalName == "testsuite").ToList()
            : [root];

        int total = 0, passed = 0, failed = 0, skipped = 0;
        var failures = new List<QaRunCase>();

        foreach (var suite in suites)
        {
            var suiteName = (string?)suite.Attribute("name") ?? "";

            foreach (var testcase in suite.Elements().Where(e => e.Name.LocalName == "testcase"))
            {
                total++;
                var name = (string?)testcase.Attribute("name") ?? "";
                var className = (string?)testcase.Attribute("classname") ?? "";
                var requirement = (string?)testcase.Attribute("requirement");

                var failure = testcase.Elements().FirstOrDefault(e => e.Name.LocalName is "failure" or "error");
                var skip = testcase.Elements().FirstOrDefault(e => e.Name.LocalName == "skipped");

                string outcome;
                if (failure is not null)
                {
                    outcome = "failed";
                    failed++;
                    failures.Add(new QaRunCase(
                        suiteName, name, className, outcome, requirement,
                        (string?)failure.Attribute("bug"),
                        (string?)failure.Attribute("message")));
                }
                else if (skip is not null)
                {
                    outcome = "skipped";
                    skipped++;
                }
                else
                {
                    outcome = "passed";
                    passed++;
                }
            }
        }

        return new QaRunSummary(total, passed, failed, skipped, failures);
    }

    /// <summary>
    /// 从 <c>run.md</c> 的 frontmatter 读声明值。只认标量键，不引第三方 YAML 库
    /// （这些字段是整数，解析失败就留 null ⇒ 对账时报"未声明"，不会假装 0）。
    /// </summary>
    public static QaRunDeclared ParseDeclared(string? runMarkdown)
    {
        var map = ParseFrontmatter(runMarkdown);
        int? Get(string key) => map.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : null;

        return new QaRunDeclared(Get("total"), Get("passed"), Get("failed"), Get("skipped"));
    }

    /// <summary>
    /// 解析 YAML frontmatter 的**标量键**（够用即可：这些卡片只有 id/status/逗号列表）。
    ///
    /// <para>不引第三方 YAML：多一个依赖只为读 8 个字段不划算，而且我们的卡片格式是自己定的，
    /// 出现嵌套时应当报错而不是"猜着解析"。</para>
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseFrontmatter(string? markdown)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(markdown)) return map;

        var text = markdown.Replace("\r\n", "\n");
        if (!text.StartsWith("---", StringComparison.Ordinal)) return map;

        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return map;

        foreach (var line in text[3..end].Split('\n'))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var key = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim().Trim('"', '\'');
            if (key.Length > 0) map[key] = value;
        }

        return map;
    }

    /// <summary>
    /// 对账。**任何一项对不上都算失败**，并且要求声明值自身自洽
    /// （total = passed+failed+skipped）—— 否则"总数对上了、分项错"也会溜过去。
    /// </summary>
    public static (bool Passed, IReadOnlyList<string> Problems) Compare(QaRunDeclared declared, QaRunSummary actual)
    {
        var problems = new List<string>();

        if (declared.Total is null && declared.Passed is null && declared.Failed is null && declared.Skipped is null)
        {
            problems.Add("运行记录没有声明 total/passed/failed/skipped，无法对账（先写 run.md 的 frontmatter）");
            return (false, problems);
        }

        if (declared.Total is int dt)
        {
            var sum = (declared.Passed ?? 0) + (declared.Failed ?? 0) + (declared.Skipped ?? 0);
            if (declared.Passed is not null || declared.Failed is not null || declared.Skipped is not null)
            {
                if (dt != sum)
                    problems.Add($"声明值自身不一致：total={dt} ≠ passed+failed+skipped={sum}");
            }
        }

        void Cmp(string label, int? declaredValue, int actualValue)
        {
            if (declaredValue is int d && d != actualValue)
                problems.Add($"{label}：声明 {d} ≠ 证据 {actualValue}");
        }

        Cmp("total", declared.Total, actual.Total);
        Cmp("passed", declared.Passed, actual.Passed);
        Cmp("failed", declared.Failed, actual.Failed);
        Cmp("skipped", declared.Skipped, actual.Skipped);

        return (problems.Count == 0, problems);
    }

    /// <summary>人读 + 模型读的对账报告；结论一行可直接抄进 <c>check.md</c>。</summary>
    public static string Format(string scope, QaRunDeclared declared, QaRunSummary actual,
                               IReadOnlyList<string> problems)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### 执行对账（{scope}）");
        sb.AppendLine($"证据：{actual.Total} 条 ｜ passed {actual.Passed} ｜ failed {actual.Failed} ｜ skipped {actual.Skipped}");
        sb.AppendLine($"声明：total {Show(declared.Total)} ｜ passed {Show(declared.Passed)} ｜ failed {Show(declared.Failed)} ｜ skipped {Show(declared.Skipped)}");

        if (actual.Total == 0)
            sb.AppendLine("⚠ 证据里没有任何 testcase —— 检查 junit.xml 是否为空或路径不对。");

        if (actual.Failures.Count > 0)
        {
            sb.AppendLine($"失败 {actual.Failures.Count} 条：");
            foreach (var f in actual.Failures.Take(15))
            {
                sb.AppendLine($"  - {f.Name}"
                            + (string.IsNullOrWhiteSpace(f.Requirement) ? "（⚠ 未标需求）" : $"（{f.Requirement}）")
                            // ★ 措辞：JUnit 的 bug 属性是**可选标注**，没标不代表没分诊 ——
                            //   分诊的权威判据是 BugGate。写成"无 Bug"会让人以为漏单。
                            + (string.IsNullOrWhiteSpace(f.BugId) ? "（⚠ JUnit 未标 bug，以 BugGate 为准）" : $"（{f.BugId}）")
                            + (string.IsNullOrWhiteSpace(f.Message) ? "" : $"：{Trim(f.Message!)}"));
            }
            if (actual.Failures.Count > 15)
                sb.AppendLine($"  …（共 {actual.Failures.Count} 条，只列前 15）");
        }

        // ★ 措辞必须精确：**对账通过 ≠ 测试通过**。前者只说"数字对得上"，
        //   后者要看失败用例有没有分诊。混为一谈就会出"对账通过 ⇒ 报告写全绿"的假结论。
        sb.AppendLine(problems.Count == 0
            ? "结论：对账通过（声明值与证据逐项一致）"
              + (actual.Failed > 0 ? $"——注意：仍有 {actual.Failed} 条失败用例需进 06_bug_triage，对账通过不等于测试通过" : "")
            : "结论：**未通过** —— " + string.Join("；", problems));
        return sb.ToString().TrimEnd();

        static string Show(int? v) => v is null ? "（未声明）" : v.ToString()!;
        static string Trim(string s) => s.Length <= 80 ? s : s[..80] + "…";
    }
}
