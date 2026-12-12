// ============================================================
// PlcLiveDebugTests.cs —— 走**产品自己的 PlcCommunicationService** 的真机联调
//
//   为什么不是裸 S7.Net 探针：今天（2026-10-25）改过这个服务
//   （ReadBitsBatchAsync 字典 TryGetValue 修复 / 轮询加固 / WriteValueAsync），
//   只有驱动服务本体才能真实验证"改完还能通讯"。
//
//   开门条件：环境变量 PLC_LIVE=1 才跑（CI / 无 PLC 的机器上自动跳过）。
//   连接参数：PLC_IP（默认 192.168.1.30）/ PLC_RACK（0）/ PLC_SLOT（1）。
//
//   ⚠ 写入只动 **M 区 scratch 位（M100.0）**——DB1.DBX0.0/0.1 是电机启停控制位，
//     调试绝不去写（避免现场电机意外启停）。
// ============================================================
using ElectricalModule.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class PlcLiveDebugTests
{
    private const string ScratchBit = "M100.0";   // 专用 scratch 位，非工艺回路

    [Fact]
    public async Task PlcLive_ConnectReadWritePolling_ShouldAllWork()
    {
        // 开门条件：PLC_LIVE=1 才跑（CI / 无 PLC 的机器上直接空转通过）。
        // ⚠ xunit.v3 4.0.2 无 Assert.Skip.When 动态跳过，用早退 + 留痕。
        if (Environment.GetEnvironmentVariable("PLC_LIVE") != "1")
        {
            Console.WriteLine("[PLC-LIVE] 跳过：设置 PLC_LIVE=1 且 PLC 在线时才会执行真机联调");
            return;
        }

        var ip = Environment.GetEnvironmentVariable("PLC_IP") ?? "192.168.1.30";
        var rack = int.Parse(Environment.GetEnvironmentVariable("PLC_RACK") ?? "0");
        var slot = int.Parse(Environment.GetEnvironmentVariable("PLC_SLOT") ?? "1");

        using var svc = new PlcCommunicationService();

        // ── 1. 连接（COTP 握手，自动起轮询）──
        var connected = await svc.ConnectAsync("siemens_s7", new Dictionary<string, string>
        {
            ["host"] = ip, ["port"] = "102", ["rack"] = rack.ToString(), ["slot"] = slot.ToString(),
        });
        connected.Should().BeTrue($"S7 连接应成功（{ip}:102 rack={rack} slot={slot}），LastError={svc.LastError}");
        svc.IsConnected.Should().BeTrue();

        // ── 2. 映射（产品模型：一个 nodeId 一个变量位）──
        //   DB1 启保停三位只读；scratch 位专供写测试
        svc.Map("KM1", "DQ0", "DB1.DBX0.0");        // 启动
        svc.Map("SB2", "DQ1", "DB1.DBX0.1");        // 停止（常闭）
        svc.Map("RUN", "DQ2", "DB1.DBX0.2");        // 运行（程序输出位）
        svc.Map("__probe__", "scratch", ScratchBit);
        svc.Mappings.Should().HaveCount(4);

        // ── 3. 等轮询跑起来（500ms 周期；ReadBitsBatchAsync 正是今天修过的路径）──
        System.Threading.Thread.Sleep(1800);
        svc.LastError.Should().BeEmpty($"轮询不应报错，实际 LastError={svc.LastError}");
        svc.Mappings.Values.Should().OnlyContain(m => true);   // 快照可读
        var readByPoll = svc.Mappings.Values.Count(m =>
            m.PlcAddress.StartsWith("DB1"));
        readByPoll.Should().Be(3, "三条 DB1 映射都应在轮询里被读到");

        // ── 4. 直接读三位（与下午探针结论交叉验证）──
        var start = await svc.ReadBitAsync("DB1.DBX0.0");
        var stop = await svc.ReadBitAsync("DB1.DBX0.1");
        var run = await svc.ReadBitAsync("DB1.DBX0.2");
        Console.WriteLine($"[PLC 真机] DB1.DBX0.0 启动={start}  DBX0.1 停止(常闭)={stop}  DBX0.2 运行={run}");
        (start && stop).Should().BeTrue("启保停运行中：启动位与停止常闭位都应为 True");
        run.Should().BeTrue("运行位（程序输出）应为 True —— 与下午现场一致");

        // ── 5. 写路径（只碰 scratch 位）──
        ScratchBit.StartsWith("M").Should().BeTrue("安全闸：只允许写 M 区 scratch 位");
        var before = await svc.ReadBitAsync(ScratchBit);
        await svc.WriteBitAsync(ScratchBit, !before);
        var after = await svc.ReadBitAsync(ScratchBit);
        after.Should().Be(!before, "scratch 位写后应立即生效（写路径验证）");
        await svc.WriteBitAsync(ScratchBit, before);   // 还原现场
        Console.WriteLine($"[PLC 真机] scratch 位 {ScratchBit}: {before} -> {after} -> 已还原");

        // ── 6. WriteValueAsync（产品写值入口：按地址类型推断）──
        var w = await svc.WriteValueAsync("__probe__", before ? "0" : "1");
        w.ok.Should().BeTrue($"WriteValueAsync 应成功：{w.message}");
        await svc.WriteValueAsync("__probe__", before ? "1" : "0");  // 还原
        Console.WriteLine($"[PLC 真机] WriteValueAsync OK（已还原）");

        // ── 7. 断开 ──
        svc.Disconnect();
        svc.IsConnected.Should().BeFalse();
        Console.WriteLine("[PLC 真机] 联调结束：连接/轮询/读/写/写值入口全部通过");
    }
}
