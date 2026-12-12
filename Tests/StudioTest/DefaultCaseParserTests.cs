using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 内置默认用例解析器（2026-11-18）。
///
/// <para>为什么要测：同一份 JSON 有两个消费方——跑批工具与产品播种。
/// 解析口径一旦漂移，表现是"产品里导进来的用例步骤少一步"或"Id 每次都变导致重复导入"，
/// 两种都不会报错，只会静默错。</para>
/// </summary>
public class DefaultCaseParserTests
{
    private const string SampleJson = """
    {
      "module": "演示模块（4.1）",
      "cases": [
        {
          "id": "T-01",
          "name": "打开概览页",
          "priority": "P0",
          "covers": "4.1",
          "steps": [
            { "action": "切换页签", "tool": "quick_navigate", "args": { "menuName": "系统概览" }, "expected": "进入概览" },
            { "action": "断言版本", "tool": "assert", "args": { "selector": "body", "type": "text", "expected": "版本" }, "expected": "有版本" }
          ]
        },
        {
          "id": "T-02",
          "name": "空步骤用例",
          "priority": "P1",
          "covers": "4.1",
          "steps": []
        }
      ]
    }
    """;

    [Fact]
    public void 解析出模块名与稳定的固定Id()
    {
        var tc = DefaultCaseParser.Parse(SampleJson, "10-演示");

        Assert.NotNull(tc);
        Assert.Equal("DEF-10-演示", tc!.Id);
        Assert.Equal("演示模块（4.1）", tc.Name);
        Assert.Equal(DefaultCaseParser.DefaultProductName, tc.ProductName);
        Assert.False(tc.IsReview);   // 发行资产不该导入后卡在"待评审"
    }

    [Fact]
    public void 步骤按顺序编号且args原样保留为Json文本()
    {
        var tc = DefaultCaseParser.Parse(SampleJson, "10-演示")!;
        var item = tc.TestCaseItemList[0];

        Assert.Equal("T-01", item.Id);
        Assert.Equal(2, item.TestCaseSteps.Count);
        Assert.Equal(1, item.TestCaseSteps[0].StepNumber);
        Assert.Equal(2, item.TestCaseSteps[1].StepNumber);
        Assert.Equal("quick_navigate", item.TestCaseSteps[0].ToolName);

        // args 必须是可再解析的 JSON 文本：执行链按 ToolArgs 反序列化
        var args = Newtonsoft.Json.Linq.JObject.Parse(item.TestCaseSteps[0].ToolArgs);
        Assert.Equal("系统概览", (string?)args["menuName"]);
    }

    [Fact]
    public void 没有步骤的用例项被丢弃()
    {
        var tc = DefaultCaseParser.Parse(SampleJson, "10-演示")!;

        // T-02 的 steps 为空：留下会被执行链当成"空跑即通过"，属于假绿
        Assert.Single(tc.TestCaseItemList);
        Assert.Equal("T-01", tc.TestCaseItemList[0].Id);
    }

    [Fact]
    public void 坏Json与空用例都返回null而不抛()
    {
        Assert.Null(DefaultCaseParser.Parse("{ not json", "x"));
        Assert.Null(DefaultCaseParser.Parse("", "x"));
        Assert.Null(DefaultCaseParser.Parse("""{ "module": "空", "cases": [] }""", "x"));
    }

    [Fact]
    public void 同一份文件重复解析得到相同Id_播种才不会重复导入()
    {
        var a = DefaultCaseParser.Parse(SampleJson, "10-演示")!;
        var b = DefaultCaseParser.Parse(SampleJson, "10-演示")!;

        Assert.Equal(a.Id, b.Id);
        Assert.Equal(a.TestCaseItemList.Count, b.TestCaseItemList.Count);
    }

    [Fact]
    public void 步骤同步进RawData_否则用例表格看不到步骤()
    {
        var tc = DefaultCaseParser.Parse(SampleJson, "10-演示")!;
        var item = tc.TestCaseItemList[0];

        // SyncStepsToTestCaseList 会写"步骤描述/预期输出"派生列；RawData 为空时表格是空白行
        Assert.True(item.RawData.Count > 0, "RawData 应包含派生列");
    }

