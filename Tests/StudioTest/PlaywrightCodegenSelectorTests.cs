// ─────────────────────────────────────────────────────────────────────────────
// PlaywrightCodegenSelectorTests —— 录制产物的定位前缀必须与真实 DOM 对得上（2026-10-29）
//
// 背景（用户实测）：「录制用例执行失败：等待人工指令处理步骤 2 的失败:
//   录制步骤失败: [TypeByLabelJs] [输入框未找到]: 请输入标签点」
//
// 落盘的步骤是  type + {"selector":"label:请输入标签点"}。
// 根因在 codegen 解析：`GetByRole(Textbox, new() { Name = "请输入标签点" })` 里的 Name
// 是**可访问名**；无 <label> 的输入框（Element UI 的 el-input）可访问名取自 placeholder。
// 旧实现一律写成 `label:xxx` ⇒ 执行侧 GetByLabel 恒 miss（页面上根本没有 label 元素）。
//
// 本测试锁的契约：
//   · 提示语形态（请输入/请选择/搜索/关键字/筛选/输入）→ 产出 placeholder:
//   · 普通名词形态（用户名/设备编号）→ 仍产出 label:（执行侧另有 placeholder 二级兜底）
//   · 显式 GetByPlaceholder / GetByLabel 原样映射，不受影响
//
// ★ 纯字符串解析，不启浏览器，可与其他测试并行。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class PlaywrightCodegenSelectorTests
{
    // ParseGeneratedCode 是纯解析，构造函数依赖不参与 → 直接给 null
    private static PlaywrightCodegenService NewService() => new(null!, null!, null!);

    private static string SelectorOf(ToolCallStep step)
        => step.Args.TryGetValue("selector", out var v) ? v : "";

    [Fact]
    public void RoleName_LooksLikePlaceholder_ShouldEmitPlaceholderPrefix()
    {
        // 用户实测的那一行：el-input 没有 label，Name 来自 placeholder
        var steps = NewService().ParseGeneratedCode(
            """await page.GetByRole(AriaRole.Textbox, new() { Name = "请输入标签点" }).FillAsync("tag");""");

        steps.Should().ContainSingle();
        steps[0].ToolName.Should().Be("type");
        SelectorOf(steps[0]).Should().Be("placeholder:请输入标签点");
    }

    [Theory]
    [InlineData("请输入用户名")]
    [InlineData("请选择设备类型")]
    [InlineData("搜索关键字")]
    [InlineData("筛选条件")]
    [InlineData("输入名称")]
    public void RoleName_VariousHints_ShouldEmitPlaceholderPrefix(string name)
    {
        var steps = NewService().ParseGeneratedCode(
            $$"""await page.GetByRole(AriaRole.Textbox, new() { Name = "{{name}}" }).FillAsync("x");""");

        steps.Should().ContainSingle();
        SelectorOf(steps[0]).Should().Be($"placeholder:{name}");
    }

    [Fact]
    public void RoleName_PlainNoun_ShouldKeepLabelPrefix()
    {
        // 普通名词更像真 label（<label>设备编号</label>）→ 仍走 label:，
        // 执行侧 TypeByLabel 会 label → placeholder → JS 三级降级
        var steps = NewService().ParseGeneratedCode(
            """await page.GetByRole(AriaRole.Textbox, new() { Name = "设备编号" }).FillAsync("D1");""");

        steps.Should().ContainSingle();
        SelectorOf(steps[0]).Should().Be("label:设备编号");
    }

    [Fact]
    public void ExplicitPlaceholderAndLabel_ShouldMapAsIs()
    {
        var steps = NewService().ParseGeneratedCode("""
        await page.GetByPlaceholder("请输入密码").FillAsync("123456");
        await page.GetByLabel("用户名").FillAsync("admin");
        """);

        steps.Should().HaveCount(2);
        SelectorOf(steps[0]).Should().Be("placeholder:请输入密码");
        SelectorOf(steps[1]).Should().Be("label:用户名");
    }

    [Fact]
    public void LegacySelector_LabelWithPlaceholderText_IsTheBugShape()
    {
        // 旧用例盘上就长这样；执行侧靠 TypeByLabel 的三级降级救回来
        // （label: → placeholder: → JS）。这里只把"旧形状"记成断言，防止有人
        // 以为 label: 一定能命中 Element UI 输入框。
        var steps = NewService().ParseGeneratedCode(
            """await page.GetByRole(AriaRole.Textbox, new() { Name = "请输入标签点" }).FillAsync("tag");""");

        SelectorOf(steps[0]).Should().NotBe("label:请输入标签点",
            "这正是用户报「输入框未找到」的产物形状，不应再生成");
    }
}
