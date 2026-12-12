using Core.Enums;

namespace ChatModule.ViewModels;

/// <summary>
/// ★ 2026-11-01:工作模式目录(聊天 / 测试 / 自控).
/// 名称,说明,默认工具集都从这里取,UI 下拉,切模式加载工具,测试断言共用一份,
/// 避免"界面上写了 A,实际加载的是 B".
/// </summary>
public static class ChatModeCatalog
{
    /// <summary>三模式的展示顺序(下拉列表顺序).</summary>
    public static readonly ChatMode[] All = [ChatMode.Chat, ChatMode.Test, ChatMode.Control];

    public static string Name(ChatMode mode) => mode switch
    {
        ChatMode.Chat => "聊天模式",
        ChatMode.Control => "自控模式",
        _ => "测试模式"
    };

    public static string Description(ChatMode mode) => mode switch
    {
        ChatMode.Chat => "通用对话：通用助手 SOP + 基础工具（文件 / 浏览器 / 本地脚本），不加载测试与自控专用工具。",
        ChatMode.Control => "自动化控制：控制 SOP + 电气/自控技能 + run_shell / 文件读写，不放行测试类工具。",
        _ => "自动化测试：测试 SOP + 测试执行编排（步进 / 暂停 / 跳过 / 中止）+ 用例与报告生成工具。"
    };

