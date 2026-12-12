using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using NModbus;
using NModbus.Data;

namespace ProtocolKit.Providers;

/// <summary>
/// Modbus TCP：主站读写对端点位，或本机起从站仿真扮演"被网关采集的现场设备"。
/// 地址一律零基偏移，区域由操作名决定 —— 不做 40001 传统寻址的隐式换算，
/// 猜换算会把"读错点"变成一条静默通过的断言。
/// </summary>
public sealed class ModbusTcpProvider : IProtocolProvider
{
    /// <summary>NModbus 硬校验单次 1~125 点，超了要报配置错而不是让库抛 ArgumentException。</summary>
    private const int MaxPoints = 125;

    private static readonly string[] ValueTypes = { "UInt16", "Int16", "UInt32", "Int32", "Float32" };

    public ProtocolDescriptor Descriptor { get; } = new()
    {
        Key = "modbus_tcp",
        DisplayName = "Modbus TCP",
        Icon = "🏭",
        Color = "#F97316",
        Category = "接口",
        Aliases = new[] { "modbus", "modbustcp", "mbtcp" },
        Summary = "读写对端 Modbus 点位；simulate 起本机从站仿真，让数采网关来采集。",
        AddressHint = "地址是零基偏移，区域看操作名：线圈 00001→address 0，保持寄存器 40001→address 0。" +
                      "跨寄存器 32 位值默认 ABCD，网关按 CDAB 下发时勾 wordSwap。",
        ConnectionParams = new[]
        {
            P("host", "对端 IP", ProtocolParamKind.Text, "127.0.0.1", true, placeholder: "仿真监听用 0.0.0.0"),
            P("port", "端口", ProtocolParamKind.Int, "502", true),
            P("unitId", "从站地址", ProtocolParamKind.Int, "1", true),
        },
        DefaultConnectionName = "modbus1",
        // 面板/编址只有一个地址框：区域由前缀决定，偏移一律零基（数字直接进报文）
        AddressNormalizer = static a => a.Trim().Replace(" ", "").ToUpperInvariant(),
        PointDialects = new[]
        {
            new ProtocolPointDialect { Pattern = @"^(?:COIL|CO|C)(\d{1,5})$", AddressGroup = 1, Label = "线圈", ReadOperation = "read_coils", WriteOperation = "write_coil" },
            new ProtocolPointDialect { Pattern = @"^(?:DISCRETE|DI)(\d{1,5})$", AddressGroup = 1, Label = "离散输入", ReadOperation = "read_discrete_inputs" },
            new ProtocolPointDialect { Pattern = @"^(?:HOLDING|HR|4X)(\d{1,5})$", AddressGroup = 1, Label = "保持寄存器", ReadOperation = "read_holding_registers", WriteOperation = "write_register" },
            new ProtocolPointDialect { Pattern = @"^(?:INPUT|IR|3X)(\d{1,5})$", AddressGroup = 1, Label = "输入寄存器", ReadOperation = "read_input_registers" },
        },
        // 可写位区域顺排（线圈）：批量建映射时用它生成占位地址
        AddressTemplate = "COIL{0}",
        Operations = new[]
        {
            new ProtocolOperation { Key = "connect", Label = "建立连接", Params = new[] { P("host", "对端 IP", ProtocolParamKind.Text, "127.0.0.1"), P("port", "端口", ProtocolParamKind.Int, "502"), P("unitId", "从站地址", ProtocolParamKind.Int, "1") } },
            ReadOp("read_coils", "读线圈", "0x"),
            ReadOp("read_discrete_inputs", "读离散输入", "1x（只读）"),
            RegOp("read_holding_registers", "读保持寄存器", "4x"),
            RegOp("read_input_registers", "读输入寄存器", "3x（只读）"),
            new ProtocolOperation
            {
                Key = "write_coil", Label = "写线圈", Hint = "位值接受 0/1/true/false/on/off",
                Params = new[] { Addr(), Count(), P("value", "写入值", ProtocolParamKind.Text, "1", true) },
            },
            new ProtocolOperation
            {
                Key = "write_register", Label = "写寄存器",
                Params = new[] { Addr(), Count(), P("value", "写入值", ProtocolParamKind.Text, "1", true), ValueType(), WordSwap() },
            },
            new ProtocolOperation
            {
                Key = "simulate", Label = "从站仿真（被采集）", NeedsConnection = false,
                Hint = "本机监听，扮演现场设备给网关采集",
                Params = new[] { P("host", "监听 IP", ProtocolParamKind.Text, "127.0.0.1", true), P("port", "端口", ProtocolParamKind.Int, "502", true), P("unitId", "从站地址", ProtocolParamKind.Int, "1"), P("preset", "预置值", ProtocolParamKind.Multiline, "", placeholder: "HR42=1234, CO5=1, DI7=1") },
            },
            new ProtocolOperation { Key = "disconnect", Label = "断开", NeedsConnection = false, Params = Array.Empty<ProtocolParam>() },
        },
    };

