using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;

namespace TestStudio.ViewModels;

public class ResourceNode : BindableBase // 继承 BindableBase 以支持属性变更通知
{
    public string Title { get; set; }

    /// <summary>Codicon 字形（IconFont）。</summary>
    public string Icon { get; set; }

    /// <summary>节点类型：产品 / 文档组 / 文档 / 方案 / 报告 / 用例 / 执行 / 缺陷 / 未关联系 / 提示。</summary>
    public string Type { get; set; }

    public object Data { get; set; } // 存储原始对象

    public string Color { get; set; } // 颜色属性 (Hex 格式)
    public string FontSize { get; set; } // 字体属性

    public ObservableCollection<ResourceNode> Children { get; set; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    private bool _isSelected = true;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private bool _isMultiSelected = true;
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set => SetProperty(ref _isMultiSelected, value);
    }

    public ResourceNode(string title, string icon, string type, string color, string fontsize, object data = null)
    {
        Title = title;
        Icon = icon;
        Type = type;
        Color = color;
        FontSize = fontsize;
        Data = data;
    }
}

public class ProductViewModel : BindableBase, IDialogAware
{
    private readonly IStorageService _storage;
    private readonly IEventAggregator _ea;
    private readonly IStudioInterface _appContext;
    public ObservableCollection<ResourceNode> TreeData { get; } = new();

    private string _productName;
    public string ProductName { get => _productName; set => SetProperty(ref _productName, value); }

    private string _version;
    public string Version { get => _version; set => SetProperty(ref _version, value); }

    private string _title = "";
    public string Title { get => _title; set => SetProperty(ref _title, value); }

    public DelegateCommand CancelCommand { get; }

    /// <summary>双击节点 → 关闭弹窗并在左侧资源树定位并打开该资源（2026-11-10）。</summary>
    public DelegateCommand<ResourceNode> OpenInExplorerCommand { get; }

    public ProductViewModel(IStorageService storage, IEventAggregator ea, IStudioInterface appContext)
    {
        _storage = storage;
        _ea = ea;
        _appContext = appContext;
        CancelCommand = new DelegateCommand(OnCancel);
        OpenInExplorerCommand = new DelegateCommand<ResourceNode>(OnOpenInExplorer);
    }

