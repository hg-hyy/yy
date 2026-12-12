// ─────────────────────────────────────────────────────────────────────────────
// WorkspaceScanHiddenDirTests —— 磁盘扫描不得把 .git 等隐藏目录识别成产品/工作空间
//
// 背景（2026-10-22 用户实测）：GitModule 会在工作空间根目录 git init，
// ScanWorkspacesFromDisk 随后把 .git 扫成"产品"出现在产品列表里。
// 修复：扫描跳过点号开头目录 + 一次性清理配置里的历史污染项。
//
// ★ 隔离策略：StorageService 的根目录走 DataRoot.Resolve()（默认 %USERPROFILE%\TestStudio），
// 是进程级共享资源。早期版本用"删除整个目录"做隔离 —— 一旦 config.json 被任何进程短暂持有
// （杀毒扫描 / 其它用例），Directory.Delete 直接抛 Access denied，整个类全红。
// 现在改为：每个用例用自己的唯一工作空间名，只断言自己那一份数据，
// 不做破坏性清理（残留项不影响断言，也不会误伤其它用例）。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Prism.Events;
using Tools.Services;
using Xunit;

namespace StudioTest;

public class WorkspaceScanHiddenDirTests
{
    // ★ 2026-12-04：产品已迁到统一数据根（StorageService.WorkspacesRoot =
    //   DataRoot.Resolve()/Workspaces）。测试必须在同一个根下建夹具，否则
    //   ScanWorkspacesFromDisk 扫的是另一处目录，用例永远拿不到自己建的工作空间。
    private static string WorkspacesDir => Path.Combine(Core.Services.DataRoot.Resolve(), "Workspaces");

    private readonly IStorageService _storage;

    public WorkspaceScanHiddenDirTests()
    {
        Directory.CreateDirectory(WorkspacesDir);
        _storage = new StorageService(
            new Lazy<IDocumentService>(() => null!), new EventAggregator());
    }

    /// <summary>每次用例独一无二的工作空间名，避免历史残留干扰断言。</summary>
    private static string NewWsName() => "WS_" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>git init 过的工作空间：.git 不能变成产品。</summary>
    [Fact]
    public void T01_Scan_SkipsGitDir_AsProduct()
    {
        string ws = NewWsName();
        string wsDir = Path.Combine(WorkspacesDir, ws);
        Directory.CreateDirectory(Path.Combine(wsDir, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(wsDir, ".git", "refs", "heads"));
        Directory.CreateDirectory(Path.Combine(wsDir, "产品甲", "V1.0"));

        _storage.ScanWorkspacesFromDisk();

        _storage.ConfigModel.Workspaces.Should().ContainKey(ws);
        var model = _storage.ConfigModel.Workspaces[ws];
        model.ProductModels.Should().ContainKey("产品甲");
        model.ProductModels.Keys.Where(k => k.StartsWith(".")).Should().BeEmpty(
            ".git 是 GitModule 建的仓库目录，不是产品");
    }

    /// <summary>Workspaces 根目录下意外出现的 .git 不能变成工作空间。</summary>
    [Fact]
    public void T02_Scan_SkipsGitDir_AsWorkspace()
    {
        Directory.CreateDirectory(Path.Combine(WorkspacesDir, ".git", "objects"));
        string ws = NewWsName();
        Directory.CreateDirectory(Path.Combine(WorkspacesDir, ws, "产品乙", "V2.0"));

        _storage.ScanWorkspacesFromDisk();

        _storage.ConfigModel.Workspaces.Keys.Should().NotContain(".git");
        _storage.ConfigModel.Workspaces.Should().ContainKey(ws);
    }

    /// <summary>历史污染（配置里已有 .git 项）应被清理，悬空的 CurrentWorkspaceName 被修正。</summary>
    [Fact]
    public void T03_Scan_CleansUpLegacyHiddenDirEntries()
    {
        string ws = NewWsName();
        var model = new WorkspaceModel { Name = ws };
        model.ProductModels[".git"] = new ProductModel { ProductName = ".git" };
        _storage.ConfigModel.Workspaces[ws] = model;
        _storage.ConfigModel.Workspaces[".git"] = new WorkspaceModel { Name = ".git" };
        _storage.ConfigModel.CurrentWorkspaceName = ".git";

        Directory.CreateDirectory(Path.Combine(WorkspacesDir, ws, "产品丙", "V1.0"));

        _storage.ScanWorkspacesFromDisk();

        _storage.ConfigModel.Workspaces.Keys.Should().NotContain(".git");
        model.ProductModels.Keys.Should().NotContain(".git");
        _storage.ConfigModel.CurrentWorkspaceName.Should().NotBe(".git");
    }

    /// <summary>正常产品/版本仍能被识别（防过度排除）。</summary>
    [Fact]
    public void T04_Scan_StillDetectsRealProductsAndVersions()
    {
        string ws = NewWsName();
        string wsDir = Path.Combine(WorkspacesDir, ws);
        Directory.CreateDirectory(Path.Combine(wsDir, "产品丁", "V1.0"));
        Directory.CreateDirectory(Path.Combine(wsDir, "产品丁", "V2.0"));

        _storage.ScanWorkspacesFromDisk();

        var model = _storage.ConfigModel.Workspaces[ws];
        model.ProductModels.Should().ContainKey("产品丁");
        model.ProductModels["产品丁"].ProductVersions
            .Select(v => v.VersionNumber)
            .Should().BeEquivalentTo(new[] { "V1.0", "V2.0" });
    }
}
