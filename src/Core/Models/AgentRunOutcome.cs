namespace Core.Models;

/// <summary>
/// ★ 2026-11-14（P0-2）：一次 Agent 运行的**结局**——状态 + 结束原因 + 结构化提示。
///
/// <para><b>为什么要有它</b>：旧实现把「审批轮数到上限 / 连续全拒 / 输出被截断 / 被取消」
/// 全部拼成一句中文塞进正文（AgentService.cs 三处 onChunk + ChatPanel 一处 finalText）。代价：
/// ① 这些话只活在 UI 内存里，重开会话即消失（历史从库里重建，拼进去的字不在其中）；
/// ② 无法驱动「继续」按钮——只能让用户自己手打「继续」；
/// ③ 文案写死中文，不可本地化；④ 污染正文（复制、判空、导出都要特判）。
/// 现在：正文只放模型输出，结局走结构化字段，UI 决定怎么画。</para>
///
/// <para><b>与 chat-demo 的对应</b>：<c>ReplyStatus</c>（pending/streaming/done/stopped/error）
/// + <c>stopReason</c> + 渲染期才生成的 <c>Notice</c>（services/chat/describe.ts）。
/// 这里是 C# 侧的等价物，但不含 pending/streaming —— 那两个态属于 UI 的流式壳，不属于返回值。</para>
/// </summary>
public enum AgentRunStatus
{
    /// <summary>正常结束（可能是撞到输出上限，见 <see cref="AgentStopReason.OutputLength"/>）。</summary>
    Completed,

    /// <summary>提前停下：用户取消，或审批熔断（任务没做完，但不是故障）。</summary>
    Stopped,

    /// <summary>异常结束：请求失败、协议错误等。</summary>
    Error,
}

/// <summary>为什么结束。区别于「怎么结束」：Completed + OutputLength 是常态里的截断，Stopped + Cancelled 是用户行为。</summary>
public enum AgentStopReason
{
    None,

    /// <summary>模型单次输出达到上限（finish_reason=length），可续写。</summary>
    OutputLength,

    /// <summary>目标轮次预算耗尽（goal-budget-exhausted），需用户决策，不可直接续写。</summary>
    GoalBudgetExhausted,

    /// <summary>
    /// ★★★ 2026-12-04：**运行预算**耗尽（run-budget-exhausted）—— 与
    /// <see cref="GoalBudgetExhausted"/> 是两件事：那个是用户设的「最多 N 轮目标」，
    /// 这个是产品侧四道硬闸（轮次 / 工具数 / 墙钟 / 源探索）之一触顶。
    ///
    /// <para><b>为什么必须单列</b>：闸门只置 <c>FunctionInvocationContext.Terminate</c>，
    /// 框架跑完本批就停，<c>AgentService</c> 看到的是一次正常结束 —— 旧实现因此写成
    /// Completed/None，用户以为"答完了"，评测也统计不到预算触顶率（阈值无法标定）。</para>
    /// </summary>
    BudgetExhausted,

    /// <summary>单次任务审批轮数超过上限，任务暂停，可续写。</summary>
    ApprovalLimit,

    /// <summary>连续多轮审批被全部拒绝（模型死磕被拒工具），需用户改指令，不可直接续写。</summary>
    DenialStreak,

    /// <summary>用户点了停止 / 发起了新请求。</summary>
    Cancelled,

    /// <summary>
    /// 跑过工具但一个字都没说出来（审计 L2，2026-11-15）。
    /// 典型成因：工具全被预算闸门拦下（<c>[run-budget]</c>），模型没有新信息、直接空着收尾；
    /// 框架层不检查这一点，返回的是一条空 assistant 消息 + <c>Completed</c>，用户看到「什么都没发生」。
    /// </summary>
    NoFinalAnswer,

    /// <summary>运行失败。</summary>
    Failure,

    /// <summary>
    /// 空转（2026-11-29）：既没调用工具，正文也一个字都没有。
    /// 典型成因：模型在 reasoning 里说"我先查一下知识库"，但该查的工具本轮没挂上
    /// （意图路由没命中），它既发不出调用也没话可说，就空着 stop —— UI 表现为
    /// "输出一半停住"且没有任何提示。与 <see cref="NoFinalAnswer"/> 的区别：那个跑过工具，
    /// 这个连工具都没跑。
    /// </summary>
    EmptyReply,
}

