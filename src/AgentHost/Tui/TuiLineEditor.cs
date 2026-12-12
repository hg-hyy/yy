using System.Text;

namespace AgentHost.Tui;

/// <summary>
/// 行编辑器（2026-12-10，P2）：光标移动、历史、Ctrl+R 反向搜索、多行输入、Tab 补全。
///
/// <para><b>为什么必须挂在那个唯一的读者线程里</b>：12-06 踩过两次 —— 主循环和审批各自
/// 读 stdin，用户打的字被另一方吞掉。所以这里不做"新开一个读者"，而是让
/// <see cref="ConsoleInputPump"/> 的那个线程**改用它来产出行**，读者数量不变。</para>
///
/// <para><b>多行为什么要自己算换行</b>：光标要"回到第几行第几列"才能落对位置。
/// 交给终端自动折行的话行数不可知（长中文行折成几行取决于宽度和双宽字符），光标必然错位。
/// 所以排版交给 <see cref="TuiTextLayout"/>，这里只负责按算好的行去画。</para>
///
/// <para><b>按键与输出都可注入</b>：这样"按了 7 个键之后缓冲区长什么样"可以写成单测，
/// 而不是只能靠人在终端里敲。</para>
/// </summary>
internal sealed class TuiLineEditor
{
    private static readonly string[] Commands =
    {
        // ★ 2026-12-10：补齐已实现的命令（原来漏了 /plan /think /ws /doctor，
        //   用户 Tab 补全看不到就只能手打，还得记拼写）。
        "/help", "/new", "/model", "/ws", "/context", "/cost", "/compact", "/last",
        "/auto", "/plan", "/think", "/img", "/resume", "/mcp", "/rewind", "/doctor", "/yy-api", "/exit",
    };

    private readonly Func<ConsoleKeyInfo?> _readKey;
    private readonly TextWriter _out;
    private readonly TuiHistory _history;

    /// <summary>
    /// Esc 回调（2026-12-10，对齐 Claude Code）：生成期间 Esc = 中断本轮并立即发送排队内容。
    /// <para>非生成期（空闲输入行）Esc 不处理，保持原来的忽略行为。</para>
    /// </summary>
    private readonly Action? _onEscape;
    private readonly TuiLineBuffer _buffer = new();

    /// <summary>终端是否支持 ANSI 光标定位（多行编辑的前提）。</summary>
    private readonly bool _ansi;

    private int _lastWidth;
    private int _renderedRows;

    /// <summary>上一次 Tab 补全的候选集（连续按 Tab 要在这个集合里循环，而不是重新按前缀算）。</summary>
    private List<string> _lastMatches = new();
    private int _lastMatchIndex;

    public TuiLineEditor(Func<ConsoleKeyInfo?> readKey, TextWriter output, TuiHistory? history = null,
        bool? ansi = null, Action? onEscape = null)
    {
        _readKey = readKey;
        _out = output;
        _history = history ?? new TuiHistory();
        _ansi = ansi ?? DefaultAnsiSupport();
        _onEscape = onEscape;
    }

    /// <summary>
    /// 只有 Windows Terminal（或非 Windows 终端）才有多行编辑。
    /// 老 conhost 不认 <c>ESC[nA</c>，硬画会把屏幕搅乱 —— 那边退化成单行（换行显示成空格）。
    /// </summary>
    private static bool DefaultAnsiSupport()
    {
        if (Console.IsOutputRedirected) return false;
        if (!OperatingSystem.IsWindows()) return true;
        return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WT_SESSION"));
    }

    /// <summary>已提交的行数（诊断用）。</summary>
    public int Submitted { get; private set; }

