using Core.Helpers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Core.Models;
using ProtocolKit;

namespace ElectricalModule.Services;

public class PlcVariableMapping
{
    public string NodeId { get; set; } = "";          // 原理图中的元件 ID (如 QF1, KM1)
    public string PortId { get; set; } = "";          // 端子或触点 (如 DQ0, 95/96)
    public string PlcAddress { get; set; } = "";      // 点位地址（写法由当前协议决定）
    public bool CurrentValue { get; set; }            // 当前布尔值
}

/// <summary>
/// PLC 通讯服务（真实协议 + 仿真）。
/// ★ 2026-11-03 标准化：本类**不再知道任何具体协议** —— 建链、读点、写点全部走
///   <see cref="ProtocolRegistry"/>，协议差异（地址写法、区域、只读区、类型推断、
///   报文合并）都收在各 provider 的描述子里。加一个协议 = 注册一个 provider，
///   这里与面板 UI 都不用改（用户定版：不要加一个协议改一次代码）。
///   · 面板只有一个地址框：点位归属由描述子的 PointDialects 解析（<see cref="IsPointAddress"/>）
///   · 批量读交给 provider（同区域合并成尽量少的报文，否则轮询会把现场 CPU 打爆）
///   · 连接参数用字符串字典传（键 = 描述子里声明的参数 Key），面板表单按描述子动态生成
/// </summary>
public class PlcCommunicationService : IDisposable
{
    private const string ScopeLabel = "PLC 面板";
    private const string PanelConnection = "panel";
    private const int ConnectTimeoutMs = 3000;
    private const int IoTimeoutMs = 2000;

    private CancellationTokenSource? _pollCts;
    private CancellationTokenSource? _simCts;

    /// <summary>面板独占一个会话作用域：断开/切协议时整体释放，不与流程引擎串味。</summary>
    private IProtocolSessionScope _scope = new ProtocolSessionScope(ScopeLabel);

    /// <summary>最近一次建链/加载的连接参数（键按协议描述子），每次调用都带上以便 provider 重建断掉的链路。</summary>
    private Dictionary<string, string> _connParams = new(StringComparer.OrdinalIgnoreCase);

    private string _protocolKey = "";
    private bool _isConnected;
    private int _pollIntervalMs = 500;
    private long _lastHeartbeatTick;

    /// <summary>
    /// ★ 2026-10-28：最近一次连接参数（供 .plc 持久化回读）。
    /// 连接成功/失败都会记录（用户填过的值不该丢）。
    /// </summary>
    public PlcConnectionConfig LastConnection { get; } = new();

    public bool IsConnected => _isConnected;

    /// <summary>当前链路的协议 key（由最近一次连接/加载决定）。</summary>
    public string ActiveProtocolKey => Descriptor?.Key ?? _protocolKey;

    /// <summary>当前协议的自描述（面板的表单、地址写法提示、点位解析全靠它）。</summary>
    public ProtocolDescriptor? Descriptor
        => ProtocolRegistry.FindDescriptor(_protocolKey.Length > 0 ? _protocolKey : LastConnection.Protocol);

    /// <summary>面板「协议」下拉的选项：注册了什么就有什么，不是写死的枚举。</summary>
    public static IReadOnlyList<ProtocolDescriptor> AvailableProtocols
        => ProtocolRegistry.Providers.Select(p => p.Descriptor).ToList();

    /// <summary>是否处于仿真模式（无真实 PLC，按映射表模拟信号变化）。</summary>
    public bool IsSimulation { get; private set; }

    // 映射表：原理图引脚与 PLC 变量的一一绑定关系
    public ConcurrentDictionary<string, PlcVariableMapping> Mappings { get; } = new();

    // 状态变化事件，推送给前端更新图元变色/带电显示
    public event Action<string, bool>? OnSignalStateChanged;

    /// <summary>
    /// ★ 2026-10-25：连接状态变化（连接成功 / 断开 / 仿真启停）。
    /// 画布用它做"全量快照下发" —— 轮询只在值变化时发事件，初始就成立的
    /// （如运行位一直是 1）永远不会推，用户看到"面板 km1=1 但 UI 不激活"。
    /// </summary>
    public event Action? OnConnectionChanged;

    /// <summary>★ 2026-10-25：映射表被修改（导入/新增/改地址/删除）⇒ 宿主据此把映射存进工程。</summary>
    public event Action? OnMappingsChanged;

