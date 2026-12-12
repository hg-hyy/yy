using Core.Models;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// Grill 模式的提示词注入：启用时每轮带上「动手前拷问到需求锁定」的策略 + 当前进度。
///
/// <para>与 <see cref="PlanModeContextProvider"/> 同模式：AIContext.Instructions 只作用于本次请求、
/// 不进对话历史——退出 Grill 模式后下一轮模型就看不到，无需清理。开关切换即时生效。</para>
///
/// <para><b>为什么带进度</b>：dev-expert 门控要求"每轮小结：已锁定/仍空缺/下一轮问什么"。
/// 进度来自会话内存状态，每轮重算——模型看到的始终是最新缺口，不会重复问已锁定的槽位。</para>
/// </summary>
public class GrillModeContextProvider : AIContextProvider
{
    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var session = GrillMode.Current;
        if (session is null || session.State != GrillMode.LockState.Grilling)
            return ValueTask.FromResult(new AIContext());

        var text = GrillMode.PolicyText + "\n\n" + GrillMode.RenderProgress(session);
        return ValueTask.FromResult(new AIContext { Instructions = text });
    }
}
