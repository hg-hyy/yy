using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 长任务状态账(2026-11-18,审计 P1-2).
///
/// <para>要证明四件事:
/// ① <b>第三态存在且含义正确</b>——"正在跑的时候进程没了"既不是成功也不是失败;
/// ② <b>步骤账能回答"试过几次 / 留下什么"</b>——这是日志推不出来的;
/// ③ <b>写盘是原子的</b>——半截 JSON 的表现是"任务凭空消失";
/// ④ <b>重启恢复是幂等的</b>——反复调不会把 Interrupted 反复改写,也不会把别的状态改掉.</para>
/// </summary>
[Collection("TaskStateStore")]
public class TaskStateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-tasks-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _taskId = "ut-" + Guid.NewGuid().ToString("N")[..8];

    public TaskStateStoreTests() => TaskStateStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        TaskStateStore.RootOverride = null;
        TaskStateStore.ResetForTests();
    }

    private TaskRecord NewTask(params string[] steps)
        => TaskStateStore.Create(_taskId, "测试任务", "s1", "test", steps.Length == 0 ? null : steps);

    [Fact]
    public void Create_WritesStepsInOrder()
    {
        var task = NewTask("准备", "执行", "校验");

        task.Status.Should().Be(TaskRunStatus.Pending);
        task.Steps.Select(s => s.Id).Should().Equal("s1", "s2", "s3");
        task.Steps.Should().OnlyContain(s => s.Status == TaskStepStatus.Pending && s.Attempts == 0);
        TaskStateStore.Load(_taskId).Should().NotBeNull("建账要落盘，否则重启就没了");
    }

    [Fact]
    public void Create_WithoutSteps_MakesOneStep()
    {
        var task = TaskStateStore.Create(_taskId, "一次性任务");

        task.Steps.Should().ContainSingle();
        task.Steps[0].Title.Should().Be("一次性任务");
    }

    [Fact]
    public void BeginStep_MovesTaskToRunning_AndCountsAttempts()
    {
        NewTask("准备");

        TaskStateStore.BeginStep(_taskId, "s1").Should().BeTrue();

        var task = TaskStateStore.Load(_taskId)!;
        task.Status.Should().Be(TaskRunStatus.Running, "第一步开始跑，整任务就从 Pending 变 Running");
        task.Steps[0].Status.Should().Be(TaskStepStatus.Running);
        task.Steps[0].Attempts.Should().Be(1);
        task.Steps[0].StartedAt.Should().NotBeNull();
    }

    [Fact]
    public void BeginStep_IsIdempotentWhileRunning()
    {
        NewTask("准备");
        TaskStateStore.BeginStep(_taskId, "s1");

        TaskStateStore.BeginStep(_taskId, "s1");

        TaskStateStore.Load(_taskId)!.Steps[0].Attempts.Should().Be(1, "重复调 begin 不该把次数算两遍");
    }

    [Fact]
    public void CompleteStep_RecordsArtifacts()
    {
        NewTask("准备");
        TaskStateStore.BeginStep(_taskId, "s1");

        TaskStateStore.CompleteStep(_taskId, "s1", ["D:/out/report.html", "D:/out/report.html", "D:/out/data.json"]);

        var step = TaskStateStore.Load(_taskId)!.Steps[0];
        step.Status.Should().Be(TaskStepStatus.Succeeded);
        step.Artifacts.Should().Equal("D:/out/report.html", "D:/out/data.json");
        step.EndedAt.Should().NotBeNull();
    }

    [Fact]
    public void FailRetryable_GoesBackToPending_KeepingTheCount()
    {
        NewTask("准备");
        TaskStateStore.BeginStep(_taskId, "s1");

        TaskStateStore.FailStep(_taskId, "s1", "Timeout", "第一次超时", retryable: true);

        var task = TaskStateStore.Load(_taskId)!;
        task.Steps[0].Status.Should().Be(TaskStepStatus.Pending, "可重试的失败退回待办，而不是判死");
        task.Steps[0].ErrorCode.Should().Be("Timeout");
        task.Status.Should().NotBe(TaskRunStatus.Failed);

        TaskStateStore.BeginStep(_taskId, "s1");
        TaskStateStore.Load(_taskId)!.Steps[0].Attempts.Should().Be(2, "第二次尝试要留下痕迹");
    }

    [Fact]
    public void FailFinal_KillsStepAndTask()
    {
        NewTask("准备", "执行");
        TaskStateStore.BeginStep(_taskId, "s1");

        TaskStateStore.FailStep(_taskId, "s1", "Fatal", "浏览器进程退出", retryable: false);

        var task = TaskStateStore.Load(_taskId)!;
        task.Steps[0].Status.Should().Be(TaskStepStatus.Failed);
        task.Status.Should().Be(TaskRunStatus.Failed, "某一步判死 ⇒ 整任务失败（而不是继续往下跑）");
    }

    [Fact]
    public void SkipStep_DoesNotFailTheTask()
    {
        NewTask("准备", "可选");
        TaskStateStore.SkipStep(_taskId, "s2", "不需要");

        var task = TaskStateStore.Load(_taskId)!;
        task.Steps[1].Status.Should().Be(TaskStepStatus.Skipped);
        task.Status.Should().Be(TaskRunStatus.Pending);
    }

    [Fact]
    public void EmptyStepId_FallsBackToFirstUnfinished()
    {
        NewTask("准备", "执行");
        TaskStateStore.CompleteStep(_taskId, "s1");

        TaskStateStore.BeginStep(_taskId, "");

        TaskStateStore.Load(_taskId)!.Steps[1].Status.Should().Be(TaskStepStatus.Running,
            "模型经常只记得「下一步」，不记得 id");
    }

    [Fact]
    public void Finish_SetsEndedAt()
    {
        NewTask("准备");
        TaskStateStore.SetStatus(_taskId, TaskRunStatus.Succeeded);

        TaskStateStore.Load(_taskId)!.EndedAt.Should().NotBeNull();
    }

    [Fact]
    public void RecoverInterrupted_MarksRunningOnly_AndIsIdempotent()
    {
        NewTask("准备", "执行");
        TaskStateStore.BeginStep(_taskId, "s1");          // Running

        var other = TaskStateStore.Create(_taskId + "-pending", "没开始的任务");
        other.Status.Should().Be(TaskRunStatus.Pending, "确认另一个任务确实还没开始");

        TaskStateStore.RecoverInterrupted().Should().Be(1);

        var task = TaskStateStore.Load(_taskId)!;
        task.Status.Should().Be(TaskRunStatus.Interrupted);
        task.Reason.Should().Contain("先核实");
        TaskStateStore.Load(_taskId + "-pending")!.Status.Should().Be(TaskRunStatus.Pending,
            "从没开始过的任务不该被改成「中断」（那是两件事）");

        TaskStateStore.RecoverInterrupted().Should().Be(0, "幂等：第二次不该再改一次");
    }

    [Fact]
    public void Interrupted_TaskCanBeResumed()
    {
        NewTask("准备");
        TaskStateStore.BeginStep(_taskId, "s1");
        TaskStateStore.RecoverInterrupted();

        // 崩溃时那一步是 Running：恢复后必须退回待办并留标记（否则 BeginStep 会被"重入保护"挡住）
        TaskStateStore.Load(_taskId)!.Steps[0].Status.Should().Be(TaskStepStatus.Pending);
        TaskStateStore.Load(_taskId)!.Steps[0].ErrorCode.Should().Be("Interrupted");

        TaskStateStore.BeginStep(_taskId, "s1");

        var task = TaskStateStore.Load(_taskId)!;
        task.Status.Should().Be(TaskRunStatus.Running, "恢复后继续跑，状态要能回到 Running");
        task.Steps[0].Attempts.Should().Be(2);
        task.Steps[0].ErrorCode.Should().BeNull("重新开始要把上一次的失败标记清掉");
    }

    [Fact]
    public void CorruptFile_LoadsAsNull_NotThrow()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(TaskStateStore.PathFor(_taskId), "{ 半截 JSON");

        TaskStateStore.Load(_taskId).Should().BeNull("坏一份只当没有这一份，绝不能让读账把主流程带崩");
    }

    [Fact]
    public void Caps_KeepFilesSmall()
    {
        var many = Enumerable.Range(1, TaskStateStore.MaxSteps + 20).Select(i => "步骤" + i).ToArray();
        var task = TaskStateStore.Create(_taskId, "超长任务", steps: many);

        task.Steps.Should().HaveCount(TaskStateStore.MaxSteps);

        var artifacts = Enumerable.Range(1, TaskStateStore.MaxArtifactsPerStep + 10).Select(i => "a" + i).ToArray();
        TaskStateStore.AddArtifact(_taskId, "s1", artifacts[0]);
        TaskStateStore.CompleteStep(_taskId, "s1", artifacts);

        TaskStateStore.Load(_taskId)!.Steps[0].Artifacts.Should()
            .HaveCount(TaskStateStore.MaxArtifactsPerStep, "产物不设上限 ⇒ 一个任务文件能长到几 MB");
    }

    [Fact]
    public void List_FiltersBySession_AndFinished()
    {
        TaskStateStore.Create(_taskId, "本会话", "s1");
        TaskStateStore.Create(_taskId + "-x", "别的会话", "s2");
        TaskStateStore.SetStatus(_taskId, TaskRunStatus.Succeeded);

        TaskStateStore.List("s1").Should().ContainSingle().Which.Id.Should().Be(_taskId);
        TaskStateStore.List("s1", includeFinished: false).Should().BeEmpty();
        TaskStateStore.List(null, includeFinished: true).Should().HaveCount(2);
    }

    [Fact]
    public void ConcurrentUpdates_DoNotLoseSteps()
    {
        NewTask(Enumerable.Range(1, 12).Select(i => "步骤" + i).ToArray());

        Parallel.For(1, 13, i =>
        {
            var id = "s" + i;
            TaskStateStore.BeginStep(_taskId, id);
            TaskStateStore.CompleteStep(_taskId, id, ["art" + i]);
        });

        var task = TaskStateStore.Load(_taskId)!;
        task.Steps.Count(s => s.Status == TaskStepStatus.Succeeded).Should().Be(12,
            "并发写同一份账必须串行化，否则后写的覆盖前写的");
        task.Steps.SelectMany(s => s.Artifacts).Should().HaveCount(12);
    }

    [Fact]
    public void Describe_ShowsAttemptsAndArtifacts()
    {
        NewTask("准备");
        TaskStateStore.BeginStep(_taskId, "s1");
        TaskStateStore.FailStep(_taskId, "s1", "Timeout", "超时", retryable: true);
        TaskStateStore.BeginStep(_taskId, "s1");
        TaskStateStore.CompleteStep(_taskId, "s1", ["D:/out/a.json"]);

        var text = TaskStateStore.Describe(TaskStateStore.Load(_taskId)!);

        text.Should().Contain("第 2 次");
        text.Should().Contain("D:/out/a.json");
        text.Should().Contain("1/1 步完成");
    }

    // ── ★ 2026-12-02：进度备注（覆盖式，给"用例执行断在第几条"用） ──────────────

    [Fact]
    public void SetStepNote_Overwrites_AndIgnoresEmpty()
    {
        NewTask("准备", "执行");

        TaskStateStore.SetStepNote(_taskId, "s2", "已跑 5/100").Should().BeTrue();
        TaskStateStore.SetStepNote(_taskId, "s2", "已跑 10/100").Should().BeTrue();
        TaskStateStore.SetStepNote(_taskId, "s2", "   ").Should().BeFalse("空备注不该写盘（也不该清掉上一句）");

        TaskStateStore.Load(_taskId)!.Steps[1].Note.Should().Be("已跑 10/100",
            "进度是覆盖式的：artifacts 有 20 条上限，最需要的最新一条会被挤掉");
    }

    [Fact]
    public void SetStepNote_UnknownStep_DoesNotThrow()
    {
        NewTask("准备");

        var act = () => TaskStateStore.SetStepNote(_taskId, "s99", "x");

        act.Should().NotThrow("账是旁路证据：步骤号对不上只该「没写进去」，不能把执行带崩");
    }

    // ── ★ 2026-12-02：资源树列示用的 ListRecent ──────────────────────────────

    [Fact]
    public void ListRecent_EmptyDirectory_ReturnsEmpty()
    {
        TaskStateStore.ListRecent().Should().BeEmpty("新装机器还没跑过任务，不能抛也不能编");
    }

    [Fact]
    public void ListRecent_OrdersByUpdatedAtDescending()
    {
        TaskStateStore.Create("a", "先跑的", "s1", "test", ["一步"]);
        TaskStateStore.Create("b", "后跑的", "s1", "test", ["一步"]);

        // 让 a 更新（真实顺序靠 updatedAt，不靠文件名）
        Thread.Sleep(15);
        TaskStateStore.SetStatus("a", TaskRunStatus.Running);

        TaskStateStore.ListRecent().Select(r => r.Id).Should().Equal(["a", "b"],
            "资源树要按更新时间倒序，最新在上的那个才是用户正在等的");
    }

    [Fact]
    public void ListRecent_RespectsLimit()
    {
        for (int i = 0; i < 5; i++) TaskStateStore.Create("t" + i, "任务" + i, "s1", "test", ["一步"]);

        TaskStateStore.ListRecent(limit: 3).Should().HaveCount(3);
    }

    [Fact]
    public void ListRecent_SkipsCorruptFile_InsteadOfReturningNothing()
    {
        TaskStateStore.Create("good", "好的", "s1", "test", ["一步"]);
        File.WriteAllText(Path.Combine(_root, "broken.json"), "{ 这不是合法 JSON");

        var list = TaskStateStore.ListRecent();

        list.Should().ContainSingle("一个坏文件不能把整个列表打空");
        list[0].Id.Should().Be("good");
    }
}

