using System.IO;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// run 注册表（2026-11-29，MAF §4.2 durable run 的读侧）。
///
/// <para>它**不新写账本**，而是从事件日志推导。所以要钉住两件事：</para>
/// <para>1. 状态判定必须对——"有 start 没 end" 是 interrupted（进程被杀），
/// 不是 completed。把这类误报成成功，线上就永远发现不了"任务悄悄没跑完"。</para>
/// <para>2. 增量读取的序号必须能接上——少一条/重一条都会让前端状态错位。</para>
/// </summary>
public class RunRegistryTests
{
    private const string Sid = "runs-test";

    // ── 纯逻辑：状态折叠 ─────────────────────────────────────────────────

    [Fact]
    public void Summarize_NoEvents_ReturnsNull()
        => RunRegistry.Summarize(Sid, []).Should().BeNull();

    [Fact]
    public void Summarize_TurnWithoutEnd_IsInterrupted()
    {
        // 有 turn/start、没有 turn/end = 进程在跑的过程中被带走
        var events = new List<AgentTurnRecord>
        {
            new() { Kind = AgentLogKind.TurnStart, RunId = "r1", At = DateTimeOffset.Now.AddMinutes(-2) },
            new() { Kind = AgentLogKind.ToolCall, RunId = "r1", ToolName = "ReadFile", At = DateTimeOffset.Now.AddMinutes(-1) },
        };

        var summary = RunRegistry.Summarize(Sid, events)!;

        summary.Status.Should().Be(RunStatus.Interrupted,
            "把\"没跑完\"误报成成功，线上就永远发现不了任务悄悄断了");
        summary.RunId.Should().Be("r1");
        summary.EndedAt.Should().BeNull();
        summary.ToolCalls.Should().Be(1);
    }

    [Fact]
    public void Summarize_TurnEndWithNone_IsCompleted()
    {
        var events = new List<AgentTurnRecord>
        {
            new() { Kind = AgentLogKind.TurnStart, RunId = "r2", At = DateTimeOffset.Now.AddMinutes(-3) },
            new() { Kind = AgentLogKind.TurnEnd, RunId = "r2", StopReason = "None", DurationMs = 1234, ToolCalls = 2, At = DateTimeOffset.Now },
        };

        var summary = RunRegistry.Summarize(Sid, events)!;

        summary.Status.Should().Be(RunStatus.Completed);
        summary.EndedAt.Should().NotBeNull();
        summary.DurationMs.Should().Be(1234);
        summary.ToolCalls.Should().Be(2);
    }

    [Theory]
    [InlineData("NoFinalAnswer")]
    [InlineData("BudgetExhausted")]
    [InlineData("ToolError")]
    public void Summarize_TurnEndWithStopReason_IsFailed(string stopReason)
    {
        var events = new List<AgentTurnRecord>
        {
            new() { Kind = AgentLogKind.TurnStart, RunId = "r3", At = DateTimeOffset.Now.AddMinutes(-1) },
            new() { Kind = AgentLogKind.TurnEnd, RunId = "r3", StopReason = stopReason, At = DateTimeOffset.Now },
        };

        RunRegistry.Summarize(Sid, events)!.Status.Should().Be(RunStatus.Failed);
    }

    [Fact]
    public void Summarize_OnlyLastTurnIsReported()
    {
        // 两轮：第一轮正常结束，第二轮还在跑 —— 注册表要报"最新那一轮"
        var now = DateTimeOffset.Now;
        var events = new List<AgentTurnRecord>
        {
            new() { Kind = AgentLogKind.TurnStart, RunId = "old", At = now.AddMinutes(-10) },
            new() { Kind = AgentLogKind.TurnEnd, RunId = "old", StopReason = "None", At = now.AddMinutes(-9) },
            new() { Kind = AgentLogKind.TurnStart, RunId = "new", At = now.AddMinutes(-1) },
        };

        var summary = RunRegistry.Summarize(Sid, events)!;

        summary.RunId.Should().Be("new");
        summary.Status.Should().Be(RunStatus.Interrupted);
    }

