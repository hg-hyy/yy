// ─────────────────────────────────────────────────────────────────────────────
// TruncatedToolCallGuardTests —— 输出被截断时"工具一律不执行"的看门人（2026-11-15）
//
// 背景（移植 pi 的 failToolCallsFromTruncatedMessage）：流式工具参数是分片到达、
// 框架做"尽力抢救"解析的。回复在 max_tokens 处腰斩时，抢救出的参数**可能完全合法**——
// 能过 schema、能点下去、能改文件——但它是半句话。
//
// 这里钉住四件事：只有 length 才登记 / 一次性消费 / 空 id 不猜 / 文案里有"未执行"。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

public class TruncatedToolCallGuardTests
{
    private static ChatMessage CallMessage(params string[] callIds)
    {
        var contents = new List<AIContent>();
        for (var i = 0; i < callIds.Length; i++)
            contents.Add(new FunctionCallContent(callIds[i], "WriteFile", new Dictionary<string, object?> { ["path"] = "a.js" }));
        return new ChatMessage(ChatRole.Assistant, contents);
    }

    private static ChatResponse Response(ChatFinishReason? finish, params string[] callIds)
        => new(new List<ChatMessage> { CallMessage(callIds) }) { FinishReason = finish };

    [Fact]
    public void LengthResponse_MarksEveryToolCall()
    {
        TruncatedToolCallGuard.Clear();

        var marked = TruncatedToolCallGuard.MarkFromResponse(Response(ChatFinishReason.Length, "c1", "c2"));

        marked.Should().Be(2, "被截断的回复里每个调用都可能带着半截参数");
        TruncatedToolCallGuard.PendingCount.Should().Be(2);
    }

    [Fact]
    public void NormalStop_DoesNotMarkAnything()
    {
        TruncatedToolCallGuard.Clear();

        var marked = TruncatedToolCallGuard.MarkFromResponse(Response(ChatFinishReason.Stop, "c1"));

        marked.Should().Be(0, "只有 length 才是截断；正常结束一个都不该拦");
        TruncatedToolCallGuard.PendingCount.Should().Be(0);
    }

    [Fact]
    public void NullResponse_IsNoOp()
    {
        TruncatedToolCallGuard.Clear();
        TruncatedToolCallGuard.MarkFromResponse(null).Should().Be(0);
    }

    [Fact]
    public void TryConsume_IsOneShot()
    {
        TruncatedToolCallGuard.Clear();
        TruncatedToolCallGuard.Mark(["c1"], "WriteFile");

        TruncatedToolCallGuard.TryConsume("c1", out var tool).Should().BeTrue("第一次必须命中");
        tool.Should().Be("WriteFile");

        TruncatedToolCallGuard.TryConsume("c1", out _).Should().BeFalse("消费过就摘掉：同一 CallId 不该被重复判失败");
    }

    [Fact]
    public void UnknownCallId_IsNotBlocked()
    {
        TruncatedToolCallGuard.Clear();

        TruncatedToolCallGuard.TryConsume("nope", out _).Should().BeFalse("正常工具循环不能被误伤");
        TruncatedToolCallGuard.TryConsume(null, out _).Should().BeFalse("没有 CallId 的内容不猜");
        TruncatedToolCallGuard.TryConsume("   ", out _).Should().BeFalse();
    }

    [Fact]
    public void EmptyCallIds_AreSkipped_AndCapped()
    {
        TruncatedToolCallGuard.Clear();

        var marked = TruncatedToolCallGuard.Mark(["", "  ", null, "ok"], "Tool");

        marked.Should().Be(1, "空 id 无法与结果配对，登记了也没用");
        TruncatedToolCallGuard.PendingCount.Should().Be(1);

        var many = Enumerable.Range(0, TruncatedToolCallGuard.MaxPending + 50).Select(i => $"x{i}");
        TruncatedToolCallGuard.Mark(many, "Tool");
        TruncatedToolCallGuard.PendingCount.Should().BeLessThanOrEqualTo(TruncatedToolCallGuard.MaxPending,
            "异常路径不能把登记表撑爆");
    }

    [Fact]
    public void BlockText_TellsTheModelItWasNotExecuted_AndToResendComplete()
    {
        var text = TruncatedToolCallGuard.BlockText("WriteFile");

        text.Should().Contain("WriteFile");
        text.Should().Contain("未执行", "模型必须知道副作用没发生，否则会假设已完成");
        text.Should().Contain("重发", "只说不执行不够，要给出下一步动作");
        text.Should().Contain("retryable=yes");
    }

    [Fact]
    public void StaleEntries_ArePruned()
    {
        TruncatedToolCallGuard.Clear();
        var longAgo = DateTime.UtcNow - TimeSpan.FromMinutes(30);
        TruncatedToolCallGuard.Mark(["old"], "T", longAgo);

        // 任何一次访问都会先清理过期项：半小时前的 CallId 不可能还能匹配到新调用
        TruncatedToolCallGuard.TryConsume("old", out _).Should().BeFalse();
        TruncatedToolCallGuard.PendingCount.Should().Be(0);
    }
}
