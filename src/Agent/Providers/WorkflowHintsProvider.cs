using Agent.Tools;
using Agent.Middlewares;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Text;

namespace Agent.Providers;

/// <summary>
/// 根据用户消息意图,动态注入匹配的工作流提示,避免提示词过长.
/// </summary>
public sealed class WorkflowHintsProvider : AIContextProvider
{
    private readonly List<string> _enabledTools;
    private readonly ToolRoutingState? _routing;

    /// <param name="enabledTools">UI 工具白名单;未传 routing 时作为回退判据.</param>
    /// <param name="routing">工具按意图动态挂载的状态(AgentFactory 装配时注入同一个实例).</param>
    public WorkflowHintsProvider(List<string>? enabledTools, ToolRoutingState? routing = null)
    {
        _enabledTools = enabledTools ?? new List<string>();
        _routing = routing;
    }

    // ─── 工作流定义
    // RequiredTools:必须全部存在于 _enabledTools 才推荐此工作流的真实工具名.
    // Keywords:触发词(OR 逻辑,任一命中即匹配)★ 全部取自 IntentLexicon 单一真源.
    // Hint:注入给 LLM 的 SOP 提示(可包含说明性文字,不参与工具名检查).

    private static readonly (string[] Keywords, string[] RequiredTools, string Hint)[] _workflows =
    [
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowDoc),
            RequiredTools: [],
            Hint: "[sos 执行 SOP]: SosGetDatabases → SosGetProject → SosGetFileList → SosGetFile"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowTestRun),
            RequiredTools: ["GetExecutionStatus", "GetAvailableTestCases", "RunSelectedTestCases"],
            Hint: "[测试执行 SOP]: GetExecutionStatus → GetAvailableTestCases → RunSelectedTestCases"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowGenerate),
            RequiredTools: ["ListAvailableResources", "SelectResource", "GetCurrentContextStatus"],
            Hint: "[测试生成 SOP]: ListAvailableResources → SelectResource → GetCurrentContextStatus → GenerateXxx → InspectXxx"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowStep),
            RequiredTools: ["SetExecutionMode", "ProceedToNextStep"],
            Hint: "[SOP]: SetExecutionMode(stepByStep=true) → [引擎在每步前停顿] → ProceedToNextStep"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowRead),
            RequiredTools: ["ListDirectory", "ReadFile","OpenResource"],
            // ★★★ 2026-11-17:实测事故——"帮我搜一下 xxx" 时模型用 run_shell 做
            //   `Get-ChildItem -Recurse`(单次 4~16 秒,6 万字符输出,连做 9 次),会话一直不结束.
            //   工具本身没问题是**优先顺序**没写:搜索要用 SearchFiles(ripgrep),
            //   ★ 2026-11-17 定版:它是常驻内置工具,同步返回,不需要勾选也不需要后台.
            Hint: "[工作区资源读取 SOP]: 找文件/找内容先 SearchFiles(pattern, glob)（ripgrep，常驻可用、同步返回）"
                + "→ 盘点用 SummarizeTree"
                + " → 需要逐项时 ListDirectory(物理名映射) → ReadFile"
                + " | 如需在面板打开则用 OpenResource(需在 ExplorerPanel 视图)"
                + " | **不要用 run_shell 的 Get-ChildItem -Recurse 搜文件**（慢、输出巨大、会占住整轮）"
        ),
        (
            // ★★★ 2026-11-17:用户说"报错 / 异常 / 为什么失败 / 好慢"时，先把日志指给它。
            //   不给这条 SOP 时它的第一反应是 run_shell 翻 bin 目录（在工作区外，要审批），
            //   或者干脆回一句"我看不到日志"。ListLogs 负责发现，ReadFile 的 logs 别名负责读尾部。
            Keywords: IntentLexicon.Flat(IntentLexicon.CtxLogs),
            RequiredTools: ["ListLogs", "ReadFile"],
            Hint: "[运行日志排查 SOP]: 先 ListLogs() 看有哪些日志 → 再 "
                + "ReadFile(category=\"logs\", path=\"<子目录>/<文件名>\", tail=120) 只读尾部。"
                + " 常用: TestStudio.log(主日志) / ToolCallLogs/<日期>.log(每次工具调用与耗时) / "
                + "sessions/<id>.messages.jsonl(这轮对话的真源，含工具错误原文) / Stuck(卡住检测)。"
                + " 不要用 run_shell 去翻 bin 目录（在工作区外，要审批）"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowWrite),
            RequiredTools: ["ListDirectory", "CreateFile","OpenResource"],
            Hint: "[工作区资源写入 SOP]: CreateFile(目录) | 如需打开则用 OpenResource(需在 ExplorerPanel 视图)"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowTerminal),
            RequiredTools: ["RunInTerminal"],
            Hint: "[终端执行 SOP]: （TestScripts目录）python test.py | （切换目录）cd 产品根目录\\目录 && python test.py"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowRemote),
            RequiredTools: ["ConnectHost","SendTerminalCommand"],
            // ★★★ 2026-11-17 定版：一次性命令用 RemoteHostExec（SSH.NET，拿得到 exit code，
            //   且会把命令与输出**镜像进内置终端面板**，用户照样看得见）；
            //   交互式 / 多步有状态（cd、source、top、安装向导）才用终端会话。
            Hint: "[主机运维 SOP]: 先 RemoteHostList 认主机（**host 参数用「名称」**——外发内容里的 IP 会被脱敏成 [IP_1]）→ 一次性命令用 "
                + "RemoteHostExec(host, command)（结构化 exit/stdout/stderr，会镜像到终端面板，每次审批）；"
                + "传文件用 RemoteHostCopy；交互式或多步有状态才 ConnectHost(\"<名称>\") → SendTerminalCommand"
                + " | (本地执行) RunShellCommand"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowPerformance),
            RequiredTools: ["GetExecutionStatus", "RunPerformanceTest"],
            Hint: "[性能测试 SOP]: GetExecutionStatus → RunPerformanceTest"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowExtension),
            RequiredTools: ["RunInTerminal", "RegisterMcpServer"],
            Hint: "[工具扩展 SOP]: RunInTerminal(安装依赖) → RegisterMcpServer(注册配置)"
        ),
        (
            Keywords: IntentLexicon.Flat(IntentLexicon.FlowZentao),
            RequiredTools: [],   // 无需检查工具,禅道通过 MCP 动态加载
            Hint: "[禅道 SOP]: post_stories 参数 → {title, spec, category, pri(数字), product(产品ID)}"
        ),
    ];

    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        // 提取用户文本(复用 OnDemandContextProvider 的逻辑)
        var userText = ExtractUserText(context);
        if (string.IsNullOrWhiteSpace(userText))
            return ValueTask.FromResult(new AIContext());

        // ★★ 2026-11-14:SOP 里点名的工具必须是**本轮真的挂载**的工具.
        //   旧判据是 UI 白名单 effectiveFilter(全量清单).工具按意图动态挂载后,
        //   白名单说"可用"但请求里根本没带这个函数 ⇒ 注入的 SOP 会教模型调一个
        //   不存在的工具,白跑一轮甚至放弃任务.现在与 ToolRouting 同源.
        //   ★ 附带修好一个既有缺陷:AgentFactory 未设置工具过滤时 effectiveFilter 是 null,
        //     本类构造函数把它退化成空列表 ⇒ 9/11 条带 RequiredTools 的工作流 SOP
        //     **从来没注入过**(关键词门禁半瘫).改用挂载集后它们恢复按意图注入,
        //     但只有在"所需工具本轮确实挂载"时才注入,不会教模型调不存在的函数.
        //     单条 SOP 只有几十字,且按需命中;不想恢复的话在 AgentFactory 去掉第二个构造参数.
        //   ★ 没有 routing(子 Agent 等独立装配路径)时退回旧白名单判据.
        IReadOnlySet<string> mounted = _routing?.MountedNamesFor(userText)
            ?? new HashSet<string>(_enabledTools, StringComparer.OrdinalIgnoreCase);

        var hits = _workflows
            .Where(w => IsWorkflowAvailable(userText, w.Keywords, w.RequiredTools, mounted))
            .Select(w => w.Hint)
            .ToList();

        if (hits.Count == 0)
            return ValueTask.FromResult(new AIContext());

        var instruction = hits.Count == 1
            ? hits[0]
            : string.Join("\n", hits);

        return ValueTask.FromResult(new AIContext { Instructions = instruction });
    }

    /// <summary>纯函数:关键词命中 AND(无需工具 OR 所需工具本轮全部挂载).抽出来便于单测钉住.</summary>
    internal static bool IsWorkflowAvailable(
        string userText, string[] keywords, string[] requiredTools, IReadOnlySet<string> mounted)
        => keywords.Any(k => userText.Contains(k, StringComparison.OrdinalIgnoreCase))
           && (requiredTools.Length == 0 || requiredTools.All(t => mounted.Contains(t)));

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;

    // ─── 复用 OnDemandContextProvider 的文本提取逻辑(静态版本)─────────
    private static string ExtractUserText(InvokingContext ctx)
    {
        var messages = ctx.AIContext.Messages.ToList();
        if (messages is null) return string.Empty;

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var msg = messages[i];
            if (msg.Role != ChatRole.User) continue;

            bool hasFunctionContent =
                msg.Contents.OfType<FunctionCallContent>().Any() ||
                msg.Contents.OfType<FunctionResultContent>().Any();
            if (hasFunctionContent) continue;

            var text = string.Concat(
                msg.Contents.OfType<TextContent>().Select(t => t.Text ?? ""));

            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }
        return string.Empty;
    }
}
