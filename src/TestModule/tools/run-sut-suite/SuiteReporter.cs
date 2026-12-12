using System.Text;
using Core.Enums;
using Core.Models;
using Newtonsoft.Json;

namespace RunSutSuite;

/// <summary>
/// 执行结果汇总与报告输出（Markdown + JSON）。
///
/// ★ 口径修正：产品把"人工放弃/跳过"的步骤也记成 ✅ 步骤完成、用例也记成"通过"，
///   这里按**真实结果**重新判定：任何"人工跳过/熔断/失败"字样的步骤都算该步骤不通过，
///   用例只要有一处不通过即记为"不通过"，避免报告粉饰。
/// </summary>
internal static class SuiteReporter
{
    public sealed class Result
    {
        public int Total { get; set; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Steps { get; set; }
        public int StepsPassed { get; set; }
        public int StepsFailed { get; set; }
        /// <summary>★ 未执行步骤数（登录/前置失败时会出现）——既不算通过也不算失败。</summary>
        public int StepsNotRun { get; set; }
        /// <summary>★ 被跳过的步骤数（人工跳过/幂等预检）。</summary>
        public int StepsSkipped { get; set; }
        /// <summary>★ 完全没执行的用例数（分片/断点续跑之外的用例——它们不代表任何结论）。</summary>
        public int NotRunCases { get; set; }
        public string Markdown { get; set; } = "";
        public string Json { get; set; } = "";
    }

    private static bool IsBadStep(TestCaseStep st)
    {
        // ★ 2026-10-29（B1 复验暴露）：**没执行**的步骤绝不能被当成通过。
        //   实测事故：登录/前置失败导致 52 条用例 175 步全为 NotRun，
        //   旧实现只判 Blocked/Skipped → 报告写出"52/52 全通过、175/175 步骤通过"，
        //   假绿 100%，比产品自身的假绿更危险（这份报告会直接交给甲方）。
        if (st.Status == TestStepStatus.NotRun) return true;
        if (st.Status == TestStepStatus.Blocked) return true;
        if (st.Status == TestStepStatus.Skipped) return true;   // ★ 跳过 = 没验成，不算通过
        var r = st.ActualResult ?? "";
        if (r.Contains("人工跳过") || r.Contains("熔断")) return true;

        // ★ 只认"工具自己吐出的失败标记"（[断言失败]/[点击失败]/[获取文本失败] …），
        //   不能用裸词"失败"判定：读取类步骤的正文里完全可能出现"失败"字样
        //   （例如审计日志里就有一条失败记录）——会把取证步骤误判成失败步骤。
        return System.Text.RegularExpressions.Regex.IsMatch(r, @"\[[^\]]*失败[^\]]*\]");
    }

    /// <summary>步骤状态图标：未执行必须与"通过"、与"跳过"都区分开。</summary>
    private static string Mark(TestCaseStep st, bool bad) => st.Status switch
    {
        TestStepStatus.Finish when !bad => "✅",
        TestStepStatus.Skipped => "⏭",
        TestStepStatus.NotRun => "⏳ 未执行",
        TestStepStatus.Blocked => "❌",
        _ => bad ? "❌" : "✅",
    };

