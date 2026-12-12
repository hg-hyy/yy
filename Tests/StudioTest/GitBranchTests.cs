using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 4 分支管理测试：创建/切换/删除/上游/未提交更改保护/中止合并。
/// 对应设计方案阶段 4 验收表前两条。
/// </summary>
public class GitBranchTests
{
    private static (GitService Service, GitBranchService Branches, GitRemoteService Remotes) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var coordinator = new GitOperationCoordinator();
        var runner = new GitOperationRunner(manager, coordinator, log);
        var status = new GitStatusService();
        return (
            new GitService(manager, status, runner),
            new GitBranchService(runner, status),
            new GitRemoteService(manager, coordinator, status, runner, new NullGitCredentialProvider(), log));
    }

    [Fact]
    public async Task CreateBranch_AddsBranchWithoutSwitching()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var current = repo.CurrentBranchName();
        var result = await branches.CreateBranchAsync("feature/login", cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        var list = await branches.GetBranchesAsync(cancellationToken: TestContext.Current.CancellationToken);
        list.Value!.Local.Should().Contain(b => b.Name == "feature/login");
        list.Value!.CurrentName.Should().Be(current, "创建分支不应切换当前分支");
        repo.CurrentBranchName().Should().Be(current);
    }

    [Fact]
    public async Task CreateDuplicateBranch_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        (await branches.CreateBranchAsync("dup", cancellationToken: TestContext.Current.CancellationToken)).Succeeded.Should().BeTrue();
        var second = await branches.CreateBranchAsync("dup", cancellationToken: TestContext.Current.CancellationToken);

        second.Succeeded.Should().BeFalse();
        second.ErrorKind.Should().Be(GitErrorKind.BranchAlreadyExists);
    }

    [Fact]
    public async Task CreateBranch_WithEmptyName_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.CreateBranchAsync("   ", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
    }

    [Fact]
    public async Task Checkout_SwitchesBranchAndRefreshesSnapshot()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
        await branches.CreateBranchAsync("feature", cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.CheckoutAsync("feature", cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Value!.BranchName.Should().Be("feature");
        repo.CurrentBranchName().Should().Be("feature");

        var list = await branches.GetBranchesAsync(cancellationToken: TestContext.Current.CancellationToken);
        list.Value!.Local.Should().ContainSingle(b => b.IsCurrent).Which.Name.Should().Be("feature");
    }

    [Fact]
    public async Task CheckoutNonexistentBranch_FailsWithBranchNotFound()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.CheckoutAsync("no-such-branch", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.BranchNotFound);
    }

    [Fact]
    public async Task CheckoutWithConflictingUncommittedChange_IsRejectedAndWorktreeUnchanged()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var initialBranch = repo.CurrentBranchName();

        // feature 分支把 a.txt 改成 feature 内容并提交
        await branches.CreateBranchAsync("feature", cancellationToken: TestContext.Current.CancellationToken);
        await branches.CheckoutAsync("feature", cancellationToken: TestContext.Current.CancellationToken);
        repo.WriteFile("a.txt", "feature version\n");
        repo.StageAll();
        repo.Commit("feature change");

        // 回到初始分支，修改同一文件但不提交
        await branches.CheckoutAsync(initialBranch, cancellationToken: TestContext.Current.CancellationToken);
        repo.WriteFile("a.txt", "dirty local edit\n");

        var result = await branches.CheckoutAsync("feature", cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.CheckoutConflict);
        // 工作区内容必须保持不变（没有被静默覆盖）
        repo.ReadFile("a.txt").Replace("\r\n", "\n").Should().Be("dirty local edit\n");
        repo.CurrentBranchName().Should().Be(initialBranch);
    }

    [Fact]
    public async Task CheckoutCarriesNonConflictingChanges()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        await branches.CreateBranchAsync("other", cancellationToken: TestContext.Current.CancellationToken);
        // 新增一个只在当前工作区存在的文件（other 分支不涉及它）
        repo.WriteFile("untouched.txt", "local edit\n");

        var result = await branches.CheckoutAsync("other", cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        repo.FileExists("untouched.txt").Should().BeTrue("不冲突的未提交更改应随身携带");
    }

    [Fact]
    public async Task DeleteBranch_RemovesItFromList()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);
        await branches.CreateBranchAsync("to-delete", cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.DeleteBranchAsync("to-delete", cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        var list = await branches.GetBranchesAsync(cancellationToken: TestContext.Current.CancellationToken);
        list.Value!.Local.Should().NotContain(b => b.Name == "to-delete");
    }

    [Fact]
    public async Task DeleteCurrentBranch_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.DeleteBranchAsync(repo.CurrentBranchName(), cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.BranchIsCurrent);
    }

    [Fact]
    public async Task DeleteNonexistentBranch_FailsWithBranchNotFound()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.DeleteBranchAsync("ghost", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.BranchNotFound);
    }

    [Fact]
    public async Task PushWithUpstream_RecordsTrackingBranch()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var (service, branches, remotes) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var branch = repo.CurrentBranchName();
        var push = await remotes.PushAsync(branch, "origin", setUpstream: true, cancellationToken: TestContext.Current.CancellationToken);
        push.Succeeded.Should().BeTrue();

        var list = await branches.GetBranchesAsync(cancellationToken: TestContext.Current.CancellationToken);
        var local = list.Value!.Local.Should().ContainSingle(b => b.IsCurrent).Subject;
        local.HasUpstream.Should().BeTrue();
        local.UpstreamName.Should().Be("origin/" + branch);
        local.SyncText.Should().Be("已同步");
        list.Value!.HasRemotes.Should().BeTrue();
        list.Value!.RemoteTracking.Should().Contain(b => b.DisplayName == "origin/" + branch);
    }

    [Fact]
    public async Task SetUpstreamToMissingRemoteBranch_Fails()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.SetUpstreamAsync(repo.CurrentBranchName(), "origin/nope", cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.BranchNotFound);
    }

    [Fact]
    public async Task AbortMerge_WithoutMergeInProgress_IsRejected()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await branches.AbortMergeAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
    }

    [Fact]
    public async Task BranchList_WithoutRemote_ReportsHasRemotesFalse()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, branches, _) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var list = await branches.GetBranchesAsync(cancellationToken: TestContext.Current.CancellationToken);
        list.Value!.HasRemotes.Should().BeFalse();
        list.Value!.RemoteTracking.Should().BeEmpty();
        list.Value!.Local.Should().ContainSingle(b => b.IsCurrent);
        // 没有上游时不显示同步文字（不显示误导性同步状态）
        list.Value!.Local.Should().OnlyContain(b => b.SyncText == string.Empty);
    }
}
