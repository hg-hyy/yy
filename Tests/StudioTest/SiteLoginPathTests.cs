using Agent.Tools;
using Core.Models;
using FluentAssertions;
using TestModule.ViewModels;
using Xunit;

namespace StudioTest;

/// <summary>
/// 站点登录判定 + 页面路径比较（2026-12-09，跑 192.168.18.136 实测暴露的两个真 bug）。
///
/// <para><b>① 登录成功白名单漏了 <c>/index</c></b>：这个 SUT（V3.0.260612，radp 壳）
/// 登录后统一跳 <c>/index/appframe</c>。重写 <c>IsLoggedInByUrl</c> 时把旧实现里的
/// <c>/index</c> 弄丢了，现象是"表单填了、点了登录、URL 已经进主页，却报 20 秒超时"，
/// 日志只说"表单登录超时或凭据错误"——看着像口令错了，其实是判定不认这个落地路径。</para>
///
/// <para><b>② hash 路由比较永远不相等</b>：SPA 的路由在 <c>#</c> 里（<c>/scwg/#/generalize</c>），
/// 而 <c>Uri.PathAndQuery</c> 不含 fragment ⇒ 绝对 URL 被裁成 <c>/scwg</c>，
/// 和菜单里的 <c>/scwg/#/generalize</c> 永不相等。现象是"当前 URL 明明已经是目标，
/// 却报 12 秒没切到"，后续断言全落在旧页面上。</para>
/// </summary>
[Collection("AppDataRoot")]
public class SiteLoginPathTests
{
    // ── ② 路径比较（内部纯函数，直接跑）────────────────────────────────

    [Theory]
    [InlineData("/scwg/#/generalize", "https://192.168.18.136/scwg/#/generalize?ts=1796802403000", true)]
    [InlineData("/scwg/#/generalize", "https://192.168.18.136/scwg/#/tagsSnapshot", false)]
    [InlineData("/index/appframe", "https://192.168.18.136/index/appframe?dt=396&ts=1796801320000", true)]
    [InlineData("/index/appframe", "https://192.168.18.136/index/userStatistics", false)]
    [InlineData("/login", "https://192.168.18.136/login", true)]
    [InlineData("/a", "https://192.168.18.136/b", false)]
    public void Same_page_path_compares_hash_routes(string menuUrl, string pageUrl, bool expected)
    {
        PlaywrightTools.IsSamePagePath(menuUrl, pageUrl).Should().Be(expected);
    }

    [Fact]
    public void Same_page_path_ignores_query_but_not_hash()
    {
        PlaywrightTools.IsSamePagePath("/scwg/#/generalize", "https://h/scwg/#/generalize?x=1")
            .Should().BeTrue("query 是噪声");

        PlaywrightTools.IsSamePagePath("/scwg/#/generalize", "https://h/scwg/#/generalize/../other")
            .Should().BeFalse("hash 不同就是不同页");
    }

    // ── ① 登录判定 ───────────────────────────────────────────────────

    [Theory]
    [InlineData("https://192.168.18.136/index/appframe?dt=396", true)]
    [InlineData("https://192.168.18.136/index/userStatistics", true)]
    [InlineData("https://192.168.18.136/scwg/#/generalize", true)]
    [InlineData("https://192.168.18.136/login", false)]
    [InlineData("about:blank", false)]
    [InlineData("", false)]
    public void IsLoggedInByUrl_recognizes_the_radp_landing_path(string url, bool expected)
    {
        var prev = SiteProfile.Current;
        try
        {
            SiteProfile.Current = new SiteProfile();   // 不带站点自定义 ⇒ 走内置白名单
            new LoginService().IsLoggedInByUrl(url).Should().Be(expected);
        }
        finally { SiteProfile.Current = prev; }
    }

    [Fact]
    public void Site_profile_paths_take_precedence_over_the_builtin_list()
    {
        var prev = SiteProfile.Current;
        try
        {
            SiteProfile.Current = new SiteProfile { LoggedInPathSegments = ["/custom-home"] };

            var svc = new LoginService();

            svc.IsLoggedInByUrl("https://h/custom-home/main").Should().BeTrue(
                "站点配置优先：接新系统不该改代码");
            svc.IsLoggedInByUrl("https://h/index/appframe").Should().BeFalse(
                "配置了自定义路径就以它为准，内置白名单不再兜底");
            svc.IsLoggedInByUrl("https://h/login").Should().BeFalse("登录页永远不算已登录");
        }
        finally { SiteProfile.Current = prev; }
    }
}