    /// <summary>基础工具:聊天模式默认全量,测试模式在此基础上叠加测试工具.</summary>
    private static readonly string[] BaseTools =
    [
        // 文档库主动检索(仅在 RAG 就绪时才会被注册到工具池)
        "SearchDocs",
        "OpenResource",
        // ★ 2026-11-15:盘点类问题走"只回统计",不要让它逐目录 ListDirectory
        "SummarizeTree",
        // ★★★ 2026-11-17:文件/内容搜索(ripgrep).**必须默认给**——
        //   实测事故:这两个工具只进了路由目录,没进任何模式的默认集 ⇒ 用户面板里从来没有过它们
        //   ⇒ 模型要"搜一下文件"时只能 run_shell 做 `Get-ChildItem -Recurse`
        //   (单次 4~16 秒,输出 6 万字符,连做 9 次),会话一直"正在处理"不结束.
        //   用户的原话是"搜索没有在后台进行,会话一直保持",根因就在这里.
        //   ★ 新增工具时别忘了同时看这里:路由目录 ≠ 默认勾选(两套表,见 DefaultToolsSignature).
        // ★★★ 2026-11-19：**SOS 文档库 20 件进白名单**。
        //   它们一直在工具池里，却不在任何默认集/路由组 ⇒ 白名单一过滤就没了，
        //   模型问"传到 SOS / 拉需求文档"只能答"没有工具"。默认集只是入口，
        //   挂不挂仍由「SOS文档」路由组按意图决定（不占每轮 token）。
        // ★★★ 2026-12-06：SOS 22 个单动作工具合并成 8 个入口（读写边界保留）。
        //   原方法保留在 SosTools 里供内部调用，不再注册给模型 —— 所以默认集也必须换成新名。
        "SosBrowse", "SosSearch", "SosReadFile", "SosHistory",
        "SosCheckout", "SosCheckin", "SosUndoCheckout", "SosModify",
        // ★★★ 2026-11-20：知识库（RAG 文档库）四个入口 + 从 SOS 一键入库。
        //   索引只在启动时跑一次，用户在会话里让 Agent 收文档时必须有"落盘 + 建索引 + 说清结果"
        //   的入口，否则文档躺在 Docs 里、检索永远为空。挂载仍由「知识库」路由组按意图决定。
        "GetKnowledgeBaseInfo", "ReindexKnowledgeBase", "AddToKnowledgeBase",
        "CreateKnowledgeSkill", "SosPullToKnowledgeBase",
        // ★ 2026-11-28：服务端知识库 HTTP 直连（不需要 MCP）。默认勾选，
        //   但凭据只在 AI 管理里配置；没配时工具自己给出可操作提示，不会假装成功。
        "kb_http_capabilities", "kb_http_search", "kb_http_read", "kb_http_verify",
        // ★ 2026-12-11：定版最新版本权威查询——问"最新版本"必走它，别从 search 猜在测版本
        "kb_http_current_version",
        "SearchFiles",
        // ★★★ 2026-11-17:看运行日志(list_logs 先发现,read_file(category="logs") 再读尾部).
        //   默认给 —— 用户报障后它必须能自己看日志,而不是回一句"我看不到",也不是去 run_shell 里翻.
        "ListLogs",
        // ★★★ 2026-11-17:死信队列的读取入口.默认给 —— 与 ListLogs 同一个理由:
        //   它只在"刚失败过"的那几轮才有用,而那时用户最不希望听到"我忘了当时的参数".
        "ListDeadLetters",
        // ★★★ 2026-11-18:长任务状态账三件.Todo 管"要做什么",这套管"做到哪,试过几次,留下什么".
        "TaskBegin", "TaskUpdate", "TaskList",
        // ★★★ 2026-11-18:窗口轮换的外部笔记读取(只读).轮换桩指向它们,缺了桩就是误导.
        "ListContextNotes", "ReadContextNote", "SearchContextNotes",
        // ★★★ 2026-11-17 定版:远程主机三件套.
        //   规矩改成了"结构化执行 + 终端镜像":RemoteHostExec/Copy 走 SSH.NET 拿 exit code,
        //   同时把命令与输出**镜像进内置终端面板**(AppendTerminalTextEvent)——用户照样看得见,
        //   但模型不再靠刮回显猜成败.执行与传输都逐次审批.
        "RemoteHostList", "RemoteHostExec", "RemoteHostCopy",
        // ★ 2026-11-17:CheckBackgroundJob 不进默认集——搜索改成同步后它没有生产者,
        //   摆一个"查后台任务"的工具只会诱导模型去查一个永远为空的任务表.
        // ★★★ 2026-11-17:工作区外的文本读取(绝对路径,**每次审批**).
        //   不给它时模型读桌面文件会拿到"文件不存在",然后自己写 PowerShell 绕过工具.
        "ReadExternalFile",
        // ★ 2026-11-14:联网搜索 / 读网页.聊天模式默认给,不然"查个最新资料"只能靠模型记忆.
        //   WebSearch 走审批(关键词会发给第三方),ReadUrl 免审批(见 AgentFactoryTools).
        "WebSearch",
        "ReadUrl",
        // ★ 2026-11-14:GitHub 榜单(star 总量 / 新晋热门),口径固定走官方 Search API.
        "GitHubTopRepos",
        "GitHubNewHotRepos",
        "GitHubTrendingRepos",
        // ★ 2026-11-14:待办(多步任务进度锚点).默认给——它解决的问题(做到一半忘了进度)
        //   恰恰在长任务里最贵,而成本只有两条工具的 schema.
        "TodoRead",
        "TodoWrite",
        // ★ 2026-11-14:计划模式(改电气图/脚本前先出方案评审).ExitPlanMode 走审批.
        "EnterPlanMode",
        "ExitPlanMode",
        // ★ 2026-12-11：需求锁定卡落盘入口。默认勾选是"允许使用"，**不等于每轮都挂**——
        //   挂载由 ToolRoutingCatalog 的条件组 "grill" 控制（/grill-me 活跃时才进请求）。
        //   不放进默认集的后果是老配置白名单直接把它滤掉，模型想落盘也调不到。
        "GrillLock",
        // ★ 2026-12-11：零上下文评审推进器。默认勾选同理；挂载由「代码评审」意图组
        //   + 条件组 "review"（评审进行中）控制。
        "ReviewRound",
        // ★ 2026-11-14:目标轮次预算(长任务的事前预算).
        "GoalBegin",
        "GoalStatus",
        "GoalComplete",
        "GoalBlocked",
        // ★ 2026-11-14:向用户提问(缺关键信息/需要拍板时问,不瞎猜).
        "AskUser",
        "BrowserOpen",
        "BrowserScreenshot",
        "BrowserClick",
        "BrowserType",
        "BrowserGetText",
        "BrowserClose",
        "BrowserEval",
        "RunPythonSandbox",
        // ★★★ 2026-11-18:定时任务三件（预约 / 查看 / 取消）。
        //   **必须进默认集**：它们此前只注册在 AgentFactoryTools、也只进了 ToolRoutingCatalog 的
        //   路由目录，而默认集里没有 ⇒ agent 根本调不到，"你会不会定时跑回归"只能回答"我不会"。
        //   这正是 DefaultToolsSignature 那条注记说的坑：路由目录 ≠ 默认勾选。
        //   ScheduleTask 带间隔参数（0=单次 / 1440=每天），到点由 TaskAgent 执行并回贴结果。
        "ScheduleTask",
        "GetCurrentDateTime",   // 2026-11-19：定时任务的触发点要靠它算
        "ListScheduledTasks",
        "CancelScheduledTask",
    ];

