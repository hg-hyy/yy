using Agent.Eval;
using Core.Services;
using FluentAssertions;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// G14-A/B：评测存档 + 基线对比接线（2026-12-08）。
///
/// <para><b>背景</b>：基线对比机制（<c>EvalBaselineStore.Record</c>：比 → 决定要不要写 → 写，
/// 含"回归时不覆盖基线"）**早就写好了**，但只有门禁 <c>verify-agent-eval</c> 在用 ——
/// 产品链路 <c>EvalService.RunAsync</c> 从没调用过它，而且跑完一行都不落盘。
/// 于是"升级前后对比"只能靠历史日志碰运气，产品优势也就讲不出来。</para>
///
/// <para>这里钉的是"接线"与"存档"，不是重写对比逻辑。</para>
/// </summary>
[Collection("AppDataRoot")]
public class EvalHistoryTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;
    private readonly string? _originalBaselineRoot;

    public EvalHistoryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-eval-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);

        _originalRoot = DataRoot.Override;
        _originalBaselineRoot = EvalBaselineStore.RootOverride;

        DataRoot.Override = _root;
        EvalBaselineStore.RootOverride = Path.Combine(_root, "baseline");
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        EvalBaselineStore.RootOverride = _originalBaselineRoot;
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    private static EvalReport MakeReport(
        string fingerprint = "fp-abcdef1234567890",
        double successRate = 1.0,
        int passed = 2,
        int runs = 2,
        params (string Id, bool Pass)[] cases)
    {
        var caseReports = cases.Length == 0
            ? [("c1", true), ("c2", true)]
            : cases;

        return new EvalReport
        {
            At = DateTime.Now,
            Fingerprint = fingerprint,
            Env = "model=m1 · judge=none · prompt=h1 · tools=t1 · plan=off",
            Runs = runs,
            Passed = passed,
            SuccessRate = successRate,
            Cases = caseReports.Select(c => new EvalCaseReport
            {
                Id = c.Id,
                Runs = 1,
                Passed = c.Pass ? 1 : 0,
                SuccessRate = c.Pass ? 1.0 : 0.0,
            }).ToList(),
            Metrics =
            [
                new MetricAggregate
                {
                    Metric = "ToolCallAccuracy", Method = "exact", Runs = runs, Scored = runs, Score = successRate,
                },
            ],
        };
    }

    // ── 存档 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Save_then_load_round_trips()
    {
        var report = MakeReport();
        var id = EvalReportStore.Save(report);

        id.Should().NotBeNull();
        id.Should().Contain("fp-abcde", "文件名带指纹前 8 位，列表里一眼看出环境");

        var loaded = EvalReportStore.Load(id);
        loaded.Should().NotBeNull();
        loaded!.Fingerprint.Should().Be(report.Fingerprint);
        loaded.Cases.Should().HaveCount(2);
        loaded.Metrics.Should().ContainSingle();
    }

    [Fact]
    public void Two_runs_in_the_same_second_do_not_overwrite()
    {
        // 单条用例重跑（/eval case-007 连敲两次）会落在同一秒 —— 覆盖等于静默丢分
        var a = EvalReportStore.Save(MakeReport(passed: 2));
        var b = EvalReportStore.Save(MakeReport(passed: 1, successRate: 0.5));

        a.Should().NotBe(b);
        EvalReportStore.List().Should().HaveCount(2);
    }

    [Fact]
    public void List_returns_newest_first()
    {
        EvalReportStore.Save(MakeReport());
        Thread.Sleep(5);
        EvalReportStore.Save(MakeReport());

        var list = EvalReportStore.List();
        list.Should().HaveCount(2);
        // 按语义断言"新的在前"，而不是比文件名 —— 同一秒内两次跑会加 -1 后缀，
        // 那时文件名长短关系与时间关系不再一致（测试不该被这种实现细节绊住）。
        list[0].At.Should().BeOnOrAfter(list[1].At);
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("..\\secret")]
    [InlineData("C:/secret")]
    public void Load_rejects_ids_that_look_like_paths(string id)
    {
        // id 来自控制台输入，不能让它拼出存档目录之外的路径
        EvalReportStore.Load(id).Should().BeNull();
    }

    [Fact]
    public void List_is_empty_before_any_run()
    {
        EvalReportStore.List().Should().BeEmpty();
        EvalReportStore.Latest().Should().BeNull();
    }

    // ── 命令 ──────────────────────────────────────────────────────────────

    [Fact]
    public void History_command_explains_how_to_start()
    {
        var text = new EvalService().ListReports();

        text.Should().Contain("还没有评测历史");
        text.Should().Contain("/eval", "空列表时唯一的提示，必须说清下一步做什么");
    }

    [Fact]
    public void History_command_lists_saved_reports()
    {
        EvalReportStore.Save(MakeReport(passed: 2, runs: 2, successRate: 1.0));

        var text = new EvalService().ListReports();

        text.Should().Contain("评测历史");
        text.Should().Contain("100.0%");
        text.Should().Contain("fp-abcde");
    }

    [Fact]
    public void Status_command_says_no_baseline_yet()
    {
        var text = new EvalService().DescribeBaseline();

        text.Should().Contain("还没有基线");
        text.Should().Contain("/eval");
    }

    [Fact]
    public void Baseline_command_promotes_the_latest_report()
    {
        EvalReportStore.Save(MakeReport(passed: 1, runs: 2, successRate: 0.5));

        var service = new EvalService();
        service.SetBaselineFromLatest().Should().StartWith("✓");

        var baselines = EvalBaselineStore.ListAll();
        baselines.Should().ContainSingle();
        baselines[0].Report.SuccessRate.Should().Be(0.5);

        service.DescribeBaseline().Should().Contain("当前基线 1 份");
    }

    [Fact]
    public void Baseline_command_without_history_says_so()
    {
        new EvalService().SetBaselineFromLatest().Should().Contain("先跑一次 /eval");
    }

    // ── 对比语义（既有逻辑，但产品链路现在会调它）──────────────────────────

    [Fact]
    public void First_run_writes_a_baseline_without_judging_regression()
    {
        var cmp = EvalBaselineStore.Record(MakeReport(passed: 2));

        cmp.Comparable.Should().BeFalse("首次评测没有可比对象");
        cmp.Regressed.Should().BeFalse();
        EvalBaselineStore.ListAll().Should().ContainSingle("但基线要写下来，下次才有得比");
    }

    [Fact]
    public void Regression_is_detected_and_baseline_is_kept()
    {
        EvalBaselineStore.Record(MakeReport(passed: 2, runs: 2, successRate: 1.0));

        // 少通过一条 = 回归。★ 判据是**用例级**（`now.Passed < old.Passed`），
        //   所以必须真的让某条用例从通过变失败，只改顶层成功率是不会触发回归的。
        var cmp = EvalBaselineStore.Record(
            MakeReport(passed: 1, runs: 2, successRate: 0.5, cases: [("c1", true), ("c2", false)]));

        cmp.Comparable.Should().BeTrue();
        cmp.Regressed.Should().BeTrue();
        cmp.ToText().Should().Contain("回归");

        // ★ 基线**不被覆盖**：覆盖的那一刻"变差"就被记成新的"正常"，下次再比永远没回归
        EvalBaselineStore.ListAll()[0].Report.SuccessRate.Should().Be(1.0,
            "变差时基线保持原样，让问题一直显形");
    }

    [Fact]
    public void Changed_fingerprint_is_not_compared()
    {
        EvalBaselineStore.Record(MakeReport(fingerprint: "fp-old000000000000"));

        var cmp = EvalBaselineStore.Record(MakeReport(fingerprint: "fp-new111111111111", passed: 1, runs: 2, successRate: 0.5));

        cmp.Comparable.Should().BeFalse("换 judge/模型/提示词 = 换了一把尺子，分数不可比");
        cmp.ToText().Should().Contain("不可比");
    }

    // ── 接线（防回潮）────────────────────────────────────────────────────

    [Fact]
    public void Run_async_saves_the_report_and_records_the_baseline()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Eval", "EvalService.cs"));

        // ★ 只看**代码行**：文件里的注释大量提到 Record/Save（解释为什么这样接），
        //   直接 Contains 会被自己的注释骗过 —— 第一次跑负向验证就是这么漏的。
        var code = string.Join('\n', src.Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//")));

        code.Should().Contain("EvalReportStore.Save", "跑完必须存档，否则「这次比上次」无从谈起");
        code.Should().Contain("EvalBaselineStore.Record",
            "★ 这是 G14 的核心缺口：机制早就有，产品链路从没调用过");
    }
}
