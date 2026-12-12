// ─────────────────────────────────────────────────────────────────────────────
// CacheChurnDetectorTests —— 前缀缓存抖动告警（2026-11-15）
//
// 背景：前缀缓存未命中是"每轮都付、UI 完全看不见"的那笔钱。
// 这里钉住的不是统计准确性，而是**不误报**：
//   端点没上报缓存字段 ⇒ 不判定；输入太短 ⇒ 不判定；命中一次 ⇒ 计数清零。
// 误报比不报更糟——用户会学会无视这条告警。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class CacheChurnDetectorTests
{
    private const string Model = "test-model";
    private const string Tag = "Chat";

    [Fact]
    public void UnreportedCache_IsIgnored()
    {
        CacheChurnDetector.Reset();

        for (var i = 0; i < 10; i++)
            CacheChurnDetector.Observe(Model, Tag, 50_000, 0, cacheReported: false);

        var snapshot = CacheChurnDetector.Snapshot();
        snapshot.Misses.Should().Be(0, "端点没填缓存字段时「没命中」无从判断，不能算账");
        snapshot.Warnings.Should().Be(0);
    }

    [Fact]
    public void ShortRequests_AreIgnored()
    {
        CacheChurnDetector.Reset();

        for (var i = 0; i < 10; i++)
            CacheChurnDetector.Observe(Model, Tag, CacheChurnDetector.MinInputTokens - 1, 0, true);

        CacheChurnDetector.Snapshot().Warnings.Should().Be(0,
            "短请求本来就没有缓存价值，命中不了是正常的");
    }

    [Fact]
    public void ConsecutiveMisses_WarnOnce_AtThreshold()
    {
        CacheChurnDetector.Reset();

        for (var i = 1; i < CacheChurnDetector.WarnAfterMisses; i++)
        {
            CacheChurnDetector.Observe(Model, Tag, 50_000, 0, true);
            CacheChurnDetector.Snapshot().Warnings.Should().Be(0, $"{i} 次还没到阈值，不该打扰");
        }

        CacheChurnDetector.Observe(Model, Tag, 50_000, 0, true);
        var snapshot = CacheChurnDetector.Snapshot();

        snapshot.Streak.Should().Be(CacheChurnDetector.WarnAfterMisses);
        snapshot.Warnings.Should().Be(1, "到阈值告一次就够，不能每轮刷");
    }

    [Fact]
    public void SingleHit_ResetsTheStreak()
    {
        CacheChurnDetector.Reset();
        for (var i = 0; i < 5; i++) CacheChurnDetector.Observe(Model, Tag, 50_000, 0, true);

        CacheChurnDetector.Observe(Model, Tag, 50_000, 12_000, true);
        CacheChurnDetector.Snapshot().Streak.Should().Be(0, "命中一次说明前缀是好的，计数必须清零");

        CacheChurnDetector.Observe(Model, Tag, 50_000, 0, true);
        CacheChurnDetector.Snapshot().Streak.Should().Be(1, "清零后重新数");
    }

    [Fact]
    public void SwitchingModelOrTag_StartsAFreshCount()
    {
        CacheChurnDetector.Reset();
        for (var i = 0; i < 4; i++) CacheChurnDetector.Observe("model-a", "Chat", 50_000, 0, true);
        CacheChurnDetector.Snapshot().Streak.Should().BeGreaterThan(0);

        CacheChurnDetector.Observe("model-b", "Chat", 50_000, 0, true);

        CacheChurnDetector.Snapshot().Streak.Should().Be(1,
            "换模型等于换了一套缓存，旧账不能算到新模型头上");
    }

    [Fact]
    public void Warnings_DoNotRepeatEveryTurn()
    {
        CacheChurnDetector.Reset();
        for (var i = 0; i < 30; i++) CacheChurnDetector.Observe(Model, Tag, 50_000, 0, true);

        var warnings = CacheChurnDetector.Snapshot().Warnings;
        warnings.Should().BeGreaterThan(0, "持续未命中必须被告警");
        warnings.Should().BeLessThanOrEqualTo(30 / CacheChurnDetector.WarnAfterMisses,
            "告警要节流：30 轮里最多按阈值间隔告几次，不能刷屏");
    }
}
