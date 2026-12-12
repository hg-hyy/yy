using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>子代理进度 / 后台通知的文案（2026-12-10）。</summary>
public class TuiNoticeBridgeTests
{
    [Fact]
    public void Progress_shows_steps_and_current_tool()
    {
        var line = TuiNoticeBridge.FormatProgress("plan-agent", "t1", 4, 20, "GenerateTestPlan");

        line.Should().Contain("plan-agent");
        line.Should().Contain("4/20 步");
        line.Should().Contain("GenerateTestPlan");
    }

    [Fact]
    public void Brackets_in_names_are_escaped_for_spectre()
    {
        var line = TuiNoticeBridge.FormatProgress("a[b]c", "t1", 1, 5, null);

        line.Should().Contain("a[[b]]c");
    }

    [Fact]
    public void Completed_uses_green_failed_uses_red()
    {
        var ok = TuiNoticeBridge.FormatSubAgentCompleted("a", "代理甲", "Completed", null, 2.5, true);
        var bad = TuiNoticeBridge.FormatSubAgentCompleted("a", "代理甲", "Failed", "boom", 2.5, true);

        ok.Should().Contain("[green]✓[/]");
        bad.Should().Contain("[red]✗[/]");
        bad.Should().Contain("boom");
    }

    [Fact]
    public void Long_result_is_clipped()
    {
        var longText = new string('x', 200);
        var line = TuiNoticeBridge.FormatSubAgentCompleted("a", "a", "Completed", longText, 1, false);

        line.Should().Contain("…");
        line.Should().NotContain(longText);
    }

    [Fact]
    public void Background_notice_shows_title_and_state()
    {
        var line = TuiNoticeBridge.FormatBackgroundCompleted("sut", "回归跑批 #42", "Completed", "55 条全绿", 88.4);

        line.Should().Contain("回归跑批 #42");
        line.Should().Contain("55 条全绿");
        line.Should().Contain("[green]✓[/]");
    }
}
