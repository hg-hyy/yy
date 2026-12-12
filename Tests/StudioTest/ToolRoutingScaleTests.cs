using Agent.Middlewares;
using Agent.Tools;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// G7 现状探针（2026-12-07）：把"路由到底省了多少"变成可断言的事实。
///
/// <para><b>为什么需要这个文件</b>：文档说"无两段式 ToolSearch，常驻全量 schema"，
/// 但 <c>ToolRoutingState</c> 早就是渐进披露（常驻核心 + 意图组 + 单调挂载 + TTL +
/// <c>FindTools</c>/<c>RequestTools</c>/<c>DropTools</c>）。判断错没错，不该靠读注释，
/// 该靠"命中一个意图时实际挂几个工具"这个数字。</para>
/// </summary>
public class ToolRoutingScaleTests
{
    private static List<AITool> BuildPool()
        => ToolRoutingCatalog.AllKnownNames()
            .Select(n => (AITool)AIFunctionFactory.Create(() => "ok", n, "测试用假工具"))
            .ToList();

    [Fact]
    public void Routing_mounts_far_fewer_than_the_full_pool()
    {
        var pool = BuildPool();
        var state = new ToolRoutingState();
        state.SetAllTools(pool);

        var noIntent = state.Select("你好，今天怎么样").Count;
        var withIntent = state.Select("帮我截图看看这个页面").Count;

        // 实测（2026-12-07）：全量 176 / 无意图 22 / 命中截图 34 / 命中方案 39。
        // 门槛取"不超过全量的 40%"——留足余量，但只要路由被关掉或退化成全量，立刻会红。
        noIntent.Should().BeLessThan(pool.Count * 2 / 5,
            $"无意图时只该挂常驻核心（实测 {noIntent}/{pool.Count}）；接近全量说明路由没生效");
        withIntent.Should().BeLessThan(pool.Count * 2 / 5,
            $"命中意图也不该接近全量（实测 {withIntent}/{pool.Count}）");
    }

    [Fact]
    public void Catalog_covers_always_on_and_intent_groups()
    {
        // 常驻核心必须都在"已知名字"里，否则 Select 会把它当未收录 ⇒ 常挂（省不了）
        foreach (var name in ToolRoutingCatalog.AlwaysOn)
            ToolRoutingCatalog.AllKnownNames().Should().Contain(name,
                $"{name} 在 AlwaysOn 里但不在目录里 —— 它会被当成「未收录」每轮常挂");
    }

    [Fact]
    public void Unmatched_text_still_gets_always_on()
    {
        var pool = BuildPool();
        var state = new ToolRoutingState();
        state.SetAllTools(pool);

        var selected = state.Select("zzz 完全不匹配任何意图的字符串 qqq").Select(t => t.Name).ToHashSet();

        foreach (var name in ToolRoutingCatalog.AlwaysOn)
            if (pool.Any(t => t.Name == name))
                selected.Should().Contain(name, $"{name} 是常驻核心，任何一轮都必须在");
    }
}
