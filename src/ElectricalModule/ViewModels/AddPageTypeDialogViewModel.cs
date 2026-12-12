using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「添加页类型」对话框 VM（EPLAN 工业标准页类型全集列表 + 双击确定）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class AddPageTypeDialogViewModel : BindableBase, IDialogAware
{
    public AddPageTypeDialogViewModel()
    {
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    /// <summary>100% 完整录入截图中的工业标准页类型全集。</summary>
    public static readonly ObservableCollection<string> FullEplanPageTypes = new()
    {
        "PLC 图表 (自动式)",
        "PLC 地址概览 (自动式)",
        "PLC卡总览 (自动式)",
        "修订总览 (自动式)",
        "分散设备清单 (自动式)",
        "切口图例 (自动式)",
        "制造商/供应商列表 (自动式)",
        "占位符对象总览 (自动式)",
        "图框文档 (自动式)",
        "导管/电线图 (自动式)",
        "拓扑: 已布线的电缆/连接 (自动式)",
        "拓扑: 布线路径列表 (自动式)",
        "拓扑: 布线路径图 (自动式)",
        "插头图表 (自动式)",
        "插头总览 (自动式)",
        "插头连接图 (自动式)",
        "标题页/封面 (自动式)",
        "电位总览 (自动式)",
        "电缆图表 (自动式)",
        "电缆布线图 (自动式)",
        "电缆总览 (自动式)",
        "电缆连接图 (自动式)",
        "目录 (自动式)",
        "端子图表 (自动式)",
        "端子排列图 (自动式)",
        "端子总览 (自动式)",
        "端子连接图 (自动式)",
        "符号总览 (自动式)",
        "管道及仪表流程图:管路概览 (自动式)",
        "箱柜设备清单 (自动式)",
        "结构标识符总览 (自动式)",
        "表格文档 (自动式)",
        "装箱清单 (自动式)",
        "设备列表 (自动式)",
        "设备连接图 (自动式)",
        "连接列表 (自动式)",
        "部件列表 (自动式)",
        "部件汇总表 (自动式)",
        "部件组总览 (自动式)",
        "项目选项总览 (自动式)",
        "预规划:介质概览表 (自动式)",
        "预规划:管路等级概览表 (自动式)",
        "预规划:结构段图 (自动式)",
        "预规划:结构段总览 (自动式)",
        "预规划:结构段模板总览 (自动式)",
        "预规划:结构段模板设计 (自动式)",
        "预规划:规划对象图 (自动式)",
        "预规划:规划对象总览 (自动式)"
    };

    public ObservableCollection<string> PageTypes => FullEplanPageTypes;

    private string _selectedPageType = "";
    public string SelectedPageType
    {
        get => _selectedPageType;
        set => SetProperty(ref _selectedPageType, value);
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        if (string.IsNullOrEmpty(SelectedPageType))
        {
            RequestClose.Invoke(new DialogResult(ButtonResult.Cancel));
            return;
        }
        RequestClose.Invoke(new DialogParameters { { "PageType", SelectedPageType } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "添加页类型";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var current = "";
        if (parameters != null && parameters.ContainsKey("Current"))
            current = parameters.GetValue<string>("Current") ?? "";

        if (!string.IsNullOrWhiteSpace(current))
        {
            var matched = FullEplanPageTypes.FirstOrDefault(x => x.Contains(current));
            SelectedPageType = matched ?? FullEplanPageTypes.FirstOrDefault() ?? "";
        }
        else
        {
            SelectedPageType = FullEplanPageTypes.FirstOrDefault() ?? "";
        }
    }
}
