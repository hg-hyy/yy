namespace AgentHost.Tui;

/// <summary>
/// 输入行的编辑状态（2026-12-10，P2）。纯逻辑，不碰终端。
///
/// <para><b>为什么要单独一个类</b>：光标位置、按词删除、行内插入这些边界条件
/// （空行按退格、光标在中间按 End、删到只剩一个字符…）靠人肉在终端里敲是测不全的。
/// 抽出来之后可以用一串按键脚本直接断言结果。</para>
/// </summary>
internal sealed class TuiLineBuffer
{
    private readonly List<char> _chars = new();

    /// <summary>光标位置（0..Length）。</summary>
    public int Cursor { get; private set; }

    public int Length => _chars.Count;

    public string Text => new(_chars.ToArray());

    public string TextBeforeCursor => new(_chars.Take(Cursor).ToArray());

    public void Clear()
    {
        _chars.Clear();
        Cursor = 0;
    }

    public void SetText(string text)
    {
        _chars.Clear();
        _chars.AddRange(text);
        Cursor = _chars.Count;
    }

    public void Insert(char c)
    {
        _chars.Insert(Cursor, c);
        Cursor++;
    }

    public void Insert(string text)
    {
        foreach (var c in text) Insert(c);
    }

    /// <summary>退格：删光标左边一个字符。行首时无动作。</summary>
    public bool Backspace()
    {
        if (Cursor == 0) return false;
        _chars.RemoveAt(Cursor - 1);
        Cursor--;
        return true;
    }

    /// <summary>Delete：删光标右边一个字符。行尾时无动作。</summary>
    public bool Delete()
    {
        if (Cursor >= _chars.Count) return false;
        _chars.RemoveAt(Cursor);
        return true;
    }

    public void MoveLeft()
    {
        if (Cursor > 0) Cursor--;
    }

    public void MoveRight()
    {
        if (Cursor < _chars.Count) Cursor++;
    }

    public void MoveHome() => Cursor = 0;

    public void MoveEnd() => Cursor = _chars.Count;

    /// <summary>Ctrl+U：删到行首。</summary>
    public bool KillToStart()
    {
        if (Cursor == 0) return false;
        _chars.RemoveRange(0, Cursor);
        Cursor = 0;
        return true;
    }

    /// <summary>Ctrl+K：删到行尾。</summary>
    public bool KillToEnd()
    {
        if (Cursor >= _chars.Count) return false;
        _chars.RemoveRange(Cursor, _chars.Count - Cursor);
        return true;
    }

    /// <summary>
    /// Ctrl+W：删光标左边一个"词"。
    ///
    /// <para>先跳过尾部空白再吃非空白 —— 与 shell 的手感一致：在 <c>foo bar  </c>
    /// 上按一次会删掉 <c>bar  </c>，而不是只删空格。</para>
    /// </summary>
    public bool KillWord()
    {
        if (Cursor == 0) return false;

        var end = Cursor;
        var start = end;
        while (start > 0 && char.IsWhiteSpace(_chars[start - 1])) start--;
        while (start > 0 && !char.IsWhiteSpace(_chars[start - 1])) start--;

        _chars.RemoveRange(start, end - start);
        Cursor = start;
        return true;
    }
}
