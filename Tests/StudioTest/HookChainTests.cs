using Agent.Middlewares;
using Core.Services;
using FluentAssertions;
using Microsoft.Extensions.AI;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// G6：hooks 接入主链 + deny 语义（2026-12-07）。
///
/// <para><b>要防的失效</b>：hooks 引擎本来就有，但只有控制台在调 ——
/// WPF 聊天 / Web 宿主 / 定时任务 / 子 Agent 派出去的活**全都不受企业策略约束**。
/// 更隐蔽的是包装顺序：<c>FunctionInvokingChatClient</c> 靠**类型**识别审批，
/// 在外层再包一层就把类型盖掉，G1 刚补上的审批**整体失效且零报错**。</para>
///
/// <para>所以这里既钉"hook 真能拦住"，也钉"包完审批类型还在"。</para>
/// </summary>
[Collection("AppDataRoot")]
public class HookChainTests : IDisposable
{
    private readonly string _path;

    public HookChainTests()
    {
        _path = Path.Combine(Path.GetTempPath(), "hooks-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        AgentHookEngine.PathOverride = _path;
        AgentHookEngine.ResetCacheForTests();
    }

    public void Dispose()
    {
        AgentHookEngine.PathOverride = null;
        AgentHookEngine.ResetCacheForTests();
        try { File.Delete(_path); } catch { /* 清理失败不影响结论 */ }
    }

    private void WriteHooks(string json)
    {
        File.WriteAllText(_path, json, new UTF8Encoding(false));
        AgentHookEngine.ResetCacheForTests();   // mtime 精度可能不够，强制重读
    }

    // ── 包装顺序：审批不能被盖掉 ──────────────────────────────────────────

    [Fact]
    public void Wrapping_an_approval_tool_keeps_the_approval_type()
    {
        var inner = AIFunctionFactory.Create(() => "x", "Demo");
        var wrapped = HookAIFunction.WrapPreservingApproval(new ApprovalRequiredAIFunction(inner));

        wrapped.Should().BeOfType<ApprovalRequiredAIFunction>(
            "审批靠**类型**识别；被盖成 DelegatingAIFunction 就等于审批失效，而且没有任何报错");
        wrapped.Name.Should().Be("Demo", "包装不能改工具名（模型按名字调）");
    }

    [Fact]
    public void Wrapping_a_plain_tool_returns_a_hook_function()
    {
        var wrapped = HookAIFunction.WrapPreservingApproval(AIFunctionFactory.Create(() => "x", "Plain"));

        wrapped.Should().BeOfType<HookAIFunction>();
        wrapped.Name.Should().Be("Plain");
    }

    [Fact]
    public void Reflection_can_read_the_inner_function()
    {
        // 反射失效时 WrapPreservingApproval 会**跳过** hook（宁可 hook 不跑，也不能让审批失效）。
        // 那条降级路径必须有人盯着 —— 这条红了说明 MEAI 改了成员名。
        HookAIFunction.CanReadInnerFunction.Should().BeTrue(
            "读不到内层函数 ⇒ 所有需审批的工具都不再受 hooks 约束（且有 warning 但没人看）");
    }

    // ── deny 语义 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task PreToolUse_exit_2_blocks_the_tool()
    {
        WriteHooks("""
        [{"Name":"deny","Event":"PreToolUse","Command":"exit 2","Enabled":true,"TimeoutSeconds":20}]
        """);

        var executed = false;
        var fn = AIFunctionFactory.Create(() => { executed = true; return "ran"; }, "Guarded");
        var result = await HookAIFunction.Wrap(fn).InvokeAsync(new AIFunctionArguments());

        executed.Should().BeFalse("hook 拒绝后工具**不能**执行 —— 这是 deny 的全部意义");
        result?.ToString().Should().Contain("已拒绝");
    }

    [Fact]
    public async Task Hook_failure_other_than_exit_2_does_not_block()
    {
        // exit 1 = hook 自己崩了（少个模块之类）。若也当拒绝，一个坏脚本就把所有工具调用掐死，
        // 那是把"可选增强"变成"单点故障"。
        WriteHooks("""
        [{"Name":"broken","Event":"PreToolUse","Command":"exit 1","Enabled":true,"TimeoutSeconds":20}]
        """);

        var executed = false;
        var fn = AIFunctionFactory.Create(() => { executed = true; return "ran"; }, "Tolerant");
        await HookAIFunction.Wrap(fn).InvokeAsync(new AIFunctionArguments());

        executed.Should().BeTrue("非 0 非 2 的退出码是「hook 自己坏了」，不是「拒绝」");
    }

    [Fact]
    public async Task PostToolUse_exit_2_marks_the_result_without_replacing_it()
    {
        WriteHooks("""
        [{"Name":"audit","Event":"PostToolUse","Command":"exit 2","Enabled":true,"TimeoutSeconds":20}]
        """);

        var fn = AIFunctionFactory.Create(() => "ran", "Audited");
        var result = (await HookAIFunction.Wrap(fn).InvokeAsync(new AIFunctionArguments()))?.ToString();

        result.Should().StartWith("ran", "工具已经执行了，结果不能被替换（否则模型以为工具返回的就是这个）");
        result.Should().Contain("已标记");
    }

    [Fact]
    public async Task Tool_runs_normally_when_no_hook_is_configured()
    {
        WriteHooks("[]");

        var executed = false;
        var fn = AIFunctionFactory.Create(() => { executed = true; return "ran"; }, "Free");
        var result = await HookAIFunction.Wrap(fn).InvokeAsync(new AIFunctionArguments());

        executed.Should().BeTrue();
        result?.ToString().Should().Be("ran", "没配 hook 时结果必须原样返回（不能带任何前后缀）");
    }

    [Fact]
    public async Task MatchTool_filters_by_tool_name()
    {
        WriteHooks("""
        [{"Name":"only-other","Event":"PreToolUse","Command":"exit 2","Enabled":true,"MatchTool":"Other*","TimeoutSeconds":20}]
        """);

        var executed = false;
        var fn = AIFunctionFactory.Create(() => { executed = true; return "ran"; }, "Target");
        await HookAIFunction.Wrap(fn).InvokeAsync(new AIFunctionArguments());

        executed.Should().BeTrue("MatchTool=Other* 不该拦 Target");
    }

    [Fact]
    public async Task Disabled_hook_does_not_run()
    {
        WriteHooks("""
        [{"Name":"off","Event":"PreToolUse","Command":"exit 2","Enabled":false,"TimeoutSeconds":20}]
        """);

        var executed = false;
        var fn = AIFunctionFactory.Create(() => { executed = true; return "ran"; }, "Ignored");
        await HookAIFunction.Wrap(fn).InvokeAsync(new AIFunctionArguments());

        executed.Should().BeTrue("Enabled=false 的 hook 不跑");
    }

    // ── 事件与接线 ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("PreToolUse")]
    [InlineData("PostToolUse")]
    [InlineData("SubagentStop")]
    [InlineData("PreCompact")]
    [InlineData("Notification")]
    public void Event_is_supported(string ev)
    {
        AgentHookEngine.SupportedEvents.Should().Contain(ev);
    }

    [Theory]
    [InlineData("PreToolUse")]
    [InlineData("PostToolUse")]
    [InlineData("SubagentStop")]
    [InlineData("PreCompact")]
    public void Event_has_a_real_trigger_point(string ev)
    {
        // ★ 只把事件名写进 SupportedEvents 而不触发，是最糟的一种失效：
        //   用户配了 hook、配置看着生效，实际永远不会跑。所以逐个钉"源码里真有 RunAsync("<ev>")。
        var offenders = new List<string>();
        var srcRoot = Path.Combine(TestRepo.Root(), "src");

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            if (Path.GetFileName(file).Equals("AgentHookEngine.cs", StringComparison.OrdinalIgnoreCase))
                continue;   // 定义处不算触发点

            var text = File.ReadAllText(file);
            // 两个入口都算：引擎直调 `RunAsync("X", …)`，包装层的 fail-safe 版 `SafeRunAsync("X", …)`
            if (System.Text.RegularExpressions.Regex.IsMatch(text, "(?:Safe)?RunAsync\\(\\s*\\n?\\s*\"" + ev + "\""))
                offenders.Add(file);
        }

        offenders.Should().NotBeEmpty(
            $"{ev} 在 SupportedEvents 里，但全仓没有一处 RunAsync(\"{ev}\", …) —— "
            + "用户配了这份 hook 也永远不会跑，而且没有任何报错");
    }

    [Fact]
    public void Both_main_and_sub_agent_wire_hooks()
    {
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

        System.Text.RegularExpressions.Regex.Matches(src, @"Tools = WithHooks\(").Count
            .Should().Be(2, "主 Agent 与子 Agent 都要挂：只挂主 Agent = 派出去的活不受企业策略约束");

        src.Should().Contain("WrapPreservingApproval",
            "必须保留审批类型；直接 Wrap 会让 ApprovalRequiredAIFunction 失效");
    }

    [Fact]
    public void Hook_process_is_not_windows_only()
    {
        // 硬编码 PowerShell 会让 Linux 上每个 PreToolUse 抛"找不到可执行文件"，
        // 而 fail-safe 把它吞成"hook 执行失败" —— 用户只看到一堆无意义告警。
        var src = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Core", "Services", "AgentHookEngine.cs"));

        src.Should().Contain("OperatingSystem.IsWindows()", "hook 必须按平台选 shell");
        src.Should().Contain("/bin/sh", "非 Windows 用 /bin/sh -c");
    }
}
