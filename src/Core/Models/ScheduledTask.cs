using Core.Enums;

namespace Core.Models;

public class ScheduledTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; }
    public DateTime ScheduledTime { get; set; }
    public string ToolName { get; set; }     // 要执行的工具名称，例如 "RunSelectedTestCases"
    public string ArgumentsJson { get; set; } // 工具参数的 JSON 字符串
    public ScheduledTaskStatus Status { get; set; } = ScheduledTaskStatus.Waiting;
    public string? LastResult { get; set; }
    public DateTime? ExecutionTime { get; set; }

    /// <summary>
    /// 重复间隔（分钟）。<c>0</c> = 单次任务（默认，与旧行为逐字一致）。
    ///
    /// <para><b>为什么用"间隔"而不是 cron 表达式</b>：产品里的定时任务面向"每天/每 N 小时跑一批回归"
    /// 这一种需求；引入 cron 只会让用户写错、让实现变大。间隔足够表达"每天 9:30 跑一次"——
    /// 首次触发点由 <see cref="ScheduledTime"/> 定，之后按间隔推进。</para>
    /// </summary>
    public int IntervalMinutes { get; set; }

    /// <summary>本次执行结束后是否还有下一次（供 UI 显示"重复中"）。</summary>
    public bool IsRepeating => IntervalMinutes > 0;

    /// <summary>
    /// 上一次执行的结果状态。
    /// <para>重复任务执行完会把 <see cref="Status"/> 重置回 <c>Waiting</c>（否则不会再次触发），
    /// 于是"上一轮到底成功没有"就丢了 —— 单独留一份，UI 与排障都要看它。</para>
    /// </summary>
    public ScheduledTaskStatus? LastStatus { get; set; }

    /// <summary>
    /// 上一次执行的 runId（2026-12-08）。报告类产物落在
    /// <c>TestReports/&lt;LastRunId&gt;</c>，重启后仍能按它找回"那一次跑出了什么"。
    ///
    /// <para>为什么记在任务上而不是只写日志：定时任务最常见的追问是"昨晚那轮的报告在哪"，
    /// 而日志会被轮转、目录里同名报告会被下一次覆盖 —— runId 是唯一稳定的锚点。</para>
    /// </summary>
    public string? LastRunId { get; set; }

    /// <summary>
    /// 算下一次触发时刻；单次任务返回 <c>null</c>。
    ///
    /// <para><b>基准是"上一次计划时间"，不是"现在"</b>：一个跑 9 分钟的套件，若用 now+间隔，
    /// 每天会往后漂 9 分钟，一个月后就和约定的时间点差出几小时。用计划时间累加则不漂。</para>
    ///
    /// <para><b>错过的点直接跳过，不补跑</b>：关机两天再开机，若把漏掉的都补上，
    /// 会一次性连跑好几轮（每轮 9 分钟），比不跑更糟。跳到"下一个未来时刻"即可。</para>
    /// </summary>
    public DateTime? NextOccurrence(DateTime now)
    {
        if (IntervalMinutes <= 0) return null;

        var next = ScheduledTime.AddMinutes(IntervalMinutes);
        // 间隔小于"一轮耗时"时也不会原地打转：只要还没到未来，就继续推进
        int guard = 0;
        while (next <= now && guard++ < 100_000)
            next = next.AddMinutes(IntervalMinutes);

        return next;
    }
}
