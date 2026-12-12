using System;
using System.Collections.Generic;
using System.Linq;

namespace Agent.Tools;

/// <summary>
/// 全仓唯一的"意图 → 触发词"真源(2026-11-14).
///
/// ★ 背景:省 token 的关键词门禁先后长出了 5 套互相重叠的词表 ——
///   ① OnDemandContextProvider 各子类的 TriggerGroups(5 个 Provider);
///   ② WorkflowHintsProvider._workflows 的 Keywords(11 条 SOP);
///   ③ ToolSetPolicy._actionKeywords(自愈 Agent 的动作文本);
///   ④ PromptContextProvider.IsSectionRelevant(SOP 文档段落标题 + 用户词);
///   ⑤ ToolRoutingCatalog.Keywords(工具按意图动态挂载,24 组).
///   ⑥ 2026-11-15 新增的"委派路由词":只决定建议派给哪个子 Agent,**不挂工具**,
///      所以它们不进 ToolRoutingCatalog.Groups,也别拿去当挂载组用.
///   同一个"ssh""生成""性能"在几处各写一遍,改一处其余全漂移,
///   于是出现"工具挂上了,SOP 却没注入"这类接缝.现在词**只在这里定义一次**.
///
/// ★ 数据形状:一个意图 = 若干"AND 组",组间 OR.
///   - G("生成", "测试用例") 表示这两个词都要出现;
///   - Add(intent, G("错误"), G("异常")) 表示任一出现即命中.
///   路由组,工作流,段落规则都用同一形状,所以 Groups()/Flat()/Matches()
///   三个视图对任何消费方都成立,不必各自实现一遍 Contains.
///
/// ★ 边界:这里只放**触发词**和类别 ID.工具名清单在 ToolRoutingCatalog.Groups,
///   工具名→工具的映射在 ToolSetPolicy,SOP 正文在 WorkflowHintsProvider —— 各管各的.
///   新增意图时:先加常量 → 在静态构造里 Add → 让消费方引用常量,
///   并跑 IntentLexiconTests 的覆盖率断言(路由组缺词会直接红).
/// </summary>
public static class IntentLexicon
{
    // ── 意图 ID(类别名同时是 ToolRoutingCatalog.Groups 的 key,别在别处再写中文字面量)──
    public const string CtxLogs = "上下文.日志排查";
    public const string CtxEngine = "上下文.引擎状态";
    public const string CtxTestGen = "上下文.测试生成";
    public const string CtxUser = "上下文.用户身份";
    public const string CtxAutomation = "上下文.自动化偏好";

    public const string FlowDoc = "工作流.文档SOS";
    public const string FlowTestRun = "工作流.测试执行";
    public const string FlowGenerate = "工作流.测试生成";
    public const string FlowStep = "工作流.步进模式";
    public const string FlowRead = "工作流.资源读取";
    public const string FlowWrite = "工作流.资源写入";
    public const string FlowTerminal = "工作流.终端脚本";
    public const string FlowRemote = "工作流.远程主机";
    public const string FlowPerformance = "工作流.性能测试";
    public const string FlowExtension = "工作流.工具扩展";
    public const string FlowZentao = "工作流.禅道";

    public const string SecDoc = "段落.文档";
    public const string SecOps = "段落.运维";
    public const string SecTiming = "段落.定时";
    public const string SecExec = "段落.执行";
    public const string SecGenerate = "段落.生成";
    public const string SecResource = "段落.资源";
    public const string SecZentao = "段落.禅道";
    public const string SecTerminal = "段落.终端";
    public const string SecSkill = "段落.技能";

    public const string ActExport = "动作.导出";
    public const string ActUpload = "动作.上传";
    public const string ActCheck = "动作.勾选";
    public const string ActAssert = "动作.断言";
    public const string ActVerify = "动作.验证";
    public const string ActHover = "动作.悬停";
    public const string ActProtocol = "动作.协议";

