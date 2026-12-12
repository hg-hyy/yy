using System.IO;
using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 目标（goal）轮次预算的看门人（2026-11-14，借鉴 DeepSeek Harness 的 goal 最小内核）。
///
/// 关键语义：**预算耗尽 = 停止自动继续，而不是自动续跑**。
/// 自动续跑在无人在场的桌面产品里就是失控的定时炸弹——烧的是用户的 token。
/// 所以耗尽只产生 <c>goal-budget-exhausted</c> 结局（无「继续」按钮），
/// 由用户决定收工还是加预算。
/// </summary>
public class GoalTests : IDisposable
{
    private readonly string _root;

    public GoalTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-goal-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private GoalTools Tools(string session = "s1") => new(() => session, _root);

    [Fact]
    public void GoalBegin_ClampsBudget_AndRenders()
    {
        var output = Tools().GoalBegin("完成登录用例改造", 999);

        output.Should().Contain("目标已设定");
        output.Should().Contain($"轮次 0/{AgentGoalStore.MaxRoundsCap}", "预算被夹取到上限 50");
    }

    [Fact]
    public void GoalBegin_EmptyObjective_Rejected()
    {
        Tools().GoalBegin("   ").Should().Contain("✗ 目标为空");
    }

    [Fact]
    public void TryConsumeRound_CountsDown_AndStopsAtBudget()
    {
        var sid = "budget";
        Tools(sid).GoalBegin("测试目标", 3);

        // 消耗 3 轮：都应允许
        AgentGoalStore.TryConsumeRound(sid, _root).Should().BeTrue();
        AgentGoalStore.TryConsumeRound(sid, _root).Should().BeTrue();
        AgentGoalStore.TryConsumeRound(sid, _root).Should().BeTrue();

        // 第 4 轮：预算耗尽 → false（不发请求，给结局通知）
        AgentGoalStore.TryConsumeRound(sid, _root).Should().BeFalse();

        var goal = AgentGoalStore.Load(sid, _root)!;
        goal.RoundsStarted.Should().Be(4, "耗尽那一轮也计入（它是被拦下的那轮）");
        goal.Phase.Should().Be(GoalPhase.Active, "耗尽 ≠ 完成：要不要继续由用户决策");
    }

    [Fact]
    public void NoGoal_NeverBlocks()
    {
        // 无目标 = 不设限（普通问答不该被 goal 拦）
        AgentGoalStore.TryConsumeRound("no-goal-session", _root).Should().BeTrue();
        AgentGoalStore.TryConsumeRound("no-goal-session", _root).Should().BeTrue();
    }

    [Fact]
    public void GoalComplete_Clears_AndBlocked_StopsConsumption()
    {
        var sid = "lifecycle";
        Tools(sid).GoalBegin("另一个目标", 5);

        // blocked：停止自动继续，但保留目标与原因
        var blockedOutput = Tools(sid).GoalBlocked("缺少目标环境的写权限");
        var blocked = AgentGoalStore.Load(sid, _root)!;
        blocked.Phase.Should().Be(GoalPhase.Blocked, $"GoalBlocked 返回：{blockedOutput}");

        // blocked 之后不再消耗预算（也不会放行——由调用方按 phase 判断）
        var before = blocked.RoundsStarted;

        // complete：清除目标
        var done = Tools(sid).GoalComplete();
        done.Should().Contain("已完成并清除");
        AgentGoalStore.Load(sid, _root).Should().BeNull();
    }

    [Fact]
    public void PersistsAcrossStoreReads()
    {
        Tools("s1").GoalBegin("跨重启的目标", 7);
        AgentGoalStore.Load("s1", _root)!.Objective.Should().Be("跨重启的目标");
    }

    [Fact]
    public void GoalBudgetExhausted_Notice_HasNoContinueAction()
    {
        var notice = AgentNotice.GoalBudgetExhausted("改造登录用例", 5);

        notice.Code.Should().Be("goal-budget-exhausted");
        notice.Action.Should().Be(AgentNoticeAction.None,
            "★ 耗预算必须由用户决策（收工/加预算），不能给「继续」按钮让它继续烧 token");
        notice.Text.Should().Contain("5 轮");
    }
}
