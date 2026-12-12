using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 固定底栏的启用规则（2026-12-10）。
///
/// <para>只测开关，不测 ANSI 字节：真正的重绘要用终端跑，单测里注入的 interactive
/// 一律走旧的 \r 路径（否则现有状态行测试全要重写）。</para>
/// </summary>
public class TuiStatusPinnedTests
{
    [Fact]
    public void Test_injection_never_pins()
    {
        // 单测注入 interactive 就是显式选择旧路径，环境变量不能覆盖
        TuiStatus.ShouldPin(testInjected: true, "some-wt-session", "1").Should().BeFalse();
    }

    [Fact]
    public void Explicit_flag_wins()
    {
        TuiStatus.ShouldPin(false, null, "1").Should().BeTrue();
        TuiStatus.ShouldPin(false, "wt-session", "0").Should().BeFalse();
    }

    [Fact]
    public void Windows_terminal_enables_by_default()
    {
        TuiStatus.ShouldPin(false, "some-wt-session", null).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Old_console_stays_on_the_legacy_path(string? wtSession)
    {
        TuiStatus.ShouldPin(false, wtSession, null).Should().BeFalse();
    }
}
