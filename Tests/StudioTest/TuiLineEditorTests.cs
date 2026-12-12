using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 行编辑器（2026-12-10，TUI P2）。按键与输出都是注入的，所以"按了这 7 个键之后
/// 缓冲区是什么样"可以直接断言，不必有人在终端里敲。
/// </summary>
public class TuiLineEditorTests
{
    private static ConsoleKeyInfo Ch(char c) => new(c, ConsoleKey.A, false, false, false);

    private static ConsoleKeyInfo Key(ConsoleKey k, bool ctrl = false)
        => new('\0', k, false, false, ctrl);

    private static ConsoleKeyInfo Ctrl(ConsoleKey k) => Key(k, ctrl: true);

    /// <summary>按脚本跑一次编辑，返回提交的文本（null = 放弃/EOF）。</summary>
    private static string? Run(IEnumerable<ConsoleKeyInfo> keys, out string rendered,
        TuiHistory? history = null)
    {
        var queue = new Queue<ConsoleKeyInfo>(keys);
        var output = new StringWriter();
        var editor = new TuiLineEditor(
            () => queue.Count > 0 ? queue.Dequeue() : null,
            output, history);

        var result = editor.Edit("› ");
        rendered = output.ToString();
        return result;
    }

    private static string? Run(params ConsoleKeyInfo[] keys)
        => Run(keys, out _);

    // ── 缓冲编辑 ──────────────────────────────────────────────

    [Fact]
    public void Typing_and_enter_submits_the_line()
    {
        Run(Ch('h'), Ch('i'), Key(ConsoleKey.Enter)).Should().Be("hi");
    }

    [Fact]
    public void Backspace_removes_the_character_before_the_cursor()
    {
        Run(Ch('a'), Ch('b'), Ch('c'), Key(ConsoleKey.Backspace), Key(ConsoleKey.Enter))
            .Should().Be("ab");
    }

    [Fact]
    public void Backspace_at_line_start_is_a_no_op()
    {
        Run(Key(ConsoleKey.Backspace), Ch('x'), Key(ConsoleKey.Enter)).Should().Be("x");
    }

    [Fact]
    public void Left_arrow_then_insert_writes_in_the_middle()
    {
        Run(Ch('a'), Ch('c'), Key(ConsoleKey.LeftArrow), Ch('b'), Key(ConsoleKey.Enter))
            .Should().Be("abc");
    }

    [Fact]
    public void Delete_removes_the_character_under_the_cursor()
    {
        Run(Ch('a'), Ch('b'), Key(ConsoleKey.LeftArrow), Key(ConsoleKey.Delete), Key(ConsoleKey.Enter))
            .Should().Be("a");
    }

    [Fact]
    public void Home_and_end_jump_to_the_edges()
    {
        Run(Ch('b'), Ch('c'), Key(ConsoleKey.Home), Ch('a'), Key(ConsoleKey.End), Ch('d'), Key(ConsoleKey.Enter))
            .Should().Be("abcd");
    }

    [Fact]
    public void CtrlU_clears_to_the_start_and_CtrlK_to_the_end()
    {
        Run(Ch('a'), Ch('b'), Ch('c'), Ctrl(ConsoleKey.U), Key(ConsoleKey.Enter)).Should().Be("");

        Run(Ch('a'), Ch('b'), Ch('c'), Key(ConsoleKey.Home), Ch('z'), Ctrl(ConsoleKey.K), Key(ConsoleKey.Enter))
            .Should().Be("z");
    }

    [Fact]
    public void CtrlW_deletes_the_previous_word_including_trailing_spaces()
    {
        // shell 手感：光标在 "foo bar  |" 上按一次 → 剩下 "foo "
        Run(Ch('f'), Ch('o'), Ch('o'), Ch(' '), Ch('b'), Ch('a'), Ch('r'), Ch(' '), Ch(' '),
            Ctrl(ConsoleKey.W), Key(ConsoleKey.Enter))
            .Should().Be("foo ");
    }

    [Fact]
    public void Chinese_characters_are_inserted_one_by_one()
    {
        Run(Ch('你'), Ch('好'), Key(ConsoleKey.Enter)).Should().Be("你好");
    }

    // ── 历史 ────────────────────────────────────────────────

