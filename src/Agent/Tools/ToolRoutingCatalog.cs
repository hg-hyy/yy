using System;
using System.Collections.Generic;
using System.Linq;

namespace Agent.Tools;

/// <summary>
/// "工具按意图动态挂载"的唯一目录(2026-11-14).
///
/// ★ 背景:线上一次对话首轮输入就 9000+ token,最大头是 ChatOptions.Tools 里
///   41 个工具的 JSON schema 每轮全量重发.这里把工具分成"常驻核心 + 意图组",
///   由 ToolRoutingMiddleware 在**每次模型请求发出前**只挂载命中的组.
///
/// ★ 两个消费方共用同一份数据,防止"提示词承诺了,能力却不存在":
///   ① AgentFactoryTools.DynamicToolCatalog(RequestTools 的类别目录与描述);
///   ② ToolRoutingMiddleware 的意图匹配.
/// ★ 2026-11-14:**触发词已全部搬到 IntentLexicon**,这里只留"类别 → 工具名"目录,
///   类别 ID 也引用 IntentLexicon 的常量.Keywords 只剩一个派生视图,不再是真源.
///
/// ★ 兜底:任何没被目录收录的工具(MCP / A2A / 动态脚本技能 / 新增内置工具)
///   **一律常挂**,绝不会因为不认识就被悄悄摘掉 —— 宁可少省几个 token,
///   也不能让"用户勾了却调不到"的老事故重演.
///
/// ★★ 2026-11-15:兜底不等于"内置工具可以不收录".此前生成链 8 个,步进编排 13 个,
///   安全扫描 7 个,资源选择 3 个,文档检索 1 个共 32 个工具**没进目录**,
///   于是它们不走意图收敛,每轮无条件全量发 schema —— 测试模式首轮 50+ 个工具的真因.
///   新增内置工具必须同步在这张表里归组;看门人 verify-tool-routing-coverage 会比对
///   ChatModeCatalog 的默认清单,出现"装配了却没收录"直接红.
/// </summary>
public static class ToolRoutingCatalog
{
    /// <summary>任何请求都挂载的元工具:任务编排,记忆,提问,按需加载入口.</summary>
    public static readonly string[] AlwaysOn =
    [
        "GetActiveToolsList", "RequestTools",
        // ★★★ 2026-11-19：名字索引（ToolSearch 的最小形态）。schema 只有 2 个参数，
        //   而"最需要它的那一轮"恰恰是路由没命中、模型不知道该要什么的时候 —— 必须常驻。
        "FindTools",
        // ★ 2026-11-19：卸载入口与加载入口对称常驻 —— 只有"能加载"却不能"能卸"，
        //   模型只能等 LRU，卸载就永远晚一步。
        "DropTools",
        "EnterPlanMode", "ExitPlanMode",
        "TodoRead", "TodoWrite",
        "ReadWorkingMemory", "AppendWorkingMemory", "UpdateWorkingMemory",
        "GoalBegin",
        // ★★★ 2026-12-05：GoalStatus/Complete/Blocked 改为**条件常驻**
        //   （本会话存在活跃 Goal 时才挂，见 ConditionalGroups["goal"]）。
        //   判据从"这句话里有没有目标类词"换成"这个会话是不是真有一个目标"——
        //   客观状态比自然语言命中可靠，且不占每轮常驻预算。
        "AskUser", "ReadWorkspace", "PostWorkspace",

        // ★ 2026-11-15(实测):`SummarizeTree` 一度只挂在意图组里,结果"盘点工作区的资产"
        //   那句没命中组 ⇒ 模型先花一轮 RequestTools 才拿到它.它本就是"取代退化成 python 遍历"
        //   的工具,必须开箱即在.schema 很小,常驻不心疼.
        "SummarizeTree",

        // ★★★ 2026-11-17:"搜一下 xxx"不该先花一轮 RequestTools,也不该因为意图没命中就消失.
        //   它是最便宜的只读动作(schema 很小),常驻比"按需"更划算.
        "SearchFiles",

        // ★★★ 2026-11-17:运行日志的发现入口,也常驻.
        //   它是"出事时才会被想起"的工具 —— 靠意图命中意味着最需要它的那一轮恰好没有它
        //   (报错 / 超时 / "为什么会这样"都不在原有的文件读取词表里).schema 只有两个参数,
        //   常驻的代价远小于"模型说我看不到日志".
        "ListLogs",

        // ★★★ 2026-11-17:死信读取入口,与 ListLogs 同为"出事那一轮才被想起"的自省工具.
        //   卡在这类轮次的模型往往刚被压缩掉历史 —— 原参数只在死信里,不在它脑子里.
        "ListDeadLetters",

        // ★★★ 2026-11-18:长任务状态账.与 Todo 同档的元工具 —— 长任务的每一轮都可能要用它,
        //   而"现在第几步"恰恰是上下文被压缩后最先丢掉的东西.
        // ★ 2026-12-05：TaskUpdate/TaskList 改为条件常驻（本会话有未完成任务时才挂）。
        "TaskBegin",

        // ★★★ 2026-11-18:窗口轮换的读取入口.schema 极小,而"需要它的那一轮"恰好是
        //   上下文被裁过的那一轮 —— 靠意图命中意味着最需要时它不在.
        // ★ 2026-12-05：Read/Search 改为条件常驻（本会话已有笔记时才挂）。
        "ListContextNotes",

        // ★★★★ 2026-11-29(A/C 联修):知识库 HTTP 直连四件**升为常驻**.
        //   原实现只在 RouteKnowledgeBase 意图组里,靠"知识库/文档"这类词命中才挂.
        //   实测事故:用户问"端口占满怎么处理",模型在 reasoning 里明确要查库,
        //   但问题文本没命中知识库词 ⇒ 四件被路由摘掉 ⇒ 模型想调却调不到,
        //   最后只留半句"我先查一下知识库"就 stop,用户看到"输出一半停住".
        //   "出事那一轮才被想起"的工具与 ListLogs 同理:靠意图命中等于最需要时不在.
        //   ★ 常驻后仍需勾选(默认集已含,版本号 18 补齐老配置)+ IsMcpEnabled 无关(直连不走 MCP).
        // ★ 2026-12-05：search/read/verify 改为条件常驻（知识库目录存在时才挂）。
        //   实测事故只证明"模型想查库时四件必须在"，而"想查库"的前提是**库存在**——
        //   用目录存在这个客观事实做判据，比无条件常驻精确得多。
        "kb_http_capabilities",
    ];

