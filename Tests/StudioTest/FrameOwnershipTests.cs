// ─────────────────────────────────────────────────────────────────────────────
// FrameOwnershipTests —— 步骤必须自带帧归属（2026-10-29 层 1 治本）
//
// 背景：这套 SUT **一级/二级菜单在 iframe 外，功能页在 iframe 内**。
// 录制产物只有原子动作（click_by_text / type），frame 归属原先只能靠执行期一个全局
// `_currentFrame` 猜；跨「外层菜单 ↔ 内层功能」必然错位（用户实测：
//   步骤 4「点击 历史查询」→ [点击失败], 未找到: 历史查询）。
// 主套件之所以没这问题，是因为它写 `quick_navigate(menuName)`，frame 由工具封装。
//
// 本测试锁的契约：
//   ① ParseGeneratedCode 给**每个**步骤写死绝对归属（main / iframe 选择器），
//      不再只靠插入 switch 步骤表达上下文；
//   ② 动态编号归一化（#radpFrame611 → iframe[name^='radpFrame']）后写入 Frame；
//   ③ MergeFrameContext 把帧归属**继承**到 AI 重写后的步骤上；
//   ④ TestCaseStep.Frame 能随用例落盘/加载往返；老用例（无该字段）保持 null。
//
// ★ 纯字符串/内存，不启浏览器。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Core.Models;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

public class FrameOwnershipTests
{
    private static PlaywrightCodegenService NewService() => new(null!, null!, null!);

    [Fact]
    public void ParseGeneratedCode_ShouldStampFrameOnEveryStep()
    {
        var steps = NewService().ParseGeneratedCode("""
        await page.GetByText("系统概览").ClickAsync();
        await page.FrameLocator("iframe[name='radpFrame611']").GetByPlaceholder("请输入标签点").FillAsync("tag");
        await page.GetByText("历史查询").ClickAsync();
        """);

        steps.Should().NotBeEmpty();

        // ① 主框架里的菜单点击 → Frame = main
        var firstClick = steps.First(s => s.ToolName == "click_by_text");
        firstClick.Frame.Should().Be(TestCaseStep.FrameMain);

        // ② 进 iframe 的输入 → Frame = 归一化后的选择器（#radpFrame611 每次导航都会变）
        var fill = steps.First(s => s.ToolName == "type");
        fill.Frame.Should().Be("iframe[name^='radpFrame']",
            "动态编号必须归一化，否则回放必然失效");

        // ③ 自动补的 switch 步骤也带归属，且出现在 fill 之前
        int switchIdx = steps.FindIndex(s => s.ToolName == "switch_to_iframe");
        int fillIdx = steps.FindIndex(s => s.ToolName == "type");
        switchIdx.Should().BeGreaterThan(-1).And.BeLessThan(fillIdx);
        steps[switchIdx].Frame.Should().Be("iframe[name^='radpFrame']");

        // ④ 回到主页面的点击（page. 直接调用）→ Frame = main，且补了 switch_to_main_frame
        var lastClick = steps.Last(s => s.ToolName == "click_by_text");
        lastClick.Frame.Should().Be(TestCaseStep.FrameMain);
        steps.Should().Contain(s => s.ToolName == "switch_to_main_frame");
    }

    [Fact]
    public void ParseGeneratedCode_EveryStep_ShouldHaveFrame()
    {
        // 拍死"某步忘了写归属"这类回归：解析出来的每一步都必须有非空 Frame
        var steps = NewService().ParseGeneratedCode("""
        await page.GetByText("数据查询").ClickAsync();
        await page.FrameLocator("iframe").GetByPlaceholder("请输入标签点").FillAsync("tag");
        await page.FrameLocator("iframe").GetByText("查询").ClickAsync();
        """);

        steps.Should().OnlyContain(s => !string.IsNullOrWhiteSpace(s.Frame));
    }

    [Fact]
    public void ParseGeneratedCode_WithoutFrameEvidence_ShouldNotStampFrame()
    {
        // 录制里没有 FrameLocator/MainFrame ⇒ 无从判断帧语义（也无法区分"页面没有 iframe"
        // 与"录制器没记 iframe"）⇒ 一律不写，退回执行期启发式 + 工具级兜底。
        // 强行全标 main 会把"原本靠猜能对"的 iframe 内操作变成必错。
        var steps = NewService().ParseGeneratedCode("""
        await page.GetByText("数据查询").ClickAsync();
        await page.GetByPlaceholder("请输入标签点").FillAsync("tag");
        """);

        steps.Should().NotBeEmpty();
        steps.Should().OnlyContain(s => s.Frame == null);
    }

    [Fact]
    public void MergeFrameContext_ShouldInheritFrameOntoAiSteps()
    {
        // 录制原始步骤：菜单(主框架) → 切 iframe → 输入(iframe)
        var original = new List<ToolCallStep>
        {
            new() { ToolName = "click_by_text", Args = new() { ["text"] = "系统概览" } },
            new() { ToolName = "switch_to_iframe", Args = new() { ["selector"] = "iframe" } },
            new() { ToolName = "type", Args = new() { ["selector"] = "placeholder:请输入标签点", ["text"] = "tag" } },
        };

        // AI 重写后的步骤（丢了 switch）
        var ai = new List<ToolCallStep>
        {
            new() { ToolName = "click_by_text", Args = new() { ["text"] = "系统概览" } },
            new() { ToolName = "type", Args = new() { ["selector"] = "placeholder:请输入标签点", ["text"] = "tag" } },
        };

        var merged = PlaywrightCodegenService.MergeFrameContext(ai, original, new List<string> { "系统概览" });

        merged.Should().OnlyContain(s => !string.IsNullOrWhiteSpace(s.Frame),
            "AI 产物也要带归属，否则执行期又回到靠全局状态猜");

        merged.First(s => s.ToolName == "type").Frame.Should().Be("iframe",
            "按录制证据，输入发生在 iframe 内");
        merged.First(s => s.ToolName == "click_by_text").Frame.Should().Be(TestCaseStep.FrameMain,
            "菜单步骤永远在主框架");
    }

