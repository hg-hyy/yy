using Core.Interfaces;

namespace Core.Services;

/// <summary>
/// 会话级「当前上下文」（2026-11-21）。
///
/// <para><b>为什么需要</b>：工具读的是 <see cref="IStudioInterface"/>（当前选中用例/产品/版本、
/// 工具白名单、运行标志）。它原来是**进程级单例**：Web 端两个会话同时用时，
/// A 改了选中项，B 的工具读到的就是 A 的选择 —— 现象是"模型说的用例根本不是我选的"。</para>
///
/// <para><b>为什么用 AsyncLocal 而不是把工具改成实例类</b>：106 个工具都是静态方法，
/// 逐个注入上下文等于重写整个工具层；而"这次调用代表谁"本来就是**调用链的属性**，
/// 用 AsyncLocal 在请求入口立作用域，await 链路自动继承，工具签名一个都不用改。</para>
///
/// <para><b>边界</b>：只隔离"上下文对象"，不隔离配置与凭据（那是 <c>IStorageService</c> 的活）。
/// 没有作用域时 <see cref="Current"/> 为 null，调用方回落到默认（桌面）上下文。</para>
/// </summary>
public static class ScopedAppContext
{
    private static readonly AsyncLocal<IStudioInterface?> Scoped = new();

    /// <summary>当前会话的上下文；null ＝ 不在任何会话作用域内（桌面/后台）。</summary>
    public static IStudioInterface? Current => Scoped.Value;

    /// <summary>在作用域内使用 <paramref name="context"/>；Dispose 恢复原值（可嵌套）。</summary>
    public static IDisposable Use(IStudioInterface? context)
    {
        var previous = Scoped.Value;
        Scoped.Value = context;
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(IStudioInterface? previous) : IDisposable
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
