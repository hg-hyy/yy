using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Services;
using GitModule.ViewModels;
using Moq;
using Prism.Events;
using Prism.Navigation.Regions;
using StudioTest;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StudioTest.GitModuleTests;

/// <summary>
/// 源代码面板 ViewModel 的目录树行为：根节点=仓库路径、逐级文件夹、
/// 折叠只影响自己、刷新后保持折叠、一键展开收起全部。
/// </summary>
public class GitViewModelTests
{
    private sealed class InlineDispatcher : IUiDispatcher
    {
        public void Post(Action action) => action();
    }

    private sealed class Fixture
    {
        public GitViewModel Vm { get; init; } = null!;
        public EventAggregator Events { get; init; } = null!;

        public static Fixture Create()
        {
            var log = new TraceGitLog();
            var manager = new GitRepositoryManager(log);
            var coordinator = new GitOperationCoordinator();
            var runner = new GitOperationRunner(manager, coordinator, log);
            var status = new GitStatusService();
            var git = new GitService(manager, status, runner);

            var events = new EventAggregator();
            var vm = new GitViewModel(
                git,
                new GitBranchService(runner, status),
                new GitRemoteService(manager, coordinator, status, runner, new NullGitCredentialProvider(), log),
                new GitHistoryService(runner),
                new InlineDispatcher(),
                new Mock<IGitDialogService>().Object,
                events);

            return new Fixture { Vm = vm, Events = events };
        }
    }

    /// <summary>根目录一个改动 + 两个子目录改动，形成 3 个节点的树。</summary>
    private static GitTestRepository CreateRepoWithTwoFolders()
    {
        var repo = GitTestRepository.CreateWithInitialCommit();
        repo.WriteFile("a.txt", "changed at root\n");   // 根目录（初始提交里已跟踪）
        repo.WriteFile("src/a.txt", "a\n");
        repo.WriteFile("src/b.txt", "b\n");
        repo.WriteFile("docs/readme.md", "doc\n");
        return repo;
    }

    private static GitChangeNodeViewModel Folder(GitChangeNodeViewModel parent, string name) =>
        parent.Children.Single(c => c.IsFolder && c.Name == name);

    [Fact]
    public async Task Tree_HasSingleRootShowingRepositoryPath()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        f.Vm.UnstagedTree.Should().ContainSingle("每段列表只有一棵树");
        var root = f.Vm.UnstagedTree[0];

