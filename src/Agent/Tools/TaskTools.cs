using System.ComponentModel;
using Core.Services;

namespace Agent.Tools;

/// <summary>
/// 长任务的状态工具(2026-11-18,审计 P1-2).
///
/// <para><b>为什么需要"另一套"而不是继续用 Todo</b>:Todo 是给人看的清单(今天要做什么,随手改,
/// 没有尝试次数,没有产物,没有第三态);长任务要的是**可恢复的执行账**:
/// 现在卡在第几步,这一步试过几次,上次留下了什么,上次是不是崩在中间.
/// 这些问题只能由一份持久状态回答,靠读会话日志推必然越推越错.</para>
///
/// <para><b>三个工具的边界</b>:<c>TaskBegin</c> 建账并列出步骤;<c>TaskUpdate</c> 推进某一步或
/// 收尾整任务;<c>TaskList</c> 读账(不带 id 列未完成的,带 id 看细节).</para>
///
/// <para><b>刻意不做"自动建账"</b>:什么算长任务只有模型自己知道.硬猜会在每个两轮对话里
/// 留一堆空任务账,反过来让"未完成任务"这个信号失效.</para>
/// </summary>
public static class TaskTools
{
    public const string BeginName = "TaskBegin";
    public const string UpdateName = "TaskUpdate";
    public const string ListName = "TaskList";

    [Description("开始一件**多步骤的长任务**并记账（会落盘，进程重启后仍能读回）：标题 + 步骤清单。"
        + "返回任务号 taskId，后面用 TaskUpdate 推进。简单问答不要用；待办清单用 TodoWrite。")]
    public static string TaskBegin(
        [Description("任务标题，一句话说清要达成什么")] string title,
        [Description("步骤清单（按顺序，每项一句话）")] string[]? steps = null,
        [Description("任务类别（如 性能巡检 / 用例生成 / 部署），留空为 task")] string kind = "task")
    {
        if (string.IsNullOrWhiteSpace(title))
            return "错误：标题不能为空。";

        try
        {
            var taskId = "task-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
            var record = TaskStateStore.Create(taskId, title, Core.Models.AgentSessionScope.Effective, kind, steps);

            return "已建账。后续用 TaskUpdate 推进（每次只改一步，做完就置 done）。\n"
                 + TaskStateStore.Describe(record);
        }
        catch (Exception ex)
        {
            return $"错误：建账失败 - {ex.Message}";
        }
    }

    [Description("推进长任务的一步：action=begin（开始）/ done（完成，可带 artifacts）/ fail（失败，可带 errorCode）/ "
        + "skip（跳过）/ finish（整任务完成）/ cancel（整任务取消）。"
        + "stepId 留空 = 第一个未完成的步骤。返回最新状态。")]
    public static string TaskUpdate(
        [Description("任务号（TaskBegin 返回的 taskId）")] string taskId,
        [Description("动作：begin / done / fail / skip / finish / cancel")] string action,
        [Description("步骤 id（如 s1）；留空 = 第一个未完成的步骤")] string stepId = "",
        [Description("产物（文件路径或标识），done 时传")] string[]? artifacts = null,
        [Description("失败原因（fail 时传），一句话")] string error = "",
        [Description("失败码（可填 ToolError 的 code，如 Timeout / Fatal）")] string errorCode = "",
        [Description("失败是否可重试：true 时该步骤退回待办，而不是判死")] bool retryable = false)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return "错误：taskId 不能为空。";

        var record = TaskStateStore.Load(taskId);
        if (record is null) return $"错误：没有任务 [{taskId}]（先 TaskBegin，或用 TaskList 看现有任务）。";

        bool ok = (action ?? "").Trim().ToLowerInvariant() switch
        {
            "begin" => TaskStateStore.BeginStep(taskId, stepId),
            "done" => TaskStateStore.CompleteStep(taskId, stepId, artifacts),
            "fail" => TaskStateStore.FailStep(taskId, stepId,
                          string.IsNullOrWhiteSpace(errorCode) ? null : errorCode,
                          string.IsNullOrWhiteSpace(error) ? null : error, retryable),
            "skip" => TaskStateStore.SkipStep(taskId, stepId, string.IsNullOrWhiteSpace(error) ? null : error),
            "finish" => TaskStateStore.SetStatus(taskId, TaskRunStatus.Succeeded),
            "cancel" => TaskStateStore.SetStatus(taskId, TaskRunStatus.Cancelled, error),
            _ => false,
        };

        if (!ok)
        {
            // ★ 2026-12-02：区分"动作不合法"与"账本在这一瞬间被别人改过"。
            //   后者的旧文案是"步骤是否已存在？"——把并发冲突说成参数错误，
            //   模型会一直换参数重试，而正确动作是重读一次再决定。
            var latest = TaskStateStore.Load(taskId);
            if (latest is not null && latest.Revision > record.Revision)
                return $"错误：动作 [{action}] 没写成——这份任务账在你读它之后被别人改过"
                     + $"（第 {record.Revision} → {latest.Revision} 版，可能是另一个进程或子 Agent）。"
                     + "重新用 TaskList 读一次再改。";

            return $"错误：动作 [{action}] 无法执行（可用：begin / done / fail / skip / finish / cancel；步骤是否已存在？）。";
        }

        return TaskStateStore.Describe(TaskStateStore.Load(taskId)!);
    }

    [Description("读长任务状态：不带 id 列未完成的任务；带 id 看这一步的细节（尝试次数 / 失败码 / 产物）。"
        + "进程重启后第一件事就该调它，看看有没有任务停在半路。")]
    public static string TaskList(
        [Description("任务号；留空 = 列出未完成的任务")] string taskId = "",
        [Description("是否包含已完成/已取消的任务（默认只列未完成的）")] bool includeFinished = false)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var one = TaskStateStore.Load(taskId.Trim());
            return one is null
                ? $"没有任务 [{taskId.Trim()}]。"
                : TaskStateStore.Describe(one);
        }

        var list = TaskStateStore.List(Core.Models.AgentSessionScope.Effective, includeFinished, 10);
        if (list.Count == 0)
            return includeFinished ? "还没有任务账。" : "没有未完成的任务（要看历史加 includeFinished=true）。";

        return string.Join("\n\n", list.Select(TaskStateStore.Describe));
    }
}
