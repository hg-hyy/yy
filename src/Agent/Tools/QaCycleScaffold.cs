using System.Text;

namespace Agent.Tools;

/// <summary>
/// QA 周期的骨架与状态汇总（2026-12-08，Phase 3 起步）。
///
/// <para><b>为什么要生成骨架</b>：`CONTEXT.md` 的四段（Inputs/Process/Outputs/Check）是
/// "每步可停"的载体，但让 agent 每次自己编一遍必然漂移。骨架固定下来，
/// 阶段契约才是契约，而不是每次的即兴发挥。</para>
///
/// <para><b>为什么 check.md 初始是 <c>todo</c> 而不是 <c>pass</c></b>：空白周期一建出来就
/// 全绿，等于把"没做"伪装成"做完"。必须有人（或 agent）真的检查过才改成 <c>pass</c>。</para>
/// </summary>
public static class QaCycleScaffold
{
    /// <summary>七个阶段的目录名（顺序即流水线顺序）。</summary>
    public static readonly string[] Stages =
    [
        "01_requirements", "02_design_analysis", "03_test_plan", "04_test_cases",
        "05_execution", "06_bug_triage", "07_report",
    ];

    /// <summary>每个阶段的契约（Inputs/Process/Outputs/Check 四段）。</summary>
    private static readonly Dictionary<string, (string Title, string Body)> StageContracts = new()
    {
        ["01_requirements"] = ("需求分析", """
            - Inputs: PRD/Jira、访谈记录；`_shared/quality-gates.md`
            - Process: 拆 `REQ-###`（一条一个文件），每条写可判定的验收标准；歧义进 `open-questions.md`
            - Outputs: `requirements.md`（索引）、`open-questions.md`；需求本体落 **PRDocuments**
            - Check: 每条需求有 ID/优先级/验收标准；`CoverageGate` 能看到这些 ID
            """),
        ["02_design_analysis"] = ("详设影响分析", """
            - Inputs: 本周期需求、设计文档、代码
            - Process: 每条需求映射到设计点，写 Hits / Does not hit（不要只写 Hits）
            - Outputs: `design-analysis.md`
            - Check: 需求→设计点无遗漏；Does not hit 明确列出
            """),
        ["03_test_plan"] = ("测试方案", """
            - Inputs: 需求、影响分析、`_shared/test-strategy.md`
            - Process: 范围/不在范围、环境、准入准出、风险
            - Outputs: `test-plan.md`、`coverage-matrix.md`
            - Check: 范围与不在范围都写了；准入准出可判定
            """),
        ["04_test_cases"] = ("测试用例", """
            - Inputs: 方案、需求、`_shared/test-strategy.md`
            - Process: 用例本体落 **TestCases**（带 `requirementIds`），本目录只记"本轮纳入哪些"
            - Outputs: `check.md` 列出本轮纳入的用例与需求对应
            - Check: `CoverageGate` 覆盖率 100%（P0 需求必须有用例）
            """),
        ["05_execution"] = ("执行汇总", """
            - Inputs: `records/runs/<RUN-ID>/`（CI 或手工产出的 JUnit + run.md）
            - Process: **先对账再写结论** —— `CheckRun` 不通过就停，不要写汇总
            - Outputs: `execution-summary.md`、`unmapped.md`（对不上用例的失败）
            - Check: `CheckRun` 通过；P0 用例 100% 有结果；无未映射失败
            """),
        ["06_bug_triage"] = ("缺陷分诊", """
            - Inputs: 执行汇总、失败清单、`records/bugs/`
            - Process: 每条失败建 `BUG-*`（含 case/run/severity）或登记 `_meta/waivers.md`
            - Outputs: `triage.md`、更新 `records/bugs/*`
            - Check: `BugGate` 通过（失败 100% 有归属）；严重级符合 `_shared/severity.md`
            """),
        ["07_report"] = ("测试报告", """
            - Inputs: 方案、执行汇总、缺陷、覆盖率
            - Process: 每个数字标来源（`RUN-*`/`BUG-*`）；"未覆盖/风险"单独成段
            - Outputs: `test-report.md`（frontmatter 带 source_runs/source_bugs）
            - Check: `ReportAudit` 通过（引用存在、数字可复算、无无证据的"全部通过"）
            """),
    };

