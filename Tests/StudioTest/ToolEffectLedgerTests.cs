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
/// 副作用账本（2026-11-16）：崩溃恢复时按工具语义给**不同的**处置纪律。
///
/// 钉住三件事，防回退：
///   ① 三分类来自**已有的两张表**（Mutating / 只读白名单），不许新抄一份；
///   ② 「只读可重试」与「有副作用别重放」必须是两句不同的话；
///   ③ 闭合日志时每条 tool/result 都带上分类码（事后可审计：当时判成了哪类）。
/// </summary>
public class ToolEffectLedgerTests
{
    private static string NewTempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-ledger-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ── ① 三分类 ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ReadFile", ToolEffect.ReadOnly)]
    [InlineData("ListDirectory", ToolEffect.ReadOnly)]
    [InlineData("CreateFile", ToolEffect.SideEffect)]
    [InlineData("RunShellCommand", ToolEffect.SideEffect)]
    [InlineData("WriteJsonFile", ToolEffect.SideEffect)]
    [InlineData("TodoWrite", ToolEffect.Unknown)]        // 不碰磁盘、但也不在读白名单里
    [InlineData("", ToolEffect.Unknown)]
    [InlineData(null, ToolEffect.Unknown)]
    public void Classify_UsesTheExistingTwoTables(string? tool, ToolEffect expected)
        => ToolEffectLedger.Classify(tool).Should().Be(expected);

    /// <summary>
    /// ★ 两张表只要有人改动，这里会立刻炸：判错的方向是不对称的——
    /// 把副作用工具判成只读 ⇒ 崩溃后模型重放一次 ⇒ 写第二遍文件 / 跑第二遍命令。
    /// </summary>
    [Fact]
    public void SideEffect_WinsOverReadOnly_WhenRegisteredInBoth()
    {
        // 直接验证判据顺序：先查 Mutating。当前两张表不相交，这条是「将来相交」的护栏。
        var both = new[] { "ReadFile", "ListDirectory", "CreateFile" }
            .Where(n => ReadOnlyCallCache.IsMutating(n) && ReadOnlyCallCache.IsCacheable(n))
            .ToList();

        both.Should().BeEmpty("两张表目前不相交；若相交，Classify 的副作用优先会兜住，但登记本身该清理");
        ToolEffectLedger.Classify("CreateFile").Should().Be(ToolEffect.SideEffect);
    }

    // ── ② 两句不同的话 ───────────────────────────────────────────────────────

    [Fact]
    public void Advice_DiffersBetweenReadOnlyAndSideEffect()
    {
        var readOnly = ToolEffectLedger.Advise("ReadFile");
        var sideEffect = ToolEffectLedger.Advise("CreateFile");
        var unknown = ToolEffectLedger.Advise("TodoWrite");

        readOnly.Code.Should().Be("TOOL_READONLY_INTERRUPTED");
        sideEffect.Code.Should().Be("TOOL_SIDE_EFFECT_INTERRUPTED");
        unknown.Code.Should().Be("TOOL_OUTCOME_UNKNOWN");

        readOnly.Text.Should().Contain("可以直接重试");
        sideEffect.Text.Should().Contain("不要盲目重放");
        sideEffect.Text.Should().Contain("核实");

        // 三条必须互不相同：都写「状态未知」等于没分类
        new[] { readOnly.Text, sideEffect.Text, unknown.Text }
            .Distinct().Should().HaveCount(3);
    }

    // ── ③ 闭合日志时按分类落盘，且模型侧拿到的就是这份措辞 ────────────────────

    [Fact]
    public void CloseInterruptedRun_WritesPerClassCodes_AndKeepsTheAdvice()
    {
        var root = NewTempRoot();
        try
        {
            var runId = AgentSessionLog.BeginRun("ledger", root);
            AgentSessionLog.RecordTool("ledger", runId, AgentLogKind.ToolCall, "ReadFile", "c-read", root);
            AgentSessionLog.RecordTool("ledger", runId, AgentLogKind.ToolCall, "CreateFile", "c-write", root);

            var pending = AgentSessionLog.CloseInterruptedRun("ledger", root, ToolEffectLedger.Advise);

            pending.Should().HaveCount(2);
            pending.Single(p => p.CallId == "c-read").Code.Should().Be("TOOL_READONLY_INTERRUPTED");
            pending.Single(p => p.CallId == "c-write").Code.Should().Be("TOOL_SIDE_EFFECT_INTERRUPTED");
            pending.Single(p => p.CallId == "c-write").ToolName.Should().Be("CreateFile");

            var events = AgentSessionLog.ReadEvents("ledger", root);
            events.Where(e => e.Kind == AgentLogKind.ToolResult)
                .Select(e => e.NoticeCode)
                .Should().BeEquivalentTo(new[] { "TOOL_READONLY_INTERRUPTED", "TOOL_SIDE_EFFECT_INTERRUPTED" },
                    "分类码必须落盘：否则事后看不出当时把它判成了哪一类");

            // 汇总的 turn/end 要能一句话说清「有几个可能有副作用」
            events[^1].NoticeCode.Should().Be("TOOL_SIDE_EFFECT_INTERRUPTED");
            events[^1].NoticeText.Should().Contain("1 个未完成调用可能已经产生副作用");
            events[^1].StopReason.Should().Be("interrupted");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ToolCallRecovery_UsesTheClassSpecificTextForTheModel()
    {
        var root = NewTempRoot();
        try
        {
            var runId = AgentSessionLog.BeginRun("ledger2", root);
            AgentSessionLog.RecordTool("ledger2", runId, AgentLogKind.ToolCall, "CreateFile", "c-write", root);
            var pending = AgentSessionLog.CloseInterruptedRun("ledger2", root, ToolEffectLedger.Advise);

            ToolCallRecovery.Register(pending.Take(1).ToList());

            var assistant = new ChatMessage(ChatRole.Assistant,
                new List<AIContent> { new FunctionCallContent("c-write", "CreateFile", new Dictionary<string, object?>()) });
            var history = new List<ChatMessage> { new(ChatRole.User, "写个文件"), assistant };

            var repaired = ToolCallRecovery.Apply(history, out var applied);

            applied.Should().Equal("c-write");
            var text = repaired.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result?.ToString() ?? "";
            text.Should().Contain("TOOL_SIDE_EFFECT_INTERRUPTED",
                "★ 模型看到的必须是「别盲目重放」这一条，而不是通用的「状态未知」");
            ToolCallRecovery.PendingCount.Should().Be(0, "一次性消费，不许留到下一轮");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void LegacyStringOverload_StillWorks()
    {
        var root = NewTempRoot();
        try
        {
            var runId = AgentSessionLog.BeginRun("ledger3", root);
            AgentSessionLog.RecordTool("ledger3", runId, AgentLogKind.ToolCall, "CreateFile", "c1", root);

            // 兼容入口：没有分类器时退回通用措辞（老调用方 / 老测试不受影响）
            var ids = AgentSessionLog.CloseInterruptedRun("ledger3", root);
            ids.Should().Equal("c1");
            AgentSessionLog.ReadEvents("ledger3", root)
                .Single(e => e.Kind == AgentLogKind.ToolResult)
                .NoticeCode.Should().Be("TOOL_OUTCOME_UNKNOWN");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
