using System;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 分段 token 估算 + 自校准.
///
/// <para>为什么值得单独测:这个数字直接决定"什么时候压缩历史""输出上限压到多少".
/// 原来只有一个常数 0.6 token/字符,出错也看不出来(只会表现为"压缩时机怪").
/// 现在分段规则一旦写错(例如把中文按 4 字符算),第一件事就是**中文长会话永远不压缩**,
/// 而账单上是实打实的超额输入.</para>
/// </summary>
public class TokenEstimatorTests : IDisposable
{
    public TokenEstimatorTests() => TokenEstimator.Reset();

    public void Dispose() => TokenEstimator.Reset();

    [Fact]
    public void Chinese_CountsOneTokenPerChar()
    {
        TokenEstimator.SegmentTokens("你好世界").Should().Be(4);
        TokenEstimator.SegmentTokens("登录测试用例").Should().Be(6);
    }

    [Fact]
    public void English_CountsOnePerFourChars_PerWord()
    {
        // hello(5→2) + 空格(1) + world(5→2)
        TokenEstimator.SegmentTokens("hello world").Should().Be(5);

        // 单字母也是 1 token(BPE 里 "a" 不会被切成 0 份)
        TokenEstimator.SegmentTokens("a b").Should().Be(3);
    }

    [Fact]
    public void Code_PunctuationCountsIndividually()
    {
        // { " a " : 1 } —— 标点各自成 token,数字 1 位
        TokenEstimator.SegmentTokens("{\"a\":1}").Should().Be(7);
    }

    [Fact]
    public void WhitespaceRun_CountsOnePerFour()
    {
        TokenEstimator.SegmentTokens("    ").Should().Be(1);      // 4 空格
        TokenEstimator.SegmentTokens("\t\t\t\t\t").Should().Be(2); // 5 空格 → ceil(5/4)=2
    }

    [Fact]
    public void EmptyAndNull_AreZero()
    {
        TokenEstimator.Estimate(null).Should().Be(0);
        TokenEstimator.Estimate("").Should().Be(0);
        TokenEstimator.SegmentTokens("").Should().Be(0);
    }

    [Fact]
    public void LongerText_AlwaysMoreTokens()
    {
        var shortText = TokenEstimator.Estimate("读取订单表");
        var longText = TokenEstimator.Estimate("读取订单表并按状态分组，统计每个状态的记录数");
        longText.Should().BeGreaterThan(shortText);
    }

    [Fact]
    public void Observe_MovesRatioTowardsRealUsage()
    {
        const string model = "glm-test";
        const string text = "这是一个用于校准的中文句子，长度足够产生两百多个 token 的样本。";
        // 用一个足够长的文本让估算值超过 MinSampleTokens
        var longText = string.Concat(System.Linq.Enumerable.Repeat(text, 20));

        var raw = TokenEstimator.Estimate(longText, model);
        raw.Should().BeGreaterThan(TokenEstimator.MinSampleTokens);

        // 端点实际只用了 60% ⇒ 比值应收敛到 0.6
        TokenEstimator.Observe(model, raw, (long)(raw * 0.6));

        var (ratio, samples) = TokenEstimator.Snapshot(model);
        samples.Should().Be(1);
        ratio.Should().BeApproximately(0.6, 0.02);

        // 同一个模型再估算,应套用校准比(向下取整误差 1 以内)
        var calibrated = TokenEstimator.Estimate(longText, model);
        calibrated.Should().BeInRange((int)(raw * 0.6) - 1, (int)(raw * 0.6) + 1);
    }

    [Fact]
    public void Observe_IgnoresTinySamples()
    {
        TokenEstimator.Observe("m", 10, 5);

        var (ratio, samples) = TokenEstimator.Snapshot("m");
        samples.Should().Be(0);
        ratio.Should().Be(1.0);
    }

    [Fact]
    public void Observe_IgnoresInsaneSamples()
    {
        // 估算 2000,实际 20:多半是端点把缓存 token 扣掉了或根本没报,不能拿它校准
        TokenEstimator.Observe("m", 2000, 20);

        var (_, samples) = TokenEstimator.Snapshot("m");
        samples.Should().Be(0);
    }

    [Fact]
    public void Ratio_IsClamped()
    {
        var longText = string.Concat(System.Linq.Enumerable.Repeat("这是一段用来把样本量撑过阈值的文本。", 30));
        var raw = TokenEstimator.Estimate(longText, "m");

        // 实际用量是估算的 2.6 倍 ⇒ 原始比值 2.6,但上限 1.6
        TokenEstimator.Observe("m", raw, (long)(raw * 2.6));

        var (ratio, _) = TokenEstimator.Snapshot("m");
        ratio.Should().Be(TokenEstimator.MaxRatio);
    }

    [Fact]
    public void Calibration_IsPerModel()
    {
        var longText = string.Concat(System.Linq.Enumerable.Repeat("按模型分开校准，不能互相污染。", 100));
        var raw = TokenEstimator.Estimate(longText, "a");

        TokenEstimator.Observe("a", raw, (long)(raw * 0.5));

        TokenEstimator.RatioFor("a").Should().BeLessThan(1.0);
        TokenEstimator.RatioFor("b").Should().Be(1.0);
    }

    // ── 输出预算联动(同一份判据的另一半)────────────────────────────────────

    [Fact]
    public void EffectiveOutput_KeepsConfigured_WhenInputIsSmall()
    {
        var effective = AiModelLimits.EffectiveMaxOutputTokens(
            configured: 8192, estimatedInputTokens: 5_000, contextWindow: 128_000, out var capped);

        effective.Should().Be(8192);
        capped.Should().BeFalse();
    }

    [Fact]
    public void EffectiveOutput_ShrinksToRemainingWindow()
    {
        // 窗口 10 万,输入 9.5 万,余量 max(512, 2000)=2000 ⇒ 可用 3000
        var effective = AiModelLimits.EffectiveMaxOutputTokens(
            configured: 32768, estimatedInputTokens: 95_000, contextWindow: 100_000, out var capped);

        effective.Should().Be(3_000);
        capped.Should().BeTrue();
    }

    [Fact]
    public void EffectiveOutput_NeverBelowFloor()
    {
        // 输入已经超过窗口:返回地板值而不是 0/负数——真正的动作是去压缩历史
        var effective = AiModelLimits.EffectiveMaxOutputTokens(
            configured: 8192, estimatedInputTokens: 200_000, contextWindow: 128_000, out var capped);

        effective.Should().Be(AiModelLimits.MinOutputTokens);
        capped.Should().BeTrue();
    }

    [Fact]
    public void EffectiveOutput_ZeroWindow_MeansNoClamp()
    {
        var effective = AiModelLimits.EffectiveMaxOutputTokens(
            configured: 4096, estimatedInputTokens: 100_000, contextWindow: 0, out var capped);

        effective.Should().Be(4096);
        capped.Should().BeFalse();
    }
}
