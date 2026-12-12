using System.Collections.Concurrent;

namespace AgentHost;

/// <summary>
/// 给 Prism 的 <c>IEventAggregator</c> 一个"UI 线程"（2026-11-21）。
///
/// <para><b>为什么需要</b>：Prism 在 <c>EventAggregator</c> 构造时抓当时的
/// <see cref="SynchronizationContext.Current"/> 当 UI 线程，之后凡是
/// <c>Subscribe(..., ThreadOption.UIThread)</c> 都会检查它。控制台进程默认是 null，
/// 于是 <c>DocumentService</c> 这种"构造即订阅"的服务一 new 就抛
/// <c>To use the UIThread option for subscribing, the EventAggregator must be constructed on the UI thread</c>。</para>
///
/// <para><b>做法</b>：起一条专用线程跑消息泵，把它作为 SynchronizationContext 装到主线程上。
/// 于是 <c>ThreadOption.UIThread</c> 的投递变成"这条线程上串行执行" —— 与桌面语义一致
/// （事件处理不并发），只是那条线程没有窗口。</para>
/// </summary>
internal sealed class HostSynchronizationContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Thread _thread;

    public HostSynchronizationContext(string name = "host-ui")
    {
        _thread = new Thread(Pump) { IsBackground = true, Name = name };
        _thread.Start();
    }

    public override void Post(SendOrPostCallback d, object? state) => TryPost(d, state);

    /// <summary>
    /// 投递到泵线程。返回 false ＝ 泵已经停止（<see cref="Dispose"/> 之后）。
    /// <para><b>为什么要返回 bool</b>：原实现 Post 在关闭后静默 return，而 <see cref="Send"/>
    /// 还在无超时地等一个永远不会被 Set 的事件 —— 调用方**永久阻塞**。
    /// 那种卡死没有任何日志，看起来像"程序在思考"。</para>
    /// </summary>
    private bool TryPost(SendOrPostCallback d, object? state)
    {
        if (_disposed || _queue.IsAddingCompleted) return false;
        // ObjectDisposedException 继承自 InvalidOperationException，一个 catch 就够
        try { _queue.Add((d, state)); return true; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>
    /// 同步投递的等待上限（2026-11-29，P2-20）。
    ///
    /// <para>正常的 UI 投递是毫秒级；30s 是"明显不正常"的界线。超时抛异常而不是永久阻塞：
    /// 旧实现的 <c>done.Wait()</c> 没有上限，只要有订阅者在泵线程上卡住（等锁 / 同步 IO /
    /// 自己也在等 Send），**调用线程就永久阻塞**，而且没有任何日志——现场看起来像"程序在思考"。</para>
    /// </summary>
    public static TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Thread.CurrentThread == _thread)
        {
            // 已经在泵线程上：直接执行，否则自己等自己会死锁
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        Exception? error = null;
        if (!TryPost(_ =>
            {
                try { d(state); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            }, null))
        {
            throw new ObjectDisposedException(nameof(HostSynchronizationContext), "宿主 UI 泵已停止，无法同步投递");
        }

        // ★ 有上限等待：超时说明泵线程被卡住，必须让调用方知道（而不是无声挂死）
        if (!done.Wait(SendTimeout))
            throw new TimeoutException(
                $"宿主 UI 泵在 {SendTimeout.TotalSeconds:F0}s 内没有执行投递的回调（泵线程可能被某个订阅者卡住）");

        if (error is not null) throw error;
    }

    public override SynchronizationContext CreateCopy() => this;

    private void Pump()
    {
        SetSynchronizationContext(this);

        try
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                try { callback(state); }
                catch { /* 单个订阅者失败不能拖累泵线程 */ }
            }
        }
        catch (ObjectDisposedException)
        {
            // ★ 2026-11-22：停机竞态。Dispose() 先 CompleteAdding 再 Join(2s)，若 Join 超时
            //   就 Dispose 了队列，泵线程下一次迭代会抛这个 —— 于是**启动失败时进程崩在后台线程上**，
            //   真正的错误（例如端口被占）被这行 `Unhandled exception` 盖在后面，
            //   现场只看到一段 BlockingCollection 的堆栈。
            //   这是停机，不是故障：安静退出。
        }
    }

    private volatile bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _queue.CompleteAdding();

        // ★★★ 2026-11-29(P2-20)：Join 超时就**不能** Dispose 队列。
        //   旧实现 Join(2s) 之后无条件 _queue.Dispose()，而泵线程可能还在
        //   GetConsumingEnumerable 里跑 —— Dispose 会让它抛 ObjectDisposedException，
        //   在停机路径上变成"后台线程未处理异常"，把真正的停机原因盖掉。
        //   让队列跟进程一起回收（泄漏一个信号量的代价远小于停机时崩溃）。
        if (!_thread.Join(TimeSpan.FromSeconds(2))) return;

        _queue.Dispose();
    }
}
