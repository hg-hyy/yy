using System;
using System.Threading.Tasks;
using System.Windows;

namespace ElectricalModule.Infrastructure;

/// <summary>
/// 对话框结果约定：实现本接口的窗口，<see cref="ModalDialogHelper.ShowModalAsync"/>
/// 会在关闭时读取 <see cref="ModalResult"/> 作为返回值（true=确定，false=取消，null=直接关闭）。
/// 取代 Window.DialogResult —— WPF 禁止给非模态 Show() 的窗口设置 DialogResult
/// （.NET 10 实测：抛 InvalidOperationException；即使反射打开 _showingAsDialog 标志，
/// setter 也会因缺少 ShowDialog 内部状态而抛 NullReferenceException）。
/// </summary>
public interface IModalDialogResult
{
    bool? ModalResult { get; }
}

/// <summary>
/// ★★★ WebView2 保命助手：以「不阻塞主线程消息泵」的方式显示模态对话框。★★★
///
/// 背景（微软官方确认的 WebView2 线程模型铁律，见 threading-model#re-entrancy）：
///   <see cref="Window.ShowDialog"/> 会启动嵌套消息循环，占据主线程消息泵。
///   进程内一旦驻留 WebView2（本模块的图纸画布），嵌套循环期间 WebView2 的内部
///   通信（渲染帧 / 事件回调 / 看门狗心跳）全部被阻断，约 1~2 分钟后
///   EmbeddedBrowserWebView.dll 内部执行 __debugbreak()（异常码 0x80000003），
///   整个宿主进程被静默杀掉 —— 不抛托管异常、ProcessFailed 也不触发。
///   （WebView2Feedback #2542 / #4734 实锤：模态窗口使用一两分钟后随机崩溃）
///
/// 做法：禁用 Owner 输入 + 非模态 Show()。
///   - 消息泵全程运转 → WebView2 通信不中断；
///   - Owner.IsEnabled=false 让宿主不收键盘/鼠标（点击仅系统提示音），模态体验不变；
///   - 对话框关闭后恢复 Owner 并激活 —— 嵌套弹窗逐层禁/逐层恢复，天然成栈。
///
/// 结果回传：不依赖 Window.DialogResult（非模态下不可用），改用
/// <see cref="IModalDialogResult.ModalResult"/>；调用方写法保持不变：
///   if (await ModalDialogHelper.ShowModalAsync(dlg) == true) { ... }
/// 未实现 IModalDialogResult 的窗口返回 null（并按取消处理）。
/// </summary>
public static class ModalDialogHelper
{
    /// <summary>
    /// 以「不阻塞主线程消息泵」的方式显示模态对话框，await 其关闭。
    /// </summary>
    /// <param name="dialog">要显示的对话框（需已构造完成、DataContext 已就绪）</param>
    /// <param name="owner">宿主窗口；为空时取 dialog.Owner → Application.Current.MainWindow</param>
    /// <returns>对话框的 ModalResult（未实现 IModalDialogResult 时为 null）</returns>
    public static async Task<bool?> ShowModalAsync(Window dialog, Window? owner = null)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        var own = owner ?? dialog.Owner ?? Application.Current?.MainWindow;
        var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void RestoreOwner()
        {
            if (own != null)
            {
                own.IsEnabled = true;
                own.Activate();
            }
        }

        void OnClosed(object? sender, EventArgs e)
        {
            dialog.Closed -= OnClosed;
            RestoreOwner();
            tcs.TrySetResult((dialog as IModalDialogResult)?.ModalResult);
        }

        dialog.Closed += OnClosed;
        if (own != null)
        {
            // Owner 关系保留（Z 序 / 最小化跟随），但绝不能用模态 ShowDialog()
            // ★ 顺序铁律：Owner 必须在 Show() 之前设置（WPF 禁止显示后改 Owner）
            dialog.Owner = own;
            own.IsEnabled = false;
        }

        try
        {
            dialog.Show();
            dialog.Activate();
        }
        catch
        {
            // 开窗失败也要把 Owner 恢复，否则宿主窗口永久假死
            dialog.Closed -= OnClosed;
            RestoreOwner();
            throw;
        }

        return await tcs.Task;
    }
}
