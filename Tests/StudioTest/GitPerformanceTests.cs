using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 5 性能基线：只断言"结果正确且能在合理上限内完成"，不承诺固定毫秒数。
/// 实测耗时通过 ITestOutputHelper 输出，作为目标机器上的基线记录。
/// </summary>
public class GitPerformanceTests
{
    private readonly ITestOutputHelper _output;

    public GitPerformanceTests(ITestOutputHelper output) => _output = output;

    private static (GitService Git, GitDiffService Diff) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var coordinator = new GitOperationCoordinator();
        var runner = new GitOperationRunner(manager, coordinator, log);
        var status = new GitStatusService();
        return (new GitService(manager, status, runner), new GitDiffService(runner));
    }

    private void Report(string label, TimeSpan elapsed) =>
        _output.WriteLine($"[perf] {label}: {elapsed.TotalMilliseconds:F0} ms");

    [Fact]
    public async Task Status_With500ChangedFiles_CompletesAndReportsAll()
    {
        const int count = 500;
        using var repo = GitTestRepository.CreateWithManyChanges(count);
        var (git, _) = Build();

        var openWatch = Stopwatch.StartNew();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
        openWatch.Stop();
        Report($"首次打开（{count} 个变更文件）", openWatch.Elapsed);

        var refreshWatch = Stopwatch.StartNew();
        var refreshed = await git.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        refreshWatch.Stop();
        Report($"刷新状态（{count} 个变更文件）", refreshWatch.Elapsed);

        refreshed.Succeeded.Should().BeTrue(refreshed.Message);
        refreshed.Value!.TotalChangeCount.Should().Be(count);

        // 上限只是防呆（避免退化成分钟级），不是性能承诺
        refreshWatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Diff_LargeTextFile_IsRenderedAsText()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (git, diff) = Build();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        // 约 1MB 文本（2MB 阈值以内，应正常渲染）
        var lines = Enumerable.Range(0, 40_000).Select(i => "line " + i);
        repo.WriteFile("big.txt", string.Join('\n', lines) + "\n");

        var watch = Stopwatch.StartNew();
        var result = await diff.GetDiffAsync(GitDiffRequest.Unstaged("big.txt"), cancellationToken: TestContext.Current.CancellationToken);
        watch.Stop();
        Report("Diff 约 1MB 文本文件", watch.Elapsed);

        result.Succeeded.Should().BeTrue(result.Message);
        result.Value!.CanRenderTextDiff.Should().BeTrue();
        result.Value!.Right.Content.Length.Should().BeGreaterThan(300_000);
    }

    [Fact]
    public async Task Diff_BinaryFile_IsReportedNotRendered()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (git, diff) = Build();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var bytes = new byte[64 * 1024];
        new Random(7).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(repo.Root, "blob.bin"), bytes);

        var watch = Stopwatch.StartNew();
        var result = await diff.GetDiffAsync(GitDiffRequest.Unstaged("blob.bin"), cancellationToken: TestContext.Current.CancellationToken);
        watch.Stop();
        Report("Diff 64KB 二进制文件", watch.Elapsed);

        result.Succeeded.Should().BeTrue(result.Message);
        result.Value!.CanRenderTextDiff.Should().BeFalse("二进制不应送进文本 Diff");
        result.Value!.Notice.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Diff_SwitchingFilesQuickly_KeepsResultsConsistent()
    {
        using var repo = GitTestRepository.CreateWithManyChanges(60);
        var (git, diff) = Build();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var paths = Enumerable.Range(0, 60).Select(i => $"dir{i % 20:D2}/file{i:D4}.txt").ToList();

        var watch = Stopwatch.StartNew();
        for (var round = 0; round < 3; round++)
        {
            foreach (var path in paths)
            {
                var result = await diff.GetDiffAsync(GitDiffRequest.Unstaged(path), cancellationToken: TestContext.Current.CancellationToken);
                result.Succeeded.Should().BeTrue(result.Message);
                // 每次结果必须对应自己请求的文件，不能串到上一个文件的内容
                result.Value!.Right.Content.Should().Contain(path);
            }
        }
        watch.Stop();
        Report("连续读取 180 次文件差异（60 文件 × 3 轮）", watch.Elapsed);
    }

    [Fact]
    public async Task RepeatedOpenClose_ReleasesSessions()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (git, _) = Build();

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            var opened = await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
            opened.Succeeded.Should().BeTrue(opened.Message);
            git.CloseRepository();
            git.CurrentSessionId.Should().BeNull();
        }
        watch.Stop();
        Report("反复打开/关闭仓库 20 次", watch.Elapsed);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }
}
