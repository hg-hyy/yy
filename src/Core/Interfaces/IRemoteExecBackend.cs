using Core.Models;

namespace Core.Interfaces;

/// <summary>
/// 远端执行后端（2026-11-22）：把"跑用例"转给真正有执行器的进程（桌面产品）。
///
/// <para>宿主侧只依赖这个接口；具体传输（命名管道 / 本地 HTTP）由实现决定，
/// 换传输方式不需要动 <c>BuiltinTools</c>。</para>
/// </summary>
public interface IRemoteExecBackend
{
    /// <summary>后端名称（日志里写清楚"谁来执行的"）。</summary>
    string Name { get; }

    /// <summary>发送一次请求。连不上要**明确说"桌面没开"**，不能静默超时。</summary>
    Task<RemoteExecResponse> SendAsync(RemoteExecRequest request, CancellationToken ct = default);
}

/// <summary>
/// 当前进程装配的远端执行后端（2026-11-22）。
///
/// <para>宿主启动时赋值；产品进程里为 null（它自己就是执行端，不走远端）。</para>
/// </summary>
public static class RemoteExec
{
    private static IRemoteExecBackend? _current;

    public static IRemoteExecBackend? Current
    {
        get => Volatile.Read(ref _current);
        set => Volatile.Write(ref _current, value);
    }
}
