using System.Net.Sockets;
using System.Text;
using ProtocolKit;
using ProtocolKit.Providers;

// ════════════════════════════════════════════════════════════════════════════
// protocolkit-check —— 通用协议层离线回归
//
//   A 注册表与描述子：加协议不再改代码的"标准化"本身必须可验
//   B Modbus TCP：本机回环从站 + 主站，真实 TCP 闭环（含批量分段、断链重连）
//   C 西门子 S7：没有真 PLC，验地址语法归一、配置期拦截、连不上时的文案与限时
//   D 点位地址方言：面板只有一个地址框，区域/读写必须由 provider 声明来解析
//
//   用法: dotnet run --project src/ProtocolKit/tools/protocolkit-check
//   退出码: 0=全部通过  1=存在失败
// ════════════════════════════════════════════════════════════════════════════

var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
Console.SetOut(stdout);
Console.OutputEncoding = Encoding.UTF8;

int pass = 0, fail = 0;

void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name} — {Trunc(detail, 220)}");
    if (ok) pass++; else fail++;
}

Console.WriteLine("A 注册表与描述子");
await SectionA();

Console.WriteLine();
Console.WriteLine("B Modbus TCP 回环闭环");
await SectionB();

Console.WriteLine();
Console.WriteLine("C 西门子 S7 离线");
await SectionC();

Console.WriteLine();
Console.WriteLine("D 点位地址方言（PLC 面板共用）");
await SectionD();

Console.WriteLine();
Console.WriteLine($"总计 {pass + fail} 项：{pass} 通过 / {fail} 失败");
return fail == 0 ? 0 : 1;

static string Trunc(string? s, int n)
    => string.IsNullOrEmpty(s) ? "(空)" : s.Length <= n ? s : s[..n] + "…";

static ProtocolCall Call(string protocol, string operation, string conn, int timeout = 4000,
    params (string Key, string Value)[] ps)
{
    var call = new ProtocolCall
    {
        Protocol = protocol,
        Operation = operation,
        ConnectionName = conn,
        TimeoutMs = timeout,
    };
    foreach (var (k, v) in ps) call.Parameters[k] = v;
    return call;
}

static bool Has(string? text, string needle)
    => !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.OrdinalIgnoreCase);

// ── A ───────────────────────────────────────────────────────────────────────
async Task SectionA()
{
    Check(ProtocolRegistry.Find("Modbus")?.Descriptor.Key == "modbus_tcp", "A1 别名归一 Modbus",
        ProtocolRegistry.Find("Modbus")?.Descriptor.Key ?? "null");
    Check(ProtocolRegistry.Find("Modbus TCP")?.Descriptor.Key == "modbus_tcp", "A1 别名归一 Modbus TCP",
        ProtocolRegistry.Find("Modbus TCP")?.Descriptor.Key ?? "null");
    Check(ProtocolRegistry.Find("mbtcp")?.Descriptor.Key == "modbus_tcp", "A1 别名归一 mbtcp",
        ProtocolRegistry.Find("mbtcp")?.Descriptor.Key ?? "null");
    Check(ProtocolRegistry.Find("S7")?.Descriptor.Key == "siemens_s7", "A2 别名归一 S7",
        ProtocolRegistry.Find("S7")?.Descriptor.Key ?? "null");
    Check(ProtocolRegistry.Find("西门子 S7")?.Descriptor.Key == "siemens_s7", "A2 别名归一 显示名",
        ProtocolRegistry.Find("西门子 S7")?.Descriptor.Key ?? "null");

    using var scopeA = new ProtocolSessionScope("check-A");
    var unknown = await ProtocolRegistry.ExecuteAsync(
        Call("opcua", "read", "c1"), scopeA);
    Check(!unknown.Success && Has(unknown.Text, "未注册"), "A3 未注册协议报可读文案", unknown.Text);

    // 描述子完整性：界面（流程节点表单 / PLC 面板下拉）全靠这些字段，缺一个就是一处空白 UI
    foreach (var provider in ProtocolRegistry.Providers)
    {
        var d = provider.Descriptor;
        var dupOp = d.Operations.GroupBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        Check(dupOp == null, $"A4 [{d.Key}] 操作 key 不重复", dupOp?.Key ?? $"{d.Operations.Length} 个操作");
        Check(!string.IsNullOrWhiteSpace(d.Icon) && !string.IsNullOrWhiteSpace(d.Color)
              && !string.IsNullOrWhiteSpace(d.Category) && !string.IsNullOrWhiteSpace(d.AddressHint),
            $"A4 [{d.Key}] 图标/颜色/分类/地址说明齐备", $"{d.Icon} {d.Color} {d.Category}");

        bool paramOk = true;
        string bad = "";
        foreach (var op in d.Operations.Concat(new[] { new ProtocolOperation { Key = "_conn", Label = "连接参数", Params = d.ConnectionParams } }))
        {
            var dup = op.Params.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) { paramOk = false; bad = $"{op.Key} 参数重复 {dup.Key}"; break; }
            var noOpt = op.Params.FirstOrDefault(p => p.Kind == ProtocolParamKind.Enum && p.Options.Length == 0);
            if (noOpt != null) { paramOk = false; bad = $"{op.Key}.{noOpt.Key} Enum 无候选值"; break; }
            var noLabel = op.Params.FirstOrDefault(p => string.IsNullOrWhiteSpace(p.Label));
            if (noLabel != null) { paramOk = false; bad = $"{op.Key}.{noLabel.Key} 缺显示名"; break; }
        }
        Check(paramOk, $"A4 [{d.Key}] 参数可渲染（唯一 key / 有候选值 / 有显示名）", bad);
    }

    string catalog = ProtocolRegistry.CatalogForPrompt();
    Check(Has(catalog, "modbus_tcp") && Has(catalog, "siemens_s7")
          && Has(catalog, "read_holding_registers") && Has(catalog, "valueType"),
        "A5 提示词目录自动含两个协议与参数", $"目录 {catalog.Length} 字");

    // 目录必须由描述子生成：注册第三个协议后这里会自动变长，不用改任何文案代码
    int before = catalog.Length;
    ProtocolRegistry.Register(new ProbeProvider());
    string after = ProtocolRegistry.CatalogForPrompt();
    Check(after.Length > before && Has(after, "probe_x"), "A5 新注册协议自动进目录",
        $"{before} → {after.Length} 字");
    var probe = await ProtocolRegistry.ExecuteAsync(Call("probe_x", "ping", "p"), scopeA);
    Check(probe.Success && probe.Outputs["value"] == "pong", "A5 第三方 provider 走同一入口", probe.Text);
}

