namespace TestModule.Execution;

/// <summary>
/// 桌面产品里的「执行器句柄」（2026-11-22）。
///
/// <para>为什么用静态持有而不是 DI：执行器就是 <see cref="ViewModels.TestRunViewModel"/> 这一个实例
/// （它常驻 ExplorerRegion），管道服务需要从非 DI 的线程拿到它。多实例时取最近创建的那个 ——
/// 也就是用户当前操作的那个。</para>
/// </summary>
public static class TestRunHost
{
    private static readonly object Gate = new();
    private static ViewModels.TestRunViewModel? _current;

    public static void Attach(ViewModels.TestRunViewModel vm)
    {
        lock (Gate) _current = vm;
    }

    public static ViewModels.TestRunViewModel? Current
    {
        get { lock (Gate) return _current; }
    }

    public static bool IsReady => Current is not null;

    /// <summary>
    /// 桌面端「打开文件」的句柄（2026-12-05）。
    ///
    /// <para>为什么放这里：独立宿主（CLI）里 OpenResource 发布的 RequestOpenFileEvent
    /// 没有 UI 订阅者，打开动作石沉大海却回报「成功」。现在宿主把 open 请求走管道转来，
    /// 由桌面端在 UI 线程真正发布事件。注册方是持有 IEventAggregator 的 TestRunViewModel。</para>
    /// </summary>
    private static Action<string>? _openFile;

    public static void RegisterOpenFile(Action<string> handler)
    {
        lock (Gate) _openFile = handler;
    }

    /// <summary>返回 false 表示桌面 UI 还没准备好注册打开句柄。</summary>
    public static bool TryOpenFile(string path)
    {
        Action<string>? handler;
        lock (Gate) handler = _openFile;
        if (handler is null) return false;
        handler(path);
        return true;
    }
}
