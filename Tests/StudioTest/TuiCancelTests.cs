using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// Ctrl+C 两级语义（2026-12-10 死循环停不下来事故）。
///
/// <para>核心契约：**连按窗口内的第二次无条件强制退出，与本轮是否已结束无关**。
/// 旧实现靠 turnCts==null 判断第二次，agent 卡死时永远等不到，用户连按几十次退不掉。</para>
/// </summary>
public class TuiCancelTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Idle_first_press_exits()
    {
        // 空闲时按一次 = 直接退出（原语义保留）
        TuiCancel.Decide(T0, lastAbortUtc: null, turnRunning: false)
            .Should().Be(TuiCancelKind.ForceExit);
    }

    [Fact]
    public void Running_first_press_aborts_turn()
    {
        TuiCancel.Decide(T0, lastAbortUtc: null, turnRunning: true)
            .Should().Be(TuiCancelKind.AbortTurn);
    }

    [Fact]
    public void Second_press_within_window_forces_exit_even_if_turn_still_running()
    {
        // ★ 事故核心：本轮卡死（turnRunning=true）时，窗口内第二次也必须强制退出
        var second = T0 + TimeSpan.FromMilliseconds(41);   // 复现日志里的 41ms
        TuiCancel.Decide(second, lastAbortUtc: T0, turnRunning: true)
            .Should().Be(TuiCancelKind.ForceExit);
    }

    [Fact]
    public void Second_press_within_window_forces_exit_even_if_turn_already_ended()
    {
        // 本轮恰好结束了也不影响：连按就是连按
        TuiCancel.Decide(T0 + TimeSpan.FromSeconds(1), lastAbortUtc: T0, turnRunning: false)
            .Should().Be(TuiCancelKind.ForceExit);
    }

    [Fact]
    public void Press_after_window_falls_back_to_turn_state()
    {
        var after = T0 + TuiCancel.BurstWindow + TimeSpan.FromMilliseconds(1);
        TuiCancel.Decide(after, lastAbortUtc: T0, turnRunning: true)
            .Should().Be(TuiCancelKind.AbortTurn, "超出窗口应重新按第一次处理");
        TuiCancel.Decide(after, lastAbortUtc: T0, turnRunning: false)
            .Should().Be(TuiCancelKind.ForceExit);
    }

    [Fact]
    public void Press_exactly_at_window_boundary_still_forces_exit()
    {
        // 边界值含等号：恰好 3 秒仍算连按
        TuiCancel.Decide(T0 + TuiCancel.BurstWindow, lastAbortUtc: T0, turnRunning: true)
            .Should().Be(TuiCancelKind.ForceExit);
    }

    [Fact]
    public void Clock_rollback_does_not_count_as_burst()
    {
        // 系统时间回拨：now < lastAbort，不能误判成连按（否则空闲状态会莫名退出）
        var earlier = T0 - TimeSpan.FromSeconds(2);
        TuiCancel.Decide(earlier, lastAbortUtc: T0, turnRunning: true)
            .Should().Be(TuiCancelKind.AbortTurn);
    }

    [Fact]
    public void Many_rapid_presses_always_force_exit_after_first()
    {
        // 复现事故：连续几十次按下，第一次之后每一次都必须能退出
        for (var i = 1; i <= 40; i++)
        {
            var now = T0 + TimeSpan.FromMilliseconds(i * 50);
            TuiCancel.Decide(now, lastAbortUtc: T0, turnRunning: true)
                .Should().Be(TuiCancelKind.ForceExit, $"第 {i + 1} 次按下必须强制退出");
        }
    }
}
