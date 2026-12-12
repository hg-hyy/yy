using System.Net;
using FluentAssertions;
using Shared.Helpers;
using Core.Helpers;
using Xunit;

namespace StudioTest;

/// <summary>
/// 监听地址回环判定（2026-11-29，P0 安全修复）。
/// 旧的字符串子串判断会被混合监听 / localhost.evil.com 骗过，跳过强制 Token。
/// </summary>
public class LoopbackUrlsTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5280", true)]
    [InlineData("http://localhost:5280", true)]
    [InlineData("https://[::1]:5280", true)]
    public void SingleLoopbackUrls_AreLoopback(string url, bool expected)
        => LoopbackUrls.IsLoopbackUrl(url).Should().Be(expected);

    [Theory]
    [InlineData("http://0.0.0.0:5280")]
    [InlineData("http://192.168.1.10:5280")]
    [InlineData("http://localhost.evil.com:5280")]   // 子串匹配的经典绕过
    [InlineData("http://127.0.0.1.nip.io:5280")]
    [InlineData("5290")]                             // 裸端口 = Kestrel 绑所有接口，非回环
    public void NonLoopbackUrls_AreNotLoopback(string url)
        => LoopbackUrls.IsLoopbackUrl(url).Should().BeFalse();

    [Fact]
    public void MixedListen_AnyNonLoopback_IsNotAllLoopback()
    {
        // 审计原文的触发串：含回环片段但实际绑 0.0.0.0
        LoopbackUrls.AreAllLoopback("http://0.0.0.0:5280;http://127.0.0.1:5281").Should().BeFalse(
            "只要有一项非回环，整体就不是回环——否则强制 Token 被绕过");
        LoopbackUrls.AreAllLoopback("http://0.0.0.0:5280,http://localhost:5281").Should().BeFalse();
    }

    [Fact]
    public void AllLoopback_RequiresEveryItemLoopback()
    {
        LoopbackUrls.AreAllLoopback("http://127.0.0.1:5280;http://localhost:5281").Should().BeTrue();
        LoopbackUrls.AreAllLoopback("http://[::1]:5280").Should().BeTrue();
    }

    [Fact]
    public void EmptyOrUnparseable_IsNotLoopback_FailClosed()
    {
        LoopbackUrls.AreAllLoopback("").Should().BeFalse();
        LoopbackUrls.AreAllLoopback(null).Should().BeFalse();
        LoopbackUrls.AreAllLoopback("not a url").Should().BeFalse();
    }
}
