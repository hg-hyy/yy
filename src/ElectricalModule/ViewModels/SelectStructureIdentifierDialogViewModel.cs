using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using Core.Models;
using ElectricalModule.Infrastructure;
using ElectricalModule.Views;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「结构标识符选择器」VM（IEC 81346：高层代号 ≡ / 位置代号 + / 文档类型 &amp;）。
/// 徽章符号与颜色随 PickerType 切换；顶部筛选方案下拉 + 「...」嵌套筛选配置（FilterConfigDialog）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class SelectStructureIdentifierDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private readonly FilterSchemeManager _filterManager = new();
    private List<StructureIdentifierItem> _rawFullList = new();

    public SelectStructureIdentifierDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        OkCommand = new DelegateCommand<StructureIdentifierItem?>(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        OpenFilterConfigCommand = new DelegateCommand(OnOpenFilterConfig);
    }

    // ── 徽章（随 PickerType 切换） ──────────────────────────────────────────
    private string _tagSymbol = "=";
    public string TagSymbol
    {
        get => _tagSymbol;
        set => SetProperty(ref _tagSymbol, value);
    }

    private Brush _tagBrush = Brushes.Gold;
    public Brush TagBrush
    {
        get => _tagBrush;
        set => SetProperty(ref _tagBrush, value);
    }

    // ── 列表 ────────────────────────────────────────────────────────────────
    public ObservableCollection<StructureIdentifierItem> Items { get; } = new();

    private StructureIdentifierItem? _selectedItem;
    public StructureIdentifierItem? SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    // ── 筛选方案下拉（setter 触发过滤，替代原 SelectionChanged） ─────────────
    public ObservableCollection<string> FilterSchemes { get; } = new();

    private string _selectedFilterScheme = "- 未激活 -";
    public string SelectedFilterScheme
    {
        get => _selectedFilterScheme;
        set
        {
            if (SetProperty(ref _selectedFilterScheme, value))
                ApplyFilter();
        }
    }

    public DelegateCommand<StructureIdentifierItem?> OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand OpenFilterConfigCommand { get; }

    private void SetItems(IEnumerable<StructureIdentifierItem> src)
    {
        Items.Clear();
        foreach (var i in src)
            Items.Add(i);
    }

    // ── 初始化：装配筛选方案下拉框（原 InitFilters） ────────────────────────
    private void InitFilters()
    {
        var keep = SelectedItem;
        FilterSchemes.Clear();
        FilterSchemes.Add("- 未激活 -");
        foreach (var s in _filterManager.Schemes)
            FilterSchemes.Add(s.Name);
        _selectedFilterScheme = "- 未激活 -";
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(SelectedFilterScheme)));
        SetItems(_rawFullList);
        if (keep != null && Items.Contains(keep))
            SelectedItem = keep;
        else
            SelectedItem = Items.FirstOrDefault();
    }

    // ── 下拉方案切换时动态过滤下方列表（原 CboFilters_SelectionChanged） ────
    private void ApplyFilter()
    {
        if (_rawFullList.Count == 0) return;

        if (SelectedFilterScheme != "- 未激活 -")
        {
            var scheme = _filterManager.Schemes.FirstOrDefault(s => s.Name == SelectedFilterScheme);
            if (scheme != null)
            {
                // 执行规则过滤 (如: 仅展示使用过的项)
                var rule = scheme.Criteria.FirstOrDefault(c => c.IsActive);
                if (rule != null && rule.Rule == "使用次数" && rule.Operator == ">")
                {
                    // 过滤掉未命名的空条目
                    SetItems(_rawFullList.Where(x => !string.IsNullOrWhiteSpace(x.Code) && x.Code != "<空标识符>").ToList());
                    return;
                }
            }
        }

        // 恢复全量展示
        SetItems(_rawFullList);
    }

    private void OnOk(StructureIdentifierItem? item)
    {
        var target = item ?? SelectedItem;
        if (target != null)
            RequestClose.Invoke(new DialogParameters { { "Code", target.Code } }, ButtonResult.OK);
        else
            RequestClose.Invoke(new DialogResult(ButtonResult.Cancel));
    }

    /// <summary>点击「...」：弹出高级筛选器配置中心（FilterConfigDialog，非模态嵌套）。</summary>
    private void OnOpenFilterConfig()
    {
        var p = new DialogParameters
        {
            { "Manager", _filterManager },
            { "DefaultSchemeName", SelectedFilterScheme ?? "" }
        };
        _dialogService.Show("FilterConfigDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK)
            {
                // 刷新下拉框 + 选中刚配置的方案并触发过滤（Prism 回调在 UI 线程，无需 Dispatcher.Invoke）
                InitFilters();
                var picked = r.Parameters.GetValue<string>("CurrentSchemeName");
                if (!string.IsNullOrEmpty(picked)) SelectedFilterScheme = picked;
            }
        });
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    private string _title = "结构标识符选择器";
    /// <summary>标题随 PickerType 切换（IDialogAware.Title）。</summary>
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var pickerType = IdentifierPickerType.HigherLevel;
        ProjectStructureManager? manager = null;
        string currentCode = "";

        if (parameters != null)
        {
            if (parameters.ContainsKey("PickerType"))
                pickerType = parameters.GetValue<IdentifierPickerType>("PickerType");
            if (parameters.ContainsKey("Manager"))
                manager = parameters.GetValue<ProjectStructureManager>("Manager");
            if (parameters.ContainsKey("Current"))
                currentCode = parameters.GetValue<string>("Current") ?? "";
        }

        // 根据类型动态切换标题、小徽章符号与颜色，并装载对应列表
        IEnumerable<StructureIdentifierItem> source;
        switch (pickerType)
        {
            case IdentifierPickerType.HigherLevel:
                Title = "高层代号";
                TagSymbol = "≡";
                TagBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11)); // 黄色
                source = (manager ?? new ProjectStructureManager()).HigherLevelFunctions;
                break;

            case IdentifierPickerType.Location:
                Title = "位置代号";
                TagSymbol = "+";
                TagBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)); // 天蓝
                source = (manager ?? new ProjectStructureManager()).MountingLocations;
                break;

            default: // DocType
                Title = "文档类型";
                TagSymbol = "&";
                TagBrush = new SolidColorBrush(Color.FromRgb(245, 158, 11)); // 橙色
                source = (manager ?? new ProjectStructureManager()).DocumentTypes;
                break;
        }

        _rawFullList = source.ToList();
        SetItems(_rawFullList);

        // 默认选中当前代码
        if (!string.IsNullOrWhiteSpace(currentCode))
        {
            var matched = _rawFullList.FirstOrDefault(x => x.Code.Equals(currentCode, StringComparison.OrdinalIgnoreCase));
            SelectedItem = matched ?? _rawFullList.FirstOrDefault();
        }
        else
        {
            SelectedItem = _rawFullList.FirstOrDefault();
        }

        InitFilters();
    }
}
