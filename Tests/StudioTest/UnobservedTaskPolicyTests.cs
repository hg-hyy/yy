using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-14 线上报障：「未处理异常（已拦截）AggregateException … (由于线程退出或
/// 应用程序请求，已中止 I/O 操作)」每 19~39 秒刷一条。崩溃日志堆栈锁定
/// <c>TcpClient.CompleteConnectAsync</c> ⇒ <c>SosWireClient.ConnectTcp</c> 的
/// <c>ConnectAsync(...).Wait(timeoutMs)</c> 超时后丢弃了仍在跑的连接 Task。
///
/// 本组既测纯策略（分类），也做**真实 GC / UnobservedTaskException 复现**——
/// 只靠读源码的静态断言照不出「异常其实仍被 finalizer 抛出」。
/// </summary>
public class UnobservedTaskPolicyTests
{
    private const string ControlMarker = "unobserved-control-7b3e91";
    private const string ObservedMarker = "unobserved-observed-7b3e91";

    // ───────────────────────── 分类（严格，宁可多报） ─────────────────────────

    [Fact]
    public void Socket995_IsBenign()
    {
        var se = new SocketException((int)SocketError.OperationAborted);
        UnobservedTaskPolicy.IsBenignCancellation(new AggregateException(se)).Should().BeTrue(
            "线上那条 SocketException(995) 必须被识别为取消收尾");
    }

    [Fact]
    public void OperationCanceled_IsBenign()
    {
        UnobservedTaskPolicy.IsBenignCancellation(
            new AggregateException(new TaskCanceledException())).Should().BeTrue();
    }

    [Fact]
    public void IoException_WithAbortedHResult_IsBenign()
    {
        var io = new IOException("aborted", unchecked((int)0x800703E3));
        UnobservedTaskPolicy.IsBenignCancellation(new AggregateException(io)).Should().BeTrue();
    }

    [Fact]
    public void NestedAggregate_IsFlattened()
    {
        var nested = new AggregateException(
            new AggregateException(new SocketException((int)SocketError.OperationAborted)),
            new OperationCanceledException());
        UnobservedTaskPolicy.IsBenignCancellation(nested).Should().BeTrue();
    }

    [Fact]
    public void RealError_IsNotBenign()
    {
        UnobservedTaskPolicy.IsBenignCancellation(
            new AggregateException(new InvalidOperationException("真 bug"))).Should().BeFalse();
    }

    [Fact]
    public void Mixed_RealErrorWins()
    {
        // 混进一条真异常就不能降级，否则等于掩盖 bug
        UnobservedTaskPolicy.IsBenignCancellation(new AggregateException(
            new SocketException((int)SocketError.OperationAborted),
            new InvalidOperationException("真 bug"))).Should().BeFalse();
    }

    [Fact]
    public void Null_And_EmptyAggregate_AreNotBenign()
    {
        UnobservedTaskPolicy.IsBenignCancellation((AggregateException?)null).Should().BeFalse();
        UnobservedTaskPolicy.IsBenignCancellation(new AggregateException()).Should().BeFalse(
            "空 AggregateException 不能算良性，避免空过");
    }

    [Fact]
    public void OrdinaryIoException_IsNotBenign()
    {
        // 普通 IOException 的 HResult 是 COR_E_IO，不该被 995 规则误伤
        UnobservedTaskPolicy.IsBenignCancellation(
            new AggregateException(new IOException("disk full"))).Should().BeFalse();
    }

    // ───────────────────── 观察（真实 GC 复现，非空断言） ─────────────────────

    [Fact]
    public void ObserveFault_PreventsUnobservedTaskException_AtRuntime()
    {
        // 前置事实：本进程确实能捕获未观察异常，否则下面的「没出现」就是空过
        var control = CollectUnobserved(DropFaultedControl);
        control.Any(x => x.ToString().Contains(ControlMarker, StringComparison.Ordinal))
            .Should().BeTrue("对照组必须真的触发 UnobservedTaskException，否则测试环境无效");

        var observed = CollectUnobserved(DropFaultedButObserved);
        observed.Any(x => x.ToString().Contains(ObservedMarker, StringComparison.Ordinal))
            .Should().BeFalse("ObserveFault 之后，该 Task 的异常不得再由 finalizer 抛出");
    }

    [Fact]
    public void ObserveFault_DoesNotSwallowTheException()
    {
        var task = Task.FromException(new InvalidOperationException("still-throws"));
        UnobservedTaskPolicy.ObserveFault(task);

        task.IsFaulted.Should().BeTrue();
        Action act = () => task.GetAwaiter().GetResult();
        act.Should().Throw<InvalidOperationException>().WithMessage("still-throws");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropFaultedControl()
    {
        var tcs = new TaskCompletionSource();
        tcs.SetException(new InvalidOperationException(ControlMarker));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DropFaultedButObserved()
    {
        var tcs = new TaskCompletionSource();
        UnobservedTaskPolicy.ObserveFault(tcs.Task);   // 未完成 Task ⇒ 走 continuation 分支
        tcs.SetException(new InvalidOperationException(ObservedMarker));
    }

    /// <summary>
    /// 触发 finalizer 并收集未观察异常。按 marker 过滤，其它并行测试产生的
    /// 未观察异常不会污染断言。
    /// </summary>
    private static List<AggregateException> CollectUnobserved(Action drop)
    {
        var seen = new List<AggregateException>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            lock (seen) seen.Add(e.Exception);
            e.SetObserved();
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            drop();
            for (var i = 0; i < 3; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            GC.Collect();
            lock (seen) return seen.ToList();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    // ───────────────────────── 静态契约（防回退） ─────────────────────────

    [Fact]
    public void ConnectTcp_ObservesTheConnectTask_OnEveryPath()
    {
        var code = CodeOnly(Source("src/Tools/Services/SosWireClient.cs"));
        var body = MethodBody(code, "private void ConnectTcp(int timeoutMs)");

        body.Should().Contain("UnobservedTaskPolicy.ObserveFault(connectTask)",
            "超时路径丢弃的 Task 必须有人观察，否则 995 会由 finalizer 抛出");
        body.Should().Contain("connectTask.Wait(timeoutMs)",
            "Open/ReadBanner 是同步 API，不能为了修 bug 悄悄改成异步");
        body.Should().Contain("connectTask.GetAwaiter().GetResult()",
            "Wait 成功后仍要取结果，保证失败异常正常传播");
        body.Should().NotContain("ConnectAsync(Host, Port).Wait(",
            "旧写法把 Task 丢在超时路径上，正是本次报障根因");
    }

    [Fact]
    public void AppHandler_DowngradesOnlyBenignAndStillLogsEvidence()
    {
        var code = CodeOnly(Source("src/TestStudio/App.xaml.cs"));

        code.Should().Contain("IsBenignCancellation(e.Exception)");
        code.Should().Contain("benign ? \"debug\" : \"error\"",
            "真异常必须仍按 error 上报，降噪不能一刀切");
        code.Should().Contain("e.SetObserved()", "SetObserved 是防进程被杀的关键，不能删");
        code.Should().Contain("AppLogFiles.AppendLine(\"teststudio-crash.log\"",
            "降级只影响 UI 级别，崩溃证据链必须无条件落盘");
    }

    [Fact]
    public void WaitAsyncProbe_AlsoObservesItsOriginalTask()
    {
        var code = CodeOnly(Source("src/ProtocolKit/tools/protocolkit-check/Program.cs"));
        code.Should().Contain("connectTask.ContinueWith(",
            "WaitAsync 超时后原 Task 仍在跑，同一规则必须覆盖工具里的探测");
        code.Should().Contain("connectTask.WaitAsync(");
    }

    [Fact]
    public void ObserveFault_ContinuationCannotThrow()
    {
        var code = CodeOnly(Source("src/Core/Services/UnobservedTaskPolicy.cs"));
        code.Should().Contain("static t => { _ = t.Exception; }",
            "continuation 若抛异常，等于又造一个新的未观察异常");
        code.Should().Contain("TaskContinuationOptions.OnlyOnFaulted");
        code.Should().Contain("TaskContinuationOptions.ExecuteSynchronously",
            "已完成的失败 Task 要在返回前就被观察掉");
    }

    private static string Source(string relative)
        => File.ReadAllText(Path.Combine(TestRepo.Root(), relative), System.Text.Encoding.UTF8);

    /// <summary>
    /// ★ 逐行去注释，不做整段正则——源码注释里刻意写了旧写法作为反例，
    ///   拿原文判静态契约会被自己的注释误伤（历史踩过：正则吞 119KB，断言静默失真）。
    /// </summary>
    private static string CodeOnly(string text) =>
        string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Select(line =>
        {
            var idx = line.IndexOf("//", StringComparison.Ordinal);
            return idx >= 0 ? line[..idx] : line;
        }));

    private static string MethodBody(string code, string signature)
    {
        var start = code.IndexOf(signature, StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, $"找不到方法 {signature}");
        var end = code.IndexOf("\n    }", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        return code[start..end];
    }
}
