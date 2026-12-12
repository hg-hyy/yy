using Core.Enums;
using Core.Models;

namespace Core.Interfaces;


public interface IStorageService
{
    // 获取当前内存中的配置快照
    ConfigModel ConfigModel { get; }
    PromptModel PromptModel { get; }

    TreeModel TreeModel { get; }
    ToolModel ToolModel { get; }

    ActivityModel ActivityModel { get; }


    // --- 基础根路径 ---
    string AppDataRoot { get; }    // 应用根

    string WorkspaceRoot { get; }    //工作区
    string WorkspacesRoot { get; }    //工作区

    string McpServerPath { get; }

    string TemplatesPath { get; }

    string SosCachesPath { get; }

    string AppConfig { get; }     // 配置文件路径


    // 支持传入具体的活动信息
    void LogActivity(string action, string target, string user = "Admin", string status = "Info");
    List<ActivityModel> GetRecentActivities(int count = 20);
    /// <summary>TestStudio 全局活动记录（所有工作空间/产品/版本，按时间倒序）。count &lt;= 0 表示全部。</summary>
    List<ActivityModel> GetAllRecentActivities(int count = 0);
    void SaveActivity();

    void ReloadConfigs(); // 新增重载方法
    // 将内存配置持久化到磁盘
    void SaveAppConfig(string configName = null);
    void SaveTreeConfig();
    void SaveToolConfig();

    void UpdateConfigFromJson(string json);

    // 模型
    void AddOrUpdateAiModel(string key, AiModel model);
    void RemoveAiModel(string key);

    // 产品
    (string ws, string product, string version)? ParseManagedPath(string path);

    void SyncConfigEnvironment(string wsName, string productName, string versionName);

    List<RecentProductModel> BuildFromWorkspace(WorkspaceModel workspace);

    WorkspaceModel? CurrentWorkspace { get; }

    string CurrentActiveProductName { get; }

    void AddOrUpdateProduct(string productName, ProductModel model);
    void RemoveProduct(string productName);

    public ProductModel ActivateProduct(RecentProductModel recentProduct);

    void ScanWorkspacesFromDisk();

    //目录
    //string GetVersionRoot(string productName, string versionNumber);

    string GetVersionRoot(string wsName, string productName, string versionNumber);

    string GetFolder(string? productName, string? versionNumber, FolderCategory category);

    void EnsureAppRootDirectories();

    /// 创建或切换到某个工作空间时调用：初始化该工作空间自己的目录
    void EnsureWorkspaceDirectories();

    void InitializeWorkspace(string wsName);

    void InitializeProductStructure(string productName, string versionNumber); // 初始化新项目环境（当前工作空间）

    /// <summary>显式指定工作空间地初始化产品/版本目录结构（跨工作空间管理时使用）。</summary>
    void InitializeProductStructure(string wsName, string productName, string versionNumber);

    IReadOnlyDictionary<string, int> FolderStepMapping { get; }

    string InferStepTypeHint(string stepDescription);

    //文档
    List<T> GetAll<T>(FolderCategory category) where T : class;

    List<T> GetAll<T>(FolderCategory category, string productName, string version) where T : class;

    List<TestPlan> GetTestPlans(string productName = null, string version = null);

    List<TestCase> GetTestCases(string productName = null, string version = null);

    List<TestCase> GetRunnedTestCases(string productName = null, string version = null);

    List<TestReport> GetTestReports(string productName = null, string version = null);

    T GetById<T>(string id, FolderCategory category) where T : class;


    // 加载列表
    List<ZenDaoStory> GetStorys();
    List<PRDocument> GetPRDocuments();
    List<DSDocument> GetDSDocuments();
    List<TestPlan> GetTestPlans();
    List<TestCase> GetTestCases();
    List<TestCase> GetRunnedTestCases();
    List<TestBug> GetBugs();
    List<TestReport> GetTestReports();
    List<ApiRequestModel> GetApis(string protocolType);
    List<ScenarioModel> GetScenarios();
    List<TestScript> GetTestScripts();
    List<MindMap> GetMindMaps();