    [Fact]
    public void Summarize_WindowWithoutTurnStart_IsMarkedTruncatedNotFaked()
    {
        // 窗口里只剩 tool/call + turn/end（turn/start 被窗口截掉了）
        var events = new List<AgentTurnRecord>
        {
            new() { Kind = AgentLogKind.ToolCall, ToolName = "ReadFile", At = DateTimeOffset.Now.AddSeconds(-5) },
            new() { Kind = AgentLogKind.TurnEnd, RunId = "r9", StopReason = "None", At = DateTimeOffset.Now },
        };

        var summary = RunRegistry.Summarize(Sid, events)!;

        summary.WindowTruncated.Should().BeTrue("头被截了就要说出来，而不是拿一个残缺的 run 冒充完整");
        summary.Status.Should().Be(RunStatus.Unknown);
    }

    // ── 真实文件：List + 增量读取 ────────────────────────────────────────

    [Fact]
    public void List_FindsInterruptedRunFromTheEventFile()
    {
        var root = NewTempDir();
        try
        {
            var sid = "sess-" + Guid.NewGuid().ToString("N")[..8];
            AgentSessionLog.BeginRun(sid, root);        // 只开不收 → interrupted

            var runs = RunRegistry.List(rootDir: root);

            var mine = runs.Single(r => r.SessionId == sid);
            mine.Status.Should().Be(RunStatus.Interrupted,
                "进程被杀留下的正是这种记录，注册表要能把它认出来");
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void List_FindsCompletedRun_AndIgnoresMessagesFiles()
    {
        var root = NewTempDir();
        try
        {
            var sid = "sess-" + Guid.NewGuid().ToString("N")[..8];
            var runId = AgentSessionLog.BeginRun(sid, root);
            AgentSessionLog.RecordEnd(sid, new AgentTurnRecord
            {
                Kind = AgentLogKind.TurnEnd,
                RunId = runId,
                At = DateTimeOffset.Now,
                StopReason = "None",
                ToolCalls = 3,
            }, root);

            // 消息正文文件不能被当成会话（否则列表里会多出一条"没有事件"的假会话）
            File.WriteAllText(Path.Combine(root, sid + ".messages.jsonl"), "{\"kind\":\"message\"}\n");

            var runs = RunRegistry.List(rootDir: root);

            runs.Select(r => r.SessionId).Should().Contain(sid);
            runs.Should().NotContain(r => r.SessionId.Contains("messages"));
            runs.Single(r => r.SessionId == sid).Status.Should().Be(RunStatus.Completed);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void ReadEventsSince_PagesWithoutDroppingOrDuplicating()
    {
        var root = NewTempDir();
        try
        {
            var sid = "sess-" + Guid.NewGuid().ToString("N")[..8];
            AgentSessionLog.BeginRun(sid, root);
            AgentSessionLog.RecordTool(sid, null, AgentLogKind.ToolCall, "ReadFile", "c1", root);
            AgentSessionLog.RecordTool(sid, null, AgentLogKind.ToolResult, "ReadFile", "c1", root);

            var page1 = RunRegistry.ReadEventsSince(sid, 0, 2, out var next1, root);
            page1.Should().HaveCount(2);
            next1.Should().Be(2);

            var page2 = RunRegistry.ReadEventsSince(sid, next1, 10, out var next2, root);
            page2.Should().HaveCount(1, "总共 3 条事件，第二页只剩 1 条");
            next2.Should().Be(3);

            // 越界的 since 不该抛，也不该重复吐数据
            var page3 = RunRegistry.ReadEventsSince(sid, 99, 10, out var next3, root);
            page3.Should().BeEmpty();
            next3.Should().Be(3, "next 要回真实的总条数，前端才能继续轮询");
        }
        finally { TryDelete(root); }
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-runs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
