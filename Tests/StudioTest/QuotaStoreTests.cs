using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>配额落库（2026-11-26）：跨重启、跨实例、租约幂等与超时回收。</summary>
public class QuotaStoreTests
{
    private static HostIdentity Identity(int requests, long tokens)
        => new([new IdentityUser("u", "t", new UserQuota(requests, tokens))]);

    private static string NewDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-quota-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "quota.db");
    }

    [Fact]
    public void 两个实例共享同一份日额度()
    {
        var db = NewDb();
        try
        {
            using var a = new SqliteQuotaStore(db);
            using var b = new SqliteQuotaStore(db);
            var ta = new UserQuotaTracker(Identity(1, 100_000), a);
            var tb = new UserQuotaTracker(Identity(1, 100_000), b);

            ta.TryBegin("u", 1000)!.Complete(500, 10);
            tb.TryBegin("u", 1000).Should().BeNull();
            tb.SnapshotFor("u").Requests.Should().Be(1);
            tb.SnapshotFor("u").Tokens.Should().Be(510);
        }
        finally { Directory.Delete(Path.GetDirectoryName(db)!, true); }
    }

    [Fact]
    public void 重启后账不清零()
    {
        var db = NewDb();
        try
        {
            using (var a = new SqliteQuotaStore(db))
                new UserQuotaTracker(Identity(5, 100_000), a).TryBegin("u", 1000)!.Complete(700, 30);

            using var restarted = new SqliteQuotaStore(db);
            var snap = new UserQuotaTracker(Identity(5, 100_000), restarted).SnapshotFor("u");
            snap.Requests.Should().Be(1);
            snap.Tokens.Should().Be(730);
        }
        finally { Directory.Delete(Path.GetDirectoryName(db)!, true); }
    }

    [Fact]
    public void 结算跨重启幂等()
    {
        var db = NewDb();
        try
        {
            string lease;
            using (var a = new SqliteQuotaStore(db))
            {
                var tracker = new UserQuotaTracker(Identity(5, 100_000), a);
                lease = tracker.TryBegin("u", 1000)!.Id;
                tracker.SnapshotFor("u").Tokens.Should().Be(1000);
            }
            lease.Should().NotBeEmpty();

            using (var b = new SqliteQuotaStore(db))
            {
                b.Settle(lease, 42);
                b.Settle(lease, 9999);   // 重复结算不能再改账
                new UserQuotaTracker(Identity(5, 100_000), b).SnapshotFor("u").Tokens.Should().Be(42);
            }
        }
        finally { Directory.Delete(Path.GetDirectoryName(db)!, true); }
    }

    [Fact]
    public void 没跑起来的租约跨实例归还()
    {
        var db = NewDb();
        try
        {
            using var a = new SqliteQuotaStore(db);
            using var b = new SqliteQuotaStore(db);
            var ta = new UserQuotaTracker(Identity(1, 100_000), a);
            var tb = new UserQuotaTracker(Identity(1, 100_000), b);

            ta.TryBegin("u", 1000)!.Dispose();
            tb.TryBegin("u", 1000).Should().NotBeNull();
        }
        finally { Directory.Delete(Path.GetDirectoryName(db)!, true); }
    }

    [Fact]
    public void 进程被杀留下的租约会超时回收()
    {
        var db = NewDb();
        try
        {
            var now = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
            using var a = new SqliteQuotaStore(db, () => now);
            using var b = new SqliteQuotaStore(db, () => now);
            var ta = new UserQuotaTracker(Identity(1, 100_000), a);
            var tb = new UserQuotaTracker(Identity(1, 100_000), b);

            ta.TryBegin("u", 1000);   // 永不结算 = 进程被杀
            tb.TryBegin("u", 1000).Should().BeNull();

            now = now.AddMinutes(31);
            tb.TryBegin("u", 1000).Should().NotBeNull();
            tb.SnapshotFor("u").Requests.Should().Be(1);
        }
        finally { Directory.Delete(Path.GetDirectoryName(db)!, true); }
    }

    [Fact]
    public void 跨天各记各的不互相扣()
    {
        var db = NewDb();
        try
        {
            var day = new DateOnly(2026, 11, 26);
            using var store = new SqliteQuotaStore(db);
            var tracker = new UserQuotaTracker(Identity(1, 100_000), store, () => day);

            tracker.TryBegin("u", 1000)!.Complete(500, 10);
            day = day.AddDays(1);
            tracker.SnapshotFor("u").Requests.Should().Be(0);
            tracker.TryBegin("u", 1000).Should().NotBeNull();
            tracker.SnapshotFor("u").Requests.Should().Be(1);
        }
        finally { Directory.Delete(Path.GetDirectoryName(db)!, true); }
    }
}