    private static ProtocolParam P(
        string key, string label, ProtocolParamKind kind, string def = "", bool required = false,
        string[]? options = null, string placeholder = "", string hint = "")
        => new()
        {
            Key = key, Label = label, Kind = kind, Default = def, Required = required,
            Options = options ?? Array.Empty<string>(), Placeholder = placeholder, Hint = hint,
        };

    private static ProtocolParam Addr() => P("address", "地址（零基偏移）", ProtocolParamKind.Int, "0", true);

    /// <summary>点数留空＝由数据类型决定宽度；显式填小了仍会在配置期被拦下。</summary>
    private static ProtocolParam Count() =>
        P("count", "点数", ProtocolParamKind.Int, "",
            hint: "留空＝1 点；选 32 位数据类型时自动读满 2 个寄存器");
    private static ProtocolParam ValueType() => P("valueType", "数据类型", ProtocolParamKind.Enum, "UInt16", options: ValueTypes);
    private static ProtocolParam WordSwap() => P("wordSwap", "CDAB 字交换", ProtocolParamKind.Bool, "false");

    private static ProtocolOperation ReadOp(string key, string label, string regionHint) => new()
    {
        Key = key, Label = label, Hint = $"区域 {regionHint}，点数上限 {MaxPoints}",
        Params = new[] { Addr(), Count() },
    };

    private static ProtocolOperation RegOp(string key, string label, string regionHint) => new()
    {
        Key = key, Label = label, Hint = $"区域 {regionHint}，点数上限 {MaxPoints}",
        Params = new[] { Addr(), Count(), ValueType(), WordSwap() },
    };

    // ── 会话 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 一个连接名只存一种形态：主站（TestStudio 主动读写，验网关转出的点位）
    /// 或从站仿真（本机监听被网关采集，把已知量喂进去）。两个方向缺一个就只能验配置、验不了数据。
    /// </summary>
    private sealed class Session : IDisposable
    {
        public IModbusMaster? Master { get; }
        public TcpClient? Tcp { get; }
        public byte UnitId { get; }
        public IModbusTcpSlaveNetwork? SimNetwork { get; }
        public TcpListener? Listener { get; }
        public CancellationTokenSource? SimCts { get; }

        /// <summary>NModbus 主站非线程安全：Parallel 分支/轮询会并发打同一条连接 ⇒ 串行化。</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Session(IModbusMaster master, TcpClient tcp, byte unitId)
        {
            Master = master;
            Tcp = tcp;
            UnitId = unitId;
        }

        public Session(IModbusTcpSlaveNetwork simNetwork, TcpListener listener, CancellationTokenSource simCts)
        {
            SimNetwork = simNetwork;
            Listener = listener;
            SimCts = simCts;
        }

        public bool IsMaster => Master != null;
        public bool Alive => Master == null || Tcp?.Connected == true;

        public void Dispose()
        {
            try { SimCts?.Cancel(); } catch { }
            try { SimNetwork?.Dispose(); } catch { }
            try { Listener?.Stop(); } catch { }
            try { Master?.Dispose(); } catch { }
            try { Tcp?.Dispose(); } catch { }
            try { Gate.Dispose(); } catch { }
        }
    }

    /// <summary>NModbus 的 PointSource：读没写过的点回 0、写越界自动扩容。</summary>
    private sealed class SimDataStore : ISlaveDataStore
    {
        public IPointSource<bool> CoilDiscretes { get; } = new PointSource<bool>();
        public IPointSource<bool> CoilInputs { get; } = new PointSource<bool>();
        public IPointSource<ushort> HoldingRegisters { get; } = new PointSource<ushort>();
        public IPointSource<ushort> InputRegisters { get; } = new PointSource<ushort>();
    }

    // ── 执行 ────────────────────────────────────────────────────────────────

