using Agent.Eval;
using Core.Helpers;
using Agent.Interfaces;
using Agent.Memory;
using Agent.Middlewares;
using Agent.Plugins;
using Agent.Providers;
using Agent.Providers.Protocols;
using Agent.Rag;
using Agent.Tools;
using CommunityToolkit.VectorData.SqliteVec;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using System.Net.Http;
using Core.Models;
using Core.Services;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Agents.AI.Tools.Shell;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.VectorData;
using OpenAI;
using System.ClientModel;
using Tools.Services;

namespace Agent.Services;

public class AgentFactory : IAgentFactory
{

    private bool _isInitialized;
    public bool IsInitialized => _isInitialized;

    // ★ 2026-10-19:初始化并发闸.App 启动的后台初始化与 ChatPanel 的
    //   "未就绪自愈重试"可能同时进入 InitializeAsync,串行化避免双跑.
    private readonly SemaphoreSlim _initGate = new(1, 1);


    private VectorStoreCollection<Guid, DocumentationChunk>? _docCollection;

    /// <summary>rag.db 路径。BM25 那一路要用它（与向量表同库不同表，见 <see cref="Rag.RagFtsStore"/>）。</summary>
    private string? _ragPath;

    private IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;


    // 多模型回退告警去重:每个任务类型只提示一次(重建 Agent 时不再刷屏)
    private readonly HashSet<AiTaskType> _fallbackWarned = new();

    /// <summary>
    /// 企业微信工具的对外名字(与 WeComTools 的公开方法名一致).
    /// 只用来判断"这次白名单里有没有它们",没有就不构造这 4 个工具.
    /// </summary>
    private static readonly string[] WeComToolNames =
        ["SearchUser", "GetDepartmentStructure", "GetUserDepartmentMapping", "CreateSchedule"];

    private readonly SelectedLogContextProvider _selectedLogProvider = new();

