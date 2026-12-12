using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 起始页的两种仓库创建方式：初始化本地仓库、克隆远程仓库。
/// 克隆用本地裸仓库当远程，不依赖网络。
/// </summary>
public class GitRepositorySetupTests
{
    private static GitService BuildService()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var runner = new GitOperationRunner(manager, new GitOperationCoordinator(), log);
        return new GitService(manager, new GitStatusService(), runner);
    }

    [Fact]
    public async Task Init_CreatesRepositoryAndOpensIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "git-init-" + System.Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(root);
            var service = BuildService();

            var result = await service.InitRepositoryAsync(root, cancellationToken: TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeTrue(result.Message);
            Directory.Exists(Path.Combine(root, ".git")).Should().BeTrue("初始化后应存在 .git 目录");
            result.Value!.Repository.RootPath.Should().BeEquivalentTo(root);
            result.Value!.IsUnborn.Should().BeTrue("新仓库还没有任何提交");
            service.CurrentSessionId.Should().NotBeNull("初始化成功后应直接打开该仓库");
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task Init_CreatesMissingDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "git-init-new-" + System.Guid.NewGuid().ToString("n"));
        try
        {
            var service = BuildService();

            var result = await service.InitRepositoryAsync(root, cancellationToken: TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeTrue(result.Message);
            Directory.Exists(root).Should().BeTrue("目标目录不存在时应自动创建");
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task Init_OnExistingRepository_IsIdempotent()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var service = BuildService();

        var result = await service.InitRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue(result.Message);
        result.Value!.HeadSha.Should().Be(repo.HeadSha(), "对已有仓库重复初始化不应破坏提交");
    }

    [Fact]
    public async Task Init_WritesDefaultGitIgnore_AndNeverOverwritesExisting()
    {
        var root = Path.Combine(Path.GetTempPath(), "git-init-gitignore-" + System.Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(root);
            var service = BuildService();

            var result = await service.InitRepositoryAsync(root, cancellationToken: TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeTrue(result.Message);
            var gitIgnore = Path.Combine(root, ".gitignore");
            File.Exists(gitIgnore).Should().BeTrue("初始化后应写入默认 .gitignore");
            File.ReadAllText(gitIgnore).Should().Contain("[Bb]in/", "默认忽略构建输出");

            // 用户已有 .gitignore 时原样保留，不覆盖
            File.WriteAllText(gitIgnore, "# 自定义\n");
            await service.InitRepositoryAsync(root, cancellationToken: TestContext.Current.CancellationToken);
            File.ReadAllText(gitIgnore).Should().Be("# 自定义\n", "已有 .gitignore 不被覆盖");
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task Clone_CopiesRemoteIntoEmptyFolder()
    {
        using var source = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        source.AddRemote("origin", remote.Path);
        using (var sourceRepo = source.Open())
        {
            // 显式指定 refspec：新仓库的分支还没有上游，Push(branch) 会拒绝
            var remoteRef = "refs/heads/" + source.CurrentBranchName();
            sourceRepo.Network.Push(sourceRepo.Network.Remotes["origin"], remoteRef, remoteRef,
                new LibGit2Sharp.PushOptions());
        }

        var target = Path.Combine(Path.GetTempPath(), "git-clone-" + System.Guid.NewGuid().ToString("n"));
        try
        {
            var service = BuildService();

            var result = await service.CloneRepositoryAsync(remote.Path, target, cancellationToken: TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeTrue(result.Message);
            File.Exists(Path.Combine(target, "a.txt")).Should().BeTrue("工作区文件应被检出");
            result.Value!.HeadSha.Should().Be(source.HeadSha());
            result.Value!.Repository.RootPath.Should().BeEquivalentTo(target);
            service.CurrentSessionId.Should().NotBeNull("克隆成功后应直接打开");
        }
        finally
        {
            SafeDelete(target);
        }
    }

    [Fact]
    public async Task Clone_IntoNonEmptyFolder_IsRejected()
    {
        var target = Path.Combine(Path.GetTempPath(), "git-clone-busy-" + System.Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "existing.txt"), "keep me");

            var service = BuildService();
            var result = await service.CloneRepositoryAsync("https://example.com/x.git", target, cancellationToken: TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeFalse();
            result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
            result.Message.Should().Contain("不是空文件夹");
            File.Exists(Path.Combine(target, "existing.txt")).Should().BeTrue("被拒绝时不能动用户已有文件");
        }
        finally
        {
            SafeDelete(target);
        }
    }

    [Fact]
    public async Task Clone_WithoutUrl_IsRejected()
    {
        var service = BuildService();
        var result = await service.CloneRepositoryAsync("   ", Path.GetTempPath(), cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.InvalidArgument);
    }

    [Fact]
    public async Task Clone_FromInvalidRemote_FailsWithoutThrowing()
    {
        var target = Path.Combine(Path.GetTempPath(), "git-clone-bad-" + System.Guid.NewGuid().ToString("n"));
        try
        {
            var service = BuildService();
            var result = await service.CloneRepositoryAsync(
                Path.Combine(Path.GetTempPath(), "no-such-remote-" + System.Guid.NewGuid().ToString("n")), target, cancellationToken: TestContext.Current.CancellationToken);

            result.Succeeded.Should().BeFalse();
            result.Message.Should().NotBeNullOrWhiteSpace("失败必须给出可读原因");
        }
        finally
        {
            SafeDelete(target);
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;

            foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);

            Directory.Delete(path, recursive: true);
        }
        catch (System.Exception)
        {
            // 清理失败不影响测试结论
        }
    }
}
