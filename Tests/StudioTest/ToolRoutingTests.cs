using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Agent.Middlewares;
using Agent.Tools;
using ChatModule.ViewModels;
using Core.Enums;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「工具按意图动态挂载」的看门人（2026-11-14）。
///
/// 背景：一次对话首轮输入 9000+ token，最大头是 41 个工具 schema 每轮全量重发；
/// 且 PromptContextProvider 还把同一批工具名在 Instructions 里复述了一遍（重复付费）。
/// 现在改成「常驻核心 + 命中意图组」，并用 RequestTools 作唯一兜底出口。
///
/// 这里钉住三件最容易回潮的事：① 静态名单不许再回 Instructions；
/// ② 任何工具都不得被悄悄弄丢（未收录 / 激活 / RequestTools 常驻）；③ 中间件顺序。
/// </summary>
public class ToolRoutingTests
{
    // 线上实录：ToolLoggingMiddleware 报的 41 个工具（2026-11-14 20:57）
    private static readonly string[] RealToolNames =
    [
        "GetActiveToolsList", "ReadFile", "ListDirectory", "WebSearch", "ReadUrl",
        "GitHubTopRepos", "GitHubNewHotRepos", "GitHubTrendingRepos", "OpenResource",
        "BrowserOpen", "BrowserScreenshot", "BrowserClick", "BrowserType", "BrowserGetText",
        "BrowserClose", "BrowserEval", "RunPythonSandbox", "CreateFile", "RunShellCommand",
        "RunScript", "run_shell", "RequestTools", "EnterPlanMode", "ExitPlanMode",
        "ReadWorkingMemory", "AppendWorkingMemory", "UpdateWorkingMemory", "TodoRead", "TodoWrite",
        "GoalBegin", "GoalStatus", "GoalComplete", "GoalBlocked", "AskUser", "ReadWorkspace",
        "PostWorkspace", "ListSubAgents", "RunSubAgent", "StartSubAgent", "CheckSubAgent",
        "CancelSubAgent"
    ];

    // 实录的 41 个 + 目录里其它模式会挂的工具（ListSkills / ScheduleTask / Browser* …）
    private static List<AITool> MakeAllTools() => RealToolNames
        .Concat(ToolRoutingCatalog.AllKnownNames())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(n => (AITool)AIFunctionFactory.Create((string x) => x, n, n + " 的说明")).ToList();

    private static ToolRoutingState State(out List<AITool> all)
    {
        all = MakeAllTools();
        var s = new ToolRoutingState { Enabled = true };
        s.SetAllTools(all);
        return s;
    }

    private static string[] Names(IEnumerable<AITool> tools)
        => tools.OfType<AIFunction>().Select(f => f.Name).ToArray();

    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    // ── 条件常驻（2026-12-05）────────────────────────────────────────────

    /// <summary>
    /// 条件常驻：状态说"有"才挂，状态说"没有"就不挂；入口工具必须常驻。
    /// 实测背景：常驻 32 个时工具 schema 占每轮输入 27%（3,540 token），移出 7 个后 2,698。
    /// </summary>
    [Fact]
    public void ConditionalTools_MountOnlyWhenStateSaysSo()
    {
        var s = State(out _);
        s.ConditionalTools = () => Array.Empty<string>();

        var none = Names(s.Select("今天几号"));
        none.Should().NotContain("GoalStatus", "没有目标时不该挂 Goal 组（它已不在 AlwaysOn 里）");
        none.Should().NotContain("TaskUpdate", "没有未完成任务时不该挂 Task 组");
        none.Should().Contain("GoalBegin", "入口必须常驻，否则模型不知道有这个能力");

        s.ConditionalTools = () => ToolRoutingCatalog.ConditionalNames(["goal", "notes"]);
        var withState = Names(s.Select("今天几号"));
        withState.Should().Contain(new[]
        {
            "GoalStatus", "GoalComplete", "GoalBlocked", "ReadContextNote", "SearchContextNotes",
        });
        withState.Should().NotContain("TaskUpdate", "没激活 task 条件就不该挂");
    }

