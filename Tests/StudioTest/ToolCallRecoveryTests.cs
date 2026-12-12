using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 崩溃 / 取消后「孤立 tool_call」恢复的看门人（2026-11-15，借鉴 dsh
/// <c>session/src/repair.ts</c> 的 openTurnClosers）。
///
/// 两条必须成立的边界：
///   ① 只有**日志明确判定为未闭合 run** 的 callId 才补结果（正常工具循环零误伤）；
///   ② 补的是 error 结果且**一次性消费**，绝不出现重复 tool 消息 / 伪造成功。
/// </summary>
public class ToolCallRecoveryTests : IDisposable
{
    private static ChatMessage Call(string id, string name = "ReadFile")
        => new(ChatRole.Assistant,
            new List<AIContent> { new FunctionCallContent(id, name, new Dictionary<string, object?>()) });

    private static ChatMessage Result(string id, string text = "ok")
        => new(ChatRole.Tool, new List<AIContent> { new FunctionResultContent(id, text) });

    private static ChatMessage Plain(string text) => new(ChatRole.User, text);

    public ToolCallRecoveryTests() => ToolCallRecovery.Clear();
    public void Dispose() => ToolCallRecovery.Clear();

    [Fact]
    public void Register_And_Apply_InsertsErrorResultRightAfterTheCall()
    {
        ToolCallRecovery.Register(new[] { "c1" });
        var history = new List<ChatMessage> { Plain("开始"), Call("c1"), Plain("重新提问") };

        var messages = ToolCallRecovery.Apply(history, out var applied);

        applied.Should().Equal("c1");
        messages.Should().HaveCount(4);
        messages[2].Role.Should().Be(ChatRole.Tool, "tool 结果必须紧跟 assistant(tool_calls)");
        var result = messages[2].Contents.OfType<FunctionResultContent>().Single();
        result.CallId.Should().Be("c1");
        result.Result?.ToString().Should().Contain("TOOL_OUTCOME_UNKNOWN")
            .And.Contain("不要盲目重放", "文案必须带 dsh 的重试纪律，不能只说「失败」");
        ToolCallPairGuard.IsPaired(messages).Should().BeTrue("补完结果后必须已是合法配对");
        ToolCallRecovery.PendingCount.Should().Be(0, "登记是一次性消费");
    }

    [Fact]
    public void Apply_WithoutRegistration_IsNoOp_AndKeepsSameReference()
    {
        ToolCallRecovery.Clear();
        var history = new List<ChatMessage> { Plain("开始"), Call("c1") };

        var messages = ToolCallRecovery.Apply(history, out var applied);

        applied.Should().BeEmpty();
        messages.Should().BeSameAs(history, "正常工具循环零开销：不许重建列表，否则会破坏 Guard 的引用语义");
    }

    [Fact]
    public void Apply_WhenRealResultExists_ConsumesWithoutDuplicating()
    {
        ToolCallRecovery.Register(new[] { "c2" });
        var history = new List<ChatMessage> { Plain("开始"), Call("c2"), Result("c2") };

        var messages = ToolCallRecovery.Apply(history, out var applied);

        applied.Should().BeEmpty("框架已经补了真实结果，日志的判定必须让位");
        messages.Should().HaveCount(3);
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Should().ContainSingle();
        ToolCallRecovery.PendingCount.Should().Be(0);
    }

    [Fact]
    public void Apply_IsOneShot_SecondRequestDoesNotRepeatTheError()
    {
        ToolCallRecovery.Register(new[] { "c1" });
        var history = new List<ChatMessage> { Call("c1"), Plain("再问一次") };

        var first = ToolCallRecovery.Apply(history, out var applied1);
        var second = ToolCallRecovery.Apply(first, out var applied2);

        applied1.Should().Equal("c1");
        applied2.Should().BeEmpty();
        second.Should().HaveCount(3);
        second.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Should().ContainSingle();
    }

    [Fact]
    public void Register_ReplacesPreviousBatch_AndSkipsEmptyIds()
    {
        ToolCallRecovery.Register(new[] { "a", "", "  ", "b" });
        ToolCallRecovery.PendingCount.Should().Be(2);

        ToolCallRecovery.Register(new[] { "c" });
        ToolCallRecovery.PendingCount.Should().Be(1, "只认最近一次恢复，旧残留不能跨 run 累积");
    }

