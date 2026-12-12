// ─────────────────────────────────────────────────────────────────────────────
// MetadataRemovalEndToEndTests —— 「删除元数据」副作用的端到端证据（2026-10-30/31）
//
// 为什么需要这一组：前一组（TestCaseNullToleranceTests）只锁住内存对象的行为，
// 证明不了「落盘之后还对不对」。而元数据被删掉这件事，缺的正是兜底通道 ——
// 一旦某条链路没把 structured steps 写进文件，事后没有任何东西能把它补回来。
// 所以这里用**真的 StorageService + 真的磁盘文件**跑一遍：
//
//   ① SaveTaseCaseExecution（每轮跑完的落盘口）必须把 testCaseSteps 写进 JSON；
//      历史实测 8/8 个结果文件每条 item 都是 `testCaseSteps: []`，步骤级证据全丢。
//   ② 步骤反向引用 ParentItem 不能把序列化搞崩（Newtonsoft 自引用环）。
//   ③ 落盘后用 GetRunnedTestCases() 读回来，步骤与状态仍在（能回溯、能出报告）。
//   ④ 旧 JSON 里的「元数据」列：加载不负责清（泛型反序列化），Normalize 负责清；
//      这正是两个 OnSelected* 必须在取 RawData.Keys 前归一的原因。
//   ⑤ TestCase.StripLegacyColumns 是导入/归一/兼容三处共用的清键入口。
//
// ★ 隔离：每个测试用自己的工作区名，只断言自己那份数据；结束时还原并清理。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Prism.Events;
using System.IO;
using Tools.Services;
using Xunit;

namespace StudioTest;

[Collection("ElectricalPersistence")]
public class MetadataRemovalEndToEndTests : IDisposable
{
    private static string WorkspacesDir => Path.Combine(AppContext.BaseDirectory, "TestStudio", "Workspaces");

    private readonly StorageService _storage;
    private readonly string _prevWorkspaceName;
    private readonly string _wsName;
    private readonly string _product;
    private readonly string _version = "V1.0";

