namespace Core.Models;

/// <summary>
/// 一次 run 收尾时能观测到的全部信号（2026-12-04，P0-2 重构）。
///
/// <para><b>为什么要有这个结构</b>：结局判定原本在流式与非流式两条主循环里各写一遍，
/// 于是非流式少了「空转」分支、流式少了「TurnTrace」——同一件事两份实现必然漂移，
/// 而且漂移**不报错**，只表现为"同一份输入，走不同入口得到的结局不一样"。</para>
/// </summary>
public readonly record struct RunSignals
{
    /// <summary>调用方是否取消了。</summary>
    public bool Cancelled { get; init; }

    /// <summary>循环内部已定的状态（默认 Completed）。</summary>
    public AgentRunStatus Status { get; init; }

    /// <summary>循环内部已定的结束原因（默认 None）。</summary>
    public AgentStopReason StopReason { get; init; }

    /// <summary>循环内部已收集的提示（顺序＝严重度，首条最严重）。</summary>
    public IReadOnlyList<AgentNotice>? Notices { get; init; }

    /// <summary>整轮工具调用数（含审批请求）。</summary>
    public int ToolCallCount { get; init; }

    /// <summary>正文累计字符数（不含思考）。</summary>
    public int AnswerChars { get; init; }

    /// <summary>思考累计字符数。</summary>
    public int ReasoningChars { get; init; }

    /// <summary>运行预算终结种类（iterations / tools / minutes / source / cost）；null = 没触顶。</summary>
    public string? BudgetKind { get; init; }

    /// <summary>与 <see cref="BudgetKind"/> 配套的上限值。</summary>
    public int BudgetLimit { get; init; }

    /// <summary>成本闸的上限（微元）；非 cost 类为 0。</summary>
    public long BudgetCostMicros { get; init; }

    /// <summary>最终正文（用于 <see cref="AgentRunOutcome.Text"/>）。</summary>
    public string? Text { get; init; }
}

/// <summary>
/// 运行结局的**唯一判定点**（2026-12-04，P0-2）。
///
/// <para><b>顺序即语义，不要调换</b>：</para>
/// <list type="number">
/// <item><b>取消</b>——用户行为，优先于一切。判据是"调用方取消了"而不是"循环说自己停了"。</item>
/// <item><b>预算终结</b>——比"无终答"更具体：预算掐断时模型手里没新信息，必然也说不出话，
///   先报预算才能让用户知道该加预算而不是改指令。</item>
/// <item><b>空转</b>——有思考、零工具、零正文。多为"所需工具本轮没挂上"，模型想做事却做不成。</item>
/// <item><b>无终答</b>——跑过工具但一个字没说。多为工具被预算/审批拦下。</item>
/// </list>
///
/// <para><b>后三条都要求 <see cref="AgentStopReason.None"/></b>：截断、审批熔断、拒绝循环
/// 已经给了更具体的原因，覆盖它们等于让用户失去唯一线索（"这是长度问题"）。</para>
///
/// <para><b>为什么是纯函数</b>：它决定 UI 上那条提示条、评测里的成功率、以及
/// <c>turn/end</c> 日志的 stopReason。写成纯函数才能用单测钉住每个分支，
/// 而不是靠"跑一遍看看"。</para>
/// </summary>
public static class AgentOutcomeClassifier
{
    public static AgentRunOutcome Classify(RunSignals s)
    {
        var status = s.Status;
        var stopReason = s.StopReason;
        var notices = s.Notices is null ? new List<AgentNotice>() : [.. s.Notices];

        if (s.Cancelled && status == AgentRunStatus.Completed)
        {
            status = AgentRunStatus.Stopped;
            stopReason = AgentStopReason.Cancelled;
            notices.Insert(0, AgentNotice.Cancelled());
        }
        else if (status == AgentRunStatus.Completed
                 && stopReason == AgentStopReason.None
                 && !string.IsNullOrEmpty(s.BudgetKind))
        {
            status = AgentRunStatus.Stopped;
            stopReason = AgentStopReason.BudgetExhausted;
            notices.Insert(0, AgentNotice.RunBudgetExhausted(s.BudgetKind!, s.BudgetLimit, s.BudgetCostMicros));
        }
        else if (status == AgentRunStatus.Completed
                 && stopReason == AgentStopReason.None
                 && s.ToolCallCount == 0
                 && s.AnswerChars == 0
                 && s.ReasoningChars > 0)
        {
            status = AgentRunStatus.Stopped;
            stopReason = AgentStopReason.EmptyReply;
            notices.Insert(0, AgentNotice.EmptyReply());
        }
        else if (status == AgentRunStatus.Completed
                 && stopReason == AgentStopReason.None
                 && s.ToolCallCount > 0
                 && s.AnswerChars == 0)
        {
            status = AgentRunStatus.Stopped;
            stopReason = AgentStopReason.NoFinalAnswer;
            notices.Insert(0, AgentNotice.NoFinalAnswer());
        }

        return new AgentRunOutcome
        {
            Status = status,
            StopReason = stopReason,
            Notices = notices,
            ToolCallCount = s.ToolCallCount,
            Text = s.Text,
        };
    }
}
