using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace GitModule.Services;

/// <summary>
/// 按仓库根路径隔离的操作调度：同一仓库的所有操作（读取状态和写操作）严格串行，
/// 保证读不到写到一半的中间状态；不同仓库互不阻塞。
/// 取消只发生在任务边界（排队中、开始前）。已经进入 LibGit2Sharp 的调用无法被中断，
/// 会运行到完成，其结果会被正常返回——此时的锁一直持有到调用真正结束。
/// </summary>
public sealed class GitOperationCoordinator
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<T> RunAsync<T>(
        GitRepositorySession session,
        Func<CancellationToken, T> work,
        CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Token, cancellationToken);
        var token = linked.Token;

        var gate = _locks.GetOrAdd(session.Info.RootPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // 排队期间会话可能已被切换，开始前再检查一次。
            token.ThrowIfCancellationRequested();

            // 不把 token 传给 Task.Run：一旦拿到锁就必须让 work 自己决定如何收尾。
            return await Task.Run(() => work(token), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
