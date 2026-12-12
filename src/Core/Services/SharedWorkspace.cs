using System.Collections.Concurrent;
using System.Text;

namespace Core.Services;

/// <summary>
/// 多 Agent 共享工作区（黑板）。
///
/// <para><b>为什么需要它</b>：现有多 Agent 之间只有 <c>TestBridgeProvider</c> 那条命令桥 ——
/// 它传的是「指令」（继续/跳过/中止），传不了「事实」（跑到第几步、哪几条用例失败、错误栈是什么）。
/// 于是聊天侧的 Agent 只能看到"运行中/空闲"，想写报告只能凭猜；执行侧的 Agent 也不知道
/// 对方已经掌握了什么。传话会丢，黑板不会。</para>
///
/// <para><b>为什么是拉取式而不是每轮注入</b>：黑板内容可能很大（失败清单、日志片段），
/// 而每轮固定注入的 token 是要按轮计费的。所以它只通过工具被读写（<c>SharedWorkspaceTools</c>），
/// 不进 <c>AIContext.Instructions</c>。需要的一方主动去读。</para>
///
/// <para><b>按会话隔离</b>：同一个应用里可能有多个对话/多个执行任务，黑板按会话 id 分区，
/// 不同会话看不到彼此的条目。会话 id 由使用方通过委托延迟提供（切换会话无需重建实例）。</para>
///
/// <para><b>条目语义</b>：<c>key</c> 是槽位（如 <c>execution/summary</c>），同一 key 后写覆盖先写 ——
/// 这样"执行进度"这类会被反复更新的东西不会无限膨胀；需要留痕的内容请把多条写进同一个值里。</para>
/// </summary>
public sealed class SharedWorkspace
{
    /// <summary>单条内容上限，防止某个 Agent 把整篇日志粘进来把别人的上下文挤爆。</summary>
    public const int MaxEntryChars = 4000;

    /// <summary>一次快照最多回多少字符（读侧再兜一层）。</summary>
    public const int MaxSnapshotChars = 6000;

    private sealed record Entry(string Text, string Author, DateTime UpdatedAt);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Entry>> _byConversation =
        new(StringComparer.Ordinal);

    private readonly object _lock = new();

    private ConcurrentDictionary<string, Entry> Bucket(string? conversationId)
    {
        var cid = string.IsNullOrWhiteSpace(conversationId) ? "__default__" : conversationId!.Trim();
        return _byConversation.GetOrAdd(cid, static _ => new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal));
    }

    /// <summary>写入/覆盖一个槽位。返回实际是否写入（内容为空时拒绝）。</summary>
    public bool Post(string? conversationId, string key, string text, string author = "agent")
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.Length > MaxEntryChars ? text[..MaxEntryChars] + "…（已截断）" : text;
        Bucket(conversationId)["key:" + key.Trim()] =
            new Entry(trimmed, author, DateTime.Now);
        return true;
    }

    /// <summary>读取单个槽位；不存在返回 null。</summary>
    public string? Read(string? conversationId, string key)
        => Bucket(conversationId).TryGetValue("key:" + (key ?? "").Trim(), out var e)
            ? $"（{e.Author} @ {e.UpdatedAt:HH:mm:ss}）\n{e.Text}"
            : null;

    /// <summary>删除一个槽位。</summary>
    public bool Remove(string? conversationId, string key)
        => Bucket(conversationId).TryRemove("key:" + (key ?? "").Trim(), out _);

    /// <summary>清空本会话的全部条目（新任务开始时用，避免上一轮的陈旧事实误导）。</summary>
    public void Clear(string? conversationId) => Bucket(conversationId).Clear();

    /// <summary>是否为空（供工具决定要不要提示"先去写"）。</summary>
    public bool IsEmpty(string? conversationId) => Bucket(conversationId).IsEmpty;

    /// <summary>
    /// 渲染成可读文本，按更新时间升序。超过 <paramref name="maxChars"/> 时**保留最新的**并提示截断 ——
    /// 旧的进度不如最新的事实有用。
    /// </summary>
    public string Snapshot(string? conversationId, int maxChars = MaxSnapshotChars)
    {
        var bucket = Bucket(conversationId);
        if (bucket.IsEmpty) return string.Empty;

        List<(string Key, Entry Entry)> items;
        lock (_lock)
        {
            items = bucket
                .Select(kv => (Key: kv.Key.StartsWith("key:", StringComparison.Ordinal) ? kv.Key[4..] : kv.Key, Entry: kv.Value))
                .OrderBy(x => x.Entry.UpdatedAt)
                .ToList();
        }

        var picked = new List<string>();   // 先按"最新在前"收集，最后反转成升序
        int used = 0;
        bool truncated = false;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            var (key, entry) = items[i];
            var line = $"[{key}]（{entry.Author} @ {entry.UpdatedAt:HH:mm:ss}）\n{entry.Text}";
            if (used + line.Length > maxChars && picked.Count > 0)
            {
                truncated = true;
                break;
            }
            picked.Add(line);
            used += line.Length;
        }
        picked.Reverse();

        var sb = new StringBuilder();
        if (truncated)
            sb.AppendLine($"（较早的 {items.Count - picked.Count} 条未列出，只保留最新的）");
        sb.Append(string.Join("\n\n", picked));
        return sb.ToString();
    }
}