    /// <summary>
    /// 常驻集要有**总量约束**：这次改动的根因不是"某个工具不该常驻"，
    /// 而是"每加一个都有理由、没人算总账"（32 个 → 27% 输入）。
    /// 上限钉在这里，新增常驻必须显式改这个数字并在评审里解释。
    /// </summary>
    [Fact]
    public void AlwaysOn_HasBudgetCeiling()
    {
        var alwaysOn = new HashSet<string>(ToolRoutingCatalog.AlwaysOn, StringComparer.OrdinalIgnoreCase);

        foreach (var names in ToolRoutingCatalog.ConditionalGroups.Values)
            foreach (var name in names)
                alwaysOn.Should().NotContain(name,
                    "条件常驻不能再出现在 AlwaysOn 里（否则等于没移出，白占每轮预算）");

        ToolRoutingCatalog.AlwaysOn.Should().HaveCountLessThanOrEqualTo(24,
            "常驻集必须有总量上限：32 个时工具 schema 已占每轮输入 27%");
    }

    // ── 意图匹配 / 选择 ──────────────────────────────────────────────────

    [Fact]
    public void ShortQuestion_MountsOnlyCoreTools()
    {
        var s = State(out var all);
        var selected = s.Select("为何一次对话输入9000+？");

        Names(selected).Should().BeEquivalentTo(ToolRoutingCatalog.AlwaysOn);
        selected.Count.Should().BeLessThan(all.Count / 2, "纯问答不该背 41 个工具 schema");
        Names(selected).Should().Contain("RequestTools", "它是意图挂载失手时唯一的自救出口");
    }

    [Fact]
    public void TaskQuestion_MountsWorkset_ButNotBrowserOrGitHub()
    {
        var s = State(out _);
        var selected = Names(s.Select("帮我读一下这个项目的配置文件，然后生成一份说明"));

        selected.Should().Contain(new[] { "ReadFile", "ListDirectory", "CreateFile" });
        // ★ 2026-12-06：WebSearch 不再由通用执行兜底（"搜索"命中 RouteWebSearch 就够了）。
        //   这句话里没有搜索词，挂 WebSearch 属于纯浪费。
        selected.Should().NotContain("WebSearch");
        selected.Should().NotContain("BrowserOpen");
        selected.Should().NotContain("GitHubTopRepos");
        selected.Should().NotContain("RunSubAgent");
    }

    [Theory]
    [InlineData("用浏览器打开这个页面截个图", "BrowserOpen")]
    [InlineData("github 上 star 最多的仓库", "GitHubTopRepos")]
    [InlineData("派个子 agent 并行处理", "RunSubAgent")]
    [InlineData("帮我装一个技能", "ListSkills")]
    [InlineData("配置一个定时任务", "ScheduleTask")]
    public void IntentKeyword_MountsItsGroup(string text, string expectedTool)
    {
        var s = State(out _);
        Names(s.Select(text)).Should().Contain(expectedTool);
    }

    [Fact]
    public void AllRealTools_AreEitherAlwaysOn_OrInSomeGroup()
    {
        // ★ 目录漏收录 ⇒ 该工具永远不会被挂载（除非正好走「未收录常挂」兜底），
        //   但更怕的是以后有人把它写进某个意图组却忘了关键词。这里锁住覆盖。
        var known = ToolRoutingCatalog.AllKnownNames();
        RealToolNames.Should().OnlyContain(n => known.Contains(n),
            "41 个真实工具必须都在目录里，否则路由行为不可预测");
    }

    /// <summary>
    /// ★★ 2026-11-15 报障的真因：测试模式默认清单里 32 个工具没进路由目录，
    /// 于是命中「目录不认识一律常挂」兜底 —— 跟用户问什么无关，每轮全量发 schema。
    /// 这里用模式默认清单（代码真源）反查目录，以后新增内置工具不归组就会直接红。
    /// </summary>
    [Fact]
    public void EveryModeDefaultTool_IsInRoutingCatalog_SoNoneIsPermanentlyMounted()
    {
        var known = ToolRoutingCatalog.AllKnownNames();
        var alwaysOn = new HashSet<string>(ToolRoutingCatalog.AlwaysOn, StringComparer.OrdinalIgnoreCase);

        foreach (var mode in ChatModeCatalog.All)
        {
            var defaults = ChatModeCatalog.DefaultTools(mode);
            defaults.Should().OnlyContain(n => known.Contains(n),
                $"「{ChatModeCatalog.Name(mode)}」有工具未归组 ⇒ 会走常挂兜底，每轮白付 schema");

            // 归到 AlwaysOn 等于换个地方常挂，一样没省：领域工具必须落在某个意图组里。
            // ★ 2026-12-05：条件常驻（ConditionalGroups）是第三种合法归属 ——
            //   按会话状态挂载，既不是常驻也不是"靠意图命中"，同样不属于兜底常挂。
            defaults.Where(n => !alwaysOn.Contains(n))
                .Should().OnlyContain(n =>
                    ToolRoutingCatalog.Groups.Values.Any(g => g.Contains(n, StringComparer.OrdinalIgnoreCase))
                    || ToolRoutingCatalog.ConditionalGroups.Values.Any(g => g.Contains(n, StringComparer.OrdinalIgnoreCase)),
                    "领域工具必须属于某个意图组或条件常驻组，不能塞进常驻核心，也不能掉进未收录兜底");
        }
    }

