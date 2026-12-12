using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「重命名项目/页」对话框 VM（旧名只读 + 新名输入 + 空名校验）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class RenameProjectDialogViewModel : BindableBase, IDialogAware
{
    public RenameProjectDialogViewModel()
    {
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    private string _oldName = "";
    public string OldName
    {
        get => _oldName;
        set => SetProperty(ref _oldName, value);
    }

    private string _newName = "";
    public string NewName
    {
        get => _newName;
        set => SetProperty(ref _newName, value);
    }

    private string _dialogTitle = "重命名项目";
    /// <summary>标题随用途切换（重命名项目 / 重命名页）。</summary>
    public string DialogTitle
    {
        get => _dialogTitle;
        set => SetProperty(ref _dialogTitle, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        var input = NewName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(input))
        {
            MessageBox.Show("项目名称不能为空！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RequestClose.Invoke(new DialogParameters { { "NewProjectName", input } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => DialogTitle;

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters == null) return;

        if (parameters.ContainsKey("OldName"))
        {
            OldName = parameters.GetValue<string>("OldName") ?? "";
            NewName = OldName;
        }
        if (parameters.ContainsKey("Title"))
            DialogTitle = parameters.GetValue<string>("Title") ?? "重命名项目";
    }
}
