using Core.Interfaces;
using Core.Models;
using Core.Services;
using System.Collections.ObjectModel;


namespace Core.Models;

public class StudioContext : BindableBase, IStudioInterface
{
    // ★ 2026-11-17:`??=` 不是原子的.后台线程(Provider / 工具回调)与 UI 线程
    //   同时首次访问时会各造一个实例 ⇒ 一个写 Selection,另一个读,表现为"模型看到的选择为空".
    private static readonly Lazy<StudioContext> LazyInstance = new(() => new StudioContext(), isThreadSafe: true);
    public static StudioContext Instance => LazyInstance.Value;

    public SelectionContext Selection { get; set; } = new();

    /// <summary>
    /// 选择指纹（<c>工作区|产品|版本</c>，2026-11-29 P2-29）。
    ///
    /// <para>为什么需要：Web 端的产品/版本是**按会话**记的，而 PRD/DS/方案是**按版本目录**存的。
    /// 用户切了产品/版本之后，会话里那几份文档仍指向旧版本的文件 —— 模型会拿 A 版本的
    /// PRD 去生成 B 版本的用例，而且一个错都不报。指纹一变 ⇒ 文档选择整组作废。</para>
    /// </summary>
    public string? SelectionScopeFingerprint { get; set; }

    private string _currentView = "ExplorerPanel";
    public string CurrentView
    {
        get => _currentView;
        set => SetProperty(ref _currentView, value);
    }

    private bool _isrunning;
    public bool Isrunning
    {
        get => _isrunning;
        set => SetProperty(ref _isrunning, value);
    }

    private bool _isGenerateMindmap;
    public bool IsGenerateMindmap
    {
        get => _isGenerateMindmap;
        set => SetProperty(ref _isGenerateMindmap, value);
    }

    public ObservableCollection<TestCaseItem> TestCaseItems { get; set; } = new();

    /// <summary>
    /// 当前用例的唯一"可执行项"入口:清空并按参数组展开后写入 TestCaseItems,返回同一批实例.
    /// 用例管理页选中用例,功能测试页换用例都走这里 —— 右侧"测试管理"面板只认这份集合,
    /// 谁换用例谁刷新,否则面板会停在旧用例上.
    /// </summary>
    public List<TestCaseItem> SyncTestCaseItems(TestCase? testCase)
    {
        var items = new List<TestCaseItem>();
        var source = testCase?.TestCaseItemList;
        if (source != null)
        {
            foreach (var item in source)
                items.AddRange(item.ExpandParameters());
        }

        TestCaseItems.Clear();
        foreach (var item in items)
            TestCaseItems.Add(item);

        return items;
    }

    public List<TestBug> BugInfoList { get; set; } = new();
    public List<string> EnabledTools { get; set; } = new();
    public WorkspaceModel? CurrentWorkspaceModel { get; set; }

    private ProductModel? _currentProductModel;
    public ProductModel? CurrentProductModel
    {
        get => _currentProductModel;
        private set => SetProperty(ref _currentProductModel, value);
    }

    private VersionModel? _currentVersionModel;
    public VersionModel? CurrentVersionModel
    {
        get => _currentVersionModel;
        private set => SetProperty(ref _currentVersionModel, value);
    }

    public void SetActiveProduct(ProductModel? product, VersionModel? version)
    {
        CurrentProductModel = product;
        // 强制不变式:没有产品就不可能有版本,杜绝“product 为空,version 有值”
        CurrentVersionModel = product == null ? null : version;
    }

    public PRDocument? CurrentSelectedPRDocument { get; set; }
    public TestPlanTemplate? CurrentSelectedTestPlanTemplate { get; set; }
    public TestCaseTemplate? CurrentSelectedTestCaseTemplate { get; set; }
    public TestReportTemplate? CurrentSelectedTestReportTemplate { get; set; }
    public TestCase? CurrentSelectedTestCase { get; set; }
    public TestCase? CurrentSelectedRunnedTestCase { get; set; }
    public TestPlan? CurrentSelectedTestPlan { get; set; }
    public DSDocument? CurrentSelectedDSDocument { get; set; }
    public ScriptLanguageOption? CurrentSelectedLanguage { get; set; }
    public ScenarioMode? CurrentMode { get; set; }
    public string? CurrentAddon { get; set; }


    // 暂存 AI 想要打开的文件路径
    public string PendingOpenFile { get; set; }

    // 待编辑器打开的请求登记表(有状态,跨"订阅者尚未构造"不丢请求)
    public PendingEditorOpenStore PendingEditorOpen { get; } = new();
    public UserConfig? CurrentUser { get; set; }
    public string? CurrentPRDocumentContent { get; set; }
    public string? CurrentDSDocumentContent { get; set; }
    public string? CurrentTestPlanContent { get; set; }
    public string? CurrentTestCaseContent { get; set; }
    public string? CurrentTestReportContent { get; set; }
    public string? CurrentGherkinContent { get; set; }

    public void Reset()
    {
        Selection.Clear();
        TestCaseItems.Clear();
        BugInfoList.Clear();
    }
}