    public async Task<ProtocolResult> ExecuteAsync(
        ProtocolCall call, IProtocolSessionScope scope, CancellationToken ct = default)
    {
        string name = string.IsNullOrWhiteSpace(call.ConnectionName) ? "default" : call.ConnectionName.Trim();
        string key = ProtocolSessionKey.For(Descriptor.Key, name);

        switch (call.Operation.ToLowerInvariant())
        {
            case "connect":
            {
                scope.Close(key);
                try
                {
                    var session = await ConnectMasterAsync(call, ct);
                    scope.Register(key, session);
                    return ProtocolResult.Ok(
                        $"Modbus 主站已连接 | {name} | {call.Param("host")}:{call.Param("port")} | 从站地址 {session.UnitId}");
                }
                catch (OperationCanceledException) { throw; }
                catch (InvalidOperationException ex) { return ProtocolResult.Fail(ex.Message); }
                catch (Exception ex) when (IsLinkFailure(ex))
                {
                    return ProtocolResult.Fail($"Modbus 建链失败：{ex.Message}");
                }
            }

            case "read_coils":
            case "read_discrete_inputs":
            {
                bool coils = call.Operation.Contains("coils", StringComparison.OrdinalIgnoreCase);
                var args = ReadArgs(call);
                if (args.Error != null) return ProtocolResult.Fail(args.Error);

                var link = await MasterAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Link!;

                var bits = await GuardAsync(sess, call.TimeoutMs, ct,
                    () => coils
                        ? sess.Master!.ReadCoilsAsync(sess.UnitId, args.Start, args.Count)
                        : sess.Master!.ReadInputsAsync(sess.UnitId, args.Start, args.Count),
                    coils ? "读线圈" : "读离散输入",
                    () => scope.Close(key));
                if (bits.Error != null) return ProtocolResult.Fail(bits.Error);

                string raw = string.Join(",", bits.Value!.Select(b => b ? "1" : "0"));
                return OkBits(raw, bits.Value!, coils ? "线圈" : "离散输入", args.Start);
            }

            case "read_holding_registers":
            case "read_input_registers":
            {
                bool holding = call.Operation.Contains("holding", StringComparison.OrdinalIgnoreCase);
                var args = ReadArgs(call);
                if (args.Error != null) return ProtocolResult.Fail(args.Error);

                string valueType = NormalizeValueType(call.Param("valueType", "UInt16"), out string typeError);
                if (typeError.Length > 0) return ProtocolResult.Fail(typeError);
                args = EnsureRegisterCount(call, args, RegistersFor(valueType), valueType);
                if (args.Error != null) return ProtocolResult.Fail(args.Error);

                var link = await MasterAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Link!;

                var regs = await GuardAsync(sess, call.TimeoutMs, ct,
                    () => holding
                        ? sess.Master!.ReadHoldingRegistersAsync(sess.UnitId, args.Start, args.Count)
                        : sess.Master!.ReadInputRegistersAsync(sess.UnitId, args.Start, args.Count),
                    holding ? "读保持寄存器" : "读输入寄存器",
                    () => scope.Close(key));
                if (regs.Error != null) return ProtocolResult.Fail(regs.Error);

                bool swap = call.ParamBool("wordSwap", false);
                return OkRegisters(string.Join(",", regs.Value!), regs.Value!,
                    holding ? "保持寄存器" : "输入寄存器", valueType, swap, args.Start);
            }

            case "write_coil":
            {
                var args = ReadArgs(call, requireValue: true);
                if (args.Error != null) return ProtocolResult.Fail(args.Error);
                if (!TryParseBit(call.Param("value"), out bool bit, out string bitError))
                    return ProtocolResult.Fail(bitError);

                var link = await MasterAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Link!;

                var done = await GuardAsync(sess, call.TimeoutMs, ct,
                    async () => { await sess.Master!.WriteSingleCoilAsync(sess.UnitId, args.Start, bit); return 0; },
                    "写线圈", () => scope.Close(key));
                if (done.Error != null) return ProtocolResult.Fail(done.Error);
                return ProtocolResult.Ok($"Modbus 线圈[{args.Start}] ← {(bit ? 1 : 0)}", bit ? "1" : "0");
            }

            case "write_register":
            {
                var args = ReadArgs(call, requireValue: true);
                if (args.Error != null) return ProtocolResult.Fail(args.Error);
                string valueType = NormalizeValueType(call.Param("valueType", "UInt16"), out string typeError);
                if (typeError.Length > 0) return ProtocolResult.Fail(typeError);

                bool swap = call.ParamBool("wordSwap", false);
                var regs = EncodeValue(call.Param("value"), valueType, swap, out string encodeError);
                if (encodeError.Length > 0) return ProtocolResult.Fail(encodeError);
                args = EnsureRegisterCount(call, args, regs.Length, valueType);
                if (args.Error != null) return ProtocolResult.Fail(args.Error);

                var link = await MasterAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Link!;

                string what = regs.Length == 1 ? "写单寄存器" : "写多寄存器";
                var done = await GuardAsync(sess, call.TimeoutMs, ct,
                    async () =>
                    {
                        if (regs.Length == 1)
                            await sess.Master!.WriteSingleRegisterAsync(sess.UnitId, args.Start, regs[0]);
                        else
                            await sess.Master!.WriteMultipleRegistersAsync(sess.UnitId, args.Start, regs);
                        return 0;
                    }, what, () => scope.Close(key));
                if (done.Error != null) return ProtocolResult.Fail(done.Error);

                return ProtocolResult.Ok(
                    $"Modbus {valueType}[{args.Start}] ← {call.Param("value")}（寄存器 {string.Join(",", regs)}）",
                    call.Param("value"));
            }

            case "simulate":
                return await SimulateAsync(scope, key, call, ct);

            case "disconnect":
            case "close":
                scope.Close(key);
                return ProtocolResult.Ok($"Modbus 已断开 | 连接名: {name}");

            default:
                return ProtocolResult.Fail($"未知的 Modbus 操作: {call.Operation}");
        }
    }

