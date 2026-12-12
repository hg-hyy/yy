using System.IO;
using System.Text.RegularExpressions;
using Agent.Middlewares;

namespace StudioTest;

/// <summary>
/// 自愈捕获窗口的隔离性（2026-11-19 P0）。
///
/// <para>它防的是一类"看起来只是数字不对、实际导致误判"的故障：捕获窗口曾经是
/// 进程级 <c>static bool</c>，于是执行链在自愈时，用户同一时刻发来的聊天
/// （主 Agent 调工具）也计入那 15 次预算；反过来主 Agent 的长任务也能把自愈额度吃光。
/// 表现是"用例自愈失败"或"聊天突然被告知预算耗尽"，而真实原因与两者都无关。</para>
/// </summary>
public class RepairCaptureIsolationTests
{
    [Fact]
    public void 窗口内捕获动作类工具()
    {
        AgentMiddlewares.BeginRepairCapture();
        try
        {
            AgentMiddlewares.NoteToolCall("SmartClick", "{\"x\":1}", success: true);

            Assert.True(AgentMiddlewares.TryTakeCapturedActionCall(out var name, out var args),
                "窗口内成功的动作工具应该被捕获");
            Assert.Equal("SmartClick", name);
            Assert.Contains("\"x\":1", args);
        }
        finally { AgentMiddlewares.EndRepairCapture(); }
    }

    [Fact]
    public void 窗口外一条都不记()
    {
        AgentMiddlewares.EndRepairCapture();   // 确保当前异步流没有窗口

        AgentMiddlewares.NoteToolCall("SmartClick", "{}", success: true);

        Assert.False(AgentMiddlewares.TryTakeCapturedActionCall(out _, out _),
            "没有窗口时不该捕获任何调用");
    }

    [Fact]
    public void 内层结束不关外层窗口()
    {
        AgentMiddlewares.BeginRepairCapture();
        try
        {
            AgentMiddlewares.BeginRepairCapture();
            AgentMiddlewares.EndRepairCapture();   // 内层结束

            AgentMiddlewares.NoteToolCall("SmartClick", "{}", success: true);

            Assert.True(AgentMiddlewares.TryTakeCapturedActionCall(out _, out _),
                "内层 End 不应把外层窗口一起关掉（旧的 static bool 实现会）");
        }
        finally { AgentMiddlewares.EndRepairCapture(); }
    }

    [Fact]
    public async Task 两个并发作用域互不串味()
    {
        // 两个独立异步流各自开窗口，交错执行。static 实现下它们共用一份 list，
        // A 会取到 B 写的那条（或互相清空）；AsyncLocal 下各拿各的。
        await Task.WhenAll(RunIsolated("A"), RunIsolated("B"));

        static async Task RunIsolated(string tag)
        {
            AgentMiddlewares.BeginRepairCapture();
            try
            {
                await Task.Delay(20);   // 两个作用域在这段时间重叠

                AgentMiddlewares.NoteToolCall("SmartClick", tag, success: true);

                Assert.True(AgentMiddlewares.TryTakeCapturedActionCall(out _, out var args));
                Assert.Equal(tag, args);
            }
            finally { AgentMiddlewares.EndRepairCapture(); }
        }
    }
}

/// <summary>
/// single-flight 闸门的源码契约（2026-11-19 P2）。
///
/// <para>这条是给"以后新增入口"用的：闸门如果只加在一个入口上，
/// 另一个入口照样能并发进来共用 <c>_session</c>。行为测不了（构造 AIAgent 太重），
/// 但"每个 Send 入口都过闸门"可以静态钉住。</para>
/// </summary>
public class SingleFlightGateTests
{
    [Fact]
    public void 两个发送入口都必须过闸门()
    {
        var root = FindRepoRoot();
        Assert.NotNull(root);

        var src = File.ReadAllText(Path.Combine(root!, "src", "Agent", "Services", "AgentService.cs"));

        // ★★★ 2026-12-04（P0-2 循环合一）：只剩一个 run 外壳（SendStreamingImplAsync），
        //   非流式走它、自带闸门 ⇒ **恰好一处**才对。多一处说明又长出第二条外壳。
        var gates = Regex.Matches(src, @"using var runScope = EnterRun\(\);").Count;
        Assert.True(gates == 1,
            $"只允许一个 run 外壳过闸门，实际找到 {gates} 处（0 = 闸门丢了，>1 = 又分叉了）");

        Assert.Contains("CompareExchange(ref _runGate, 1, 0)", src);
        Assert.Contains("ConcurrentRunMessage", src);
    }

    private static string? FindRepoRoot()
    {
        // ★ 2026-12-04：统一走 TestRepo.Root()。
        //   旧实现只从 AppContext.BaseDirectory 向上找 TestStudio.slnx —— 产物输出到
        //   仓库外（build-tests.sh 的 C:/temp/ts-build）时必然找不到，源码级护栏变成假失败。
        //   TestRepo 还认环境变量与 **CallerFilePath**（编译期常量，与产物位置无关）。
        try { return TestRepo.Root(); }
        catch (InvalidOperationException) { return null; }
    }
}
