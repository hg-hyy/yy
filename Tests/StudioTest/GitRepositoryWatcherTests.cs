using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 5 文件监听测试：外部编辑器修改文件后，防抖监听器触发状态刷新。
/// </summary>
public class GitRepositoryWatcherTests
{
    /// <summary>同步调度器：把 Post 直接执行，避免测试依赖 WPF Dispatcher。</summary>
    private sealed class InlineDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }

    [Fact]
    public async Task ExternalEdit_TriggersDebouncedRefresh()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        var service = new GitService(manager, new GitStatusService(), runner);

        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        using var watcher = new GitRepositoryWatcher(service, new InlineDispatcher());

        var refreshed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, GitSnapshotChangedEventArgs e)
        {
            if (e.Snapshot is { } s && s.Changes.Count > 0)
                refreshed.TrySetResult(true);
        }

        service.SnapshotChanged += OnChanged;
        try
        {
            // 外部编辑器直接改文件（不经过本模块的任何 API）。
            repo.WriteFile("external-edit.txt", "written by external editor\n");

            var completed = await Task.WhenAny(refreshed.Task, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken));
            completed.Should().BeSameAs(refreshed.Task, "外部文件修改应在防抖后触发刷新");

            var snapshot = service.CurrentSnapshot!;
            snapshot.UnstagedChanges.Should().Contain(c => c.Path == "external-edit.txt");
        }
        finally
        {
            service.SnapshotChanged -= OnChanged;
        }
    }

    [Fact]
    public async Task GitDirectoryChanges_DoNotTriggerRefresh()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        var service = new GitService(manager, new GitStatusService(), runner);

        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
        using var watcher = new GitRepositoryWatcher(service, new InlineDispatcher());

        var refreshCount = 0;
        void OnChanged(object? sender, GitSnapshotChangedEventArgs e) => refreshCount++;
        service.SnapshotChanged += OnChanged;
        try
        {
            // 只动 .git 内部（如 index.lock 出现/消失）：不应触发刷新。
            var lockFile = System.IO.Path.Combine(repo.Root, ".git", "index.lock");
            System.IO.File.WriteAllText(lockFile, string.Empty);
            await Task.Delay(700, cancellationToken: TestContext.Current.CancellationToken);
            System.IO.File.Delete(lockFile);
            await Task.Delay(700, cancellationToken: TestContext.Current.CancellationToken);

            refreshCount.Should().Be(0);
        }
        finally
        {
            service.SnapshotChanged -= OnChanged;
        }
    }
}