// ── B ───────────────────────────────────────────────────────────────────────
async Task SectionB()
{
    const int port = 15021;
    using var scope = new ProtocolSessionScope("check-B");

    var sim = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "simulate", "sim", 3000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("unitId", "1"),
            ("preset", "HR0=7, HR1=8, HR42=1234, HR130=9, CO5=1")),
        scope);
    Check(sim.Success && Has(sim.Text, "预置 5 项"), "B1 起从站仿真并预置点位", sim.Text);

    // 主站与仿真必须用不同连接名：同一个名字既当主站又当从站是配置错误，要拦
    var conflict = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_holding_registers", "sim", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "42"), ("count", "1")),
        scope);
    Check(!conflict.Success && Has(conflict.Text, "从站仿真"), "B2 仿真连接名上做主站读被拦", conflict.Text);

    var link = await ProtocolRegistry.ExecuteAsync(
        Call("modbus", "connect", "gw", 3000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("unitId", "1")),
        scope);
    Check(link.Success && Has(link.Text, "已连接"), "B3 主站建链（用别名 modbus）", link.Text);

    var hr = await ProtocolRegistry.ExecuteAsync(
        Call("Modbus TCP", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "42"), ("count", "1")),
        scope);
    Check(hr.Success && hr.Outputs["value"] == "1234", "B4 读回预置的保持寄存器", hr.Text);

    var f = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "write_register", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "100"), ("count", "2"),
            ("valueType", "Float32"), ("value", "3.14159")),
        scope);
    Check(f.Success && Has(f.Text, "3.14159"), "B5 写 Float32（跨 2 寄存器）", f.Text);

    var fb = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "100"), ("count", "2"),
            ("valueType", "Float32")),
        scope);
    Check(fb.Success && fb.Outputs["decoded"] == "3.14159", "B6 读回 Float32 解出工程值",
        $"{fb.Text} | decoded={fb.Outputs.GetValueOrDefault("decoded")}");

    var swap = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "write_register", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "110"), ("count", "2"),
            ("valueType", "UInt32"), ("value", "65536"), ("wordSwap", "true")),
        scope);
    var swapBack = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "110"), ("count", "2"),
            ("valueType", "UInt32"), ("wordSwap", "true")),
        scope);
    Check(swap.Success && swapBack.Outputs["decoded"] == "65536", "B7 CDAB 字交换写回自洽", swapBack.Text);

    var wc = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "write_coil", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "20"), ("value", "on")),
        scope);
    var rc = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_coils", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "5"), ("count", "16")),
        scope);
    Check(wc.Success && rc.Outputs["value"] == "1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,1",
        "B8 读线圈含预置 CO5 与新写 CO20", rc.Text);

    // 批量：0/1 与 130 跨度 131 > 125 ⇒ 必然分成两段报文，值仍要对
    var batch = await ProtocolRegistry.ExecuteBatchAsync("modbus_tcp", new[]
    {
        ("p0", Call("modbus_tcp", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "0"))),
        ("p1", Call("modbus_tcp", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "1"))),
        ("p2", Call("modbus_tcp", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "130"))),
    }, scope);
    Check(batch.Count == 3 && batch["p0"].Outputs["value"] == "7"
          && batch["p1"].Outputs["value"] == "8" && batch["p2"].Outputs["value"] == "9",
        "B9 批量读跨 125 点自动分段且逐点取值正确",
        string.Join(" ", batch.Select(kv => $"{kv.Key}={kv.Value.Outputs.GetValueOrDefault("value")}")));

    var over = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_coils", "gw", 2000,
            ("host", "127.0.0.1"), ("port", "59999"), ("address", "0"), ("count", "200")),
        scope);
    Check(!over.Success && Has(over.Text, "1~125"), "B10 点数超协议上限在配置期就拦（不发起拨号）", over.Text);

    var badUnit = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "connect", "bad", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("unitId", "300")),
        scope);
    Check(!badUnit.Success && Has(badUnit.Text, "0~247"), "B11 从站地址越界报配置错", badUnit.Text);

    var badValue = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "write_register", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "10"),
            ("valueType", "UInt16"), ("value", "abc")),
        scope);
    Check(!badValue.Success && Has(badValue.Text, "不是合法的 UInt16"), "B12 非法写入值回文案而不是抛栈", badValue.Text);

    var badOp = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_everything", "gw", 2000), scope);
    Check(!badOp.Success && Has(badOp.Text, "没有操作"), "B13 未知操作列出可用项", Trunc(badOp.Text, 120));

    var off = await ProtocolRegistry.ExecuteAsync(Call("modbus_tcp", "disconnect", "gw"), scope);
    Check(off.Success, "B14 主动断开", off.Text);

    var again = await ProtocolRegistry.ExecuteAsync(
        Call("modbus_tcp", "read_holding_registers", "gw", 2000,
            ("host", "127.0.0.1"), ("port", port.ToString()), ("address", "42"), ("count", "1")),
        scope);
    Check(again.Success && again.Outputs["value"] == "1234", "B15 断开后按节点配置自动重连", again.Text);

    Check(scope.Keys.Count == 2, "B16 会话按连接名隔离，失败的建链不留残链",
        string.Join(",", scope.Keys));

    scope.Dispose();
    using var probe = new TcpClient();
    bool portFreed;
    try
    {
        // ★ 2026-11-14：WaitAsync 超时后**原连接 Task 仍在跑**，必须有人观察它的最终异常，
        //   否则 using 释放 TcpClient 会让它以 SocketException(995) 结束 → 未观察异常。
        //   与 SosWireClient.ConnectTcp 是同一个坑（工具里不引用 Shared，用全限定名内联）。
        System.Threading.Tasks.Task connectTask = probe.ConnectAsync("127.0.0.1", port);
        _ = connectTask.ContinueWith(
            static t => { _ = t.Exception; },
            System.Threading.CancellationToken.None,
            System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted |
            System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
            System.Threading.Tasks.TaskScheduler.Default);
        await connectTask.WaitAsync(TimeSpan.FromMilliseconds(800));
        portFreed = false;
    }
    catch
    {
        portFreed = true;
    }
    Check(portFreed, "B17 作用域释放即整体收链路（仿真监听端口关闭）",
        portFreed ? "端口已释放" : "端口仍在监听");
}