    private static ProtocolResult OkBits(string raw, bool[] bits, string region, ushort start)
    {
        var r = ProtocolResult.Ok($"Modbus {region}[{start}..+{bits.Length}] = {Truncate(raw)}", raw, raw);
        r.Outputs["decoded"] = raw;
        r.Outputs["values"] = raw;
        return r;
    }

    private static ProtocolResult OkRegisters(
        string raw, ushort[] regs, string region, string valueType, bool swap, ushort start)
    {
        string decoded = DecodeValue(regs, valueType, swap);
        var r = ProtocolResult.Ok(
            $"Modbus {region}[{start}..+{regs.Length}] = {Truncate(raw)}" + (decoded == raw ? "" : $" | {valueType} = {decoded}"),
            raw, raw);
        // 原始寄存器序列留在 Text 里：断言一般只比解出来的工程值，排查字节序时还得看原文
        r.Outputs["decoded"] = decoded;
        r.Outputs["values"] = raw;
        return r;
    }

    // ── 批量读（PLC 面板轮询用）────────────────────────────────────────────
    // 轮询是"每个周期把整表点位读一遍"，逐点打报文会把现场设备打爆 ⇒ 同区域按地址合并成
    // 尽量少的连续区间（单请求 ≤125 点）。这个知识属于协议本身，所以放在 provider 而不是宿主。

