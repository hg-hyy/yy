using System;
using Agent.Middlewares;
using Agent.Providers;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 上一轮计量回灌（2026-12-11，调研报告 ④ / FreeHand 口径）。
///
/// <para><b>验什么</b>：① 数据都在一行里（turn/tokens/cost/elapsed），模型看得见；
/// ② 未计价模型用 <c>~¥</c> 标出来，不能当成精确值；③ 数字变而结构不变 —— 前缀缓存
/// 靠这个；④ 空计量不注入（调用方自己判 IsEmpty）。</para>
/// </summary>
public class MeterContextProviderTests
{
    private static TokenUsageSummary Tokens(long inTok, long outTok, long micros, int unpriced = 0)
        => new()
        {
            Input = inTok,
            Output = outTok,
            Records = 1,
            CostMicros = micros,
            UnpricedRecords = unpriced,
        };

    [Fact]
    public void Format_contains_all_four_facts()
    {
        var line = MeterContextProvider.Format(Tokens(1200, 300, 1500), 7, 4, TimeSpan.FromSeconds(12.5));

        line.Should().Contain("turn=7");
        line.Should().Contain("tool=4");
        line.Should().Contain("tokens=1200/300");
        line.Should().Contain("¥0.002");
        line.Should().Contain("elapsed=12.5s");
    }

    [Fact]
    public void Unpriced_models_are_marked_approximate()
    {
        var line = MeterContextProvider.Format(Tokens(100, 50, 0, unpriced: 1), 1, 1, TimeSpan.Zero);
        line.Should().Contain("~¥", "价格表里没有的模型，金额是估算，不能报成精确值");
    }

    [Fact]
    public void Only_numbers_change_between_rounds()
    {
        var a = MeterContextProvider.Format(Tokens(100, 20, 500), 1, 1, TimeSpan.FromSeconds(1));
        var b = MeterContextProvider.Format(Tokens(900, 80, 900), 9, 7, TimeSpan.FromSeconds(9));

        // 去掉数字后两边应完全相同 —— 结构稳定才能保住这一行内部的前缀
        var shape = System.Text.RegularExpressions.Regex.Replace(a, "[0-9.,]+", "#");
        shape.Should().Be(System.Text.RegularExpressions.Regex.Replace(b, "[0-9.,]+", "#"));
    }

    [Fact]
    public void Empty_snapshot_is_recognized()
    {
        new TokenUsageSummary().IsEmpty.Should().BeTrue();
        Tokens(10, 5, 1).IsEmpty.Should().BeFalse();
    }
}
