// ─────────────────────────────────────────────────────────────────────────────
// TestBaseContractTests —— Core 统一基类 TestBase 的契约回归
//
// 为什么值得单测：2026-10-22 把 12 个模型统一到 TestBase 之后，最容易踩的三个坑都不是
// 编译错误，而是"静默行为变化"：
//   ① TestPlan.Id 的默认值：GenerateService.CombineTestPlans 用 `Id == null` 判定
//      "还没落盘的导入方案"，一旦基类给了 Guid 默认值，导入的方案内容会变成空串；
//   ② 各模型的 Origin 默认值不同（模板类是 Import，其余是 Generate），合并基类时极易丢失；
//   ③ Origin 原来是公有字段、现在是属性 —— Json.NET 的序列化结果必须仍然带 Origin。
// 这三条都写死在这里，改基类时先跑它。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

public class TestBaseContractTests
{
    [Fact]
    public void AllBusinessDocuments_InheritTestBase()
    {
        // 用户点名的 12 个类型必须都是 TestBase 的派生类（否则统一基类形同虚设）
        var types = new[]
        {
            typeof(TestCase), typeof(TestBug), typeof(TestPlan), typeof(TestScript),
            typeof(TestCaseTemplate), typeof(TestReportTemplate), typeof(TestReport),
            typeof(TestPlanTemplate), typeof(ApiRequestModel), typeof(PRDocument),
            typeof(DSDocument), typeof(ScenarioModel),
        };

        foreach (var t in types)
            typeof(TestBase).IsAssignableFrom(t).Should().BeTrue($"{t.Name} 应继承 TestBase");
    }

    [Fact]
    public void TestPlan_IdDefaultsToNull_SoImportedPlansStillFallBackToFile()
    {
        // ★ 铁律：CombineTestPlans 的导入分支依赖 Id == null。改成 "" 或 Guid 都会静默失效。
        var plan = new TestPlan();
        plan.Id.Should().BeNull("导入的测试方案靠 Id==null 走「读文件」分支");
        plan.Content.Should().BeEmpty();
    }

    [Fact]
    public void IdAutoGeneration_OnlyWhereItWasBefore()
    {
        // 原来就有 Guid 默认值的类型保持不变
        new TestCase().Id.Should().NotBeNullOrEmpty();
        new TestCaseTemplate().Id.Should().NotBeNullOrEmpty();
        new TestReportTemplate().Id.Should().NotBeNullOrEmpty();
        new TestPlanTemplate().Id.Should().NotBeNullOrEmpty();
        new PRDocument().Id.Should().NotBeNullOrEmpty();
        new DSDocument().Id.Should().NotBeNullOrEmpty();
        new ScenarioModel().Id.Should().NotBeNullOrEmpty();
        new TestScript().Id.Should().NotBeNullOrEmpty();

        // 原来没有默认值的类型必须保持 null（TestReport / ApiRequestModel 由保存流程赋 Id）
        new TestReport().Id.Should().BeNull();
        new ApiRequestModel().Id.Should().BeNull();
    }

    [Fact]
    public void OriginDefaults_MatchLegacyValues()
    {
        new TestCase().Origin.Should().Be(DocOrigin.Generate);
        new TestPlan().Origin.Should().Be(DocOrigin.Generate);
        new TestReport().Origin.Should().Be(DocOrigin.Generate);
        new PRDocument().Origin.Should().Be(DocOrigin.Generate);
        new DSDocument().Origin.Should().Be(DocOrigin.Generate);

        // 模板只有导入来源
        new TestCaseTemplate().Origin.Should().Be(DocOrigin.Import);
        new TestPlanTemplate().Origin.Should().Be(DocOrigin.Import);
    }

    [Fact]
    public void SpecializedDefaults_SurviveBaseClassMerge()
    {
        new ApiRequestModel().Name.Should().Be("新建接口");
        new ApiRequestModel().Description.Should().Be("未命名接口");

        new TestScript().Status.Should().Be(DocStatus.Draft);
        new TestBug().Status.Should().Be(BugStatus.Active);
        new TestPlanTemplate().Type.Should().Be(TestPlanType.Functional);
        new TestReportTemplate().Type.Should().Be(TestReportType.Functional);
        new TestCase().Type.Should().Be(TestType.Functional);
    }

    [Fact]
    public void OriginIsProperty_SoJsonRoundTripKeepsIt()
    {
        // Origin 曾是公有字段：改成属性后 Json.NET 必须照样写入/读回（否则导入文档会被当成"生成"）
        var ds = new DSDocument { Name = "设计文档.md", FilePath = @"C:\tmp\ds.md", Origin = DocOrigin.Import };

        var json = JsonConvert.SerializeObject(ds);
        json.Should().Contain("\"Origin\":1", "DocOrigin.Import(=1) 应被序列化");

        var back = JsonConvert.DeserializeObject<DSDocument>(json);
        back!.Origin.Should().Be(DocOrigin.Import);
        back.Name.Should().Be("设计文档.md");
        back.FilePath.Should().Be(@"C:\tmp\ds.md");
    }

    [Fact]
    public void TestCase_JsonRoundTrip_KeepsStepsAndPlanBinding()
    {
        var item = new TestCaseItem { Id = "i1", Name = "查询标签点" };
        item.TestCaseSteps.Add(new TestCaseStep { StepNumber = 1, StepAction = "点击查询", ExpectedResult = "有结果" });

        var tc = new TestCase { Name = "用例A", TestPlanId = "p1", ProductName = "P", Version = "1.0" };
        tc.TestCaseItemList.Add(item);
        tc.SyncStepsToTestCaseList();

        var back = JsonConvert.DeserializeObject<TestCase>(JsonConvert.SerializeObject(tc));

        back!.Name.Should().Be("用例A");
        back.TestPlanId.Should().Be("p1");
        back.ProductName.Should().Be("P");
        back.Version.Should().Be("1.0");
        back.TestCaseItemList.Should().HaveCount(1);
        back.TestCaseItemList[0].RawData["步骤描述"].ToString().Should().Contain("点击查询");
    }

    [Fact]
    public void InpcProperties_RaisePropertyChanged()
    {
        // 基类成员全部走 SetProperty：旧代码里 Origin/Name 是字段，WPF 绑定不刷新
        var tc = new TestCase();
        var fired = new List<string?>();
        tc.PropertyChanged += (_, e) => fired.Add(e.PropertyName);

        tc.Name = "改名";
        tc.Origin = DocOrigin.Manual;

        fired.Should().Contain(nameof(TestCase.Name));
        fired.Should().Contain(nameof(TestCase.Origin));
    }
}