    [Fact]
    public void TestCaseStep_Frame_ShouldRoundTripThroughDisk()
    {
        var tc = new TestCase { Name = "帧归属往返" };
        tc.TestCaseItemList.Add(new TestCaseItem
        {
            Id = "1",
            Name = "菜单与功能跨帧",
            TestCaseSteps =
            {
                new TestCaseStep { StepNumber = 1, StepAction = "点菜单", ToolName = "click_by_text",
                                   ToolArgs = "{\"text\":\"历史查询\"}", Frame = TestCaseStep.FrameMain },
                new TestCaseStep { StepNumber = 2, StepAction = "填标签点", ToolName = "type",
                                   ToolArgs = "{\"selector\":\"placeholder:请输入标签点\",\"text\":\"tag\"}",
                                   Frame = "iframe[name^='radpFrame']" },
            }
        });

        var json = JsonConvert.SerializeObject(tc);
        var back = JsonConvert.DeserializeObject<TestCase>(json)!;

        back.TestCaseItemList[0].TestCaseSteps[0].Frame.Should().Be(TestCaseStep.FrameMain);
        back.TestCaseItemList[0].TestCaseSteps[1].Frame.Should().Be("iframe[name^='radpFrame']");
    }

    [Fact]
    public void LegacyCase_WithoutFrameField_ShouldStayNull()
    {
        // 旧用例盘上没有 frame 字段 → 必须保持 null，执行器才会退回旧启发式 + 工具级兜底
        const string legacy = """
        {
          "id": "TC-LEGACY", "name": "旧用例",
          "testCaseItemList": [
            { "id": "1", "name": "用例一",
              "testCaseSteps": [
                { "stepNumber": 1, "stepAction": "点击查询", "toolName": "click_by_text",
                  "toolArgs": "{\"text\":\"查询\"}" }
              ] }
          ]
        }
        """;

        var tc = JsonConvert.DeserializeObject<TestCase>(legacy)!;

        tc.TestCaseItemList[0].TestCaseSteps[0].Frame.Should().BeNull();
        tc.ValidateStructure().Should().BeEmpty("frame 是可选字段，缺失不算不可执行");
    }

    [Fact]
    public void TakeSteps_ShouldReadOptionalFrameFromLlmJson()
    {
        // AI 生成链允许 LLM 给出 frame（知道"这步在菜单层还是功能页"就照实写）
        var row = new Dictionary<string, object>
        {
            ["steps"] = Newtonsoft.Json.Linq.JArray.Parse("""
            [
              { "action": "点菜单", "tool": "click_by_text", "args": { "text": "数据查询" }, "frame": "main" },
              { "action": "填标签点", "tool": "type", "args": { "selector": "placeholder:请输入标签点", "text": "tag" }, "frame": "iframe" }
            ]
            """)
        };

        var steps = GenerateService.TakeSteps(row);

        steps.Should().HaveCount(2);
        steps[0].Frame.Should().Be(TestCaseStep.FrameMain);
        steps[1].Frame.Should().Be("iframe");
    }

    // ── ★ 2026-10-30：codegen 真实输出里的**转义引号**形态 ──
    //   Playwright codegen 生成的 C# 源码是
    //     page.FrameLocator("iframe[name=\"radpFrame611\"]")
    //   正则捕获到的选择器带反斜杠；归一化若不先还原转义，
    //   `['"]` 全部失配 ⇒ 把「运行期动态编号」原样落库 ⇒ 回放时编号已变、必找不到帧。
    [Fact]
    public void NormalizeFrameSelector_ShouldStripEscapeBackslash()
    {
        PlaywrightCodegenService.NormalizeFrameSelector(@"iframe[name=\""radpFrame611\""]")
            .Should().Be("iframe[name^='radpFrame']");

        PlaywrightCodegenService.NormalizeFrameSelector(@"#sframe611")
            .Should().Be("iframe");
    }

    [Fact]
    public void ParseGeneratedCode_ShouldHandleEscapedFrameSelector()
    {
        var steps = NewService().ParseGeneratedCode("""
        await page.FrameLocator("iframe[name=\"radpFrame611\"]").GetByPlaceholder("请输入标签点").FillAsync("TAG2");
        await page.GetByText("数据查询").ClickAsync();
        """);

        var fill = steps.First(s => s.ToolName == "type");
        fill.Frame.Should().Be("iframe[name^='radpFrame']",
            "动态编号必须归一化，否则回放时编号已变、切帧必失败");

        var click = steps.First(s => s.ToolName == "click_by_text");
        click.Frame.Should().Be(TestCaseStep.FrameMain, "菜单在 iframe 外");
    }
}
