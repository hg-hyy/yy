using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 流式 Markdown 渲染的状态机（2026-12-09，TUI P3）。
///
/// <para>这是纯逻辑（行缓冲 + 围栏配对 + 行内格式），不测就只能靠在终端里肉眼看 ——
/// 而"围栏没闭合""代码块末尾多一行"这类问题肉眼很容易漏。</para>
/// </summary>
public class TuiMarkdownStreamTests
{
    private static (List<string> lines, TuiMarkdownStream md) New()
    {
        var lines = new List<string>();
        return (lines, new TuiMarkdownStream(lines.Add));
    }

    [Fact]
    public void Headings_lose_their_hashes_and_get_bold()
    {
        var (lines, md) = New();
        md.Write("## 二级标题\n");

        lines.Should().HaveCount(1);
        lines[0].Should().Contain("二级标题").And.NotContain("##");
        lines[0].Should().Contain("[bold");
    }

    [Fact]
    public void Unordered_list_items_become_bullets()
    {
        var (lines, md) = New();
        md.Write("- 第一项\n- 第二项\n");

        lines.Should().HaveCount(2);
        lines.Should().OnlyContain(l => l.Contains('•'));
        lines.Should().NotContain(l => l.Contains("- 第"));
    }

    [Fact]
    public void Ordered_list_keeps_its_number()
    {
        var (lines, md) = New();
        md.Write("1. 先做这个\n");

        lines[0].Should().Contain("1.").And.Contain("先做这个");
    }

    [Fact]
    public void Fenced_code_becomes_a_left_bordered_block()
    {
        var (lines, md) = New();
        md.Write("```python\ndef f():\n    return 1\n```\n");
        md.Flush();

        lines[0].Should().Contain("python", "围栏要标出语言");
        // 2026-12-10：代码块加了语法高亮，def 会被 [magenta] 包住，
        // 不能再拿连续的原文 "def f():" 做断言
        lines.Should().Contain(l => l.Contains("[magenta]def[/]") && l.Contains("():"));
        lines.Should().Contain(l => l.Contains("│"), "代码行前面要有竖线");
        lines[^1].Should().Contain("└", "最后要有收尾线");
    }

    [Fact]
    public void Code_block_has_no_extra_blank_line_at_the_end()
    {
        var (lines, md) = New();
        md.Write("```\na\n```\n");
        md.Flush();

        // ┌ 头、a、└ 尾 —— 不能因为末尾换行 split 出空行而多一条 │
        lines.Count(l => l.Contains("│")).Should().Be(1);
    }

    [Fact]
    public void Unclosed_fence_is_flushed_instead_of_swallowing_following_text()
    {
        var (lines, md) = New();
        md.Write("```\ncode line\n");
        md.Flush();

        lines.Should().Contain(l => l.Contains("code line"));
        lines[^1].Should().Contain("└", "没闭合也要收尾，否则后面所有正文都会被当代码");
    }

    [Fact]
    public void Partial_line_is_held_until_newline_then_flushed()
    {
        var (lines, md) = New();
        md.Write("半行");
        lines.Should().BeEmpty("没有换行就不能渲染，否则列表/标题判不出来");

        md.Write("补齐\n");
        lines.Should().HaveCount(1);
        lines[0].Should().Contain("半行补齐");
    }

    [Fact]
    public void Inline_code_is_marked_up_and_backticks_are_gone()
    {
        var (lines, md) = New();
        md.Write("调用 `RunShellCommand` 即可\n");

        lines[0].Should().Contain("[teal]RunShellCommand[/]");
        lines[0].Should().NotContain("`");
    }

    [Fact]
    public void Square_brackets_in_text_are_escaped_so_markup_does_not_throw()
    {
        var (lines, md) = New();
        // Spectre 的 markup 用方括号；正文里的 [ 不转义会抛异常（真实场景：数组下标、链接语法）
        md.Write("数组 a[0] 与 [链接](http://x)\n");

        lines.Should().HaveCount(1);
        lines[0].Should().Contain("[[0]]").And.Contain("[[链接]]");
    }

    [Fact]
    public void Bold_is_converted_but_code_spans_win()
    {
        var (lines, md) = New();
        md.Write("**重要** 与 `**不该加粗**`\n");

        lines[0].Should().Contain("[bold]重要[/]");
        lines[0].Should().Contain("[teal]**不该加粗**[/]", "行内代码里的星号是内容，不是格式");
    }

    [Fact]
    public void Pipe_table_becomes_aligned_columns_without_pipes()
    {
        var (lines, md) = New();
        md.Write("| 技能 | 用途 |\n| --- | --- |\n| 测试核心 | 跑用例 |\n");
        md.Flush();   // 表格要攒齐才画：没有后续正文时由 Flush 收尾

        lines.Should().NotBeEmpty();
        lines.Should().NotContain(l => l.Contains('|'), "表格不该把竖线原样吐给用户");
        lines.Should().Contain(l => l.Contains("技能") && l.Contains("用途"), "表头要在同一行");
        lines.Should().Contain(l => l.Contains("测试核心") && l.Contains("跑用例"));
        lines.Should().Contain(l => l.Contains('─'), "表头下要有分隔线");
    }

    [Fact]
    public void Table_columns_line_up_even_with_wide_characters()
    {
        var (lines, md) = New();
        md.Write("| 名称 | 说明 |\n| --- | --- |\n| 中文 | a |\n| x | b |\n");
        md.Flush();

        // 补齐是按**显示宽度**算的 ⇒ 每行总宽度必然相等（中文算错就会长短不一）。
        // 量之前要剥掉 Spectre 的标记（[bold]…[/] 不占终端列）。
        static string Plain(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\[[^\]]*\]", "");

        var tableLines = lines.Where(l => l.StartsWith("  ") && !l.Contains('─')).ToList();
        tableLines.Should().HaveCountGreaterThanOrEqualTo(3);
        tableLines.Select(l => TuiStatus.DisplayWidth(Plain(l))).Distinct().Should().ContainSingle(
            "列对齐的前提是每行显示宽度一致");
    }

    [Fact]
    public void Single_pipe_line_is_not_treated_as_a_table()
    {
        var (lines, md) = New();
        md.Write("管道符 | 在这里只是正文\n");

        lines.Should().HaveCount(1);
        lines[0].Should().Contain("管道符");
    }

    [Fact]
    public void Blank_line_is_emitted_as_blank()
    {
        var (lines, md) = New();
        md.Write("上\n\n下\n");

        lines.Should().HaveCount(3);
        lines[1].Should().BeEmpty();
    }
}
