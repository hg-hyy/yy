using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 每轮用量播报（2026-12-04，调研报告 ④）。
///
/// <para><b>验什么</b>：这条消息是要发给模型的 —— 没有用量时不能发（空行会白占 token），
/// 有用量时必须带 <c>[harness]</c> 前缀（与 system 提示区分开，模型才不会当用户指令）。
/// 数字要压缩成 k 单位：一轮对话几百 token，原样输出会让这行本身变成噪音。</para>
/// </summary>
public class MeterStatusTests
{
    [Fact]
    public void StatusLine_Empty_WithoutScope()
    {
        // 没有 Begin 作用域（如内部一次性调用）时不播报
        TokenMeter.StatusLine().Should().BeEmpty();
    }

    [Fact]
    public void StatusLine_ContainsHarnessTag_AndCompactNumbers()
    {
        using var scope = TokenMeter.Begin((_, _) => { }, reuseIfPresent: true);

        TokenMeter.Add(1234, 567, "test-model", "Chat");
        var line = TokenMeter.StatusLine();

        line.Should().StartWith("[harness]", "必须与用户消息区分，否则模型会把它当成指令");
        line.Should().Contain("1.2k", "数字要压缩，否则这行本身成了噪音");
        line.Should().Contain("第 1 次调用");
    }

    [Fact]
    public void StatusLine_GrowsWithUsage()
    {
        using var scope = TokenMeter.Begin((_, _) => { }, reuseIfPresent: true);

        TokenMeter.Add(100, 10, "m", "Chat");
        int first = TokenMeter.StatusLine().Length;

        TokenMeter.Add(9000, 800, "m", "Chat");
        var line = TokenMeter.StatusLine();

        line.Should().Contain("第 2 次调用");
        line.Length.Should().BeGreaterThan(0).And.BeGreaterThanOrEqualTo(first);
    }
}
