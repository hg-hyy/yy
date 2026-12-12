using System;
using System.IO;
using AgentHost.Tui;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 真·常驻底栏（2026-12-10）。
///
/// <para><b>为什么大部分是源码断言</b>：常驻效果依赖 pinned（把滚动区域限制到倒数第二行、
/// 状态行固定在最底），而那需要真实终端尺寸；测试注入的 <c>TuiStatus</c> 一律走
/// <c>\r</c> 覆写路径，那种环境下**本来就不该画空闲底栏**（没有独立行，画了会粘住后续输出）。
/// 所以这里测两件能测的：① 非 pinned 下不画空闲文本（防粘连回归）；
/// ② 状态机的接线（BeginTurn 重置、EndTurn 分叉、provider 异常不崩）。</para>
/// </summary>
public class TuiStatusIdleBarTests
{
    private static string StatusSource()
        => File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "AgentHost", "Tui", "TuiStatus.cs"));

    [Fact]
    public void Idle_footer_is_only_drawn_when_pinned()
    {
        var output = new StringWriter();
        using var status = new TuiStatus(output, interactive: true);

        // 注入路径 = 非 pinned。设了 provider 也不该产生任何输出：
        // 没有独立底行，画出来会被下一条输出粘住（实测 `yzs · test · 上下文 15,578› 再见。`）。
        status.SetIdleProvider(() => "yzs · test · 上下文 1,234");
        output.ToString().Should().BeEmpty("非 pinned 下不能画空闲底栏");

        var src = StatusSource();
        src.Should().Contain("if (!_pinned) return;", "空闲底栏必须 pinned 门控（否则会粘住后续输出）");
        src.Should().Contain("_idleText is not null", "空闲分支按 provider 是否存在切换");
    }

    [Fact]
    public void Turn_still_draws_spinner_and_clears_on_end()
    {
        var output = new StringWriter();
        using var status = new TuiStatus(output, interactive: true);

        status.BeginTurn();
        status.Resume();                       // 触发一次绘制（平时由 120ms 定时器驱动）
        output.ToString().Should().Contain("思考中", "回合中要显示阶段");

        var before = output.ToString().Length;
        status.EndTurn();
        var delta = output.ToString()[before..];
        delta.Should().NotContain("思考中", "收尾要清掉转圈那一行");
    }

    [Fact]
    public void BeginTurn_resets_clock_and_tool_count()
    {
        var output = new StringWriter();
        using var status = new TuiStatus(output, interactive: true);

        status.ToolStarted("a", "run_shell");
        status.ToolStarted("b", "read_file");
        status.ToolCount.Should().Be(2);

        // 实例从"每回合一个"变成"整个会话一个"之后，不重置就会出现
        // "第二轮显示上一轮的工具数 / 从开会话到现在的累计秒数"。
        status.BeginTurn();
        status.ToolCount.Should().Be(0, "每回合必须清零工具计数");
    }

    [Fact]
    public void Broken_idle_provider_does_not_crash_the_bar()
    {
        var output = new StringWriter();
        using var status = new TuiStatus(output, interactive: true);

        // provider 每 120ms 被调一次，它抛异常会把整个 TUI 带走 —— 必须吞掉
        status.SetIdleProvider(() => throw new InvalidOperationException("boom"));
        status.EndTurn();   // 再触发一次绘制

        output.ToString().Should().NotContain("boom");
    }

    [Fact]
    public void EndTurn_keeps_the_bar_in_pinned_mode_and_clears_it_otherwise()
    {
        var src = StatusSource();

        // pinned：留下（这才是"常驻"）
        src.Should().Contain("if (_pinned) DrawLine();", "pinned 下要留下底栏");
        // 覆写路径：清掉（否则粘住 "· 9.0s" / 折叠提示）
        src.Should().Contain("else ClearLine();", "覆写路径下要清掉");
    }

    [Fact]
    public void Idle_bar_never_prints_a_percentage_of_context()
    {
        // 2026-12-10 的教训：LastPromptTokens 含 system+tools，与只算历史的压缩触发点
        // 不同口径，相除会得到 15,578/6,000 = 100% 这种假警报。底栏只报绝对值。
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "AgentHost", "Tui", "TuiRunner.cs"));

        src.Should().Contain("BuildIdleBar", "空闲底栏要有独立实现");
        src.Should().Contain("上下文 {tokens:N0}", "只报绝对值");
        src.Should().NotContain("promptTokens * 100.0 / contextTrigger");
    }

    [Fact]
    public void Bar_instance_lives_for_the_whole_session()
    {
        // 会话级实例：放在 while 外。每回合 new 一个的话，Dispose 会恢复滚动区域，
        // 底栏随之消失 —— 这正是它以前"只在跑的时候存在"的原因。
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "AgentHost", "Tui", "TuiRunner.cs"));

        src.Should().Contain("using var bar = new TuiStatus();", "底栏实例要在会话级");
        src.Should().Contain("bar.SetIdleProvider(", "空闲内容由会话级实例提供");
        src.Should().Contain("bar.BeginTurn()", "回合开始要切形态");
        src.Should().Contain("bar.EndTurn()", "回合结束要切回空闲（不是 Dispose）");
        src.Should().NotContain("using var status = new TuiStatus();", "每回合新建实例会让底栏消失");
    }
}
