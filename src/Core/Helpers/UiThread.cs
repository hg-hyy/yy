namespace Core.Helpers;

/// <summary>
/// UI 线程投递（2026-12-06）。跨平台替代 <c>Application.Current.Dispatcher</c>。
///
/// <para><b>为什么需要它</b>：日志、协议消息流这类"后台线程产生、UI 线程消费"的数据，
/// 必须投递回 UI 线程才能改 <c>ObservableCollection</c>。WPF 里靠 <c>Application.Current.Dispatcher</c>，
/// 但那是 Windows 专属 API，Core / Tools 要能编 <c>net10.0</c> 就不能引用它。</para>
///
/// <para><b>为什么不能直接用 <c>SynchronizationContext.Current</c></b>：后台线程的 Current 是 null，
/// 拿不到 UI 上下文。必须由宿主（WPF 的 <c>App.OnStartup</c>）**捕获一次**存进 <see cref="Context"/>。</para>
///
/// <para><b>Context 为 null 是合法状态</b>：单元测试 / 服务端 / TUI 都没有 UI 线程，
/// 此时直接在当前线程执行是正确的。</para>
/// </summary>
public static class UiThread
{
    /// <summary>宿主（WPF）在启动时设置的 UI 线程同步上下文；null = 没有 UI 线程。</summary>
    public static SynchronizationContext? Context { get; set; }

    /// <summary>在 UI 线程执行；没有 UI 线程时直接执行。</summary>
    public static void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var ctx = Context;
        if (ctx is null)
        {
            action();
            return;
        }

        if (SynchronizationContext.Current == ctx)
        {
            action();
            return;
        }

        ctx.Post(_ => action(), null);
    }

    /// <summary>在 UI 线程执行并等待结果；没有 UI 线程时直接执行。</summary>
    public static T Run<T>(Func<T> func)
    {
        ArgumentNullException.ThrowIfNull(func);

        var ctx = Context;
        if (ctx is null || SynchronizationContext.Current == ctx)
            return func();

        var result = default(T)!;
        ctx.Send(_ => result = func(), null);
        return result;
    }

    /// <summary>在 UI 线程执行并等待完成；没有 UI 线程时直接执行。</summary>
    public static Task RunAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var ctx = Context;
        if (ctx is null || SynchronizationContext.Current == ctx)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Post(_ =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, null);
        return tcs.Task;
    }
}
