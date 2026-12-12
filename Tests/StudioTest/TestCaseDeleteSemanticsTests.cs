// ─────────────────────────────────────────────────────────────────────────────
// TestCaseDeleteSemanticsTests —— 用例删除必须真的落盘（2026-10-29）
//
// 背景（用户实测）：在用例管理页删掉全部用例，重进页面又回来；「功能测试」页
// 还照样列着。查下来是两个缺陷叠加：
//   ① `TestCaseViewModel.OnDeleteRows()` 只从内存 `_allRawData` 移除，
//      **既不落盘也不删文件** —— 关掉页面/重进就恢复，且界面还开着时点「保存」
//      会把文件写回磁盘；
//   ② `IStorageService.DeleteTestCase(id)` 只删 `{id}.json`，导入型用例的
//      文件名是原文件名（如 `用例.xlsx`），按 Id 删恒不命中 → 同样删不掉。
//
// 本测试锁的是第 ② 条的契约（新增 `DeleteTestCaseFile`）：
//   · 标准 {id}.json：删得掉，且删完 GetTestCases() 不再返回它；
//   · 导入型文件：`DeleteTestCase(id)` 删不掉（记录旧缺陷），`DeleteTestCaseFile` 删得掉；
//   · 幂等：文件不存在时不抛。
//
// ★ 隔离：每个用例用自己的工作区名，只断言自己那一份数据；结束时还原
//   CurrentWorkspaceName 并尽量清掉自己建的目录（清理失败不影响断言）。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Prism.Events;
using System.IO;
using Tools.Services;
using Xunit;

namespace StudioTest;

[Collection("ElectricalPersistence")]
public class TestCaseDeleteSemanticsTests : IDisposable
{
    private static string WorkspacesDir => Path.Combine(AppContext.BaseDirectory, "TestStudio", "Workspaces");

    private readonly StorageService _storage;
    private readonly string _prevWorkspaceName;
    private readonly string _wsName;

    public TestCaseDeleteSemanticsTests()
    {
        Directory.CreateDirectory(WorkspacesDir);
        _storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());

        _prevWorkspaceName = _storage.ConfigModel.CurrentWorkspaceName;
        _wsName = "WS_DEL_" + Guid.NewGuid().ToString("N")[..8];
    }

    public void Dispose()
    {
        _storage.ConfigModel.CurrentWorkspaceName = _prevWorkspaceName;

        try
        {
            var dir = Path.Combine(WorkspacesDir, _wsName);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { /* 目录可能被占用：残留不影响其他用例（各自独立工作区名） */ }
    }

    /// <summary>建一个独立工作区/产品/版本，并设为"当前"，返回用例目录与产品/版本名。</summary>
    private (string product, string version, string dir) NewProduct()
    {
        string product = "产品" + Guid.NewGuid().ToString("N")[..6];
        const string version = "V1.0";

        // 4 参重载直接用 WorkspacesRoot 拼路径，不依赖 CurrentWorkspaceName 是否已生效
        string dir = _storage.GetFolder(_wsName, product, version, FolderCategory.TestCases);

        var pm = new ProductModel { ProductName = product };
        pm.ActiveVersionModel = new VersionModel { VersionNumber = version };

        var wsm = new WorkspaceModel { Name = _wsName, LastProductName = product };
        wsm.ProductModels[product] = pm;

        _storage.ConfigModel.Workspaces[_wsName] = wsm;
        _storage.ConfigModel.CurrentWorkspaceName = _wsName;

        return (product, version, dir);
    }

    private static TestCase NewCase(string name) =>
        new()
        {
            Name = name,
            TestCaseItemList =
            {
                new TestCaseItem
                {
                    Id = "TC_001",
                    Name = "一条用例",
                    TestCaseSteps =
                    {
                        new TestCaseStep
                        {
                            StepNumber = 1,
                            StepAction = "点击左侧菜单「采集配置」",
                            ToolName = "click_by_text",
                            ToolArgs = "{\"text\": \"采集配置\"}"
                        }
                    }
                }
            }
        };

    /// <summary>标准 {id}.json：DeleteTestCaseFile 删掉后，GetTestCases() 不应再返回它。</summary>
    [Fact]
    public void DeleteTestCaseFile_ShouldRemoveStandardJson_AndDisappearFromLoad()
    {
        var (_, _, dir) = NewProduct();

        var tc = NewCase("标准用例");
        _storage.SaveTestCase(tc);

        string json = Path.Combine(dir, tc.Id + ".json");
        File.Exists(json).Should().BeTrue("SaveTestCase 应写出 {id}.json");

        _storage.GetTestCases().Any(x => x.Id == tc.Id).Should().BeTrue();

        _storage.DeleteTestCaseFile(tc);

        File.Exists(json).Should().BeFalse("删除后文件必须消失");
        _storage.GetTestCases().Any(x => x.Id == tc.Id).Should().BeFalse(
            "删除后不应再被加载出来 —— 这就是「删了还在」的直接判据");
    }

    /// <summary>
    /// 导入型用例（文件名是原文件名，不是 {id}.json）：
    /// 旧的 DeleteTestCase(id) 删不掉，新的 DeleteTestCaseFile 必须删得掉。
    /// </summary>
    [Fact]
    public void DeleteTestCaseFile_ShouldRemoveImportedFile_ThatIdBasedDeleteMisses()
    {
        var (_, _, dir) = NewProduct();

        string xlsx = Path.Combine(dir, "导入用例.xlsx");
        File.WriteAllText(xlsx, "dummy");

        var tc = NewCase("导入用例");
        tc.FilePath = xlsx;

        // 旧行为：只按 Id 删 {id}.json → 对导入型文件恒不命中
        _storage.DeleteTestCase(tc.Id);
        File.Exists(xlsx).Should().BeTrue("按 Id 删除对导入型用例无效（这是旧缺陷本身）");

        // 新行为：按 FilePath 兜底
        _storage.DeleteTestCaseFile(tc);
        File.Exists(xlsx).Should().BeFalse();
    }

    /// <summary>幂等：目标文件不存在时不能抛（删除命令不该因为"已经没了"而崩掉 UI）。</summary>
    [Fact]
    public void DeleteTestCaseFile_ShouldBeIdempotent()
    {
        NewProduct();

        var tc = NewCase("文件根本没写盘");
        tc.FilePath = Path.Combine(WorkspacesDir, _wsName, "不存在", Guid.NewGuid() + ".json");

        Action act = () => _storage.DeleteTestCaseFile(tc);
        act.Should().NotThrow();
    }
}
