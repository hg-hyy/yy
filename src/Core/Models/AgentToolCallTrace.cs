namespace Core.Models;

/// <summary>
/// 一次工具调用的轨迹（2026-11-29）。
///
/// <para><b>为什么需要它</b>：终端类 Agent 最容易踩的体验坑是"长时间静默" ——
/// 模型决定调工具后，用户看不到任何进展，只能干等，误以为卡死。Claude Code / Codex
/// 都会把"正在调 X"显式画到界面上。这个模型就是那条轨迹的载体。</para>
///
/// <para>由 <c>IAgentService.SendStreamingAsync</c> 的 <c>onToolCall</c> 回调发出：
/// 工具<b>开始</b>时一条（<see cref="Phase"/> = Call，带参数摘要），
/// <b>结束</b>时再一条（Phase = Result，带是否失败）。</para>
/// </summary>
public sealed class AgentToolCallTrace
{
    /// <summary>工具名，例如 RunShellCommand / FileRead / Grep。</summary>
    public string ToolName { get; init; } = "";

    /// <summary>调用标识（用于把 Result 配回对应的 Call）。</summary>
    public string? CallId { get; init; }

    /// <summary>阶段：调用开始 / 结果返回。</summary>
    public AgentToolCallPhase Phase { get; init; } = AgentToolCallPhase.Call;

    /// <summary>参数摘要（已脱敏、已截断）；Result 阶段为 null。</summary>
    public string? ArgsSummary { get; init; }

    /// <summary>
    /// 结构化参数（Call 阶段，已脱敏：敏感 key 的值为 ******）。
    ///
    /// <para><b>为什么要结构化而不是只给摘要字符串</b>：zagent 的参数呈现规则是
    /// 「第一个参数裸写（它就是这次调用关于什么）、其余带参数名、未传的显式 null/空串
    /// 不显示、块参数（多行 diff / 长文本）另起一块而不是挤成一行」。
    /// 这些都要求 UI 拿到键值对而不是 <c>"a: x, b: y"</c> 的压平字符串。</para>
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>>? Args { get; init; }

    /// <summary>结果摘要（Result 阶段才有，已截断为单行）。</summary>
    public string? ResultSummary { get; init; }

    /// <summary>
    /// 进程退出码（Result 阶段才有，仅执行类工具会填）。
    ///
    /// <para><b>为什么单独提出来</b>：执行类工具的结果文本是「退出码：X（耗时）→ 沙箱目录
    /// → 边界 → --- stdout --- → 几千字输出」。如果只在会话流里显示 160 字摘要，
    /// 这点额度会被前面几行样板吃光，<b>用户既看不到退出码也不看不到实际输出</b>。
    /// 提取成结构化字段后，退出码能单独上色（0 绿 / 非 0 红），输出走可折叠详情。</para>
    /// </summary>
    public int? ExitCode { get; init; }

    /// <summary>
    /// 结果详情（Result 阶段才有，保留原始换行，上限见 AgentService）。
    /// 供 UI 折叠展示完整 stdout/stderr，不再被 160 字摘要截断。
    /// </summary>
    public string? ResultDetail { get; init; }

    /// <summary>该次调用是否失败（Result 阶段才有意义）。</summary>
    public bool IsError { get; init; }
}

/// <summary>工具调用轨迹的阶段。</summary>
public enum AgentToolCallPhase
{
    /// <summary>模型发起了工具调用（尚未执行/正在执行）。</summary>
    Call,

    /// <summary>工具返回了结果（成功或失败）。</summary>
    Result,
}
