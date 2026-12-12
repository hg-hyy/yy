using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 端到端：产品真实连接路径（<c>SosWireClient.ReadBanner → ConnectTcp</c>）超时后，
/// 不得再泄漏 <c>SocketException(995)</c> 未观察异常。
///
/// <para>2026-11-14 实测：旧写法 4 次连接漏出 4/4 条 995，修复后新路径 0/4 条。
/// 这不是纯函数测试——真的发起到保留地址（TEST-NET-1 192.0.2.1，不触发 DNS）的
/// TCP 连接、真的等超时、真的走 Dispose、真的触发 finalizer。</para>
/// </summary>
public class SosWireConnectTests
{
    [Fact]
    public void ConnectTimeout_DoesNotLeakUnobservedSocketException()
    {
        const string host = "192.0.2.1";
        const int port = 9999;

        // 对照组：模拟修复前的写法，本机应能复现 4 条 995。
        // 不同网络环境可能立即回 ConnectionRefused（异常在 Wait 里就被观察，复现不出），
        // 所以这里只作诊断输出、不作硬断言，避免 flaky；防回退由静态契约另钉。
        var oldHits = Collect(() => { for (var i = 0; i < 4; i++) OldWay(host, port); });

        // 实验组：产品代码路径
        var newHits = Collect(() => { for (var i = 0; i < 4; i++) NewWay(host, port); });

        Console.WriteLine($"[SosWireConnect] control_995={Count995(oldHits)}/4, " +
                          $"product_995={Count995(newHits)}/4");

        // ★ 2026-12-07：**测量有效性前置**。对照组的意义就是"证明这台机器测得出泄漏"：
        //   如果旧写法都漏不出来（网络路径把异常就地观察掉了、或 GC 时序不同），
        //   那么实验组的"0 条"是假阴性，继续断言只会间歇性变红。
        if (Count995(oldHits) == 0)
        {
            Console.WriteLine("[SosWireConnect] 对照组未复现 995，本环境测不出泄漏 ⇒ 跳过硬断言");
            return;
        }

        Count995(newHits).Should().Be(0,
            "ConnectTcp 超时后必须观察连接 Task 的异常，否则 Dispose 关闭 socket 会以 995 " +
            "抛出 UnobservedTaskException（线上每 19~39 秒刷一条）");
    }

    private static int Count995(List<string> hits) => hits.Count(x =>
        x.Contains("995", StringComparison.Ordinal) ||
        x.Contains("中止 I/O", StringComparison.Ordinal));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OldWay(string host, int port)
    {
        var c = new TcpClient();
        var t = c.ConnectAsync(host, port);
        try { t.Wait(50); } catch { }
        c.Dispose();   // 旧写法：超时后丢弃 Task，Dispose 让连接以 995 结束
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void NewWay(string host, int port)
    {
        try { SosWireClient.ReadBanner($"{host}:{port}", 50); } catch { }
    }

    private static List<string> Collect(Action act)
    {
        var hits = new List<string>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            lock (hits) hits.Add(e.Exception.ToString());
            e.SetObserved();
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            act();
            for (var i = 0; i < 4; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
            }
            GC.Collect();
            lock (hits) return hits.ToList();
        }
        finally { TaskScheduler.UnobservedTaskException -= handler; }
    }
}
