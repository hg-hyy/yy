namespace AgentHost.Tui;

/// <summary>
/// 输入历史 + 反向搜索（2026-12-10，P2）。纯逻辑，不碰终端。
///
/// <para><b>行为对齐什么</b>：↑ 取上一条、↓ 取下一条、连续 ↑ 一直往回；
/// 到最老/最新一条时**停住而不是循环**（循环会让人分不清自己在历史哪一端）。
/// 编辑过再按 ↑ 仍然继续往回，但把编辑后的文本留在"草稿"位，回到最新时还原。</para>
/// </summary>
internal sealed class TuiHistory
{
    private readonly List<string> _items = new();
    private readonly int _capacity;
    private int _cursor;          // 0 = 草稿位（未进入历史），1 = 最近一条
    private string _draft = "";

    public TuiHistory(int capacity = 200) => _capacity = Math.Max(1, capacity);

    public int Count => _items.Count;

    /// <summary>记一条（空行与相邻重复不记，跟 shell 一样）。</summary>
    public void Add(string? line)
    {
        var text = (line ?? "").TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_items.Count > 0 && _items[^1] == text) { Reset(); return; }

        _items.Add(text);
        if (_items.Count > _capacity) _items.RemoveAt(0);
        Reset();
    }

    /// <summary>回到草稿位（提交/清空后调用）。</summary>
    public void Reset()
    {
        _cursor = 0;
        _draft = "";
    }

    /// <summary>↑：往回一条。已在最老一条时返回 null（不动）。</summary>
    public string? Previous(string current)
    {
        if (_items.Count == 0) return null;
        if (_cursor == 0) _draft = current;          // 第一次进入历史，先把草稿存起来
        if (_cursor >= _items.Count) return null;    // 已经最老
        _cursor++;
        return _items[^_cursor];
    }

    /// <summary>↓：往前一条。回到草稿位时返回草稿。</summary>
    public string? Next()
    {
        if (_cursor == 0) return null;               // 已经在草稿位
        _cursor--;
        return _cursor == 0 ? _draft : _items[^_cursor];
    }

    /// <summary>
    /// Ctrl+R 反向搜索：从最近往回找第一条包含 <paramref name="query"/> 的。
    /// 空查询返回 null（等于"还没输入"）。
    /// </summary>
    public string? SearchBackwards(string? query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return null;

        for (var i = _items.Count - 1; i >= 0; i--)
            if (_items[i].Contains(q, StringComparison.OrdinalIgnoreCase))
                return _items[i];

        return null;
    }
}
