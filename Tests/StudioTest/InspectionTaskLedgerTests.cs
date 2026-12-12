using Core.Services;
using FluentAssertions;
using TestModule.Execution;
using Xunit;

namespace StudioTest;

/// <summary>
/// 性能巡检接任务账（2026-12-02，审计 C3 的业务那一半之一）。
///
/// <para>要证明四件事：</para>
/// <para>① 建账带 4 个阶段步骤，类型是 <c>perf-inspection</c>（资源树里能和模型自建的任务区分开）；</para>
/// <para>② 阶段推进落盘（Begin/Done/Skip/Fail 都能在账上看到）；</para>
/// <para>③ 中止/取消/异常都能把账**结清**（不留 Running ⇒ 下次启动不会被恢复成 Interrupted）；</para>
/// <para>④ 记账失败**绝不影响巡检**（所有入口 best-effort，传 null 也不抛）。</para>
/// </summary>
[Collection("TaskStateStore")]
public class InspectionTaskLedgerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-perfledger-" + Guid.NewGuid().ToString("N")[..8]);

    public InspectionTaskLedgerTests() => TaskStateStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        TaskStateStore.RootOverride = null;
        TaskStateStore.ResetForTests();
    }

    [Fact]
    public void Start_CreatesFourPhaseSteps_WithOwnKind()
    {
        var id = InspectionTaskLedger.Start("性能巡检 12-02 15:00", "s1");

        id.Should().NotBeNullOrEmpty();

        var task = TaskStateStore.Load(id!)!;
        task.Kind.Should().Be(InspectionTaskLedger.Kind,
            "资源树/控制台要靠它区分「巡检」与「模型自建任务」");
        task.Steps.Select(s => s.Title).Should().Equal(InspectionTaskLedger.Phases);
        task.Status.Should().Be(TaskRunStatus.Pending);
    }

    [Fact]
    public void PhaseTransitions_ArePersisted()
    {
        var id = InspectionTaskLedger.Start("巡检")!;

        InspectionTaskLedger.Begin(id, InspectionTaskLedger.PhaseLogin);
        TaskStateStore.Load(id)!.Steps[0].Status.Should().Be(TaskStepStatus.Running);

        InspectionTaskLedger.Done(id, InspectionTaskLedger.PhaseLogin, ["可测试页面 12 个"]);
        var afterLogin = TaskStateStore.Load(id)!;
        afterLogin.Steps[0].Status.Should().Be(TaskStepStatus.Succeeded);
        afterLogin.Steps[0].Artifacts.Should().Contain("可测试页面 12 个");

        InspectionTaskLedger.Skip(id, InspectionTaskLedger.PhaseCustom, "本次未启用");
        TaskStateStore.Load(id)!.Steps[2].Status.Should().Be(TaskStepStatus.Skipped,
            "没开自定义功能点要记「跳过」，不能留一个永远 Pending 的步骤");
    }

    [Fact]
    public void Fail_MarksStepAndTask()
    {
        var id = InspectionTaskLedger.Start("巡检")!;

        InspectionTaskLedger.Fail(id, InspectionTaskLedger.PhasePages, "perf-aborted", "浏览器崩了");

        var task = TaskStateStore.Load(id)!;
        task.Steps[1].Status.Should().Be(TaskStepStatus.Failed);
        task.Steps[1].ErrorCode.Should().Be("perf-aborted");
        task.Status.Should().Be(TaskRunStatus.Failed);
    }

    [Fact]
    public void Finish_SettlesBothWays()
    {
        var ok = InspectionTaskLedger.Start("巡检 A")!;
        InspectionTaskLedger.Finish(ok, ok: true);
        TaskStateStore.Load(ok)!.Status.Should().Be(TaskRunStatus.Succeeded);

        var bad = InspectionTaskLedger.Start("巡检 B")!;
        InspectionTaskLedger.Finish(bad, ok: false, reason: "取不到菜单");
        var task = TaskStateStore.Load(bad)!;
        task.Status.Should().Be(TaskRunStatus.Failed);
        task.Reason.Should().Be("取不到菜单");
    }

    [Fact]
    public void CancelAndAbort_LeaveNoRunningTask()
    {
        var cancelled = InspectionTaskLedger.Start("巡检 C")!;
        InspectionTaskLedger.Begin(cancelled, InspectionTaskLedger.PhasePages);
        InspectionTaskLedger.Cancel(cancelled, "用户手动停止");
        TaskStateStore.Load(cancelled)!.Status.Should().Be(TaskRunStatus.Cancelled,
            "停在 Running ⇒ 下次启动被恢复成 Interrupted，看起来像巡检崩了");

        var aborted = InspectionTaskLedger.Start("巡检 D")!;
        InspectionTaskLedger.Begin(aborted, InspectionTaskLedger.PhaseLogin);
        InspectionTaskLedger.Abort(aborted, InspectionTaskLedger.PhaseLogin, "no-menu", "没取到菜单");
        var task = TaskStateStore.Load(aborted)!;
        task.Steps[0].Status.Should().Be(TaskStepStatus.Failed);
        task.Status.Should().Be(TaskRunStatus.Failed);
    }

    [Fact]
    public void NullTaskId_IsNoOp_AndNeverThrows()
    {
        var act = () =>
        {
            InspectionTaskLedger.Begin(null, InspectionTaskLedger.PhaseLogin);
            InspectionTaskLedger.Done(null, InspectionTaskLedger.PhaseLogin);
            InspectionTaskLedger.Skip(null, InspectionTaskLedger.PhaseCustom);
            InspectionTaskLedger.Fail(null, InspectionTaskLedger.PhasePages, "x");
            InspectionTaskLedger.Abort(null, InspectionTaskLedger.PhasePages, "x");
            InspectionTaskLedger.Finish(null, ok: true);
            InspectionTaskLedger.Cancel(null);
        };

        act.Should().NotThrow("建账失败（返回 null）时巡检必须照常跑 —— 账是旁路证据");
    }

    [Fact]
    public void Start_GeneratesUniqueIds()
    {
        var a = InspectionTaskLedger.Start("巡检 E");
        var b = InspectionTaskLedger.Start("巡检 E");

        a.Should().NotBe(b, "TaskStateStore.Create 同号会抛（防覆盖别人的账）⇒ 巡检的号必须自己保证唯一");
        TaskStateStore.ListRecent().Should().HaveCount(2);
    }
}
