using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Phase 2 第一个门禁：执行对账（2026-12-08）。
///
/// <para><b>为什么先做它</b>：报告里最容易错的不是结论，而是**数字与证据对不上**——
/// 从 JUnit 手抄进报告，抄错一处整份不可信。规则是"先对账，再写结论"：
/// 声明值（`run.md`）与证据值（`junit.xml`）逐项比，不一致就不许写"通过"。</para>
///
/// <para><b>判据</b>：① 解析产品自己写的 JUnit 形状（`testsuites/testsuite/testcase`
/// + `failure/skipped` + `requirement/bug` 扩展属性）；② 声明值自身要自洽
/// （total = passed+failed+skipped）；③ 未声明 ⇒ 不算通过（不能默认 0）。</para>
/// </summary>
public class QaRunReconcileTests
{
    private static string Fixture(params string[] parts)
        => Path.Combine([TestRepo.Root(), "src", "ChatModule", "tools", "qa-gates", "tests", "fixtures", .. parts]);

    // ── JUnit 解析 ────────────────────────────────────────────────────────

    [Fact]
    public void Parses_counts_and_failures_from_product_shaped_junit()
    {
        var xml = File.ReadAllText(Fixture("runs", "RUN-20261208-01", "evidence", "junit.xml"));

        var summary = QaRunReconcile.ParseJUnit(xml);

        summary.Total.Should().Be(3);
        summary.Passed.Should().Be(2);
        summary.Failed.Should().Be(1);
        summary.Skipped.Should().Be(0);
        summary.Failures.Should().ContainSingle()
            .Which.Name.Should().Contain("锁定提示可见");
    }

    [Fact]
    public void Keeps_requirement_and_bug_annotations()
    {
        const string xml = """
            <testsuites><testsuite name="s">
              <testcase name="a" classname="c" requirement="REQ-002">
                <failure message="boom" type="Assert" bug="BUG-031"/>
              </testcase>
            </testsuite></testsuites>
            """;

        var failure = QaRunReconcile.ParseJUnit(xml).Failures.Single();

        failure.Requirement.Should().Be("REQ-002");
        failure.BugId.Should().Be("BUG-031");
        failure.Message.Should().Be("boom");
    }

    [Fact]
    public void Counts_skipped_and_error_elements()
    {
        const string xml = """
            <testsuite name="s">
              <testcase name="a" classname="c"/>
              <testcase name="b" classname="c"><skipped message="跳过"/></testcase>
              <testcase name="c" classname="c"><error message="崩了"/></testcase>
            </testsuite>
            """;

        var summary = QaRunReconcile.ParseJUnit(xml);

        summary.Total.Should().Be(3);
        summary.Passed.Should().Be(1);
        summary.Skipped.Should().Be(1);
        summary.Failed.Should().Be(1, "<error> 也算失败");
    }

    [Fact]
    public void Empty_xml_is_zero_not_a_throw()
    {
        QaRunReconcile.ParseJUnit("").Total.Should().Be(0);
        QaRunReconcile.ParseJUnit(null).Total.Should().Be(0);
    }

    // ── 声明值 ────────────────────────────────────────────────────────────

    [Fact]
    public void Parses_declared_counts_from_run_markdown()
    {
        var declared = QaRunReconcile.ParseDeclared(
            File.ReadAllText(Fixture("runs", "RUN-20261208-01", "run.md")));

        declared.Total.Should().Be(3);
        declared.Passed.Should().Be(2);
        declared.Failed.Should().Be(1);
        declared.Skipped.Should().Be(0);
    }

    [Fact]
    public void Missing_frontmatter_yields_nulls_not_zeros()
    {
        var declared = QaRunReconcile.ParseDeclared("# 没有 frontmatter 的记录");

        declared.Total.Should().BeNull("没写就是没写，默认 0 会让对账假通过");
    }

    // ── 对账 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Matching_counts_pass()
    {
        var actual = QaRunReconcile.ParseJUnit(
            File.ReadAllText(Fixture("runs", "RUN-20261208-01", "evidence", "junit.xml")));
        var declared = QaRunReconcile.ParseDeclared(
            File.ReadAllText(Fixture("runs", "RUN-20261208-01", "run.md")));

        var (passed, problems) = QaRunReconcile.Compare(declared, actual);

        passed.Should().BeTrue(string.Join("；", problems));
        problems.Should().BeEmpty();
    }

    [Fact]
    public void Mismatched_total_fails()
    {
        var actual = QaRunReconcile.ParseJUnit(
            File.ReadAllText(Fixture("runs", "RUN-20261208-02", "evidence", "junit.xml")));
        var declared = QaRunReconcile.ParseDeclared(
            File.ReadAllText(Fixture("runs", "RUN-20261208-02", "run.md")));

        var (passed, problems) = QaRunReconcile.Compare(declared, actual);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("total"));
    }

    [Fact]
    public void Self_inconsistent_declaration_fails_even_if_totals_match()
    {
        var actual = QaRunReconcile.ParseJUnit(
            File.ReadAllText(Fixture("runs", "RUN-20261208-01", "evidence", "junit.xml")));
        // total 对上了，但分项加起来是 2+1+1=4 ≠ 3
        var declared = new QaRunDeclared(3, 2, 1, 1);

        var (passed, problems) = QaRunReconcile.Compare(declared, actual);

        passed.Should().BeFalse("声明值自己都加不平，不能因为总数一样就放过");
        problems.Should().Contain(p => p.Contains("自身不一致"));
    }

    [Fact]
    public void Undeclared_run_cannot_pass()
    {
        var actual = QaRunReconcile.ParseJUnit(
            File.ReadAllText(Fixture("runs", "RUN-20261208-01", "evidence", "junit.xml")));

        var (passed, problems) = QaRunReconcile.Compare(new QaRunDeclared(null, null, null, null), actual);

        passed.Should().BeFalse();
        problems.Should().Contain(p => p.Contains("没有声明"));
    }

    [Fact]
    public void Report_flags_missing_requirement_and_bug()
    {
        var actual = QaRunReconcile.ParseJUnit("""
            <testsuite name="s"><testcase name="用例A" classname="c"><failure message="x"/></testcase></testsuite>
            """);

        var text = QaRunReconcile.Format("RUN-X", new QaRunDeclared(1, 0, 1, 0), actual, []);

        text.Should().Contain("⚠ 未标需求");
        text.Should().Contain("⚠ JUnit 未标 bug");
        text.Should().Contain("结论：对账通过");
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Tool_is_registered_and_routed()
    {
        var tools = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));
        var routing = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "ToolRoutingCatalog.cs"));

        tools.Should().Contain("AIFunctionFactory.Create(BuiltinTools.CheckRun)");
        routing.Should().Contain("\"CheckRun\"");
    }
}
