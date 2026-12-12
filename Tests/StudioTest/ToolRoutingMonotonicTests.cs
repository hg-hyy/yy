// ─────────────────────────────────────────────────────────────────────────────
// ToolRoutingMonotonicTests —— 工具清单单调化（2026-11-15）
//
// 背景（移植 pi 的"工具清单永不变化"思路）：前缀缓存是 token 账本里最大的一笔。
// 旧路由按"本轮意图命中的组"取工具，用户换个话题就摘掉上一轮的组 ⇒ tools 数组一变，
// 整段前缀缓存作废，每轮按全价重算输入（工具 schema 动辄数千 token）。
//
// 这里钉住三件事：挂过的不会被摘 / 顺序按装配序只追加 / 关掉开关能退回旧行为。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

public class ToolRoutingMonotonicTests
{
    private static AIFunction Fn(string name) => AIFunctionFactory.Create(() => "ok", name);

    /// <summary>按固定顺序装配：性能组工具在前，搜索组在后（顺序即"装配序"）。</summary>
    private static ToolRoutingState NewState(bool monotonic = true)
    {
        var state = new ToolRoutingState { Enabled = true, Monotonic = monotonic };
        state.SetAllTools([Fn("RunPerformanceTest"), Fn("WebSearch"), Fn("ReadUrl"), Fn("ReadFile")]);
        return state;
    }

    private static ChatOptions Options(ToolRoutingState state)
        => new() { Tools = [Fn("RunPerformanceTest"), Fn("WebSearch"), Fn("ReadUrl"), Fn("ReadFile")] };

    private static void Route(ToolRoutingState state, string userText, ChatOptions options)
        => state.Route([new ChatMessage(ChatRole.User, userText)], options);

    private static string[] Names(ChatOptions options)
        => options.Tools!.Select(t => t.Name).ToArray();

    /// <summary>
    /// TTL（2026-12-06）：单调挂载只增不减时，一次"扫一下漏洞"会让后面每一轮都背着
    /// 18 份安全工具 schema。现在超过 N 轮没被再选中就摘掉。
    /// </summary>
    [Fact]
    public void MountedTools_ExpireAfterTtlRounds()
    {
        var state = new ToolRoutingState { Enabled = true, Monotonic = true, MountTtlRounds = 2 };
        state.SetAllTools([Fn("RunPerformanceTest"), Fn("WebSearch"), Fn("ReadUrl"), Fn("ReadFile")]);

        var opts = Options(state);
        Route(state, "跑个性能测试", opts);
        Names(opts).Should().Contain("RunPerformanceTest", "命中性能组，先挂上");

        // 连续无关轮次：TTL=2 意味着"最近 2 轮内被选中过才留"，
        // 第 1 次命中后要再过 4 轮才会掉出窗口（边界是 value == floor 时仍算命中）。
        for (int i = 0; i < 5; i++) Route(state, "1加1等于几", opts);

        Names(opts).Should().NotContain("RunPerformanceTest",
            "超过 TTL 轮数没再被选中，就不该继续随手携带");
    }

    /// <summary>RequestTools 显式加载的工具不受 TTL 约束 —— 那是用户明确要的。</summary>
    [Fact]
    public void ActivatedTools_SurviveTtl()
    {
        var state = new ToolRoutingState { Enabled = true, Monotonic = true, MountTtlRounds = 1 };
        state.SetAllTools([Fn("RunPerformanceTest"), Fn("WebSearch"), Fn("ReadUrl"), Fn("ReadFile")]);
        state.Activate(["ReadFile"]);

        var opts = Options(state);
        for (int i = 0; i < 5; i++) Route(state, "1加1等于几", opts);

        Names(opts).Should().Contain("ReadFile", "显式加载的工具不能因为 TTL 被摘掉");
    }

    [Fact]
    public void ToolMountedOnce_StaysMounted_OnLaterUnrelatedTurn()
    {
        var state = NewState();

        var first = Options(state);
        Route(state, "RunPerformanceTest", first);
        Names(first).Should().Contain("RunPerformanceTest", "第一轮命中了性能组");

        var second = Options(state);
        Route(state, "WebSearch", second);

        Names(second).Should().Contain("RunPerformanceTest",
            "换话题不该摘掉已挂载的工具——摘了就等于每轮重算前缀缓存");
        Names(second).Should().Contain("WebSearch", "本轮命中的组当然要挂");
    }

