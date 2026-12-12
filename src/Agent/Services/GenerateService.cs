using Core.Extensions;
using Core.Helpers;
using SkiaSharp;
using Agent.Workflow;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Agents.AI.Workflows;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProtocolKit;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent.Services;

/// <summary>
/// 测试类型 → 提示词子任务 key + 交付名(2026-11-04).
///
/// <para>generation.md 里四类方案/报告各是一个 <c># [TASK_xxx]</c> 段,
/// <c>PromptService.ExtractSubTask</c> 按 key 切分.功能类沿用旧的 PLAN / REPORT,
/// 这样老的工作区提示词副本(还没有四类段)也不会一把空白.</para>
///
/// <para>放成独立静态类:<see cref="GenerationTools"/>(工具层)与
/// <see cref="GenerateService"/>(生成层)都要用,塞进任一类里另一个都看不见.</para>
/// </summary>
internal static class TestTypePromptMap
{
    public static (string SubTask, string Label) Plan(TestType type) => type switch
    {
        TestType.Stability => ("PLAN_STABILITY", "稳定性测试方案"),
        TestType.Performance => ("PLAN_PERFORMANCE", "性能测试方案"),
        TestType.Safety => ("PLAN_SAFETY", "安全测试方案"),
        _ => ("PLAN", "测试方案"),
    };

    public static (string SubTask, string Label) Report(TestType type) => type switch
    {
        TestType.Stability => ("REPORT_STABILITY", "稳定性测试报告"),
        TestType.Performance => ("REPORT_PERFORMANCE", "性能测试报告"),
        TestType.Safety => ("REPORT_SAFETY", "安全测试报告"),
        _ => ("REPORT", "测试报告"),
    };
}

public class GenerationTools
{
    private readonly IGenerateService _generateService;

    private readonly IStudioInterface _defaultAppContext;

    /// <summary>
    /// 会话级上下文（2026-11-22）。Web 宿主一个进程跑多个会话，选中项必须按会话取；
    /// 写成 readonly 字段会永远抓到注入的那个进程级单例 —— 表现是"我在网页上选了 PRD，
    /// 生成时说没选"，或者更糟：两个人同时用，A 的选用出现在 B 的生成里。
    /// 同款写法见 <c>BuiltinTools._appContext</c>：读取处一行都不用改。
    /// </summary>
    private IStudioInterface _appContext => ScopedAppContext.Current ?? _defaultAppContext;

    // ★ 2026-11-18(L2 第 4 项):报告要能"不选也出",就必须自己去存储里取
    //   "最新一批执行结果 / 方案"——这两个依赖原本不在工具层,加在这里而不是让
    //   GenerateService 承接,是因为解析结果要直接进工具返回(数据来源必须写给用户看).
    private readonly IStorageService _storage;
    private readonly ILogService _log;


    public GenerationTools(
        IGenerateService generateService,
        IStudioInterface studioInterface,
        IStorageService storage,
        ILogService log)
    {
        _generateService = generateService;

        _defaultAppContext = studioInterface;

        _storage = storage;

        _log = log;
    }

    // 辅助方法:每次生成前获取最新的快照
    private SelectionContext GetCurrentSnapshot() => _appContext.Selection.Clone();


    /// <summary>
    /// 生成前的目标校验（2026-11-22）：产品与版本必须能确定，否则产物会落到错误的目录 ——
    /// 那比抛异常更难查（不报错、看起来成功了、东西在别处）。
    /// <para>远程会话没有 UI 去设 <c>ActiveVersionModel</c>，版本由
    /// <see cref="ScopedProduct"/> 提供；两者都没有就是真的没选。</para>
    /// </summary>
    private static string? RequireTarget(ProductModel? product)
    {
        if (product is null || string.IsNullOrWhiteSpace(product.ProductName))
            return "错误：请先选择产品（当前没有选中的产品）。";

        var hasVersion = !string.IsNullOrWhiteSpace(product.ActiveVersionModel?.VersionNumber)
                         || !string.IsNullOrWhiteSpace(ScopedProduct.Current?.Version);

        if (!hasVersion)
            return $"错误：产品 [{product.ProductName}] 还没有选定版本，先选版本再生成。";

        return null;
    }

    [Description("生成测试方案。执行前请确保已选择需求文档(PRD)与设计文档(DS)——不需要选模板，章节结构由提示词内置。"
        + "testType 指定方案类型：Functional=功能（默认）/ Stability=稳定性 / Performance=性能 / Safety=安全。"
        + "四类的章节结构不同，必须按用户要的类型传，不要一律用默认值。")]
    public async Task<string> GenerateTestPlan(
        [Description("方案类型：Functional / Stability / Performance / Safety，也接受中文（功能/稳定性/性能/安全）")] string? testType = null)
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;

        var snapshot = GetCurrentSnapshot();
        if (!snapshot.PRDocuments.Any()) return "错误：请先选择至少一个需求文档(PRD)。";
        if (!snapshot.DSDocuments.Any()) return "错误：请先选择至少一个设计文档(DSD)。";

        var type = ParseTestType(testType);

        // 调用 Service
        var result = await _generateService.GenerateTestPlan(product, snapshot, type: type);
        return FormatResult(result, TestTypePromptMap.Plan(type).Label);
    }

    [Description("生成测试思维导图。执行前请确保已选择测试方案。")]
    public async Task<string> GenerateMindmap()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;

        var snapshot = GetCurrentSnapshot();
        if (snapshot.TestPlan is null || snapshot.TestPlan.IsEmpty)
            return "错误：请先选择或生成一个测试方案（当前没有选中的方案）。";

        // 调用 Service
        var result = await _generateService.GenerateMindmap(product, snapshot);
        return FormatResult(result, "思维导图");
    }

    [Description("生成测试用例。执行前请确保已选择测试方案（用例模板可选，不选用内置列名）。")]
    public async Task<string> GenerateTestCases()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;
        var snapshot = GetCurrentSnapshot();
        if (snapshot.TestPlan is null || snapshot.TestPlan.IsEmpty)
            return "错误：请先选择或生成一个测试方案（当前没有选中的方案）。";

        var result = await _generateService.GenerateTestCase(product, snapshot);
        return FormatResult(result, "测试用例");
    }

    [Description("生成冒烟测试用例，执行前请确保已选择设计文档(DS)（用例模板可选）。")]
    public async Task<string> GenerateSmokeTests()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;
        var snapshot = GetCurrentSnapshot();
        if (!snapshot.DSDocuments.Any()) return "错误：请先选择至少一个设计文档(DSD)。";
        var result = await _generateService.GenerateSmokeTestCase(product, snapshot);

        return FormatResult(result, "冒烟用例");

    }

    [Description("生成业务场景 (Scenario) 用例，执行前请确保已选择需求文档(PRD)。")]
    public async Task<string> GenerateScenarios()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;
        var snapshot = GetCurrentSnapshot();
        if (!snapshot.PRDocuments.Any()) return "错误：请先选择至少一个需求文档(PRD)。";

        var result = await _generateService.GenerateTestScenario(product, snapshot);
        return FormatResult(result, "业务场景");

    }

    [Description("生成测试流图 (Flow Graph)，执行前请确保已选择 Gherkin 文件或需求文档(PRD)。")]
    public async Task<string> GenerateTestFlow()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;
        var snapshot = GetCurrentSnapshot();
        if (!snapshot.PRDocuments.Any() || snapshot.ScenarioModel == null) return "错误：请先选择至少一个需求文档(PRD)或Gherkin文件。";

        var result = await _generateService.GenerateTestFlow(product, snapshot);
        return FormatResult(result, "测试流程");

    }

    [Description("批量生成 API 接口，执行前请确保已选择设计文档(DS)。")]
    public async Task<string> GenerateApiTests()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;

        var snapshot = GetCurrentSnapshot();
        if (!snapshot.DSDocuments.Any()) return "错误：请先选择至少一个设计文档(DSD)。";

        var result = await _generateService.GenerateTestApi(product, snapshot);

        return FormatResult(result, "API 接口");

    }

    [Description("生成自动化脚本，执行前请确保已选择需求文档(PRD)和脚本语言。")]
    public async Task<string> GenerateScript()
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;

        var snapshot = GetCurrentSnapshot();
        if (!snapshot.PRDocuments.Any()) return "错误：请先选择至少一个需求文档(PRD)。";

        var result = await _generateService.GenerateAutomationScript(product, snapshot);

        return FormatResult(result, "自动化脚本");

    }

    [Description("生成测试报告。**不再要求先在界面上选中**——数据来源三种，按优先级："
        + "① runIds（执行结果 Id 或名称片段，逗号分隔）；② 生成面板里选中的执行结果；"
        + "③ latest=true 取最新一批（无人值守常用）。方案默认跟随执行结果关联的那份，也可用 planName 指定。"
        + "testType 必须与报告类型一致：Functional=功能（默认）/ Stability=稳定性 / Performance=性能 / Safety=安全。")]
    public async Task<string> GenerateReport(
        [Description("报告类型：Functional / Stability / Performance / Safety，也接受中文（功能/稳定性/性能/安全）")] string? testType = null,
        [Description("方案名称（可选）。留空 = 跟随执行结果关联的方案；都没有才取最新方案")] string? planName = null,
        [Description("执行结果 Id 或名称片段，多个用逗号分隔（可选）。名称可从 ListAvailableResources 的 ExecutedCase 里拿")] string? runIds = null,
        [Description("是否取最新一批执行结果（无人值守常用）。与 runIds 同时给时以 runIds 为准")] bool latest = false)
    {
        var product = _appContext.CurrentProductModel;
        if (RequireTarget(product) is { } targetError) return targetError;
        var version = product.ActiveVersionModel?.VersionNumber ?? "";

        var snapshot = GetCurrentSnapshot();

        // ★★★ 2026-11-18(L2 第 4 项):**报告不能再只认 UI 选择集**.
        //   执行结果每次跑完都会自动落库,但"选中"只有生成面板会写 ——
        //   无人值守时没人点那两下,于是明明有数据却出不了报告.
        //   优先级:runIds(显式)> UI 选择 > latest;都没有就报错并说清怎么修,绝不猜.
        var plans = _storage.GetTestPlans(product.ProductName, version);
        var runs = _storage.GetRunnedTestCases(product.ProductName, version);

        var resolved = Core.Services.ReportInputResolver.Resolve(
            snapshot.TestPlan, snapshot.RunnedTestCases, plans, runs, planName, runIds, latest);

        if (!resolved.IsUsable)
        {
            _log.AddLog("GenerateService", $"[报告] 输入不可用：{resolved.Error}", "warning");
            return "错误：" + resolved.Error;
        }

        // 只替换输入,其余上下文(语言/模板/产品)保持原样
        var context = snapshot.Clone();
        context.TestPlan = resolved.Plan!;
        context.RunnedTestCases = resolved.Results;

        _log.AddLog("GenerateService", $"[报告] 输入来源：{resolved.Describe()}", "info");

        // ★ 2026-11-18(L2 第 4 项下):报告前把失败用例的缺陷草稿补齐(幂等).
        //   执行期其实已经建过一轮,但那边只覆盖"执行时被判为值得建单"的;
        //   而且历史批次,手工导入的结果都没有草稿.放在这里能保证"有报告就有草稿".
        var draftResult = Core.Services.DefectDraftService.EnsureDrafts(
            _storage, product.ProductName, version, resolved.Results, "AI_Agent");

        if (draftResult.Created > 0 || draftResult.Error is not null)
            _log.AddLog("GenerateService", $"[报告] {draftResult.Describe()}", draftResult.Error is null ? "notice" : "warning");

        var type = ParseTestType(testType);

        var result = await _generateService.GenerateTestReport(product, context, type: type);

        var text = FormatResult(result, TestTypePromptMap.Report(type).Label);

        // 与 L2 第 1 项同一口径:方案带着"未人工审核"标记时,报告结论也要跟着标注,
        // 否则一份没被审过的方案会产出看起来像正式结论的报告.
        if (result.IsSuccess
            && (resolved.Plan!.Content ?? "").Contains(PlanApprovalPolicy.UnreviewedMarker, StringComparison.Ordinal))
        {
            text += "\n⚠ 本次报告所用方案标注为「未人工审核」，结论请人工复核后再对外发布。";
        }

        return text + $"\n数据来源：{resolved.Describe()}\n{draftResult.Describe()}";
    }

    /// <summary>
    /// 测试类型解析(2026-11-04):模型既可能传英文枚举名,也可能传中文("性能").
    /// 认不出来就按功能处理,并把原值透出来——不要让一个拼写错误把任务整成安全报告.
    /// </summary>
    internal static TestType ParseTestType(string? raw)
    {
        var t = (raw ?? "").Trim();
        if (t.Length == 0) return TestType.Functional;

        return t.ToLowerInvariant() switch
        {
            "functional" or "function" or "功能" or "功能测试" => TestType.Functional,
            "stability" or "稳定" or "稳定性" or "稳定性测试" => TestType.Stability,
            "performance" or "perf" or "性能" or "性能测试" => TestType.Performance,
            "safety" or "security" or "安全" or "安全测试" => TestType.Safety,
            _ => TestType.Functional,
        };
    }

    private string FormatResult(GenerationResult result, string name)
    {
        return result.IsSuccess
            ? $"【生成{name}成功】\n文件: {result.FileName}\n路径: {result.FilePath}\n详情: {result.Summary}"
            : $"【生成失败】原因: {result.Message}";
    }
}

public class GenerateService : BindableBase, IGenerateService
{
    private readonly IStudioInterface _defaultAppContext;

    /// <summary>
    /// 会话级上下文（2026-11-22）。生成过程要回写 <c>CurrentTestPlanContent</c> 等，
    /// 写进进程级单例会让别的会话读到本轮的中间产物；按会话取，无作用域回落注入实例，
    /// 桌面行为不变。
    /// </summary>
    private IStudioInterface _appContext => ScopedAppContext.Current ?? _defaultAppContext;

    private readonly IDocumentService _docService;

    private readonly IEventAggregator _ea;

    private IStorageService _storageService;


    private IPromptService _promptService;

    private ITestCaseTracker _testCaseTracker;

    private readonly IDialogService _dialogService;

    private ILogService _logService;


    private readonly Lazy<IAgentFactory> _agentFactory; // 使用 Lazy

    private IAgentService? _agent;

    // 这是一个属性,确保在需要时才创建 Agent
    // ★ 多模型:生成链专用 AiTaskType.Generate 激活模型(未配置时回退全局默认)
    private IAgentService Agent => _agent ??= _agentFactory.Value.CreateGeneralAgent("GenerateAgent", "你是一个自动化测试专家，擅长编写测试方案、测试用例、测试报告", AiTaskType.Generate);

    /// <summary>审计专用 Agent(与生成分离,避免"自己审自己"的提示词串味).</summary>
    private IAgentService? _auditAgent;

    private IAgentService AuditAgent => _auditAgent ??= _agentFactory.Value.CreateGeneralAgent(
        "Auditor", "你擅长寻找文档中的漏洞和不合规项", AiTaskType.Generate);

    /// <summary>
    /// 审计视角（P4 并行，2026-12-10）。原来一个 prompt 审三个维度，串行思考互相干扰、
    /// 延迟也是三次之和；拆开后每路只看自己的维度，延迟取 max 而不是 sum。
    /// </summary>
    private static readonly (string Key, string Requirement)[] AuditViews =
    [
        ("完整性", "是否覆盖了原始需求中的每一个功能点？"),
        ("逻辑性", "结构是否闭环、前后是否自洽？"),
        ("准确性", "内容是否符合业务逻辑？"),
    ];

    /// <summary>
    /// 每个视角一个独立 agent —— <c>AgentService</c> 有 <c>_runGate</c>（同一实例并发会共用
    /// 会话历史导致串话），所以不能三路共用一个 <see cref="AuditAgent"/>。
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IAgentService> _auditAgents = new();

    private IAgentService GetAuditAgent(string view)
        => _auditAgents.GetOrAdd(view, v => _agentFactory.Value.CreateGeneralAgent(
            $"Auditor-{v}", $"你是文档审计员，只从【{v}】维度找漏洞和不合规项", AiTaskType.Generate));

    /// <summary>
    /// 通用生成工作流(生成 → AI 审计 → 评分闸门 → 可选人工 → 输出).
    /// 所有 GenerateXxx 都走它,不再各自直调 Agent.SendAsync.
    /// </summary>
    private GenerationWorkflowRunner? _generationRunner;

