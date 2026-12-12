using Agent.Web;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// gRPC 端点鉴权（2026-12-01）。
///
/// <para>为什么单独钉这一层：HTTP 那套中间件只覆盖 <c>/v1/*</c> 与 <c>/a2a</c>，
/// gRPC 走的是另一条请求处理路径（HTTP/2 + MapGrpcService），中间件**管不到**。
/// 加了 gRPC 端口而不加校验，等于开了一个绕过令牌的旁路。</para>
///
/// <para>判定逻辑从 <c>Authorize(ServerCallContext)</c> 抽成了纯函数
/// <c>IsAuthorized(authorization, apiKey)</c> —— 构造 ServerCallContext 成本太高，
/// 不抽出来就没人会给它写测试。</para>
/// </summary>
public class A2AGrpcAuthTests
{
    private static A2AGrpcAuthInterceptor Interceptor(string? token = null, params (string Name, string Token)[] users)
        => new(
            users.Length == 0
                ? HostIdentity.Empty()
                : new HostIdentity(users.Select(u => new IdentityUser(u.Name, u.Token))),
            token);

    [Fact]
    public void NoTokenAndNoUsers_AllowsEverything()
    {
        var auth = Interceptor();

        auth.IsAuthorized(null, null).Should().BeTrue("本机调试模式：Start 已保证这种部署只监听回环");
        auth.IsAuthorized("whatever", null).Should().BeTrue();
    }

    [Fact]
    public void SharedToken_RequiresExactMatch()
    {
        var auth = Interceptor(token: "s3cret");

        auth.IsAuthorized("Bearer s3cret", null).Should().BeTrue();
        auth.IsAuthorized(null, "s3cret").Should().BeTrue("x-api-key 与 HTTP 侧同一套");
        auth.IsAuthorized("Bearer wrong", null).Should().BeFalse();
        auth.IsAuthorized(null, null).Should().BeFalse();
        auth.IsAuthorized("Bearer S3CRET", null).Should().BeFalse("口令大小写敏感");
    }

    [Fact]
    public void IdentityUsers_ResolvePerUserToken()
    {
        var auth = Interceptor(users: [("alice", "tok-a"), ("bob", "tok-b")]);

        auth.IsAuthorized("Bearer tok-a", null).Should().BeTrue();
        auth.IsAuthorized("Bearer tok-b", null).Should().BeTrue();
        auth.IsAuthorized("Bearer nope", null).Should().BeFalse();
        auth.IsAuthorized(null, null).Should().BeFalse("配了身份表就不能匿名");
    }

    [Fact]
    public void IdentityUsers_TakePrecedenceOverSharedToken()
    {
        // 同时配了两者时，HTTP 侧的行为是"按个人身份解析"（共享 token 不再是万能钥匙）
        var auth = Interceptor(token: "s3cret", users: [("alice", "tok-a")]);

        auth.IsAuthorized("Bearer tok-a", null).Should().BeTrue();
        auth.IsAuthorized("Bearer s3cret", null).Should().BeFalse(
            "有身份表时共享口令不生效 —— 与 HTTP 中间件一致，否则等于留了个后门");
    }
}
