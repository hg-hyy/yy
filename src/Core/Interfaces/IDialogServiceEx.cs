using Core.Enums;
using Core.Models;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Interfaces;

public interface IDialogServiceEx
{
    bool ShowConfirmAsync(string title, string message, MessageBoxType type, bool mode);

    /// <summary>
    /// 工具审批专用弹窗（结构化展示：工具名 / 命令或参数 / 风险提示）。
    /// 返回 true 表示用户点了「允许执行」。
    /// </summary>
    bool ShowToolApproval(ToolApprovalPrompt prompt);

    /// <summary>
    /// 工具审批的**有界**版本（2026-11-19）：弹窗自己到点关闭，超时返回 <c>false</c>（fail-closed）。
    ///
    /// <para><b>为什么必须有</b>：同步版是模态 <c>ShowDialog</c> 挡住调用线程，人走开就永久挂住；
    /// 而且审批通道的全局闸门被它占着，后续所有审批一起排队。界面上不会显示"在等审批"，
    /// 用户回来只看到"agent 卡住了"。</para>
    ///
    /// <para><b>超时必须 fail-closed</b>：无人处理时绝不能放行 —— 那是"没人同意也能执行命令"。</para>
    ///
    /// <para>默认实现回落到同步版本（保持既有实现可编译）：<b>没有覆写它的实现会退化成"会挂住"</b>，
    /// 所以门禁 <c>verify-tool-approval</c> 断言产品实现确实覆写了它。</para>
    /// </summary>
    Task<bool> ShowToolApprovalAsync(ToolApprovalPrompt prompt, int timeoutSec, CancellationToken ct = default)
        => Task.FromResult(ShowToolApproval(prompt));

    /// <summary>
    /// ★ 2026-11-14：Agent 向用户提问（user-questions 通道）。
    /// 返回用户输入的答案文本；取消/关闭返回 null。
    /// </summary>
    string? ShowAskUser(AgentAskUserPrompt prompt);

    /// <summary>
    /// 提问的**有界**版本（2026-11-18，无人值守 L2 第 2 项）：弹窗自己到点关闭，
    /// 超时返回 <see cref="AskUserReply.TimedOutReply"/>，由调用方决定怎么向模型解释。
    ///
    /// <para>默认实现回落到同步版本（保持现有实现可编译）：**没有覆写它的实现会退化成"会挂住"**，
    /// 所以门禁 `verify-ask-user` 会断言产品实现确实覆写了它。</para>
    /// </summary>
    Task<AskUserReply?> ShowAskUserAsync(AgentAskUserPrompt prompt, int timeoutSec, CancellationToken ct = default)
        => Task.FromResult<AskUserReply?>(new AskUserReply(ShowAskUser(prompt), false));
}
