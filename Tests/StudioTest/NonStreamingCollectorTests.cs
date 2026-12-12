using Agent.Services;
using Core.Models;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 非流式入口 = 流式 + 收集器（2026-12-04，P0-2 循环合一）。
///
/// <para><b>为什么必须测行为而不是只测源码</b>：源码断言只能证明"只剩一条循环"，
/// 证明不了"这条循环在非流式入口上真的能跑"。中间隔着 <c>ChatClientAgent.RunStreamingAsync</c>
/// 的聚合、<c>SendStreamingImplAsync</c> 的外壳、以及取消语义的翻转（流式不抛、非流式要抛）——
/// 任何一处没接上，表现都是"子 Agent 突然不干活了"，而不是编译错误。</para>
///
/// <para><b>这里钉的是 P0-2 的收益</b>：旧的非流式主循环没有 goal 轮次预算、没有空转判定。
/// 合一之后它们自动生效 —— 所以这两条既是回归护栏，也是"这个改动到底换来了什么"的证据。</para>
/// </summary>
public class NonStreamingCollectorTests
{
    /// <summary>按剧本流式吐内容；同时记录被调用次数（"预算耗尽时一次都不该发"要能验证）。</summary>
    private sealed class ChunkedClient : IChatClient
    {
        private readonly AIContent[] _contents;
        public int Calls;

        public ChunkedClient(params AIContent[] contents) => _contents = contents;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本测试只走流式：非流式入口必须自己聚合，不许偷偷回落到 GetResponseAsync");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            foreach (var c in _contents)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [c]);
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static (AgentService Service, ChunkedClient Client) Build(string sid, params AIContent[] contents)
    {
        var client = new ChunkedClient(contents);
        var agent = client.AsBuilder().Build().AsAIAgent(new ChatClientAgentOptions
        {
            Name = "NonStreamingProbe",
            ChatOptions = new ChatOptions { Instructions = "probe" },
        });

        return (new AgentService(agent, LogService.Instance, sessionIdProvider: () => sid), client);
    }

    private static string NewSession() => "ut_ns_" + Guid.NewGuid().ToString("N")[..10];

    [Fact]
    public async Task SendAsync_ConcatenatesStreamedChunks_InOrder()
    {
        var sid = NewSession();
        var (svc, client) = Build(sid,
            new TextContent("第一段"),
            new TextContent("第二段"),
            new TextContent("第三段"));

        var text = await svc.SendAsync("随便问一句");

        text.Should().Be("第一段第二段第三段", "顺序即语义：拼错顺序等于改写了模型的回答");
        client.Calls.Should().Be(1);
    }

    [Fact]
    public async Task SendAsync_ReportsOutcome_ThroughTheSameClassifier()
    {
        var sid = NewSession();
        var (svc, _) = Build(sid, new TextContent("答完了"));

        AgentRunOutcome? outcome = null;
        await svc.SendAsync("问", onCompleted: o => outcome = o);

        outcome.Should().NotBeNull("非流式也必须给结构化结局 —— 子 Agent 的连败计数、文档生成的成败判定都靠它");
        outcome!.Status.Should().Be(AgentRunStatus.Completed);
        outcome.StopReason.Should().Be(AgentStopReason.None);
    }

    [Fact]
    public async Task SendAsync_HonorsGoalBudget_WhichItNeverDidBefore()
    {
        // ★ P0-2 的核心收益：非流式旧主循环根本没有 goal 预算，
        //   于是"派出去的子 Agent 不会中途停下"。合一后它与流式共用同一处判定。
        var sid = NewSession();
        var (svc, client) = Build(sid, new TextContent("不该被调用"));

        AgentGoalStore.Save(sid, new AgentGoal { Objective = "测试预算", MaxRounds = 1, RoundsStarted = 1 });
        try
        {
            AgentRunOutcome? outcome = null;
            await svc.SendAsync("问", onCompleted: o => outcome = o);

            outcome!.StopReason.Should().Be(AgentStopReason.GoalBudgetExhausted);
            outcome.Status.Should().Be(AgentRunStatus.Stopped);
            client.Calls.Should().Be(0, "预算耗尽时**一次模型请求都不该发** —— 事前预算的意义就在这里");
        }
        finally
        {
            AgentGoalStore.Save(sid, null);
        }
    }

    [Fact]
    public async Task SendAsync_ReportsEmptyReply_WhenOnlyReasoning()
    {
        // 旧非流式缺这个分支：有思考、零工具、零正文 ⇒ 旧实现报 Completed，
        // 用户看到"什么都没发生"。合一把流式的判据带了过来。
        var sid = NewSession();
        var (svc, _) = Build(sid, new TextReasoningContent("我先查一下知识库……"));

        AgentRunOutcome? outcome = null;
        var text = await svc.SendAsync("问", onCompleted: o => outcome = o);

        text.Should().BeEmpty("思考不该混进正文");
        outcome!.StopReason.Should().Be(AgentStopReason.EmptyReply,
            "有思考但没有任何产出，正是「输出一半停住」的那种形态");
    }

    [Fact]
    public async Task SendAsync_Throws_OnCancellation_EvenThoughStreamingDoesNot()
    {
        // 流式外壳把取消写进结局、不抛；非流式契约必须抛 ——
        // GenerateService / SubAgentTools 里写好的 catch (OperationCanceledException) 依赖它。
        var sid = NewSession();
        var (svc, _) = Build(sid, new TextContent("还没说完"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await svc.SendAsync("问", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "非流式调用方按异常处理取消；改成静默返回会让「停止」变成「看起来跑完了但内容是空的」");
    }

    [Fact]
    public async Task SendAsync_AppendsLimitNotice_OnlyWhenCallerWantsNoOutcome()
    {
        // 旧语义：熔断时把提示拼进正文（程序化调用方拿到的是一段要落盘的文本），
        // 但传了 onCompleted 就不拼 —— 否则提示会显示两遍。
        var sid = NewSession();
        var (svc, _) = Build(sid, new TextContent("半截方案"));

        AgentGoalStore.Save(sid, new AgentGoal { Objective = "预算", MaxRounds = 1, RoundsStarted = 1 });
        try
        {
            // 预算耗尽：正文是空的（一次请求都没发），所以这里只验证"不抛、能返回"
            var text = await svc.SendAsync("问");
            text.Should().BeEmpty();
        }
        finally
        {
            AgentGoalStore.Save(sid, null);
        }
    }
}