// ── C ───────────────────────────────────────────────────────────────────────
async Task SectionC()
{
    Check(SiemensS7Provider.NormalizeAddress("DB10.X18.0") == "DB10.DBX18.0", "C1 位地址归一 DB10.X18.0",
        SiemensS7Provider.NormalizeAddress("DB10.X18.0"));
    Check(SiemensS7Provider.NormalizeAddress("DB10.18.0") == "DB10.DBX18.0", "C1 省 X 的写法归一",
        SiemensS7Provider.NormalizeAddress("DB10.18.0"));
    Check(SiemensS7Provider.NormalizeAddress("B7.B3") == "DB7.DBB3", "C1 字节地址归一 B7.B3",
        SiemensS7Provider.NormalizeAddress("B7.B3"));
    Check(SiemensS7Provider.NormalizeAddress(" db10.dbw20 ") == "DB10.DBW20", "C1 字地址去空格/大写化",
        SiemensS7Provider.NormalizeAddress(" db10.dbw20 "));

    foreach (var good in new[] { "DB10.DBX18.0", "DB10.X18.0", "Q0.0", "I0.1", "M10.0", "MW10", "MD24", "DB10.DBD24" })
    {
        if (!SiemensS7Provider.TryValidateAddress(good, out var norm, out var err))
            Check(false, $"C2 合法地址应通过 [{good}]", err);
        else
            Check(true, $"C2 合法地址 [{good}] → {norm}", norm);
    }
    foreach (var bad in new[] { "", "DB10", "10.0", "DB10.DBX18", "XX9" })
    {
        var ok = SiemensS7Provider.TryValidateAddress(bad, out var norm, out var err);
        Check(!ok && !string.IsNullOrEmpty(err), $"C2 非法地址被拦 [{bad}]", ok ? norm : err);
    }

    using var scope = new ProtocolSessionScope("check-C");
    var started = DateTime.UtcNow;
    var unreachable = await ProtocolRegistry.ExecuteAsync(
        Call("siemens_s7", "read", "plc1", 1500,
            ("host", "127.0.0.1"), ("port", "16102"), ("address", "DB10.X18.0")),
        scope);
    var cost = (int)(DateTime.UtcNow - started).TotalMilliseconds;
    Check(!unreachable.Success && Has(unreachable.Text, "127.0.0.1") && cost < 6000,
        "C3 连不上 PLC 时限时回可读文案（含 IP，不挂死）", $"{cost}ms | {unreachable.Text}");

    var badType = await ProtocolRegistry.ExecuteAsync(
        Call("s7", "read", "plc2", 1500,
            ("host", "127.0.0.1"), ("port", "16102"), ("address", "DB10.DBW20"), ("valueType", "Float64")),
        scope);
    Check(!badType.Success && Has(badType.Text, "数据类型无效"), "C4 未知数据类型列出支持项", badType.Text);

    var badWrite = await ProtocolRegistry.ExecuteAsync(
        Call("s7", "write", "plc3", 1500,
            ("host", "127.0.0.1"), ("port", "16102"), ("address", "DB10.DBW20"),
            ("valueType", "Word"), ("value", "70000")),
        scope);
    Check(!badWrite.Success && Has(badWrite.Text, "0~65535"), "C5 写入值超类型范围在配置期就拦（不碰 PLC）", badWrite.Text);

    var multiBit = await ProtocolRegistry.ExecuteAsync(
        Call("s7", "read", "plc4", 1500,
            ("host", "127.0.0.1"), ("port", "16102"), ("address", "DB10.X18.0"), ("count", "8")),
        scope);
    Check(!multiBit.Success && Has(multiBit.Text, "位类型一次只读 1 个"), "C6 位类型多点被明确拒绝", multiBit.Text);

    var badAddr = await ProtocolRegistry.ExecuteAsync(
        Call("s7", "read", "plc5", 1500, ("host", "127.0.0.1"), ("address", "DB10")), scope);
    Check(!badAddr.Success && Has(badAddr.Text, "无法解析"), "C7 地址写错时报写法示例", badAddr.Text);

    var d = ProtocolRegistry.Find("s7")!.Descriptor;
    Check(d.ConnectionParams.Any(p => p.Key == "cpuType" && p.Options.Length > 0)
          && d.ConnectionParams.Any(p => p.Key == "rack") && d.ConnectionParams.Any(p => p.Key == "slot"),
        "C8 面板下拉所需字段齐备（cpuType 候选值 + rack/slot）",
        string.Join(",", d.ConnectionParams.Select(p => p.Key)));

    var smart = await ProtocolRegistry.ExecuteAsync(
        Call("s7", "connect", "plc6", 1500,
            ("host", "127.0.0.1"), ("port", "16102"), ("cpuType", "S7-200 SMART"), ("rack", "3"), ("slot", "9")),
        scope);
    Check(!smart.Success && Has(smart.Text, "16102"), "C9 CPU 型号宽松匹配后仍按端口报失败", smart.Text);
}

