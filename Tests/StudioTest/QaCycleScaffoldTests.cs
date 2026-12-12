using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Phase 3 起步（2026-12-08）：周期骨架 + 状态汇总。
///
/// <para><b>骨架为什么必须"不覆盖"</b>：它会被反复调用（补建缺的阶段）。覆盖会让
/// "已经写好的 check.md 被人改回 todo"，等于把检查记录抹掉。</para>
///
/// <para><b>check.md 为什么初始 todo</b>：空白周期一建出来就全绿，等于把"没做"伪装成"做完"。</para>
/// </summary>
[Collection("AppDataRoot")]
public class QaCycleScaffoldTests : IDisposable
{
    private readonly string _root;

    public QaCycleScaffoldTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "qa-cycle-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    // ── 骨架 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Creates_all_seven_stages_with_context_and_todo_check()
    {
        var created = QaCycleScaffold.Create(_root, "CYCLE-001");

        created.Should().NotBeEmpty();
        foreach (var stage in QaCycleScaffold.Stages)
        {
            var context = Path.Combine(_root, "cycles", "CYCLE-001", stage, "CONTEXT.md");
            var check = Path.Combine(_root, "cycles", "CYCLE-001", stage, "check.md");

            File.Exists(context).Should().BeTrue($"{stage} 缺 CONTEXT.md");
            File.Exists(check).Should().BeTrue($"{stage} 缺 check.md");
            File.ReadAllText(check).Should().StartWith("todo",
                "空白周期不能一建出来就是 pass —— 那等于把'没做'伪装成'做完'");
        }
    }

    [Fact]
    public void Context_has_the_four_contract_sections()
    {
        QaCycleScaffold.Create(_root, "CYCLE-001");
        var text = File.ReadAllText(Path.Combine(_root, "cycles", "CYCLE-001", "05_execution", "CONTEXT.md"));

        text.Should().Contain("Inputs");
        text.Should().Contain("Process");
        text.Should().Contain("Outputs");
        text.Should().Contain("Check");
    }

    [Fact]
    public void Second_call_creates_nothing_and_preserves_edits()
    {
        QaCycleScaffold.Create(_root, "CYCLE-001");

        var check = Path.Combine(_root, "cycles", "CYCLE-001", "01_requirements", "check.md");
        File.WriteAllText(check, "pass\n\n- 检查人：QA Lead\n");

        var created = QaCycleScaffold.Create(_root, "CYCLE-001");

        created.Should().BeEmpty("已存在就什么都不建，否则会把人工写的 check 记录抹掉");
        File.ReadAllText(check).Should().Contain("pass");
    }

    [Fact]
    public void Creates_shared_factory_and_meta()
    {
        QaCycleScaffold.Create(_root, "CYCLE-002");

        File.Exists(Path.Combine(_root, "_shared", "quality-gates.md")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "_shared", "severity.md")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "_meta", "waivers.md")).Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "records", "runs")).Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "records", "bugs")).Should().BeTrue();
    }

    // ── 状态 ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("pass\n\n- 检查人：A", "pass")]
    [InlineData("todo\n\n- 检查人：", "todo")]
    [InlineData("pass | 检查人：QA 周期执行者 | 日期：2026-12-08", "pass")]
    [InlineData("", "empty")]
    [InlineData(null, "missing")]
    public void Reads_check_status_from_first_line(string? markdown, string expected)
    {
        QaWorkspaceStatus.ReadCheckStatus(markdown).Should().Be(expected);
    }

    [Theory]
    [InlineData("closed", false)]
    [InlineData("rejected", false)]
    [InlineData("fixed", true)]
    [InlineData("verified", true)]
    [InlineData(null, true)]
    public void Open_bug_is_anything_not_closed_or_rejected(string? status, bool open)
    {
        QaWorkspaceStatus.IsOpen(status).Should().Be(open);
    }

    [Fact]
    public void Status_reports_stage_progress_runs_bugs_and_coverage()
    {
        var cycles = new List<QaCycleSnapshot>
        {
            new("CYCLE-001",
            [
                ("01_requirements", "pass"),
                ("02_design_analysis", "pass"),
                ("03_test_plan", "todo"),
                ("04_test_cases", "missing"),
            ]),
        };
        var runs = new Dictionary<string, QaRunDeclared>(StringComparer.OrdinalIgnoreCase)
        {
            ["RUN-20261208-01"] = new(3, 2, 1, 0),
        };
        var bugs = new List<QaBugSnapshot> { new("BUG-031", "S2", "confirmed"), new("BUG-032", "S3", "closed") };
        var coverage = QaCoverage.Compute(["REQ-001", "REQ-002"], [("TC-1", ["REQ-001"])]);

        var text = QaWorkspaceStatus.Build("全部", cycles, runs, bugs, coverage);

        text.Should().Contain("| CYCLE-001 | 2/4 |");
        text.Should().Contain("03_test_plan(todo)");
        text.Should().Contain("04_test_cases(missing)");
        text.Should().Contain("共 1 条 ｜ 用例合计 3 ｜ 失败合计 1");
        text.Should().Contain("未关闭 1 张");
        text.Should().Contain("BUG-031");
        text.Should().NotContain("BUG-032", "已关闭的缺陷不该出现在未关闭列表里");
        text.Should().Contain("已覆盖 1（50.0%）");
    }

    [Fact]
    public void Empty_workspace_says_so_instead_of_showing_zeros()
    {
        var text = QaWorkspaceStatus.Build("全部", [], new Dictionary<string, QaRunDeclared>(), [], null);

        text.Should().Contain("还没有周期");
        text.Should().Contain("无法计算");
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Tools_are_registered_and_whitelisted()
    {
        var root = TestRepo.Root();
        var tools = File.ReadAllText(Path.Combine(root, "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        var cli = File.ReadAllText(Path.Combine(root, "src", "AgentHost", "CliRunner.cs"));
        var broker = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "QaCycleApprovalBroker.cs"));

        tools.Should().Contain("AIFunctionFactory.Create(BuiltinTools.QaStatus)");
        tools.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.InitQaCycle))");
        cli.Should().Contain("\"QaStatus\"").And.Contain("\"InitQaCycle\"");
        broker.Should().Contain("InitQaCycle");
    }
}
