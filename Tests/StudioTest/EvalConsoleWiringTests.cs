using Agent.Eval;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 控制台 <c>/eval</c> 的支撑件（2026-12-02）：用例目录定位 + 摘要文本 + 服务层的"没用例/没匹配"。
///
/// <para>真跑一轮需要模型端点，所以这里只钉**不依赖模型**的那部分：
/// ① 目录解析顺序（数据根 → 发行库 → 仓库）；② 摘要每行都能被断言；
/// ③ 服务层在"没目录 / 没匹配"时给出可执行的话，而不是抛异常。</para>
/// </summary>
public class EvalConsoleWiringTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-eval-" + Guid.NewGuid().ToString("N")[..8]);

    public EvalConsoleWiringTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        EvalCasePaths.Override = null;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    private static EvalReport Report(params EvalCaseReport[] cases)
    {
        var report = new EvalReport
        {
            Cases = cases.ToList(),
            Runs = cases.Sum(c => c.Runs),
            Passed = cases.Sum(c => c.Passed),
        };
        report.SuccessRate = report.Runs == 0 ? 0 : (double)report.Passed / report.Runs;
        return report;
    }

    // ── 摘要 ─────────────────────────────────────────────────────────────

    [Fact]
    public void Digest_AllPassed_SaysSoInOneLine()
    {
        var text = EvalDigestText.Build(Report(
            new EvalCaseReport { Id = "c1", Runs = 1, Passed = 1, SuccessRate = 1 },
            new EvalCaseReport { Id = "c2", Runs = 1, Passed = 1, SuccessRate = 1 }));

        text.Should().Contain("2 条用例");
        text.Should().Contain("成功率 100.0%");
        text.Should().Contain("未通过：无");
    }

    [Fact]
    public void Digest_ListsFailedCases_WithReason_AndTruncates()
    {
        var cases = Enumerable.Range(1, 8).Select(i => new EvalCaseReport
        {
            Id = "c" + i,
            Runs = 1,
            Passed = 0,
            SuccessRate = 0,
            Failures = ["没调用 SearchFiles"],
        }).ToArray();

        var text = EvalDigestText.Build(Report(cases));

        text.Should().Contain("未通过 8 条");
        text.Should().Contain("c1 0/1 — 没调用 SearchFiles");
        text.Should().Contain("还有 3 条未列出", "默认最多列 5 条，其余折叠 —— 控制台不能刷屏");
    }

    [Fact]
    public void Digest_Metrics_DistinguishesUnscoredFromZero()
    {
        var report = Report(new EvalCaseReport { Id = "c1", Runs = 1, Passed = 1, SuccessRate = 1 });
        report.Metrics.Add(new MetricAggregate { Metric = "topic_adherence", Method = "keyword", Runs = 1, Scored = 1, Score = 0.9 });
        report.Metrics.Add(new MetricAggregate { Metric = "task_completion", Method = "judge", Runs = 1, Scored = 0, Missing = "没有判定器" });

        var text = EvalDigestText.Build(report);

        text.Should().Contain("topic_adherence 0.90（keyword）");
        text.Should().Contain("task_completion 未评分", "把「没做体检」显示成 0 分是最容易骗过自己的那种数");
    }

    // ── 目录解析 ─────────────────────────────────────────────────────────

    [Fact]
    public void Paths_OverrideWins()
    {
        EvalCasePaths.Override = _root;

        EvalCasePaths.Resolve().Should().Be(_root);
        EvalCasePaths.Hint.Should().Contain("eval/cases", "找不到用例时要说清该往哪放");
    }

    [Fact]
    public void Paths_NoCases_FallsBackToAHintPath()
    {
        EvalCasePaths.Override = Path.Combine(_root, "not-exist");

        EvalCasePaths.Resolve().Should().Be(EvalCasePaths.Override, "不存在的目录也要返回，调用方据此提示");
    }

    // ── 服务层（不跑模型的那几条路径）──────────────────────────────────────

    [Fact]
    public async Task Service_NoCaseDirectory_ExplainsWhereToPutThem()
    {
        EvalCasePaths.Override = Path.Combine(_root, "missing");

        var text = await new EvalService().RunAsync(() => throw new InvalidOperationException("不该走到 Agent"), null);

        text.Should().Contain("没找到评测用例目录");
        text.Should().Contain("eval/cases");
    }

    [Fact]
    public async Task Service_EmptyDirectory_SaysNoCases()
    {
        EvalCasePaths.Override = _root;   // 空目录

        var text = await new EvalService().RunAsync(() => throw new InvalidOperationException("不该走到 Agent"), null);

        text.Should().Contain("没有可用的评测用例");
    }

    [Fact]
    public async Task Service_UnknownCaseId_ListsAvailableOnes()
    {
        EvalCasePaths.Override = _root;
        File.WriteAllText(Path.Combine(_root, "cases.json"), """
        [ { "id": "c-login", "prompt": "打开登录页" }, { "id": "c-search", "prompt": "搜索文件" } ]
        """);

        var text = await new EvalService().RunAsync(() => throw new InvalidOperationException("不该走到 Agent"), "nope");

        text.Should().Contain("没有匹配的用例");
        text.Should().Contain("c-login", "要顺手把可用 id 列出来，否则用户只能去翻文件");
    }

    [Fact]
    public void Service_HasCases_ReflectsDirectory()
    {
        EvalCasePaths.Override = _root;
        var service = new EvalService();

        service.HasCases.Should().BeFalse("空目录不算有用例");

        File.WriteAllText(Path.Combine(_root, "cases.json"), """[ { "id": "c1", "prompt": "x" } ]""");
        service.HasCases.Should().BeTrue();
    }
}