    /// <summary>读一行。EOF 或 Ctrl+C 返回 <c>null</c>（调用方按"结束"处理）。</summary>
    public string? Edit(string prompt, CancellationToken ct = default)
    {
        _buffer.Clear();
        _lastWidth = 0;
        _renderedRows = 0;
        Render(prompt);

        while (true)
        {
            if (ct.IsCancellationRequested) { Finish(prompt, submit: false); return null; }

            var key = _readKey();
            if (key is null) { Finish(prompt, submit: false); return null; }

            // 除 Tab 之外的任何按键都结束"循环补全"状态，否则改了字还在旧候选里跳
            if (key.Value.Key != ConsoleKey.Tab) { _lastMatches = new(); _lastMatchIndex = 0; }

            switch (key.Value.Key)
            {
                case ConsoleKey.Enter:
                    Finish(prompt, submit: true);
                    var text = _buffer.Text;
                    _history.Add(text);
                    Submitted++;
                    return text;

                // ★ 2026-12-10：Esc = 中断本轮（Claude Code 语义）。有回调才响应，
                //   这样空闲输入行按 Esc 仍是原来的忽略行为，不影响编辑。
                case ConsoleKey.Escape when _onEscape is not null:
                    Finish(prompt, submit: false);   // 擦掉草稿，不留半截
                    _buffer.Clear();
                    _onEscape();
                    return null;

                // ★ Ctrl+J 换行：Enter 是提交，多行只能另找一个键（与 Claude Code 一致）
                case ConsoleKey.J when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    if (_ansi) _buffer.Insert('\n');
                    break;

                case ConsoleKey.C when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    Finish(prompt, submit: false);
                    return null;

                case ConsoleKey.Tab:
                    CompleteCommand();
                    break;

                case ConsoleKey.Backspace:
                    _buffer.Backspace();
                    break;

                case ConsoleKey.Delete:
                    _buffer.Delete();
                    break;

                case ConsoleKey.LeftArrow:
                    _buffer.MoveLeft();
                    break;

                case ConsoleKey.RightArrow:
                    _buffer.MoveRight();
                    break;

                case ConsoleKey.Home:
                    _buffer.MoveHome();
                    break;

                case ConsoleKey.End:
                    _buffer.MoveEnd();
                    break;

                case ConsoleKey.A when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    _buffer.MoveHome();
                    break;

                case ConsoleKey.E when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    _buffer.MoveEnd();
                    break;

                case ConsoleKey.U when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    _buffer.KillToStart();
                    break;

                case ConsoleKey.K when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    _buffer.KillToEnd();
                    break;

                case ConsoleKey.W when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    _buffer.KillWord();
                    break;

                case ConsoleKey.UpArrow:
                    var prev = _history.Previous(_buffer.Text);
                    if (prev is not null) _buffer.SetText(prev);
                    break;

                case ConsoleKey.DownArrow:
                    var next = _history.Next();
                    if (next is not null) _buffer.SetText(next);
                    break;

                case ConsoleKey.R when key.Value.Modifiers.HasFlag(ConsoleModifiers.Control):
                    var found = Search(prompt, ct);
                    if (found is not null) _buffer.SetText(found);
                    break;

                default:
                    // 可打印字符（含中文输入法上屏的一串）直接插入
                    if (!char.IsControl(key.Value.KeyChar)) _buffer.Insert(key.Value.KeyChar);
                    break;
            }

            Render(prompt);
        }
    }

    /// <summary>
    /// Tab 补全：输入以 <c>/</c> 开头且还没有空格时，在候选命令之间循环。
    ///
    /// <para>选"循环"而不是"弹出候选列表"：列表要把光标挪到别的行再挪回来，
    /// 在没有固定底栏的滚动式界面里很容易把正文搅乱；循环只要改缓冲区，重画一次就够。</para>
    /// </summary>
    private void CompleteCommand()
    {
        var text = _buffer.Text;

        // ★ 2026-12-10：`@` 文件补全（对齐 Claude Code 的 @ 补全）。
        //   与 / 命令的区别：@ 可以出现在**句子中间**（"看下 @src/Agent/TuiRunner.cs 这个"），
        //   所以不能像命令那样要求整行以它开头 —— 取光标前最后一个 @token 就行。
        if (TryCompleteAtPath(text)) return;

        if (!text.StartsWith('/') || text.Contains(' ')) return;

        // 连续按 Tab：在当前候选集里循环。
        // ★ 不能"按当前文本重新算前缀" —— 补全成 /context 之后前缀就变了，
        //   再按一次只会命中它自己，永远换不到 /cost。
        if (_lastMatches.Count > 0 && _lastMatches.Contains(text, StringComparer.OrdinalIgnoreCase))
        {
            _lastMatchIndex = (_lastMatchIndex + 1) % _lastMatches.Count;
            _buffer.SetText(_lastMatches[_lastMatchIndex]);
            return;
        }

        var matches = Commands
            .Where(c => c.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0) return;

        _lastMatches = matches;
        _lastMatchIndex = 0;
        _buffer.SetText(matches[0]);
    }