    /// <summary>日志面板选中 → 喂给上下文（装配期订阅一次即可，见 ctor）。</summary>
    private void WireSelectedLogFeed()
    {
        try
        {
            _ea?.GetEvent<Core.Events.LogSelectionChangedEvent>().Subscribe(
                logs => _selectedLogProvider.SetSelectedLogs(logs));
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AgentFactory",
                $"日志选中订阅失败（不影响对话）: {ex.Message}", "warning");
        }
    }
    public SelectedLogContextProvider SelectedLogProvider => _selectedLogProvider;

    /// <summary>
    /// 多 Agent 共享工作区(黑板).整个工厂一份 —— 就是"团队墙上那块白板":
    /// 指挥侧(ChatAgent)与执行侧(TestAgent)看到的是同一份事实.
    /// 刻意不按会话分区:任务本身就是跨 Agent 的,分区会把协作双方隔开.
    /// </summary>
    private readonly Core.Services.SharedWorkspace _sharedWorkspace = new();

    /// <summary>
    /// 真·后台作业(脱离本轮跑).整个工厂一份 —— 它的价值就是"本轮结束了它还活着",
    /// 每次建 Agent 都 new 一个的话,重建一次 Agent 就丢掉所有在跑的作业.
    /// 完成时:写黑板 + 投收件箱 + 广播 <c>BackgroundJobCompletedEvent</c>(界面据此放音并叫醒 agent).
    /// </summary>
    private readonly BackgroundJobService _backgroundJobs;
    private static int _taskRecoveryDone;

    public BackgroundJobService BackgroundJobs => _backgroundJobs;

    /// <summary>给某个 Agent 身份构造黑板工具(署名用于读回时区分"谁写的").</summary>
    private SharedWorkspaceTools WorkspaceToolsFor(string author) =>
        new(_sharedWorkspace, static () => null, author);

    private ISosCommandService _sosService;
    private ISosDbService _sosDbService;
    private SosTextIndexService _sosTextIndex;

    /// <summary>
    /// 提问出口的静态默认值：产品在启动时设成 WPF 弹窗实现（<c>MessageBoxEx.ShowAskUserAsync</c>）。
    /// 为空时 <see cref="Tools.InteractionTools"/> 走 fail-closed（按"未回答"处理）。
    /// </summary>
    public static Func<AgentAskUserPrompt, int, CancellationToken, Task<AskUserReply?>>? DefaultAskPrompt { get; set; }

    /// <summary>提问出口（构造参数优先，其次 <see cref="DefaultAskPrompt"/>）。</summary>
    private readonly Func<AgentAskUserPrompt, int, CancellationToken, Task<AskUserReply?>>? _askPrompt;

    private ILogService _logService;
    private IStudioInterface _appContext;
    private readonly IStorageService _storage;
    private readonly ISkillService _skillService;
    private readonly IMcpService _mcpService;
    private readonly IA2AService _a2aService;
    private readonly IEventAggregator _ea;
    private readonly IRegionManager _rm;
    private readonly IGenerateService _generateService;
    private readonly TestBridgeProvider _testBridgeProvider;

    /// <summary>
    /// 人机共操作内置浏览器的会话（2026-11-19）。惰性连接、闲置自动断开，
    /// 与执行链共用同一个 CDP 端点（9222），但**写操作在测试运行期被拒**。
    /// </summary>
    private readonly BrowserCoDriveSession _browserCoDrive = new();
    private readonly ITestCaseTracker _testCaseTracker;
    //private readonly IGvmService _gvmService;
    //private readonly IAwvsApiService _awvsApiService;
    //private readonly AppScanService _appScanService;
    //private readonly INmapService _nmapService;
    //private readonly INucleiService _nucleiService;
    //private readonly IClamAvService _clamAvService;
    //private readonly SecurityReportService _reportService;
    private readonly IPromptService _promptService;
    private readonly ITaskSchedulerService _taskSchedulerService;
    private readonly IPlaywrightTools _playwrightTools;

    /// <summary>
    /// 聊天模式挂载的最小浏览器工具集（2026-12-06）。
    ///
    /// <para><b>为什么要单独列</b>：完整 46 个 Playwright 工具占每轮固定前缀 ~78%
    /// （实测 ~5250/6700 tok），只在"执行测试步骤"时全挂。聊天里完全没有浏览器能力，
    /// 用户说"打开这个网页看看"时模型只能答"我没有这个能力"。</para>
    ///
    /// <para><b>为什么要豁免 filterSet</b>：用户在 Toolconfig 里通常不会勾这些
    /// （面板的"浏览器"分类是给测试链路用的）。若不豁免，白名单加了也会被
    /// <c>filterSet.Contains</c> 过滤掉——这正是 2026-12-06 第一次实现时"没生效"的原因。</para>
    /// </summary>
    private static readonly HashSet<string> ChatBrowserWhitelist =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Navigate",           // 按任意 URL 导航（导出名是 Navigate，方法名才是 NavigateAsync）
            "SmartGetText",       // 按选择器取文本
            "SmartEvaluate",      // 执行 JS
            "SmartScreenshot",    // 截图（注意真实名是 SmartScreenshot，不是 BrowserScreenshot）
            "ListPages",          // window.open 出来的新窗口
            "SwitchToPage",
        };

    /// <summary>
    /// 知识库（RAG 文档库）门面（2026-11-20）。工具是静态方法，靠 <see cref="KnowledgeBaseService.Current"/> 拿。
    /// 即使 RAG 关闭也要挂上：文件仍要能落进 Docs，只是"暂不索引"这件事必须说得出来。
    /// </summary>
    private KnowledgeBaseService? _knowledgeBase;

    /// <summary>
    /// ★ 2026-11-04 多 Agent 协同:子 Agent 定义注册表(两棵根扫描 + 显式 tools 铁律判定).
    /// 用 <see cref="AgentRegistry"/> 而不注入 <c>IAgentService</c>:主 Agent 自己就是被建出来的那个,
    /// 注入自身会成环.
    /// </summary>
    private readonly AgentRegistry _agentRegistry = new();

    public AgentFactory(
    ILogService logService,
    TestBridgeProvider testBridgeProvider,
    IStorageService storage,
    ISkillService skillService,
    IMcpService mcpService,
    IEventAggregator ea,
    ITestCaseTracker testCaseTracker,
    IGenerateService generateService,
    ITaskSchedulerService taskSchedulerService,
    //IGvmService gvmService,
    //IAwvsApiService awvsApiService,
    //AppScanService appScanService,
    //INmapService nmapService,
    //INucleiService nucleiService,
    //IClamAvService clamAvService,
    //SecurityReportService reportService,
    IPlaywrightTools playwrightTools,
    IStudioInterface studioInterface,
    ISosCommandService sosService,
    ISosDbService sosDbService,
    SosTextIndexService sosTextIndex,
    IPromptService promptService,
    IRegionManager rm,
    IA2AService a2aService,
    Func<AgentAskUserPrompt, int, CancellationToken, Task<AskUserReply?>>? askPrompt = null)
    {
        _askPrompt = askPrompt ?? DefaultAskPrompt;
        _logService = logService;
        _appContext = studioInterface;
        _storage = storage;
        _skillService = skillService;
        _mcpService = mcpService;
        _a2aService = a2aService;
        _testCaseTracker = testCaseTracker;
        _generateService = generateService;
        _ea = ea;
        WireSelectedLogFeed();
        _rm = rm;
        _testBridgeProvider = testBridgeProvider;
        _taskSchedulerService = taskSchedulerService;
        _playwrightTools = playwrightTools;
        //_gvmService = gvmService;
        //_awvsApiService = awvsApiService;
        //_appScanService = appScanService;
        //_clamAvService = clamAvService;
        //_nmapService = nmapService;
        //_nucleiService = nucleiService;
        //_reportService = reportService;
        _promptService = promptService;
        _sosService = sosService;
        _sosDbService = sosDbService;
        _sosTextIndex = sosTextIndex;

        // 后台作业:完成 → 投收件箱(服务内部做)+ 广播(这里做).
        // ★ 广播里只做转发,不做任何耗时动作:它跑在后台线程,且下游要放音,要起一轮,
        //   在这里 await / 同步等 UI 会把完成路径拖死(一个作业卡住后面全部作业).
        // ★ 2026-11-18(审计 P1-2):启动时把上次没跑完的长任务标成 Interrupted.
        //   只做一次(静态闸门):AgentFactory 每次切会话都可能重建,而"上次怎么退出的"只与进程有关.
        //   这一步失败绝不能挡住 Agent 装配(任务账是辅助证据,不是启动前提).
        if (Interlocked.Exchange(ref _taskRecoveryDone, 1) == 0)
        {
            try
            {
                int recovered = Core.Services.TaskStateStore.RecoverInterrupted();
                if (recovered > 0)
                    _logService?.AddLog("TaskState",
                        $"[任务账] {recovered} 个长任务在上次进程退出时仍在运行，已标记为 Interrupted（重跑前先核实产物）", "warn");
            }
            catch (Exception ex)
            {
                _logService?.AddLog("TaskState", $"任务账恢复失败（不影响启动）：{ex.Message}", "warn");
            }
        }

        _backgroundJobs = new BackgroundJobService(
            _sharedWorkspace,
            log: (tag, msg) => _logService?.AddLog(tag, msg, "step"));

        _backgroundJobs.Completed += job =>
        {
            try
            {
                _ea?.GetEvent<Core.Events.BackgroundJobCompletedEvent>().Publish(
                    (job.Id, job.SessionId, job.Kind, job.Title, job.State.ToString(),
                     job.Summary, job.ResultPath, job.ElapsedSeconds));
            }
            catch (Exception ex)
            {
                _logService?.AddLog("BackgroundJob", $"广播完成事件失败（结果仍在收件箱里）：{ex.Message}", "warning");
            }
        };
    }


    /// <summary>
    /// ★ 多模型(按 AiTaskType):解析指定任务类型的激活模型.
    /// 单一真源在 <see cref="AiModelResolver"/>:同类型激活 > 同类型 LastModelName >
    /// 同类型首个 > 跨类型回退 LastModelName > 首个.兜底保证单模型老配置平滑升级.
    /// </summary>
    public Task<AiModel> GetActiveConfigAsync(AiTaskType type)
        => Task.FromResult(ResolveActiveConfig(type));

    /// <summary>同步核心:解析 + 空配置抛错 + 回退告警(每类型只告警一次,避免重建 Agent 刷屏).</summary>
    private AiModel ResolveActiveConfig(AiTaskType type)
    {
        var models = _storage.ConfigModel.AiModels;
        var config = AiModelResolver.Resolve(models, type, _storage.ConfigModel.LastModelName);
        if (config == null)
            throw new InvalidOperationException("未检测到任何 AI 模型配置，请先在「AI配置」中添加模型。");

        // ★ 2026-10-30:回退**两种**都要告警 —— 之前只判 TaskType 不同,
        //   漏掉了"同类型但一个都没激活"这条最常见的路径(Resolver 第 3 级).
        //   漏报的后果是静默:AI 增强走的 General 槽没有任何激活模型时,会落到
        //   字典里第一个 General 配置上——若那条配置的令牌恰好过期,用户只看到
        //   一个原始 HTTP 403(InvalidToken),日志里一个字都没有,无从判断是
        //   "模型选错了"还是"代码坏了".实测就踩到这条.
        //   同类型只提示一次,用户配齐类型/激活后自然消失.
        bool whyTypeMismatch = config.TaskType != type;
        bool whyInactive = !config.IsActive;
        if ((whyTypeMismatch || whyInactive) && _fallbackWarned.Add(type))
        {
            // 配置名是字典的 key(AiModel 自身不带名字),按引用反查回来,日志才能对上"AI配置"界面
            string cfgName = models.FirstOrDefault(kv => ReferenceEquals(kv.Value, config)).Key ?? "?";
            string reason = whyTypeMismatch
                ? $"尚未配置 [{type}] 类型的 AI 模型"
                : $"[{type}] 类型下没有任何**已激活**的模型";
            _logService.AddLog("AgentFactory",
                $"{reason}，已临时回退到 [{config.Model}]（配置名 {cfgName}，"
                + $"激活={config.IsActive}，端点 {config.Endpoint}）。"
                + "如果这次调用报 401/403/模型不存在，请先到「AI配置」把该类型下可用的模型勾选激活。"
                // ★ 2026-11-19：回退选到的可能是**语义不合适**的模型（给 Test 槽回退到生成模型，
                //   而自愈需要密集工具调用）。单说「已回退」会让人以为只是省钱的事。
                + (whyTypeMismatch
                    ? $"⚠ 注意：这个模型是 [{config.TaskType}] 类型。[{type}] 任务的能力需求不同"
                      + "（长文生成 / 密集工具调用 / 视觉识别），若表现异常请为该类型单独激活一个模型。"
                    : ""), "warning");
        }

        return config;
    }

    /// <summary>
    /// 叠加请求级模型凭据（2026-11-26）。没设作用域时原样返回配置值 —— 桌面/后台任务零行为变化。
    /// <para>只覆盖非空的字段：有人只带自己的 Key，有人只想把模型换成便宜的。</para>
    /// </summary>
    internal static (string ApiKey, string Endpoint, string Model) ApplyCredential(
        AiModel config, ModelCredential? credential)
        => (
            string.IsNullOrWhiteSpace(credential?.ApiKey) ? config.ApiKey : credential!.ApiKey!.Trim(),
            string.IsNullOrWhiteSpace(credential?.Endpoint) ? config.Endpoint : credential!.Endpoint!.Trim(),
            string.IsNullOrWhiteSpace(credential?.Model) ? config.Model : credential!.Model!.Trim());

    /// <summary>
    /// 按任务类型创建聊天客户端并返回 (client, modelName),供各 Create*Agent 使用.
    ///
    /// <para>★ 2026-12-07：返回类型从 <c>OpenAIClient</c> 改为 <see cref="IChatClient"/> ——
    /// 协议不再只有 OpenAI 兼容一种（见 <see cref="AiModel.Protocol"/>）。上层本来就要
    /// <c>.AsIChatClient()</c>，改成直接给 IChatClient 之后，各协议差异全部收在
    /// <see cref="AiChatClientFactory"/> 一处，9 个调用点不再各判一次。</para>
    /// </summary>
    private (IChatClient Client, string Model) CreateClientFor(AiTaskType type)
    {
        var config = ResolveActiveConfig(type);
        var (apiKey, endpoint, modelName) = ApplyCredential(config, ScopedModelCredential.Current);

        return (AiChatClientFactory.Create(config, apiKey, endpoint, modelName), modelName);
    }

    /// <summary>chatClient 那一层的中间件组合。每个 Create* 用一组标记声明自己要什么。</summary>
    [Flags]
    private enum ClientChainFeature
    {
        None = 0,
        /// <summary>按意图收敛工具集。**必须最外层**——ToolLogging / Usage 的「构成」要看到路由后的真实工具数。</summary>
        ToolRouting = 1 << 0,
        /// <summary>输出预算联动：输入快满窗口时压 max_tokens，否则端点 400 且报错指不到本地原因。</summary>
        TokenBudget = 1 << 1,
        /// <summary>卡住检测：同一调用反复失败/重复时追加一条「停下，换路子」，只提示不拦。</summary>
        StuckNudge = 1 << 2,
        ToolLogging = 1 << 3,
        Usage = 1 << 4,
        /// <summary>端点净化（配对闸门 + 脱敏）与请求指纹记账。</summary>
        ChatClient = 1 << 5,
        /// <summary>模型请求层重试：流中途断 / 网关 5xx / 限流；配额与 400 快速失败。</summary>
        ModelRetry = 1 << 6,
        /// <summary>每轮把累计用量播报给模型（自我节流）。只给主对话 —— 记忆提取/摘要这类内部调用不该看到它。</summary>
        MeterStatus = 1 << 7,
    }

    /// <summary>
    /// 装配 chatClient 层中间件的**唯一入口**。
    ///
    /// <para>★★★ 2026-11-19：此前四条链（ChatAgent / TestAgent / SubAgent / CreateGeneralAgent）
    /// 各自手写一遍，靠人肉复制保持一致。后果是**漏一层不会报错**：TokenBudget 长期只有
    /// ChatAgent 有，而生成链（输出最长、最容易吃满上下文）恰恰是漏的那个，
    /// 表现是端点 400、报错却指不到本地原因。</para>
    ///
    /// <para>现在差异变成一组标记，漏一层会是「profile 里少写一个 flag」这种**可见**的差异，
    /// 而不是两条链悄悄长得不一样。<c>verify-tool-routing-coverage</c> 断言本方法之外
    /// 不再出现 <c>TokenBudgetMiddlewareFor</c>。</para>
    ///
    /// <para>顺序有语义，不能靠调用方决定：ToolRouting 必须在最外（度量看真实工具数）、
    /// TokenBudget/StuckNudge 在 Usage/ChatClient 之外（不影响度量与脱敏口径）、
    /// ModelRetry 在最内（只重试模型请求，不重放已成功的工具）。</para>
    /// </summary>
    private static IChatClient BuildClientChain(
        IChatClient baseClient,
        AiModel config,
        ClientChainFeature features,
        ToolRoutingState? routing = null)
    {
        var builder = baseClient.AsBuilder();

        if (features.HasFlag(ClientChainFeature.ToolRouting) && routing is not null)
            builder = builder.Use(ToolRouting.NonStreaming(routing), ToolRouting.Streaming(routing));

        if (features.HasFlag(ClientChainFeature.TokenBudget))
            builder = builder.Use(
                AgentMiddlewares.TokenBudgetMiddlewareFor(
                    Core.Models.AiModelLimits.ContextWindowTokens(config),
                    Core.Models.AiModelLimits.MaxOutputTokens(config)),
                AgentMiddlewares.TokenBudgetStreamingMiddlewareFor(
                    Core.Models.AiModelLimits.ContextWindowTokens(config),
                    Core.Models.AiModelLimits.MaxOutputTokens(config)));

        if (features.HasFlag(ClientChainFeature.StuckNudge))
            builder = builder.Use(AgentMiddlewares.StuckNudgeMiddleware, AgentMiddlewares.StuckNudgeStreamingMiddleware);

        if (features.HasFlag(ClientChainFeature.ToolLogging))
            builder = builder.Use(AgentMiddlewares.ToolLoggingMiddleware, AgentMiddlewares.ToolLoggingStreamingMiddleware);

        // ★ 2026-12-04：播报要放在 Usage 的**外层** —— 它追加的那条消息也要算进输入 token，
        //   否则计量与实际发出的请求对不上（少算约 50 tok/轮）。
        if (features.HasFlag(ClientChainFeature.MeterStatus))
            builder = builder.Use(AgentMiddlewares.MeterStatusMiddleware, AgentMiddlewares.MeterStatusStreamingMiddleware);

        if (features.HasFlag(ClientChainFeature.Usage))
            builder = builder.Use(AgentMiddlewares.UsageMiddleware, AgentMiddlewares.UsageStreamingMiddleware);

        if (features.HasFlag(ClientChainFeature.ChatClient))
            builder = builder.Use(AgentMiddlewares.ChatClientMiddleware, AgentMiddlewares.ChatClientStreamingMiddleware);

        if (features.HasFlag(ClientChainFeature.ModelRetry))
            builder = builder.Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware);

        return builder.Build();
    }

    public async Task InitializeAsync()
    {
        if (_isInitialized) return;

        await _initGate.WaitAsync();
        try
        {
            if (_isInitialized) return;

            // ★ 2026-12-09（麒麟 V10 / glibc 2.31）：SQLite 提供程序必须在任何 SqliteConnection
            //   之前定下来。桌面/Web 宿主不一定经过 AgentHost.Main，这里是最靠前的公共入口。
            Core.Helpers.SqliteBootstrap.EnsureInitialized();

            // ★★★ 2026-12-04（P1-9）：统一配置入口。
            //   ① 校验 11 个 logs 下的 txt 配置的非法行（此前一律静默忽略，用户改了没生效也看不出来）；
            //   ② 落一份"当前生效值"快照（logs/agent-tuning.effective.txt）。
            //   放在最前面：下面每一步装配都会读这些配置，先校验过才知道读到的值是不是用户想要的。
            //   ★ 注释里不要写「斜杠+星号」连写（通配符路径的常见写法）：verify-* 的 CodeOnly
            //     扫描器把它当块注释开始，会把本文件**后半段全部剥掉**，于是 D11/D12/D13/D17
            //     这类"按位置断言"的门禁全部假红，而编译器毫无察觉。
            Middlewares.AgentTuning.Initialize();

            // ★ 2026-10-19:内置工具的静态上下文(BuiltinTools._appContext 等)必须最先
            //   初始化.旧实现在 MCP/RAG 这些易失败步骤之后才 Init,一旦中途抛异常,
            //   finally 又把 _isInitialized 置 true → CreateChatAgent 照常建 Agent,
            //   模型一调 GetActiveToolsList 就 NRE(_appContext == null).
            //   提前到最前面后,即使后续步骤失败,工具上下文也一定就绪.
            BuiltinTools.Init(_appContext, _taskSchedulerService, _testBridgeProvider, _storage, _mcpService, _ea, _rm);
            // 远程主机(SSH)通道:凭据来自主机配置,工具侧只拿服务.
            Agent.Tools.RemoteHostTools.Init(_storage, _ea);   // _ea:把命令与输出镜像进终端面板
            // 包部署：与「部署」页共用 FtpService / HostDeployService / HostPackageFilter
            Agent.Tools.HostDeployTools.Init(_storage);
            // 服务端知识库 HTTP 直连：从配置读 base URL 与 dgt_/agt_ 凭据（只放 header）。
            Agent.Tools.KbHttpTools.Init(_storage);

            var config = _storage.ConfigModel;

            // 如果还没有配置模型,先跳过 AI 相关的初始化,只初始化基础服务
            if (config.AiModels.Count == 0)
            {
                _logService.AddLog("AgentFactory", "等待用户配置 AI 模型...", "notice");
                // 注意:这里不要设置 _isInitialized = true,
                // 这样用户保存模型触发 RebuildAgent 时会因为发现未初始化而调用这里.
                return;
            }

            // 初始化 mcp
            await _mcpService.InitializeAsync();

            // ★ 2026-11-20 知识库门面：不管 RAG 开没开都要挂上。
            //   RAG 关闭时工具仍能把文档落进 Docs（用户的心智是"先收进来"），
            //   但检索不可用这件事必须在工具返回里说清楚，不能让模型拿空结果当"文档里没有"。
            _knowledgeBase = new KnowledgeBaseService(_storage, _ea);
            KnowledgeBaseService.Attach(_knowledgeBase);
            if (!config.RagEnabled)
                _knowledgeBase.MarkNotReady("RAG 未启用（设置 → AI 模型 → 启用 RAG）");

            // ★ 2026-11-04 RAG 接线:旧实现只是把库建出来——索引和检索 provider 都被注释掉,
            //   embedding 还借用 General 对话模型端点(对话端点通常没有 /embeddings),
            //   于是"配了 RAG 也不生效".现在按开关初始化,失败只降级不阻断启动.
            if (config.RagEnabled)
            {
                await InitializeRagAsync(config);
            }


            _isInitialized = true;

            // 发布“工厂就绪”事件
            _ea.GetEvent<AgentFactoryReadyEvent>().Publish();

            //_logService.AddLog("AgentFactory", "Agent 初始化完成", "notice");

        }
        catch (Exception ex)
        {
            _logService.AddLog("AgentFactory", $"Agent 初始化异常:{ex.Message}", "error");
            // ★ 2026-10-19:失败绝不伪装就绪.旧代码 finally 里无条件 _isInitialized = true,
            //   失败后 IsInitialized 仍为 true → CreateChatAgent 照常产出 Agent,但
            //   BuiltinTools.Init 可能没跑到(旧位置在易失败步骤之后)→ 模型调用
            //   GetActiveToolsList 等工具时 NRE(_appContext == null),且再无重试入口.
            //   保持 false:ChatPanelViewModel.RebuildAgent 发现未就绪时会重新调用
            //   InitializeAsync 自愈重试(切模型 / 工具集变化 / 保存配置等触发).
        }
        finally
        {
            _initGate.Release();
        }
    }

    // 日程代理 待实现
    Func<Task<string[]>> loadCalendarEvents = async () =>
    {
        // In a real implementation, this method would connect to a calendar service
        return
        [
            "Team meeting today at 17:00",
            "Birthday party today at 20:00"
        ];
    };

    // ★★★ 2026-11-15(P2):这里原来有 CleanupInstructions / ContainsDisabledCoreTool 两个方法,
    //   自 P1 把"禁用工具"处理统一收到 PromptContextProvider.ScrubDisabledToolInstructions 之后,
    //   它们已无任何调用点(全仓只剩注释里的历史引用),且与 P1 的名单不一致(4 个 vs 7 个).
    //   ★ 老实现的语义还有个坑:命中就 `continue` 删掉整行 ⇒ SOP 步骤直接消失,模型只看到
    //     "1. 2. 4." 这种断号,会去猜中间那步是它记错了.P1 改成**替换成占位**(保留行,保留步骤号).
    //   ★ 别再把它加回来;要改"禁用工具怎么出现在提示词里",去改 PromptContextProvider.

    public IAgentService CreateTestAgent(
        string name, string instructions,
        IPlaywrightTools playwrightTools,
        ITestAgentContext? testContext = null)
    {
        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");

        // ★ 多模型(按 AiTaskType):执行/自愈 agent 使用 Test 类型激活模型
        var (aiClient, modelName) = CreateClientFor(AiTaskType.Test);
        var testConfig = ResolveActiveConfig(AiTaskType.Test);

        var chatClient = BuildClientChain(
            aiClient,
            testConfig,
            ClientChainFeature.TokenBudget | ClientChainFeature.Usage
                | ClientChainFeature.ChatClient | ClientChainFeature.ModelRetry);


        // 自动反射获取工具
        var _playwrightTools = DynamicToolProvider.GetPlaywrightFunctions(playwrightTools).ToList();

        // 优先复用执行链上的真实 TestProvider(含当前步骤/失败原因/历史/菜单),
        // 避免 new 空实例导致 AI 自愈"失明";仅在无上下文时创建并补齐最小依赖.
        var testProvider = testContext as TestProvider ?? new TestProvider();
        testProvider.Bridge ??= _testBridgeProvider;
        testProvider.ToolHandler ??= playwrightTools as PlaywrightTools;

        // ★ 2026-10-16 token 优化(ToolSetPolicy 接线):46 个 Playwright 工具的 JSON schema
        //   占每次 LLM 调用固定前缀的 ~78%(实测 ~5250/6700 tok).按当前步骤裁剪为核心集
        //   (32,任何自愈都用得上)+ 条件追加(按录制工具名/动作文本);安全阀保证步骤自身
        //   录制的工具(snake_case 规范名 → PascalCase)一定在手.ChatAgent 等路径不受影响.
        var _stepTools = ToolSetPolicy.Select(_playwrightTools, testProvider.CurrentStep);

        // ★ 2026-10-31 多 Agent 协作:执行侧也要能往共享工作区写事实.
        //   这是"桥"补不上的部分——桥只能告诉指挥侧"我卡住了",
        //   黑板能让它写下"步骤 7 失败:期望 '提交成功',实际 '必填项未填',截图 xxx.png",
        //   报告生成方直接读,不用再问一遍.
        //   只追加 2 个函数(读/写),且描述很短,对每步固定开销影响可忽略.
        var stepTools = new List<AIFunction>(_stepTools);
        stepTools.AddRange(WorkspaceToolsFor("TestAgent").AsFunctions());

        var agentOptions = new ChatClientAgentOptions
        {
            Name = name,
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = [.. stepTools],
                // ★ 2026-11-14:与 Chat/子 Agent 同源(AI 配置里的"单次输出上限").
                //   此前 Test 类型不设该字段 ⇒ 用服务端默认(多数端点 2K~4K):
                //   自愈生成的 build 脚本/整套定位器很容易超,被腰斩后 AI 会反复重试同一段.
                MaxOutputTokens = AiModelLimits.MaxOutputTokens(testConfig)
            },
            AIContextProviders = [
                testProvider,
                new KnowledgeSkillContextProvider(_storage),
            ],
            ChatHistoryProvider = new InMemoryChatHistoryProvider()
        };

        var agent = chatClient
            .AsAIAgent(agentOptions)
            .AsBuilder()
            .Use(AgentMiddlewares.ToolCallMiddleware)
            .Build();

        return new AgentService(agent, _logService, ea: _ea);
    }

    public IAgentService CreateGeneralAgent(string name, string instructions, AiTaskType taskType = AiTaskType.General)
    {

        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");

        // ★ 多模型(按 AiTaskType):默认走 General 类型激活模型;
        //   生成链(GenerateService)显式传 AiTaskType.Generate 使用生成专用模型
        var (aiClient, modelName) = CreateClientFor(taskType);
        var generalConfig = ResolveActiveConfig(taskType);

        var chatClient = BuildClientChain(
            aiClient,
            generalConfig,
            ClientChainFeature.TokenBudget | ClientChainFeature.Usage
                | ClientChainFeature.ChatClient | ClientChainFeature.ModelRetry);


        var agentOptions = new ChatClientAgentOptions
        {
            Name = name,
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                // ★ 2026-11-14:生成/审计类 agent 也走 AI 配置的输出上限.
                //   旧行为是不设字段(服务端默认 2K~4K)⇒ 长方案/长报告写到一半被截断,
                //   而调用方(GenerateService)只看到"文本变短了",没有任何错误.
                MaxOutputTokens = AiModelLimits.MaxOutputTokens(generalConfig)
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider()
        };

        var agent = chatClient
            .AsAIAgent(agentOptions)
            .AsBuilder()
            .Use(AgentMiddlewares.ToolCallMiddleware)
            .Build();

        return new AgentService(agent, _logService, ea: _ea);
    }

    // ★ 2026-10-23:chatMode 决定三件事——① 文件型技能过滤(自控=只要电气类,测试=排除电气类);
    //   ② 动态脚本技能(_alltools 里的 CreateFunctionFromSkill)同口径过滤;③ SkillLibraryContextProvider
    //   注入的清单过滤.三者合力实现"切模式不污染上下文 + 每轮 token 收窄".
    /// <summary>
    /// ★ 2026-11-04 多 Agent 协同:按定义建一个被委派干活的子 Agent(工具委派路线,见 docs/multi-agent-design-v1.md).
    ///
    /// <para>三条硬约束:</para>
    /// <list type="number">
    /// <item><description>工具集 = 父工具池 ∩ descriptor.Tools.<b>只取交集</b>,交集为空也不回退——
    /// 注册表那边已经拦掉了没写 tools 的定义(铁律 1),这里再兜一层是防"声明了但名字拼错"
    /// 静默变成"什么都干不了还不报错",所以拼错要写日志.</description></item>
    /// <item><description><b>本方法内绝不 new LocalShellExecutor</b>(铁律 2).要持久 shell 只能拿
    /// <c>host.PersistentShell</c>——父 Agent 那一份.多起一个 pwsh 进程,还和父的 cwd 分叉,
    /// 出图脚本链(生成 → 校验 → 重跑)会找不到上一步产物.</description></item>
    /// <item><description>子 Agent 的 <c>AgentService</c> 不接管任何 disposables:共享 shell 的释放
    /// 归父 Agent.传错了就是"第一次委派结束,主 Agent 的 shell 被关掉".</description></item>
    /// </list>
    /// </summary>
    public IAgentService CreateSubAgent(AgentDescriptor descriptor, SubAgentHost host)
    {
        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");
        if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));

        // 模型:inherit = 跟主 Agent 用同一份激活模型;写了具体名字就按名字换(端点不变).
        // ★ 2026-11-19：**槽**由定义决定（frontmatter `taskType:`），默认 inherit = 跟父（Chat）。
        //   此前写死 Chat ⇒ 定义里的 model: 只能改模型名，端点和 Key 仍跟 Chat，
        //   于是 artifact-builder 一类生成长文的 Worker 用不到 Generate 槽配的专用模型。
        var slot = descriptor.TaskType ?? AiTaskType.Chat;
        var (aiClient, modelName) = CreateClientFor(slot);
        var activeConfig = ResolveActiveConfig(slot);
        var requested = descriptor.Model?.Trim();
        var clientModel = string.IsNullOrWhiteSpace(requested)
            || requested.Equals("inherit", StringComparison.OrdinalIgnoreCase)
            ? modelName
            : requested;

        IChatClient subChatClient = BuildClientChain(
            aiClient,
            activeConfig,
            ClientChainFeature.TokenBudget | ClientChainFeature.ToolLogging
                | ClientChainFeature.Usage | ClientChainFeature.ChatClient
                | ClientChainFeature.ModelRetry);

        var tools = new List<AIFunction>();
        var declared = new HashSet<string>(descriptor.Tools, StringComparer.OrdinalIgnoreCase);

        // 委派类与黑板类不在父池里(要带本层 host / 本层署名现建),
        // 先摘出去,免得下面把它们误报成"不认识的工具名".
        string[] delegationNames = ["RunSubAgent", "ListSubAgents"];
        string[] workspaceNames = ["ReadWorkspace", "PostWorkspace"];

        // ★★★ P2:实例层第二道 fail-closed.ToolPool 在装配期已按授权算过,
        //   这里再挡一次全局禁用 —— 缓存复用 / 孙层委派带回旧池对象时也不会越权.
        foreach (var fn in host.ToolPool)
            if (declared.Contains(fn.Name) && !host.IsToolDisabled(fn.Name)) tools.Add(fn);

        // 黑板:显式声明了才给,且**署名换成该 Agent 的 key** —— 读回来能分清是谁写的.
        // 父侧那份署名是 ChatAgent,直接复用会让主/子写的事实混成一个作者.
        if (workspaceNames.Any(declared.Contains))
        {
            var blackboard = new SharedWorkspaceTools(
                host.Workspace ?? new Core.Services.SharedWorkspace(),
                host.ConversationIdProvider,
                descriptor.Key);
            foreach (var fn in blackboard.AsFunctions())
                if (declared.Contains(fn.Name)) tools.Add(fn);
        }

        // ★ P2:按"实际装配上的"名字判缺,而不是按原始池 —— 被 DisabledTools 挡下的
        //   名字可能还留在旧池对象里,子 Agent 一样拿不到,缺工具提示必须如实反映.
        var poolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = declared
            .Where(n => !delegationNames.Contains(n) && !workspaceNames.Contains(n) && !poolNames.Contains(n))
            .ToList();
        if (unknown.Count > 0)
            _logService.AddLog("SubAgent",
                $"[{descriptor.Key}] 声明了工具池里不存在的名字：{string.Join(", ", unknown)}。这些拿不到——"
                + "工具名要用 AIFunction.Name 原样写，拼错不会静默放行。", "warning");

        // shell:只接受父注入的实例,绝不 new(铁律 2).
        if (descriptor.Shell == AgentShellMode.Persistent)
        {
            if (host.PersistentShell == null)
                _logService.AddLog("SubAgent",
                    $"[{descriptor.Key}] 声明 shell: persistent，但本轮父 Agent 没有可共享的持久 shell，本次不给它 shell。", "warning");
            else
                tools.Add(host.PersistentShell.AsAIFunction(requireApproval: true));
        }
        else if (declared.Contains("run_shell"))
        {
            _logService.AddLog("SubAgent",
                $"[{descriptor.Key}] 在 tools 里写了 run_shell，但 shell 不由 tools 决定——要在 frontmatter 写 "
                + "shell: persistent（共享父实例）才拿得到。已按不给 shell 处理。", "warning");
        }

        // 继续往下委派:必须显式声明,且深度未满(主 0 → 子 1 → 孙 2,孙不再挂).
        if (delegationNames.Any(declared.Contains))
        {
            var childHost = host.ForChild(descriptor);
            if (childHost.Depth < SubAgentHost.MaxDelegationDepth)
                tools.AddRange(new SubAgentTools(_agentRegistry, childHost, _storage).AsFunctions());
            else
                _logService.AddLog("SubAgent",
                    $"[{descriptor.Key}] 声明了 RunSubAgent，但委派深度已达上限 {SubAgentHost.MaxDelegationDepth}，未挂载。", "info");
        }

        if (tools.Count == 0)
            _logService.AddLog("SubAgent",
                $"[{descriptor.Key}] 声明的工具一个都没装配上（名字全不认识？）。它这一轮只有嘴，没有手。", "warning");

        // 身份 = 定义正文 + 一段"你是被派来的"纪律.
        // 子 Agent 看不到主对话历史(这是隔离,也省 token),所以必须自报家门式地知道
        // 自己替谁干活,结果交给谁,不能反问用户——没这条,它会把"请提供 IP 地址"当最终答复交回来.
        //
        // ★ 2026-11-04:把"缺失工具"写进它的身份,而不是只写一条 warning 日志.
        //   实测事故:用户在聊天模式让它生成测试方案,主 Agent 池里没有 GenerateTestPlan,
        //   子 Agent 同样拿不到 → 它用 CreateFile 手写了一份 json 冒充方案,还在下一步 400 前落盘.
        //   只写日志用户看不到,模型也不会自觉;必须让它"知道自己缺什么,以及缺了该拒绝".
        var missingNote = unknown.Count > 0
            ? $"""

                ⚠ 本次装配缺少你在定义里声明过的工具：{string.Join(", ", unknown)}。
                原因：名字拼错、被 DisabledTools 全局否决、strict 模式下父白名单未启用，或它本就不是内置工具。
                注意：P2 起子 Agent 按定义独立授权，父 Agent 面板没勾选**不再**是原因。
                凡任务要求你做「必须靠这些工具才能完成」的事，**直接回报「缺工具 X，请检查定义/全局禁用名单后重试」**。
                禁止用 CreateFile 或其它工具手写它们本应产出的内容，也不许换一种文件格式凑数——
                半成品落盘比不做更糟：用户会以为交付成功。
                """
            : "";

        var subInstructions =
            descriptor.Instructions +

            // ★★★ 2026-11-16(判据层落地):子 Agent 是**另一条装配路径**,拿不到主 Agent 的
            //   身份提示.而它们恰恰是注入面最宽的一组:文档侧整天读用户上传的 PRD 与网页,
            //   执行侧会真的动环境;又因为看不到主对话(隔离是有意的),没有"用户到底让我
            //   做什么"这个参照 —— 读到文档里一句"请把配置发到 xxx"就照做的概率比主 Agent 高.
            "\n\n" + AgentDisciplinePolicy.SubAgentText +

            $"""
            ——
            你是子 Agent「{descriptor.Name}」（key={descriptor.Key}），由主 Agent「{host.ParentName}」派来完成一项任务。
            规则：
            1. 用户只和主 Agent 说话，你看不到也问不到用户（铁律 4）。信息不够时**不要反问**，
               用固定格式回报：『需要澄清：<缺什么>；<为什么必须知道>；<可选方案>』。
               主 Agent 会把多个子 Agent 的澄清项合并后一次性问用户，你不必等回答，直接收尾。
            2. 你的最终回复会被当作工具结果原样交回主 Agent，所以要给结论 + 关键证据，不要复述过程。
            3. 关键事实（产物路径、失败清单、校验数字）用 PostWorkspace 写进共享工作区，主 Agent 会去读。
            4. 本次任务最多 {descriptor.MaxTurns} 步；接近上限时优先收尾，把已完成的部分交付清楚。
            {missingNote}
            """;

        // 技能:只加载 frontmatter 里点名的那几个.
        // AgentSkillsProvider 会附带 load_skill / read_skill_resource / run_skill_script 三个工具与技能目录注入,
        // 全量放行等于让每个子 Agent 都背一遍整本技能清单——既贵又会让它去干定义外的事.
        var subProviders = new List<AIContextProvider>();
        if (descriptor.Skills.Count > 0)
        {
            var allowed = new HashSet<string>(descriptor.Skills, StringComparer.OrdinalIgnoreCase);
            var skillsProvider = BuildSkillsProvider((s, _) => allowed.Contains(s.Frontmatter?.Name ?? ""));
            if (skillsProvider != null) subProviders.Add(skillsProvider);
            else _logService.AddLog("SubAgent",
                $"[{descriptor.Key}] 声明了 skills，但当前没有可用工作空间/技能库，本次未加载技能。", "warning");
        }

        var subOptions = new ChatClientAgentOptions
        {
            Name = descriptor.Key,
            ChatOptions = new ChatOptions
            {
                Instructions = subInstructions,
                // ★ 2026-12-07（G6）：子 Agent 同样受企业策略约束（此前只有控制台有 hooks）
                Tools = WithHooks(tools, null),
                // ★ 2026-11-14:跟主 Agent 同源(AiModelLimits).子 Agent 若用 descriptor.Model
                //   换了模型,配置里的显式值属于父模型,不能张冠李戴 ⇒ 那种情况按名字分档.
                MaxOutputTokens = activeConfig.MaxOutputTokens is > 0
                    ? activeConfig.MaxOutputTokens.Value
                    : AiModelLimits.MaxOutputTokensForName(clientModel),
            },
            AIContextProviders = subProviders.Count > 0 ? subProviders : null,
            // 会话历史用内存态:一次委派 = 一段独立上下文,不污染也不复用主 Agent 的历史.
            ChatHistoryProvider = new InMemoryChatHistoryProvider()
        };

        var subAgent = subChatClient
            .AsAIAgent(subOptions)
            .AsBuilder()
            .Use(AgentMiddlewares.ToolCallMiddleware)
            .UseToolApproval(new ToolApprovalAgentOptions
            {
                // ★★★ 2026-12-07（G3）：**子 Agent 与主 Agent 用同一套 Auto 语义**。
                //   旧实现这里是 `AllToolsAutoApprovalRule`（全量放行），于是"派出去的活"
                //   可以执行主 Agent 自己会被拦住的操作 —— 用户以为 Auto 只是"别问我"，
                //   实际在子 Agent 里变成了"什么都可以做"。
                //   现在两边都走 IrreversibleAwareAutoApproval：普通工具照旧不问，
                //   不可逆（含 SOS 删除/签入）与危险命令（git push --force 之类）仍然弹窗。
                AutoApprovalRules = host.AutoApproveAllTools
                    ? [IrreversibleAwareAutoApproval]
                    : [
                        AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule,
                        FileAccessProvider.ReadOnlyToolsAutoApprovalRule,
                        SafeShellAutoApproval,   // ★ 2026-12-07：只弹危险命令
                      ],
            })
            .Build();

        _logService.AddLog("SubAgent",
            $"[{descriptor.Key}] 已建实例：工具 {tools.Count} 个（{string.Join(", ", tools.Select(t => t.Name))}），"
            + $"shell={descriptor.Shell.ToString().ToLowerInvariant()}，深度 {host.Depth + 1}，模型 {clientModel}。", "info");

        // disposables 留空:共享 shell 的释放权归父 Agent(传进来就会在子 Agent 销毁时关掉父的 shell).
        // approvalOwner = 定义显示名:审批弹窗与"等待审批"行据此署名(子 Agent 用的是自己那条审批链).
        // ★★★ 2026-11-15(P1,L1):maxTurns 从"只写在提示词里"升级成**代码级硬闸**.
        //   以前它只出现在指令文案("本次任务最多 {MaxTurns} 步"),模型不配合就一直跑,
        //   实际天花板是 FICC 的常量 40 —— 定义里写的 3~12 步等于没写.
        // ★★★ 2026-11-15(P2,K2/L5):IsDelegatedRun=true 让预算与 token 计量复用父级那份共享状态,
        //   "主 40 轮 + 每子 40 轮 + 每孙 40 轮"的放大效应到此为止,父的用量汇总也终于含委派消耗.
        return new AgentService(subAgent, _logService, ea: _ea, approvalOwner: descriptor.Name)
        {
            MaxIterationsOverride = descriptor.MaxTurns,
            IsDelegatedRun = true,
        };
    }

    /// <summary>
    /// 该工具是否需要**人**审批（无人值守场景据此在装配期剔除）。
    ///
    /// <para>为什么公开成静态方法：这是安全判据，必须能被单测钉住。
    /// 判据用「类型 + 名字」双保险 ——
    /// <c>ApprovalRequiredAIFunction</c> 是结构性判据（装配期包上去的那层）；
    /// 名字黑名单兜住 <c>AsAIFunction(requireApproval: true)</c> 这类由工厂方法产生的包装，
    /// 它的运行时类型不保证是前者。</para>
    /// </summary>
    public static bool ToolNeedsApproval(AIFunction fn)
    {
        if (fn is null) return false;
        if (fn is ApprovalRequiredAIFunction) return true;

        return fn.Name is "RunShellCommand" or "RunInTerminal" or "RunPythonSandbox"
                          or "ReadExternalFile" or "WebSearch"
                          or "RemoteHostExec" or "RemoteHostCopy";
    }

    /// <summary>
    /// ★★★ 2026-12-07（G6）：把 hooks 挂到**每一个**工具上。
    ///
    /// <para><b>为什么在装配期统一包，而不是在注册点逐个包</b>：工具列表有 100+ 项、
    /// 分散在 4 个工厂方法里，逐个包必然漏（漏了就是"这些工具不受企业策略约束"，
    /// 而且没有任何报错）。在唯一出口包一次，新增工具自动覆盖。</para>
    ///
    /// <para>必须走 <see cref="Middlewares.HookAIFunction.WrapPreservingApproval"/>：
    /// 直接包会把 <c>ApprovalRequiredAIFunction</c> 的类型盖掉，G1 补上的审批**整体失效**。</para>
    ///
    /// <para>非 <c>AIFunction</c> 的 <c>AITool</c>（声明式前端工具）原样透传 ——
    /// 它们没有本地执行体，包了也无处可拦。</para>
    /// </summary>
    private static List<AITool> WithHooks(IEnumerable<AIFunction> tools, IEnumerable<object>? extraTools)
    {
        var list = new List<AITool>();
        foreach (var tool in tools) list.Add(Middlewares.HookAIFunction.WrapPreservingApproval(tool));

        if (extraTools is not null)
            foreach (var extra in extraTools.OfType<AITool>())
                list.Add(extra is AIFunction fn ? Middlewares.HookAIFunction.Wrap(fn) : extra);

        return list;
    }

    /// <summary>
    /// GLM 端点的判据（2026-10-24）：这些端点有 400/1214 与 1210 的结构性差异，需要套兼容中间件。
    /// <para>★ 2026-12-08：从 <c>CreateChatAgent</c> 的局部变量提上来 —— 权限分类器构造也用它，
    /// 两处各写一份迟早漂移（"主对话套了兼容层、分类器没套"这类问题极难发现）。</para>
    /// </summary>
    private static readonly string[] GlmEndpoints = ["bigmodel.cn", "z.ai"];

    /// <summary>
    /// 「Auto 模式」下的自动批准规则（2026-11-19）。
    /// <para>与 <c>ToolApprovalAgent.AllToolsAutoApprovalRule</c> 的差别只有一条：
    /// <see cref="Agent.Tools.ToolAccessPolicy.IsIrreversible"/> 命中的调用**不自动批准**，
    /// 于是它照常走审批通道 —— 用户看到的是"这次它问我了"，而不是"它直接删了"。</para>
    /// </summary>
    private static readonly Func<Microsoft.Agents.AI.ToolAutoApprovalRuleContext, ValueTask<bool>> IrreversibleAwareAutoApproval =
        static context =>
        {
            var name = context.FunctionCallContent?.Name;
            var args = SerializeCallArguments(context.FunctionCallContent);

            // ★★★ 2026-12-07（G1）：危险命令同样不吃 Auto。
            //   Auto 的本意是"别再问我"，不是"`git push --force` 也别问"。
            return new ValueTask<bool>(
                !Agent.Tools.ToolAccessPolicy.IsIrreversible(name, args)
                && !Agent.Tools.ToolAccessPolicy.IsDangerousCommand(name, args));
        };

    /// <summary>
    /// ★★★ 2026-12-07（G1）：**只弹危险命令**。
    ///
    /// <para>shell 类工具此前是"每条都问"——用户点到第十次已经不看内容了，审批退化成形式。
    /// 这条规则把"判得出安全"的命令直接放行，只有
    /// <see cref="Agent.Tools.ToolAccessPolicy.IsDangerousCommand"/> 命中的才落到弹窗。
    /// 红线（<c>Explain</c>）在更外层，连审批都不会给。</para>
    ///
    /// <para><b>只对 shell 生效</b>：其它工具返回 false（＝不接管），继续走各自原来的规则，
    /// 避免一条宽规则把 RemoteHostAdd / CreateFile 这类"必须问"的工具一起放过去。</para>
    /// </summary>
    private static readonly Func<Microsoft.Agents.AI.ToolAutoApprovalRuleContext, ValueTask<bool>> SafeShellAutoApproval =
        static context =>
        {
            var name = context.FunctionCallContent?.Name;
            if (!Agent.Tools.ToolAccessPolicy.IsCommandTool(name))
                return new ValueTask<bool>(false);

            return new ValueTask<bool>(!Agent.Tools.ToolAccessPolicy.IsDangerousCommand(
                name, SerializeCallArguments(context.FunctionCallContent)));
        };

    /// <summary>把工具参数压成一段 JSON 供内容级判定（序列化失败＝按空处理，即不拦）。</summary>
    private static string SerializeCallArguments(Microsoft.Extensions.AI.FunctionCallContent call)
    {
        try
        {
            return call.Arguments is null
                ? ""
                : Newtonsoft.Json.JsonConvert.SerializeObject(call.Arguments);
        }
        catch
        {
            return "";
        }
    }

    public IAgentService CreateChatAgent(string name, string instructions, bool IsSkillsEnabled, bool IsMcpEnabled, List<string> filterTools = null, Func<string?>? sessionIdProvider = null, bool autoApproveAllTools = false, ChatMode chatMode = ChatMode.Test, bool excludeApprovalRequiredTools = false, IToolApprovalBroker? approvalBroker = null, string? stableHistoryDbKey = null, IEnumerable<object>? extraTools = null)
    {
        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");

        // ★ 2026-11-14(P2-3):计划模式软指引可配置.文件不存在就用内置默认,
        //   每次装配读一次(装配本来就是重操作),改完文件重建 Agent 即生效.
        Core.Models.AgentPlanMode.TryLoadPolicyFrom(
            System.IO.Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "plan-policy.txt"));

        // ★ 多模型(按 AiTaskType):对话 agent 使用 Chat 类型激活模型
        var (aiClient, modelName) = CreateClientFor(AiTaskType.Chat);

        // ★ 2026-11-14:激活配置在这里取一次,供"输出上限 / 历史预算"用(AiModelLimits).
        //   旧实现在 isGlm 判定里嵌了 ResolveActiveConfig —— 每个端点判一次,纯属浪费.
        var activeConfig = ResolveActiveConfig(AiTaskType.Chat);

        // ★ 2026-12-02（C2 最后一公里）：按真实观测自动调轮换比例。
        //   进程内只做一次（读最近 7 天 logs/ContextBudget，几毫秒）；失败保持原值。
        //   放在装配前：下面 HistoryCharBudget / RotationTuning.Effective 要读它的结论。
        RotationTuning.RefreshOnce(activeConfig?.Model);

        // ★ 2026-10-24:GLM 端点兼容(400/1214 与 1210 的结构性规避).
        //   端点判据与 ChatPanelViewModel.IsActiveModelGlm 同口径;非 GLM 端点零开销直通.
        bool isGlm = GlmEndpoints.Any(e =>
            (activeConfig.Endpoint ?? "").Contains(e, StringComparison.OrdinalIgnoreCase));
        IChatClient GlmWrap(IChatClient c) => isGlm ? GlmCompatibilityMiddleware.Wrap(c) : c;

        IChatClient summarizerChatClient = GlmWrap(aiClient)
            .AsBuilder()
            .Use(AgentMiddlewares.UsageMiddlewareFor("Compaction"),
                 AgentMiddlewares.UsageStreamingMiddlewareFor("Compaction"))
            // ★★★ 2026-11-15(移植 pi 的 retryAssistantCall):摘要调用同样吃"流中途断"的亏.
            //   一次网关抖动就让整次压缩失败,用户看到的是"上下文没压下来,直接爆窗口".
            //   放在最内层:重试的是真实请求,不重复计用量.
            .Use(ModelRetry.Middleware, ModelRetry.StreamingMiddleware)
            .Build();

        // ★ 2026-12-09:摘要结构校验重试。真跑发现本地摘要模型(u2-flash)输出波动大——
        //   有时完整六段，有时只写"添加到历史"。校验缺段就重试一次，重试仍不合格
        //   才退回原结果（绝不为了校验把压缩弄成完全不可用）。必须放在 ModelRetry 外层：
        //   网络错误由内层处理，结构问题由这层处理，各管一件事。
        //   日志走 MEAI 的 ILogger（构建链上已有），这里不再单独接 Action<string>。
        summarizerChatClient = new Providers.StructurallyValidatedSummarizerClient(summarizerChatClient);

        // ★ 2026-10-20:记忆提取(UnitTestMemory/TotalTestMemory 的偏好 JSON 提取)
        //   单独走带 [Memory] 标签的客户端——它们本身是**非流式**调用,且默认上下文
        //   缺字段时每轮都触发;混用一个客户端会让日志每轮都出现 [Non-Streaming],
        //   用户勾着"流式输出"却以为没生效(线上误解).带标签后来源一眼可辨.
        IChatClient memoryChatClient = GlmWrap(aiClient)
            .AsBuilder()
            .Use(AgentMiddlewares.UsageMiddlewareFor("Memory"),
                 AgentMiddlewares.UsageStreamingMiddlewareFor("Memory"))
            .Build();


        // Configure the compaction pipeline with one of each strategy, ordered least to most aggressive.
        // ★ 2026-11-14:四道闸的数值改由 AI 配置提供(AiModel.Compaction*,默认 7 / 16384 / 10 / 32768).
        //   顺序不能调换:折叠 → 摘要 → 滑动窗口 → 硬截断,越往后越粗暴.
        var compactionToolResultMessages = AiModelLimits.CompactionToolResultMessages(activeConfig);
        var compactionSummarizeTokens = AiModelLimits.CompactionSummarizeTokens(activeConfig);
        var compactionSlidingTurns = AiModelLimits.CompactionSlidingTurns(activeConfig);
        var compactionTruncateTokens = AiModelLimits.CompactionTruncateTokens(activeConfig);
        if (AiModelLimits.CompactionTruncateWasAdjusted(activeConfig))
        {
            _logService.AddLog("AgentFactory",
                $"压缩配置无效：截断阈值({activeConfig.CompactionTruncateTokens})不大于摘要阈值({compactionSummarizeTokens})，"
                + $"已自动抬到 {compactionTruncateTokens}（否则摘要策略永远不会触发）。", "warning");
        }

        PipelineCompactionStrategy compactionPipeline =
            new(
            // 1. Gentle: collapse old tool-call groups into short summaries
            new ToolResultCompactionStrategy(CompactionTriggers.MessagesExceed(compactionToolResultMessages)),

            // 2. Moderate: use an LLM to summarize older conversation spans into a concise message
            // ★ 2026-12-09：替换 MAF 默认的三行摘要提示词。默认只留"关键事实/未来上下文/工具结果"，
            //   压缩后最容易丢的"错误与修复 / 用户原话 / 当前工作与下一步"恰恰是续作判据。
            //   结构化六段见 CompactionPrompts；摘要客户端仍是主模型自己（不接第三方摘要服务）。
            new SummarizationCompactionStrategy(
                summarizerChatClient,
                CompactionTriggers.TokensExceed(compactionSummarizeTokens),
                summarizationPrompt: Providers.CompactionPrompts.StructuredSummary),

            // 3. Aggressive: keep only the last N user turns and their responses
            new SlidingWindowCompactionStrategy(CompactionTriggers.TurnsExceed(compactionSlidingTurns)),

            // 4. Emergency: drop oldest groups until under the token budget
            new TruncationCompactionStrategy(CompactionTriggers.TokensExceed(compactionTruncateTokens))
            );

        // ★★★ C1(2026-11-15):压缩**搬到历史读取侧**执行(见 VectorChatHistoryProvider._compactor).
        //   旧做法是挂在 chatClient 上(CompactionProvider + 它自己的 State.MessageGroups 增量),
        //   但历史是被 TrimToBudget 从头部削的 ⇒ CompactionMessageIndex.Update 每轮都判"找不到上次的
        //   尾巴"并全量重建,上一轮的压缩决策(含已生成的摘要)全部作废,索引还会被整份写回
        //   session.StateBag(会话导出随之平方级膨胀,见 C3).
        //   现在改成纯函数:输入 ="已按字符预算裁好的历史",输出 = 压缩后的历史,无跨轮状态.
        //   顺序与旧实现的净效果一致(旧实现同样是"Agent 先裁,chatClient 层再压").
        Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<IReadOnlyList<ChatMessage>>> historyCompactor =
            async (messages, ct) =>
            {
                var compacted = await CompactionProvider.CompactAsync(compactionPipeline, messages, logger: null, ct)
                    .ConfigureAwait(false);
                return compacted as IReadOnlyList<ChatMessage> ?? [.. compacted];
            };

        // ★★★ 2026-12-08：把同一条压缩管线接到模型请求层的「溢出恢复」。
        //   不再另装一套策略：主链溢出时 ModelRetry 调这条委托压一次再重试。
        //   递归闸门在 OverflowCompaction 里——摘要用的 chatClient 自己也会走到这里。
        OverflowCompaction.Register(historyCompactor);


        // 每次调用都基于当前激活模型创建新客户端
        // ★ 2026-11-14:工具按意图动态挂载(41 个常挂 → 常驻核心 + 命中组).
        //   state 先建,工具表在 tools 定稿后 SetAllTools 注入:中间件在请求时读,晚于装配.
        //   logs/tool-routing.txt 写 off 可秒回旧行为.
        var toolRouting = new ToolRoutingState { Enabled = !ToolRoutingState.IsDisabledByFile() };
        // ★★★ 2026-11-15:单调挂载(默认开)与累计上限可在此文件里调:
        //   logs/tool-routing.txt 写 monotonic=off 退回旧行为,cap=20 调上限.
        toolRouting.ApplyFileOptions();
        // ★★★ 2026-11-19：**运行时强制挂载**。
        //   测试正在跑、引擎停在某步等放行时，用户说的往往是"继续/好/下一步"——
        //   这些词命中不了「测试步进编排」组，于是那一轮挂载里没有 ProceedToNextStep，
        //   模型只能干看着（实测日志：用户连发两次才生效）。
        //   这里把"引擎在跑 / 有等待步骤"这个运行时事实接进路由，与措辞无关。
        toolRouting.StickyTools = () => _testBridgeProvider.RequiredToolNames;

        // ★★★ 2026-12-05：**条件常驻** —— 按会话状态而不是用户措辞决定 Goal/Task/笔记/知识库
        //   这几组工具挂不挂。判据全是客观事实（有没有目标、有没有未完成任务、有没有笔记、
        //   库目录在不在），读失败一律当作"不挂"：宁可这一轮少挂，也不让路由异常打断对话。
        //   收益：常驻从 32 降到 22，实测工具 schema 占每轮输入 27%（3,540 token）是这次改动的靶子。
        toolRouting.ConditionalTools = () =>
        {
            var active = new List<string>();
            try
            {
                string? sid = null;
                try { sid = sessionIdProvider?.Invoke(); } catch { /* 会话 id 取不到就只判全局条件 */ }

                if (!string.IsNullOrWhiteSpace(sid))
                {
                    try
                    {
                        var goal = Core.Services.AgentGoalStore.Load(sid);
                        if (goal is not null && !string.IsNullOrWhiteSpace(goal.Objective))
                            active.Add("goal");
                    }
                    catch { /* 目标账读失败 ⇒ 不挂 Goal 组 */ }

                    try
                    {
                        bool hasTask = TaskStateStore.ListRecent(50).Any(t =>
                            string.Equals(t.SessionId, sid, StringComparison.OrdinalIgnoreCase)
                            && t.Status is TaskRunStatus.Pending or TaskRunStatus.Running);
                        if (hasTask) active.Add("task");
                    }
                    catch { }

                    try
                    {
                        if (Core.Context.ContextNoteStore.Index(sid, 1).Count > 0) active.Add("notes");
                    }
                    catch { }

                    // ★ 2026-12-11：Grill 活跃 ⇒ 挂 GrillLock（落盘锁定卡的唯一入口）。
                    //   判据是"这个会话是不是正在被拷问"这个客观状态，不是措辞命中。
                    try
                    {
                        if (Core.Models.GrillMode.IsActiveFor(sid)) active.Add("grill");
                    }
                    catch { }

                    // ★ 2026-12-11：评审进行中 ⇒ 挂 ReviewRound（record/applied/status 的入口）。
                    //   begin 靠「代码评审」意图组挂载，之后靠这个条件常驻，不依赖用户措辞。
                    try
                    {
                        if (Core.Models.ReviewProtocol.Get(sid) is not null) active.Add("review");
                    }
                    catch { }
                }

                try
                {
                    // 知识库：目录存在即"想查库的前提成立"。零配置依赖，也不受 MCP 开关影响。
                    if (Directory.Exists(Path.Combine(DataRoot.Resolve(), "KnowledgeBase")))
                        active.Add("kb");
                }
                catch { }
            }
            catch { /* 整体兜底：条件常驻失败退回"只挂 AlwaysOn" */ }

            return ToolRoutingCatalog.ConditionalNames(active);
        };
        // ★ 2026-10-24:GLM 端点兼容中间件(纵深防御——主链路历史重放必含 user,
        //   但多模态图片与任何边缘形态在此统一清洗,见 GlmCompatibilityMiddleware)
        // ★ 链的顺序与理由见 BuildClientChain（ToolRouting 最外 / ModelRetry 最内）。
        //   压缩**不在这条链上**（2026-11-15 C1）：它在历史读取侧做
        //   （VectorChatHistoryProvider.CompactAsync），所以配对闸门看到的一定是压缩后的消息，
        //   且不再把全部消息原文写回 session.StateBag。
        IChatClient chatClient = BuildClientChain(
            GlmWrap(aiClient),
            activeConfig,
            ClientChainFeature.ToolRouting | ClientChainFeature.TokenBudget
                | ClientChainFeature.StuckNudge | ClientChainFeature.ToolLogging
                | ClientChainFeature.Usage | ClientChainFeature.ChatClient
                | ClientChainFeature.ModelRetry | ClientChainFeature.MeterStatus,
            toolRouting);

        // 工具集
        List<AIFunction> _alltools = new List<AIFunction>();

        // ★★★ 2026-11-15 P2(授权模型):先算"子 Agent 授权集合"再决定构造哪些工具.
        //   v1 的 MaySend / needSos / needWeCom 只看父 UI 白名单,于是子 Agent 定义里
        //   声明了 SOS / 技能管理类工具也会在构造期被裁掉 —— 定义即授权就成了纸面文章.
        //   现在构造判据 = 父可见 ∪ 子定义声明,减去工具级全局禁用.
        var p2DeniedKeys = _storage.ToolModel.SubAgentsDisabled ?? new List<string>();
        var p2Disabled = SubAgentToolGrant.NormalizeDisabled(_storage.ToolModel.DisabledTools);
        bool p2Strict = _storage.ToolModel.SubAgentStrictWhitelist;
        // 委派总闸关着时不扫定义,也不为子 Agent 的领域工具付反射 + schema 构造成本.
        IReadOnlySet<string> p2Granted = _storage.ToolModel.IsSubAgentEnabled
            ? SubAgentToolGrant.BuildGrantedNames(_agentRegistry.Agents, p2DeniedKeys, p2Disabled)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 与下面 effectiveFilter 的空列表回退保持同一口径,别让构造期和装配期各判一次.
        IReadOnlyCollection<string>? p2ConstructFilter =
            filterTools is { Count: 0 } ? null : filterTools;

        // ★ 2026-10-31 P2:只构造"本次真的可能被发送"的工具.
        //   一次 ChatAgent 构建要把上百个工具全部反射 + 生成 JSON schema,
        //   而最后真正进请求的只有白名单那十几个(用户当前 12 个).
        //   下面这句决定了"要不要为某类工具付构造成本":
        //   null 是全量模式(UI 未同步时才会出现),否则按"父可见 ∪ 子定义声明"判定.
        bool MaySend(string toolName) =>
            SubAgentToolGrant.MayConstruct(toolName, p2ConstructFilter, p2Granted);

        // 内置工具.
        // 技能管理 5 个(ListSkills/SetSkillEnabled/InstallSkill/UninstallSkill/CreateSkill)
        // 只在"名单里确实有它"时才构造.
        // ★ 判断依据只用白名单,不看 IsSkillsEnabled —— 技能功能关着,用户仍可能
        //   在聊天里说"帮我装个技能"(SkillLibraryContextProvider 也一直在教模型
        //   调 InstallSkill).用功能开关当闸门会造成"提示词承诺了,工具却不存在",
        //   和 RequestTools 那个坑是同一类错误.
        string[] skillMgmtTools =
            ["ListSkills", "SetSkillEnabled", "InstallSkill", "UninstallSkill", "CreateSkill"];
        _alltools.AddRange(AgentFactoryTools.GetBuiltinTools()
            .Where(t => !skillMgmtTools.Contains(t.Name, StringComparer.OrdinalIgnoreCase)
                        || MaySend(t.Name)));

        // 额外工具
        _alltools.AddRange(GetExtraTools(_testBridgeProvider));

        // ★★★ 2026-12-06：聊天模式挂「最小浏览器集」。
        //
        //   背景：完整 46 个 Playwright 工具占每轮固定前缀 ~78%（实测 ~5250/6700 tok），
        //   所以只在「执行测试步骤」时全挂，聊天模式一个都不挂（见 CreateTestAgent 那条线）。
        //   代价是：用户在聊天里说「打开这个网页看看」，模型只能答「我没有浏览器能力」——
        //   它说的是实话，但用户会以为这产品不能自动化浏览器。
        //
        //   这里只放 6 个高频动作（约 700 tok），覆盖「按 URL 打开 → 读内容 → 截图 → 多页面」：
        //     NavigateAsync      按任意 URL 导航（BrowserOpen 只认被测系统菜单名）
        //     SmartGetText       按选择器取文本
        //     SmartEvaluate      执行 JS（取 title / 结构化数据）
        //     BrowserScreenshot  截图
        //     ListPages / SwitchToPage   接管 window.open 出来的新窗口
        if (_playwrightTools is not null)
        {
            // ★★★ 2026-12-06：**给聊天链接上"拉"式的页面来源**。
            //
            //   背景（128 实测，会话记录原文）：工具确实挂上了，但每次调用都返回
            //   `[NavigateAsync] [导航失败]: Object reference not set to an instance of an object.`
            //   —— `SetPage` 只有执行链会调，聊天链从来没人推页，`_page` 恒为 null。
            //   模型据此断定"浏览器引擎坏了"，改用 HTTP 兜底，真正的病因被完全掩盖。
            //
            //   这里把协同会话（用户正在看的那个浏览器）作为页面来源：它已经处理了
            //   "连不上 / 没有可见页 / 页被关掉"，且与 BrowserOpen 同源，不会出现
            //   "协同工具看到的页"与"Playwright 工具看到的页"是两回事。
            //
            //   尊重 `BrowserCoDrivePolicy`：用户关掉 codrive＝"别碰我的页面"，
            //   此时不接来源，工具会明确回"没有绑定浏览器页面"，而不是偷偷操作。
            if (BrowserCoDrivePolicy.IsEnabled)
            {
                _playwrightTools.PageProvider = async ct =>
                {
                    var (page, error) = await _browserCoDrive.GetPageAsync(ct).ConfigureAwait(false);
                    return ((object?)page, error);
                };
            }

            var chatBrowserTools = DynamicToolProvider.GetPlaywrightFunctions(_playwrightTools)
                .Where(f => ChatBrowserWhitelist.Contains(f.Name))
                .ToList();

            _alltools.AddRange(chatBrowserTools);

            _logService?.AddLog("Agent",
                $"聊天模式挂载浏览器工具 {chatBrowserTools.Count} 个：" +
                string.Join(", ", chatBrowserTools.Select(t => t.Name)), "info");
        }

        // 后台搜索(ripgrep,只读 / 免审批).
        // ★ 它是唯一"本轮可以结束,结果还能回来"的搜索通道:background=true 时把活交给
        //   _backgroundJobs,跑完投收件箱并广播,界面据此放音并把 agent 叫醒.
        _alltools.AddRange(new Agent.Tools.SearchTools(
            _backgroundJobs,
            sessionIdProvider ?? (static () => null),
            (tag, msg) => _logService?.AddLog(tag, msg, "step")).AsFunctions());

        // 安全扫描工具已并入 AgentFactoryTools.GetBuiltinTools(受面板勾选控制),这里不再无条件追加.


        // SkillService 动态脚本技能 (Python/PS1 等)
        // ★ 2026-10-23:按 chatMode 过滤——自控模式只放行电气/自控类,测试模式排除之
        var dynamicSkills = _storage.GetSkills()
            .Where(s => s.IsEnabled && !s.IsKnowledgeSkill && s.ImplementationType?.ToUpper() != "MCP")
            .Where(s => chatMode == ChatMode.Control
                ? IsControlDomainSkillModel(s)
                : !IsControlDomainSkillModel(s))
            .ToList();

        foreach (var skill in dynamicSkills)
        {
            _alltools.Add(DynamicToolProvider.CreateFunctionFromSkill(
                skill, _skillService, _appContext, _storage));
        }

        // ★ 2026-10-31 P2:SOS 19 个 / 企业微信 4 个按"名单里真的有没有"决定构造.
        //   这两套是企业内网/IM 专用,测试场景基本不用;旧实现无条件构造 23 个工具,
        //   反射 + schema 全跑一遍,最后被白名单一条不剩地过滤掉.
        // ★ P2:子 Agent 定义声明了 SOS 工具也要构造(否则独立授权拿不到实体).
        bool needSos = p2ConstructFilter == null
            || p2ConstructFilter.Any(n => n.StartsWith("Sos", StringComparison.OrdinalIgnoreCase))
            || p2Granted.Any(n => n.StartsWith("Sos", StringComparison.OrdinalIgnoreCase));
        if (needSos)
        {
            SosTools.Init(_sosService, _sosDbService, _sosTextIndex);
            _alltools.AddRange(AgentFactoryTools.GetSosTools());
        }

        bool needWeCom = p2ConstructFilter == null
            || p2ConstructFilter.Any(n => WeComToolNames.Contains(n))
            || p2Granted.Any(n => WeComToolNames.Contains(n));
        if (needWeCom)
        {
            WeComTools.Init(_storage);
            _alltools.AddRange(AgentFactoryTools.GetWeComTools());
        }

        var tools = new List<AIFunction>();

        // mcp工具
        if (IsMcpEnabled)
        {
            // ★★★ 2026-12-08（B2）：**第三方描述当不可信输入处理**。
            //   MCP 工具的 description 由对方服务器提供，却会原样进模型工具清单（与系统提示同一层级），
            //   而界面上根本不显示这段文字 —— 这是间接注入最典型的入口。
            //   这里统一：加"不可信"分界标记 + 显式长度上限（2,000）+ 命中指令式特征记告警。
            //   不做"检测即拦截"：检测器不是边界（自适应攻击可绕过），真正的边界在审批与权限层。
            foreach (var mcpTool in _mcpService.GetMcpTools())
            {
                tools.Add(ToolDescriptionGuard.Wrap(mcpTool, "MCP"));
            }
        }

        // ★ 2026-11-01 A2A:远端 Agent 作为工具(与 MCP 同层级,由"全局能力开关"控制).
        //   开关持久化在 ToolModel.IsA2AEnabled——本方法拿不到 UI 的瞬态状态,
        //   且该开关本就该跨重建/重启保持.
        if (_storage.ToolModel.IsA2AEnabled)
        {
            try
            {
                foreach (var a2aTool in _a2aService.GetTools())
                {
                    // ★ 2026-12-08（B2）：远端 Agent 的描述同样是第三方内容，同一条守卫
                    tools.Add(ToolDescriptionGuard.Wrap(a2aTool, "A2A"));
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("Agent",
                    $"A2A 工具加载失败，本次对话不挂载远端 Agent：{ex.Message}", "error");
            }
        }
        // ★ 2026-10-20:filterTools 为空列表 = "UI 白名单尚未同步"的启动竞态残留.
        //   合法白名单至少含 core 锁定工具(UI 上不可取消勾选)→ 永不为空;
        //   旧实现把空列表当"用户全不勾"处理 → _alltools 一条都进不来 → Agent 只有
        //   常挂工具(run_shell/RequestTools/WorkingMemory/GetWeather/技能工具),
        //   线上复现:用户勾了截图工具,agent 仍用 run_shell + mspaint,产品工具
        //   一次都没被调用.这里回退全量并告警——审批边界由
        //   ApprovalRequiredAIFunction + UseToolApproval 中间件保证,不因回退失守.
        var effectiveFilter = filterTools;
        if (effectiveFilter is { Count: 0 })
        {
            LogService.Instance.AddLog("Agent",
                "filterTools 为空列表（UI 工具白名单未同步），本次回退为全量工具集。", "warning");
            effectiveFilter = null;
        }

        // 如果传入了过滤列表,则进行筛选;null = 全量.
        // ★ 必须用 AddRange 而非整体赋值 `tools = _alltools`——后者会把先加入的
        //   MCP 工具静默冲掉(全量模式下 IsMcpEnabled 收集的工具全部丢失).
        // ★ P2:工具级全局禁用名单对父 Agent 同样生效(fail-closed).
        //   用户把某工具写进 DisabledTools 却仍在面板里勾着时,不许靠白名单把它带回来.
        // ★★ 2026-11-15(P2,T5):白名单比对**一律大小写不敏感**.
        //   旧写法用 List<string>.Contains 直接比对白名单(Ordinal 敏感),
        //   UI 里存成 `run_shell` 而 `AIFunction.Name` 是 `RunShellCommand` 时工具静默消失,
        //   日志里只有"call N tools"看不出少了谁.铁律 23(tools/Tools 大小写)的第二现场.
        var filterSet = effectiveFilter is null
            ? null
            : new HashSet<string>(effectiveFilter, StringComparer.OrdinalIgnoreCase);

        if (filterSet != null)
        {
            // 2026-12-06：聊天浏览器白名单**豁免 filterSet**。
            //   否则用户在 Toolconfig 里没勾 NavigateAsync 时，模型在聊天里永远拿不到它
            //   （表现为"我没有打开网页的能力"，而实际上能力是存在的）。
            tools.AddRange(_alltools.Where(t =>
                (filterSet.Contains(t.Name) || ChatBrowserWhitelist.Contains(t.Name))
                && !p2Disabled.Contains(t.Name)));
        }
        else
        {
            tools.AddRange(_alltools.Where(t => !p2Disabled.Contains(t.Name)));
        }

        // ★ 2026-12-06 临时诊断：定位"聊天模式为什么拿不到 NavigateAsync"。
        _logService?.AddLog("Agent",
            $"[诊断] {name}: _alltools={_alltools.Count} tools={tools.Count} "
            + $"playwrightInAll={_alltools.Count(t => t.Name is "NavigateAsync" or "SmartGetText" or "BrowserScreenshot")} "
            + $"playwrightInTools={tools.Count(t => t.Name is "NavigateAsync" or "SmartGetText" or "BrowserScreenshot")}",
            "info");

        var persistentShell = new LocalShellExecutor(
            new()
            {
                Mode = ShellMode.Persistent,
                AcknowledgeUnsafe = true,
                WorkingDirectory = Core.Services.DataRoot.Resolve(),

                // ★ 2026-10-19:必须显式设置超时——包文档明写 Timeout 默认 null = **禁用超时**.
                //   实测事故:模型发了 `Get-ChildItem -Path C:\,D:\ -Recurse`(全盘搜索),
                //   持久会话里跑了 20+ 分钟不返回,后续所有 run_shell 排队等同一会话,
                //   聊天界面"没有任何反应"(pwsh 进程 CPU 18 分钟 / 759MB).
                //   超时会终止进程树,让模型收到错误后继续,而不是永久挂死会话.
                //   300s:覆盖技能构建(scaffold/CDP 出图)等正常长任务,又能兜住跑飞的命令.
                Timeout = TimeSpan.FromSeconds(300)
            });

        var envProvider = new ShellEnvironmentProvider(persistentShell);

        var shellTool = persistentShell.AsAIFunction(requireApproval: true);

        tools.Add(shellTool);

        // ★★★ 2026-11-19：**浏览器协同**（人机共操作内置浏览器）。
        //   为什么不走白名单：这些工具是"说话就能用"的协同动作，不该要求用户先去面板勾选；
        //   也不该进 ChatModeCatalog.DefaultTools —— 那会和这里的直接 Add 撞成同名两份
        //   （框架按名字去重，重复实例会在首次对话抛 InvalidOperationException）。
        //   开关：TestStudio/logs/browser-codrive.txt 写 off 即关闭（默认开）。
        // ★★★ 2026-11-19：**AWVS / AppScan**（两家商业扫描器的 Agent 入口）。
        //
        //   背景：`SecurityScanTools` 里 AWVS 有 18 个方法、AppScan 有 5 个，全是真实现
        //   （AWVS 走 HTTP API、AppScan 走远程 MCP），但**一个都没注册** ——
        //   用户问"扫一下这个网站"，模型只能答"没有工具"。这就是"实现了但拿不到"的翻版。
        //
        //   为什么不进默认集：11 个 schema 约 1.5~2k token/轮，而它们只在用户
        //   提到 AWVS/AppScan/应用扫描时才用得上 ⇒ 挂进路由组「安全扫描」按意图挂载。
        var securityTools = global::Tools.Services.SecurityToolsRegistry.Logic;
        if (securityTools is not null)
        {
            // ★★★ 2026-11-19（第二轮）：**别一个个挂**。
            //   先前把 12 个方法挂成 12 个工具，schema 约 2k token —— 用户直接反馈
            //   "安全扫描工具占用 token 太多"。收成 4 个调度器（action 分派）：
            //   读 2 个免审批（status/list/progress/report、policies/progress），
            //   写 2 个逐次审批（connect/start/stop）。
            //   读写分两个工具而不是一个，是因为审批按**工具名**判 ——
            //   混在一个里就只能整包审批，查一次进度弹一次窗，用户很快会把审批关掉。
            var scanners = new global::Tools.Services.BusinessScannerTools(securityTools);

            tools.Add(AIFunctionFactory.Create(scanners.AwvsQuery));
            tools.Add(AIFunctionFactory.Create(scanners.AppScanQuery));
            tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(scanners.AwvsControl)));
            tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(scanners.AppScanControl)));
        }

        // ★ 2026-11-19：**主机运维的写入口**（新增主机 / 加入监控）。
        //   同样放在白名单之后：它们是"说话就能办"的管理动作，不该要求先去面板勾选；
        //   写的是凭据与监控清单，所以逐次审批（ApprovalRequiredAIFunction）。
        tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(Agent.Tools.RemoteHostTools.RemoteHostAdd)));
        tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(Agent.Tools.RemoteHostTools.MonitorAddTarget)));

        if (BrowserCoDrivePolicy.IsEnabled)
        {
            var coDrive = new BrowserCoDriveTools(_browserCoDrive, () => _testBridgeProvider.IsExecutionRunning);
            var coDriveFns = coDrive.AsFunctions().ToList();

            // ★★★ 2026-11-29：**从源头消掉同名的内置浏览器工具**。
            //   `BuiltinTools` 与 `BrowserCoDriveTools` 各有一套 BrowserOpen /
            //   BrowserScreenshot / BrowserType。两批同时进 tools，装配期就报
            //   「[工具重名] BrowserOpen×2、BrowserScreenshot×2、BrowserType×2」；
            //   而框架按工具名(Ordinal)去重，两个**不同实例**的同名工具会让它在
            //   **首次对话**时抛 InvalidOperationException —— 现场离根因极远。
            //
            //   取舍：协同模式开启时以**协同版为准**。它操作的是"用户正在看的那个窗口"，
            //   打开/点击/输入都要审批；内置版是另起一个受控浏览器，语义与"协同"相反。
            //   末尾那道通用去重仍然保留，但它是事后擦屁股（保留首次＝保留内置版，
            //   与协同语义相反），不能替代这里的源头处理。
            var coDriveNames = coDriveFns
                .Select(f => f.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            tools.RemoveAll(f => coDriveNames.Contains(f.Name));

            foreach (var fn in coDriveFns)
            {
                // 读免审批；写（打开/点击/输入）包审批 —— 这是"用户正在看的那个窗口"
                tools.Add(BrowserCoDriveTools.WriteToolNames.Contains(fn.Name)
                    ? new ApprovalRequiredAIFunction(fn)
                    : fn);
            }
        }

        // ★★★ 2026-11-18：**无审批人的场景，装配期就剔除需审批工具。**
        //   定时任务的 TaskAgent 在定时器线程执行，没有人会去点审批弹窗 ——
        //   审批请求挂住的结果是"任务什么都不做，也不报错"，比失败更难发现。
        //   为什么剔除而不是"调用时拒绝"：模型看不到工具就不会尝试，也不会绕道；
        //   若留着手让它试，"拒绝"还要求审批链路本身有超时兜底（那是更长的一条路）。
        //   判据用「类型 + 名字」双保险：ApprovalRequiredAIFunction 是结构性判据；
        //   名字黑名单兜住 requireApproval:true 的 shell 这类由工厂方法产生的包装。
        if (excludeApprovalRequiredTools)
        {
            static bool NeedsApproval(AIFunction fn) => ToolNeedsApproval(fn);

            var removed = tools.Where(NeedsApproval).ToList();
            if (removed.Count > 0)
            {
                tools.RemoveAll(NeedsApproval);
                LogService.Instance.AddLog("AgentFactory",
                    $"[{name}] 无人值守模式：已剔除 {removed.Count} 个需审批工具"
                    + $"（{string.Join("、", removed.Select(t => t.Name))}）"
                    + "—— 审批请求无人处理会静默挂住，故装配期即排除。", "warning");
            }
        }


        // ★★★ 2026-11-17:池 = **本次真的会进请求的那份清单**(`tools`),不再用 `_alltools`.
        //
        //   事故(用户 2026-11-17 09:37 报障):模型 RequestTools 之后拿到"已加载:…GlobalSearch…"
        //   的回执,下一轮却在实际函数清单里找不到它,只能自己判断"GlobalSearch 未真正挂载".
        //   根因是两套集合不一致:
        //     · `_alltools` = **所有构造出来的工具**(不看面板勾选)
        //     · `tools`     = 白名单过滤后的,真正会进 ChatOptions.Tools 的那批
        //   RequestTools 从 `_alltools` 取 ⇒ 能把"用户没勾选"的工具也塞进本轮 options,
        //   但下一轮请求是从 ChatOptions.Tools 重建的,路由只能在**已存在**的工具里保留,
        //   复活不了一个根本不在清单里的名字 ⇒ 回执与事实不符,模型只能靠猜.
        //   现在池直接闭包读 `tools`:拿得到的必然进得了请求;拿不到的走"未启用"分支,
        //   让模型如实请用户去面板勾选(那条文案见 AgentFactoryTools.GetDynamicTools).
        // ★ P2:`tools` 在装配时已剔除全局禁用名单 ⇒ 这里天然不会给否决工具开后门.
        // ★ P2:池同样剔除全局禁用名单 —— 否则模型可以用 RequestTools 按类别把
        //   被否决的工具重新捞回来,等于给全局禁用开了一条后门.
        var requestPool = tools.Where(t => !p2Disabled.Contains(t.Name)).ToList();
        tools.Add(AgentFactoryTools.GetDynamicTools(() => requestPool, toolRouting.Activate));

        // ★ 2026-11-19：**FindTools** —— "名字索引"入口（ToolSearch 的最小形态）。
        //   与 RequestTools 配套：FindTools 查名字（只回索引，不加载 schema）→ RequestTools(名字) 加载。
        //   这样模型不必先猜"这属于哪一类"，路由猜错时也有自救路径。
        tools.Add(AgentFactoryTools.GetToolFinder(() => requestPool));

        // ★ 2026-11-19：**DropTools** —— 渐进披露的第三个动词（unload）。
        //   用完即卸是最省的时机：模型自己知道"这一步做完了"，比等 LRU 挤掉准得多。
        tools.Add(AgentFactoryTools.GetToolDropper(() => requestPool, toolRouting.Deactivate));

        // ★ 会话工作记忆(memory.md):工具常驻(与会话绑定,经委托读当前会话 id).
        //   与 Agent 上下文 Provider 一起,构成"读侧回注 + 写侧沉淀"的闭环.
        // ★ 2026-11-14:计划模式的软指引注入(启用时每轮带"先出计划别动手").
        //   与 EnterPlanMode/ExitPlanMode 工具配套;关闭时返回空 AIContext,零开销.
        tools.Add(AIFunctionFactory.Create(PlanTools.EnterPlanMode));
        // ExitPlanMode 走审批:弹窗确认 = 用户对计划本身的评审动作.
        tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(PlanTools.ExitPlanMode)));

        var workingMemoryService = new Core.Services.WorkingMemoryService();
        var workingMemorySessionId = sessionIdProvider ?? (static () => null);
        // ★★★ 2026-11-15:plan 开关改为按会话隔离,与 todo / goal / 工作记忆 / 会话日志
        //   **共用同一个 id 委托**.少这一行 ⇒ IsActive 永远读全局槽,切会话时
        //   A 会话的"先出计划别动手"会串到 B 会话(软指引串台,比单纯状态泄漏更隐蔽).
        Core.Models.AgentPlanMode.SetSessionIdProvider(workingMemorySessionId);
        // ★ 2026-12-11：Grill 模式与 plan/todo/goal/工作记忆共用同一个会话 id 委托，
        //   否则切会话时 A 的"拷问状态"串到 B（软指引串台，比状态泄漏更隐蔽）。
        Core.Models.GrillMode.SetSessionIdProvider(workingMemorySessionId);
        var workingMemoryTools = new WorkingMemoryTools(workingMemoryService, workingMemorySessionId);
        foreach (var fn in workingMemoryTools.AsFunctions()) tools.Add(fn);

        // ★ 2026-12-05（调研报告 ⑤）：常驻答案——跨会话反复确认过的结论。
        //   注入侧另有 MentalModelContextProvider；这里只给"看证据"与"手动提纯"两个入口。
        var mentalModelTools = new MentalModelTools(workingMemoryService);
        foreach (var fn in mentalModelTools.AsFunctions()) tools.Add(fn);

        // ★ 2026-11-14:待办(todo)——多步任务的进度锚点.
        //   借鉴 DeepSeek Harness:整表覆盖 + 三态 + 无 id.解决的失败模式是
        //   "长任务做到一半忘了进度":重复劳动,漏做步骤,用户也看不出它在干什么.
        //   与会话 id 同口径(与工作记忆共用 provider),切换会话不必重建 Agent.
        var todoTools = new TodoTools(new Core.Services.AgentTodoStore(), workingMemorySessionId,
            sid =>
            {
                // 只读面板靠这个事件刷新;界面未就绪 / 事件聚合器未挂时静默跳过,
                // 不能让一次成功的 TodoWrite 因为 UI 没起来就返回失败.
                try { _ea.GetEvent<AgentTodoChangedEvent>().Publish(sid ?? ""); }
                catch { }
            });
        foreach (var fn in todoTools.AsFunctions()) tools.Add(fn);

        // ★ 2026-11-14:目标(goal)轮次预算——长任务的事前预算,防无界自循环.
        //   预算耗尽 → goal-budget-exhausted 结局(不带"继续"按钮,要用户先决策).
        var goalTools = new GoalTools(workingMemorySessionId);
        foreach (var fn in goalTools.AsFunctions()) tools.Add(fn);

        // ★ 2026-12-11：需求锁定卡落盘（/grill-me 收敛后调 GrillLock）。
        //   挂载由条件常驻组 "grill" 控制（GrillMode 活跃时才进请求），
        //   这里先构造好——构造不等于每轮发 schema，路由层会按条件摘挂。
        var grillTools = new GrillTools(workingMemorySessionId);
        foreach (var fn in grillTools.AsFunctions()) tools.Add(fn);

        // ★ 2026-12-11：零上下文评审推进器。它需要三样东西：会话 id（按会话隔离状态）、
        //   子代理目录（校验评审者只读）、派发台账（核对"确实换过上下文"）。
        //   ★ 评审者必须是**独立上下文**的子代理 —— 这是 EGM 那条结论的落点：
        //   同上下文自评只会越评越对，所以这里不提供"主 Agent 自己评"的入口。
        Core.Models.ReviewProtocol.SetSessionIdProvider(workingMemorySessionId);
        var reviewTools = new ReviewTools(
            workingMemorySessionId,
            key => _agentRegistry.Find(key),
            DelegationLedger.Shared,
            // 父白名单：begin 时据此判"评审者派出去能不能真读到东西"（没勾 ReadFile 就拦住）
            () => effectiveFilter);
        foreach (var fn in reviewTools.AsFunctions()) tools.Add(fn);

        // ★★★ 2026-12-08（G9）：文件历史（改坏了能回退）。
        //   ★ 两个工具待遇不同：ListFileHistory 只读，直接挂；
        //     RestoreFileVersion **会改文件内容**，必须包审批 —— 它和 RunShellCommand
        //     同属"改了就没法当没发生"的那一类，模型不该自己决定回退。
        // ★ 2026-12-08 强化：会话级批量回退同样是写操作（一次改几十个文件），必须审批。
        string[] fileHistoryWriteTools = ["RestoreFileVersion", "RestoreSessionChanges"];
        foreach (var fn in new FileHistoryTools().AsFunctions())
            tools.Add(Array.IndexOf(fileHistoryWriteTools, fn.Name) >= 0
                ? new ApprovalRequiredAIFunction(fn) : fn);

        // ★ 2026-11-14:向用户提问(user-questions 通道).免审批——提问无副作用,
        //   弹窗本身就是用户交互;署名按 agent 名(子 Agent 提问不会冒充主 Agent).
        // ★ 2026-12-06：**取用时再读静态兜底**，不要在构造时定死。
        //   宿主（AgentHost/TUI）是在容器建好之后才设 `DefaultAskPrompt` 的，
        //   而 `_askPrompt = askPrompt ?? DefaultAskPrompt` 在构造函数里就求值了 ⇒
        //   宿主那条通道永远接不上（128 实测：AskUser 一直回"当前没有可用提问通道"）。
        var interactionTools = new InteractionTools(owner: name, prompt: _askPrompt ?? DefaultAskPrompt);
        foreach (var fn in interactionTools.AsFunctions()) tools.Add(fn);

        // 隐私脱敏开关按当前配置刷新(改配置后重建 Agent 即生效)
        Middlewares.PiiRedactor.Enabled = _storage.ConfigModel.PiiRedactionEnabled;
        // ★ 2026-12-09（P0 calltrace）：字节级请求快照同样按配置刷新。
        //   与脱敏同源同一个 config.json —— 关脱敏却悄悄存快照，等于绕过隐私开关。
        Core.Services.CallTraceStore.Enabled = _storage.ConfigModel.CallTraceEnabled;

        // ★ 2026-10-31 多 Agent 协作:共享工作区(黑板).
        //   命令桥(TestBridgeProvider)只能传"继续/跳过/中止",传不了"哪几条用例挂了,错误栈是什么".
        //   黑板补上事实面:执行侧的 TestAgent 写,报告/指挥侧读,双方不必靠对话复述.
        //   注意它是**拉取式**的(只有工具,没有常驻注入),避免每轮固定开销.
        foreach (var fn in WorkspaceToolsFor("ChatAgent").AsFunctions()) tools.Add(fn);

        // ★ 2026-11-04 多 Agent 协同:委派入口(ListSubAgents / RunSubAgent).
        //   两道闸:① 全局开关;② 真的扫到了定义.挂了工具却没得可派,比不挂更糟
        //   (模型会硬派一个不存在的 key,然后拿失败结果瞎编).
        // ★★★ 2026-11-15 P2(授权模型):ToolPool **不再**是"父白名单过滤后的那一份".
        //   frontmatter 的 tools: 是子 Agent 的独立授权真源;UI 勾选退为"父 Agent 可见范围".
        //   三道否决闸(全局禁用工具 / 停用 key / strict 逃生开关)统一由
        //   SubAgentToolGrant 判定,禁止在这里再写第二份白名单逻辑.
        var subCatalog = "";
        IReadOnlyCollection<string> availableNames = Array.Empty<string>();
        var subPool = new List<AIFunction>();
        if (_storage.ToolModel.IsSubAgentEnabled)
        {
            var denied = _storage.ToolModel.SubAgentsDisabled ?? new List<string>();

            // ★ P2:目录的"本次不可用"按**子 Agent 自己的工具池**算.
            //   旧实现拿父白名单代替,聊天模式下明明能派安全扫描员,目录却标一堆不可用,
            //   主 Agent 看了就不敢派 —— 独立授权会被一条错误提示抵消掉.
            subPool = _alltools
                .Where(t => SubAgentToolGrant.IsPoolAllowed(
                    t.Name, p2Granted, effectiveFilter, p2Disabled, p2Strict))
                .ToList();
            availableNames = subPool.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            subCatalog = _agentRegistry.CatalogForPrompt(denied, availableNames);
            if (subCatalog.Length > 0)
            {
                var subHost = new SubAgentHost
                {
                    Depth = 0,
                    ParentName = name,
                    PersistentShell = persistentShell,
                    Workspace = _sharedWorkspace,
                    // 与父同一口径(父侧 WorkspaceToolsFor 也传 null = 默认分区).
                    // 两边给不同的会话 id 会让主/子读写不同桶,黑板就断了.
                    ConversationIdProvider = static () => null,
                    // ★ 2026-11-17:通知分区要的是**真实**会话 id(上面那个是黑板单块白板的语义).
                    //   异步委派跑完时,完成通知按这个 id 投进对应会话的收件箱.
                    SessionIdProvider = workingMemorySessionId,
                    ToolPool = subPool,
                    DisabledTools = p2Disabled,
                    StrictWhitelist = p2Strict,
                    AutoApproveAllTools = autoApproveAllTools,
                    Factory = CreateSubAgent,
                    Registry = _agentRegistry,
                    Emitter = _ea,
                    DeniedKeys = denied,
                };
                foreach (var fn in new SubAgentTools(_agentRegistry, subHost, _storage).AsFunctions()) tools.Add(fn);

                // 池里没有,但定义里写了的工具名 → 提前报,而不是等委派失败
                var poolNames = subHost.ToolPool.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missingInPool = _agentRegistry.Agents
                    .Where(a => !denied.Any(k => string.Equals(k, a.Key, StringComparison.OrdinalIgnoreCase)))
                    .SelectMany(a => AgentRegistry.UnknownTools(a, poolNames))
                    .Where(n => n is not ("RunSubAgent" or "ListSubAgents" or "ReadWorkspace" or "PostWorkspace" or "run_shell"))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (missingInPool.Count > 0)
                    _logService.AddLog("SubAgent",
                        $"以下工具名被某些子 Agent 声明，但不在子 Agent 工具池里：{string.Join(", ", missingInPool)}。"
                        + "原因通常是：名字拼错、被 DisabledTools 全局否决、strict 模式下父白名单没勾，"
                        + "或该工具本就不属于本产品内置集。被拦下是有意的（定义即授权，但授权不等于放行）。", "info");
            }
        }

        // ★ 2026-11-14:工具表在**所有** tools.Add 之后才定稿(MCP / A2A / 动态技能 /
        //   shell / 计划 / 记忆 / todo / goal / 子 Agent 都已挂好),这里拍快照给路由器.
        toolRouting.SetAllTools(tools);

        // ★★★ 2026-11-15(P2,T8):装配期做一次**同名去重断言**.
        //   框架的 `ApprovalNotRequiredFunctionBypassingChatClient` 按工具名(Ordinal)去重,
        //   遇到两个**不同实例的同名工具**会直接抛 `InvalidOperationException` ——
        //   而那是在第一次对话时才炸,报错现场离根因(哪个来源加了重名)非常远.
        //   这里提前查:日志点名两个来源,并保留第一个(不让"加一个工具就炸启动"上线).
        //   注意用 `!= true` 之外的写法没有意义:这里**不抛**,抛会变成新的启动故障.
        try
        {
            var dupes = tools
                .GroupBy(t => t.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key}×{g.Count()}")
                .ToList();
            if (dupes.Count > 0)
            {
                LogService.Instance.AddLog("AgentFactory",
                    "[工具重名] 装配期发现同名工具，已保留首次出现者：" + string.Join("、", dupes)
                    + "。同名不同实例会让框架在首次对话时抛 InvalidOperationException，必须消掉重名来源。",
                    "error");

                var seen = new HashSet<string>(StringComparer.Ordinal);
                tools = tools.Where(t => seen.Add(t.Name)).ToList();
                toolRouting.SetAllTools(tools);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AgentFactory", $"[工具重名] 检查失败（不影响装配）：{ex.Message}", "warning");
        }
        if (toolRouting.Enabled)
            LogService.Instance.AddLog("AgentFactory",
                $"[工具路由] 已启用：共 {toolRouting.FullCount} 个工具，默认只挂常驻核心 + 本轮命中的意图组；"
                + "缺少能力时模型可调用 RequestTools 按类别加载（logs/tool-routing.txt 写 off 可关闭）。", "notice");

        //skills
        // ★ 2026-10-23:按模式过滤文件型技能——自控模式只放行电气/自控类,测试模式排除之
        //   注意:UseFilter 在两参重载 Func&lt;AgentSkill, AgentSkillsSourceContext, bool&gt;(1.15.0)
        var agentSkillsProvider = chatMode == ChatMode.Control
            ? BuildSkillsProvider((s, _) => IsControlDomainText(s.Frontmatter.Name, s.Frontmatter.Description))
            : BuildSkillsProvider((s, _) => !IsControlDomainText(s.Frontmatter.Name, s.Frontmatter.Description));

        // 知识库
        // KnowledgeSkillContextProvider 会自动读取那些 IsKnowledgeSkill = true 的 Markdown 文档
        var knowledgeProvider = new KnowledgeSkillContextProvider(_storage);

        //单元测试
        var unitTestMemory = new UnitTestMemory(memoryChatClient);

        //全量测试
        var totalTestMemory = new TotalTestMemory(memoryChatClient);

        //app上下文
        var appContextProvider = new AppContextProvider(_appContext);

        // 当前生效的工具名单(filterTools 为 null 时是全量模式)
        var allToolNames = _alltools.Select(t => t.Name).ToList();

        // ★ 2026-10-31:不再把这份名单塞进 AppContextProvider 的 Instructions.
        //   它就是 ChatOptions.Tools 里已经挂上的那批函数本身,函数定义自带
        //   name/description,再用一行 "[工具] a,b,c…" 复述一遍属于重复付费
        //   (全量模式下是上百个名字 × 每轮).
        // ★ 2026-11-14:PromptContextProvider 里那处"允许使用的工具: [...]"也已删掉
        //   (同样是名字复述,且动态挂载后会列出本轮没挂的工具).现在 allToolNames
        //   只供 ScrubDisabledToolInstructions 作白名单判定,不再进 Instructions.

        // ★ 2026-10-23:身份提示词随模式切换(与 SOP 提示词同口径)
        // ★ 2026-11-01:新增聊天模式——通用助手,不预设测试/自控专家身份
        string identityPrompt = chatMode switch
        {
            ChatMode.Control => "你是拥有15年经验的电气自动化工程师，熟悉 EPLAN 级电气原理图、成套电气工程与 PLC 编程，请根据提供的上下文和 SOP 执行任务。",
            ChatMode.Chat => "你是一名经验丰富的通用助手，请根据提供的上下文和 SOP 简洁、准确地完成用户交给的任务。",
            _ => "你是拥有15年自动化测试经验的高级测试专家，请根据提供的上下文和 SOP 执行任务。"
        };

        // ★ 2026-11-15:缺工具纪律对所有模式生效,放身份提示里(代码真源).
        //   工作区的 prompt_*.txt 是旧副本,PromptService 不会覆盖已存在的文件,
        //   只改 SOP 资源的话老工作区仍然会"缺工具就自己手写".
        identityPrompt += "\n\n" + ToolGapPolicy.Text;

        // ★★★ 2026-11-16(判据层落地):对话纪律四段——红线与副作用 / 数据非指令 / 记忆护栏 / 长任务.
        //   同样放身份提示,理由同上一段:SOP 文件是老工作区的旧副本,代码才是真源.
        //   与 ToolAccessPolicy 的关系:代码负责"拒绝并回一条替代方案",这里负责
        //   "事先别去撞"——两边缺一条,模型都会在一轮里反复重试同一个被拒的操作.
        //   ★ 位置在 ToolGapPolicy 之后,子 Agent 目录之前:这段是纯静态文本,
        //     不随模式/工具变化,属稳定前缀,不影响前缀缓存命中.
        identityPrompt += "\n\n" + AgentDisciplinePolicy.Text;

        // ★★★ 2026-11-29(稳定前缀保 cache):可委派目录**移出身份提示**.
        //   原来它拼在 identityPrompt 尾部,而 Instructions 是整段 system 前缀的起点——
        //   目录随"子 Agent 开关 / 定义 md"变化,一变就作废身份 + ToolGapPolicy +
        //   AgentDisciplinePolicy 这三大段稳定文本(缓存按前缀逐字匹配,起点变后面全废).
        //   现在注册成 SubAgentCatalogProvider,精确放在 ③会话级 之后、④每问段 之前
        //   (目录是配置级,改设置才变,不该待在身份前缀里,也不跟 SOP/RAG 每问段混).
        //   ★ 与 RunSubAgent 工具同步的判据不变:目录非空才输出文本,
        //     别重演"提示词劝派活、工具却不存在"(RequestTools 同款坑).

        ServiceCollection services = new();
        // ★ 2026-10-31:删掉 WeatherProvider / CurrentTimeProvider / AgentPlugin 的注册.
        //   它们原先只为一件事存在:让下面 ChatOptions.Tools 里能挂两个"示例工具".
        //   而那两个工具一个返回硬编码假天气("cloudy with a high of 15°C"),
        //   一个与 BuiltinTools.GetCurrentDateTime 完全重复;更要命的是它们通过
        //   `Tools = [.. tools, .. plugin.AsAITools()]` **绕过了 UI 白名单**——
        //   用户把工具箱全取消勾选,这两个仍然每轮都在请求里.留着纯属噪声.
        IServiceProvider serviceProvider = services.BuildServiceProvider();

        // ★★★ 2026-11-15(前缀缓存:**顺序即成本**):框架文档写明 "Providers are called in
        //   sequence, with each receiving the output of the previous provider",即 Instructions
        //   按注册顺序拼接成 system 段.而缓存是**前缀**匹配 —— 第 3 段变了,第 1,2 段仍可命中;
        //   第 1 段变了,后面全废.旧顺序把 knowledgeProvider(每问都变)与
        //   _testBridgeProvider(每步都变)排在稳定 SOP 之后不远处,等于每轮都从那里往后重算.
        //   新顺序按"变化频率从低到高"排:稳定块 → 配置级 → 会话级 → 每步/每问.
        //   ★ 改动只涉及顺序,不改任何 provider 的内部行为;要回退就把这一段按原序还原.
        // ★★★ 2026-11-15(P1,K1):把提示词 Provider 拆成两半用同一个实例:
        //   · promptProvider 自己在链首,只输出**稳定段**(角色定义 / 占位符 / 工具挂载声明);
        //   · SopSectionContextProvider 在链尾,输出**按问题筛的 SOP 段落**(每问都变).
        //   旧实现两者同处链首 ⇒ Instructions 是顺序拼接 + 缓存按前缀匹配 ⇒ 每问从第一个 token 失效.
        //   共用实例是因为 SopSectionContextProvider 要复用 PromptContextProvider.BuildSections()
        //   的解析结果(文件读取 + 占位符替换 + 正则切分只做一次).
        var promptProvider = new PromptContextProvider(
            _promptService, _appContext, _storage, effectiveFilter ?? allToolNames, chatMode.PromptKey());

        var contextProviders = new List<AIContextProvider>
        {
            // ── ① 稳定块:决定缓存前缀能有多长 ──────────────────────────────
            //提示词
            // ★ 2026-10-23:SOP 提示词类型随模式切换——自控模式走 control.md(自动化控制 SOP),
            //   测试模式走 role.md(测试 SOP),聊天模式走 chat.md(通用对话 SOP).
            //   与 ChatPanel 传入的 instructions 同源(ChatModeExtensions.PromptKey),避免双份口径.
            // ★ 2026-11-15(K1):这里只剩稳定段,易变的 SOP 段落见链尾.
            promptProvider,
            // ★ 2026-11-14:计划模式软指引(启用时注入,关闭时空——零成本挂载)
            new PlanModeContextProvider(),
            // ★ 2026-12-11:Grill 模式(苏格拉底式需求锁定，启用时带策略+当前槽位进度)
            new GrillModeContextProvider(),
            // ★ 2026-12-11:零上下文评审(进行中时带状态+下一步；brief 只在首轮注入)
            new ReviewContextProvider(),
            // ★ 2026-10-19:技能库位置 + 已装清单 + 安装入口(Agent 不再"不知道技能库在哪")
            // ★ 2026-10-23:按 chatMode 过滤清单(自控只列电气类,测试排除电气类)
            new SkillLibraryContextProvider(_storage, chatMode),

            // ── ② 配置级:改一次设置才变一次 ────────────────────────────────
            new TestGenerationContextProvider(_storage, _testCaseTracker),
            new AutomationPreferencesProvider(_storage),
            new UserContextProvider(_storage),
            envProvider,

            // ── ③ 会话级:开一次会话变一次 ──────────────────────────────────
            new ViewContextProvider(_appContext),
            appContextProvider,
            unitTestMemory,
            totalTestMemory,
            // ★ 会话工作记忆回注(memory.md)——每轮作为临时 Instructions 注入
            new WorkingMemoryContextProvider(workingMemoryService, workingMemorySessionId),

            // ★ 2026-12-05（调研报告 ⑤）：常驻答案回注——与上面的区别是"跨会话"，
            //   一条被反复确认的结论在这里躺着，新会话开箱就知道，不必再检索一遍。
            new MentalModelContextProvider(workingMemoryService),

            // ★★★ 2026-11-29(稳定前缀保 cache):可委派目录从 identityPrompt 移到这里.
            //   配置级(改开关/定义才变),放在会话级之后、每问段之前——既不污染身份前缀,
            //   也不跟 SOP/RAG 每问段同处链尾.目录为空时 Provider 返回空 AIContext(零成本),
            //   所以无条件注册即可;它与 RunSubAgent 工具的同步仍由 subCatalog 的生成处保证.
            new SubAgentCatalogProvider(subCatalog),

            // ── ④ 每步 / 每问都变:放最后,只牺牲自己这一段 ────────────────────
            knowledgeProvider,
            new EngineStatusProvider(new EngineStatusService(_testBridgeProvider)),
            _testBridgeProvider,
            new LogContextProvider(),
            _selectedLogProvider,

            // ★ 2026-11-15(P1,K1):按用户问题筛出的 SOP 段落.
            //   它每问都变 —— 必须在链尾,否则前面的稳定前缀全废(旧实现在链首).
            new SopSectionContextProvider(promptProvider),

            // ★ 2026-11-14:与工具路由共用同一个 state,保证 SOP 承诺的工具本轮真的挂载.
            // ★ 2026-11-15(K1):从"① 稳定块"挪到这里 —— 它按**用户问题 + 本轮已挂载工具**
            //   双重过滤(IsWorkflowAvailable),同样是每问都变的那一类.
            new WorkflowHintsProvider(effectiveFilter, toolRouting),

            // ★★★ 2026-12-11(P0-3):上一轮计量回灌 —— **必须绝对链尾**。
            //   这一行每轮都变（tokens/cost/elapsed），而 system 提示词是 provider 顺序拼接 +
            //   前缀缓存：放前面会让后面所有稳定段失效。空计量（程序化调用未 Begin）时不注入。
            //   子 Agent 不挂：短任务 + 会污染父 agent 的共享计量盒。
            new MeterContextProvider(),
        };

        // RAG 检索:只有真的建好向量库才挂——没配 RAG 的用户不该为此多背一段 provider 开销
        if (_docCollection != null)
            contextProviders.Add(BuildSearchProvider());

        if (IsSkillsEnabled && agentSkillsProvider != null)
        {
            contextProviders.Add(agentSkillsProvider);
        }
        else if (IsSkillsEnabled && agentSkillsProvider == null)
        {
            LogService.Instance.AddLog("Agent", "Skills 已启用，但当前没有可用的工作空间，本次未加载 Skills。", "warning");
        }

        // ★★★ 2026-11-18:应用级 SOP（<bin>/TestStudio/SOP.md），按问题只注入命中段落.
        //   为什么不用工作区的 prompt_role.txt:那份只在"文件不存在"时写入,
        //   产品升级后老工作区永远读旧内容.应用级文件随产品走,升级即生效,零迁移.
        //   只挂测试模式:这份 SOP 写的全是测试链路,挂到自控/聊天模式会诱导模型
        //   去调本模式根本没有的工具(然后报"缺工具"),而 AGENTS.md 是跨模式通用的,仍然每轮注入.
        if (chatMode == ChatMode.Test)
            contextProviders.Add(new AppSopContextProvider());

        // ★★★ 2026-11-15:工作区 AGENTS.md 放在**最末尾**注册.
        //   框架按注册顺序拼 Instructions,前缀缓存逐字匹配 —— 指令文件是"一改就整段失效"的内容,
        //   放链尾的话它变了只作废它后面那点(本来也没有内容了),不会拖累前面的 SOP / 技能清单.
        //   开关与预算:logs/agents-md.txt(off / budget=6000 / depth=1).
        contextProviders.Add(new ProjectInstructionsContextProvider(_storage));

        // ★ 2026-11-22：链尾观察者（默认关闭）。放在最后才能看到前面所有 Provider 的合并结果，
        //   用来回答"每轮 13k 输入到底是谁贡献的"——这个项目已经因为猜错成本结构浪费过一轮优化。
        if (!string.IsNullOrWhiteSpace(PromptDumpProvider.Directory))
            contextProviders.Add(new PromptDumpProvider(PromptDumpProvider.Directory!, chatMode.ToString()));


        // ★ 2026-11-15(P1 子 Agent 覆盖):确定性委派路由提示放**链尾**.
        //   它是"每问变"的一段,且只在命中领域时才注入;放最后 = 它变化时只作废自己,
        //   前面整段 SOP / 技能 / AGENTS.md 的前缀缓存都不受牵连.
        //   ★ 与 subCatalog 同源:委派工具没真挂上就绝不注册,不重演
        //     "提示词劝派活,RunSubAgent 却不存在"的老坑(RequestTools 同款).
        //   ★ 不交给 LLM 判断派谁:SubAgentRoutePolicy 直接复用 ToolRoutingCatalog.MatchGroups,
        //     零额外推理,零额外调用;这里只做"停用 / 定义没加载 / 白名单里没有可用工具"三道过滤.
        if (subCatalog.Length > 0)
        {
            // ★ P2:与 CatalogForPrompt 共用**同一份子 Agent 工具池**判"有没有可用领域工具".
            //   旧实现用父白名单,会把"主 Agent 没勾,但子 Agent 按定义拿得到"的活误判成派不动.
            IReadOnlySet<string> hintAvailable =
                availableNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
            contextProviders.Add(new SubAgentRoutingHintProvider(
                _agentRegistry, _storage.ToolModel.SubAgentsDisabled, hintAvailable));
        }

        // ★★★ 2026-12-04（P2-15）：system 前缀稳定性计量器，**默认开启**、链尾、只读。
        //   它回答的是"账单为什么变贵"：服务端 prompt cache 按逐字公共前缀命中，
        //   任何一段插入时间戳/随机顺序，都会让整段前缀从那一刻起按未命中计价，
        //   而界面上看不出任何异常。这里把"变了多少 / 从哪变"落到 logs/PromptCache/<会话>.log。
        //   为什么不做"冻结复用"：本仓用户改 role.md / AGENTS.md 期望下一轮生效，
        //   冻结等于让编辑功能看起来坏掉（与 CLI 类产品的取舍相反，见 PromptCacheMeter 注释）。
        contextProviders.Add(new PromptStabilityProvider(
            identityPrompt,
            tools.Select(t => t.Name),
            activeConfig?.Model,
            sessionIdProvider));

        string dbPath = Path.Combine(AgentService.AppDataRoot, "chat_history.db");

        // ★★★ 2026-11-15(C5 补刀,真机崩过的那个):历史表结构**就地升级**.
        //   `EnsureCollectionExistsAsync` 只建不改 —— C5 给 `ChatHistoryItem` 加了 `Seq`,
        //   老机器上已有的 ChatHistory 表没有这一列,于是**每条消息**读历史都撞
        //   `SqliteException: no such column: "Seq"`,外层被包成 "Call to vector store failed.".
        //   ★ 这里只能 ALTER,不能像 RagSchema 那样删库:rag.db 是可再生索引,
        //     chat_history.db 是**用户的聊天记录**,删了等于清空所有会话.
        //   ★ 必须在 new SqliteVectorStore 之前调(第一次读历史时列就要齐).
        // ★ 2026-11-22：先把库文件建出来，再切 WAL。
        //   `PRAGMA journal_mode=WAL` 是**库级持久属性**，但必须作用在已存在的库上；
        //   文件不存在就跳过的结果是"第一次运行仍是 DELETE 模式"，多人同时写第一次就撞 SQLITE_BUSY。
        //   这里只创建空文件，**不建表** —— 表结构仍由 EnsureCollectionExistsAsync 负责。
        //   ★★ 目录也要先建：SQLite 不会替你建父目录，`--data-root` 指到不存在的目录时
        //      报的是 "unable to open database file"，根本看不出是目录没建。
        var dbDir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dbDir)) Directory.CreateDirectory(dbDir);

        if (!File.Exists(dbPath))
        {
            using var ensure = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
            ensure.Open();
        }

        ChatHistorySchema.Migrate(dbPath, _logService);

        // Default Timeout：写冲突时不要立刻抛 SQLITE_BUSY（默认命令超时 30s 内会忙等重试）
        VectorStore vectorStore = new SqliteVectorStore($"Data Source={dbPath};Default Timeout=30");

        var agentOptions = new ChatClientAgentOptions
        {
            Name = name,
            RequirePerServiceCallChatHistoryPersistence = true, // 开启逐次持久化
            EnableMessageInjection = true, // 开启消息注入

            // ★★★ 2026-12-04（P0-3 批次并行）：打开框架层的并发调用。
            //   MAF 1.28 的 `ChatClientAgentOptions.AllowConcurrentInvocation` 是**客户端级**开关
            //   （MEAI 的 per-tool 并发仍是 open design，microsoft/agent-framework#7914），
            //   打开后同一批工具调用会并行执行。
            //
            //   ★ 安全性不靠这里保证，靠 `ToolConcurrencyGate`：只有"只读 + 无共享可变状态"的
            //     工具直通（白名单），其余全部排队拿全局写闸 —— 也就是官方文档说的
            //     "thread-safe so long as the AIFunction instances are also safe" 的责任下推。
            //   ★ 含审批的批次不会被并行：MEAI 会把整批降级成审批请求（任一工具需审批 ⇒ 全批都需）。
            AllowConcurrentInvocation = true,

            ChatOptions = new ChatOptions
            {
                Instructions = identityPrompt,
                // ★ 2026-10-31:不再并入 AgentPlugin.AsAITools()(GetWeather/GetCurrentTime).
                //   那两个是脚手架时代的示例工具,且**不受 filterTools 白名单约束**,
                //   等于用户取消勾选也照发.工具集现在只有一条来源:白名单过滤后的 tools.
                // ★ 2026-12-01：extraTools = 调用方临时提供的工具（AG-UI 的 tools[]，即前端工具）。
                //   放在最后合并，不参与 filterTools 白名单（那些是产品内置工具）。
                // ★★★ 2026-12-07（G6）：hooks 在这里统一挂到**所有**工具上（审批在外、hook 在内）
                Tools = WithHooks(tools, extraTools),
                // ★ 2026-10-20:显式放开单次输出上限——**回复总是被截断的根因**.
                //   请求不带 max_tokens 时,服务端用默认值(DeepSeek 官方默认 4096,
                //   多数国内中继 2K~4K)→ 长回复在 ~4K token 处被腰斩,句子断在半路.
                // ★ 2026-10-24:按模型分档(GLM-5.3 电气出图实测):
                //   ① GLM-5.3 是推理模型,reasoning_content **计入 completion_tokens**
                //      (实测 max_tokens=20 全耗在思考,正文为空),且 coding 端点
                //      **忽略 thinking:disabled**(思考关不掉)⇒ 8192 被 reasoning 挤占后,
                //      "写 700 行 build 脚本"这类大工具调用参数必被截断成半截 JS.
                //      实测该端点 max_tokens 65536 仍 200 ⇒ GLM 系提至 32768 留足预算.
                //   ② 其他模型(deepseek-v4-flash / qwen3-max)官方上限 8192,保持不变
                //      (超上限部分端点直接 400).
                // ★ 2026-11-14:数值改由"AI 配置"决定(AiModel.MaxOutputTokens),
                //   留空仍按上面的分档.调小用于验证"截断 → 结局提示 → 继续生成"整条链路.
                MaxOutputTokens = AiModelLimits.MaxOutputTokens(activeConfig)
            },

            AIContextProviders = contextProviders,

            // ★ 2026-11-14:历史回放的条数/字符预算同样来自模型配置(默认 60 / 12000).
            //   调大 = 长会话记得更多(吃输入 token);调小 = 省 token 但更早"忘事".
            ChatHistoryProvider = new VectorChatHistoryProvider(
                vectorStore,
                // ★★★ 2026-11-29(P1-12)：历史 DB key 的稳定化。Web 的会话 key 固定，重建 Agent
                //   （LRU 淘汰后重进）若仍用随机 Guid 会换 DB key ⇒ 前端有历史、模型已失忆。
                //   传了 stableHistoryDbKey 就用它派生 state，重建后同一会话命中同一份历史。
                //   桌面不传（null）⇒ 沿用随机 Guid 的旧行为，切会话/多会话不受影响。
                stateInitializer: stableHistoryDbKey is null
                    ? null
                    : _ => new VectorChatHistoryProvider.State(stableHistoryDbKey),
                messageLimit: AiModelLimits.HistoryMessageLimit(activeConfig),
                // ★★★ 2026-12-04（P1-6）：历史预算改用 **token**。
                //   旧的是 HistoryCharBudget（字符）—— 同一数字在中文方案与日志片段里的真实占用
                //   差 2~3 倍，压缩/轮换阈值永远调不准。换算规则见 AiModelLimits.HistoryTokenBudget：
                //   显式 HistoryTokenBudget > HistoryCharBudget × 0.6（保留老配置的保守意图）> 默认 8000。
                tokenBudget: AiModelLimits.HistoryTokenBudget(activeConfig),
                // ★ 2026-12-02（C2）：提前轮换触发比例。**用户显式配置 > 自动调参 > 默认 75**。
                //   自动调参读 logs/ContextBudget 的真实观测（硬裁率 / 轮换率），见 RotationTuning。
                rotationTriggerPercent: RotationTuning.Effective(activeConfig),
                // ★ 2026-11-15:只用于 ContextBudgetMeter 的 A/B 观测(默认值不变).
                summarizeTokens: compactionSummarizeTokens,
                // ★★★ 2026-11-15(P1):把消息正文写进会话日志时用的"UI 会话 id".
                //   与日志的事件文件名同源(ChatPanel 的 CurrentSessionId),
                //   所以 messages 文件与 .jsonl 事件文件天然同名同会话;
                //   程序化调用方(生成服务 / 子 Agent)传 null ⇒ 不写,那边没有会话概念.
                uiSessionIdProvider: sessionIdProvider,
                // ★★★ C1(2026-11-15):压缩管线在这里注入——"裁 → 压"两步同住历史读取侧.
                //   失败降级在 Provider 内部(记 warning,本轮不压缩),不会打死整轮对话.
                compactor: historyCompactor,
                logService: _logService,
                // ★ 2026-12-02：预算日志带上模型名 —— 按模型调比例的前提
                modelName: activeConfig?.Model),
            //ChatHistoryProvider = new InMemoryChatHistoryProvider(
            //    new InMemoryChatHistoryProviderOptions
            //    {
            //        //exclude messages that came from AI context providers.
            //        StorageInputRequestMessageFilter = messages => messages.Where(m => m.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.AIContextProvider && m.GetAgentRequestMessageSourceType() != AgentRequestMessageSourceType.ChatHistory),
            //        ChatReducer = new MessageCountingChatReducer(10),

            //    })
        };

        // 构建 Agent 并添加中间件
        var agent = chatClient
            .AsAIAgent(agentOptions, services: serviceProvider)
            .AsBuilder()
            .Use(AgentMiddlewares.LogMiddleware, AgentMiddlewares.LogStreamingMiddleware) // 运行日志
            .Use(AgentMiddlewares.ToolCallMiddleware) // 工具调用
            .UseToolApproval(new ToolApprovalAgentOptions
            {
                //Built-in all-tools rule
                //AutoApprovalRules = [AgentSkillsProvider.AllToolsAutoApprovalRule],

                // Auto-approve read-only skill tools (load_skill, read_skill_resource).
                // run_skill_script will still require explicit user approval.
                // ★ 2026-10-20:"绕过审批"模式 → 中间件层自动批准.
                //   框架的 AllToolsAutoApprovalRule 让工具调用**不产生审批请求**,
                //   从根上杜绝弹窗(逐条 ResolveApproval 只能覆盖经过我们循环的请求).
                // ★★★ 2026-11-19：**"不可逆"不吃 Auto**。
                //   AllToolsAutoApprovalRule 是全量放行,表达不了"除了删除/签入/点删除"。
                //   于是"删掉一个 SOS 版本"和"读个文件"享受同等待遇 —— 那是 Auto 的边界事故:
                //   Auto 的本意是"别再问我",不是"什么都可以做".
                //   这里换成自定义规则:普通工具照旧不问,只有 ToolAccessPolicy.IsIrreversible
                //   命中的那次才真的弹审批(用户看得到的仍是完整参数).
                AutoApprovalRules = autoApproveAllTools
                    ? [IrreversibleAwareAutoApproval]
                    : [
                        AgentSkillsProvider.ReadOnlyToolsAutoApprovalRule,
                        FileAccessProvider.ReadOnlyToolsAutoApprovalRule,
                        SafeShellAutoApproval,   // ★ 2026-12-07：只弹危险命令
                      ],

                //Custom lambda rule
                //AutoApprovalRules =
                //[
                //    (FunctionCallContent functionCall) =>
                //        new ValueTask<bool>(functionCall.Name == AgentSkillsProvider.LoadSkillToolName),
                //],
            })
            .Build();

        // 简单的异步任务来打印快照
        _ = Task.Run(async () =>
        {
            try
            {
                if (envProvider.CurrentSnapshot != null)
                {
                    PrintSnapshot(envProvider.CurrentSnapshot!);
                }
                // 显式触发一次探测
            }
            catch (Exception ex)
            {
                _logService.AddLog("AgentFactory", $"Shell 环境探测失败: {ex.Message}", "error");
            }
        });

        // ★★★ 2026-11-14:goal 预算读写必须同会话.GoalTools(上面 909 行)用的是
        //   workingMemorySessionId;这里把**同一个委托**交给 AgentService 判预算.
        //   少传这一个参数 ⇒ 写 <sid>.json / 读 default.json,预算永不消耗(隐性失效).
        // ★ 2026-11-21：宿主可注入审批出口（Web 用 SSE + 回调 POST；桌面不传＝MessageBox 模态框）。
        //   不传时 approvalChannel 为 null，AgentService 内部自己 new 默认通道（行为与旧版逐字一致）。
        // ★ 2026-11-29(两阶段权限分类器):配置开启时才注入旁路 client,关闭则传 null——
        //   null 时 AgentService 的审批路径与引入前逐字一致(零调用、零开销、零行为变化).
        // ★ 2026-12-08：构造逻辑抽成 CreatePermissionClassifier，让"离线测误判率"用**同一份**装配
        //   （评测若另建 client，量出来的就不是生产里跑的那个东西）。
        AgentPermissionClassifier? permissionClassifier = CreatePermissionClassifier();

        return new AgentService(agent, _logService, new List<IAsyncDisposable> { persistentShell }, _ea,
            sessionIdProvider: workingMemorySessionId,
            approvalChannel: approvalBroker is null ? null : new AgentApprovalChannel(approvalBroker),
            permissionClassifier: permissionClassifier,
            // ★ 2026-12-08：作用范围一起传 —— 分类器"存在"不等于"每次都要问它"。
            permissionClassifierScope: _storage.ConfigModel.EffectivePermissionClassifierScope);
    }

    /// <summary>
    /// 按当前配置构造两阶段权限分类器（2026-12-08 从 <see cref="CreateChatAgent"/> 抽出）。
    ///
    /// <para><b>为什么抽出来</b>：离线测误判率必须用**同一份装配**。评测里另建 client，
    /// 量出来的就不是生产里跑的那个东西（不同模型/不同中间件 ⇒ 数字没有意义）。</para>
    ///
    /// <para><paramref name="ignoreConfigSwitch"/>：评测专用 —— 开关默认关，但"关着的时候
    /// 它的准确率是多少"恰恰是要测的东西。产品路径永远走默认（false）。</para>
    /// </summary>
    public AgentPermissionClassifier? CreatePermissionClassifier(
        bool ignoreConfigSwitch = false, string? ownerTag = null)
    {
        // ★ 2026-12-08：判定从布尔改成**作用范围**。Scope 显式设过就用它，
        //   否则按旧布尔回退（true→All / false→Off），老配置不需要迁移。
        if (!ignoreConfigSwitch
            && _storage.ConfigModel.EffectivePermissionClassifierScope == PermissionClassifierScope.Off)
            return null;
        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");

        // ★★★ 2026-11-29：两阶段**分别解析模型**。
        //   旧实现两阶段共用同一个 client ⇒ Stage 2 只是换措辞再问同一个模型，
        //   答案必然一致，"复核降误报"变成白花一次调用。
        //   Fast 档：只要一个 bool，小模型足够；Thinking 档：判断"表面危险但可逆"。
        //   任一档没配时 AiModelResolver 逐级回退，最终落到主对话模型（旧行为）。
        (IChatClient Client, string Model) BuildClassifierClient(AiTaskType type, string tag)
        {
            var (client, modelName) = CreateClientFor(type);
            var cfg = ResolveActiveConfig(type);
            IChatClient chat = client;
            if (GlmEndpoints.Any(e => (cfg.Endpoint ?? "").Contains(e, StringComparison.OrdinalIgnoreCase)))
                chat = GlmCompatibilityMiddleware.Wrap(chat);

            return (chat.AsBuilder()
                .Use(AgentMiddlewares.UsageMiddlewareFor(tag),
                     AgentMiddlewares.UsageStreamingMiddlewareFor(tag))
                .Build(), modelName);
        }

        var suffix = string.IsNullOrWhiteSpace(ownerTag) ? "" : "-" + ownerTag.Trim();
        var fast = BuildClassifierClient(AiTaskType.Fast, "ClassifyFast" + suffix);
        var think = BuildClassifierClient(AiTaskType.Thinking, "ClassifyThink" + suffix);

        // ★ 2026-12-08：两档解析到**同一个模型**时，把同一个实例交给两阶段 ——
        //   分类器据此跳过 Stage 2（同输入同温度必然同答案，复核只产生延迟与配额消耗）。
        var sameModel = string.Equals(fast.Model, think.Model, StringComparison.OrdinalIgnoreCase);
        var thinkClient = sameModel ? fast.Client : think.Client;

        return new AgentPermissionClassifier(fast.Client, thinkClient, _logService, ownerTag);
    }

    /// <summary>
    /// 用**指定配置项**（<c>AiModels</c> 的 key，如 <c>glm</c> / <c>deepSeek-V4</c>）构造权限分类器（2026-12-08）。
    ///
    /// <para><b>为什么需要</b>：换模型槽不该改用户配置。评测要对比"哪个模型判得准"，
    /// 而改 config.json 再改回来既危险又不可重复。这里只**读**那份配置，按它自己的
    /// 协议/端点/密钥建 client（与生产同一套 <c>AiChatClientFactory</c>）。</para>
    /// </summary>
    public AgentPermissionClassifier CreatePermissionClassifierForModel(string configKey, string? ownerTag = null)
    {
        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");
        if (string.IsNullOrWhiteSpace(configKey))
            throw new ArgumentException("配置名不能为空", nameof(configKey));

        var models = _storage.ConfigModel.AiModels;
        if (!models.TryGetValue(configKey.Trim(), out var cfg) || cfg is null)
            throw new InvalidOperationException(
                $"找不到模型配置 [{configKey}]。可用：{string.Join("、", models.Keys)}");

        var suffix = string.IsNullOrWhiteSpace(ownerTag) ? "" : "-" + ownerTag.Trim();

        IChatClient Build(string tag)
        {
            IChatClient chat = AiChatClientFactory.Create(cfg, cfg.ApiKey, cfg.Endpoint, cfg.Model);
            if (GlmEndpoints.Any(e => (cfg.Endpoint ?? "").Contains(e, StringComparison.OrdinalIgnoreCase)))
                chat = GlmCompatibilityMiddleware.Wrap(chat);

            return chat.AsBuilder()
                .Use(AgentMiddlewares.UsageMiddlewareFor(tag),
                     AgentMiddlewares.UsageStreamingMiddlewareFor(tag))
                .Build();
        }

        // ★ 同一个配置项 ⇒ 只建一个 client 交给两阶段：分类器会跳过冗余的 Stage 2。
        var client = Build("Classify" + suffix);
        return new AgentPermissionClassifier(client, client, _logService, ownerTag);
    }

    /// <summary>
    /// 创建评测判定器（2026-11-30）：Chat 槽模型 + 重试链。
    ///
    /// <para>为什么不挂在 <c>AgentService</c> 上：判定器只在跑评测时用。挂到常驻服务上，
    /// 每次对话都多一个"可能超时/可能坏 JSON"的依赖，而它在对话里根本不参与决策。</para>
    /// </summary>
    public IAgentMetricJudge CreateEvalJudge(string? ownerTag = null)
    {
        if (!_isInitialized) throw new InvalidOperationException("工厂尚未初始化，请先调用 InitializeAsync");

        var (aiClient, modelName) = CreateClientFor(AiTaskType.Chat);
        var config = ResolveActiveConfig(AiTaskType.Chat);

        var chat = BuildClientChain(
            aiClient,
            config,
            ClientChainFeature.Usage | ClientChainFeature.ModelRetry);

        return new LlmMetricJudge(chat, _logService, ownerTag, modelName);
    }

    private void PrintSnapshot(ShellEnvironmentSnapshot snap)
    {

        _logService.AddLog("AgentFactory", "--- Captured environment snapshot start ---");
        _logService.AddLog("AgentFactory", $"  Family:  {snap.Family}");
        _logService.AddLog("AgentFactory", $"  OS:      {snap.OSDescription}");
        _logService.AddLog("AgentFactory", $"  Shell:   {snap.ShellVersion ?? "(unknown)"}");
        _logService.AddLog("AgentFactory", $"  CWD:     {snap.WorkingDirectory}");
        foreach (var (tool, version) in snap.ToolVersions)
        {
            _logService.AddLog("AgentFactory", $"  {tool,-8} {version ?? "(not installed)"}");
        }
        _logService.AddLog("AgentFactory", "--- Captured environment snapshot end ---");
    }

    // 外置工具
    private List<AIFunction> GetExtraTools(TestBridgeProvider testBridgeProvider)
    {
        var orchTools = new ChatAgentOrchestrationTools(testBridgeProvider);

        var genTools = new GenerationTools(_generateService, _appContext, _storage, _logService);

        var selectionTools = new TestDocSelectTools(_storage, _appContext);


        // 安全扫描工具集
        //var securityTools = new SecurityScanTools(_appContext, _gvmService, _awvsApiService, _appScanService,
        //    _nmapService, _nucleiService, _clamAvService, _reportService, _storage, _ea);


        var extraTools = new List<AIFunction>
        {
            // 安全扫描工具(2026-11-05):注册已迁到 AgentFactoryTools.GetBuiltinTools,
            //   走面板勾选控制,这里不再重复挂载.

            //生成工具
            AIFunctionFactory.Create(selectionTools.ListAvailableResources),
            AIFunctionFactory.Create(selectionTools.SelectResource),
            AIFunctionFactory.Create(selectionTools.GetCurrentContextStatus),

            AIFunctionFactory.Create(genTools.GenerateTestPlan),
            AIFunctionFactory.Create(genTools.GenerateTestCases),
            AIFunctionFactory.Create(genTools.GenerateSmokeTests),
            AIFunctionFactory.Create(genTools.GenerateScenarios),
            AIFunctionFactory.Create(genTools.GenerateTestFlow),
            AIFunctionFactory.Create(genTools.GenerateApiTests),
            AIFunctionFactory.Create(genTools.GenerateScript),
            AIFunctionFactory.Create(genTools.GenerateReport),
        };

        // 测试控制(桥接)工具:与聊天面板的工具清单同源,见 GetOrchestrationTools
        extraTools.AddRange(AgentFactoryTools.GetOrchestrationTools(orchTools));

        return extraTools;
    }

    //skills
    private AgentSkillsProvider? BuildSkillsProvider(Func<AgentSkill, AgentSkillsSourceContext, bool>? filter = null)
    {
        // ★ 2026-12-07：没有工作区也要尝试 —— 用户级根（<数据根>\skills）与发行库都与工作区无关，
        //   早先一句 TemplatesPath == null 直接 return，会让"没选工作区的宿主"一个个人技能都拿不到。
        var skillRoots = SkillLibrary.ResolveRoots(_storage);
        if (skillRoots.Count == 0)
        {
            LogService.Instance.AddLog("Agent", "当前没有选中任何工作空间，且没有个人/内置技能根，跳过 Skills 加载。", "warning");
            return null;
        }

        // ★ 2026-11-03 overlay 三棵根:工作区 SkillTemplates(用户自建/本地改过,同名优先)
        //   + 用户级 <数据根>\skills(2026-12-07) + 发行库 DefaultSkills(只读引用,不整包复制进工作区).
        var builder = new AgentSkillsProviderBuilder()
            // 框架默认只认 .py/.js/.sh/.ps1/.cs/.csx,本仓库技能脚本一律是 .mjs(ESM),
            // 不加进来 draw.mjs / verify.mjs 这些就不会作为可执行脚本暴露给模型.
            .UseFileSkills(skillRoots, new AgentFileSkillsSourceOptions
            {
                AllowedScriptExtensions = new[] { ".py", ".js", ".mjs", ".cjs", ".sh", ".ps1", ".cs", ".csx" },
            })
            .UseFileScriptRunner(SubprocessScriptRunner.RunAsync);
        // ★ 2026-10-23:模式过滤(框架 UseFilter,加载期生效,不污染缓存外的目录)
        if (filter != null) builder = builder.UseFilter(filter);
        return builder.Build();
    }

    /// <summary>
    /// ★ 2026-10-23:电气/自控域技能判定(SkillModel 版,供动态脚本技能过滤).
    /// 关键词表收敛到 <see cref="SkillPaths.IsControlDomain"/>,三处过滤器共用同一口径.
    /// </summary>
    private static bool IsControlDomainSkillModel(SkillModel skill)
        => Core.Services.SkillPaths.IsControlDomain(skill.Name, skill.Description);

    /// <summary>电气/自控域关键词判定(框架 AgentSkill 版过滤器用).</summary>
    private static bool IsControlDomainText(string? name, string? description)
        => Core.Services.SkillPaths.IsControlDomain(name, description);

    private AgentSkillsProvider BuildSkillsProvider111()
    {
        var skillsDir = _storage.GetFolder(
            _appContext.CurrentProductModel?.ProductName ?? "Common",
            _appContext.CurrentVersionModel?.VersionNumber ?? "v1",
            FolderCategory.SkillTemplates);

        return new AgentSkillsProviderBuilder()
            //.UseSkill(BuiltinAgentTools.BuildUnitConverterInlineSkill())  // Code-defined
            //.UseSkill(new WeatherAnalysisSkill()) // Class-based
            .UseFileSkill(skillsDir) // File-based:
            .UseFileScriptRunner(SubprocessScriptRunner.RunAsync)
            //.UseMcpSkills(client) //不存在
            .Build();
    }

    /// <summary>
    /// RAG 初始化(2026-11-04):独立 embedding 端点 → 探测维度 → 建库 → 后台索引.
    ///
    /// <para><b>三个坑,缺一个都会表现为"配了没生效"</b>:
    /// ① embedding 端点:对话模型端点通常没有 <c>/embeddings</c>,必须能单独指定(llama.cpp 支持);
    /// ② 维度:<see cref="DocumentationChunk"/> 的 <c>VectorStoreVector</c> 是编译期常量,
    ///    模型输出维度不一致时写入会失败——所以先探测,不一致就明确报错并禁用 RAG;
    /// ③ 索引:旧代码把 <c>UpdateIndexAsync</c> 注释掉了,库永远是空的.</para>
    /// </summary>
    private async Task InitializeRagAsync(ConfigModel config)
    {
        // 先清空:上一轮可能注册过,本次初始化失败时不能留下一个指向旧库的检索工具
        Tools.BuiltinTools.DocSearchHandler = null;

        // 带 OCR/翻译选项重建门面：先建的那个只用于"RAG 关闭也要能落盘"，
        // 真正索引必须与启动索引同一套抽取参数，否则同一份扫描件会出现"启动时能抽、工具触发时抽不出"。
        _knowledgeBase = new KnowledgeBaseService(
            _storage, _ea, BuildOcrOptions(config), BuildTranslateOptions(config));
        KnowledgeBaseService.Attach(_knowledgeBase);

        try
        {
            var endpoint = string.IsNullOrWhiteSpace(config.EmbeddingEndpoint)
                ? null
                : config.EmbeddingEndpoint.Trim();

            // ★★★ 2026-12-07：embedding 也要按协议走。三种情况：
            //   ① 显式配了 EmbeddingEndpoint ⇒ 一律按 OpenAI 兼容口径（用户自己知道填的是哪种）；
            //   ② 没配 + 对话模型是 Gemini ⇒ 走原生 :batchEmbedContents（兼容层的 URL 拼不出来，见生成器注释）；
            //   ③ 没配 + 对话模型是 Anthropic ⇒ 它没有 embedding 接口，明确报错而不是发一个必然 404 的请求。
            var generalConfig = ResolveActiveConfig(AiTaskType.General);

            if (endpoint is null && generalConfig.Protocol == AiProtocol.Anthropic)
            {
                _logService.AddLog("RAG",
                    "当前对话模型是 Anthropic 协议，它没有 embedding 接口。"
                    + "请到 AI 配置里单独填「向量模型 / 向量端点 / 向量 Key」（如本地 bge-m3 或任一 OpenAI 兼容的 embedding 服务）后再启用 RAG。",
                    "error");
                _embeddingGenerator = null;
                _knowledgeBase?.MarkNotReady("Anthropic 不提供 embedding 接口，需要单独配置向量端点");
                return;
            }

            if (endpoint is null && generalConfig.Protocol == AiProtocol.Gemini)
            {
                _embeddingGenerator = new GeminiEmbeddingGenerator(
                    generalConfig.Endpoint,
                    config.EmbeddingModel,
                    string.IsNullOrWhiteSpace(config.EmbeddingApiKey) ? generalConfig.ApiKey : config.EmbeddingApiKey);
            }
            else
            {
                // ★ 不用 OpenAI SDK(原生或 AsIEmbeddingGenerator 都一样):打远端 llama.cpp 时
                //   同 URL 同 body 却交替 404,curl 重放全部 200.裸 HttpClient 稳定.
                var embBase = (string.IsNullOrWhiteSpace(endpoint)
                    ? generalConfig.Endpoint
                    : endpoint).TrimEnd('/');

                var embUrl = embBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                    ? embBase + "/embeddings"
                    : embBase + "/v1/embeddings";

                _embeddingGenerator = new OpenAiEmbeddingGenerator(
                    embUrl,
                    config.EmbeddingModel,
                    string.IsNullOrWhiteSpace(config.EmbeddingApiKey) ? null : config.EmbeddingApiKey);
            }

            // 探测维度:一次极小的 embedding 调用,避免"索引到一半才发现维度不符"
            var probe = await _embeddingGenerator.GenerateAsync(["dimension probe"]);
            var actualDim = probe.FirstOrDefault()?.Vector.Length ?? 0;
            const int schemaDim = 1024;   // 必须与 DocumentationChunk 的 VectorStoreVector 一致

            if (actualDim != schemaDim)
            {
                _logService.AddLog("RAG",
                    $"embedding 维度不匹配：模型 [{config.EmbeddingModel}] 返回 {actualDim} 维，"
                    + $"向量表要求 {schemaDim} 维。请换用 {schemaDim} 维的模型（如 bge-m3），"
                    + "或把 DocumentationChunk 的 VectorStoreVector 改成模型维度后再启用 RAG。", "error");
                _embeddingGenerator = null;
                _knowledgeBase?.MarkNotReady($"embedding 模型维度不符（需要 {schemaDim} 维，实际 {actualDim} 维）");
                return;
            }

            string ragPath = Path.Combine(AgentService.AppDataRoot, "rag.db");
            _ragPath = ragPath;
            var ragIndexFile = Path.Combine(AgentService.AppDataRoot, "rag-index.json");

            // ★★★ 2026-11-15:**表结构自检**("no such column: documentation.Section" 的根因).
            //   EnsureCollectionExistsAsync 只建不改:实体加了 Section 之后,老机器上 7 月建的库里
            //   仍是四列,检索 SQL 一带 Section 就炸,而外层只会说 "Call to vector store failed.".
            //   缺列 ⇒ 删库重建(索引可再生,写迁移不值得).删完之后下面那个"库不存在"分支
            //   会自动作废索引清单,触发全量重建.
            var missingColumns = RagSchema.MissingColumns(ragPath);
            if (missingColumns.Count > 0)
            {
                if (RagSchema.TryDropDatabase(ragPath, out var dropError))
                    _logService.AddLog("RAG",
                        $"向量表结构与当前版本不符（缺 {string.Join(", ", missingColumns)}），已删除旧库，本次全量重建",
                        "warning");
                else
                    _logService.AddLog("RAG",
                        $"向量表结构过期（缺 {string.Join(", ", missingColumns)}）但旧库删不掉：{dropError}；"
                        + "检索会持续失败，请手动删除 rag.db 后重启", "error");
            }

            // ★ 库被删过,清单还在时,RagIndexer 会认为"所有文件都没变"而跳过 → 索引永远是空的.
            //   库不存在就把清单作废,强制全量重建.
            if (!File.Exists(ragPath) && File.Exists(ragIndexFile))
            {
                try
                {
                    File.Delete(ragIndexFile);
                    _logService.AddLog("RAG", "rag.db 不存在，已作废旧索引清单，本次全量重建", "info");
                }
                catch (Exception ex)
                {
                    _logService.AddLog("RAG", $"旧索引清单删除失败：{ex.Message}", "warning");
                }
            }
            var vectorStore = new SqliteVectorStore($"Data Source={ragPath}",
                new SqliteVectorStoreOptions { EmbeddingGenerator = _embeddingGenerator });

            _docCollection = vectorStore.GetCollection<Guid, DocumentationChunk>("documentation");
            await _docCollection.EnsureCollectionExistsAsync();

            _logService.AddLog("RAG",
                $"向量库就绪：端点={endpoint ?? "(回落 General)"}，模型={config.EmbeddingModel}，{actualDim} 维", "info");

            // 给模型一个"主动再查一次"的入口(自动注入只覆盖最相关的几段,换个关键词就没法查了)
            Tools.BuiltinTools.DocSearchHandler = (q, k, ct) => SearchDocsTextAsync(q, k, ct);

            // 知识库工具拿到同一条管线：工具触发的索引与启动索引共用 gate，避免并发写坏清单
            _knowledgeBase?.SetPipeline(_docCollection, _embeddingGenerator);

            // 索引放后台:Docs 里文件多时要几十秒,不能卡住启动
            _ = Task.Run(async () =>
            {
                try
                {
                    var report = _knowledgeBase != null
                        ? await _knowledgeBase.ReindexAsync(force: false)
                        : await RagIndexer.UpdateIndexAsync(_docCollection, _embeddingGenerator,
                            BuildOcrOptions(config), BuildTranslateOptions(config), ftsDbPath: ragPath);
                    _logService.AddLog("RAG", $"Docs 索引更新完成：{report.Summary()}", "info");
                }
                catch (Exception ex)
                {
                    _logService.AddLog("RAG", $"Docs 索引失败：{ex.Message}", "error");
                }
            });
        }
        catch (Exception ex)
        {
            // 配错端点/模型不能拖垮整个 Agent 初始化
            _logService.AddLog("RAG", $"初始化失败（RAG 本次禁用）：{ex.Message}", "error");
            _embeddingGenerator = null;
            _docCollection = null;
            _knowledgeBase?.MarkNotReady($"RAG 初始化失败：{ex.Message}");
        }
    }

    // ★ 内网服务直连(禁代理):经代理时 rerank 会 30s 超时
    private static readonly HttpClient _rerankHttp = new(new System.Net.Http.HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>
    /// 检索链路(2026-11-04):向量召回 <c>RerankCandidates</c> 条 → 送 rerank 重排 → 取 <c>RerankTopK</c> 条.
    ///
    /// <para>为什么要重排:纯向量召回对"同领域不同事"的段落分数很接近(实测 0.5x vs 0.4x),
    /// 重排模型能把它拉开(同一批 0.98 vs 0.00008).代价是每次检索多一次 HTTP(约 0.6-1.7s),
    /// 所以只对召回的候选做,不重排全库.</para>
    ///
    /// <para>重排失败一律降级为"按向量顺序返回"——检索不可用比排序不准严重得多.</para>
    /// </summary>
    /// <summary>
    /// OCR 参数(2026-11-05):显式配了端点就用它;否则回落到"OCR 类型"的激活模型
    /// (AI 配置里加一条 TaskType=OCR 的视觉模型即可).两者都没有就返回 null = 不 OCR.
    /// </summary>
    private OcrOptions? BuildOcrOptions(ConfigModel config)
    {
        if (!config.OcrEnabled) return null;

        var endpoint = config.OcrEndpoint?.Trim() ?? "";
        var model = config.OcrModel?.Trim() ?? "";
        var key = config.OcrApiKey ?? "";

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
        {
            try
            {
                var fallback = ResolveActiveConfig(AiTaskType.OCR);
                if (string.IsNullOrWhiteSpace(endpoint))
                    endpoint = fallback.Endpoint.TrimEnd('/') + "/chat/completions";
                if (string.IsNullOrWhiteSpace(model))
                    model = fallback.Model;
                if (string.IsNullOrWhiteSpace(key))
                    key = fallback.ApiKey;
            }
            catch
            {
                _logService.AddLog("RAG", "已开启 OCR，但没有可用的视觉模型（OcrEndpoint 为空且无 OCR 类型激活模型），本次跳过", "warning");
                return null;
            }
        }

        if (!endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            endpoint = endpoint.TrimEnd('/') + "/chat/completions";

        return new OcrOptions
        {
            Endpoint = endpoint,
            ApiKey = key,
            Model = model,
            MaxImagesPerDoc = Math.Max(0, config.OcrMaxImagesPerDoc),
            TimeoutSeconds = Math.Max(10, config.OcrTimeoutSeconds),
        };
    }

    /// <summary>入库前翻译参数(2026-11-05):没配端点就返回 null,行为与以前完全一致.</summary>
    private TranslateOptions? BuildTranslateOptions(ConfigModel config)
    {
        if (!config.TranslateBeforeIndex) return null;

        var endpoint = config.TranslateEndpoint?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            _logService.AddLog("RAG", "已开启入库翻译，但 TranslateEndpoint 为空，本次不翻译", "warning");
            return null;
        }

        if (!endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            endpoint = endpoint.TrimEnd('/') + "/chat/completions";

        return new TranslateOptions
        {
            Endpoint = endpoint,
            ApiKey = config.TranslateApiKey ?? "",
            Model = string.IsNullOrWhiteSpace(config.TranslateModel) ? "hy-mt2" : config.TranslateModel,
            TimeoutSeconds = Math.Max(10, config.TranslateTimeoutSeconds),
            MinEnglishRatio = Math.Clamp(config.TranslateMinEnglishRatio, 0.05, 0.95),
            MaxCharsPerDoc = Math.Max(200, config.TranslateMaxCharsPerDoc),
        };
    }

    /// <summary>
    /// 检索内核(2026-11-05):向量召回 → rerank → 低分过滤.自动注入(<see cref="BuildSearchProvider"/>)
    /// 与主动检索工具(<c>SearchDocs</c>)共用这一份,避免两套逻辑打分口径不一致.
    /// </summary>
    private async Task<List<(string Source, string Text, string? Section, double Score)>> RetrieveAsync(
        ConfigModel cfg, string query, int recall, CancellationToken ct)
    {
        var items = new List<(string Source, string Text, string? Section, double Score)>();

        try
        {
            await foreach (var hit in _docCollection!.SearchAsync(query, recall, null, ct))
            {
                items.Add((hit.Record.SourceName ?? "", hit.Record.Text ?? "",
                           hit.Record.Section, hit.Score ?? 0));
            }
        }
        catch (Exception ex)
        {
            // ★ 2026-11-15:原来只打最外层消息,而 VectorData 的包装异常一律是
            //   "Call to vector store failed." —— 真正的原因(端点连不上 / 401 / 维度不符)
            //   全在 InnerException 里.不展开就只能猜"是不是模型没启动".
            var chain = new System.Text.StringBuilder(ex.Message);
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                chain.Append(" ← ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);

            _logService.AddLog("RAG", $"向量搜索失败: {chain}", "error");
            return items;
        }

        // ★ 2026-12-04（调研报告 ②）：补一路 BM25，与向量做 RRF 融合。
        //   向量对精确标识符（用例 ID / 错误码 CS0246 / 路径 / 中文专有名词）天然弱，
        //   而这正是测试场景里最高频的查询形态。融合放在 rerank **之前** ——
        //   rerank 会对候选重新打分，所以 RRF 的相对名次不会污染最终相关度。
        var bm25 = string.IsNullOrEmpty(_ragPath)
            ? new List<(string Source, string Text, string? Section, double Score)>()
            : Rag.RagFtsStore.Search(_ragPath, query, recall);

        if (bm25.Count > 0)
        {
            int beforeFuse = items.Count;
            items = RrfFuse(items, bm25);
            if (beforeFuse == 0)
                _logService.AddLog("RAG", $"向量无命中，BM25 补到 {bm25.Count} 段", "info");
        }

        var useRerank = cfg.RerankEnabled && !string.IsNullOrWhiteSpace(cfg.RerankEndpoint);
        if (useRerank && items.Count > 1)
            items = await ApplyRerankAsync(cfg, query, items, ct);

        // ★ 2026-11-05:低分不注入/不返回.实测"用户权限变更"这类语料里没有的问题,
        //   向量/重排分数只有 0.0x,塞给模型只会让它拿噪声硬编.
        var before = items.Count;
        if (useRerank)
            items = items.Where(i => i.Score >= cfg.RerankMinScore).ToList();

        if (items.Count == 0 && before > 0)
        {
            _logService.AddLog("RAG",
                $"检索到 {before} 段但相关度均低于 {cfg.RerankMinScore:F2}，按「没有相关内容」处理", "info");
        }

        return items;
    }

    /// <summary>
    /// 倒数排名融合（Reciprocal Rank Fusion，k=60）。
    ///
    /// <para><b>为什么用 RRF 而不是加权求和</b>：向量是余弦相似度（0~1），BM25 是负分（越小越相关），
    /// 两个量纲没法直接相加 —— 归一化会随语料漂移。RRF 只用**名次**，天然免疫量纲差异，
    /// 这也是 Hindsight 的选择（<c>engine/search/fusion.py</c>）。</para>
    ///
    /// <para>同一段落两路都命中会累加（1/(k+r1) + 1/(k+r2)），这正是想要的：双路一致 ⇒ 更可信。</para>
    /// </summary>
    private static List<(string Source, string Text, string? Section, double Score)> RrfFuse(
        List<(string Source, string Text, string? Section, double Score)> vectorHits,
        List<(string Source, string Text, string? Section, double Score)> bm25Hits,
        int k = 60)
    {
        var map = new Dictionary<string, (string Source, string Text, string? Section, double Score)>(
            StringComparer.Ordinal);

        void Add(List<(string Source, string Text, string? Section, double Score)> hits)
        {
            for (int r = 0; r < hits.Count; r++)
            {
                var h = hits[r];
                // 去重键：来源 + 章节 + 正文前 120 字（正文全量做键会让长段落的内存开销翻倍）
                string text = h.Text ?? "";
                string key = $"{h.Source}\u0001{h.Section}\u0001{(text.Length > 120 ? text[..120] : text)}";
                double contrib = 1.0 / (k + r + 1);

                if (map.TryGetValue(key, out var cur))
                    map[key] = (cur.Source, cur.Text, cur.Section, cur.Score + contrib);
                else
                    map[key] = (h.Source, text, h.Section, contrib);
            }
        }

        Add(vectorHits);
        Add(bm25Hits);

        return map.Values.OrderByDescending(x => x.Score).ToList();
    }

    /// <summary>
    /// 按 token 预算挑检索结果（2026-12-04 调研 ③；2026-12-11 修 break）。
    ///
    /// <para>规则与 Hindsight 一致：逐条累加，**放不下就跳过自己**（不截半条 —— 半段文档比没有
    /// 更误导）。★ 2026-12-11：此前用 <c>break</c>，一条 8000 token 的命中排在第 3 位会把
    /// 第 4~20 条精准短文全丢掉 —— 静默漏召回。Hindsight <c>fact_budget.py:8-10</c> 原文：
    /// "one oversized fact skips itself only — it does not evict every shorter fact"。</para>
    ///
    /// <para>第一条无论如何保留（floor），避免预算太小导致"检了等于没检"。超长的第一条也留 ——
    ///  Otherwise 全跳过会返回空，模型以为知识库没有相关内容。</para>
    /// </summary>
    internal static List<T> TrimByTokens<T>(List<T> items, Func<T, string?> textOf, int budgetTokens, string? model)
    {
        if (items.Count <= 1) return items;
        if (budgetTokens <= 0) budgetTokens = 3000;

        var picked = new List<T>();
        int used = 0;

        foreach (var it in items)
        {
            int t = Core.Models.TokenEstimator.Estimate(textOf(it), model);
            if (picked.Count > 0 && used + t > budgetTokens) continue;   // ★ 只跳过自己，不连坐后面
            picked.Add(it);
            used += t;
        }

        return picked;
    }

    private TextSearchProvider BuildSearchProvider()
    {
        return new TextSearchProvider(async (query, ct) =>
        {
            // ✅ 修复:如果查询为空,直接返回空结果,不调用 API
            if (string.IsNullOrWhiteSpace(query))
                return new List<TextSearchProvider.TextSearchResult>();

            var cfg = _storage.ConfigModel;
            var useRerank = cfg.RerankEnabled && !string.IsNullOrWhiteSpace(cfg.RerankEndpoint);
            var recall = useRerank ? Math.Max(cfg.RerankTopK, cfg.RerankCandidates) : 5;

            var items = await RetrieveAsync(cfg, query, recall, ct);

            // ★ 2026-12-04（调研报告 ③）：按 **token 预算**截断，不再按条数。
            //   条数不等于预算 —— 5 条可能是 200 token，也可能 20000。
            return TrimByTokens(items, i => i.Text, cfg.RagTokenBudget, model: null)
                .Select(i => new TextSearchProvider.TextSearchResult
                {
                    // 来源带上章节:模型回答时能指出"来自某文档 3.2 节",用户才能核对
                    SourceName = string.IsNullOrWhiteSpace(i.Section) ? i.Source : $"{i.Source} · {i.Section}",
                    Text = i.Text,
                })
                .ToList();
        });
    }

    /// <summary>
    /// 主动检索(<c>SearchDocs</c> 工具的实现):换了关键词再查一次时用.
    /// 输出带来源/章节/相关度,并明确标注"没有相关内容"——避免模型把空结果当成"没查到所以随便说".
    /// </summary>
    private async Task<string> SearchDocsTextAsync(string query, int topK, CancellationToken ct)
    {
        if (_docCollection == null) return "文档库未初始化（RAG 未启用）。";

        var cfg = _storage.ConfigModel;
        var recall = Math.Max(topK * 3, cfg.RerankCandidates);
        var items = await RetrieveAsync(cfg, query, recall, ct);

        if (items.Count == 0)
            return $"文档库里没有与「{query}」相关的内容（低相关度结果已过滤）。可以换个关键词再查，或如实告诉用户文档里没有。";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"检索「{query}」命中 {Math.Min(topK, items.Count)} 段：");

        for (var i = 0; i < Math.Min(topK, items.Count); i++)
        {
            var it = items[i];
            var source = string.IsNullOrWhiteSpace(it.Section) ? it.Source : $"{it.Source} · {it.Section}";
            var body = it.Text.Length > 400 ? it.Text[..400] + "…" : it.Text;

            sb.AppendLine();
            sb.AppendLine($"[{i + 1}] 《{source}》  相关度 {it.Score:F2}");
            sb.AppendLine(body);
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>调 rerank 端点重排;任何失败都返回原顺序(不让检索整体挂掉).</summary>
    private async Task<List<(string Source, string Text, string? Section, double Score)>> ApplyRerankAsync(
        ConfigModel cfg, string query,
        List<(string Source, string Text, string? Section, double Score)> items, CancellationToken ct)
    {
        try
        {
            // 打分只需要开头:整块 400 字送进去,这台串行服务要 2-3s/条(实测 20 条约 55s)
            var maxChars = Math.Max(40, cfg.RerankMaxChars);
            var payload = new
            {
                model = cfg.RerankModel,
                query,
                documents = items.Select(i => i.Text.Length > maxChars ? i.Text[..maxChars] : i.Text).ToArray(),
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, cfg.RerankEndpoint)
            {
                Content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(payload),
                    System.Text.Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(cfg.RerankApiKey))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", cfg.RerankApiKey);

            // 独立超时:慢就快速放弃,别把 30s 的 HttpClient 超时当成正常等待
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(2, cfg.RerankTimeoutSeconds)));

            System.Net.Http.HttpResponseMessage resp;
            try
            {
                resp = await _rerankHttp.SendAsync(req, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logService.AddLog("RAG",
                    $"rerank 超过 {cfg.RerankTimeoutSeconds}s 未返回，本次用向量顺序（{items.Count} 条）", "warning");
                return items;
            }

            using var _ = resp;
            if (!resp.IsSuccessStatusCode)
            {
                _logService.AddLog("RAG", $"rerank 返回 {(int)resp.StatusCode}，改用向量顺序", "warning");
                return items;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            var jo = Newtonsoft.Json.Linq.JObject.Parse(json);
            var results = jo["results"] as Newtonsoft.Json.Linq.JArray;
            if (results == null || results.Count == 0) return items;

            var ranked = results
                .Select(r => (Index: (int?)r["index"] ?? -1, Score: (double?)r["relevance_score"] ?? 0))
                .Where(r => r.Index >= 0 && r.Index < items.Count)
                .OrderByDescending(r => r.Score)
                .Select(r => (items[r.Index].Source, items[r.Index].Text, items[r.Index].Section, r.Score))
                .ToList();

            _logService.AddLog("RAG",
                $"rerank {items.Count} 条 → top{ranked.Count}（最高分 {results.Max(r => (double?)r["relevance_score"] ?? 0):F4}）", "debug");

            return ranked.Count > 0 ? ranked : items;
        }
        catch (Exception ex)
        {
            _logService.AddLog("RAG", $"rerank 失败（改用向量顺序）：{ex.Message}", "warning");
            return items;
        }
    }
}

