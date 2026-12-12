using Agent.Tools;
using FluentAssertions;
using Microsoft.Playwright;
using System.Reflection;
using Xunit;

namespace StudioTest;

/// <summary>
/// 聊天模式浏览器工具的「页面来源」（2026-12-06）。
///
/// <para><b>钉住的是什么</b>：<c>SetPage</c> 只有执行链会调，聊天链从来没人推页 ⇒
/// <c>_page</c> 恒为 null ⇒ 工具一被调用就 <c>NullReferenceException</c>，
/// 返回 <c>[NavigateAsync] [导航失败]: Object reference not set to an instance of an object.</c>。
/// 模型据此断定"浏览器引擎坏了"，改用 HTTP 兜底 —— 病因被完全掩盖（128 上就是这么发生的）。</para>
///
/// <para>这一组用例要求：① 没有页面时给一句**人话**；② 有 <c>PageProvider</c> 时
/// 自动绑定并真正导航；③ 提供方失败时把原因原样带回去。</para>
/// </summary>
public class ChatBrowserPageProviderTests
{
    [Fact]
    public async Task Navigate_WithoutPageOrProvider_ReturnsHumanReadableReason()
    {
        var tools = new PlaywrightTools(null!);   // 既没 SetPage，也没 PageProvider

        var result = await tools.NavigateAsync("https://example.com", TestContext.Current.CancellationToken);

        result.Should().Contain("没有绑定浏览器页面",
            "否则模型会看到 NullReferenceException 的英文原文，进而误判成引擎故障");
        result.Should().NotContain("Object reference not set",
            "★ 这就是 128 上的原始失败文案，必须彻底消失");
    }

    [Fact]
    public async Task Navigate_WithProvider_BindsPageAndNavigates()
    {
        var page = DispatchProxy.Create<IPage, FakePage>();
        var fake = (FakePage)(object)page;

        var tools = new PlaywrightTools(null!)
        {
            PageProvider = _ =>
            {
                object? p = page;
                string? e = null;
                return Task.FromResult(new ValueTuple<object?, string?>(p, e));
            },
        };

        var result = await tools.NavigateAsync("https://example.com", TestContext.Current.CancellationToken);

        result.Should().Contain("导航成功");
        fake.GotoCalls.Should().Be(1, "取到页之后必须真的在那一页上导航");
        fake.LastGotoUrl.Should().Be("https://example.com");
        tools._page.Should().BeSameAs(page, "取到的页要绑到实例上，后续工具直接复用");
    }

    [Fact]
    public async Task Navigate_ProviderFails_SurfacesProviderReason()
    {
        var tools = new PlaywrightTools(null!)
        {
            PageProvider = _ =>
            {
                object? p = null;
                string? e = "连不上内置浏览器（http://127.0.0.1:9222）";
                return Task.FromResult(new ValueTuple<object?, string?>(p, e));
            },
        };

        var result = await tools.NavigateAsync("https://example.com", TestContext.Current.CancellationToken);

        result.Should().Contain("连不上内置浏览器", "提供方给的原因比一句空泛的失败有用得多");
    }

    [Fact]
    public async Task ListPages_WithoutPage_ExplainsInsteadOfNre()
    {
        var tools = new PlaywrightTools(null!);

        var result = await tools.ListPages(TestContext.Current.CancellationToken);

        result.Should().Contain("没有绑定浏览器页面");
        result.Should().NotContain("没有可用的浏览器上下文",
            "旧文案把'没人推页'说成'没有上下文'，会把人引向引擎排查");
    }

    [Fact]
    public async Task ClosedPage_IsReplacedByProvider()
    {
        var stale = DispatchProxy.Create<IPage, FakePage>();
        ((FakePage)(object)stale).Closed = true;

        var fresh = DispatchProxy.Create<IPage, FakePage>();
        var freshFake = (FakePage)(object)fresh;

        var tools = new PlaywrightTools(null!);
        tools.SetPage(stale);
        tools.PageProvider = _ =>
        {
            object? p = fresh;
            string? e = null;
            return Task.FromResult(new ValueTuple<object?, string?>(p, e));
        };

        var result = await tools.NavigateAsync("https://example.com", TestContext.Current.CancellationToken);

        result.Should().Contain("导航成功", "页被关掉（整页跳转/用户关页签）时应当重取一次，而不是每次失败一次");
        freshFake.GotoCalls.Should().Be(1);
        tools._page.Should().BeSameAs(fresh);
    }
}
