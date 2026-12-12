using A2A;
using Agent.Services;
using FluentAssertions;
using Xunit;
using ProtoTask = A2A.AgentTask;

namespace StudioTest;

/// <summary>
/// A2A 运行时存储：跨进程锁、事件落盘、重启收口（2026-12-01）。
///
/// <para>三块都是"进程内实现看着能用、多实例/重启就出事"的地方，所以判据必须落在
/// **两个实例**上：同一数据根开两个 store（模拟双开宿主），互斥、续租、接管都要验。</para>
/// </summary>
public class A2ARuntimeStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly string _db;

    public A2ARuntimeStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "a2a-runtime-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "a2a_tasks.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static ProtoTask MakeTask(string id, string contextId, A2A.TaskState state, string text = "")
    {
        var task = new ProtoTask
        {
            Id = id,
            ContextId = contextId,
            Status = new A2A.TaskStatus { State = state },
        };

        if (text.Length > 0)
        {
            var artifact = new Artifact { ArtifactId = "reply", Name = "reply" };
            artifact.Parts ??= [];
            artifact.Parts.Add(Part.FromText(text));
            task.Artifacts ??= [];
            task.Artifacts.Add(artifact);
        }

        return task;
    }

    // ── 跨进程锁 ───────────────────────────────────────────────

    [Fact]
    public async Task TwoInstances_OnlyOneGetsTheLock()
    {
        var a = new SqliteA2ATaskStore(_db);
        var b = new SqliteA2ATaskStore(_db);

        (await a.TryAcquireLockAsync("ctx-1")).Should().BeTrue("先来的应该拿到");
        (await b.TryAcquireLockAsync("ctx-1")).Should().BeFalse("同 contextId 只能有一个宿主在跑");

        // 不同 contextId 互不影响
        (await b.TryAcquireLockAsync("ctx-2")).Should().BeTrue();
    }

    [Fact]
    public async Task SameInstance_CanReenter()
    {
        var a = new SqliteA2ATaskStore(_db);

        (await a.TryAcquireLockAsync("ctx-1")).Should().BeTrue();
        (await a.TryAcquireLockAsync("ctx-1")).Should().BeTrue("自己的锁可以重入（同一会话的连续任务）");
    }

    [Fact]
    public async Task OnlyHolderCanRenewAndRelease()
    {
        var a = new SqliteA2ATaskStore(_db);
        var b = new SqliteA2ATaskStore(_db);

        await a.TryAcquireLockAsync("ctx-1");

        (await b.RenewLockAsync("ctx-1")).Should().BeFalse("非持有者续不了");
        await b.ReleaseLockAsync("ctx-1");
        (await b.TryAcquireLockAsync("ctx-1")).Should().BeFalse("非持有者也删不掉别人的锁");

        (await a.RenewLockAsync("ctx-1")).Should().BeTrue();
        await a.ReleaseLockAsync("ctx-1");
        (await b.TryAcquireLockAsync("ctx-1")).Should().BeTrue("持有者释放后别人才能拿");
    }

    [Fact]
    public async Task ExpiredLock_CanBeTakenOver()
    {
        var a = new SqliteA2ATaskStore(_db);
        var b = new SqliteA2ATaskStore(_db);

        // 极短 TTL 模拟"持有者崩溃后再也不续租"
        (await a.TryAcquireLockAsync("ctx-1", ttl: TimeSpan.FromMilliseconds(80))).Should().BeTrue();
        await Task.Delay(250);

        (await b.TryAcquireLockAsync("ctx-1")).Should().BeTrue("TTL 过期后必须能被接管，否则崩溃就是永久死锁");
    }

    // ── 事件落盘 ───────────────────────────────────────────────

    [Fact]
    public async Task Events_RoundTripInOrder()
    {
        var store = new SqliteA2ATaskStore(_db);

        await store.AppendEventAsync("t1", "artifact", "第一段");
        await store.AppendEventAsync("t1", "artifact", "第二段");
        await store.AppendEventAsync("t2", "artifact", "别的任务");

        var events = await store.LoadEventsAsync("t1");

        events.Should().HaveCount(2);
        events[0].Text.Should().Be("第一段");
        events[1].Text.Should().Be("第二段");
    }

    [Fact]
    public async Task Events_KeepOnlyRecent()
    {
        var store = new SqliteA2ATaskStore(_db);

        // 写 20 条：裁剪是每 16 次做一次（见 AppendEventAsync 注释），
        // 少于一个周期测不到裁剪，等于白测。
        for (int i = 0; i < 20; i++)
            await store.AppendEventAsync("t1", "artifact", "chunk-" + i, keepPerTask: 3);

        var events = await store.LoadEventsAsync("t1");

        // 裁剪是**软上限**：每 16 次写做一次，所以最多溢出 15 条（keepPerTask + 15）。
        // 断言绑死具体条数会把"节流"这个设计当成 bug —— 这里只钉两件事：裁剪确实发生了、
        // 留下的是最近的。
        events.Count.Should().BeLessThan(20, "裁剪必须发生");
        events.Count.Should().BeLessThanOrEqualTo(3 + 15, "溢出不超过一个裁剪周期");
        events[^1].Text.Should().Be("chunk-19", "保留的是**最近**的，不是最早的");
        events.Should().NotContain(e => e.Text == "chunk-0", "最早的应被裁掉");
    }

    // ── 陈旧锁清理（锁与任务的关联）────────────────────────────

    [Fact]
    public async Task Lock_OfTerminalTask_IsPurged()
    {
        var a = new SqliteA2ATaskStore(_db);
        await a.SaveTaskAsync("t1", MakeTask("t1", "ctx-1", A2A.TaskState.Completed), default);
        (await a.TryAcquireLockAsync("ctx-1")).Should().BeTrue();
        await a.BindLockTaskAsync("ctx-1", "t1");

        // 进程在 finally 之前被杀：锁还在，但任务已经终态 ⇒ 重启时应立即清掉
        var b = new SqliteA2ATaskStore(_db);
        (await b.PurgeStaleLocksAsync()).Should().Be(1);
        (await b.TryAcquireLockAsync("ctx-1")).Should().BeTrue("锁被清掉后同 contextId 才能继续用");
    }

    [Fact]
    public async Task Lock_OfRunningTask_IsKept()
    {
        var a = new SqliteA2ATaskStore(_db);
        await a.SaveTaskAsync("t1", MakeTask("t1", "ctx-1", A2A.TaskState.Working), default);
        (await a.TryAcquireLockAsync("ctx-1")).Should().BeTrue();
        await a.BindLockTaskAsync("ctx-1", "t1");

        var b = new SqliteA2ATaskStore(_db);
        (await b.PurgeStaleLocksAsync()).Should().Be(0, "任务还在跑，锁不能清");
        (await b.TryAcquireLockAsync("ctx-1")).Should().BeFalse();
    }

    [Fact]
    public async Task OwnLock_IsNotPurged()
    {
        var a = new SqliteA2ATaskStore(_db);
        (await a.TryAcquireLockAsync("ctx-1")).Should().BeTrue();

        // 自己的锁由 finally 释放；启动清理清掉它会掩盖"上一轮没释放"
        (await a.PurgeStaleLocksAsync()).Should().Be(0);
        (await a.RenewLockAsync("ctx-1")).Should().BeTrue();
    }

    // ── 事件增量拉取 ───────────────────────────────────────────

    [Fact]
    public async Task Events_SinceId_ReturnsOnlyNewer()
    {
        var store = new SqliteA2ATaskStore(_db);
        await store.AppendEventAsync("t1", "artifact", "a");
        await store.AppendEventAsync("t1", "artifact", "b");
        await store.AppendEventAsync("t1", "artifact", "c");

        var all = await store.LoadEventsAsync("t1");
        all.Should().HaveCount(3);

        var tail = await store.LoadEventsAsync("t1", sinceId: all[0].Id);
        tail.Should().HaveCount(2, "since 语义是「只取更新的」");
        tail[0].Text.Should().Be("b");

        (await store.LoadEventsAsync("t1", sinceId: all[^1].Id)).Should().BeEmpty("没有新事件时返回空");
    }

    // ── 重启收口 ───────────────────────────────────────────────

    [Fact]
    public async Task OrphanedWorkingTask_IsFailedOnRestart()
    {
        var first = new SqliteA2ATaskStore(_db);
        await first.SaveTaskAsync("t1", MakeTask("t1", "ctx-1", A2A.TaskState.Working, "中断前的产出"), default);

        // 新实例 = 宿主重启
        var second = new SqliteA2ATaskStore(_db);
        int recovered = await second.RecoverOrphanedAsync();

        recovered.Should().Be(1);

        // 读回来的任务必须存在：! 之后所有解引用都基于这一条
        var task = (await second.GetTaskAsync("t1", default))!;
        task.Status.State.Should().Be(A2A.TaskState.Failed, "中断的任务不能永远停在 WORKING");
        task.Status.Message!.Parts[0].Text.Should().Contain("重启");
        task.Artifacts![0].Parts[0].Text.Should().Be("中断前的产出", "已产出的内容要保留");
    }

    [Fact]
    public async Task OwnWorkingTask_IsNotRecovered()
    {
        var store = new SqliteA2ATaskStore(_db);
        await store.SaveTaskAsync("t1", MakeTask("t1", "ctx-1", A2A.TaskState.Working), default);

        // 同一实例（不是重启）不该把自己的活任务标死
        (await store.RecoverOrphanedAsync()).Should().Be(0);
        (await store.GetTaskAsync("t1", default))!.Status.State.Should().Be(A2A.TaskState.Working);
    }

    [Fact]
    public async Task WorkingTaskOfLivePeer_IsNotRecovered()
    {
        // A 抢到 contextId 的跨进程锁（未过期）＝ A 这个实例还活着
        var live = new SqliteA2ATaskStore(_db);
        await live.SaveTaskAsync("t1", MakeTask("t1", "ctx-1", A2A.TaskState.Working), default);
        (await live.TryAcquireLockAsync("ctx-1")).Should().BeTrue();

        // ★ 2026-12-05：B 启动收口不能把 A 正在跑的任务标成失败。
        //   双开 / 服务 + 控制台是受支持的部署形态，旧实现只看 owner <> me 就会误杀。
        var restarting = new SqliteA2ATaskStore(_db);
        (await restarting.RecoverOrphanedAsync()).Should().Be(0,
            "另一个实例的锁还没过期 ⇒ 它还在跑，不能按崩溃遗留处理");
        (await restarting.GetTaskAsync("t1", default))!.Status.State.Should().Be(A2A.TaskState.Working);
    }

    [Fact]
    public async Task CompletedTask_IsUntouchedByRecovery()
    {
        var first = new SqliteA2ATaskStore(_db);
        await first.SaveTaskAsync("t1", MakeTask("t1", "ctx-1", A2A.TaskState.Completed, "答案"), default);

        var second = new SqliteA2ATaskStore(_db);
        (await second.RecoverOrphanedAsync()).Should().Be(0);
        (await second.GetTaskAsync("t1", default))!.Status.State.Should().Be(A2A.TaskState.Completed);
    }
}
