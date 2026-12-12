using Agent.Middlewares;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 审计 P0-1 第二阶段:退避重试 + 死信队列(2026-11-17).
///
/// <para>要证明三件事:
/// ① <b>退避有上限</b>(1s/5s/30s,最多 4 次),且配置能手改而不重新编译;
/// ② <b>失败有去处</b>——同一工具 + 同一参数只留一条死信,重试次数会累加,不会刷成几十条;
/// ③ <b>死信会自己销账</b>——同一调用后来成功了,那条死信自动关掉(不依赖模型记得来清理).</para>
/// </summary>
public class DeadLetterTests : IDisposable
{
    private readonly string _session = "ut_dl_" + Guid.NewGuid().ToString("N")[..10];
    private readonly string _tool = "UT_Tool_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    public DeadLetterTests()
    {
        // ★★★ 2026-12-04：三条用例断言的是**全局桶**（`DeadLetterStore.ListOpen(null)`）。
        //   但任何跑过真实 Agent 的测试都会把全局 provider 设成那个实例的委托
        //   （`AgentService.BeginSessionRun` 里 `SetSessionIdProvider(_sessionIdProvider)` 是设计如此），
        //   于是死信写进"别人的会话"，`ListOpen(null)` 找不到 —— 全量按类串行时，
        //   顺序一变就变成假失败（单跑全绿、全量红）。
        //   这里把前提显式立好：测试不再依赖执行顺序，也不再依赖前面跑过什么。
        AgentPlanMode.SetSessionIdProvider(null);
    }

    public void Dispose()
    {
        try
        {
            var path = DeadLetterStore.PathOf(_session);
            if (File.Exists(path)) File.Delete(path);

            var global = DeadLetterStore.PathOf(null);
            if (File.Exists(global)) File.Delete(global);
        }
        catch { }

        DeadLetterStore.ResetCacheForTests();
        ToolRetryPolicy.DelayOverrideForTests = null;
    }

    [Fact]
    public void SameToolAndArgs_MergeIntoOneEntry_WithMaxAttempts()
    {
        string hash = ToolEffectStore.ArgsHash("{\"host\":\"a\"}");

        var first = DeadLetterStore.Record(_session, _tool, hash, "{\"host\":\"a\"}", 1, "Timeout", "第一次超时");
        var second = DeadLetterStore.Record(_session, _tool, hash, "{\"host\":\"a\"}", 4, "Timeout", "第四次超时");

        first.Should().NotBeNull();
        second.Should().NotBeNull();
        second!.Id.Should().Be(first!.Id, "同一工具 + 同一参数是同一件事，不该刷成两条");
        second.Attempts.Should().Be(4);
        second.FirstAt.Should().Be(first.FirstAt, "首次发生时间要保留，否则看不出「卡了多久」");

        var open = DeadLetterStore.ListOpen(_session);
        open.Should().ContainSingle();
        open[0].Error.Should().Contain("第四次");
    }

    [Fact]
    public void DifferentArgs_AreDifferentDeadLetters()
    {
        var a = DeadLetterStore.Record(_session, _tool, ToolEffectStore.ArgsHash("{}"), "{}", 1, "Timeout", "e");
        var b = DeadLetterStore.Record(_session, _tool, ToolEffectStore.ArgsHash("{\"x\":1}"), "{\"x\":1}", 1, "Timeout", "e");

        a!.Id.Should().NotBe(b!.Id);
        DeadLetterStore.OpenCount(_session).Should().Be(2);
    }

    [Fact]
    public void ResolveClosesEntry_AndSecondResolveIsNoOp()
    {
        string hash = ToolEffectStore.ArgsHash("{}");
        DeadLetterStore.Record(_session, _tool, hash, "{}", 3, "UpstreamBroken", "boom");

        DeadLetterStore.TryResolve(_session, _tool, hash).Should().BeTrue("同一调用成功后应当自动销账");
        DeadLetterStore.ListOpen(_session).Should().BeEmpty();
        DeadLetterStore.TryResolve(_session, _tool, hash).Should().BeFalse("已经关过的再关一次是 no-op");
    }

    [Fact]
    public void ResolveOnUnknownCall_DoesNothing()
    {
        DeadLetterStore.TryResolve(_session, "NeverFailed", "deadbeef").Should().BeFalse();
    }

