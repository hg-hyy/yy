using Microsoft.Extensions.AI;
using System.ComponentModel;
using System.Text;

namespace Agent.Tools;

public static class AgentFactoryTools
{

    // 内置工具
    public static List<AIFunction> GetBuiltinTools()
    {
        var tools = new List<AIFunction>
        {
            AIFunctionFactory.Create(BuiltinTools.GetActiveToolsList),

            AIFunctionFactory.Create(BuiltinTools.ListMcpServers),
            AIFunctionFactory.Create(BuiltinTools.ControlMcpServer),
            AIFunctionFactory.Create(BuiltinTools.ListSkills),
            AIFunctionFactory.Create(BuiltinTools.SetSkillEnabled),

            // 技能库安装(自然语言装技能):写/删磁盘,需审批
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.InstallSkill)),
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.UninstallSkill)),
            AIFunctionFactory.Create(BuiltinTools.CreateSkill),

            // ★ 2026-11-20 知识库（RAG 文档库）：落盘 + 建索引 + 注册知识型技能。
            //   读/索引不审批；写目录与写技能要审批（与 CreateFile / CreateSkill 同档）。
            AIFunctionFactory.Create(KnowledgeBaseTools.GetKnowledgeBaseInfo),
            AIFunctionFactory.Create(KnowledgeBaseTools.ReindexKnowledgeBase),
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(KnowledgeBaseTools.AddToKnowledgeBase)),
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(KnowledgeBaseTools.CreateKnowledgeSkill)),

            // ★ 2026-11-28：服务端知识库 HTTP 直连（search → read → verify 证据链）。
            //   远端只读，不落盘、不需审批；配置/凭据走 KbHttpConfig，只放 header。
            AIFunctionFactory.Create(KbHttpTools.kb_http_capabilities),
            AIFunctionFactory.Create(KbHttpTools.kb_http_search),
            AIFunctionFactory.Create(KbHttpTools.kb_http_read),
            AIFunctionFactory.Create(KbHttpTools.kb_http_verify),
        AIFunctionFactory.Create(KbHttpTools.kb_http_current_version),


            AIFunctionFactory.Create(BuiltinTools.ConnectHost),
            AIFunctionFactory.Create(BuiltinTools.SendTerminalCommand),
            AIFunctionFactory.Create(BuiltinTools.ResetTerminalContext),

            // ★★★ 2026-11-17:真正的 SSH 通道(一次性执行 + SFTP).
            //   上面三条是"往终端面板里打字再刮回显":拿不到 exit code,stdout/stderr 分不开,
            //   终端视图没建就完全没输出.只读排查(df / systemctl status / tail 日志)走这边:
            //   结构化,非交互,一次请求一条命令.
            AIFunctionFactory.Create(RemoteHostTools.RemoteHostList),
            // ★★★ 2026-11-17:执行/传输的审批搬进了工具内部(RemoteCommandPolicy + AgentApprovalChannel).
            //   不能再套 ApprovalRequiredAIFunction —— 那层是"进来就先问",分类器根本没机会判
            //   只读/有副作用/禁止,于是每条 df -h 都要弹一次,弹窗疲劳后用户闭眼点同意.
            //   工具内部实现:禁止类直接拒(审批也不放行);只读按主机授权一次;有副作用每次问;
            //   拿不到答复一律拒绝(fail-closed).
            AIFunctionFactory.Create(RemoteHostTools.RemoteHostExec),
            AIFunctionFactory.Create(RemoteHostTools.RemoteHostCopy),

            AIFunctionFactory.Create(BuiltinTools.ReadFile),
            AIFunctionFactory.Create(BuiltinTools.CoverageGate),
            AIFunctionFactory.Create(BuiltinTools.CheckRun),
            AIFunctionFactory.Create(BuiltinTools.BugGate),
            AIFunctionFactory.Create(BuiltinTools.ReportAudit),
            // QaStatus 只写一个生成出来的 status.md（幂等、纯汇总），不弹审批
            AIFunctionFactory.Create(BuiltinTools.QaStatus),
            // ★★★ 2026-11-17:看运行日志 —— 用 list_logs 发现 + read_file(category="logs", tail=N) 读尾部.
            //   没这条链时,模型排查"为什么没成功"只能回"我看不到日志",或者去 run_shell 里翻;
            //   而 read_file 的日志兜底只认 logs 的子目录 locator,根级 TestStudio.log 与会话
            //   jsonl 此前都读不到(一个 catStr 为空,一个被扩展名白名单挡住).
            AIFunctionFactory.Create(BuiltinTools.ListLogs),
            // ★★★ 2026-11-17(DLQ):失败留痕的读取入口.只读,免审批.
            //   退避完仍失败 / 有副作用不敢自动重试的调用会进死信;模型下一轮靠它把
            //   **原样参数**捡回来重投 —— 不给这条路时它只能凭记忆重写,于是失败的是另一件事.
            AIFunctionFactory.Create(BuiltinTools.ListDeadLetters),

            // ★★★ 2026-11-18(审计 P1-2):长任务的状态账(落盘,进程重启后仍能读回).
            //   与 Todo 分工:Todo=给人看的清单;TaskState=一次执行的账(步骤/尝试次数/失败码/产物/第三态).
            AIFunctionFactory.Create(TaskTools.TaskBegin),
            AIFunctionFactory.Create(TaskTools.TaskUpdate),
            AIFunctionFactory.Create(TaskTools.TaskList),

            // ★★★ 2026-11-18(审计第 9 条):窗口轮换的外部笔记读取入口.只读,免审批.
            //   轮换桩里写着"用 ReadContextNote 取回" —— 没有这个工具,那句话就是谎言.
            AIFunctionFactory.Create(ContextNoteTools.ListContextNotes),
            AIFunctionFactory.Create(ContextNoteTools.ReadContextNote),
            // ★ 2026-11-30:笔记的**关键词检索**.只有"列最近 N 条"时,长会话等于让模型逐条翻,
            //   而"找之前哪次排查提过某端口/报错"恰恰是轮换存在的理由.
            AIFunctionFactory.Create(ContextNoteTools.SearchContextNotes),
            // ★★★ 2026-11-17:工作区**之外**的文本文件读取 —— 必须审批.
            //   不给这条路时,模型会在"文件不存在"的错误里死磕,最后自己写 PowerShell 绕过工具
            //   (实测 10:37 读桌面方案文档).读外部文件与 run_shell 同档:都是"伸到工作区外面去".
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.ReadExternalFile)),
            AIFunctionFactory.Create(BuiltinTools.ListDirectory),
            // ★ 2026-11-15:只回统计的盘点工具(替代"逐目录 ListDirectory / 写 python 遍历")
            AIFunctionFactory.Create(BuiltinTools.SummarizeTree),

            // ★ 2026-11-14:联网搜索 / 读网页(借鉴 Agent-Reach 的 web 渠道,纯 HTTP 零依赖).
            //   WebSearch 会把关键词发给第三方搜索服务 ⇒ 走审批(与"外部动作"同档);
            //   ReadUrl 读的是用户/模型给出的公开链接,只读 ⇒ 免审批,否则每读一页弹一次窗没法用.
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(WebTools.WebSearch)),
            AIFunctionFactory.Create(WebTools.ReadUrl),

            // ★ 2026-11-14:GitHub 榜单(star 总量 / 新晋热门).
            //   做成专用工具而不是让模型自己搜:同一问题用 WebSearch 时它会打开 topgit.dev
            //   这类日热度榜照抄,给出错误排名.这里口径固定(官方 Search API),只读,免审批.
            AIFunctionFactory.Create(GitHubTools.GitHubTopRepos),
            AIFunctionFactory.Create(GitHubTools.GitHubNewHotRepos),
            // 官方 Trending 页面优先,抓不到自动降级为 Search 近似(输出里会注明)
            AIFunctionFactory.Create(GitHubTools.GitHubTrendingRepos),

            AIFunctionFactory.Create(BuiltinTools.GlobalSearch),
            AIFunctionFactory.Create(BuiltinTools.OpenResource),
            AIFunctionFactory.Create(BuiltinTools.SetPanelStatus),
            // ★ 2026-12-01 生成式 UI：声明式卡片（Web 走 CUSTOM ui.card；桌面退回文本）
            AIFunctionFactory.Create(BuiltinTools.RenderUiCard),
            AIFunctionFactory.Create(BuiltinTools.SwitchView),
            AIFunctionFactory.Create(BuiltinTools.GetCurrentView),
            AIFunctionFactory.Create(BuiltinTools.GetAvailableTestCases),


            AIFunctionFactory.Create(BuiltinTools.GetCurrentDateTime),
            AIFunctionFactory.Create(BuiltinTools.ScheduleTask),
            AIFunctionFactory.Create(BuiltinTools.ListScheduledTasks),
            AIFunctionFactory.Create(BuiltinTools.CancelScheduledTask),

            // MindModule:测试方案思维导图
            AIFunctionFactory.Create(BuiltinTools.GenerateTestPlanMindMap),

            AIFunctionFactory.Create(BuiltinTools.GetExecutionStatus),
            AIFunctionFactory.Create(BuiltinTools.ResetExecutionState),
            AIFunctionFactory.Create(BuiltinTools.RunSelectedTestCases),
            AIFunctionFactory.Create(BuiltinTools.RunPerformanceTest),
            // ★ 2026-11-17:性能测试从"只能按开关"变成"能读数"——配套的查询入口
            AIFunctionFactory.Create(BuiltinTools.GetPerformanceResult),
            AIFunctionFactory.Create(BuiltinTools.StopTestExecution), 

            // ★ 2026-10-20:无头浏览器(截图 / 操作网页 / 取网页信息)
            //   只读类操作不审批;任意 JS 执行需审批(能读数据也能改 DOM / 发请求).
            AIFunctionFactory.Create(BuiltinTools.BrowserOpen),
            AIFunctionFactory.Create(BuiltinTools.BrowserScreenshot),
            AIFunctionFactory.Create(BuiltinTools.BrowserClick),
            AIFunctionFactory.Create(BuiltinTools.BrowserType),
            AIFunctionFactory.Create(BuiltinTools.BrowserGetText),
            AIFunctionFactory.Create(BuiltinTools.BrowserClose),
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.BrowserEval)),

            // ★ 2026-10-20:Python 沙箱(一次性隔离目录运行,超时杀进程树)——执行任意代码,需审批
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.RunPythonSandbox)),

            // 审批工具
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.CreateFile)),

            // ★★★ 2026-12-08（A1）：改已有文件的**定点替换**入口。
            //   与 CreateFile 同档审批（都是写盘），但语义更窄：只改 oldText 命中处，
            //   不重写整篇 ⇒ 模型不必把整个文件重新输出一遍（那既费输出预算又容易截断）。
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.EditFile)),

            // ★ 2026-12-08（QA-ICM）：给用例挂需求（覆盖率门禁的唯一入口）。
            //   与 CreateFile 同档审批：它改的是**产品用例库**（正式产物），
            //   但语义极窄 —— 只动 requirementIds 一个字段，不碰步骤。
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.SetCaseRequirements)),

            // ★ 2026-12-08（Phase 2）：CI 产物 → 运行记录。写的是 QaWorkspace/records/runs，
            //   但会分配 RUN-* 并落盘，仍走审批档（无人值守由 broker 的白名单放行）。
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.IngestRun)),

            // ★ 2026-12-08（Phase 3）：建周期骨架（写 cycles/01..07 + _shared）。
            new ApprovalRequiredAIFunction(AIFunctionFactory.Create(BuiltinTools.InitQaCycle)),

            // ★ 2026-11-04:按需求文档建项目(产品 + 版本)——建目录并切换当前环境,需审批.
            //   放这里而不是塞进"生成工具":它属于项目初始化,不是内容生成.
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.CreateProductVersion)),


            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.RunShellCommand)),

            // 本地脚本执行(chat 调用本地 python / node):按扩展名自动选解释器
            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.RunScript)),


            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.WriteJsonFile)),

            new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(BuiltinTools.RegisterMcpServer)),

            // NEW: MCP hot-reload (no approval needed — read-only side effect)
            AIFunctionFactory.Create(BuiltinTools.ReloadMcpConfig),
        };

        // 使用显式包装,防止参数绑定歧义
        // ★★★ 2026-12-07（G1）：**必须包审批**。它此前是裸 Create，于是
        //   ① 红线判定（ToolAccessPolicy.Explain）根本不跑——`rm -rf /` 也能进；
        //   ② Auto/只读/分类器那三档全部绕过，等于一个无闸门的 shell。
        //   包上之后按"只弹危险命令"分流：安全的自动放行（SafeShellAutoApproval），
        //   危险的弹窗，红线直接拒。
        tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(
            async (string command) => await BuiltinTools.RunInTerminal(command),
            nameof(BuiltinTools.RunInTerminal),
            "在可视化终端执行命令"
        )));
        // 文档检索只在 RAG 就绪时注册:没配 embedding 的用户不该在面板里看到一个永远说"未启用"的工具
        if (Agent.Tools.BuiltinTools.DocSearchHandler != null)
            tools.Add(AIFunctionFactory.Create(Agent.Tools.BuiltinTools.SearchDocs));

        // 安全扫描(2026-11-05):只挑核心,且**受面板勾选控制**.
        //
        // ★★★ 2026-12-06：**18 个单动作工具合并成 7 个生命周期入口**。
        //   18 份 schema 一次全挂约 1.2k token，而模型通常只用其中 3–4 个；
        //   合并判据是"生命周期"（连接/扫描/报告/分析/误报/第三方），同一时刻只会在一个阶段。
        //   模型侧只看到 SecConnect / SecScan / SecTargets / SecReport / SecAnalyze /
        //   SecFalsePositive / SecThirdParty；原方法全部保留在 SecurityScanTools 里供内部调用。
        //   审批口径与合并前一致：改状态的四件包审批（连接、扫描、第三方扫描、误报清单），
        //   只读的三件不包（目标 / 报告 / 分析）。SecReport 的 formal 分支会写报告文件，
        //   但那只是本地产物、不碰远端，仍按只读处理。
        var security = global::Tools.Services.SecurityToolsRegistry.Logic;
        if (security != null)
        {
            tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(security.SecConnect)));
            tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(security.SecScan)));
            tools.Add(AIFunctionFactory.Create(security.SecTargets));
            tools.Add(AIFunctionFactory.Create(security.SecReport));
            tools.Add(AIFunctionFactory.Create(security.SecAnalyze));
            tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(security.SecFalsePositive)));
            tools.Add(new ApprovalRequiredAIFunction(AIFunctionFactory.Create(security.SecThirdParty)));
        }

        return tools;
    }

    /// <summary>
    /// RequestTools 的"类别 → 工具名"目录.
    ///
    /// 抽成字段是为了让"提示词承诺"与"实际能力"两边读同一份数据:
    /// 工具的 [Description] 由它生成,测试也断言它,防止哪天又缩回两项.
    ///
    /// ★ 2026-11-14:目录搬到 ToolRoutingCatalog.Groups,与"按意图动态挂载"共用同一张表.
    ///   两处各写一份迟早会漂移成"模型请求的类别,路由器根本不认识".
    /// </summary>
    public static readonly Dictionary<string, string[]> DynamicToolCatalog = ToolRoutingCatalog.Groups;

    // 动态工具
    //
    // ★ 2026-10-31:catalog 从"写死两类"改为**按真实工具池分组**.
    //
    // 旧问题:catalog 只有"性能测试 / 文件写入"两项,而 SOP(PromptContextProvider)
    // 明确教模型"缺什么能力就调 RequestTools".模型照着做,拿回
    // "No tools matched the description '...'" —— 白跑一轮工具循环,token 照付,
    // 能力也没到手.承诺与实现对不上,正是"提示词优化没效果"的一条.
    //
    // 新做法:分组表只写"类别 → 工具名",真正的工具对象从**已构建好的工具池**取
    // (poolProvider).这点很关键:池里的工具已过 ApprovalRequiredAIFunction 包装,
    // 若按方法反射新建,会把审批包装丢掉 = 给模型开一条绕过审批的后门.
    public static AIFunction GetDynamicTools(
        Func<IReadOnlyList<AIFunction>>? poolProvider = null,
        Action<IEnumerable<string>>? onActivated = null)
    {
        var toolCatalog = DynamicToolCatalog;
        string categoryList = string.Join(" / ", toolCatalog.Keys);

        // The RequestTools function uses the ambient FunctionInvocationContext to add tools dynamically.
        // ★ 描述显式传参(不再依赖 lambda 上的 [Description]):这段文字是模型唯一能看到的
        //   "可请求能力清单",必须与 DynamicToolCatalog 同源且稳定可见.
        AIFunction requestTools = AIFunctionFactory.Create(
        ([Description("能力类别（如：性能测试、定时任务）**或工具名**（如 FindTools 查到的名字）；" +
                      "多个用空格/逗号分隔")] string description) =>
        {
            // Access the ambient FunctionInvocationContext provided by FunctionInvokingChatClient.
            var context = FunctionInvokingChatClient.CurrentContext
                ?? throw new InvalidOperationException("No ambient FunctionInvocationContext available.");

            var tools = context.Options?.Tools;
            if (tools is null)
            {
                return "工具不可用";
            }

            // 池 = 本次 Agent 构建时真实拥有的工具(含审批包装);为空则退回已挂载工具
            var pool = poolProvider?.Invoke();
            IReadOnlyList<AITool> candidates = pool is { Count: > 0 }
                ? [.. pool]
                : tools.ToList();

            List<string> addedToolNames = [];

            // ★★★ 2026-11-17:把"没匹配到类别"拆成三种**互不相同**的事实.
            //
            //   事故(用户实测,2026-11-17 09:26/09:28):请求"子Agent""资源选择"两个
            //   真实存在的类别,拿到的却是"没有匹配到类别"资源选择".可用类别:… 资源选择 …"
            //   —— 同一条消息里既说"没有这个类别"又把该类别列进可用清单.
            //   模型的合理推断只有一个:"这个能力不存在"⇒ 于是回答用户"没有测试方案生成工具",
            //   而实际原因是那些工具**本轮没构建**(面板未勾选),用户在面板勾上即可.
            //   三种事实的处置完全不同:
            //     ① 类别拼错 → 换个类别再试;
            //     ② 类别对,工具未启用 → 请用户去面板勾选(换类别永远试不出来);
            //     ③ 已经挂载了 → 直接调用,不要再请求.
            // ★★★ 2026-11-19：**支持按工具名点名加载**（ToolSearch 的最小形态）。
            //
            //   旧实现只能按"类别"取,模型得先猜"这属于哪一类" —— 猜错就白跑一轮,
            //   而 Anthropic 的 ToolSearch 之所以好用,靠的正是"模型知道名字,就能加载"。
            //   这里把 FindTools 查到的名字直接喂进来即可;类别匹配作为兜底保留。
            //   顺序很关键:名字优先。否则形如"安全扫描"的类别会把同名意图抢先吃掉。
            var nameTokens = SplitRequestedNames(description);

            var namedTools = new List<AIFunction>();
            var namedAlready = new List<string>();
            var namedMissing = new List<string>();

            foreach (var token in nameTokens)
            {
                var hit = candidates.FirstOrDefault(t =>
                    t is AIFunction f && string.Equals(f.Name, token, StringComparison.OrdinalIgnoreCase));
                if (hit is null) continue;   // 不是工具名 —— 交给下面的类别匹配

                if (tools.Any(t => t is AIFunction ex &&
                                   string.Equals(ex.Name, token, StringComparison.OrdinalIgnoreCase)))
                {
                    namedAlready.Add(((AIFunction)hit).Name);
                    continue;
                }

                namedTools.Add((AIFunction)hit);
            }

            if (namedTools.Count > 0)
            {
                foreach (var t in namedTools) tools.Add(t);
                var names = namedTools.Select(t => t.Name).Distinct().ToList();
                try { onActivated?.Invoke(names); } catch { }

                return $"已按名称加载：{string.Join("、", names)}"
                     + (namedAlready.Count > 0 ? $"（{string.Join("、", namedAlready.Distinct())} 本来就在挂载中）" : "")
                     + "。直接调用即可。";
            }

            if (namedAlready.Count > 0 && nameTokens.Count == namedAlready.Count)
                return $"这些工具已经在挂载中：{string.Join("、", namedAlready.Distinct())}。直接调用即可，不需要再请求一次。";

            // ★ 2026-12-10:类别解析与回执判据抽成纯函数(RequestToolsReply),可测且无歧义.
            //   精确类别名独占:RequestTools("文件写入")只认"文件写入"组,不再被"文件"子串
            //   带偏成"通用执行";回执按 Loaded>AlreadyReady>NotEnabled 分类,已挂载必答"直接调用".
            var matchedCategories = RequestToolsReply.ResolveCategories(description, toolCatalog);
            List<string> missingTools = [];       // 类别里点名了,但本次构建就没有这个工具
            List<string> alreadyMounted = [];     // 池里有,且已经挂载
            string? matchedCategory = null;       // 首个命中的类别(给回执当标题)

            foreach (var keyword in matchedCategories)
            {
                matchedCategory ??= keyword;
                if (!toolCatalog.TryGetValue(keyword, out var toolNames)) continue;

                foreach (var name in toolNames)
                {
                    var tool = candidates.FirstOrDefault(t =>
                        t is AIFunction fn && string.Equals(fn.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (tool is null)
                    {
                        // 本次没构建(面板没勾 / 依赖未配置如 SOS,委派总闸关着)
                        missingTools.Add(name);
                        continue;
                    }

                    // 已挂载就不加第二遍 —— 但要记进 alreadyMounted,让回执明确说"可直接调用"
                    if (tools.Any(t => t is AIFunction ex &&
                                       string.Equals(ex.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        alreadyMounted.Add(name);
                        continue;
                    }

                    tools.Add(tool);
                    addedToolNames.Add(name);
                }
            }

            if (addedToolNames.Count > 0)
            {
                // 加载成功的工具名回报路由器:本会话后续请求不再把它们摘掉
                try { onActivated?.Invoke(addedToolNames.Distinct().ToList()); } catch { }
            }

            var kind = RequestToolsReply.Classify(
                matchedCategory is not null,
                addedToolNames.Count,
                alreadyMounted.Count,
                missingTools.Count);

            return RequestToolsReply.Build(
                kind, matchedCategory ?? description,
                addedToolNames, alreadyMounted, missingTools, categoryList);
        },
            name: "RequestTools",
            description: $"按类别加载当前未挂载的工具。类别：{string.Join(" / ", DynamicToolCatalog.Keys)}");

        return requestTools;

    }

    /// <summary>
    /// **FindTools**（2026-11-19）：在"全部可用工具"里按关键词查**名字 + 一句话说明**，
    /// 只回索引、不加载 schema；确认名字后用 <c>RequestTools("名字")</c> 加载。
    ///
    /// <para><b>为什么需要它</b>：关键词路由是"先猜类别"，猜错就白跑一轮（模型只能说"没有这个功能"）。
    /// Anthropic 的 ToolSearch 之所以有效，靠的是"名字索引很便宜（约 20 token/个），
    /// 让模型自己判断有没有"。名字索引放在工具里，比塞进 system prompt 更省。</para>
    ///
    /// <para><b>为什么单独一个工具而不是塞进 RequestTools</b>：RequestTools 的职责是"加载"，
    /// 一次调用只该干一件事 —— 混在一起会让"我先看看有哪些"变成一次副作用调用
    /// （加载了不用的工具，下一轮还要摘）。</para>
    /// </summary>
    public static AIFunction GetToolFinder(Func<IReadOnlyList<AIFunction>>? poolProvider = null)
    {
        return AIFunctionFactory.Create(
            ([Description("能力关键词（如 截图 / sos / awvs / 执行 / 报告），多个用空格分隔；留空=只看类别概览")] string query,
             [Description("最多返回多少条，默认 20，上限 60")] int max = 20,
             [Description("详情级别：name=只回名字（最省）；brief=名字+一句话（默认）；full=名字+完整说明")] string detail = "brief") =>
            {
                var pool = poolProvider?.Invoke();
                if (pool is not { Count: > 0 })
                    return "工具池为空：本轮没有构建任何工具（请检查工具面板勾选与依赖是否就绪）。";

                int limit = max <= 0 ? 20 : Math.Min(max, 60);
                var q = (query ?? "").Trim();

                // 留空：只给类别概览（比罗列上百个名字更省，且足够决定"往哪个方向找"）
                if (q.Length == 0)
                {
                    var sb = new StringBuilder($"共 {pool.Count} 个工具，按类别概览：\n");
                    foreach (var (category, names) in DynamicToolCatalog)
                    {
                        int alive = names.Count(n => pool.Any(t =>
                            t is AIFunction f && string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)));
                        if (alive > 0) sb.AppendLine($"- {category}（{alive} 个）");
                    }
                    sb.AppendLine("\n想找具体工具：FindTools(关键词)，拿到名字后 RequestTools(名字)。");
                    return sb.ToString();
                }

                var words = q.Split([',', '，', '、', ';', '；', ' ', '\n', '\t'],
                    StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim()).Where(w => w.Length > 0).ToList();

                var hits = new List<(string Name, string Desc, string Category)>();
                foreach (var t in pool.OfType<AIFunction>())
                {
                    var desc = t.Description ?? "";
                    bool match = words.Any(w =>
                        t.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                        || desc.Contains(w, StringComparison.OrdinalIgnoreCase));
                    if (!match) continue;

                    var category = DynamicToolCatalog
                        .FirstOrDefault(kv => kv.Value.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).Key;
                    // ★ 2026-12-05：保留**原始**描述（不在这里截断）—— detail=full 需要全文，
                    //   brief 输出时再压成一行。旧实现在收集阶段就 OneLine，full 无从取。
                    hits.Add((t.Name, desc, category ?? ""));
                }

                if (hits.Count == 0)
                    return $"没有匹配「{q}」的工具（共 {pool.Count} 个）。\n"
                         + "可以换更短的关键词，或 FindTools() 看类别概览；确认能力不存在时请如实告诉用户，不要手写脚本硬凑。";

                // ★ 2026-12-05：detail 三档（对齐 Anthropic search_tools / OpenAI tool_search 的
                //   detail level）：name 最省（约 20 token/个）、brief 默认、full 供模型
                //   "确实要看清语义"时用。三档都**不加载 schema** —— 真正进上下文的 schema
                //   只能由 RequestTools 触发，所以这里给多长都不会变成每轮常驻成本。
                string mode = (detail ?? "").Trim().ToLowerInvariant();
                bool withDesc = mode != "name";
                bool fullDesc = mode == "full";

                var text = new StringBuilder($"匹配「{q}」的工具（{hits.Count} 个，显示前 {Math.Min(limit, hits.Count)}）：\n");
                foreach (var h in hits.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).Take(limit))
                {
                    text.Append("- ").Append(h.Name);
                    if (withDesc && h.Desc.Length > 0)
                        text.Append(" —— ").Append(fullDesc ? h.Desc : OneLine(h.Desc));
                    if (h.Category.Length > 0) text.Append("〔").Append(h.Category).Append("〕");
                    text.AppendLine();
                }
                text.Append("\n加载：RequestTools(\"工具名\")（可一次给多个名字，空格或逗号分隔）。");

                return text.ToString();
            },
            name: "FindTools",
            description: "在全部可用工具里按关键词查索引（只回名字/说明，不加载 schema）。"
                       + "detail=name 最省、brief 默认、full 看完整说明。"
                       + "不确定某能力属于哪一类时先用它，再用 RequestTools(名字) 加载。");
    }

    /// <summary>
    /// 把 <c>RequestTools</c> 的入参切成"候选工具名"（2026-11-19）。
    /// <para>只做切分与去重，不判断是否真的是工具名 —— 判断在调用处（池里有才是名字）。
    /// 单独抽出来是为了可测：这段切片错了，点名加载就整个失效，而它不产生任何日志。</para>
    /// </summary>
    internal static List<string> SplitRequestedNames(string? text)
        => (text ?? "")
            .Split([',', '，', '、', ';', '；', ' ', '\n', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().Trim('"', '\'', '(', ')', '「', '」'))
            .Where(t => t.Length >= 3)                 // 2 字符以内几乎都是中文虚词，不可能是工具名
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// **DropTools**（2026-11-19）：显式卸载 —— 与 <c>RequestTools</c> 对称的那一半。
    ///
    /// <para><b>为什么需要</b>：MAF 的 Python 侧渐进披露是三个动词 <c>discover / load / unload</c>，
    /// 我们此前只有前两个。"问一次跑一次"的工具（扫描器、报告归档、主机增删）用完不会被
    /// 主动带走，只能等 LRU 挤掉或被 <c>EphemeralGroups</c> 收 —— 前者不确定，后者要提前登记。
    /// 模型自己知道"这一步做完了"，让它主动卸，是最省也最准的时机。</para>
    ///
    /// <para><b>它不是黑名单</b>：只清"随手携带"的记账（activated + monotonic history）。
    /// 下一轮用户又提到这类事，工具照常挂回来 —— 能力被静默吞掉比多花 token 难查得多。</para>
    /// </summary>
    public static AIFunction GetToolDropper(
        Func<IReadOnlyList<AIFunction>>? poolProvider = null,
        Action<IEnumerable<string>>? onDeactivated = null)
    {
        return AIFunctionFactory.Create(
            ([Description("要卸载的工具名（FindTools 查到的名字），多个用空格或逗号分隔")] string names) =>
            {
                var context = FunctionInvokingChatClient.CurrentContext;
                var mounted = context?.Options?.Tools;
                if (mounted is null) return "工具不可用";

                var tokens = SplitRequestedNames(names);
                if (tokens.Count == 0)
                    return "没有给出工具名。先用 FindTools(关键词) 查名字，再来卸载。";

                var pool = poolProvider?.Invoke() ?? (IReadOnlyList<AIFunction>)Array.Empty<AIFunction>();

                var dropped = new List<string>();
                var notMounted = new List<string>();
                var core = new List<string>();
                var unknown = new List<string>();

                foreach (var name in tokens)
                {
                    var fn = pool.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (fn is null) { unknown.Add(name); continue; }

                    // 常驻核心是"自救通道"（FindTools/RequestTools/日志…），卸掉它模型就再也拿不回来
                    if (ToolRoutingCatalog.AlwaysOn.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        core.Add(name);
                        continue;
                    }

                    var existing = mounted.FirstOrDefault(t =>
                        string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (existing is null) { notMounted.Add(name); continue; }

                    mounted.Remove(existing);
                    dropped.Add(name);
                }

                if (dropped.Count > 0)
                {
                    try { onDeactivated?.Invoke(dropped); } catch { }
                }

                var sb = new StringBuilder();
                if (dropped.Count > 0)
                    sb.AppendLine($"已卸载：{string.Join("、", dropped)}（下一轮不再随行携带；之后若又需要，"
                                + "按名字 RequestTools 或提到它所属的类别就会挂回来）。");
                if (notMounted.Count > 0)
                    sb.AppendLine($"本来就没有挂载：{string.Join("、", notMounted)}。");
                if (core.Count > 0)
                    sb.AppendLine($"常驻核心不能卸载：{string.Join("、", core)}（它们是自救通道，卸掉就找不回来了）。");
                if (unknown.Count > 0)
                    sb.AppendLine($"不认识的名字：{string.Join("、", unknown)}（用 FindTools(关键词) 核对）。");

                return sb.Length > 0 ? sb.ToString().TrimEnd() : "没有可卸载的工具。";
            },
            name: "DropTools",
            description: "卸载用完的工具（与 RequestTools 对称）。只影响后续轮次的随手携带，"
                       + "不是黑名单：再明确需要时会重新挂上。常驻核心卸载会被拒绝。");
    }

    /// <summary>一句话说明：取首个句号前的内容并截断（索引要短，长描述等于没省 token）。</summary>
    private static string OneLine(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var line = s.Replace("\r", " ").Replace("\n", " ").Trim();
        int cut = line.IndexOfAny(['。', '.', '；']);
        if (cut > 10) line = line[..cut];
        return line.Length <= 60 ? line : line[..60] + "…";
    }

    //sos工具
    public static List<AIFunction> GetSosTools()
    {
        var tools = new List<AIFunction>
    {      
        // ★★★ 2026-12-06：SOS 22 个单动作工具合并成 8 个入口（读写边界保留）。
        //   原方法全部保留在 SosTools 里供内部调用，只是不再单独注册给模型。
        //   合并判据是"同向细碎动作"：浏览/搜索/读/历史（读）与 签出/签入/撤销/变更（写）
        //   各自成组，绝不把读和删塞进同一个工具（审批粒度依赖这条边界）。
        AIFunctionFactory.Create(SosTools.SosBrowse),
        AIFunctionFactory.Create(SosTools.SosSearch),
        AIFunctionFactory.Create(SosTools.SosReadFile),
        AIFunctionFactory.Create(SosTools.SosHistory),
        // ★★★ 2026-12-06：**写操作补审批**。这四个会改版本库状态：
        //   Checkout/Checkin 锁文件、UndoCheckout 丢本地修改、Modify 含 delete/rename（不可逆）。
        //   合并前它们全都没包审批 —— 一次误调就是真实的库状态变更。
        //   读的四个（Browse/Search/ReadFile/History）保持免审批。
        //   ⚠ 已知代价：Modify 里的 add-label 也会跟着审批（审批粒度按工具走）；
        //     如果以后嫌吵，把 delete/rename 拆回独立工具，而不是给整个 Modify 放行。
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(SosTools.SosCheckout)),
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(SosTools.SosCheckin)),
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(SosTools.SosUndoCheckout)),
        new ApprovalRequiredAIFunction(AIFunctionFactory.Create(SosTools.SosModify)),
        // ★ 2026-11-20：取文档 + 进知识库 + 建索引一步到位（下载=有副作用，审批）。
        new ApprovalRequiredAIFunction(
            AIFunctionFactory.Create(SosTools.SosPullToKnowledgeBase)),
    };

        return tools;
    }


    public static List<AIFunction> GetWeComTools()
    {

        var tools = new List<AIFunction>
    {      
        // 企业微信相关工具
        AIFunctionFactory.Create(WeComTools.SearchUser),
        AIFunctionFactory.Create(WeComTools.GetDepartmentStructure),
        AIFunctionFactory.Create(WeComTools.GetUserDepartmentMapping),
        AIFunctionFactory.Create(WeComTools.CreateSchedule),
        // 如果以后有获取日程列表,删除日程的功能,也可以加在这里
    };

        return tools;
    }

    // 桥接工具(测试执行编排).
    // AgentFactory 注册进 _alltools 的就是这一份,聊天面板的工具清单也按这份名单过滤,
    // 两边读同一处,避免"面板有勾选框,Agent 永远不注册"的假工具.旧实现漏注册
    // ForceStepPass / StopAllTests,而 TestBridgeProvider 的失败提示和 role.md
    // 已经在让模型调它们.
    public static List<AIFunction> GetOrchestrationTools(ChatAgentOrchestrationTools orch)
    {
        return
        [
            AIFunctionFactory.Create(orch.ForceStepPass),
            AIFunctionFactory.Create(orch.SetExecutionMode),
            AIFunctionFactory.Create(orch.QueryCurrentTestStep),
            AIFunctionFactory.Create(orch.ProceedToNextStep),
            AIFunctionFactory.Create(orch.EnableStepByStepMode),
            AIFunctionFactory.Create(orch.DisableStepByStepMode),
            AIFunctionFactory.Create(orch.PauseTestExecution),
            AIFunctionFactory.Create(orch.ResumeTestExecution),
            AIFunctionFactory.Create(orch.SkipCurrentStep),
            AIFunctionFactory.Create(orch.RedirectCurrentStep),
            AIFunctionFactory.Create(orch.InjectTestContext),
            AIFunctionFactory.Create(orch.AbortTestCase),
            AIFunctionFactory.Create(orch.StopAllTests),
        ];
    }


}
