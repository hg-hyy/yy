using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「设置 - [报表类型]」对话框 VM（选定表格模板，图 3）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class ReportSettingsDialogViewModel : BindableBase, IDialogAware
{
    public ReportSettingsDialogViewModel()
    {
        // EPLAN 表格编号规范：如目录用 F28_*，封面用 F01_*，端子图表用 F13_*
        FormTemplates = new ObservableCollection<string>
        {
            "F01_001.f01", "F26_001.f26", "F28_001.f28", "F36_001.f36"
        };
        _selectedForm = FormTemplates[0];

        BrowseFormCommand = new DelegateCommand(OnBrowseForm);
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public ObservableCollection<string> FormTemplates { get; }

    private string _reportType = string.Empty;
    public string ReportType
    {
        get => _reportType;
        set => SetProperty(ref _reportType, value);
    }

    /// <summary>动态标题（复刻原 Window.Title = "设置 - {reportType}"）。</summary>
    public string DialogHeader => $"设置 - {ReportType}";

    private string _selectedForm = string.Empty;
    public string SelectedForm
    {
        get => _selectedForm;
        set => SetProperty(ref _selectedForm, value);
    }

    public DelegateCommand BrowseFormCommand { get; }
    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnBrowseForm()
    {
        var openFileDialog = new OpenFileDialog
        {
            Filter = "EPLAN 表格文件 (*.f*)|*.f*|所有文件 (*.*)|*.*",
            Title = "选择报表模板表格"
        };

        if (openFileDialog.ShowDialog() == true)
        {
            SelectedForm = Path.GetFileName(openFileDialog.FileName);
        }
    }

    private void OnOk()
    {
        RequestClose.Invoke(new DialogParameters { { "SelectedForm", SelectedForm } }, ButtonResult.OK);
    }

    // ── IDialogAware ──────────────────────────────────────────────────────────
    public string Title => "设置";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters != null && parameters.ContainsKey("ReportType"))
            ReportType = parameters.GetValue<string>("ReportType") ?? string.Empty;
    }
}
