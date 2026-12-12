using Agent.Middlewares;
using Microsoft.Agents.AI;

namespace Agent.Providers;

/// <summary>
/// 把上一轮的计量事实回灌给模型（2026-12-11，Hindsight 调研报告 ④ / FreeHand 口径）。
///
/// <para><b>为什么是上一轮</b>：提示词组装发生在模型调用**之前**，本轮成本还不存在。
/// 回灌"上一轮 turn/tokens/cost/elapsed"让模型知道自己刚刚花了多少 —— FreeHand 的实测
/// 是这条极短的说明能显著减少无意义的反复调用。</para>
///
/// <para><b>为什么必须放 provider 链绝对尾部</b>：System 提示词是各 provider 的 Instructions
/// 顺序拼接，而缓存按**前缀**匹配。这一行每轮都变，放在链首会让后面所有稳定段全部失效。
/// 看 <c>AgentFactory</c> 里 contextProviders 的"④ 每步/每问"段。</para>
///
/// <para><b>为什么空计量不注入</b>：程序化调用没 Begin 计量盒时 <see cref="TokenMeterSnapshot.IsEmpty"/>
/// 为真，报 0 会让模型以为"刚才没花钱"——宁可什么都不说。</para>
/// </summary>
public sealed class MeterContextProvider : AIContextProvider
{
    /// <summary>始终注入（True）—— 但 <see cref="TokenMeterSnapshot.IsEmpty"/> 时返回空。</summary>
    protected override ValueTask<AIContext> ProvideAIContextAsync(
        InvokingContext context, CancellationToken ct = default)
    {
        var tokens = TokenMeter.CurrentSnapshot();
        if (tokens.IsEmpty) return ValueTask.FromResult(new AIContext());

        var budget = RunBudgetGuard.Snapshot();
        return ValueTask.FromResult(new AIContext
        {
            Instructions = Format(tokens, budget.MaxIterationsSeen, budget.ToolCalls, budget.Elapsed),
        });
    }

    /// <summary>纯格式化（测试直接钉口径，不依赖 AsyncLocal 计量盒）。</summary>
    internal static string Format(TokenUsageSummary tokens, int turns, int toolCalls, TimeSpan elapsed)
    {
        var costYuan = tokens.CostMicros / 1_000_000.0;
        var cost = tokens.UnpricedRecords > 0 ? $"~¥{costYuan:F3}" : $"¥{costYuan:F3}";

        // 一行、固定顺序、不换行 —— 变的是数字，不是结构（保住这一行内部的稳定性）
        return $"[meter] 上轮 turn={turns} tool={toolCalls} tokens={tokens.Input}/{tokens.Output} "
               + $"cost={cost} elapsed={elapsed.TotalSeconds:F1}s。成本已计入，避免重复调用同一工具。";
    }

    protected override ValueTask StoreAIContextAsync(
        InvokedContext context, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}
