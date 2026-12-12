using System.Diagnostics;
using System.IO;
using Agent.Tools;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 需求锁定卡落盘 + 硬闸（2026-12-11）。守的是 grill-me 融合方案里最后两条诚实边界：
/// ① 锁定卡必须落盘并能跨会话恢复（不能只活在内存里）；
/// ② 可选的 PreToolUse 硬闸真的会因为"没有卡片"阻断、因为"有卡片"放行。
///
/// <para>与 <c>GrillModeTests</c> 同 collection：两者都动静态 <see cref="GrillMode"/> 状态，
/// 并行会互相 <c>ResetAll</c> 掉对方的会话。</para>
/// </summary>
[Collection("GrillModeState")]
public class GrillLockCardTests : IDisposable
{
    private readonly string _root;
    private readonly string? _originalRoot;

    public GrillLockCardTests()
    {
        _originalRoot = DataRoot.Override;
        _root = Path.Combine(Path.GetTempPath(), "ts-grill-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        DataRoot.Override = _root;
        GrillMode.ResetAll();
    }

    public void Dispose()
    {
        DataRoot.Override = _originalRoot;
        GrillMode.ResetAll();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── 落盘 ───────────────────────────────────────────────────────────────

    [Fact]
    public void Write_persists_card_under_dataroot_with_parseable_meta()
    {
        var s = Locked("sess-write", "加个登录页");
        var path = GrillLockCard.Write(s, "sess-write");

        path.Should().NotBeNull();
        File.Exists(path!).Should().BeTrue();
        Path.GetFileName(path!).Should().StartWith(GrillLockCard.FilePrefix);
        DataRoot.IsUnder(path!).Should().BeTrue("锁定卡必须落在数据根内，否则迁移/备份会漏掉");

        var info = GrillLockCard.Parse(path!);
        info.Should().NotBeNull();
        info!.State.Should().Be("LOCKED");
        info.SessionId.Should().Be("sess-write");
        info.Topic.Should().Be("加个登录页");
        info.Slots.Should().HaveCount(6).And.ContainKey("S3");
        info.Accepted.Should().BeTrue();

        var text = File.ReadAllText(path!);
        text.Should().Contain("需求锁定卡");
        text.Should().Contain("S1 目标");
        text.Should().Contain("<!-- grill-meta ");
    }

    [Fact]
    public void Write_skips_grilling_and_q0()
    {
        var grilling = GrillMode.Start("sess-g", "还在问");
        GrillLockCard.Write(grilling, "sess-g").Should().BeNull("质询中没有结论可落");

        var q0 = GrillMode.Start("sess-q0", "查一下有哪些工具");
        q0.Tier = GrillMode.Tier.Q0Info;
        q0.State = GrillMode.LockState.Locked;
        GrillLockCard.Write(q0, "sess-q0").Should().BeNull(
            "Q0 是纯问答：给它发一张「已锁定」凭据等于让硬闸对一次问答放行源码写入");
    }

    [Fact]
    public void Degraded_card_records_assumptions_and_is_accepted()
    {
        var s = GrillMode.Start("sess-deg", "加个导出");
        s.Tier = GrillMode.Tier.Q2Complex;
        s.Assumptions.Add("S3 验收【未确认】：默认单测全绿；误判后果=不含性能验证");
        s.State = GrillMode.LockState.Degraded;

        var path = GrillLockCard.Write(s, "sess-deg");
        var info = GrillLockCard.Parse(path!);

        info!.State.Should().Be("已降级");
        info.Assumptions.Should().ContainSingle().Which.Should().Contain("误判后果");
        info.Accepted.Should().BeTrue("显式降级也是「已完成门控」，只是带假设清单");
    }

    [Fact]
    public void Blocked_card_is_not_accepted()
    {
        var s = GrillMode.Start("sess-block", "改数据库迁移");
        s.Tier = GrillMode.Tier.Q3Critical;
        s.BlockReason = "缺少回滚方案";
        s.State = GrillMode.LockState.Blocked;

        var info = GrillLockCard.Parse(GrillLockCard.Write(s, "sess-block")!);
        info!.State.Should().Be("阻塞");
        info.Accepted.Should().BeFalse("阻塞 = 明确不许开工，不能当放行凭据");
    }

    // ── 查找 / 恢复 ────────────────────────────────────────────────────────

    [Fact]
    public void FindLatest_prefers_same_session_over_newer_card()
    {
        var older = Locked("sess-A", "任务 A");
        var newer = Locked("sess-B", "任务 B");
        var now = DateTime.Now;

        GrillLockCard.Write(older, "sess-A", now.AddMinutes(-10));
        GrillLockCard.Write(newer, "sess-B", now);

        GrillLockCard.FindLatest("sess-A")!.SessionId.Should().Be("sess-A",
            "同会话的卡是用户刚确认过的那张，必须优先于别的会话");
        GrillLockCard.FindLatest(null)!.SessionId.Should().Be("sess-B",
            "没指定会话时取最新的一张");
    }

    [Fact]
    public void Restore_brings_back_slots_state_and_assumptions()
    {
        var s = Locked("sess-restore", "恢复测试");
        GrillLockCard.Write(s, "sess-restore");

        GrillMode.ResetAll();                    // 模拟进程重启：内存全丢
        GrillMode.Get("sess-restore").Should().BeNull();

        var restored = GrillMode.Restore("sess-restore");
        restored.Should().NotBeNull();
        restored!.State.Should().Be(GrillMode.LockState.Locked);
        restored.Tier.Should().Be(GrillMode.Tier.Q2Complex);
        restored.Topic.Should().Be("恢复测试");
        restored.SlotValues.Should().HaveCount(6);
        restored.SlotValues["S3"].Should().Contain("npm test");
        restored.CardPath.Should().NotBeNullOrEmpty();
        GrillMode.Get("sess-restore").Should().NotBeNull("恢复后要装回内存槽");
    }

    [Fact]
    public void Restore_does_not_cross_sessions()
    {
        GrillLockCard.Write(Locked("sess-other", "别人的任务"), "sess-other");
        GrillMode.Restore("sess-mine").Should().BeNull("A 的槽位不能串到 B");
    }

    // ── 空洞值（防"伪锁定"）───────────────────────────────────────────────

    [Fact]
    public void CanLock_rejects_hollow_values()
    {
        var s = GrillMode.Start("sess-hollow", "空壳需求");
        s.Tier = GrillMode.Tier.Q2Complex;

        GrillMode.SetSlot(s, "S1", "做一个导出功能").Should().BeTrue();
        GrillMode.SetSlot(s, "S2", "都行").Should().BeFalse("「都行」不算边界");
        GrillMode.SetSlot(s, "S3", "TBD").Should().BeFalse();
        GrillMode.SetSlot(s, "S4", "你决定").Should().BeFalse();

        GrillMode.MissingSlots(s).Should().Contain(["S2", "S3", "S4", "S5", "S6"]);
        GrillMode.CanLock(s).Should().BeFalse();

        // 填过又被改成空洞值：必须清掉，不留假锁定
        GrillMode.SetSlot(s, "S1", "待定");
        s.LockedSlots.Should().NotContain("S1");
    }

    [Fact]
    public void Explicit_none_is_a_valid_slot_value()
    {
        var s = GrillMode.Start("sess-none", "无数据影响的任务");
        GrillMode.SetSlot(s, "S5", "无").Should().BeTrue("S5/S6 的显式「无」是确认过的结论，不是空洞");
        GrillMode.SetSlot(s, "S6", "无").Should().BeTrue();
        GrillMode.MissingSlots(s).Should().NotContain(["S5", "S6"]);
    }

    // ── 豁免标记 ───────────────────────────────────────────────────────────

    [Fact]
    public void Bypass_marker_roundtrip()
    {
        GrillLockCard.HasBypass().Should().BeFalse();
        var path = GrillLockCard.WriteBypass("用户说：这次别问了，直接改");
        path.Should().NotBeNull();
        GrillLockCard.HasBypass().Should().BeTrue();
        File.ReadAllText(path!).Should().Contain("用户说：这次别问了，直接改");
    }

    // ── 工具入口 ───────────────────────────────────────────────────────────

    [Fact]
    public void Tool_refuses_locked_with_missing_slots_then_writes_card()
    {
        var sid = "sess-tool";
        var s = GrillMode.Start(sid, "重构登录");
        s.Tier = GrillMode.Tier.Q2Complex;
        s.MaxRounds = 3;
        var tools = new GrillTools(() => sid);

        var refused = tools.GrillLock("LOCKED", goal: "交付新登录页");
        refused.Should().StartWith("✗").And.Contain("S2", "缺槽位必须点名，模型才知道去补问");
        CardCount().Should().Be(0, "被拒时不许落盘（否则等于伪造门控）");

        var ok = tools.GrillLock("LOCKED",
            goal: "交付新登录页，成功判据是 3 条用例通过",
            boundary: "In：登录/登出；Out：第三方 OAuth",
            acceptance: "npm test 全绿 + 首页无控制台报错",
            constraints: "沿用现有 WPF 风格，不引新包",
            dataState: "无",
            risks: "无");
        ok.Should().StartWith("✓");
        CardCount().Should().Be(1);

        GrillMode.Get(sid)!.State.Should().Be(GrillMode.LockState.Locked);
    }

    [Fact]
    public void Tool_refuses_q3_degradation()
    {
        var sid = "sess-q3";
        var s = GrillMode.Start(sid, "改生产数据库表结构");
        s.Tier = GrillMode.Tier.Q3Critical;
        var tools = new GrillTools(() => sid);

        var result = tools.GrillLock("degraded", assumptions: "默认先备份再改");
        result.Should().StartWith("✗").And.Contain("Q3");
        CardCount().Should().Be(0);

        var blocked = tools.GrillLock("blocked", note: "缺回滚方案与停机窗口");
        blocked.Should().StartWith("✓");
        CardCount().Should().Be(1);
    }

    // ── 硬闸脚本（真跑一遍，不信"写了就生效"）──────────────────────────────

    [Fact]
    public void Gate_script_blocks_without_card_and_passes_with_card()
    {
        var script = FindGateScript();
        if (script is null) Assert.Skip("找不到 tools/grill-gate/grill_gate.py（测试工作目录不在仓库内）");

        var python = FindPython();
        if (python is null) Assert.Skip("本机没有 python，跳过硬闸脚本端到端（脚本自身 --selftest 仍可手跑）");

        var srcDir = Path.Combine(_root, "src");
        Directory.CreateDirectory(srcDir);
        var target = Path.Combine(srcDir, "Foo.cs");

        // ① 没有卡片 → exit 2
        RunGate(python!, script!, target).Should().Be(2, "没有锁定卡时核心目录源码写入必须被阻断");

        // ② 落一张 LOCKED 卡 → exit 0
        GrillLockCard.Write(Locked("sess-gate", "改 Foo"), "sess-gate");
        RunGate(python!, script!, target).Should().Be(0, "有 LOCKED 卡时必须放行");

        // ③ 非核心目录 → 放行（Trivial Fix 通道）
        var docsDir = Path.Combine(_root, "docs");
        Directory.CreateDirectory(docsDir);
        RunGate(python!, script!, Path.Combine(docsDir, "a.md")).Should().Be(0);
    }

    [Fact]
    public void Gate_script_selftest_passes()
    {
        var script = FindGateScript();
        if (script is null) Assert.Skip("找不到 grill_gate.py");
        var python = FindPython();
        if (python is null) Assert.Skip("本机没有 python");

        var (exit, output) = RunProcess(python!, [script!, "--selftest"]);
        exit.Should().Be(0, "脚本自检必须全绿：\n" + output);
        output.Should().Contain("ALL PASS");
    }

    /// <summary>
    /// 走**真的 hook 引擎**（不是直接起 python）：hooks.json → PowerShell -EncodedCommand →
    /// 脚本 exit 2 → <c>Blocked</c> + <c>DenyReason</c>。
    ///
    /// <para>为什么要这一段：G6 的坑就是"规则写了、配置对了、却因为 <c>-Command 'exit 2'</c>
    /// 的引号解析从来没生效"。只测脚本本身等于把那个坑挡在测试之外 ——
    /// 引号/编码/环境变量传递任何一环断掉，用户看到的是"规则形同虚设"。</para>
    /// </summary>
    [Fact]
    public async Task Engine_runs_gate_hook_end_to_end()
    {
        var script = FindGateScript();
        if (script is null) Assert.Skip("找不到 grill_gate.py");
        var python = FindPython();
        if (python is null) Assert.Skip("本机没有 python");

        var hooksFile = Path.Combine(_root, "agent-hooks.json");

        var originalPath = AgentHookEngine.PathOverride;
        var originalGate = Environment.GetEnvironmentVariable("GRILL_GATE");
        var originalRoot = Environment.GetEnvironmentVariable("GRILL_GATE_ROOT");
        try
        {
            // 用 --install 生成 hooks.json：同时验证"安装器写的命令文本"能被引擎执行。
            // （手写命令会漏掉 PowerShell 的调用符 `&`，那正是这条测试要防的坑。）
            Environment.SetEnvironmentVariable("GRILL_GATE_ROOT", _root);
            var (installExit, installOut) = RunProcess(python!, [script!, "--install"]);
            installExit.Should().Be(0, "安装器必须成功：\n" + installOut);
            File.Exists(hooksFile).Should().BeTrue("--install 必须写到 {数据根}/agent-hooks.json");

            AgentHookEngine.PathOverride = hooksFile;
            AgentHookEngine.ResetCacheForTests();
            Environment.SetEnvironmentVariable("GRILL_GATE", "1");

            var srcDir = Path.Combine(_root, "src");
            Directory.CreateDirectory(srcDir);
            var target = Path.Combine(srcDir, "Bar.cs");
            var ctx = "{\"path\":" + System.Text.Json.JsonSerializer.Serialize(target) + "}";

            var engine = new AgentHookEngine();
            var blocked = await engine.RunAsync("PreToolUse", ctx, "CreateFile");
            blocked.Should().ContainSingle();
            blocked[0].Blocked.Should().BeTrue(
                $"没有锁定卡时，真的 hook 链路必须拦住（Ok={blocked[0].Ok}, Output={blocked[0].Output}）");
            blocked[0].DenyReason.Should().Contain("GRILL-GATE");

            // 落一张 LOCKED 卡 → 同一链路放行
            GrillLockCard.Write(Locked("sess-chain", "改 Bar"), "sess-chain");
            var allowed = await engine.RunAsync("PreToolUse", ctx, "CreateFile");
            allowed.Should().ContainSingle();
            allowed[0].Blocked.Should().BeFalse(
                $"有 LOCKED 卡时必须放行（Ok={allowed[0].Ok}, Output={allowed[0].Output}）");
        }
        finally
        {
            AgentHookEngine.PathOverride = originalPath;
            AgentHookEngine.ResetCacheForTests();
            Environment.SetEnvironmentVariable("GRILL_GATE", originalGate);
            Environment.SetEnvironmentVariable("GRILL_GATE_ROOT", originalRoot);
        }
    }

    // ── 辅助 ───────────────────────────────────────────────────────────────

    private int CardCount()
    {
        var dir = GrillLockCard.RootDir;
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, GrillLockCard.FilePrefix + "*.md", SearchOption.AllDirectories).Length
            : 0;
    }

    private static GrillMode.Session Locked(string sessionId, string topic)
    {
        var s = GrillMode.Start(sessionId, topic);
        s.Tier = GrillMode.Tier.Q2Complex;
        s.MaxRounds = 3;
        GrillMode.SetSlot(s, "S1", "交付一个能跑的功能，成功判据是测试通过");
        GrillMode.SetSlot(s, "S2", "In：核心路径；Out：历史数据迁移");
        GrillMode.SetSlot(s, "S3", "npm test 全绿 + 页面无报错");
        GrillMode.SetSlot(s, "S4", "沿用现有技术栈，不引新依赖");
        GrillMode.SetSlot(s, "S5", "无");
        GrillMode.SetSlot(s, "S6", "无");
        s.State = GrillMode.LockState.Locked;
        return s;
    }

    /// <summary>从测试输出目录往上找仓库根的硬闸脚本。</summary>
    private static string? FindGateScript()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "grill-gate", "grill_gate.py");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? FindPython()
    {
        foreach (var name in new[] { "python", "python3", "py" })
        {
            try
            {
                var (exit, _) = RunProcess(name, ["--version"], timeoutMs: 10_000);
                if (exit == 0) return name;
            }
            catch { /* 找不到就试下一个 */ }
        }
        return null;
    }

    private int RunGate(string python, string script, string targetPath)
    {
        var psi = new ProcessStartInfo(python)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        psi.ArgumentList.Add(script);
        psi.Environment["GRILL_GATE"] = "1";
        psi.Environment["GRILL_GATE_ROOT"] = _root;
        psi.Environment["HOOK_TOOL"] = "CreateFile";
        psi.Environment["HOOK_CONTEXT"] = "{\"path\":" + System.Text.Json.JsonSerializer.Serialize(targetPath) + "}";

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000).Should().BeTrue("hook 不能在 30 秒内不返回");
        _ = stdout;
        _ = stderr;
        return proc.ExitCode;
    }

    private static (int Exit, string Output) RunProcess(string file, string[] args, int timeoutMs = 30_000)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 " + file);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "超时");
        }
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult());
    }
}