    [Fact]
    public void TestModeOnlyTools_AreNotMountedOnAPlainQuestion()
    {
        var s = State(out _);
        var selected = Names(s.Select("为何一次对话输入9000+？"));

        selected.Should().NotContain("GenerateTestCases");
        selected.Should().NotContain("StartSecurityScan");
        selected.Should().NotContain("ProceedToNextStep");
        selected.Should().NotContain("GetCurrentContextStatus");
    }

    [Fact]
    public void EveryGroup_HasKeywords_AndCatalogIsTheRequestToolsSource()
    {
        ToolRoutingCatalog.Groups.Keys.Should().OnlyContain(
            g => ToolRoutingCatalog.Keywords.ContainsKey(g) && ToolRoutingCatalog.Keywords[g].Length > 0,
            "有类别却没关键词 = 该组永远挂不上");

        AgentFactoryTools.DynamicToolCatalog.Should().BeSameAs(ToolRoutingCatalog.Groups,
            "RequestTools 的类别目录与路由目录必须是同一个对象，写两份必然漂移");
    }

    // ── 不丢工具的兜底 ──────────────────────────────────────────────────

    [Fact]
    public void UnknownTools_AreNeverDropped()
    {
        var all = MakeAllTools();
        all.Add(AIFunctionFactory.Create((string x) => x, "FutureMcpTool_XYZ", "未来新增的工具"));
        var s = new ToolRoutingState { Enabled = true };
        s.SetAllTools(all);

        Names(s.Select("为何一次对话输入9000+？")).Should().Contain("FutureMcpTool_XYZ",
            "目录不认识的工具一律常挂，不能因为优化把用户勾的能力摘掉");
    }

    [Fact]
    public void ActivatedTools_StayMountedForTheRestOfTheSession()
    {
        var s = State(out _);
        Names(s.Select("为何一次对话输入9000+？")).Should().NotContain("BrowserOpen");

        s.Activate(new[] { "BrowserOpen", "BrowserScreenshot" });

        Names(s.Select("为何一次对话输入9000+？"))
            .Should().Contain(new[] { "BrowserOpen", "BrowserScreenshot" },
                "RequestTools 加载过的工具本会话必须一直可用");
    }

