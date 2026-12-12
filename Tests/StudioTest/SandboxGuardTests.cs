using System;
using System.IO;
using Agent.Sandbox;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// G2：沙箱的**写预检**（2026-12-07）。
///
/// <para><b>复核时更正了两点</b>：</para>
/// <list type="number">
///   <item>`run_shell` 的 Job Object 收容**早就接上了**（`BuiltinTools.ExecuteProcessAsync`
///     里 `TryAttachSandbox` + fail-closed），不是缺口；</item>
///   <item>`AllowsWrite` 确实零消费方，而且 <c>EffectiveRoots</c> 漏了**数据根**
///     ——直接接上会把所有正常写盘判成越界（症状是"AI 突然写不了文件"）。</item>
/// </list>
///
/// <para>所以这一组钉的是：数据根在可写范围内、越界被拒、路径穿越被规范化后拒绝。</para>
/// </summary>
public class SandboxGuardTests
{
    private static SandboxPolicy WorkspaceWrite => new()
    {
        Mode = SandboxMode.WorkspaceWrite,
        Enforce = true,
        FailClosed = true,
    };

    [Fact]
    public void Data_root_is_writable()
    {
        var inside = Path.Combine(Core.Services.DataRoot.Resolve(), "Workspaces", "ws", "产品", "v1", "a.md");

        WorkspaceWrite.AllowsWrite(inside).Should().BeTrue(
            "本产品的工作区在 <数据根>/Workspaces 下，漏了数据根 ⇒ 正常写盘全被拒（G2 的隐藏坑）");
    }

    [Fact]
    public void Outside_paths_are_rejected()
    {
        WorkspaceWrite.AllowsWrite(@"C:\Windows\System32\evil.dll").Should().BeFalse();
        WorkspaceWrite.AllowsWrite(@"D:\other\place\x.txt").Should().BeFalse();
    }

    [Fact]
    public void Path_traversal_is_normalized_before_judging()
    {
        var escaped = Path.Combine(Core.Services.DataRoot.Resolve(), "a", "..", "..", "..", "evil.txt");

        WorkspaceWrite.AllowsWrite(escaped).Should().BeFalse(
            "create_file 的 path 支持 `分类/文件名`，`../../..` 能跳出数据根——必须先规范化再判");
    }

    [Fact]
    public void Guard_returns_actionable_refusal()
    {
        var message = SandboxGuard.CheckWrite(@"C:\Windows\System32\evil.dll", "CreateFile", WorkspaceWrite);

        message.Should().NotBeNull();
        message.Should().Contain("拒绝写入");
        message.Should().Contain("可写范围", "必须告诉模型能写哪，否则它只会换个路径再试");
        message.Should().Contain("sandbox.txt", "要给出放开方式，不然用户只能猜");
    }

    [Fact]
    public void Guard_allows_inside_and_respects_switches()
    {
        var inside = Path.Combine(Core.Services.DataRoot.Resolve(), "Workspaces", "x.md");
        SandboxGuard.CheckWrite(inside, "CreateFile", WorkspaceWrite).Should().BeNull();

        // 观测模式：只记策略不拦
        SandboxGuard.CheckWrite(@"C:\Windows\x.dll", "CreateFile",
            WorkspaceWrite with { Enforce = false }).Should().BeNull();

        // 全权档：不限制
        SandboxGuard.CheckWrite(@"C:\Windows\x.dll", "CreateFile",
            WorkspaceWrite with { Mode = SandboxMode.DangerFullAccess }).Should().BeNull();
    }

    // ── 接线：判定不接上等于没有 ────────────────────────────────────────────

    [Fact]
    public void Write_tools_go_through_the_guard()
    {
        var file = Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs");
        var source = File.ReadAllText(file);

        source.Split("Sandbox.SandboxGuard.CheckWrite(").Length.Should().BeGreaterThan(2,
            "create_file 与 WriteJsonFile 都要过沙箱；少一处就是一条绕过路径");
    }

    [Fact]
    public void Shell_processes_are_still_attached_to_a_job()
    {
        var file = Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs");
        var source = File.ReadAllText(file);

        source.Should().Contain("TryAttachSandbox(proc, exe, out var sandboxError)",
            "Job Object 收容是已落地能力，别在重构 ExecuteProcessAsync 时弄丢");
        source.Should().Contain("if (sandboxError is not null) return sandboxError;",
            "fail-closed：挂不上作业对象就拒绝执行，不能静默降级");
    }
}