        root.IsRoot.Should().BeTrue();
        root.Name.Should().Be(repo.Root, "根节点显示仓库完整路径");
        root.FileCount.Should().Be(4, "根节点统计整棵树里的文件数");
        root.Children.Should().Contain(c => !c.IsFolder && c.Name == "a.txt", "根目录下的文件直接挂在根节点");
        root.Children.Should().Contain(c => c.IsFolder && c.Name == "src");
        root.Children.Should().Contain(c => c.IsFolder && c.Name == "docs");
    }

    [Fact]
    public async Task TreeNode_ToolTip_ShowsAbsolutePath()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        var root = f.Vm.UnstagedTree[0];
        // 根节点的 Path 是空串（兼任折叠状态键），ToolTip 必须回落到完整仓库路径——
        // 此前文件夹行 ToolTip 绑 Path，悬停那行显示仓库路径的根行时提示是空的
        root.ToolTip.Should().Be(repo.Root, "根节点悬浮提示=仓库完整路径（行内名称窄时会被省略号截断）");

        var src = Folder(root, "src");
        src.ToolTip.Should().Be(Path.Combine(repo.Root, "src"), "文件夹节点悬浮提示=绝对路径");

        // 文件行 ToolTip 同样给绝对路径 + 状态说明（行内名称窄时会被省略号截断）
        var item = f.Vm.UnstagedItems.First(i => i.FileName == "a.txt");
        item.ToolTip.Should().StartWith(Path.Combine(repo.Root, "a.txt"), "文件行悬浮提示=绝对路径");
        item.ToolTip.Should().Contain(item.StatusDescription);
    }

    [Fact]
    public async Task NestedFolders_AreChildrenOfParentFolder()
    {
        using var repo = GitTestRepository.CreateWithInitialCommit();
        repo.WriteFile("src/Core/Models/a.cs", "a\n");
        repo.WriteFile("src/Core/b.cs", "b\n");

        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        var root = f.Vm.UnstagedTree[0];

        // src 只有一个子目录 Core → 压缩成一个节点 "src\Core"（不再有单独的 src 层）
        var compressed = root.Children.Should().ContainSingle(c => c.IsFolder).Subject;
        compressed.Name.Should().Be("src\\Core", "单子目录链压缩成一段显示");
        compressed.Path.Should().Be("src/Core");
        compressed.Children.Should().HaveCount(2, "Core 下 2 个条目：Models 子目录 + b.cs");
        compressed.Children.Should().Contain(c => c.IsFolder && c.Name == "Models");
        compressed.Children.Should().Contain(c => !c.IsFolder && c.Name == "b.cs");
    }

    [Fact]
    public async Task CollapsingOneFolder_DoesNotAffectSiblings()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        var root = f.Vm.UnstagedTree[0];
        var src = Folder(root, "src");
        var docs = Folder(root, "docs");

        src.IsExpanded = false;

        src.IsExpanded.Should().BeFalse();
        docs.IsExpanded.Should().BeTrue("折叠一个目录不能连带折叠兄弟目录");
        root.IsExpanded.Should().BeTrue("折叠子目录不影响根节点");
    }

    [Fact]
    public async Task CollapsedFolder_StaysCollapsedAfterRefresh()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        Folder(f.Vm.UnstagedTree[0], "src").IsExpanded = false;

        // 触发一次真实刷新（文件监听同样走这条路径）
        await f.Vm.RefreshAsync();

        Folder(f.Vm.UnstagedTree[0], "src").IsExpanded.Should().BeFalse("刷新不能把用户折叠的目录重新弹开");
    }

    [Fact]
    public async Task WorkspaceInitEvent_InitializesAndOpensRepository()
    {
        var workspaceRoot = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "git-workspace-" + System.Guid.NewGuid().ToString("n"));

        try
        {
            var f = Fixture.Create();

            // 模拟"新建工作区"：StartupViewModel 会发布该事件
            f.Events.GetEvent<Core.Events.WorkspaceGitInitRequestedEvent>().Publish(workspaceRoot);

            await WaitUntilAsync(() => f.Vm.HasRepository, TimeSpan.FromSeconds(5)).ConfigureAwait(true);

            System.IO.Directory.Exists(System.IO.Path.Combine(workspaceRoot, ".git"))
                .Should().BeTrue("新建工作区后应自动 git init");
            f.Vm.HasRepository.Should().BeTrue("初始化后应直接打开该仓库");
            f.Vm.OperationError.Should().BeNull();
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(workspaceRoot))
                {
                    foreach (var file in System.IO.Directory.GetFiles(workspaceRoot, "*", System.IO.SearchOption.AllDirectories))
                        System.IO.File.SetAttributes(file, System.IO.FileAttributes.Normal);
                    System.IO.Directory.Delete(workspaceRoot, recursive: true);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task CommitMode_CanBeSelectedWithoutMessage_AndDoesNotValidate()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        f.Vm.CommitMessage.Should().BeEmpty();
        f.Vm.PrimaryCommitLabel.Should().Be("全部提交(I)");

        // 下拉菜单只切换模式：不需要消息，也不应弹出校验提示
        f.Vm.SelectCommitModeCommand.Execute("push");
        f.Vm.CommitMode.Should().Be(GitCommitMode.AllAndPush);
        f.Vm.PrimaryCommitLabel.Should().Be("全部提交并推送(I)");
        f.Vm.OperationError.Should().BeNull("选择模式不应触发校验");

        f.Vm.SelectCommitModeCommand.Execute("sync");
        f.Vm.CommitMode.Should().Be(GitCommitMode.AllAndSync);

        f.Vm.SelectCommitModeCommand.Execute("all");
        f.Vm.CommitMode.Should().Be(GitCommitMode.All);

        // 主按钮仍需消息：没消息时不可执行，因此也不会产生校验噪音
        f.Vm.CommitWithModeCommand.CanExecute(null).Should().BeFalse();
        f.Vm.CommitCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task CommitMode_ExecutesSelectedMode()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        f.Vm.CommitMessage = "commit through mode";
        f.Vm.SelectCommitModeCommand.Execute("all");

        f.Vm.CommitWithModeCommand.CanExecute(null).Should().BeTrue();
        await f.Vm.CommitWithModeAsync();

        repo.CommitCount().Should().Be(2, "全部提交应暂存所有改动并提交一次");
        f.Vm.CommitMessage.Should().BeEmpty("提交成功后清空消息");
    }

    [Fact]
    public async Task CollapsingRootNode_HidesSubtree_ButLeavesHeaderArrowUnchanged()
    {
        // 方案 B（2026-10-22 用户决策）：根节点与标题箭头不联动（GitViewModel 两处同步点保持注释）。
        // 收起根节点只收起它的子树；标题箭头（AllGroupsExpanded / AllGroupsChevron）保持不变。
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        f.Vm.AllGroupsExpanded.Should().BeTrue();

        // 「更改数」就是根节点：收起它 → 只收起子树（仓库路径行仍在，标题箭头不动）
        f.Vm.UnstagedTree[0].IsExpanded = false;

        f.Vm.AllGroupsExpanded.Should().BeTrue("方案 B：收起根节点不再联动标题箭头");
        f.Vm.AllGroupsChevron.Should().Be("\uEAB4", "标题箭头保持展开态");
    }

    [Fact]
    public async Task ToggleAllGroups_CollapsesAndExpandsWholeTree()
    {
        using var repo = CreateRepoWithTwoFolders();
        var f = Fixture.Create();
        await f.Vm.OpenRepositoryAsync(repo.Root);

        f.Vm.AllGroupsExpanded.Should().BeTrue("默认全部展开");

        f.Vm.ToggleAllGroupsCommand.Execute(null);
        var root = f.Vm.UnstagedTree[0];
        root.IsExpanded.Should().BeFalse("更改数是根节点：收起它，下面全部收起");
        root.Children.Where(c => c.IsFolder).Should().OnlyContain(c => !c.IsExpanded);

        f.Vm.ToggleAllGroupsCommand.Execute(null);
        root = f.Vm.UnstagedTree[0];
        root.IsExpanded.Should().BeTrue();
        root.Children.Where(c => c.IsFolder).Should().OnlyContain(c => c.IsExpanded);
    }
}
