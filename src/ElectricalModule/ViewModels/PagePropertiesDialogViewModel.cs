using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using Core.Models;
using ElectricalModule.Infrastructure;
using ElectricalModule.Services;
using Microsoft.Win32;

namespace ElectricalModule.ViewModels;

/// <summary>
/// 「页属性 / 新建页」对话框 VM（聚合引擎 6 大规则 + 完整页名 + 页类型 + 属性明细表）。
/// 标杆形态：View 零逻辑；★ 非模态 Prism Show（禁 ShowDialog：会阻断 WebView2 通信触发看门狗杀进程）。
/// </summary>
public class PagePropertiesDialogViewModel : BindableBase, IDialogAware
{
    private readonly IDialogService _dialogService;
    private readonly List<DiagramTabItem> _pages;
    private bool _isNewPage;
    private AggregatedPageProperties _agg;

    public PagePropertiesDialogViewModel(IDialogService dialogService)
    {
        _dialogService = dialogService;
        _pages = new List<DiagramTabItem>();
        _agg = PagePropertyAggregationEngine.Calculate(_pages);
        OkCommand = new DelegateCommand(OnOk);
        CancelCommand = new DelegateCommand(() => RequestClose.Invoke(new DialogResult(ButtonResult.Cancel)));
        ApplyCommand = new DelegateCommand(OnOk);
        EditFullPageNameCommand = new DelegateCommand(OnEditFullPageName);
        AddPageTypeCommand = new DelegateCommand(OnAddPageType);
        BrowseTemplateCommand = new DelegateCommand<ProjectPropertyRow>(OnBrowseTemplate);
    }

    private string _fullPageName = "";
    public string FullPageName
    {
        get => _fullPageName;
        set => SetProperty(ref _fullPageName, value);
    }

    private string _pageDesc = "";
    public string PageDesc
    {
        get => _pageDesc;
        set => SetProperty(ref _pageDesc, value);
    }

    /// <summary>页类型下拉项（静态清单 + 「...」动态追加）。</summary>
    public ObservableCollection<string> PageTypeItems { get; } = new()
    {
        "多线原理图 (交互式)",
        "安装板布局 (交互式)",
        "标题页/封面 (自动式)",
        "单线原理图 (交互式)",
        "功能总览 (流体) (交互式)",
        "管道及仪表流程图 (交互式)",
        "图形 (交互式)",
        "拓扑 (交互式)",
        "外部文档 (交互式)",
        "总览 (交互式)"
    };

    private string _selectedPageType = "";
    public string SelectedPageType
    {
        get => _selectedPageType;
        set => SetProperty(ref _selectedPageType, value);
    }

    public ObservableCollection<ProjectPropertyRow> PageProperties { get; } = new();

    // ── 确定时固化的选择结果 ────────────────────────────────────────────────
    private string _selectedTableForm = "";
    private string _selectedTableFormFile = "";
    private string _selectedFrameName = "";

    public DelegateCommand OkCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand ApplyCommand { get; }
    public DelegateCommand EditFullPageNameCommand { get; }
    public DelegateCommand AddPageTypeCommand { get; }
    public DelegateCommand<ProjectPropertyRow> BrowseTemplateCommand { get; }

    /// <summary>完整页名 "..."：走 DialogBridges（Prism 非模态嵌套）。</summary>
    private async void OnEditFullPageName()
    {
        var assembled = await DialogBridges.PickFullPageNameAsync(
            _agg.HigherLevelDisplay,
            _agg.LocationDisplay,
            _agg.DocTypeDisplay,
            _agg.PageNameDisplay);

        if (assembled != null)
        {
            FullPageName = assembled;
        }
    }

    /// <summary>页类型 "..."：弹出全量页类型库，动态追加并选中（Prism 非模态嵌套）。</summary>
    private void OnAddPageType()
    {
        _dialogService.Show("AddPageTypeDialog", new DialogParameters { { "Current", SelectedPageType ?? "" } }, r =>
        {
            if (r.Result != ButtonResult.OK) return;
            var pickedType = r.Parameters.GetValue<string>("PageType");
            if (string.IsNullOrWhiteSpace(pickedType)) return;

            // 检查下拉框是否已有这个类型；没有则动态追加并设为当前选中
            if (!PageTypeItems.Contains(pickedType))
                PageTypeItems.Add(pickedType);
            SelectedPageType = pickedType;
        });
    }

