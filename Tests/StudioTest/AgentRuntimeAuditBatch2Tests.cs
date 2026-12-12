using Agent.Middlewares;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-15 运行时审计「第二批」修复的回归看门人。
/// 覆盖 L1（maxTurns 硬闸）与 L2（无终答结局）——这两条是**行为**改动，
/// 不钉住的话下次有人调预算或改收尾逻辑会静默退回去。
/// </summary>
public class AgentRuntimeAuditBatch2Tests
{
    // ────────────────────────────────────────────────────────────────
    // L1：子 Agent 的 maxTurns 必须是真的会拦人的闸门
    // 旧实现只把它写进提示词，实际天花板是 FICC 的常量 40
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void RunBudget_MaxIterationsOverride_BlocksAtConfiguredTurn()
    {
        RunBudgetGuard.Reset();
        try
        {
            RunBudgetGuard.Begin("unit-test", maxIterations: 3);

            // 前两轮放行（参数不同，避开「同参重复」那条判据）
            RunBudgetGuard.TryBlock("T", "{\"a\":1}", 1, out _, out _).Should().BeFalse();
            RunBudgetGuard.TryBlock("T", "{\"a\":2}", 2, out _, out _).Should().BeFalse();

            // 第 3 轮到达上限（判据是 >=，不是 >）—— 这一条正是 L8 的死条款修复
            var blocked = RunBudgetGuard.TryBlock("T", "{\"a\":3}", 3, out var text, out var terminate);

            blocked.Should().BeTrue("maxTurns=3 时第 3 轮就该收尾");
            terminate.Should().BeTrue("轮次超限要顺带结束循环，不能只是拦这一次调用");
            text.Should().Contain("3 轮上限");
        }
        finally
        {
            RunBudgetGuard.Reset();
        }
    }

    [Fact]
    public void RunBudget_DefaultBudgetStillAllowsEarlyTurns()
    {
        // 回归：加上 override 参数后，不传它时必须仍用全局默认（不能变成 0/立即拦）
        RunBudgetGuard.Reset();
        try
        {
            RunBudgetGuard.Begin("unit-test");

            RunBudgetGuard.TryBlock("T", "{\"a\":1}", 1, out _, out _).Should().BeFalse();
            RunBudgetGuard.TryBlock("T", "{\"a\":2}", 2, out _, out _).Should().BeFalse();
        }
        finally
        {
            RunBudgetGuard.Reset();
        }
    }

    // ────────────────────────────────────────────────────────────────
    // L2：跑过工具却一个字没说 —— 必须是一个可识别的结局，不是 Completed
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void NoFinalAnswer_IsAStoppedOutcomeWithNotice()
    {
        var outcome = AgentRunOutcome.NoFinalAnswer();

        outcome.Status.Should().Be(AgentRunStatus.Stopped);
        outcome.StopReason.Should().Be(AgentStopReason.NoFinalAnswer);
        outcome.Notice.Should().NotBeNull();
        outcome.Notice!.Code.Should().Be("no-final-answer");
        outcome.IsNormal.Should().BeFalse("无终答不是正常结束，UI 要能据此出提示条");
    }

    [Fact]
    public void NoFinalAnswer_IsContinuable()
    {
        // 工具结果都还在上下文里，让模型接着说一遍通常就能收尾
        AgentRunOutcome.NoFinalAnswer().CanContinue.Should().BeTrue();
    }

    [Fact]
    public void NoFinalAnswer_IsDistinctFromCancelled()
    {
        // 两者都是 Stopped，但语义与提示必须分开：
        // 取消是用户主动，无终答是模型没交付 —— 混在一起 UI 就说不清发生了什么。
        var noAnswer = AgentRunOutcome.NoFinalAnswer();
        var cancelled = AgentRunOutcome.Cancelled();

        noAnswer.StopReason.Should().NotBe(cancelled.StopReason);
        noAnswer.Notice!.Code.Should().NotBe(cancelled.Notice!.Code);
        noAnswer.Notice.Level.Should().NotBe(cancelled.Notice.Level, "取消是 info，无终答是 warning");
    }
}
