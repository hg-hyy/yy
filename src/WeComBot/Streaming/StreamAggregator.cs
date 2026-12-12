namespace WeComBot.Streaming;

/// <summary>
/// 流式文本的合并与节流（agent 逐 token 输出 → 企微按 200~500ms 一次更新）。
///
/// <para><b>为什么必须合并</b>：企微的流式帧 <c>content</c> 是**全量**，不是增量。
/// 每个 token 都推一次的话：① 一条长回答几百帧，直接撞平台限流；
/// ② 每帧都带整段文本，总流量是平方级。实测按 250ms 合并既能保持"打字机"观感，
/// 又不会把连接打满。</para>
///
/// <para><b>为什么时间从外面注入</b>：定时器会让单测变成 sleep 大战。
/// 这里只做"现在该不该刷"的判定，<c>Tick</c> 由 Transport 的定时器驱动 ——
/// 判定逻辑因此完全可测（给定 now，断言 shouldFlush）。</para>
/// </summary>
public sealed class StreamAggregator
{
    private readonly object _gate = new();
    private readonly System.Text.StringBuilder _buffer = new();
    private readonly int _intervalMs;

    private string _lastSent = "";
    private DateTimeOffset _lastFlushAt = DateTimeOffset.MinValue;

    /// <param name="intervalMs">合并间隔。默认 250ms（200~500ms 区间的中值）。</param>
    public StreamAggregator(int intervalMs = 250)
    {
        _intervalMs = Math.Clamp(intervalMs, 50, 5000);
    }

    /// <summary>已经攒了多少字符（诊断用）。</summary>
    public int BufferedLength { get { lock (_gate) return _buffer.Length; } }

    /// <summary>当前全量文本（含未刷出的部分）。</summary>
    public string Current { get { lock (_gate) return _buffer.ToString(); } }

    /// <summary>追加一段增量（agent 的 onChunk 直接调它）。</summary>
    public void Append(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        lock (_gate) _buffer.Append(delta);
    }

    /// <summary>
    /// 到点了吗？到了就把当前全量交出去（并记账）。
    /// <para>返回 null = 还没到点，或内容与上次发送的完全相同（不必重复推）。</para>
    /// </summary>
    public string? TryFlush(DateTimeOffset now, bool force = false)
    {
        lock (_gate)
        {
            if (!force && (now - _lastFlushAt).TotalMilliseconds < _intervalMs) return null;

            var text = _buffer.ToString();
            if (text.Length == 0) return null;
            if (!force && text == _lastSent) return null;   // 没新内容，别空推

            _lastSent = text;
            _lastFlushAt = now;
            return text;
        }
    }

    /// <summary>强制取出最终内容（结束流时用，不受间隔限制）。</summary>
    public string TakeFinal()
    {
        lock (_gate)
        {
            var text = _buffer.ToString();
            _lastSent = text;
            return text;
        }
    }

    /// <summary>重置（下一次消息复用同一个实例时调）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _buffer.Clear();
            _lastSent = "";
            _lastFlushAt = DateTimeOffset.MinValue;
        }
    }
}
