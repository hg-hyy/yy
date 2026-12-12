using System.Collections.Concurrent;

namespace AgentHost.Tui;

/// <summary>
/// 终端输入的**唯一读取者**（2026-12-06）。
///
/// <para><b>它解决什么</b>：TUI 里有两处要读 stdin —— 主循环的提问、以及工具审批的
/// "允许？[y/N]"。旧实现各自调 <c>Console.ReadLine()</c>：
/// 审批用 <c>Task.Run(Console.ReadLine)</c> + <c>Wait(timeout)</c>，**超时后那个 Task 还在阻塞读**，
/// 于是主循环再调 <c>ReadLine</c> 就有两个读者并存 —— 用户输入的下一句会被那个孤儿读吞掉，
/// 表现是"打完字回车没反应"。管道/CI 下更糟：脚本的下一行直接被审批吃掉。</para>
///
/// <para><b>做法</b>：后台一个线程独占 stdin，读到什么就投进队列；主循环与审批都从队列取。
/// 审批超时时**不消费队列**（<see cref="TryReadLine"/> 返回 false 且行仍留在里面），
/// 所以那一行会自然成为下一轮的输入，不会被吞。</para>
///
/// <para><b>为什么用后台线程而不是 async</b>：<c>Console.ReadLine</c> 没有异步版本，
/// 用 <c>Task.Run</c> 包只会得到"取消不掉的孤儿任务"（上面那个 bug 的成因）。
/// 一个专用的前台语义线程 + 队列是唯一能真正"只读一次"的形态。</para>
/// </summary>
internal sealed class ConsoleInputPump : IDisposable
{
    private readonly BlockingCollection<Line> _queue = new(new ConcurrentQueue<Line>());
    private readonly Func<string?>? _read;
    private readonly Thread _thread;
    private readonly TuiHistory _history = new();

    /// <summary>
    /// 交互式终端才用行编辑器（2026-12-10，P2）。
    ///
    /// <para>管道/CI 下必须保持原来的 <c>Console.ReadLine</c>：那边没有按键事件，
    /// <c>Console.KeyAvailable</c> 会直接抛异常。</para>
    /// </summary>
    private readonly bool _useEditor;

    /// <summary>
    /// "有人要读"信号（2026-12-10）。
    ///
    /// <para>编辑器**不能一直占着屏幕**：它一提交就立刻画下一个提示符，而这时回合正在跑，
    /// 底部状态行也在用同一行 —— 两者会互相擦。所以改成"主循环/审批来要输入时才画"。</para>
    /// </summary>
    private readonly ManualResetEventSlim _readRequested = new(false);

    /// <summary>
    /// 生成期路由（2026-12-10，Enter 排队）：非 null 时，编辑器读到的行**不进 _queue**，
    /// 而是交给这个委托（通常是塞进 TuiMessageQueue）。返回 true 表示已消费。
    /// <para>这样生成期间 stdin 仍只有编辑器一个读者；主循环不 ReadLine，行就不会被谁阻塞等走。</para>
    /// </summary>
    private Func<string?, bool>? _route;

    /// <summary>审批/提问独占标志：置位时插话路由暂停（用户按 "2" 要给审批，不能进排队区）。</summary>
    private int _exclusive;

    /// <summary>队列元素：允许 <c>null</c>（EOF 信号），BlockingCollection 本身不允许 null 元素。</summary>
    private sealed record Line(string? Text);

    /// <param name="read">测试用：注入一个假的读取函数。默认交互时用行编辑器，重定向时用 <c>Console.ReadLine</c>。</param>
    public ConsoleInputPump(Func<string?>? read = null, Func<string?, bool>? route = null)
    {
        _read = read;
        _route = route;
        _useEditor = read is null && !Console.IsInputRedirected;
        _thread = new Thread(Pump) { IsBackground = true, Name = "tui-stdin" };
        _thread.Start();
    }

    /// <summary>输入提示符（交互式由编辑器绘制）。</summary>
    public string Prompt { get; set; } = "› ";

    /// <summary>
    /// Esc 键回调（生成期由 TuiRunner 设为"中断本轮"，其余时间为 null）。
    /// 泵不实现中断语义，只负责把 Esc 事件传出去。
    /// </summary>
    public Action? OnEscape { get; set; }

    /// <summary>
    /// 交互式：跑行编辑器，把提交的整行投进队列。读者仍然只有一个。
    /// </summary>
    private void EditorLoop()
    {
        try
        {
            var editor = new TuiLineEditor(ReadKeyInterruptible, Console.Out, _history,
                onEscape: () => OnEscape?.Invoke());

            while (true)
            {
                _readRequested.Wait();
                _readRequested.Reset();

                var line = editor.Edit(Prompt);

                // ★ 生成期：行交给插话队列而不是 stdin 队列。独占时（审批/提问）
                //   路由暂不生效，行照旧进 _queue 给审批者读。
                var route = _route;
                var consumed = route is not null && Volatile.Read(ref _exclusive) == 0
                               && route(line);
                if (!consumed) _queue.Add(new Line(line));
                if (line is null) break;
            }
        }
        catch (Exception ex)
        {
            // ★ 2026-12-10：编辑器挂了**不能让整个输入通道跟着死**。
            //   实测症状：读键线程抛异常后队列被 CompleteAdding，之后每次读都立刻返回空
            //   —— 审批在几十毫秒内被判"用户拒绝"，输入行也不再出现。
            //   这里退回最原始的行读取，至少还能用。
            HostLog.Write($"[tui] 行编辑器异常，降级为 ReadLine：{ex.GetType().Name}: {ex.Message}");

            try
            {
                while (true)
                {
                    var line = Console.ReadLine();
                    var route = _route;
                    var consumed = route is not null && Volatile.Read(ref _exclusive) == 0
                                   && route(line);
                    if (!consumed) _queue.Add(new Line(line));
                    if (line is null) break;
                }
            }
            catch (Exception inner)
            {
                HostLog.Write($"[tui] 降级读取也失败：{inner.GetType().Name}: {inner.Message}");
                try { _queue.Add(new Line(null)); } catch { }
            }
        }
    }

