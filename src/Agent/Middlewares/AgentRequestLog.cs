using Microsoft.Extensions.AI;
using Core.Services;

namespace Agent.Middlewares;

/// <summary>
/// ★★★ 2026-11-16（P0，`turn/request`）：把「这一次模型请求到底看到了什么形状」落进会话日志。
///
/// <para><b>它解决的具体问题</b>：前缀缓存按「请求前缀逐字节相同」命中，而是否相同只取决于
/// instructions / tools / 历史三份的内容与顺序。这三份全在运行时拼出来，
/// 现状是**只能从月底账单反推**「是不是有人在中间插了一段每次都变的东西」。
/// 有了指纹：同一 run 内三个 hash 都不变 ⇒ 后面每次请求都该命中缓存；
/// 若 <c>InstrHash</c> 每次都变 ⇒ 问题在系统提示的易变段（时间戳/会话 id/待办摘要），
/// 若只有 <c>MsgHash</c> 变 ⇒ 正常（工具结果在增长）。</para>
///
/// <para><b>为什么用 AsyncLocal 而不是加参数</b>：中间件签名由 M.E.AI 决定
/// （<c>messages, options, innerClient, ct</c>），拿不到 sessionId/runId；
/// 而 <c>TokenMeter</c> / <c>RunBudgetGuard</c> 已经是同一套做法——"run 开始时设定，
/// 深处读取"正是 AsyncLocal 的语义。**写入不回流**这点在这里是优点：
/// 子 Agent 在自己的异步流里 <see cref="Begin"/> 之后改的是它自己那份，
/// 父 run 的会话/轮次/序号完全不受影响。</para>
///
/// <para><b>只记 tag=Chat</b>：压缩摘要（Compaction）与记忆提取（Memory）确实也是模型请求，
/// 但它们用的是另一份提示与另一条前缀，跟主对话的前缀缓存不是同一笔账；
/// 混进 <c>seq</c> 还会让「第几次工具循环」这个语义失真。</para>
/// </summary>
internal static class AgentRequestLog
{
    private sealed class Scope
    {
        public string? SessionId;
        public string? RunId;
        public string? RootDir;
        public int Seq;

        /// <summary>
        /// ★ 2026-12-09：本次请求的字节级快照结论。**写在共享的 Scope 实例上**（不是另立 AsyncLocal）：
        /// 快照在内层中间件（ChatClientMiddleware）里捕获，<c>turn/request</c> 在外层（UsageMiddleware）
        /// 里写，而 AsyncLocal 的改动**只向下流不向上回**——用 Scope 上的字段才能让外层看到内层的结论。
        /// </summary>
        public Core.Services.CallTraceStore.Entry? PendingTrace;

        /// <summary>快照序号，与 <see cref="Seq"/> 各自单调：两条记录各自独立，任一缺失都不该让另一个串号。</summary>
        public int TraceSeq;
    }

    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>
    /// 当前 run id（没有 run 作用域时 null）。
    ///
    /// <para>★★★ 2026-11-16（压缩相位闸门）：压缩住在历史读取侧，一轮工具循环 N 次请求
    /// 就会进 N 次管线（<c>AppendOnly</c> 分支也回锅）。判"这是不是同一轮"需要一个
    /// **零 I/O** 的 run 标识——去读 <c>LastOpenRunId</c> 等于每次模型请求都整文件读一遍日志。
    /// 这个作用域本来就是 run 级的，直接读即可。</para>
    /// </summary>
    public static string? CurrentRunId => Current.Value?.RunId;

    /// <summary>当前会话 id（没有作用域时 null）。字节级快照按它落目录。</summary>
    public static string? CurrentSessionId => Current.Value?.SessionId;

    /// <summary>当前落盘根目录（生产为 null ⇒ 用默认 logs/sessions）。</summary>
    public static string? CurrentRootDir => Current.Value?.RootDir;

    /// <summary>下一次快照的序号（从 1 起；与 <c>turn/request</c> 的 seq 各自独立计数）。</summary>
    public static int NextTraceSeq()
        => Current.Value is { } scope ? Interlocked.Increment(ref scope.TraceSeq) : 0;

    /// <summary>把快照结论暂存给外层写 <c>turn/request</c>（内层捕获、外层取用）。</summary>
    internal static void StashTrace(Core.Services.CallTraceStore.Entry? entry)
    {
        if (Current.Value is { } scope) scope.PendingTrace = entry;
    }