    /// <summary>
    /// 真实发行库校验：5 个文件、53 个用例定义、每一条都能解析出步骤。
    /// 找不到仓库根时直接返回（测试产物目录可能被单独拷走），不制造假红。
    /// </summary>
    [Fact]
    public void 发行库里的五份默认用例都能解析()
    {
        var root = FindRepoRoot();
        if (root is null) return;

        var dir = Path.Combine(root, "src", "TestModule", "DefaultCase");
        var files = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Assert.Equal(5, files.Length);

        int items = 0, steps = 0;
        foreach (var f in files)
        {
            var tc = DefaultCaseParser.Parse(File.ReadAllText(f), Path.GetFileNameWithoutExtension(f));
            Assert.NotNull(tc);
            items += tc!.TestCaseItemList.Count;
            steps += tc.TestCaseItemList.Sum(i => i.TestCaseSteps.Count);
        }

        // 53 个定义（跑批时 NAV-01 会按数据驱动展开成 3 条，所以执行项是 55）
        Assert.Equal(53, items);
        Assert.True(steps > 100, $"步骤数异常：{steps}");
    }

    // ── 数据驱动（2026-11-18）─────────────────────────────────────────────

    private const string DataDrivenJson = """
    {
      "module": "数据驱动演示",
      "cases": [
        {
          "id": "P-01",
          "name": "菜单可达性",
          "parameterSets": [
            { "菜单": "报警事件", "期望文案": "报警" },
            { "菜单": "报警历史", "期望文案": "时间" }
          ],
          "steps": [
            { "action": "切换页签：{{菜单}}", "tool": "quick_navigate", "args": { "menuName": "{{菜单}}" }, "expected": "进入「{{菜单}}」页面" },
            { "action": "断言「{{菜单}}」页含 {{期望文案}}", "tool": "assert", "args": { "selector": "body", "type": "text", "expected": "{{期望文案}}" }, "expected": "页面含「{{期望文案}}」" }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void 参数组必须解析进用例项_否则执行时不展开()
    {
        // 漏了这一步的后果不是报错：assert 的 expected 就是字面量 "{{期望文案}}"，
        // 去页面里找一个永远不存在的字符串 ⇒ 每条都失败，而失败信息像"SUT 缺内容"。
        var tc = DefaultCaseParser.Parse(DataDrivenJson, "11-演示")!;
        var item = tc.TestCaseItemList[0];

        Assert.Equal(2, item.ParameterSets.Count);
        Assert.Equal("报警事件", item.ParameterSets[0]["菜单"]);
        Assert.Equal("时间", item.ParameterSets[1]["期望文案"]);

        // args 原文里必须仍是占位符（展开时才替换），这是"模板"的正确形态
        Assert.Contains("{{菜单}}", item.TestCaseSteps[0].ToolArgs);   // 步骤 1 = quick_navigate
    }

    [Fact]
    public void 数据驱动用例展开后不得残留占位符()
    {
        var tc = DefaultCaseParser.Parse(DataDrivenJson, "11-演示")!;
        var expanded = tc.TestCaseItemList[0].ExpandParameters();

        Assert.Equal(2, expanded.Count);
        Assert.Equal("P-01#1", expanded[0].Id);
        Assert.Contains("报警事件", expanded[0].TestCaseSteps[0].ToolArgs);   // 展开后 menuName 必须是真菜单

        foreach (var inst in expanded)
        {
            var left = Core.Models.TestCaseItem.LeftoverPlaceholders(inst);
            Assert.Empty(left);
        }
    }

    /// <summary>
    /// 真实发行库：NAV-01 必须有 3 组参数，且展开后无残留占位符。
    /// 这是"产品里跑内置用例，第一步就失败在 {{期望文案}}"那个 bug 的回归锁。
    /// </summary>
    [Fact]
    public void 发行库数据驱动用例展开后不得残留占位符()
    {
        var root = FindRepoRoot();
        if (root is null) return;

        var file = Path.Combine(root, "src", "TestModule", "DefaultCase", "10-概览与数据查询.json");
        Assert.True(File.Exists(file), "找不到发行库文件：" + file);

        var tc = DefaultCaseParser.Parse(File.ReadAllText(file), "10-概览与数据查询")!;
        var nav = tc.TestCaseItemList.First(i => i.Id == "NAV-01");

        Assert.Equal(3, nav.ParameterSets.Count);

        var expanded = nav.ExpandParameters();
        Assert.Equal(3, expanded.Count);
        foreach (var inst in expanded)
        {
            var left = Core.Models.TestCaseItem.LeftoverPlaceholders(inst);
            Assert.True(left.Count == 0,
                $"「{inst.Name}」展开后仍残留占位符：{string.Join("、", left)}");
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "TestModule", "DefaultCase")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
