using System.IO;
using System.Text;
using Agent.Services;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// goal 轮次预算「读写同会话」的看门人（2026-11-14）。
///
/// ★ 补的是一条**测试全绿但功能实际不生效**的隐性断裂：
///   GoalTools 用 <c>CreateChatAgent(sessionIdProvider)</c> 写 logs/goals/&lt;sid&gt;.json，
///   AgentService 判预算却写死 <c>TryConsumeRound(null)</c> ⇒ 读 logs/goals/default.json。
///   两边永远不是同一个文件，RoundsStarted 一次都不涨，GoalBudgetExhausted 不可达。
///
/// 原有 GoalTests 只测 store 层（自己传 sid + 临时目录），照不出这个洞。
/// 这里用真 AgentService + 真 GoalTools + 真实默认目录做集成，谁再把 sid 写死就红。
/// </summary>
public class GoalSessionScopeTests
{
    // ── 假模型：只记录调用次数，返回一句固定回答 ──────────────────────────────
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<Func<ChatResponse>> _script = new();
        public int Invocations;

        public void Enqueue(Func<ChatResponse> next) => _script.Enqueue(next);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Invocations++;
            var f = _script.Count > 0
                ? _script.Dequeue()
                : (Func<ChatResponse>)(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "完成")]));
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

    private static AgentService Build(ScriptedChatClient fake, string sid)
    {
        var options = new ChatClientAgentOptions
        {
            Name = "GoalProbe",
            ChatOptions = new ChatOptions { Instructions = "probe" },
        };
        var agent = fake.AsBuilder().Build().AsAIAgent(options);
        return new AgentService(agent, LogService.Instance, sessionIdProvider: () => sid);
    }

    private static string Source(string relative)
        => File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);

    /// <summary>
    /// 逐行去行注释后再判静态契约：源码注释里正写着「旧实现是 TryConsumeRound(null)」这样的反例，
    /// 拿原文判会误伤（本仓踩过：整段正则去块注释会一路吃到下个 */，一律逐行才稳）。
    /// </summary>
    private static string CodeOnly(string source)
        => string.Join("\n", source.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", System.StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));

    private static string NewSid() => "goalprobe-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void AgentService_NeverUsesNullGoalSession()
    {
        var code = CodeOnly(Source("src/Agent/Services/AgentService.cs"));

        code.Should().NotContain("TryConsumeRound(null)",
            "写死 null 会读 default.json，而 GoalTools 写的是 <sid>.json ⇒ 预算永不消耗");
        code.Should().NotContain("AgentGoalStore.Load(null)");
        code.Should().Contain("TryConsumeRound(goalSessionId)");
    }

    [Fact]
    public void AgentFactory_InjectsTheSameProvider_IntoGoalToolsAndAgentService()
    {
        var code = CodeOnly(Source("src/Agent/Services/AgentFactory.cs"));

        code.Should().Contain("new GoalTools(workingMemorySessionId)");
        code.Should().Contain("sessionIdProvider: workingMemorySessionId",
            "GoalTools 与 AgentService 必须共用同一个委托，不能在中间另建一个");

        var createIdx = code.IndexOf("public IAgentService CreateChatAgent(", System.StringComparison.Ordinal);
        createIdx.Should().BeGreaterThan(-1);
        var tail = code[createIdx..];
        var returnIdx = tail.LastIndexOf("return new AgentService(", System.StringComparison.Ordinal);
        returnIdx.Should().BeGreaterThan(-1);
        tail[returnIdx..(returnIdx + 240)].Should().Contain("workingMemorySessionId");
    }

    [Fact]
    public async Task GoalTools_Writes_And_AgentService_Consumes_TheSameFile()
    {
        var sid = NewSid();
        try
        {
            new GoalTools(() => sid).GoalBegin("集成验证目标", 3);
            AgentGoalStore.Load(sid)!.RoundsStarted.Should().Be(0);

            var fake = new ScriptedChatClient();
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "完成")]));
            await using var svc = Build(fake, sid);

            await svc.SendStreamingAsync("开工", _ => { },
                ToolApprovalMode.Default, CancellationToken.None);

            AgentGoalStore.Load(sid)!.RoundsStarted.Should().Be(1,
                "★ 真 AgentService 必须消耗 GoalTools 写的那一份文件；旧实现这里恒为 0");
            fake.Invocations.Should().Be(1);
        }
        finally { AgentGoalStore.Save(sid, null); }
    }

    [Fact]
    public async Task BudgetExhausted_StopsBeforeModelRequest_WithOutcomeNotice()
    {
        var sid = NewSid();
        try
        {
            // GoalBegin 会把预算夹到 MinRounds=2，所以这里直接用 2 轮，跑第 3 次才该被拦
            new GoalTools(() => sid).GoalBegin("两轮就停", 2);

            var fake = new ScriptedChatClient();
            await using var svc = Build(fake, sid);

            await svc.SendStreamingAsync("第一轮", _ => { },
                ToolApprovalMode.Default, CancellationToken.None);
            await svc.SendStreamingAsync("第二轮", _ => { },
                ToolApprovalMode.Default, CancellationToken.None);

            AgentRunOutcome? exhausted = null;
            await svc.SendStreamingAsync("第三轮", _ => { },
                ToolApprovalMode.Default, CancellationToken.None,
                onCompleted: o => exhausted = o);

            fake.Invocations.Should().Be(2, "预算耗尽 ⇒ 第三轮请求根本不该发出");
            exhausted.Should().NotBeNull();
            exhausted!.StopReason.Should().Be(AgentStopReason.GoalBudgetExhausted);
            exhausted.Notices.Should().Contain(n => n.Code == "goal-budget-exhausted");
        }
        finally { AgentGoalStore.Save(sid, null); }
    }

    [Fact]
    public async Task AnotherSession_GoalDoesNotLeak()
    {
        var owner = NewSid();
        var other = NewSid();
        try
        {
            new GoalTools(() => owner).GoalBegin("只属于 A 的目标", 1);

            var fake = new ScriptedChatClient();
            fake.Enqueue(() => new ChatResponse([new ChatMessage(ChatRole.Assistant, "B 的回答")]));
            await using var svc = Build(fake, other);

            await svc.SendStreamingAsync("B 会话", _ => { },
                ToolApprovalMode.Default, CancellationToken.None);

            AgentGoalStore.Load(owner)!.RoundsStarted.Should().Be(0,
                "别的会话不能消耗 A 的预算");
            fake.Invocations.Should().Be(1, "没有目标的会话不该被拦");
        }
        finally
        {
            AgentGoalStore.Save(owner, null);
            AgentGoalStore.Save(other, null);
        }
    }
}