/// <summary>提示的严重程度，只影响配色，不影响语义。</summary>
public enum AgentNoticeLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// 提示附带的下一步动作。UI 据此决定给不给按钮——旧实现只能把「回复『继续』」写进正文，
/// 用户得自己复制粘贴。
/// </summary>
public enum AgentNoticeAction
{
    None,

    /// <summary>可接着生成（输出被截断 / 审批到上限）。</summary>
    Continue,

    /// <summary>调整指令后重试（连续全拒）。</summary>
    AdjustInstruction,
}

/// <summary>
/// 一条结构化提示。文案 <see cref="Text"/> 是**默认中文兜底**：Core 层没有 i18n 基建，
/// 先给可用文案；哪天接 i18n，按 <see cref="Code"/> 换成资源即可，调用方不用改。
/// </summary>
public sealed class AgentNotice
{
    public AgentNoticeLevel Level { get; init; } = AgentNoticeLevel.Warning;

    /// <summary>默认文案（中文）。UI 可直接展示，也可按 <see cref="Code"/> 自行替换。</summary>
    public string Text { get; init; } = "";

    /// <summary>机器可读标识：output-truncated / approval-limit / denial-streak / cancelled / failure。日志与看门人靠它断言。</summary>
    public string? Code { get; init; }

    public AgentNoticeAction Action { get; init; } = AgentNoticeAction.None;

    /// <summary>按钮文字；<see cref="Action"/> 为 None 时忽略。</summary>
    public string? ActionLabel { get; init; }

    /// <summary>展示用图标（UI 提示，不参与任何判断）。</summary>
    public string Icon => Level switch
    {
        AgentNoticeLevel.Error => "⛔",
        AgentNoticeLevel.Info => "ⓘ",
        _ => "⚠️",
    };

    /// <summary>
    /// 等级的字符串形态，专供 XAML <c>DataTrigger</c> 用。
    /// 不用枚举直接比：DataTrigger 的 Value 是 string，靠运行时类型转换才对得上，
    /// 换成字符串键是零歧义的写法（看门人也能断言配色分支没丢）。
    /// </summary>
    public string LevelKey => Level.ToString();

    /// <summary>是否给「继续」按钮（XAML 里直接绑 Visibility，省一个反直觉的枚举触发器）。</summary>
    public bool HasContinueAction => Action == AgentNoticeAction.Continue;

    public static AgentNotice Info(string text, string? code = null) =>
        new() { Level = AgentNoticeLevel.Info, Text = text, Code = code };

    public static AgentNotice Warn(string text, string? code = null) =>
        new() { Level = AgentNoticeLevel.Warning, Text = text, Code = code };

    public static AgentNotice Error(string text, string? code = null, AgentNoticeAction action = AgentNoticeAction.None) =>
        new() { Level = AgentNoticeLevel.Error, Text = text, Code = code, Action = action };

    // ── 四种标准结局提示：AgentService 与 AgentRunOutcome 共用同一份文案，避免两处漂移 ──