    /// <summary>测试执行编排(桥接工具),与 AgentFactoryTools.GetOrchestrationTools 同名.</summary>
    private static readonly string[] BridgeTools =
    [
        // ★★★ 2026-12-06：安全扫描 18 个单动作工具已合并为 7 个生命周期入口。
        //   默认集只列这 7 个；原方法保留在 SecurityScanTools 里供内部调用，不再注册给模型。
        //   这段必须与 ToolRoutingCatalog.RouteSecurityScan 同名同数，否则
        //   verify-tool-routing-coverage 的 R1 会报"漏收录 ⇒ 每轮常挂"。
        "SecConnect",
        "SecScan",
        "SecTargets",
        "SecReport",
        "SecAnalyze",
        "SecFalsePositive",
        "SecThirdParty",
        "ForceStepPass",
        "SetExecutionMode",
        "QueryCurrentTestStep",
        "ProceedToNextStep",
        "EnableStepByStepMode",
        "DisableStepByStepMode",
        "PauseTestExecution",
        "ResumeTestExecution",
        "SkipCurrentStep",
        "RedirectCurrentStep",
        "InjectTestContext",
        "AbortTestCase",
        "StopAllTests",
    ];

    /// <summary>测试资源选择(选文档 / 选用例,供生成与执行使用).</summary>
    private static readonly string[] SelectionTools =
    [
        "ListAvailableResources",
        "SelectResource",
        "GetCurrentContextStatus",
    ];

    /// <summary>测试资产生成(计划 / 用例 / 冒烟 / 场景 / 流程 / 接口 / 脚本 / 报告).</summary>
    private static readonly string[] GenerationTools =
    [
        // ★ 2026-11-04:按需求文档建项目(产品+版本).与生成类同档——都属于"测试准备",
        //   聊天模式不放行(那边缺工具时由子 Agent 明确回报,不做降级手写).
        "CreateProductVersion",
        "GenerateTestPlan",
        "GenerateTestCases",
        "GenerateSmokeTests",
        "GenerateScenarios",
        "GenerateTestFlow",
        "GenerateApiTests",
        "GenerateScript",
        "GenerateReport",
    ];

    /// <summary>自控模式工具集:技能驱动出图只需 shell + 文件读写(与原硬编码名单一致).</summary>
    private static readonly string[] ControlTools =
    [
        "RunShellCommand",
        "RunScript",
        "ListSkills",
        "ReadFile",
        "ListDirectory",
        "SummarizeTree",
        "CreateFile",
        "WriteJsonFile",
    ];

    /// <summary>该模式的默认勾选工具(核心锁定工具另由 ChatPanel 强制启用).</summary>
    public static IReadOnlyList<string> DefaultTools(ChatMode mode) => mode switch
    {
        ChatMode.Chat => BaseTools,
        ChatMode.Control => ControlTools,
        _ => [.. BaseTools, .. BridgeTools, .. SelectionTools, .. GenerationTools]
    };