    /// <summary>
    /// 补全光标前的 <c>@路径</c>（Tab）。
    ///
    /// <para><b>返回 true 表示"这次 Tab 归它管"</b>（哪怕 0 命中）——否则会掉进命令补全，
    /// 而命令补全要求整行以 <c>/</c> 开头，结果就是"按 Tab 毫无反应"。</para>
    ///
    /// <para><b>为什么限制 @ 前面必须是空白</b>：邮箱、装饰性 @、代码里的属性名都会误触发。
    /// 只认"行首或空白后的 @"，跟 shell 的补全习惯一致。</para>
    /// </summary>
    private bool TryCompleteAtPath(string text)
    {
        var at = text.LastIndexOf('@');
        if (at < 0) return false;
        if (at > 0 && !char.IsWhiteSpace(text[at - 1])) return false;

        var typed = text[(at + 1)..];
        if (typed.Contains(' ') || typed.Contains('\n')) return false;   // @token 已经结束

        // 连续 Tab：在候选集里循环（候选存的是"整行替换后的文本"，与命令补全同一套语义）
        if (_lastMatches.Count > 0 && _lastMatches.Contains(text, StringComparer.OrdinalIgnoreCase))
        {
            _lastMatchIndex = (_lastMatchIndex + 1) % _lastMatches.Count;
            _buffer.SetText(_lastMatches[_lastMatchIndex]);
            return true;
        }

        var candidates = EnumeratePathMatches(typed);
        if (candidates.Count == 0) return true;   // 归它管，只是没命中（不要退回去补命令）

        var prefix = text[..(at + 1)];
        _lastMatches = candidates.Select(c => prefix + c).ToList();
        _lastMatchIndex = 0;
        _buffer.SetText(_lastMatches[0]);
        return true;
    }

