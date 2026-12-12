using System.Collections;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using S7.Net;

namespace ProtocolKit.Providers;

/// <summary>
/// 西门子 S7（S7netplus）：读写 PLC 的位/字节/字/双字。
/// 地址沿用现场写法（DB10.X18.0、DB10.B18、Q0.0、MW10…），进来先归一成 S7 标准语法；
/// 类型缺省按地址前缀推断（DBX→Bool、DBB→Byte、DBW→Word、DBD→按值形态），
/// 只有想跨类型解释（同一个 DBD 既要看原始 DWord 又要看 Real）才显式填 valueType。
/// </summary>
public sealed class SiemensS7Provider : IProtocolProvider
{
    /// <summary>单次 ReadBytes 的字节上限：S7 大报文会被 CPU 按 PDU 拆分，跨度太大反而更容易超时。</summary>
    private const int MaxMergeSpan = 200;

    private static readonly string[] ValueTypes =
        { "auto", "Bool", "Byte", "Word", "Int", "DWord", "DInt", "Real", "LReal" };

    private static readonly string[] CpuTypes =
        { "S71200", "S71500", "S7300", "S7400", "S7200Smart", "S7200", "Logo0BA8" };

    public ProtocolDescriptor Descriptor { get; } = new()
    {
        Key = "siemens_s7",
        DisplayName = "西门子 S7",
        Icon = "🖥️",
        Color = "#2563EB",
        Category = "接口",
        Aliases = new[] { "s7", "siemens", "s7comm", "siemenss7" },
        Summary = "读写西门子 PLC 的位与寄存器；地址支持 DB10.X18.0 / Q0.0 / MW10 等现场写法。",
        AddressHint = "位：DB10.X18.0（= DB10.DBX18.0）或 Q0.0 / I0.1 / M10.0；" +
                      "字节 DB10.B18（=DB10.DBB18）；字 DB10.DBW20（Int/Word）；双字 DB10.DBD24（Real 或 DWord）。" +
                      "类型留 auto 时按地址前缀推断。",
        ConnectionParams = new[]
        {
            P("host", "PLC IP", ProtocolParamKind.Text, "192.168.100.10", true),
            P("port", "端口", ProtocolParamKind.Int, "102", true),
            P("cpuType", "CPU 型号", ProtocolParamKind.Enum, "S71200", true, CpuTypes,
                hint: "S7-200 SMART 会强制 rack=0 slot=1"),
            P("rack", "机架", ProtocolParamKind.Int, "0"),
            P("slot", "槽号", ProtocolParamKind.Int, "1"),
        },
        DefaultConnectionName = "s71",
        AddressNormalizer = NormalizeAddress,
        // 面板/编址只有一个地址框：区域与类型都从地址写法认（读写交给 read/write 操作，地址整串传下去）
        PointDialects = new[]
        {
            new ProtocolPointDialect { Pattern = @"^DB\d+\.DBX\d+\.\d$", Label = "DB 位", ReadOperation = "read", WriteOperation = "write" },
            new ProtocolPointDialect { Pattern = @"^DB\d+\.DB[BWD]\d+$", Label = "DB 字节/字/双字", ReadOperation = "read", WriteOperation = "write" },
            new ProtocolPointDialect { Pattern = @"^DB\d+\.[BWD]\d+$", Label = "DB 字节/字/双字", ReadOperation = "read", WriteOperation = "write" },
            new ProtocolPointDialect { Pattern = @"^[QM]\d+\.\d$", Label = "输出/标志位", ReadOperation = "read", WriteOperation = "write" },
            new ProtocolPointDialect { Pattern = @"^[QM][BWD]\d+$", Label = "输出/标志字节/字/双字", ReadOperation = "read", WriteOperation = "write" },
            // 输入区（I）读得到、写不进：S7 侧写了也会被下一次扫描覆盖
            new ProtocolPointDialect { Pattern = @"^I\d+\.\d$", Label = "输入位", ReadOperation = "read" },
            new ProtocolPointDialect { Pattern = @"^I[BWD]\d+$", Label = "输入字节/字/双字", ReadOperation = "read" },
        },
        // 批量建映射的顺排地址：DB1 位区，序号当字节号
        AddressTemplate = "DB1.DBX{0}.0",
        Operations = new[]
        {
            new ProtocolOperation
            {
                Key = "connect", Label = "建立连接",
                Params = new[]
                {
                    P("host", "PLC IP", ProtocolParamKind.Text, "192.168.100.10", true),
                    P("port", "端口", ProtocolParamKind.Int, "102", true),
                    P("cpuType", "CPU 型号", ProtocolParamKind.Enum, "S71200", true, CpuTypes),
                    P("rack", "机架", ProtocolParamKind.Int, "0"),
                    P("slot", "槽号", ProtocolParamKind.Int, "1"),
                },
            },
            new ProtocolOperation
            {
                Key = "read", Label = "读点位",
                Params = new[] { Addr(), ValueType(), Count() },
            },
            new ProtocolOperation
            {
                Key = "write", Label = "写点位",
                Params = new[] { Addr(), ValueType(), P("value", "写入值", ProtocolParamKind.Text, "1", true) },
            },
            new ProtocolOperation
            {
                Key = "read_bytes", Label = "读原始字节",
                Hint = "排查字节序/结构体偏移用，返回十六进制",
                Params = new[] { Addr(), P("count", "字节数", ProtocolParamKind.Int, "16", true) },
            },
            new ProtocolOperation
            {
                Key = "write_bytes", Label = "写原始字节",
                Hint = "hex 串（可含空格），如 01 02 0A FF；写多字节比逐点写更接近真实下装",
                Params = new[] { Addr(), P("value", "字节（hex）", ProtocolParamKind.Text, "", true) },
            },
            new ProtocolOperation
            {
                Key = "disconnect", Label = "断开", NeedsConnection = false, Params = Array.Empty<ProtocolParam>(),
            },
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

    private static ProtocolParam Addr()
        => P("address", "地址", ProtocolParamKind.Text, "DB10.X18.0", true,
            placeholder: "DB10.DBX18.0 / DB10.DBW20 / MW10 / Q0.0");

    private static ProtocolParam ValueType()
        => P("valueType", "数据类型", ProtocolParamKind.Enum, "auto", options: ValueTypes,
            hint: "auto＝按地址前缀推断；DBD 读原始 DWord，要看实数请显式选 Real");

    private static ProtocolParam Count()
        => P("count", "个数", ProtocolParamKind.Int, "1", hint: ">1 时返回逗号串（同类型连续点位）");

    // ── 会话 ────────────────────────────────────────────────────────────────

    /// <summary>S7 连接非线程安全：读写一律串行（面板轮询与手动写点会同时打一条链路）。</summary>
    private sealed class Session : IDisposable
    {
        public Plc Plc { get; }
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Session(Plc plc) => Plc = plc;

        public bool Alive => Plc.IsConnected;

        public void Dispose()
        {
            // 只调 Close：S7netplus 的 Dispose(bool) 是 protected，公开入口就是 Close
            try { Plc.Close(); } catch { /* 已经断了还调 Close 属正常收尾 */ }
            try { Gate.Dispose(); } catch { }
        }
    }

    // ── 地址 ────────────────────────────────────────────────────────────────

    /// <summary>归一后的 S7 地址。Kind：bit / byte / word / dword。</summary>
    private sealed record S7Address(DataType Area, int Db, int Start, int Bit, string Kind)
    {
        public bool IsBit => Kind == "bit";

        public VarType AutoType => Kind switch
        {
            "bit" => VarType.Bit,
            "byte" => VarType.Byte,
            "word" => VarType.Word,
            _ => VarType.DWord,
        };

        public override string ToString()
        {
            if (Area == DataType.DataBlock)
            {
                string suffix = Kind switch
                {
                    "bit" => $"DBX{Start}.{Bit}",
                    "byte" => $"DBB{Start}",
                    "word" => $"DBW{Start}",
                    _ => $"DBD{Start}",
                };
                return $"DB{Db}.{suffix}";
            }
            return Kind == "bit"
                ? $"{AreaLetter(Area)}{Start}.{Bit}"
                : $"{AreaLetter(Area)}{TypeLetter(Kind)}{Start}";
        }

        private static string TypeLetter(string kind) => kind switch { "byte" => "B", "word" => "W", _ => "D" };
    }

    private static string AreaLetter(DataType area) => area switch
    {
        DataType.Output => "Q",
        DataType.Input => "I",
        DataType.Memory => "M",
        _ => "DB",
    };

    // 现场写法 → S7 标准写法（与电气模块同一套规则，两个入口不能各认一半）
    private static readonly Regex RxDbBitX = new(@"^(?:DB|B)(\d+)\.X(\d+)\.(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxDbPlainBit = new(@"^(?:DB|B)(\d+)\.(\d+)\.(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxDbTyped = new(@"^(?:DB|B)(\d+)\.([BWDX])(\d+)(?:\.(\d))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxIoBit = new(@"^([QMI])(\d+)\.(\d)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RxIoTyped = new(@"^([QMI])([BWD])(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>把现场写法统一成标准语法（幂等：已是标准写法原样返回）。</summary>
    public static string NormalizeAddress(string? address)
    {
        var a = (address ?? "").Trim().Replace(" ", "").Replace("：", ":");
        if (a.Length == 0) return "";
        if (RxDbBitX.Match(a) is { Success: true } mx) return $"DB{mx.Groups[1].Value}.DBX{mx.Groups[2].Value}.{mx.Groups[3].Value}";
        if (RxDbPlainBit.Match(a) is { Success: true } mp) return $"DB{mp.Groups[1].Value}.DBX{mp.Groups[2].Value}.{mp.Groups[3].Value}";
        if (Regex.IsMatch(a, @"^DB\d+\.DB[XBWD]\d+(\.\d)?$", RegexOptions.IgnoreCase)) return a.ToUpperInvariant();
        var m = Regex.Match(a, @"^(?:DB|B)(\d+)\.B(\d+)$", RegexOptions.IgnoreCase);
        if (m.Success) return $"DB{m.Groups[1].Value}.DBB{m.Groups[2].Value}";
        return a.ToUpperInvariant();
    }

    private static bool TryParseAddress(string? raw, out S7Address? addr, out string error)
    {
        addr = null;
        var a = NormalizeAddress(raw);
        if (a.Length == 0)
        {
            error = "S7 地址为空";
            return false;
        }

        if (Regex.IsMatch(a, @"^DB\d+\.DBX\d+\.\d$", RegexOptions.IgnoreCase))
        {
            var m = Regex.Match(a, @"^DB(\d+)\.DBX(\d+)\.(\d)$", RegexOptions.IgnoreCase);
            addr = new S7Address(DataType.DataBlock, Int(m.Groups[1]), Int(m.Groups[2]), Int(m.Groups[3]), "bit");
            error = "";
            return true;
        }
        if (Regex.IsMatch(a, @"^DB\d+\.DB([BWD])\d+$", RegexOptions.IgnoreCase))
        {
            var m = Regex.Match(a, @"^DB(\d+)\.DB([BWD])(\d+)$", RegexOptions.IgnoreCase);
            addr = new S7Address(DataType.DataBlock, Int(m.Groups[1]), Int(m.Groups[3]), 0, KindOf(m.Groups[2].Value));
            error = "";
            return true;
        }
        // DB10.W20 / DB10.B18 / DB10.X18.0 这类"省略 DB 前缀"的写法
        if (RxDbTyped.Match(a) is { Success: true } mt && mt.Groups[2].Value.ToUpperInvariant() != "X")
        {
            addr = new S7Address(DataType.DataBlock, Int(mt.Groups[1]), Int(mt.Groups[3]),
                mt.Groups[4].Success ? Int(mt.Groups[4]) : 0, KindOf(mt.Groups[2].Value));
            error = "";
            return true;
        }
        if (RxIoBit.Match(a) is { Success: true } mi)
        {
            addr = new S7Address(AreaOf(mi.Groups[1].Value), 0, Int(mi.Groups[2]), Int(mi.Groups[3]), "bit");
            error = "";
            return true;
        }
        if (RxIoTyped.Match(a) is { Success: true } mo)
        {
            addr = new S7Address(AreaOf(mo.Groups[1].Value), 0, Int(mo.Groups[3]), 0, KindOf(mo.Groups[2].Value));
            error = "";
            return true;
        }

        error = $"无法解析 S7 地址 [{raw}]（位用 DB10.DBX18.0 或 Q0.0/M10.0，字节 DB10.DBB18，字 DB10.DBW20，双字 DB10.DBD24）";
        return false;
    }

    /// <summary>
    /// 校验并归一地址（不连 PLC 也能用）：电气面板登记 IO 映射、用例步骤写地址时先过这里，
    /// 把"地址写错"挡在配置阶段，而不是等轮询起来才发现整表读不到。
    /// </summary>
    public static bool TryValidateAddress(string? raw, out string normalized, out string error)
    {
        if (TryParseAddress(raw, out var addr, out error))
        {
            normalized = addr!.ToString();
            error = "";
            return true;
        }
        normalized = "";
        return false;
    }

    private static DataType AreaOf(string letter) => letter.ToUpperInvariant() switch
    {
        "Q" => DataType.Output,
        "I" => DataType.Input,
        _ => DataType.Memory,
    };

    private static string KindOf(string typeLetter) => typeLetter.ToUpperInvariant() switch
    {
        "X" => "bit",
        "B" => "byte",
        "W" => "word",
        _ => "dword",
    };

    private static int Int(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);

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
                var link = await ConnectAsync(call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                scope.Register(key, link.Session!);
                return ProtocolResult.Ok(
                    $"S7 已连接 | {name} | {call.Param("host")}:{call.Param("port")} | {call.Param("cpuType", "S71200")} | rack {call.Param("rack", "0")}/slot {call.Param("slot", "1")}");
            }

            case "read":
            {
                if (!TryParseAddress(call.Param("address"), out var parsed, out string addrError))
                    return ProtocolResult.Fail(addrError);
                var (typeError, valueType) = ResolveValueType(call, parsed!);
                if (typeError.Length > 0) return ProtocolResult.Fail(typeError);

                int count = Math.Max(1, call.ParamInt("count", 1));
                if (valueType == "Bool" && count > 1)
                    return ProtocolResult.Fail("S7 位类型一次只读 1 个（多位请改用读原始字节，或走批量入口）");

                var link = await SessionAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Session!;

                var read = await GuardAsync(sess, call.TimeoutMs, ct,
                    () => sess.Plc.ReadAsync(parsed!.Area, parsed.Db, parsed.Start,
                        ForType(valueType), count, (byte)(parsed.Bit), ct),
                    $"读 {parsed}", () => scope.Close(key));
                if (read.Error != null) return ProtocolResult.Fail(read.Error);

                string text = FormatRead(read.Value, count);
                var r = ProtocolResult.Ok($"S7 {parsed} ({valueType}) = {text}", text, text);
                r.Outputs["decoded"] = text;
                r.Outputs["values"] = text;
                return r;
            }

            case "write":
            {
                if (!TryParseAddress(call.Param("address"), out var parsed, out string addrError))
                    return ProtocolResult.Fail(addrError);
                var (typeError, valueType) = ResolveValueType(call, parsed!);
                if (typeError.Length > 0) return ProtocolResult.Fail(typeError);

                var (encodeError, clr) = EncodeWrite(parsed!, valueType, call.Param("value"));
                if (encodeError.Length > 0) return ProtocolResult.Fail(encodeError);

                var link = await SessionAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Session!;

                // 位写逐点走（现场实证批量位写不可靠）；值写交给 S7netplus 按 CLR 类型编码
                var done = await GuardAsync(sess, call.TimeoutMs, ct,
                    async () =>
                    {
                        if (parsed!.IsBit)
                            await sess.Plc.WriteBitAsync(parsed.Area, parsed.Db, parsed.Start, parsed.Bit,
                                (bool)clr!, ct);
                        else
                            await sess.Plc.WriteAsync(parsed.Area, parsed.Db, parsed.Start, clr!, 0, ct);
                        return true;
                    },
                    $"写 {parsed}", () => scope.Close(key));
                if (done.Error != null) return ProtocolResult.Fail(done.Error);
                return ProtocolResult.Ok($"S7 {parsed} ← {call.Param("value")}", call.Param("value"));
            }

            case "read_bytes":
            {
                if (!TryParseAddress(call.Param("address"), out var parsed, out string addrError))
                    return ProtocolResult.Fail(addrError);
                int count = call.ParamInt("count", 16);
                if (count is < 1 or > 800) return ProtocolResult.Fail($"S7 读字节数需在 1~800，当前 {count}");

                var link = await SessionAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Session!;

                var bytes = await GuardAsync(sess, call.TimeoutMs, ct,
                    () => sess.Plc.ReadBytesAsync(parsed!.Area, parsed.Db, parsed.Start, count, ct),
                    $"读 {count} 字节 @{parsed}", () => scope.Close(key));
                if (bytes.Error != null) return ProtocolResult.Fail(bytes.Error);

                string hex = ToHex(bytes.Value!);
                var r = ProtocolResult.Ok($"S7 {parsed.Area}[{parsed.Db}].{parsed.Start}..+{count} = {Truncate(hex)}", hex, hex);
                r.Outputs["decoded"] = hex;
                r.Outputs["values"] = hex;
                return r;
            }

            case "write_bytes":
            {
                if (!TryParseAddress(call.Param("address"), out var parsed, out string addrError))
                    return ProtocolResult.Fail(addrError);
                if (!TryParseHex(call.Param("value"), out var bytes, out string hexError))
                    return ProtocolResult.Fail(hexError);

                var link = await SessionAsync(scope, key, call, ct);
                if (link.Error != null) return ProtocolResult.Fail(link.Error);
                var sess = link.Session!;

                var done = await GuardAsync(sess, call.TimeoutMs, ct,
                    async () =>
                    {
                        await sess.Plc.WriteBytesAsync(parsed!.Area, parsed.Db, parsed.Start, bytes, ct);
                        return true;
                    },
                    $"写 {bytes.Length} 字节 @{parsed}", () => scope.Close(key));
                if (done.Error != null) return ProtocolResult.Fail(done.Error);
                return ProtocolResult.Ok($"S7 {parsed} ← {bytes.Length} 字节（{ToHex(bytes)}）", ToHex(bytes));
            }

            case "disconnect":
            case "close":
                scope.Close(key);
                return ProtocolResult.Ok($"S7 已断开 | 连接名: {name}");

            default:
                return ProtocolResult.Fail($"未知的 S7 操作: {call.Operation}");
        }
    }

    // ── 批量读（面板轮询用）──────────────────────────────────────────────
    // 轮询要"一个周期把整表点位读一遍"。逐点读会把 CPU 打爆 ⇒ 同一区域的位点合并成一次
    // ReadBytes 再拆位（与电气模块原来的批量读同一套算式），非位点退化成单点读。

    public async Task<Dictionary<string, ProtocolResult>> ExecuteBatchAsync(
        IEnumerable<(string Key, ProtocolCall Call)> items,
        IProtocolSessionScope scope,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, ProtocolResult>(StringComparer.OrdinalIgnoreCase);
        var list = items.ToList();
        if (list.Count == 0) return result;

        string conn = list[0].Call.ConnectionName;
        bool singleConnection = list.All(i =>
            string.Equals(i.Call.ConnectionName, conn, StringComparison.OrdinalIgnoreCase));
        bool allBitReads = list.All(i =>
            ProtocolKeyMatching.Matches(i.Call.Operation, "read") && IsBitAddressForm(i.Call.Param("address")));

        if (!singleConnection || !allBitReads || list.Count == 1)
            return await ProtocolBatch.RunSequential(this, list, scope, ct);

        string sessionKey = ProtocolSessionKey.For(Descriptor.Key, conn);
        var link = await SessionAsync(scope, sessionKey, list[0].Call, ct);
        if (link.Error != null)
        {
            foreach (var (key, _) in list) result[key] = ProtocolResult.Fail(link.Error);
            return result;
        }
        var sess = link.Session!;

        var groups = new Dictionary<string, List<(string Key, S7Address Addr)>>();
        foreach (var (key, call) in list)
        {
            if (!TryParseAddress(call.Param("address"), out var parsed, out string addrError))
            {
                result[key] = ProtocolResult.Fail(addrError);
                continue;
            }
            string gk = $"{parsed!.Area}/{parsed.Db}";
            if (!groups.TryGetValue(gk, out var bucket)) groups[gk] = bucket = new List<(string, S7Address)>();
            bucket.Add((key, parsed));
        }

        foreach (var bucket in groups.Values)
        {
            foreach (var chunk in ChunkBySpan(bucket))
            {
                int minB = chunk.Min(i => i.Addr.Start);
                int maxB = chunk.Max(i => i.Addr.Start);
                int count = maxB - minB + 1;
                var first = chunk[0].Addr;
                var bytes = await GuardAsync(sess, list[0].Call.TimeoutMs, ct,
                    () => sess.Plc.ReadBytesAsync(first.Area, first.Db, minB, count, ct),
                    $"批量读 {first.Area}[{first.Db}].{minB}..{maxB}",
                    () => scope.Close(sessionKey));

                foreach (var (key, addr) in chunk)
                {
                    if (bytes.Error != null) { result[key] = ProtocolResult.Fail(bytes.Error); continue; }
                    bool bit = ((bytes.Value![addr.Start - minB] >> addr.Bit) & 1) == 1;
                    result[key] = ProtocolResult.Ok($"S7 {addr} = {(bit ? 1 : 0)}", bit ? "1" : "0", bit ? "1" : "0");
                }
            }
        }
        return result;
    }

    private static bool IsBitAddressForm(string? raw)
        => TryParseAddress(raw, out var a, out _) && a!.IsBit;

    private static List<List<(string Key, S7Address Addr)>> ChunkBySpan(List<(string Key, S7Address Addr)> items)
    {
        var chunks = new List<List<(string Key, S7Address Addr)>>();
        var ordered = items.OrderBy(i => i.Addr.Start).ToList();
        var cur = new List<(string Key, S7Address Addr)>();
        foreach (var it in ordered)
        {
            if (cur.Count > 0 && it.Addr.Start - cur[0].Addr.Start + 1 > MaxMergeSpan)
            {
                chunks.Add(cur);
                cur = new List<(string Key, S7Address Addr)>();
            }
            cur.Add(it);
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }

    // ── 会话与调用守护 ─────────────────────────────────────────────────────

    private static async Task<(string? Error, Session? Session)> ConnectAsync(
        ProtocolCall call, CancellationToken ct)
    {
        string host = call.Param("host");
        if (string.IsNullOrWhiteSpace(host)) return ("S7 未配置 PLC IP", null);
        int port = call.ParamInt("port", 102);
        if (port is <= 0 or > 65535) return ($"S7 端口无效: {port}", null);

        if (!TryParseCpuType(call.Param("cpuType", "S71200"), out var cpu, out string cpuError))
            return (cpuError, null);

        int rack = call.ParamInt("rack", 0);
        int slot = call.ParamInt("slot", 1);
        // S7-200 SMART：S7netplus 用固定 TSAP（本地 0x0100 / 远程 0x0301），
        // 现场填成别的 rack/slot 一定握手失败，这里强制归位而不是报错让人反复试。
        if (cpu == CpuType.S7200Smart)
        {
            rack = 0;
            slot = 1;
        }
        if (rack is < 0 or > 7 || slot is < 0 or > 15)
            return ($"S7 机架/槽号超出范围（rack 0~7，slot 0~15），当前 rack={rack} slot={slot}", null);

        var plc = new Plc(cpu, host, port, (short)rack, (short)slot)
        {
            ReadTimeout = Math.Max(call.TimeoutMs, 1000),
            WriteTimeout = Math.Max(call.TimeoutMs, 1000),
        };
        try
        {
            await plc.OpenAsync(ct).WaitAsync(TimeSpan.FromMilliseconds(Math.Max(call.TimeoutMs, 1000) + 2000), ct);
            if (!plc.IsConnected)
            {
                try { plc.Close(); } catch { }
                return ($"S7 COTP 握手未完成（{host}:{port}）：确认 IP、机架/槽号与 CPU 是否处于 RUN", null);
            }
            return (null, new Session(plc));
        }
        catch (OperationCanceledException) { try { plc.Close(); } catch { } throw; }
        catch (Exception ex)
        {
            try { plc.Close(); } catch { }
            return ($"S7 连接 {host}:{port} 失败：{ex.GetType().Name}: {ex.Message}" +
                    "（常见：CPU 不在 RUN、目标块开了优化访问所以绝对寻址进不去、102 端口被防火墙拦）", null);
        }
    }

    private static async Task<(string? Error, Session? Session)> SessionAsync(
        IProtocolSessionScope scope, string key, ProtocolCall call, CancellationToken ct)
    {
        try
        {
            var sess = await scope.GetOrCreateAsync(key,
                async () =>
                {
                    var link = await ConnectAsync(call, ct);
                    if (link.Error != null) throw new InvalidOperationException(link.Error);
                    return link.Session!;
                }, s => s.Alive);
            return (null, sess);
        }
        catch (InvalidOperationException ex) { return (ex.Message, null); }
        catch (SocketException ex) { return ($"S7 建链失败：{ex.Message}", null); }
        catch (TimeoutException) { return ($"S7 建链超时（{call.TimeoutMs}ms）：{call.Param("host")}:{call.Param("port", "102")} 无响应", null); }
        catch (OperationCanceledException) { throw; }
    }

    /// <summary>
    /// 读写统一守护：串行化 + 二次限时。链路类异常 ⇒ 通知调用方丢掉会话（下一个节点按配置重连）；
    /// 协议类异常（地址不存在、区域越界）连接本身是好的 ⇒ 只报错不清链路。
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
        catch (Exception ex) when (ex is SocketException or TimeoutException or InvalidOperationException)
        {
            onLinkDead();
            return (default, $"S7 {what} 失败：{ex.GetType().Name}: {ex.Message}" +
                $"（{timeoutMs}ms 内没有得到有效应答；常见原因：DB 不存在或未去掉优化块访问、地址越界、CPU 在 STOP）");
        }
        catch (PlcException ex)
        {
            return (default, $"S7 {what} 被 PLC 拒绝：{ex.Message}");
        }
        catch (Exception ex)
        {
            return (default, $"S7 {what} 失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { session.Gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    // ── 类型与编解码 ───────────────────────────────────────────────────────

    private static (string Error, string ValueType) ResolveValueType(ProtocolCall call, S7Address addr)
    {
        string raw = call.Param("valueType", "auto");
        if (string.IsNullOrWhiteSpace(raw) || ProtocolKeyMatching.Matches("auto", raw))
        {
            // 写双字地址 + 带小数点的值 ⇒ 用户要写实数。老 PLC 面板的"按值形态推断"收进协议层：
            // 宿主只丢一个字符串，不该知道 DBD 该用 Real 还是 DWord。
            if (addr.Kind == "dword" && IsFloatText(call.Param("value"))) return ("", "Real");
            return ("", addr.Kind switch
            {
                "bit" => "Bool",
                "byte" => "Byte",
                "word" => "Word",
                _ => "DWord",
            });
        }
        foreach (var t in ValueTypes)
            if (ProtocolKeyMatching.Matches(t, raw)) return ("", t);
        return ($"S7 数据类型无效: [{raw}]（支持 {string.Join(" / ", ValueTypes)}）", "auto");
    }

    private static bool IsFloatText(string? raw)
    {
        var v = (raw ?? "").Trim();
        return v.Contains('.') && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static VarType ForType(string valueType) => valueType switch
    {
        "Bool" => VarType.Bit,
        "Byte" => VarType.Byte,
        "Word" => VarType.Word,
        "Int" => VarType.Int,
        "DWord" => VarType.DWord,
        "DInt" => VarType.DInt,
        "Real" => VarType.Real,
        "LReal" => VarType.LReal,
        _ => VarType.Word,
    };

    private static bool TryParseCpuType(string? raw, out CpuType cpu, out string error)
    {
        cpu = CpuType.S71200;
        error = "";
        string v = ProtocolKeyMatching.Normalize(raw);
        if (v.Length == 0) return true;
        foreach (var name in CpuTypes)
        {
            if (ProtocolKeyMatching.Matches(name, raw) || v.EndsWith(ProtocolKeyMatching.Normalize(name), StringComparison.Ordinal))
            {
                cpu = (CpuType)Enum.Parse(typeof(CpuType), name);
                return true;
            }
        }
        error = $"S7 CPU 型号无效: [{raw}]（支持 {string.Join(" / ", CpuTypes)}）";
        return false;
    }

    /// <summary>写值 → CLR 对象。S7netplus 按 CLR 类型决定报文编码，所以类型必须给准。</summary>
    private static (string Error, object? Value) EncodeWrite(S7Address addr, string valueType, string? raw)
    {
        string v = (raw ?? "").Trim();
        if (v.Length == 0) return ("S7 写入值为空", null);

        switch (valueType)
        {
            case "Bool":
                switch (v.ToLowerInvariant())
                {
                    case "1": case "true": case "on": case "yes": return ("", true);
                    case "0": case "false": case "off": case "no": return ("", false);
                    default: return ($"S7 位地址 {addr} 只能写 0/1/true/false/on/off，当前 [{v}]", null);
                }
            case "Byte" when byte.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var by):
                return ("", by);
            case "Word" when ushort.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w):
                return ("", w);
            case "Int" when short.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i):
                return ("", i);
            case "DWord" when uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dw):
                return ("", dw);
            case "DInt" when int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var di):
                return ("", di);
            case "Real" when float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f):
                return ("", f);
            case "LReal" when double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d):
                return ("", d);
            case "Byte": return ($"S7 {addr} 是字节型，写入值需 0~255，当前 [{v}]", null);
            case "Word": return ($"S7 {addr} 是字型，写入值需 0~65535，当前 [{v}]", null);
            case "Int": return ($"S7 {addr} 是整数型，写入值需 -32768~32767，当前 [{v}]", null);
            case "DWord": return ($"S7 {addr} 是双字型，写入值需 0~4294967295，当前 [{v}]", null);
            case "DInt": return ($"S7 {addr} 是双整数型，写入值需 -2147483648~2147483647，当前 [{v}]", null);
            case "Real": return ($"S7 {addr} 是实数型（float），当前 [{v}] 解析不了", null);
            case "LReal": return ($"S7 {addr} 是长实数型（double），当前 [{v}] 解析不了", null);
            default: return ($"S7 写入类型 {valueType} 暂不支持", null);
        }
    }

    /// <summary>读回来的对象 → 给人看/给断言比的文本。位一律成 0/1（不是 True/False），免得断言被大小写绊住。</summary>
    private static string FormatRead(object? value, int count)
    {
        if (value == null) return "";
        if (count > 1 && value is not string && value is IEnumerable seq && value is not byte[])
        {
            var parts = new List<string>();
            foreach (var item in seq) parts.Add(FormatOne(item));
            return string.Join(",", parts);
        }
        return FormatOne(value);
    }

    private static string FormatOne(object? value) => value switch
    {
        null => "",
        bool b => b ? "1" : "0",
        float f => f.ToString("0.######", CultureInfo.InvariantCulture),
        double d => d.ToString("0.######", CultureInfo.InvariantCulture),
        byte[] arr => ToHex(arr),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static bool TryParseHex(string? raw, out byte[] bytes, out string error)
    {
        bytes = Array.Empty<byte>();
        error = "";
        var tokens = (raw ?? "").Trim().Split(new[] { ' ', ',', ';', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            error = "S7 写原始字节：内容为空（用空格分隔的 hex，如 01 02 0A FF）";
            return false;
        }
        var list = new List<byte>(tokens.Length);
        foreach (var t in tokens)
        {
            string hex = t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? t[2..] : t;
            if (hex.Length > 2 || !byte.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                error = $"S7 写原始字节：[{t}] 不是合法 hex 字节（00~FF）";
                return false;
            }
            list.Add(b);
        }
        bytes = list.ToArray();
        return true;
    }

    private static string ToHex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 3);
        foreach (var b in bytes)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static string Truncate(string s, int max = 160)
        => s.Length <= max ? s : s[..max] + "…";
}
