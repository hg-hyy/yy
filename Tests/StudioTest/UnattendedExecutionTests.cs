using Agent.Providers;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 执行器无人值守语义(2026-11-18,L2 第 3 项).
///
/// <para>要证明四件事:
/// ① <b>单条也能无人值守</b>——"夜里只回归一条用例"过去恰好是唯一会等人的那种;
/// ② <b>本地调试仍然能介人</b>——off 优先于 AI 的显式请求,配置不该被调用方悄悄覆盖;
/// ③ <b>超时不是失败</b>——"仍在运行"要带进度,并明确让模型去查而不是重发;
/// ④ <b>进度属于本轮</b>——跑完清零,下一次开跑从 0 开始.</para>
/// </summary>
public class UnattendedExecutionTests : IDisposable
{
    public UnattendedExecutionTests() => TestExecPolicy.ResetForTests();

    public void Dispose() => TestExecPolicy.ResetForTests();

    [Fact]
    public void DefaultScopeIsBatch()
        => TestExecPolicy.DefaultScope.Should().Be(UnattendedScope.Batch,
            "本地调一条用例时人就在旁边，默认保留介入机会");

    [Theory]
    [InlineData("off", UnattendedScope.Off)]
    [InlineData("manual", UnattendedScope.Off)]
    [InlineData("single", UnattendedScope.Single)]
    [InlineData("always", UnattendedScope.Single)]
    [InlineData("batch", UnattendedScope.Batch)]
    [InlineData("乱写", UnattendedScope.Batch)]
    [InlineData(null, UnattendedScope.Batch)]
    public void ParseScopeIsSafe(string? raw, UnattendedScope expected)
        => TestExecPolicy.ParseScope(raw).Should().Be(expected);

    [Fact]
    public void SingleCase_IsInteractive_ByDefault()
    {
        TestExecPolicy.ConfigureForTests(UnattendedScope.Batch);

        var (on, reason) = TestExecPolicy.Decide(explicitRequest: false, caseCount: 1);

        on.Should().BeFalse();
        reason.Should().Contain("交互");
    }

    [Fact]
    public void SingleCase_BecomesUnattended_WhenCallerAsks()
    {
        TestExecPolicy.ConfigureForTests(UnattendedScope.Batch);

        var (on, reason) = TestExecPolicy.Decide(explicitRequest: true, caseCount: 1);

        on.Should().BeTrue("AI 调用通常是自动化场景，单条也该判红继续");
        reason.Should().Contain("显式");
    }

    [Fact]
    public void SingleScope_MakesEvenOneCaseUnattended()
    {
        TestExecPolicy.ConfigureForTests(UnattendedScope.Single);

        TestExecPolicy.Decide(explicitRequest: false, caseCount: 1).Unattended.Should().BeTrue();
    }

    [Fact]
    public void Off_WinsOverExplicitRequest()
    {
        TestExecPolicy.ConfigureForTests(UnattendedScope.Off);

        var (on, reason) = TestExecPolicy.Decide(explicitRequest: true, caseCount: 10);

        on.Should().BeFalse("本地调试时「我就想看到失败停下」，不该被调用方覆盖");
        reason.Should().Contain("off");
    }

    [Fact]
    public void Batch_WithManyCases_IsUnattended()
    {
        TestExecPolicy.ConfigureForTests(UnattendedScope.Batch);

        TestExecPolicy.Decide(explicitRequest: false, caseCount: 3).Unattended.Should().BeTrue();
    }

    // ── 超时 ≠ 失败:快照与文案 ─────────────────────────────────────────────

    [Fact]
    public void RunningSnapshot_CarriesProgress()
    {
        var snapshot = TestRunSummary.RunningSnapshot(DateTimeOffset.Now.AddSeconds(-42), total: 40, completed: 12);

        snapshot.Running.Should().BeTrue();
        snapshot.Completed.Should().Be(12);

        var text = snapshot.Describe();
        text.Should().Contain("进度 12/40");
        text.Should().Contain("不要重复启动", "重发会造成重复副作用，而模型只会照字面执行");
        text.Should().Contain("不要在没有结果时下结论");
    }

    [Fact]
    public async Task Bridge_ProgressShowsUpInTimeoutSnapshot()
    {
        var bridge = new TestBridgeProvider();

        bridge.BeginRun(10);
        bridge.UpdateProgress(4);

        var summary = await bridge.WaitForRunAsync(TimeSpan.FromMilliseconds(100));

        summary.Running.Should().BeTrue("超时是正常状态，不是失败");
        summary.Completed.Should().Be(4);
        bridge.RunningProgress!.Value.Should().Be((4, 10));
    }

    [Fact]
    public async Task Bridge_ProgressIsIgnoredWhenNotRunning()
    {
        var bridge = new TestBridgeProvider();

        bridge.UpdateProgress(9);   // 没在跑:迟到的进度不该留下脏值

        bridge.RunningProgress.Should().BeNull();

        bridge.BeginRun(3);
        bridge.RunningProgress!.Value.Should().Be((0, 3), "开跑必须从 0 开始，不能继承上一轮");
    }

    [Fact]
    public async Task Bridge_ProgressResetsOnNextRun()
    {
        var bridge = new TestBridgeProvider();

        bridge.BeginRun(2);
        bridge.UpdateProgress(2);
        bridge.CompleteRun(new TestRunSummary(false, false, DateTimeOffset.Now, DateTimeOffset.Now,
            2, 2, 0, 0, 0, []));

        bridge.BeginRun(5);
        bridge.RunningProgress!.Value.Should().Be((0, 5));
    }

    [Fact]
    public async Task Bridge_WaitStillResolvesOnCompletion_WithProgress()
    {
        var bridge = new TestBridgeProvider();
        bridge.BeginRun(2);
        bridge.UpdateProgress(1);

        var waiting = bridge.WaitForRunAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(30);
        bridge.CompleteRun(new TestRunSummary(false, false, default, DateTimeOffset.Now,
            2, 1, 1, 0, 0, ["登录失败"]));

        var summary = await waiting;

        summary.Running.Should().BeFalse();
        summary.FailedItems.Should().ContainSingle().Which.Should().Be("登录失败");
    }
}
