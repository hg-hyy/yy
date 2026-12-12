namespace Core.Models;

/// <summary>
/// 工具审批弹窗的展示数据（结构化）。
///
/// <para>为什么不用纯文本：审批内容本身是有层级的 ——「哪个工具」+「要执行什么」+
/// 「风险提示」。旧实现把三者拼成一段字符串塞进通用确认框，既不好读也不好看。
/// 结构化后由 <c>ToolApprovalDialog</c> 分层渲染（工具名徽章 / 代码块 / 风险提示）。</para>
/// </summary>
public sealed class ToolApprovalPrompt
{
    /// <summary>工具名，例如 RunShellCommand / RunScript / CreateFile。</summary>
    public string ToolName { get; set; } = "";

    /// <summary>一句话说明这一步在做什么。</summary>
    public string Headline { get; set; } = "Agent 申请调用工具";

    /// <summary>主体内容：命令行原文，或工具参数的 JSON。</summary>
    public string Content { get; set; } = "";

    /// <summary>是否属于「在本机执行」类操作（决定图标、强调色与风险话术）。</summary>
    public bool IsCommand { get; set; }

    /// <summary>内容语言标签（bash / json / text），用于代码块角标。</summary>
    public string Language { get; set; } = "text";

    /// <summary>风险提示语。</summary>
    public string Warning { get; set; } = "";
}
