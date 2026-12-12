using Microsoft.Extensions.AI;
using Core.Services;
using System.Collections.Generic;
using System.ComponentModel;

namespace Agent.Tools;

/// <summary>
/// 目标（goal）工具：<c>GoalBegin</c> / <c>GoalStatus</c> / <c>GoalComplete</c> / <c>GoalBlocked</c>。
///
/// <para>借鉴 DeepSeek Harness 的 goal 子系统（最小内核）。解决的失败模式：
/// ① 长任务跨多轮丢锚点；② **无界自循环**——预算耗尽会触发
/// <c>goal-budget-exhausted</c> 结局并停止自动继续，由用户决策收工还是加预算。</para>
///
/// <para>实例类（与 <see cref="WorkingMemoryTools"/> 同模式）：按会话隔离，委托延迟取会话 id。</para>
/// </summary>
public sealed class GoalTools
{
    private readonly Func<string?> _sessionIdProvider;
    private readonly string? _rootDir;

    /// <param name="rootDir">测试用：覆盖落的根目录。生产调用方不传。</param>
    public GoalTools(Func<string?>? sessionIdProvider = null, string? rootDir = null)
    {
        _sessionIdProvider = sessionIdProvider ?? (static () => null);
        _rootDir = rootDir;
    }

    /// <summary>导出为可注册到 Agent 的函数集合。</summary>
    public IEnumerable<AIFunction> AsFunctions()
    {
        yield return AIFunctionFactory.Create(GoalBegin);
        yield return AIFunctionFactory.Create(GoalStatus);
        yield return AIFunctionFactory.Create(GoalComplete);
        yield return AIFunctionFactory.Create(GoalBlocked);
    }

    [Description(
        "为目标任务设定轮次预算（多步长任务用）。之后每次模型请求消耗一轮，" +
        "预算耗尽会自动停止并提示。防止无界自循环。maxRounds 建议按步骤数 + 余量估计（2~20）。" +
        "★ 设定后如果你停下但没有调用 GoalComplete/GoalBlocked，系统会自动让你继续" +
        "（最多 maxContinuations 次）—— 所以「做完了」必须显式收尾。")]
    public string GoalBegin(
        [Description("目标，一句话说清要达成什么（祈使句）")] string objective,
        [Description("轮次预算，默认 5，范围 2~50")] int maxRounds = 5,
        [Description("验收条件：做完的标志，逐条写（如「三个用例文件都已生成」「报告里有结论段」）。"
                     + "系统会在续跑时原样重述给你自检；留空则只按目标原文判断。")] string? acceptance = null,
        [Description("最多自动续跑几次，默认 3，范围 0~10。填 0 = 关掉自动续跑（长任务需要用户手动点继续）")]
        int maxContinuations = 3)
    {
        var obj = (objective ?? "").Trim();
        if (obj.Length == 0) return "✗ 目标为空，未设定。";

        var goal = new AgentGoal
        {
            Objective = obj,
            Acceptance = string.IsNullOrWhiteSpace(acceptance) ? null : acceptance!.Trim(),
            MaxRounds = Math.Clamp(maxRounds, AgentGoalStore.MinRounds, AgentGoalStore.MaxRoundsCap),
            MaxContinuations = Math.Clamp(maxContinuations, 0, AgentGoalStore.MaxContinuationsCap),
            Phase = GoalPhase.Active,
            Revision = 0, // 新目标从版本 0 起，后续每次乐观锁写入 +1
        };

        AgentGoalStore.Save(_sessionIdProvider(), goal, _rootDir);

        var note = goal.MaxContinuations > 0
            ? $"预算耗尽会自动停止；未收尾时最多自动续跑 {goal.MaxContinuations} 次"
            : "预算耗尽会自动停止；自动续跑已关闭";
        return $"✓ 目标已设定（{note}）\n" + AgentGoalStore.Render(goal);
    }

    [Description("读取当前目标与预算消耗情况。")]
    public string GoalStatus()
        => AgentGoalStore.Render(AgentGoalStore.Load(_sessionIdProvider(), _rootDir));

    [Description("标记目标已完成（清除目标）。全部步骤做完后调用。")]
    public string GoalComplete()
    {
        var sid = _sessionIdProvider();
        var goal = AgentGoalStore.Load(sid, _rootDir);
        if (goal is null) return "当前没有设定目标。";
        AgentGoalStore.Save(sid, null, _rootDir);
        return $"✓ 目标已完成并清除：{goal.Objective}（共耗 {goal.RoundsStarted}/{goal.MaxRounds} 轮）";
    }

    [Description(
        "标记目标受阻：遇到无法自行解决的问题（缺权限/缺依赖/需要用户决策）时调用。" +
        "这会停止自动继续，并把原因转达给用户。")]
    public string GoalBlocked(
        [Description("受阻原因，一句话说清卡在哪、需要用户做什么")] string reason)
    {
        var sid = _sessionIdProvider();
        var goal = AgentGoalStore.Load(sid, _rootDir);
        if (goal is null || goal.Phase != GoalPhase.Active) return "当前没有进行中的目标。";

        // ★ 乐观锁：并发下不覆盖别人刚推进的状态（例如同一轮里预算已被消耗）。
        var expected = goal.Revision;
        goal.Phase = GoalPhase.Blocked;
        goal.BlockReason = (reason ?? "").Trim();
        if (!AgentGoalStore.TrySave(sid, goal, expected, _rootDir))
            return "✗ 目标状态刚被其它写入者更新，未标记受阻。请重新调用 GoalStatus 后再试。";

        return "✓ 已标记目标受阻（停止自动继续）：\n" + AgentGoalStore.Render(goal);
    }
}