    public async Task<Dictionary<string, ProtocolResult>> ExecuteBatchAsync(
        IEnumerable<(string Key, ProtocolCall Call)> items,
        IProtocolSessionScope scope,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, ProtocolResult>(StringComparer.OrdinalIgnoreCase);
        var list = items.ToList();
        if (list.Count == 0) return result;

        if (list.Any(i => !IsBitRead(i.Call.Operation) && !IsRegisterRead(i.Call.Operation)))
            return await ProtocolBatch.RunSequential(this, list, scope, ct);

        string conn = list[0].Call.ConnectionName;
        string sessionKey = ProtocolSessionKey.For(Descriptor.Key, conn);
        var first = list[0].Call;

        // 只读区（线圈/离散输入/寄存器）可以合并；混合多个连接名的批量先退化，别把两条链路混成一条
        if (list.Any(i => !string.Equals(i.Call.ConnectionName, conn, StringComparison.OrdinalIgnoreCase)))
            return await ProtocolBatch.RunSequential(this, list, scope, ct);

        var link = await MasterAsync(scope, sessionKey, first, ct);
        if (link.Error != null)
        {
            foreach (var (key, _) in list) result[key] = ProtocolResult.Fail(link.Error);
            return result;
        }
        var session = link.Link!;

        foreach (var group in list.GroupBy(i => i.Call.Operation.ToLowerInvariant()))
        {
            bool bitRead = IsBitRead(group.Key);
            var entries = group
                .Select(i => (i.Key, Start: ParseAddrOrMinus(i.Call), Call: i.Call))
                .Where(i => i.Start >= 0)
                .OrderBy(i => i.Start)
                .ToList();
            foreach (var bad in group.Select(i => (i.Key, Start: ParseAddrOrMinus(i.Call), i.Call))
                         .Where(i => i.Start < 0))
                result[bad.Key] = ProtocolResult.Fail($"Modbus 批量读：地址无效 [{bad.Call.Param("address")}]");

            foreach (var chunk in Chunk(entries))
            {
                var lo = chunk[0].Start;
                var hi = chunk[^1].Start;
                ushort count = (ushort)(hi - lo + 1);
                if (bitRead)
                {
                    bool coils = group.Key.Contains("coils");
                    var bits = await GuardAsync(session, first.TimeoutMs, ct,
                        () => coils
                            ? session.Master!.ReadCoilsAsync(session.UnitId, (ushort)lo, count)
                            : session.Master!.ReadInputsAsync(session.UnitId, (ushort)lo, count),
                        coils ? "读线圈" : "读离散输入",
                        () => scope.Close(sessionKey));
                    foreach (var e in chunk)
                        result[e.Key] = bits.Error != null
                            ? ProtocolResult.Fail(bits.Error)
                            : OkBits(string.Join(",", new[] { bits.Value![e.Start - lo] ? "1" : "0" }),
                                new[] { bits.Value![e.Start - lo] }, coils ? "线圈" : "离散输入", (ushort)e.Start);
                }
                else
                {
                    bool holding = group.Key.Contains("holding");
                    var regs = await GuardAsync(session, first.TimeoutMs, ct,
                        () => holding
                            ? session.Master!.ReadHoldingRegistersAsync(session.UnitId, (ushort)lo, count)
                            : session.Master!.ReadInputRegistersAsync(session.UnitId, (ushort)lo, count),
                        holding ? "读保持寄存器" : "读输入寄存器",
                        () => scope.Close(sessionKey));
                    foreach (var e in chunk)
                    {
                        if (regs.Error != null) { result[e.Key] = ProtocolResult.Fail(regs.Error); continue; }
                        var one = new[] { regs.Value![e.Start - lo] };
                        string vt = NormalizeValueType(e.Call.Param("valueType", "UInt16"), out _);
                        result[e.Key] = OkRegisters(string.Join(",", one), one,
                            holding ? "保持寄存器" : "输入寄存器", vt,
                            e.Call.ParamBool("wordSwap", false), (ushort)e.Start);
                    }
                }
            }
        }
        return result;
    }

    private static bool IsBitRead(string? op)
        => op != null && (op.Equals("read_coils", StringComparison.OrdinalIgnoreCase)
            || op.Equals("read_discrete_inputs", StringComparison.OrdinalIgnoreCase));

    private static bool IsRegisterRead(string? op)
        => op != null && (op.Equals("read_holding_registers", StringComparison.OrdinalIgnoreCase)
            || op.Equals("read_input_registers", StringComparison.OrdinalIgnoreCase));

    private static int ParseAddrOrMinus(ProtocolCall call)
        => ushort.TryParse(call.Param("address", "-1"), out var a) ? a : -1;

