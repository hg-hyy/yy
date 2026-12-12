using Core.Models;

namespace Agent.Web;

/// <summary>对话流里一帧的类别。</summary>
internal enum AgentStreamFrameKind
{
    /// <summary>正文增量（唯一会被当成"回复内容"的类别）。</summary>
    Text,

    /// <summary>工具轨迹（调试/旁路遥测，不参与正文拼接）。</summary>
    Tool,

    /// <summary>
    /// 推理/思考增量（模型思维链）。**不是回复正文** —— 界面上应折叠显示或单独一块，
    /// 也绝不能计入"有没有答"的字符统计（2026-12-01 起与正文严格分流）。
    /// </summary>
    Reasoning,

    /// <summary>工具审批请求。</summary>
    Approval,

    /// <summary>审批已被处理（结算通知，多页面共用时靠它收敛）。</summary>
    ApprovalResolved,

    /// <summary>
    /// 会话共享状态变更（AG-UI <c>STATE_DELTA</c>，RFC 6902 patch）。
    /// 运行中途用户在别的页面改了选择（工作区/产品/版本/文档）时推一帧，
    /// 前端据此更新侧栏，而不是等到下一轮 STATE_SNAPSHOT。
    /// </summary>
    StateDelta,

    /// <summary>
    /// 生成式 UI 卡片（2026-12-01）。工具 <c>RenderUiCard</c> 产出，翻成 AG-UI 的
    /// <c>CUSTOM{name:"ui.card"}</c>。**不是正文**，不计入字数/结局判定。
    /// </summary>
    UiCard,

    /// <summary>
    /// 子 Agent 活动（2026-12-01）。翻成 AG-UI 的 <c>SUBAGENT_STARTED/FINISHED/ERROR</c>。
    /// <para>数据源是 Core 的 <c>SubAgentProgressEvent</c> / <c>SubAgentTaskCompletedEvent</c>
    /// （WPF 面板也订同一份）—— 网页端以前只看到"卡很久"，因为这三类事件没接到 AG-UI。</para>
    /// </summary>
    SubAgent,

    /// <summary>
    /// 系统提示（2026-12-01）：**不是正文**，不计入回复内容。目前唯一的来源是
    /// "带附件失败 → 去掉附件重试"这条降级路径，用来告诉调用方"这一轮模型没看到附件"。
    /// </summary>
    Notice,

    /// <summary>本轮失败。</summary>
    Error,
}

/// <summary>
/// 一次对话流里的一帧（2026-11-29，能力协商 + trace 旁路）。
///
/// <para><b>为什么不再用 <c>\0</c> 前缀拼字符串</b>：正文与控制数据（审批、工具轨迹、错误）
/// 原来共用一条 <c>Channel&lt;string&gt;</c>，靠 <c>"\0APPROVAL:"</c> 这类前缀嗅探分流。
/// 三个后果：</para>
/// <list type="number">
/// <item>正文里只要出现 <c>\0</c> 就得靠"前缀恰好匹配"来自证清白，判错一次就把正文当控制帧吞掉；</item>
/// <item>读取侧是字符串分发，**漏一个分支就静默丢事件**（没有编译期保护）；</item>
/// <item>调试数据（工具轨迹）与作为真源的正文混在同一条流里，客户端无法区分
/// "这是要显示的文本"与"这是旁路遥测"。</item>
/// </list>
///
/// <para>现在类型化：正文只能是 <see cref="AgentStreamFrameKind.Text"/>；
/// 工具轨迹走独立 SSE 事件（<c>event: tool</c>），客户端不认识就忽略，
/// 也不影响任何按正文计数的逻辑（字数、结局判定）。</para>
/// </summary>
internal sealed record AgentStreamFrame(AgentStreamFrameKind Kind, object? Data = null)
{
    public static AgentStreamFrame Text(string text) => new(AgentStreamFrameKind.Text, text);

    public static AgentStreamFrame Tool(AgentToolCallTrace trace) => new(AgentStreamFrameKind.Tool, trace);

    /// <summary>推理增量（AG-UI 侧翻成 REASONING_MESSAGE_CONTENT）。</summary>
    public static AgentStreamFrame Reasoning(string text) => new(AgentStreamFrameKind.Reasoning, text);

    public static AgentStreamFrame Approval(WebApprovalRequest request)
        => new(AgentStreamFrameKind.Approval, request);

    public static AgentStreamFrame ApprovalResolved(AgentWebHost.ApprovalNotice notice)
        => new(AgentStreamFrameKind.ApprovalResolved, notice);

    public static AgentStreamFrame Error(string message) => new(AgentStreamFrameKind.Error, message);

    /// <summary>共享状态增量（RFC 6902 操作数组）。</summary>
    public static AgentStreamFrame StateDelta(IReadOnlyList<object> ops)
        => new(AgentStreamFrameKind.StateDelta, ops);

    /// <summary>生成式 UI 卡片。</summary>
    public static AgentStreamFrame Card(UiCard card) => new(AgentStreamFrameKind.UiCard, card);

    public static AgentStreamFrame SubAgent(SubAgentNotice notice) => new(AgentStreamFrameKind.SubAgent, notice);

    /// <summary>系统提示（不计入正文）。</summary>
    public static AgentStreamFrame Hint(string text) => new(AgentStreamFrameKind.Notice, text);

    public string AsText() => Data as string ?? "";

    public AgentToolCallTrace? AsTool() => Data as AgentToolCallTrace;

    public string AsReasoning() => Data as string ?? "";

    public WebApprovalRequest? AsApproval() => Data as WebApprovalRequest;

    public AgentWebHost.ApprovalNotice? AsNotice() => Data as AgentWebHost.ApprovalNotice;

    public SubAgentNotice? AsSubAgent() => Data as SubAgentNotice;

    public string AsError() => Data as string ?? "未知错误";

    /// <summary>系统提示正文（<see cref="AgentStreamFrameKind.Notice"/>）。</summary>
    public string AsHint() => Data as string ?? "";

    public IReadOnlyList<object>? AsStateDelta() => Data as IReadOnlyList<object>;

    public UiCard? AsCard() => Data as UiCard;
}

/// <summary>子 Agent 完成通知（2026-12-01，来自 Core 的 <c>SubAgentTaskCompletedEvent</c>）。</summary>
internal sealed record SubAgentNotice(
    string TaskId, string AgentKey, string AgentName, string State, string? Result);
