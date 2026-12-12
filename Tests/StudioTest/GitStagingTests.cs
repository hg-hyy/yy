using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 1 暂存与撤销暂存测试：单文件、批量、未跟踪、重命名成对、放弃更改。
/// </summary>
public class GitStagingTests
{
    private static GitService BuildService()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        return new GitService(manager, new GitStatusService(), runner);
    }

    [Fact]
    public async Task StageAndUnstage_MovesFileBetweenLists()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "changed\n");
        await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);

        var staged = await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        staged.Succeeded.Should().BeTrue();
        staged.Value!.StagedChanges.Should().ContainSingle(c => c.Path == "a.txt");
        staged.Value!.UnstagedChanges.Should().BeEmpty();

        var unstaged = await service.UnstageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        unstaged.Succeeded.Should().BeTrue();
        unstaged.Value!.StagedChanges.Should().BeEmpty();
        unstaged.Value!.UnstagedChanges.Should().ContainSingle(c => c.Path == "a.txt");
    }

    [Fact]
    public async Task StageAllAndUnstageAll_HandlesEveryChange()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "changed\n");
        repo.WriteFile("b.txt", "brand new\n");

        var all = await service.StageAllAsync(cancellationToken: TestContext.Current.CancellationToken);
        all.Succeeded.Should().BeTrue();
        all.Value!.StagedChanges.Should().HaveCount(2);
        all.Value!.UnstagedChanges.Should().BeEmpty();

        var none = await service.UnstageAllAsync(cancellationToken: TestContext.Current.CancellationToken);
        none.Succeeded.Should().BeTrue();
        none.Value!.StagedChanges.Should().BeEmpty();
        none.Value!.UnstagedChanges.Should().HaveCount(2);
    }

    [Fact]
    public async Task StageUntrackedFile_BecomesAdded()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("untracked.txt", "data\n");

        var staged = await service.StageAsync(new[] { "untracked.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        staged.Succeeded.Should().BeTrue();
        var change = staged.Value!.StagedChanges.Should().ContainSingle(c => c.Path == "untracked.txt").Subject;
        change.StagedKind.Should().Be(GitChangeKind.Added);
    }

    [Fact]
    public async Task StageDeletedFile_RecordsDeletion()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.DeleteFile("a.txt");

        var staged = await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        staged.Succeeded.Should().BeTrue();
        staged.Value!.StagedChanges.Should().Contain(c => c.Path == "a.txt" && c.StagedKind == GitChangeKind.Deleted);
    }

    [Fact]
    public async Task DiscardRestoresTrackedFileAndDeletesUntracked()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "modified\n");
        repo.WriteFile("trash.txt", "untracked\n");
        await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);

        var discarded = await service.DiscardAsync(new[] { "a.txt", "trash.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        discarded.Succeeded.Should().BeTrue();

        // 还原走 FilteringOptions：core.autocrlf=true 的机器上按 git checkout 语义写回 CRLF，
        // 归一化行尾后与提交内容一致。
        repo.ReadFile("a.txt").Replace("\r\n", "\n").Should().Be("hello\n");
        repo.FileExists("trash.txt").Should().BeFalse();
        discarded.Value!.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task DiscardWithoutUnstagedChange_FailsWithClearReason()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var discarded = await service.DiscardAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        discarded.Succeeded.Should().BeFalse();
        discarded.ErrorKind.Should().Be(GitErrorKind.NoMatchingChanges);
    }

    [Fact]
    public async Task StageWithNoChanges_FailsInsteadOfSilentlySucceeding()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var staged = await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        staged.Succeeded.Should().BeFalse();
        staged.ErrorKind.Should().Be(GitErrorKind.NoMatchingChanges);
    }

    [Fact]
    public async Task CloseRepository_ClearsSnapshot()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        service.CloseRepository();

        service.CurrentSnapshot.Should().BeNull();
        service.CurrentSessionId.Should().BeNull();
        var staged = await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        staged.ErrorKind.Should().Be(GitErrorKind.NoRepository);
    }
}
