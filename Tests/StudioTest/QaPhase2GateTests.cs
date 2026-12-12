using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Phase 2 后两个门禁（2026-12-08）：失败分诊 + 报告审计。
///
/// <para><b>分诊</b>回答"每条失败有没有人接手"；<b>审计</b>回答"报告的数字能不能复算"。
/// 两者都是"提交前必须红过一遍"的判据，不是给人看的报告。</para>
/// </summary>
public class QaPhase2GateTests
{
    // ── 失败分诊 ──────────────────────────────────────────────────────────

    private static QaRunCase Failure(string name, string? requirement = null)
        => new("suite", name, "class", "failed", requirement, null, "boom");

    [Fact]
    public void Uncovered_failure_fails_the_gate()
    {
        var (passed, problems) = QaBugGate.Evaluate(
            [Failure("[TC_LOCK_002] 锁定提示可见")], "RUN-20261208-01", [], []);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("未分诊"));
    }

    [Fact]
    public void Bug_card_covers_the_failure()
    {
        var card = QaBugGate.ParseBugCard("""
            ---
            id: BUG-031
            severity: S2
            priority: P0
            status: confirmed
            case: TC_LOCK_002
            run: RUN-20261208-01
            ---
            # 锁定提示没出现
            """);

        var (passed, problems) = QaBugGate.Evaluate(
            [Failure("[TC_LOCK_002] 锁定提示可见")], "RUN-20261208-01", [card], []);

        passed.Should().BeTrue(string.Join("；", problems));
    }

    [Fact]
    public void Waiver_covers_only_its_own_run()
    {
        var waivers = QaBugGate.ParseWaivers("""
            # 豁免
            - RUN-20261208-01 / TC_LOCK_002：已知环境问题（张三，2026-12-31）
            """);

        QaBugGate.Evaluate([Failure("[TC_LOCK_002] 锁定提示可见")], "RUN-20261208-01", [], waivers)
            .Passed.Should().BeTrue();

        // 换一轮运行就不该被这条豁免罩住
        QaBugGate.Evaluate([Failure("[TC_LOCK_002] 锁定提示可见")], "RUN-20261208-02", [], waivers)
            .Passed.Should().BeFalse();
    }

    [Fact]
    public void Invalid_bug_card_fields_are_reported()
    {
        var card = QaBugGate.ParseBugCard("""
            ---
            id: BUG-032
            severity: 高
            status: 待确认
            ---
            """);

        var (passed, problems) = QaBugGate.Evaluate([], "RUN-1", [card], []);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("severity"));
        problems.Should().Contain(p => p.Contains("status"));
        problems.Should().Contain(p => p.Contains("缺 case"));
        problems.Should().Contain(p => p.Contains("缺 run"));
    }

    [Theory]
    [InlineData("verified", null, "verified_run")]
    [InlineData("closed", null, "verified_run")]
    [InlineData("verified", "RUN-20261201-01", "不存在")]
    public void Closing_a_bug_requires_a_real_verifying_run(string status, string? verifiedRun, string expected)
    {
        // ★ 不许空口关闭：verified/closed 意味着"复跑过、问题没了"，必须有真实的 verified_run
        var card = QaBugGate.ParseBugCard($"""
            ---
            id: BUG-040
            severity: S2
            priority: P0
            status: {status}
            case: TC_LOCK_002
            run: RUN-20261208-01
            {(verifiedRun is null ? "" : $"verified_run: {verifiedRun}")}
            ---
            """);

        var (passed, problems) = QaBugGate.Evaluate([], "RUN-20261208-01", [card], [],
            new HashSet<string>(["RUN-20261208-01"], StringComparer.OrdinalIgnoreCase));

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("BUG-040") && p.Contains(expected));
    }

    [Fact]
    public void Verified_bug_with_existing_run_passes()
    {
        var card = QaBugGate.ParseBugCard("""
            ---
            id: BUG-041
            severity: S2
            priority: P0
            status: verified
            case: TC_LOCK_002
            run: RUN-20261208-01
            verified_run: RUN-20261208-02
            ---
            """);

        QaBugGate.Evaluate([], "RUN-20261208-01", [card], [],
            new HashSet<string>(["RUN-20261208-01", "RUN-20261208-02"], StringComparer.OrdinalIgnoreCase))
            .Passed.Should().BeTrue();
    }

    [Fact]
    public void Verified_requires_the_case_to_actually_pass_in_that_run()
    {
        // ★ 只查"运行存在"还能被糊弄：拿一条失败的运行当复跑证据，报告照样显示 verified
        var card = QaBugGate.ParseBugCard("""
            ---
            id: BUG-042
            severity: S2
            priority: P0
            status: verified
            case: TC_LOCK_002
            run: RUN-20261208-01
            verified_run: RUN-20261208-02
            ---
            """);

        var outcomes = new Dictionary<string, IReadOnlyList<QaRunCase>>(StringComparer.OrdinalIgnoreCase)
        {
            ["RUN-20261208-02"] = [new QaRunCase("s", "[TC_LOCK_002] 锁定提示可见", "c", "failed", "REQ-002", null, "x")],
        };

        var (passed, problems) = QaBugGate.Evaluate([], "RUN-20261208-01", [card], [],
            new HashSet<string>(["RUN-20261208-01", "RUN-20261208-02"], StringComparer.OrdinalIgnoreCase),
            rid => outcomes.GetValueOrDefault(rid));

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("仍是 failed") && p.Contains("不能判 verified"));
    }

    [Fact]
    public void Verified_with_a_passing_run_passes()
    {
        var card = QaBugGate.ParseBugCard("""
            ---
            id: BUG-043
            severity: S2
            priority: P0
            status: verified
            case: TC_LOCK_002
            run: RUN-20261208-01
            verified_run: RUN-20261208-02
            ---
            """);

        var outcomes = new Dictionary<string, IReadOnlyList<QaRunCase>>(StringComparer.OrdinalIgnoreCase)
        {
            ["RUN-20261208-02"] = [new QaRunCase("s", "[TC_LOCK_002] 锁定提示可见", "c", "passed", "REQ-002", null, null)],
        };

        QaBugGate.Evaluate([], "RUN-20261208-01", [card], [],
            new HashSet<string>(["RUN-20261208-01", "RUN-20261208-02"], StringComparer.OrdinalIgnoreCase),
            rid => outcomes.GetValueOrDefault(rid))
            .Passed.Should().BeTrue();
    }

    [Fact]
    public void Repro_runs_must_exist()
    {
        var card = QaBugGate.ParseBugCard("""
            ---
            id: BUG-044
            severity: S2
            priority: P0
            status: confirmed
            case: TC_LOCK_002
            run: RUN-20261208-01
            repro_runs: RUN-20261208-01, RUN-20260999-01
            ---
            """);

        var (passed, problems) = QaBugGate.Evaluate([], "RUN-20261208-01", [card], [],
            new HashSet<string>(["RUN-20261208-01"], StringComparer.OrdinalIgnoreCase));

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("RUN-20260999-01") && p.Contains("repro_runs"));
    }

    // ── 报告审计 ──────────────────────────────────────────────────────────

    private static Dictionary<string, QaRunDeclared> Runs() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["RUN-20261208-01"] = new QaRunDeclared(3, 2, 1, 0),
    };

    [Fact]
    public void Report_with_existing_refs_and_matching_numbers_passes()
    {
        var report = """
            ---
            id: RPT-20261208-01
            cycle: CYCLE-001
            source_runs: RUN-20261208-01
            source_bugs: BUG-031
            total: 3
            passed: 2
            failed: 1
            skipped: 0
            ---
            # 测试报告
            本轮执行见 RUN-20261208-01，失败项见 BUG-031。
            """;

        var (passed, problems) = QaReportAudit.Audit(report, Runs(), ["BUG-031"]);

        passed.Should().BeTrue(string.Join("；", problems));
    }

    [Fact]
    public void Dangling_run_reference_fails()
    {
        var report = """
            ---
            source_runs: RUN-20260101-09
            ---
            # 报告
            """;

        var (passed, problems) = QaReportAudit.Audit(report, Runs(), []);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("RUN-20260101-09"));
    }

    [Fact]
    public void Numbers_must_equal_the_sum_of_source_runs()
    {
        var report = """
            ---
            source_runs: RUN-20261208-01
            total: 5
            passed: 5
            failed: 0
            ---
            # 报告
            """;

        var (passed, problems) = QaReportAudit.Audit(report, Runs(), []);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("total"));
        problems.Should().Contain(p => p.Contains("passed"));
    }

    [Fact]
    public void Claiming_all_passed_with_failures_is_caught()
    {
        var report = """
            ---
            source_runs: RUN-20261208-01
            ---
            # 报告
            本轮全部通过。
            """;

        var (passed, problems) = QaReportAudit.Audit(report, Runs(), []);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("全部通过"));
    }

    [Fact]
    public void Same_cycle_run_that_is_not_referenced_is_reported()
    {
        // 报告只引 -01，而 -02 属于同一周期却没进报告 ⇒ 漏报一轮，数字看起来自洽但少了一轮
        var report = """
            ---
            cycle: CYCLE-001
            source_runs: RUN-20261208-01
            ---
            # 报告
            见 RUN-20261208-01。
            """;

        var runCycles = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["RUN-20261208-01"] = "CYCLE-001",
            ["RUN-20261208-02"] = "CYCLE-001",
            ["RUN-20261201-01"] = "CYCLE-000",   // 别的周期，不该被要求
        };

        var (passed, problems) = QaReportAudit.Audit(report, Runs(), [], runCycles);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("RUN-20261208-02") && p.Contains("漏报"));
        problems.Should().NotContain(p => p.Contains("RUN-20261201-01"));
    }

    [Fact]
    public void Missing_source_runs_is_reported()
    {
        var (passed, problems) = QaReportAudit.Audit("# 只有正文，没有 frontmatter", Runs(), []);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("source_runs"));
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Tools_are_registered_routed_and_whitelisted()
    {
        var root = TestRepo.Root();
        var tools = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        var routing = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "ToolRoutingCatalog.cs"));
        var cli = File.ReadAllText(Path.Combine(root, "src", "AgentHost", "CliRunner.cs"));
        var broker = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "QaCycleApprovalBroker.cs"));

        tools.Should().Contain("AIFunctionFactory.Create(BuiltinTools.BugGate)");
        tools.Should().Contain("AIFunctionFactory.Create(BuiltinTools.ReportAudit)");
        tools.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.IngestRun))");
        routing.Should().Contain("\"BugGate\"").And.Contain("\"ReportAudit\"");

        // 无人值守工具面是白名单：新增工具必须同步，否则"写了等于没写"
        cli.Should().Contain("\"BugGate\"").And.Contain("\"ReportAudit\"").And.Contain("\"IngestRun\"");
        broker.Should().Contain("IngestRun", "它写 QaWorkspace/records/runs，需要 broker 放行");
    }
}
