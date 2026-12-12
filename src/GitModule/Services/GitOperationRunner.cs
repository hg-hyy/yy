using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

/// <summary>
/// Git 操作的统一执行管线：取当前会话 → 按仓库排队串行 → 打开 Repository → 执行 → 异常分类转换。
/// 业务失败由 <see cref="GitOperationException"/> 表达；其余异常转换为带分类的失败结果并写日志。
/// GitService / GitDiffService / GitHistoryService 共用，保证各服务的取消、串行化和错误口径一致。
/// </summary>
public sealed class GitOperationRunner
{
    private readonly GitRepositoryManager _manager;
    private readonly GitOperationCoordinator _coordinator;
    private readonly IGitLog _log;

    public GitOperationRunner(GitRepositoryManager manager, GitOperationCoordinator coordinator, IGitLog log)
    {
        _manager = manager;
        _coordinator = coordinator;
        _log = log;
    }

    public async Task<GitOperationResult<T>> RunAsync<T>(
        string operation,
        Func<Repository, GitRepositorySession, CancellationToken, T> work,
        CancellationToken cancellationToken = default)
    {
        var session = _manager.Current;
        if (session is null)
            return GitOperationResult<T>.Fail(GitErrorKind.NoRepository, "尚未打开仓库。");

        try
        {
            var value = await _coordinator.RunAsync(session, token =>
            {
                using var repo = _manager.OpenRepository(session);
                return work(repo, session, token);
            }, cancellationToken).ConfigureAwait(false);

            return GitOperationResult<T>.Ok(value);
        }
        catch (GitOperationException ex)
        {
            _log.Warn($"{operation}被拒绝（{ex.Kind}）：{ex.Message}");
            return GitOperationResult<T>.Fail(ex.Kind, ex.Message);
        }
        catch (OperationCanceledException)
        {
            if (session.IsClosed)
                return GitOperationResult<T>.Fail(GitErrorKind.StaleSession, "仓库已切换或关闭，操作已丢弃。");
            return GitOperationResult<T>.Fail(GitErrorKind.Cancelled, $"{operation}已取消。");
        }
        catch (LockedFileException ex)
        {
            _log.Error($"{operation}失败：仓库文件被锁定", ex);
            return GitOperationResult<T>.Fail(GitErrorKind.LockedIndex,
                $"{operation}失败：仓库文件正被占用（可能有其他 Git 进程在运行，或存在残留的 index.lock）。");
        }
        catch (LibGit2SharpException ex)
        {
            _log.Error($"{operation}失败", ex);
            return GitOperationResult<T>.Fail(GitErrorKind.RepositoryError, $"{operation}失败：{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"{operation}失败：IO 错误", ex);
            return GitOperationResult<T>.Fail(GitErrorKind.IoError, $"{operation}失败：无法访问文件（{ex.Message}）。");
        }
        catch (Exception ex)
        {
            _log.Error($"{operation}发生未预期的错误", ex);
            return GitOperationResult<T>.Fail(GitErrorKind.Unexpected, $"{operation}发生未预期的错误：{ex.Message}");
        }
    }
}
