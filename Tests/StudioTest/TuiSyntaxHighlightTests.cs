using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 代码块语法高亮（2026-12-10）。
///
/// <para>重点不是"颜色好不好看"，而是**别把 Spectre 的 markup 弄坏**：正文里的方括号
/// 必须转义，而颜色标记本身不能被二次转义。这两条一旦错了，整段代码块会显示成源码
/// 或者直接抛异常。</para>
/// </summary>
public class TuiSyntaxHighlightTests
{
    [Fact]
    public void Keywords_and_numbers_get_colours()
    {
        var markup = TuiSyntaxHighlight.Format("return 42;", "csharp");

        markup.Should().Contain("[magenta]return[/]");
        markup.Should().Contain("[yellow]42[/]");
    }

    [Fact]
    public void A_line_comment_is_one_grey_span()
    {
        // 注释里出现的 return 不能被当成关键字重新染色
        var markup = TuiSyntaxHighlight.Format("// return 42", "csharp");

        markup.Should().Be("[grey]// return 42[/]");
    }

    [Fact]
    public void Comment_markers_inside_a_string_are_not_comments()
    {
        var markup = TuiSyntaxHighlight.Format("var s = \"// hi\";", "csharp");

        markup.Should().Contain("[lime]\"// hi\"[/]");
    }

    [Fact]
    public void Brackets_in_code_are_escaped_for_spectre()
    {
        var markup = TuiSyntaxHighlight.Format("var x = a[0];", "csharp");

        // [ → [[，] → ]]；否则 Spectre 会把 [0] 当 markup 标签
        markup.Should().Contain("a[[");
        markup.Should().Contain("]];");
        markup.Should().Contain("[yellow]0[/]");
    }

    [Fact]
    public void Language_aliases_resolve()
    {
        TuiSyntaxHighlight.Format("using System;", "c#").Should().Contain("[magenta]using[/]");
        TuiSyntaxHighlight.Format("def f():", "py").Should().Contain("[magenta]def[/]");
    }

    [Fact]
    public void Json_keys_are_distinguished_from_values()
    {
        var markup = TuiSyntaxHighlight.Format("{\"name\": \"abc\"}", "json");

        markup.Should().Contain("[aqua]\"name\"[/]");
        markup.Should().Contain("[lime]\"abc\"[/]");
    }

    [Fact]
    public void Shell_comments_use_hash()
    {
        TuiSyntaxHighlight.Format("# echo hi", "bash").Should().Be("[grey]# echo hi[/]");
    }

    [Fact]
    public void Empty_input_is_safe()
    {
        TuiSyntaxHighlight.Format("", "csharp").Should().BeEmpty();
        TuiSyntaxHighlight.Format(null!, "csharp").Should().BeEmpty();
    }
}