    public const string RouteGeneral = "通用执行";
    public const string RouteFileRead = "文件读取";
    public const string RouteFileWrite = "文件写入";
    public const string RouteCommand = "命令执行";
    public const string RouteWebSearch = "联网搜索";
    public const string RouteBrowser = "浏览器";
    public const string RouteGitHub = "GitHub";
    public const string RouteSubAgent = "子Agent";
    /// <summary>零上下文评审（2026-12-11）：ReviewRound 的挂载判据。</summary>
    public const string RouteReview = "代码评审";
    public const string RoutePlan = "计划待办";
    public const string RouteGoal = "目标";
    public const string RouteMemory = "工作记忆";
    /// <summary>企业微信域（组织架构/通讯录/日程）—— 2026-12-05 新增，收编原来的隐性常驻四件。</summary>
    public const string RouteWeCom = "企业微信";
    public const string RoutePerformance = "性能测试";
    public const string RouteTestRun = "执行测试";
    public const string RouteSchedule = "定时任务";
    public const string RouteSkill = "技能管理";
    public const string RouteTerminal = "终端";
    public const string RouteMcp = "MCP";
    public const string RouteView = "视图";
    public const string RouteMindMap = "思维导图";
    public const string RouteWebAutomation = "网页自动化";

    /// <summary>包部署（2026-11-20）：从 SFTP 仓库挑上下位机对应的包并安装。</summary>
    public const string RouteDeploy = "包部署";

    // ★ 2026-11-15:补齐"测试模式专有工具"的四个意图组.
    //   这 32 个工具原先没被 ToolRoutingCatalog 收录 ⇒ 命中"目录不认识一律常挂"兜底,
    //   无论用户问什么都随每轮请求全量发 schema,正是"测试模式太费 token"的真因.
    //   触发词一律用 AND 组合或完整短语,避免"生成一份说明"这类普通任务误挂生成链.
    public const string RouteGenerate = "测试资产生成";
    public const string RouteStepControl = "测试步进编排";
    /// <summary>SOS 文档库（SourceSafe 版本库，2026-11-19）。</summary>
    public const string RouteSos = "SOS文档";

    /// <summary>知识库（RAG 文档库，2026-11-20）：文档入库 / 建索引 / 知识型技能。</summary>
    public const string RouteKnowledgeBase = "知识库";

    /// <summary>商业扫描器（AWVS / AppScan，2026-11-19）。只认产品名，不与通用"扫描/漏洞"混挂。</summary>
    public const string RouteBusinessScanner = "商业扫描器";

    /// <summary>浏览器协同（人机共操作内置浏览器，2026-11-19）。</summary>
    public const string RouteBrowserCoDrive = "浏览器协同";
    public const string RouteSecurityScan = "安全扫描";
    public const string RouteResourceSelect = "资源选择";

    // ★ 2026-11-15(P1 子 Agent 覆盖):委派路由词.它们只被 SubAgentRoutePolicy 消费,
    //   用来确定性地告诉主 Agent"这活该派给谁",不产生任何工具挂载.
    //   与路由组分开,是因为这些领域没有独立工具组,塞进 Groups 只会多一组空挂载.
    public const string DispatchControl = "委派.自控工程";
    public const string DispatchDrafting = "委派.电气出图";

    // ★ 2026-11-16(用户新增两个文档侧子 Agent):需求分析 / 架构阅读.
    //   同样只被 SubAgentRoutePolicy 消费,不参与工具挂载.
    //   "需求""架构"单词太宽(普通聊天也常出现),全部用 AND 组合或完整短语兜住.
    public const string DispatchRequirements = "委派.需求分析";
    public const string DispatchArchitecture = "委派.架构阅读";

    private static readonly Dictionary<string, string[][]> _groups = new(StringComparer.OrdinalIgnoreCase);

