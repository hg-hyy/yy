using Core.Services;
using System.Text;

namespace Agent.Middlewares;

/// <summary>
/// 验收驱动的自动续跑消息（2026-12-07，G10）。
///
/// <para><b>要解决的</b>：设了目标的长任务，模型常常在中途"说完一段就停"——
/// 目标没达成、也没报错，用户只能手动打一句"继续"。多步任务（生成方案 → 写用例 → 出报告）
/// 每段都要人守着点一下。</para>
///
/// <para><b>为什么不是无条件自动续跑</b>：<see cref="AgentGoalStore"/> 原本明确写着
/// "刻意不自动续跑，在无人在场的桌面产品里就是失控的定时炸弹"。那个判断是对的 ——
/// 但它针对的是"任何对话都可能被续跑"。这里的边界窄得多：</para>
/// <list type="bullet">
///   <item><b>只有显式设了目标才续跑</b>（用户调了 <c>GoalBegin</c> = 明确说"我要你做完这件事"）；</item>
///   <item>额度**落盘累计**（<see cref="AgentGoal.ContinuationsUsed"/>），不是每次调用重置；</item>
///   <item>用完就停，回到"用户点继续"的老行为；</item>
///   <item><c>maxContinuations=0</c> 可直接关掉。</item>
/// </list>
///
/// <para><b>为什么收尾必须由模型显式表达</b>：产品没法判断"这个测试方案写完了吗"。
/// 所以判据不是"看起来做完了"，而是"模型有没有调 <c>GoalComplete</c>"。
/// 那条消息把三条出路写死（完成/继续/受阻），模型不会因为不知道规矩而卡住。</para>
/// </summary>
public static class GoalContinuationPolicy
{
    /// <summary>
    /// 构造续跑消息。以 user 角色注入，但**开头就声明"不是用户新说的话"** ——
    /// 否则模型会把"这是第 2 次自动继续"当成用户在催它，语气与行为都会变形。
    /// </summary>
    public static string BuildMessage(AgentGoal goal)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"（系统提醒：目标还没收尾，这是第 {goal.ContinuationsUsed}/{goal.MaxContinuations} 次自动继续。"
                      + "不是用户新说的话，也不是催你快点。）");
        sb.AppendLine($"目标：{goal.Objective}");

        if (!string.IsNullOrWhiteSpace(goal.Acceptance))
            sb.AppendLine($"验收条件：{goal.Acceptance.Trim()}");

        sb.AppendLine();
        sb.AppendLine("请三选一：");
        sb.AppendLine("1. 已经达成 → 调用 GoalComplete 收尾。**不调用就会继续被拉起来**，直到额度用完。");
        sb.AppendLine("2. 还没达成 → 接着做**下一步**。不要重复已经完成的步骤，也不要复述已经说过的内容。");
        sb.AppendLine("3. 卡住了（缺权限 / 缺依赖 / 需要用户决策）→ 调用 GoalBlocked 说明卡在哪、需要用户做什么。");

        return sb.ToString();
    }
}
