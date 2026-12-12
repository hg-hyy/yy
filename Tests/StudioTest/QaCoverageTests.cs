using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// QA-ICM 第一个门禁（2026-12-08）：需求 → 用例覆盖。
///
/// <para><b>为什么先做它</b>：方案里"需求覆盖率 100%"是每个阶段验收的核心数字，
/// 而现在只能靠人回忆；它又是唯一不需要 JUnit/CI 就能算的门禁。</para>
///
/// <para><b>判据</b>：① 只认 <c>REQ-###</c>（三位，<c>REQ-14</c> 不算 —— 否则 014 与 14 会变成两条需求）；
/// ② 大小写归一；③ 悬空引用（用例指向不存在的需求）必须判失败，否则覆盖率虚高；
/// ④ 需求为 0 不算通过（那是"没做需求分析"，不是"全覆盖"）。</para>
/// </summary>
public class QaCoverageTests
{
    // ── 抽取 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Extracts_ids_from_frontmatter_headings_and_tables()
    {
        const string md = """
            ---
            id: REQ-014
            title: 登录支持短信验证码
            ---
            ## REQ-015 图形验证码
            | 需求 | 关联 |
            |---|---|
            | REQ-016 | 见 REQ-014 |
            """;

        QaCoverage.ExtractRequirementIds(md)
            .Should().Equal("REQ-014", "REQ-015", "REQ-016");
    }

    [Fact]
    public void Normalises_case_and_deduplicates()
    {
        QaCoverage.ExtractRequirementIds("req-014 REQ-014 Req-014")
            .Should().Equal("REQ-014");
    }

    [Theory]
    [InlineData("REQ-14")]      // 两位：与 REQ-014 会变成两条需求
    [InlineData("REQ-1234")]    // 四位
    [InlineData("REQX-014")]    // 前缀不对
    [InlineData("")]
    public void Rejects_non_canonical_ids(string text)
    {
        QaCoverage.ExtractRequirementIds(text).Should().BeEmpty();
    }

    // ── 覆盖计算 ──────────────────────────────────────────────────────────

    [Fact]
    public void Full_coverage_passes()
    {
        var report = QaCoverage.Compute(
            ["REQ-001", "REQ-002"],
            [("登录用例", ["REQ-001"]), ("注册用例", ["REQ-002", "REQ-001"])]);

        report.RequirementCount.Should().Be(2);
        report.CoveredCount.Should().Be(2);
        report.Rate.Should().Be(1.0);
        report.Uncovered.Should().BeEmpty();
        report.Dangling.Should().BeEmpty();
        report.Passed.Should().BeTrue();
    }

    [Fact]
    public void Missing_case_is_reported_as_uncovered()
    {
        var report = QaCoverage.Compute(
            ["REQ-001", "REQ-002"],
            [("登录用例", ["REQ-001"])]);

        report.Uncovered.Should().Equal("REQ-002");
        report.Passed.Should().BeFalse();
    }

    [Fact]
    public void Dangling_reference_fails_even_when_every_requirement_is_covered()
    {
        // 需求被删了但用例还指着它 ⇒ 覆盖率看着 100%，其实追溯已经断了
        var report = QaCoverage.Compute(
            ["REQ-001"],
            [("登录用例", ["REQ-001", "REQ-099"])]);

        report.Uncovered.Should().BeEmpty();
        report.Dangling.Should().ContainSingle().Which.Should().Contain("REQ-099");
        report.Passed.Should().BeFalse("悬空引用说明追溯断了，不能算通过");
    }

    [Fact]
    public void Zero_requirements_is_not_a_pass()
    {
        var report = QaCoverage.Compute([], [("登录用例", [])]);

        report.RequirementCount.Should().Be(0);
        report.Passed.Should().BeFalse("没有需求＝没做 01_requirements，不是'全覆盖'");
        QaCoverage.Format(report, "CYCLE-001").Should().Contain("没有找到任何 REQ");
    }

    [Fact]
    public void Cases_without_links_are_counted_separately()
    {
        var report = QaCoverage.Compute(["REQ-001"], [("用例A", []), ("用例B", [])]);

        report.CaseCount.Should().Be(2);
        report.LinkedCaseCount.Should().Be(0);
        QaCoverage.Format(report, "全量").Should().Contain("一条都没关联需求");
    }

