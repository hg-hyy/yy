using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Services;
using GitModule.ViewModels;
using Moq;
using Prism.Events;
using Prism.Navigation.Regions;
using StudioTest;
using System;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 提交历史视图模型的状态断言。重点守护"有提交时不能显示空状态"这类
/// 属性求值顺序缺陷（IsEmpty 曾在集合填充前被求值并一直停在 true）。
/// </summary>
public class GitHistoryViewModelTests
{
    private sealed class InlineDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }

    private static (GitService Git, GitHistoryViewModel Vm) Build()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var coordinator = new GitOperationCoordinator();
        var runner = new GitOperationRunner(manager, coordinator, log);
        var status = new GitStatusService();
        var git = new GitService(manager, status, runner);
        var history = new GitHistoryService(runner);

        var vm = new GitHistoryViewModel(
            history,
            git,
            new InlineDispatcher(),
            new Mock<IRegionManager>().Object,
            new EventAggregator());

        return (git, vm);
    }

    [Fact]
    public async Task LoadHistory_WithCommits_IsEmptyIsFalse()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (git, vm) = Build();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        // 记录每次 IsEmpty 通知发生时集合里的提交数：必须存在"集合已填充"后的通知，
        // 否则界面会一直停在"还没有提交"（曾因 IsLoading=false 先于填充触发而踩过）。
        var commitCountsAtIsEmptyNotification = new System.Collections.Generic.List<int>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsEmpty))
                commitCountsAtIsEmptyNotification.Add(vm.Commits.Count);
        };

        await vm.LoadHistoryAsync();

        vm.Commits.Should().HaveCount(1);
        vm.HasCommits.Should().BeTrue();
        vm.IsEmpty.Should().BeFalse("有提交时不能显示「还没有提交」空状态");
        vm.Selected.Should().NotBeNull("加载后默认选中最新提交，右侧详情不应为空");
        commitCountsAtIsEmptyNotification.Should().Contain(1,
            "集合填充后必须再通知一次 IsEmpty，界面才会收起空状态");
    }

    [Fact]
    public async Task LoadHistory_OnUnbornRepository_IsEmptyIsTrue()
    {
        using var repo = GitTestRepository.Create(); // 无提交
        var (git, vm) = Build();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        await vm.LoadHistoryAsync();

        vm.Commits.Should().BeEmpty();
        vm.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task LoadHistory_AfterNewCommit_RefreshesList()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        var (git, vm) = Build();
        await git.OpenRepositoryAsync(repo.Root, cancellationToken: TestContext.Current.CancellationToken);

        await vm.LoadHistoryAsync();
        vm.Commits.Should().HaveCount(1);

        repo.WriteFile("b.txt", "second\n");
        repo.StageAll();
        repo.Commit("second commit");

        await vm.LoadHistoryAsync();

        vm.Commits.Should().HaveCount(2);
        vm.IsEmpty.Should().BeFalse();
        vm.Commits[0].Summary.Should().Be("second commit");
    }
}
