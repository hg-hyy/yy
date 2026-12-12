using Core.Services;
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Services;

/// <summary>
/// 未观察 Task 异常的统一策略：**观察**（不让 finalizer 抛）与**分类**（不让良性取消刷屏）。
///
/// <para>背景（2026-11-14 线上实证）：<c>TcpClient.ConnectAsync(host, port).Wait(timeoutMs)</c>
/// 超时后连接 Task 仍在跑；上层随后 Dispose 关闭 socket，连接 Task 便以
/// <c>SocketException(995 OperationAborted)</c> 结束。没人读过它的 <see cref="Task.Exception"/>，
/// CLR 就在 finalizer 线程抛 <see cref="UnobservedTaskException"/> —— 应用日志每 19~39 秒
/// 刷一条「未处理异常（已拦截）」，堆栈只有 <c>TcpClient.CompleteConnectAsync</c>，极难定位。</para>
///
/// <para>两条能力刻意分开：<see cref="ObserveFault"/> 是**根因修复**（异常仍照常传播给调用方，
/// 只是保证有人读过）；<see cref="IsBenignCancellation(AggregateException)"/> 是**兜底降噪**
/// （第三方库 fire-and-forget 的取消类收尾，不该按 error 刷 UI，但仍落盘留证）。</para>
/// </summary>
public static class UnobservedTaskPolicy
{
    /// <summary>Win32 ERROR_OPERATION_ABORTED：线程退出或应用程序请求，已中止 I/O 操作。</summary>
    private const int Win32ErrorOperationAborted = 995;

    /// <summary>
    /// 给「可能被提前放弃」的 Task 挂观察。调用方照常 <c>await</c> / <c>Wait</c> / 忽略它，
    /// 本方法**不改变控制流、不吞异常**，只保证最终有人读过 Exception。
    ///
    /// <para>★ continuation 自身绝不能抛（否则又造一个新的未观察异常），所以函数体只有
    /// <c>_ = t.Exception</c>；用 <see cref="TaskContinuationOptions.ExecuteSynchronously"/>
    /// 是为了让已完成的失败 Task 在返回前就被观察掉。</para>
    /// </summary>
    public static void ObserveFault(Task task)
    {
        if (task is null) return;

        // 已完成（含 Task.FromException）：直接读一次，不必再挂 continuation
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// 严格分类：只有**全部** inner 异常都是「取消 / I/O 被中止」才算良性。
    /// 混入任何一个真实异常（哪怕只有一条）都返回 false —— 宁可多报，不可掩盖 bug。
    /// </summary>
    public static bool IsBenignCancellation(AggregateException? exception)
    {
        if (exception is null) return false;

        var inner = exception.Flatten().InnerExceptions;
        if (inner.Count == 0) return false;

        foreach (var ex in inner)
            if (!IsBenignCancellation(ex)) return false;

        return true;
    }

    /// <summary>单条异常是否为「预期的取消/中止」，而不是业务故障。</summary>
    public static bool IsBenignCancellation(Exception? ex) => ex switch
    {
        OperationCanceledException => true,
        SocketException se => se.SocketErrorCode == SocketError.OperationAborted
                              || (se.HResult & 0xFFFF) == Win32ErrorOperationAborted,
        IOException io => (io.HResult & 0xFFFF) == Win32ErrorOperationAborted,
        _ => false,
    };
}
