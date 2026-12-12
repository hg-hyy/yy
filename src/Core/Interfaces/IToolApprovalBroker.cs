using Core.Models;

namespace Core.Interfaces;

/// <summary>
/// 一次工具审批的结局（2026-11-21）。
///
/// <para>为什么要把"没批准"分成四种：<c>false</c> 一个布尔分不清
/// 「人点了拒绝」「等到超时没人管」「根本没有通道把请求送到人眼前」。
/// 后两种不是用户的决定，日志与界面上必须分开说 —— 否则排障时会把
/// "前端没接上审批"当成"用户不批准"。</para>
/// </summary>
public enum ToolApprovalOutcome
{
    /// <summary>人明确点了「允许」。</summary>
    Approved,

    /// <summary>人明确点了「拒绝」。</summary>
    Denied,

    /// <summary>有通道，但在超时时间内没人回答（fail-closed）。</summary>
    Timeout,

    /// <summary>没有可用的通道（例如非流式请求、前端未连上）—— 请求压根没送到人眼前。</summary>
    NoChannel,

    /// <summary>调用被取消（用户点停止 / 连接断开）。</summary>
    Cancelled,
}

/// <summary>
/// 工具审批的**宿主无关**出口（2026-11-21）。
///
/// <para>桌面用 WPF 模态框，Web 用「SSE 推一条请求 + 前端回调 POST」。
/// 两者对 Agent 的契约相同：给一个 <see cref="ToolApprovalPrompt"/>，回来一个
/// 允许/拒绝；<b>拿不到明确允许一律拒绝</b>（fail-closed）。</para>
///
/// <para>超时值由调用方传入（来自 <c>ToolApprovalPolicy.TimeoutSeconds</c>），
/// 实现方不要再自己发明一个 —— 两处超时值不一致时，用户看到的是"弹窗还在，
/// 后台已经按拒绝继续跑了"。</para>
/// </summary>
public interface IToolApprovalBroker
{
    /// <summary>同步询问（Agent 的审批中间件走的是这条同步路径）。</summary>
    bool Ask(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default);

    /// <summary>异步询问：并行扇出/不占线程时用。</summary>
    Task<bool> AskAsync(ToolApprovalPrompt prompt, int timeoutSeconds, CancellationToken ct = default);

    /// <summary>最近一次询问的结局（诊断用；实现方保证线程安全）。</summary>
    ToolApprovalOutcome LastOutcome { get; }
}