    /// <summary>
    /// 阻塞取一个按键，但**可被取消**：<c>Console.ReadKey</c> 没有取消重载，
    /// 直接调用会让 Ctrl+C（走 CancelKeyPress 事件）之后编辑器还卡着不动 ——
    /// 用户得再随便按一个键才退出。用 20ms 轮询换来及时响应。
    /// </summary>
    private static ConsoleKeyInfo? ReadKeyInterruptible()
    {
        while (true)
        {
            if (Console.KeyAvailable) return Console.ReadKey(intercept: true);
            Thread.Sleep(20);
        }
    }

    private void Pump()
    {
        try
        {
            if (_useEditor)
            {
                EditorLoop();
                return;
            }

            var read = _read ?? Console.ReadLine;
            while (true)
            {
                string? line;
                try
                {
                    line = read();
                }
                catch (Exception)
                {
                    line = null;   // 读失败按 EOF 处理：不能让这个线程静默死掉，否则界面永久卡住
                }

                var route = _route;
                var consumed = route is not null && Volatile.Read(ref _exclusive) == 0
                               && route(line);
                if (!consumed) _queue.Add(new Line(line));
                if (line is null) break;
            }
        }
        catch (InvalidOperationException)
        {
            // 已完成添加（Dispose 竞争）：正常退出
        }
        finally
        {
            try { _queue.CompleteAdding(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>阻塞读一行；EOF 或取消返回 <c>null</c>。</summary>
    public string? ReadLine(CancellationToken ct = default)
    {
        _readRequested.Set();   // 让编辑器开始画提示符
        try
        {
            return _queue.Take(ct).Text;
        }
        catch (OperationCanceledException) { return null; }
        catch (InvalidOperationException) { return null; }   // 队列已完成且为空（EOF 之后）/ 已释放
    }

    /// <summary>
    /// 限时读一行。超时返回 <c>false</c>，**且不消费队列** —— 那一行留给下一次读取。
    /// </summary>
    public bool TryReadLine(TimeSpan timeout, CancellationToken ct, out string? line)
    {
        line = null;
        _readRequested.Set();
        try
        {
            // BlockingCollection 只提供 int 毫秒的重载（没有 TimeSpan 版本）
            var ms = (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);
            if (!_queue.TryTake(out var item, ms, ct)) return false;
            // ★ 2026-12-11：**取到行就把"有人要读"的信号清掉**。
            //   不清的话，编辑器提交一行后会立刻再画一次提示符（信号还亮着），
            //   而这时 Prompt 往往还没被调用方恢复 —— 现象是审批提示符被打了两次：
            //     `允许? [1/2/3/4] › 1`
            //     `允许? [1/2/3/4] › ✓ 已允许`   ← 多画的那一次
            _readRequested.Reset();
            line = item.Text;
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (InvalidOperationException) { return false; }   // 已完成添加且为空 / 已释放
    }

    /// <summary>
    /// 开启生成期路由：编辑器读到的行交给 <paramref name="route"/>（返回 true=已消费）。
    /// 传 null 关闭，恢复"行进 stdin 队列"的正常模式。
    /// </summary>
    public void RouteTo(Func<string?, bool>? route) => Volatile.Write(ref _route, route);
    /// <summary>
    /// 外部塞一行进来，等同于用户敲了这行（2026-12-11，任务队列用）。
    ///
    /// <para>走的是同一条 <c>_queue</c>：<see cref="ReadLine"/> 阻塞在 Take 上，
    /// 一塞就醒，后面整条链路（渲染、审批、汇报）与手输完全一致 ——
    /// 不需要为"自动跑任务"再造一条执行路径。</para>
    /// </summary>
    public void Inject(string line)
    {
        try { _queue.Add(new Line(line)); } catch (InvalidOperationException) { }   // 已释放
    }

    /// <summary>
    /// 进入独占（审批/提问/确认）。期间路由失效，读到的行进 _queue 给独占者。
    /// 必须配对调用 <see cref="ExitExclusive"/>。
    /// </summary>
    public void EnterExclusive() => Interlocked.Increment(ref _exclusive);

    public void ExitExclusive() => Interlocked.Decrement(ref _exclusive);

    /// <summary>当前是否有独占者。</summary>
    public bool IsExclusive => Volatile.Read(ref _exclusive) > 0;

    public void Dispose()
    {
        try { _queue.CompleteAdding(); } catch { }
        try { _queue.Dispose(); } catch { }
    }
}