    [Fact]
    public void ToolArray_KeepsAssemblyOrder_SoOnlyAppendsAtTail()
    {
        var state = NewState();

        Route(state, "RunPerformanceTest", Options(state));
        var second = Options(state);
        Route(state, "WebSearch", second);

        // 装配序是 RunPerformanceTest → WebSearch → ReadUrl → ReadFile
        // 单调挂载下请求里的顺序必须严格跟随装配序（否则"尾部追加"的前提就不成立）
        var assemblyOrder = new[] { "RunPerformanceTest", "WebSearch", "ReadUrl", "ReadFile" };
        var positions = Names(second).Select(n => System.Array.IndexOf(assemblyOrder, n)).ToArray();

        positions.Should().NotContain(-1, "不该出现装配集合之外的工具");
        positions.Should().BeInAscendingOrder("顺序一旦重排，前缀缓存同样作废——单调不等于稳定");
    }

    [Fact]
    public void MonotonicOff_RestoresOldBehavior()
    {
        var state = NewState(monotonic: false);

        Route(state, "RunPerformanceTest", Options(state));
        var second = Options(state);
        Route(state, "WebSearch", second);

        Names(second).Should().NotContain("RunPerformanceTest",
            "monotonic=off 必须能退回旧行为（每轮只挂当前意图组），否则出问题没有逃生口");
    }

    [Fact]
    public void MountedSet_IsCapped_ButCurrentRequestIsNeverTrimmed()
    {
        var state = NewState();
        state.MaxMounted = 8;

        // 反复挂载不同组，把累计集合推过上限
        foreach (var text in new[] { "RunPerformanceTest", "WebSearch", "ReadFile", "RunPerformanceTest", "WebSearch" })
            Route(state, text, Options(state));

        state.MountedCount.Should().BeLessThanOrEqualTo(state.MaxMounted,
            "累计挂载必须有上限，否则会话越长每个请求越贵");

        var current = Options(state);
        Route(state, "WebSearch", current);
        Names(current).Should().Contain("WebSearch",
            "清理只能摘掉本轮没选中的工具——动本轮请求等于当场制造一次缓存失效");
    }

    [Fact]
    public void ZeroOnlyTools_AreAlwaysMounted()
    {
        // 目录没收录的工具（MCP/A2A/动态技能）必须常挂：宁可多花几个 token，
        // 也不能出现「用户勾了却调不到」的老事故。
        var state = new ToolRoutingState { Enabled = true };
        state.SetAllTools([Fn("SomeMcpTool"), Fn("RunPerformanceTest")]);

        var options = new ChatOptions { Tools = [Fn("SomeMcpTool"), Fn("RunPerformanceTest")] };
        Route(state, "随便说点什么", options);

        Names(options).Should().Contain("SomeMcpTool");
    }

    /// <summary>
    /// ★★ 2026-11-15：常挂工具原本也进 _mounted，28 个名额被它们吃满后，
    /// 按需组工具反复被挤出 allowed ⇒ 模型得多花一轮 RequestTools 才拿得回来。
    /// </summary>
    [Fact]
    public void AlwaysOn_AndUnknownTools_DoNotConsumeMountedBudget()
    {
        var state = new ToolRoutingState { Enabled = true };
        state.SetAllTools([Fn("SomeMcpTool"), Fn("AskUser"), Fn("RunPerformanceTest")]);

        var options = new ChatOptions { Tools = [Fn("SomeMcpTool"), Fn("AskUser"), Fn("RunPerformanceTest")] };
        Route(state, "RunPerformanceTest", options);

        state.MountedCount.Should().Be(1,
            "只有按需挂载的 RunPerformanceTest 该占名额；常挂 MCP 工具与常驻 AskUser 不该占");
        Names(options).Should().Contain("SomeMcpTool").And.Contain("AskUser",
            "不进记账不等于被摘掉，常挂语义必须保持");
    }

    /// <summary>
    /// MaxMounted 不能只清记账表：它必须真的限制 Select() 的历史注入，
    /// 否则「上限 28」对每轮实际请求没有任何约束力。
    /// </summary>
    [Fact]
    public void MaxMounted_ReallyCapsHistoricalInjection_InSelect()
    {
        var state = NewState();
        state.MaxMounted = 1;

        Route(state, "RunPerformanceTest", Options(state));   // 先记一条历史
        state.Activate(new[] { "WebSearch", "ReadUrl" });    // 显式加载把名额占满

        var later = Options(state);
        Route(state, "随便聊聊", later);

        Names(later).Should().Contain("WebSearch", "显式加载过的工具本会话必须一直可用");
        Names(later).Should().NotContain("RunPerformanceTest",
            "名额被显式加载占满时历史注入必须停手 —— 上限要真的作用于请求");
    }
}
