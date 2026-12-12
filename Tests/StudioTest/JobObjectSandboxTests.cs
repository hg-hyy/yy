// ─────────────────────────────────────────────────────────────────────────────
// JobObjectSandboxTests —— 作业对象收容（2026-11-15）
//
// 这是沙箱 Tier-1 的唯一执行力：**进程树收容 + 资源上限**（不做文件隔离）。
// 要钉住的就一件事——关掉作业句柄 = 作业内所有进程立刻消失。
// 这一步做不到，"停止任务"就永远会留一堆 chromium / python 子进程。
//
// ⚠ xunit.v3 4.0.2 无动态 Skip：宿主环境挂不上作业对象时早退 + 留痕，
//   不把"环境不支持"伪装成"代码有 bug"。
// ─────────────────────────────────────────────────────────────────────────────

using System.Diagnostics;
using System.Runtime.InteropServices;
using Agent.Sandbox;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class JobObjectSandboxTests
{
    private static Process StartSleeper()
        => Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

    [Fact]
    public void EnforceOff_ReturnsNull_WithoutTouchingTheProcess()
    {
        using var proc = StartSleeper();

        var box = JobObjectSandbox.Attach(proc, new SandboxPolicy { Enforce = false }, out var note);

        box.Should().BeNull("enforce=off 是纯观测档，不该偷偷挂约束");
        note.Should().BeNull("关闭档不该产生告警噪声");

        try { proc.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public void Dispose_TerminatesTheWholeJob()
    {
        SandboxPolicy policy = new();
        using var proc = StartSleeper();

        JobObjectSandbox? box;
        try
        {
            box = JobObjectSandbox.Attach(proc, policy, out var note);
            if (box is null)
            {
                Console.WriteLine($"[skip] 本机未能挂上作业对象：{note}");
                try { proc.Kill(entireProcessTree: true); } catch { }
                return;
            }
        }
        catch (SandboxUnavailableException ex)
        {
            Console.WriteLine($"[skip] 本机沙箱不可用：{ex.Message}");
            try { proc.Kill(entireProcessTree: true); } catch { }
            return;
        }

        box.Attached.Should().BeTrue();
        using (box) { }

        proc.WaitForExit(5000).Should().BeTrue(
            "关掉作业句柄必须终止作业内全部进程——这是 KILL_ON_JOB_CLOSE 的唯一验收点");
    }

    [Fact]
    public void Attach_OnALiveProcess_DoesNotThrow()
    {
        // 合法环境下挂载不应抛异常：抛了就是 fail-closed 误伤了正常调用
        // （比"没沙箱"更糟——工具全线报错，用户会直接关掉沙箱）。
        using var proc = StartSleeper();

        var act = () => JobObjectSandbox.Attach(proc, new SandboxPolicy(), out _);

        act.Should().NotThrow();
        try { proc.Kill(entireProcessTree: true); } catch { }
    }

    [Fact]
    public void Attach_WhenProcessAlreadyInOuterJob_DegradesWithoutThrowing()
    {
        // ★ 2026-12-03 CI 红屏根因：Jenkins 的 bat 进程已在作业对象里，
        //   Windows 不允许再挂第二个 Job ⇒ AssignProcessToJobObject Win32 5 ⇒
        //   旧版 fail-closed 抛异常 ⇒ S14 每次构建都红。
        //   修法：确认真的是"已在 Job 中"时降级为 warning，不抛。
        //   这里手工造一个外层 Job 复现该场景（比只断言源码形状更硬）。
        using var proc = StartSleeper();
        var outerJob = CreateJobObjectW(IntPtr.Zero, null);
        if (outerJob == IntPtr.Zero || !AssignProcessToJobObject(outerJob, proc.Handle))
        {
            Console.WriteLine("[skip] 本机无法创建/挂载外层作业对象，降级路径无法复现");
            if (outerJob != IntPtr.Zero) CloseHandle(outerJob);
            try { proc.Kill(entireProcessTree: true); } catch { }
            return;
        }

        try
        {
            var act = () => JobObjectSandbox.Attach(proc, new SandboxPolicy(), out var note);
            act.Should().NotThrow("已在外部 Job 中 ⇒ 继承其收容语义，不该 fail-closed 拒绝执行");
            // 注意：本机若支持嵌套 Job，Attach 可能成功挂上（box!=null），也属合法。
            // 关键只是一条：绝不能抛。
        }
        finally
        {
            CloseHandle(outerJob);   // 会连带终止 sleeper（KILL_ON_JOB_CLOSE 未设则仅释放）
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [Fact]
    public void Dispose_IsIdempotent()
    {
        using var proc = StartSleeper();
        var box = JobObjectSandbox.Attach(proc, new SandboxPolicy(), out var note);
        if (box is null)
        {
            Console.WriteLine($"[skip] 本机未能挂上作业对象：{note}");
            try { proc.Kill(entireProcessTree: true); } catch { }
            return;
        }

        box.Dispose();
        var act = () => box.Dispose();

        act.Should().NotThrow("重复 Dispose 在超时+停止两条路径上都会发生，必须安全");
        try { proc.Kill(entireProcessTree: true); } catch { }
    }
}
