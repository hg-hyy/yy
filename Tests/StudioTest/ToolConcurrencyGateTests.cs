using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工具并发闸的语义（2026-12-04）。
///
/// <para><b>为什么要单测一个信号量</b>：开关打开后，"写工具到底有没有被串行化"这件事
/// 在集成测试里很难看出来 —— 并发 bug 是概率性的，跑十次可能十次都绿。
/// 这里用"同时进入的峰值数"直接量：非白名单必须恒为 1，白名单必须能 > 1。</para>
///
/// <para><b>为什么要钉白名单内容</b>：白名单是 fail-safe 的唯一支点。
/// 一旦有人把 <c>RunShellCommand</c> 或 Playwright 的点击加进去，
/// 全局并行就会直接作用在共享 page / 引擎单例上 —— 这种错误不会在编译期暴露。</para>
/// </summary>
public class ToolConcurrencyGateTests
{
    private static void Bump(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
            if (value <= seen) return;
        }
        while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    [Fact]
    public async Task NonWhitelistedTools_AreSerialized()
    {
        var current = 0;
        var peak = 0;

        var jobs = Enumerable.Range(0, 6).Select(async _ =>
        {
            using var gate = await ToolConcurrencyGate.EnterAsync("RunShellCommand", CancellationToken.None);
            Bump(ref peak, Interlocked.Increment(ref current));
            await Task.Delay(20);
            Interlocked.Decrement(ref current);
        });

        await Task.WhenAll(jobs);

        peak.Should().Be(1, "写工具必须一次只跑一个，否则共享 page / 引擎单例会直接炸");
    }

    [Fact]
    public async Task WhitelistedTools_RunConcurrently()
    {
        var current = 0;
        var peak = 0;

        var jobs = Enumerable.Range(0, 6).Select(async _ =>
        {
            using var gate = await ToolConcurrencyGate.EnterAsync("ReadFile", CancellationToken.None);
            Bump(ref peak, Interlocked.Increment(ref current));
            await Task.Delay(30);
            Interlocked.Decrement(ref current);
        });

        await Task.WhenAll(jobs);

        peak.Should().BeGreaterThan(1, "只读工具不该排队：它们正是批次并行要提速的那一类");
    }

    [Fact]
    public void Whitelist_DoesNotContainMutatingTools()
    {
        // 这几个一旦进白名单，就等于把"共享可变状态"暴露给并行
        foreach (var tool in new[]
                 {
                     "RunShellCommand", "RunScript", "CreateFile", "WriteFile",
                     "RunSelectedTestCases", "RemoteHostExec", "StartScan",
                 })
        {
            ToolConcurrencyGate.IsParallelSafe(tool).Should().BeFalse($"{tool} 有副作用或依赖共享状态");
        }
    }

    [Fact]
    public void Whitelist_ContainsTheReadOnlySet()
    {
        foreach (var tool in new[]
                 {
                     "ReadFile", "ReadExternalFile", "ListDirectory", "SearchFiles",
                     "ReadUrl", "WebSearch", "GetCurrentDateTime", "ListDeadLetters",
                 })
        {
            ToolConcurrencyGate.IsParallelSafe(tool).Should().BeTrue($"{tool} 是纯只读，应该并行");
        }
    }

    [Fact]
    public void UnknownTool_IsTreatedAsUnsafe()
    {
        // 新工具默认串行 —— 漏登记的代价是"慢一点"，不是"数据竞争"
        ToolConcurrencyGate.IsParallelSafe("SomeFutureTool").Should().BeFalse();
        ToolConcurrencyGate.IsParallelSafe(null).Should().BeFalse();
        ToolConcurrencyGate.IsParallelSafe("").Should().BeFalse();
    }
}
