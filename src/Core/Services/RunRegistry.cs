using Core.Services;
using System.IO;

namespace Core.Services;

/// <summary>
/// 一个 run 的**只读投影**（2026-11-29，MAF 方案 §4.2/§7 P0 "durable run 注册表"）。
///
/// <para><b>不新写一份账本</b>：run 的开始/结束/工具调用本来就记在
/// <see cref="AgentSessionLog"/> 的 JSONL 里（<c>turn/start</c> / <c>tool/call</c> / <c>turn/end</c>）。
/// 再建一张"注册表"表只会产生第二真相——两边不一致时没人知道该信谁。
/// 这里做的是"从事件流推导出当前状态"，与记忆里的铁律一致：**历史真源＝事件日志**。</para>
///
/// <para><b>为什么需要它</b>：Web 端断线重连 / 运维查"哪个会话还在跑"时，
/// 现在只能看到进程内的 <c>HostedAgentService</c>（重启即空）。而事件日志在磁盘上一直在，
/// 重启后照样能回答"上次那个 run 是跑完了、失败了，还是被进程带走了"。</para>
/// </summary>
public sealed record RunSummary(
    string SessionId,
    string? RunId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    long? DurationMs,
    int ToolCalls,
    string? StopReason,
    int LastEventIndex,
    bool WindowTruncated);

/// <summary>run 状态常量（与 <see cref="RunSummary.Status"/> 对应）。</summary>
public static class RunStatus
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";

    /// <summary>有 turn/start 但没有 turn/end —— 进程被杀 / 崩溃 / 还在跑。**这一类的价值最高**。</summary>
    public const string Interrupted = "interrupted";

    /// <summary>事件窗口里找不到 turn/start（很久以前的 run 被窗口截掉了）。</summary>
    public const string Unknown = "unknown";
}

/// <summary>
/// run 注册表的读侧实现：从 <see cref="AgentSessionLog"/> 的事件文件推导，
/// 并提供"按序号读取增量"给断线重连用。
/// </summary>
public static class RunRegistry
{
    /// <summary>推导时每个会话最多看多少条**尾部**事件（长会话不必把全部历史读进来）。</summary>
    public const int DefaultWindow = 500;

    /// <summary>增量读取单次最多返回多少条（分页上限，避免一次塞爆前端）。</summary>
    public const int MaxTake = 2_000;