    [Fact]
    public void Up_arrow_recalls_the_previous_line_and_down_returns_to_the_draft()
    {
        var history = new TuiHistory();
        history.Add("first");
        history.Add("second");

        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('d'), Ch('r'), Ch('a'), Ch('f'), Ch('t'),          // 草稿 "draft"
            Key(ConsoleKey.UpArrow),                              // → "second"
            Key(ConsoleKey.UpArrow),                              // → "first"
            Key(ConsoleKey.DownArrow),                            // → "second"
            Key(ConsoleKey.DownArrow),                            // → 草稿 "draft"
            Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter(), history);

        editor.Edit("› ").Should().Be("draft");
    }

    [Fact]
    public void History_does_not_loop_at_the_oldest_entry()
    {
        var history = new TuiHistory();
        history.Add("only");

        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Key(ConsoleKey.UpArrow), Key(ConsoleKey.UpArrow), Key(ConsoleKey.UpArrow),
            Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter(), history);

        editor.Edit("› ").Should().Be("only", "到最老一条要停住，不能绕回最新的那条");
    }

    [Fact]
    public void Duplicate_and_blank_lines_are_not_recorded()
    {
        var h = new TuiHistory();
        h.Add("a");
        h.Add("a");
        h.Add("   ");
        h.Add("");

        h.Count.Should().Be(1);
    }

    [Fact]
    public void Search_finds_the_most_recent_match()
    {
        var h = new TuiHistory();
        h.Add("git status");
        h.Add("dotnet build");
        h.Add("git commit");

        h.SearchBackwards("git").Should().Be("git commit");
        h.SearchBackwards("BUILD").Should().Be("dotnet build", "搜索应忽略大小写");
        h.SearchBackwards("nope").Should().BeNull();
        h.SearchBackwards("  ").Should().BeNull("空查询等于还没输入");
    }

    // ── Ctrl+R 交互 ─────────────────────────────────────────

    [Fact]
    public void CtrlR_then_query_then_enter_puts_the_match_into_the_buffer()
    {
        var history = new TuiHistory();
        history.Add("dotnet build");
        history.Add("dotnet test");

        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ctrl(ConsoleKey.R),
            Ch('b'), Ch('u'), Ch('i'), Ch('l'), Ch('d'),   // 搜 "build"
            Key(ConsoleKey.Enter),                          // 采纳
            Key(ConsoleKey.Enter),                          // 提交
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter(), history);

        editor.Edit("› ").Should().Be("dotnet build");
    }

    [Fact]
    public void CtrlR_then_escape_keeps_the_original_buffer()
    {
        var history = new TuiHistory();
        history.Add("dotnet build");

        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('x'),
            Ctrl(ConsoleKey.R),
            Ch('b'),
            Key(ConsoleKey.Escape),   // 放弃搜索
            Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter(), history);

        editor.Edit("› ").Should().Be("x");
    }

    // ── 多行 ────────────────────────────────────────────────

    [Fact]
    public void CtrlJ_inserts_a_newline_but_enter_submits()
    {
        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('a'), Ctrl(ConsoleKey.J), Ch('b'), Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null,
            new StringWriter(), null, ansi: true);

        editor.Edit("› ").Should().Be("a\nb");
    }

    [Fact]
    public void CtrlJ_is_ignored_when_terminal_cannot_position_the_cursor()
    {
        // 老 conhost：多行画不出来，宁可退化成单行，也不要吐一堆 ESC 序列把屏幕搅乱
        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('a'), Ctrl(ConsoleKey.J), Ch('b'), Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null,
            new StringWriter(), null, ansi: false);

        editor.Edit("› ").Should().Be("ab");
    }

    [Fact]
    public void Multiline_layout_puts_the_cursor_on_the_right_row()
    {
        var layout = TuiTextLayout.Wrap("› ", "one\ntwo", 7, 80);

        layout.Rows.Should().HaveCount(2);
        layout.CursorRow.Should().Be(1, "光标在第二行末尾");
        layout.CursorCol.Should().Be(3, "第二行没有提示符，光标在 \"two\" 之后");
    }

    [Fact]
    public void Layout_wraps_long_lines_by_display_width()
    {
        // 宽度 10、提示符 2 列 ⇒ 每行 8 列正文；中文按 2 列算 ⇒ 每行 4 个字
        var layout = TuiTextLayout.Wrap("› ", "一二三四五六七八", 8, 10);

        layout.Rows.Should().HaveCountGreaterThan(1);
        layout.Rows.Should().OnlyContain(r => TuiStatus.DisplayWidth(r) <= 10);
    }

    // ── Tab 补全 ────────────────────────────────────────────

    [Fact]
    public void Tab_completes_a_command_prefix()
    {
        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('/'), Ch('l'), Ch('a'), Key(ConsoleKey.Tab), Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter());

        editor.Edit("› ").Should().Be("/last");
    }

    [Fact]
    public void Tab_cycles_through_matching_commands()
    {
        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('/'), Ch('c'), Key(ConsoleKey.Tab), Key(ConsoleKey.Tab), Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter());

        // /c 命中 /context 与 /cost：第一次 → /context，第二次 → /cost
        editor.Edit("› ").Should().Be("/cost");
    }

    [Fact]
    public void Tab_does_nothing_for_plain_text()
    {
        var queue = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('h'), Ch('i'), Key(ConsoleKey.Tab), Key(ConsoleKey.Enter),
        });
        var editor = new TuiLineEditor(() => queue.Count > 0 ? queue.Dequeue() : null, new StringWriter());

        editor.Edit("› ").Should().Be("hi");
    }

    // ── 退出语义 ────────────────────────────────────────────

    [Fact]
    public void CtrlC_abandons_the_line()
    {
        Run(Ch('a'), Ctrl(ConsoleKey.C)).Should().BeNull();
    }

    [Fact]
    public void End_of_input_returns_null()
    {
        Run(Ch('a')).Should().BeNull("读到 EOF 要让主循环知道该退出了");
    }

    [Fact]
    public void Abandoned_line_is_erased_from_the_screen()
    {
        Run(new[] { Ch('a'), Ch('b'), Ctrl(ConsoleKey.C) }, out var rendered);

        rendered.Should().Contain("\r", "放弃时要把半截输入擦掉，不能留在屏幕上");
        rendered.Should().NotContain("\n", "放弃不该换行（否则屏幕上多一条空行）");
    }

    [Fact]
    public void Submitted_line_ends_with_a_newline()
    {
        Run(new[] { Ch('a'), Key(ConsoleKey.Enter) }, out var rendered);

        rendered.Should().Contain("\n");
    }
}

