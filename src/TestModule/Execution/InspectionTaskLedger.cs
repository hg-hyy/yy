using Core.Services;

namespace TestModule.Execution;

/// <summary>
/// 把「性能巡检」接进任务账（2026-12-02，审计 C3 的业务那一半之一）。
///
/// <para><b>为什么巡检需要账</b>：一次巡检要跑几十个页面、几十秒到几分钟。中途浏览器崩了 /
/// 内存超限 / 用户点停止时，现在只留下一条日志和半份报告 —— 事后没法回答
/// "跑到第几个页面断的、自定义功能点跑没跑"。任务账就是为这种"长流程中途没了"设计的
/// （第三态 <c>Interrupted</c> + 每步状态 + 产物），资源树里也已经能看见它。</para>
///
/// <para><b>三条边界</b>：</para>
/// <list type="number">
/// <item><b>只记阶段，不记每一页</b>：页数可能上百，而任务账的步骤上限是 50；
///   阶段级的账足以回答"断在哪一步"，逐页明细本来就在报告里。</item>
/// <item><b>全程 best-effort</b>：记账失败绝不能让巡检失败（账是旁路证据，
///   不是执行前提）。所以每个入口都吞异常并记一条 warning。</item>
/// <item><b>id 由本类生成</b>：<c>TaskStateStore.Create</c> 同号会抛（防覆盖别人的账），
///   这里用"时间戳 + 随机后缀"，并把冲突当成"这次没记账"。</item>
/// </list>
/// </summary>
public static class InspectionTaskLedger
{
    /// <summary>任务类型（资源树/控制台按它区分"这是巡检，不是模型自建的任务"）。</summary>
    public const string Kind = "perf-inspection";

    /// <summary>阶段（顺序即步骤 s1..s4，不要插在中间改序：旧账里的 stepId 会对不上）。</summary>
    public static readonly string[] Phases =
    [
        "登录并取菜单",
        "逐页响应测试",
        "自定义功能点",
        "生成报告",
    ];

    public const int PhaseLogin = 0;
    public const int PhasePages = 1;
    public const int PhaseCustom = 2;
    public const int PhaseReport = 3;

    private static string StepId(int phase) => "s" + (phase + 1);

    /// <summary>建账。返回任务号；失败返回 null（巡检照常跑）。</summary>
    public static string? Start(string title, string? sessionId = null)
    {
        try
        {
            var id = "perf-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
            TaskStateStore.Create(id, title, sessionId, Kind, Phases);
            return id;
        }
        catch (Exception ex)
        {
            Warn($"性能巡检建账失败（巡检不受影响）：{ex.Message}");
            return null;
        }
    }

    public static void Begin(string? taskId, int phase) => Guard(taskId, () =>
        TaskStateStore.BeginStep(taskId!, StepId(phase)));

    public static void Done(string? taskId, int phase, IEnumerable<string>? artifacts = null) => Guard(taskId, () =>
        TaskStateStore.CompleteStep(taskId!, StepId(phase), artifacts));

    /// <summary>跳过（例如本次没开自定义功能点）。</summary>
    public static void Skip(string? taskId, int phase, string? reason = null) => Guard(taskId, () =>
        TaskStateStore.SkipStep(taskId!, StepId(phase), reason));

    public static void Fail(string? taskId, int phase, string errorCode, string? error = null) => Guard(taskId, () =>
        TaskStateStore.FailStep(taskId!, StepId(phase), errorCode, error, retryable: false));

    /// <summary>整轮结束。<paramref name="ok"/> = false 时按失败结账并写明原因。</summary>
    public static void Finish(string? taskId, bool ok, string? reason = null) => Guard(taskId, () =>
    {
        if (ok) TaskStateStore.SetStatus(taskId!, TaskRunStatus.Succeeded);
        else TaskStateStore.SetStatus(taskId!, TaskRunStatus.Failed, reason);
    });

    public static void Cancel(string? taskId, string? reason = null) => Guard(taskId, () =>
        TaskStateStore.SetStatus(taskId!, TaskRunStatus.Cancelled, reason));

    /// <summary>把没结账的那一步标失败，再把整任务标失败（异常路径用）。</summary>
    public static void Abort(string? taskId, int phase, string errorCode, string? error = null) => Guard(taskId, () =>
    {
        TaskStateStore.FailStep(taskId!, StepId(phase), errorCode, error, retryable: false);
        TaskStateStore.SetStatus(taskId!, TaskRunStatus.Failed, error ?? errorCode);
    });

    private static void Guard(string? taskId, Action action)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        try { action(); }
        catch (Exception ex) { Warn($"性能巡检记账失败（巡检不受影响）：{ex.Message}"); }
    }

    private static void Warn(string message)
    {
        try { Core.Services.LogService.Instance.AddLog("PerformanceView", message, "warning"); }
        catch { /* 日志也不可用时保持静默：旁路证据不能影响主流程 */ }
    }
}
