using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 4 远程同步测试：用本地裸仓库当远程（不依赖网络），覆盖 Push/Fetch/Pull、
/// 非快进拒绝、Pull 冲突识别与中止合并恢复、无远程/无上游的明确提示、凭据不进日志。
/// </summary>
public class GitRemoteTests
{
    /// <summary>捕获日志内容，用于断言"密码/令牌绝不进日志"。</summary>
    private sealed class CapturingLog : IGitLog
    {
        public List<string> Messages { get; } = new();
        public void Info(string message) => Messages.Add(message);
        public void Warn(string message) => Messages.Add(message);
        public void Error(string message, Exception? exception = null) => Messages.Add(message + (exception?.Message ?? string.Empty));
        public string All => string.Join("\n", Messages);
    }

    private sealed class Services
    {
        public GitService Git { get; init; } = null!;
        public GitBranchService Branches { get; init; } = null!;
        public GitRemoteService Remotes { get; init; } = null!;
        public CapturingLog Log { get; init; } = null!;

        public static Services Create(IGitCredentialProvider? credentials = null)
        {
            var log = new CapturingLog();
            var manager = new GitRepositoryManager(log);
            var coordinator = new GitOperationCoordinator();
            var runner = new GitOperationRunner(manager, coordinator, log);
            var status = new GitStatusService();
            return new Services
            {
                Git = new GitService(manager, status, runner),
                Branches = new GitBranchService(runner, status),
                Remotes = new GitRemoteService(manager, coordinator, status, runner,
                    credentials ?? new NullGitCredentialProvider(), log),
                Log = log
            };
        }
    }

    [Fact]
    public async Task Push_PublishesCommitsToRemote()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var branch = repo.CurrentBranchName();
        var result = await services.Remotes.PushAsync(branch, "origin", setUpstream: true, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Value!.Succeeded.Should().BeTrue();
        result.Value!.UpstreamSet.Should().BeTrue();

        // 远程裸仓库里确实有这个分支和提交
        using var bare = new LibGit2Sharp.Repository(remote.Path);
        bare.Branches[branch].Should().NotBeNull();
        bare.Branches[branch].Tip.Sha.Should().Be(repo.HeadSha());
    }