    /// <summary>属性行内 "..."：浏览模板文件（图框/表格），选中后动态加入该行候选并回填。</summary>
    private void OnBrowseTemplate(ProjectPropertyRow? row)
    {
        if (row == null) return;

        var openFileDialog = new OpenFileDialog();

        // 根据属性名动态决定过滤器后缀
        if (row.Name.Contains("图框"))
        {
            openFileDialog.Filter = "EPLAN 图框文件 (*.fn1)|*.fn1|所有文件 (*.*)|*.*";
            openFileDialog.Title = "选择图框";
        }
        else if (row.Name.Contains("表格"))
        {
            openFileDialog.Filter = "EPLAN 表格 / 表单文件 (*.f26)|*.f26|所有文件 (*.*)|*.*";
            openFileDialog.Title = "选择工程表单";
        }
        else
        {
            openFileDialog.Filter = "所有文件 (*.*)|*.*";
        }

        if (openFileDialog.ShowDialog() == true)
        {
            // 获取文件名 (EPLAN 中通常只存名称，不存绝对路径)
            string fileName = Path.GetFileName(openFileDialog.FileName);

            // 如果下拉列表里没有这个文件，动态添加进去
            if (row.SelectionList != null && !row.SelectionList.Contains(fileName))
            {
                row.SelectionList.Add(fileName);
            }

            // 更新该行的 Value 值（界面会自动更新）
            row.Value = fileName;
        }
    }

    private void OnOk()
    {
        // ★ 先把「表格名称」「图框名称」下拉的选定值固化（无论新建页还是改页属性都要带走）
        CaptureSelectedTableForm();
        CaptureSelectedFrame();

        // 只有单页时允许直接批量回写标题
        if (_agg.IsSinglePage && _agg.SourcePages.Count == 1)
        {
            var p = _agg.SourcePages[0];
            p.Title = PageDesc?.Trim() ?? "";
            if (!string.IsNullOrEmpty(SelectedPageType) && SelectedPageType != "<<...>>")
            {
                p.PageType = SelectedPageType;
            }
            // ★ 工程表单同步落进页模型（随工程文件持久化）
            p.TableFormName = _selectedTableForm;
            p.TableFormFile = _selectedTableFormFile;
            // ★ 图框同步落进页模型（新建页据此落图框）
            if (!string.IsNullOrWhiteSpace(_selectedFrameName))
            {
                p.FrameName = _selectedFrameName;
            }
        }

        RequestClose.Invoke(new DialogParameters
        {
            { "SelectedTableForm", _selectedTableForm },
            { "SelectedTableFormFile", _selectedTableFormFile },
            { "SelectedFrameName", _selectedFrameName }
        }, ButtonResult.OK);
    }

    /// <summary>
    /// 读取属性表里「图框名称」那一行的当前值，解析成裸图框名。
    ///   下拉文本形如「A3_Landscape (标准A3横向通栏)」；"无图框" = 不落图框。
    /// </summary>
    private void CaptureSelectedFrame()
    {
        _selectedFrameName = "";

        var row = PageProperties.FirstOrDefault(r => r.Name == "图框名称");
        if (row == null) return;

        var text = (row.Value ?? "").Trim();
        if (text.Length == 0 || text == "<<...>>") return;

        // 去掉括号说明，只保留裸名（如 "A3_Landscape (标准A3横向通栏)" → "A3_Landscape"）
        var idx = text.IndexOf('(');
        var bare = idx > 0 ? text[..idx].Trim() : text;
        if (bare.Length == 0) return;

        _selectedFrameName = bare;
    }

    /// <summary>
    /// 读取属性表里「表格名称」那一行的当前值，解析成表单标识。
    ///   下拉文本形如「封面 (F26_001.f26)」；空串 = 不使用表单。
    /// </summary>
    private void CaptureSelectedTableForm()
    {
        _selectedTableForm = "";
        _selectedTableFormFile = "";

        var row = PageProperties.FirstOrDefault(r => r.Name == "表格名称");
        if (row == null) return;

        var text = (row.Value ?? "").Trim();
        if (text.Length == 0 || text == "<<...>>") return;

        // 直接从下拉文本里抠出 F26_001.f26（最稳，不依赖中文名）
        var m = Regex.Match(text, @"F\d{2}_\d{3}");
        if (m.Success)
        {
            var info = ElectricalCatalog.FindTableForm(m.Value);
            if (info != null)
            {
                _selectedTableForm = info.SymbolType;
                _selectedTableFormFile = info.FileName;
                return;
            }
        }

        var byName = ElectricalCatalog.FindTableForm(text);
        if (byName != null)
        {
            _selectedTableForm = byName.SymbolType;
            _selectedTableFormFile = byName.FileName;
        }
    }

    // ── IDialogAware ────────────────────────────────────────────────────────
    public string Title => _isNewPage ? "新建页" : "页属性";

    public DialogCloseListener RequestClose { get; } = new();

    public bool CanCloseDialog() => true;

