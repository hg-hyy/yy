using System;
using System.Collections.Generic;
using System.Linq;
using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 检索结果的 token 预算裁剪（2026-12-11 修 break）。
///
/// <para><b>要防的失效</b>：一条超长命中排在中间时，旧实现 <c>break</c> 会把它后面的
/// 所有精准短文一起丢掉 —— 召回结果看似正常，实际只剩前半段，属于**静默漏召回**。
/// Hindsight 的判据是"超长条目只跳过自己"，本测试把它钉死。</para>
/// </summary>
public class TrimByTokensTests
{
    private static int Tokens(string s) => TokenEstimator.Estimate(s);

    [Fact]
    public void Oversized_item_does_not_evict_later_short_items()
    {
        // ★ 核心回归：短 / 超长 / 短，超长那条跳过自己，第 3 条必须还在。
        var short1 = new string('a', 100);
        var huge = new string('b', 12000);      // 远超预算
        var short2 = new string('c', 100);
        var items = new[] { short1, huge, short2 };

        var budget = Tokens(short1) + Tokens(short2) + 50;

        var picked = AgentFactory.TrimByTokens<string>(items.ToList(), s => s, budget, model: null);

        picked.Should().HaveCount(2);
        picked[0].Should().Be(short1);
        picked[1].Should().Be(short2, "超长条目只跳过自己 —— 不能连坐后面的精准短文");
    }

    [Fact]
    public void First_item_is_kept_even_when_oversized()
    {
        // floor：第一条无论如何保留，否则"检了等于没检"，模型以为知识库没内容。
        var hugeFirst = new string('x', 12000);
        var shortAfter = new string('y', 100);

        var picked = AgentFactory.TrimByTokens<string>(
            [hugeFirst, shortAfter], s => s, budgetTokens: 50, model: null);

        picked.Should().ContainSingle().Which.Should().Be(hugeFirst);
    }

    [Fact]
    public void All_items_fit_keeps_original_order()
    {
        var items = new[] { "甲", "乙", "丙", "丁" };
        var picked = AgentFactory.TrimByTokens<string>(items.ToList(), s => s, 1000, model: null);
        picked.Should().Equal(items);
    }

    [Fact]
    public void Single_item_shortcuts_without_token_check()
    {
        var only = new string('z', 20000);
        var picked = AgentFactory.TrimByTokens<string>([only], s => s, 10, model: null);
        picked.Should().ContainSingle();
    }

    [Fact]
    public void Result_never_exceeds_budget_when_floor_not_applied()
    {
        var items = Enumerable.Range(0, 20).Select(i => new string((char)('a' + i), 200)).ToList();
        var budget = 600;

        var picked = AgentFactory.TrimByTokens<string>(items, s => s, budget, model: null);
        var total = picked.Sum(Tokens);

        total.Should().BeLessThanOrEqualTo(budget + Tokens(items[0]),
            "跳过超长条目后，入选条目的总 token 仍在预算内（允许第一条 floor）");
    }
}
