using Core.Interfaces;

using Core.Services;

namespace Shared.Services;

/// <summary>回退结果（给 UI 说人话用，不含异常）。</summary>
/// <param name="Ok">是否真的回退了。</param>
/// <param name="Error">失败原因（面向用户，不是堆栈）。</param>
/// <param name="LeafId">回退后会话游标钉在哪条消息上。</param>
/// <param name="RemovedMessages">日志里被丢掉的条数。</param>
/// <param name="DeletedRows">历史库里删掉的行数。</param>
public sealed record RewindResult(bool Ok, string? Error, string? LeafId, int RemovedMessages, int DeletedRows);

/// <summary>
/// 会话回退（2026-11-29，backlog ⑩ / `RewindToMessage`）。
///
/// <para><b>为什么不能只做一半</b>：会话有**两套账**——日志侧的消息树（`session/leaf` 游标）
/// 决定"界面上看到哪条分支"，而历史库（向量库 / `chat_history.db`）决定"模型这一轮看到什么"。
/// <c>RequirePerServiceCallChatHistoryPersistence=true</c> 意味着**每次服务调用前都读一次库**。
/// 只切游标 ⇒ 界面回退了、模型记得；只删库 ⇒ 界面还挂着已经删掉的消息。</para>
///
/// <para><b>顺序：先库后树</b>。库失败时树还没动，会话仍可用（用户只是回退没成功）；
/// 反过来（先切树后删库失败）会留下"界面已经回退、模型仍记得"的错位状态，更难解释。
/// 若库已截断而游标写入失败，结果里明确标注，让用户重开会话核对——不假装成功。</para>
/// </summary>
public static class SessionRewind
{
    /// <summary>
    /// 回退到 <paramref name="messageId"/> **之前**（这条消息本身也会被丢掉，方便改了重发）。
    /// </summary>
    public static async Task<RewindResult> ToMessageAsync(
        IAgentService agent, string sessionId, string messageId, CancellationToken ct = default)
    {
        if (agent is null) return new RewindResult(false, "Agent 未就绪", null, 0, 0);
        if (string.IsNullOrWhiteSpace(sessionId)) return new RewindResult(false, "没有当前会话", null, 0, 0);

        // ① 算安全切点（配对完整、不会拆 tool_call/tool_result）
        var point = AgentSessionLog.ResolveRewindPoint(sessionId, messageId);
        if (!point.Ok) return new RewindResult(false, point.Error, null, 0, 0);

        // ② 先截断库
        int deleted;
        try
        {
            deleted = await agent.TruncateHistoryAfterAsync(point.BoundaryAt!.Value, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new RewindResult(false, $"历史库截断失败：{ex.Message}（会话未改动）", null, 0, 0);
        }

        // ③ 再切树
        if (!AgentSessionLog.SelectLeaf(sessionId, point.LeafId))
        {
            return new RewindResult(false,
                "历史库已按回退点截断，但会话游标写入失败；请重开该会话核对（不要继续追加消息）",
                point.LeafId, point.RemovedMessages, deleted);
        }

        return new RewindResult(true, null, point.LeafId, point.RemovedMessages, deleted);
    }

    /// <summary>
    /// 列可回退的锚点（最近的 user 消息），给 `/rewind` 不带参数时展示。
    /// <para>只列 user：回退到 assistant/tool 中间需要额外解释"会连带丢掉哪些"，而且
    /// 安全切点会自动往前退，列出来的目标与实际落点可能不一致。</para>
    /// </summary>
    public static IReadOnlyList<(string MsgId, string Preview, DateTimeOffset At)> ListAnchors(
        string sessionId, int max = 8, string? rootDir = null)
    {
        try
        {
            var path = AgentSessionLog.ReadPath(sessionId, null, rootDir);
            return path
                .Where(r => string.Equals(r.Role, "user", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(r.MsgId))
                .TakeLast(Math.Max(1, max))
                .Select(r => (r.MsgId!, Preview(r.Text), r.At))
                .ToList();
        }
        catch
        {
            return Array.Empty<(string, string, DateTimeOffset)>();
        }

        static string Preview(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "(空)";
            var one = text.Replace("\r", "").Replace('\n', ' ').Trim();
            return one.Length <= 40 ? one : one[..40] + "…";
        }
    }
}
