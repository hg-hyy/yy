using Core.Services;

namespace Agent.Middlewares;

/// <summary>工具对「世界」的影响分类（副作用账本的判据）。</summary>
public enum ToolEffect
{
    /// <summary>不在任何一张表里：语义未知。</summary>
    Unknown = 0,

    /// <summary>明确只读：重试是安全的（最坏情况是多读一次）。</summary>
    ReadOnly = 1,

    /// <summary>明确会改变外部世界：重放可能做第二遍。</summary>
    SideEffect = 2,
}

/// <summary>
/// ★★★ 2026-11-16（副作用账本）：崩溃恢复时，按工具语义给出**不同的**处置纪律。
///
/// <para><b>它解决的具体问题</b>：进程在「工具已经执行、结果还没落盘」这一刻死掉时，
/// 日志里只剩一条 <c>tool/call</c>。旧的恢复逻辑对所有这类调用说同一句话
/// ——「状态未知，只读/幂等可重试，有副作用请先核实」。这话对只读工具是废话，
/// 对写文件/跑命令又太软：模型最常见的行为是把同一句再挂一次，于是**副作用做两遍**
/// （写两次文件、发两次请求、跑两遍迁移）。区分两档之后，指令才变成可执行的：
/// 只读 ⇒ 直接重试；有副作用 ⇒ 不许重放，先核实。</para>
///
/// <para><b>为什么判据复用 <see cref="ReadOnlyCallCache"/> 的两张表而不是新写一张</b>：
/// 那两张表已经在管「要不要自动重试」（T4）与「要不要清缓存」（T7），再抄一份必然漂移；
/// 而且漂移后果不对称——多一条误判就多一次重复副作用，所以判据只允许有一个源头。</para>
///
/// <para><b>顺序刻意是「副作用优先」</b>：两张表理论上不相交，但一旦某个名字被同时登记，
/// 必须往安全侧判（当成有副作用）。</para>
/// </summary>
public static class ToolEffectLedger
{
    public static ToolEffect Classify(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return ToolEffect.Unknown;
        if (ReadOnlyCallCache.IsMutating(toolName)) return ToolEffect.SideEffect;
        if (ReadOnlyCallCache.IsCacheable(toolName)) return ToolEffect.ReadOnly;
        return ToolEffect.Unknown;
    }

    /// <summary>
    /// 给 <c>AgentSessionLog.CloseInterruptedRun</c> 用的分类器：工具名 → 处置建议。
    /// 放成方法组传下去，是为了让 Shared 层不认识任何工具名（依赖方向：Agent → Shared）。
    /// </summary>
    public static ToolOutcomeAdvice Advise(string? toolName) => Classify(toolName) switch
    {
        ToolEffect.ReadOnly => new ToolOutcomeAdvice(
            Code: "TOOL_READONLY_INTERRUPTED",
            Text: "[TOOL_READONLY_INTERRUPTED] 上次调用被中断，没有记录到结果；" +
                  "该工具只读，可以直接重试。"),

        // ★ 这条必须硬：不给「先试试看」的余地，而是明确「先核实、别重放」
        ToolEffect.SideEffect => new ToolOutcomeAdvice(
            Code: "TOOL_SIDE_EFFECT_INTERRUPTED",
            Text: "[TOOL_SIDE_EFFECT_INTERRUPTED] 上次调用被中断，没有记录到结果，" +
                  "而它**可能已经改变了外部状态**（写文件 / 跑命令 / 提交表单）。" +
                  "不要盲目重放：先用只读工具核实当前状态（读文件 / 查执行状态 / 看终端输出），" +
                  "确认没生效再重试；仍不确定时问用户。"),

        _ => ToolOutcomeAdvice.Unknown,
    };
}
