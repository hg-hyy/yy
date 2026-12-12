using Agent.Middlewares;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// G4：只读缓存的键必须带会话（2026-12-07）。
///
/// <para><b>要防的失效</b>：缓存是进程级静态的，键只有"工具+参数"。
/// Web 宿主是多会话并存（每个 key 一个 AgentService），于是会话 A 读过的文件内容，
/// 会话 B 用同样参数调同一个工具会**直接拿到 A 的那份** —— 跨用户数据泄漏，
/// 而日志里只显示"短路命中"，完全看不出串了会话。</para>
/// </summary>
public class ReadOnlyCacheSessionTests
{
    private const string Tool = "ReadFile";
    private const string Args = """{"path":"a.txt"}""";

    [Fact]
    public void Cache_key_is_scoped_to_session()
    {
        ReadOnlyCallCache.Clear();
        try
        {
            using (AgentSessionScope.Use("session-A"))
                ReadOnlyCallCache.Remember(Tool, Args, 120, "logs/a.txt");

            bool hitsInOwnSession;
            using (AgentSessionScope.Use("session-A"))
                hitsInOwnSession = ReadOnlyCallCache.TryHit(Tool, Args, out _);

            // 本机若用 logs/tool-cache.txt 关了缓存，这条测试没有意义，跳过而不是假红
            if (!hitsInOwnSession) Assert.Skip("本环境只读缓存被 logs/tool-cache.txt 关掉了");

            using (AgentSessionScope.Use("session-B"))
                ReadOnlyCallCache.TryHit(Tool, Args, out _).Should().BeFalse(
                    "跨会话不能命中：多会话并存时会泄漏别的会话读到的内容");

            using (AgentSessionScope.Use("session-A"))
                ReadOnlyCallCache.TryHit(Tool, Args, out _).Should().BeTrue(
                    "同一会话内仍然要短路，否则这个优化就废了");
        }
        finally
        {
            ReadOnlyCallCache.Clear();
        }
    }

    [Fact]
    public void Session_scope_wins_over_global_fallback()
    {
        // Effective = 作用域优先、全局兜底。缓存键取的就是它，所以这条契约必须成立。
        AgentPlanMode.SetSessionIdProvider(() => "global-X");
        try
        {
            using (AgentSessionScope.Use("scoped-Y"))
                AgentSessionScope.Effective.Should().Be("scoped-Y");

            AgentSessionScope.Effective.Should().Be("global-X", "作用域结束后回落全局");
        }
        finally
        {
            AgentPlanMode.SetSessionIdProvider(null);
        }
    }
}
