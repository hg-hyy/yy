namespace Core.Services;

/// <summary>
/// 「请求用编辑器打开文件」的待处理登记表（线程安全）。
///
/// <para><b>为什么要它：</b>对话工具 <c>create_file</c> 写盘后需要让编辑器打开该文件。
/// 原实现是直接 <c>Publish(OpenRawFileEvent)</c> —— PubSubEvent 是**一次性广播**：
/// 若此刻编辑器（<c>ScenarioViewModel</c> / <c>MonacoView</c>）尚未构造（例如用户从未
/// 打开过编辑器、首次创建文件），订阅者为空，事件被静默丢弃，表现为
/// 「创建了但没打开 / 时好时坏」。</para>
///
/// <para><b>怎么修：</b>把「待打开」变成**有状态**的请求，快慢两条路径互补：</para>
/// <list type="bullet">
///   <item><description>快路径：工具 <see cref="Request"/> 登记后立刻广播事件——编辑器已就绪时立即打开，并 <see cref="Complete"/> 销账；</description></item>
///   <item><description>慢路径：编辑器视图就绪（Loaded）时 <see cref="TryConsume"/> 兜底消费——覆盖「首次创建时消费者还不存在」。</description></item>
/// </list>
/// <para>不变量：只要 <see cref="Request"/> 过且未被 <see cref="Complete"/>/<see cref="Clear"/>，
/// 消费者一旦就绪就必然恰好打开一次。</para>
/// </summary>
public sealed class PendingEditorOpenStore
{
    private readonly object _lock = new();
    private string? _path;

    /// <summary>登记一个待打开请求（后写覆盖先写）。传空/空白等同撤销登记。</summary>
    public void Request(string? filePath)
    {
        lock (_lock) _path = string.IsNullOrWhiteSpace(filePath) ? null : filePath;
    }

    /// <summary>是否还有未被消费的待打开请求。</summary>
    public bool HasPending
    {
        get { lock (_lock) return !string.IsNullOrEmpty(_path); }
    }

    /// <summary>只读查看当前待打开路径（不清除）。</summary>
    public string? Peek()
    {
        lock (_lock) return _path;
    }

    /// <summary>
    /// 尝试消费：仅当 <paramref name="isConsumerReady"/> 返回 true 时取走并返回路径；
    /// 否则**保留**请求返回 null，供下次重试。<paramref name="isConsumerReady"/> 为 null 视为已就绪。
    /// </summary>
    public string? TryConsume(Func<bool>? isConsumerReady = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(_path)) return null;
            if (isConsumerReady is not null && !isConsumerReady()) return null;

            var value = _path;
            _path = null;
            return value;
        }
    }

    /// <summary>
    /// 快路径已经打开了该文件时销账：仅当当前登记的就是该路径才清除，
    /// 避免「快路径打开了 A」把期间新登记的另一请求 B 误清。
    /// </summary>
    public void Complete(string? filePath)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(filePath) &&
                string.Equals(_path, filePath, StringComparison.OrdinalIgnoreCase))
            {
                _path = null;
            }
        }
    }

    /// <summary>无条件清空待处理请求。</summary>
    public void Clear()
    {
        lock (_lock) _path = null;
    }
}
