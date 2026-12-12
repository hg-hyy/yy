using System.Windows;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 给页编号选项（从原 RenumberPagesDialog.xaml.cs 搬移，行为不变）。
/// 普通可写属性类，XAML 直接 TwoWay 绑到 Options.*，Ok 时整体回传。
/// </summary>
public class RenumberOptions
{
    public bool ApplyToEntireProject { get; set; }
    public bool StructureRelated { get; set; } = true;
    public int StartNumber { get; set; } = 1;
    public int Step { get; set; } = 1;
    public bool KeepText { get; set; } = true;
}

/// <summary>
/// 「给页编号」对话框 VM（EPLAN 标准批量重排页号选项）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class RenumberPagesDialogViewModel : BindableBase, IDialogAware
{
    public RenumberPagesDialogViewModel()
    {
        OkCommand = new DelegateCommand(() =>
            RequestClose.Invoke(new DialogParameters { { "Options", Options } }, ButtonResult.OK));
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public RenumberOptions Options { get; } = new();

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    // ── IDialogAware ────────────────────────────────────────────────────────

    public string Title => "给页编号";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters) { }
}
