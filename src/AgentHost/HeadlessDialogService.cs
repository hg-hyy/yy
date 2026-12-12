using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Prism.Dialogs;

namespace AgentHost;

/// <summary>
/// 无 UI 宿主用的弹窗替代（2026-11-21）。
///
/// <para>独立进程里没有 WPF 消息循环，任何"弹个框问一下"的实现都不可能工作。这里统一
/// **fail-closed**：确认类返回 false、审批返回 false、提问返回"无人回答"。</para>
///
/// <para>注意：Web 会话的工具审批**不走这里** —— 它由 <c>AgentWebHost</c> 注入的
/// <c>IToolApprovalBroker</c>（SSE 推送 + 回调 POST）接管。这个类是兜底：
/// 万一路径没有 broker（后台调度、子 Agent），宁可拒绝，也不静默放行。</para>
/// </summary>
internal sealed class HeadlessDialogService : IDialogServiceEx
{
    private readonly Action<string>? _log;

    public HeadlessDialogService(Action<string>? log = null) => _log = log;

    public bool ShowConfirmAsync(string title, string message, MessageBoxType type, bool mode)
    {
        _log?.Invoke($"[无 UI] 确认框已按「取消」处理：{title} — {message}");
        return false;
    }

    public bool ShowToolApproval(ToolApprovalPrompt prompt)
    {
        _log?.Invoke($"[无 UI] 未接审批通道的工具调用已拒绝：{prompt.ToolName}");
        return false;
    }

    public Task<bool> ShowToolApprovalAsync(ToolApprovalPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        ShowToolApproval(prompt);
        return Task.FromResult(false);
    }

    public string? ShowAskUser(AgentAskUserPrompt prompt)
    {
        // 提问的"没人回答"是独立语义，不是"用户点了取消"——调用方据此给模型解释
        _log?.Invoke($"[无 UI] 提问无人回答：{prompt?.Question}");
        return null;
    }

    public Task<AskUserReply?> ShowAskUserAsync(AgentAskUserPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        ShowAskUser(prompt);
        return Task.FromResult<AskUserReply?>(AskUserReply.TimedOutReply);
    }
}

/// <summary>
/// Prism 的 <see cref="IDialogService"/> 在无 UI 宿主里的替身（2026-11-21）。
///
/// <para><c>GenerateService</c> 发的是 <c>ShowDialog("ApprovalView", …)</c> —— 那是 Prism 的区域弹窗，
/// 没有 WPF 就弹不出来。这里统一按"用户取消"回执，让调用方走既有的取消分支，而不是挂住等人。</para>
/// </summary>
internal sealed class HeadlessPrismDialogService : IDialogService
{
    private readonly Action<string>? _log;

    public HeadlessPrismDialogService(Action<string>? log = null) => _log = log;

    public void Show(string name) => Reject(name, null, null);

    public void Show(string name, IDialogParameters parameters) => Reject(name, parameters, null);

    public void Show(string name, IDialogParameters parameters, DialogCallback callback)
        => Reject(name, parameters, callback);

    public void ShowDialog(string name, DialogCallback callback) => Reject(name, null, callback);

    public void ShowDialog(string name, IDialogParameters parameters, DialogCallback callback)
        => Reject(name, parameters, callback);

    private void Reject(string name, IDialogParameters? parameters, DialogCallback? callback)
    {
        _log?.Invoke($"[无 UI] 弹窗 [{name}] 已按「取消」处理");
        callback?.Invoke(new Prism.Dialogs.DialogResult(ButtonResult.Cancel));
    }
}
