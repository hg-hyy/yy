using System.Threading.Tasks;
using Core.Models;
using Prism.Dialogs;
using ElectricalModule.Views;

namespace ElectricalModule.Infrastructure;

/// <summary>
/// 对话框静态桥：把「已 MVVM 化的 UserControl 对话框」包装成 async 调用，
/// 供 Window code-behind（无构造注入能力）或迁移期旧调用点使用。
/// 内部一律走 Prism 非模态 Show + TCS —— 禁 ShowDialog（模态循环阻断 WebView2 通信，
/// 1~2 分钟后 EmbeddedBrowserWebView.dll 看门狗杀进程，0x80000003）。
/// </summary>
public static class DialogBridges
{
    /// <summary>
    /// 弹出结构标识符选择器，返回选中的 Code（取消返回 null）。
    /// </summary>
    public static Task<string?> PickStructureIdentifierAsync(IdentifierPickerType pickerType, ProjectStructureManager manager, string current = "")
    {
        var dialogService = ElectricalServices.ResolveDialogService();
        if (dialogService == null) return Task.FromResult<string?>(null);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new DialogParameters
        {
            { "PickerType", pickerType },
            { "Manager", manager },
            { "Current", current ?? "" }
        };
        dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            tcs.TrySetResult(r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code")
                ? r.Parameters.GetValue<string>("Code")
                : null);
        });
        return tcs.Task;
    }

    /// <summary>
    /// 弹出完整页名构建框，返回拼接后的完整页名（取消返回 null）。
    /// </summary>
    public static Task<string?> PickFullPageNameAsync(string higherLevel, string location, string docType, string pageName)
    {
        var dialogService = ElectricalServices.ResolveDialogService();
        if (dialogService == null) return Task.FromResult<string?>(null);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new DialogParameters
        {
            { "HigherLevel", higherLevel ?? "" },
            { "Location", location ?? "" },
            { "DocType", docType ?? "" },
            { "PageName", pageName ?? "" }
        };
        dialogService.Show("FullPageNameDialog", p, r =>
        {
            tcs.TrySetResult(r.Result == ButtonResult.OK && r.Parameters.ContainsKey("FullPageName")
                ? r.Parameters.GetValue<string>("FullPageName")
                : null);
        });
        return tcs.Task;
    }

    /// <summary>
    /// 弹出报表块起始页框，返回拼接后的起始页（取消返回 null）。
    /// </summary>
    public static Task<string?> PickReportBlockStartPageAsync(
        string currentStartPage,
        string reportType,
        ProjectStructureManager? manager = null,
        IEnumerable<DiagramTabItem>? existingPages = null)
    {
        var dialogService = ElectricalServices.ResolveDialogService();
        if (dialogService == null) return Task.FromResult<string?>(null);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = new DialogParameters
        {
            { "CurrentStartPage", currentStartPage ?? "" },
            { "ReportType", reportType ?? "" },
            { "Manager", manager ?? new ProjectStructureManager() },
            { "ExistingPages", existingPages ?? Enumerable.Empty<DiagramTabItem>() }
        };
        dialogService.Show("ReportBlockStartPageDialog", p, r =>
        {
            tcs.TrySetResult(r.Result == ButtonResult.OK && r.Parameters.ContainsKey("StartPage")
                ? r.Parameters.GetValue<string>("StartPage")
                : null);
        });
        return tcs.Task;
    }
}