    private GenerationWorkflowRunner GenerationRunner => _generationRunner ??= new GenerationWorkflowRunner(
        generate: async (request, feedback, ct) =>
        {
            var prompt = string.IsNullOrWhiteSpace(feedback)
                ? request.Prompt
                : $"{request.Prompt}\n\n===== 上一版被打回，请按下述意见重做 =====\n{feedback}";

            // ★ 2026-10-30:**每次 LLM 调用都要有耗时与体积**.
            //   用户问"生成一次为何 100 多秒",而旧日志只有"第一步/第二步/30%/70%",
            //   完全没有时间轴——分不清是模型慢,prompt 太大,还是被审计/重试拖长.
            //   这两行(连同 RunAuditAsync 里那行)让每次调用的开销可核算.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _logService.AddLog("GenerateService",
                $"[{request.Title}] 生成调用开始：输入 {prompt.Length:N0} 字", "info");
            LogGenTiming($"[{request.Title}] 开始  输入={prompt.Length}字");
            try
            {
                var text = await Agent.SendAsync(prompt, ct);
                sw.Stop();
                _logService.AddLog("GenerateService",
                    $"[{request.Title}] 生成调用完成：耗时 {sw.Elapsed.TotalSeconds:F1}s，输出 {(text?.Length ?? 0):N0} 字",
                    "info");
                LogGenTiming($"[{request.Title}] 完成  耗时={sw.Elapsed.TotalSeconds:F1}s 输出={text?.Length ?? 0}字");
                return text;
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                _logService.AddLog("GenerateService",
                    $"[{request.Title}] 生成调用被取消（已耗时 {sw.Elapsed.TotalSeconds:F1}s）", "warning");
                LogGenTiming($"[{request.Title}] 取消  耗时={sw.Elapsed.TotalSeconds:F1}s");
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                _logService.AddLog("GenerateService",
                    $"[{request.Title}] 生成调用失败（耗时 {sw.Elapsed.TotalSeconds:F1}s）：{ex.Message}", "error");
                LogGenTiming($"[{request.Title}] 失败  耗时={sw.Elapsed.TotalSeconds:F1}s 错误={ex.Message}");
                throw;
            }
        },
        audit: async (package, ct) => await RunAuditAsync(package, ct),
        log: _logService,
        approve: async (package, ct) => await HandleApproval(package));

    private string _lastPlanApprovalSource = PlanApprovalPolicy.SourceToString(ApprovalSource.Human);

    #region ctor
    public GenerateService(
        ILogService logService,
        IStudioInterface studioInterface,
        IDialogService dialogService,
        IEventAggregator eventAggregator,
        IDocumentService docService,
        Lazy<IAgentFactory> agentFactory, // 注入 Lazy
        IStorageService storageService,
        ITestCaseTracker testCaseTracker,
        IPromptService promptService)
    {
        _defaultAppContext = studioInterface;

        _logService = logService;

        _ea = eventAggregator;

        _docService = docService;

        _storageService = storageService;

        _promptService = promptService;

        _agentFactory = agentFactory; // 仅存引用,不在此处调用工厂

        _testCaseTracker = testCaseTracker;

        _dialogService = dialogService;

        // 订阅事件:当模型切换时,将本地缓存设为 null
        _ea.GetEvent<AiModelChangedEvent>().Subscribe(() =>
        {
            _agent = null;

            _auditAgent = null;

            _logService.AddLog("GenerateService", "模型变更,重建 GeneralAgent", "notice");
        });

        _ea.GetEvent<TestWorkflowEvent>().Subscribe(req => OnRunWorkflow(req));

    }

    private string CombinedDocuments<T>(IEnumerable<T> documents, string categoryLabel) where T : ITestBase
    {
        if (documents == null || !documents.Any()) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine($"\n===== {categoryLabel} 上下文开始 =====");

        foreach (var doc in documents)
        {
            dynamic d = doc;
            string fileName = d.Name;
            string filePath = d.FilePath;

            if (!File.Exists(filePath)) continue;

            sb.AppendLine($"\n[文件名称: {fileName}]");

            string content = filePath.EndsWith(".pdf")
                ? _docService.ExtractTextFromPdf(filePath)
                : _docService.ReadFileContent(filePath);

            sb.AppendLine(content);
        }

        sb.AppendLine($"===== {categoryLabel} 上下文结束 =====\n");

        return sb.ToString();
    }


    private string CombineTestPlans(TestPlan testPlan)
    {
        if (testPlan == null) return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("\n===== 测试方案上下文开始 =====");

        sb.AppendLine($"\n[测试方案名称: {testPlan.Name}]");

        string content = "";

        // 使用对象的 Content
        if (!string.IsNullOrEmpty(testPlan.Content) && testPlan.Origin == DocOrigin.Generate && !string.IsNullOrEmpty(testPlan.Id))
        {
            content = testPlan.Content;
        }
        else if (string.IsNullOrEmpty(testPlan.Content) && testPlan.Id == null)
        {
            content = _docService.ReadFileContent(testPlan.FilePath);
        }

        sb.AppendLine(content);


        sb.AppendLine("===== 测试方案上下文结束 =====\n");
        return sb.ToString();
    }

    #endregion

    /// <summary>
    /// 解析"这一轮属于哪个版本"（2026-11-22）。
    ///
    /// <para>顺序：产品实例上的活动版本 → 会话作用域里的版本 → 空串。</para>
    ///
    /// <para><b>为什么不能只读 ActiveVersionModel</b>：那是 UI 在"选产品/切版本"时设的，
    /// 远程会话（Web/服务）没有 UI，值为 null ⇒ 旧代码 <c>ActiveVersionModel.VersionNumber</c>
    /// 直接 NullReferenceException，而调用方只收到一句"生成调用报错"。
    /// 会话作用域由 <see cref="ScopedProduct"/> 提供，产品名不一致时不采用，
    /// 避免"产品 A 用了产品 B 的版本号"落错目录。</para>
    /// </summary>
    private static string VersionOf(ProductModel? product)
    {
        var fromModel = product?.ActiveVersionModel?.VersionNumber;
        if (!string.IsNullOrWhiteSpace(fromModel)) return fromModel;

        var scoped = ScopedProduct.Current;
        if (scoped is { } s && !string.IsNullOrWhiteSpace(s.Version))
        {
            var sameProduct = product is null
                              || string.IsNullOrWhiteSpace(product.ProductName)
                              || string.Equals(product.ProductName, s.Product, StringComparison.OrdinalIgnoreCase);
            if (sameProduct) return s.Version;
        }

        return string.Empty;
    }

    /// <summary>
    /// 把"操作成功"这类 UI 通知投到 WPF 线程（2026-11-22）。
    ///
    /// <para><b>为什么必须有这个兜底</b>：无 UI 宿主（<c>src/AgentHost</c>、Windows 服务）里
    /// <c>Application.Current</c> 是 null，旧的 <c>Application.Current.Dispatcher.InvokeAsync(...)</c>
    /// 直接 NullReferenceException。而它写在 <c>SaveTestPlan</c> **之后** ——
    /// 于是方案已经生成并落盘，工具却返回"生成测试方案失败"，用户重试一次就多一份重复方案。
    /// 实测踩过：两份 9KB 方案躺在 TestPlans 里，界面一律说失败。</para>
    ///
    /// <para>无 UI 时"没有通知对象"不是错误，直接跳过。</para>
    /// </summary>
    private static void PostToUi(Action action)
    {
        // 无 UI 宿主：没有通知对象不是错误，直接跳过（与原语义一致）
        if (UiThread.Context is null) return;

        try { UiThread.Run(action); }
        catch { /* 关闭过程中投递失败不影响结果 */ }
    }

    #region 测试方案
    public async Task<GenerationResult> GenerateTestPlan(ProductModel productModel, SelectionContext context, CancellationToken ct = default, TestType type = TestType.Functional)
    {
        // ★ 2026-11-18:每次生成前重置审核来源.不重置的话,上一轮"超时放行"的标记
        //   会被这一轮继承 —— 人工批准过的方案头上仍写着"未人工审核".
        _lastPlanApprovalSource = PlanApprovalPolicy.SourceToString(ApprovalSource.Human);

        var p = productModel.ProductName;

        var v = VersionOf(productModel);

        var _isGenerateMindmap = context.IsGenerateMindmap;

        // ★ 2026-11-04:模板机制下线——四类方案的章节结构全在提示词里(见 generation.md 的
        //   PLAN / PLAN_STABILITY / PLAN_PERFORMANCE / PLAN_SAFETY),模板既费 token 又多一次选择.
        if (!context.PRDocuments.Any() || !context.DSDocuments.Any())
        {
            _logService.AddLog("GenerateService", "未选择 [开发需求?设计文档]", "warning");

            return new GenerationResult { IsSuccess = false, Message = "必须选择 [开发需求、设计文档]" };
        }

        try
        {
            _logService.AddLog("GenerateService", "第一步：正在校验生成资源 已完成 10%");

            // 3. 加载并合并多个需求文档
            string combinedPRDContent = CombinedDocuments(context.PRDocuments, "需求文档");

            // 4. 加载并合并多个设计文档
            string combinedDSDContent = CombinedDocuments(context.DSDocuments, "设计文档");

            // --- 阶段 2:进入核心生成(最慢的部分) ---
            _logService.AddLog("GenerateService", "第二步：正在构建提示词，已完成 20%");

            var (planSubTask, planLabel) = TestTypePromptMap.Plan(type);

            string userprompt = _promptService.GetPrompt("generation", planSubTask)
            .Replace("{{Product}}", $"{p}_{v}")
            .Replace("{{Content}}", combinedPRDContent)
            .Replace("{{SysArc}}", combinedDSDContent)
            // ★ 注入实机取证基线:测试范围/重点必须落在**真实存在**的功能上,
            //   并把"文档写了但实机没有"的部分单列为需求缺口,而不是直接排进用例.
            .Replace("{{EvidenceBaseline}}", LoadEvidenceBaseline());

            _logService.AddLog("GenerateService", $"第三步：开始调用AI生成测试方案，已完成 30% ");

            // 测试方案是唯一保留人工审核端口的生成任务(会弹 ApprovalView)
            var workflowPlanContent = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "PLAN",
                Title = "测试方案",
                Prompt = userprompt,
                RequireHumanApproval = true,
                PassScore = 80,
                MaxAttempts = 3,
                CancellationToken = ct,
            });

            if (!workflowPlanContent.IsSuccess)
                return workflowPlanContent;

            // 获取最终结果
            var testPlanContent = workflowPlanContent.Message;

            string cleanedContent = _docService.CleanMarkdownResponse(testPlanContent); // 清洗

            // ★ 2026-11-18(无人值守第 1 项):把审核来源落到**文档本身**,不只是日志.
            //   理由:日志会被清,会被忽略,而"这份方案没被人工确认"必须跟着方案走
            //   (导出,分享,下次生成用例时都还看得到).PrependMarker 幂等,重复调用不会插两份.
            var approvalSource = PlanApprovalPolicy.ParseSource(_lastPlanApprovalSource);
            if (approvalSource != ApprovalSource.Human)
                cleanedContent = PlanApprovalPolicy.PrependMarker(cleanedContent, approvalSource, DateTime.Now);

            _logService.AddLog("GenerateService", "第四步：正在整理测试方案，已完成 70% ");

            _appContext.CurrentTestPlanContent = cleanedContent;

            // 保存
            var path = _storageService.GetFolder(p, v, FolderCategory.TestPlans);

            var name = $"{p}_{v}_{planLabel}_{DateTime.Now:yyMMdd_HHmm}";

            var id = Guid.NewGuid().ToString();

            var filePath = Path.Combine(path, $"{id}.json");

            var testPlan = new TestPlan
            {
                Id = id,
                Name = name,
                Content = cleanedContent,
                ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedDate = DateTime.Now,
                FilePath = filePath,
                ProductName = p,
                Version = v,
                // ★ 2026-11-04:类型决定资源树归组(虚拟分组按 TestType 聚合)与导出模板选择.
                //   旧实现不写 Type ⇒ 四类方案全部落在"功能测试"分组里.
                Type = type,

                // ★ 2026-11-18:审核来源决定文档状态.人工批准 = Approved;
                //   超时/自动放行 = Review(待复核)—— 用一个已有的状态值表达,
                //   而不是新造一个字段让下游所有读写都跟着改.
                Status = approvalSource == ApprovalSource.Human ? DocStatus.Approved : DocStatus.Review,
            };

            _storageService.SaveTestPlan(testPlan);

            MindMap mindMap = null;

            if (_isGenerateMindmap)
            {
                // --- 第六步:根据测试方案生成思维导图节点图 ---
                _logService.AddLog("GenerateService", "第五步：正在提取思维导图结构，已完成 80% ");

                // 调用AI提取思维导图专用的Markdown结构

                string mindMapPrompt = _promptService.GetPrompt("generation", "MINDMAP")
                    .Replace("{{testPlan}}", cleanedContent);

                // 方案附带生成脑图:走工作流但不进人工端口(用户已经在等方案结果,不能再弹一个审核框)
                var mindMapGen = await RunGenerationAsync(new GenerationRequest
                {
                    TaskType = "MINDMAP",
                    Title = "思维导图",
                    Prompt = mindMapPrompt,
                    RequireHumanApproval = false,
                    PassScore = 70,
                    MaxAttempts = 2,
                CancellationToken = ct,
            });

                string mindMapMd = mindMapGen.IsSuccess ? mindMapGen.Message : string.Empty;

                // 清洗AI返回的Markdown
                string cleanedMindMapMd = _docService.CleanMarkdownResponse(mindMapMd);

                // --- 第七步:解析 Markdown 并转换为项目模型 ---
                _logService.AddLog("GenerateService", "第六步：正在生成思维导图文件，已完成 90% ");

                // 这里调用我们之前实现的 ImportFromMarkdown 解析逻辑
                // 建议将 ImportFromMarkdown 逻辑提取到一个公用 Service 中,或者直接在此处实现

                mindMap = ParseMarkdownToMindMap(cleanedMindMapMd, $"{p}_{v}_思维导图_{DateTime.Now:yyMMdd_HHmm}");

                var folderPath = _storageService.GetFolder(p, v, FolderCategory.MindMaps);

                var mindmapId = Guid.NewGuid().ToString();

                mindMap.Id = mindmapId; // 假设 MindMap 类有 Id 属性

                mindMap.FilePath = Path.Combine(folderPath, $"{mindmapId}.json"); // 这里的 FilePath 必须赋值
                mindMap.ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                mindMap.LastModifiedDate = DateTime.Now;

                if (mindMap.Root != null)
                {
                    RebuildParentReferences(mindMap.Root);
                }

                // --- 第八步:保存思维导图文件 ---
                _storageService.SaveMindMap(mindMap);

                // 生成完直接在"脑图工作台"打开,不用再去资源管理器里找
                _ea.GetEvent<SelectMindMapEvent>().Publish(mindMap);
            }

            _logService.AddLog("GenerateService", "测试方案生成成功!");

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "生成测试方案成功", NotificationType.Success);
            });

            // ★ 2026-11-18:审核来源必须出现在**工具返回**里.
            //   只写在方案头和日志里,Agent 会照常汇报"方案已生成"——用户以为它被人审过了.
            var approvalNote = approvalSource == ApprovalSource.Human
                ? ""
                : $" ⚠ 该方案未经人工审核（{PlanApprovalPolicy.SourceToString(approvalSource)}），已在方案头标注，使用前请复核。";

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "测试方案生成成功" + approvalNote,
                Summary = (mindMap != null
                ? $"测试方案已生成并保存，包含 {mindMap.Root?.Children.Count ?? 0} 个一级节点。"
                : "测试方案已生成并保存。") + approvalNote,
                FilePath = testPlan.FilePath,
                FileName = Path.GetFileName(testPlan.Name),
                FileSize = new FileInfo(testPlan.FilePath).Length
            };
        }
        catch (Exception ex)
        {
            // ★ 2026-11-22：日志里放**完整异常**（含堆栈）。只记 ex.Message 时，
            //   前端/远端拿到的就是一句 "Object reference not set to an instance of an object"，
            //   排查只能靠猜是哪一行 —— 这条坑已经踩过一次。
            _logService.AddLog("GenerateService", $"生成测试方案失败: {ex}", "error");

            return new GenerationResult
            {
                IsSuccess = false,
                Message = $"生成测试方案失败（{ex.GetType().Name}）: {ex.Message}",
            };
        }
    }

    #endregion

    #region 思维导图

    public async Task<GenerationResult> GenerateMindmap(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {
        var p = productModel.ProductName;

        var v = VersionOf(productModel);

        // ★ 2026-11-22：Selection.TestPlan 初始化为 new TestPlan()，`== null` 永远为 false。
        //   没选方案时会拿空方案去调模型 ⇒ 模型凭空编一套用例/脑图，用户以为"按方案生成的"。
        if (context.TestPlan is null || context.TestPlan.IsEmpty)
        {
            _logService.AddLog("GenerateService", "未选择 [测试方案文档]", "warning");

            return new GenerationResult { IsSuccess = false, Message = "必须选择 [测试方案文档]（当前没有选中的方案）" };
        }
        ;

        try
        {
            _logService.AddLog("GenerateService", "第一步：正在分析模板结构 已完成 10%");

            string combinedTestPlanContent = CombineTestPlans(context.TestPlan);

            // --- 第六步:根据测试方案生成思维导图节点图 ---
            _logService.AddLog("GenerateService", "第二步：正在提取思维导图结构，已完成 30% ");

            // 调用AI提取思维导图专用的Markdown结构

            string mindMapPrompt = _promptService.GetPrompt("generation", "MINDMAP")
                .Replace("{{Name}}", $"{p}_{v}")
                .Replace("{{testPlan}}", combinedTestPlanContent);

            var mindMapGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "MINDMAP",
                Title = "思维导图",
                Prompt = mindMapPrompt,
                RequireHumanApproval = false,
                PassScore = 70,
                MaxAttempts = 2,
                Validate = ValidateMindMapMarkdown,
                CancellationToken = ct,
            });

            if (!mindMapGen.IsSuccess)
                return mindMapGen;

            string mindMapMd = mindMapGen.Message;

            // 清洗AI返回的Markdown
            string cleanedMindMapMd = _docService.CleanMarkdownResponse(mindMapMd);

            // --- 第七步:解析 Markdown 并转换为项目模型 ---
            _logService.AddLog("GenerateService", "第三步：正在生成思维导图文件，已完成 50% ");

            var mindMap = ParseMarkdownToMindMap(cleanedMindMapMd, $"{p}_{v}_思维导图_{DateTime.Now:yyMMdd_HHmm}");

            var folderPath = _storageService.GetFolder(p, v, FolderCategory.MindMaps);

            var mindmapId = Guid.NewGuid().ToString();

            mindMap.Id = mindmapId;

            mindMap.FilePath = Path.Combine(folderPath, $"{mindmapId}.json");

            mindMap.ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            mindMap.LastModifiedDate = DateTime.Now;

            mindMap.Version = v;

            mindMap.TestPlanId = context.TestPlan.Id;


            if (mindMap.Root != null)
            {
                RebuildParentReferences(mindMap.Root);
            }

            // --- 第八步:保存思维导图文件 ---
            _storageService.SaveMindMap(mindMap);

            // 生成完直接在"脑图工作台"打开,不用再去资源管理器里找
            _ea.GetEvent<SelectMindMapEvent>().Publish(mindMap);

            _logService.AddLog("GenerateService", "测试思维导图生成成功!");

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "生成测试思维导图成功", NotificationType.Success);
            });

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "测试思维导图生成成功",
                Summary = $"测试思维导图已生成并保存，包含 {mindMap.Root?.Children.Count ?? 0} 个一级节点。",
                FilePath = mindMap.FilePath,
                FileName = Path.GetFileName(mindMap.Title),
                FileSize = new FileInfo(mindMap.FilePath).Length
            };
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"生成测试思维导图失败: {ex.Message}", "error");
            return new GenerationResult { IsSuccess = false, Message = $"生成测试思维导图失败: {ex.Message}" };
        }
    }

    private void RebuildParentReferences(MindMapNode node)
    {
        foreach (var child in node.Children)
        {
            child.Parent = node; // 建立反向引用
            RebuildParentReferences(child); // 递归处理孙子节点
        }
    }

    // 辅助方法:将 Markdown 字符串转换为 MindMap 对象
    private MindMap ParseMarkdownToMindMap(string content, string title)
    {
        var lines = content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        MindMapNode root = null;
        var activePath = new Dictionary<int, MindMapNode>();
        var listStack = new Stack<(int indent, int level)>();

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string trimmedLine = line.TrimStart();
            int leadingSpaces = line.Length - trimmedLine.Length;
            MindMapNode newNode = null;
            int currentLevel = -1;

            // 1. 识别层级
            if (trimmedLine.StartsWith("#"))
            {
                int hashCount = 0;
                while (hashCount < trimmedLine.Length && trimmedLine[hashCount] == '#') hashCount++;
                currentLevel = hashCount - 1;
                newNode = new MindMapNode { Text = trimmedLine.Substring(hashCount).Trim() };
                listStack.Clear();
            }
            else if (trimmedLine.StartsWith("- ") || trimmedLine.StartsWith("* "))
            {
                int lastHeaderLevel = activePath.Keys.Count > 0 ? activePath.Keys.Max() : -1;
                if (listStack.Count == 0)
                {
                    currentLevel = lastHeaderLevel + 1;
                    listStack.Push((leadingSpaces, currentLevel));
                }
                else
                {
                    var top = listStack.Peek();
                    if (leadingSpaces > top.indent) currentLevel = top.level + 1;
                    else if (leadingSpaces < top.indent)
                    {
                        while (listStack.Count > 1 && leadingSpaces < listStack.Peek().indent) listStack.Pop();
                        currentLevel = listStack.Peek().level;
                    }
                    else currentLevel = top.level;
                    listStack.Push((leadingSpaces, currentLevel));
                }
                newNode = new MindMapNode { Text = trimmedLine.Substring(2).Trim() };
            }

            if (newNode != null)
            {
                newNode.Level = currentLevel;

                // --- 核心修复 1: 先建立父子关系,再继承方向和颜色 ---
                if (currentLevel == 0)
                {
                    if (root == null) root = newNode;
                }
                else if (activePath.TryGetValue(currentLevel - 1, out var parent))
                {
                    newNode.Parent = parent;
                    parent.Children.Add(newNode); // 这里会自动触发 HasChildren 通知
                }

                // --- 核心修复 2: 继承方向 (必须在 Parent 确定后) ---
                if (currentLevel == 1 && root != null)
                {
                    newNode.IsLeftSide = (root.Children.Count % 2 != 0);
                }
                else if (currentLevel > 1 && newNode.Parent != null)
                {
                    newNode.IsLeftSide = newNode.Parent.IsLeftSide;
                }

                // --- 核心修复 3: 样式与颜色分配 ---
                if (currentLevel == 0)
                {
                    newNode.Color = "#6366F1";
                    newNode.Style.FontSize = 15;
                    newNode.Style.IsBold = true;
                }
                else if (currentLevel == 1)
                {
                    string[] branchColors = { "#3B82F6", "#22C55E", "#F59E0B", "#EF4444", "#8B5CF6", "#EC4899", "#14B8A6" };
                    int branchIndex = (root?.Children.Count ?? 1) - 1;
                    newNode.Color = branchColors[Math.Max(0, branchIndex) % branchColors.Length];
                    newNode.Style.FontSize = 14;
                    newNode.Style.IsBold = true;
                }
                else
                {
                    newNode.Color = newNode.Parent?.Color ?? "#64748B";
                    newNode.Style.FontSize = 12; // 二级及以下 12px
                    newNode.Style.IsBold = false;
                }

                // --- 核心修复 4: 统一调用宽度自适应 ---
                // 确保在样式(FontSize/IsBold)设置完成后再测量
                UpdateNodeSize(newNode);

                // 更新路径
                activePath[currentLevel] = newNode;
                var keysToRemove = activePath.Keys.Where(k => k > currentLevel).ToList();
                foreach (var k in keysToRemove) activePath.Remove(k);
            }
        }

        return new MindMap { Title = title, Root = root ?? new MindMapNode { Text = "空方案" } };
    }

    // 更新节点大小
    private void UpdateNodeSize(MindMapNode node)
    {
        node.Style.Width = MeasureTextWidth(node.Text, node.Style.FontFamily, node.Style.FontSize, node.Style.IsBold);
        // 如果文字很长,高度也可以微调,或者保持固定
        node.Style.Height = 36;
    }

    // 测算宽度的工具方法
    private double MeasureTextWidth(string text, string fontFamily, double fontSize, bool isBold)
    {
        // 2026-12-06：WPF FormattedText → SkiaSharp（Agent 要跨平台）。
        // MeasureText 是纯 advance width，与 FormattedText.Width 差 1~2px，
        // 对"估算节点宽度"这个用途无影响。
        using var typeface = SKTypeface.FromFamilyName(
            fontFamily, isBold ? SKFontStyle.Bold : SKFontStyle.Normal);
        using var font = new SKFont(typeface, (float)fontSize);
        var width = font.MeasureText(text);

        double padding = (fontSize < 13) ? 40 : 50;
        return Math.Max(80, width + padding);
    }


    #endregion

    #region 测试用例

    // 构建工具列表描述,注入到 generation prompt
    /// <summary>
    /// 读取被测系统的实机取证基线(没有则返回"未取证"的强约束提示).
    /// 基线文件位置:&lt;工作区&gt;/&lt;产品&gt;/&lt;版本&gt;/evidence/baseline.json
    /// </summary>
    /// <summary>
    /// 构建"需求 ↔ 用例"覆盖矩阵:
    ///   需求条目 = ① 用例声明的"来源需求"  ② 测试方案"需求缺口"章节里列出的条目
    ///   (后者天然是"无用例覆盖"的需求,正好对应实测中"文档写了,实机没有"的那批差异).
    /// </summary>
    private string BuildCoverageMatrixBlock(SelectionContext context, string planContent)
    {
        try
        {
            var latestItems = context.RunnedTestCases
                .OrderBy(f => f.LastModifiedDate)
                .SelectMany(f => f.TestCaseItemList)
                .GroupBy(i => i.Id)
                .Select(g => g.Last())
                .ToList();

            // 需求缺口:从方案正文里抽"需求缺口"小节下的条目
            var gapItems = new List<string>();
            bool inGap = false;
            foreach (var raw in (planContent ?? "").Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.Contains("需求缺口") || line.Contains("未实现") || line.Contains("缺口"))
                {
                    inGap = true;
                    continue;
                }
                if (inGap)
                {
                    // 小节结束(下一个标题行)
                    if (line.StartsWith("#")) { inGap = false; continue; }
                    var item = line.TrimStart('-', '*', '·', ' ').Trim();
                    if (item.Length > 2 && item.Length < 120) gapItems.Add(item);
                }
            }

            var matrix = Core.Models.CoverageMatrix.Build(gapItems, latestItems);
            return matrix.ToPromptBlock();
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"构建覆盖矩阵失败（按空处理）: {ex.Message}", "warning");
            return new Core.Models.CoverageMatrix().ToPromptBlock();
        }
    }

    /// <summary>
    /// ★ A4:把"取证基线版本 vN + 指纹"写进每条用例的 RawData.
    /// 为什么:基线会随站点改版更新(v1→v2…),报告里说"断言不成立"时,
    ///   必须先能回答"这条断言是按哪一版实机文案写的" —— 否则无法判断是用例过期还是产品退化.
    /// </summary>
    private void StampEvidenceVersion(TestCase testCase)
    {
        try
        {
            var baseline = CurrentEvidenceBaseline();
            if (baseline == null || baseline.IsEmpty) return;

            string ver = $"v{(baseline.Version > 0 ? baseline.Version : 1)}";
            foreach (var item in testCase.TestCaseItemList)
            {
                item.RawData["取证基线版本"] = ver;
                item.RawData["取证基线指纹"] = baseline.Hash ?? "";
                item.RawData["取证基线页面数"] = baseline.Pages.Count.ToString();
            }

            _logService.AddLog("GenerateService",
                $"[取证基线] 用例已绑定 {ver}（指纹 {baseline.Hash}，{baseline.Pages.Count} 页）", "notice");
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"绑定取证基线版本失败（忽略）: {ex.Message}", "warning");
        }
    }

    /// <summary>读取当前生效的取证基线对象(没有则 null);目录顺序与 <see cref="LoadEvidenceBaseline"/> 一致.</summary>
    private SutEvidenceBaseline? CurrentEvidenceBaseline()
    {
        var p = _appContext?.CurrentProductModel;
        var v = _appContext?.CurrentVersionModel;

        var candidates = new List<string>();
        if (p != null && v != null)
        {
            try
            {
                var dir = _storageService.GetFolder(p.ProductName, v.VersionNumber, FolderCategory.TestScripts);
                candidates.Add(Path.Combine(dir, "evidence", "baseline.json"));
            }
            catch { }
        }
        try
        {
            candidates.Add(Path.Combine(_storageService.WorkspaceRoot ?? "", "evidence", "baseline.json"));
        }
        catch { }

        var file = candidates.FirstOrDefault(f => !string.IsNullOrEmpty(f) && File.Exists(f));
        if (file == null) return null;

        var baseline = JsonConvert.DeserializeObject<SutEvidenceBaseline>(File.ReadAllText(file));
        return baseline == null || baseline.IsEmpty ? null : baseline;
    }

    private string LoadEvidenceBaseline()
    {
        try
        {
            var p = _appContext?.CurrentProductModel;
            var v = _appContext?.CurrentVersionModel;
            if (p == null || v == null) return new SutEvidenceBaseline().ToPromptBlock();

            // 优先项目级(&lt;产品&gt;/&lt;版本&gt;/evidence),回退工作区级(站点级,用户配置旁)
            var candidates = new List<string>();
            try
            {
                var dir = _storageService.GetFolder(p.ProductName, v.VersionNumber, FolderCategory.TestScripts);
                candidates.Add(Path.Combine(dir, "evidence", "baseline.json"));
            }
            catch { }
            try
            {
                candidates.Add(Path.Combine(_storageService.WorkspaceRoot ?? "", "evidence", "baseline.json"));
            }
            catch { }

            var file = candidates.FirstOrDefault(f => !string.IsNullOrEmpty(f) && File.Exists(f));
            if (file == null) return new SutEvidenceBaseline().ToPromptBlock();

            var baseline = JsonConvert.DeserializeObject<SutEvidenceBaseline>(File.ReadAllText(file));
            if (baseline == null || baseline.IsEmpty) return new SutEvidenceBaseline().ToPromptBlock();

            return baseline.ToPromptBlock();
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"读取实机取证基线失败（按未取证处理）: {ex.Message}", "warning");
            return new SutEvidenceBaseline().ToPromptBlock();
        }
    }

    private static string BuildToolListDescription() => $$"""
    ## 可用自动化工具（步骤中必须从以下工具中选择）

    | 工具名 | 说明 | 常用参数 |
    |--------|------|---------|
    | detect_page_structure | 检测页面结构（首步必做，可发现 iframe） | （无参数） |
    | list_frames | 列出页面所有 iframe | （无参数） |
    | switch_to_iframe | 切换到 iframe 内容区 | index=0 或 selector=#id |
    | switch_to_frame_by_url | 按 URL 片段切换 iframe | url=片段 |
    | switch_to_main_frame | 切换回主页面（操作菜单前） | （无参数） |
    | quick_navigate | 按菜单名导航（自动进入内容区 iframe） | menuName= |
    | navigate | 导航到 URL | url= |
    | wait_for_navigation | 等待跳转到指定 URL | url= |
    | click_by_text | 按文字点击按钮或链接 | text=按钮文字 |
    | click | CSS 选择器点击 | selector=.class |
    | force_click | 强制点击（跳过可见性检查） | selector= |
    | js_click | JS 方式点击 | selector= 或 text= |
    | double_click | 双击 | selector= |
    | check | 勾选复选框 | selector= |
    | uncheck | 取消勾选复选框 | selector= |
    | type | 向输入框填写内容 | selector=.el-input__inner, text=内容 |
    | clear | 清空输入框 | selector= |
    | press_key | 按下按键 | key=Enter |
    | select_option | 下拉框选择 | selector=, value= 或 label= |
    | hover | 鼠标悬停 | selector= |
    | scroll_into_view | 滚动到元素 | selector= |
    | wait_for_modal | 等待弹窗出现 | title=弹窗标题 |
    | wait_for_load_state | 等待页面加载 | state=networkidle |
    | wait_for_selector | 等待元素出现 | selector=.class, state=visible |
    | wait_for_timeout | 固定等待 | timeout=毫秒 |
    | get_text | 获取元素文本（用于断言） | selector=.el-table__body |
    | get_attribute | 获取元素属性 | selector=, attribute=value |
    | set_input_files | 上传文件 | selector=, path= |
    | assert | 断言验证 | selector=, type=contains, expected=期望值 |
    | screenshot | 截图 | path=（可选） |
    | export_file | 下载导出 | text= |
    | evaluate | 执行 JS | expression=JS代码 |
    | protocol_call | 读写工业协议（现场设备/PLC，与页面步骤混排在同一用例里） | protocol=, operation=，其余参数见下方协议目录 |

    ## protocol_call（工业协议步骤）
    控制键：protocol（协议键）、operation（操作键）、connection（连接名，留空用协议默认；同一用例内同名复用一条链路）、
    timeoutMs、output（把读到的主值存进变量，后续步骤可用 ${变量} 取）。
    其余键一律按所选协议/操作的参数表原样透传；没填的参数走协议默认，不要自己发明键名。
    读到的工程值同时在 __last_protocol_decoded__，原始序列在 __last_protocol_values__。

    协议目录（由注册表自动生成，加协议无需改这里）：
    {{ProtocolRegistry.CatalogForPrompt()}}

    ## iframe 操作纪律
    1. 每个用例第一步先用 detect_page_structure 探测页面（会列出所有 iframe）。
    2. 操作菜单/主页面元素前必须 switch_to_main_frame；操作内容区元素前 switch_to_iframe。
    3. 用例结束前如切换过 iframe，最后一步应 switch_to_main_frame 复位。
    """;


    /// <summary>
    /// 从 TestCase.Name 中提取被测功能名,格式: ProductName_Version_功能名_日期
    /// 取第三段作为 TestedMethod,兜底返回完整 Name.
    /// </summary>
    private static string ExtractTestedMethod(TestCase testCase)
    {
        // Name 示例: "MyApp_1.0_测试用例_250101_1200"
        var parts = testCase.Name.Split('_');
        return parts.Length >= 3 ? parts[2] : testCase.Name;
    }

    // 测试用例
    public async Task<GenerationResult> GenerateTestCase(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {

        var p = productModel.ProductName;

        var v = VersionOf(productModel);

        var url = _storageService.ConfigModel.UserConfig.Url;


        var testCaseTemplate = context.TestCaseTemplate;

        // ★ 2026-11-04:模板可选(不选走内置列名),只有测试方案是硬前置
        // ★ 2026-11-22：`== null` 形同虚设（Selection.TestPlan 默认是空对象）⇒ 改用 IsEmpty
        if (context.TestPlan is null || context.TestPlan.IsEmpty)
        {
            _logService.AddLog("GenerateService", "未选择测试方案", "error");

            return new GenerationResult
            {
                IsSuccess = false,
                Message = "未选择测试方案：请先在页面上选中一份测试方案（或先让 Agent 生成一份）",
            };
        }

        string testPlan = CombineTestPlans(context.TestPlan);

        string jsonResult = "";

        string columnNames = "";

        try
        {
            _logService.AddLog("GenerateService", "第一步：匹配模板，10%");

            var combineDSDContent = CombinedDocuments(context.DSDocuments, "设计文档");


            // 模板可选:没选就用内置列名(与 TestCaseItem.FromRawData 同一契约)
            columnNames = ResolveCaseColumnNames(testCaseTemplate);


            string toolList = BuildToolListDescription();

            string prompt = _promptService.GetPrompt("generation", "CASE")
                    .Replace("{{Type}}", "全量")
                    .Replace("{{url}}", url)
                    .Replace("{{Content}}", testPlan)
                    .Replace("{{ColumnNames}}", columnNames)
                    .Replace("{{ToolList}}", toolList)
                    // ★ 注入实机取证基线:断言只能用真实文案,避免"照文档写断言"大面积失真
                    .Replace("{{EvidenceBaseline}}", LoadEvidenceBaseline());

            // ★ 2026-11-22：给"规模约束"，而不是改产品提示词文件。
            //   非 GLM 单次输出上限 8192 token，一份中等方案的用例 JSON 很容易超
            //   （实测 14,394 字被截在第 14 条中间）—— 与其给一堆半截 JSON，
            //   不如少给几条完整可执行的；被截断时上层会明确告知"覆盖可能不全"。
            prompt += "\n\n【输出规模约束（必须遵守）】\n"
                      + "- 最多输出 12 条用例：按测试重点挑优先级最高的，宁少勿滥。\n"
                      + "- 每条用例的 steps 不超过 5 步；每步的说明不超过 40 字，不要复述需求原文。\n"
                      + "- 只输出 JSON 数组本身，不要额外说明文字。\n";

            _logService.AddLog("GenerateService", "第二步：AI 生成，30%");

            // 用例是 JSON 结构任务:先做 JSON 校验再进评分闸门,避免"高分但解析失败"
            var caseGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "CASE",
                Title = "测试用例",
                Prompt = prompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateCaseRows,
                CancellationToken = ct,
            });

            if (!caseGen.IsSuccess)
                return caseGen;

            jsonResult = caseGen.Message;

            // 关键:在清理前记录原始数据,方便排查
            _logService.AddLog("GenerateService", $"AI原始输出前50位: {(jsonResult.Length > 50 ? jsonResult.Substring(0, 50) : jsonResult)}", "info");

            var (rows, truncated) = ParseCaseRows(jsonResult);

            if (rows.Count == 0)
            {
                _logService.AddLog("GenerateService", "AI 返回数据为空或无法解析", "error");
                return new GenerationResult { IsSuccess = false, Message = "AI 返回数据为空或无法解析（不是合法 JSON 数组）" };
            }

            if (truncated)
            {
                _logService.AddLog("GenerateService",
                    $"[测试用例] 输出被截断：仅保留前 {rows.Count} 条完整用例（尾部不完整部分已丢弃）。"
                    + "根因是单次输出上限，不是模型不知道怎么生成 —— 想补齐请分批生成或调大模型输出上限。", "warning");
            }

            _logService.AddLog("GenerateService", "第三步：整理数据，60%");

            // ── 构建 TestCase(steps 数组 → 结构化步骤,不再做任何工具推断) ──
            var testCase = BuildTestCase(rows, productModel, testCaseTemplate?.Id, context.TestPlan.Id, $"{p}_{v}_测试用例");

            // ── 净化(剥登录块/清洗噪声)并重算文本派生列 ──
            SanitizeTestCase(testCase, "全量用例生成");

            // ── 落库前结构闸门:不可执行的用例一律不写盘 ──
            if (!CommitIfExecutable(testCase, "全量用例生成", out var blocked))
                return blocked!;

            string testedMethod = ExtractTestedMethod(testCase);
            _testCaseTracker.Track(testCase.Id, testCase.Name, testedMethod);

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            _logService.AddLog("TestCaseView",
                $"生成成功: {testCase.Name}，{rows.Count} 条", "success");

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "生成测试用例成功", NotificationType.Success);
            });

            return new GenerationResult
            {
                IsSuccess = true,
                // ★ 截断必须在**工具返回**里说清：只说"生成成功"，用户会以为方案里的点都覆盖到了
                Message = truncated
                    ? $"生成成功（⚠ 输出被截断，仅保留前 {rows.Count} 条完整用例，尾部丢弃）"
                    : "生成成功",
                Summary = $"已生成 JSON 用例库，包含 {testCase.TestCaseItemList.Count} 条测试项，已完成结构化步骤同步。"
                          + (truncated
                              ? $" ⚠ 本次模型输出达到单次上限（{AiModelLimits.DefaultMaxOutputTokens} token）被截断，"
                                + "只保存了截断前的完整用例；覆盖可能不全，建议分批生成补齐。"
                              : ""),
                FilePath = testCase.FilePath,
                FileName = testCase.Name
            };
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"生成失败: {ex.Message}", "error");

            _logService.AddLog("GenerateService", $"AI原始输出{jsonResult}", "error");

            return new GenerationResult { IsSuccess = false, Message = ex.Message };
        }
    }

    // 冒烟测试用例
    public async Task<GenerationResult> GenerateSmokeTestCase(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {

        var url = _storageService.ConfigModel.UserConfig.Url;

        var testCaseTemplate = context.TestCaseTemplate;

        // ★ 2026-11-04:模板可选,只有设计文档是硬前置
        if (context.DSDocuments == null || !context.DSDocuments.Any())
        {
            _logService.AddLog("GenerateService", "未选择设计文档", "warning");

            return new GenerationResult { IsSuccess = false, Message = "未选择设计文档" };
        }
        string columnNames = "";
        try
        {
            var combineDSDContent = CombinedDocuments(context.DSDocuments, "设计文档");


            // 模板可选:没选就用内置列名(与 TestCaseItem.FromRawData 同一契约)
            columnNames = ResolveCaseColumnNames(testCaseTemplate);

            string toolList = BuildToolListDescription();

            string prompt = _promptService.GetPrompt("generation", "CASE")
                    .Replace("{{Type}}", "冒烟")
                    .Replace("{{url}}", url)
                    .Replace("{{EvidenceBaseline}}", LoadEvidenceBaseline())
                    .Replace("{{Content}}", combineDSDContent)
                    .Replace("{{ColumnNames}}", columnNames)
                    .Replace("{{ToolList}}", toolList);

            var smokeGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "SMOKE",
                Title = "冒烟测试用例",
                Prompt = prompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateCaseRows,
                CancellationToken = ct,
            });

            if (!smokeGen.IsSuccess)
                return smokeGen;

            string jsonResult = smokeGen.Message;
            string cleanJson = _docService.CleanJsonResponse(jsonResult);

            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(cleanJson);
            if (rows == null || !rows.Any())
            {
                _logService.AddLog("GenerateService", "AI 返回数据为空", "error");
                return new GenerationResult { IsSuccess = false, Message = "AI 返回数据为空" };
            }

            var p = productModel.ProductName;
            var v = VersionOf(productModel);

            var testCase = BuildTestCase(rows, productModel, testCaseTemplate?.Id, "", $"{p}_{v}_冒烟用例");

            // ── 净化(剥登录块/清洗噪声)并重算文本派生列 ──
            SanitizeTestCase(testCase, "冒烟用例生成");

            // ── 落库前结构闸门:不可执行的用例一律不写盘 ──
            if (!CommitIfExecutable(testCase, "冒烟用例生成", out var blocked))
                return blocked!;

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            _logService.AddLog("GenerateService",
                $"冒烟用例生成成功: {testCase.Name}", "success");

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "冒烟测试用例生成成功", NotificationType.Success);
            });


            return new GenerationResult
            {
                IsSuccess = true,
                Message = "冒烟测试用例生成成功",
                Summary = $"已生成冒烟测试用例，包含 {testCase.TestCaseItemList.Count} 条测试项。",
                FilePath = testCase.FilePath,
                FileName = testCase.Name
            };
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"冒烟用例生成失败: {ex.Message}", "error");
            return new GenerationResult { IsSuccess = false, Message = $"冒烟用例生成失败: {ex.Message}" };
        }
    }

    // 从录制步骤生成测试用例
    public async Task<TestCase?> GenerateFromCodegenStepsAsync(
        List<ToolCallStep> steps,
        TestCaseTemplate? testCaseTemplate,
        TestPlan? plan,
        string caseName,
        CancellationToken ct = default)
    {
        // ★ 2026-11-04:模板可选.旧实现要求 template 非空,录制页没选模板时直接 return null,
        //   用户点"生成"看到的是"什么也没发生".
        if (!steps.Any()) return null;

        var productModel = _appContext.CurrentProductModel;
        string columnNames = "";
        try
        {
            string stepsText = string.Join("\n", steps.Select((s, i) =>
                $"{i + 1}. [{s.ToolName}] {s.Comment} " +
                $"参数:{JsonConvert.SerializeObject(s.Args)}"));


            // 模板可选:没选就用内置列名(与 TestCaseItem.FromRawData 同一契约)
            columnNames = ResolveCaseColumnNames(testCaseTemplate);


            string toolList = BuildToolListDescription();
            string planContent = plan?.Content ?? "（未选择测试方案，根据录制步骤推断）";

            string prompt = $$"""
                            你是专业测试专家，根据录制步骤和测试方案生成规范测试用例。

                            ## 测试方案
                            {{planContent}}

                            ## 录制的自动化操作步骤
                            {{stepsText}}

                            ## 可用工具
                            {{toolList}}

                            ## 铁律（违反即返工）
                            - 登录由测试框架统一负责（用例执行前框架已完成登录），严禁生成任何登录相关步骤：导航到登录页、输入账号/密码、点击登录按钮、等待或验证登录成功；「预置条件」统一写「框架已完成登录」。
                            - 输入框定位一律用 placeholder: 前缀（如 placeholder:请输入标签点），严禁用 click_by_text 点击 placeholder 文本（「请输入…」不是可见文本，点击必败）。
                            - 步骤描述格式：N. [工具名|tool=工具名 args=参数JSON] 操作描述。

                            ## 输出要求
                            1. 必须输出标准 JSON 对象数组格式。
                            2. 每个对象必须包含以下 Key：{{columnNames}}。
                            3. 必须输出对象数组（即 [{...}]）。
                            4. 步骤描述格式：N. [工具名|tool=工具名 args=参数] 操作描述
                            5. 每个对象还必须输出 "asserts" 数组（1~3 条），写清"这些动作做完后结果应该是什么"，用来判定成败：
                               - afterStep：断言插在第几个录制步骤之后（从 1 开始，对应上面「录制的自动化操作步骤」编号）；0 = 放在最后。
                               - args.selector 只能取录制步骤参数里真实出现的选择器；录制里没有依据时用页面必然存在的真实文案做 text 断言，禁止编造。
                               - type 只能是 text / not_contains / equals / count / number / regex / visible / not_visible / exists / not_exists / value。
                               - expected 必须可判定（真实文案、数字、正则），禁止「页面正常」「显示正确」这类描述。
                            6. [JSON 结构示例]：
                            [
                              {
                                "功能模块": "采集配置",
                                "正常/异常": "正常",
                                "用例编号": "TC_001",
                                "用例名称": "进入采集配置并查询标签点",
                                "用例级别": "P1",
                                "预置条件": "框架已完成登录，当前在系统首页",
                                "步骤描述": "1. [click_by_text|tool=click_by_text args={\"text\":\"采集配置\"}] 点击左侧菜单「采集配置」\n2. [type|tool=type args={\"selector\":\"placeholder:请输入标签点\",\"text\":\"C.D.TAG1\"}] 在标签点输入框输入 C.D.TAG1\n3. [click_by_text|tool=click_by_text args={\"text\":\"查询\"}] 点击「查询」按钮\n4. [assert|tool=assert args={\"selector\":\".el-pagination__total\",\"type\":\"visible\",\"expected\":\"true\"}] 验证查询结果分页已渲染",
                                "预期输出": "查询结果正常渲染，分页总数可见",
                                "asserts": [
                                  {
                                    "afterStep": 2,
                                    "action": "断言标签点输入框的值是 C.D.TAG1",
                                    "args": {"selector": "placeholder:请输入标签点", "type": "value", "expected": "C.D.TAG1"}
                                  },
                                  {
                                    "afterStep": 3,
                                    "action": "断言分页总数已渲染",
                                    "args": {"selector": ".el-pagination__total", "type": "visible", "expected": "true"}
                                  }
                                ]
                              }
                            ]
                            7. 严格返回 JSON，不要任何解释文字。
                            """;

            var codegenCaseGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "CASE",
                Title = "录制步骤转用例",
                Prompt = prompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateJsonArray,
                CancellationToken = ct,
            });

            if (!codegenCaseGen.IsSuccess)
                return null;

            string jsonResult = codegenCaseGen.Message;

            string cleanJson = _docService.CleanJsonResponse(jsonResult);

            List<Dictionary<string, object>> rows = new();

            try
            {
                // 尝试方式 1：标准对象数组 [{ "列1": "值1" }, ...]
                rows = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(cleanJson);
            }
            catch
            {
                // 尝试方式 2：如果失败，尝试解析为二维数组 [[ "值1", "值2" ], ...]
                var arrayRows = JsonConvert.DeserializeObject<List<List<object>>>(cleanJson);
                if (arrayRows != null)
                {
                    foreach (var arrayRow in arrayRows)
                    {
                        var dict = new Dictionary<string, object>();
                        // 根据 template 中的列名顺序进行手动映射
                        for (int i = 0; i < testCaseTemplate.ColumnNames.Count && i < arrayRow.Count; i++)
                        {
                            string key = testCaseTemplate.ColumnNames[i];
                            dict[key] = arrayRow[i];
                        }
                        rows.Add(dict);
                    }
                }
            }


            if (rows == null || !rows.Any()) return null;

            // ★ 断言步骤：录制只记录"做了什么"，不记录"结果应该是什么"。
            //   让 AI 基于录制动作 + 测试方案产出可判定的后置断言；拿不到就如实留空
            //   （执行时显示「未声明预期」），绝不再伪造统一的「步骤执行成功」。
            var rowAssertions = rows.Select(TakeAssertionSteps).ToList();

            var testCase = BuildTestCase(rows, productModel, testCaseTemplate?.Id, plan.Id, caseName);

            // 用实际录制步骤覆盖 AI 生成的动作步骤（录制链自带工具名/参数，是确定性真源），
            // 但 AI 的断言步骤要保留 —— 它们才是"结果对不对"的判据。
            int insertedAssertions = 0;
            for (int rowIndex = 0; rowIndex < testCase.TestCaseItemList.Count; rowIndex++)
            {
                var item = testCase.TestCaseItemList[rowIndex];
                item.TestCaseSteps.Clear();
                int num = 0;
                foreach (var s in steps)
                {
                    item.TestCaseSteps.Add(new TestCaseStep
                    {
                        StepNumber = ++num,
                        StepAction = string.IsNullOrEmpty(s.Comment) ? s.ToolName : s.Comment,
                        Status = TestStepStatus.NotRun,
                        ExpectedResult = s.ToExpectedResult(),
                        ToolName = s.ToolName,
                        ToolArgs = s.Args?.Any() == true
                            ? JsonConvert.SerializeObject(s.Args) : "{}",
                        // ★ 2026-10-29：录制链的帧归属随步骤落盘（步骤自带上下文）
                        Frame = string.IsNullOrWhiteSpace(s.Frame) ? null : s.Frame,
                        IsFromCodegen = true,
                        Source = StepSource.Codegen,
                        ExecutionMode = StepExecutionMode.Auto,
                        AllowAiFallback = false,
                        MaxRetries = 3,
                        TimeoutMs = 10000,
                        ActualResult = ""
                    });
                }

                var asserts = rowIndex < rowAssertions.Count ? rowAssertions[rowIndex] : new();
                insertedAssertions += MergeAssertionSteps(item, asserts);
            }

            if (insertedAssertions == 0)
            {
                _logService.AddLog("GenerateService",
                    "[录制生成用例] AI 未给出可判定的断言：本次执行只能证明操作能完成，无法验证结果正确。"
                    + "建议在用例里补 assert 步骤后重跑。", "warning");
            }

            // 净化（剥登录块/清洗噪声）并重算派生列
            SanitizeTestCase(testCase, "录制生成用例");

            // 落库前结构闸门（录制步骤理应全部带工具，缺了说明录制链本身坏了）
            var codegenIssues = testCase.ValidateStructure();
            if (codegenIssues.Count > 0)
            {
                _logService.AddLog("GenerateService",
                    $"[录制生成用例] 结构不合格，已拒绝入库（{codegenIssues.Count} 处）：\n- "
                    + string.Join("\n- ", codegenIssues.Take(5)), "error");
                return null;
            }

            _storageService.SaveTestCase(testCase);

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            _ea.Notify("GenerateService", $"录制生成测试用例成功: {caseName}", NotificationType.Success);

            _logService.AddLog("GenerateService", $"录制生成测试用例成功: {caseName}", "success");

            return testCase;
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"生成测试用例失败: {ex.Message}", "error");
            return null;
        }
    }

    // 追加录制步骤到已有用例
    public async Task<bool> AppendCodegenStepsAsync(
        TestCase existingCase,
        List<ToolCallStep> newSteps,
        CancellationToken ct = default)
    {
        if (existingCase == null || !newSteps.Any()) return false;

        try
        {
            // 步骤随 testCaseSteps 一起反序列化（单一真源），不再从文本重建。
            // 空步骤 = 旧格式/坏数据：往里追加只会得到一条"半截用例"，直接拒绝。
            if (existingCase.TestCaseItemList.Any(i => !i.TestCaseSteps.Any()))
            {
                _logService.AddLog("GenerateService",
                    $"用例「{existingCase.Name}」没有结构化步骤（旧格式或已损坏），"
                    + "无法追加录制步骤，请重新生成该用例", "error");
                return false;
            }

            // 追加到每个 item（通常只有一个）
            foreach (var item in existingCase.TestCaseItemList)
            {
                int baseNum = item.TestCaseSteps.Count;
                foreach (var s in newSteps)
                {
                    item.TestCaseSteps.Add(new TestCaseStep
                    {
                        StepNumber = ++baseNum,
                        StepAction = string.IsNullOrEmpty(s.Comment) ? s.ToolName : s.Comment,
                        Status = TestStepStatus.NotRun,
                        ExpectedResult = s.ToExpectedResult(),
                        ToolName = s.ToolName,
                        ToolArgs = s.Args?.Any() == true
                            ? JsonConvert.SerializeObject(s.Args) : "{}",
                        // ★ 2026-10-29：录制链的帧归属随步骤落盘（步骤自带上下文）
                        Frame = string.IsNullOrWhiteSpace(s.Frame) ? null : s.Frame,
                        IsFromCodegen = true,
                        Source = StepSource.Codegen,
                        ExecutionMode = StepExecutionMode.Auto,
                        AllowAiFallback = false,
                        MaxRetries = 3,
                        TimeoutMs = 15000,
                        ActualResult = "",
                    });
                }

                // 重新编号
                for (int i = 0; i < item.TestCaseSteps.Count; i++)
                    item.TestCaseSteps[i].StepNumber = i + 1;
            }

            // 净化（剥登录块/清洗噪声）并四路同步回 RawData
            SanitizeTestCase(existingCase, "追加录制步骤");

            _storageService.SaveTestCase(existingCase);

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            int total = existingCase.TestCaseItemList
                .Sum(i => i.TestCaseSteps.Count);

            _logService.AddLog("GenerateService",
                $"追加 {newSteps.Count} 步，当前共 {total} 步", "success");

            return true;
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"追加失败: {ex.Message}", "error");
            return false;
        }
    }

    /// <summary>
    /// 生成链统一净化（2026-10-16 规则，登录收归框架 + 步骤噪声清洗）：
    /// ① 剥离用例开头的登录块（导航登录页/输账号密码/点登录/等待验证登录）；
    /// ② 清洗 click_by_text 点 placeholder（三策略必败）、同 selector 连续 type 残留；
    /// ③ 按唯一真源重算派生列（SyncStepsToTestCaseList：TestCaseSteps → 步骤描述/预期输出）。
    /// 全登录块用例（如纯登录参考用例）保留步骤——剥空会让用例变成空壳；
    /// 执行链对已登录会话会自动跳过这些步骤。
    /// </summary>
    private void SanitizeTestCase(TestCase testCase, string stage)
    {
        int stripped = 0, cleaned = 0, pureLogin = 0;
        foreach (var item in testCase.TestCaseItemList)
        {
            int end = TestCase.CalcLoginBlockEnd(item);
            if (end > 0 && end >= item.TestCaseSteps.Count)
            {
                pureLogin++;
                continue;
            }
            stripped += TestCase.StripLoginBlock(item);
            cleaned += TestCase.CleanCodegenSteps(item);
        }

        // ★ A4：把"这条用例基于哪一版实机取证基线"钉在产物里（可回溯）
        StampEvidenceVersion(testCase);

        // 保存前的唯一对齐点（单向：步骤 → 派生文本列）
        testCase.SyncStepsToTestCaseList();

        if (pureLogin > 0)
            _logService.AddLog("GenerateService",
                $"[{stage}] {pureLogin} 个用例为纯登录流程，保留作参考（框架已登录时执行链自动跳过）", "warning");
        if (stripped > 0 || cleaned > 0)
            _logService.AddLog("GenerateService",
                $"[{stage}] 已剥离登录块 {stripped} 步、清洗噪声步骤 {cleaned} 步（登录由框架负责）", "notice");
    }

    /// <summary>
    /// 落库前的最后一道闸门：结构不可执行的用例**不写盘**，把原因原样返回给上层。
    ///
    /// 为什么必须拦在落库前：历史问题是"跑不通的用例照样进用例库"——
    /// 生成时靠正则猜工具、猜不到就留空，执行时再由 AI 自愈硬啃，
    /// 于是用例库越攒越脏、跑批越跑越慢、结果还不可复现。
    /// 现在不猜也不兜：结构不合格 = 生成失败，让用户看到真实原因。
    /// </summary>
    private bool CommitIfExecutable(TestCase testCase, string stage, out GenerationResult? failure)
    {
        failure = null;

        var issues = testCase.ValidateStructure();
        if (issues.Count == 0)
        {
            _storageService.SaveTestCase(testCase);
            return true;
        }

        string detail = string.Join("\n- ", issues.Take(8)) +
                        (issues.Count > 8 ? $"\n…共 {issues.Count} 处问题" : "");

        _logService.AddLog("GenerateService",
            $"[{stage}] 生成结果不可执行，已拒绝写入用例库：\n- {detail}", "error");

        failure = new GenerationResult
        {
            IsSuccess = false,
            Message = $"生成的用例不可执行，已拒绝入库（{issues.Count} 处问题）：\n- {detail}"
        };
        return false;
    }

    // ═══════════════════════════════════════════════════════════════════
    // 生成链：LLM 输出的 steps 数组 → TestCaseStep（**唯一**执行来源）
    //
    // 2026-10-29 治本改造，删掉了旧的 `EnrichStepsIfNeeded` / `InferTool`。
    // 那个 InferTool 用十几个正则从中文步骤描述里**猜**工具名和参数，后果实测为：
    //   ① 猜不到 → 产出 ToolName 为空的步骤（产品用例库 465 步里 49 步 = 10.5%，
    //      且这 49 步的 Source 全是 Unknown，与 AiGenerate 400 步 / Codegen 16 步
    //      的"零缺失"形成对照 —— 证明病灶就在这条"文本 → 步骤"的猜测通道）；
    //   ② 猜错 → selector / text 参数必然不对，执行时只能靠 AI 自愈兜，每步最多 3 轮 LLM；
    //   ③ 同一条用例每次跑都可能走出不同路径 ⇒ 结果不可复现，报告不可信。
    //
    // 现在的契约：**生成时就产出结构化步骤**（见 generation.md「结构化步骤规范」），
    // 缺工具/缺参数直接打回重生成（最多 2 次 LLM，而不是执行期每步 3 轮自愈），
    // 绝不在执行前补猜。
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>可用工具白名单：校验期用它把"AI 编造的工具名"挡在落库之前。</summary>
    private static readonly HashSet<string> KnownTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "navigate","quick_navigate","click","force_click","js_click","click_by_text","double_click",
        "type","fill","clear","press_key","check","uncheck","hover","select_option",
        "wait_for_selector","wait_for_load_state","wait_for_timeout","wait_for_modal","wait_for_navigation",
        "get_text","get_attribute","scroll_into_view","evaluate","screenshot","set_input_files",
        "assert","export_file","detect_page_structure","list_frames",
        "switch_to_iframe","switch_to_main_frame","switch_to_frame_by_url",
        "protocol_call"
    };

    // 公共：从 rows 构建 TestCase
    /// <summary>
    /// 用例 JSON 的默认列名（2026-11-04，模板可选）。
    ///
    /// <para>它们不是随便起的：<see cref="TestCaseItem.FromRawData"/> 按「用例编号 / 用例名称」取值，
    /// Excel 导出按同一批列名输出。模板只是"把这批列名告诉模型"的载体，没选模板时用这套内置值，
    /// 行为与选模板完全一致。</para>
    /// </summary>
    internal static readonly string[] DefaultCaseColumnNames =
    [
        "序号", "用例编号", "用例名称", "功能模块", "用例级别", "正常/异常", "预置条件", "步骤描述", "预期输出",
    ];

    /// <summary>
    /// 解析本次生成要用的列名：选了模板就用它的 Excel 表头，没选（或读失败）就用内置列名。
    /// 三处生成入口（全量 / 冒烟 / 录制）共用，避免"某个入口忘了兜底"。
    /// </summary>
    private string ResolveCaseColumnNames(TestCaseTemplate? template)
    {
        try
        {
            if (template != null)
            {
                if (template.ColumnNames.Count > 0)
                    return string.Join(", ", template.ColumnNames);

                if (!string.IsNullOrWhiteSpace(template.FilePath) && File.Exists(template.FilePath))
                {
                    var imported = _docService.ImportTestCaseTemplateExcel(template.FilePath);
                    if (imported?.ColumnNames.Count > 0)
                        return string.Join(", ", imported.ColumnNames);
                }
            }
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService",
                $"读取用例模板表头失败，改用内置列名：{ex.Message}", "warning");
        }

        return string.Join(", ", DefaultCaseColumnNames);
    }

    private TestCase BuildTestCase(
        List<Dictionary<string, object>> rows,
        ProductModel? productModel,
        string? templateId,
        string? testPlanId,
        string caseName)
    {

        string p = productModel?.ProductName;

        string v = productModel?.ActiveVersionModel?.VersionNumber;

        var id = Guid.NewGuid().ToString();
        var path = _storageService.GetFolder(p, v, FolderCategory.TestCases);
        var filePath = Path.Combine(path, $"{id}.json");

        // 使用本地变量，避免 null 访问
        var testCase = new TestCase
        {
            Id = id,
            Name = $"{caseName}_{DateTime.Now:yyMMdd_HHmm}",
            Description = $"{caseName} 的测试用例，包含 {rows.Count} 条",
            IsReview = false,
            FilePath = filePath,
            ProductName = p,
            Version = v,
            TestCaseTemplateId = templateId,
            TestPlanId = testPlanId,
            ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            LastModifiedDate = DateTime.Now,
            CreateBy = "AI"

        };

        foreach (var row in rows)
        {
            // ★ steps 先摘出来（TakeSteps 会把它从行里 Remove），
            //   再交给 FromRawData —— 否则 steps 会跟着 RawData 一起落盘，
            //   又变成 TestCaseSteps 之外的第二份真源，正是本次要消灭的东西。
            var steps = TakeSteps(row);

            var item = TestCaseItem.FromRawData(row);
            foreach (var s in steps) item.TestCaseSteps.Add(s);

            testCase.TestCaseItemList.Add(item);
        }

        return testCase;
    }

    /// <summary>
    /// 从 AI 返回的一行里取走 <c>steps</c> 数组并转成 <see cref="TestCaseStep"/>。
    /// 兼容三种形态：<see cref="JArray"/>、<c>List&lt;object&gt;</c>、JSON 字符串；
    /// 兼容字段别名（action/tool/args/expected 与中文键），避免因为一个键名拼错就整批失败。
    /// </summary>
    // internal：测试程序集（Test）直接验证「LLM steps 数组 → TestCaseStep」的字段映射
    internal static List<TestCaseStep> TakeSteps(Dictionary<string, object> row)
    {
        var result = new List<TestCaseStep>();
        if (row == null || row.Count == 0) return result;

        var key = row.Keys.FirstOrDefault(k =>
            string.Equals(k, "steps", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(k, "步骤", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(k, "结构化步骤", StringComparison.OrdinalIgnoreCase));
        if (key == null) return result;

        object? raw = row[key];
        row.Remove(key);            // ★ 摘掉：不进 RawData，不落盘

        JArray? arr = raw switch
        {
            JArray ja => ja,
            List<object> list => new JArray(list),
            string s when !string.IsNullOrWhiteSpace(s) => TryParseJArray(s),
            _ => null
        };
        if (arr == null) return result;

        int num = 0;
        foreach (var tok in arr)
        {
            if (tok is not JObject o) continue;

            string action = Pick(o, "action", "step", "description", "动作", "步骤", "步骤描述");
            string tool = Pick(o, "tool", "toolName", "工具", "工具名");
            string expect = Pick(o, "expected", "expect", "expectedResult", "预期", "预期结果", "预期输出");

            // ★ 2026-10-29：可选的帧归属（LLM 若知道"这一步在菜单层还是功能页"就照实写）。
            //   空 = 沿用上一步，执行器退回旧启发式 + 工具级兜底。不强制，避免为了填它编造。
            string frame = Pick(o, "frame", "帧", "上下文").Trim();

            // 空对象（LLM 偶尔多吐一个 {}）不算步骤
            if (string.IsNullOrWhiteSpace(action) && string.IsNullOrWhiteSpace(tool)) continue;

            result.Add(new TestCaseStep
            {
                StepNumber = ++num,
                StepAction = action,
                ToolName = tool,
                ToolArgs = PickArgs(o),
                Frame = string.IsNullOrWhiteSpace(frame) ? null : frame,
                ExpectedResult = expect,
                Status = TestStepStatus.NotRun,
                Source = StepSource.AiGenerate,
                AllowAiFallback = false,        // 确定性优先：失败即失败，如实上报
                MaxRetries = 3,
                TimeoutMs = 10000
            });
        }

        return result;
    }

    private static JArray? TryParseJArray(string s)
    {
        try { return JToken.Parse(s) as JArray; } catch { return null; }
    }

    /// <summary>按候选键名取字符串值（大小写不敏感，忽略 null/空白）。</summary>
    private static string Pick(JObject o, params string[] names)
    {
        foreach (var n in names)
        {
            var p = o.Properties().FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
            if (p?.Value == null || p.Value.Type == JTokenType.Null) continue;

            string s = p.Value.Type == JTokenType.String
                ? p.Value.Value<string>() ?? ""
                : p.Value.ToString(Newtonsoft.Json.Formatting.None);

            if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
        }
        return "";
    }

    /// <summary>取 args：对象序列化成紧凑 JSON，字符串原样返回（合法性交给校验器）。</summary>
    private static string PickArgs(JObject o)
    {
        foreach (var n in new[] { "args", "arguments", "参数" })
        {
            var p = o.Properties().FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
            if (p?.Value == null || p.Value.Type == JTokenType.Null) continue;

            if (p.Value is JObject jo) return jo.ToString(Newtonsoft.Json.Formatting.None);

            string s = p.Value.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(s) && s != "[]") return s;
        }
        return "{}";
    }

    // ── 录制链的断言步骤：录制只有动作，预期由 AI 基于动作 + 方案给出 ──

    private sealed record AssertionSpec(int AfterStep, string Action, string Expected, string ArgsJson);

    /// <summary>
    /// 从 AI 返回的一行里摘走 asserts 数组（同时避免它随 RawData 落盘）。
    /// 只接受 assert 工具能真正执行的条目：必须有 selector；文本类断言必须有 expected。
    /// 宁缺毋滥 —— 一个永远通过的假断言比没有断言更有害。
    /// </summary>
    private static List<AssertionSpec> TakeAssertionSteps(Dictionary<string, object> row)
    {
        var result = new List<AssertionSpec>();
        if (row == null || row.Count == 0) return result;

        var key = row.Keys.FirstOrDefault(k =>
            string.Equals(k, "asserts", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(k, "assertions", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(k, "断言", StringComparison.OrdinalIgnoreCase));
        if (key == null) return result;

        object? raw = row[key];
        row.Remove(key);   // ★ 不落 RawData，避免多出一列/第二真源

        JArray? arr = raw switch
        {
            JArray ja => ja,
            List<object> list => new JArray(list),
            string s when !string.IsNullOrWhiteSpace(s) => TryParseJArray(s),
            _ => null
        };
        if (arr == null) return result;

        foreach (var tok in arr)
        {
            if (tok is not JObject o) continue;

            string expected = Pick(o, "expected", "expect", "预期", "预期结果", "预期输出");
            string action = Pick(o, "action", "description", "动作", "步骤描述");

            var argsTok = o.Properties().FirstOrDefault(p =>
                string.Equals(p.Name, "args", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, "参数", StringComparison.OrdinalIgnoreCase))?.Value;
            var argsObj = argsTok as JObject ?? new JObject();

            string selector = Pick(argsObj, "selector", "选择器");
            if (string.IsNullOrWhiteSpace(selector)) continue;   // assert 工具必须有选择器

            if (string.IsNullOrWhiteSpace(Pick(argsObj, "type")))
                argsObj["type"] = "text";

            string type = Pick(argsObj, "type").ToLowerInvariant();
            string expectedInArgs = Pick(argsObj, "expected", "预期");
            if (string.IsNullOrWhiteSpace(expectedInArgs) && !string.IsNullOrWhiteSpace(expected))
                argsObj["expected"] = expectedInArgs = expected;

            bool needsValue = type is not ("visible" or "not_visible" or "exists" or "not_exists");
            if (needsValue && string.IsNullOrWhiteSpace(expectedInArgs)) continue;

            int after = 0;
            if (int.TryParse(Pick(o, "afterStep", "after", "after_step", "步骤"), out var n) && n > 0)
                after = n;

            if (string.IsNullOrWhiteSpace(action))
                action = string.IsNullOrWhiteSpace(expectedInArgs)
                    ? $"断言 {selector} {type}"
                    : $"断言 {selector} {type}「{expectedInArgs}」";

            result.Add(new AssertionSpec(after, action, expectedInArgs,
                argsObj.ToString(Newtonsoft.Json.Formatting.None)));
        }

        return result;
    }

    /// <summary>把断言插到对应录制步骤之后（frame 继承前一个动作），并重新编号。</summary>
    private static int MergeAssertionSteps(TestCaseItem item, List<AssertionSpec> specs)
    {
        if (specs.Count == 0 || item.TestCaseSteps.Count == 0) return 0;

        var recorded = item.TestCaseSteps.OrderBy(s => s.StepNumber).ToList();
        var byAfter = specs.Where(s => s.AfterStep > 0 && s.AfterStep <= recorded.Count)
                           .ToLookup(s => s.AfterStep);
        var tail = specs.Where(s => s.AfterStep <= 0 || s.AfterStep > recorded.Count).ToList();

        var ordered = new List<TestCaseStep>(recorded.Count + specs.Count);
        string? frame = null;
        for (int i = 0; i < recorded.Count; i++)
        {
            frame = recorded[i].Frame ?? frame;
            ordered.Add(recorded[i]);
            foreach (var spec in byAfter[i + 1])
                ordered.Add(ToAssertStep(spec, frame));
        }
        foreach (var spec in tail)
            ordered.Add(ToAssertStep(spec, frame));

        item.TestCaseSteps.Clear();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].StepNumber = i + 1;
            item.TestCaseSteps.Add(ordered[i]);
        }
        return specs.Count;
    }

    private static TestCaseStep ToAssertStep(AssertionSpec spec, string? frame) => new()
    {
        StepAction = spec.Action,
        ExpectedResult = spec.Expected,
        ToolName = "assert",
        ToolArgs = spec.ArgsJson,
        Frame = frame,
        Status = TestStepStatus.NotRun,
        // 与录制动作同属一批：重新录制导入时会整批替换，不会越积越多
        IsFromCodegen = true,
        Source = StepSource.AiGenerate,
        ExecutionMode = StepExecutionMode.Auto,
        AllowAiFallback = false,
        MaxRetries = 3,
        TimeoutMs = 10000,
        ActualResult = ""
    };

    /// <summary>
    /// 从**被截断**的 JSON 数组里抢救完整的用例对象（2026-11-22）。
    ///
    /// <para><b>为什么需要</b>：非 GLM 模型的单次输出上限是 8192 token
    /// （<see cref="AiModelLimits.DefaultMaxOutputTokens"/>），一份中等方案的用例 JSON
    /// 很容易超（实测 14,394 字 ≈ 10k token，断在第 14 条用例的 steps 中间）。
    /// 旧行为是整段反序列化失败 ⇒ 判 0 分 ⇒ 打回重生成 2 次 ⇒ **每次都在同一位置截断**
    /// ⇒ 白烧三轮模型调用后报"生成失败"，一条用例都没留下。</para>
    ///
    /// <para><b>原则</b>：截断是**可知且可恢复**的故障。丢掉不完整的最后一条、
    /// 保留前面完整的用例，比"整批丢光"对用户有用得多；但调用方**必须**
    /// 在返回里写明"输出被截断，只保留了 N 条" —— 悄悄少给几条等于骗人。</para>
    /// </summary>
    /// <returns>抢救出的对象；救不出来（不是数组 / 一条都不完整）返回空列表。</returns>
    private List<Dictionary<string, object>> SalvageTruncatedRows(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return [];

        string text;
        try { text = _docService.CleanJsonResponse(rawJson); }
        catch { text = rawJson; }

        return SalvageJsonArray(text);
    }

    /// <summary>
    /// 抢救逻辑本体（纯函数，便于单测）：从可能被截断的 JSON 数组文本里逐个取出完整对象。
    /// </summary>
    internal static List<Dictionary<string, object>> SalvageJsonArray(string text)
    {
        var rows = new List<Dictionary<string, object>>();
        if (string.IsNullOrWhiteSpace(text)) return rows;

        var start = text.IndexOf('[');
        if (start < 0) return rows;

        var i = start + 1;
        while (i < text.Length)
        {
            while (i < text.Length && text[i] != '{')
            {
                if (text[i] == ']') return rows;      // 正常结束
                i++;
            }
            if (i >= text.Length) break;

            var startIdx = i;
            var depth = 0;
            var inString = false;
            var escaped = false;

            for (; i < text.Length; i++)
            {
                var c = text[i];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }

                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) { i++; break; }
                }
            }

            if (depth != 0) break;                    // 这个对象本身被截断：它之前的都算救到了

            var chunk = text[startIdx..i];
            try
            {
                var obj = JsonConvert.DeserializeObject<Dictionary<string, object>>(chunk);
                if (obj is not null) rows.Add(obj);
            }
            catch
            {
                break;                                // 坏一个就停：后面的边界已经不可信
            }
        }

        return rows;
    }

    /// <summary>
    /// 解析用例 JSON 行：正常反序列化优先；失败（典型是输出被截断）时抢救完整对象。
    /// <para><see cref="Truncated"/> 为 true 表示"这不是模型想给的全部" —— 调用方必须写进返回。</para>
    /// </summary>
    private (List<Dictionary<string, object>> Rows, bool Truncated) ParseCaseRows(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return ([], false);

        string clean;
        try { clean = _docService.CleanJsonResponse(rawJson); }
        catch { clean = rawJson; }

        try
        {
            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(clean);
            if (rows is { Count: > 0 }) return (rows, false);
        }
        catch
        {
            // 落到抢救分支
        }

        var salvaged = SalvageTruncatedRows(rawJson);
        return (salvaged, salvaged.Count > 0);
    }

    /// <summary>
    /// 用例结构的硬闸门（跑在评分闸门之前）。
    ///
    /// 与执行前的 <see cref="TestCase.ValidateStructure"/> 判据对齐，但作用在**原始 JSON 行**上：
    /// 不合格就按 0 分打回让 AI 重生成，而不是先落库、等执行时才发现跑不通。
    /// 成本对比：这里最多浪费 2 次 LLM 调用；放过去则是每步失败各烧 3 轮自愈。
    /// </summary>
    private string? ValidateCaseRows(string content)
    {
        var baseError = ValidateJsonArray(content);
        if (baseError != null) return baseError;

        JArray? array;
        try { array = JToken.Parse(_docService.CleanJsonResponse(content)) as JArray; }
        catch (Exception ex)
        {
            // ★ 2026-11-22：先尝试按"被截断"抢救 —— 救得出完整对象就继续校验这些，
            //   不再因为尾巴断了就打回重生成（重生成还是会在同一位置断）。
            var salvaged = SalvageTruncatedRows(content);
            if (salvaged.Count == 0) return "JSON 解析失败：" + ex.Message;

            _logService.AddLog("GenerateService",
                $"[测试用例] 输出被截断（单次输出上限 {AiModelLimits.DefaultMaxOutputTokens} token）："
                + $"已抢救前 {salvaged.Count} 条完整用例，尾部丢弃", "warning");

            array = JArray.FromObject(salvaged);
        }
        if (array == null) return "顶层不是 JSON 数组";

        var issues = new List<string>();
        int index = 0;

        foreach (var tok in array)
        {
            index++;
            if (tok is not JObject row) { issues.Add($"第 {index} 项不是 JSON 对象"); continue; }

            string who = Pick(row, "用例名称", "用例编号", "name");
            if (string.IsNullOrWhiteSpace(who)) who = $"第 {index} 项";

            var stepTok = row.Properties().FirstOrDefault(p =>
                string.Equals(p.Name, "steps", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, "步骤", StringComparison.OrdinalIgnoreCase));
            var steps = stepTok?.Value as JArray;

            if (steps == null || steps.Count == 0)
            {
                issues.Add($"{who}：缺少 steps 数组（执行只认结构化步骤，文本描述无法执行）");
                continue;
            }

            bool hasAssert = false;
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i] is not JObject st)
                {
                    issues.Add($"{who} 步骤 {i + 1}：不是 JSON 对象");
                    continue;
                }

                string tool = Pick(st, "tool", "toolName", "工具", "工具名");
                if (string.IsNullOrWhiteSpace(tool))
                {
                    issues.Add($"{who} 步骤 {i + 1}：缺少 tool");
                    continue;
                }
                if (!KnownTools.Contains(tool))
                    issues.Add($"{who} 步骤 {i + 1}：tool「{tool}」不在可用工具清单内");

                if (tool.StartsWith("assert", StringComparison.OrdinalIgnoreCase)) hasAssert = true;

                var argsTok = st.Properties().FirstOrDefault(p =>
                    string.Equals(p.Name, "args", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(p.Name, "arguments", StringComparison.OrdinalIgnoreCase));
                var av = argsTok?.Value;
                if (av is JObject) { /* ok */ }
                else if (av is JValue jv && jv.Type == JTokenType.String)
                {
                    var s = jv.Value<string>() ?? "";
                    if (!string.IsNullOrWhiteSpace(s) && !s.TrimStart().StartsWith("{"))
                        issues.Add($"{who} 步骤 {i + 1}：args 不是 JSON 对象（{Trim(s, 40)}）");
                }
            }

            if (!hasAssert)
                issues.Add($"{who}：整条用例没有 assert 步骤（无法判定通过与否）");
        }

        if (issues.Count == 0) return null;

        // 只回传前几条：给 AI 的返工提示太长反而更容易跑偏
        var head = issues.Take(8).ToList();
        string more = issues.Count > head.Count ? $"\n…共 {issues.Count} 处问题" : "";
        return "结构化步骤不合格，必须重出：\n- " + string.Join("\n- ", head) + more;
    }

    private static string Trim(string? s, int n)
    {
        s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length <= n ? s : s[..n] + "…";
    }


    #endregion

    #region 业务场景
    public async Task<GenerationResult> GenerateTestScenario(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {

        var p = productModel.ProductName;

        var v = VersionOf(productModel);

        // 1. 获取当前选中的需求文档（PRD）
        if (context.PRDocuments == null || !context.PRDocuments.Any())
        {
            _logService.AddLog("GenerateService", "未选择需求文档 (PRD)", "warning");

            return new GenerationResult { IsSuccess = false, Message = "未选择需求文档 (PRD)" };
        }

        try
        {
            _logService.AddLog("GenerateService", "步骤 1/4：正在提取文档文本... 已完成 25%");

            var combinePRDContent = CombinedDocuments(context.PRDocuments, "需求文档");


            _logService.AddLog("GenerateService", "步骤 2/4：正在调用 AI 进行业务流分析... 已完成 50%");

            // 2. 构建提示词并调用 AI
            string prompt = _promptService.GetPrompt("generation", "SCENARIO")
            .Replace("{{PrdContent}}", combinePRDContent);

            var scenarioGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "SCENARIO",
                Title = "业务场景",
                Prompt = prompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateJsonArray,
                CancellationToken = ct,
            });

            if (!scenarioGen.IsSuccess)
                return scenarioGen;

            string jsonResult = scenarioGen.Message;

            _logService.AddLog("GenerateService", "步骤 3/4：正在构建场景模型并持久化... 已完成 75%");

            // 3. 解析结果并转换为 ScenarioModel
            // 注意：AI 返回的是包含 Name, Content, TestType 的匿名对象列表
            var rawScenarioModels = JsonConvert.DeserializeObject<List<ScenarioModel>>(jsonResult);
            int successCount = 0;


            foreach (var scenarioModel in rawScenarioModels)
            {
                var newScenario = new ScenarioModel
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = $"{p}_{v}_{scenarioModel.Name}_{DateTime.Now:yyMMdd_HHmm}",
                    Content = scenarioModel.Content?.ToString() ?? "",
                    Origin = DocOrigin.Generate,
                    IsDirty = false,
                    OriginalContent = scenarioModel.Content?.ToString() ?? "",
                    ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    LastModifiedDate = DateTime.Now,
                };

                _storageService.SaveScenario(newScenario);
                successCount++;
            }

            _ea.GetEvent<RefreshExplorerEvent>().Publish();
            _logService.AddLog("GenerateService", $"成功生成 {successCount} 个业务场景用例", "success");
            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "业务场景生成完成", NotificationType.Success);
            });

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "业务场景生成完成",
                Summary = $"成功生成 {successCount} 个业务场景用例。",
            };

        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"生成业务场景失败: {ex.Message}", "error");

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "场景生成失败，请检查文档格式", NotificationType.Error);
            });
            return new GenerationResult { IsSuccess = false, Message = $"生成业务场景失败: {ex.Message}" };
        }
    }

    #endregion

    #region 测试接口
    public async Task<GenerationResult> GenerateTestApi(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {

        if (context.DSDocuments == null || !context.DSDocuments.Any())
        {
            _logService.AddLog("GenerateService", "未选择设计文档", "warning");

            return new GenerationResult { IsSuccess = false, Message = "未选择设计文档" };
        }

        try
        {
            _logService.AddLog("GenerateService", "第一步：正在分析模板结构 已完成 10%");

            var combineDSDContent = CombinedDocuments(context.DSDocuments, "设计文档");

            _logService.AddLog("GenerateService", "第二步：正在结合设计文档生成提示词，已完成 20%");

            string userprompt = _promptService.GetPrompt("generation", "API")
            .Replace("{{DSDContent}}", combineDSDContent);

            _logService.AddLog("GenerateService", $"第三步：正在完善测试接口细节，已完成 50% ");

            // 1. 调用 AI（走生成工作流：生成 → 审计 → 评分闸门，JSON 结构先校验）
            var apiGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "API",
                Title = "测试接口",
                Prompt = userprompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateJsonArray,
                CancellationToken = ct,
            });

            if (!apiGen.IsSuccess)
                return apiGen;

            string jsonResult = _docService.CleanJsonResponse(apiGen.Message);

            // 2. 解析并保存
            var apis = JsonConvert.DeserializeObject<List<ApiRequestModel>>(jsonResult);

            var p = productModel.ProductName;
            var v = VersionOf(productModel);

            foreach (var api in apis)
            {
                // 自动补全必要字段
                api.Id = Guid.NewGuid().ToString();
                api.Name = $"{p}_{v}_{api.Name}_{DateTime.Now:yyMMdd_HHmm}";
                _storageService.SaveApiRequest(api); // 自动按协议存入子文件夹
            }

            _logService.AddLog("GenerateService", $"成功生成 {apis.Count} 个Api接口", "success");

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "测试接口生成完成", NotificationType.Success);
            });

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "测试接口生成完成",
                Summary = $"成功生成 {apis.Count} 个测试接口。",
            };

        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"生成测试接口失败: {ex.Message}", "error");
            return new GenerationResult { IsSuccess = false, Message = $"生成测试接口失败: {ex.Message}" };
        }
    }

    #endregion

    #region 测试脚本
    public async Task<GenerationResult> GenerateAutomationScript(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {
        var language = _appContext.CurrentSelectedLanguage;

        // ★ 2026-10-22 修复：原条件写的是 context.PRDocuments.Any()（少一个 !），
        //   只要选了需求文档就直接报"请选择需求文档"，脚本生成从未真正跑通过。
        if (context.PRDocuments == null || !context.PRDocuments.Any() || language == null)
        {
            _logService.AddLog("GenerateService", "请选择 需求文档和目标语言", "warning");
            return new GenerationResult { IsSuccess = false, Message = "请选择需求文档和目标语言" };
        }

        try
        {
            var combinePRDContent = CombinedDocuments(context.PRDocuments, "需求文档");

            // 3. 构造 Prompt
            string prompt = _promptService.GetPrompt("generation", "SCRIPT")
                .Replace("Language", language.Name)
                .Replace("PRDContent", combinePRDContent);

            // 4. 调用 AI
            _logService.AddLog("GenerateService", "正在分析需求并编写脚本...", "info");

            var scriptGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "SCRIPT",
                Title = "自动化脚本",
                Prompt = prompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateScriptCode,
                CancellationToken = ct,
            });

            if (!scriptGen.IsSuccess)
                return scriptGen;

            string aiResult = scriptGen.Message;
            string cleanCode = CleanAiCode(aiResult);


            var p = productModel.ProductName;
            var v = VersionOf(productModel);

            var path = _storageService.GetFolder(p, v, FolderCategory.TestReports);

            var id = Guid.NewGuid().ToString();

            var ext = language.Name switch
            {
                "Python" => "py",
                "JavaScript" => "js",
                _ => "txt"
            };

            var filePath = Path.Combine(path, $"{id}.{ext}");

            var name = $"{p}_{v}_{DateTime.Now:yyMMdd_HHmm}";

            var newScript = new TestScript
            {
                Id = id,
                Name = name,
                // ★ 2026-10-22 修复：原来存的是未清洗的 aiResult（带 ```python 围栏），
                //   生成的 .py/.js 文件首行是代码块标记，直接执行必报语法错误。
                Content = cleanCode,
                Language = language.LanguageEnum,
                RelatedDocName = context.AllPRDNames,
                Description = $"基于 {context.AllPRDNames} 自动生成的测试脚本",
                ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedDate = DateTime.Now,
                FilePath = filePath,
            };

            _storageService.SaveTestScript(newScript);

            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            _ea.GetEvent<SelectTestScriptEvent>().Publish(newScript);

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "脚本生成成功", NotificationType.Success);
            });

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "脚本生成成功",
                Summary = $"成功生成测试脚本: {newScript.Name}",
                FilePath = newScript.FilePath
            };

        }
        catch (Exception ex)
        {
            _logService.AddLog("Generate", $"生成脚本失败: {ex.Message}", "error");
            return new GenerationResult { IsSuccess = false, Message = $"生成脚本失败: {ex.Message}" };
        }
    }

    // 辅助方法：清理 AI 输出的 Markdown 代码块标签
    private string CleanAiCode(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";

        // 移除 ```python, ```javascript, ``` 等
        string pattern = @"^```[a-zA-Z]*\n|```$";
        return Regex.Replace(input, pattern, "", RegexOptions.Multiline).Trim();
    }

    #endregion

    #region 测试报告

    public async Task<GenerationResult> GenerateTestReport(ProductModel productModel, SelectionContext context, CancellationToken ct = default, TestType type = TestType.Functional)
    {

        var p = productModel.ProductName;
        var v = VersionOf(productModel);

        var testplan = context.TestPlan;
        var runnedTestCases = context.RunnedTestCases;

        if (testplan == null || runnedTestCases == null || !runnedTestCases.Any())
        {
            _logService.AddLog("GenerateService", "生成测试报告失败：缺少必要数据", "error");
            return new GenerationResult { IsSuccess = false, Message = "缺少必要数据" };
        }

        try
        {


            _logService.AddLog("GenerateService", "第一步：汇总测试执行统计数据，已完成 30%");

            var stats = AggregateLatestTestResults(runnedTestCases);

            _logService.AddLog("GenerateService", "第二步：正在关联测试BUG，已完成 50%");

            var selectedRunIds = runnedTestCases.Select(r => r.Id).ToHashSet();
            // 本次执行新发现的 Bug
            var allBugsInVersion = _storageService.GetAll<TestBug>(FolderCategory.Bugs, p, v);

            var newBugsThisRun = allBugsInVersion
                .Where(b => selectedRunIds.Contains(b.RunId))
                .ToList();

            // A. 本次选中的执行记录中新发现的 Bug    
            var newBugTable = newBugsThisRun.Select(b => new
            {
                Bug编号 = b.Id,
                Bug标题 = b.Name,
                所属用例 = b.TestCaseItemName,
                发现版本 = b.DiscoveredInVersion,
                严重程度 = b.Severity is BugSeverity.Critical or BugSeverity.Blocker or BugSeverity.High ? "严重" : "一般",
                // ★ 2026-11-18：自动建的草稿必须与人确认过的单子区分开，
                //   否则读者会把"AI 觉得可能有问题"当成"已确认的产品缺陷"。
                状态 = b.IsDraft ? "草稿（待确认）" : "新发现",
                来源 = b.SuspectSource,
            }).ToList();

            // 本版本解决的遗留 Bug
            var fixedLegacyBugs = _storageService.GetFixedLegacyBugs(p, v);
            var fixedLegacyTable = fixedLegacyBugs.Select(b => new
            {
                Bug编号 = b.Id,
                Bug标题 = b.Name,
                发现版本 = b.DiscoveredInVersion,
                修复版本 = b.FixedInVersion,
                严重程度 = b.Severity is BugSeverity.Critical or BugSeverity.Blocker or BugSeverity.High ? "严重" : "一般",
                状态 = "本版本已修复"
            }).ToList();


            // 截至本版本仍未解决的遗留 Bug
            // 草稿不算"遗留未修"：它还没被确认，混进遗留表会让版本风险被高估
            var stillOpenBugs = _storageService.GetCarriedOverBugs(p, v)
                .Where(b => !b.IsDraft).ToList();
            var stillOpenTable = stillOpenBugs.Select(b => new
            {
                Bug编号 = b.Id,
                Bug标题 = b.Name,
                发现版本 = b.DiscoveredInVersion,
                严重程度 = b.Severity is BugSeverity.Critical or BugSeverity.Blocker or BugSeverity.High ? "严重" : "一般",
                状态 = "遗留未修复",
                备注 = b.CloseRemark
            }).ToList();

            _logService.AddLog("GenerateService", "第三步：构建 AI 分析上下文，已完成 60%");

            // 在 GenerateTestReport 内部
            var latestItemsForAI = context.RunnedTestCases
                .OrderBy(f => f.LastModifiedDate)
                .SelectMany(f => f.TestCaseItemList)
                .GroupBy(i => i.Id)
                .Select(g =>
                {
                    var lastItem = g.Last();
                    // 尝试从属性拿，拿不到从 RawData 拿
                    string actual = !string.IsNullOrEmpty(lastItem.ActualResult)
                        ? lastItem.ActualResult
                        : (lastItem["实际结果"]?.ToString() ?? "");

                    return new
                    {
                        用例名称 = lastItem.Name,
                        最终状态 = lastItem.Status.ToString(),
                        执行结果描述 = actual,
                        错误信息 = lastItem.ErrorMessage // 也可以带上这个
                    };
                }).ToList();


            var (reportSubTask, _) = TestTypePromptMap.Report(type);

            string userprompt = _promptService.GetPrompt("generation", reportSubTask)
                .Replace("{{PlanName}}", Path.GetFileNameWithoutExtension(testplan.Name))
                .Replace("{{Content}}", testplan.Content)
                .Replace("{{bugs}}", JsonConvert.SerializeObject(newBugTable))
                .Replace("{{fixedLegacyBugs}}", JsonConvert.SerializeObject(fixedLegacyTable))
                .Replace("{{stillOpenBugs}}", JsonConvert.SerializeObject(stillOpenTable))
                .Replace("{{total}}", stats.Total.ToString())
                .Replace("{{passed}}", stats.Passed.ToString())
                .Replace("{{failed}}", stats.Failed.ToString())
                .Replace("{{notrun}}", stats.NotRun.ToString())
                .Replace("{{Detail}}", JsonConvert.SerializeObject(latestItemsForAI, Formatting.Indented))
                // ★ 注入「需求 ↔ 用例」覆盖矩阵：报告必须交代"哪些需求没被验到"
                .Replace("{{CoverageMatrix}}", BuildCoverageMatrixBlock(context, testplan?.Content ?? ""));

            _logService.AddLog("GenerateService", "第四步：AI 正在生成测试报告，已完成 70%");

            var reportGen = await RunGenerationAsync(new GenerationRequest
            {
                TaskType = "REPORT",
                Title = "测试报告",
                Prompt = userprompt,
                RequireHumanApproval = false,
                PassScore = 75,
                MaxAttempts = 2,
                Validate = ValidateMarkdownDocument,
                CancellationToken = ct,
            });

            if (!reportGen.IsSuccess)
                return reportGen;

            string finalReportMarkdown = reportGen.Message;

            var path = _storageService.GetFolder(p, v, FolderCategory.TestReports);
            var id = Guid.NewGuid().ToString();
            var filePath = Path.Combine(path, $"{id}.json");
            var name = $"{p}_{v}_{TestTypePromptMap.Report(type).Label}_{DateTime.Now:yyMMdd_HHmm}";

            var testReport = new TestReport
            {
                Id = id,
                Name = name,
                Content = finalReportMarkdown,
                ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LastModifiedDate = DateTime.Now,
                FilePath = filePath,
                ProductName = p,
                Version = v,
                TestPlanId = testplan.Id,
                Type = type
            };
            _storageService.SaveTestReport(testReport);

            _ea.GetEvent<RefreshExplorerEvent>().Publish();
            _ea.Notify("GenerateService", "测试报告生成成功", NotificationType.Success);
            _logService.AddLog("GenerateService", $"生成测试报告成功: {testReport.Name}", "scuess");

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "测试报告生成成功",
                Summary = $"已生成测试报告: {testReport.Name}",
                FilePath = testReport.FilePath,
                FileName = testReport.Name
            };
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"生成测试报告异常: {ex.Message}", "error");
            return new GenerationResult { IsSuccess = false, Message = $"生成测试报告失败: {ex.Message}" };
        }
    }
    private (int Total, int Passed, int Failed, int NotRun) AggregateLatestTestResults(List<TestCase> selectedRuns)
    {
        if (selectedRuns == null || !selectedRuns.Any())
            return (0, 0, 0, 0);

        // 1. 构建结果映射表：处理多文件中的重复用例，确保“最后一次执行胜出”
        // Key: SourceTestCaseId_ItemId
        var latestResultsMap = selectedRuns
            .OrderBy(f => f.LastModifiedDate) // 按时间正序排列
            .SelectMany(f => f.TestCaseItemList.Select(item => new
            {
                // 这里的 Key 必须与源用例库的 ID 匹配方式一致
                CombinedKey = $"{f.SourceTestCaseId}_{item.Id}",
                Status = item.Status
            }))
            .Where(x => !string.IsNullOrEmpty(x.CombinedKey))
            .GroupBy(x => x.CombinedKey)
            .ToDictionary(
                g => g.Key,
                g => g.Last().Status // 取最后一次执行的状态
            );

        // 2. 进行统计
        int total = latestResultsMap.Count;
        int passed = latestResultsMap.Values.Count(s => s == TestCaseStatus.Passed);
        int failed = latestResultsMap.Values.Count(s => s == TestCaseStatus.Failed);
        int notRun = latestResultsMap.Values.Count(s => s == TestCaseStatus.NotRun);

        return (total, passed, failed, notRun);
    }

    #endregion

    #region 测试流程

    public async Task<GenerationResult> GenerateTestFlow(ProductModel productModel, SelectionContext context, CancellationToken ct = default)
    {
        var addOn = context.AddonContent;
        var mode = context.Mode;
        var gherkinContent = context.ScenarioModel.Content;

        // Gherkin 模式必须有实际内容，没有则降级为 desc
        bool useGherkin = mode?.Mode == "gherkin" && !string.IsNullOrWhiteSpace(gherkinContent);

        if (context.PRDocuments.Count == 0 && string.IsNullOrWhiteSpace(gherkinContent))
        {
            _logService.AddLog("GenerateService", "请选择需求文档或 Gherkin文件", "warning");
            return new GenerationResult { IsSuccess = false, Message = "请选择需求文档或 Gherkin 文件" };
        }

        // 3. 加载并合并多个需求文档
        string combinedPRDContent = CombinedDocuments(context.PRDocuments, "需求文档");

        // 4. 加载并合并多个设计文档
        string combinedDSDContent = CombinedDocuments(context.DSDocuments, "设计文档");

        var fullContext = BuildFullContext(combinedPRDContent, combinedDSDContent, gherkinContent, addOn);

        try
        {
            _logService.AddLog("GenerateService",
                        $"开始生成测试流 (模式: {(useGherkin ? "gherkin" : "desc")})...", "notice");

            // ★ 取消令牌一路透传：后台任务点"取消"要能打断流程生成
            FlowModel flowGraph = useGherkin
                ? await GenerateFromGherkinAsync(fullContext, ct)
                : await GenerateFromDescriptionAsync(fullContext, ct);

            // 补全元数据
            var p = productModel.ProductName;
            var v = VersionOf(productModel);
            var path = _storageService.GetFolder(p, v, FolderCategory.FlowGraph);

            flowGraph.Id = Guid.NewGuid().ToString();
            flowGraph.FilePath = Path.Combine(path, $"{flowGraph.Id}.json");
            flowGraph.Name = $"{p}_{v}_{DateTime.Now:yyMMdd_HHmm}";
            flowGraph.Origin = TestFlowGraph.Generate;
            flowGraph.ImportOrCreatedDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            flowGraph.LastModifiedDate = DateTime.Now;

            // 校验生成结果的完整性（在保存前）
            var validationError = ValidateFlowGraph(flowGraph);
            if (validationError != null)
            {
                _logService.AddLog("GenerateService",
                    $"生成结果校验失败: {validationError}，使用默认流程", "warning");
                CreateDefaultGraph(flowGraph);
            }

            _storageService.SaveFlowGraph(flowGraph);
            _ea.GetEvent<RefreshExplorerEvent>().Publish();

            _logService.AddLog("GenerateService",
                $"生成测试流成功: {flowGraph.Name}", "notice");

            PostToUi(() =>
            {
                _ea.Notify("GenerateService", "生成测试流成功", NotificationType.Success);
            });

            return new GenerationResult
            {
                IsSuccess = true,
                Message = "测试流生成成功",
                Summary = $"已生成测试流: {flowGraph.Name}，包含 {flowGraph.Nodes.Count} 个节点，" +
                          $"{flowGraph.Connections.Count} 条连线",
                FilePath = flowGraph.FilePath
            };
        }
        catch (OperationCanceledException)
        {
            _logService.AddLog("GenerateService", "生成测试流已取消", "warning");
            return new GenerationResult { IsSuccess = false, Message = "生成已取消" };
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService",
                $"生成测试流失败: {ex.Message}", "error");
            return new GenerationResult
            {
                IsSuccess = false,
                Message = $"生成测试流失败: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// 将需求文档、设计文档和附加描述合并为完整上下文
    /// </summary>
    private string BuildFullContext(string prdContent, string? dsDContent, string gherkinContent, string addOnContent)
    {
        var sb = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(prdContent))
        {
            sb.AppendLine("【需求文档】");
            sb.AppendLine(prdContent);
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(dsDContent))
        {
            sb.AppendLine("【设计文档】");
            sb.AppendLine(dsDContent);
            sb.AppendLine();
        }

        // 如果选了 Gherkin 文件，附加到上下文
        if (!string.IsNullOrWhiteSpace(gherkinContent))
        {
            sb.AppendLine("【Gherkin 测试场景】");
            sb.AppendLine(gherkinContent);
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(addOnContent))
        {
            sb.AppendLine("【测试重点/补充说明】");
            sb.AppendLine(addOnContent);
        }

        return sb.ToString();
    }

    /// <summary>
    /// 校验生成的流程图是否满足基本要求，返回 null 表示通过，否则返回错误描述
    /// </summary>
    private string? ValidateFlowGraph(FlowModel graph)
    {
        if (graph.Nodes.Count == 0)
            return "没有生成任何节点";

        if (!graph.Nodes.Any(n => n.Type == NodeType.Start))
            return "缺少 Start 节点";

        if (!graph.Nodes.Any(n => n.Type == NodeType.End))
            return "缺少 End 节点";

        if (graph.Connections.Count == 0 && graph.Nodes.Count > 1)
            return "节点间没有连线";

        // 孤立节点警告（非致命）
        var connectedNodeIds = graph.Connections
            .SelectMany(c => new[] { c.SourceNodeId, c.TargetNodeId })
            .ToHashSet();

        var isolatedNodes = graph.Nodes
            .Where(n => n.Type != NodeType.Start
                     && n.Type != NodeType.End
                     && !connectedNodeIds.Contains(n.Id))
            .ToList();

        if (isolatedNodes.Count > 0)
            _logService.AddLog("GenerateService",
                $"存在 {isolatedNodes.Count} 个孤立节点: " +
                $"{string.Join(", ", isolatedNodes.Select(n => n.Title))}", "warning");

        return null;
    }

    public async Task<FlowModel> GenerateFromDescriptionAsync(string description, CancellationToken ct)
    {
        var prompt = $$"""
        你是一个高级测试自动化架构师。请根据用户的需求描述，生成一个可直接运行的测试流 JSON。

        需求内容：
        {{description}}

        约束：
        1. 必须包含 Start 节点和 End 节点。
        2. 每个节点 title 不能为空，根据节点类型和业务含义命名。
        3. 流程名称根据功能命名，简洁明了。
        4. 如果涉及鉴权，必须先生成 Login 节点，后续 Http 节点可使用 ${__token__} 变量。
        5. 变量引用语法为 ${变量名}，例如 ${user_id}。
        6. 所有 HTTP 请求结果默认存放在变量 __last_response__ 中，状态码在 __last_status_code__ 中。
        7. 断言节点（Assertion）的 config.assertPath 应使用 JsonPath 格式（如 $.code）或变量名（如 __last_status_code__）。
        8. 节点坐标 x 从 100 开始，每级间隔 260；y=300 为主线，分支上移/下移 160。
        9. 连线 sourcePortId 规则：普通节点为 {nodeId}_out，条件节点为 {nodeId}_true 或 {nodeId}_false；
           循环节点为 {nodeId}_loop（循环体）或 {nodeId}_out（退出循环）。

        10. 浏览器地址字段：
            Navigate / BrowserOpen 使用 config.navigateUrl；相对地址必须以 / 开头（如 /console/monitor）。
            Click / Input / Select / WaitElement / GetText / FindElement / GetAttribute / UploadFile
            统一使用 config.selector（CSS 或 placeholder:/text:/label:/role= 前缀）。

        11. 断言操作符只允许：
            equals, notEquals, contains, notContains, startsWith, endsWith, notEmpty, empty,
            regex, greaterThan, lessThan, greaterOrEqual, lessOrEqual, statusCode, isTrue, isFalse。
            AssertExpected 支持 ${变量名} 引用其他步骤的结果。

        12. Delay 节点使用 config.delayMs（毫秒，禁止超过 600000）；Loop 节点使用
            config.loopCount，循环体从 {nodeId}_loop 端口连出并最终连回 Loop 节点，
            退出路径从 {nodeId}_out 连出。

        13. MQTT 节点 config 字段：mqttOperation（Connect/Publish/Subscribe/Disconnect）、
            mqttServer（mqtt://host:port),mqttTopic,mqttPayload,mqttQos(0/1/2),
            mqttRetain、mqttTimeoutMs、mqttConnectionName（同一流程内复用连接）。
            WebSocket 节点 config 字段：wsOperation（Connect/Send/Receive/Close）、
            wsUrl（ws:// 或 wss://),wsSendMessage,wsHeaders(每行 Key: Value),
            wsTimeoutMs、wsConnectionName。

        14. 文件/进程/网络节点 config 字段：
            FileData：fileOperation（Read/Write/Append/Exists/Delete）、filePath、
            fileFormat（Auto/CSV/Excel/JSON/Text）、fileEncoding、fileCsvDelimiter、
            fileHasHeader、fileSheet、fileData、outputVariable。读取 CSV/Excel 输出 JSON 数组，
            配合 Loop 的 loopDataSource 逐行循环，用 ${__loop_item__.字段} 取列值。
            Process：processCommand、processArguments、processWorkingDirectory、
            processUseShell、processTimeoutMs、processFailOnNonZero、outputVariable。
            TcpUdp：socketProtocol（TCP/UDP）、socketOperation（Connect/Bind/Send/Receive/Close）、
            socketConnectionName、socketHost、socketPort、socketLocalPort、socketData、
            socketEncoding（UTF8/ASCII/Base64/Hex）、socketTerminator、socketTimeoutMs、outputVariable。
            Kafka：kafkaOperation（Produce/Consume/Flush/Close）、kafkaBootstrapServers、
            kafkaTopic、kafkaKey、kafkaMessage、kafkaGroupId、kafkaSecurityProtocol、
            kafkaUsername、kafkaPassword、kafkaAutoOffsetReset、kafkaTimeoutMs、kafkaConnectionName。
            Database：dbType 仅使用 PostgreSQL 或 SQLite。

        15. 工业协议节点（type=Protocol）：config 里写 protocol（协议 key）、operation（操作 key）、
            connectionName、timeoutMs，以及 params 对象（也可以把这些参数直接平铺在 config 上）。
            有哪些协议/操作/参数由下面的注册表目录决定，不要自己发明键名；
            读到的工程值在 __last_protocol_decoded__，原始序列在 __last_protocol_values__。
            协议目录：
            {{ProtocolRegistry.CatalogForPrompt()}}

        节点 type 枚举（只能使用以下值）：
        Start, End, HttpRequest, Login, Assertion, Condition, Switch, Parallel,
        Delay, Log, Script, AiStep, SetVariable, Extractor, Loop, SubFlow,
        BrowserOpen, Navigate, FindElement, Click, Input, Form, Select,
        WaitElement, Scroll, GetText, GetAttribute, Screenshot, CloseBrowser,
        Database, JsonProcess, Mqtt, WebSocket, FileData, Process, TcpUdp, Kafka,
        Protocol

        连线格式（connections 数组中每个对象）：
        {
          "id": "唯一字符串",
          "sourceNodeId": "源节点 id",
          "sourcePortId": "源节点输出端口 id（格式 {nodeId}_out）",
          "targetNodeId": "目标节点 id",
          "label": ""
        }

        注意：字段名必须是 sourceNodeId 和 targetNodeId，不要使用 source 和 target。


        严格输出以下 JSON 格式，不要有任何其他文字或 markdown 标记：
        {
          "name": "流程名称",
          "nodes": [
            { "id": "n1", "type": "Start",      "title": "开始",       "x": 100,  "y": 300 },
            { "id": "n2", "type": "Login",       "title": "用户登录",   "x": 360,  "y": 300,
              "config": { "loginUrl": "/api/login", "username": "admin", "password": "123456", "tokenPath": "$.data.token" } },
            { "id": "n3", "type": "HttpRequest", "title": "查询订单",   "x": 620,  "y": 300,
              "config": { "httpMethod": "GET", "httpUrl": "/api/orders", "outputVariable": "orders" } },
            { "id": "n4", "type": "Assertion",   "title": "断言状态码", "x": 880,  "y": 300,
              "config": { "assertPath": "__last_status_code__", "assertOperator": "equals", "assertExpected": "200" } },
            { "id": "n5", "type": "End",         "title": "结束",       "x": 1140, "y": 300 }
          ],
          "connections": [
            { "sourceNodeId": "n1", "sourcePortId": "n1_out", "targetNodeId": "n2" },
            { "sourceNodeId": "n2", "sourcePortId": "n2_out", "targetNodeId": "n3" },
            { "sourceNodeId": "n3", "sourcePortId": "n3_out", "targetNodeId": "n4" },
            { "sourceNodeId": "n4", "sourcePortId": "n4_out", "targetNodeId": "n5" }
          ]
        }
        """;

        var flowGen = await RunGenerationAsync(new GenerationRequest
        {
            TaskType = "FLOW",
            Title = "测试流程",
            Prompt = prompt,
            RequireHumanApproval = false,
            PassScore = 75,
            MaxAttempts = 2,
            Validate = ValidateFlowJson,
            CancellationToken = ct,
        });

        if (!flowGen.IsSuccess)
            throw new InvalidOperationException(flowGen.Message);

        ct.ThrowIfCancellationRequested();

        var graph = ParseGraphJson(CleanJson(flowGen.Message));

        if (graph.Nodes.Count == 0)
            throw new InvalidOperationException(
                "AI 返回的 JSON 解析后节点为空，请检查 Prompt 或 AI 响应");

        return graph;
    }

    public async Task<FlowModel> GenerateFromGherkinAsync(string context, CancellationToken ct)
    {
        var prompt = $$"""
        将以下上下文中的 Gherkin 场景（【Gherkin 测试场景】段落）转换为自动化测试流程图。
        如果没有 Gherkin 段落，则根据需求文档和补充说明生成 BDD 风格的测试流。

        上下文：
        {{context}}

        转换规则：
        - Given → Login 或 HttpRequest（前置条件）
        - When  → HttpRequest（操作）
        - Then  → Assertion（验证）
        - And   → 与上一步类型相同
        - Background → 每个 Scenario 流程的前置节点
        - 每个 Scenario 生成独立的完整流程（包含 Start 和 End）

        约束：
        1. 每个节点 id 全局唯一，推荐格式 s{scenarioIndex}_n{nodeIndex}。
        2. 连线 sourcePortId 必须与源节点端口匹配（普通节点为 {nodeId}_out）。
        3. 断言节点的 assertPath 使用 JsonPath（如 $.code）。
        4. 坐标：x 从 100 开始每隔 260，y=300 为主线，不同 Scenario 纵向偏移 400。
        5. 断言操作符只允许：equals, notEquals, contains, notContains, startsWith, endsWith,
           notEmpty, empty, regex, greaterThan, lessThan, greaterOrEqual, lessOrEqual, statusCode,
           isTrue, isFalse。
        6. 浏览器节点字段：Navigate 用 navigateUrl；元素操作统一用 selector。

        节点 type 枚举（只能使用以下值）：
        Start, End, HttpRequest, Login, Assertion, Condition, Delay, Log, SetVariable,
        FileData, Process, TcpUdp, Kafka


        连线格式（connections 数组中每个对象）：
        {
          "id": "唯一字符串",
          "sourceNodeId": "源节点 id",
          "sourcePortId": "源节点输出端口 id（格式 {nodeId}_out）",
          "targetNodeId": "目标节点 id",
          "label": ""
        }

        注意：字段名必须是 sourceNodeId 和 targetNodeId，不要使用 source 和 target。
        严格返回以下 JSON 格式，不要有任何其他文字：
        {
          "name": "Gherkin 测试流程",
          "nodes": [...],
          "connections": [...]
        }
        """;

        var flowGen = await RunGenerationAsync(new GenerationRequest
        {
            TaskType = "FLOW",
            Title = "测试流程(Gherkin)",
            Prompt = prompt,
            RequireHumanApproval = false,
            PassScore = 75,
            MaxAttempts = 2,
            Validate = ValidateFlowJson,
            CancellationToken = ct,
        });

        ct.ThrowIfCancellationRequested();

        if (!flowGen.IsSuccess)
            throw new InvalidOperationException(flowGen.Message);

        _logService.AddLog("GenerateService", $"CleanJson 前:\n{flowGen.Message}", "debug");
        var cleaned = CleanJson(flowGen.Message);
        _logService.AddLog("GenerateService", $"CleanJson 后:\n{cleaned}", "debug");
        var graph = ParseGraphJson(cleaned);

        if (graph.Nodes.Count == 0)
            throw new InvalidOperationException("Gherkin 转换失败：AI 返回的节点为空");

        return graph;
    }

    /// <summary>
    /// 解析 AI 返回的 JSON，顺序：解析节点 → 生成端口 → 解析连线 → 修复端口引用 → 按需补全布局
    /// </summary>
    private FlowModel ParseGraphJson(string json)
    {

        _logService.AddLog("GenerateService", $"待解析 JSON:\n{json}", "debug");
        var graph = new FlowModel();

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("name", out var name))
                graph.Name = name.GetString() ?? "AI 生成流程";

            // 1. 解析节点
            if (root.TryGetProperty("nodes", out var nodes))
            {
                foreach (var n in nodes.EnumerateArray())
                {
                    var node = ParseNode(n);
                    graph.Nodes.Add(node);
                }
            }

            // 2. 立即为每个节点生成端口（连线解析依赖端口 Id）
            foreach (var node in graph.Nodes)
                AutoGeneratePorts(node);

            // 3. 解析连线，并实时修复无效的 sourcePortId
            // 3. 解析连线，并实时修复无效的 sourcePortId
            if (root.TryGetProperty("connections", out var conns))
            {
                foreach (var c in conns.EnumerateArray())
                {
                    // 兼容 sourceNodeId / source 两种字段名
                    var sourceNodeId = c.TryGetProperty("sourceNodeId", out var sn) ? sn.GetString() ?? ""
                                     : c.TryGetProperty("source", out var s) ? s.GetString() ?? ""
                                     : "";

                    // 兼容 targetNodeId / target 两种字段名
                    var targetNodeId = c.TryGetProperty("targetNodeId", out var tn) ? tn.GetString() ?? ""
                                     : c.TryGetProperty("target", out var t) ? t.GetString() ?? ""
                                     : "";

                    if (string.IsNullOrEmpty(sourceNodeId) || string.IsNullOrEmpty(targetNodeId))
                        continue;

                    var sourcePortId = c.TryGetProperty("sourcePortId", out var sp)
                        ? sp.GetString() ?? "" : "";

                    sourcePortId = ResolvePortId(graph, sourceNodeId, sourcePortId, targetNodeId);

                    var conn = new FlowConnection
                    {
                        Id = c.TryGetProperty("id", out var ci)
                                 ? ci.GetString() ?? Guid.NewGuid().ToString()
                                 : Guid.NewGuid().ToString(),
                        SourceNodeId = sourceNodeId,
                        SourcePortId = sourcePortId,
                        TargetNodeId = targetNodeId,
                        Label = c.TryGetProperty("label", out var lb)
                                    ? lb.GetString() ?? "" : ""
                    };

                    graph.Connections.Add(conn);
                }
            }
            // 4. 如果 AI 没有提供有效坐标（全部堆叠），则执行自动布局
            if (NeedsAutoLayout(graph))
                AutoLayout(graph);

            _logService.AddLog("GenerateService",
    $"解析完成: {graph.Nodes.Count} 个节点, {graph.Connections.Count} 条连线\n" +
    string.Join("\n", graph.Nodes.Select(n => $"  [{n.Type}] {n.Id} - {n.Title}")),
    "debug");
        }
        catch (Exception ex)
        {
            graph.Name = "解析失败，生成默认流程";
            CreateDefaultGraph(graph);
            _logService.AddLog("GenerateService",
                $"JSON 解析异常: {ex.Message}", "error");
        }

        return graph;
    }

    /// <summary>
    /// 判断是否需要自动布局：坐标全部相同或超出半数节点没有坐标偏移
    /// </summary>
    private static bool NeedsAutoLayout(FlowModel graph)
    {
        if (graph.Nodes.Count <= 1) return false;

        var distinctX = graph.Nodes.Select(n => n.X).Distinct().Count();
        var distinctY = graph.Nodes.Select(n => n.Y).Distinct().Count();

        // 如果 X 坐标全部一样，说明 AI 没有提供有效布局
        return distinctX <= 1 && distinctY <= 1;
    }

    /// <summary>
    /// 解析并修复 sourcePortId：
    /// - 条件节点根据 label 或目标节点在图中的位置推断 true/false
    /// - 普通节点取第一个输出端口
    /// </summary>
    private static string ResolvePortId(
        FlowModel graph,
        string sourceNodeId,
        string sourcePortId,
        string targetNodeId)
    {
        var srcNode = graph.Nodes.FirstOrDefault(n => n.Id == sourceNodeId);
        if (srcNode == null) return sourcePortId;

        // 端口存在且合法，直接使用
        if (!string.IsNullOrEmpty(sourcePortId)
            && srcNode.OutputPorts.Any(p => p.Id == sourcePortId))
            return sourcePortId;

        // 条件节点：尝试推断 true/false
        if (srcNode.Type == NodeType.Condition)
        {
            // AI 可能把 sourcePortId 写成 "true"/"false" 而非完整 Id
            if (sourcePortId == "true" || sourcePortId == $"{sourceNodeId}_true")
                return $"{sourceNodeId}_true";
            if (sourcePortId == "false" || sourcePortId == $"{sourceNodeId}_false")
                return $"{sourceNodeId}_false";

            // 没有线索时：第一条连线走 true，第二条走 false
            var existingConns = graph.Connections.Count(c => c.SourceNodeId == sourceNodeId);
            return existingConns == 0
                ? $"{sourceNodeId}_true"
                : $"{sourceNodeId}_false";
        }

        // 循环节点：区分循环体 / 退出
        if (srcNode.Type == NodeType.Loop)
        {
            string lowered = (sourcePortId ?? "").ToLowerInvariant();
            if (lowered is "loop" or "body" or "循环" or "循环体"
                || lowered.EndsWith("_loop") || lowered.Contains("body"))
                return $"{sourceNodeId}_loop";

            if (lowered is "out" or "exit" or "done" or "退出" or "结束"
                || lowered.EndsWith("_out"))
                return $"{sourceNodeId}_out";

            var loopConns = graph.Connections.Count(c => c.SourceNodeId == sourceNodeId);
            return loopConns == 0 ? $"{sourceNodeId}_loop" : $"{sourceNodeId}_out";
        }

        // 分支节点：允许 AI 直接写 case label
        if (srcNode.Type == NodeType.Switch)
        {
            var switchPort = srcNode.OutputPorts.FirstOrDefault(p =>
                string.Equals(p.Id, sourcePortId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Label, sourcePortId, StringComparison.OrdinalIgnoreCase));

            if (switchPort != null) return switchPort.Id;
        }

        // 其他节点：取第一个输出端口
        return srcNode.OutputPorts.FirstOrDefault()?.Id ?? $"{sourceNodeId}_out";
    }

    private static string SanitizePortKey(string? value)
    {
        string key = (value ?? "").Trim();
        if (string.IsNullOrEmpty(key)) return "case";

        var sb = new System.Text.StringBuilder();
        foreach (char ch in key)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-')
                sb.Append(ch);
        }

        return sb.Length == 0 ? "case" : sb.ToString();
    }

    // 自动布局（层次化排列）
    public void AutoLayout(FlowModel graph)
    {
        if (graph.Nodes.Count == 0) return;

        //const double baseOffset = 10000;
        const double baseOffset = 0;
        const double xGap = 280;
        const double yGap = 160;

        var levels = new Dictionary<string, int>();

        void Dfs(string nodeId, int level, HashSet<string> path)
        {
            if (path.Contains(nodeId)) return;

            if (levels.TryGetValue(nodeId, out var existing) && level <= existing)
                return;

            levels[nodeId] = level;
            path.Add(nodeId);

            foreach (var next in graph.Connections
                .Where(c => c.SourceNodeId == nodeId)
                .Select(c => c.TargetNodeId))
            {
                Dfs(next, level + 1, new HashSet<string>(path));
            }
        }

        var hasIncoming = graph.Connections.Select(c => c.TargetNodeId).ToHashSet();
        var roots = graph.Nodes.Where(n => !hasIncoming.Contains(n.Id)).ToList();

        if (roots.Count == 0)
            roots = graph.Nodes.Where(n => n.Type == NodeType.Start).ToList();
        if (roots.Count == 0)
            roots = graph.Nodes.Take(1).ToList();

        foreach (var r in roots)
            Dfs(r.Id, 0, new HashSet<string>());

        foreach (var n in graph.Nodes)
            if (!levels.ContainsKey(n.Id)) levels[n.Id] = 0;

        foreach (var levelGroup in levels.GroupBy(kv => kv.Value).OrderBy(g => g.Key))
        {
            var nodesInLevel = levelGroup.ToList();
            double columnHeight = (nodesInLevel.Count - 1) * yGap;

            for (int i = 0; i < nodesInLevel.Count; i++)
            {
                var node = graph.Nodes.FirstOrDefault(n => n.Id == nodesInLevel[i].Key);
                if (node == null) continue;

                node.X = baseOffset + levelGroup.Key * xGap;
                node.Y = baseOffset + 300 - columnHeight / 2.0 + i * yGap;
            }
        }
    }

    private static void AutoGeneratePorts(FlowNode node)
    {
        node.OutputPorts.Clear();

        switch (node.Type)
        {
            case NodeType.Condition:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_true",
                    Label = "true",
                    PortType = ConnectorType.TrueOutput,
                    OwnerNodeId = node.Id
                });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_false",
                    Label = "false",
                    PortType = ConnectorType.FalseOutput,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.Switch:
                // Switch 的 case 端口来自 config.switchCases，最后追加 default
                foreach (var c in node.Config.SwitchCases)
                {
                    node.OutputPorts.Add(new NodePort
                    {
                        Id = $"{node.Id}_{SanitizePortKey(c.Value)}",
                        Label = string.IsNullOrWhiteSpace(c.Label) ? c.Value : c.Label,
                        PortType = ConnectorType.Output,
                        OwnerNodeId = node.Id
                    });
                }
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_default",
                    Label = "default",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.Loop:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_loop",
                    Label = "循环体",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_out",
                    Label = "退出循环",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.Parallel:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_p1",
                    Label = "分支1",
                    PortType = ConnectorType.ParallelOutput,
                    OwnerNodeId = node.Id
                });
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_p2",
                    Label = "分支2",
                    PortType = ConnectorType.ParallelOutput,
                    OwnerNodeId = node.Id
                });
                break;

            case NodeType.End:
                // End 节点无输出端口
                break;

            default:
                node.OutputPorts.Add(new NodePort
                {
                    Id = $"{node.Id}_out",
                    Label = "→",
                    PortType = ConnectorType.Output,
                    OwnerNodeId = node.Id
                });
                break;
        }

        node.InputPort.OwnerNodeId = node.Id;
    }

    private FlowNode ParseNode(JsonElement n)
    {
        var node = new FlowNode
        {
            Id = n.TryGetProperty("id", out var id)
                 ? id.GetString() ?? Guid.NewGuid().ToString()
                 : Guid.NewGuid().ToString(),

            // 兼容 title / label / name 三种字段名
            Title = n.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString())
                    ? t.GetString()!
                    : n.TryGetProperty("label", out var lb) && !string.IsNullOrWhiteSpace(lb.GetString())
                    ? lb.GetString()!
                    : n.TryGetProperty("name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString())
                    ? nm.GetString()!
                    : "节点",

            X = n.TryGetProperty("x", out var x) ? x.GetDouble() : 100,
            Y = n.TryGetProperty("y", out var y) ? y.GetDouble() : 300,
        };

        // type 解析
        if (n.TryGetProperty("type", out var tp))
        {

            var typeStr = tp.GetString();
            _logService.AddLog("ParseNode", $"节点 {node.Id} type 字段值: '{typeStr}'", "debug");
            node.Type = tp.GetString() switch
            {
                "Start" => NodeType.Start,
                "End" => NodeType.End,
                "HttpRequest" => NodeType.HttpRequest,
                "Login" => NodeType.Login,
                "Assertion" => NodeType.Assertion,
                "Condition" => NodeType.Condition,
                "Switch" => NodeType.Switch,
                "Parallel" => NodeType.Parallel,
                "ParallelJoin" => NodeType.ParallelJoin,
                "Loop" => NodeType.Loop,
                "Delay" => NodeType.Delay,
                "Log" => NodeType.Log,
                "Script" => NodeType.Script,
                "AiStep" => NodeType.AiStep,
                "SetVariable" => NodeType.SetVariable,
                "Extractor" => NodeType.Extractor,
                "Database" => NodeType.Database,
                "JsonProcess" => NodeType.JsonProcess,
                "SubFlow" => NodeType.SubFlow,
                "Mqtt" => NodeType.Mqtt,
                "WebSocket" => NodeType.WebSocket,
                "FileData" or "File" or "DataFile" => NodeType.FileData,
                "Process" or "Shell" or "Command" => NodeType.Process,
                "TcpUdp" or "Tcp" or "Udp" or "Socket" => NodeType.TcpUdp,
                "Kafka" => NodeType.Kafka,
                // 工业协议一律归到通用协议节点：类型名由注册表按 key/显示名/别名宽松匹配，
                // 以后新增协议（OPC UA、IEC104…）不用回到这张表里加一行。
                "Protocol" => NodeType.Protocol,
                _ when ProtocolRegistry.Find(tp.GetString()) != null => NodeType.Protocol,
                "BrowserOpen" => NodeType.BrowserOpen,
                "Navigate" => NodeType.Navigate,
                "FindElement" => NodeType.FindElement,
                "Click" => NodeType.Click,
                "Input" => NodeType.Input,
                "Form" => NodeType.Form,
                "Select" => NodeType.Select,
                "UploadFile" => NodeType.UploadFile,
                "WaitElement" => NodeType.WaitElement,
                "Scroll" => NodeType.Scroll,
                "GetText" => NodeType.GetText,
                "GetAttribute" => NodeType.GetAttribute,
                "Screenshot" => NodeType.Screenshot,
                "CloseBrowser" => NodeType.CloseBrowser,
                "Trigger" => NodeType.Trigger,
                _ => NodeType.Log
            };
        }
        else
        {
            _logService.AddLog("ParseNode", $"节点 {node.Id} 没有 type 字段，原始JSON: {n}", "debug");
        }

        // 兼容 config / properties 两种配置容器
        var hasCfg = n.TryGetProperty("config", out var cfg);
        if (!hasCfg)
            hasCfg = n.TryGetProperty("properties", out cfg);

        if (hasCfg)
        {
            // HTTP — 兼容 httpMethod/method、httpUrl/url、httpBody/body
            node.Config.HttpMethod = GetString(cfg, "httpMethod", "method") ?? "GET";
            node.Config.HttpUrl = GetString(cfg, "httpUrl", "url") ?? "";
            node.Config.HttpBody = GetString(cfg, "httpBody", "body") ?? "";

            if (cfg.TryGetProperty("httpHeaders", out var hh) && hh.ValueKind == JsonValueKind.Array)
            {
                foreach (var header in hh.EnumerateArray())
                {
                    var key = header.TryGetProperty("key", out var hk) ? hk.GetString() ?? "" : "";
                    var val = header.TryGetProperty("value", out var hv) ? hv.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(key))
                        node.Config.HttpHeaders.Add(new KeyValueEntry { Key = key, Value = val, IsEnabled = true });
                }
            }

            // Login — 兼容 loginUrl/targetUrl/url
            node.Config.LoginUrl = GetString(cfg, "loginUrl", "targetUrl", "url") ?? "";
            node.Config.Username = GetString(cfg, "username", "user", "account") ?? "";
            node.Config.Password = GetString(cfg, "password", "pass", "pwd") ?? "";
            node.Config.TokenPath = GetString(cfg, "tokenPath", "tokenJsonPath") ?? "$.data.token";

            // Assertion — 兼容 assertPath/path/jsonPath、assertExpected/expectedValue/expected
            node.Config.AssertPath = GetString(cfg, "assertPath", "path", "jsonPath", "actual") ?? "";
            node.Config.AssertOperator = NormalizeAssertOperator(
                GetString(cfg, "assertOperator", "assertionType", "operator"));
            node.Config.AssertExpected = GetString(cfg, "assertExpected", "expectedValue", "expected") ?? "";

            // Condition — 兼容 conditionExpression / variable+operator+value 拼接
            var condExpr = GetString(cfg, "conditionExpression");
            if (string.IsNullOrWhiteSpace(condExpr))
            {
                var variable = GetString(cfg, "variable") ?? "";
                var op = GetString(cfg, "operator") ?? "";
                var val = cfg.TryGetProperty("value", out var vEl) ? vEl.ToString() : "";
                if (!string.IsNullOrWhiteSpace(variable))
                    condExpr = $"{variable} {op} {val}";
            }
            node.Config.ConditionExpression = condExpr ?? "";
            node.Config.SwitchExpression = GetString(cfg, "switchExpression") ?? "";

            // SetVariable
            node.Config.VariableName = GetString(cfg, "variableName") ?? "";
            node.Config.VariableValue = GetString(cfg, "variableValue") ?? "";

            // Extractor
            node.Config.ExtractorType = GetString(cfg, "extractorType") ?? "JsonPath";
            node.Config.ExtractorPattern = GetString(cfg, "extractorPattern") ?? "";
            node.Config.ExtractorSource = GetString(cfg, "extractorSource") ?? "__last_response__";
            node.Config.OutputVariable = GetString(cfg, "outputVariable") ?? "";

            // Delay — 兼容 delayMs / duration；duration 大于 1000 视为毫秒，否则按秒
            if (cfg.TryGetProperty("delayMs", out var dm))
            {
                node.Config.DelayMs = (int)Math.Max(0, dm.GetDouble());
            }
            else if (cfg.TryGetProperty("duration", out var dur))
            {
                double duration = dur.ValueKind == JsonValueKind.Number
                    ? dur.GetDouble()
                    : double.TryParse(dur.ToString(), out var parsed) ? parsed : 0;
                node.Config.DelayMs = (int)Math.Max(0, duration >= 1000 ? duration : duration * 1000);
            }

            // Log
            node.Config.LogMessage = GetString(cfg, "logMessage") ?? "";
            node.Config.LogLevel = GetString(cfg, "logLevel") ?? "Info";

            // Script
            node.Config.ScriptCode = GetString(cfg, "scriptCode") ?? "";

            // Loop
            if (cfg.TryGetProperty("loopCount", out var lc)) node.Config.LoopCount = lc.GetInt32();
            node.Config.LoopMode = GetString(cfg, "loopMode") ?? "Count";
            node.Config.LoopVariable = GetString(cfg, "loopVariable") ?? "";
            node.Config.LoopDataSource = GetString(cfg, "loopDataSource") ?? "";

            // SubFlow
            node.Config.SubFlowId = GetString(cfg, "subFlowId") ?? "";

            // MQTT
            node.Config.MqttOperation = GetString(cfg, "mqttOperation") ?? "Connect";
            node.Config.MqttConnectionName = GetString(cfg, "mqttConnectionName", "connectionName") ?? "mqtt1";
            node.Config.MqttServer = GetString(cfg, "mqttServer", "broker") ?? "mqtt://127.0.0.1:1883";
            node.Config.MqttClientId = GetString(cfg, "mqttClientId", "clientId") ?? "";
            node.Config.MqttUsername = GetString(cfg, "mqttUsername") ?? "";
            node.Config.MqttPassword = GetString(cfg, "mqttPassword") ?? "";
            node.Config.MqttTopic = GetString(cfg, "mqttTopic", "topic") ?? "";
            node.Config.MqttPayload = GetString(cfg, "mqttPayload", "payload") ?? "";
            var qosText = GetString(cfg, "mqttQos", "qos");
            if (int.TryParse(qosText, out var mqttQos))
                node.Config.MqttQos = Math.Clamp(mqttQos, 0, 2);
            var retainText = GetString(cfg, "mqttRetain", "retain");
            if (bool.TryParse(retainText, out var mqttRetain))
                node.Config.MqttRetain = mqttRetain;
            var mqttTimeout = GetString(cfg, "mqttTimeoutMs");
            if (int.TryParse(mqttTimeout, out var mqttTimeoutMs) && mqttTimeoutMs > 0)
                node.Config.MqttTimeoutMs = mqttTimeoutMs;

            // 通用协议节点(Modbus TCP / 西门子 S7 / 后续协议):字段名由描述子决定,这里不认协议
            if (node.Type == NodeType.Protocol)
                ApplyProtocolConfig(node, cfg);

            // WebSocket
            node.Config.WsOperation = GetString(cfg, "wsOperation") ?? "Connect";
            node.Config.WsConnectionName = GetString(cfg, "wsConnectionName", "connectionName") ?? "ws1";
            node.Config.WsUrl = GetString(cfg, "wsUrl", "url") ?? "";
            node.Config.WsSubProtocol = GetString(cfg, "wsSubProtocol", "subProtocol") ?? "";
            node.Config.WsSendMessage = GetString(cfg, "wsSendMessage", "message") ?? "";
            var wsTimeout = GetString(cfg, "wsTimeoutMs");
            if (int.TryParse(wsTimeout, out var wsTimeoutMs) && wsTimeoutMs > 0)
                node.Config.WsTimeoutMs = wsTimeoutMs;

            if (cfg.TryGetProperty("wsHeaders", out var wsHeaders) || cfg.TryGetProperty("headers", out wsHeaders))
            {
                if (wsHeaders.ValueKind == JsonValueKind.Array)
                {
                    var lines = new StringBuilder();
                    foreach (var header in wsHeaders.EnumerateArray())
                    {
                        string key = header.TryGetProperty("key", out var hk) ? hk.GetString() ?? "" : "";
                        string val = header.TryGetProperty("value", out var hv) ? hv.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(key)) lines.AppendLine($"{key}: {val}");
                    }
                    node.Config.WsHeaders = lines.ToString().TrimEnd();
                }
                else if (wsHeaders.ValueKind == JsonValueKind.String)
                {
                    node.Config.WsHeaders = wsHeaders.GetString() ?? "";
                }
            }

            // FileData
            node.Config.FileOperation = GetString(cfg, "fileOperation", "fileOp") ?? "Read";
            node.Config.FilePath = GetString(cfg, "filePath", "path", "fileName") ?? "";
            node.Config.FileFormat = GetString(cfg, "fileFormat", "format") ?? "Auto";
            node.Config.FileEncoding = GetString(cfg, "fileEncoding", "encoding") ?? "UTF-8";
            node.Config.FileCsvDelimiter = GetString(cfg, "fileCsvDelimiter", "delimiter") ?? ",";
            node.Config.FileSheet = GetString(cfg, "fileSheet", "sheet") ?? "";
            node.Config.FileData = GetString(cfg, "fileData", "fileContent", "content") ?? "";
            var hasHeaderText = GetString(cfg, "fileHasHeader", "hasHeader");
            if (bool.TryParse(hasHeaderText, out var fileHasHeader))
                node.Config.FileHasHeader = fileHasHeader;

            // Process
            node.Config.ProcessCommand = GetString(cfg, "processCommand", "command") ?? "";
            node.Config.ProcessArguments = GetString(cfg, "processArguments", "arguments", "args") ?? "";
            node.Config.ProcessWorkingDirectory =
                GetString(cfg, "processWorkingDirectory", "workingDirectory", "cwd") ?? "";
            var useShellText = GetString(cfg, "processUseShell", "useShell");
            if (bool.TryParse(useShellText, out var useShell))
                node.Config.ProcessUseShell = useShell;
            var processTimeout = GetString(cfg, "processTimeoutMs");
            if (int.TryParse(processTimeout, out var processTimeoutMs) && processTimeoutMs > 0)
                node.Config.ProcessTimeoutMs = processTimeoutMs;
            var failOnNonZeroText = GetString(cfg, "processFailOnNonZero", "failOnNonZero");
            if (bool.TryParse(failOnNonZeroText, out var failOnNonZero))
                node.Config.ProcessFailOnNonZero = failOnNonZero;

            // TCP / UDP
            node.Config.SocketProtocol = GetString(cfg, "socketProtocol", "protocol") ?? "TCP";
            node.Config.SocketOperation = GetString(cfg, "socketOperation", "socketOp") ?? "Connect";
            node.Config.SocketConnectionName =
                GetString(cfg, "socketConnectionName") ?? "tcp1";
            node.Config.SocketHost = GetString(cfg, "socketHost", "host") ?? "127.0.0.1";
            node.Config.SocketData = GetString(cfg, "socketData", "data") ?? "";
            node.Config.SocketEncoding = GetString(cfg, "socketEncoding", "encoding") ?? "UTF8";
            node.Config.SocketTerminator = GetString(cfg, "socketTerminator", "terminator") ?? "\\n";
            var socketPort = GetString(cfg, "socketPort", "port");
            if (int.TryParse(socketPort, out var socketPortValue))
                node.Config.SocketPort = socketPortValue;
            var socketLocalPort = GetString(cfg, "socketLocalPort", "localPort");
            if (int.TryParse(socketLocalPort, out var socketLocalPortValue))
                node.Config.SocketLocalPort = socketLocalPortValue;
            var socketTimeout = GetString(cfg, "socketTimeoutMs");
            if (int.TryParse(socketTimeout, out var socketTimeoutMs) && socketTimeoutMs > 0)
                node.Config.SocketTimeoutMs = socketTimeoutMs;

            // Kafka
            node.Config.KafkaOperation = GetString(cfg, "kafkaOperation", "kafkaOp") ?? "Produce";
            node.Config.KafkaConnectionName = GetString(cfg, "kafkaConnectionName") ?? "kafka1";
            node.Config.KafkaBootstrapServers =
                GetString(cfg, "kafkaBootstrapServers", "bootstrapServers") ?? "";
            node.Config.KafkaTopic = GetString(cfg, "kafkaTopic") ?? "";
            node.Config.KafkaKey = GetString(cfg, "kafkaKey", "key") ?? "";
            node.Config.KafkaMessage = GetString(cfg, "kafkaMessage", "message") ?? "";
            node.Config.KafkaGroupId = GetString(cfg, "kafkaGroupId", "groupId") ?? "flow-test";
            node.Config.KafkaSecurityProtocol =
                GetString(cfg, "kafkaSecurityProtocol", "securityProtocol") ?? "Plaintext";
            node.Config.KafkaUsername = GetString(cfg, "kafkaUsername", "saslUsername") ?? "";
            node.Config.KafkaPassword = GetString(cfg, "kafkaPassword", "saslPassword") ?? "";
            node.Config.KafkaAutoOffsetReset =
                GetString(cfg, "kafkaAutoOffsetReset", "autoOffsetReset") ?? "Latest";
            var kafkaTimeout = GetString(cfg, "kafkaTimeoutMs");
            if (int.TryParse(kafkaTimeout, out var kafkaTimeoutMs) && kafkaTimeoutMs > 0)
                node.Config.KafkaTimeoutMs = kafkaTimeoutMs;

            // Database
            node.Config.DbConnectionString = GetString(cfg, "dbConnectionString") ?? "";
            node.Config.SqlQuery = GetString(cfg, "sqlQuery") ?? "";
            node.Config.DbType = GetString(cfg, "dbType") ?? "PostgreSQL";

            // Browser / UI 自动化
            // Navigate/BrowserOpen 的地址兼容 navigateUrl/url/targetUrl/pageUrl/source;
            // 其余元素节点的 selector 兼容 selector/locator/element/target.
            node.Config.NavigateUrl = GetString(
                cfg, "navigateUrl", "url", "targetUrl", "pageUrl", "source") ?? "";
            node.Config.Selector = GetString(
                cfg, "selector", "locator", "element", "target") ?? "";
            node.Config.SelectorType = GetString(cfg, "selectorType") ?? "CSS";
            node.Config.InputValue = GetString(cfg, "inputValue", "text", "value") ?? "";
            node.Config.AttributeName = GetString(cfg, "attributeName", "attribute", "attr") ?? "";
            node.Config.ScreenshotPath = GetString(cfg, "screenshotPath", "path", "fileName") ?? "";
            node.Config.SelectValue = GetString(cfg, "selectValue", "value", "option") ?? "";
            node.Config.UploadFilePath = GetString(cfg, "uploadFilePath", "filePath", "path") ?? "";
            node.Config.ScrollDirection = GetString(cfg, "scrollDirection", "direction") ?? "Down";

            if (cfg.TryGetProperty("scrollAmount", out var samt))
                node.Config.ScrollAmount = (int)samt.GetDouble();

            var waitTimeout = GetString(cfg, "waitTimeout", "timeoutMs", "timeout");
            if (int.TryParse(waitTimeout, out var wt) && wt > 0)
                node.Config.WaitTimeout = wt;

            node.Config.BrowserType = GetString(cfg, "browserType", "browser") ?? "Chrome";

            // Switch 分支:生成 case 端口
            if (cfg.TryGetProperty("switchCases", out var sc) && sc.ValueKind == JsonValueKind.Array)
            {
                node.Config.SwitchCases.Clear();
                foreach (var item in sc.EnumerateArray())
                {
                    node.Config.SwitchCases.Add(new SwitchCase
                    {
                        Label = item.TryGetProperty("label", out var sl) ? sl.GetString() ?? "" : "case",
                        Value = item.TryGetProperty("value", out var sv) ? sv.ToString() : ""
                    });
                }
            }

            // Form 行数据
            if (cfg.TryGetProperty("form", out var form) && form.ValueKind == JsonValueKind.Array)
            {
                node.Config.Form.Clear();
                foreach (var item in form.EnumerateArray())
                {
                    node.Config.Form.Add(new FormData
                    {
                        Username = item.TryGetProperty("username", out var fu) ? fu.GetString() ?? "" : "",
                        Password = item.TryGetProperty("password", out var fp) ? fp.GetString() ?? "" : "",
                        Email = item.TryGetProperty("email", out var fe) ? fe.GetString() ?? "" : "",
                        Telephone = item.TryGetProperty("telephone", out var ft) ? ft.GetString() ?? "" : ""
                    });
                }
            }

            // AI
            node.Config.AiPrompt = GetString(cfg, "aiPrompt") ?? "";
            node.Config.AiExpectedOutput = GetString(cfg, "aiExpectedOutput") ?? "";

            // 标题超过 12 个字符时加宽
            node.Width = node.Title.Length > 12 ? 220 : 180;
        }

        return node;
    }

    /// <summary>把 AI 常用的断言操作符别名归一化为引擎可识别的名称.</summary>
    private static string NormalizeAssertOperator(string? op)
    {
        string key = (op ?? "").Trim().ToLowerInvariant()
            .Replace("-", "")
            .Replace("_", "")
            .Replace(" ", "");

        return key switch
        {
            "" or "equals" or "eq" or "==" or "=" or "isequal" or "equal" => "equals",
            "notequals" or "ne" or "!=" or "isnotequal" => "notEquals",
            "contains" or "include" => "contains",
            "notcontains" => "notContains",
            "startswith" => "startsWith",
            "endswith" => "endsWith",
            "notempty" or "isnotempty" => "notEmpty",
            "empty" or "isempty" => "empty",
            "regex" or "regexmatch" or "matches" or "match" => "regex",
            "greaterthan" or "gt" or ">" => "greaterThan",
            "lessthan" or "lt" or "<" => "lessThan",
            "greaterorequal" or "gte" or ">=" => "greaterOrEqual",
            "lessorequal" or "lte" or "<=" => "lessOrEqual",
            "statuscode" or "httpstatus" => "statusCode",
            "true" or "istrue" => "isTrue",
            "false" or "isfalse" => "isFalse",
            _ => op?.Trim() ?? "equals"
        };
    }

    /// <summary>
    /// 协议节点的 config 解析:只认 protocol / operation / connectionName / timeoutMs / params,
    /// 具体有哪些参数由描述子声明,所以新增协议不用回到这里加分支.
    /// </summary>
    private static void ApplyProtocolConfig(FlowNode node, JsonElement cfg)
    {
        var descriptor = ProtocolRegistry.Find(GetString(cfg, "protocol", "protocolKey", "protocolName"))?.Descriptor;
        if (descriptor == null) return;

        node.Config.ProtocolKey = descriptor.Key;
        node.Config.ProtocolOperation = GetString(cfg, "operation", "protocolOperation")
                                        ?? descriptor.Operations.FirstOrDefault()?.Key ?? "";
        node.Config.ProtocolConnectionName = GetString(cfg, "connectionName", "protocolConnectionName")
                                             ?? descriptor.DefaultConnectionName;
        var protocolTimeout = GetString(cfg, "timeoutMs", "protocolTimeoutMs");
        if (int.TryParse(protocolTimeout, out var protocolTimeoutMs) && protocolTimeoutMs > 0)
            node.Config.ProtocolTimeoutMs = protocolTimeoutMs;
        node.Config.OutputVariable = GetString(cfg, "outputVariable") ?? "protocol_value";

        var op = descriptor.FindOperation(node.Config.ProtocolOperation);
        foreach (var p in ProtocolFields.VisibleParams(descriptor, op?.Key))
        {
            var raw = ReadProtocolParam(cfg, p.Key);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var entry = node.Config.ProtocolParams.FirstOrDefault(
                e => string.Equals(e.Key, p.Key, StringComparison.OrdinalIgnoreCase));
            if (entry == null) node.Config.ProtocolParams.Add(new KeyValueEntry { Key = p.Key, Value = raw });
            else entry.Value = raw;
        }
    }

    /// <summary>参数值允许写在 params 对象里,也允许像模型常写的那样直接平铺在 config 上.</summary>
    private static string? ReadProtocolParam(JsonElement cfg, string key)
    {
        foreach (var bag in new[] { "params", "protocolParams", "parameters" })
        {
            if (cfg.TryGetProperty(bag, out var obj) && obj.ValueKind == JsonValueKind.Object
                && obj.TryGetProperty(key, out var nested))
                return Nested(cfg, nested);
        }
        if (cfg.TryGetProperty(key, out var flat) && flat.ValueKind != JsonValueKind.Object
            && flat.ValueKind != JsonValueKind.Array)
            return flat.ValueKind == JsonValueKind.String ? flat.GetString() : flat.ToString();
        return null;
    }

    private static string? Nested(JsonElement cfg, JsonElement value)
        => value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();

    /// <summary>
    /// 按优先级依次尝试多个字段名,返回第一个非空字符串值.
    /// </summary>
    private static string? GetString(JsonElement el, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (el.TryGetProperty(key, out var prop))
            {
                var val = prop.ValueKind == JsonValueKind.String
                    ? prop.GetString()
                    : prop.ToString(); // 非字符串类型转成字符串
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }
        }
        return null;
    }

    private static void CreateDefaultGraph(FlowModel graph)
    {
        graph.Nodes.Clear();
        graph.Connections.Clear();

        const double baseX = 10100;
        const double baseY = 10300;

        var start = new FlowNode
        {
            Id = "default_start",
            Type = NodeType.Start,
            Title = "开始",
            X = baseX,
            Y = baseY
        };

        var login = new FlowNode
        {
            Id = "default_login",
            Type = NodeType.Login,
            Title = "登录",
            X = baseX + 280,
            Y = baseY,
            Config = { LoginUrl = "/api/login", Username = "admin", Password = ""   /* ★ 2026-11-18:默认口令已清(空=待填) */, TokenPath = "$.data.token" }
        };

        var request = new FlowNode
        {
            Id = "default_request",
            Type = NodeType.HttpRequest,
            Title = "发送请求",
            X = baseX + 560,
            Y = baseY,
            Config = { HttpMethod = "GET", HttpUrl = "/api/health", OutputVariable = "health_response" }
        };

        var assertion = new FlowNode
        {
            Id = "default_assertion",
            Type = NodeType.Assertion,
            Title = "断言状态码",
            X = baseX + 840,
            Y = baseY,
            Config = { AssertPath = "__last_status_code__", AssertOperator = "equals", AssertExpected = "200" }
        };

        var end = new FlowNode
        {
            Id = "default_end",
            Type = NodeType.End,
            Title = "结束",
            X = baseX + 1120,
            Y = baseY
        };

        var allNodes = new[] { start, login, request, assertion, end };
        foreach (var node in allNodes)
        {
            AutoGeneratePorts(node);
            graph.Nodes.Add(node);
        }

        graph.Connections.Add(new FlowConnection
        {
            Id = Guid.NewGuid().ToString(),
            SourceNodeId = start.Id,
            SourcePortId = $"{start.Id}_out",
            TargetNodeId = login.Id
        });
        graph.Connections.Add(new FlowConnection
        {
            Id = Guid.NewGuid().ToString(),
            SourceNodeId = login.Id,
            SourcePortId = $"{login.Id}_out",
            TargetNodeId = request.Id
        });
        graph.Connections.Add(new FlowConnection
        {
            Id = Guid.NewGuid().ToString(),
            SourceNodeId = request.Id,
            SourcePortId = $"{request.Id}_out",
            TargetNodeId = assertion.Id
        });
        graph.Connections.Add(new FlowConnection
        {
            Id = Guid.NewGuid().ToString(),
            SourceNodeId = assertion.Id,
            SourcePortId = $"{assertion.Id}_out",
            TargetNodeId = end.Id
        });
    }

    /// <summary>
    /// 清理 AI 响应中多余的 markdown 标记,提取纯 JSON
    /// </summary>
    private static string CleanJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";

        // 去掉 ```json ... ``` 或 ``` ... ```
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');

        if (start >= 0 && end > start)
            return raw.Substring(start, end - start + 1);

        return raw.Trim();
    }

    #endregion

    #region 工作流结构校验器
    // 这些校验器在评分闸门之前跑:返回 null 表示结构合格,返回文本表示不合格(按 0 分打回).
    // 目的是拦住"AI 审计给了高分但内容根本解析不了"的情况——JSON 类任务最容易踩这个坑.

    /// <summary>JSON 数组校验(测试用例 / 冒烟用例 / 业务场景 / 测试接口).</summary>
    private string? ValidateJsonArray(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "内容为空";

        var clean = _docService.CleanJsonResponse(content);

        try
        {
            var token = Newtonsoft.Json.Linq.JToken.Parse(clean);
            if (token is not Newtonsoft.Json.Linq.JArray array)
                return "顶层不是 JSON 数组（必须以 [ 开头）";

            if (array.Count == 0) return "JSON 数组为空，没有生成任何条目";

            return null;
        }
        catch (Exception ex)
        {
            return "JSON 解析失败：" + ex.Message;
        }
    }

    /// <summary>思维导图 Markdown 校验:必须含标题层级,否则解析不出节点.</summary>
    private static string? ValidateMindMapMarkdown(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "内容为空";

        bool hasHeading = content
            .Split('\n')
            .Any(l => l.TrimStart().StartsWith("#", StringComparison.Ordinal));

        return hasHeading ? null : "缺少 Markdown 标题（# 层级），无法解析为脑图节点";
    }

    /// <summary>普通 Markdown 文档校验(测试报告).</summary>
    private static string? ValidateMarkdownDocument(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "内容为空";
        if (content.Trim().Length < 80) return "内容过短，疑似未正常生成";
        return null;
    }

    /// <summary>脚本代码校验:拦掉"抱歉,我无法…"这类拒答与空输出.</summary>
    private static string? ValidateScriptCode(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "内容为空";

        var trimmed = content.Trim();
        if (trimmed.StartsWith("抱歉") || trimmed.StartsWith("我无法") || trimmed.StartsWith("无法"))
            return "AI 拒绝生成，返回的是说明文字而非代码";

        return trimmed.Split('\n').Length < 3 ? "代码行数过少，疑似未正常生成" : null;
    }

    /// <summary>测试流程 JSON 校验:能解析出节点才算合格.</summary>
    private string? ValidateFlowJson(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "内容为空";

        try
        {
            var graph = ParseGraphJson(CleanJson(content));
            return graph.Nodes.Count == 0 ? "解析后节点为空" : null;
        }
        catch (Exception ex)
        {
            return "流程 JSON 解析失败：" + ex.Message;
        }
    }

    #endregion

    #region workflow

    /// <summary>
    /// 人工审核端口(仅 RequireHumanApproval 的工作流会用到).
    ///
    /// <para>★ 2026-11-18(无人值守第 1 项):**不再无限等待**.策略见 <see cref="PlanApprovalPolicy"/>;
    /// 等人最多 timeoutSec,超时按当前稿放行并把"未人工审核"写进方案头;配置成 block 则判失败.</para>
    ///
    /// <para>旧实现是裸 <c>await tcs.Task</c> + <c>Dispatcher.Invoke</c>:人不在场时整条链
    /// 永久停在这里,而且不报错,不超时,不留痕迹 —— 看起来像"还在思考".</para>
    /// </summary>
    private async Task<HumanDecision> HandleApproval(TestPackage package)
    {
        var (decision, source) = await PlanApprovalPolicy.WaitAsync(
            (timeoutSec, ct) => OpenApprovalDialogAsync(package, timeoutSec, ct));

        _lastPlanApprovalSource = PlanApprovalPolicy.SourceToString(source);

        // 人工通过:把上一轮可能遗留的"未人工审核"标记去掉
        // (否则改完还挂着旧标记,等于对读者说谎)
        if (source == ApprovalSource.Human)
        {
            if (decision.Approved && package is not null)
                package.Content = PlanApprovalPolicy.PrependMarker(package.Content, ApprovalSource.Human, DateTime.Now);
            return decision;
        }

        if (source == ApprovalSource.Blocked)
        {
            _logService.AddLog("GenerateService",
                "[方案审核] 等待人工审核超时，且配置要求必须人工签字 ⇒ 本次生成判失败（未放行）。", "error");
            return decision;
        }

        if (decision.Approved && package is not null)
            package.Content = PlanApprovalPolicy.PrependMarker(package.Content, source, DateTime.Now);

        _logService.AddLog("GenerateService",
            $"[方案审核] {PlanApprovalPolicy.MarkerText(source, DateTime.Now)}", "warning");
        return decision;
    }

    /// <summary>
    /// 打开审核弹窗(**不阻塞调用线程**).
    ///
    /// <para>为什么必须是 <c>BeginInvoke</c>:<c>Dispatcher.Invoke</c> 是同步等待,弹窗一开就把
    /// 调用线程钉住,外层超时逻辑永远没有机会执行 —— 这正是"加了超时却依然挂住"的典型写法.</para>
    ///
    /// <para>无 UI 宿主(headless / 门禁)返回 null,由策略按"无人"处理,绝不"继续等".</para>
    /// </summary>
    private async Task<HumanDecision?> OpenApprovalDialogAsync(TestPackage package, int timeoutSec, CancellationToken ct)
    {
        // ★ 2026-11-22：有会话级审核通道就走它（Web = SSE 审批卡片）。
        //   以前这里只有 WPF 分支：无 UI 宿主里 Application.Current 为 null ⇒ 返回 null
        //   ⇒ PlanApprovalPolicy 按"无人值守"超时放行（方案头标 Review），
        //   表现是"网页上生成的方案从来没人真的审过"。
        if (ScopedPlanApproval.Current is { } channel)
        {
            try
            {
                return await channel.AskAsync(
                    new PlanApprovalAsk("测试方案审核", package?.Content ?? string.Empty, timeoutSec), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;      // 取消要如实抛出，不能伪装成"没人回答"
            }
            catch (Exception ex)
            {
                _logService.AddLog("GenerateService",
                    $"方案审核通道失败（按无人处理，不再等待）：{ex.Message}", "warning");
                return null;
            }
        }

        if (UiThread.Context is null || _dialogService is null)
            return null;

        // RunContinuationsAsynchronously:回调里 SetResult 时不要同步跑后续整条工作流
        var tcs = new TaskCompletionSource<HumanDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);

        UiThread.Run(() =>
        {
            try
            {
                var parameters = new DialogParameters
                {
                    { "Package", package },
                    { "TimeoutSec", timeoutSec },
                };

                _dialogService.ShowDialog("ApprovalView", parameters, result =>
                {
                    if (result.Result == ButtonResult.OK || result.Result == ButtonResult.Cancel)
                    {
                        tcs.TrySetResult(result.Parameters.GetValue<HumanDecision>("Decision"));
                    }
                    else
                    {
                        // 直接关闭窗口:按"没批准"处理(与旧实现一致)
                        tcs.TrySetResult(new HumanDecision { Approved = false, Feedback = "用户取消了操作" });
                    }
                });
            }
            catch (Exception ex)
            {
                _logService.AddLog("GenerateService",
                    $"审核弹窗打开失败（按无人处理，不再等待）：{ex.Message}", "warning");
                tcs.TrySetResult(null);
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// AI 审计:只评分,给建议,绝不改写内容(改写会让 JSON 类任务直接崩).
    /// 解析失败按 0 分处理,交由闸门决定打回还是放行.
    /// </summary>
    private async Task<AIReviewResult> RunAuditAsync(TestPackage package, CancellationToken ct = default)
    {
        // ★ 2026-12-10（P4 并行）：原来一个 prompt 审三个维度——串行思考互相干扰，且延迟是三次之和。
        //   拆成三路并行：每路独立 agent（AgentService 的 runGate 不允许同一实例并发，会串话），
        //   延迟取 max 而不是 sum。代价是 3 次调用（token 上升），这是 P4 的固有代价，
        //   换来的是"评审不再拖慢生成"——评审是延迟敏感环节。
        var swAudit = System.Diagnostics.Stopwatch.StartNew();
        var results = await Task.WhenAll(AuditViews.Select(v => RunSingleAuditAsync(package, v.Key, v.Requirement, ct)));
        swAudit.Stop();

        _logService.AddLog("GenerateService",
            $"[审计] 三路并行完成，耗时 {swAudit.Elapsed.TotalSeconds:F1}s（串行约 3 倍）", "info");
        LogGenTiming($"[审计] 三路并行 耗时={swAudit.Elapsed.TotalSeconds:F1}s");

        return MergeAudit(results);
    }

    /// <summary>单视角审计：只带自己的维度要求，避免三个维度互相干扰。</summary>
    private async Task<AIReviewResult> RunSingleAuditAsync(
        TestPackage package, string view, string requirement, CancellationToken ct)
    {
        var prompt = $$"""
请只从【{{view}}】这一个维度审计下面的内容，不要评论其它维度。
# 审计维度
{{view}}：{{requirement}}

# 原始需求
{{package.Requirement}}

# 待审计内容
{{package.Content}}

必须严格返回以下 JSON 格式，不得包含其他文字：
{
    "passed": true/false,
    "score": "0-100的数字",
    "suggestions": "改进建议"
}
""";

        try
        {
            var raw = await GetAuditAgent(view).SendAsync(prompt, ct);
            return JsonConvert.DeserializeObject<AIReviewResult>(CleanJson(raw))
                   ?? new AIReviewResult { Passed = false, Score = "0", Suggestions = $"{view}：审计返回为空" };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new AIReviewResult { Passed = false, Score = "0", Suggestions = $"{view}：审计调用失败 {ex.Message}" };
        }
    }

    /// <summary>
    /// 合并三路审计：任一维度不过 = 整体不过；整体分取**最低**（最差维度决定质量，保守）；
    /// 建议按维度拼接，用户能一眼看出是哪一维度提的。
    /// </summary>
    internal static AIReviewResult MergeAudit(AIReviewResult[] results)
    {
        var passed = results.All(r => r.Passed);
        var scores = results.Select(r => int.TryParse(r.Score, out var s) ? s : 0).ToList();
        var min = scores.Count > 0 ? scores.Min() : 0;
        var suggestions = string.Join("\n", results
            .Select((r, i) => string.IsNullOrWhiteSpace(r.Suggestions) ? "" : $"【{AuditViews[i].Key}】{r.Suggestions}")
            .Where(s => s.Length > 0));
        return new AIReviewResult { Passed = passed, Score = min.ToString(), Suggestions = suggestions };
    }

    /// <summary>
    /// 所有生成任务统一入口:生成 → AI 审计 → 评分闸门 →(不达标自动打回)→ 可选人工 → 输出.
    /// 返回值 Message 即最终内容(Markdown / JSON / 代码),由调用方继续解析与落盘.
    /// </summary>
    private async Task<GenerationResult> RunGenerationAsync(GenerationRequest request)
    {
        // ★ 2026-11-29(checkpoint)：生成是分钟级长任务，而且可能长时间挂在"等人工审批"上。
        //   开 checkpoint 后，进程被杀/重启可以 ResumeAsync 接着跑；不开则整轮白做。
        //   默认开（配置 workflowCheckpointEnabled 可关），开关读不到时按开处理——
        //   "少落几个文件"和"整轮生成白费"之间，代价不对等。
        string? checkpointSessionId = null;
        try
        {
            if (_storageService?.ConfigModel?.WorkflowCheckpointEnabled != false)
            {
                checkpointSessionId =
                    $"{request.TaskType.ToLowerInvariant()}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            }
        }
        catch
        {
            // 配置访问失败不阻断生成：默认开
        }

        var result = await GenerationRunner.RunAsync(request, checkpointSessionId);

        if (!result.IsSuccess)
            _logService.AddLog("GenerateService", $"[{request.Title}] 生成未完成：{result.Message}", "error");
        else if (!string.IsNullOrWhiteSpace(result.CheckpointSessionId))
            _logService.AddLog("GenerateService",
                $"[{request.Title}] 已完成（检查点 {result.CheckpointSessionId}）", "info");

        return result;
    }

    /// <summary>
    /// 生成耗时落盘(★ 2026-10-30).
    ///
    /// 只写界面日志不够用:用户报"生成一次 100 多秒"时,界面日志里既没有时间轴,
    /// 也没法事后核对(LogService 是内存集合).
    /// 这里把每次 LLM 调用的"输入字数 / 输出字数 / 耗时"追加到文件,
    /// 跑完直接读文件就能算清 100 秒的构成,不用用户手工复制.
    ///
    /// 位置:<程序目录>\TestStudio\logs\teststudio-gen-timing.log(按天轮转,跨天归档)
    /// </summary>
    private void LogGenTiming(string line)
    {
        try
        {
            Core.Helpers.AppLogFiles.AppendLine("teststudio-gen-timing.log",
                $"{DateTime.Now:HH:mm:ss.fff}\t{line}");
        }
        catch { /* 落盘失败绝不影响生成 */ }
    }

    // 修改方法签名
    public async void OnRunWorkflow(string requirement)
    {
        try
        {
            GenerationResult result = await RunWorkflow(requirement);

            //_ea.GetEvent<WorkflowFinishedEvent>().Publish(result);

            _logService.AddLog("OnRunWorkflow", $"{result.Message}", "notice");
        }
        catch (Exception ex)
        {
            _logService.AddLog("GenerateService", $"工作流崩溃: {ex.Message}", "error");
        }
    }

    /// <summary>
    /// 会话驱动的"按需求生成测试文档"(TestWorkflowEvent 入口).
    /// 走通用工作流,且保留人工审核端口——这是唯一会弹 ApprovalView 的生成任务.
    /// </summary>
    public async Task<GenerationResult> RunWorkflow(string requirement)
    {
        return await RunGenerationAsync(new GenerationRequest
        {
            TaskType = "PLAN",
            Title = "测试方案",
            Prompt = $"请根据需求生成测试文档：{requirement}",
            RequirementBrief = requirement,
            RequireHumanApproval = true,
            PassScore = 80,
            MaxAttempts = 3,
        });
    }

    #endregion
}