    // ── 报告 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Report_states_the_missing_pieces_honestly()
    {
        var text = QaCoverage.Format(
            QaCoverage.Compute(["REQ-001", "REQ-002"], [("登录用例", ["REQ-001", "REQ-404"])]),
            "CYCLE-001");

        text.Should().Contain("需求 2 条");
        text.Should().Contain("未覆盖：REQ-002");
        text.Should().Contain("悬空引用");
        text.Should().Contain("P0 覆盖：未建模", "TestCase 没有 priority 字段，写 100% 就是假绿");
        text.Should().Contain("**未通过**");
    }

    // ── 用例字段与接线 ────────────────────────────────────────────────────

    [Fact]
    public void TestCase_defaults_to_empty_requirement_list_and_normalises_null()
    {
        new TestCase().RequirementIds.Should().NotBeNull().And.BeEmpty();

        // 老文件没有这个字段 ⇒ 反序列化后是 null（ObjectCreationHandling.Replace）
        var legacy = new TestCase { RequirementIds = null! };
        legacy.Normalize();
        legacy.RequirementIds.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void Collects_requirement_ids_from_real_files()
    {
        var dir = Path.Combine(TestRepo.Root(),
            "src", "ChatModule", "tools", "qa-gates", "tests", "fixtures", "cycle-001", "requirements");

        var ids = QaCoverage.CollectRequirementIds(dir);

        ids.Should().BeEquivalentTo(["REQ-001", "REQ-002"]);
    }

    [Fact]
    public void Sample_cycle_reaches_full_coverage()
    {
        var dir = Path.Combine(TestRepo.Root(),
            "src", "ChatModule", "tools", "qa-gates", "tests", "fixtures", "cycle-001", "requirements");

        var report = QaCoverage.Compute(
            QaCoverage.CollectRequirementIds(dir),
            [("TC-001 手机号登录", ["REQ-001"]), ("TC-002 失败锁定", ["REQ-002"])]);

        report.Passed.Should().BeTrue();
        report.Rate.Should().Be(1.0);
        QaCoverage.Format(report, "CYCLE-001").Should().Contain("结论：通过");
    }

    // ── 用例挂需求（SetCaseRequirements 的纯逻辑）──────────────────────────

    [Fact]
    public void Parses_comma_separated_requirement_ids()
    {
        var (valid, invalid) = QaCoverage.ParseRequirementIdList("REQ-001, req-002，REQ-001");

        valid.Should().Equal("REQ-001", "REQ-002");
        invalid.Should().BeEmpty();
    }

    [Fact]
    public void Reports_invalid_ids_instead_of_silently_dropping_them()
    {
        // REQ-14（两位）如果被静默丢弃，用户会以为"关联上了"，而覆盖率一点没涨
        var (valid, invalid) = QaCoverage.ParseRequirementIdList("REQ-001 REQ-14 abc");

        valid.Should().Equal("REQ-001");
        invalid.Should().BeEquivalentTo(["REQ-14", "abc"]);
    }

    [Fact]
    public void Empty_input_clears_the_list()
    {
        QaCoverage.ParseRequirementIdList("").Valid.Should().BeEmpty();
        QaCoverage.ParseRequirementIdList(null).Valid.Should().BeEmpty();
    }

    [Fact]
    public void Set_case_requirements_is_registered_as_approval_and_routed()
    {
        var tools = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        var routing = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "ToolRoutingCatalog.cs"));

        tools.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.SetCaseRequirements))",
            "它改的是产品用例库（正式产物），必须走审批档");
        routing.Should().Contain("\"SetCaseRequirements\"");
    }

    [Fact]
    public void Tool_is_registered_and_routed()
    {
        var tools = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        var routing = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "ToolRoutingCatalog.cs"));
        var lexicon = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "IntentLexicon.cs"));

        tools.Should().Contain("AIFunctionFactory.Create(BuiltinTools.CoverageGate)");
        routing.Should().Contain("\"CoverageGate\"", "不归类会变成'未收录常挂'，白占每轮 schema 预算");
        lexicon.Should().Contain("覆盖率");
    }
}