    /// <summary>
    /// 列出各会话**最近一次 run** 的状态，按开始时间倒序。
    ///
    /// <para>只读每个文件尾部 <paramref name="window"/> 条：注册表的用途是"现在/刚才发生了什么"，
    /// 不是全量审计（全量审计用 <c>verify-session-truth</c>）。窗口不够时会标
    /// <see cref="RunSummary.WindowTruncated"/>，而不是假装数据完整。</para>
    /// </summary>
    public static IReadOnlyList<RunSummary> List(int maxSessions = 64, int window = DefaultWindow, string? rootDir = null)
    {
        var dir = AgentSessionLog.DirectoryOf(rootDir);
        if (!Directory.Exists(dir)) return [];

        var result = new List<RunSummary>();

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.jsonl")
                .Where(f => !f.EndsWith(".messages.jsonl", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(Math.Max(1, maxSessions));
        }
        catch
        {
            return result;
        }

        foreach (var file in files)
        {
            try
            {
                // 文件名就是 Sanitize 后的 sessionId；ReadEvents 会再 Sanitize 一次（幂等）
                var sid = Path.GetFileNameWithoutExtension(file);
                var events = AgentSessionLog.ReadEvents(sid, rootDir, Math.Max(1, window));
                var summary = Summarize(sid, events, window);
                if (summary is not null) result.Add(summary);
            }
            catch
            {
                // 单个会话文件坏了不该让整个列表消失
            }
        }

        return result.OrderByDescending(r => r.StartedAt).ToList();
    }

    /// <summary>把一段事件流折叠成"最近一个 run"的状态。没有事件时返回 null。</summary>
    public static RunSummary? Summarize(string sessionId, IReadOnlyList<AgentTurnRecord> events, int window = DefaultWindow)
    {
        if (events.Count == 0) return null;

        // ① 先找**最后一个** turn/start（从尾扫）：注册表报的是"最新那一轮"，
        //    不是"最后一个已闭合的轮"——否则跑着的第二轮会被第一轮的历史盖住。
        var lastStart = -1;
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (IsTurnStart(events[i])) { lastStart = i; break; }
        }

        // ② 在它之后找 turn/end（取最后一条）
        var lastEnd = -1;
        for (var i = events.Count - 1; i > lastStart; i--)
        {
            if (events[i].IsTurnEnd) { lastEnd = i; break; }
        }

        // ③ 窗口里没有 turn/start 但有 turn/end ⇒ 头被截掉了，不能假装是完整的一轮
        var truncated = lastStart < 0 && lastEnd >= 0;

        var from = lastStart >= 0 ? lastStart : 0;
        var to = events.Count - 1;

        var slice = new List<AgentTurnRecord>(to - from + 1);
        for (var i = from; i <= to; i++) slice.Add(events[i]);

        var startEvent = lastStart >= 0 ? events[lastStart] : slice[0];
        var endEvent = lastEnd >= 0 ? events[lastEnd] : null;

        var toolCalls = slice.Count(e => string.Equals(e.Kind, AgentLogKind.ToolCall, StringComparison.OrdinalIgnoreCase));

        var status = endEvent is null
            ? RunStatus.Interrupted
            : string.IsNullOrWhiteSpace(endEvent.StopReason)
                ? RunStatus.Completed
                : endEvent.StopReason!.Equals("None", StringComparison.OrdinalIgnoreCase)
                  || endEvent.StopReason.Equals("Completed", StringComparison.OrdinalIgnoreCase)
                    ? RunStatus.Completed
                    : RunStatus.Failed;

        if (truncated) status = RunStatus.Unknown;

        return new RunSummary(
            SessionId: sessionId,
            RunId: startEvent.RunId ?? endEvent?.RunId,
            Status: status,
            StartedAt: startEvent.At,
            EndedAt: endEvent?.At,
            DurationMs: endEvent?.DurationMs,
            ToolCalls: endEvent?.ToolCalls is > 0 ? endEvent!.ToolCalls : toolCalls,
            StopReason: endEvent?.StopReason,
            LastEventIndex: events.Count - 1,
            WindowTruncated: truncated);
    }

    /// <summary>
    /// 按序号读事件增量（断线重连用）。
    ///
    /// <para><paramref name="since"/> 是"客户端已经收到的条数"，返回从它开始的一段，
    /// <paramref name="next"/> 作为下一次的 <c>since</c>。序号是**文件行序**（从 0 起），
    /// 不是时间戳——时间戳会被系统时钟回拨坑，行序不会。</para>
    ///
    /// <para><b>注意</b>：事件日志里只有"形状"（工具调用、审批、结局），**没有正文 chunk**。
    /// 断线期间丢掉的只是已生成的文字；工具调用/审批/结局这些"会改变后续行为"的事件都能补齐。</para>
    /// </summary>
    public static IReadOnlyList<AgentTurnRecord> ReadEventsSince(string sessionId, int since, int take, out int next,
        string? rootDir = null)
    {
        var all = AgentSessionLog.ReadEvents(sessionId, rootDir);
        var from = Math.Clamp(since, 0, all.Count);
        var size = Math.Clamp(take, 1, MaxTake);

        var slice = new List<AgentTurnRecord>(Math.Min(size, all.Count - from));
        for (var i = from; i < all.Count && slice.Count < size; i++) slice.Add(all[i]);

        next = from + slice.Count;
        return slice;
    }

    private static bool IsTurnStart(AgentTurnRecord e)
        => string.Equals(e.Kind, AgentLogKind.TurnStart, StringComparison.OrdinalIgnoreCase);
}
