namespace Core.Services;

/// <summary>
/// 一次请求用的模型凭据覆盖（2026-11-26）。
/// <para>null 字段表示"沿用配置里的值"，所以可以只换 Key、只换模型名，或整套换掉。</para>
/// <para><b>它不是权限</b>：只是把宿主身份表里这个人的 Key 送到建 Agent 的那段代码里；
/// 写操作仍走原来的审批/白名单。</para>
/// </summary>
public sealed record ModelCredential(string? ApiKey = null, string? Endpoint = null, string? Model = null)
{
    public static ModelCredential? None => null;

    public bool HasAny => !string.IsNullOrWhiteSpace(ApiKey)
                          || !string.IsNullOrWhiteSpace(Endpoint)
                          || !string.IsNullOrWhiteSpace(Model);

    /// <summary>防止有人把整条记录写进日志（record 默认 ToString 会原样带出 Key）。</summary>
    public override string ToString()
        => $"ModelCredential(ApiKey={(string.IsNullOrWhiteSpace(ApiKey) ? "<none>" : "<set>")}, Endpoint={Endpoint}, Model={Model})";
}

/// <summary>
/// 请求级模型凭据作用域。宿主鉴权时按个人 token 设置，AgentFactory 建 client 时读。
/// 桌面/后台任务没设作用域 ⇒ 读回 null ⇒ 行为完全不变。
/// </summary>
public static class ScopedModelCredential
{
    private static readonly AsyncLocal<ModelCredential?> Scoped = new();

    public static ModelCredential? Current => Scoped.Value;

    public static IDisposable Use(ModelCredential? credential)
    {
        var previous = Scoped.Value;
        Scoped.Value = credential;
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(ModelCredential? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Scoped.Value = previous;
        }
    }
}
