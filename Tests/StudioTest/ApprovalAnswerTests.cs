using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 审批答复的判定（2026-12-10）。
///
/// <para>这条判据出过真实事故：用户没看到输入行，连按两次回车，两个工具在 41ms 内被判
/// "用户拒绝"——而人根本没表态。空回车必须是 Pending（继续等），不是 Deny。</para>
/// </summary>
public class ApprovalAnswerTests
{
    [Theory]
    [InlineData("y")]
    [InlineData("Y")]
    [InlineData("yes")]
    [InlineData(" 是 ")]
    [InlineData("允许")]
    public void Accepts_common_yes_forms(string input)
    {
        ConsoleApprovalBroker.ParseAnswer(input).Should().Be(ConsoleApprovalBroker.ApprovalAnswer.Approve);
    }

    [Fact]
    public void Option_one_allows_once()
    {
        // 提示里写的是 1/2/3，数字是主路径
        ConsoleApprovalBroker.ParseAnswer("1").Should().Be(ConsoleApprovalBroker.ApprovalAnswer.Approve);
    }

    [Fact]
    public void Option_two_allows_for_the_whole_session()
    {
        ConsoleApprovalBroker.ParseAnswer("2").Should().Be(ConsoleApprovalBroker.ApprovalAnswer.ApproveForSession);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("all")]
    public void Short_forms_of_allow_for_session(string input)
    {
        ConsoleApprovalBroker.ParseAnswer(input).Should().Be(ConsoleApprovalBroker.ApprovalAnswer.ApproveForSession);
    }

    [Fact]
    public void Option_three_is_project_approval()
    {
        // 2026-12-10：3 从"拒绝"改为"本项目都允许"（持久化到 .teststudio/approvals.json），
        // 权限滑梯补第三档：逐次 → 本会话 → 本项目。
        ConsoleApprovalBroker.ParseAnswer("3").Should().Be(ConsoleApprovalBroker.ApprovalAnswer.ApproveForProject);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("prefix")]
    [InlineData("前缀")]
    public void Option_five_is_project_prefix_approval(string input)
    {
        // 2026-12-10：细粒度白名单——本项目只放行某个命令前缀（如 git），
        // 比"整个工具全放行"更安全。
        ConsoleApprovalBroker.ParseAnswer(input).ToString().Should().Be("ApproveForProjectPrefix");
        ConsoleApprovalBroker.IsApproval(input).Should().BeTrue();
    }

    [Theory]
    [InlineData("n")]
    [InlineData("no")]
    [InlineData("拒绝")]
    [InlineData("随便说点什么")]
    public void Anything_else_that_is_not_yes_is_a_denial(string input)
    {
        ConsoleApprovalBroker.ParseAnswer(input).Should().Be(ConsoleApprovalBroker.ApprovalAnswer.Deny);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void Empty_enter_is_pending_not_denied(string input)
    {
        ConsoleApprovalBroker.ParseAnswer(input).Should().Be(ConsoleApprovalBroker.ApprovalAnswer.Pending,
            "空回车只说明人还在看，不能替他做决定");
    }

    /// <summary>
    /// 回归：用户实测输入 "2"，白名单提示打出来了，AskCore 却用旧判据判成拒绝。
    /// 闸门判据必须与 ParseAnswer 同源。
    /// </summary>
    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("a")]
    [InlineData("all")]
    [InlineData("y")]
    [InlineData("允许")]
    public void Every_approve_form_actually_passes_the_gate(string input)
    {
        ConsoleApprovalBroker.IsApproval(input).Should().BeTrue();
    }

    [Theory]
    [InlineData("4")]
    [InlineData("n")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Nothing_else_passes_the_gate(string? input)
    {
        ConsoleApprovalBroker.IsApproval(input).Should().BeFalse();
    }

    [Fact]
    public void End_of_input_is_a_denial_so_nothing_hangs()
    {
        ConsoleApprovalBroker.ParseAnswer(null).Should().Be(ConsoleApprovalBroker.ApprovalAnswer.Deny);
    }
}
