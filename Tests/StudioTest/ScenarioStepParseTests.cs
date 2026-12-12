// ─────────────────────────────────────────────────────────────────────────────
// ScenarioStepParseTests —— login.feature 这类「写死选择器」的步骤必须被本地识别（2026-11-01）
//
// 背景：业务场景里「在 "选择器" 输入 "值"」「点击 "选择器"」「验证 当前URL包含 "/index"」
// 如果交给 AI 规划，模型看不到 DOM，只能猜选择器；猜错就是假失败，猜对了也是运气。
// 这里锁的是本地解析结果：选择器与值必须原样取出，不能被引号规则切坏。
//
// ★ 纯字符串解析，不启动浏览器。
// ─────────────────────────────────────────────────────────────────────────────

using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

public class ScenarioStepParseTests
{
    [Fact]
    public void InputInSelector_ShouldExtractSelectorAndValue()
    {
        bool ok = ScenarioService.TryParseInputStep(
            "在 \"input[placeholder='请输入登录名']\" 输入 \"hyy\"",
            out var selector, out var value);

        ok.Should().BeTrue();
        selector.Should().Be("input[placeholder='请输入登录名']");
        value.Should().Be("hyy");
    }

    [Fact]
    public void InputToSelector_ShouldExtractValueAndSelector()
    {
        bool ok = ScenarioService.TryParseInputStep(
            "输入 \"aqscwg@OPC1\" 到 \"input[placeholder='请输入密码']\"",
            out var selector, out var value);

        ok.Should().BeTrue();
        selector.Should().Be("input[placeholder='请输入密码']");
        value.Should().Be("aqscwg@OPC1");
    }

    [Fact]
    public void NaturalLanguageInput_ShouldNotBeMistakenForSelectorStep()
    {
        ScenarioService.TryParseInputStep("在用户名输入框输入 \"hyy\"", out _, out _).Should().BeFalse(
            "没有显式选择器时应该交给 AI 规划，而不是把「用户名输入框」当地址");
    }

    [Fact]
    public void ClickSelector_ShouldExtractSelector()
    {
        ScenarioService.TryParseClickStep("点击 \".login-button\"", out var selector).Should().BeTrue();
        selector.Should().Be(".login-button");
    }

    [Fact]
    public void NaturalLanguageClick_ShouldNotBeMistakenForSelectorStep()
    {
        ScenarioService.TryParseClickStep("点击「登录」按钮", out _).Should().BeFalse(
            "「」不是选择器写法，交给 AI 处理");
    }

    [Theory]
    [InlineData("验证 当前URL包含 \"/index\"", "/index", false)]
    [InlineData("验证地址包含 \"/index\"", "/index", false)]
    [InlineData("断言 当前网址等于 \"https://192.168.18.136/index\"", "https://192.168.18.136/index", true)]
    public void UrlAssertion_ShouldExtractExpectation(string step, string expected, bool exact)
    {
        ScenarioService.TryExtractUrlAssertion(step, out var value, out var isExact).Should().BeTrue();
        value.Should().Be(expected);
        isExact.Should().Be(exact);
    }

    [Fact]
    public void PlainStep_ShouldNotBeUrlAssertion()
    {
        ScenarioService.TryExtractUrlAssertion("打开 \"https://192.168.18.136\"", out _, out _).Should().BeFalse(
            "导航步骤不能被当成断言");
    }
}
