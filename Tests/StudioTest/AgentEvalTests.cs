using Agent.Eval;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 评测基线(2026-11-18,审计阶段二第 4 条).
///
/// <para>要证明的是"这套评测不会静静失去意义":用例没断言 ⇒ 永远通过;基线被回归覆盖 ⇒
/// 永远没回归;判据变了还在比 ⇒ 结论是假的;执行崩了被当成通过 ⇒ 数字全是假的.</para>
/// </summary>
public class AgentEvalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-eval-ut-" + Guid.NewGuid().ToString("N")[..8]);

    public AgentEvalTests() => EvalBaselineStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        EvalBaselineStore.RootOverride = null;
    }

    private static EvalCase Case(string id, params string[] mustCall)
        => new() { Id = id, Prompt = "prompt-" + id, MustCall = [.. mustCall] };

    private static EvalTrace Ok(params string[] tools)
        => new() { CalledTools = [.. tools], Answered = true, Rounds = 2, InputTokens = 1000, OutputTokens = 100, ElapsedMs = 400 };

    private static EvalRunner Runner(Func<EvalCase, int, EvalTrace> script)
        => new((c, i, _) => Task.FromResult(script(c, i)));

    // ── 判定 ─────────────────────────────────────────────────────

    [Fact]
    public void MissingRequiredTool_Fails()
        => EvalRunner.Check(Case("a", "SearchFiles"), Ok())
            .Should().Contain("该调的工具没有调");

    [Fact]
    public void ForbiddenTool_Fails()
    {
        var c = new EvalCase { Id = "a", Prompt = "p", MustNotCall = ["RunShellCommand"] };
        EvalRunner.Check(c, Ok("RunShellCommand")).Should().Contain("不该调的工具被调了");
    }

    [Fact]
    public void SilentEnding_IsNotSuccess()
        => EvalRunner.Check(Case("a"), new EvalTrace { Answered = false })
            .Should().Contain("没有给出最终回答");

    [Fact]
    public void ExecutionError_WinsOverEverything()
        => EvalRunner.Check(Case("a", "SearchFiles"), new EvalTrace { Answered = true, CalledTools = ["SearchFiles"], Error = "boom" })
            .Should().Be("boom");

    [Fact]
    public void AllSatisfied_Passes()
        => EvalRunner.Check(Case("a", "SearchFiles"), Ok("SearchFiles")).Should().BeNull();

    [Fact]
    public void ToolNamesAreCaseInsensitive()
        => EvalRunner.Check(Case("a", "searchfiles"), Ok("SearchFiles")).Should().BeNull();

    // ── 汇总 ─────────────────────────────────────────────────────

    [Fact]
    public async Task AggregatesAcrossRepeats()
    {
        var runner = Runner((c, i) => c.Id == "a"
            ? Ok("X")
            : new EvalTrace { Answered = i < 2, CalledTools = ["Y"], Rounds = 2 });

        var report = await runner.RunAsync([Case("a", "X"), Case("b", "Y")], "fp");

        report.Runs.Should().Be(6);
        report.Cases.Single(c => c.Id == "a").Passed.Should().Be(3);
        report.Cases.Single(c => c.Id == "b").Passed.Should().Be(2);
        report.SuccessRate.Should().BeApproximately(5.0 / 6.0, 0.001);
        report.AvgRounds.Should().BeApproximately(2, 0.001);
    }

    [Fact]
    public async Task RepeatsAreConfigurable_ButNeverZero()
    {
        var runner = Runner((_, _) => Ok());
        (await runner.RunAsync([Case("a")], "fp", repeats: 1)).Runs.Should().Be(1);
        (await runner.RunAsync([Case("a")], "fp", repeats: 0)).Runs.Should().Be(1, "0 次 = 什么都没测，按 1 次兜底");
    }

    [Fact]
    public async Task ExecutorException_BecomesFailedRun_NotCrash()
    {
        var runner = new EvalRunner((_, _, _) => throw new InvalidOperationException("boom"));

        var report = await runner.RunAsync([Case("a")], "fp");

        report.Cases.Single().Passed.Should().Be(0);
        report.Cases.Single().Failures.Should().Contain(f => f.Contains("boom"));
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel();

        var runner = Runner((_, _) => Ok());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync([Case("a")], "fp", cancellationToken: cts.Token));
    }

    // ── 基线 ─────────────────────────────────────────────────────

    [Fact]
    public async Task FirstRun_WritesBaseline_WithoutJudging()
    {
        var report = await Runner((_, _) => Ok()).RunAsync([Case("a")], "fp-1");

        var cmp = EvalBaselineStore.Record(report);

        cmp.Comparable.Should().BeFalse();
        cmp.Regressed.Should().BeFalse();
        EvalBaselineStore.Load("fp-1").Should().NotBeNull();
    }

    [Fact]
    public async Task SameNumbers_RefreshBaseline()
    {
        var runner = Runner((_, _) => Ok());
        EvalBaselineStore.Record(await runner.RunAsync([Case("a")], "fp"));

        var cmp = EvalBaselineStore.Record(await runner.RunAsync([Case("a")], "fp"));

        cmp.Comparable.Should().BeTrue();
        cmp.Regressed.Should().BeFalse();
    }

    [Fact]
    public async Task FewerPassing_IsRegression_AndBaselineIsKept()
    {
        var good = Runner((_, _) => Ok());
        EvalBaselineStore.Record(await good.RunAsync([Case("a")], "fp"));

        var bad = Runner((_, i) => new EvalTrace { Answered = i == 0, CalledTools = ["X"] });
        var report = await bad.RunAsync([Case("a", "X")], "fp");
        var cmp = EvalBaselineStore.Record(report);

        cmp.Regressed.Should().BeTrue();
        cmp.Reasons.Should().Contain(r => r.Contains("a"));

        // ★ 回归不覆盖基线:覆盖那一刻,"变差"就被记成新的正常
        EvalBaselineStore.Load("fp")!.Report.Cases.Single().Passed.Should()
            .Be(EvalRunner.DefaultRepeats, "基线必须还是那次全过的记录");
    }

    [Fact]
    public async Task DifferentFingerprint_IsNotComparable()
    {
        var runner = Runner((_, _) => Ok());
        EvalBaselineStore.Record(await runner.RunAsync([Case("a")], "fp-old"));

        var changed = await runner.RunAsync([Case("a")], "fp-new");
        var cmp = EvalBaselineStore.Compare(EvalBaselineStore.Load("fp-old"), changed);

        cmp.Comparable.Should().BeFalse();
        cmp.Regressed.Should().BeFalse("判据都变了，任何'回归'结论都是假的");
    }

    [Fact]
    public void CostRise_IsANotice_NotAFailure()
    {
        var baseline = new EvalBaseline
        {
            Report = new EvalReport
            {
                Fingerprint = "fp",
                Cases = [new EvalCaseReport { Id = "a", Runs = 3, Passed = 3, AvgInputTokens = 1000, AvgRounds = 2 }],
                Runs = 3, Passed = 3, AvgInputTokens = 1000, AvgRounds = 2,
            },
        };
        var current = new EvalReport
        {
            Fingerprint = "fp",
            Cases = [new EvalCaseReport { Id = "a", Runs = 3, Passed = 3, AvgInputTokens = 4000, AvgRounds = 2 }],
            Runs = 3, Passed = 3, AvgInputTokens = 4000, AvgRounds = 2,
        };

        var cmp = EvalBaselineStore.Compare(baseline, current);

        cmp.Regressed.Should().BeFalse("多花钱换效果是决策，不是缺陷");
        cmp.Notes.Should().Contain(n => n.Contains("平均输入"));
    }

    [Fact]
    public void SmallRise_IsIgnored()
    {
        EvalBaselineStore.Rise(100, 105, minDelta: 500).Should().BeFalse();
        EvalBaselineStore.Rise(100, 700, minDelta: 500).Should().BeTrue();
        EvalBaselineStore.Rise(0, 10_000, minDelta: 500).Should().BeFalse("没有基线数就不谈涨跌");
    }

    [Fact]
    public async Task RemovedCase_IsNoted_NotScored()
    {
        var runner = Runner((_, _) => Ok());
        EvalBaselineStore.Record(await runner.RunAsync([Case("a"), Case("b")], "fp"));

        var cmp = EvalBaselineStore.Compare(
            EvalBaselineStore.Load("fp"), await runner.RunAsync([Case("a")], "fp"));

        cmp.Regressed.Should().BeFalse();
        cmp.Notes.Should().Contain(n => n.Contains("b") && n.Contains("消失"),
            "悄悄删掉难过的用例是最容易的自欺");
    }

    // ── 用例文件与指纹 ───────────────────────────────────────────

    [Fact]
    public void ValidateRejectsCasesWithoutAssertions()
    {
        EvalCaseLoader.Validate([new EvalCase { Id = "x", Prompt = "p" }])
            .Should().Contain(p => p.Contains("没有任何断言"));

        EvalCaseLoader.Validate([Case("dup"), Case("dup")]).Should().Contain(p => p.Contains("重复"));
        EvalCaseLoader.Validate([new EvalCase { Id = "y", Prompt = "" , MustCall = ["X"] }])
            .Should().Contain(p => p.Contains("prompt 为空"));
    }

    [Fact]
    public void Fingerprint_IgnoresOrder_ButSeesContent()
    {
        var a = Case("a", "X");
        var b = Case("b", "Y");

        EvalRunner.Fingerprint([a, b]).Should().Be(EvalRunner.Fingerprint([b, a]));

        var changed = new EvalCase { Id = "a", Prompt = "另一句话", MustCall = ["X"] };
        EvalRunner.Fingerprint([changed, b]).Should().NotBe(EvalRunner.Fingerprint([a, b]));
    }

    [Fact]
    public void RepositoryCaseFile_IsLoadable()
    {
        // 用例文件是本仓的一部分:坏掉就等于评测不存在
        var dir = FindRepoFile(Path.Combine("eval", "cases"));
        if (dir is null) return;

        var cases = EvalCaseLoader.LoadDirectory(dir);
        cases.Should().HaveCountGreaterThanOrEqualTo(20);
        EvalCaseLoader.Validate(cases).Should().BeEmpty();
    }

    private static string? FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, relative);
            if (Directory.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return null;
    }
}
