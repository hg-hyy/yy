using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 1 提交测试：空消息、空暂存区、无效作者、成功刷新、失败保留语义（服务层）。
/// </summary>
public class GitCommitTests
{
    private static GitService BuildService()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        return new GitService(manager, new GitStatusService(), runner);
    }

    [Fact]
    public async Task EmptyMessage_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "x\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("   ", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.EmptyMessage);
    }

    [Fact]
    public async Task NothingStaged_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("nothing here", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.NothingStaged);
    }

    [Fact]
    public async Task InvalidIdentity_IsRejectedWithUnderstandableMessage()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.ConfigureInvalidIdentity();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "x\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("should fail", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidIdentity);
        result.Message.Should().Contain("user.name");
    }

    [Fact]
    public async Task FallbackIdentity_IsUsedWhenRepositoryHasNoValidConfig()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.ConfigureInvalidIdentity();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "x\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("with fallback", new GitIdentity("Fallback User", "fallback@example.com"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();
        result.Value!.Sha.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CommitSuccess_CreatesCommitAndRefreshesStatus()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var before = repo.HeadSha();
        repo.WriteFile("a.txt", "committed change\n");
        repo.WriteFile("b.txt", "new\n");
        await service.StageAsync(new[] { "a.txt", "b.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("second commit\n\nbody line", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.ShortSha.Should().HaveLength(7);
        result.Value!.Summary.Should().Be("second commit");

        var after = repo.HeadSha();
        after.Should().NotBe(before);
        after.Should().Be(result.Value!.Sha);

        // 提交后快照与真实仓库一致：已暂存内容进入提交，工作区干净。
        var snapshot = result.Value!.Snapshot;
        snapshot.StagedChanges.Should().BeEmpty();
        snapshot.UnstagedChanges.Should().BeEmpty();
        snapshot.HeadSha.Should().Be(after);
    }

    [Fact]
    public async Task CommitOnlyIncludesStagedContent()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "staged content\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        // 暂存后再修改：这部分未暂存的编辑不应进入提交。
        repo.WriteFile("a.txt", "staged content + unstaged edit\n");

        var result = await service.CommitAsync("only staged", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        using var opened = repo.Open();
        var blob = opened.Head.Tip["a.txt"].Target as LibGit2Sharp.Blob;
        var content = new StreamReader(blob!.GetContentStream()).ReadToEnd();
        content.Should().Be("staged content\n");
        repo.ReadFile("a.txt").Should().Be("staged content + unstaged edit\n");
    }

    [Fact]
    public async Task EmptyCommit_WhenStagedEqualsHead_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        // 制造"暂存区与 HEAD 相同"的场景：不允许空提交。
        repo.WriteFile("a.txt", "hello\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("empty commit", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.NothingStaged);
    }

    [Fact]
    public async Task Amend_ReplacesPreviousCommitKeepingCount()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var beforeSha = repo.HeadSha();
        var beforeCount = repo.CommitCount();

        // 仅改消息（暂存区为空）也必须允许：amend 语义
        var result = await service.CommitAsync("amended message", amend: true, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Value!.Summary.Should().Be("amended message");
        result.Value!.Sha.Should().NotBe(beforeSha);
        repo.CommitCount().Should().Be(beforeCount, "amend 不新增提交，只替换上一次");

        using var opened = repo.Open();
        opened.Head.Tip.MessageShort.Should().Be("amended message");
    }

    [Fact]
    public async Task Amend_WithStagedChanges_FoldsThemIntoPreviousCommit()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var count = repo.CommitCount();
        repo.WriteFile("a.txt", "folded change\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("first commit with more", amend: true, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        repo.CommitCount().Should().Be(count);
        using var opened = repo.Open();
        var blob = opened.Head.Tip["a.txt"].Target as LibGit2Sharp.Blob;
        new System.IO.StreamReader(blob!.GetContentStream()).ReadToEnd().Should().Be("folded change\n");
    }

    [Fact]
    public async Task Amend_OnUnbornRepository_IsRejected()
    {
        using var repo = GitTestRepository.Create(); // 无提交
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "x\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await service.CommitAsync("amend nothing", amend: true, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
        result.Message.Should().Contain("无法修改");
    }

    [Fact]
    public async Task ConsecutiveWriteOperations_DoNotCorruptState()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "v1\n");
        repo.WriteFile("b.txt", "v1\n");
        repo.WriteFile("c.txt", "v1\n");

        // 连续触发写操作（服务层按仓库串行，调用方无需加锁）。
        var t1 = service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        var t2 = service.StageAsync(new[] { "b.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        var t3 = service.StageAsync(new[] { "c.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        await Task.WhenAll(t1, t2, t3);

        var snapshot = await service.RefreshAsync(cancellationToken: TestContext.Current.CancellationToken);
        snapshot.Value!.StagedChanges.Should().HaveCount(3);

        var commit = await service.CommitAsync("batch", cancellationToken: TestContext.Current.CancellationToken);
        commit.Succeeded.Should().BeTrue();

        using var opened = repo.Open();
        opened.RetrieveStatus(new LibGit2Sharp.StatusOptions()).IsDirty.Should().BeFalse();
    }
}
