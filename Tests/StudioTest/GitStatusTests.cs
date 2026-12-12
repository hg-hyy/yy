using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 1 状态解析测试：修改、暂存后继续修改、新增/删除/重命名、未跟踪、仓库切换。
/// 对应设计方案阶段 1 验收表。
/// </summary>
public class GitStatusTests
{
    private static (GitService Service, GitRepositoryManager Manager, GitStatusService Status, GitOperationRunner Runner) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var coordinator = new GitOperationCoordinator();
        var runner = new GitOperationRunner(manager, coordinator, log);
        var status = new GitStatusService();
        var service = new GitService(manager, status, runner);
        return (service, manager, status, runner);
    }

    [Fact]
    public async Task ModifiedTrackedFile_ShowsAsUnstagedChange()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, _, _, _) = Build();

        var opened = await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
        opened.Succeeded.Should().BeTrue();

        repo.WriteFile("a.txt", "hello world\n");

        var snapshot = await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        snapshot.Succeeded.Should().BeTrue();
        var change = snapshot.Value!.UnstagedChanges.Should().ContainSingle(c => c.Path == "a.txt").Subject;
        change.UnstagedKind.Should().Be(GitChangeKind.Modified);
        change.HasStagedChange.Should().BeFalse();
    }

    [Fact]
    public async Task StageThenModifyAgain_ShowsStagedAndUnstagedIndependently()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, _, _, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "staged version\n");
        var staged = await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        staged.Succeeded.Should().BeTrue();
        staged.Value!.StagedChanges.Should().ContainSingle(c => c.Path == "a.txt");

        // 暂存后继续修改：同一个文件同时有已暂存修改和未暂存修改。
        repo.WriteFile("a.txt", "staged version + more\n");
        var snapshot = await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        snapshot.Succeeded.Should().BeTrue();

        var entry = snapshot.Value!.Changes.Should().ContainSingle(c => c.Path == "a.txt").Subject;
        entry.StagedKind.Should().Be(GitChangeKind.Modified);
        entry.UnstagedKind.Should().Be(GitChangeKind.Modified);
        snapshot.Value!.StagedChanges.Should().ContainSingle(c => c.Path == "a.txt");
        snapshot.Value!.UnstagedChanges.Should().ContainSingle(c => c.Path == "a.txt");
    }

    [Fact]
    public async Task AddedDeletedRenamedAndUntracked_HaveCorrectStatesAndPaths()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        // 先提交一个待重命名的文件（重命名检测只对 HEAD 中存在的文件生效）。
        repo.WriteFile("old-name.txt", "content\n");
        repo.StageAll();
        repo.Commit("add old-name.txt");

        var (service, _, _, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("added.txt", "new file\n");
        repo.WriteFile("sub/nested.txt", "nested\n");
        repo.DeleteFile("a.txt");
        repo.DeleteFile("old-name.txt");
        repo.WriteFile("new-name.txt", "content\n");
        repo.Stage(new[] { "added.txt", "old-name.txt", "new-name.txt" });

        var snapshot = await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        snapshot.Succeeded.Should().BeTrue();
        var changes = snapshot.Value!;

        // 新增（已暂存）
        changes.StagedChanges.Should().Contain(c => c.Path == "added.txt" && c.StagedKind == GitChangeKind.Added);
        // 删除（未暂存）
        changes.UnstagedChanges.Should().Contain(c => c.Path == "a.txt" && c.UnstagedKind == GitChangeKind.Deleted);
        // 重命名（已暂存）：保留旧路径，不退化成普通新增/删除
        var renamed = changes.StagedChanges.Should().ContainSingle(c => c.Path == "new-name.txt").Subject;
        renamed.StagedKind.Should().Be(GitChangeKind.Renamed);
        renamed.StagedOldPath.Should().Be("old-name.txt");
        // 未跟踪（嵌套目录也要能识别）
        changes.UnstagedChanges.Should().Contain(c => c.Path == "sub/nested.txt" && c.UnstagedKind == GitChangeKind.Untracked);
    }

    [Fact]
    public async Task SwitchRepository_DoesNotShowPreviousRepositoryData()
    {
        using var repoA = GitTestRepository.CreateWithInitialCommit();
        using var repoB = GitTestRepository.CreateWithInitialCommit();
        var (service, _, _, _) = Build();

        await service.OpenRepositoryAsync(repoA.Root, cancellationToken: TestContext.Current.CancellationToken);
        repoA.WriteFile("only-in-a.txt", "x\n");
        var refreshed = await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        refreshed.Value!.UnstagedChanges.Should().Contain(c => c.Path == "only-in-a.txt");

        var openedB = await service.OpenRepositoryAsync(repoB.Root, cancellationToken: TestContext.Current.CancellationToken);
        openedB.Succeeded.Should().BeTrue();
        openedB.Value!.Repository.RootPath.Should().Be(repoB.Root);
        // B 是干净的：不允许残留 A 的数据。
        openedB.Value!.Changes.Should().BeEmpty();
        service.CurrentSnapshot!.Repository.RootPath.Should().Be(repoB.Root);
        service.CurrentSnapshot!.Changes.Should().NotContain(c => c.Path == "only-in-a.txt");
    }

    [Fact]
    public async Task OpenNonRepository_FailsAndKeepsCurrentRepository()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var emptyDir = new TempDirectory();
        var (service, _, _, _) = Build();

        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
        var failed = await service.OpenRepositoryAsync(emptyDir.Path, cancellationToken: TestContext.Current.CancellationToken);

        failed.Succeeded.Should().BeFalse();
        failed.ErrorKind.Should().Be(GitErrorKind.NotARepository);
        service.CurrentSnapshot!.Repository.RootPath.Should().Be(repo.Root);
    }

    [Fact]
    public async Task OpenRepositoryFromSubdirectory_FindsRepositoryRoot()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var sub = System.IO.Path.Combine(repo.Root, "deep", "nested");
        System.IO.Directory.CreateDirectory(sub);
        var (service, _, _, _) = Build();

        var opened = await service.OpenRepositoryAsync(sub, cancellationToken: TestContext.Current.CancellationToken);
        opened.Succeeded.Should().BeTrue();
        opened.Value!.Repository.RootPath.Should().Be(repo.Root);
    }
}

/// <summary>普通临时目录（非仓库）。</summary>
public sealed class TempDirectory : System.IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gitmodule-empty-" + System.Guid.NewGuid().ToString("n"));

    public TempDirectory() => System.IO.Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Path, recursive: true); }
        catch (System.Exception) { }
    }
}
