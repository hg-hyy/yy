using Microsoft.Extensions.AI;

namespace Agent.Middlewares;

/// <summary>
/// ★★★ 2026-11-15（移植 pi 的 <c>failToolCallsFromTruncatedMessage</c>）：输出被
/// <c>max_tokens</c> 截断时，**本轮所有工具调用一律拒绝执行**。
///
/// <para><b>为什么必须拦</b>：流式工具参数是分片到达、由框架做"尽力抢救"式解析的。
/// 回复在 token 上限处被腰斩时，抢救出来的参数<b>可能完全合法</b>——能过 schema 校验、
/// 能点下去、能改文件——但它是半句话。pi 的做法是宁可不执行：整批失败，让模型带着
/// 明确提示重发完整参数。这比"执行了一个看起来对、其实缺字段的调用"安全一个数量级。</para>
///
/// <para><b>为什么只能挂在这一层</b>：工具真正执行发生在
/// <c>FunctionInvokingChatClient</c> 内部。AgentService 那个 while 循环
/// （<c>AgentService.cs:818</c> 的 <c>FinishReason == Length</c>）只是**事后**知道被截断，
/// 用来给用户提示与"继续"按钮——那时工具早跑完了，副作用已经产生。</para>
///
/// <para><b>为什么用静态表而不是 AsyncLocal</b>：AsyncLocal 只向下流，不向上回流。
/// 中间件在枚举结束时设的标记，函数循环（上层）看不到。CallId 全局唯一，
/// 用带 TTL 的静态表既安全又不需要改框架调用栈——与 <see cref="ToolCallRecovery"/>
/// 同款边界（上限 + 一次性消费）。</para>
///
/// <para>一次性消费：命中即从表里摘掉。即使同一 CallId 因重放再次进入，
/// 也不会被重复判失败（第二次会照常执行，因为它已不再是"被截断的那次"）。</para>
/// </summary>
public static class TruncatedToolCallGuard
{
    /// <summary>待拒执行调用上限。防止异常路径把表撑爆（正常一轮最多几个）。</summary>
    public const int MaxPending = 256;

    /// <summary>条目存活时间。超过即视为陈旧（进程内的 CallId 不会复用，仅防内存泄漏）。</summary>
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, (string Tool, DateTime At)> Pending =
        new(StringComparer.Ordinal);

    public static int PendingCount { get { lock (Gate) return Pending.Count; } }

    /// <summary>
    /// 登记"这条响应被截断"，把其中的工具调用标记为不可执行。
    /// 只认 <see cref="ChatFinishReason.Length"/>；其它 finish reason 原样放行、零开销。
    /// </summary>
    /// <returns>本次登记的数量（0 表示没被截断或没有工具调用）。</returns>
    public static int MarkFromResponse(ChatResponse? response, string? tool = null)
    {
        if (response is null || response.FinishReason != ChatFinishReason.Length) return 0;

        var ids = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<FunctionCallContent>()
            .Select(c => c.CallId)
            .ToList();

        return Mark(ids, tool);
    }

    /// <summary>登记一批 CallId。空 id 跳过（无法配对的内容不猜）。</summary>
    public static int Mark(IEnumerable<string?>? callIds, string? tool = null, DateTime? now = null)
    {
        if (callIds is null) return 0;

        var at = now ?? DateTime.UtcNow;
        var marked = 0;
        lock (Gate)
        {
            PruneLocked(at);
            foreach (var id in callIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (Pending.Count >= MaxPending) break;
                if (Pending.ContainsKey(id)) continue;
                Pending[id] = (tool ?? "", at);
                marked++;
            }
        }
        return marked;
    }

    /// <summary>
    /// 该调用是否属于"被截断的那条响应"。命中即消费（一次性）。
    /// <paramref name="tool"/> 回传登记时的工具名，用于错误文案（可能为空）。
    /// </summary>
    public static bool TryConsume(string? callId, out string tool)
    {
        tool = "";
        if (string.IsNullOrWhiteSpace(callId)) return false;

        lock (Gate)
        {
            PruneLocked(DateTime.UtcNow);
            if (!Pending.TryGetValue(callId, out var entry)) return false;
            Pending.Remove(callId);
            tool = entry.Tool;
            return true;
        }
    }

    /// <summary>
    /// 回给模型的文本（模型可见措辞，不是给用户的）。刻意写清"为什么没执行"与
    /// "该怎么重发"——否则模型会以为是工具坏了，转而绕道去改文件凑结果。
    /// </summary>
    public static string BlockText(string? tool = null)
    {
        var head = string.IsNullOrWhiteSpace(tool) ? "[truncated]" : $"[truncated] tool={tool}";
        return head + " code=OutputTruncated retryable=yes\n"
               + "message: 这条调用的参数来自一条被输出上限（max_tokens）截断的回复，可能缺字段或被半句截断；"
               + "为避免用坏参数产生副作用，本次**未执行**。\n"
               + "hint: 把这一步拆小后重发一次完整调用（必要时先分次读取再执行）。不要假设它已经跑过，"
               + "也不要换工具去绕开——用完整参数重发同一个调用即可。";
    }

    /// <summary>清空（测试与切换会话用）。</summary>
    public static void Clear()
    {
        lock (Gate) Pending.Clear();
    }

    private static void PruneLocked(DateTime now)
    {
        if (Pending.Count == 0) return;
        var expired = Pending.Where(kv => now - kv.Value.At > Ttl).Select(kv => kv.Key).ToList();
        foreach (var key in expired) Pending.Remove(key);
    }
}
