using Core.Services;
using FluentAssertions;
using TestModule.Execution;
using Xunit;

namespace StudioTest;

/// <summary>
/// 用例执行接任务账（2026-12-02，审计 C3 业务侧第二项）。
///
/// <para>口径（与巡检同一套，但有三处不同，都要钉住）：</para>
/// <para>① 任务 <c>Succeeded</c> ＝ **这一轮跑完了**，不代表用例全过；</para>
/// <para>② 进度用 <c>TaskStep.Note</c> **覆盖式**写（artifacts 有 20 条上限，最需要的最新一条会被挤掉）；</para>
/// <para>③ 结账**幂等**：早退分支先判 Failed 之后，外层 finally 不许再改成 Succeeded。</para>
/// </summary>
[Collection("TaskStateStore")]
public class TestRunLedgerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-runledger-" + Guid.NewGuid().ToString("N")[..8]);

    public TestRunLedgerTests() => TaskStateStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        TaskStateStore.RootOverride = null;
        TaskStateStore.ResetForTests();
    }

    [Fact]
    public void Start_CreatesFourPhaseSteps_WithOwnKind()
    {
        var id = TestRunLedger.Start("用例执行 · 选跑（12 条）", "s1");

        id.Should().NotBeNullOrEmpty();
        var task = TaskStateStore.Load(id!)!;
        task.Kind.Should().Be(TestRunLedger.Kind, "资源树要靠它区分「用例执行」与「巡检」/模型自建任务");
        task.Steps.Select(s => s.Title).Should().Equal(TestRunLedger.Phases);
    }

    [Fact]
    public void Progress_OverwritesNote_InsteadOfAppending()
    {
        var id = TestRunLedger.Start("用例执行")!;
        TestRunLedger.Begin(id, TestRunLedger.PhaseCases);

        TestRunLedger.Progress(id, TestRunLedger.PhaseCases, "已跑 5/100，最后：A");
        TestRunLedger.Progress(id, TestRunLedger.PhaseCases, "已跑 10/100，最后：B");

        var step = TaskStateStore.Load(id)!.Steps[TestRunLedger.PhaseCases];
        step.Note.Should().Be("已跑 10/100，最后：B", "进度是「现在到哪了」，不是流水账");
        step.Artifacts.Should().BeEmpty("进度不能塞 artifacts —— 20 条上限会把最新那条挤掉");
    }

    [Fact]
    public void ProgressNote_SurvivesAsInterruptedEvidence()
    {
        // 模拟"跑到一半进程没了"：账停在 Running + 最后一句进度
        var id = TestRunLedger.Start("用例执行")!;
        TestRunLedger.Begin(id, TestRunLedger.PhaseCases);
        TestRunLedger.Progress(id, TestRunLedger.PhaseCases, "已跑 7/100，最后：登录-正常登录");

        TaskStateStore.RecoverInterrupted();   // 启动恢复：Running ⇒ Interrupted

        var task = TaskStateStore.Load(id)!;
        task.Status.Should().Be(TaskRunStatus.Interrupted);
        task.Steps[TestRunLedger.PhaseCases].Note.Should().Be("已跑 7/100，最后：登录-正常登录",
            "恢复之后仍要能回答「断在第几条」");
    }

    [Fact]
    public void Finish_IsIdempotent_SoEarlyFailIsNotOverwritten()
    {
        var failed = TestRunLedger.Start("引擎没起来")!;
        TestRunLedger.Fail(failed, TestRunLedger.PhasePrepare, "engine-not-ready", "引擎未就绪");
        TestRunLedger.Finish(failed, ok: false, reason: "引擎未就绪");

        // 外层 finally 无条件再结一次账（旧实现会把它改成 Succeeded）
        TestRunLedger.Finish(failed, ok: true);

        TaskStateStore.Load(failed)!.Status.Should().Be(TaskRunStatus.Failed,
            "已经结过账的不能被 finally 的 Finish(ok:true) 覆盖");

        var cancelled = TestRunLedger.Start("被停止")!;
        TestRunLedger.Cancel(cancelled, "用户停止执行用例");
        TestRunLedger.Finish(cancelled, ok: true);
        TaskStateStore.Load(cancelled)!.Status.Should().Be(TaskRunStatus.Cancelled);
    }

    [Fact]
    public void FinishOk_MeansRunCompleted_NotAllCasesPassed()
    {
        var id = TestRunLedger.Start("用例执行")!;
        TestRunLedger.Done(id, TestRunLedger.PhaseCases);   // 有失败用例也照样 Done

        TestRunLedger.Finish(id, ok: true);

        TaskStateStore.Load(id)!.Status.Should().Be(TaskRunStatus.Succeeded,
            "任务状态 = 这一轮跑完了；用例失败数在报告/摘要里，不改变账的状态");
    }

    [Fact]
    public void CancelledRun_SkipsCasesPhase_InsteadOfMarkingDone()
    {
        var id = TestRunLedger.Start("用例执行")!;
        TestRunLedger.Begin(id, TestRunLedger.PhaseCases);
        TestRunLedger.Skip(id, TestRunLedger.PhaseCases, "执行被停止，剩余用例未跑");
        TestRunLedger.Cancel(id, "用户停止执行用例");

        var task = TaskStateStore.Load(id)!;
        task.Steps[TestRunLedger.PhaseCases].Status.Should().Be(TaskStepStatus.Skipped,
            "被停止的批次不能显示「逐条执行已完成」");
        task.Steps[TestRunLedger.PhaseCases].Error.Should().Contain("停止");
    }

    [Fact]
    public void NullTaskId_IsNoOp_AndNeverThrows()
    {
        var act = () =>
        {
            TestRunLedger.Begin(null, TestRunLedger.PhasePrepare);
            TestRunLedger.Done(null, TestRunLedger.PhasePrepare);
            TestRunLedger.Skip(null, TestRunLedger.PhaseCases);
            TestRunLedger.Fail(null, TestRunLedger.PhasePrepare, "x");
            TestRunLedger.Progress(null, TestRunLedger.PhaseCases, "x");
            TestRunLedger.Finish(null, ok: true);
            TestRunLedger.Cancel(null);
        };

        act.Should().NotThrow("建账失败时执行必须照常跑 —— 账是旁路证据");
    }

    [Fact]
    public void Start_GeneratesUniqueIds()
    {
        var a = TestRunLedger.Start("用例执行");
        var b = TestRunLedger.Start("用例执行");

        a.Should().NotBe(b, "Create 同号会抛（防覆盖别人的账）⇒ 号必须自己保证唯一");
    }
}
