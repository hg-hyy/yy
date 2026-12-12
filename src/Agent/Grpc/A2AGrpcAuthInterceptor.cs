using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Agent.Web;

/// <summary>
/// gRPC 端点的令牌校验（2026-12-01）。
///
/// <para><b>为什么必须有</b>：JSON-RPC 那套鉴权是 ASP.NET 管道里的中间件，只覆盖 <c>/v1/*</c>
/// 与 <c>/a2a</c>；gRPC 走的是完全不同的请求处理路径（HTTP/2 + 独立的 <c>MapGrpcService</c>），
/// 中间件管不到它。加 gRPC 端口而不加鉴权，等于开了一个**绕过令牌的旁路** —— 只要知道端口，
/// 就能建任务、跑 Agent、读别人的任务状态。</para>
///
/// <para><b>口径与 HTTP 完全一致</b>：</para>
/// <list type="bullet">
/// <item>既没配共享 token 也没有个人身份表 ⇒ 放行（本机调试；Start 里已保证这种部署只监听回环）；</item>
/// <item>配了共享 token ⇒ 必须匹配；</item>
/// <item>配了个人身份表 ⇒ 必须能解析成某个用户。</item>
/// </list>
///
/// <para>令牌从 <c>authorization: Bearer &lt;token&gt;</c> 或 <c>x-api-key</c> 元数据取 —— 与 HTTP 侧同一套。</para>
/// </summary>
internal sealed class A2AGrpcAuthInterceptor : Interceptor
{
    private readonly HostIdentity _identity;
    private readonly string? _token;

    public A2AGrpcAuthInterceptor(HostIdentity identity, string? token)
    {
        _identity = identity;
        _token = token;
    }

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(request, context);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(request, responseStream, context);
    }

    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, ServerCallContext context,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(requestStream, context);
    }

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        Authorize(context);
        return continuation(requestStream, responseStream, context);
    }

    /// <summary>
    /// 判定逻辑单独抽出来（纯函数、不碰 ServerCallContext）：鉴权是最容易"看起来对"的地方，
    /// 必须能单测 —— 构造 ServerCallContext 成本太高，实测没人会为它写测试。
    /// </summary>
    internal bool IsAuthorized(string? rawAuthorization, string? apiKey)
    {
        // 与本机 HTTP 同一口径：既没共享令牌也没个人身份表 ⇒ 不校验（这种部署只监听回环）
        if (!_identity.HasUsers && string.IsNullOrWhiteSpace(_token)) return true;

        string raw = rawAuthorization ?? "";
        string provided = raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? raw[7..].Trim()
            : (apiKey ?? "").Trim();

        return !_identity.HasUsers
            ? string.Equals(provided, _token, StringComparison.Ordinal)
            : _identity.TryResolve(provided, out _);
    }

    private void Authorize(ServerCallContext context)
    {
        if (IsAuthorized(context.RequestHeaders.GetValue("authorization"),
                         context.RequestHeaders.GetValue("x-api-key")))
            return;

        // Unauthenticated 而不是 PermissionDenied：前者告诉客户端"补凭据就能过"，
        // 后者意味着"凭据有效但没权限"，会把排查引到授权配置上去。
        throw new RpcException(new Status(StatusCode.Unauthenticated,
            _identity.HasUsers
                ? "401：个人令牌无效或缺失（metadata: authorization: Bearer <token>）"
                : "401：需要 authorization: Bearer <WebUiToken> 元数据"));
    }
}
