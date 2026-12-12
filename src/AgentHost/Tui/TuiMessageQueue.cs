using System.Collections.Concurrent;

namespace AgentHost.Tui;

/// <summary>
/// 生成期间的输入队列（2026-12-10，对齐 Claude Code 的 Enter 排队 + Esc 中断）。
///
/// <para><b>为什么要队列而不是直接打断</b>：Claude Code 的默认行为是——生成期间按 Enter
/// 把消息<see cref="Enqueue"/>排队，不打断当前轮；工具调用完成后或轮次结束时按顺序送出。
/// 只有按 Esc 才<see cref="Interrupt"/>中断当前轮并立即送出。这样打字不会误打断长任务。</para>
///
/// <para><b>与审批的竞争</b>：审批/提问/确认也读同一个 stdin 泵。生成期的插话监听必须能被
/// 独占让路（<see cref="Blocked"/>），否则用户按 "2" 批准工具会被当成插话消息。
/// 队列本身不碰 stdin——它只存"已经读到的行"，仲裁交给 <c>ConsoleInputPump</c>。</para>
/// </summary>
internal sealed class TuiMessageQueue
{
    private readonly ConcurrentQueue<string> _items = new();

    /// <summary>插话监听是否临时让路（审批/提问期间置位）。</summary>
    public bool Blocked { get; set; }

    /// <summary>排队条数（给灰色提示用）。</summary>
    public int Count => _items.Count;

    /// <summary>把一行加入队列；空行不算（生成期空回车没意义）。</summary>
    public bool Enqueue(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        _items.Enqueue(text!);
        return true;
    }

    /// <summary>取出全部排队消息（按输入顺序），用于"轮次结束自动发送"。</summary>
    public IReadOnlyList<string> Drain()
    {
        var list = new List<string>();
        while (_items.TryDequeue(out var item)) list.Add(item);
        return list;
    }

    /// <summary>
    /// 中断时应发送什么（2026-12-10）。
    /// <para>Claude Code 语义：Esc 中断时"保留排队内容并立即发送"。若队列为空，
    /// 用调用方传入的草稿（用户打到一半没回车的文字）——否则 Esc 就白按了。</para>
    /// </summary>
    public IReadOnlyList<string> DrainForInterrupt(string? draft = null)
    {
        var list = new List<string>();
        while (_items.TryDequeue(out var item)) list.Add(item);
        if (list.Count == 0 && !string.IsNullOrWhiteSpace(draft)) list.Add(draft!);
        return list;
    }

    /// <summary>清空（换会话/退出时用，避免上一条会话的排队串到新会话）。</summary>
    public void Clear() => Drain();
}