    [Fact]
    public void Register_CapsPendingAtMax()
    {
        ToolCallRecovery.Register(Enumerable.Range(0, ToolCallRecovery.MaxPending + 50)
            .Select(i => $"call-{i}"));
        ToolCallRecovery.PendingCount.Should().Be(ToolCallRecovery.MaxPending);
    }

    [Fact]
    public void CloseInterruptedRun_ReturnsUnansweredCalls_AndClosesTheLog()
    {
        var root = NewTempRoot();
        try
        {
            var runId = AgentSessionLog.BeginRun("s1", root);
            AgentSessionLog.RecordTool("s1", runId, AgentLogKind.ToolCall, "ReadFile", "call-1", root);
            AgentSessionLog.RecordTool("s1", runId, AgentLogKind.ToolCall, "WriteFile", "call-2", root);
            AgentSessionLog.RecordTool("s1", runId, AgentLogKind.ToolResult, "ReadFile", "call-1", root);

            var pending = AgentSessionLog.CloseInterruptedRun("s1", root);

            pending.Should().ContainSingle("call-1 已有结果，只有 call-2 是真的悬空")
                .Which.Should().Be("call-2");
            var events = AgentSessionLog.ReadEvents("s1", root);
            events[^1].Kind.Should().Be(AgentLogKind.TurnEnd);
            events[^1].StopReason.Should().Be("interrupted");
            events[^2].Kind.Should().Be(AgentLogKind.ToolResult);
            events[^2].CallId.Should().Be("call-2");
            events[^2].NoticeCode.Should().Be("TOOL_OUTCOME_UNKNOWN");
            AgentSessionLog.LastOpenRunId("s1", root).Should().BeNull("日志必须收成合法前缀");

            var count = events.Count;
            AgentSessionLog.CloseInterruptedRun("s1", root).Should().BeEmpty("已闭合的日志幂等");
            AgentSessionLog.ReadEvents("s1", root).Should().HaveCount(count, "重复调用不许再追加");
        }
        finally { DeleteTempRoot(root); }
    }

    [Fact]
    public void CloseInterruptedRun_ClosedLog_IsUntouched()
    {
        var root = NewTempRoot();
        try
        {
            AgentSessionLog.BeginRun("s2", root);
            AgentSessionLog.RecordEnd("s2", new AgentTurnRecord { At = DateTimeOffset.Now }, root);
            var before = AgentSessionLog.ReadEvents("s2", root).Count;

            AgentSessionLog.CloseInterruptedRun("s2", root).Should().BeEmpty();
            AgentSessionLog.ReadEvents("s2", root).Should().HaveCount(before, "一个字节都不该写");
        }
        finally { DeleteTempRoot(root); }
    }

    [Fact]
    public void Recovery_IsWiredBeforeBeginRun_AndBeforePairGuard()
    {
        var service = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"));
        service.Should().Contain("CloseInterruptedRun(");
        service.Should().Contain("Middlewares.ToolEffectLedger.Advise",
            "★ 2026-11-16 副作用账本：恢复时必须按工具语义给不同纪律（只读可重试 / 有副作用先核实）");
        service.Should().Contain("ToolCallRecovery.Register(",
            "恢复登记仍必须在；变量从 pending 改为 enriched 后按方法名前缀断言，不再钉死变量名");
        service.IndexOf("CloseInterruptedRun(", StringComparison.Ordinal)
            .Should().BeLessThan(service.IndexOf("AgentSessionLog.BeginRun(sid)", StringComparison.Ordinal),
                "先闭环旧 run 再写新 turn/start，否则永远找不到未闭合的那一轮");

        var middlewares = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Middlewares", "AgentMiddlewares.cs"));
        middlewares.Should().Contain("ToolCallRecovery.Apply(result");
        middlewares.IndexOf("ToolCallRecovery.Apply(result", StringComparison.Ordinal)
            .Should().BeLessThan(middlewares.IndexOf("ToolCallPairGuard.Repair(result)", StringComparison.Ordinal),
                "补结果必须排在配对闸门之前，否则调用会先被成对删掉");
    }

    private static string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ts-repair-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch { /* 测试临时目录清理失败不影响断言 */ }
    }
}
