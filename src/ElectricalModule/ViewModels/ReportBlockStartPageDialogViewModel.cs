using System.Collections.ObjectModel;
using System.Linq;
using Core.Models;
using ElectricalModule.Views;

namespace ElectricalModule.ViewModels;

/// <summary>页导航树节点（从 ReportBlockStartPageDialog.xaml.cs 迁入）。</summary>
public class PageNavNode
{
    public string DisplayText { get; set; } = string.Empty;
    public string TagSymbol { get; set; } = "";
    public bool HasTag { get; set; }
    public string AssociatedPageName { get; set; } = "";
    public string AssociatedDocType { get; set; } = "";
    public string AssociatedHigherLevel { get; set; } = "";
    public string AssociatedLocation { get; set; } = "";
    public ObservableCollection<PageNavNode> Children { get; set; } = new();
}

/// <summary>
/// 「报表块的起始页」对话框 VM（结构标识符三项选择 + 页导航器联动 + 起始页拼接）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class ReportBlockStartPageDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private ProjectStructureManager _structureManager = new();

    public ReportBlockStartPageDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        PickHigherLevelCommand = new DelegateCommand(() => PickAsync(IdentifierPickerType.HigherLevel, HigherLevel, v => HigherLevel = v));
        PickLocationCommand = new DelegateCommand(() => PickAsync(IdentifierPickerType.Location, Location, v => Location = v));
        PickDocTypeCommand = new DelegateCommand(() => PickAsync(IdentifierPickerType.DocType, DocType, v => DocType = v));
    }

    private string _reportType = "报表块的起始页";
    /// <summary>报表类型（同时作对话框标题与自动页描述内容）。</summary>
    public string ReportType
    {
        get => _reportType;
        set => SetProperty(ref _reportType, value);
    }

    private string _higherLevel = "";
    public string HigherLevel
    {
        get => _higherLevel;
        set => SetProperty(ref _higherLevel, value);
    }

    private string _location = "";
    public string Location
    {
        get => _location;
        set => SetProperty(ref _location, value);
    }

    private string _docType = "";
    public string DocType
    {
        get => _docType;
        set => SetProperty(ref _docType, value);
    }

    private string _pageName = "2";
    public string PageName
    {
        get => _pageName;
        set => SetProperty(ref _pageName, value);
    }

    private string _pageSub = "";
    public string PageSub
    {
        get => _pageSub;
        set => SetProperty(ref _pageSub, value);
    }

    private bool _autoDesc;
    /// <summary>自动页描述：勾选后页描述锁定为报表类型且不可编辑（原 ChkAutoDesc_Changed）。</summary>
    public bool AutoDesc
    {
        get => _autoDesc;
        set
        {
            if (SetProperty(ref _autoDesc, value))
            {
                if (value) PageDesc = ReportType;
                OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(PageDescEditable)));
            }
        }
    }

    private string _pageDesc = "";
    public string PageDesc
    {
        get => _pageDesc;
        set => SetProperty(ref _pageDesc, value);
    }

    /// <summary>页描述输入框是否可用（自动描述开启时禁用）。</summary>
    public bool PageDescEditable => !AutoDesc;

    // ── 页导航器 ────────────────────────────────────────────────────────────
    public ObservableCollection<PageNavNode> PageNavNodes { get; } = new();

    private PageNavNode? _selectedNavNode;
    /// <summary>树选中项：联动回填前缀并推算下一个页码（原 TvPageNav_SelectedItemChanged）。</summary>
    public PageNavNode? SelectedNavNode
    {
        get => _selectedNavNode;
        set
        {
            if (!SetProperty(ref _selectedNavNode, value) || value == null) return;

            if (!string.IsNullOrEmpty(value.AssociatedDocType))
                DocType = value.AssociatedDocType;
            if (!string.IsNullOrEmpty(value.AssociatedHigherLevel))
                HigherLevel = value.AssociatedHigherLevel;
            if (!string.IsNullOrEmpty(value.AssociatedLocation))
                Location = value.AssociatedLocation;

            // 如果点击的是具体页，自动递增推算下一个可用页码
            if (int.TryParse(value.AssociatedPageName, out int num))
                PageName = (num + 1).ToString();
        }
    }

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand PickHigherLevelCommand { get; }
    public DelegateCommand PickLocationCommand { get; }
    public DelegateCommand PickDocTypeCommand { get; }

    /// <summary>弹出结构标识符选择器（Prism 非模态嵌套）。</summary>
    private void PickAsync(IdentifierPickerType pickerType, string current, Action<string> apply)
    {
        var p = new DialogParameters
        {
            { "PickerType", pickerType },
            { "Manager", _structureManager },
            { "Current", current?.Trim() ?? "" }
        };
        _dialogService.Show("SelectStructureIdentifierDialog", p, r =>
        {
            if (r.Result == ButtonResult.OK && r.Parameters.ContainsKey("Code"))
                apply(r.Parameters.GetValue<string>("Code"));
        });
    }

    private void OnOk()
    {
        string prefix = "";
        if (!string.IsNullOrWhiteSpace(HigherLevel)) prefix += $"={HigherLevel.Trim()}";
        if (!string.IsNullOrWhiteSpace(Location)) prefix += $"+{Location.Trim()}";
        if (!string.IsNullOrWhiteSpace(DocType)) prefix += $"&{DocType.Trim()}";

        var assembled = string.IsNullOrEmpty(prefix)
            ? PageName.Trim()
            : $"{prefix}/{PageName.Trim()}";

        RequestClose.Invoke(new DialogParameters { { "StartPage", assembled } }, ButtonResult.OK);
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => ReportType;

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        var currentStartPage = "";
        var reportType = "报表块的起始页";
        ProjectStructureManager? manager = null;
        IEnumerable<DiagramTabItem>? existingPages = null;

        if (parameters != null)
        {
            if (parameters.ContainsKey("CurrentStartPage"))
                currentStartPage = parameters.GetValue<string>("CurrentStartPage") ?? "";
            if (parameters.ContainsKey("ReportType"))
                reportType = parameters.GetValue<string>("ReportType") ?? reportType;
            if (parameters.ContainsKey("Manager"))
                manager = parameters.GetValue<ProjectStructureManager>("Manager");
            if (parameters.ContainsKey("ExistingPages"))
                existingPages = parameters.GetValue<IEnumerable<DiagramTabItem>>("ExistingPages");
        }

        ReportType = reportType;
        _structureManager = manager ?? CreateDefaultStructureManager();

        ParseStartPage(currentStartPage);
        LoadExistingPagesNavigator(existingPages);
    }

    /// <summary>动态构建底部“页导航器”的树形已有页结构（原 LoadExistingPagesNavigator）。</summary>
    private void LoadExistingPagesNavigator(IEnumerable<DiagramTabItem>? existingPages)
    {
        PageNavNodes.Clear();

        // 1. 如果有外部传入的真实图纸页，按结构分组展示
        if (existingPages != null && existingPages.Any())
        {
            var groups = existingPages.GroupBy(p => p.DocType ?? "Cables");
            foreach (var g in groups)
            {
                var parent = new PageNavNode
                {
                    DisplayText = $"& {g.Key}",
                    TagSymbol = "&",
                    HasTag = true
                };
                foreach (var p in g)
                {
                    parent.Children.Add(new PageNavNode
                    {
                        DisplayText = $"/{p.PageName} - {p.Title}",
                        AssociatedPageName = p.PageName,
                        AssociatedDocType = g.Key
                    });
                }
                PageNavNodes.Add(parent);
            }
        }
        else
        {
            // 2. 默认加载截图一致的标准工程树结构
            var cablesGroup = new PageNavNode
            {
                DisplayText = "& Cables (电缆)",
                TagSymbol = "&",
                HasTag = true,
                AssociatedDocType = "Cables"
            };

            cablesGroup.Children.Add(new PageNavNode { DisplayText = "/1 - 电缆图表", AssociatedPageName = "1", AssociatedDocType = "Cables" });
            cablesGroup.Children.Add(new PageNavNode { DisplayText = "/2 - 电缆总览", AssociatedPageName = "2", AssociatedDocType = "Cables" });

            var powerGroup = new PageNavNode
            {
                DisplayText = "=EB3+DOC (电源回路)",
                TagSymbol = "=",
                HasTag = true,
                AssociatedHigherLevel = "EB3",
                AssociatedLocation = "DOC"
            };
            powerGroup.Children.Add(new PageNavNode { DisplayText = "/1 - 进线电源", AssociatedPageName = "1" });

            PageNavNodes.Add(cablesGroup);
            PageNavNodes.Add(powerGroup);
        }
    }

    /// <summary>解析传入的起始页字符串（原 ParseStartPage）。</summary>
    private void ParseStartPage(string full)
    {
        if (string.IsNullOrWhiteSpace(full)) return;

        // 解析文档类型 &
        if (full.Contains('&'))
        {
            var parts = full.Split('/');
            DocType = parts[0].Replace("&", "").Trim();
            if (parts.Length > 1) PageName = parts[1].Trim();
        }
        // 解析高层与位置代号 = / +
        else if (full.Contains('=') || full.Contains('+'))
        {
            var parts = full.Split('/');
            string prefix = parts[0];
            if (prefix.Contains('='))
            {
                var h = prefix.Substring(prefix.IndexOf('=') + 1);
                if (h.Contains('+')) h = h.Substring(0, h.IndexOf('+'));
                HigherLevel = h;
            }
            if (prefix.Contains('+'))
            {
                Location = prefix.Substring(prefix.IndexOf('+') + 1);
            }
            if (parts.Length > 1) PageName = parts[1].Trim();
        }
        else
        {
            PageName = full.Trim();
        }
    }

    /// <summary>提供默认的工程标识符字典（如未传参时兜底）。</summary>
    private static ProjectStructureManager CreateDefaultStructureManager()
    {
        var mgr = new ProjectStructureManager();
        mgr.HigherLevelFunctions.Add(new StructureIdentifierItem { Code = "GP", Description = "公用电源380V" });
        mgr.HigherLevelFunctions.Add(new StructureIdentifierItem { Code = "EB3", Description = "PLC机柜系统" });

        mgr.MountingLocations.Add(new StructureIdentifierItem { Code = "GPDB", Description = "总配电箱" });
        mgr.MountingLocations.Add(new StructureIdentifierItem { Code = "DOC", Description = "文档柜" });

        mgr.DocumentTypes.Add(new StructureIdentifierItem { Code = "Cables", Description = "电缆报表" });
        mgr.DocumentTypes.Add(new StructureIdentifierItem { Code = "Cover", Description = "图纸封面" });
        return mgr;
    }
}
