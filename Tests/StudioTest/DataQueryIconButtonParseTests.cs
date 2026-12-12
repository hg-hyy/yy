// ─────────────────────────────────────────────────────────────────────────────
// DataQueryIconButtonParseTests —— 图标按钮（无文本）录制步骤不允许被吞（2026-10-31）
//
// 用户实测：TC_DATA_QUERY_001「通过标签点查询实时数据」执行失败，
// 现象是「无法点击 + 按钮数据查询，反而点到 + 添加标签」。
//
// 证据链：
//   1) Recordings/codegen_20261030_214109.cs 里确实有这一步：
//        ...ContentFrame.GetByRole(AriaRole.Button)
//           .Filter(new() { HasTextRegex = new Regex("^$") }).ClickAsync();
//      —— 文本为空的圆形 + 号按钮。
//   2) 落盘的用例只有 14 个步骤，且没有这一步；步骤 6 变成「点击元素: div」
//      （其实是脚本里下一行的 div ^DA$ 点击），步骤整体前移一位。
//   3) 执行日志：ClickByText("wincc") 失败，当时可见按钮里有
//      BUTTON[el-button ... is-circle]="" —— 正是那个 + 号，弹窗根本没打开。
//
// 两个解析缺陷：
//   A. GetByRole(<Role>) 无 Name + 空文本 → 整行 return null 被静默丢弃；
//   B. .Nth(k) 挂在 .Filter(...) 之后 → 索引丢失 → 回放"匹配 116 处点第 1 处"。
//
// ★ 纯字符串解析，不启浏览器。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Core.Models;
using FluentAssertions;
using System.Linq;
using Xunit;

namespace StudioTest;

public class DataQueryIconButtonParseTests
{
    private static PlaywrightCodegenService NewService() => new(null!, null!, null!);

    private static string SelectorOf(ToolCallStep s)
        => s.Args.TryGetValue("selector", out var v) ? v : "";

    // 录制脚本原文（iframe 名前缀刻意保留转义形态，与留档一致）
    private const string IconButtonLine =
        """await page.Locator("iframe[name=\\"radpFrame408\\"]").ContentFrame.GetByRole(AriaRole.Button).Filter(new() { HasTextRegex = new Regex("^$") }).ClickAsync();""";

    private const string FilteredDivLine =
        """await page.Locator("iframe[name=\\"radpFrame408\\"]").ContentFrame.Locator("div").Filter(new() { HasTextRegex = new Regex("^DA$") }).Nth(2).ClickAsync();""";

    [Fact]
    public void IconOnlyButton_ShouldProduceAStep_NotBeDropped()
    {
        var steps = NewService().ParseGeneratedCode(IconButtonLine);

        steps.Should().NotBeEmpty("这一步不能消失——它就是用户点不动的那个 + 号");
        var click = steps.Last();
        click.ToolName.Should().Be("click");
        SelectorOf(click).Should().Be("button");
        click.Comment.Should().Contain("图标按钮", "备注要说明这是无文本图标按钮，回放点错时能对上号");
    }

    [Fact]
    public void NthAfterFilter_ShouldBeKeptAsIndex()
    {
        var steps = NewService().ParseGeneratedCode(FilteredDivLine);

        var click = steps.Last();
        click.ToolName.Should().Be("click");
        click.Args.Should().ContainKey("index")
            .WhoseValue.Should().Be("2", "`.Filter(...).Nth(2)` 的序号必须保留，否则只点第 1 处");
    }

    [Fact]
    public void HasTextRegexFilter_ShouldBeMergedAsExactText()
    {
        var steps = NewService().ParseGeneratedCode(FilteredDivLine);

        SelectorOf(steps.Last()).Should().Contain(":text-is(\"DA\")",
            "HasTextRegex(\"^DA$\") 是精确文本约束，丢了就退化成裸 div");
    }

    /// <summary>
    /// 整段录制脚本的逐行覆盖：每一个动作行都必须产出步骤。
    /// 这条直接对应"对账只比数量会被合并/丢弃互相抵消"的漏洞。
    /// </summary>
    [Fact]
    public void WholeRecordedScript_ShouldNotSilentlyDropAnyActionLine()
    {
        var lines = new[]
        {
            """await page.GetByText("系统概览").ClickAsync();""",
            """await page.GetByText("数据查询").ClickAsync();""",
            """await page.Locator("iframe[name=\\"radpFrame403\\"]").ContentFrame.GetByRole(AriaRole.Button, new() { Name = "查询" }).ClickAsync();""",
            """await page.GetByText("历史查询").ClickAsync();""",
            IconButtonLine,
            FilteredDivLine,
            """await page.Locator("iframe[name=\\"radpFrame408\\"]").ContentFrame.GetByText("wincc").ClickAsync();""",
            """await page.Locator("iframe[name=\\"radpFrame408\\"]").ContentFrame.GetByRole(AriaRole.Cell, new() { Name = "C.D.TAG1", Exact = true }).ClickAsync();""",
            """await page.Locator("iframe[name=\\"radpFrame408\\"]").ContentFrame.GetByRole(AriaRole.Button, new() { Name = "确 定" }).ClickAsync();""",
            """await page.Locator("iframe[name=\\"radpFrame408\\"]").ContentFrame.Locator(".el-checkbox__inner").First.ClickAsync();""",
        };

        var steps = NewService().ParseGeneratedCode(string.Join("\n", lines));

        // 每个动作行（去掉自动补的上下文步骤后）都要有对应步骤
        var actionSteps = steps.Where(s => s.ToolName != "switch_to_iframe"
                                        && s.ToolName != "switch_to_main_frame"
                                        && s.ToolName != "wait_for_load_state").ToList();

        actionSteps.Should().HaveCount(lines.Length,
            "10 个动作行必须产出 10 个步骤；少一个就意味着回放少做一件事");
    }

    [Fact]
    public void NamedRoles_ShouldStillUseText_NotFallIntoRoleBranch()
    {
        // 有 Name 的按钮不能走 role 分支（否则会退化成裸 button，点错）
        var steps = NewService().ParseGeneratedCode(
            """await page.GetByRole(AriaRole.Button, new() { Name = "确 定" }).ClickAsync();""");

        steps.Last().ToolName.Should().Be("click_by_text");
        steps.Last().Args["text"].Should().Be("确 定");
    }
}
