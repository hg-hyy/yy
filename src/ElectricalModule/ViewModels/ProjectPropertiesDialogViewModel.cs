using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Core.Models;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「项目属性」对话框 VM（4 大页：属性/统计/结构/状态 + 顶部重命名）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class ProjectPropertiesDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private List<DiagramTabItem> _tabs = new();

    public ProjectPropertiesDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        OkCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogParameters { { "CurrentProjectName", ProjectTitle } }, ButtonResult.OK));
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        ApplyCommand = new DelegateCommand(() => MessageBox.Show("项目配置与结构规则已成功应用！", "提示", MessageBoxButton.OK, MessageBoxImage.Information));
        RenameCommand = new DelegateCommand(OnRename);
        AddPropCommand = new DelegateCommand(() => PropertyRows.Add(new ProjectPropertyRow { Name = "自定义属性", Value = "数值" }));
        DelPropCommand = new DelegateCommand(OnDelProp);
    }

    // ── 顶部标题栏 ──────────────────────────────────────────────────────────
    private string _projectTitle = "";
    public string ProjectTitle
    {
        get => _projectTitle;
        set => SetProperty(ref _projectTitle, value);
    }

    private string _projectPath = "";
    public string ProjectPath
    {
        get => _projectPath;
        set => SetProperty(ref _projectPath, value);
    }

    // ── 4 视图导航（互斥单选，替代原 NavRadio_Checked） ─────────────────────
    private string _activeView = "Props";
    public string ActiveView
    {
        get => _activeView;
        private set
        {
            if (SetProperty(ref _activeView, value))
            {
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsPropsView)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsStatsView)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsStructView)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsStatusView)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(PropsVisible)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(StatsVisible)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(StructVisible)));
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusVisible)));
            }
        }
    }

    public bool IsPropsView
    {
        get => ActiveView == "Props";
        set { if (value) ActiveView = "Props"; }
    }

    public bool IsStatsView
    {
        get => ActiveView == "Stats";
        set { if (value) ActiveView = "Stats"; }
    }

    public bool IsStructView
    {
        get => ActiveView == "Struct";
        set { if (value) ActiveView = "Struct"; }
    }

    public bool IsStatusView
    {
        get => ActiveView == "Status";
        set { if (value) ActiveView = "Status"; }
    }

    public Visibility PropsVisible => ActiveView == "Props" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatsVisible => ActiveView == "Stats" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StructVisible => ActiveView == "Struct" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusVisible => ActiveView == "Status" ? Visibility.Visible : Visibility.Collapsed;

    // ── 视图 1：属性表单 ────────────────────────────────────────────────────
    public ObservableCollection<ProjectPropertyRow> PropertyRows { get; } = new();

    private ProjectPropertyRow? _selectedProperty;
    public ProjectPropertyRow? SelectedProperty
    {
        get => _selectedProperty;
        set => SetProperty(ref _selectedProperty, value);
    }

    // ── 视图 2：统计大屏 ────────────────────────────────────────────────────
    public ObservableCollection<PageTypeStatisticRow> StatisticRows { get; } = new();

    private string _createdPages = "0";
    public string CreatedPages
    {
        get => _createdPages;
        private set => SetProperty(ref _createdPages, value);
    }

    private string _reportPages = "0";
    public string ReportPages
    {
        get => _reportPages;
        private set => SetProperty(ref _reportPages, value);
    }

    private string _totalPages = "0";
    public string TotalPages
    {
        get => _totalPages;
        private set => SetProperty(ref _totalPages, value);
    }

    private string _layoutSpaces = "0";
    public string LayoutSpaces
    {
        get => _layoutSpaces;
        private set => SetProperty(ref _layoutSpaces, value);
    }

    // ── 视图 3：结构规则 ────────────────────────────────────────────────────
    public ObservableCollection<StructureRuleItem> StructureRuleRows { get; } = new();

    // ── 视图 4：状态检查 ────────────────────────────────────────────────────
    public ObservableCollection<ProjectCheckStatusItem> CheckStatusRows { get; } = new();

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand ApplyCommand { get; }
    public DelegateCommand RenameCommand { get; }
    public DelegateCommand AddPropCommand { get; }
    public DelegateCommand DelPropCommand { get; }

    private void OnDelProp()
    {
        if (SelectedProperty != null) PropertyRows.Remove(SelectedProperty);
    }

    /// <summary>重命名项目（嵌套 RenameProjectDialog，Prism 非模态）。</summary>
    private void OnRename()
    {
        var p = new DialogParameters
        {
            { "OldName", ProjectTitle },
            { "Title", "重命名项目" }
        };
        _dialogService.Show("RenameProjectDialog", p, r =>
        {
            if (r.Result != ButtonResult.OK) return;

            ProjectTitle = r.Parameters.GetValue<string>("NewProjectName");

            var descRow = PropertyRows.FirstOrDefault(x => x.Name == "项目描述");
            if (descRow != null) descRow.Value = ProjectTitle;
        });
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => "项目属性";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var projectTitle = "";
        var projectPath = "";
        _tabs = new List<DiagramTabItem>();

        if (parameters != null)
        {
            if (parameters.ContainsKey("ProjectTitle"))
                projectTitle = parameters.GetValue<string>("ProjectTitle") ?? "";
            if (parameters.ContainsKey("ProjectPath"))
                projectPath = parameters.GetValue<string>("ProjectPath") ?? "";
            if (parameters.ContainsKey("Tabs"))
                _tabs = (parameters.GetValue<IEnumerable<DiagramTabItem>>("Tabs") ?? Enumerable.Empty<DiagramTabItem>()).ToList();
        }

        ProjectTitle = projectTitle;
        ProjectPath = projectPath;

        // 1. 初始化属性列表 (图 1)
        LoadProperties();
        // 2. 初始化统计大屏 (图 2)
        ComputeStatistics();
        // 3. 初始化结构规则配置 (图 3)
        LoadStructureRules();
        // 4. 初始化状态检查大屏 (图 4)
        LoadCheckStatuses();
    }

    private void LoadProperties()
    {
        PropertyRows.Add(new ProjectPropertyRow { Name = "项目描述", Value = ProjectTitle });
        PropertyRows.Add(new ProjectPropertyRow { Name = "项目编号", Value = "PRJ-2026-001" });
        PropertyRows.Add(new ProjectPropertyRow { Name = "公司名称", Value = "南京富岛信息工程有限公司" });
        PropertyRows.Add(new ProjectPropertyRow { Name = "项目启动", Value = DateTime.Now.ToString("yyyy/M/d HH:mm:ss") });
        PropertyRows.Add(new ProjectPropertyRow { Name = "散热设计: 电压", Value = "230V" });
        PropertyRows.Add(new ProjectPropertyRow { Name = "散热设计: 频率", Value = "50 Hz" });
        PropertyRows.Add(new ProjectPropertyRow { Name = "项目类型", Value = "原理图项目" });
        PropertyRows.Add(new ProjectPropertyRow { Name = "创建者", Value = Environment.UserName.ToUpper() });
    }

    private void ComputeStatistics()
    {
        var tabList = _tabs;
        int schematicCount = tabList.Count(t => t.DocType == "EFS1" || string.IsNullOrEmpty(t.DocType));
        int layoutCount = tabList.Count(t => t.DocType == "Plate" || t.Title.Contains("布局"));
        int tocCount = tabList.Count(t => t.DocType == "Contents" || t.Title.Contains("目录"));
        int coverCount = tabList.Count(t => t.DocType == "Cover" || t.Title.Contains("封面"));
        int termDocCount = tabList.Count(t => t.DocType == "Terminals");
        int bomCount = tabList.Count(t => t.DocType == "BOM");

        var nowStr = DateTime.Now.ToString("yyyy/M/d HH:mm:ss");

        StatisticRows.Add(new PageTypeStatisticRow { PageType = "多线原理图", Count = schematicCount, LastModified = nowStr });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "单线原理图", Count = 0, LastModified = "-" });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "总览", Count = 1, LastModified = nowStr });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "安装板布局", Count = layoutCount, LastModified = layoutCount > 0 ? nowStr : "-" });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "端子图表", Count = termDocCount, LastModified = termDocCount > 0 ? nowStr : "-" });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "目录", Count = tocCount, LastModified = tocCount > 0 ? nowStr : "-" });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "标题页/封面", Count = coverCount, LastModified = coverCount > 0 ? nowStr : "-" });
        StatisticRows.Add(new PageTypeStatisticRow { PageType = "物料清单 (BOM)", Count = bomCount, LastModified = bomCount > 0 ? nowStr : "-" });

        CreatedPages = tabList.Count.ToString();
        ReportPages = (tocCount + coverCount + termDocCount + bomCount).ToString();
        TotalPages = tabList.Count.ToString();
        LayoutSpaces = layoutCount.ToString();
    }

    private void LoadStructureRules()
    {
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "页: (P)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "常规设备: (G)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "端子排: (T)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "插头: (L)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "黑盒: (B)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "PLC: (C)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "电缆: (A)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "母线: (U)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "常规流体设备: (N)", Rule = "高层代号数" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "流体连接分线器/线路连接器: (F)", Rule = "顺序编号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "机械设备: (M)", Rule = "高层代号和位置代号" });
        StructureRuleRows.Add(new StructureRuleItem { ObjectType = "中断点: (I)", Rule = "高层代号和位置代号" });
    }

    private void LoadCheckStatuses()
    {
        var now = DateTime.Now.ToString("yyyy/M/d HH:mm:ss");
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 1, CheckTarget = "端子", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 2, CheckTarget = "插头", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 3, CheckTarget = "电缆", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 4, CheckTarget = "PLC/总线", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 5, CheckTarget = "连接", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 7, CheckTarget = "设备", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 10, CheckTarget = "关联参考", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 11, CheckTarget = "中断点", CheckDate = now, Errors = 0, Warnings = 0 });
        CheckStatusRows.Add(new ProjectCheckStatusItem { Id = 12, CheckTarget = "2D 安装板布局", CheckDate = now, Errors = 0, Warnings = 0 });
    }
}
