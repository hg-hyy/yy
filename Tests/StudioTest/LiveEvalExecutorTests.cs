using Agent.Eval;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// live 评测执行器（2026-11-29）：把真实 Agent 的流式输出折成 <see cref="EvalTrace"/>。
///
/// <para>要证明三件事：工具只记 <c>Call</c> 阶段（Result 同名会重复计入）、
/// 有正文才算"回答了"、异常/未初始化不许把整轮评测抛崩。</para>
/// </summary>
public class LiveEvalExecutorTests
{
    private static readonly EvalCase Case = new() { Id = "c1", Prompt = "你好", Category = "chat" };

    [Fact]
    public async Task Execute_CollectsAnswerAndTools_IgnoringResultPhase()
    {
        var agent = new ScriptedAgent
        {
            Reply = "答复正文",
            Tools =
            [
                new AgentToolCallTrace { ToolName = "ReadFile", Phase = AgentToolCallPhase.Call, CallId = "1" },
                new AgentToolCallTrace { ToolName = "ReadFile", Phase = AgentToolCallPhase.Result, CallId = "1" },
                new AgentToolCallTrace { ToolName = "Grep", Phase = AgentToolCallPhase.Call, CallId = "2" },
            ],
            InputTokens = 120,
            OutputTokens = 30,
        };

        var execute = LiveEvalExecutor.Create(() => agent);
        var trace = await execute(Case, 1, CancellationToken.None);

        trace.Answered.Should().BeTrue();
        // 只记 Call 阶段：Result 同名再记一次，工具数会虚高，成功率判定被放大
        trace.CalledTools.Should().Equal("ReadFile", "Grep");
        trace.InputTokens.Should().Be(120);
        trace.OutputTokens.Should().Be(30);
        trace.Error.Should().BeNull();
    }

    [Fact]
    public async Task Execute_EmptyAnswer_IsNotCountedAsAnswered()
    {
        var agent = new ScriptedAgent { Reply = "" };

        var trace = await LiveEvalExecutor.Create(() => agent)(Case, 1, CancellationToken.None);

        trace.Answered.Should().BeFalse("「跑完一个字没说」不能算成功");
    }

    [Fact]
    public async Task Execute_AgentThrows_RecordsErrorInsteadOfRethrowing()
    {
        var agent = new ScriptedAgent { ThrowOnSend = new InvalidOperationException("模型炸了") };

        var trace = await LiveEvalExecutor.Create(() => agent)(Case, 1, CancellationToken.None);

        trace.Error.Should().Contain("模型炸了");
        trace.Answered.Should().BeFalse();
    }

    [Fact]
    public async Task Execute_AgentNotReady_RecordsError()
    {
        var trace = await LiveEvalExecutor.Create(() => null!)(Case, 1, CancellationToken.None);

        trace.Error.Should().Contain("尚未初始化");
    }

    // ── 最小 fake：只实现评测用得到的成员 ────────────────────────────────

    private sealed class ScriptedAgent : IAgentService
    {
        public string Reply { get; init; } = "";
        public IReadOnlyList<AgentToolCallTrace> Tools { get; init; } = [];
        public Exception? ThrowOnSend { get; init; }
        public long InputTokens { get; init; }
        public long OutputTokens { get; init; }

        public long LastPromptTokens => InputTokens;
        public long LastCompletionTokens => OutputTokens;
        public bool IsInitialized => true;

        public async Task SendStreamingAsync(string text, Action<string> onChunk,
            ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default,
            CancellationToken ct = default, Action<string>? onReasoning = null,
            IReadOnlyList<string>? imagePaths = null,
            Action<AgentRunOutcome>? onCompleted = null,
            Action<AgentToolCallTrace>? onToolCall = null,
            IReadOnlyList<Microsoft.Extensions.AI.AIContent>? contents = null)
        {
            if (ThrowOnSend is not null) throw ThrowOnSend;

            foreach (var tool in Tools) onToolCall?.Invoke(tool);
            if (Reply.Length > 0) onChunk(Reply);
            await Task.CompletedTask;
        }

        public Task<string> SendAsync(string text, CancellationToken ct = default,
            ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default,
            IReadOnlyList<string>? imagePaths = null,
            Action<AgentRunOutcome>? onCompleted = null,
            IReadOnlyList<Microsoft.Extensions.AI.AIContent>? contents = null) => Task.FromResult("");

        public string? CurrentSessionDbKey => "fake";

        public bool Steer(string text) => false;
        public void ResetSession() { }
        public Task<string> ExportSessionAsync() => Task.FromResult("");
        public Task ImportSessionAsync(string json) => Task.CompletedTask;
        public Task<List<ChatItem>> LoadHistoryAsync(string sessionDbKey) => Task.FromResult(new List<ChatItem>());
        public Task DeleteHistoryAsync(string sessionDbKey, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> TruncateHistoryAfterAsync(DateTimeOffset boundary, CancellationToken ct = default)
            => Task.FromResult(0);
        public Task<int> CloneHistoryToAsync(string targetDbKey, CancellationToken ct = default)
            => Task.FromResult(0);
        public Task InitializeAsync() => Task.CompletedTask;
    }
}