    /// <summary>
    /// 按已输入的前缀枚举当前目录（或已输入的目录部分）下的文件/子目录。
    /// <para>目录补成 <c>dir/</c>（带斜杠，按 Tab 能继续往里钻）；文件补成完整相对路径。
    /// 上限 <paramref name="max"/> 条：仓库根目录动辄上千个文件，全列出来既慢又没用。</para>
    /// </summary>
    internal static List<string> EnumeratePathMatches(string typed, int max = 50)
    {
        var result = new List<string>();
        try
        {
            var dirPart = Path.GetDirectoryName(typed) ?? "";
            var namePart = Path.GetFileName(typed);
            var searchDir = string.IsNullOrEmpty(dirPart)
                ? Environment.CurrentDirectory
                : Path.GetFullPath(dirPart);
            if (!Directory.Exists(searchDir)) return result;

            foreach (var dir in Directory.EnumerateDirectories(searchDir))
            {
                var name = Path.GetFileName(dir);
                if (!name.StartsWith(namePart, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add((dirPart.Length == 0 ? name : Path.Combine(dirPart, name)).Replace('\\', '/') + "/");
                if (result.Count >= max) return result;
            }

            foreach (var file in Directory.EnumerateFiles(searchDir))
            {
                var name = Path.GetFileName(file);
                if (!name.StartsWith(namePart, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add((dirPart.Length == 0 ? name : Path.Combine(dirPart, name)).Replace('\\', '/'));
                if (result.Count >= max) return result;
            }
        }
        catch { /* 无权限 / 非法路径：当作 0 命中，不要因为补全崩掉输入 */ }
        return result;
    }

    /// <summary>Ctrl+R：输入查询词即时显示命中。回车采纳，Esc 放弃（保留原输入）。</summary>
    private string? Search(string prompt, CancellationToken ct)
    {
        var query = new StringBuilder();
        string? hit = null;

        while (true)
        {
            if (ct.IsCancellationRequested) return null;

            var line = $"搜索: {query}" + (hit is null ? "" : $"  →  {hit}");
            RenderRaw(line);

            var key = _readKey();
            if (key is null) return null;

            if (key.Value.Key == ConsoleKey.Enter)
            {
                Finish(prompt, submit: false);
                return hit;
            }

            if (key.Value.Key == ConsoleKey.Escape)
            {
                Finish(prompt, submit: false);
                return null;
            }

            if (key.Value.Key == ConsoleKey.Backspace)
            {
                if (query.Length > 0) query.Length--;
            }
            else if (!char.IsControl(key.Value.KeyChar))
            {
                query.Append(key.Value.KeyChar);
            }

            hit = _history.SearchBackwards(query.ToString());
        }
    }

    private void Render(string prompt)
    {
        if (!_ansi)
        {
            // 退化模式：换行显示成空格（否则一行会被拆成多行且光标回不去）
            var flat = _buffer.Text.Replace('\n', ' ');
            var before = _buffer.TextBeforeCursor.Replace('\n', ' ');
            RenderRaw(prompt + flat, TuiStatus.DisplayWidth(flat) - TuiStatus.DisplayWidth(before));
            return;
        }

        var layout = TuiTextLayout.Wrap(prompt, _buffer.Text, _buffer.Cursor, SafeWidth());
        RenderLayout(layout);
    }

    /// <summary>按排版结果重画（多行）：先回第一行，逐行覆盖，再把光标放到目标位置。</summary>
    private void RenderLayout(TuiTextLayout.Result layout)
    {
        if (_renderedRows > 1) _out.Write($"\u001b[{_renderedRows - 1}A");
        _out.Write('\r');

        for (var i = 0; i < layout.Rows.Count; i++)
        {
            _out.Write(layout.Rows[i]);
            _out.Write("\u001b[K");
            if (i < layout.Rows.Count - 1) _out.Write("\r\n");
        }

        // 上一次比这次多出来的行要擦掉，否则旧内容会留在下面
        var extra = _renderedRows - layout.Rows.Count;
        for (var i = 0; i < extra; i++)
        {
            _out.Write("\r\n");
            _out.Write("\u001b[K");
        }
        if (extra > 0) _out.Write($"\u001b[{extra}A");

        // 光标定位：从最后一行往回走到目标行，再右移到目标列
        var up = layout.Rows.Count - 1 - layout.CursorRow;
        if (up > 0) _out.Write($"\u001b[{up}A");
        _out.Write('\r');
        if (layout.CursorCol > 0) _out.Write($"\u001b[{layout.CursorCol}C");

        _renderedRows = layout.Rows.Count;
        _lastWidth = TuiStatus.DisplayWidth(layout.Rows[^1]);
    }

    /// <summary>单行重画（退化模式 / 搜索提示行）：用 \b 回退光标，不依赖 ANSI。</summary>
    private void RenderRaw(string text, int cursorFromEnd = 0)
    {
        var width = TuiStatus.DisplayWidth(text);
        var pad = Math.Max(0, _lastWidth - width);

        _out.Write('\r');
        _out.Write(text);
        if (pad > 0) _out.Write(new string(' ', pad));
        if (cursorFromEnd > 0) _out.Write(new string('\b', cursorFromEnd));

        _lastWidth = width;
        _renderedRows = 1;
    }

    /// <summary>提交或放弃时收尾（擦掉残留 / 换行）。</summary>
    private void Finish(string prompt, bool submit)
    {
        if (submit)
        {
            // 多行时先走到最后一行再换行，否则输出会插在中间
            if (_ansi && _renderedRows > 1)
            {
                var layout = TuiTextLayout.Wrap(prompt, _buffer.Text, _buffer.Cursor, SafeWidth());
                var down = layout.Rows.Count - 1 - layout.CursorRow;
                if (down > 0) _out.Write($"\u001b[{down}B");
            }
            _out.WriteLine();
            _lastWidth = 0;
            _renderedRows = 0;
            return;
        }

        // 放弃：把整块输入擦掉，不留半截内容污染屏幕
        if (_ansi && _renderedRows > 1) _out.Write($"\u001b[{_renderedRows - 1}A");
        _out.Write('\r');
        for (var i = 0; i < Math.Max(1, _renderedRows); i++)
        {
            _out.Write("\u001b[K");
            if (i < _renderedRows - 1) _out.Write("\r\n");
        }
        if (_renderedRows > 1) _out.Write($"\u001b[{_renderedRows - 1}A");
        _out.Write('\r');

        _lastWidth = 0;
        _renderedRows = 0;
    }

    private static int SafeWidth() => Math.Max(20, TuiTerminal.Width - 1);
}
