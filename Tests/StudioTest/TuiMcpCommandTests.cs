using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary><c>/mcp</c> 子命令解析（2026-12-10）。</summary>
public class TuiMcpCommandTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("list")]
    [InlineData("ls")]
    public void Empty_or_list_means_show_status(string arg)
    {
        TuiMcpCommand.TryParse(arg, out var cmd).Should().BeTrue();
        cmd.Action.Should().Be("list");
    }

    [Theory]
    [InlineData("start kb-agent", "start", "kb-agent")]
    [InlineData("STOP KB-Agent", "stop", "KB-Agent")]
    [InlineData("restart my-server", "restart", "my-server")]
    public void Verb_and_target_are_parsed(string arg, string action, string target)
    {
        TuiMcpCommand.TryParse(arg, out var cmd).Should().BeTrue();
        cmd.Action.Should().Be(action);
        cmd.Target.Should().Be(target);
    }

    [Fact]
    public void Quoted_target_loses_its_quotes()
    {
        TuiMcpCommand.TryParse("start \"my server\"", out var cmd).Should().BeTrue();
        cmd.Target.Should().Be("my server");
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("start")]
    [InlineData("foo bar")]
    [InlineData("list extra")]
    public void Malformed_input_is_rejected_instead_of_silently_doing_nothing(string arg)
    {
        TuiMcpCommand.TryParse(arg, out _).Should().BeFalse();
    }
}
