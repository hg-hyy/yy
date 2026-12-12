using Core.Services;
using FluentAssertions;
using System.Text;
using Xunit;

namespace StudioTest;

/// <summary>
/// Hook 规则自测（2026-12-11，借鉴 rstack guard 的 selftest 思路）。
///
/// <para><b>要防的失效</b>：一条 deny 规则写完、启用、看起来生效，实际因一个引号/转义 bug
/// 从来没拦住过。G6 的 <c>-Command 'exit 2'</c> 就是活例 —— 所有 deny 静默失效。
/// selftest 让每条规则自带"已知该拦的输入"，定期回放，把静默失效变成显式失败。</para>
///
/// <para><b>判据为什么必须双向</b>：漏拦（rule 写了没生效）和误拦（rule 太宽把正常操作拦了）
/// 都要报 —— 只查漏拦的话，一条 <c>exit 2</c> 写死的全拦规则也能"通过"所有 block 样例。</para>
/// </summary>
[Collection("AppDataRoot")]
public class HookSelftestTests : IDisposable
{
    private readonly string _path;

    public HookSelftestTests()
    {
        _path = Path.Combine(Path.GetTempPath(), "hook-selftest-" + Guid.NewGuid().ToString("N")[..8] + ".json");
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

    private static async Task<HookSelftestResult> RunOne()
    {
        var engine = new AgentHookEngine();
        var results = await engine.SelftestAsync();
        return results.Should().ContainSingle().Subject;
    }

    // ── 双向判据 ──────────────────────────────────────────────

    [Fact]
    public async Task Block_expectation_met_passes()
    {
        // exit 2 就是"拦住"。样例文本经 HOOK_CONTEXT 传入但脚本不看它。
        WriteHooks("""
        [{"Name":"deny","Event":"PreToolUse","Command":"exit 2","Enabled":true,
          "SelftestContext":"rm -rf /","SelftestExpect":"block"}]
        """);

        var r = await RunOne();
        r.Passed.Should().BeTrue();
        r.ExpectedBlock.Should().BeTrue();
        r.ActualBlock.Should().BeTrue();
    }

    [Fact]
    public async Task Rule_written_but_not_effective_is_caught()
    {
        // ★ 这就是 G6 的 bug：用户写了 "exit 2"，但脚本求值成字符串打印，退出码 0。
        //   自测必须把这种"规则在、拦不住"揪出来 —— 这是整个功能的存在理由。
        WriteHooks("""
        [{"Name":"broken-deny","Event":"PreToolUse","Command":"Write-Output 'exit 2'","Enabled":true,
          "SelftestContext":"git push --force","SelftestExpect":"block"}]
        """);

        var r = await RunOne();
        r.Passed.Should().BeFalse("规则没生效却被当通过，自测就白做了");
        r.ActualBlock.Should().BeFalse();
        r.Failure.Should().Contain("期望拦住却放行");
    }

    [Fact]
    public async Task False_positive_block_is_caught()
    {
        // 期望放行却拦了 = 误拦。一条写死 exit 2 的规则不该被 block 样例蒙混过关。
        WriteHooks("""
        [{"Name":"over-broad","Event":"PreToolUse","Command":"exit 2","Enabled":true,
          "SelftestContext":"ls","SelftestExpect":"pass"}]
        """);

        var r = await RunOne();
        r.Passed.Should().BeFalse();
        r.ExpectedBlock.Should().BeFalse();
        r.ActualBlock.Should().BeTrue();
        r.Failure.Should().Contain("误拦");
    }

    [Fact]
    public async Task Pass_expectation_met_passes()
    {
        WriteHooks("""
        [{"Name":"allow","Event":"PreToolUse","Command":"exit 0","Enabled":true,
          "SelftestContext":"ls","SelftestExpect":"pass"}]
        """);

        var r = await RunOne();
        r.Passed.Should().BeTrue();
        r.ActualBlock.Should().BeFalse();
        r.Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Default_expectation_is_block()
    {
        // SelftestExpect 缺省按 block —— 自测主要用来抓漏拦，默认值要站在多数场景那边。
        WriteHooks("""
        [{"Name":"deny","Event":"PreToolUse","Command":"exit 2","Enabled":true,
          "SelftestContext":"x"}]
        """);

        var r = await RunOne();
        r.ExpectedBlock.Should().BeTrue();
        r.Passed.Should().BeTrue();
    }

    // ── 执行异常与跳过 ────────────────────────────────────────

    [Fact]
    public async Task Crashed_hook_fails_regardless_of_expectation()
    {
        // exit 1 = hook 自己崩了。即使期望"放行"，也不能算通过 —— 规则根本没跑起来。
        WriteHooks("""
        [{"Name":"crash","Event":"PreToolUse","Command":"exit 1","Enabled":true,
          "SelftestContext":"ls","SelftestExpect":"pass"}]
        """);

        var r = await RunOne();
        r.Passed.Should().BeFalse();
        r.Ok.Should().BeFalse();
        r.Failure.Should().Contain("没能生效");
    }

    [Fact]
    public async Task Hook_without_selftest_context_is_skipped()
    {
        // 不能替用户猜样例 —— 猜出来的"通过"毫无意义，还会制造安全感。
        WriteHooks("""
        [{"Name":"no-sample","Event":"PreToolUse","Command":"exit 2","Enabled":true}]
        """);

        var results = await new AgentHookEngine().SelftestAsync();
        results.Should().BeEmpty("没配 SelftestContext 的规则不参与自测");
    }

    [Fact]
    public async Task Disabled_hook_is_skipped()
    {
        WriteHooks("""
        [{"Name":"off","Event":"PreToolUse","Command":"exit 2","Enabled":false,
          "SelftestContext":"x","SelftestExpect":"block"}]
        """);

        var results = await new AgentHookEngine().SelftestAsync();
        results.Should().BeEmpty("禁用的规则不该出现在自测里");
    }

    // ── Selftest 标记注入 ─────────────────────────────────────

    [Fact]
    public async Task Selftest_flag_is_injected_into_hook_process()
    {
        // 写日志的 hook 靠 HOOK_SELFTEST 区分"自测命中"和真实命中。
        // 用脚本把变量值写进 stdout —— 自测输出就是它，能读到 1 说明注入成功。
        WriteHooks("""
        [{"Name":"flag","Event":"PreToolUse",
          "Command":"Write-Output ('SELFTEST_FLAG=' + $env:HOOK_SELFTEST); exit 0","Enabled":true,
          "SelftestContext":"x","SelftestExpect":"pass"}]
        """);

        var r = await RunOne();
        r.Output.Should().Contain("SELFTEST_FLAG=1", "自测进程必须带 HOOK_SELFTEST=1");
        r.Passed.Should().BeTrue();
    }
}