    [Fact]
    public void Route_KeepsLastUserText_AcrossToolLoop_AndAlwaysKeepsRequestTools()
    {
        var s = State(out var all);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "用浏览器打开页面截图"),
            new(ChatRole.Assistant, "好的"),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "截图完成")]),
        };
        var options = new ChatOptions { Tools = all.ToList() };

        s.Route(messages, options);

        Names(options.Tools!).Should().Contain("BrowserOpen",
            "工具循环里最后一条是 Tool 角色，不能拿它去判意图导致突然换组");
        Names(options.Tools!).Should().Contain("RequestTools");
        options.Tools!.Count.Should().BeLessThan(all.Count);
    }

    [Fact]
    public void DisabledState_LeavesToolsUntouched()
    {
        var s = State(out var all);
        s.Enabled = false;
        var options = new ChatOptions { Tools = all.ToList() };

        s.Route(new List<ChatMessage> { new(ChatRole.User, "为何一次对话输入9000+？") }, options);

        options.Tools!.Count.Should().Be(all.Count, "logs/tool-routing.txt 写 off 必须秒回旧行为");
    }

    // ── 真跑中间件链：验证「路由在最外层」这一装配假设 ────────────────────

    private sealed class RecordingClient : IChatClient
    {
        public int SeenToolCount = -1;
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            SeenToolCount = options?.Tools?.Count ?? -1;
            return Task.FromResult(new ChatResponse([]));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            SeenToolCount = options?.Tools?.Count ?? -1;
            return Async();
            static async IAsyncEnumerable<ChatResponseUpdate> Async()
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task MiddlewareChain_RoutingIsOutermost_SoUsageSeesTheRealCount()
    {
        var s = State(out var all);
        var inner = new RecordingClient();

        // 第二层「探针」模拟 UsageMiddleware.DescribeRequestShape：读 options.Tools.Count
        int seenByProbe = -1;
        Func<IEnumerable<ChatMessage>, ChatOptions?, IChatClient, CancellationToken, Task<ChatResponse>> probe =
            (m, o, c, ct) => { seenByProbe = o?.Tools?.Count ?? -1; return c.GetResponseAsync(m, o, ct); };
        Func<IEnumerable<ChatMessage>, ChatOptions?, IChatClient, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> probeStream =
            (m, o, c, ct) => c.GetStreamingResponseAsync(m, o, ct);

        var client = inner.AsBuilder()
            .Use(ToolRouting.NonStreaming(s), ToolRouting.Streaming(s))
            .Use(probe, probeStream)
            .Build();

        var options = new ChatOptions { Tools = all.ToList() };
        await client.GetResponseAsync(
            new List<ChatMessage> { new(ChatRole.User, "为何一次对话输入9000+？") }, options,
            TestContext.Current.CancellationToken);

        seenByProbe.Should().Be(s.LastMountedCount, "路由必须在 Usage / ToolLogging 之前执行，否则日志还是 41");
        inner.SeenToolCount.Should().Be(s.LastMountedCount);
        s.LastMountedCount.Should().BeLessThan(all.Count);
    }

    // ── 静态契约：防回潮 ────────────────────────────────────────────────

    [Fact]
    public void StaticContract_PromptContextProvider_MustNotRepeatToolNames()
    {
        var code = CodeOnly("src/Agent/Providers/PromptContextProvider.cs");

        code.Should().NotContain("允许使用的工具",
            "工具名清单与 ChatOptions.Tools 重复付费，且动态挂载后会诱导调用未挂载的工具");
        code.Should().NotContain("string.Join(\", \", _enabledTools)",
            "_enabledTools 只能给段落清洗用，绝不能进 Instructions");
        code.Should().Contain("RequestTools", "删掉名单后必须留按需加载的指引");
    }

    [Fact]
    public void StaticContract_FactoryRegistersRoutingBeforeToolLogging()
    {
        // ★ 2026-11-19：链已收敛到 BuildClientChain（`ClientChainFeature`），
        //   旧断言还在 CreateChatAgent 方法体里找 `ToolRouting.NonStreaming` ——
        //   装配点搬走之后它恒为 -1。这是**测试没跟上重构**，不是实现坏了。
        //   新契约：**链的构造处**决定顺序，**装配处**决定是否启用并把 state 传进去。
        var code = CodeOnly("src/Agent/Services/AgentFactory.cs");

        int chainStart = code.IndexOf("private static IChatClient BuildClientChain(", StringComparison.Ordinal);
        chainStart.Should().BeGreaterThan(-1, "链必须收敛在一个构造点，否则四条链会各自漂移");

        int chainEnd = code.IndexOf("public async Task InitializeAsync()", chainStart, StringComparison.Ordinal);
        var chain = chainEnd > chainStart ? code[chainStart..chainEnd] : code[chainStart..];

        int routing = chain.IndexOf("ToolRouting.NonStreaming(routing)", StringComparison.Ordinal);
        int logging = chain.IndexOf("AgentMiddlewares.ToolLoggingMiddleware", StringComparison.Ordinal);

        routing.Should().BeGreaterThan(-1, "路由中间件必须真的挂进 chatClient");
        logging.Should().BeGreaterThan(routing, "ToolLogging / Usage 必须看到路由后的工具数");

        // 装配处：显式启用该层，并把同一个 state 传进链
        int bodyStart = code.IndexOf("public IAgentService CreateChatAgent(", StringComparison.Ordinal);
        bodyStart.Should().BeGreaterThan(-1);
        int bodyEnd = code.IndexOf("    public IAgentService Create", bodyStart + 10, StringComparison.Ordinal);
        var body = bodyEnd > bodyStart ? code[bodyStart..bodyEnd] : code[bodyStart..];

        body.Should().Contain("ClientChainFeature.ToolRouting", "聊天链必须显式启用工具路由");
        body.Should().Contain("toolRouting", "状态实例必须传进链，否则中间件拿不到 _allTools");

        code.Should().Contain("toolRouting.SetAllTools(tools)", "工具表必须在 tools 定稿后注入");
        code.Should().Contain("toolRouting.Activate", "RequestTools 的加载结果必须回报路由器");
    }

    [Fact]
    public void StaticContract_RequestTools_InvokesActivationCallback()
    {
        var code = CodeOnly("src/Agent/Tools/AgentFactoryTools.cs");
        code.Should().Contain("onActivated?.Invoke(",
            "不回报加载结果 ⇒ 下一轮请求又把刚加载的工具摘掉");
        code.Should().Contain("DynamicToolCatalog = ToolRoutingCatalog.Groups");
    }
}
