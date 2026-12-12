using Core.Models;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 计划模式的提示词注入：启用时每轮带上一段"先出计划、别动手"的软指引。
///
/// ★ 与 <see cref="SkillLibraryContextProvider"/> 同模式：AIContext.Instructions
/// 只作用于本次请求、不进对话历史——所以关闭计划模式后，下一轮模型就看不到这段话，
/// 无需任何清理动作。开关切换即时生效（下一轮请求起）。
/// </summary>
public class PlanModeContextProvider : AIContextProvider
{
    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        if (!AgentPlanMode.IsActive)
            return ValueTask.FromResult(new AIContext());

        return ValueTask.FromResult(new AIContext { Instructions = AgentPlanMode.PolicyText });
    }
}
