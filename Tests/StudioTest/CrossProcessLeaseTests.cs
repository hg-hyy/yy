using Agent.Services;
using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 跨进程会话租约（2026-12-01）。
///
/// <para>它解决的是**进程之间**的同 key 互斥：`TryBeginActive` 只看得见本进程的活跃会话表，
/// 而"服务 + 控制台同时开"或两个宿主都提供 Web UI 时，同一个 session key 会被两个进程同时驱动，
/// 历史交错写进同一个 SessionId 且不报错。</para>
///
/// <para>用两个 <see cref="SqliteA2ATaskStore"/> 实例（同一 db 文件）模拟两个进程 ——
/// 这是唯一能验证"跨进程"的姿势，单实例测不出任何东西。</para>
/// </summary>
public class CrossProcessLeaseTests : IDisposable
{
    private readonly string _dir;
    private readonly string _db;

    public CrossProcessLeaseTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "a2a-lease-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _db = Path.Combine(_dir, "a2a_tasks.db");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public async Task TwoInstances_OnlyOneGetsLease()
    {
        var a = new SqliteA2ATaskStore(_db);
        var b = new SqliteA2ATaskStore(_db);

        await using var first = await CrossProcessLease.TryAcquireAsync(a, "chat:iso");
        first.Should().NotBeNull();

        var second = await CrossProcessLease.TryAcquireAsync(b, "chat:iso");
        second.Should().BeNull("同一个会话不能同时被两个宿主实例处理");

        // 别的会话不受影响
        var other = await CrossProcessLease.TryAcquireAsync(b, "chat:other");
        other.Should().NotBeNull();
        if (other is not null) await other.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_ReleasesForOthers()
    {
        var a = new SqliteA2ATaskStore(_db);
        var b = new SqliteA2ATaskStore(_db);

        var lease = await CrossProcessLease.TryAcquireAsync(a, "chat:iso");
        lease.Should().NotBeNull();
        await lease!.DisposeAsync();

        await using var again = await CrossProcessLease.TryAcquireAsync(b, "chat:iso");
        again.Should().NotBeNull("释放后另一个实例应该能拿到");
    }

    [Fact]
    public async Task DoubleDispose_IsSafe()
    {
        var store = new SqliteA2ATaskStore(_db);
        var lease = await CrossProcessLease.TryAcquireAsync(store, "chat:iso");

        await lease!.DisposeAsync();
        await lease.DisposeAsync();   // 幂等：请求收尾与 run 收尾都可能走到

        (await CrossProcessLease.TryAcquireAsync(new SqliteA2ATaskStore(_db), "chat:iso"))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task SameInstance_CanReenter()
    {
        var store = new SqliteA2ATaskStore(_db);

        await using var first = await CrossProcessLease.TryAcquireAsync(store, "chat:iso");
        await using var second = await CrossProcessLease.TryAcquireAsync(store, "chat:iso");

        first.Should().NotBeNull();
        second.Should().NotBeNull("同一实例自己的租约可重入（进程内互斥由 TryBeginActive 负责）");
    }
}
