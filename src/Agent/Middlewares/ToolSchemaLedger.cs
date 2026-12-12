using System.Collections.Concurrent;

namespace Agent.Middlewares;

/// <summary>
/// 工具定义（schema）的逐轮账本（2026-11-29，借鉴清单 ⑨「工具定义只发增量」）。
///
/// <para><b>先说结论（诚实边界）</b>：本仓面向的 OpenAI 兼容端点是**无状态**的 ——
/// 每次请求都必须带完整 <c>tools</c>，少一个模型就看不见它。因此"只发增量"在没有端点级
/// 工具注册/引用机制的前提下**做不到**，把 <c>tools</c> 省掉只会让模型失去工具能力
/// （表现为"它不动手了"，不报错，最难排查）。<c>/meta</c> 里据此如实声明
/// <c>toolSchemaDelta=false</c>，而不是声明 true 却照发全量（那是假绿）。</para>
///
/// <para><b>那这个类做什么</b>：把"每轮重复发了多少、值不值得做增量"变成**可观测的数字**，
/// 并且抓住一个真正有害的现象 —— <b>一轮之内工具集发生变化</b>。
/// 后者有两个真实代价：① 前缀缓存从变化点起全部失效（同一条请求贵好几倍）；
/// ② 模型中途看到"多了一个工具"，容易在长任务里改主意。
/// 旧实现只在 <c>turn/request</c> 里各记一个 hash，没有任何地方比较它们，
/// 于是"这轮为什么贵"永远查不到。</para>
///
/// <para><b>采样口径</b>：只统计 <c>tag=Chat</c> 的请求（与 <see cref="AgentRequestLog"/> 同口径），
/// 压缩/记忆提取那些旁路调用的工具集不同，混进来会把"变化次数"算成噪音。</para>
/// </summary>
internal static class ToolSchemaLedger
{
    private sealed record Entry(string Hash, IReadOnlyList<string> Names);

    /// <summary>按会话记住"上一轮发了什么"。不按 runId：一轮结束后的第一次请求同样要能比较。</summary>
    private static readonly ConcurrentDictionary<string, Entry> Last = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, int> SessionChanges = new(StringComparer.OrdinalIgnoreCase);

    private static long _rounds;
    private static long _changes;
    private static long _reusableChars;

    /// <summary>一次观察的结果（也供单测直接断言，不必去读全局计数）。</summary>
    /// <param name="First">该会话的第一次观察。</param>
    /// <param name="Changed">工具名集合或 schema 变了（hash 不同）。</param>
    /// <param name="Added">本轮新增的工具名。</param>
    /// <param name="Removed">本轮消失的工具名。</param>
    /// <param name="ReusableChars">本轮工具定义字符数（若端点支持"不变就复用"，这就是本可省下的量）。</param>
    internal readonly record struct Observation(
        bool First, bool Changed, IReadOnlyList<string> Added, IReadOnlyList<string> Removed, long ReusableChars);

    /// <summary>全局计数（<c>/metrics</c> 用）。</summary>
    public static (long Rounds, long Changes, long ReusableChars) Snapshot()
        => (Interlocked.Read(ref _rounds), Interlocked.Read(ref _changes), Interlocked.Read(ref _reusableChars));

    /// <summary>某个会话历史上发生过几次工具集变化（诊断"这轮为什么贵"时按会话查）。</summary>
    public static int ChangesOf(string? sessionId)
        => sessionId is not null && SessionChanges.TryGetValue(sessionId, out var n) ? n : 0;

    /// <summary>测试用：清掉某个会话的记忆与计数。</summary>
    public static void Forget(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        Last.TryRemove(sessionId, out _);
        SessionChanges.TryRemove(sessionId, out _);
    }

    /// <summary>
    /// 观察一次模型请求的工具集形状。<b>绝不抛</b>（跑在每次请求的路径上）。
    /// </summary>
    public static Observation Observe(string? sessionId, AgentMiddlewares.RequestShape shape)
    {
        Interlocked.Increment(ref _rounds);

        var key = string.IsNullOrWhiteSpace(sessionId) ? "(none)" : sessionId!;
        var reusable = shape.ToolChars;
        Interlocked.Add(ref _reusableChars, reusable);

        try
        {
            if (!Last.TryGetValue(key, out var previous))
            {
                Last[key] = new Entry(shape.ToolSchemaHash, shape.ToolNames);
                return new Observation(true, false, Array.Empty<string>(), Array.Empty<string>(), reusable);
            }

            if (string.Equals(previous.Hash, shape.ToolSchemaHash, StringComparison.Ordinal))
                return new Observation(false, false, Array.Empty<string>(), Array.Empty<string>(), reusable);

            // ── 变了：算清"多了什么、少了什么"，并在日志里说人话 ──────────
            Interlocked.Increment(ref _changes);
            SessionChanges.AddOrUpdate(key, 1, (_, n) => n + 1);

            var before = new HashSet<string>(previous.Names, StringComparer.OrdinalIgnoreCase);
            var after = new HashSet<string>(shape.ToolNames, StringComparer.OrdinalIgnoreCase);
            var added = shape.ToolNames.Where(n => !before.Contains(n)).ToList();
            var removed = previous.Names.Where(n => !after.Contains(n)).ToList();

            Last[key] = new Entry(shape.ToolSchemaHash, shape.ToolNames);

            var detail = (added.Count > 0 ? " +" + string.Join(",", added) : "")
                         + (removed.Count > 0 ? " -" + string.Join(",", removed) : "");
            Core.Services.LogService.Instance.AddLog("ToolSchema",
                $"[{key}] 工具集在会话内变化（{previous.Names.Count} → {shape.ToolNames.Count}{detail}）："
                + "前缀缓存从这一段起失效，且模型需要重新认识新工具；长任务里尽量别中途挂/摘工具。",
                "warn");

            return new Observation(false, true, added, removed, reusable);
        }
        catch
        {
            return new Observation(false, false, Array.Empty<string>(), Array.Empty<string>(), reusable);
        }
    }
}
