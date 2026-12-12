using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 批次并行的**端到端**契约（2026-12-04）。
///
/// <para><b>为什么要这一层</b>：单测只能证明"闸按名字放行"，证明不了
/// <c>ChatClientAgentOptions.AllowConcurrentInvocation</c> 真的透传到 MEAI 的
/// <c>FunctionInvokingChatClient</c>。中间隔着一层框架装配，属性名对不上或被 clone 丢掉时，
/// 单测全绿而线上仍然全串行 —— 这正是 agent-framework#7640 报的那个 bug。</para>
///
/// <para><b>为什么用"同时进入的峰值"而不是耗时</b>：计时受线程池调度影响，
/// 120ms×2 的用例在 CI 上会偶发地落在阈值两侧（实测 217~260ms 都出现过）。
/// 峰值计数是确定性的：并行必然 &gt;1，串行必然 =1。</para>
/// </summary>
public class AgentToolConcurrencyIntegrationTests
{
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly FunctionCallContent[] _calls;
        private int _round;

        public ScriptedChatClient(params FunctionCallContent[] calls) => _calls = calls;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            // 第一轮：一次返回整批工具调用；第二轮：模型看到结果后收尾
            if (Interlocked.Increment(ref _round) == 1)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _calls.Cast<AIContent>().ToArray())));

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("本测试只走非流式");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static void Bump(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
            if (value <= seen) return;
        }
        while (Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    [Fact]
    public async Task ReadOnlyBatch_RunsInParallel()
    {
        var current = 0;
        var peak = 0;

        var names = new[] { "GetCurrentDateTime", "GetActiveToolsList", "GetCurrentView" };
        var tools = names.Select(name => (AITool)AIFunctionFactory.Create(
            async (string tag) =>
            {
                Bump(ref peak, Interlocked.Increment(ref current));
                await Task.Delay(80);          // 给另一个调用足够的时间窗口重叠
                Interlocked.Decrement(ref current);
                return $"{name}:{tag}";
            },
            name,
            $"test stub for {name}")).ToArray();

        var calls = names
            .Select((name, i) => new FunctionCallContent($"c{i}", name, new Dictionary<string, object?> { ["tag"] = i.ToString() }))
            .ToArray();

        var agent = new ScriptedChatClient(calls).AsAIAgent(new ChatClientAgentOptions
        {
            AllowConcurrentInvocation = true,
            ChatOptions = new ChatOptions { Tools = tools },
        });

        await agent.RunAsync("go");

        peak.Should().BeGreaterThan(1,
            "AllowConcurrentInvocation 必须真的透传到框架；否则单测全绿、线上仍全串行（agent-framework#7640 的同型 bug）");
    }

    // ★ 为什么这里**不**测"写工具被闸串行"：
    //   这一层用的是裸 `AsAIAgent`，没有挂 `ToolCallMiddleware` —— 闸根本不在链上，
    //   测出来的"串行"只能证明框架默认行为，不能证明闸生效，是假阳性。
    //   闸的语义由 `ToolConcurrencyGateTests` 直接量（同时进入的峰值），
    //   "闸确实挂在中间件上"由门禁 `verify-idempotency` I16 钉住。三层各管一件事。
}
