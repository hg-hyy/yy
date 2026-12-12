using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-15 报障：切测试模式后模型按 SOP 调 GetCurrentContextStatus，
/// SelectionContext.ScenarioModel 默认 null ⇒ TestDocSelectTools.cs:325 抛 NRE。
/// 这里真跑「全新 / 已清空 / Selection 为 null / 集合坏数据」四种上下文，
/// 钉住「AI 工具遇到空上下文必须返回可解析 JSON，不能把异常抛回生成链」。
/// </summary>
public class ContextStatusTests
{
    private static Mock<IStudioInterface> App(SelectionContext? selection)
    {
        var mock = new Mock<IStudioInterface>();
        mock.SetupProperty(x => x.Selection, selection!);
        return mock;
    }

    private static Mock<IStorageService> Storage(bool nullLists = false)
    {
        var m = new Mock<IStorageService>();
        if (nullLists) return m; // 未 Setup 的引用类型方法默认返回 null，正是要测的坏数据

        m.Setup(x => x.GetPRDocuments()).Returns(new List<PRDocument> { new() { Name = "登录需求" } });
        m.Setup(x => x.GetDSDocuments()).Returns(new List<DSDocument>());
        m.Setup(x => x.GetTestPlanTemplates()).Returns(new List<TestPlanTemplate>());
        m.Setup(x => x.GetTestCaseTemplates()).Returns(new List<TestCaseTemplate> { new() { Name = "测试用例模板.xlsx" } });
        m.Setup(x => x.GetTestReportTemplates()).Returns(new List<TestReportTemplate>());
        m.Setup(x => x.GetTestPlans()).Returns(new List<TestPlan>());
        m.Setup(x => x.GetRunnedTestCases()).Returns(new List<TestCase>());
        m.Setup(x => x.GetScenarios()).Returns(new List<ScenarioModel>());
        return m;
    }

    private static (TestDocSelectTools Tools, Mock<IStudioInterface> App) Make(
        SelectionContext? selection, bool nullLists = false)
    {
        var app = App(selection);
        return (new TestDocSelectTools(Storage(nullLists).Object, app.Object), app);
    }

    private static JObject Status(string json) => JObject.Parse(json);

    [Fact]
    public void 全新上下文_业务场景为空也不抛()
    {
        var (tools, _) = Make(new SelectionContext());

        Func<JObject> act = () => Status(tools.GetCurrentContextStatus());

        var j = act.Should().NotThrow().Which;
        j["业务场景"]!.Value<string>().Should().Be("未选");
        j["生成模式"]!.Value<string>().Should().Be("文本描述模式");
        j["测试用例执行结果"]!.Value<int>().Should().Be(0);
        j["需求文档"]!.Value<string>().Should().Be("无");
    }

    [Fact]
    public void Selection为null_自愈回写且返回正常状态()
    {
        var (tools, app) = Make(null);

        Func<JObject> act = () => Status(tools.GetCurrentContextStatus());

        act.Should().NotThrow();
        app.Object.Selection.Should().NotBeNull("写路径必须能自愈出可用上下文");
    }

    [Fact]
    public void Clear之后_方案与场景都为空也不抛()
    {
        var ctx = new SelectionContext();
        ctx.PRDocuments.Add(new PRDocument { Name = "旧需求" });
        ctx.Clear();
        var (tools, _) = Make(ctx);

        Func<JObject> act = () => Status(tools.GetCurrentContextStatus());

        var j = act.Should().NotThrow().Which;
        j["测试方案"]!.Value<string>().Should().Be("未选");
        j["业务场景"]!.Value<string>().Should().Be("未选");
    }

    [Fact]
    public void 集合被置null_坏数据不杀进程()
    {
        var ctx = new SelectionContext
        {
            PRDocuments = null!,
            DSDocuments = null!,
            RunnedTestCases = null!,
            ScenarioModel = null
        };
        var (tools, _) = Make(ctx);

        Func<JObject> act = () => Status(tools.GetCurrentContextStatus());

        var j = act.Should().NotThrow().Which;
        j["需求文档"]!.Value<string>().Should().Be("无");
        j["测试用例执行结果"]!.Value<int>().Should().Be(0);
    }

    [Fact]
    public void 已选资源_状态如实反映名称()
    {
        var ctx = new SelectionContext
        {
            ScenarioModel = new ScenarioModel { Name = "登录流程" },
            AddonContent = "只看冒烟",
            IsGenerateMindmap = true
        };
        ctx.PRDocuments.Add(new PRDocument { Name = "A" });
        ctx.PRDocuments.Add(new PRDocument { Name = "B" });
        ctx.RunnedTestCases.Add(new TestCase { Name = "执行结果1" });
        var (tools, _) = Make(ctx);

        var j = Status(tools.GetCurrentContextStatus());

        j["需求文档"]!.Value<string>().Should().Be("A, B");
        j["业务场景"]!.Value<string>().Should().Be("登录流程");
        j["附件说明"]!.Value<string>().Should().Be("只看冒烟");
        j["是否生成思维导图"]!.Value<string>().Should().Be("是");
        j["测试用例执行结果"]!.Value<int>().Should().Be(1);
    }

    [Fact]
    public void 资源清单_存储返回null也不抛()
    {
        var (tools, _) = Make(new SelectionContext(), nullLists: true);

        Func<JObject> act = () => JObject.Parse(tools.ListAvailableResources());

        var j = act.Should().NotThrow().Which;
        ((JArray)j["PRD"]!).Should().HaveCount(0);
    }

    [Fact]
    public void 资源清单_正常返回名称数组()
    {
        var (tools, _) = Make(new SelectionContext());

        var j = JObject.Parse(tools.ListAvailableResources());

        ((JArray)j["PRD"]!).Select(x => x.Value<string>()).Should().Contain("登录需求");
        ((JArray)j["CaseTemplate"]!).Select(x => x.Value<string>())
            .Should().Contain("测试用例模板.xlsx");
    }

    [Fact]
    public void 选资源_Selection为空也不抛()
    {
        var (tools, _) = Make(null);

        var act = () => tools.SelectResource("PRD", "不存在的文档");

        act.Should().NotThrow().Which.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void 追加资源_未知类别返回错误文本而非抛异常()
    {
        var (tools, _) = Make(new SelectionContext());

        var act = () => tools.AddResourceToContext("UNKNOWN", "x");

        act.Should().NotThrow().Which.Should().Contain("执行失败");
    }

    [Fact]
    public void 聚合属性与克隆_对null集合安全()
    {
        var ctx = new SelectionContext
        {
            PRDocuments = null!,
            DSDocuments = null!,
            RunnedTestCases = null!,
            TestPlan = null!
        };

        ctx.AllPRDNames.Should().Be("无");
        ctx.AllDSNames.Should().Be("无");
        ctx.AllRunnedCaseNames.Should().Be("无");
        ctx.TestPlanName.Should().Be("未选择");
        ctx.GetSelectionSummary().Should().Contain("需求:0份");
        FluentActions.Invoking(() => ctx.Clone()).Should().NotThrow();
        FluentActions.Invoking(() => ctx.Clear()).Should().NotThrow();
    }
}