    public static Result Build(List<TestCaseItem> items, Options opts, int executedCount = 0)
    {
        string ExecutedNote = executedCount > 0 && executedCount < items.Count
            ? $"- 本轮实际执行：**{executedCount}** 条（断点续跑/分片；队列共 {items.Count} 条）"
            : "";
        var r = new Result();
        var sb = new StringBuilder();
        var jItems = new List<object>();

        foreach (var item in items)
        {
            var badSteps = item.TestCaseSteps.Where(IsBadStep).ToList();

            // ★ 分片/断点续跑会留下整条未执行的用例：它们既不是通过也不是失败，
            //   单独记"未执行"，否则报告会把"没跑"说成"有差异"（同样是误导）。
            bool caseNotRun = item.TestCaseSteps.Count > 0
                              && item.TestCaseSteps.All(s => s.Status == TestStepStatus.NotRun);

            bool casePass = !caseNotRun && badSteps.Count == 0;

            if (caseNotRun) r.NotRunCases++;
            else if (casePass) r.Passed++;
            else r.Failed++;

            r.Total++;
            r.Steps += item.TestCaseSteps.Count;
            r.StepsPassed += caseNotRun ? 0 : item.TestCaseSteps.Count - badSteps.Count;
            r.StepsFailed += badSteps.Count(s => s.Status != TestStepStatus.NotRun);
            r.StepsNotRun += item.TestCaseSteps.Count(s => s.Status == TestStepStatus.NotRun);
            r.StepsSkipped += item.TestCaseSteps.Count(s => s.Status == TestStepStatus.Skipped);

            string caseResult = caseNotRun ? "⏳ 未执行" : casePass ? "✅ PASS" : "❌ FAIL";
            string failBrief = casePass ? "" : string.Join("；", badSteps.Take(3).Select(s =>
                $"步骤{s.StepNumber} {s.StepAction} → {Trim(s.ActualResult, 120)}"));

            sb.AppendLine($"| {caseResult} | {item.Id} | {item.Name} | {Escape(failBrief)} |");
            sb.AppendLine();

            sb.AppendLine($"<details><summary>步骤明细（{item.TestCaseSteps.Count} 步，失败 {badSteps.Count} 步）</summary>\n");
            sb.AppendLine("| # | 步骤 | 工具 | 状态 | 实际结果 |");
            sb.AppendLine("|---|------|------|------|----------|");

            var jSteps = new List<object>();
            foreach (var st in item.TestCaseSteps)
            {
                bool bad = IsBadStep(st);
                string status = Mark(st, bad);
                sb.AppendLine($"| {st.StepNumber} | {st.StepAction} | `{st.ToolName}` | {status} | {Escape(st.ActualResult)} |");

                jSteps.Add(new
                {
                    no = st.StepNumber,
                    action = st.StepAction,
                    tool = st.ToolName,
                    args = st.ToolArgs,
                    expected = st.ExpectedResult,
                    status = st.Status.ToString(),
                    passed = !bad,
                    actual = st.ActualResult,
                    error = st.ErrorMessage,
                    durationMs = st.DurationMs,
                });
            }

            sb.AppendLine("\n</details>\n");

            jItems.Add(new
            {
                id = item.Id,
                name = item.Name,
                status = casePass ? "Passed" : "Failed",
                productStatus = item.Status.ToString(),
                error = item.ErrorMessage,
                failedSteps = badSteps.Count,
                steps = jSteps,
            });
        }

        var head = new StringBuilder();
        head.AppendLine($"# 被测系统（{opts.Url}）Web 自动化测试报告");
        head.AppendLine();
        // ★ 2026-11-18 环境指纹：URL 单独一个不够 —— 同一产品不同机器/版本会给出完全不同的结论。
        //   实测：文档基线 192.168.18.149/V3.4.250124，实际跑的是 192.168.18.136/V3.0.260612，
        //   而基线机后来下线了，那批"实机校订"再也复现不出来。
        head.AppendLine($"- 被测环境：{opts.Url}　SUT 版本：**{(string.IsNullOrEmpty(opts.SutVersion) ? "未采集" : opts.SutVersion)}**");
        head.AppendLine("- 执行方式：**TestStudio TestRunView 执行链**（登录 → 菜单扫描 → PlaywrightTools 工具分发 → ScriptRunner/ReviewGate 工作流）");
        head.AppendLine($"- 执行引擎：{(string.IsNullOrEmpty(opts.EngineLabel) ? $"未探测（CDP {opts.CdpPort}）" : opts.EngineLabel)}");
        head.AppendLine($"- 用例总数：**{r.Total}**　全通过：**{r.Passed}**　有失败项：**{r.Failed}**"
                        + (r.NotRunCases > 0 ? $"　未执行：**{r.NotRunCases}**（本轮范围外）" : ""));
        if (!string.IsNullOrEmpty(ExecutedNote)) head.AppendLine(ExecutedNote);
        head.AppendLine($"- 步骤总数：**{r.Steps}**　通过：**{r.StepsPassed}**　失败：**{r.StepsFailed}**"
                        + $"　跳过：**{r.StepsSkipped}**　未执行：**{r.StepsNotRun}**");
        head.AppendLine($"- 生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        // ★ A4：把本批用例绑定的取证基线写进报告头——差异判定必须有"当时实机长什么样"的依据
        // ★ 2026-11-18：优先用运行期算出的基线说明（本次新建 / 沿用历史 vN），
        //   用例级绑定（ev）只在产品 UI 里绑过时才非空 —— 跑批场景通常没有。
        var ev = Core.Reporting.TestReportExporter.EvidenceOf(items);
        string baselineNote = !string.IsNullOrEmpty(opts.EvidenceNote)
            ? opts.EvidenceNote
            : (ev.Any ? Core.Reporting.TestReportExporter.EvidenceSummary(ev) : "");
        head.AppendLine($"- 取证基线：{(string.IsNullOrEmpty(baselineNote) ? "未绑定" : baselineNote)}");
        if (ev.IsMixed)
        {
            head.AppendLine();
            head.AppendLine($"> ⚠ **本批用例来自 {ev.Versions.Count} 个不同取证基线**"
                            + $"（{string.Join("、", ev.Versions)}）——期间被测系统发生过变化，"
                            + "结论不可直接横向比较，请按基线版本分组复跑。");
        }
        else if (string.IsNullOrEmpty(baselineNote))
        {
            head.AppendLine();
            head.AppendLine("> ⚠ **本批用例未绑定取证基线**：断言依据不可回溯，出现差异时需重新取证再判定"
                            + "（可用 `--collect-evidence auto` 生成基线到 `report/evidence-<host>-<版本>/`）。");
        }
        if (r.Steps > 0 && r.StepsNotRun == r.Steps)
        {
            head.AppendLine();
            head.AppendLine("> ⚠ **全部步骤均未执行**：执行链在登录/前置阶段就终止了"
                            + "（站点不可达、口令失效、浏览器未就绪）。"
                            + "这份报告不代表被测系统质量，请先排查环境。");
        }
        head.AppendLine();
        head.AppendLine("## 用例结果");
        head.AppendLine();
        head.AppendLine("| 结果 | 用例编号 | 用例名称 | 失败摘要 |");
        head.AppendLine("|------|----------|----------|----------|");

        // ★ A6：分组统计（默认按功能模块；--by priority/tag 时按对应维度）
        var groupStats = BuildGroupStats(items, opts);
        if (!string.IsNullOrEmpty(groupStats))
        {
            sb.Insert(0, groupStats);
        }

        sb.Insert(0, head.ToString());

        r.Markdown = sb.ToString();

        r.Json = JsonConvert.SerializeObject(new
        {
            target = opts.Url,
            generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            total = r.Total,
            passed = r.Passed,
            failed = r.Failed,
            steps = r.Steps,
            stepsPassed = r.StepsPassed,
            stepsFailed = r.StepsFailed,
            stepsSkipped = r.StepsSkipped,
            notRunCases = r.NotRunCases,
            stepsNotRun = r.StepsNotRun,
            items = jItems,
        }, Formatting.Indented);

        return r;
    }

    /// <summary>
    /// ★ A6：分组统计表。分片维度由 opts.ShardBy 决定（module 默认 / priority / tag），
    /// 让"只跑 P0"这类分片跑完能直接在报告里看到各组的通过情况。
    /// </summary>
    private static string BuildGroupStats(List<TestCaseItem> items, Options opts)
    {
        string by = (opts.ShardBy ?? "").Trim().ToLowerInvariant();
        string title = by switch
        {
            "priority" or "优先级" => "按优先级",
            "tag" or "标签" => "按标签",
            _ => "按功能模块",
        };

        string KeyOf(TestCaseItem i)
        {
            string K(string name) => i.RawData.TryGetValue(name, out var v) ? (v?.ToString() ?? "").Trim() : "";
            return by switch
            {
                "priority" or "优先级" => K("用例级别") is { Length: > 0 } p ? p : "未标注",
                "tag" or "标签" => K("标签") is { Length: > 0 } t ? t : "无标签",
                _ => K("功能模块") is { Length: > 0 } m ? m : "未分模块",
            };
        }

        var groups = items
            .GroupBy(KeyOf)
            .Select(g => new
            {
                Key = g.Key,
                Total = g.Count(),
                NotRun = g.Count(i => i.TestCaseSteps.Count > 0
                                      && i.TestCaseSteps.All(s => s.Status == TestStepStatus.NotRun)),
                Failed = g.Count(i => i.TestCaseSteps.Count > 0
                                      && !i.TestCaseSteps.All(s => s.Status == TestStepStatus.NotRun)
                                      && i.TestCaseSteps.Any(IsBadStep)),
            })
            .OrderByDescending(g => g.Total)
            .ToList();

        if (groups.Count <= 1) return "";

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"## 分组统计（{title}）");
        sb.AppendLine();
        sb.AppendLine("| 分组 | 用例数 | 通过 | 有差异 | 未执行 | 通过率(已执行) |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var g in groups)
        {
            int executed = g.Total - g.NotRun;
            int pass = executed - g.Failed;
            string rate = executed == 0 ? "-" : $"{(double)pass / executed:P0}";
            sb.AppendLine($"| {g.Key} | {g.Total} | {pass} | {g.Failed} | {g.NotRun} | {rate} |");
        }
        sb.AppendLine();
        return sb.ToString();
    }

    private static string Trim(string s, int n)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ");
        return s.Length <= n ? s : s[..n] + "…";
    }

    private static string Escape(string s)
        => (s ?? "").Replace("|", "\\|").Replace("\n", " ").Replace("\r", "");
}
