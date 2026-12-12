using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Services;
using GitModule.ViewModels;
using Moq;
using Prism.Events;
using System;
using System.Linq;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 分支选择弹层（GitBranchPickerView）的每实例状态。
/// 面板与状态栏复用同一控件、同一个 GitViewModel 单例数据源，但弹层的一次性界面状态
/// （开合/筛选/页签/新建行）必须随视图实例生灭：放在单例上会让两处弹层互相联动
/// （2026-10-22 缺陷：状态栏切换分支时，左侧面板的分支弹窗同时展开）。
/// </summary>
public class GitBranchPickerViewModelTests
{
    private sealed class InlineDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }

    private static GitViewModel CreateGitViewModel()
    {
        var log = new TraceGitLog();
        var manager = new GitRepositoryManager(log);
        var coordinator = new GitOperationCoordinator();
        var runner = new GitOperationRunner(manager, coordinator, log);
        var status = new GitStatusService();
        var git = new GitService(manager, status, runner);

        return new GitViewModel(
            git,
            new GitBranchService(runner, status),
            new GitRemoteService(manager, coordinator, status, runner, new NullGitCredentialProvider(), log),
            new GitHistoryService(runner),
            new InlineDispatcher(),
            new Mock<IGitDialogService>().Object,
            new EventAggregator());
    }

    private static GitBranchEntryViewModel Entry(GitViewModel git, string name, bool isCurrent = false) =>
        new(name, name, isRemote: false, isCurrent, git);

    [Fact]
    public void PopupOpenState_IsPerInstance()
    {
        var git = CreateGitViewModel();
        var statusBar = new GitBranchPickerViewModel(git);   // 状态栏弹层
        var panel = new GitBranchPickerViewModel(git);       // 左侧面板弹层

        statusBar.IsOpen = true;

        statusBar.IsOpen.Should().BeTrue();
        panel.IsOpen.Should().BeFalse("面板展开弹层不得把状态栏的弹层也展开（缺陷回归）");
    }

    [Fact]
    public void SelectingBranch_ClosesEveryOpenPicker()
    {
        var git = CreateGitViewModel();
        var a = new GitBranchPickerViewModel(git);
        var b = new GitBranchPickerViewModel(git);
        a.IsOpen = true;
        b.IsOpen = true;

        // 选中"当前分支"：不触发 checkout，但单例广播收起请求
        git.SelectBranchCommand.Execute(Entry(git, "master", isCurrent: true));

        a.IsOpen.Should().BeFalse();
        b.IsOpen.Should().BeFalse("选中分支后各处弹层都应收起");
    }

    [Fact]
    public void Filter_And_Tab_ArePerInstance()
    {
        var git = CreateGitViewModel();
        git.LocalBranches.Add(Entry(git, "master", isCurrent: true));
        git.LocalBranches.Add(Entry(git, "feature/x"));

        var a = new GitBranchPickerViewModel(git);
        var b = new GitBranchPickerViewModel(git);
        a.FilteredBranches.Should().HaveCount(2, "源列表就绪后两处弹层都应拿到全量");

        a.BranchFilter = "master";
        a.FilteredBranches.Should().ContainSingle().Which.Name.Should().Be("master");
        b.FilteredBranches.Should().HaveCount(2, "一边的筛选词不应影响另一边");

        a.ShowRemoteBranchTab = true;
        a.IsRemoteTabActive.Should().BeTrue();
        b.IsRemoteTabActive.Should().BeFalse("页签也不共享");
    }

    [Fact]
    public void CreateBranchDraft_IsPerInstance()
    {
        var git = CreateGitViewModel();
        var a = new GitBranchPickerViewModel(git);
        var b = new GitBranchPickerViewModel(git);

        a.IsCreatingBranch = true;
        a.NewBranchName = "草稿";

        b.IsCreatingBranch.Should().BeFalse("一边展开新建分支输入行不应影响另一边");
        b.NewBranchName.Should().BeEmpty("新建分支草稿不共享");
        a.CreateBranchInlineCommand.CanExecute(null).Should().BeTrue("有草稿即可创建");
        b.CreateBranchInlineCommand.CanExecute(null).Should().BeFalse("另一边没有草稿，不能创建");
    }

    [Fact]
    public void Data_And_Commands_ComeFromSharedGitViewModel()
    {
        var git = CreateGitViewModel();
        var picker = new GitBranchPickerViewModel(git);

        picker.LocalBranches.Should().BeSameAs(git.LocalBranches, "分支数据仍来自单例，两处显示一致");
        picker.RemoteBranches.Should().BeSameAs(git.RemoteBranches);
        picker.OpenBranchesCommand.Should().BeSameAs(git.OpenBranchesCommand, "分支管理仍由单例执行");
    }

    [Fact]
    public void DetachedPicker_StopsReactingToSingletonEvents()
    {
        var git = CreateGitViewModel();
        var picker = new GitBranchPickerViewModel(git);
        picker.IsOpen = true;
        picker.Detach();   // 视图卸载：单例事件是强引用，必须退订（仓库铁律 12）

        git.SelectBranchCommand.Execute(Entry(git, "master", isCurrent: true));

        picker.IsOpen.Should().BeTrue("已退订，不应再响应单例广播");
    }

    [Fact]
    public void SourceListChanges_RefreshFilteredBranches()
    {
        var git = CreateGitViewModel();
        var picker = new GitBranchPickerViewModel(git);
        picker.FilteredBranches.Should().BeEmpty();

        git.LocalBranches.Add(Entry(git, "master", isCurrent: true));   // 开仓库/刷新会重建共享集合

        picker.FilteredBranches.Should().ContainSingle("共享集合变化后每实例的过滤结果要跟上");
        picker.HasFilteredBranches.Should().BeTrue();
    }
}
