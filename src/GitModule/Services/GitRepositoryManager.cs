using System;
using System.IO;
using GitModule.Models;
using LibGit2Sharp;

namespace GitModule.Services;

/// <summary>
/// 仓库定位、打开、切换、释放。不长期持有 Repository 对象：每次操作按需打开、用完即释放，
/// 避免长期占用 Windows 文件句柄，也让"释放旧资源"变成取消旧会话这一件事。
/// </summary>
public sealed class GitRepositoryManager
{
    private readonly object _gate = new();
    private readonly IGitLog _log;
    private GitRepositorySession? _current;
    private long _nextId;

    public GitRepositoryManager(IGitLog log) => _log = log;

    public GitRepositorySession? Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// 从给定目录（或文件）向上查找 Git 仓库并打开。成功后替换当前会话并取消旧会话；失败不影响当前会话。
    /// 能处理 .git 文件（worktree / 子模块）和仓库子目录。不支持裸仓库。
    /// </summary>
    public GitOperationResult<GitRepositorySession> Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Fail(GitErrorKind.InvalidArgument, "请选择仓库目录。");

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(GitErrorKind.InvalidArgument, $"路径格式无效：{path}");
        }

        if (File.Exists(full))
            full = Path.GetDirectoryName(full) ?? full;

        if (!Directory.Exists(full))
            return Fail(GitErrorKind.PathNotFound, $"路径不存在：{full}");

        try
        {
            var gitDir = Repository.Discover(full);
            if (string.IsNullOrEmpty(gitDir))
                return Fail(GitErrorKind.NotARepository, $"该目录不在任何 Git 仓库内：{full}");

            using var repo = new Repository(gitDir);

            if (repo.Info.IsBare || string.IsNullOrEmpty(repo.Info.WorkingDirectory))
                return Fail(GitErrorKind.BareRepository, "暂不支持裸仓库（没有工作目录）。");

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo.Info.WorkingDirectory));
            var name = Path.GetFileName(root);
            var info = new GitRepositoryInfo(root, repo.Info.Path, string.IsNullOrEmpty(name) ? root : name);

            GitRepositorySession? old;
            GitRepositorySession session;
            lock (_gate)
            {
                session = new GitRepositorySession(++_nextId, info);
                old = _current;
                _current = session;
            }

            // 在锁外取消，避免取消回调在持锁状态下同步执行。
            old?.Cancel();
            _log.Info($"已打开仓库：{root}（会话 {session.Id}）");
            return GitOperationResult<GitRepositorySession>.Ok(session);
        }
        catch (RepositoryNotFoundException)
        {
            return Fail(GitErrorKind.NotARepository, $"该目录不是有效的 Git 仓库：{full}");
        }
        catch (LibGit2SharpException ex)
        {
            _log.Error($"打开仓库失败：{full}", ex);
            return Fail(GitErrorKind.RepositoryError, $"无法打开仓库（可能已损坏或无访问权限）：{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"打开仓库时发生 IO 错误：{full}", ex);
            return Fail(GitErrorKind.IoError, $"无法访问仓库目录：{ex.Message}");
        }
    }

    /// <summary>为会话打开一个 Repository，调用方负责 using 释放。会话已取消时抛出 OperationCanceledException。</summary>
    public Repository OpenRepository(GitRepositorySession session)
    {
        session.Token.ThrowIfCancellationRequested();
        return new Repository(session.Info.GitDirectory);
    }

    /// <summary>关闭当前会话。</summary>
    public void Close()
    {
        GitRepositorySession? old;
        lock (_gate)
        {
            old = _current;
            _current = null;
        }
        old?.Cancel();
    }

    /// <summary>仅当给定会话仍是当前会话时才关闭。</summary>
    public void Close(GitRepositorySession session)
    {
        bool isCurrent;
        lock (_gate)
        {
            isCurrent = ReferenceEquals(_current, session);
            if (isCurrent) _current = null;
        }
        if (isCurrent) session.Cancel();
    }

    private static GitOperationResult<GitRepositorySession> Fail(GitErrorKind kind, string message) =>
        GitOperationResult<GitRepositorySession>.Fail(kind, message);
}
