namespace Core.Models;

/// <summary>
/// Agent 向用户发起的提问（user-questions 通道）。
///
/// ★ 2026-11-14：借鉴 DeepSeek Harness —— 运行中缺关键信息、需要在方案间做选择时，
/// agent 应该**问**，而不是瞎猜后把错误结果跑完。
/// 与审批（ToolApprovalPrompt）的区别：审批是「放行/拒绝」的布尔门控；
/// 提问是要**内容**（自由文本或选项），回答会作为工具结果回到模型。
/// </summary>
public sealed class AgentAskUserPrompt
{
    /// <summary>问题本身：说清为什么需要这个信息。</summary>
    public string Question { get; set; } = "";

    /// <summary>可选选项（非空时渲染为按钮，点击即答）。分隔符「|」由工具侧解析。</summary>
    public IReadOnlyList<string> Choices { get; set; } = Array.Empty<string>();

    /// <summary>谁在问（主 Agent / 子 Agent「X」）——子 Agent 提问不署名会被当成主 Agent 的问题。</summary>
    public string Owner { get; set; } = "Agent";
}
