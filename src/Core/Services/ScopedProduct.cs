namespace Core.Services;

/// <summary>
/// 会话级「当前产品 / 版本」（2026-11-22）。
///
/// <para><b>为什么需要</b>：工作区已经按会话隔离（<see cref="ScopedWorkspace"/>），但产品没有 ——
/// <c>StorageService.CurrentActiveProductName</c> 读的是
/// <c>CurrentWorkspace?.LastProductName</c>，那是**工作区对象上的属性**（存在 config.json）。
/// 两个会话在同一个工作区里各选一个产品时，后写的覆盖前者，A 的下一次生成会把产物
/// 写进 B 的产品目录，**而且不报错**。</para>
///
/// <para><b>做法</b>：与 <see cref="ScopedWorkspace"/> 完全同构 —— 请求入口立作用域，
/// <c>IStorageService</c> 解析产品/版本时优先读它；没有作用域（桌面/后台）时回落
/// <c>ConfigModel</c> 的全局状态，**默认行为一个字都不变**。</para>
///
/// <para><b>只读不写</b>：不修改 config.json 里的 <c>LastProductName</c> ——
/// 那是桌面的「上次打开」，Web 选产品不该改它。</para>
/// </summary>
public static class ScopedProduct
{
    private static readonly AsyncLocal<(string Product, string Version)?> Scoped = new();

    /// <summary>当前会话选中的产品与版本；null ＝ 不在会话作用域内，调用方回落到全局。</summary>
    public static (string Product, string Version)? Current => Scoped.Value;

    /// <summary>
    /// 在作用域内把产品/版本固定下来；Dispose 恢复原值（可嵌套）。
    /// <para>产品为空视为"不指定"，直接清成 null（避免拼出 <c>Workspaces\ws\\V1</c> 这种空段路径）；
    /// 版本为空但产品有值时，调用方应自己决定回落（这里保留原样，让上层判断）。</para>
    /// </summary>
    public static IDisposable Use(string? product, string? version)
    {
        var previous = Scoped.Value;

        Scoped.Value = string.IsNullOrWhiteSpace(product)
            ? null
            : (product.Trim(), (version ?? string.Empty).Trim());

        return new ScopeToken(previous);
    }

    private sealed class ScopeToken((string Product, string Version)? previous) : IDisposable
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