    // 注意：SaveJson 内部用的是 `new JsonSerializerSettings{Formatting=Indented}`，
    // 键名格式取决于 App.xaml.cs 的 JsonConvert.DefaultSettings —— 产品进程里是 camelCase，
    // 测试进程里没有那份全局配置，落盘就是 PascalCase。这里按 PascalCase 断言。
    private static readonly JsonSerializerSettings DiskSettings = new()
    {
        ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        DateFormatString = "yyyy-MM-dd HH:mm:ss",
        Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() },
    };

    public MetadataRemovalEndToEndTests()
    {
        Directory.CreateDirectory(WorkspacesDir);
        _storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());

        _prevWorkspaceName = _storage.ConfigModel.CurrentWorkspaceName;
        _wsName = "WS_META_" + Guid.NewGuid().ToString("N")[..8];
        _product = "产品" + Guid.NewGuid().ToString("N")[..6];

        var pm = new ProductModel { ProductName = _product };
        pm.ActiveVersionModel = new VersionModel { VersionNumber = _version };

        var wsm = new WorkspaceModel { Name = _wsName, LastProductName = _product };
        wsm.ProductModels[_product] = pm;
        _storage.ConfigModel.Workspaces[_wsName] = wsm;
        _storage.ConfigModel.CurrentWorkspaceName = _wsName;
    }

    public void Dispose()
    {
        _storage.ConfigModel.CurrentWorkspaceName = _prevWorkspaceName;
        try
        {
            var dir = Path.Combine(WorkspacesDir, _wsName);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { /* 目录可能被占用：各自独立工作区，残留不影响结论 */ }
    }

    /// <summary>一条带结构化步骤的运行结果（步骤上挂 ParentItem，模拟真实内存对象）。</summary>
    private static TestCase NewRunResult(string runId, out TestCaseItem item)
    {
        item = new TestCaseItem
        {
            Id = "TC_001",
            Name = "历史数据查询",
            Status = TestCaseStatus.Failed,
            ActualResult = "第2步失败: 未找到元素",
            RawData = new Dictionary<string, object>
            {
                ["用例编号"] = "TC_001",
                ["用例名称"] = "历史数据查询",
                // 旧键故意塞进来：SaveTaseCaseExecution 不该把它带进结果文件
                ["元数据"] = "[{\"stepNumber\":1}]",
            }
        };

        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 1, StepAction = "打开历史查询页", ToolName = "navigate",
            ToolArgs = "{\"url\":\"http://x/history\"}", Status = TestStepStatus.Finish,
            DurationMs = 120, ParentItem = item
        });
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 2, StepAction = "点击查询", ToolName = "click_by_text",
            ToolArgs = "{\"text\":\"查询\"}", Status = TestStepStatus.Blocked,
            ActualResult = "未找到元素", DurationMs = 800, ParentItem = item
        });

        var tc = new TestCase
        {
            Id = runId,
            Name = "[测试结果]_历史数据查询_1031",
            SourceTestCaseId = "SRC-1"
        };
        tc.TestCaseItemList.Add(item);
        return tc;
    }

    [Fact]
    public void SaveTaseCaseExecution_ShouldWriteStepsToDisk_NotJustRawData()
    {
        const string runId = "RUN-STEPS-1";
        var tc = NewRunResult(runId, out _);

        _storage.SaveTaseCaseExecution(tc, tc.TestCaseItemList, runId);

        string dir = _storage.GetFolder(_wsName, _product, _version, FolderCategory.RunnedTestCases);
        string file = Path.Combine(dir, runId + ".json");
        File.Exists(file).Should().BeTrue($"结果必须落盘到 {file}");

        var root = JObject.Parse(File.ReadAllText(file));
        var item = root["TestCaseItemList"]!.Single()!;

        item["TestCaseSteps"].Should().NotBeNull("★ 步骤是唯一真源：结果文件不写 steps 就没有第二份证据了");
        item["TestCaseSteps"]!.Count().Should().Be(2, "两天前这里是 0 —— 8/8 个结果文件全是空数组");

        var step2 = item["TestCaseSteps"]![1]!;
        step2["ToolName"]!.ToString().Should().Be("click_by_text", "工具名必须落盘，否则事后无法复现也定位不了");
        // 枚举在测试进程里按数字落盘（产品进程有 StringEnumConverter，落的是名字）；
        // 断言口径取数值，两边等价
        step2["Status"]!.Value<int>().Should().Be((int)TestStepStatus.Blocked,
            "失败步骤的状态是报告里「哪一步挂了」的唯一依据");
        step2["ActualResult"]!.ToString().Should().Contain("未找到元素");
        step2["DurationMs"]!.Value<int>().Should().Be(800, "步骤耗时只有 steps 里有，RawData 全文本是拿不到的");
    }

    [Fact]
    public void SaveTaseCaseExecution_ShouldNotSerializeParentItem_AndShouldNotThrow()
    {
        const string runId = "RUN-STEPS-2";
        var tc = NewRunResult(runId, out _);

        // 直接构造会触发 Newtonsoft 自引用环（ReferenceLoopHandling 默认 Error）；
        // ParentItem 加了 [Newtonsoft.Json.JsonIgnore] 之后必须不抛。
        Action act = () => _storage.SaveTaseCaseExecution(tc, tc.TestCaseItemList, runId);
        act.Should().NotThrow("步骤反向引用 ParentItem，没掐断就是一个 InvalidOperationException");

        string dir = _storage.GetFolder(_wsName, _product, _version, FolderCategory.RunnedTestCases);
        string json = File.ReadAllText(Path.Combine(dir, runId + ".json"));
        json.Should().NotContain("ParentItem", "运行期导航属性落盘毫无意义，还会把文件撑大几倍");
    }

    [Fact]
    public void SavedResult_ShouldReloadWithSteps()
    {
        const string runId = "RUN-STEPS-3";
        var tc = NewRunResult(runId, out _);
        _storage.SaveTaseCaseExecution(tc, tc.TestCaseItemList, runId);

        var loaded = _storage.GetRunnedTestCases(_product, _version).FirstOrDefault(x => x.Id == runId);

        loaded.Should().NotBeNull("写进去就要读得出来");
        loaded!.TestCaseItemList.Should().HaveCount(1);
        var item = loaded.TestCaseItemList[0];
        item.TestCaseSteps.Should().HaveCount(2, "读回来步骤为空 = 报告按 steps 统计得 0 步、结果无法回溯");
        item.TestCaseSteps[1].Status.Should().Be(TestStepStatus.Blocked);
        item.Status.Should().Be(TestCaseStatus.Failed, "用例级状态也要跟着走");
        item.ActualResult.Should().Contain("未找到元素");
    }

    [Fact]
    public void LegacyMetadataColumn_ShouldSurviveLoad_ButBeStrippedByNormalize()
    {
        // 旧文件形态：rawData 里带「元数据」。加载是泛型反序列化（不清键），
        // 所以清理责任人只能是"取列名之前调 Normalize"的那两个入口。
        string dir = _storage.GetFolder(_wsName, _product, _version, FolderCategory.TestCases);
        string file = Path.Combine(dir, "LEGACY-1.json");
        File.WriteAllText(file, """
        {
          "id": "LEGACY-1", "name": "旧格式用例",
          "testCaseItemList": [
            {
              "id": "TC_001", "name": "用例一",
              "testCaseSteps": [
                { "stepNumber": 1, "stepAction": "打开首页", "toolName": "navigate", "toolArgs": "{}" }
              ],
              "rawData": { "用例编号": "TC_001", "元数据": "[{\"stepNumber\":1}]" }
            }
          ]
        }
        """);

        var loaded = _storage.GetTestCases(_product, _version).FirstOrDefault(x => x.Id == "LEGACY-1");
        loaded.Should().NotBeNull();
        loaded!.TestCaseItemList[0].RawData.ContainsKey("元数据").Should().BeTrue(
            "加载路径不清键（这是事实，不是缺陷）——正因如此，选中的入口必须先 Normalize");

        loaded.Normalize();

        loaded.TestCaseItemList[0].RawData.ContainsKey("元数据").Should().BeFalse(
            "Normalize 是唯一的清键点：清不掉就会在 DataGrid 里变成一列，TwoWay 一写就复活");
        loaded.TestCaseItemList[0].TestCaseSteps.Should().HaveCount(1, "清键不是重建，步骤不动");
    }

    [Fact]
    public void StripLegacyColumns_ShouldDropOnlyLegacyKey_AndCountRows()
    {
        // 导入 Excel / 旧文件 / 兼容分支三处共用这一个函数；返回值用于写日志
        var rows = new List<Dictionary<string, object>>
        {
            new() { ["用例编号"] = "TC_001", ["元数据"] = "[1]" },
            new() { ["用例编号"] = "TC_002" },
            new() { ["用例编号"] = "TC_003", ["元数据"] = "" },
            null!,
        };

        int n = TestCase.StripLegacyColumns(rows);

        n.Should().Be(2, "两行真的带了该键（空字符串也算带）");
        rows[0].Should().NotContainKey("元数据");
        rows[0].Should().ContainKey("用例编号", "只删废弃键，别误伤业务列");
        rows[1].Should().NotContainKey("元数据");
        TestCase.StripLegacyColumns(new List<Dictionary<string, object>>()).Should().Be(0);
        TestCase.StripLegacyColumns(null!).Should().Be(0, "空入参不该抛");
    }
}
