namespace Core.Services;

/// <summary>
/// 会话级「当前工作区」（2026-11-21）。
///
/// <para><b>为什么需要</b>：工作区决定"产物落到哪个目录"（<c>WorkspacesRoot/&lt;工作区&gt;/…</c>）。
/// 它原来是**进程级**的（<c>ConfigModel.CurrentWorkspaceName</c>）：团队共用一个宿主时，
/// A 切到"高桥"，B 紧接着生成的方案就落到"高桥"里 —— 现象是"东西跑到别人目录去了"。</para>
///
/// <para><b>做法</b>：请求入口按会话立作用域（AsyncLocal），<c>IStorageService</c> 解析工作区时
/// 优先读它；没有作用域（桌面/后台任务）时回落 <c>ConfigModel.CurrentWorkspaceName</c>，
/// **默认行为一个字都不变**。</para>
///
/// <para><b>边界</b>：只影响"按哪个工作区解析路径"，不改配置文件里的 CurrentWorkspaceName
/// （那是桌面要用的全局状态）；也不隔离凭据。</para>
/// </summary>
public static class ScopedWorkspace
{
    private static readonly AsyncLocal<string?> Scoped = new();

    /// <summary>当前会话选中的工作区名；null ＝ 不在会话作用域内，调用方回落到全局配置。</summary>
    public static string? Current => Scoped.Value;

    /// <summary>在作用域内把工作区固定为 <paramref name="name"/>；Dispose 恢复原值（可嵌套）。</summary>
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
