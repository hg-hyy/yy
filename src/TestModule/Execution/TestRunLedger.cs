using Core.Services;

namespace TestModule.Execution;

/// <summary>
/// 把「用例执行」接进任务账（2026-12-02，审计 C3 业务侧第二项）。
///
/// <para><b>三层"步骤"别混</b>（这是本设计最容易搞错的地方）：</para>
/// <list type="number">
/// <item><b>测试步骤</b>（<c>TestCaseItem.TestCaseSteps</c>）＝ 业务动作（点哪个按钮、断言什么），
///   属于**用例内容**，已经在用例 JSON / 执行结果 / 报告里 —— <b>不进账</b>；</item>
/// <item><b>账步骤</b>（<see cref="TaskStep"/>）＝ 进度刻度，一条账最多 50 个；</item>
/// <item>本类用的是第 2 种：**一次执行 = 一条账，账步骤 = 4 个阶段**。</item>
/// </list>
///
/// <para><b>为什么不是"一条用例 = 一步"</b>：一次"连续运行全部用例集"轻松上百条用例，
/// 而步骤上限是 50（超出的静默截断）；用例结果也已有 <c>RunResumeStore</c> 快照、
/// 执行结果 JSON、JUnit/HTML 报告三份，账里再存一份迟早对不上。
/// "断在第几条"靠 <see cref="Progress"/> 覆盖式写 <c>TaskStep.Note</c> 回答。</para>
///
/// <para><b>状态语义</b>：任务 <c>Succeeded</c> ＝ **这一轮跑完了**，不代表用例全过；
/// 失败条数进报告/摘要。只有"引擎没起来 / 一条都没跑成"才判 <c>Failed</c> ——
/// 否则"3 条用例失败"会让账显示失败，与"执行本身成功"混淆。</para>
/// </summary>
public static class TestRunLedger
{
    /// <summary>任务类型（资源树/控制台按它区分"这是用例执行"）。</summary>
    public const string Kind = "test-run";

    /// <summary>阶段（顺序即步骤 s1..s4；不要插在中间改序，旧账里的 stepId 会对不上）。</summary>
    public static readonly string[] Phases =
    [
        "准备执行环境",
        "逐条执行用例",
        "落库与汇总",
        "报告与摘要",
    ];

    public const int PhasePrepare = 0;
    public const int PhaseCases = 1;
    public const int PhasePersist = 2;
    public const int PhaseReport = 3;

    private static string StepId(int phase) => "s" + (phase + 1);

    /// <summary>建账。返回任务号；失败返回 null（执行照常跑）。</summary>
    public static string? Start(string title, string? sessionId = null)
    {
        try
        {
            var id = "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
            TaskStateStore.Create(id, title, sessionId, Kind, Phases);
            return id;
        }
        catch (Exception ex)
        {
            Warn($"用例执行建账失败（执行不受影响）：{ex.Message}");
            return null;
        }
    }

    public static void Begin(string? taskId, int phase) => Guard(taskId, () =>
        TaskStateStore.BeginStep(taskId!, StepId(phase)));

    public static void Done(string? taskId, int phase, IEnumerable<string>? artifacts = null) => Guard(taskId, () =>
        TaskStateStore.CompleteStep(taskId!, StepId(phase), artifacts));

    public static void Skip(string? taskId, int phase, string? reason = null) => Guard(taskId, () =>
        TaskStateStore.SkipStep(taskId!, StepId(phase), reason));

    public static void Fail(string? taskId, int phase, string errorCode, string? error = null) => Guard(taskId, () =>
        TaskStateStore.FailStep(taskId!, StepId(phase), errorCode, error, retryable: false));

    /// <summary>
    /// 进度心跳（覆盖式）：<c>已跑 7/100，最后：登录-正常登录</c>。
    /// <para>崩溃后账被恢复成 <c>Interrupted</c>，这句话就是"断在哪"的答案。
    /// 调用方负责节流（别每条用例都写一次盘）。</para>
    /// </summary>
    public static void Progress(string? taskId, int phase, string text) => Guard(taskId, () =>
        TaskStateStore.SetStepNote(taskId!, StepId(phase), text));

    /// <summary>
    /// 整轮结账。<b>已经结过账（终态）就什么都不做</b> —— 否则"引擎没起来"分支先判了
    /// Failed，外层 finally 又会把它改成 Succeeded。
    /// </summary>
    public static void Finish(string? taskId, bool ok, string? reason = null)
        => Settle(taskId, ok ? TaskRunStatus.Succeeded : TaskRunStatus.Failed, reason);

    public static void Cancel(string? taskId, string? reason = null)
        => Settle(taskId, TaskRunStatus.Cancelled, reason);

    private static void Settle(string? taskId, TaskRunStatus status, string? reason)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;

        Guard(taskId, () =>
        {
            var current = TaskStateStore.Load(taskId!);
            if (current is null) return;

            if (current.Status is TaskRunStatus.Succeeded or TaskRunStatus.Failed or TaskRunStatus.Cancelled)
                return;   // 已结账：不覆盖（早退路径与 finally 都会来结一次）

            TaskStateStore.SetStatus(taskId!, status, reason);
        });
    }

    private static void Guard(string? taskId, Action action)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        try { action(); }
        catch (Exception ex) { Warn($"用例执行记账失败（执行不受影响）：{ex.Message}"); }
    }

    private static void Warn(string message)
    {
        try { Core.Services.LogService.Instance.AddLog("TestRunView", message, "warning"); }
        catch { /* 日志也不可用时保持静默：旁路证据不能影响主流程 */ }
    }
}