    public void OnDialogOpened(IDialogParameters parameters)
    {
        ProductName = parameters.GetValue<string>("ProductName");
        Version = parameters.GetValue<string>("Version");
        Title = "产品测试资源";
        BuildTree();
    }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }

    /// <summary>
    /// 双击资源节点：取节点的文件路径 → 关闭本弹窗 → 通过「待打开文件」通道切到资源树并定位打开。
    /// 复用 AI 远程打开文件的既有机制（PendingOpenFile + AiNavigationEvent），行为与对话里"打开某文档"一致。
    /// </summary>
    private void OnOpenInExplorer(ResourceNode node)
    {
        if (node?.Data is not { } data) return;   // 组节点（需求分析纪要/详细设计/未关联系）没有文件

        string? path = data switch
        {
            PRDocument d => d.FilePath,
            DSDocument d => d.FilePath,
            TestPlan p => p.FilePath,
            TestCase c => c.FilePath,
            TestBug b => b.FilePath,
            TestReport r => r.FilePath,
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            MessageBox.Show("该资源没有可直接打开的文件，或文件已不存在。",
                "定位资源", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 先关弹窗，再导航（否则弹窗遮住资源树，看起来"没反应"）
        RequestClose.Invoke(ButtonResult.OK);

        _appContext.PendingOpenFile = path;
        _ea.GetEvent<AiNavigationEvent>().Publish("Explorer");
    }

    /// <summary>
    /// 产品测试资源树（2026-11-10 审计后重构）。
    ///
    /// 层级：产品 → 需求分析 → 详细设计 → 测试方案 / 测试报告 →（用例 → 执行 → 缺陷）
    ///       → 未关联系（关联字段缺失/失配的资产汇总，避免静默消失）。
    /// </summary>
    private void BuildTree()
    {
        TreeData.Clear();

        // 1. 视觉样式
        const string ColorProduct = "#E2E8F0";
        const string ColorPrd = "#FAD026";       // 需求分析（高亮黄）
        const string ColorDs = "#15B4FC";        // 详细设计（青，与需求区分）
        const string ColorPlan = "#60A5FA";      // 方案
        const string ColorReport = "#A78BFA";    // 报告
        const string ColorCase = "#34D399";      // 用例
        const string ColorRun = "#FBBF24";       // 执行
        const string ColorBug = "#F87171";       // 缺陷
        const string ColorOrphan = "#6B7280";    // 未关联系

        const string SizeProduct = "18";
        const string SizeGroup = "16";
        const string SizeItem = "14";

        // 2. 根节点
        var productRoot = new ResourceNode($"{ProductName} {Version}", "\uec2f", "产品", ColorProduct, SizeProduct, null);

        // 3. 需求分析 / 详细设计（文档节点标签分别显示「需求」「详设」，配色区分）
        AddDocumentGroup(productRoot, "需求分析", "需求",
            ScanDocuments<PRDocument>(FolderCategory.PRDocuments), ColorPrd, SizeGroup, SizeItem);

        AddDocumentGroup(productRoot, "详细设计", "详设",
            ScanDocuments<DSDocument>(FolderCategory.DSDocuments), ColorDs, SizeGroup, SizeItem);

        // 4. 预加载资产
        var allPlans = _storage.GetTestPlans(ProductName, Version);
        var allCases = _storage.GetTestCases(ProductName, Version);
        var allRunnedCases = _storage.GetRunnedTestCases(ProductName, Version);
        var allBugs = _storage.GetAll<TestBug>(FolderCategory.Bugs, ProductName, Version);
        var allReports = _storage.GetTestReports(ProductName, Version);

        var planIds = allPlans.Select(p => p.Id).ToHashSet();
        var caseIds = allCases.Select(c => c.Id).ToHashSet();
        var runIds = allRunnedCases.Select(r => r.Id).ToHashSet();

        // 5. 「测试方案」分组：所有方案都在它下面
        var planGroup = new ResourceNode("测试方案", "\ueb1d", "", ColorPlan, SizeGroup, null);
        productRoot.Children.Add(planGroup);

        foreach (var plan in allPlans)
        {
            var planNode = new ResourceNode(plan.Name, "\ueb1d", "方案", ColorPlan, SizeGroup, plan);
            planGroup.Children.Add(planNode);

            foreach (var testCase in allCases.Where(c => c.TestPlanId == plan.Id))
            {
                var caseNode = new ResourceNode(testCase.Name, "\uebb7", "用例", ColorCase, SizeItem, testCase);
                planNode.Children.Add(caseNode);

                foreach (var runCase in allRunnedCases.Where(r => r.SourceTestCaseId == testCase.Id))
                {
                    // 执行节点带时间：同一用例多轮执行时能区分
                    var runTitle = runCase.LastModifiedDate > new DateTime(2000, 1, 1)
                        ? $"{runCase.Name} · {runCase.LastModifiedDate:MM-dd HH:mm}"
                        : runCase.Name;
                    var runNode = new ResourceNode(runTitle, "\ueaff", "执行", ColorRun, SizeItem, runCase);
                    caseNode.Children.Add(runNode);

                    foreach (var bug in allBugs.Where(b => b.RunId == runCase.Id))
                    {
                        runNode.Children.Add(new ResourceNode(bug.Name, "\ueaaf", "缺陷", ColorBug, SizeItem, bug));
                    }
                }

                // 2026-11-10 兜底：没有 RunId（手工登记的缺陷）但记录了 TestCaseId 的，
                // 直接挂在用例下——否则这类缺陷只能落"未关联系"，信息等于丢了位置。
                foreach (var bug in allBugs.Where(b =>
                             string.IsNullOrWhiteSpace(b.RunId) && b.TestCaseId == testCase.Id))
                {
                    caseNode.Children.Add(new ResourceNode(
                        $"{bug.Name}（未关联执行）", "\ueaaf", "缺陷", ColorBug, SizeItem, bug));
                }
            }
        }

        // 6. 「测试报告」分组：所有报告都在这下面（不再挂在方案下）
        var reportGroup = new ResourceNode("测试报告", "\ueb1d", "", ColorReport, SizeGroup, null);
        foreach (var report in allReports)
        {
            reportGroup.Children.Add(new ResourceNode(report.Name, "\ueb1d", "报告", ColorReport, SizeItem, report));
        }
        productRoot.Children.Add(reportGroup);

        // 7. 未关联系：用例无方案 / 执行无来源用例 / 缺陷无关联执行（方案与报告已全部归组）
        var orphanCases = allCases.Where(c => !planIds.Contains(c.TestPlanId)).ToList();
        var orphanRuns = allRunnedCases.Where(r => !caseIds.Contains(r.SourceTestCaseId)).ToList();
        // RunId 失配但 TestCaseId 能命中的，已经在用例下兜底展示，不算孤儿
        var orphanBugs = allBugs
            .Where(b => !runIds.Contains(b.RunId) && !caseIds.Contains(b.TestCaseId))
            .ToList();

        if (orphanCases.Count + orphanRuns.Count + orphanBugs.Count > 0)
        {
            var orphanNode = new ResourceNode(
                $"未关联系（{orphanCases.Count + orphanRuns.Count + orphanBugs.Count}）",
                "\ueaaf", "", ColorOrphan, SizeGroup, null);

            foreach (var c in orphanCases)
                orphanNode.Children.Add(new ResourceNode($"{c.Name}（无归属方案）", "\uebb7", "用例", ColorCase, SizeItem, c));
            foreach (var r in orphanRuns)
                orphanNode.Children.Add(new ResourceNode($"{r.Name}（无来源用例）", "\ueaff", "执行", ColorRun, SizeItem, r));
            foreach (var b in orphanBugs)
                orphanNode.Children.Add(new ResourceNode($"{b.Name}（无关联执行）", "\ueaaf", "缺陷", ColorBug, SizeItem, b));

            productRoot.Children.Add(orphanNode);
        }

        TreeData.Add(productRoot);
    }

    /// <summary>
    /// 在产品节点下挂「需求分析 / 详细设计」标题 + 其下文档（2026-11-10）。
    /// 文档节点的类型标签由 <paramref name="itemType"/> 决定（需求 / 详设）；无文档时整组不显示。
    /// </summary>
    private static void AddDocumentGroup<T>(ResourceNode parent, string title, string itemType,
        List<T> docs, string color, string groupFontSize, string itemFontSize) where T : class
    {
        if (docs.Count == 0) return;

        var node = new ResourceNode(title, "\ueb1d", "", color, groupFontSize, null);

        foreach (var doc in docs)
        {
            var name = doc.GetType().GetProperty("Name")?.GetValue(doc) as string ?? "未命名文档";
            node.Children.Add(new ResourceNode(name, "\ueb1d", itemType, color, itemFontSize, doc));
        }

        parent.Children.Add(node);
    }

    /// <summary>
    /// 扫指定产品/版本下某一类目录里的文档（2026-11-10）。
    ///
    /// 为什么不用 <c>GetAll&lt;T&gt;(cat, product, version)</c>：那个实现只读 <c>*.json</c>，
    /// 而需求分析纪要/详细设计目录里放的是 .docx 原始文档 ⇒ 永远取不到（用户实测"只显示一个方案"）。
    /// 这里按扩展名分流：.json 反序列化；.docx/.doc/.md/.txt/.pdf 建对象并回填 Name/FilePath。
    /// </summary>
    private List<T> ScanDocuments<T>(FolderCategory category) where T : class
    {
        var list = new List<T>();
        try
        {
            string dir = _storage.GetFolder(ProductName, Version, category);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return list;

            var rawExtensions = new[] { ".docx", ".doc", ".md", ".txt", ".pdf" };

            foreach (var file in Directory.GetFiles(dir))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                try
                {
                    T? obj = null;

                    if (ext == ".json")
                    {
                        obj = System.Text.Json.JsonSerializer.Deserialize<T>(
                            File.ReadAllText(file),
                            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                    else if (rawExtensions.Contains(ext))
                    {
                        obj = Activator.CreateInstance<T>();
                        obj.GetType().GetProperty("Name")?.SetValue(obj, Path.GetFileName(file));
                        obj.GetType().GetProperty("FilePath")?.SetValue(obj, file);
                    }

                    if (obj != null)
                    {
                        obj.GetType().GetProperty("FilePath")?.SetValue(obj, file);
                        list.Add(obj);
                    }
                }
                catch
                {
                    // 单个文件读取失败不影响其他文档
                }
            }
        }
        catch
        {
            // 目录不可读时返回空，不阻断整棵树
        }

        return list;
    }

    /// <summary>按产品/版本读某一类资产；读取异常不阻断整棵树。</summary>
    private List<T> SafeGet<T>(FolderCategory category) where T : class
    {
        try
        {
            return _storage.GetAll<T>(category, ProductName, Version) ?? new List<T>();
        }
        catch
        {
            return new List<T>();
        }
    }

    // IDialogAware 标准接口实现
    public DialogCloseListener RequestClose { get; }
    public bool CanCloseDialog() => true;
    public void OnDialogClosed() { }
}