    [Fact]
    public void StateSurvivesRestart()
    {
        string hash = ToolEffectStore.ArgsHash("{}");
        DeadLetterStore.Record(_session, _tool, hash, "{}", 2, "Timeout", "重启前");

        DeadLetterStore.ResetCacheForTests();   // 模拟进程重启:内存缓存没了,只剩磁盘

        var open = DeadLetterStore.ListOpen(_session);
        open.Should().ContainSingle("死信必须跨进程可查，否则「下一轮捡回来」是空话");
        open[0].Attempts.Should().Be(2);
        open[0].Error.Should().Contain("重启前");

        DeadLetterStore.TryResolve(_session, _tool, hash).Should().BeTrue();

        DeadLetterStore.ResetCacheForTests();
        DeadLetterStore.ListOpen(_session).Should().BeEmpty("销账也要落盘，重启后不能又冒出来");
    }

    [Fact]
    public void LongArgsAreTruncated_ButStillReadable()
    {
        string big = new string('x', DeadLetterStore.MaxStoredArgsChars + 5_000);
        var entry = DeadLetterStore.Record(_session, _tool, ToolEffectStore.ArgsHash(big), big, 1, "Timeout", "e");

        entry!.Args.Length.Should().BeLessThan(big.Length, "死信是拿来重投的凭证，不是结果归档；无限长会把日志目录撑爆");
        entry.Args.Should().Contain("已截断");
    }

    [Fact]
    public void OpenList_IsNewestFirst_AndBounded()
    {
        for (int i = 0; i < 5; i++)
        {
            string args = $"{{\"i\":{i}}}";
            DeadLetterStore.Record(_session, _tool, ToolEffectStore.ArgsHash(args), args, 1, "Timeout", $"e{i}");
        }

        var top2 = DeadLetterStore.ListOpen(_session, max: 2);

        top2.Should().HaveCount(2, "列表要进上下文，不能无限长");
        top2[0].Error.Should().Be("e4", "新的在前");
        DeadLetterStore.OpenCount(_session).Should().Be(5);
    }

    [Fact]
    public void IdIsStable_AndToolScoped()
    {
        DeadLetterStore.IdFor("RemoteHostExec", "abc").Should().Be(DeadLetterStore.IdFor("RemoteHostExec", "abc"));
        DeadLetterStore.IdFor("RemoteHostExec", "abc").Should().NotBe(DeadLetterStore.IdFor("RemoteHostCopy", "abc"));
        DeadLetterStore.IdFor("RemoteHostExec", "abc").Should().StartWith("dl-");
    }

    // ── 退避策略 ─────────────────────────────────────────────────

    [Fact]
    public void DefaultBackoff_IsOneFiveThirtySeconds_AndFourAttempts()
    {
        var delays = RetryOptions.Default.DelaysMs;

        delays.Should().Equal(new[] { 1_000, 5_000, 30_000 });
        (delays.Length + 1).Should().Be(4, "首次 + 三次退避 = 4 次；审计的验收口径是「连续失败 3 次后进死信」");
    }

    [Fact]
    public void DelayGrowsAndNeverExceedsTable()
    {
        ToolRetryPolicy.DelayOverrideForTests = [10, 20, 30];

        ToolRetryPolicy.DelayMsFor(1).Should().Be(10);
        ToolRetryPolicy.DelayMsFor(2).Should().Be(20);
        ToolRetryPolicy.DelayMsFor(3).Should().Be(30);
        ToolRetryPolicy.DelayMsFor(9).Should().Be(30, "超出表长也不许再涨：那是「卡在这里等」而不是重试");
        ToolRetryPolicy.MaxAttempts.Should().Be(4);
    }

    [Fact]
    public void ParseAcceptsHumanFormats()
    {
        var o = RetryOptions.Parse("""
            # 排障时手改这一行就够
            delays=1s,5s,30s
            mutating=yes
            """);

        o.DelaysMs.Should().Equal(new[] { 1_000, 5_000, 30_000 });
        o.MutatingRetry.Should().BeTrue("显式打开才允许副作用工具退避重试");

        RetryOptions.Parse("delays=500ms 2s").DelaysMs.Should().Equal(new[] { 500, 2_000 });
        RetryOptions.Parse("off").Enabled.Should().BeFalse();
        RetryOptions.Parse("delays=abc").DelaysMs.Should().Equal(RetryOptions.Default.DelaysMs,
            "非法值忽略该项，绝不能因为手滑把重试关成 0 次");
    }

    [Fact]
    public void DescribeStatesTheCap()
        => ToolRetryPolicy.Describe().Should().Contain("4 次").And.Contain("30s");

    // ── 中间件：真的试满 4 次才进死信 ────────────────────────────
    // 这一段必须走**真中间件**：只测存储的话，"退避完却没进死信"（比如提前 return）永远测不出来。