    public static AgentNotice OutputTruncated() => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "output-truncated",
        Text = "回复已达模型单次输出长度上限，此处被截断。",
        Action = AgentNoticeAction.Continue,
        ActionLabel = "继续生成",
    };

    /// <summary>
    /// 截断 + 本轮已经跑过工具：不给「继续」按钮。
    /// 理由同 chat-demo 的 canContinueReply —— 那一轮的动作已经发生了，再说一句「继续」
    /// 大概率让它把同一个动作再做一遍（跑脚本 / 改文件），比截断本身更糟。
    /// </summary>
    public static AgentNotice OutputTruncatedAfterTools() => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "output-truncated-after-tools",
        Text = "回复已达输出上限，且本轮已执行过工具。为避免重复执行，请直接说明下一步，或换一种指令继续。",
        Action = AgentNoticeAction.None,
    };

    public static AgentNotice ApprovalLimit(int maxRounds) => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "approval-limit",
        Text = $"已达单次任务审批轮数上限（{maxRounds}），任务已暂停。",
        Action = AgentNoticeAction.Continue,
        ActionLabel = "继续执行",
    };

    public static AgentNotice DenialLoop(int deniedStreak) => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "denial-streak",
        Text = $"已连续 {deniedStreak} 轮审批被全部拒绝，任务已停止。请调整指令后重试。",
        Action = AgentNoticeAction.AdjustInstruction,
    };

    /// <summary>
    /// ★★★ 2026-12-04：运行预算耗尽（run-budget-exhausted）。
    /// <para><paramref name="kind"/> 取 <c>iterations</c> / <c>tools</c> / <c>minutes</c> / <c>source</c>，
    /// 与 <c>RunBudgetGuard</c> 的判定分支一一对应；未知值退回通用文案，绝不抛。</para>
    /// <para>不给「继续」按钮：预算是产品侧的硬闸，继续只会立刻再撞一次 —— 要用户先判断是收工、
    /// 拆分任务，还是去 <c>logs/run-budget.txt</c> 调上限。</para>
    /// </summary>
    public static AgentNotice RunBudgetExhausted(string? kind, int limit, long costMicros = 0) => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "run-budget-exhausted",
        Text = kind switch
        {
            "iterations" => $"本次任务的工具循环已达 {limit} 轮上限，已停止（防止停不下来）。请检查进展后拆分任务或继续。",
            "tools" => $"本次任务的工具调用已达 {limit} 次上限，已停止。请检查进展后拆分任务或继续。",
            "minutes" => $"本次任务已运行超过 {limit} 分钟上限，已停止。请检查进展后重新发起。",
            "source" => $"源探索（列目录 / 搜索 / 读文件）已达 {limit} 次上限，已停止。请基于已有证据作答，或换更精确的检索条件重新发起。",
            "cost" => $"本次任务累计费用已达 ¥{costMicros / 1_000_000d:F2} 上限，已停止。请检查进展后重新发起，或调整 logs/run-budget.txt 的 cost 上限。",
            _ => $"本次任务触发了运行预算上限（{limit}），已停止。请检查进展后拆分任务或继续。",
        },
        Action = AgentNoticeAction.None,
    };

    /// <summary>目标轮次预算耗尽（goal-budget-exhausted）。不给「继续」按钮——需要用户先判断该收工还是加预算。</summary>
    public static AgentNotice GoalBudgetExhausted(string objective, int maxRounds) => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "goal-budget-exhausted",
        Text = $"目标「{(objective.Length > 40 ? objective[..40] + "…" : objective)}」的轮次预算（{maxRounds} 轮）已用完，已停止自动继续。" +
               "请检查进展后：重新设定目标（GoalBegin）、提高预算，或就此收工。",
        Action = AgentNoticeAction.None,
    };

    public static AgentNotice Cancelled() => new()
    {
        Level = AgentNoticeLevel.Info,
        Code = "cancelled",
        Text = "已停止生成（你点击了停止，或发起了新的请求）。",
        Action = AgentNoticeAction.Continue,
        ActionLabel = "继续生成",
    };

    /// <summary>
    /// 跑过工具但没给出结论（审计 L2，2026-11-15）。
    /// 不给「继续」以外的动作：多数情况是工具被预算拦下、模型手里没有新信息，
    /// 让它接着说一遍通常就能收尾；如果反复出现，说明该调预算或换指令。
    /// </summary>
    public static AgentNotice NoFinalAnswer() => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "no-final-answer",
        Text = "本轮执行了工具，但没有输出结论。可能是工具调用被预算拦下、或模型没想到该怎么收尾。",
        Action = AgentNoticeAction.Continue,
        ActionLabel = "继续生成",
    };

    /// <summary>
    /// 空转兜底（2026-11-29）：零正文 + 零工具调用。文案刻意只说现象 + 给出路，
    /// 不暴露内部术语（"意图路由"），也不甩锅给用户；"换个问法"给一个能立刻自救的动作。
    /// </summary>
    public static AgentNotice EmptyReply() => new()
    {
        Level = AgentNoticeLevel.Warning,
        Code = "empty-reply",
        Text = "本轮没有生成答复，也没有调用任何工具。可以换个问法，或把要说的事说得更具体一些。",
        Action = AgentNoticeAction.AdjustInstruction,
        ActionLabel = "换个问法",
    };
}

/// <summary>
/// Agent 一次运行的返回值。流式路径通过 <c>onCompleted</c> 回调带出（不改动既有
/// <c>SendStreamingAsync</c> 的签名位置，避免 6 个校验工具与 8 个调用点连锁改动）；
/// 非流式路径同样回调带出，返回值仍是文本，保持程序化调用方零改动。
/// </summary>
public sealed class AgentRunOutcome
{
    public AgentRunStatus Status { get; init; } = AgentRunStatus.Completed;