    static IntentLexicon()
    {
        // ── 1. Provider 的 TriggerGroups(原样搬,行为不变)─────────────────
        Add(CtxLogs,
            G("错误"), G("异常"), G("失败"), G("日志"), G("报错"), G("log"),
            G("分析"), G("排查"), G("诊断"));
        Add(CtxEngine,
            G("执行"), G("运行"), G("测试"), G("停止"), G("暂停"), G("状态"), G("引擎"), G("性能"));
        Add(CtxTestGen,
            G("生成", "测试用例"), G("生成", "用例"), G("写", "测试"),
            G("创建", "用例"), G("单元测试"), G("test case"));
        Add(CtxUser,
            G("我的"), G("帮我"), G("给我"), G("告诉我"), G("你知道我"));
        Add(CtxAutomation,
            G("playwright"), G("自动化"), G("pageobject"), G("page object"), G("定位"), G("e2e"));

        // ── 2. 工作流 SOP 的触发词(OR 语义,原 Keywords 数组)───────────────
        Add(FlowDoc, G("文档"), G("sos"));
        Add(FlowTestRun, G("执行"), G("用例"));
        Add(FlowGenerate, G("生成"));
        Add(FlowStep, G("步进"), G("模式"));
        Add(FlowRead, G("查看"), G("打开"), G("读取"), G("内容"));
        Add(FlowWrite, G("创建"), G("写一个"));
        Add(FlowTerminal, G("终端"), G("脚本"));
        Add(FlowRemote, G("远程"), G("ssh"));
        Add(FlowPerformance, G("性能"));
        Add(FlowExtension, G("安装"), G("注册"), G("mcp"));
        Add(FlowZentao, G("禅道"), G("需求"), G("bug"));

        // ── 3. SOP 文档段落:用户文本侧的词(标题锚点在 SectionRules)────────
        Add(SecDoc, G("sos"));
        Add(SecOps, G("主机"), G("ssh"));
        Add(SecTiming, G("预约"), G("计划"));
        Add(SecExec, G("用例"), G("性能"));
        Add(SecGenerate, G("生成"));
        Add(SecResource, G("创建"), G("内容"), G("多少"));
        Add(SecZentao, G("需求"), G("bug"));
        Add(SecTerminal, G("脚本"));
        Add(SecSkill, G("注册"), G("安装"));

        // ── 4. 自愈 Agent 的动作文本词(原 _actionKeywords 的左列)──────────
        Add(ActExport, G("导出"), G("下载"));
        Add(ActUpload, G("上传"), G("文件"));
        Add(ActCheck, G("勾选"), G("复选框"), G("单选框"));
        Add(ActAssert, G("断言"));
        Add(ActVerify, G("验证"));
        Add(ActHover, G("悬停"));
        Add(ActProtocol, G("协议"), G("寄存器"), G("线圈"), G("PLC"));

        // ── 5. 工具按意图动态挂载的 24 组(原 ToolRoutingCatalog.Keywords)──
        // ★★★ 2026-12-05：通用执行组从 50 词收到 33 词。删的是"不含执行信息"的词：
        //   客套（帮我/请）、口语填充（查一下/搜一下）、泛动词（优化/对比/统计/计算）、
        //   英文单字（fix/build/run/check/read/write/file/code/test）。
        //   英文单字还是**子串匹配**：file 会命中 profile、code 会命中 encode、test 会命中 latest。
        //   判据：词本身能指示"要动手"或"动什么"；不满足就不该把 20 个执行工具挂上去。
        //   "分析/检查"刻意保留 —— 它们常与实体词同现（"分析日志"），单独删收益小、误伤面大。
        Add(RouteGeneral,
            G("生成"), G("分析"), G("检查"), G("修复"), G("创建"), G("新建"),
            G("实现"), G("测试"), G("修改"), G("处理"), G("查看"), G("读取"),
            G("文件"), G("代码"), G("项目"), G("日志"), G("路径"), G("脚本"), G("命令"), G("保存"),
            G("打开"), G("定位"), G("排查"), G("重构"), G("编译"), G("构建"), G("验证"),
            // ★★★ 2026-12-05：补**实体词**（排障场景）。删掉客套/英文单字后，"这个 bug 怎么修"
            //   "报错了帮我看下"这类请求不再命中通用执行组，而它们明确指向"运行出了问题、要动手查"，
            //   既不是客套也不是泛动词。
            //   ★ 刻意**不加**"错误/失败/问题"：太泛 —— "这个错误是什么意思""我有个问题"是咨询，
            //     加了等于把刚删掉的误命中原样装回来。要覆盖它们，用"报错/异常"这种明确指向故障的词。
            G("bug"), G("报错"), G("异常"), G("崩溃"), G("堆栈"), G("traceback"), G("exception"),
            G("搜索"), G("查找"),
            G("rg "), G("ripgrep"));
        Add(RouteFileRead,
            G("读文件"), G("读一下"), G("列目录"), G("文件内容"), G("读配置"), G("看源码"),
            // ★ 2026-12-08：覆盖门禁挂在文件读组（它只读需求文档与用例，不改任何东西）
            G("覆盖率"), G("需求覆盖"), G("覆盖门禁"), G("coverage"),
            G("关联需求"), G("requirementids"), G("用例关联"),
            G("对账"), G("junit"), G("执行记录"), G("分诊"), G("报告审计"), G("缺陷卡"),
            G("周期"), G("状态汇总"), G("status.md"),
            G("cat "), G("readfile"),
            // ★★★ 2026-11-17:文件/内容搜索的词以前一个都没有 ⇒ 用户说"帮我搜索024系统构成.md"
            //   只命中联网搜索组,SearchFiles 压根不进挂载集,模型只能用 run_shell 全盘递归(实测 9 次).
            //   裸"搜索"刻意与 RouteWebSearch 重叠:两条都是只读,都便宜,宁可多挂一组,
            //   也不要出现"想找文件却只有一个网页搜索工具".
            G("搜索"), G("查找"), G("搜一下"), G("搜文件"), G("找文件"), G("搜代码"),
            G("grep"), G("find "), G("文件名"),
            // ★ 2026-11-17:工作区外读取(绝对路径 + 审批)
            G("工作区外"), G("外部文件"), G("读桌面"), G("绝对路径"), G("桌面", "文件"),
            G("检索", "文档"), G("文档库"), G("查文档"), G("searchdocs"));
        Add(RouteFileWrite,
            G("写文件"), G("创建文件"), G("保存为"), G("生成文件"), G("输出到文件"),
            G("另存"), G("writejsonfile"),
            // ★ 2026-12-08（A1）：**改文件**的说法。改已有文件走 EditFile，
            //   而"改一下/替换/改成"这类词此前一条都不在词表里 —— 它们会落到通用执行组，
            //   于是模型手里只有 CreateFile（整文件覆盖），只能重写整篇。
            //   ★ 只收"指向文件/文本"的组合，不收裸"改成"（"把颜色改成红色"是别的事）。
            G("修改文件"), G("编辑文件"), G("改文件"), G("替换"), G("editfile"),
            G("这段改成"), G("把这段"), G("改成这样"),
            // ★ 2026-12-08（G9）：文件历史的说法。用户说"改坏了/退回去/恢复一下"时，
            //   要的是 RestoreFileVersion —— 它挂在这一组，词也必须落在这里，
            //   否则最需要它的那一轮恰好不命中（和 ListLogs 同一类问题）。
            G("改坏"), G("退回"), G("回退"), G("恢复"), G("还原"),
            // ★ 2026-12-08 强化：会话级批量回退的说法
            G("这次改的"), G("本次会话"), G("全部退回"), G("都退回去"), G("会话回退"),
            G("历史版本"), G("上一个版本"), G("撤销修改"));
        Add(RouteCommand,
            // ★ 2026-12-06：从通用执行组移过来 —— "帮我执行/运行一下"要的是命令执行，
            //   而通用执行组已经不再挂 RunShellCommand 等（它们归这里）。
            G("执行"), G("运行"),
            G("终端"), G("shell"), G("powershell"), G("cmd"), G("python"), G("npm "), G("git "),
            G("命令行"), G("跑一下"), G("执行脚本"), G("run_shell"), G("runshellcommand"));
        Add(RouteWebSearch,
            G("联网"), G("上网"), G("搜索"), G("查资料"), G("新闻"), G("最新"), G("实时"),
            G("网址"), G("链接"), G("websearch"), G("readurl"), G("http://"), G("https://"));
        Add(RouteBrowser,
            G("浏览器"), G("网页"), G("页面"), G("截图"), G("点击"), G("输入框"), G("表单"),
            G("渲染"), G("登录态"), G("browser"), G("screenshot"), G("playwright"));
        Add(RouteGitHub,
            G("github"), G("仓库"), G("榜单"), G("trending"), G("star"), G("开源项目"), G("热门项目"));
        Add(RouteSubAgent,
            G("子代理"), G("子agent"), G("子智能体"), G("委派"), G("分派"), G("派给"),
            G("多智能体"), G("并行处理"), G("subagent"), G("runsubagent"));
        // ★ 2026-12-11：零上下文评审。词表刻意收窄——"看看/检查"太泛，会把评审工具挂到
        //   每一次普通排查上；只认真在要求"换个角度看这版改动"的说法。
        Add(RouteReview,
            G("评审"), G("复核"), G("代码审查"), G("挑毛病"), G("找问题"), G("review"),
            G("这么改"), G("有没有问题"));
        Add(RoutePlan,
            G("计划模式"), G("先出计划"), G("待办"), G("todo"), G("分步"), G("列步骤"), G("别动手"));
        Add(RouteGoal,
            G("目标预算"), G("轮次预算"), G("goalbegin"), G("goalstatus"), G("goalcomplete"));
        Add(RouteMemory,
            G("记住"), G("记忆"), G("长期偏好"), G("memory.md"), G("workingmemory"));
        // ★ 2026-12-05：企业微信域。这 4 个工具原先不在任何组里，被"目录未收录 ⇒ 每轮常挂"
        //   兜底挂上（隐性常驻）。单独成组后只在真的问组织架构/通讯录时才进挂载集。
        Add(RouteWeCom,
            G("企业微信"), G("企微"), G("组织架构"), G("部门"), G("通讯录"),
            G("同事"), G("wecom"));
        Add(RoutePerformance,
            G("性能"), G("压测"), G("并发"), G("负载"), G("jmeter"), G("吞吐量"));
        Add(RouteTestRun,
            G("执行用例"), G("跑用例"), G("测试用例执行"), G("停止测试"), G("执行状态"),
            // ★ 2026-11-19：用户问"测试进度如何"时也得挂上 GetExecutionStatus，
            //   否则最常问的那句话恰好没工具可答（运行中由 StickyTools 兜住，空闲时靠这里）
            G("测试进度"), G("执行到哪"), G("跑到哪"), G("测试状态"), G("进度如何"),
            G("runselectedtestcases"));
        Add(RouteSchedule,
            G("定时"), G("预约"), G("计划任务"), G("schedule"), G("cron"), G("每天几点"),
            // 2026-11-19：算触发点要先知道"现在几点"，顺带覆盖"今天几号"这类问句
            G("现在几点"), G("当前时间"), G("今天几号"), G("日期"),
            // 用户的口语形态："定个明天九点的任务""每天早上跑一次"
            G("定个"), G("每天"), G("每周"), G("提醒", "任务"));
        Add(RouteSkill,
            G("技能"), G("安装技能"), G("卸载技能"), G("技能库"), G("注册技能"),
            G("skill"), G("installskill"));
        Add(RouteTerminal,
            G("ssh"), G("远程主机"), G("连接主机"), G("connecthost"), G("terminal"),
            // 2026-11-19：新增主机 / 加入监控 —— 用户不会说"ssh"才会说这两句
            G("新增主机"), G("添加主机"), G("加一台主机"), G("运维主机"),
            G("加入监控"), G("纳入监控"), G("监控这台"), G("node", "exporter"), G("prometheus"));
        Add(RouteMcp,
            G("mcp"), G("mcp服务器"), G("listmcpservers"));
        Add(RouteView,
            G("切换视图"), G("切换面板"), G("switchview"), G("setpanelstatus"));
        Add(RouteMindMap,
            G("思维导图"), G("脑图"), G("mindmap"), G("generatetestplanmindmap"));
        Add(RouteWebAutomation,
            G("smartclick"), G("quicknavigate"), G("smartassert"), G("网页自动化流程"));

        // 包部署：用户不会说工具名，只会说"传包/发包/装到上位机/从 ftp 拿包"
        Add(RouteDeploy,
            G("部署"), G("装包"), G("安装包"), G("发包"), G("传包"), G("升级包"), G("升包"),
            G("上位机"), G("下位机"), G("采集端"), G("发布端"),
            G("install.sh"), G("install.env"), G("sftp"), G("ftp"),
            G("hostdeployfromftp"), G("hostpackagelist"));

        // ── 6. 测试模式专有能力(2026-11-15 补收录,原先一律常挂)──────────
        // 全部用 AND 组或完整短语:只有"真的要做这件事"才挂,普通问答/普通文件任务不挂.
        Add(RouteGenerate,
            G("生成", "测试用例"), G("生成", "用例"), G("生成", "测试方案"), G("生成", "测试计划"),
            G("生成", "测试报告"), G("生成", "报告"), G("生成", "冒烟"), G("生成", "场景"),
            G("生成", "测试流程"), G("生成", "接口测试"), G("生成", "测试脚本"),
            G("出一份", "用例"), G("设计", "用例"), G("批量生成"),
            G("测试用例设计"), G("冒烟测试"), G("测试资产"));
        Add(RouteStepControl,
            G("步进"), G("单步"), G("下一步"), G("当前步骤"), G("执行模式"),
            G("强制通过"), G("强制放行"), G("放行", "步骤"), G("跳过", "步骤"), G("跳过", "用例"),
            G("暂停", "测试"), G("继续", "测试"), G("恢复", "执行"), G("中止", "用例"),
            G("停止所有测试"), G("停止全部测试"), G("注入", "上下文"), G("重定向", "步骤"),
            G("逐步观察"), G("用例执行状态"));
        Add(RouteBrowserCoDrive,
            G("点击"), G("点一下"), G("单击"), G("点右上角"), G("按钮"), G("浏览器"), G("网页"),
            G("页面"), G("输入框"), G("填写"), G("截图"), G("协同"), G("当前页"),
            G("browsersnapshot"), G("browserclick"));
        Add(RouteSos,
            G("sos"), G("版本库"), G("签入"), G("检出"), G("sourcesafe"), G("source", "safe"),
            G("需求文档"), G("设计文档"), G("文档库"));
        // ★ 2026-11-20：知识库/RAG 入库。刻意与 RouteSos 的"文档库"分开 ——
        //   前者是本机向量库，后者是服务器版本库，挂错的组等于给错工具。
        Add(RouteKnowledgeBase,
            G("知识库"), G("rag"), G("向量库"), G("向量检索"), G("重建索引"), G("建索引"),
            G("文档", "入库"), G("文档", "索引"), G("知识", "技能"), G("知识型技能"),
            G("检索", "文档"), G("收进", "知识"),
            // ★ 2026-11-28：服务端 HTTP 直连（用户说的是证据链/引用核对，不一定提"知识库"）
            G("kb"), G("证据链"), G("citation"), G("引用", "核对"), G("数字", "核对"));
        Add(RouteBusinessScanner,
            G("awvs"), G("acunetix"), G("appscan"), G("应用扫描"), G("网站扫描"), G("web扫描"));
        Add(RouteSecurityScan,
            G("安全扫描"), G("漏洞扫描"), G("起扫"), G("扫描进度"), G("扫描报告"),
            G("gvm"), G("openvas"), G("扫描", "进度"), G("扫描", "报告"),
            G("安全", "报告"), G("漏洞", "分析"), G("分析", "扫描"), G("合并", "报告"),
            G("连接", "扫描器"), G("扫描", "状态"), G("渗透"),
            G("nmap"), G("nuclei"), G("端口扫描"), G("综合报告"), G("汇总报告"));
        Add(RouteResourceSelect,
            G("选择", "资源"), G("列出", "可用资源"), G("可用资源"), G("选用例"),
            G("选", "需求文档"), G("选", "设计文档"), G("当前", "上下文"), G("上下文状态"),
            G("资源选择"), G("选中", "文档"), G("选择的资源"), G("当前选中"));

        // ── 7. 委派路由词(2026-11-15 P1):精准领域词,不参与工具挂载 ──────
        //   自控工程 vs 电气出图分开:前者交 control-engineer(PLC / IO / 位号逻辑),
        //   后者交 electrical-drafting(要出图文件与渲染校验).两个词集不重叠,
        //   主 Agent 才不会在"画一张原理图"和"写一段梯形图"之间派错人.
        Add(DispatchControl,
            G("PLC"), G("梯形图"), G("寄存器"), G("线圈"), G("IO表"), G("IO 表"),
            G("点位表"), G("位号"), G("自控"), G("控制柜"), G("配电"), G("联锁"));
        Add(DispatchDrafting,
            G("原理图"), G("接线图"), G("出图"), G("绘图"), G("图纸"),
            G("电气图"), G("eplan"), G("elecproj"), G("mindflow"));

        // ── 8. 文档侧委派词(2026-11-16):requirements-analyst / architecture-reader ──
        //   需求分析 vs 架构阅读分开:前者回答"要做什么,验收是什么",后者回答
        //   "系统是什么样,动了哪里牵连什么".词集刻意不重叠.
        Add(DispatchRequirements,
            G("需求", "分析"), G("需求", "梳理"), G("需求", "评审"), G("需求", "测试点"),
            G("PRD"), G("用户故事"), G("需求文档"), G("需求清单"));
        Add(DispatchArchitecture,
            G("架构"), G("设计文档"), G("设计方案"), G("系统设计"), G("分层"),
            G("接口文档"), G("表结构"), G("部署图"), G("模块", "梳理"));
    }

