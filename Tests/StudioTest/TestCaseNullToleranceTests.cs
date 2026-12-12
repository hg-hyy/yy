// ─────────────────────────────────────────────────────────────────────────────
// TestCaseNullToleranceTests —— 盘上坏数据不许把进程带走（2026-10-29）
//
// 背景（用户实测）：「录制生成测试用例 → 生成后打开功能测试，页面不响应，程序崩溃」。
// 追下去是 UI 线程上一个 NullReferenceException；而 App.RegisterCrashHandlers 里的
// `DispatcherUnhandledException` 当时**只 CleanupTray()、不设 e.Handled**，
// 于是任何一处 NRE 都直接终止进程（用户看到的就是"窗口自己没了"）。
//
// 坏数据的来源是可解释的：全局序列化配置是 `ObjectCreationHandling.Replace`
// （App.xaml.cs），所以 JSON 里一旦写成
//     "testCaseItemList": null      /  "testCaseSteps": null  /  "rawData": null
// 就会**真的覆盖**掉属性初始化器给的 `new()`，加载后这些"默认不为空"的集合是 null，
// 之后第一次「保存 / 刷新 / 汇总 / 校验」就必 NRE。
//
// 本测试锁的契约（Core.Models.TestCase.Normalize + 三个对外入口）：
//   · 反序列化出 null 集合 → Normalize() 补成空集合（并剔除列表里的 null 元素）；
//   · SyncStepsToTestCaseList / SummaryResultsToItems / ValidateStructure
//     在坏数据上**不抛异常**，只产出"不可执行"的可读原因。
//
// ★ 纯内存，不碰磁盘，可与其他测试并行。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

