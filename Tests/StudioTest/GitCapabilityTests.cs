using FluentAssertions;
using GitModule.Models;
using GitModule.Services;
using StudioTest;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 阶段 4 兼容性边界测试：LFS / 子模块 / 签名提交必须被检测出来并给出明确提示，
/// 而不是等到用户操作时静默失败。
/// </summary>
public class GitCapabilityTests
{
    private static (GitService Service, GitCapabilityService Capabilities) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var coordinator = new GitOperationCoordinator();
        var runner = new GitOperationRunner(manager, coordinator, log);
        var status = new GitStatusService();
        return (new GitService(manager, status, runner), new GitCapabilityService(manager, coordinator, log));
    }

    [Fact]
    public async Task PlainRepository_ReportsNoLimitations()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (service, capabilities) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await capabilities.GetCapabilitiesAsync(cancellationToken: TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue(result.Message);
        result.Value!.HasRemotes.Should().BeFalse();
        result.Value!.HasSubmodules.Should().BeFalse();
        result.Value!.UsesLfs.Should().BeFalse();
        result.Value!.SignCommits.Should().BeFalse();
        result.Value!.Limitations.Should().BeEmpty();
    }

    [Fact]
    public async Task RepositoryWithRemote_ReportsHasRemotes()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using var remote = GitTestRemote.Create();
        repo.AddRemote("origin", remote.Path);

        var (service, capabilities) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await capabilities.GetCapabilitiesAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Value!.HasRemotes.Should().BeTrue();
    }

    [Fact]
    public async Task LfsAttributes_AreDetectedWithLimitationNotice()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.WriteFile(".gitattributes", "*.psd filter=lfs diff=lfs merge=lfs -text\n");
        repo.StageAll();
        repo.Commit("add lfs attributes");

        var (service, capabilities) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await capabilities.GetCapabilitiesAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Value!.UsesLfs.Should().BeTrue();
        result.Value!.Limitations.Should().Contain(s => s.Contains("LFS"));
    }

    [Fact]
    public async Task Gitmodules_IsDetectedAsSubmoduleLimitation()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.WriteFile(".gitmodules", "[submodule \"lib\"]\n\tpath = lib\n\turl = https://example.com/lib.git\n");
        repo.StageAll();
        repo.Commit("add submodule config");

        var (service, capabilities) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await capabilities.GetCapabilitiesAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Value!.HasSubmodules.Should().BeTrue();
        result.Value!.Limitations.Should().Contain(s => s.Contains("子模块"));
    }

    [Fact]
    public async Task GpgSignConfig_IsDetectedAsSignatureLimitation()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        using (var opened = repo.Open())
        {
            opened.Config.Set("commit.gpgsign", true);
        }

        var (service, capabilities) = Build();
        await service.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        var result = await capabilities.GetCapabilitiesAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Value!.SignCommits.Should().BeTrue();
        result.Value!.Limitations.Should().Contain(s => s.Contains("签名"));
    }

    [Fact]
    public async Task CapabilitiesWithoutRepository_FailWithNoRepository()
    {
        var (_, capabilities) = Build();
        var result = await capabilities.GetCapabilitiesAsync(cancellationToken: TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeFalse();
        result.ErrorKind.Should().Be(GitErrorKind.NoRepository);
    }
}