    /// <summary>一个 AND 组:组内所有词都要命中.</summary>
    private static string[] G(params string[] terms) => terms;

    private static void Add(string intent, params string[][] groups) => _groups[intent] = groups;

    /// <summary>AND 组数组(组间 OR)——直接喂给 OnDemandContextProvider.TriggerGroups.</summary>
    public static string[][] Groups(string intent)
        => _groups.TryGetValue(intent, out var groups) ? groups : Array.Empty<string[]>();

    /// <summary>拍平成 OR 词表——喂给 WorkflowHints / ToolSetPolicy 等只做 Any 的消费方.</summary>
    public static string[] Flat(string intent)
        => Groups(intent).SelectMany(g => g)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>统一的命中判定:任一 AND 组的全部词都出现.</summary>
    public static bool Matches(string? text, string intent)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return Groups(intent).Any(group => group.All(term =>
            text.Contains(term, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool Has(string intent) => _groups.ContainsKey(intent);

    public static IReadOnlyCollection<string> AllIntents => _groups.Keys;

    /// <summary>供看门人使用:哪些路由组在词库里没有词条(会导致该组永远挂不上).</summary>
    public static string[] MissingRoutingIntents(IEnumerable<string> routingGroupNames)
        => routingGroupNames.Where(g => !Has(g) || Flat(g).Length == 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// SOP 文档段落的标题锚点 → 用户文本意图.
    /// 原 IsSectionRelevant 把这两列硬编码成 9 条 if,标题词同样只在这里定义一次.
    /// </summary>
    public static readonly (string TitleTerm, string Intent)[] SectionRules =
    [
        ("文档", SecDoc), ("运维", SecOps), ("定时", SecTiming),
        ("执行", SecExec), ("生成", SecGenerate), ("资源", SecResource),
        ("禅道", SecZentao), ("终端", SecTerminal), ("技能", SecSkill),
    ];
}
