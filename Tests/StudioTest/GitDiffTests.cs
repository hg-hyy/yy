using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 3 Diff 测试：四种比较模式的左右内容必须与真实仓库版本一致，
/// 未跟踪/删除/二进制/提交间比较各有明确行为。
/// </summary>
public class GitDiffTests
{
    private static (GitService Service, GitDiffService Diff, GitHistoryService History) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        var service = new GitService(manager, new GitStatusService(), runner);
        return (service, new GitDiffService(runner), new GitHistoryService(runner));
    }

    [Fact]
    public async Task StagedChange_DiffIsHeadToIndex()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "staged content\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);

        var result = await diff.GetDiffAsync(GitDiffRequest.Staged("a.txt"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();
        var value = result.Value!;

        value.Left.Content.Should().Be("hello\n");          // HEAD 版本
        value.Right.Content.Should().Be("staged content\n"); // 暂存区版本
        value.LeftLabel.Should().StartWith("HEAD");
        value.RightLabel.Should().Be("暂存区");
        value.Language.Should().Be("plaintext");
    }

    [Fact]
    public async Task UnstagedChange_DiffIsIndexToWorktree()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("a.txt", "first edit\n");
        await service.StageAsync(new[] { "a.txt" }, cancellationToken: TestContext.Current.CancellationToken);
        repo.WriteFile("a.txt", "first edit + second edit\n");

        var result = await diff.GetDiffAsync(GitDiffRequest.Unstaged("a.txt"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.Left.Content.Should().Be("first edit\n");            // 暂存区版本
        result.Value!.Right.Content.Should().Be("first edit + second edit\n"); // 工作区版本
        result.Value!.RightLabel.Should().Be("工作区");
    }

    [Fact]
    public async Task UntrackedFile_DiffUsesEmptyBaseline()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.WriteFile("brand-new.txt", "all new\n");

        var result = await diff.GetDiffAsync(GitDiffRequest.Unstaged("brand-new.txt"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.Left.Exists.Should().BeFalse();
        result.Value!.Left.Content.Should().BeEmpty();
        result.Value!.Right.Content.Should().Be("all new\n");
    }

    [Fact]
    public async Task DeletedFile_DiffReadsOldVersionFromHead()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        repo.DeleteFile("a.txt");

        var result = await diff.GetDiffAsync(GitDiffRequest.HeadToWorktree("a.txt"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.Left.Content.Should().Be("hello\n");
        result.Value!.Right.Exists.Should().BeFalse();
    }

    [Fact]
    public async Task CommitToCommit_DiffUsesExactShas()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var first = repo.HeadSha()!;
        repo.WriteFile("a.txt", "second version\n");
        repo.StageAll();
        var second = repo.Commit("second");

        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await diff.GetDiffAsync(GitDiffRequest.BetweenCommits("a.txt", first, second.Sha), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.Left.Content.Should().Be("hello\n");
        result.Value!.Right.Content.Should().Be("second version\n");
        result.Value!.LeftLabel.Should().Contain(first.Substring(0, 7));
        result.Value!.RightLabel.Should().Contain(second.Sha.Substring(0, 7));
    }

    [Fact]
    public async Task CommitToCommit_WithNullFromSha_ComparesAgainstEmptyTree()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var first = repo.HeadSha()!;
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await diff.GetDiffAsync(GitDiffRequest.BetweenCommits("a.txt", null, first), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.Left.Exists.Should().BeFalse();
        result.Value!.Right.Content.Should().Be("hello\n");
    }

    [Fact]
    public async Task BinaryFile_IsReportedInsteadOfTextDiff()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var bytes = new byte[] { 0x00, 0x01, 0x02, 0xFF, 0xFE, 0x00, 0x42 };
        File.WriteAllBytes(repo.PathOf("blob.bin"), bytes);

        var result = await diff.GetDiffAsync(GitDiffRequest.Unstaged("blob.bin"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        var value = result.Value!;
        value.CanRenderTextDiff.Should().BeFalse();
        value.Notice.Should().Contain("二进制");
    }

    [Fact]
    public async Task UnknownCommitSha_FailsWithClearMessage()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, diff, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await diff.GetDiffAsync(GitDiffRequest.BetweenCommits("a.txt", null, "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
    }

    [Fact]
    public async Task DiffWithoutRepository_Fails()
    {
        var (_, diff, _) = Build();
        var result = await diff.GetDiffAsync(GitDiffRequest.Staged("a.txt"), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.NoRepository);
    }

    [Theory]
    [InlineData("Program.cs", "csharp")]
    [InlineData("a.json", "json")]
    [InlineData("README.md", "markdown")]
    [InlineData("script.js", "javascript")]
    [InlineData("style.css", "css")]
    [InlineData("Makefile", "plaintext")]
    [InlineData("noextension", "plaintext")]
    public void GuessLanguage_MapsKnownExtensions(string path, string expected)
    {
        var (_, diff, _) = Build();
        diff.GuessLanguage(path).Should().Be(expected);
    }
}
