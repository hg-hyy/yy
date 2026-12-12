namespace Core.Services;

/// <summary>
/// 请求级「当前用户」（2026-11-26）。
///
/// <para><b>为什么需要</b>：宿主原来是"一个共享 token，所有人都是同一个人"——
/// <c>/v1/usage</c> 只能按会话 key 记账，回答不了"谁在烧钱"，更做不了按人配额。
/// 身份由宿主在鉴权时解析（个人 token → 用户名），这里只负责把它顺着 await 传下去。</para>
///
/// <para><b>边界</b>：它不是权限系统。没有作用域（桌面/后台任务）时
/// <see cref="Current"/> 为 null，调用方自己决定回落（Web 层回落到 shared）。</para>
/// </summary>
public static class ScopedUser
{
    private static readonly AsyncLocal<string?> Scoped = new();

    /// <summary>当前用户名；null ＝ 不在请求作用域内。</summary>
    public static string? Current => Scoped.Value;

    /// <summary>把用户名固定到当前异步作用域；Dispose 恢复原值（可嵌套）。</summary>
    public static IDisposable Use(string? name)
    {
        var previous = Scoped.Value;
        Scoped.Value = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(string? previous) : IDisposable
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
