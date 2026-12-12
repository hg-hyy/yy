using Agent.Web;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>Prometheus 文本渲染（2026-11-26）。格式坏一行就整批采集失败，所以钉住 label 转义和按人聚合。</summary>
public class MetricsRendererTests
{
    [Fact]
    public void 基本指标都在并且label会转义()
    {
        var text = MetricsRenderer.Render(new MetricsSnapshot(
            Sessions: 3,
            MaxSessions: 64,
            IdleTimeoutMinutes: 30,
            IdentityEnabled: true,
            Quota: [new QuotaSnapshot("a\"b", 2, 28_000, 0, 10, 100_000, 72_000, new DateOnly(2026, 11, 26))],
            Usage: new UsageSnapshot(DateTimeOffset.Now, new UsageTotal(0, 0, 0, 0, 0), []),
            SessionUsers: new Dictionary<string, string>(),
            Resources: [],
            PendingApprovals: 1));

        text.Should().Contain("# TYPE teststudio_sessions gauge");
        text.Should().Contain("teststudio_sessions 3");
        text.Should().Contain("teststudio_sessions_limit 64");
        text.Should().Contain("teststudio_identity_enabled 1");
        text.Should().Contain("teststudio_pending_approvals 1");
        text.Should().Contain("teststudio_quota_requests_today{user=\"a\\\"b\"} 2");
        text.Should().Contain("teststudio_quota_tokens_remaining{user=\"a\\\"b\"} 72000");
    }

    [Fact]
    public void 会话用量按人聚合而不是按内部key()
    {
        var now = DateTimeOffset.Now;
        var rows = new[]
        {
            new UsageRow("web-s1", 2, 1000, 100, 1100, now, now),
            new UsageRow("web-s2", 1, 500, 50, 550, now, now),
            new UsageRow("web-s3", 1, 7, 3, 10, now, now),
        };
        var text = MetricsRenderer.Render(new MetricsSnapshot(
            Sessions: 3,
            MaxSessions: 64,
            IdleTimeoutMinutes: 30,
            IdentityEnabled: true,
            Quota: [],
            Usage: new UsageSnapshot(now, new UsageTotal(3, 4, 1507, 153, 1660), rows),
            SessionUsers: new Dictionary<string, string>
            {
                ["web-s1"] = "alice",
                ["web-s2"] = "Alice",   // 名字大小写不同仍是同一个人
            },
            Resources: [],
            PendingApprovals: 0));

        text.Should().Contain("teststudio_chat_requests_total{user=\"alice\"} 3");
        text.Should().Contain("teststudio_chat_input_tokens_total{user=\"alice\"} 1500");
        text.Should().Contain("teststudio_chat_output_tokens_total{user=\"alice\"} 150");
        text.Should().Contain("teststudio_chat_requests_total{user=\"shared\"} 1");
        text.Should().Contain("teststudio_quota_tokens_remaining{user=\"alice\"} -1");
    }
}
