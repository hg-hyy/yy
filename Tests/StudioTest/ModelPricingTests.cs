// ─────────────────────────────────────────────────────────────────────────────
// ModelPricingTests —— 按账单计价（2026-11-16，借鉴 TokenEconomizer）
//
// 补的是什么：账本只有三个 token 数量，回答不了「这次委派值不值」「压缩省了多少」——
// 而输入与输出单价通常差 4 倍，按 token 总数比较会得出相反的结论。
//
// 这里钉住三件事：
//   ① 微元公式 = tokens × 单价（化简后），且**整数**（double 累加会末位漂移）；
//   ② 未知模型回落默认表并标 IsKnown=false —— 宁可标"猜的"，也不假装知道；
//   ③ 缓存折扣只作参考值，**不进主口径**（端点自报 cached 与账单对不上）。
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.IO;
using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ModelPricingTests
{
    private static string NewTempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "ts-prices-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void KnownModel_PricesInputAndOutputSeparately()
    {
        var price = ModelPricing.For("deepseek-chat");

        price.IsKnown.Should().BeTrue();
        // 10k 入 @2.0/M + 1k 出 @8.0/M ⇒ 20000 + 8000 微元 = ¥0.028
        price.Micros(10_000, 1_000).Should().Be(28_000);
    }

    [Fact]
    public void LongestPrefixWins_Gpt4oMiniIsNotPricedAsGpt4o()
    {
        ModelPricing.For("gpt-4o-mini").Micros(1_000_000, 0)
            .Should().BeLessThan(ModelPricing.For("gpt-4o").Micros(1_000_000, 0),
                "前缀匹配必须长的那条优先，否则 mini 会被当成全尺寸计价");
    }

    [Fact]
    public void EndpointPrefixedModelName_StillMatches()
    {
        ModelPricing.For("https://gw.internal/v1/deepseek-chat").IsKnown.Should().BeTrue();
    }

    [Fact]
    public void UnknownModel_FallsBackAndIsMarked()
    {
        var price = ModelPricing.For("my-local-llm");

        price.IsKnown.Should().BeFalse();
        price.Micros(1_000, 1_000).Should().BeGreaterThan(0, "宁可给个量级，也不要因为不认识就报 0");
    }

    [Fact]
    public void OverrideFile_WinsOverDefaults()
    {
        var path = NewTempFile("# 注释行应被忽略\ndeepseek-chat=1,1,0.2\n");
        try
        {
            ModelPricing.SetOverridePathForTests(path);

            var price = ModelPricing.For("deepseek-chat");
            price.InputPerMillion.Should().Be(1.0);
            price.OutputPerMillion.Should().Be(1.0);
            price.CachedInputPerMillion.Should().Be(0.2);
            price.Micros(10_000, 1_000).Should().Be(11_000);
        }
        finally
        {
            ModelPricing.SetOverridePathForTests(null);
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void CacheDiscount_CountsOnlyTheHitPortion()
    {
        var price = ModelPricing.For("deepseek-chat");   // 2.0 入 / 0.5 缓存

        // 命中 4k（1.5 差价）= 6000 微元；cached 大于 input 时按 input 夹住
        price.CacheDiscountMicros(10_000, 4_000).Should().Be(6_000);
        price.CacheDiscountMicros(1_000, 99_999).Should().Be(1_500);
        price.CacheDiscountMicros(10_000, 0).Should().Be(0);
    }

    [Fact]
    public void FormatYuan_ScalesByMagnitude()
    {
        ModelPricing.FormatYuan(28_000).Should().Be("¥0.0280");
        ModelPricing.FormatYuan(12_345_678).Should().Be("¥12.35");
    }

    // ── TokenMeter 接线：金额进快照，且未知模型计数 ────────────────────────────

    [Fact]
    public void Meter_AccumulatesCostAndCountsUnpriced()
    {
        TokenUsageSummary? captured = null;

        using (TokenMeter.Begin((_, _, s) => captured = s))
        {
            TokenMeter.Add(10_000, 1_000, "deepseek-chat", "Chat", cachedInput: 4_000);
            TokenMeter.Add(1_000, 1_000, "my-local-llm", "Chat", cachedInput: null);
        }

        captured.Should().NotBeNull();
        captured!.Records.Should().Be(2);
        captured.CostMicros.Should().Be(28_000 + ModelPricing.For("my-local-llm").Micros(1_000, 1_000));
        captured.UnpricedRecords.Should().Be(1);
        captured.CacheDiscountMicros.Should().Be(6_000, "折扣另列，不进 CostMicros 主口径");
        captured.Format().Should().Contain("[费用]").And.Contain("*");
    }

    [Fact]
    public void Meter_EmptySummary_PrintsNoCost()
    {
        TokenUsageSummary? captured = null;

        using (TokenMeter.Begin((_, _, s) => captured = s)) { }

        captured!.IsEmpty.Should().BeTrue();
        captured.Format().Should().NotContain("[费用]", "没有任何请求时不该出现 ¥0——那会被读成「这轮免费」");
    }
}