/// <summary>工具层:三个工具的错误文案必须给出下一步怎么做.</summary>
[Collection("TaskStateStore")]
public class TaskToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ts-tasktools-" + Guid.NewGuid().ToString("N")[..8]);

    public TaskToolsTests() => TaskStateStore.RootOverride = _root;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        TaskStateStore.RootOverride = null;
        TaskStateStore.ResetForTests();
    }

    [Fact]
    public void BeginThenUpdateDone_Works()
    {
        var text = Agent.Tools.TaskTools.TaskBegin("跑一次巡检", ["打开页面", "采数据"]);
        text.Should().Contain("task-");

        var id = ExtractId(text);
        Agent.Tools.TaskTools.TaskUpdate(id, "done", "s1", ["D:/out/a.json"]).Should().Contain("a.json");
        Agent.Tools.TaskTools.TaskList(id).Should().Contain("1/2 步完成");
    }

    [Fact]
    public void UnknownTask_ExplainsHowToCreateOne()
    {
        var text = Agent.Tools.TaskTools.TaskUpdate("task-does-not-exist", "done");

        text.Should().Contain("错误");
        text.Should().Contain("TaskBegin");
        text.Should().Contain("TaskList");
    }

    [Fact]
    public void UnknownAction_ListsValidActions()
    {
        var id = ExtractId(Agent.Tools.TaskTools.TaskBegin("x", ["a"]));

        var text = Agent.Tools.TaskTools.TaskUpdate(id, "explode");

        text.Should().Contain("begin").And.Contain("done").And.Contain("fail");
    }

    [Fact]
    public void EmptyTitle_IsRejected()
        => Agent.Tools.TaskTools.TaskBegin("  ").Should().Contain("错误");

    [Fact]
    public void ListWithoutTasks_SaysSo()
        => Agent.Tools.TaskTools.TaskList().Should().Contain("没有未完成的任务");

    private static string ExtractId(string text)
    {
        var start = text.IndexOf("task-", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "TaskBegin 的返回里必须带任务号：" + text);
        var end = text.IndexOf(']', start);
        return end > start ? text[start..end] : text[start..].Split('\n')[0].Trim();
    }
}
