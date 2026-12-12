// ─────────────────────────────────────────────────────────────────────────────
// SubAgentHostRegistryTests —— 子 Agent 任务登记表(2026-11-16 四次深挖)
//
// 这一遍专查委派的"账本"而不是委派本身.修了三个真问题:
//   ① EnsureLoaded 的双检锁是坏的:线程 A 翻完标记正在读文件的窗口里,
//      线程 B 的 StartTask 已经把新快照塞进列表,A 读完后 Clear() 把它整条抹掉;
//   ② 登记表/取消表/落盘锁是**实例**字段,落盘文件却是**进程级唯一**——
//      父与孙各自一份表写同一个 json,谁后写谁赢,孙层的任务父侧根本查不到,取消不掉;
//   ③ 同步委派从不登记取消句柄 ⇒ CancelSubAgent / 停止按钮覆盖不到它.
//
// ★ 登记表现在是进程级的:一个进程只有一份任务事实.
// ★ 单测必须把落盘指到临时目录 —— 绝不能写坏用户真实的 subagent-tasks.json.
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

// ★ 登记表是**进程级静态**的:同进程里任何一个测试类改它都会影响别的类.
//   xUnit 默认并行跑不同类 ⇒ 两个类各自 Reset 会互相把对方的落盘路径/加载标记抹掉
//   (症状是 Reload_MarksRunningTasksAsInterrupted 偶发 "Expected loaded not to be null").
//   凡碰 SubAgentHost 静态表的测试类都必须进同一个 collection.
[Collection("SubAgentHostRegistry")]
public class SubAgentHostRegistryTests : IDisposable
{
    private readonly string _dir;

