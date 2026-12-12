namespace Core.Models;

/// <summary>异步委派任务的状态.</summary>
public enum SubAgentTaskState
{
    /// <summary>子 Agent 正在跑.</summary>
    Running,
    /// <summary>正常返回(Result 是它交回的结论).</summary>
    Succeeded,
    /// <summary>抛异常结束.</summary>
    Failed,
    /// <summary>超过该子 Agent 的 timeoutMins.</summary>
    TimedOut,
    /// <summary>被用户停止或 CancelSubAgent 取消.</summary>
    Cancelled,

    /// <summary>
    /// 进程重启时还没结束的任务(2026-11-05 起任务快照会落盘).
    /// 它既没完成也没正常取消,结果已经不可知——必须如实报"中断",不能让用户以为还在跑.
    /// </summary>
    Interrupted,
}

/// <summary>
/// 一次"异步委派"的快照(2026-11-04).
///
/// <para><b>为什么要有它</b>:同步委派(<c>RunSubAgent</c>)会把主 Agent 卡在工具调用上——
/// 子 Agent 跑几分钟,用户这期间问"到哪了"只能排队,主 Agent 也无法回答.
/// 异步委派把任务登记成可查条目:<c>StartSubAgent</c> 立即返回 id,
/// 主 Agent 继续对话,用 <c>CheckSubAgent</c> 读进度,取结果.</para>
///
/// <para><b>进度口径</b>:<see cref="Steps"/> 是"已完成的工具调用数"(含审批轮),
/// <see cref="MaxTurns"/> 是该子 Agent 定义的软上限(写进 instructions 的那个数),
/// 所以 "4/20 步" 是进度提示,不是硬截止.</para>
/// </summary>
public sealed class SubAgentTaskSnapshot
{
    public string Id { get; init; } = "";

    public string AgentKey { get; init; } = "";

    public string AgentName { get; init; } = "";

    /// <summary>任务正文的前若干字,供主 Agent/用户辨认是哪一件活.</summary>
    public string TaskPreview { get; init; } = "";

    public int MaxTurns { get; init; }

    /// <summary>
    /// 发起这次委派时所在的会话.用于完成通知投进**正确的收件箱分区**:
    /// 用户已经切到别的对话时,通知不该出现在新对话里.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// 完成时是否要"叫醒"父级(2026-11-17).
    /// <para>只有异步委派(<c>StartSubAgent</c>)为 true.同步委派当场就把结果当工具返回值交回去了,
    /// 再叫醒一次等于同一件事汇报两遍;而异步委派完成时,发起它的那一轮往往已经结束——
    /// 没有人等它,不叫醒就只剩一块没人看的黑板.</para>
    /// </summary>
    public bool NotifyOnFinish { get; init; }

    public DateTime StartedAt { get; init; } = DateTime.Now;

    public DateTime? FinishedAt { get; set; }

    public SubAgentTaskState State { get; set; } = SubAgentTaskState.Running;

    /// <summary>已完成的工具调用数(由 AgentService 的步进回调推进).</summary>
    public int Steps { get; set; }

    /// <summary>最近一次工具名(进度展示用).</summary>
    public string? CurrentTool { get; set; }

    /// <summary>结束时的结论或失败原因;运行中为 null.</summary>
    public string? Result { get; set; }

    /// <summary>本次任务的输入 token(含全部工具轮次).</summary>
    public long PromptTokens { get; set; }

    /// <summary>本次任务的输出 token.</summary>
    public long CompletionTokens { get; set; }

    /// <summary>子 Agent 报告的产物清单(Markdown 行);没报告时为空.</summary>
    public string? Artifacts { get; set; }

    public bool IsFinished => State is not SubAgentTaskState.Running;

    public TimeSpan Elapsed => (FinishedAt ?? DateTime.Now) - StartedAt;

    /// <summary>一行进度(界面与工具输出共用).</summary>
    public string ProgressText
    {
        get
        {
            var step = MaxTurns > 0 ? $"{Steps}/{MaxTurns} 步" : $"{Steps} 步";
            var tool = string.IsNullOrWhiteSpace(CurrentTool) ? "" : $" · 当前 {CurrentTool}";
            return $"{step}{tool} · 已用 {FormatElapsed(Elapsed)}";
        }
    }

    public static string FormatElapsed(TimeSpan span)
        => span.TotalMinutes >= 1
            ? $"{(int)span.TotalMinutes}m{span.Seconds:00}s"
            : $"{span.Seconds}s";

    /// <summary>状态的中文说法(界面,工具输出,完成通知共用一份,别各写一个 switch).</summary>
    public static string StateTextOf(SubAgentTaskState state) => state switch
    {
        SubAgentTaskState.Running => "运行中",
        SubAgentTaskState.Succeeded => "已完成",
        SubAgentTaskState.Failed => "失败",
        SubAgentTaskState.TimedOut => "超时",
        SubAgentTaskState.Cancelled => "已取消",
        SubAgentTaskState.Interrupted => "已中断",
        _ => state.ToString(),
    };

    /// <summary>给主 Agent 读的 Markdown 摘要(列表与详情共用).</summary>
    public string ToMarkdown(int resultLimit = 4000)
    {
        var stateText = StateTextOf(State);

        var sb = new System.Text.StringBuilder();
        sb.Append($"[{Id}] {stateText} · {AgentKey}（{AgentName}）· {ProgressText}");

        if (!string.IsNullOrWhiteSpace(TaskPreview))
            sb.Append($"\n任务：{TaskPreview}");

        if (IsFinished)
        {
            var body = Result ?? "";
            if (body.Length > resultLimit)
                body = body[..resultLimit] + $"\n…（结果过长，已截断，原长 {Result!.Length} 字符）";
            sb.Append($"\n\n结论：\n{body}");
        }

        return sb.ToString();
    }
}
