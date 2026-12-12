using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「页分类」对话框 VM（排序依据 + 结构明细勾选，图 3/图 4）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：嵌套消息循环阻断
/// WebView2 通信会触发看门狗杀进程，0x80000003，用户实锤）。
/// </summary>
public class PageClassificationDialogViewModel : BindableBase, IDialogAware
{
    public PageClassificationDialogViewModel()
    {
        SortByModes = new ObservableCollection<string> { "来自设置", "结构标识符", "总计", "对象标识符" };
        _selectedSortBy = "来自设置";

        StructureItems = new ObservableCollection<StructureSortItem>
        {
            new() { Name = "功能分配", IsChecked = false, Value = "完整" },
            new() { Name = "高层代号", IsChecked = false, Value = "完整" },
            new() { Name = "安装地点", IsChecked = false, Value = "完整" },
            new() { Name = "位置代号", IsChecked = false, Value = "完整" },
            new() { Name = "高层代号数", IsChecked = false, Value = "完整" },
            new() { Name = "文档类型", IsChecked = false, Value = "完整" },
            new() { Name = "用户自定义的结构", IsChecked = false, Value = "完整" }
        };

        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
    }

    public ObservableCollection<string> SortByModes { get; }

    public ObservableCollection<StructureSortItem> StructureItems { get; }

    private string _reportType = string.Empty;
    public string ReportType
    {
        get => _reportType;
        set => SetProperty(ref _reportType, value);
    }

    /// <summary>动态标题（复刻原 Window.Title = "页分类 - {reportType}"）。</summary>
    public string DialogHeader => $"页分类 - {ReportType}";

    private string _selectedSortBy = string.Empty;
    public string SelectedSortBy
    {
        get => _selectedSortBy;
        set
        {
            if (SetProperty(ref _selectedSortBy, value)) ApplySortMode();
        }
    }

    private bool _isStructureEditable;
    public bool IsStructureEditable
    {
        get => _isStructureEditable;
        set => SetProperty(ref _isStructureEditable, value);
    }

    /// <summary>
    /// 规则：选择「来自设置」时无法勾选（图 3），选择「结构标识符」时可以勾选（图 4）。
    /// </summary>
    private void ApplySortMode()
    {
        IsStructureEditable = SelectedSortBy == "结构标识符";

        // 如果不是「结构标识符」，取消全部勾选
        if (!IsStructureEditable)
        {
            foreach (var s in StructureItems) s.IsChecked = false;
        }
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }

    private void OnOk()
    {
        var picked = string.IsNullOrEmpty(SelectedSortBy) ? "总计" : SelectedSortBy;
        RequestClose.Invoke(new DialogParameters { { "SelectedClassification", picked } }, ButtonResult.OK);
    }

    // ── IDialogAware ──────────────────────────────────────────────────────────
    public string Title => "页分类";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        if (parameters == null) return;

        if (parameters.ContainsKey("ReportType"))
            ReportType = parameters.GetValue<string>("ReportType") ?? string.Empty;

        if (parameters.ContainsKey("CurrentClassification"))
        {
            var current = parameters.GetValue<string>("CurrentClassification");
            var match = SortByModes.FirstOrDefault(m => m == current);
            if (match != null) SelectedSortBy = match;
        }
    }
}

/// <summary>
/// 页分类结构明细行（从原 PageClassificationDialog.xaml.cs 搬移，行为不变）。
/// </summary>
public class StructureSortItem : INotifyPropertyChanged
{
    private bool _isChecked;
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = "完整";

    public bool IsChecked
    {
        get => _isChecked;
        set { _isChecked = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
