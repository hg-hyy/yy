using Core.Models;
using Core.Services;
using System.Collections.ObjectModel;


namespace Core.Interfaces;

public interface IStudioInterface
{
    // --- 状态与视图 ---

    SelectionContext Selection { get; set; }
    string CurrentView { get; set; }
    bool Isrunning { get; set; }
    bool IsGenerateMindmap { get; set; }
    string PendingOpenFile { get; set; }

    /// <summary>
    /// 「请求编辑器打开文件」的待处理登记表（有状态）。
    /// 对话/工具创建文件后 Request；编辑器视图就绪时 TryConsume 兜底消费，
    /// 解决「订阅者尚未构造 → 一次性事件被丢弃 → 创建了但没打开」的竞态。
    /// </summary>
    PendingEditorOpenStore PendingEditorOpen { get; }

    // --- 数据集合 ---
    ObservableCollection<TestCaseItem> TestCaseItems { get; set; }
    List<TestBug> BugInfoList { get; set; }
    List<string> EnabledTools { get; set; }

    /// <summary>
    /// 把「当前用例」展开成可执行项写入 <see cref="TestCaseItems"/>，并返回**同一批实例**。
    /// 执行队列必须复用返回的实例（不能各自 new），否则执行中的状态/耗时传不到右侧「测试管理」面板。
    /// </summary>
    List<TestCaseItem> SyncTestCaseItems(TestCase? testCase);


    // --- 当前选择的模型 (Nullable) ---
    ProductModel? CurrentProductModel { get; }
    VersionModel? CurrentVersionModel { get; }
    WorkspaceModel? CurrentWorkspaceModel { get; set; }
    void SetActiveProduct(ProductModel? product, VersionModel? version);
    PRDocument? CurrentSelectedPRDocument { get; set; }
    TestPlanTemplate? CurrentSelectedTestPlanTemplate { get; set; }
    TestCaseTemplate? CurrentSelectedTestCaseTemplate { get; set; }
    TestReportTemplate? CurrentSelectedTestReportTemplate { get; set; }
    TestCase? CurrentSelectedTestCase { get; set; }
    TestCase? CurrentSelectedRunnedTestCase { get; set; }
    TestPlan? CurrentSelectedTestPlan { get; set; }
    DSDocument? CurrentSelectedDSDocument { get; set; }
    ScriptLanguageOption? CurrentSelectedLanguage { get; set; }
    ScenarioMode? CurrentMode { get; set; }
    string? CurrentAddon { get; set; }
    UserConfig? CurrentUser { get; set; }

    // --- 内容缓存 ---
    string? CurrentPRDocumentContent { get; set; }
    string? CurrentDSDocumentContent { get; set; }
    string? CurrentTestPlanContent { get; set; }
    string? CurrentTestCaseContent { get; set; }
    string? CurrentTestReportContent { get; set; }
    string? CurrentGherkinContent { get; set; }

    // --- 方法 ---
    void Reset();
}