// ── D ───────────────────────────────────────────────────────────────────────
// 点位地址方言：电气面板只有一个地址框，协议知识必须全在 provider 的声明里，
// 否则"加一个协议"又要去改面板代码。
async Task SectionD()
{
    var mb = ProtocolRegistry.Find("modbus_tcp")!.Descriptor;
    var s7 = ProtocolRegistry.Find("siemens_s7")!.Descriptor;

    var coil = mb.ResolvePoint("coil5");
    Check(coil is { ReadOperation: "read_coils", WriteOperation: "write_coil", Address: "5" },
        "D1 Modbus COIL 方言 → 读线圈/写线圈 + 零基偏移", coil == null ? "(未识别)" : $"{coil.ReadOperation}/{coil.WriteOperation}@{coil.Address}");

    var di = mb.ResolvePoint("DI7");
    Check(di is { ReadOperation: "read_discrete_inputs" } && di.IsReadOnly,
        "D2 离散输入只读：面板据此拒绝写点", di?.ReadOnlyMessage ?? "(未识别)");

    var hr = mb.ResolvePoint("4x9");
    Check(hr is { ReadOperation: "read_holding_registers", WriteOperation: "write_register", Address: "9" },
        "D3 传统区域号 4x 也认（保持寄存器可写）", hr?.Address ?? "(未识别)");

    Check(mb.ResolvePoint("IR3") is { ReadOperation: "read_input_registers" } r && r.IsReadOnly,
        "D4 输入寄存器只读", mb.ResolvePoint("IR3")?.ReadOnlyMessage ?? "(未识别)");

    Check(mb.ResolvePoint("DB10.DBX18.0") == null, "D5 Modbus 链路不认 S7 写法（映射检查能报错）",
        mb.ResolvePoint("DB10.DBX18.0")?.Raw ?? "(按预期返回 null)");

    var dbBit = s7.ResolvePoint("DB10.X18.0");
    Check(dbBit is { Address: "DB10.DBX18.0", ReadOperation: "read", WriteOperation: "write" },
        "D6 S7 现场写法归一成标准地址后交给 read/write", dbBit?.Address ?? "(未识别)");

    Check(s7.ResolvePoint("I0.1") is { ReadOperation: "read" } i && i.IsReadOnly,
        "D7 S7 输入区只读", s7.ResolvePoint("I0.1")?.ReadOnlyMessage ?? "(未识别)");
    Check(s7.ResolvePoint("MW10") is { WriteOperation: "write" }, "D8 S7 标志区字可写",
        s7.ResolvePoint("MW10")?.Label ?? "(未识别)");
    Check(s7.ResolvePoint("COIL5") == null, "D9 S7 链路不认 Modbus 写法",
        s7.ResolvePoint("COIL5")?.Raw ?? "(按预期返回 null)");

    Check(mb.NormalizeAddress(" hr42 ") == "HR42" && s7.NormalizeAddress("B7.B3") == "DB7.DBB3",
        "D10 地址归一由描述子提供（面板不再自带协议正则）",
        $"{mb.NormalizeAddress(" hr42 ")} | {s7.NormalizeAddress("B7.B3")}");

    var probe = ProtocolRegistry.Find("probe_x")?.Descriptor ?? new ProbeProvider().Descriptor;
    Check(probe.ResolvePoint("COIL5") == null && probe.PointDialects.Length == 0,
        "D11 没声明方言的协议不参与点位寻址（面板据此提示而非硬试）", probe.Key);

    // 批量建映射（"从画布导入元件"）顺排的地址：模板由 provider 声明，且必须能被自己的方言解析
    var mbAuto = mb.SuggestAddress(0);
    var s7Auto = s7.SuggestAddress(3);
    Check(!string.IsNullOrEmpty(mbAuto) && mb.ResolvePoint(mbAuto) is { WriteOperation: "write_coil" }
          && !string.IsNullOrEmpty(s7Auto) && s7.ResolvePoint(s7Auto) is { WriteOperation: "write" },
        "D12 顺排地址模板可解析且可写（换协议不改宿主代码）", $"{mbAuto} | {s7Auto}");
    Check(probe.SuggestAddress(0).Length == 0,
        "D13 未声明模板的协议不自动排地址（面板提示用户手填）", "(空)");
}

/// <summary>只用于验证"加协议 = 写一个 provider 类 + 注册一次"的占位协议（不进静态构造）。</summary>
internal sealed class ProbeProvider : IProtocolProvider
{
    public ProtocolDescriptor Descriptor { get; } = new()
    {
        Key = "probe_x",
        DisplayName = "探针协议",
        Icon = "🧪",
        Color = "#999999",
        Summary = "验证注册表可扩展性",
        Operations = new[]
        {
            new ProtocolOperation { Key = "ping", Label = "探活", NeedsConnection = false },
        },
    };

    public Task<ProtocolResult> ExecuteAsync(ProtocolCall call, IProtocolSessionScope scope, CancellationToken ct = default)
        => Task.FromResult(ProtocolResult.Ok("探针协议 探活 = pong", "pong"));
}
