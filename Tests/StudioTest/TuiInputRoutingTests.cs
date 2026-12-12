using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// stdin 泵的生成期路由与独占（2026-12-10）。
///
/// <para>核心契约：生成期 Enter 的行交给路由（排队），不进 stdin 队列；
/// 审批/提问独占期间路由失效，行照旧进队列给独占者 —— 否则按 "2" 批准会被当插话。</para>
/// </summary>
public class TuiInputRoutingTests
{
    [Fact]
    public void Routed_lines_go_to_the_route_not_the_stdin_queue()
    {
        // 通过构造器注入路由，零竞态：读线程启动前路由就位
        var lines = new Queue<string?>(new string?[] { "插话1", "插话2", null });
        var routed = new List<string?>();
        using var pump = new ConsoleInputPump(lines.Dequeue,
            route: line => { routed.Add(line); return line is not null; });

        // 等读线程把两行都消费掉（null 会 CompleteAdding）
        Thread.Sleep(120);

        // 独占者来读：只有 EOF(null) 会漏进 stdin 队列（必须交回主循环退出），
        // 两行插话都被路由消费了、不在队列里
        var got = pump.TryReadLine(TimeSpan.FromMilliseconds(80), default, out var fromQueue);
        got.Should().BeTrue("EOF 信号要交回主循环");
        fromQueue.Should().BeNull("插话行不该出现在 stdin 队列，只有 EOF");

        routed.Should().Contain("插话1").And.Contain("插话2");
    }

    [Fact]
    public void During_exclusive_route_is_bypassed_and_lines_go_to_queue()
    {
        // 门控：行必须在独占生效之后才被读线程拿到，消除与构造/路由设置的竞态
        using var gate = new ManualResetEventSlim(false);
        var lines = new Queue<string?>(new string?[] { "2", null });
        string? Read()
        {
            gate.Wait();                       // 等独占设置完成
            return lines.Count > 0 ? lines.Dequeue() : null;
        }
        var routed = new List<string?>();
        using var pump = new ConsoleInputPump(Read, route: line => { routed.Add(line); return true; });

        pump.EnterExclusive();
        pump.IsExclusive.Should().BeTrue();
        gate.Set();                            // 放行：此时独占已生效

        var got = pump.TryReadLine(TimeSpan.FromMilliseconds(500), default, out var answer);
        got.Should().BeTrue("独占期间路由失效，行应进 stdin 队列给审批者");
        answer.Should().Be("2");
        routed.Should().BeEmpty("审批的 '2' 绝不能被当成插话排队");

        pump.ExitExclusive();
    }

    [Fact]
    public void Nested_exclusive_balances_correctly()
    {
        using var pump = new ConsoleInputPump(() => null);
        pump.RouteTo(_ => true);

        pump.EnterExclusive();
        pump.EnterExclusive();
        pump.IsExclusive.Should().BeTrue();
        pump.ExitExclusive();
        pump.IsExclusive.Should().BeTrue("还有一层独占没退");
        pump.ExitExclusive();
        pump.IsExclusive.Should().BeFalse();
    }

    [Fact]
    public void Clearing_route_restores_normal_stdin_queue()
    {
        var lines = new Queue<string?>(new string?[] { "普通输入", null });
        using var pump = new ConsoleInputPump(lines.Dequeue);

        pump.RouteTo(_ => true);
        pump.RouteTo(null);   // 回合结束，关闭路由

        var got = pump.TryReadLine(TimeSpan.FromMilliseconds(200), default, out var answer);
        got.Should().BeTrue();
        answer.Should().Be("普通输入");
    }
}
