using System;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 三因子排序增益（2026-12-11，Hindsight v1.3.2 search/reranking.py）。
///
/// <para><b>验什么</b>：① 公式是乘法（相对比例，跨打分口径可比）；② 缺失信号取 0.5 ⇒
/// boost 恒 1（能在部分元数据上安全启用）；③ 增益上限受 α 限制（±10%/±10%/±5%），
/// 不能让时间信号把一条无关内容顶上去；④ 证据数对数封顶（防刷屏）。</para>
/// </summary>
public class RelevanceBoostTests
{
    [Fact]
    public void Neutral_signals_leave_base_unchanged()
    {
        RelevanceBoost.Apply(0.8).Should().BeApproximately(0.8, 1e-9);
        RelevanceBoost.Apply(0.8, RelevanceBoost.Neutral, RelevanceBoost.Neutral, RelevanceBoost.Neutral)
            .Should().BeApproximately(0.8, 1e-9);
    }

    [Fact]
    public void Boosts_are_multiplicative()
    {
        // 手动展开公式，确认不是加法
        var got = RelevanceBoost.Apply(1.0, recency: 1.0, temporal: 1.0, proof: 1.0);
        var expected = (1 + 0.2 * 0.5) * (1 + 0.2 * 0.5) * (1 + 0.1 * 0.5);
        got.Should().BeApproximately(expected, 1e-9);
    }

    [Fact]
    public void Max_boost_is_bounded_by_alphas()
    {
        var best = RelevanceBoost.Apply(1.0, recency: 1.0, temporal: 1.0, proof: 1.0);
        var worst = RelevanceBoost.Apply(1.0, recency: 0.0, temporal: 0.0, proof: 0.0);

        // 1.1 × 1.1 × 1.05 = 1.2705；hindsight 注释的 +21% 只算了两个 α=0.2 的因子
        best.Should().BeLessThan(1.28, "三个增益上限 ≈ +27%");
        worst.Should().BeGreaterThan(0.76, "三个增益下限 ≈ -23%（0.9×0.9×0.95）");
    }

    [Fact]
    public void Recency_decays_linearly_to_floor()
    {
        var now = new DateTime(2026, 12, 11);
        RelevanceBoost.Recency(now, now).Should().Be(1.0);
        RelevanceBoost.Recency(now.AddDays(-365), now).Should().Be(0.1);
        RelevanceBoost.Recency(now.AddDays(-1000), now).Should().Be(0.1,
            "有下限，老记忆不会被打到 0 永远翻不了身");
        RelevanceBoost.Recency(now.AddDays(2), now).Should().Be(1.0, "时钟偏差不惩罚");
    }

    [Fact]
    public void Proof_is_log_scaled_and_capped()
    {
        RelevanceBoost.Proof(1).Should().Be(0.5, "单次确认中性");
        RelevanceBoost.Proof(150).Should().Be(1.0);
        RelevanceBoost.Proof(100000).Should().Be(1.0, "封顶，刷一百次也不能无限加分");
        RelevanceBoost.Proof(4).Should().BeGreaterThan(0.5).And.BeLessThan(1.0);
    }

    [Fact]
    public void Recent_fact_outweighs_stale_one_at_equal_proof()
    {
        var now = new DateTime(2026, 12, 11);
        var fresh = RelevanceBoost.Apply(
            Math.Log(1 + 5), recency: RelevanceBoost.Recency(now.AddDays(-1), now));
        var stale = RelevanceBoost.Apply(
            Math.Log(1 + 5), recency: RelevanceBoost.Recency(now.AddDays(-300), now));

        fresh.Should().BeGreaterThan(stale, "同确认次数下新的排前 —— 增益只做 ±10% 微调");
    }

    [Fact]
    public void Proof_still_dominates_recency()
    {
        var now = new DateTime(2026, 12, 11);
        var manyOld = RelevanceBoost.Apply(Math.Log(1 + 20),
            recency: RelevanceBoost.Recency(now.AddDays(-200), now));
        var fewFresh = RelevanceBoost.Apply(Math.Log(1 + 2),
            recency: RelevanceBoost.Recency(now, now));

        manyOld.Should().BeGreaterThan(fewFresh,
            "证据数主导，时间只是微调 —— 不能让一条刚说的闲话压过确认 20 次的事实");
    }
}