    public AgentStopReason StopReason { get; init; } = AgentStopReason.None;

    public IReadOnlyList<AgentNotice> Notices { get; init; } = Array.Empty<AgentNotice>();

    /// <summary>非流式路径的最终正文（流式留空，正文由 onChunk 累积）。</summary>
    public string? Text { get; init; }

    /// <summary>
    /// 本轮实际发起的工具调用数（同一工具被调多次按次计）。
    /// 只用于判断「能不能续」。★ 2026-11-14 补：chat-demo 的 canContinueReply 明确排除
    /// 含工具块的回复——我们这边不是 prefill，但「继续」会让模型重做一遍已经做过的动作。
    /// </summary>
    public int ToolCallCount { get; init; }

    /// <summary>UI 只展示一条：取首条（多提示时更严重的放前面）。</summary>
    public AgentNotice? Notice => Notices.Count > 0 ? Notices[0] : null;

    /// <summary>既没被截断也没熔断、也没报错——调用方通常据此决定要不要弹提示。</summary>
    public bool IsNormal => Status == AgentRunStatus.Completed && Notices.Count == 0;

    /// <summary>
    /// 能否「接着生成」。与 chat-demo 的 canContinueReply 同口径：
    /// · 输出被截断：**只有在没跑过工具时**才能续（跑过就别让它重做）；
    /// · 审批到上限：可以续（那是暂停，不是断句，继续执行正是用户想要的）；
    /// · 连续全拒：必须先改指令；用户取消：可以续（多数是手滑）；异常：不行。
    /// </summary>
    public bool CanContinue => StopReason switch
    {
        AgentStopReason.OutputLength => ToolCallCount == 0,
        AgentStopReason.ApprovalLimit => true,
        AgentStopReason.Cancelled => true,
        // 无终答：让它接着说一遍通常就能收尾（工具结果都还在上下文里）
        AgentStopReason.NoFinalAnswer => true,
        // 空转：换个问法比重试更靠谱（原问法下工具没挂上，重试大概率还是空）
        AgentStopReason.EmptyReply => false,
        _ => false,
    };

    public static AgentRunOutcome Completed(string? text = null) =>
        new() { Status = AgentRunStatus.Completed, Text = text };

    public static AgentRunOutcome Truncated() =>
        new()
        {
            Status = AgentRunStatus.Completed,
            StopReason = AgentStopReason.OutputLength,
            Notices = new[] { AgentNotice.OutputTruncated() },
        };

    public static AgentRunOutcome ApprovalLimit(int maxRounds) =>
        new()
        {
            Status = AgentRunStatus.Stopped,
            StopReason = AgentStopReason.ApprovalLimit,
            Notices = new[] { AgentNotice.ApprovalLimit(maxRounds) },
        };

    public static AgentRunOutcome DenialLoop(int deniedStreak) =>
        new()
        {
            Status = AgentRunStatus.Stopped,
            StopReason = AgentStopReason.DenialStreak,
            Notices = new[] { AgentNotice.DenialLoop(deniedStreak) },
        };

    public static AgentRunOutcome Cancelled() =>
        new()
        {
            Status = AgentRunStatus.Stopped,
            StopReason = AgentStopReason.Cancelled,
            Notices = new[] { AgentNotice.Cancelled() },
        };

    /// <summary>跑过工具但一个字都没说（见 <see cref="AgentStopReason.NoFinalAnswer"/>）。</summary>
    public static AgentRunOutcome NoFinalAnswer() =>
        new()
        {
            Status = AgentRunStatus.Stopped,
            StopReason = AgentStopReason.NoFinalAnswer,
            Notices = new[] { AgentNotice.NoFinalAnswer() },
        };

    /// <summary>零正文 + 零工具调用的空转（见 <see cref="AgentStopReason.EmptyReply"/>）。</summary>
    public static AgentRunOutcome EmptyReply() =>
        new()
        {
            Status = AgentRunStatus.Stopped,
            StopReason = AgentStopReason.EmptyReply,
            Notices = new[] { AgentNotice.EmptyReply() },
        };

    public static AgentRunOutcome Failed(string message) =>
        new()
        {
            Status = AgentRunStatus.Error,
            StopReason = AgentStopReason.Failure,
            Notices = new[] { AgentNotice.Error(message, "failure") },
        };
}