public class TestCaseNullToleranceTests
{
    /// <summary>与 App.xaml.cs 里 GlobalJsonSettings 对齐的关键两项（null 覆盖的根源）。</summary>
    private static readonly JsonSerializerSettings DiskSettings = new()
    {
        ObjectCreationHandling = ObjectCreationHandling.Replace,
        DateFormatString = "yyyy-MM-dd HH:mm:ss",
        Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() },
    };

    private static TestCase Load(string json)
        => JsonConvert.DeserializeObject<TestCase>(json, DiskSettings)!;

    [Fact]
    public void ReplaceMode_ShouldReallyProduceNullItemList_WhenJsonSaysNull()
    {
        // 先证明"坏数据"确实会变成 null —— 否则下面的归一测试就是空转
        var tc = Load("""{ "id":"TC-NULL-1", "name":"空列表", "testCaseItemList": null }""");
        tc.TestCaseItemList.Should().BeNull("ObjectCreationHandling.Replace 会用 JSON 的 null 覆盖属性初始化器");
    }

    [Fact]
    public void Normalize_ShouldRepairNullItemList_AndNullMembers()
    {
        var tc = Load("""
        {
          "id": "TC-NULL-2", "name": "成员级坏数据",
          "testCaseItemList": [
            { "id": "1", "name": "用例一", "testCaseSteps": null, "rawData": null },
            null
          ]
        }
        """);

        tc.Normalize();

        tc.TestCaseItemList.Should().NotBeNull();
        tc.TestCaseItemList.Should().HaveCount(1, "列表里的 null 元素应被剔除，而不是留给下游遍历");
        var item = tc.TestCaseItemList[0];
        item.TestCaseSteps.Should().NotBeNull();
        item.RawData.Should().NotBeNull();
    }

    [Fact]
    public void SyncStepsToTestCaseList_ShouldNotThrow_OnNullItemList()
    {
        var tc = Load("""{ "id":"TC-NULL-3", "name":"空列表", "testCaseItemList": null }""");

        var act = () => tc.SyncStepsToTestCaseList();

        act.Should().NotThrow("保存派生列是 UI 线程动作，抛出去就是整个程序没了");
        tc.TestCaseItemList.Should().NotBeNull();
    }

    [Fact]
    public void SummaryResultsToItems_ShouldNotThrow_OnNullItemList()
    {
        var tc = Load("""{ "id":"TC-NULL-4", "name":"空列表", "testCaseItemList": null }""");

        var act = () => tc.SummaryResultsToItems();

        act.Should().NotThrow();
    }

    [Fact]
    public void ValidateStructure_ShouldReportEmpty_InsteadOfThrowing_OnNullItemList()
    {
        var tc = Load("""{ "id":"TC-NULL-5", "name":"空列表", "testCaseItemList": null }""");

        var issues = tc.ValidateStructure();

        issues.Should().ContainSingle().Which.Should().Contain("用例集为空");
    }

    [Fact]
    public void ValidateStructure_ShouldReportMissingSteps_InsteadOfThrowing_WhenStepsNull()
    {
        var tc = Load("""
        {
          "id": "TC-NULL-6", "name": "步骤为 null",
          "testCaseItemList": [
            { "id": "1", "name": "用例一", "testCaseSteps": null, "rawData": null }
          ]
        }
        """);

        var issues = tc.ValidateStructure();

        issues.Should().ContainSingle().Which.Should().Contain("没有结构化步骤");
    }

    [Fact]
    public void SyncStepsToTestCaseList_ShouldRewriteDerivedColumns_ForHealthyItem()
    {
        // 正向对照：坏数据归一之后，派生列仍然按 steps 正确重算（不放宽真源契约）
        var tc = Load("""
        {
          "id": "TC-NULL-7", "name": "正常用例",
          "testCaseItemList": [
            {
              "id": "1", "name": "登录",
              "testCaseSteps": [
                { "stepNumber": 1, "stepAction": "打开首页",
                  "toolName": "navigate", "toolArgs": "{\"url\":\"http://x\"}", "expectedResult": "首页可见" }
              ],
              "rawData": { "元数据": "旧格式残留" }
            }
          ]
        }
        """);

        tc.SyncStepsToTestCaseList();

        var item = tc.TestCaseItemList[0];
        item.RawData.ContainsKey("元数据").Should().BeFalse("元数据是废弃的第二真源，保存时必须清掉");
        item.RawData["步骤描述"].ToString().Should().Contain("navigate");
        item.RawData["预期输出"].ToString().Should().Contain("首页可见");
        tc.ValidateStructure().Should().BeEmpty("有工具、有合法 args、无残留占位符 ⇒ 可执行");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 2026-10-30 追加：删除「元数据」后暴露的两个洞
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Normalize_ShouldStripLegacyMetadataKey_WithoutTouchingSteps()
    {
        // 盘上旧文件 / 旧版导出的 Excel 仍带「元数据」列。
        // 加载路径是 StorageService.LoadItems<T> 泛型反序列化，不经过 Sync，
        // 所以「选中用例 → 取 RawData.Keys 建列」会把它渲染成一列，
        // 而 DataGrid 是 TwoWay 绑定 ⇒ 点一下就写回，第二真源复活。
        // 契约：Normalize()（选中即调用）必须清掉它，且不动 steps。
        var tc = Load("""
        {
          "id": "TC-META-1", "name": "旧格式",
          "testCaseItemList": [
            {
              "id": "1", "name": "用例一",
              "testCaseSteps": [
                { "stepNumber": 1, "stepAction": "打开首页", "toolName": "navigate", "toolArgs": "{}" }
              ],
              "rawData": { "用例编号": "TC_001", "元数据": "[{\"stepNumber\":1}]" }
            }
          ]
        }
        """);

        tc.Normalize();

        var item = tc.TestCaseItemList[0];
        item.RawData.ContainsKey("元数据").Should().BeFalse("归一即清旧键，不能等保存");
        item.RawData.Should().ContainKey("用例编号", "只删废弃键，其余列原样保留");
        item.TestCaseSteps.Should().HaveCount(1, "归一不是重建，步骤不动");
        tc.Normalize();   // 幂等
        item.RawData.ContainsKey("元数据").Should().BeFalse();
    }

    [Fact]
    public void StepsCarryingParentItem_ShouldSerializeWithoutSelfReferenceLoop()
    {
        // 测试结果落盘（StorageService.SaveTaseCaseExecution）以前不敢带 TestCaseSteps，
        // 因为步骤反向引用 ParentItem，Newtonsoft 默认 ReferenceLoopHandling.Error
        // 会直接抛「Self referencing loop detected」。ParentItem 加上 Newtonsoft
        // JsonIgnore 之后才能安全落盘 —— 这条测试锁住那个前提。
        var item = new TestCaseItem { Id = "TC_001", Name = "用例一" };
        item.TestCaseSteps = new System.Collections.ObjectModel.ObservableCollection<TestCaseStep>
        {
            new TestCaseStep
            {
                StepNumber = 1, StepAction = "打开首页", ToolName = "navigate",
                ToolArgs = "{}", Status = Core.Enums.TestStepStatus.Finish,
                ParentItem = item
            }
        };
        var tc = new TestCase { Id = "RUN-1", Name = "结果" };
        tc.TestCaseItemList.Add(item);

        var act = () => JsonConvert.SerializeObject(tc, DiskSettings);

        string json = act.Should().NotThrow("自引用环必须被 JsonIgnore 掐断，否则结果文件写不出来").Subject;
        json.Should().NotContain("ParentItem", "运行期导航属性不该落盘");
        json.Should().Contain("TestCaseSteps", "步骤才是结果的步骤级证据，必须落盘");
        json.Should().Contain("navigate");
    }
}