// ── Esc 中断回调（2026-12-10，Claude Code 的 Esc 中断）──────────────────

public class TuiLineEditorEscapeTests
{
    [Fact]
    public void Escape_triggers_callback_and_returns_null()
    {
        var keys = new Queue<ConsoleKeyInfo>(new[]
        {
            Key(ConsoleKey.A), Key(ConsoleKey.B), Esc()
        });
        var output = new StringWriter();
        var fired = 0;
        var editor = new TuiLineEditor(
            () => keys.Count > 0 ? keys.Dequeue() : null,
            output, onEscape: () => fired++);

        var result = editor.Edit("› ");

        result.Should().BeNull("Esc 不提交草稿");
        fired.Should().Be(1, "Esc 必须触发中断回调");
    }

    [Fact]
    public void Escape_without_callback_is_ignored_as_before()
    {
        // 空闲输入行没有回调：Esc 仍是原来的忽略行为，不打断编辑
        var keys = new Queue<ConsoleKeyInfo>(new[]
        {
            Ch('A'), Esc(), Ch('B'), Enter()
        });
        var editor = new TuiLineEditor(
            () => keys.Count > 0 ? keys.Dequeue() : null,
            new StringWriter());

        editor.Edit("› ").Should().Be("AB", "Esc 被忽略，A 和 B 都进了缓冲区");
    }

    private static ConsoleKeyInfo Ch(char c) => new(c, ConsoleKey.A, false, false, false);
    private static ConsoleKeyInfo Key(ConsoleKey k) => new('\0', k, false, false, false);
    private static ConsoleKeyInfo Esc() => new('\u001b', ConsoleKey.Escape, false, false, false);
    private static ConsoleKeyInfo Enter() => new('\r', ConsoleKey.Enter, false, false, false);
}
