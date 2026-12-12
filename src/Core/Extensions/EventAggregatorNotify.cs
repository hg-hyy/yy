using Core.Events;
using Core.Models;
using Prism.Events;

namespace Core.Extensions;

/// <summary>
/// 发通知的扩展方法（2026-12-06，从 <c>Shared.Extensions</c> 抽出）。
///
/// <para><b>为什么单独抽出来</b>：它只依赖 Prism 的 <see cref="IEventAggregator"/> 和三个 Core 类型
/// （<see cref="ShowNotificationEvent"/>/<see cref="NotificationModel"/>/<see cref="NotificationType"/>），
/// 没有一行 WPF。原先它和 <c>MessageBoxEx</c>（WPF 弹窗）挤在同一个文件里，
/// 导致 <c>Agent</c> 想用 <c>Notify</c> 就得引用整个 <c>Shared</c>。</para>
/// </summary>
public static class EventAggregatorNotify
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
