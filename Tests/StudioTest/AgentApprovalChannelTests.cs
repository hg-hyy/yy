using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// P2（2026-11-15）审批通道单测：串行化 / 取消 / fail-closed。
/// 全部注入纯函数 show + marshal，**不碰 WPF Dispatcher**，所以离线可跑。
/// </summary>
public class AgentApprovalChannelTests
{
    private static readonly ToolApprovalPrompt Prompt = new() { ToolName = "TestTool" };

    private static AgentApprovalChannel Channel(Func<ToolApprovalPrompt, bool> show)
        => new(show, f => f());

    [Fact]
    public void Request_ReturnsShowResult_AndGoesThroughInjectedMarshal()
    {
        int marshalled = 0;
        var ch = new AgentApprovalChannel(_ => true, f => { marshalled++; return f(); });

        ch.Request(Prompt).Should().BeTrue();
        marshalled.Should().Be(1);
        AgentApprovalChannel.PendingCount.Should().Be(0);
    }

    [Fact]
    public void Request_ShowThrows_ReturnsFalse_FailClosed()
    {
        var ch = Channel(_ => throw new InvalidOperationException("dialog not initialized"));
        ch.Request(Prompt).Should().BeFalse();
        AgentApprovalChannel.PendingCount.Should().Be(0);
    }

    [Fact]
    public void Request_NullPrompt_ReturnsFalse()
    {
        Channel(_ => true).Request(null!).Should().BeFalse();
    }

    [Fact]
    public void Request_AlreadyCancelled_ReturnsFalse()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        int shown = 0;
        var ch = Channel(_ => { shown++; return true; });
        ch.Request(Prompt, cts.Token).Should().BeFalse("取消一律按拒绝，不许放行");
        shown.Should().Be(0);
    }

    [Fact]
    public async Task RequestAsync_QueuedRequest_IsReleasedAsDeniedOnCancellation()
    {
        // 模拟「用户点停止」：另一个 Agent 的弹窗还开着，本请求排在闸门后面。
        //
        // ★★ 2026-12-01 审计：这条用例原来用 "Task.Delay(20) 抢闸门 + CancellationTokenSource(70) 超时"
        //   驱动，整批测试并发跑时**随机失败**（second 变成 true）。根因是两处时序假设：
        //   ① 线程池排队可能让 second 反而先拿到闸门；② 更隐蔽 —— `CancellationTokenSource(ms)`
        //   靠定时器回调，闸门释放（150ms）可能早于取消回调落地，于是 second 合法地拿到闸门。
        //   现在改成三个显式信号：first 自己报告"已持有闸门"、取消用**同步 Cancel()**、
        //   first 由测试放行。整条用例没有任何"睡够时间"的假设。
        using var gateHeld = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);

        var ch = Channel(_ =>
        {
            gateHeld.Set();
            releaseFirst.Wait(TimeSpan.FromSeconds(10));
            return true;
        });

        var first = Task.Run(() => ch.Request(Prompt));
        gateHeld.Wait(TimeSpan.FromSeconds(5))
            .Should().BeTrue("first 必须先拿到闸门，否则这条用例测的是另一条路径");

        using var cts = new CancellationTokenSource();
        var secondTask = ch.RequestAsync(Prompt, cts.Token);

        await Task.Delay(50);                       // 只用于"让它排上队"，不影响判定
        secondTask.IsCompleted.Should().BeFalse("闸门被 first 占着，second 必须还在排队");

        cts.Cancel();                               // 同步取消，不依赖定时器
        var second = await secondTask;

        second.Should().BeFalse("排队中取消 = 拒绝，不能挂到 TimeoutMins");

        releaseFirst.Set();
        (await first).Should().BeTrue();
        AgentApprovalChannel.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task RequestAsync_SerializesConcurrentRequests()
    {
        int current = 0, max = 0;
        object sync = new();

        var ch = Channel(_ =>
        {
            int now = Interlocked.Increment(ref current);
            lock (sync) { if (now > max) max = now; }
            Thread.Sleep(25);
            Interlocked.Decrement(ref current);
            return true;
        });

        var results = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => ch.RequestAsync(Prompt)));

        results.Should().OnlyContain(r => r);
        max.Should().Be(1, "进程级闸门：同一时刻只允许一个审批弹窗");
        AgentApprovalChannel.PendingCount.Should().Be(0);
    }
}