    /// <summary>
    /// ★ 2026-10-25 用户定版：**运行模式 / 编辑模式**。
    ///   编辑模式（默认）= 普通绘图：不允许连 PLC，画布不做通断传播与通电高亮；
    ///   运行模式 = 才允许连接，画布才"上电"。
    /// </summary>
    public bool RunMode { get; private set; }

    /// <summary>运行模式切换（宿主据此把开关下发给画布）。</summary>
    public event Action<bool>? OnRunModeChanged;

    /// <summary>切换运行模式；关掉时自动断开连接（编辑模式不允许占用 PLC）。</summary>
    public void SetRunMode(bool on)
    {
        if (RunMode == on) return;
        RunMode = on;
        if (!on) { try { Disconnect(); } catch { } }
        try { OnRunModeChanged?.Invoke(on); } catch { }
    }

    // 最近一次通讯错误（UI/日志展示用）
    public string LastError { get; private set; } = "";

    // ── 诊断日志（现场排查用：心跳 + 异常全文，直写文件，不依赖 UI/日志服务）──
    private static readonly object _logGate = new();
    private const string LogFileName = "plc_comm_diag.log";

    private static void Log(string msg)
    {
        try
        {
            lock (_logGate)
            {
                Core.Helpers.AppLogFiles.AppendLine(LogFileName,
                    $"[{DateTime.Now:HH:mm:ss.fff}] {msg}");
            }
        }
        catch { /* 日志失败不影响业务 */ }
    }

    // ── 连接 ────────────────────────────────────────────────────────────────

    /// <summary>轮询周期（毫秒，默认 500）。</summary>
    public int PollIntervalMs
    {
        get => _pollIntervalMs;
        set => _pollIntervalMs = Math.Clamp(value, 100, 5000);
    }

    /// <summary>
    /// 连接真实 PLC。<paramref name="protocolKeyOrAlias"/> 可以是 key（siemens_s7）、
    /// 显示名（Modbus TCP）或别名（s7 / modbus），由注册表宽松归一；
    /// <paramref name="connectionParams"/> 缺项由 provider 的描述子默认值补齐。
    /// 无论成败都记住参数（.plc 持久化要用）。
    /// </summary>
    public async Task<bool> ConnectAsync(string protocolKeyOrAlias, IDictionary<string, string>? connectionParams = null)
    {
        var provider = ProtocolRegistry.Find(protocolKeyOrAlias);
        if (provider == null)
        {
            var known = string.Join(" / ", AvailableProtocols.Select(p => p.DisplayName));
            LastError = $"未注册的协议 [{protocolKeyOrAlias}]，可用：{known}";
            Log($"Connect REJECTED: {LastError}");
            return false;
        }

        var d = provider.Descriptor;
        _protocolKey = d.Key;
        _connParams = Clean(connectionParams);
        RecordConnection(d);

        // 换协议：旧链路必须整体释放，否则读写会打到一条已经没用的连接上
        ResetScope();
        var r = await ProtocolRegistry.ExecuteAsync(NewCall("connect", ConnectTimeoutMs), _scope);
        _isConnected = r.Success;
        LastError = r.Success ? "" : r.Text;
        Log($"Connect {d.Key} -> {(r.Success ? "ok" : "FAILED")} | {r.Text}");
        if (_isConnected) StartPolling();
        try { OnConnectionChanged?.Invoke(); } catch { }
        return _isConnected;
    }

    /// <summary>
    /// 载入 .plc 里存过的连接参数（不建链）：面板打开时用它回填表单，
    /// 老工程只有散装字段（IpAddress/Port/Rack/Slot/CpuFamily/ModbusUnitId）也能认。
    /// </summary>
    public void ApplySavedConnection(PlcConnectionConfig? saved)
    {
        if (saved == null) return;
        var provider = ProtocolRegistry.Find(saved.Protocol);
        if (provider == null)
        {
            // 协议还不认识时保留原文，方便面板提示"该工程用的协议未注册"
            LastConnection.Protocol = saved.Protocol;
            return;
        }
        var d = provider.Descriptor;
        _protocolKey = d.Key;
        var prms = Clean(saved.Parameters);
        foreach (var p in d.ConnectionParams)
        {
            if (!string.IsNullOrWhiteSpace(prms.GetValueOrDefault(p.Key))) continue;
            prms[p.Key] = LegacyValue(saved, p.Key) ?? p.Default;
        }
        _connParams = prms;
        LastConnection.Protocol = d.Key;
        LastConnection.Parameters = new Dictionary<string, string>(prms, StringComparer.OrdinalIgnoreCase);
        if (saved.PollIntervalMs > 0) _pollIntervalMs = Math.Clamp(saved.PollIntervalMs, 100, 5000);
        LastConnection.PollIntervalMs = _pollIntervalMs;
        MirrorLegacyFields(prms);
    }

