using System.Reflection;
using Agent.Services;
using Core.Events;
using Core.Models;
using Shared.Services;
using Core.Services;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Prism.Events;
using Xunit;

namespace StudioTest;

/// <summary>
/// 运行中插话（steer）的看门人（2026-11-14，借鉴 DeepSeek Harness 的 Agent.steer）。
///
/// 两条核心语义：
///   ① **门控**：只在流式任务运行期间接受；空闲时调用方退回普通发送/排队；
///   ② **消费**：插话在下一个工具边界并入本轮输入；若模型已经答完（无审批请求），
///      残留插话**继续一轮**而不是被丢弃——否则用户视角是「我插的话它没理」。
///
/// ★ run 结束必须清空队列：残留插话带进下一次运行 = 上一轮没消费的话
///   悄悄出现在下一轮开头，用户完全无法解释这个行为。
/// </summary>
public class SteerLoopTests
{
    // ── 假模型：记录每次收到的消息，按剧本返回 ──────────────────────────────

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<Func<ChatResponse>> _script = new();

        public int Invocations;
        public readonly List<List<ChatMessage>> Received = new();

        public void Enqueue(Func<ChatResponse> next) => _script.Enqueue(next);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Invocations++;
            var list = messages.ToList();
            Received.Add(list);

            var f = _script.Count > 0
                ? _script.Dequeue()
                : (Func<ChatResponse>)(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "（剧本已耗尽）")]));

            return Task.FromResult(f());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var c in resp.Messages.SelectMany(m => m.Contents))
                yield return new ChatResponseUpdate(ChatRole.Assistant, [c]);
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AgentService BuildAgentService(ScriptedChatClient fake, IEventAggregator? ea = null)
    {
        var options = new ChatClientAgentOptions
        {
            Name = "SteerProbe",
            ChatOptions = new ChatOptions { Instructions = "probe" },
        };
        var agent = fake.AsBuilder().Build().AsAIAgent(options);
        return new AgentService(agent, LogService.Instance, ea: ea);
    }

    private static void SetRunning(AgentService svc, bool running)
        => typeof(AgentService)
            .GetField("_isRunning", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(svc, running);

    private static int QueuedCount(AgentService svc)
    {
        var queue = (System.Collections.Concurrent.ConcurrentQueue<string>)typeof(AgentService)
            .GetField("_steerQueue", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(svc)!;
        return queue.Count;
    }

    private static void EnqueueSteer(AgentService svc, string text)
    {
        var queue = (System.Collections.Concurrent.ConcurrentQueue<string>)typeof(AgentService)
            .GetField("_steerQueue", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(svc)!;
        queue.Enqueue(text);
    }

    [Fact]
    public async Task Steer_Idle_ReturnsFalse()
    {
        await using var svc = BuildAgentService(new ScriptedChatClient());
        SetRunning(svc, false);

        svc.Steer("改方向").Should().BeFalse("空闲时没有『下一个工具边界』，插话无处可挂");
    }

    [Fact]
    public async Task Steer_Running_Enqueues()
    {
        await using var svc = BuildAgentService(new ScriptedChatClient());
        SetRunning(svc, true);

        svc.Steer("先别改文件").Should().BeTrue();
        QueuedCount(svc).Should().Be(1);

        svc.Steer("   ").Should().BeFalse("空白插话没有意义");
        QueuedCount(svc).Should().Be(1);
    }

    [Fact]
    public async Task SteerArrivesMidRun_MergedIntoNextStep()
    {
        // 预置插话（运行前就在队列里）：在第一个 step 边界被消费，并进**第一次**请求
        var fake = new ScriptedChatClient();
        fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已按你的插话调整")]));

        await using var svc = BuildAgentService(fake);
        SetRunning(svc, true);
        EnqueueSteer(svc, "先别改文件，只出方案");
        SetRunning(svc, false);

        var output = new System.Text.StringBuilder();
        await svc.SendStreamingAsync("初始问题", c => output.Append(c),
            ToolApprovalMode.Default, CancellationToken.None);

        fake.Invocations.Should().Be(1, "step 边界在请求前：插话并入本次请求，无需多跑一轮");

        var lastUser = fake.Received[0].Last(m => m.Role == ChatRole.User);
        lastUser.Text.Should().Contain("先别改文件", "插话作为用户消息进入请求");
        // ★ 2026-11-14：插话**不能是裸文本**——否则模型在长上下文/连续工具调用里
        //   继续跑原任务（线上实证「插话无效」）。必须带打断语义。
        lastUser.Text.Should().Contain("优先级高于此前所有目标");
        lastUser.Text.Should().Contain("请立即停止执行原任务");
        fake.Received[0].Count(m => m.Role == ChatRole.User).Should().Be(2, "原有输入在前、插话在后，两条都在");

        output.ToString().Should().NotContain("已插入用户指令", "★ 正文只放模型输出：插话的回执由 UI 角标承担");
    }

    [Fact]
    public async Task SteerArrivesAfterAnswer_ContinuesTheRun_InsteadOfBeingDropped()
    {
        // 插话在模型**回答之后**才到（真实场景：模型一次答完、无工具边界）。
        // 此时若直接 break，插话会随 run 结束被清掉 —— 用户视角「我插的话它没理」。
        // 所以答完之后发现残留插话，必须继续一轮。
        ScriptedChatClient? fake = null;
        AgentService? svc = null;

        fake = new ScriptedChatClient();
        fake.Enqueue(() =>
        {
            // 模型回答「之后」、循环检查 break 之前：模拟用户此刻按下回车
            svc!.Steer("再补充一个反例");
            return new ChatResponse([new ChatMessage(ChatRole.Assistant, "第一轮回答")]);
        });
        fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已补充反例")]));

        svc = BuildAgentService(fake);
        SetRunning(svc, true);

        var output = new System.Text.StringBuilder();
        try
        {
            await svc.SendStreamingAsync("初始问题", c => output.Append(c),
                ToolApprovalMode.Default, CancellationToken.None);
        }
        finally { await svc.DisposeAsync(); }

        fake.Invocations.Should().Be(2, "答完后仍有未消费插话 ⇒ 继续一轮，而不是 break 把插话丢掉");

        var lastUser = fake.Received[1].Last(m => m.Role == ChatRole.User);
        lastUser.Text.Should().Contain("再补充一个反例");
        output.ToString().Should().NotContain("已插入用户指令");
    }

    [Fact]
    public async Task QueueIsCleared_WhenRunEnds()
    {
        var fake = new ScriptedChatClient();
        fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "回答")]));

        await using var svc = BuildAgentService(fake);
        SetRunning(svc, true);
        EnqueueSteer(svc, "这条不会被消费（模拟竞态残留）");
        SetRunning(svc, false);

        await svc.SendStreamingAsync("问题", _ => { }, ToolApprovalMode.Default, CancellationToken.None);

        QueuedCount(svc).Should().Be(0, "★ run 结束必须清队列：残留插话悄悄出现在下一轮开头是无法解释的行为");
    }

    [Fact]
    public async Task NoSteer_NormalSingleRound()
    {
        var fake = new ScriptedChatClient();
        fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "普通回答")]));

        await using var svc = BuildAgentService(fake);

        var output = new System.Text.StringBuilder();
        await svc.SendStreamingAsync("问题", c => output.Append(c), ToolApprovalMode.Default, CancellationToken.None);

        fake.Invocations.Should().Be(1, "没有插话时不应多跑一轮");
        output.ToString().Should().NotContain("↪");
    }

    [Fact]
    public void SteerMessage_IsNotBareText()
    {
        // ★ 线上实证（TestStudio.log 19:40:36）：裸文本插话被模型当普通上下文，
        //   用户插「不用了」后模型又发两次请求继续跑原任务 ⇒ 报障「插话无效」。
        const string text = "不用了";
        var wrapped = AgentService.BuildSteerMessage(text);

        wrapped.Should().Contain(text);
        wrapped.Should().Contain("优先级高于此前所有目标");
        wrapped.Should().Contain("请立即停止执行原任务");
        wrapped.Should().Contain("先用一句话确认");
        wrapped.Length.Should().BeGreaterThan(text.Length + 40);
    }

    [Fact]
    public async Task SteerConsumption_PublishesAppliedEvent()
    {
        var ea = new EventAggregator();
        var applied = new List<string>();
        ea.GetEvent<AgentSteerAppliedEvent>().Subscribe(applied.Add);

        var fake = new ScriptedChatClient();
        fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "已按新指令调整")]));

        await using var svc = BuildAgentService(fake, ea);
        SetRunning(svc, true);
        EnqueueSteer(svc, "不用了");
        SetRunning(svc, false);

        await svc.SendStreamingAsync("初始问题", _ => { },
            ToolApprovalMode.Default, CancellationToken.None);

        applied.Should().ContainSingle().Which.Should().Be("不用了",
            "消费插话必须发回执，UI 才能把角标从「等待」切成「已生效」");
    }
}
