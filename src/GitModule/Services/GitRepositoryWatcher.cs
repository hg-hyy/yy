using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;

namespace GitModule.Services;

/// <summary>
/// 仓库工作区文件监听：外部编辑器修改文件后自动刷新状态（防抖 400ms）。
/// 规则：
/// - 只监听当前仓库的工作区根目录；仓库切换/关闭时旧监听器整体停用，不跨仓库触发；
/// - 忽略 .git 目录内的变化——我们自己的 Git 操作（暂存/提交）也会改 .git，
///   不排除会把"自己的操作"当成"外部修改"造成刷新风暴；
/// - 防抖：连续事件只在停顿后触发一次刷新；刷新走 IGitService（按仓库串行），
///   与用户操作共享同一条队列，不会读到写到一半的中间状态。
/// </summary>
public sealed class GitRepositoryWatcher : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(400);

    private readonly IGitService _git;
    private readonly IUiDispatcher _ui;

    private FileSystemWatcher? _watcher;
    private string? _watchedRoot;
    private CancellationTokenSource? _debounceCts;
    private bool _disposed;

    public GitRepositoryWatcher(IGitService git, IUiDispatcher ui)
    {
        _git = git;
        _ui = ui;
        _git.SnapshotChanged += OnSnapshotChanged;

        // 模块初始化时仓库可能已经打开（服务先于本对象构造）。
        SyncWatcher(_git.CurrentSnapshot);
    }

    private void OnSnapshotChanged(object? sender, GitSnapshotChangedEventArgs e) =>
        _ui.Post(() => SyncWatcher(e.Snapshot));

    /// <summary>按当前快照的仓库根启停监听器。根路径没变时什么都不做。</summary>
    private void SyncWatcher(GitStatusSnapshot? snapshot)
    {
        if (_disposed) return;

        var root = snapshot?.Repository.RootPath;
        if (string.Equals(root, _watchedRoot, StringComparison.OrdinalIgnoreCase)) return;

        StopWatcher();

        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;

        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size
            };

            watcher.Created += OnFileSystemEvent;
            watcher.Changed += OnFileSystemEvent;
            watcher.Deleted += OnFileSystemEvent;
            watcher.Renamed += OnFileSystemEvent;
            watcher.Error += OnWatcherError;

            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            _watchedRoot = root;
        }
        catch (Exception)
        {
            // 监听失败（权限、缓冲区溢出等）不影响核心功能：用户仍可手动刷新。
            _watcher = null;
            _watchedRoot = null;
        }
    }

    private void StopWatcher()
    {
        if (_watcher is not null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Created -= OnFileSystemEvent;
                _watcher.Changed -= OnFileSystemEvent;
                _watcher.Deleted -= OnFileSystemEvent;
                _watcher.Renamed -= OnFileSystemEvent;
                _watcher.Error -= OnWatcherError;
                _watcher.Dispose();
            }
            catch (Exception)
            {
            }
            _watcher = null;
        }

        _watchedRoot = null;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        if (IsInsideGitDirectory(e.FullPath)) return;
        ScheduleRefresh();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        // 缓冲区溢出等：停用旧监听器并按当前仓库重建，避免彻底失效。
        _ui.Post(() =>
        {
            if (_disposed) return;
            var root = _git.CurrentSnapshot?.Repository.RootPath;
            _watchedRoot = null;
            StopWatcher();
            if (root is not null)
            {
                var snapshot = _git.CurrentSnapshot;
                SyncWatcher(snapshot);
            }
        });
    }

    /// <summary>判断路径是否位于仓库 .git 目录内（含 .git 文件形式的 worktree/submodule 场景按目录名近似处理）。</summary>
    private static bool IsInsideGitDirectory(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return false;

        var normalized = fullPath.Replace('\\', '/');
        var marker = "/.git/";
        var index = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0) return true;

        // 路径以 .git 结尾的是 .git 目录本身的事件。
        return normalized.EndsWith("/.git", StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleRefresh()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();

        var cts = new CancellationTokenSource();
        _debounceCts = cts;

        _ = Task.Delay(DebounceDelay, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _disposed) return;
            // 只刷新当前会话；仓库已切换时旧监听器早已停用，这里双保险。
            if (_git.CurrentSessionId is null) return;
            _ = _git.RefreshAsync();
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _git.SnapshotChanged -= OnSnapshotChanged;
        StopWatcher();
    }
}