    public SubAgentHostRegistryTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ts-subagent-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        SubAgentHost.ResetRegistryForTests(Path.Combine(_dir, "subagent-tasks.json"));
    }

    public void Dispose()
    {
        SubAgentHost.ResetRegistryForTests(null);
        try { Directory.Delete(_dir, true); } catch { /* 临时目录 */ }
    }

    private static SubAgentHost NewHost(int depth = 0, string parent = "ChatAgent")
        => new() { Depth = depth, ParentName = parent };

    private static SubAgentTaskSnapshot StartOn(SubAgentHost host, string key, string preview)
        => host.StartTask(key, key, preview, maxTurns: 5);

    // ── 登记表是进程级的 ──────────────────────────────────────────────────

    [Fact]
    public void SecondHost_SeesTasksStartedByTheFirstHost()
    {
        var host1 = NewHost();
        var snapshot = StartOn(host1, "alpha", "第一件活");

        // 孙层 / 另一次装配的 host:必须能看到同一份进程级登记表,
        // 否则父侧 CheckSubAgent / CancelSubAgent 对孙层任务全部落空
        var host2 = NewHost(depth: 1, parent: "alpha");
        host2.FindTask(snapshot.Id).Should().NotBeNull("登记表是进程级的，不是某个 host 的私有账本");
        host2.RecentTasks(5).Should().Contain(t => t.Id == snapshot.Id);
    }

    [Fact]
    public void Persist_RoundTrips_ThroughTheStoreFile()
    {
        var host = NewHost();
        var snapshot = StartOn(host, "beta", "要落盘的活");
        host.FinishTask(snapshot, SubAgentTaskState.Succeeded, "做完了");

        // 模拟"下一次装配":清空内存,允许从同一份文件重新加载
        SubAgentHost.ResetRegistryForTests(Path.Combine(_dir, "subagent-tasks.json"));

        var reloaded = NewHost().FindTask(snapshot.Id);
        reloaded.Should().NotBeNull("结束的任务要能跨装配查到（这是落盘的全部意义）");
        reloaded!.State.Should().Be(SubAgentTaskState.Succeeded);
        reloaded.Result.Should().Be("做完了");
    }

    [Fact]
    public void Reload_MarksRunningTasksAsInterrupted()
    {
        // 进程重启时还在 Running 的任务不可能有结果 —— 谎报"运行中"会让用户一直等
        var ghost = new SubAgentTaskSnapshot
        {
            Id = "ghost001",
            AgentKey = "gamma",
            AgentName = "gamma",
            TaskPreview = "重启前没跑完的活",
            MaxTurns = 5,
            State = SubAgentTaskState.Running,
        };
        File.WriteAllText(
            Path.Combine(_dir, "subagent-tasks.json"),
            JsonConvert.SerializeObject(new[] { ghost }));

        // 重新允许加载(指向同一个临时文件)
        SubAgentHost.ResetRegistryForTests(Path.Combine(_dir, "subagent-tasks.json"));

        var loaded = NewHost().FindTask("ghost001");
        loaded.Should().NotBeNull();
        loaded!.State.Should().Be(SubAgentTaskState.Interrupted,
            "进程都重启了，Running 是谎话；必须标成 Interrupted 并给出说明");
        loaded.Result.Should().Contain("中断");
    }

    [Fact]
    public void ForgetCancel_RemovesTheHandleWithoutTouchingTaskState()
    {
        var host = NewHost();
        var snapshot = StartOn(host, "delta", "还没开始跑");

        using var cts = new CancellationTokenSource();
        host.RegisterCancel(snapshot.Id, cts);
        host.ForgetCancel(snapshot.Id);

        host.CancelTask(snapshot.Id).Should().BeFalse("句柄已摘，不能再取消");
        NewHost().FindTask(snapshot.Id).Should().NotBeNull("ForgetCancel 不动任务状态");
    }

    // ── 结构断言:修过的三个点,谁改回去谁变红 ──────────────────────────────

    private static string HostSrc() => File.ReadAllText(Path.Combine(
        TestRepo.Root(), "src", "Agent", "Services", "SubAgentHost.cs"));

    private static string ToolsSrc() => File.ReadAllText(Path.Combine(
        TestRepo.Root(), "src", "Agent", "Tools", "SubAgentTools.cs"));

    [Fact]
    public void EnsureLoaded_DoesTheFileReadInsideTheTaskLock()
    {
        var src = HostSrc();

        int flip = src.IndexOf("_loaded = true;", StringComparison.Ordinal);
        int read = src.IndexOf("File.ReadAllText(", StringComparison.Ordinal);
        int clear = src.IndexOf("_tasks.Clear();", StringComparison.Ordinal);

        flip.Should().BeGreaterThan(0);
        read.Should().BeGreaterThan(flip, "读文件必须发生在翻标记之后（同一把锁内）");

        // ★ 关键判据:翻标记与 Clear/AddRange 之间不许出现"出锁又进锁".
        //   旧写法翻完标记就 `}` 出锁,读文件后再 `lock (_taskLock)` 填充 —— 竞态窗口就在这.
        var between = src[flip..clear];
        between.Should().NotContain("lock (_taskLock)",
            "EnsureLoaded 必须全程持锁：中途出锁就是给 StartTask 留出'塞了又被 Clear 抹掉'的竞态窗口");
    }

    [Fact]
    public void TaskRegistry_IsStatic_ProcessWideFactsNeedProcessWideState()
    {
        var src = HostSrc();

        src.Should().Contain("private static readonly List<SubAgentTaskSnapshot> _tasks");
        src.Should().Contain("private static readonly object _persistLock = new();",
            "落盘文件是进程级唯一的，锁按实例分就拦不住父子两个 host 并发写");
    }

    [Fact]
    public void SyncDelegation_AlsoRegistersACancelHandle()
    {
        var src = ToolsSrc();

        int runStart = src.IndexOf("public async Task<string> RunSubAgent(", StringComparison.Ordinal);
        int runEnd = src.IndexOf("public string StartSubAgent(", StringComparison.Ordinal);
        var body = src[runStart..runEnd];

        body.Should().Contain("RegisterCancel(snapshot.Id, linkedCts)",
            "同步委派也要可取消：否则 CancelSubAgent 与停止按钮都覆盖不到它");
        body.Should().Contain("ForgetCancel(snapshot.Id)", "结束后要摘句柄，不能挂在字典里不走");
    }

    [Fact]
    public void StartSubAgent_TaskRunMustNotTakeTheCancelToken()
    {
        // 传了 cts.Token 的话,"派出后立刻取消"会让任务在出生前被取消
        // ⇒ 执行体一次都不跑,FinishTask 永远不被调 ⇒ 快照永远停在"运行中".
        var src = ToolsSrc();
        var idx = src.IndexOf("var running = Task.Run(", StringComparison.Ordinal);
        idx.Should().BeGreaterThan(0);

        var line = src[idx..].Split('\n').First();
        line.Should().NotContain("cts.Token)",
            "Task.Run 不能带取消令牌：执行体必须总能跑起来、按取消态自己收尾");
    }
}
