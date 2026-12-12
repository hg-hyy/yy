// ─────────────────────────────────────────────────────────────────────────────
// StartupProjectSwitchTests —— 启动页必须能切到任意工作空间的项目（2026-11-01）
//
// 背景：启动页的「最近项目」只列 CurrentWorkspace，别的空间的项目根本没有入口；
// 即使列出来，OnOpenProduct 也不会先 SyncConfigEnvironment，
// ActivateProduct 会在“当前工作空间”里找不到它 → 切不过去。
//
// 本测试锁的契约：
//   · 列表跨工作空间聚合，并保留每条自己的 WorkspaceName；
//   · 点跨空间条目 → 先同步环境（工作空间/产品/版本）再通知打开；
//   · 点当前空间条目 → 不做多余的环境切换。
//
// ★ 文件系统只用临时空目录，存储服务是 Mock。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using GitModule.Infrastructure;
using GitModule.Services;
using Moq;
using Prism.Events;
using TestStudio.ViewModels;
using Xunit;

namespace StudioTest;

public class StartupProjectSwitchTests : IDisposable
{
    private readonly Mock<IStorageService> _storage = new();
    private readonly ConfigModel _config = new() { CurrentWorkspaceName = "wsA" };
    private readonly string _root;

    public StartupProjectSwitchTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "startup-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _config.Workspaces["wsA"] = new WorkspaceModel { Name = "wsA" };
        _config.Workspaces["wsB"] = new WorkspaceModel { Name = "wsB" };

        _storage.SetupGet(s => s.ConfigModel).Returns(_config);
        _storage.SetupGet(s => s.WorkspacesRoot).Returns(_root);
        _storage.Setup(s => s.BuildFromWorkspace(It.Is<WorkspaceModel>(w => w.Name == "wsA")))
            .Returns(new List<RecentProductModel>
            {
                new() { Name = "PA", Version = "V1.0", WorkspaceName = "wsA" }
            });
        _storage.Setup(s => s.BuildFromWorkspace(It.Is<WorkspaceModel>(w => w.Name == "wsB")))
            .Returns(new List<RecentProductModel>
            {
                new() { Name = "PB", Version = "V2.0", WorkspaceName = "wsB" }
            });
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private StartupViewModel CreateVm()
        => new(_storage.Object, Mock.Of<IEventAggregator>(),
            Mock.Of<IGitService>(), Mock.Of<IGitDialogService>());

    private string CreateVersionDir(string ws, string product, string version)
    {
        string dir = Path.Combine(_root, ws, product, version);
        Directory.CreateDirectory(dir);
        _storage.Setup(s => s.GetVersionRoot(ws, product, version)).Returns(dir);
        return dir;
    }

    [Fact]
    public void RecentList_ShouldIncludeProductsFromAllWorkspaces()
    {
        var vm = CreateVm();

        vm.FilteredProducts.Select(p => p.Name).Should().BeEquivalentTo(new[] { "PA", "PB" },
            "启动页不跨工作空间聚合时，别的空间的项目在启动页上根本不存在");
        vm.FilteredProducts.Should().OnlyContain(p => !string.IsNullOrEmpty(p.WorkspaceName));
    }

    [Fact]
    public void OpeningCrossWorkspaceProduct_ShouldSyncEnvironmentFirst()
    {
        CreateVersionDir("wsB", "PB", "V2.0");
        var vm = CreateVm();
        RecentProductModel? opened = null;
        vm.ProductSelected += p => opened = p;

        var target = vm.FilteredProducts.First(p => p.Name == "PB");
        vm.OpenProductCommand.Execute(target);

        _storage.Verify(s => s.SyncConfigEnvironment("wsB", "PB", "V2.0"), Times.Once,
            "跨空间切换必须先同步环境，否则 ActivateProduct 在旧空间里找不到产品");
        opened.Should().BeSameAs(target);
        target.WorkspaceName.Should().Be("wsB");
    }

    [Fact]
    public void OpeningCurrentWorkspaceProduct_ShouldNotTouchEnvironment()
    {
        CreateVersionDir("wsA", "PA", "V1.0");
        var vm = CreateVm();
        vm.ProductSelected += _ => { };

        vm.OpenProductCommand.Execute(vm.FilteredProducts.First(p => p.Name == "PA"));

        _storage.Verify(s => s.SyncConfigEnvironment(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()),
            Times.Never);
    }
}