    [Fact]
    public async Task ReadOnlyToolRetriesUntilCap_ThenLandsInDeadLetter()
    {
        ToolRetryPolicy.DelayOverrideForTests = [0, 0, 0];   // 退避本身另有测试，这里只数次数

        int calls = 0;
        var ctx = new Microsoft.Extensions.AI.FunctionInvocationContext
        {
            Function = Microsoft.Extensions.AI.AIFunctionFactory.Create((string probe) => "unused", "UT_RetryProbe"),
        };

        ValueTask<object?> AlwaysTimeout(Microsoft.Extensions.AI.FunctionInvocationContext _, CancellationToken __)
        {
            calls++;
            throw new TimeoutException("probe timeout");
        }

        var result = await AgentMiddlewares.ToolCallMiddleware(null!, ctx, AlwaysTimeout, CancellationToken.None);
        string text = result?.ToString() ?? "";

        calls.Should().Be(ToolRetryPolicy.MaxAttempts, "只读工具要按退避表试满，失败一次就放弃是旧行为");
        text.Should().Contain("[dead-letter]", "试满还要有去处，否则「下一轮捡回来」无从谈起");
        text.Should().Contain("ListDeadLetters", "文案要告诉模型去哪里拿原样参数");

        var entry = DeadLetterStore.ListOpen(null).FirstOrDefault(e => e.Tool == "UT_RetryProbe");
        entry.Should().NotBeNull();
        entry!.Attempts.Should().Be(ToolRetryPolicy.MaxAttempts);
        entry.Code.Should().Be("Timeout");
    }

    [Fact]
    public async Task MutatingTool_IsNotAutoRetried_ButStillDeadLettered()
    {
        ToolRetryPolicy.DelayOverrideForTests = [0, 0, 0];

        int calls = 0;
        var ctx = new Microsoft.Extensions.AI.FunctionInvocationContext
        {
            // 用真实副作用工具名：判据来自 ReadOnlyCallCache.Mutating，不是这条测试自己编的
            Function = Microsoft.Extensions.AI.AIFunctionFactory.Create((string cmd) => "unused", "RemoteHostExec"),
        };

        ValueTask<object?> AlwaysTimeout(Microsoft.Extensions.AI.FunctionInvocationContext _, CancellationToken __)
        {
            calls++;
            throw new TimeoutException("ssh timeout");
        }

        var result = await AgentMiddlewares.ToolCallMiddleware(null!, ctx, AlwaysTimeout, CancellationToken.None);

        calls.Should().Be(1, "超时对副作用命令常常意味着「已经跑了」；自动重跑就是跑两遍");
        (result?.ToString() ?? "").Should().Contain("先核实");

        DeadLetterStore.ListOpen(null).FirstOrDefault(e => e.Tool == "RemoteHostExec")
            .Should().NotBeNull("不自动重试 ≠ 不管；它必须留痕，等人/等下一轮核实");
    }

    private static void CleanupGlobal(string tool)
    {
        var path = DeadLetterStore.PathOf(null);
        if (!File.Exists(path)) return;
        var kept = File.ReadAllLines(path).Where(l => !l.Contains($"\"{tool}\"")).ToArray();
        File.WriteAllLines(path, kept);
        DeadLetterStore.ResetCacheForTests();
    }

    // ── 工具入口 ─────────────────────────────────────────────────

    [Fact]
    public void ListDeadLetters_WithoutPending_DoesNotInventEntries()
        // 按唯一工具名过滤:同一个测试类里别的用例会往全局槽写死信(顺序不保证)
        => BuiltinTools.ListDeadLetters(_tool + "_NONE").Should().Contain("没有");

    [Fact]
    public void ListDeadLetters_HandsBackOriginalArgs()
    {
        // 工具读的是当前会话槽;单测没有 provider ⇒ 全局槽(与 AgentPlanMode 同口径)
        var args = $"{{\"tool\":\"{_tool}\",\"n\":7}}";
        DeadLetterStore.Record(null, _tool, ToolEffectStore.ArgsHash(args), args, 3, "Timeout", "连接超时");

        string text = BuiltinTools.ListDeadLetters(_tool);

        text.Should().Contain(_tool);
        text.Should().Contain("尝试 3 次");
        text.Should().Contain(args, "要重投就必须拿到原样参数，而不是让模型凭记忆重写");
        text.Should().Contain("先核实", "有副作用的调用不许盲目重跑");
    }

    [Fact]
    public void ListDeadLetters_FiltersByTool()
        => BuiltinTools.ListDeadLetters("NeverFailedTool").Should().Contain("没有");
}
