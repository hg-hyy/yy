using System.Threading;
using GitModule.Models;

namespace GitModule.Services;

/// <summary>
/// 一次"打开仓库"产生一个会话。切换或关闭仓库时旧会话被取消，
/// 排队中或进行中的旧任务据此识别自己已过期，不会污染新仓库的状态。
/// </summary>
public sealed class GitRepositorySession
{
    // CancellationTokenSource 没有 Dispose：它不持有计时器或等待句柄，
    // 且 Token 会在会话取消后继续被旧任务读取，Dispose 反而会引发 ObjectDisposedException。
    private readonly CancellationTokenSource _cts = new();

    internal GitRepositorySession(long id, GitRepositoryInfo info)
    {
        Id = id;
        Info = info;
        Token = _cts.Token;
    }

    public long Id { get; }
    public GitRepositoryInfo Info { get; }
    public CancellationToken Token { get; }
    public bool IsClosed => Token.IsCancellationRequested;

    internal void Cancel() => _cts.Cancel();
}
