using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;

namespace Shared.Extensions;

// 发送通知的扩展方法，方便调用
public static class EventAggregatorExtensions
{
    public static void Notify(this IEventAggregator ea,
        string title, string message,
        NotificationType type = NotificationType.Info,
        bool autoDismiss = true)
    {
        ea.GetEvent<ShowNotificationEvent>().Publish(new NotificationModel
        {
            Title = title,
            Message = message,
            Type = type,
            AutoDismiss = autoDismiss
        });
    }
}

public static class DialogEx
{
    private static IDialogServiceEx _dialogService;

    public static void Initialize(IDialogServiceEx dialogService)
    {
        _dialogService = dialogService;
    }
    public static bool Show(this IDialogServiceEx _dialogService,
        string title, string message,
        MessageBoxType type = MessageBoxType.Warning, bool mode = true) => _dialogService.ShowConfirmAsync(title, message, type, mode);

}

public static class MessageBoxEx
{
    private static IDialogServiceEx _dialogService;

    public static void Initialize(IDialogServiceEx dialogService)
    {
        _dialogService = dialogService;
    }

    /// <summary>
    /// 弹出对话框
    /// </summary>
    /// <param name="message">内容</param>
    /// <param name="title">标题</param>
    /// <param name="type">图标类型</param>
    /// <param name="isConfirmMode">true: 显示是/否按钮；false: 只显示确定/取消</param>
    /// <returns>用户点击“是”返回 true</returns>
    public static bool Show(string message, string title = "提示", MessageBoxType type = MessageBoxType.Info, bool isConfirmMode = true)
    {
        if (_dialogService == null)
            throw new InvalidOperationException("MessageBoxEx is not initialized. Call Initialize in App.xaml.cs.");

        // 如果不是在 UI 线程，自动调度到 UI 线程执行
        if (System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            return _dialogService.ShowConfirmAsync(title, message, type, isConfirmMode);
        }
        else
        {
            return System.Windows.Application.Current.Dispatcher.Invoke(() =>
                _dialogService.ShowConfirmAsync(title, message, type, isConfirmMode));
        }
    }

    /// <summary>
    /// 工具审批专用弹窗（结构化：工具名徽章 + 命令/参数代码块 + 风险提示）。
    /// 返回 true 表示用户点了「允许执行」。
    /// </summary>
    public static bool ShowToolApproval(ToolApprovalPrompt prompt)
    {
        if (_dialogService == null)
            throw new InvalidOperationException("MessageBoxEx is not initialized. Call Initialize in App.xaml.cs.");

        if (System.Windows.Application.Current.Dispatcher.CheckAccess())
            return _dialogService.ShowToolApproval(prompt);

        return System.Windows.Application.Current.Dispatcher.Invoke(() =>
            _dialogService.ShowToolApproval(prompt));
    }

    /// <summary>
    /// ★ 2026-11-14：Agent 向用户提问（user-questions 通道）。
    /// 返回用户答案；取消 / 对话框服务未初始化返回 null。
    /// </summary>
    public static string? ShowAskUser(AgentAskUserPrompt prompt)
    {
        if (_dialogService == null) return null;

        if (System.Windows.Application.Current == null) return null;
        if (System.Windows.Application.Current.Dispatcher.CheckAccess())
            return _dialogService.ShowAskUser(prompt);

        return System.Windows.Application.Current.Dispatcher.Invoke(() =>
            _dialogService.ShowAskUser(prompt));
    }

    /// <summary>
    /// 提问的**有界**版本（2026-11-18，无人值守 L2 第 2 项）。
    ///
    /// <para>与同步版的关键差别：**不在调用线程上等**。同步版走 <c>Dispatcher.Invoke</c>，
    /// 弹窗一开就把工具线程钉住，外面加多少超时都没有意义。</para>
    ///
    /// <para>没有 UI / 弹窗服务未初始化 ⇒ 返回 null，由 <see cref="AskUserPolicy"/> 按"无通道"处理。</para>
    /// </summary>
    public static Task<AskUserReply?> ShowAskUserAsync(
        AgentAskUserPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        if (_dialogService == null) return Task.FromResult<AskUserReply?>(null);

        if (System.Windows.Application.Current == null) return Task.FromResult<AskUserReply?>(null);

        return _dialogService.ShowAskUserAsync(prompt, timeoutSec, ct);
    }

    /// <summary>
    /// 工具审批的**有界**版本（2026-11-19）。
    ///
    /// <para>与同步版 <see cref="ShowToolApproval"/> 的关键差别：**不在调用线程上等**。
    /// 同步版走 <c>Dispatcher.Invoke</c> + 模态 <c>ShowDialog</c>，弹窗一开就把调用线程钉住，
    /// 人走开就永久挂住，而且审批闸门被占住、后续审批全部排队。</para>
    ///
    /// <para>没有 UI / 弹窗服务未初始化 ⇒ 返回 <c>false</c>（fail-closed：无人处理绝不放行）。</para>
    /// </summary>
    public static Task<bool> ShowToolApprovalAsync(
        ToolApprovalPrompt prompt, int timeoutSec, CancellationToken ct = default)
    {
        if (_dialogService == null) return Task.FromResult(false);

        if (System.Windows.Application.Current == null) return Task.FromResult(false);

        return _dialogService.ShowToolApprovalAsync(prompt, timeoutSec, ct);
    }
}