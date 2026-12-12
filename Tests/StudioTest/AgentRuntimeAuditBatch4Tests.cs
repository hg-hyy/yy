// ─────────────────────────────────────────────────────────────────────────────
// AgentRuntimeAuditBatch4Tests —— 第四批（L4 / L6 / L7）的静态看门人。
//
// 这三条都埋在 `AgentService` 的大方法里，行为测试要真跑流式循环才看得见；
// 但它们的**形状**极好钉：一个计数、一次归零调用、一个标志位读写。
// 静态断言的价值：把"修好又被改回去"变成一条红，而不是线上莫名禁写 / 进度不回调。
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Text;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class AgentRuntimeAuditBatch4Tests
{
    private static string AgentServiceSource()
        => File.ReadAllText(
                Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"),
                Encoding.UTF8)
            .Replace("\r\n", "\n");

    // ── L4：「本轮」与「整轮」两个口径必须分开 ─────────────────────────────

    [Fact]
    public void L4_AutoContinueUsesPerRoundCounter()
    {
        var src = AgentServiceSource();

        src.Should().Contain("int roundToolCalls = 0;", "必须有一个「本轮」计数器");
        src.Should().Contain("if (truncatedThisRound && roundToolCalls == 0 && autoContinueLeft > 0)",
            "自动续写的判据只能用本轮计数——用整轮累计会造成永久禁写");
        src.Should().NotContain("truncatedThisRound && toolCallCount == 0",
            "整轮累计 + 判本轮 = L4 原样复现");
        src.Should().Contain("roundToolCalls = 0;", "每轮循环头要清零");
    }

    // ── L6：两条路径必须调同一份归零 ─────────────────────────────────────

    [Fact]
    public void L6_BothPathsResetPerRunState()
    {
        var src = AgentServiceSource();

        src.Should().Contain("private void ResetPerRunState()",
            "实例态归零要收敛成一个方法，否则两条路径迟早漂移");

        // ★★★ 2026-12-04（P0-2 循环合一）：只剩一个 run 外壳，所以**只允许一处**调用。
        //   旧断言是"≥2"，那是双外壳时代的形状；现在多一处反而说明又分叉了。
        var calls = 0;
        var idx = 0;
        while ((idx = src.IndexOf("ResetPerRunState();", idx, System.StringComparison.Ordinal)) >= 0)
        {
            calls++;
            idx += 1;
        }

        calls.Should().Be(1, "只允许一处：非流式走流式外壳，不再有自己的归零点");

        var streaming = src.IndexOf("public async Task SendStreamingAsync", System.StringComparison.Ordinal);
        streaming.Should().BeGreaterThan(-1);
        var resetInStreaming = src.IndexOf("ResetPerRunState();", streaming, System.StringComparison.Ordinal);
        resetInStreaming.Should().BeGreaterThan(streaming,
            "流式路径必须也归零（旧实现只清 _steerAppliedCount，是本条的根因）");
    }

    // ── L7：审批期间 watchdog 必须让位 ───────────────────────────────────

    [Fact]
    public void L7_StallWatchdogSkipsWhileApprovalIsPending()
    {
        var src = AgentServiceSource();

        src.Should().Contain("private int _approvalPending;");
        src.Should().Contain("if (Volatile.Read(ref _approvalPending) != 0)");
        src.Should().Contain("Interlocked.Exchange(ref _approvalPending, 1);");
        src.Should().Contain("Interlocked.Exchange(ref _approvalPending, 0);");

        // 置位/复位必须成对出现在同一段 try/finally 里 —— 漏复位会让 watchdog 永久失明
        var set = src.IndexOf("Interlocked.Exchange(ref _approvalPending, 1);", System.StringComparison.Ordinal);
        var clear = src.IndexOf("Interlocked.Exchange(ref _approvalPending, 0);", set, System.StringComparison.Ordinal);
        var finallyIdx = src.IndexOf("finally", set, System.StringComparison.Ordinal);

        clear.Should().BeGreaterThan(set, "置位之后必须有复位");
        finallyIdx.Should().BeLessThan(clear, "复位要放在 finally 里（弹窗抛异常也必须复位）");
    }
}