    private static Dictionary<string, string> Clean(IDictionary<string, string>? src)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (src == null) return dict;
        foreach (var kv in src)
            if (!string.IsNullOrWhiteSpace(kv.Value)) dict[kv.Key] = kv.Value.Trim();
        return dict;
    }

    /// <summary>把当前参数写回 <see cref="LastConnection"/>（generic 参数表 + 老字段镜像）。</summary>
    private void RecordConnection(ProtocolDescriptor d)
    {
        try
        {
            LastConnection.Protocol = d.Key;
            LastConnection.PollIntervalMs = _pollIntervalMs;
            LastConnection.Parameters = new Dictionary<string, string>(_connParams, StringComparer.OrdinalIgnoreCase);
            MirrorLegacyFields(_connParams);
        }
        catch { /* 参数记录失败不阻断连接 */ }
    }

    /// <summary>老 .plc 的散装字段 → 通用参数键（仅用于读回历史配置）。</summary>
    public static string? LegacyValue(PlcConnectionConfig c, string paramKey) => paramKey.ToLowerInvariant() switch
    {
        "host" => string.IsNullOrWhiteSpace(c.IpAddress) ? null : c.IpAddress,
        "port" => c.Port > 0 ? c.Port.ToString(CultureInfo.InvariantCulture) : null,
        "rack" => c.Rack.ToString(CultureInfo.InvariantCulture),
        "slot" => c.Slot.ToString(CultureInfo.InvariantCulture),
        "cputype" => string.IsNullOrWhiteSpace(c.CpuFamily) ? null : c.CpuFamily,
        "unitid" => c.ModbusUnitId > 0 ? c.ModbusUnitId.ToString(CultureInfo.InvariantCulture) : null,
        _ => null,
    };

    /// <summary>通用参数 → 老字段（继续写 .plc 时保持向后兼容，旧版本也能读）。</summary>
    private void MirrorLegacyFields(Dictionary<string, string> prms)
    {
        try
        {
            string Get(string k) => prms.GetValueOrDefault(k, "");
            if (!string.IsNullOrWhiteSpace(Get("host"))) LastConnection.IpAddress = Get("host");
            if (int.TryParse(Get("port"), out var port)) LastConnection.Port = port;
            if (int.TryParse(Get("rack"), out var rack)) LastConnection.Rack = rack;
            if (int.TryParse(Get("slot"), out var slot)) LastConnection.Slot = slot;
            if (!string.IsNullOrWhiteSpace(Get("cpuType"))) LastConnection.CpuFamily = Get("cpuType");
            if (int.TryParse(Get("unitId"), out var unit)) LastConnection.ModbusUnitId = unit;
        }
        catch { /* 镜像失败不影响使用（真源是 Parameters） */ }
    }

    /// <summary>拼一次面板调用：连接参数每次都带上，provider 才能在链路断掉后自行重建。</summary>
    private ProtocolCall NewCall(string operation, int timeoutMs, string? address = null, string? value = null)
    {
        var prms = new Dictionary<string, string>(_connParams, StringComparer.OrdinalIgnoreCase);
        if (address != null) prms["address"] = address;
        if (value != null) prms["value"] = value;
        return new ProtocolCall
        {
            Protocol = _protocolKey,
            Operation = operation,
            ConnectionName = PanelConnection,
            Parameters = prms,
            TimeoutMs = timeoutMs,
        };
    }

    private void ResetScope()
    {
        try { _scope.Dispose(); } catch { }
        _scope = new ProtocolSessionScope(ScopeLabel);
    }

    // ── 地址（写法由协议描述子决定）──────────────────────────────────────

    /// <summary>按当前协议归一地址（显示、去重、冲突检查都走它）。</summary>
    public string NormalizeAddress(string? address)
    {
        var raw = (address ?? "").Trim();
        if (raw.Length == 0) return "";
        var d = Descriptor;
        return d == null ? raw.ToUpperInvariant() : d.NormalizeAddress(raw);
    }

    /// <summary>这个地址在当前协议里是不是一个可解析的点位。</summary>
    public bool IsPointAddress(string? address) => Descriptor?.ResolvePoint(address) != null;

    /// <summary>当前协议的地址写法说明（面板直接显示，不再手写文案）。</summary>
    public string AddressHint => Descriptor?.AddressHint ?? "";

    /// <summary>
    /// 按当前协议给第 index 个点生成一个顺排地址（"从画布导入元件"用）。
    /// 协议没声明模板 ⇒ 返回空串，由调用方提示用户手填，不在宿主里写死 DB1.DBX。
    /// </summary>
    public string SuggestAddress(int index) => Descriptor?.SuggestAddress(index) ?? "";

    // ── 位读写 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 按地址写值（类型解释由 provider 决定：位用 0/1，寄存器/双字用数字）。
    /// 解不出的地址、只读区一律显式拒绝，而不是硬发一条报文拿到底层通讯异常。
    /// </summary>
    public async Task<(bool ok, string message)> WritePointAsync(string address, string rawValue)
    {
        var d = Descriptor;
        var addr = (address ?? "").Trim();
        if (d == null) return (false, "未选择 PLC 协议");
        var t = d.ResolvePoint(addr);
        if (t == null) return (false, $"地址 [{addr}] 不是 {d.DisplayName} 的写法（{d.AddressHint}）");
        if (t.IsReadOnly)
        {
            Log($"WritePoint {addr} SKIPPED: 只读（{t.Label}）");
            return (false, t.ReadOnlyMessage);
        }
        if (!_isConnected) return (false, "未连接 PLC");

        var r = await ProtocolRegistry.ExecuteAsync(
            NewCall(t.WriteOperation, IoTimeoutMs, t.Address, (rawValue ?? "").Trim()), _scope);
        if (!r.Success)
        {
            LastError = r.Text;
            Log($"WritePoint {addr} FAILED: {r.Text}");
            return (false, r.Text);
        }
        Log($"WritePoint {addr} ok: {r.Text}");
        return (true, r.Text);
    }

    private async Task<bool> ReadBitFromPlcAsync(string address)
    {
        var d = Descriptor;
        var addr = NormalizeAddress(address);
        if (d == null || !_isConnected) return false;
        var t = d.ResolvePoint(addr);
        if (t == null)
        {
            LastError = $"地址 [{addr}] 不是 {d.DisplayName} 的写法（{d.AddressHint}）";
            return false;
        }
        var r = await ProtocolRegistry.ExecuteAsync(NewCall(t.ReadOperation, IoTimeoutMs, t.Address), _scope);
        if (!r.Success)
        {
            LastError = r.Text;
            Log($"ReadBit {addr} FAILED: {r.Text}");
            return false;
        }
        return IsOn(r.Outputs.GetValueOrDefault("value") ?? r.Text);
    }

    // ── 批量读（性能关键）──────────────────────────────────────────────────

    /// <summary>
    /// 批量读：把每个地址解成它自己的读操作后一次交给 <see cref="ProtocolRegistry.ExecuteBatchAsync"/>，
    /// 能否合并报文由 provider 决定（S7 同区域合并 ReadBytes 再拆位、Modbus 连续区间 ≤125 点/请求）。
    /// </summary>
    private async Task<Dictionary<string, bool>> ReadBitsBatchAsync(IEnumerable<string> addresses)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var d = Descriptor;
        var list = addresses.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
        if (d == null || list.Count == 0 || !_isConnected) return result;

        var items = new List<(string Key, ProtocolCall Call)>();
        foreach (var raw in list)
        {
            var norm = d.NormalizeAddress(raw);
            var t = d.ResolvePoint(norm);
            if (t == null)
            {
                LastError = $"地址 [{norm}] 不是 {d.DisplayName} 的写法（{d.AddressHint}）";
                continue;
            }
            if (!result.ContainsKey(norm)) result[norm] = false;
            items.Add((norm, NewCall(t.ReadOperation, IoTimeoutMs, t.Address)));
        }
        if (items.Count == 0) return result;

        var rs = await ProtocolRegistry.ExecuteBatchAsync(d.Key, items, _scope);
        foreach (var (key, _) in items)
        {
            if (!rs.TryGetValue(key, out var r)) continue;
            if (!r.Success)
            {
                LastError = r.Text;
                result[key] = false;
                continue;
            }
            result[key] = IsOn(r.Outputs.GetValueOrDefault("value") ?? r.Text);
        }
        return result;
    }

    /// <summary>把协议返回的文本判成布尔：0/1/false/true/on/off 直接认，数字按"非 0 即真"。</summary>
    private static bool IsOn(string? raw)
    {
        var v = (raw ?? "").Trim();
        if (v.Length == 0) return false;
        switch (v.ToLowerInvariant())
        {
            case "1": case "true": case "on": case "yes": return true;
            case "0": case "false": case "off": case "no": return false;
        }
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            return Math.Abs(num) > double.Epsilon;
        return v.Any(ch => char.IsDigit(ch) && ch != '0');
    }

    // ── 轮询 ────────────────────────────────────────────────────────────────

    /// <summary>开启异步轮询（批量读；默认 500ms，现场可按 CPU 负载调整）。</summary>
    private void StartPolling()
    {
        _pollCts?.Cancel();
        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        Log($"Polling start (protocol={_protocolKey}, mappings={Mappings.Count}, interval={_pollIntervalMs}ms)");
        Task.Run(async () =>
        {
            while (!token.IsCancellationRequested && _isConnected)
            {
                if (Mappings.IsEmpty)
                {
                    // ★ 即使没映射也要留痕：否则日志里看不出"轮询活着但没数据"
                    if (Environment.TickCount64 - _lastHeartbeatTick >= 5000)
                    {
                        _lastHeartbeatTick = Environment.TickCount64;
                        Log("Poll heartbeat: mappings=0 (空映射，未读数) lastError=" + LastError);
                    }
                    await SafeDelay(500, token);
                    continue;
                }

                var snapshot = Mappings.Values.ToList();
                Dictionary<string, bool> values;
                try { values = await ReadBitsBatchAsync(snapshot.Select(m => m.PlcAddress)); }
                catch (Exception ex)
                {
                    LastError = $"轮询失败: {ex.GetType().Name}: {ex.Message}";
                    Log($"Poll FAILED: {ex}");
                    await SafeDelay(_pollIntervalMs, token);
                    continue;
                }

                var changed = 0;
                foreach (var map in snapshot)
                {
                    var key = NormalizeAddress(map.PlcAddress);
                    if (!values.TryGetValue(key, out var newVal)) continue;
                    if (newVal != map.CurrentValue)
                    {
                        map.CurrentValue = newVal;
                        changed++;   // ★ 2026-10-28：旧实现只声明不累加 ⇒ 日志恒 changed=0，掩盖"位根本不变"
                        // ★ 每次跳变留痕（位号 + 地址 + 值）：排查"UI 与 PLC 对不上"时直接看这行
                        Log($"Signal {map.NodeId} ({map.PlcAddress}) = {(newVal ? 1 : 0)}");
                        OnSignalStateChanged?.Invoke(map.NodeId, newVal);
                    }
                }
                if (Environment.TickCount64 - _lastHeartbeatTick >= 5000)
                {
                    _lastHeartbeatTick = Environment.TickCount64;
                    // ★ 心跳顺带把"当前全量位"打出来：没有跳变时也能看出 PLC 那边到底是 0 还是 1
                    var bits = string.Join(", ", snapshot.Select(m => $"{m.NodeId}={(m.CurrentValue ? 1 : 0)}"));
                    Log($"Poll heartbeat: mappings={snapshot.Count} valuesRead={values.Count} changed={changed} lastError={LastError} | {bits}");
                }
                await SafeDelay(_pollIntervalMs, token);
            }
        }, token);
    }

    private static async Task SafeDelay(int ms, CancellationToken token)
    {
        try { await Task.Delay(ms, token); } catch (OperationCanceledException) { }
    }

    // ── 点动写入 ────────────────────────────────────────────────────────────

    /// <summary>
    /// ★★★ 2026-10-28（用户报障「PLC 面板能控制，画布点按钮 PLC 全无反应」的根因收口）：
    ///   映射表只存**通道地址**（`A1.I0.0`，铁律 106），而画布上报的键可能带不同设备标识符
    ///   （`A1.I0.0` / `PLC1.Q0.0` / 纯 `Q0.0`）⇒ 精确查不到就剥掉第一段、按**通道地址**
    ///   做唯一后缀匹配（与前端 `__lookupChannel` 同一口径）。命中多个说明地址有歧义，返回 false。
    /// </summary>
    public bool TryResolveMapping(string key, out string resolvedKey, out PlcVariableMapping? map)
    {
        resolvedKey = key ?? "";
        map = null;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var k = key.Trim();

        if (Mappings.TryGetValue(k, out var hit)) { map = hit; resolvedKey = k; return true; }
        var exact = Mappings.Keys.FirstOrDefault(x => string.Equals(x, k, StringComparison.OrdinalIgnoreCase));
        if (exact != null) { map = Mappings[exact]; resolvedKey = exact; return true; }

        // 通道地址自身形如 Q0.0 / I0.2 ⇒ 整串就是通道，别再剥
        var chan = Regex.IsMatch(k, @"^[IQM]\d")
            ? k
            : (k.IndexOf('.') >= 0 ? k[(k.IndexOf('.') + 1)..] : k);

        var cands = Mappings.Keys.Where(x =>
            string.Equals(x, chan, StringComparison.OrdinalIgnoreCase) ||
            x.EndsWith("." + chan, StringComparison.OrdinalIgnoreCase)).ToList();
        if (cands.Count == 1) { map = Mappings[cands[0]]; resolvedKey = cands[0]; return true; }
        return false;
    }

    /// <summary>
    /// 虚拟调试/点动：在原理图上点击按钮时，强制写入 PLC 变量
    /// </summary>
    public async Task ForceWriteSignalAsync(string nodeId, bool state)
    {
        if (!TryResolveMapping(nodeId, out var resolvedKey, out var map) || map == null)
        {
            // ★ 以前这里静默返回，用户看到的是"点了没反应"——现在明确报错
            LastError = $"写位失败：元件 {nodeId} 没有 PLC 映射（请先在映射表里登记）";
            Log($"ForceWrite {nodeId}={state} SKIPPED: no mapping");
            return;
        }
        if (!string.Equals(resolvedKey, nodeId, StringComparison.Ordinal))
            Log($"ForceWrite 通道解析 {nodeId} → {resolvedKey}（{map.PlcAddress}）");

        if (IsSimulation)
        {
            // 仿真模式：直接改映射值并广播（点动调试）
            map.CurrentValue = state;
            OnSignalStateChanged?.Invoke(map.NodeId, state);
            return;
        }
        if (!_isConnected) return;
        var (ok, msg) = await WritePointAsync(map.PlcAddress, state ? "1" : "0");
        if (!ok) LastError = msg;
    }

    /// <summary>
    /// 按「值」写入（真源是映射表里的元件）：位写 0/1，寄存器/双字写数字，
    /// 具体类型解释由 provider 按地址形态决定。返回 (成功, 提示文本)。
    /// </summary>
    public async Task<(bool ok, string message)> WriteValueAsync(string nodeId, string rawValue)
    {
        if (!TryResolveMapping(nodeId, out _, out var map) || map == null)
        {
            var msg = $"元件 {nodeId} 没有 PLC 映射";
            LastError = "写入失败：" + msg;
            Log($"WriteValue {nodeId} SKIPPED: no mapping");
            return (false, msg);
        }
        var v = (rawValue ?? "").Trim();
        if (v.Length == 0) return (false, "写入值为空");

        if (IsSimulation && !_isConnected)
        {
            var b = IsOn(v);
            map.CurrentValue = b;
            OnSignalStateChanged?.Invoke(map.NodeId, b);
            Log($"WriteValue {map.PlcAddress}={v} (sim)");
            return (true, $"{map.PlcAddress} ← {(b ? 1 : 0)}（仿真）");
        }
        return await WritePointAsync(map.PlcAddress, v);
    }

    /// <summary>按地址直接写位（未登记映射时也可用，如临时点动输出）。</summary>
    public async Task WriteBitAsync(string address, bool value)
    {
        var (ok, msg) = await WritePointAsync(address, value ? "1" : "0");
        if (!ok && !string.IsNullOrEmpty(msg)) LastError = msg;
    }

    /// <summary>按地址直接读位。</summary>
    public Task<bool> ReadBitAsync(string address) => ReadBitFromPlcAsync(address);

    // ── 仿真模式（无真实硬件也能验证"PLC → 原理图动画"整条链）──────────────

    /// <summary>
    /// 开启仿真：按映射表周期性模拟信号变化（每个映射每周期有 flipChance 概率翻转），
    /// 变化时触发 OnSignalStateChanged —— 与真实轮询同一出口，前端无感知。
    /// </summary>
    public void StartSimulation(int intervalMs = 500, double flipChance = 0.25)
    {
        StopSimulation();
        IsSimulation = true;
        // ★ 不再把 IsConnected 置 true：仿真与「真实 PLC 连接」是两个独立维度，
        //   混在一起会导致面板右上角在"已连接/仿真中"之间跳（用户反馈）。
        //   仿真是否在跑看 IsSimulation；真机是否连上看 IsConnected。
        _simCts = new CancellationTokenSource();
        var token = _simCts.Token;
        Task.Run(async () =>
        {
            var rnd = new Random(unchecked(Environment.TickCount * 31 + System.Threading.Thread.CurrentThread.ManagedThreadId));
            while (!token.IsCancellationRequested)
            {
                foreach (var kv in Mappings)
                {
                    var map = kv.Value;
                    var newVal = map.CurrentValue;
                    if (rnd.NextDouble() < flipChance) newVal = !map.CurrentValue;
                    if (newVal != map.CurrentValue)
                    {
                        map.CurrentValue = newVal;
                        OnSignalStateChanged?.Invoke(map.NodeId, newVal);
                    }
                }
                await SafeDelay(intervalMs, token);
            }
        }, token);
    }

    /// <summary>停止仿真（保留映射表）。</summary>
    public void StopSimulation()
    {
        _simCts?.Cancel();
        _simCts = null;
        IsSimulation = false;
    }

    /// <summary>登记（或更新）一条 原理图元件 ↔ PLC 变量 映射。</summary>
    public PlcVariableMapping Map(string nodeId, string portId, string plcAddress, bool initial = false)
    {
        var m = new PlcVariableMapping { NodeId = nodeId, PortId = portId, PlcAddress = plcAddress, CurrentValue = initial };
        Mappings[nodeId] = m;
        try { OnMappingsChanged?.Invoke(); } catch { }
        return m;
    }

    /// <summary>★ 2026-10-25：批量替换映射（切工程/加载工程时用，避免旧工程映射串味）。</summary>
    public void ReplaceMappings(IEnumerable<(string NodeId, string PortId, string PlcAddress)> items)
    {
        Mappings.Clear();
        foreach (var it in items)
        {
            if (string.IsNullOrWhiteSpace(it.NodeId)) continue;
            Mappings[it.NodeId] = new PlcVariableMapping
            {
                NodeId = it.NodeId,
                PortId = it.PortId ?? "",
                PlcAddress = NormalizeAddress(it.PlcAddress),
                CurrentValue = false,
            };
        }
        try { OnMappingsChanged?.Invoke(); } catch { }

        // ★ 2026-10-28 数字孪生定版 + 2026-11-03 协议标准化：
        //   "地址写法对不对"不再由本类硬编正则判断，而是问当前协议的方言表；
        //   协议还没选（编辑期）就跳过告警，避免把用户正常填的地址喷一遍。
        var d = Descriptor;
        if (d == null || d.PointDialects.Length == 0) return;
        var suspicious = Mappings.Values
            .Where(m => !string.IsNullOrWhiteSpace(m.PlcAddress))
            .Where(m => d.ResolvePoint(m.PlcAddress) == null)
            .Select(m => $"{m.NodeId}={m.PlcAddress}")
            .ToList();
        if (suspicious.Count > 0)
            Log($"映射告警：{suspicious.Count} 条地址不符合 {d.DisplayName} 的写法（{d.AddressHint}）：{string.Join(", ", suspicious.Take(8))}");
    }

    /// <summary>★ 2026-10-25：删除一条映射（面板「删除选中」用）。</summary>
    public bool Unmap(string nodeId)
    {
        var ok = Mappings.TryRemove(nodeId, out _);
        if (ok) { try { OnMappingsChanged?.Invoke(); } catch { } }
        return ok;
    }

    /// <summary>当前所有映射的快照（UI 表格/日志用）。</summary>
    public IReadOnlyList<PlcVariableMapping> Snapshot() => Mappings.Values.ToList();

    // ── 生命周期 ────────────────────────────────────────────────────────────

    public void Disconnect()
    {
        _pollCts?.Cancel();
        StopSimulation();
        // 释放会话作用域＝关掉面板持有的全部链路（provider 的 Dispose 负责各自关 socket）
        ResetScope();
        _isConnected = false;
        try { OnConnectionChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        Disconnect();
    }
}