    public void OnDialogClosed() { }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        _pages.Clear();
        _isNewPage = parameters != null && parameters.ContainsKey("IsNewPage") && parameters.GetValue<bool>("IsNewPage");
        if (parameters != null && parameters.ContainsKey("Pages"))
        {
            var pages = parameters.GetValue<IEnumerable<DiagramTabItem>>("Pages");
            if (pages != null) _pages.AddRange(pages);
        }

        // 核心：调用引擎秒级算出一组完全符合 6 大规则的显示指标！
        _agg = PagePropertyAggregationEngine.Calculate(_pages);

        if (_isNewPage)
        {
            FullPageName = _agg.IsSinglePage ? _agg.FullPageNameDisplay : "=1+2/1.a";
            PageDesc = _agg.IsSinglePage ? _agg.PageDescDisplay : "新图纸";
            SelectedPageType = PageTypeItems.FirstOrDefault() ?? "";
        }
        else
        {
            // 完整页名与页描述严格按照规则呈现 (唯一时显示路径，多选时显示 <<...>>)
            FullPageName = _agg.FullPageNameDisplay;
            PageDesc = _agg.PageDescDisplay;

            // 页类型严格按照规则呈现 (唯一时高亮选中该项，分歧时展现 <<...>>)
            if (_agg.PageTypeDisplay == "<<...>>")
            {
                if (!PageTypeItems.Contains("<<...>>"))
                    PageTypeItems.Insert(0, "<<...>>");
                SelectedPageType = "<<...>>";
            }
            else
            {
                SelectedPageType = PageTypeItems.Contains(_agg.PageTypeDisplay) ? _agg.PageTypeDisplay : PageTypeItems.FirstOrDefault() ?? "";
            }
        }

        // 加载属性明细表格 (比例、栅格等一致则显示数值，分歧则显示 <<...>>)
        LoadPropertyRows();
    }

    private void LoadPropertyRows()
    {
        PageProperties.Clear();

        // 安全提取当前上下文的文档类型 (如 Cover, EFS1 等)
        var currentDocType = _agg.DocTypeDisplay != "<<...>>"
            ? _agg.DocTypeDisplay
            : (_agg.SourcePages.FirstOrDefault()?.DocType ?? "EFS1");

        // 1. 表格名称模板 (下拉)
        //    ★ 对齐唯一真源 ElectricalCatalog.TableForms（9 张工程表单），
        //      不再用旧的 TemplateAssetCatalog.FormTemplates（含 "_FD" 幽灵项与缺失项）。
        PageProperties.Add(new ProjectPropertyRow
        {
            Name = "表格名称",
            Value = GetDefaultFormTemplate(currentDocType),
            Options = ElectricalCatalog.TableForms.Select(f => f.ToString()).ToList()
        });

        // 2. 图框名称模板 (下拉)
        PageProperties.Add(new ProjectPropertyRow
        {
            Name = "图框名称",
            Value = _agg.FrameNameDisplay.Contains("A3") ? "A3_Landscape (标准A3横向通栏)" : "FN1_013_FD (施耐德/富岛标准图框)",
            Options = TemplateAssetCatalog.PlotFrameTemplates
        });

        // 3. 比例 (单文本)
        PageProperties.Add(new ProjectPropertyRow { Name = "比例", Value = _agg.ScaleDisplay });

        // 4. 栅格模数 (下拉)
        PageProperties.Add(new ProjectPropertyRow
        {
            Name = "栅格",
            Value = "4.00 mm (原理图标准)",
            Options = TemplateAssetCatalog.GridSizes
        });

        // 5. 增补说明与项目归属
        PageProperties.Add(new ProjectPropertyRow { Name = "增补说明: 页码", Value = "1" });
        PageProperties.Add(new ProjectPropertyRow { Name = "报表: 源项目", Value = "惠州炼化分析小屋" });
        PageProperties.Add(new ProjectPropertyRow { Name = "自动创建", Value = "否" });

        // 6. 行业 (下拉)
        PageProperties.Add(new ProjectPropertyRow
        {
            Name = "行业",
            Value = "电气工程",
            Options = TemplateAssetCatalog.Industries
        });
    }

    // 辅助推导各文档类型默认的表格模板（映射到 ElectricalCatalog.TableForms 真源表单）
    private static string GetDefaultFormTemplate(string docType)
    {
        var id = docType switch
        {
            "Cover" => "F26_001",     // 封面
            "Contents" => "F06_001",  // 图纸目录
            "Terminals" => "F13_001", // 端子图表
            "Cables" => "F10_003",    // 电缆总览
            "BOM" => "F02_001",       // 部件汇总表
            _ => ""
        };
        if (id.Length == 0) return ""; // 默认不强制选表单，保持空白页
        var f = ElectricalCatalog.FindTableForm(id);
        return f?.ToString() ?? "";
    }
}
