using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 3 提交历史测试：列表、详情变化文件、根提交整份新增、仓库无提交。
/// </summary>
public class GitHistoryTests
{
    private static (GitService Service, GitHistoryService History) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        var service = new GitService(manager, new GitStatusService(), runner);
        return (service, new GitHistoryService(runner));
    }

    [Fact]
    public async Task History_ListsCommitsWithMetadata()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.WriteFile("b.txt", "second\n");
        repo.StageAll();
        var second = repo.Commit("second commit");

        var (service, history) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await history.GetHistoryAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        var commits = result.Value!;
        commits.Should().HaveCount(2);
        commits[0].Sha.Should().Be(second.Sha);
        commits[0].Summary.Should().Be("second commit");
        commits[0].AuthorName.Should().Be(GitTestRepository.TestUserName);
        commits[0].AuthorEmail.Should().Be(GitTestRepository.TestUserEmail);
        commits[0].FirstParentSha.Should().Be(commits[1].Sha); // 父提交是初始提交
        commits[1].FirstParentSha.Should().BeNull();           // 根提交没有父提交
    }

    [Fact]
    public async Task CommitDetail_ShowsChangesAgainstFirstParent()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.WriteFile("b.txt", "new file\n");
        repo.WriteFile("a.txt", "modified\n");
        repo.StageAll();
        var second = repo.Commit("second commit");

        var (service, history) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await history.GetCommitDetailAsync(second.Sha, cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        var changes = result.Value!.Changes;
        changes.Should().Contain(c => c.Path == "a.txt" && c.Kind == GitChangeKind.Modified);
        changes.Should().Contain(c => c.Path == "b.txt" && c.Kind == GitChangeKind.Added);
    }

    [Fact]
    public async Task RootCommitDetail_ShowsEverythingAsAdded()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var first = repo.HeadSha()!;

        var (service, history) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await history.GetCommitDetailAsync(first, cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();

        result.Value!.Changes.Should().ContainSingle(c => c.Path == "a.txt" && c.Kind == GitChangeKind.Added);
    }

    [Fact]
    public async Task UnbornRepository_HistoryIsEmpty()
    {
        using var repo = GitTestRepository.Create(); // 无初始提交
        var (service, history) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await history.GetHistoryAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();
        result.Value!.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownCommitSha_Fails()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, history) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await history.GetCommitDetailAsync("deadbeefdeadbeefdeadbeefdeadbeefdeadbeef", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
    }
}