    [Fact]
    public async Task GetRemotes_ReturnsSanitizedUrl()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await services.Remotes.GetRemotesAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();
        var origin = result.Value!.Should().ContainSingle(r => r.Name == "origin").Subject;
        origin.Url.Should().Be(remote.Path);
    }

    [Fact]
    public async Task Fetch_BringsRemoteCommitsIntoRemoteTrackingBranch()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var branch = repo.CurrentBranchName();
        await services.Remotes.PushAsync(branch, "origin", setUpstream: true, cancellationToken: TestContext.Current.CancellationToken);

        // 另一台"机器"克隆并推送一个新提交
        using var other = GitTestRepository.Clone(remote.Path);
        other.WriteFile("from-other.txt", "remote change\n");
        other.StageAll();
        other.Commit("commit from another machine");
        using (var otherRepo = other.Open())
        {
            otherRepo.Network.Push(otherRepo.Head, new LibGit2Sharp.PushOptions());
        }

        var fetch = await services.Remotes.FetchAsync("origin", cancellationToken: TestContext.Current.CancellationToken);
        fetch.Succeeded.Should().BeTrue();

        var list = await services.Branches.GetBranchesAsync(cancellationToken: TestContext.Current.CancellationToken);
        var tracking = list.Value!.RemoteTracking.Should().ContainSingle(b => b.DisplayName == "origin/" + branch).Subject;
        tracking.TipSha.Should().Be(other.HeadSha());

        // 本地分支还没合并：落后 1 个提交
        var local = list.Value!.Local.Should().ContainSingle(b => b.IsCurrent).Subject;
        local.BehindBy.Should().Be(1);
        local.SyncText.Should().Contain("落后");
    }

    [Fact]
    public async Task Pull_FastForwardsLocalBranch()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var branch = repo.CurrentBranchName();
        await services.Remotes.PushAsync(branch, "origin", setUpstream: true, cancellationToken: TestContext.Current.CancellationToken);

        using var other = GitTestRepository.Clone(remote.Path);
        other.WriteFile("ff.txt", "fast forward\n");
        other.StageAll();
        other.Commit("remote commit");
        using (var otherRepo = other.Open())
        {
            otherRepo.Network.Push(otherRepo.Head, new LibGit2Sharp.PushOptions());
        }

        var before = repo.HeadSha();
        var pull = await services.Remotes.PullAsync("origin", cancellationToken: TestContext.Current.CancellationToken);

        pull.Succeeded.Should().BeTrue();
        pull.Value!.HasConflicts.Should().BeFalse();
        repo.HeadSha().Should().Be(other.HeadSha(), "快进拉取应直接移动到远程提交");
        repo.HeadSha().Should().NotBe(before);
        repo.FileExists("ff.txt").Should().BeTrue();
    }

    [Fact]
    public async Task PullWithDivergedHistory_ReportsConflictsAndAbortRestoresState()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var branch = repo.CurrentBranchName();
        await services.Remotes.PushAsync(branch, "origin", setUpstream: true, cancellationToken: TestContext.Current.CancellationToken);

        // 另一台机器改 a.txt 并推送
        using var other = GitTestRepository.Clone(remote.Path);
        other.WriteFile("a.txt", "other machine version\n");
        other.StageAll();
        other.Commit("other machine edit");
        using (var otherRepo = other.Open())
        {
            otherRepo.Network.Push(otherRepo.Head, new LibGit2Sharp.PushOptions());
        }

        // 本地也改同一个文件并提交 → 分叉
        repo.WriteFile("a.txt", "local version\n");
        repo.StageAll();
        repo.Commit("local edit");

        var pull = await services.Remotes.PullAsync("origin", cancellationToken: TestContext.Current.CancellationToken);

        pull.Succeeded.Should().BeTrue("冲突是可预期的 Pull 结果，不是崩溃");
        pull.Value!.HasConflicts.Should().BeTrue(pull.Value!.Message);
        pull.Value!.ConflictedFiles.Should().Contain("a.txt");
        pull.Value!.Message.Should().Contain("冲突");
        pull.Value!.Snapshot.IsMergeInProgress.Should().BeTrue();
        pull.Value!.Snapshot.Conflicts.Should().Contain(c => c.Path == "a.txt");

        // 冲突后普通提交被阻止（阶段 1 已有校验，这里验证 Pull 冲突确实触发它）
        var commit = await services.Git.CommitAsync("should be blocked", cancellationToken: TestContext.Current.CancellationToken);
        commit.Succeeded.Should().BeFalse();
        commit.ErrorKind.Should().Be(GitErrorKind.HasConflicts);

        // 中止合并 → 回到合并前状态
        var abort = await services.Branches.AbortMergeAsync(cancellationToken: TestContext.Current.CancellationToken);
        abort.Succeeded.Should().BeTrue();
        abort.Value!.IsMergeInProgress.Should().BeFalse();
        abort.Value!.HasConflicts.Should().BeFalse();
        repo.ReadFile("a.txt").Replace("\r\n", "\n").Should().Be("local version\n");
        abort.Value!.HeadSha.Should().Be(repo.HeadSha());
    }

    [Fact]
    public async Task PushNonFastForward_IsRejectedWithReason()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var branch = repo.CurrentBranchName();
        await services.Remotes.PushAsync(branch, "origin", setUpstream: true, cancellationToken: TestContext.Current.CancellationToken);

        // 另一台机器先推了一个提交
        using var other = GitTestRepository.Clone(remote.Path);
        other.WriteFile("other.txt", "other\n");
        other.StageAll();
        other.Commit("other commit");
        using (var otherRepo = other.Open())
        {
            otherRepo.Network.Push(otherRepo.Head, new LibGit2Sharp.PushOptions());
        }

        // 本地也提交一个不同的提交 → 推送必然被拒绝（非快进）
        repo.WriteFile("local.txt", "local\n");
        repo.StageAll();
        repo.Commit("local commit");

        var push = await services.Remotes.PushAsync(branch, "origin", cancellationToken: TestContext.Current.CancellationToken);

        push.Succeeded.Should().BeFalse();
        push.ErrorKind.Should().Be(GitErrorKind.RemoteRejected);
        push.Message.Should().Contain("拒绝");
    }

    [Fact]
    public async Task PushWithoutUpstream_FailsWithNoUpstream()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await services.Remotes.PushCurrentAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.NoUpstream);
    }

    [Fact]
    public async Task RemoteOperationWithoutRemote_FailsWithRemoteNotFound()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var services = Services.Create();
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var fetch = await services.Remotes.FetchAsync(cancellationToken: TestContext.Current.CancellationToken);
        fetch.Succeeded.Should().BeFalse();
        fetch.ErrorKind.Should().Be(GitErrorKind.RemoteNotFound);
        fetch.Message.Should().Contain("没有配置任何远程");

        var remotes = await services.Remotes.GetRemotesAsync(cancellationToken: TestContext.Current.CancellationToken);
        remotes.Succeeded.Should().BeTrue();
        remotes.Value!.Should().BeEmpty();
    }

    [Fact]
    public async Task CredentialPassword_NeverAppearsInLog()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.AddRemote("origin", "https://127.0.0.1:1/does-not-exist.git");

        const string secret = "SuperSecretToken123!";
        var credentials = new DelegateGitCredentialProvider((_, _) =>
            new GitCredential("someone", ToSecure(secret)));

        var services = Services.Create(credentials);
        await services.Git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        // 不可达地址：必然失败，但失败信息与日志都不能泄露密码
        var fetch = await services.Remotes.FetchAsync("origin", cancellationToken: TestContext.Current.CancellationToken);
        fetch.Succeeded.Should().BeFalse();
        services.Log.All.Should().NotContain(secret);
        fetch.Message.Should().NotContain(secret);
        services.Log.All.Should().NotContain("someone", "日志只允许记录脱敏 URL，不记录凭据内容");
    }

    [Fact]
    public void Sanitize_MasksInlineCredentials()
    {
        GitRemoteInfo.Sanitize("https://user:pass@example.com/repo.git")
            .Should().Be("https://***@example.com/repo.git");
        GitRemoteInfo.Sanitize("https://example.com/repo.git")
            .Should().Be("https://example.com/repo.git");
        GitRemoteInfo.Sanitize("/local/path/repo.git")
            .Should().Be("/local/path/repo.git");
        GitRemoteInfo.Sanitize(null).Should().BeEmpty();
    }

    private static System.Security.SecureString ToSecure(string value)
    {
        var secure = new System.Security.SecureString();
        foreach (var c in value) secure.AppendChar(c);
        secure.MakeReadOnly();
        return secure;
    }
}