    /// <summary>
    /// 开始一轮的请求记账；返回的对象恢复上一份环境（<c>using</c> 用）。
    /// <para>即使 <paramref name="sessionId"/> 为空也**必须**换一份空作用域：
    /// 否则委派出去的子 Agent（拿不到会话 id）会继承父的那份，把自己的请求
    /// 记进父的会话与 run 里——那是最难查的一类脏数据。</para>
    /// </summary>
    /// <param name="rootDir">测试用：覆盖落的根目录。生产调用方不传。</param>
    public static IDisposable Begin(string? sessionId, string? runId, string? rootDir = null)
    {
        var previous = Current.Value;
        Current.Value = new Scope
        {
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
            RunId = runId,
            RootDir = rootDir,
            Seq = 0,
        };
        return new Restore(previous);
    }

    private readonly struct Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    /// <summary>
    /// 写一条 <c>turn/request</c>。旁路：任何异常都不许影响这一次模型调用。
    /// </summary>
    public static void Observe(
        AgentMiddlewares.RequestShape shape,
        string? model,
        bool streaming,
        UsageDetails? usage,
        AgentMiddlewares.CacheUsage cache,
        string? tag = "Chat")
    {
        if (!string.Equals(tag, "Chat", StringComparison.OrdinalIgnoreCase)) return;

        var scope = Current.Value;
        if (scope?.SessionId is null) return;

        try
        {
            // ★ 2026-11-16：单价只有在这里同时拿得到「模型 + 用量」。
            //   逐请求落一条微元，才能回答「这一轮贵在哪一次请求」而不是只知道总量。
            var price = ModelPricing.For(model);
            long? costMicros = usage is null
                ? null
                : price.Micros(usage.InputTokenCount ?? 0, usage.OutputTokenCount ?? 0);

            // ★ 2026-12-09：内层捕获的字节级快照结论并进同一条 turn/request。
            //   取完即清：一次请求只该带一个 hash，残留会让下一次请求"继承"上一次的证据。
            var trace = scope.PendingTrace;
            scope.PendingTrace = null;

            AgentSessionLog.RecordRequest(scope.SessionId, new AgentTurnRecord
            {
                RunId = scope.RunId,
                At = DateTimeOffset.Now,
                Seq = Interlocked.Increment(ref scope.Seq),
                Model = model,
                Streaming = streaming,
                InstrChars = shape.InstructionsChars,
                InstrHash = shape.InstructionsHash,
                ToolNames = shape.ToolNames.Count > 0 ? shape.ToolNames : null,
                ToolSchemaHash = shape.ToolSchemaHash,
                MsgCount = shape.MessageCount,
                MsgChars = (int)Math.Min(shape.MessageChars, int.MaxValue),
                MsgHash = shape.MessageHash,
                InputTokens = usage?.InputTokenCount,
                OutputTokens = usage?.OutputTokenCount,
                // 「没上报」与「上报 0」必须分开：Reported=false 时 cached 无意义
                CachedTokens = cache.Reported ? cache.Hit : null,
                CacheReported = cache.Reported,
                CostMicros = costMicros,

                // 字节级快照：只带 hash / 体积 / 是否落盘，正文在 calltrace 目录里
                TraceHash = trace?.Hash,
                TraceBytes = trace?.Bytes,
                TraceStored = trace?.Stored,
            }, scope.RootDir);

            // ★ 2026-11-29（借鉴 ⑨）：同一次观察里顺手记"工具集有没有在本会话内变过"。
            //   旧实现只把 hash 写进日志，没有任何地方比较 —— 于是"这轮为什么贵几倍"
            //   永远查不到（变化点之前的前缀缓存全失效）。这里不改变请求内容，只做记账。
            ToolSchemaLedger.Observe(scope.SessionId, shape);
        }
        catch { /* 旁路日志失败不影响模型调用 */ }
    }

    /// <summary>SHA256 前 8 字节 → 16 位小写 hex。<c>null</c>/空串也返回 16 个 0（形态稳定）。</summary>
    public static string Hash16(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "0000000000000000";
        return Hash16(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>已算好的摘要 → 16 位小写 hex（只取前 8 字节：日志要能一眼比，不需要全量）。</summary>
    public static string Hash16(byte[] digest)
    {
        if (digest is null || digest.Length == 0) return "0000000000000000";
        var take = Math.Min(8, digest.Length);
        return Convert.ToHexString(digest, 0, take).ToLowerInvariant();
    }
}
