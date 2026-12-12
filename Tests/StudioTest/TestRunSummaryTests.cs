// ─────────────────────────────────────────────────────────────────────────────
// TestRunSummaryTests —— 测试执行结果通道（2026-11-15）
//
// 修的是"模型问不出结果"：以前 RunSelectedTestCases 只回"已指令执行"，
// GetExecutionStatus 只回"运行中/空闲"。现在执行结束会推一份快照，工具能等到它。
//
// 这里守三条：
//   ① 结果必须**带失败用例名**（只说"失败 1 条"等于让模型再问一次）；
//   ② 超时必须返回"仍在运行"而不是抛异常/假装成功；
//   ③ 已经跑完时再等，必须立刻返回（不能又等 90 秒）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class TestRunSummaryTests
{
    private static TestRunSummary Finished(int total, int passed, int failed, int skipped = 0,
        int skipSteps = 0, params string[] failedItems)
        => new(false, false, DateTimeOffset.Now.AddSeconds(-12), DateTimeOffset.Now,
            total, passed, failed, skipped, skipSteps, failedItems);

    [Fact]
    public void Describe_AllPassed_GivesCountsOnly()
    {
        var text = Finished(5, 5, 0).Describe();

        text.Should().Contain("通过 5").And.Contain("失败 0");
        text.Should().NotContain("失败用例", "没有失败就别开这个话头");
    }

    [Fact]
    public void Describe_ListsFailedCaseNames()
    {
        var text = Finished(5, 3, 2, failedItems: ["登录-弱密码", "订单-超时"]).Describe();

        text.Should().Contain("登录-弱密码").And.Contain("订单-超时",
            "不带名字的失败统计等于让模型再问一次");
    }

    [Fact]
    public void Describe_CapsFailureNamesAtTen()
    {
        var items = Enumerable.Range(1, 13).Select(i => $"用例{i}").ToArray();
        var text = Finished(13, 0, 13, failedItems: items).Describe();

        text.Should().Contain("用例10").And.Contain("等 13 条", "再多也别把几十个名字全塞进上下文");
        text.Should().NotContain("用例11");
    }

    [Fact]
    public void Describe_SkippedIsNotCountedAsPassed()
    {
        // 假绿的最后一环：含被跳过步骤的用例既不算通过也不算失败
        var text = Finished(4, 2, 1, skipped: 1, skipSteps: 3).Describe();

        text.Should().Contain("含跳过 1（跳过 3 步，不计通过）");
    }

    [Fact]
    public void Describe_Running_SaysSoAndForbidsConclusion()
    {
        var running = TestRunSummary.RunningSnapshot(DateTimeOffset.Now.AddSeconds(-30), 6);

        var text = running.Describe();
        text.Should().Contain("仍在运行").And.Contain("共 6 条");
        text.Should().Contain("不要重复启动").And.Contain("不要在没有结果时下结论",
            "不加这句模型就会编一个结果");
    }

    [Fact]
    public void Describe_Cancelled_IsNotReportedAsCompleted()
    {
        var cancelled = new TestRunSummary(false, true, DateTimeOffset.Now.AddSeconds(-5),
            DateTimeOffset.Now, 8, 3, 0, 0, 0, Array.Empty<string>());

        cancelled.Describe().Should().StartWith("测试被中止");
    }

    [Fact]
    public async Task WaitForRun_ReturnsSummary_WhenRunCompletesMeanwhile()
    {
        var bridge = new TestBridgeProvider();
        bridge.BeginRun(3);

        var waiting = bridge.WaitForRunAsync(TimeSpan.FromSeconds(5));

        // 模拟执行结束（VM 在 finally 里会这么做）
        await Task.Delay(50);
        bridge.CompleteRun(Finished(3, 3, 0));

        var summary = await waiting;

        summary.Running.Should().BeFalse();
        summary.Passed.Should().Be(3);
        summary.StartedAt.Should().NotBe(default, "VM 没填开始时间时，由 BeginRun 的记录补齐");
    }

    [Fact]
    public async Task WaitForRun_TimesOut_WithRunningSnapshot_NotException()
    {
        var bridge = new TestBridgeProvider();
        bridge.BeginRun(4);

        var summary = await bridge.WaitForRunAsync(TimeSpan.FromMilliseconds(120));

        summary.Running.Should().BeTrue("超时是正常状态，不是错误");
        summary.Total.Should().Be(4);
        bridge.RunningFor.Should().NotBeNull();
    }

    [Fact]
    public async Task WaitForRun_ReturnsImmediately_WhenAlreadyFinished()
    {
        var bridge = new TestBridgeProvider();
        bridge.BeginRun(2);
        bridge.CompleteRun(Finished(2, 2, 0));

        var started = DateTime.UtcNow;
        var summary = await bridge.WaitForRunAsync(TimeSpan.FromSeconds(30));

        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(2),
            "已经跑完还等 30 秒 = 把一轮对话白挂住");
        summary.Passed.Should().Be(2);
        bridge.RunningFor.Should().BeNull("跑完之后不该再显示'已运行 N 秒'");
    }
}
