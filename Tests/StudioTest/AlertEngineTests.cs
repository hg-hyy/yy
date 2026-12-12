using System.Net;
using System.Net.Http;
using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>告警规则（2026-11-26）：阈值、事件窗口、去重冷却与 webhook。</summary>
public class AlertEngineTests
{
    private static MetricsSnapshot Snapshot(params QuotaSnapshot[] quota) => new(
        Sessions: 2, MaxSessions: 10, IdleTimeoutMinutes: 30, IdentityEnabled: true,
        Quota: quota, Usage: new UsageSnapshot(DateTimeOffset.UtcNow, new UsageTotal(0, 0, 0, 0, 0), []),
        SessionUsers: new Dictionary<string, string>(), Resources: [], PendingApprovals: 0);

    private static QuotaSnapshot Q(string user, long tokens, long limit, int requests = 0, int limitRequests = 0)
        => new(user, requests, tokens, 0, limitRequests, limit, limit - tokens, DateOnly.FromDateTime(DateTime.Now));

    [Fact]
    public void 没有规则时完全不触发()
    {
        var engine = new AlertEngine();
        engine.RecordEvent("quota_rejected", "u");
        engine.Evaluate(Snapshot(Q("u", 100, 100))).Should().BeEmpty();
        engine.FiredTotal.Should().Be(0);
    }

    [Fact]
    public void 配额阈值只触发一次冷却后重发()
    {
        var now = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        var rule = new AlertRule("token八成", "quotaTokensPct", 80, "warning", CooldownMinutes: 30);
        var engine = new AlertEngine([rule], now: () => now);
        var snap = Snapshot(Q("alice", 900, 1000));

        engine.Evaluate(snap).Should().HaveCount(1);
        engine.Evaluate(snap).Should().BeEmpty();
        engine.Recent.Should().HaveCount(1);
        engine.Recent[0].Subject.Should().Be("alice");
        engine.Recent[0].Message.Should().Contain("900/1000");

        now = now.AddMinutes(31);
        engine.Evaluate(snap).Should().HaveCount(1);
        engine.FiredTotal.Should().Be(2);
    }

    [Fact]
    public void 每个用户独立告警()
    {
        var rule = new AlertRule("请求九成", "quotaRequestsPct", 90);
        var engine = new AlertEngine([rule]);
        engine.Evaluate(Snapshot(
            Q("alice", 100, 1000, 9, 10),
            Q("bob", 100, 1000, 9, 10))).Should().HaveCount(2);
    }

    [Fact]
    public void 事件按窗口计数()
    {
        var now = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        var rule = new AlertRule("十分钟三次超额", "events", 3, "critical", Event: "quota_rejected", WindowMinutes: 10, CooldownMinutes: 0);
        var engine = new AlertEngine([rule], now: () => now);

        engine.RecordEvent("quota_rejected", "alice");
        engine.RecordEvent("quota_rejected", "bob");
        engine.Evaluate(Snapshot()).Should().BeEmpty();
        engine.RecordEvent("quota_rejected", "carol");

        var fired = engine.Evaluate(Snapshot());
        fired.Should().HaveCount(1);
        fired[0].Severity.Should().Be("critical");
        fired[0].Message.Should().Contain("3 次");

        now = now.AddMinutes(11);
        engine.Evaluate(Snapshot()).Should().BeEmpty();      // 老事件出窗，计数归零
        for (var i = 0; i < 3; i++) engine.RecordEvent("quota_rejected", "new" + i);
        engine.Evaluate(Snapshot()).Should().HaveCount(1);   // 新窗口内再次触发
    }

    [Fact]
    public void 会话数超阈值也告警()
    {
        var rule = new AlertRule("会话过多", "sessions", 2, "warning", CooldownMinutes: 0);
        var engine = new AlertEngine([rule]);
        engine.Evaluate(Snapshot()).Should().HaveCount(1);
        engine.Evaluate(Snapshot()).Should().HaveCount(1);   // 冷却 0 = 每次都报
    }

    [Fact]
    public void webhook收到纯文本告警载荷()
    {
        var handler = new CaptureHandler();
        using var http = new HttpClient(handler);
        var rule = new AlertRule("会话过多", "sessions", 1, "critical");
        var engine = new AlertEngine([rule], webhook: "https://example.invalid/hook", http: http);

        engine.Evaluate(Snapshot());
        // ★ 2026-12-04：webhook 走 Task.Run 异步发送。全量套件并行时 3s 窗口偶发不够
        //   （CI/本机负载高时线程池排队），放宽到 15s；超时仍失败，不改变判定强度。
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (handler.Body is null && DateTime.UtcNow < deadline) Thread.Sleep(20);

        handler.Body.Should().NotBeNull();
        handler.Body.Should().Contain("会话过多");
        handler.Body.Should().Contain("msgtype");
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