    /// <summary>
    /// **条件常驻**（2026-12-05）：按**客观状态**挂载的工具组，而不是按用户措辞命中。
    ///
    /// <para><b>为什么需要</b>：<see cref="AlwaysOn"/> 从 28 涨到 32 的机制原因是
    /// "每条常驻都有一个'最需要它那轮恰好没命中'的事故"，但没有人算总账 ——
    /// 实测工具 schema 已占每轮输入的 27%（13,148 里 3,540）。其中有一批工具的使用前提
    /// 本身就是**可判定的状态**：有目标才用 GoalStatus、有笔记才用 ReadContextNote、
    /// 库存在才用 kb_http_search。这类工具不需要无条件常驻，也不需要靠关键词猜。</para>
    ///
    /// <para><b>与"意图命中"的区别</b>：意图命中读的是用户说了什么（不可靠）；
    /// 条件常驻读的是系统当前是什么状态（可判定）。前者漏一次就"能力消失"，
    /// 后者只要状态对就必然在。</para>
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> ConditionalGroups =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["goal"] = ["GoalStatus", "GoalComplete", "GoalBlocked"],
            ["task"] = ["TaskUpdate", "TaskList"],
            ["notes"] = ["ReadContextNote", "SearchContextNotes"],
            ["kb"] = ["kb_http_search", "kb_http_read", "kb_http_verify", "kb_http_current_version"],
            // ★ 2026-12-11：Grill 质询中的落盘入口。只在 /grill-me 活跃时挂 ——
            //   "能落锁定卡"这件事的前提就是"正在被拷问"，与 kb 组同一个判据思路。
            ["grill"] = ["GrillLock"],
            // ★ 2026-12-11：评审进行中才挂推进器。begin 之后会话里就有状态，
            //   后续 record/applied/status 必须拿得到；没有进行中评审时不占每轮 token。
            ["review"] = ["ReviewRound"],
        };

    /// <summary>把激活的条件名展开成工具名（未登记的条件名忽略）。</summary>
    public static IReadOnlyCollection<string> ConditionalNames(IEnumerable<string>? activeConditions)
    {
        if (activeConditions is null) return Array.Empty<string>();

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var condition in activeConditions)
        {
            if (string.IsNullOrWhiteSpace(condition)) continue;
            if (ConditionalGroups.TryGetValue(condition, out var names))
                foreach (var name in names) set.Add(name);
        }
        return set;
    }

    /// <summary>
    /// 类别 → 工具名.同时是 RequestTools 的可请求能力清单.
    /// 名称沿用旧 DynamicToolCatalog 的类别名(测试与 SOP 都引用它们),新增的组用中文短名.
    /// </summary>
    public static readonly Dictionary<string, string[]> Groups = new(StringComparer.OrdinalIgnoreCase)
    {
        // 任务型消息的"工作马"组:chat.md SOP 里点名的事实获取/写文件/执行能力都在这里.
        // ★★★ 2026-12-06：通用执行组从 25 个引用收到 8 个。
        //   移除的 13 个（GlobalSearch/SummarizeTree/CreateFile/WriteJsonFile/RunShellCommand/
        //   RunScript/run_shell/RunPythonSandbox/RunInTerminal/WebSearch/ReadUrl/SearchFiles/
        //   ReadExternalFile）**在专用组里都有归属**：用户说"写文件/跑脚本/搜索/读日志"
        //   会命中 FileWrite/Command/WebSearch/FileRead，不需要通用执行再兜一层。
        //   保留 ReadFile/ListDirectory 是因为"帮我看看这个项目"这类请求只命中通用执行，
        //   那时至少要能读、能列目录，否则模型只能说"没有工具"。
        [IntentLexicon.RouteGeneral] =
        [
            "ReadFile", "ListDirectory",
            // ★ CreateFile 保留：实测"帮我读配置然后生成一份说明"这类请求只命中通用执行，
            //   而"生成说明"的常见落地就是写文件 —— 移除后模型得先 FindTools 再 RequestTools，
            //   多一轮 11k。写文件的**专用**入口仍是 RouteFileWrite，这里只是兜底。
            "CreateFile",
            // ★ 2026-12-08（A1）：同理 —— "把这个项目里的配置改一下"只命中通用执行时，
            //   至少要能改，否则模型只能整文件覆盖。
            "EditFile",
            "OpenResource", "CreateProductVersion", "CheckBackgroundJob",
            "RenderUiCard", "clean_logs", "clean_test_result",
        ],
        // ★ 2026-11-15:SearchDocs 是 RAG 就绪时才注册的内置工具,此前漏收录 ⇒ 常挂.
        [IntentLexicon.RouteFileRead] = ["ReadFile", "ReadExternalFile", "ListDirectory", "GlobalSearch", "CoverageGate", "CheckRun", "BugGate", "ReportAudit", "QaStatus",
                      "SummarizeTree", "OpenResource", "SearchDocs", "SearchFiles", "ListLogs"],
        // ★ 2026-12-08（G9）：文件历史跟着"文件写入"走 —— 用户说"改坏了/退回去/恢复"时，
        //   命中的正是写文件的意图；单独开一个组会让它靠不上任何一句话。
        // ★ 2026-12-08（A1）：EditFile 归这一组 —— "改一下第 3 段/把这段换成…"是同一类意图。
        [IntentLexicon.RouteFileWrite] = ["CreateFile", "EditFile", "WriteJsonFile", "SetCaseRequirements", "IngestRun", "InitQaCycle", "CreateProductVersion",
                      "ListFileHistory", "RestoreFileVersion",
                      "ListSessionChanges", "RestoreSessionChanges"],
        [IntentLexicon.RouteCommand] = ["RunShellCommand", "RunScript", "run_shell", "RunPythonSandbox", "RunInTerminal"],
        [IntentLexicon.RouteWebSearch] = ["WebSearch", "ReadUrl"],
        [IntentLexicon.RouteBrowser] = ["BrowserOpen", "BrowserClick", "BrowserType", "BrowserGetText",
                      "BrowserScreenshot", "BrowserEval", "BrowserClose"],
        [IntentLexicon.RouteGitHub] = ["GitHubTopRepos", "GitHubNewHotRepos", "GitHubTrendingRepos"],
        [IntentLexicon.RouteSubAgent] = ["ListSubAgents", "RunSubAgent", "StartSubAgent", "CheckSubAgent", "CancelSubAgent"],
        // ★ 2026-12-11：零上下文评审。begin 靠这句挂载；之后的 record/applied/status
        //   靠条件组 "review"（评审进行中）常驻，不依赖用户下一句有没有提"评审"。
        [IntentLexicon.RouteReview] = ["ReviewRound", "RunSubAgent", "ListSubAgents"],
        [IntentLexicon.RoutePlan] = ["EnterPlanMode", "ExitPlanMode", "TodoRead", "TodoWrite"],
        [IntentLexicon.RouteGoal] = ["GoalBegin", "GoalStatus", "GoalComplete", "GoalBlocked"],
        // ★ 2026-12-05：心理模型三件并入工作记忆组（同属"记忆/常驻答案"域，词表已覆盖）。
        [IntentLexicon.RouteMemory] = ["ReadWorkingMemory", "AppendWorkingMemory", "UpdateWorkingMemory",
                                       "ReadMentalModels", "RefreshMentalModels", "ScanRepeatedQuestions"],
        [IntentLexicon.RoutePerformance] = ["RunPerformanceTest", "GetPerformanceResult"],
        [IntentLexicon.RouteTestRun] = ["RunSelectedTestCases", "StopTestExecution", "GetExecutionStatus",
                        "ResetExecutionState", "GetAvailableTestCases"],
        // ★ 2026-11-19：GetCurrentDateTime 归到这里 —— 定时的触发点要靠它算，
        //   而它此前**不在任何默认集/路由组**（面板不勾就永远拿不到）。
        [IntentLexicon.RouteSchedule] = ["ScheduleTask", "ListScheduledTasks", "CancelScheduledTask",
                                          "GetCurrentDateTime"],
        [IntentLexicon.RouteSkill] = ["ListSkills", "SetSkillEnabled", "InstallSkill", "UninstallSkill", "CreateSkill"],
        [IntentLexicon.RouteTerminal] = ["ConnectHost", "SendTerminalCommand", "ResetTerminalContext",
                                         // ★ 2026-11-17:一次性 SSH 通道.与终端同组(触发词 ssh / 远程主机 / 连接主机),
                                         //   但用法不同:只读排查优先用 RemoteHostExec(拿得到 exit code).
                                         "RemoteHostList", "RemoteHostExec", "RemoteHostCopy",
                                         // 2026-11-19：新增主机 / 加入监控（写凭据与监控清单，装配期包审批）
                                         "RemoteHostAdd", "MonitorAddTarget"],
        [IntentLexicon.RouteMcp] = ["ListMcpServers", "ControlMcpServer", "RegisterMcpServer", "ReloadMcpConfig"],
        [IntentLexicon.RouteView] = ["SwitchView", "GetCurrentView", "SetPanelStatus"],
        [IntentLexicon.RouteMindMap] = ["GenerateTestPlanMindMap"],

        // 包部署（2026-11-20）：SFTP 挑包 + 按主机类型过滤 + 上传执行。危险操作，不进默认集。
        [IntentLexicon.RouteDeploy] = ["HostPackageList", "HostDeployFromFtp",
                                        "HostListBackups", "HostRollbackDeploy"],
        // ★ 2026-12-06：SmartClick / ClickByText 已由统一入口 BrowserClick 覆盖，不再默认挂载。
        [IntentLexicon.RouteWebAutomation] = ["QuickNavigate", "NavigateAsync", "SmartType",
                          "SmartWaitForSelector", "SmartGetText", "SmartAssert", "SmartScreenshot",
                          "SwitchToIframe", "SwitchToMainFrame"],

        // ── 测试模式专有能力(2026-11-15 补收录;原先 32 个全部走"不认识 ⇒ 常挂")──
        // 这几组只在用户真的要做该事时命中,聊天/生成之外的普通任务不再背它们的 schema.
        [IntentLexicon.RouteGenerate] =
        [
            "GenerateTestPlan", "GenerateTestCases", "GenerateSmokeTests", "GenerateScenarios",
            "GenerateTestFlow", "GenerateApiTests", "GenerateScript", "GenerateReport",
            "CreateProductVersion",
        ],
        [IntentLexicon.RouteStepControl] =
        [
            "ForceStepPass", "SetExecutionMode", "QueryCurrentTestStep", "ProceedToNextStep",
            "EnableStepByStepMode", "DisableStepByStepMode", "PauseTestExecution", "ResumeTestExecution",
            "SkipCurrentStep", "RedirectCurrentStep", "InjectTestContext", "AbortTestCase", "StopAllTests",
        ],
        // ★ 2026-11-19：SOS 文档库（19 个）。**它们一直在池子里，却不在任何默认集/路由组** ⇒
        //   用户问"把报告传到 SOS"时模型手里没有工具（与我上一轮"已有"的说法矛盾）。
        // ★★★ 2026-12-06：SOS 22 个单动作工具合并成 8 个入口（读写边界保留）。
        //   原方法保留在 SosTools 里供内部调用，只是不再注册给模型。
        //   SosPullToKnowledgeBase 是"下载+进知识库+建索引"的复合入口，单独保留
        //   —— 它原来注册了却不在任何组里，属于"隐性常驻"，这次一并归组。
        [IntentLexicon.RouteSos] =
        [
            "SosBrowse", "SosSearch", "SosReadFile", "SosHistory",
            "SosCheckout", "SosCheckin", "SosUndoCheckout", "SosModify",
            "SosPullToKnowledgeBase",
        ],

        // ★ 2026-11-20：知识库（RAG 文档库）。四个工具只在"入库/建索引/知识型技能"时挂；
        //   SearchDocs 仍在常驻核心（问到才查，schema 已常挂），这里只管"往里放"的动作。
        [IntentLexicon.RouteKnowledgeBase] =
        [
            "GetKnowledgeBaseInfo", "ReindexKnowledgeBase", "AddToKnowledgeBase", "CreateKnowledgeSkill",
            // 从 SOS 取文档进知识库：与 SosPull 同一条链，用户说"从sos拉文档进知识库"时
            // 两组都会命中（SOS 组给取件工具，本组给入库工具），缺一组就断在半路。
            "SosPullToKnowledgeBase", "SearchDocs",
            // ★ 2026-11-28：服务端 HTTP 直连证据链，与本地 RAG 同组按"知识库"意图挂载。
            "kb_http_capabilities", "kb_http_search", "kb_http_read", "kb_http_verify",
            "kb_http_current_version",
        ],

        // ★ 2026-12-06：点击收敛到统一入口 BrowserClick（自动识别 文字/编号/选择器）。
        //   旧的 BrowserClickText / BrowserClickIndex 保留在池里，但不再默认挂载（见 KnownAliases）。
        [IntentLexicon.RouteBrowserCoDrive] =
        [
            "BrowserPages", "BrowserSnapshot", "BrowserReadText", "BrowserScreenshot", "BrowserSwitchFrame",
            "BrowserOpen", "BrowserClick", "BrowserType", "BrowserSelect",
        ],
        // ★★★ 2026-12-06：安全扫描从 18 个单动作工具合并成 **7 个生命周期入口**。
        //   18 份 schema 一次全挂约 1.2k token，而模型通常只用 3–4 个。
        //   判据是"同一时刻只会在一个阶段"（连接 / 扫描 / 报告 / 分析 / 误报 / 第三方），
        //   不是按动词合并 —— 后者会让模型在"读"和"删"之间选错。
        //   原 18 个方法保留在 SecurityScanTools 里供内部调用，但**不再注册给模型**，
        //   所以这里只列新名字；旧名不在池里，也不会走"未收录 ⇒ 常挂"的兜底。
        [IntentLexicon.RouteSecurityScan] =
        [
            "SecConnect",       // status / connect / disconnect
            "SecScan",          // start / stop / progress / tasks
            "SecTargets",       // 列可扫目标
            "SecReport",        // raw / formal / consolidated
            "SecAnalyze",       // summary / consolidated / translate / ledger
            "SecFalsePositive", // list / add / remove / import
            "SecThirdParty",    // nmap / nuclei
        ],

        // ★★★ 2026-11-19：**商业扫描器单独成组**。
        //   放回「安全扫描」组的后果：用户随口说"扫一下漏洞"就会把 AWVS/AppScan 的入口
        //   一起挂上；而这两个只有在明确指名产品时才用得上。
        //   组里只有 4 个调度器（读 2 / 写 2），不是 12 个方法。
        [IntentLexicon.RouteBusinessScanner] =
        [
            "AwvsQuery", "AwvsControl", "AppScanQuery", "AppScanControl",
        ],
        [IntentLexicon.RouteResourceSelect] =
        [
            "ListAvailableResources", "SelectResource", "GetCurrentContextStatus",
        ],

        // ★ 2026-12-05：企业微信四件（原"未收录 ⇒ 每轮常挂"的隐性常驻）。
        //   它们只在问组织架构/通讯录/派日程时才用，单独成组比无条件常驻精确得多。
        [IntentLexicon.RouteWeCom] =
        [
            "SearchUser", "GetDepartmentStructure", "GetUserDepartmentMapping", "CreateSchedule",
        ],
    };

    /// <summary>
    /// 类别 → 触发词的**派生视图**(不是真源:词全在 IntentLexicon).
    /// 保留这个属性是为了兼容既有调用方与单测;禁止在此再写字面量词表.
    /// </summary>
    public static readonly Dictionary<string, string[]> Keywords =
        Groups.Keys.ToDictionary(g => g, g => IntentLexicon.Flat(g), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// **任务级**意图组（2026-11-19）：这些组里的工具只在"本轮提到它"时挂载，
    /// 用完即弃 —— 不进单调挂载历史（<c>_mounted</c>），下一轮不再自动带上。
    ///
    /// <para><b>为什么需要</b>：单调挂载的本意是保住前缀缓存，代价是"问过一次就永远背着"。
    /// 安全扫描器这类工具恰恰是"问一次、跑一次、之后几十分钟都不用"，
    /// 留在每轮请求里就是纯浪费（用户原话：安全扫描工具占用 token 太多，不能每轮都挂）。
    /// 与常驻核心的区别：常驻每轮都在，任务级**只在被点名时在**。</para>
    /// </summary>
    public static readonly string[] EphemeralGroups =
    [
        IntentLexicon.RouteBusinessScanner,
    ];

    /// <summary>任务级组里所有工具名（判据用；启动时算一次）。</summary>
    public static readonly HashSet<string> EphemeralNames = BuildEphemeralNames();

    private static HashSet<string> BuildEphemeralNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in EphemeralGroups)
            if (Groups.TryGetValue(g, out var names))
                foreach (var n in names) set.Add(n);
        return set;
    }

    /// <summary>
    /// 已收敛到统一入口、但仍留在工具池里的旧名（2026-12-06）。
    ///
    /// <para>它们**算已知**（不进"未收录 ⇒ 一律常挂"的兜底），但**不在任何意图组里**
    /// （不因命中而挂载）。模型仍可通过 <c>FindTools</c> 查到并用 <c>RequestTools</c> 显式加载
    /// —— 这样"少挂"和"能力没丢"可以同时成立。</para>
    /// </summary>
    public static readonly string[] KnownAliases =
    [
        "BrowserClickText", "BrowserClickIndex", "SmartClick", "ClickByText",
    ];

    /// <summary>目录里出现过的全部工具名(含常驻核心).</summary>
    public static HashSet<string> AllKnownNames()
    {
        var set = new HashSet<string>(AlwaysOn, StringComparer.OrdinalIgnoreCase);
        foreach (var names in Groups.Values)
            foreach (var name in names) set.Add(name);
        // ★★★ 2026-12-05：条件常驻也必须算"已知"。
        //   否则从意图组里删掉它们（防止绕过条件）之后，它们会掉进
        //   "目录未收录 ⇒ 一律常挂"的兜底 —— 等于换个地方常驻，白改。
        //   语义：已知 = 不进兜底；不在 Groups = 不因意图命中而挂；只由 ConditionalGroups 控制。
        foreach (var names in ConditionalGroups.Values)
            foreach (var name in names) set.Add(name);
        // ★ 2026-12-06：收敛后的旧名同样算已知（否则兜底常挂，收敛白做）。
        foreach (var name in KnownAliases) set.Add(name);
        return set;
    }

    /// <summary>
    /// 命中的类别(纯函数,便于单测).空文本 → 只挂常驻核心.
    /// 除了关键词,用户/模型直接点名工具也会命中该工具所属的组.
    /// </summary>
    public static IReadOnlyList<string> MatchGroups(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();

        var hits = new List<string>();
        foreach (var group in Groups.Keys)
        {
            // ★ 词只在 IntentLexicon 定义;同时兼容"模型直接点名工具"
            bool hit = IntentLexicon.Matches(text, group);
            if (!hit && Groups.TryGetValue(group, out var names))
                hit = names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));
            if (hit) hits.Add(group);
        }
        return hits;
    }

    /// <summary>给定命中类别,算出允许挂载的工具名集合.</summary>
    public static HashSet<string> AllowedNames(IEnumerable<string> groups, IEnumerable<string>? activated = null)
    {
        var set = new HashSet<string>(AlwaysOn, StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
            if (Groups.TryGetValue(g, out var names))
                foreach (var n in names) set.Add(n);
        if (activated != null)
            foreach (var n in activated) set.Add(n);
        return set;
    }
}
