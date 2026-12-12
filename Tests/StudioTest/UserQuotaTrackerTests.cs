using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>按人每日配额（2026-11-26）。钉住三件事：先预留后结算、超了不跑、没跑起来要还账。</summary>
public class UserQuotaTrackerTests
{
    private static HostIdentity Identity(int requests, long tokens)
        => new([new IdentityUser("u", "t", new UserQuota(requests, tokens))]);

    [Fact]
    public void 预留后按真实token结算()
    {
        var tracker = new UserQuotaTracker(Identity(10, 20_000));

        var lease = tracker.TryBegin("u", estimateTokens: 14_000);
        lease.Should().NotBeNull();
        tracker.SnapshotFor("u").Tokens.Should().Be(14_000);
        tracker.SnapshotFor("u").InFlightTokens.Should().Be(14_000);

        lease!.Complete(100, 20);

        var after = tracker.SnapshotFor("u");
        after.Requests.Should().Be(1);
        after.Tokens.Should().Be(120);
        after.InFlightTokens.Should().Be(0);
        after.RemainingTokens.Should().Be(19_880);
    }

    [Fact]
    public void 超额时拒绝并且不改账()
    {
        var tracker = new UserQuotaTracker(Identity(1, 100_000));
        var first = tracker.TryBegin("u");
        first.Should().NotBeNull();

        tracker.TryBegin("u").Should().BeNull();
        tracker.SnapshotFor("u").Requests.Should().Be(1);

        first!.Dispose();
        tracker.SnapshotFor("u").Requests.Should().Be(0);
        tracker.SnapshotFor("u").Tokens.Should().Be(0);
    }

    [Fact]
    public void 没真正跑起来时预留不计数()
    {
        var tracker = new UserQuotaTracker(Identity(5, 100_000));

        using (var lease = tracker.TryBegin("u"))
        {
            lease.Should().NotBeNull();
        }

        var snap = tracker.SnapshotFor("u");
        snap.Requests.Should().Be(0);
        snap.Tokens.Should().Be(0);
        snap.InFlightTokens.Should().Be(0);
    }

    [Fact]
    public void 结算只生效一次()
    {
        var tracker = new UserQuotaTracker(Identity(5, 100_000));
        var lease = tracker.TryBegin("u", estimateTokens: 1000)!;

        lease.Complete(10, 5);
        lease.Complete(1000, 1000);   // 重复调用不能再改账
        lease.Dispose();              // 也不能再退一次预留

        tracker.SnapshotFor("u").Tokens.Should().Be(15);
    }

    [Fact]
    public void 跨天自动归零()
    {
        var day = new DateOnly(2026, 11, 26);
        var tracker = new UserQuotaTracker(Identity(1, 100_000), () => day);

        tracker.TryBegin("u")!.Complete(500, 10);
        tracker.SnapshotFor("u").Requests.Should().Be(1);

        day = day.AddDays(1);
        var snap = tracker.SnapshotFor("u");
        snap.Date.Should().Be(new DateOnly(2026, 11, 27));
        snap.Requests.Should().Be(0);
        snap.Tokens.Should().Be(0);
    }

    [Fact]
    public void 不限配额时剩余为null()
    {
        var tracker = new UserQuotaTracker(HostIdentity.Empty());
        tracker.TryBegin("u")!.Complete(1, 1);

        var snap = tracker.SnapshotFor("u");
        snap.LimitTokens.Should().Be(0);
        snap.RemainingTokens.Should().BeNull();
    }
}
