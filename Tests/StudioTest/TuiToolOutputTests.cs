using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>工具输出折叠判据（2026-12-10）。</summary>
public class TuiToolOutputTests
{
    [Fact]
    public void Trailing_newline_does_not_add_a_line()
    {
        TuiToolOutput.CountLines("a\nb\n").Should().Be(2);
        TuiToolOutput.CountLines("a\r\nb\r\n").Should().Be(2);
        TuiToolOutput.CountLines("").Should().Be(0);
    }

    [Fact]
    public void Single_line_has_no_fold_hint()
    {
        TuiToolOutput.FoldHint("one line").Should().BeEmpty();
        TuiToolOutput.FoldHint("one line\n").Should().BeEmpty();
    }

    [Fact]
    public void Multi_line_result_advertises_expanding()
    {
        TuiToolOutput.FoldHint("a\nb\nc").Should().Be(" · 3 行 · /last 展开");
    }

    [Fact]
    public void Empty_argument_means_the_most_recent_one()
    {
        TuiToolOutput.TryParseSelection("", 5, out var index, out var all).Should().BeTrue();
        index.Should().Be(0);
        all.Should().BeFalse();
    }

    [Fact]
    public void Number_is_one_based_from_the_end()
    {
        TuiToolOutput.TryParseSelection("2", 5, out var index, out var all).Should().BeTrue();
        index.Should().Be(1);
        all.Should().BeFalse();
    }

    [Fact]
    public void All_requires_at_least_one_output()
    {
        TuiToolOutput.TryParseSelection("all", 3, out _, out var all).Should().BeTrue();
        all.Should().BeTrue();

        TuiToolOutput.TryParseSelection("all", 0, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("6")]
    [InlineData("abc")]
    public void Invalid_selection_is_rejected(string arg)
    {
        TuiToolOutput.TryParseSelection(arg, 5, out _, out _).Should().BeFalse();
    }
}