    private static List<List<(string Key, int Start, ProtocolCall Call)>> Chunk(
        List<(string Key, int Start, ProtocolCall Call)> ordered)
    {
        var chunks = new List<List<(string Key, int Start, ProtocolCall Call)>>();
        var cur = new List<(string Key, int Start, ProtocolCall Call)>();
        foreach (var it in ordered)
        {
            // 跨度超 125 点就切段（同址重复映射不增加跨度，无需去重）
            if (cur.Count > 0 && it.Start - cur[0].Start + 1 > MaxPoints)
            {
                chunks.Add(cur);
                cur = new List<(string Key, int Start, ProtocolCall Call)>();
            }
            cur.Add(it);
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }

    // ── 会话与调用守护 ─────────────────────────────────────────────────────

    private async Task<(string? Error, Session? Link)> MasterAsync(
        IProtocolSessionScope scope, string key, ProtocolCall call, CancellationToken ct)
    {
        if (scope.TryGet<Session>(key, out var existing))
        {
            if (existing!.IsMaster) return (null, existing);
            return ($"连接名 [{call.ConnectionName}] 当前是 Modbus 从站仿真；主站读写请另起一个连接名（仿真要留给网关采集）", null);
        }

        try
        {
            // 建链放在工厂里：并发/重连由作用域统一管，失败的诊断文案在这里收口，
            // 调用方（流程节点 / 用例步骤 / 面板）拿到的都是同一句人话。
            var link = await scope.GetOrCreateAsync(
                key, () => ConnectMasterAsync(call, ct), s => s.Alive && s.IsMaster);
            return (null, link);
        }
        catch (OperationCanceledException) { throw; }
        catch (InvalidOperationException ex) { return (ex.Message, null); }
        catch (Exception ex) when (IsLinkFailure(ex))
        {
            return ($"Modbus 建链失败：{ex.Message}", null);
        }
    }

    /// <summary>建链失败的可读异常（取消不在内：那是整个流程停了，不是这条链路的问题）。</summary>
    private static bool IsLinkFailure(Exception ex)
        => ex is InvalidOperationException or SocketException or IOException
            or TimeoutException or ArgumentException;

    private async Task<Session> ConnectMasterAsync(ProtocolCall call, CancellationToken ct)
    {
        string host = call.Param("host", "127.0.0.1");
        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException("Modbus 未配置对端地址");
        int port = call.ParamInt("port", 502);
        if (port is <= 0 or > 65535)
            throw new InvalidOperationException($"Modbus 端口无效: {port}");
        byte unit = ParseUnit(call);

        var tcp = new TcpClient { NoDelay = true };
        IModbusMaster? master = null;
        try
        {
            await tcp.ConnectAsync(host, port, ct).AsTask()
                .WaitAsync(TimeSpan.FromMilliseconds(Math.Max(call.TimeoutMs, 1000)), ct);
            master = new ModbusFactory().CreateMaster(tcp);
            return new Session(master, tcp, unit);
        }
        catch
        {
            try { master?.Dispose(); } catch { }
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 主站调用统一守护：串行化 + 超时（NModbus 走异步读，TcpClient.ReceiveTimeout 不生效，只能自己限时）。
    /// 超时/断链 ⇒ 让调用方丢掉会话，下一次按配置自动重连；
    /// 从站的异常响应（非法地址、不支持的功能码）连接本身是好的 ⇒ 只报错不清链路。
    /// </summary>
    private static async Task<(T? Value, string? Error)> GuardAsync<T>(
        Session session, int timeoutMs, CancellationToken ct,
        Func<Task<T>> action, string what, Action onLinkDead)
    {
        await session.Gate.WaitAsync(ct);
        try
        {
            return (await action().WaitAsync(TimeSpan.FromMilliseconds(Math.Max(timeoutMs, 500)), ct), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (SlaveException ex)
        {
            return (default, $"Modbus {what} 被从站拒绝（{ex.SlaveExceptionCode}，功能码 {ex.FunctionCode}）：{ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
        {
            onLinkDead();
            return (default,
                $"Modbus {what} 失败：{timeoutMs}ms 内没有得到 [{session.UnitId}] 的有效应答（{ex.GetType().Name}: {ex.Message}）。" +
                "常见原因：从站地址不对、该点位在网关侧未启用、对端把连接占了（Modbus TCP 从站常限单连接）。");
        }
        catch (Exception ex)
        {
            return (default, $"Modbus {what} 失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { session.Gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<ProtocolResult> SimulateAsync(
        IProtocolSessionScope scope, string key, ProtocolCall call, CancellationToken ct)
    {
        scope.Close(key);
        string bindHost = call.Param("host", "127.0.0.1");
        if (!IPAddress.TryParse(bindHost, out var ip))
            return ProtocolResult.Fail(
                $"Modbus 仿真监听地址需是 IP（本机测试用 127.0.0.1，让网关从局域网连进来用 0.0.0.0），当前 [{bindHost}]");
        int port = call.ParamInt("port", 502);
        if (port is <= 0 or > 65535) return ProtocolResult.Fail($"Modbus 端口无效: {port}");

        byte unit = ParseUnit(call);
        var store = new SimDataStore();
        if (!TryApplyPreset(store, call.Param("preset"), out int presetCount, out string presetError))
            return ProtocolResult.Fail(presetError);

        var listener = new TcpListener(ip, port);
        try { listener.Start(); }
        catch (SocketException ex)
        {
            return ProtocolResult.Fail($"Modbus 仿真监听 {bindHost}:{port} 失败：{ex.Message}（端口被占用？）");
        }

        CancellationTokenSource? cts = null;
        IModbusTcpSlaveNetwork? network = null;
        try
        {
            var factory = new ModbusFactory();
            network = factory.CreateSlaveNetwork(listener);
            network.AddSlave(factory.CreateSlave(unit, store));
            cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var session = new Session(network, listener, cts);
            scope.Register(key, session);
            _ = ListenAsync(session);       // 后台接采集请求，不阻塞调用方
            return ProtocolResult.Ok($"Modbus 从站仿真已启动 | {bindHost}:{port} | 从站地址 {unit}" +
                (presetCount > 0 ? $" | 预置 {presetCount} 项" : " | 数据区全 0"));
        }
        catch (Exception ex)
        {
            try { cts?.Cancel(); } catch { }
            try { network?.Dispose(); } catch { }
            listener.Stop();
            return ProtocolResult.Fail($"Modbus 仿真启动失败：{ex.Message}");
        }
    }

    private static async Task ListenAsync(Session session)
    {
        try
        {
            if (session.SimNetwork != null && session.SimCts != null)
                await session.SimNetwork.ListenAsync(session.SimCts.Token);
        }
        catch
        {
            // 断开或整体取消：仿真生命周期由 disconnect 与作用域释放统一收口，不该从这里炸出去
        }
    }

    // ── 参数校验与编解码 ───────────────────────────────────────────────────

    private static (ushort Start, ushort Count, string? Error) ReadArgs(ProtocolCall call, bool requireValue = false)
    {
        if (requireValue && string.IsNullOrWhiteSpace(call.Param("value")))
            return (0, 0, "Modbus 写入值为空");
        if (!ushort.TryParse(call.Param("address", "0"), out var start))
            return (0, 0, $"Modbus 地址（零基偏移）需在 0~65535，当前 [{call.Param("address")}]");
        if (!ushort.TryParse(call.Param("count", "1"), out var count) || count is < 1 or > MaxPoints)
            return (0, 0, $"Modbus 点数需在 1~{MaxPoints}（协议单次上限），当前 [{call.Param("count", "1")}]");
        return (start, count, null);
    }

    private static byte ParseUnit(ProtocolCall call)
    {
        int unit = call.ParamInt("unitId", 1);
        if (unit is < 0 or > 247)
            throw new InvalidOperationException($"Modbus 从站地址（Unit ID）需在 0~247，当前 {unit}");
        return (byte)unit;
    }

    private static string NormalizeValueType(string? raw, out string error)
    {
        string v = (raw ?? "").Trim();
        foreach (var t in ValueTypes)
            if (t.Equals(v, StringComparison.OrdinalIgnoreCase)) { error = ""; return t; }
        error = $"Modbus 数据类型无效: [{v}]（支持 {string.Join(" / ", ValueTypes)}）";
        return ValueTypes[0];
    }

    private static int RegistersFor(string valueType)
        => valueType is "UInt32" or "Int32" or "Float32" ? 2 : 1;

    /// <summary>
    /// 32 位类型要吃掉多个寄存器：点数留空就按类型自动补齐（用户与 AI 通常只写"读个 Float32"），
    /// 显式填了却不够则视为配置写错，直接拦下。
    /// </summary>
    private static (ushort Start, ushort Count, string? Error) EnsureRegisterCount(
        ProtocolCall call, (ushort Start, ushort Count, string? Error) args, int need, string valueType)
    {
        if (args.Count >= need) return args;
        if (string.IsNullOrWhiteSpace(call.Param("count")))
            return (args.Start, (ushort)need, null);
        return (args.Start, args.Count,
            $"Modbus {valueType} 需要 {need} 个寄存器，点数只填了 {args.Count}");
    }

    /// <summary>写入值 → 寄存器。跨寄存器 32 位值默认 ABCD（高字在前），网关下发 CDAB 时勾 wordSwap。</summary>
    private static ushort[] EncodeValue(string raw, string valueType, bool wordSwap, out string error)
    {
        string v = (raw ?? "").Trim();
        error = "";
        switch (valueType)
        {
            case "UInt16" when ushort.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u16):
                return new[] { u16 };
            case "Int16" when short.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i16):
                return new[] { unchecked((ushort)i16) };
            case "UInt32" when uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u32):
                return Split32(u32, wordSwap);
            case "Int32" when int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i32):
                return Split32(unchecked((uint)i32), wordSwap);
            case "Float32" when float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f):
                return Split32(unchecked((uint)BitConverter.SingleToInt32Bits(f)), wordSwap);
            default:
                // 非法写入值属于配置错误：回文案而不是抛异常，宿主才能把它写进节点结果与报告
                error = $"Modbus 写入值 [{v}] 不是合法的 {valueType}";
                return Array.Empty<ushort>();
        }
    }

    private static ushort[] Split32(uint value, bool wordSwap)
    {
        ushort hi = (ushort)(value >> 16);
        ushort lo = (ushort)(value & 0xFFFF);
        return wordSwap ? new[] { lo, hi } : new[] { hi, lo };
    }

    private static string DecodeValue(ushort[] regs, string valueType, bool wordSwap)
    {
        if (RegistersFor(valueType) > regs.Length) return string.Join(",", regs);
        switch (valueType)
        {
            case "Int16":
                return string.Join(",", regs.Select(r => unchecked((short)r)));
            case "UInt32":
                return Join32(regs, wordSwap).ToString();
            case "Int32":
                return unchecked((int)Join32(regs, wordSwap)).ToString();
            case "Float32":
                return BitConverter.Int32BitsToSingle(unchecked((int)Join32(regs, wordSwap)))
                    .ToString("0.######", CultureInfo.InvariantCulture);
            default:
                return string.Join(",", regs);
        }
    }

    private static uint Join32(ushort[] regs, bool wordSwap)
    {
        ushort hi = wordSwap ? regs[1] : regs[0];
        ushort lo = wordSwap ? regs[0] : regs[1];
        return ((uint)hi << 16) | lo;
    }

    private static bool TryParseBit(string? raw, out bool value, out string error)
    {
        value = false;
        error = "";
        switch ((raw ?? "").Trim().ToLowerInvariant())
        {
            case "1": case "true": case "on": case "yes": value = true; return true;
            case "0": case "false": case "off": case "no": return true;
            default: error = $"Modbus 位值需要 0/1/true/false/on/off，当前 [{raw}]"; return false;
        }
    }

    /// <summary>
    /// 仿真预置值："HR42=1234, CO5=1"（HR 保持寄存器 / IR 输入寄存器 / CO 线圈 / DI 离散输入）。
    /// 寄存器只收原始 ushort —— 要预置浮点请写两个寄存器，或改用 write_register（那里有类型解释）。
    /// </summary>
    private static bool TryApplyPreset(SimDataStore store, string? preset, out int applied, out string error)
    {
        applied = 0;
        error = "";
        if (string.IsNullOrWhiteSpace(preset)) return true;

        foreach (Match m in Regex.Matches(preset, @"(?<region>HR|IR|CO|DI)(?<addr>\d+)\s*=\s*(?<val>[^,;\r\n]+)",
                     RegexOptions.IgnoreCase))
        {
            if (!int.TryParse(m.Groups["addr"].Value, out var addr) || addr is < 0 or > 65535)
            {
                error = $"Modbus 仿真预置地址超出 0~65535: {m.Value.Trim()}";
                return false;
            }
            var start = (ushort)addr;
            string val = m.Groups["val"].Value.Trim();

            switch (m.Groups["region"].Value.ToUpperInvariant())
            {
                case "HR":
                    if (!ushort.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hr))
                    {
                        error = $"Modbus 仿真预置 [{m.Value.Trim()}] 的寄存器值需要 0~65535 的整数，当前 [{val}]";
                        return false;
                    }
                    store.HoldingRegisters.WritePoints(start, new[] { hr });
                    break;
                case "IR":
                    if (!ushort.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ir))
                    {
                        error = $"Modbus 仿真预置 [{m.Value.Trim()}] 的寄存器值需要 0~65535 的整数，当前 [{val}]";
                        return false;
                    }
                    store.InputRegisters.WritePoints(start, new[] { ir });
                    break;
                case "CO":
                    if (!TryParseBit(val, out var co, out string coErr)) { error = coErr; return false; }
                    store.CoilDiscretes.WritePoints(start, new[] { co });
                    break;
                default:
                    if (!TryParseBit(val, out var di, out string diErr)) { error = diErr; return false; }
                    store.CoilInputs.WritePoints(start, new[] { di });
                    break;
            }
            applied++;
        }
        if (applied == 0)
        {
            error = $"Modbus 仿真预置没有一项能识别: [{preset}]（格式 HR42=1234 / CO5=1，逗号分隔）";
            return false;
        }
        return true;
    }

    private static string Truncate(string s, int max = 120)
        => s.Length <= max ? s : s[..max] + "…";
}
