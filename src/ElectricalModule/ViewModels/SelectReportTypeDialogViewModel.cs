using System.Collections.ObjectModel;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「确定报表」对话框 VM（选择报表类型，图 2）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class SelectReportTypeDialogViewModel : BindableBase, IDialogAware
{
    public SelectReportTypeDialogViewModel()
    {
        // 完全复刻 EPLAN 标准报表字典清单
        ReportTypes = new ObservableCollection<string>
        {
            "PLC 地址概览", "PLC 图表", "PLC 卡总览", "标题页/封面",
            "表格文档", "部件汇总表", "部件列表", "部件组总览",
            "插头连接图", "插头图表", "插头总览", "导管/电线图",
            "电缆布线图", "电缆连接图", "电缆图表", "电缆总览",
            "电位总览", "端子连接图", "端子排列图", "端子排总览",
            "端子图表", "分散设备清单", "符号总览", "管道及仪表流程图:管路概览",
            "结构标识符总览", "连接列表", "目录", "切口图例"
        };
        _selectedReportType = ReportTypes[3]; // 默认选中「标题页/封面」

        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public ObservableCollection<string> ReportTypes { get; }

    /// <summary>输出形式下拉（页 / 手动放置）。</summary>
    public ObservableCollection<string> OutputForms { get; } = new() { "页", "手动放置" };

    private string _selectedOutputForm = "页";
    public string SelectedOutputForm
    {
        get => _selectedOutputForm;
        set => SetProperty(ref _selectedOutputForm, value);
    }

    private string _sourceProject = "hzsh_fxxw";
    public string SourceProject
    {
        get => _sourceProject;
        set => SetProperty(ref _sourceProject, value);
    }

    private bool _isManualSelect;
    public bool IsManualSelect
    {
        get => _isManualSelect;
        set => SetProperty(ref _isManualSelect, value);
    }

    private string _selectedReportType = string.Empty;
    public string SelectedReportType
    {
        get => _selectedReportType;
        set => SetProperty(ref _selectedReportType, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        if (string.IsNullOrEmpty(SelectedReportType))
        {
            MessageBox.Show("请选择一个报表类型！", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RequestClose.Invoke(new DialogParameters { { "SelectedReportType", SelectedReportType } }, ButtonResult.OK);
    }

    // ── IDialogAware ──────────────────────────────────────────────────────────
    public string Title => "确定报表";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters) { }
}