    // 保存操作
    void SaveApiRequest(ApiRequestModel apiRequestModel);
    void SavePRDocument(PRDocument pRDocument);
    void SaveZenDaoStory(ZenDaoStory zenDaoStory);
    void SaveDSDocument(DSDocument dSDocument);
    void SaveTestPlan(TestPlan testPlan);
    void SaveTestCase(TestCase testCase);
    void SaveTestCaseToExcel(TestCase testCase);
    void SaveTaseCaseExecution(TestCase selectedRun, IEnumerable<TestCaseItem> testCaseItems, string runId);
    void SaveRunedTestCase(TestCase testCase);
    void SaveTestReport(TestReport testReport);
    void SaveBug(TestBug bugInfo);
    void SaveScenario(ScenarioModel scenarioModel);
    void SaveTestScript(TestScript script);
    void SaveMindMap(MindMap mindMap);

    // 删除操作
    void DeleteApiRequest(string apiRequestId);
    void DeleteStory(int Id);
    void DeletePRDocument(string documentId);
    void DeleteTestPlan(string testPlanId);
    void DeleteTestCase(string testCaseId);

    /// <summary>
    /// 删除用例集的物理文件（★ 2026-10-29）。
    ///
    /// 与 <see cref="DeleteTestCase(string)"/> 的差别：后者只会删 `{id}.json`，
    /// 而导入型用例的文件名是原文件名（如 `用例.xlsx`），按 Id 删恒不命中 ——
    /// 表现为"删了还在"。本方法先按 Id 删标准 json，再按 <see cref="TestCase.FilePath"/> 兜底。
    /// </summary>
    void DeleteTestCaseFile(TestCase testCase);

    void DeleteRunedTestCase(string runedTestCaseId);
    void DeleteTestReport(string testReportId);
    void DeleteDSDocument(string documentId);
    void DeleteBug(string documentId);
    void DeleteScenario(string id);
    void DeleteFlowGraph(string id);
    void DeleteTestScript(string scriptId);
    void DeleteMindMap(string id);
    void DeletePromptTemplate(string id);
    void DeleteWordTemplate(string id);

    // 模板管理
    List<TestPlanTemplate> GetTestPlanTemplates();
    void SaveTestPlanTemplate(TestPlanTemplate template);
    void DeleteTestPlanTemplate(string templateId);

    List<TestCaseTemplate> GetTestCaseTemplates();
    void SaveTestCaseTemplate(TestCaseTemplate template);
    void DeleteTestCaseTemplate(string templateId);

    List<TestReportTemplate> GetTestReportTemplates();
    void SaveTestReportTemplate(TestReportTemplate template);
    void DeleteTestReportTemplate(string templateId);


    //skills
    List<SkillModel> GetSkills();
    List<object> GetDynamicTools();

    public string GetSkillsSummary();

    SkillModel GetSkill(string id);
    void SaveSkill(SkillModel skill);
    void DeleteSkill(string id);


    // 其它辅助
    void OpenFolderInExplorer(string folderPath);

    List<TestBug> GetBugsByTestCaseId(string testCaseId);

    bool ClearFolderCategory(FolderCategory folderCategory);


    //测试数据流
    void SaveFlowGraph(FlowModel graph);
    public List<FlowModel> GetFlowGraphs();


    // 1. 获取某个计划下的所有用例
    public List<TestCase> GetTestCasesByPlan(TestPlan plan);

    // 2. 获取某个用例关联的所有 Bug
    public List<TestBug> GetBugsByTestCase(string testCaseId);

    // 3. 获取某个报告产生的所有 Bug
    public List<TestBug> GetBugsByReport(string reportId);

    List<TestBug> GetBugsByPlan(string planId);


    /// <summary>
    /// 获取某产品所有版本的 Bug（跨版本查询的基础方法）
    /// </summary>
    public List<TestBug> GetAllBugsByProduct(string productName);


    /// <summary>
    /// 获取上一版本遗留到当前版本的未修复 Bug（用于版本开始时的"遗留问题导入"）
    /// </summary>
    public List<TestBug> GetCarriedOverBugs(string productName, string currentVersion);


    /// <summary>
    /// 获取某个版本"解决的遗留问题"（本版本修复了之前版本发现的 Bug）
    /// </summary>
    public List<TestBug> GetFixedLegacyBugs(string productName, string fixedInVersion);


    /// <summary>
    /// 更新 Bug 状态（修复时调用，跨版本修改原始文件）
    /// </summary>
    public void ResolveBug(string bugId, string productName, string discoveredInVersion,
        string fixedInVersion, string fixedInRunId, string closeRemark = "");


    public Dictionary<int, StoryAnalysisRecord> LoadAll();

    public string GetAiAnalysis(int storyId);

    public void SaveAiAnalysis(int storyId, string title, string aiContent, string templateName = "默认模板");

    public void SaveImportedAnalysis(int storyId, string title, string importedContent);
}