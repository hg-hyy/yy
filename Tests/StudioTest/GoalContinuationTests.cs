using Agent.Middlewares;
using Agent.Tools;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// G10：验收驱动的自动续跑（2026-12-07）。
///
/// <para><b>要解决的</b>：设了目标的多步任务，模型说完一段就停，目标没达成也没报错，
/// 用户只能手动打"继续"，每段都要守着点一下。</para>
///
/// <para><b>为什么不能无条件续跑</b>：`AgentGoalStore` 原本明确写着"刻意不自动续跑，
/// 在无人在场的桌面产品里就是失控的定时炸弹"。那个判断是对的 —— 但它针对的是"任何对话"。
/// 这里的边界窄得多：只有**显式设过目标**才续，额度**落盘累计**，用完就停。
/// 这组测试钉的就是这些边界。</para>
/// </summary>
public class GoalContinuationTests : IDisposable
{
    private readonly string _root;
    private readonly GoalTools _tools;

    public GoalContinuationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-goal-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _tools = new GoalTools(() => "s1", _root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* 清理失败不影响结论 */ }
    }

    // ── 不该续的情况 ──────────────────────────────────────────────────────

    [Fact]
    public void No_goal_means_no_continuation()
    {
        // ★ 这条最重要：没设目标 = 普通对话，绝不能自动续跑
        AgentGoalStore.TryRecordContinuation("s1", _root).Should().BeNull();
    }

    [Fact]
    public void Zero_budget_disables_continuation()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 5, maxContinuations: 0);

        AgentGoalStore.TryRecordContinuation("s1", _root)
            .Should().BeNull("maxContinuations=0 是用户明确关掉自动续跑");
    }

    [Fact]
    public void Blocked_goal_is_not_continued()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 5);
        _tools.GoalBlocked("缺权限");

        AgentGoalStore.TryRecordContinuation("s1", _root)
            .Should().BeNull("模型已经明确说卡住了，再续跑只会原地打转");
    }

    [Fact]
    public void Completed_goal_is_not_continued()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 5);
        _tools.GoalComplete();

        AgentGoalStore.TryRecordContinuation("s1", _root)
            .Should().BeNull("收尾了就删了 goal，续跑自然停");
    }

    [Fact]
    public void Exhausted_round_budget_is_not_continued()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 2);

        // 把轮次预算吃满
        AgentGoalStore.TryConsumeRound("s1", _root);
        AgentGoalStore.TryConsumeRound("s1", _root);

        AgentGoalStore.TryRecordContinuation("s1", _root)
            .Should().BeNull("预算已尽，续跑只会立刻撞预算，白跑一轮");
    }

    // ── 该续的情况 ────────────────────────────────────────────────────────

    [Fact]
    public void Active_goal_is_continued_and_counted()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 10, maxContinuations: 3);

        var first = AgentGoalStore.TryRecordContinuation("s1", _root);

        first.Should().NotBeNull();
        first!.ContinuationsUsed.Should().Be(1, "返回的是记账后的快照");
        first.MaxContinuations.Should().Be(3);
    }

    [Fact]
    public void Continuation_count_persists_across_calls()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 10, maxContinuations: 2);

        AgentGoalStore.TryRecordContinuation("s1", _root).Should().NotBeNull();
        AgentGoalStore.TryRecordContinuation("s1", _root).Should().NotBeNull();

        // ★ 第三次必须被拒。如果额度只在单次调用内计数，这里会一直 true ——
        //   用户每说一句话都重新获得额度，等于"每次聊天都被强行续跑"。
        AgentGoalStore.TryRecordContinuation("s1", _root).Should().BeNull("额度用完就不再续");

        AgentGoalStore.Load("s1", _root)!.ContinuationsUsed.Should().Be(2, "落盘累计");
    }

    // ── 验收条件 ──────────────────────────────────────────────────────────

    [Fact]
    public void Acceptance_is_stored_and_rendered()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 8, acceptance: "三个用例文件都已生成\n报告里有结论段");

        var goal = AgentGoalStore.Load("s1", _root);
        goal!.Acceptance.Should().Contain("三个用例文件都已生成");

        AgentGoalStore.Render(goal).Should().Contain("验收条件")
            .And.Contain("报告里有结论段", "模型调 GoalStatus 时要能看到自检清单");
    }

    [Fact]
    public void Render_shows_continuation_quota()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 8, maxContinuations: 3);
        AgentGoalStore.TryRecordContinuation("s1", _root);

        AgentGoalStore.Render(AgentGoalStore.Load("s1", _root))
            .Should().Contain("自动续跑 1/3", "模型得知道还能自己续几次，才知道「现在能停」和「必须收尾」的区别");
    }

    [Fact]
    public void Continuation_message_lists_three_exits()
    {
        _tools.GoalBegin("写三个用例", maxRounds: 8, acceptance: "文件都在");
        var goal = AgentGoalStore.TryRecordContinuation("s1", _root)!;

        var msg = GoalContinuationPolicy.BuildMessage(goal);

        msg.Should().Contain("GoalComplete", "完成的出路");
        msg.Should().Contain("GoalBlocked", "卡住的出路");
        msg.Should().Contain("不要重复已经完成的步骤", "续跑最大的风险是模型把做完的再做一遍");
        msg.Should().Contain("不是用户新说的话", "否则模型会当成用户在催它，语气与行为都变形");
        msg.Should().Contain("文件都在", "验收条件要原样重述给模型自检");
    }

    // ── 接线 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Service_continues_only_after_real_work()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"));

        src.Should().Contain("TryRecordContinuation", "续跑必须真的接进主循环");

        // ★ toolCallCount > 0：设了目标后用户顺口问"今天几号"，模型不调工具直接答完就停，
        //   那时目标还没收尾 —— 不拦就会对它说"继续做那个目标"，用户莫名其妙。
        src.Should().Contain("toolCallCount > 0",
            "纯问答/闲聊不该被续跑：本次调用一个工具都没跑就不续");
    }

    [Fact]
    public void Goal_tool_exposes_acceptance_and_quota()
    {
        // 工具 schema 里必须真的有这两个参数，否则模型写不出来（等于功能不存在）
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "GoalTools.cs"));

        src.Should().Contain("acceptance");
        src.Should().Contain("maxContinuations");
    }
}