    /// <summary>
    /// 建一个空周期的骨架。**已存在的文件不覆盖**（返回的列表只含新建项）。
    /// </summary>
    public static IReadOnlyList<string> Create(string qaRoot, string cycleId)
    {
        var created = new List<string>();
        var cycleDir = Path.Combine(qaRoot, "cycles", cycleId);

        void WriteIfAbsent(string path, string content)
        {
            if (File.Exists(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            created.Add(path);
        }

        // 周期总览
        WriteIfAbsent(Path.Combine(cycleDir, "CONTEXT.md"), BuildCycleContext(cycleId));

        foreach (var stage in Stages)
        {
            var (title, body) = StageContracts[stage];
            WriteIfAbsent(Path.Combine(cycleDir, stage, "CONTEXT.md"),
                $"# {stage} — {title}\n\n{body}\n");

            // ★ 初始 todo：空白周期不该是绿的
            WriteIfAbsent(Path.Combine(cycleDir, stage, "check.md"),
                "todo\n\n- 检查人：\n- 日期：\n- 证据：\n");
        }

        // 共享工厂与元数据（只在缺失时建，避免覆盖用户内容）
        WriteIfAbsent(Path.Combine(qaRoot, "_shared", "quality-gates.md"), QualityGates);
        WriteIfAbsent(Path.Combine(qaRoot, "_shared", "severity.md"), Severity);
        WriteIfAbsent(Path.Combine(qaRoot, "_meta", "waivers.md"), Waivers);
        Directory.CreateDirectory(Path.Combine(qaRoot, "records", "runs"));
        Directory.CreateDirectory(Path.Combine(qaRoot, "records", "bugs"));

        return created;
    }

    private static string BuildCycleContext(string cycleId) => $"""
        # {cycleId} — 一个测试周期

        一个周期 = 一次可交付的测试设计 + 执行 + 结论。阶段边界就是人的检查点：
        **没有 check.md 的阶段不算完成**，`check.md` 首行不是 `pass` 也不算。

        ## 阶段

        | 阶段 | 产物 | 门禁 |
        |---|---|---|
        | 01_requirements | 需求（本体在 PRDocuments） | `CoverageGate` 能看到 REQ-### |
        | 02_design_analysis | design-analysis.md | 需求→设计点无遗漏 |
        | 03_test_plan | test-plan.md | 范围/准入准出可判定 |
        | 04_test_cases | 用例（本体在 TestCases） | `CoverageGate` 覆盖率 100% |
        | 05_execution | execution-summary.md | `CheckRun` 对账通过 |
        | 06_bug_triage | triage.md + BUG-* | `BugGate` 通过 |
        | 07_report | test-report.md | `ReportAudit` 通过 |

        ## 事实源

        - 需求本体 → `PRDocuments`；用例本体 → `TestCases`（JSON）；执行证据 → `records/runs/<RUN>/`
        - 本目录只放**过程与检查**：`CONTEXT.md`、`check.md`、`design-analysis.md`、`test-plan.md`、`execution-summary.md`、`triage.md`、`test-report.md`
        - 不要把需求/用例再抄一份到这里 —— 那会出现"改了一份另一份不动"。

        ## 不要加载

        其它周期的产物、整张 `records/` 书架、原始 CI 日志（按需读单条 run）。
        """;

    private const string QualityGates = """
        # 质量门禁

        ## 准入（开始执行前）

        - 需求有 ID 且验收标准可判定
        - 用例已关联需求（`requirementIds`），`CoverageGate` 覆盖率 100%
        - 环境与测试数据就绪

        ## 准出（写报告前）

        - `CheckRun` 对账通过（声明值 = 证据值）
        - `BugGate` 通过（失败 100% 有 Bug 或批准豁免）
        - `ReportAudit` 通过（引用存在、数字可复算）
        """;

    private const string Severity = """
        # 严重级定义

        | 级别 | 判据 | 例子 |
        |---|---|---|
        | S1 | 主流程不可用 / 数据损坏 / 安全泄露 | 登录全挂、订单数据错乱、密钥外泄 |
        | S2 | 主要功能失效但有绕过 | 锁定策略不生效、支付偶发失败 |
        | S3 | 次要功能异常 / 体验问题 | 提示文案错、排序不对 |
        | S4 | 建议 / 优化 | 文案优化、日志补充 |
        """;

    private const string Waivers = """
        # 豁免

        失败但暂不修时在这里登记（含理由/批准人/到期）。
        格式：`- RUN-xxx / TC_xxx：理由（批准人，到期 yyyy-MM-dd）`
        """;
}
