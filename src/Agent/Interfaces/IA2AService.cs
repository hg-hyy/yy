using Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Interfaces;

/// <summary>AgentCard 里对本机有用的信息（不把 A2A SDK 类型泄漏到 UI 层）。</summary>
/// <param name="SecuritySchemes">卡片声明的鉴权方案（空 = 未声明）。</param>
/// <param name="Streaming">卡片 capabilities.streaming。</param>
/// <param name="PushNotifications">卡片 capabilities.pushNotifications。</param>
/// <param name="Interfaces">每个 supportedInterfaces 的 URL。</param>
public sealed record A2ACardInfo(
    string Name,
    string Description,
    string Version,
    IReadOnlyList<string> Skills,
    IReadOnlyList<string> ProtocolBindings,
    IReadOnlyList<string>? SecuritySchemes = null,
    bool Streaming = false,
    bool PushNotifications = false,
    IReadOnlyList<string>? Interfaces = null);

/// <summary>
/// 远端任务的快照（2026-12-01，A2A 客户端 task 生命周期）。
/// 只暴露 UI/模型真正需要的字段，不把 A2A SDK 的 <c>Task</c> 类型泄漏出去。
/// </summary>
/// <param name="TaskId">任务 id（<c>tasks/get</c> / <c>tasks/cancel</c> 的入参）。</param>
/// <param name="ContextId">上下文 id（同一段会话的任务共享）。</param>
/// <param name="State">规范状态串，如 <c>TASK_STATE_WORKING</c> / <c>TASK_STATE_COMPLETED</c>。</param>
/// <param name="IsTerminal">终态（完成/失败/取消/拒绝）—— 终态之后 cancel 无意义。</param>
/// <param name="StatusMessage">状态附带的文本（多半是进度或失败原因）。</param>
/// <param name="Text">任务产物（artifacts 里的文本）拼成的正文。</param>
/// <param name="HistoryCount">任务历史消息条数（远端返回时才有）。</param>
public sealed record A2ATaskSnapshot(
    string TaskId,
    string ContextId,
    string State,
    bool IsTerminal,
    string StatusMessage,
    string Text,
    int HistoryCount = 0);

/// <summary>推送配置（<c>pushNotificationConfig</c>）。远端不支持时抛带提示的异常。</summary>
public sealed record A2APushConfig(string? Id, string TaskId, string Url, string? Token);

/// <summary>发消息的结果：正文 + 远端任务 id（有的话）。</summary>
public sealed record A2ASendResult(string Text, string? TaskId, string? ContextId);

/// <summary>
/// A2A（Agent2Agent）客户端：把远端 Agent 的 AgentCard 发现出来，
/// 并作为工具挂到本机 ChatAgent 上（官方 Agent Framework 的
/// A2ACardResolver → AgentCard.AsAIAgent() → RunAsync 链路）。
///
/// ★ 2026-11-15 A 档：补齐 Artifact / DataPart 提取、流式调用、卡片 TTL 与安全声明。
/// ★ 2026-12-01：补齐**任务生命周期**（tasks/get、tasks/cancel、tasks/resubscribe、
///   pushNotificationConfig 增删查）。原来只有 message/send —— 远端跑十分钟的活一旦超时，
///   本机只能整轮重来、用户点"停止"远端还在跑。
/// </summary>
public interface IA2AService
{
    /// <summary>配置里的全部端点（含未启用的，供管理界面展示）。</summary>
    IReadOnlyList<A2AAgentConfig> GetEndpoints();

    /// <summary>启用中的端点 → 可挂给模型的工具函数（每个端点一个）。</summary>
    IReadOnlyList<AIFunction> GetTools();

    /// <summary>抓取并缓存指定端点的 AgentCard；失败抛带排查提示的异常。</summary>
    Task<A2ACardInfo> DiscoverAsync(A2AAgentConfig endpoint, CancellationToken ct = default);

    /// <summary>向远端 Agent 发一次消息并返回其答复文本（含 Artifact / 结构化数据）。</summary>
    Task<string> SendAsync(A2AAgentConfig endpoint, string message, CancellationToken ct = default);

    /// <summary>
    /// 流式发消息：每次 yield 一段新增文本。卡片声明 streaming 时走 SSE，
    /// 否则由官方 SDK 回退到非流式；调用方负责聚合。
    /// </summary>
    IAsyncEnumerable<string> SendStreamingAsync(A2AAgentConfig endpoint, string message, CancellationToken ct = default);

    // ── 任务生命周期（2026-12-01）────────────────────────────────

    /// <summary>
    /// 发消息并带回**远端任务 id**。与 <see cref="SendAsync"/> 的区别只在返回类型：
    /// 走 <c>message/send</c> 原始客户端（JSON-RPC / HTTP+JSON），能把 <c>Task</c> 的 id
    /// 交给调用方，之后才能 <see cref="GetTaskAsync"/> / <see cref="CancelTaskAsync"/>。
    /// <para>远端只回 Message（不建任务）时 <c>TaskId</c> 为 null。</para>
    /// </summary>
    Task<A2ASendResult> SendWithTaskAsync(A2AAgentConfig endpoint, string message, CancellationToken ct = default);

    /// <summary>查任务状态与产物（<c>tasks/get</c>）。</summary>
    Task<A2ATaskSnapshot> GetTaskAsync(A2AAgentConfig endpoint, string taskId,
        int? historyLength = null, CancellationToken ct = default);

    /// <summary>
    /// 请求远端取消任务（<c>tasks/cancel</c>）。返回取消后的任务快照 ——
    /// 远端可能"收到取消但仍处于 working"（协作式取消），所以看 <c>State</c> 而不是当成已停。
    /// </summary>
    Task<A2ATaskSnapshot> CancelTaskAsync(A2AAgentConfig endpoint, string taskId, CancellationToken ct = default);

    /// <summary>
    /// 重新订阅一个已在跑的任务（<c>tasks/resubscribe</c>）：断线/超时后接着收增量，
    /// 不必从头再发一遍。每次 yield 一行格式化文本（状态变化 / 产物增量）。
    /// </summary>
    IAsyncEnumerable<string> ResubscribeAsync(A2AAgentConfig endpoint, string taskId, CancellationToken ct = default);

    /// <summary>注册推送配置（<c>tasks/pushNotificationConfig/set</c>）。远端未声明能力时会失败。</summary>
    Task<A2APushConfig> CreatePushConfigAsync(A2AAgentConfig endpoint, string taskId, string url,
        string? token = null, CancellationToken ct = default);

    /// <summary>读回推送配置；远端返回空时给 null。</summary>
    Task<A2APushConfig?> GetPushConfigAsync(A2AAgentConfig endpoint, string taskId, string configId,
        CancellationToken ct = default);

    /// <summary>删除推送配置。返回 false ＝ 远端说没有这条。</summary>
    Task<bool> DeletePushConfigAsync(A2AAgentConfig endpoint, string taskId, string configId,
        CancellationToken ct = default);

    /// <summary>该端点最近一次已知的任务 id（供"接着查/取消上一个任务"用；没有则 null）。</summary>
    string? LastTaskId(A2AAgentConfig endpoint);

    /// <summary>配置增删改后清空卡片缓存。</summary>
    void InvalidateCache();
}