    /// <summary>
    /// ★ 2026-11-15:默认工具集版本.<b>往任何模式的默认集里加工具,必须把这里 +1</b>.
    /// 老配置的 <c>EnabledToolsByMode</c> 槽位会一直盖住新增工具(实测:测试模式
    /// 没有 <c>GenerateTestCases</c>,Agent 于是手写了一个打不开的用例 JSON).
    /// 版本号让"一次性补齐"只在升级后发生,之后仍尊重用户主动取消.
    ///
    /// <para>★★★ 2026-11-17 升到 2:实测事故——测试模式槽位里**没有 <c>GenerateTestPlan</c>**
    /// (v1 补过,之后被面板保存覆盖掉),于是模型去 RequestTools 要"测试资产生成",
    /// 拿回一句"没有匹配到类别",最终回答用户"没有测试方案生成工具".
    /// 版本号只升不错,补一次即可.</para>
    /// <para>★★★ 2026-11-17 升到 3:<c>SearchFiles</c> / <c>CheckBackgroundJob</c> 进了默认集
    /// (它们此前只在路由目录里,面板从来没有过 ⇒ 模型搜文件只能 run_shell 全盘递归).</para>
    /// <para>★★★ 2026-11-17 升到 4:<c>ReadExternalFile</c> 进默认集(工作区外只读,每次审批).</para>
    /// <para>★★★ 2026-11-17 升到 5:<c>ListLogs</c> 进默认集(运行日志的发现入口).</para>
    /// <para>★★★ 2026-11-17 升到 6:远程主机(SSH)三件套进默认集.</para>
    /// <para>★★★ 2026-11-17 升到 7:<c>ListDeadLetters</c> 进默认集(失败留痕的读取入口).</para>
    /// <para>★★★ 2026-11-18 升到 8:长任务状态账三件(<c>TaskBegin/TaskUpdate/TaskList</c>).</para>
    /// <para>★★★ 2026-11-18 升到 9:窗口轮换的外部笔记读取(<c>ListContextNotes/ReadContextNote</c>).</para>
    /// <para>★★★ 2026-11-20 升到 14:安全执行链补齐(<c>ListGvmTargets/ListGvmTasks/StopSecurityScan/GenerateSecurityReport/DisconnectGvm</c>)。</para>
    /// <para>★★★ 2026-11-28 升到 17:服务端知识库 HTTP 直连四件改名 <c>kb_http_*</c> 以避让 MCP 同名工具（v16 引入时与 MCP 的 kb_* 撞名）。</para>
    /// <para>★★★ 2026-11-29 升到 18:kb_http_* 四件从"知识库意图组"升为常驻（见 ToolRoutingCatalog.AlwaysOn）。
    /// 老配置里 chat 槽位版本仍是 1，默认集补齐依赖版本号推进 —— 不升则用户已存清单盖住新勾选，
    /// 模型仍拿不到工具（实测"问端口占满只回半句"的另一半根因）。</para>
    /// <para>★★★ 2026-11-19 升到 13:误报清单(<c>ManageFalsePositives</c>)与报告翻译(<c>TranslateSecurityReport</c>)。</para>
    /// <para>★★★ 2026-11-19 升到 12:SOS 文档库 20 件进白名单(此前不在任何默认集 ⇒ 永远拿不到)。</para>
    /// <para>★★★ 2026-11-19 升到 11:主机扫描两条(<c>RunNmapScan/RunNucleiScan</c>)进默认集 ——
    /// 它们一直实现着,但不在任何默认清单里,模型问"扫主机"时手里没有工具。</para>
    /// </summary>
    /// <para>★★★ 2026-11-30 升到 19:窗口轮换补 <c>SearchContextNotes</c>(笔记关键词检索).
    /// 只有列表没有检索时,长会话等于让模型把几十条笔记逐条读 —— 正好抵消轮换省下的预算.</para>
    /// <para>★★★ 2026-12-06 升到 21:SOS 22 个单动作工具合并为 8 个入口
    /// （SosBrowse/SosSearch/SosReadFile/SosHistory/SosCheckout/SosCheckin/
    /// SosUndoCheckout/SosModify）。**必须升版本**：老配置存的是 22 个旧名，
    /// 那些方法已不再注册，不重新播种用户会一个 SOS 工具都看不到。</para>
    public const int DefaultToolsVersion = 21;

    /// <summary>
    /// ★★★ 2026-11-17:该模式默认集的**内容指纹**.版本号靠人手 +1,实测漏过(v1 之后
    /// 又往 GenerationTools 里加过人,谁也没记得改常量);指纹让"默认集真的变了"
    /// 这件事自己说话:只要名字集合或顺序稳定(排序后哈希),指纹就不变.
    ///
    /// <para>代价:升级后用户被自己取消过的默认工具会被再补一次——所以只在指纹变化时补,
    /// 且补完记下指纹,之后继续尊重用户勾选.这比"新工具永远开不起来,模型只能说没有"轻.</para>
    /// </summary>
    public static string DefaultToolsSignature(ChatMode mode)
    {
        var names = DefaultTools(mode)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)   // 同一工具可能同时属于两个组(如 CreateProductVersion)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // FNV-1a 64:不引依赖,跨进程稳定(string.GetHashCode 每次进程都不同,存盘必失效)
        ulong hash = 14695981039346656037UL;
        foreach (var ch in string.Join('', names))
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }

        return $"{names.Count}:{hash:x16}";
    }

    /// <summary>
    /// 把默认集里缺的工具补进已保存清单(纯函数,便于单测).
    /// 大小写不敏感去重,不删用户已有项,不改动不在默认集里的自定义勾选;返回新增数量.
    /// </summary>
    public static int MergeDefaults(List<string> saved, IReadOnlyList<string> defaults)
    {
        if (saved is null || defaults is null) return 0;

        var seen = new HashSet<string>(saved, StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (var name in defaults)
        {
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)) continue;
            saved.Add(name);
            added++;
        }
        return added;
    }
}

/// <summary>模式下拉项.</summary>
public class ChatModeOption
{
    public ChatMode Mode { get; init; }
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";

    public static ChatModeOption From(ChatMode mode) => new()
    {
        Mode = mode,
        Name = ChatModeCatalog.Name(mode),
        Description = ChatModeCatalog.Description(mode)
    };
}
