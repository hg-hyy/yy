using Core.Models;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ElectricalModule.Services;


public readonly record struct PortRef(string NodeId, string Port);

public sealed class CircuitNode
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string Type { get; init; } = "";
    public Dictionary<string, string> Attributes { get; init; } = new();

    /// <summary>按 key 子串查找第一个非空属性值；keyParts 的顺序即优先级。</summary>
    public string Attr(params string[] keyParts)
    {
        foreach (var part in keyParts)
            foreach (var kv in Attributes)
                if (!string.IsNullOrWhiteSpace(kv.Value) && kv.Key.Contains(part, StringComparison.OrdinalIgnoreCase))
                    return kv.Value.Trim();
        return "";
    }
}

public sealed class CircuitEdge
{
    public string SourceId { get; init; } = "";
    public string SourcePort { get; init; } = "";
    public string TargetId { get; init; } = "";
    public string TargetPort { get; init; } = "";
    public string WireNumber { get; init; } = "";
}

/// <summary>
/// 分析用的中性模型。必须按“节点 id”建模，而不是按位号：
/// 接触器主触点与线圈常常共用同一个位号（KM1），位号无法唯一标识器件。
/// </summary>
public sealed class CircuitModel
{
    public Dictionary<string, CircuitNode> Nodes { get; } = new(StringComparer.Ordinal);
    public List<CircuitEdge> Edges { get; } = new();

    /// <summary>
    /// 解析 exportSemanticDiagram 的输出：{ nodes:[{id,type,label,attributes?}], edges:[{source,sourcePort,target,targetPort,wireNumber}] }。
    /// 容忍注释、尾逗号、数字当字符串；attributes 缺失时依赖属性的规则会自动跳过。
    /// </summary>
    public static CircuitModel FromSemanticJson(string json)
    {
        var model = new CircuitModel();
        if (string.IsNullOrWhiteSpace(json)) return model;

        var root = JsonNode.Parse(json,
            new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        if (root == null) return model;

        if (root["nodes"] is JsonArray nodes)
        {
            foreach (var item in nodes.OfType<JsonObject>())
            {
                var id = Str(item["id"]);
                if (id.Length == 0 || model.Nodes.ContainsKey(id)) continue;

                var attrs = new Dictionary<string, string>();
                if (item["attributes"] is JsonObject ao)
                    foreach (var kv in ao) attrs[kv.Key] = Str(kv.Value);

                var label = Str(item["label"]);
                model.Nodes[id] = new CircuitNode
                {
                    Id = id,
                    Label = label.Length > 0 ? label : id,
                    Type = Str(item["type"]),
                    Attributes = attrs
                };
            }
        }

        if (root["edges"] is JsonArray edges)
        {
            foreach (var item in edges.OfType<JsonObject>())
            {
                model.Edges.Add(new CircuitEdge
                {
                    SourceId = Str(item["source"]),
                    SourcePort = Str(item["sourcePort"]),
                    TargetId = Str(item["target"]),
                    TargetPort = Str(item["targetPort"]),
                    WireNumber = Str(item["wireNumber"])
                });
            }
        }
        return model;
    }

    internal static string Str(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => (s ?? "").Trim(),
        _ => n.ToJsonString().Trim('"')
    };
}


public sealed record SupplyVoltage(string Domain, double Level, string Poles);

public sealed record CoilCoverage(string CoilId, bool HardwareEnergizable, bool PlcDriven, List<string> CutByEStops);

/// <summary>导线直接相连的一组端子（同一个“线号网络”）。</summary>
public sealed class NetInfo
{
    public List<PortRef> Ports { get; } = new();
    public string Wire { get; set; } = "";
}

/// <summary>
/// 导通群：在导线连接的基础上，再把“导通时等电位”的器件内部端子（断路器、熔断器、触点、按钮…）合并。
/// 线圈、负载、电源、PLC 不合并——它们把电位隔开。
/// </summary>
public sealed class CircuitGroup
{
    public int Id { get; init; }
    public List<PortRef> Ports { get; } = new();
    public HashSet<string> Poles { get; } = new(StringComparer.Ordinal);
    public List<PoleClaim> Claims { get; } = new();
}

public sealed class MotorCircuit
{
    public string MotorId { get; init; } = "";
    public List<string> DeviceIds { get; } = new();   // 上游主回路器件，由近到远
    public List<string> DriveIds { get; } = new();    // 变频器 / 软启动器
    public bool PeGrounded { get; set; }
    public bool Traceable => DeviceIds.Count > 0 || DriveIds.Count > 0;
}

/// <summary>
/// 电位网络、电压域、回路识别。构造即完成分析（图规模为几十到几百个节点，毫秒级）。
/// </summary>
public sealed class CircuitAnalyzer
{
    public CircuitModel Model { get; }
    public List<NetInfo> Nets { get; } = new();
    public List<CircuitGroup> Groups { get; } = new();
    public List<MotorCircuit> Motors { get; } = new();

    private readonly List<PortRef> _ports = new();
    private readonly Dictionary<PortRef, int> _index = new();
    private readonly Dictionary<string, List<string>> _usedByNode = new(StringComparer.Ordinal);
    private readonly Dictionary<PortRef, List<PortRef>> _adj = new();
    private readonly List<(int A, int B)> _wires = new();
    private readonly List<(int Port, PoleClaim Claim)> _claims = new();
    private readonly Dictionary<PortRef, CircuitGroup> _groupOf = new();
    private List<CoilCoverage>? _coverage;

    public static CircuitAnalyzer Analyze(CircuitModel model) => new(model);

    private CircuitAnalyzer(CircuitModel model)
    {
        Model = model;
        IndexPorts();
        BuildNets();
        BuildClaims();
        BuildGroups();

        foreach (var motor in Model.Nodes.Values.Where(n => n.Type == "Motor"))
            Motors.Add(TraceMotor(motor));
    }

    // ═════════════ 查询 ═════════════

    public IReadOnlyList<string> UsedPorts(string nodeId)
    {
        if (_usedByNode.TryGetValue(nodeId, out var list)) return list;
        return Array.Empty<string>();
    }

    public string Label(string nodeId) => Model.Nodes.TryGetValue(nodeId, out var n) ? n.Label : nodeId;

    public string Describe(PortRef p)
    {
        var n = Model.Nodes[p.NodeId];
        var name = n.Label == n.Id ? n.Id : $"{n.Label}({n.Id})";
        return p.Port.Length > 0 ? $"{name}:{p.Port}" : name;
    }

    public CircuitGroup? GroupOf(PortRef p) => _groupOf.TryGetValue(p, out var g) ? g : null;

    /// <summary>该器件任一端子所在导通群里，是否存在满足条件的端子（用来判断“是否连到 PLC 的 DI/DQ”）。</summary>
    private bool GroupHas(string nodeId, Func<PortRef, bool> predicate)
    {
        if (!_usedByNode.TryGetValue(nodeId, out var used)) return false;
        foreach (var port in used)
        {
            var g = GroupOf(new PortRef(nodeId, port));
            if (g != null && g.Ports.Any(predicate)) return true;
        }
        return false;
    }

    private bool IsPlcPort(PortRef p, string prefix) =>
        Model.Nodes[p.NodeId].Type.StartsWith("PLC", StringComparison.OrdinalIgnoreCase) &&
        p.Port.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    public bool ReachesPlcOutput(string nodeId) => GroupHas(nodeId, p => IsPlcPort(p, "DQ"));
    public bool ReachesPlcInput(string nodeId) => GroupHas(nodeId, p => IsPlcPort(p, "DI"));

    /// <summary>
    /// 把 opened 中的器件视为“断开”（其内部导通失效），判断线圈两端是否仍能得到两个不同的电位极。
    /// 这是回答“急停/热继电器/互锁触点是否真的串在线圈回路里”的通用办法：
    /// 断开它之后线圈还能通电 → 它没有串在线圈的供电路径上。
    /// 分析按“所有其他触点导通”的保守假设进行，不模拟逻辑状态。
    /// </summary>
    public bool CanEnergize(string coilNodeId, ISet<string>? opened = null)
    {
        if (!_usedByNode.TryGetValue(coilNodeId, out var used)) return false;

        var comp = Partition(opened, includeInternal: true);
        var poles = PolesByComponent(comp);

        var comps = used.Select(p => comp[_index[new PortRef(coilNodeId, p)]]).Distinct().ToList();
        for (int i = 0; i < comps.Count; i++)
        {
            for (int j = i + 1; j < comps.Count; j++)
            {
                if (!poles.TryGetValue(comps[i], out var si) || !poles.TryGetValue(comps[j], out var sj)) continue;
                foreach (var p in si)
                    foreach (var q in sj)
                        if (DeviceKnowledge.VoltageBetween(p, q) != null) return true;
            }
        }
        return false;
    }

    /// <summary>负载（线圈/指示灯…）实际接在哪些电位之间。</summary>
    public List<SupplyVoltage> SupplyVoltages(string nodeId)
    {
        var result = new List<SupplyVoltage>();
        if (!_usedByNode.TryGetValue(nodeId, out var used)) return result;

        var groups = used.Select(p => GroupOf(new PortRef(nodeId, p))).Where(g => g != null).Select(g => g!).Distinct().ToList();
        for (int i = 0; i < groups.Count; i++)
        {
            for (int j = i + 1; j < groups.Count; j++)
            {
                var dcLevel = groups[i].Claims.Concat(groups[j].Claims)
                    .Where(c => c.Domain == "DC" && c.Level.HasValue).Select(c => c.Level!.Value).DefaultIfEmpty(24).First();

                foreach (var p in groups[i].Poles)
                {
                    foreach (var q in groups[j].Poles)
                    {
                        var v = DeviceKnowledge.VoltageBetween(p, q, dcLevel);
                        if (v != null) result.Add(new SupplyVoltage(v.Value.Domain, v.Value.Level, $"{p}-{q}"));
                    }
                }
            }
        }
        return result.Distinct().ToList();
    }

    /// <summary>每个接触器/继电器线圈：能否由硬件供电、是否由 PLC 输出驱动、哪些急停能切断它。</summary>
    public IReadOnlyList<CoilCoverage> CoilCoverages()
    {
        if (_coverage != null) return _coverage;

        var estops = Model.Nodes.Values.Where(n => n.Type == "Button_EStop").Select(n => n.Id).ToList();
        var list = new List<CoilCoverage>();

        foreach (var coil in Model.Nodes.Values.Where(n => DeviceKnowledge.IsContactorCoil(n.Type)))
        {
            var energizable = CanEnergize(coil.Id);
            var cut = energizable
                ? estops.Where(e => !CanEnergize(coil.Id, new HashSet<string> { e })).ToList()
                : new List<string>();
            list.Add(new CoilCoverage(coil.Id, energizable, ReachesPlcOutput(coil.Id), cut));
        }
        return _coverage = list;
    }

    // ═════════════ 构建 ═════════════

    private int Index(PortRef p)
    {
        if (_index.TryGetValue(p, out var i)) return i;
        i = _ports.Count;
        _ports.Add(p);
        _index[p] = i;
        if (!_usedByNode.TryGetValue(p.NodeId, out var list))
            _usedByNode[p.NodeId] = list = new List<string>();
        list.Add(p.Port);
        return i;
    }

    private void Link(PortRef a, PortRef b)
    {
        if (!_adj.TryGetValue(a, out var list)) _adj[a] = list = new List<PortRef>();
        list.Add(b);
    }

    private void IndexPorts()
    {
        foreach (var e in Model.Edges)
        {
            if (!Model.Nodes.ContainsKey(e.SourceId) || !Model.Nodes.ContainsKey(e.TargetId)) continue;
            if (e.SourcePort.Length == 0 || e.TargetPort.Length == 0) continue;

            var a = new PortRef(e.SourceId, e.SourcePort);
            var b = new PortRef(e.TargetId, e.TargetPort);
            _wires.Add((Index(a), Index(b)));
            Link(a, b);
            Link(b, a);
        }
    }

    /// <summary>并查集分区。includeInternal=false 只按导线连通（线号网络）；true 再合并器件内部导通（导通群）。</summary>
    private int[] Partition(ISet<string>? opened, bool includeInternal)
    {
        var parent = Enumerable.Range(0, _ports.Count).ToArray();

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int x, int y)
        {
            var rx = Find(x);
            var ry = Find(y);
            if (rx != ry) parent[rx] = ry;
        }

        foreach (var (a, b) in _wires) Union(a, b);

        if (includeInternal)
        {
            foreach (var (nodeId, used) in _usedByNode)
            {
                if (opened != null && opened.Contains(nodeId)) continue;
                foreach (var (pa, pb) in DeviceKnowledge.InternalPairs(Model.Nodes[nodeId], used))
                    Union(_index[new PortRef(nodeId, pa)], _index[new PortRef(nodeId, pb)]);
            }
        }

        var comp = new int[_ports.Count];
        for (int i = 0; i < comp.Length; i++) comp[i] = Find(i);
        return comp;
    }

    private Dictionary<int, HashSet<string>> PolesByComponent(int[] comp)
    {
        var d = new Dictionary<int, HashSet<string>>();
        foreach (var (portIdx, claim) in _claims)
        {
            if (claim.Pole.Length == 0) continue;
            if (!d.TryGetValue(comp[portIdx], out var set))
                d[comp[portIdx]] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(claim.Pole);
        }
        return d;
    }

    private void BuildNets()
    {
        var comp = Partition(null, includeInternal: false);
        var byComp = new Dictionary<int, NetInfo>();

        for (int i = 0; i < _ports.Count; i++)
        {
            if (!byComp.TryGetValue(comp[i], out var net))
            {
                net = new NetInfo();
                byComp[comp[i]] = net;
                Nets.Add(net);
            }
            net.Ports.Add(_ports[i]);
        }

        foreach (var e in Model.Edges)
        {
            if (e.WireNumber.Length == 0) continue;
            if (!_index.TryGetValue(new PortRef(e.SourceId, e.SourcePort), out var idx)) continue;
            var net = byComp[comp[idx]];
            if (net.Wire.Length == 0) net.Wire = e.WireNumber;
        }
    }

    private void BuildClaims()
    {
        for (int i = 0; i < _ports.Count; i++)
        {
            var node = Model.Nodes[_ports[i].NodeId];
            foreach (var claim in DeviceKnowledge.ClaimsFor(node, _ports[i].Port))
                _claims.Add((i, claim));
        }
    }

    private void BuildGroups()
    {
        var comp = Partition(null, includeInternal: true);
        var byComp = new Dictionary<int, CircuitGroup>();

        for (int i = 0; i < _ports.Count; i++)
        {
            if (!byComp.TryGetValue(comp[i], out var g))
            {
                g = new CircuitGroup { Id = byComp.Count + 1 };
                byComp[comp[i]] = g;
                Groups.Add(g);
            }
            g.Ports.Add(_ports[i]);
            _groupOf[_ports[i]] = g;
        }

        foreach (var (portIdx, claim) in _claims)
        {
            var g = byComp[comp[portIdx]];
            g.Claims.Add(claim);
            if (claim.Pole.Length > 0) g.Poles.Add(claim.Pole);
        }
    }

    /// <summary>
    /// 从电机出发只往电源侧走：到达器件的出线端子(Tn) → 记录该器件 → 再从它的进线端子(Ln)继续。
    /// 从进线端子到达的器件属于下游分支（同一断路器带的其他负载），不会被收进来。接线端子/T 节点视为透明。
    /// </summary>
    private MotorCircuit TraceMotor(CircuitNode motor)
    {
        var mc = new MotorCircuit { MotorId = motor.Id };
        var visited = new HashSet<PortRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<(string Id, int Depth)>();
        var queue = new Queue<(PortRef Port, int Depth)>();

        foreach (var p in UsedPorts(motor.Id)) queue.Enqueue((new PortRef(motor.Id, p), 0));

        while (queue.Count > 0)
        {
            var (cur, depth) = queue.Dequeue();
            if (!visited.Add(cur) || !_adj.TryGetValue(cur, out var nexts)) continue;

            foreach (var o in nexts)
            {
                var node = Model.Nodes[o.NodeId];
                var type = node.Type;

                if (type is "Terminal" or "TNode")
                {
                    foreach (var sibling in _usedByNode[o.NodeId].Where(x => x != o.Port))
                        queue.Enqueue((new PortRef(o.NodeId, sibling), depth));
                    continue;
                }

                if (type is "VF" or "QSR")
                {
                    if (!mc.DriveIds.Contains(node.Id)) mc.DriveIds.Add(node.Id);
                    continue;
                }

                if (!DeviceKnowledge.IsPowerPath(type) || !DeviceKnowledge.IsOutputPort(o.Port)) continue;

                if (seen.Add(node.Id)) found.Add((node.Id, depth));
                foreach (var input in _usedByNode[node.Id].Where(DeviceKnowledge.IsInputPort))
                    queue.Enqueue((new PortRef(node.Id, input), depth + 1));
            }
        }

        mc.DeviceIds.AddRange(found.OrderBy(f => f.Depth).Select(f => f.Id));

        // PE 端子所在导通群里必须出现 PE 电位（接地符号 / PE 端子排 / 电源 PE）
        mc.PeGrounded = _groupOf.TryGetValue(new PortRef(motor.Id, "PE"), out var pg) && pg.Poles.Contains("PE");
        return mc;
    }
}



/// <summary>某个端子带来的电位声明：极性（L1/L2/L3/N/+/-/PE，空串表示只有交直流类别）、交直流类别、电压等级。</summary>
public sealed record PoleClaim(string Pole, string Domain, double? Level, PortRef Source);

/// <summary>
/// 元件“常识”：哪些端子在器件内部导通、哪些端子代表电源电位、哪些是负载。
/// 与你的元件库 type/端子命名绑定——命名不同时，只需要改这一个文件。
/// </summary>
public static class DeviceKnowledge
{
    // 导通时所有端子视为同一电位：触点、按钮、选择开关、端子排、T 节点、跳线
    private static readonly Regex ClosedPath = new(
        @"^(?:[A-Z]{2}_Contact_(?:NO|NC)|KT_(?:NO|NC)_\w+|Button_\w+|Contact_Changeover|Switch_Selector\w*|Terminal|TNode|Wire_Jumper)$",
        RegexOptions.Compiled);

    private static readonly Regex LPort = new(@"^L(\d)$", RegexOptions.Compiled);

    // ───── 器件分类 ─────
    public static bool IsBreaker(string t) => t.StartsWith("Breaker_", StringComparison.Ordinal);
    public static bool IsFuse(string t) => t.StartsWith("Fuse_", StringComparison.Ordinal);
    public static bool IsContactor(string t) => t is "KM_Contactor_Main" or "Contactor_Full";
    public static bool IsThermal(string t) => t == "FR_ThermalRelay";
    public static bool IsPowerPath(string t) => IsBreaker(t) || IsFuse(t) || IsContactor(t) || IsThermal(t) || t == "Switch_QS_3P";
    public static bool IsShortCircuitProtector(string t) => IsBreaker(t) || IsFuse(t);
    public static bool IsContactorCoil(string t) => t is "KM_Contactor_Coil" or "KA_Relay_Coil" || t.StartsWith("KT_Coil", StringComparison.Ordinal);
    public static bool IsVoltageLoad(string t) =>
        IsContactorCoil(t) || t.StartsWith("PilotLight_", StringComparison.Ordinal) || t is "Horn_Sounder" or "Solenoid_Valve";

    public static bool IsOutputPort(string p) => p.Length == 2 && (p[0] == 'T' || p[0] == 't') && char.IsDigit(p[1]);
    public static bool IsInputPort(string p) => p.Length == 2 && (p[0] == 'L' || p[0] == 'l') && char.IsDigit(p[1]);

    // ───── 器件内部导通 ─────
    /// <summary>
    /// 返回器件内部视为导通的端子对（只考虑图中已接线的端子）。
    /// 主回路器件：Ln↔Tn（热继电器另含 95↔96）；触点/按钮/端子排：所有已接线端子互通。
    /// 线圈、负载、电源、PLC 没有内部导通——这正是“负载把电位隔开”的依据。
    /// </summary>
    public static IEnumerable<(string A, string B)> InternalPairs(CircuitNode n, IReadOnlyList<string> used)
    {
        var t = n.Type;

        if (ClosedPath.IsMatch(t))
        {
            for (int i = 1; i < used.Count; i++) yield return (used[0], used[i]);
            yield break;
        }

        if (IsPowerPath(t))
        {
            foreach (var p in used)
            {
                var m = LPort.Match(p);
                if (!m.Success) continue;
                var tp = "T" + m.Groups[1].Value;
                if (used.Contains(tp)) yield return (p, tp);
            }
            if (IsThermal(t) && used.Contains("95") && used.Contains("96")) yield return ("95", "96");
        }
    }

    // ───── 电位声明 ─────
    public static List<PoleClaim> ClaimsFor(CircuitNode n, string port)
    {
        var res = new List<PoleClaim>();
        var src = new PortRef(n.Id, port);
        void Add(string pole, string domain, double? level) => res.Add(new PoleClaim(pole, domain, level, src));
        var t = n.Type;

        if (t == "InterruptionPoint")
        {
            switch (n.Label.Trim().ToUpperInvariant())
            {
                case "L1": case "L2": case "L3": Add(n.Label.Trim().ToUpperInvariant(), "AC", 380); break;
                case "N": Add("N", "AC", null); break;
                case "PE": Add("PE", "PE", null); break;
                case "24V": case "+24V": case "DC24V": Add("+", "DC", 24); break;
                case "0V": case "GND": Add("-", "DC", 24); break;
            }
            return res;
        }

        if (t.StartsWith("Ground_", StringComparison.Ordinal) ||
            (t == "Terminal" && n.Label.Trim().StartsWith("PE", StringComparison.OrdinalIgnoreCase)))
        {
            Add("PE", "PE", null);
            return res;
        }

        if (t == "PowerSupply_24V")
        {
            var p = port.ToUpperInvariant();
            if (p == "L") Add("L", "AC", 220);
            else if (p == "N") Add("N", "AC", 220);
            else if (p == "PE") Add("PE", "PE", null);
            else if (p.StartsWith("+24V", StringComparison.Ordinal)) Add("+", "DC", 24);
            else if (p.StartsWith("0V", StringComparison.Ordinal)) Add("-", "DC", 24);
            return res;
        }

        if (t.StartsWith("PLC", StringComparison.OrdinalIgnoreCase))
        {
            var p = port.ToUpperInvariant();
            if (p == "24V") Add("+", "DC", 24);
            else if (p == "M") Add("-", "DC", 24);
            else if (p.StartsWith("DI", StringComparison.Ordinal) || p.StartsWith("DQ", StringComparison.Ordinal)) Add("", "DC", 24);
            return res;
        }

        if (t == "Motor")
        {
            var p = port.ToUpperInvariant();
            if (p is "U" or "V" or "W") Add("", "AC", 380);
            return res;
        }

        return res;
    }

    // ───── 电压 ─────
    /// <summary>解析 "24V DC" / "DC24V" / "AC220V" / "220VAC" 等；交直流类别或数值不明确时返回 null。</summary>
    public static (string Domain, double Level)? ParseVoltage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.ToUpperInvariant();

        var dc = s.Contains("DC") || s.Contains("直流");
        var ac = s.Contains("AC") || s.Contains("交流");
        if (dc == ac) return null;

        var m = Regex.Match(s, @"(\d+(?:\.\d+)?)\s*V");
        if (!m.Success) m = Regex.Match(s, @"(?:AC|DC)\s*(\d+(?:\.\d+)?)");
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var level))
            return null;

        return (dc ? "DC" : "AC", level);
    }

    /// <summary>两个电位极之间的电压；无法判定返回 null。L 表示“某一相”（单相电源输入），与 L1/L2/L3 无法比较。</summary>
    public static (string Domain, double Level)? VoltageBetween(string p, string q, double dcLevel = 24)
    {
        if (p.Length == 0 || q.Length == 0 || p == q) return null;

        static bool IsPhase(string x) => x is "L1" or "L2" or "L3" or "L";

        if (IsPhase(p) && IsPhase(q))
        {
            if (p == "L" || q == "L") return null;
            return ("AC", 380);
        }
        if ((IsPhase(p) && q == "N") || (IsPhase(q) && p == "N")) return ("AC", 220);
        if ((p == "+" && q == "-") || (p == "-" && q == "+")) return ("DC", dcLevel);
        return null;
    }
}


/// <summary>
/// 把分析结果整理成给 AI 的“事实”：设备清单、网表、电位来源、电机回路、负载电压、急停覆盖、程序已判定的问题、已知缺失信息。
/// AI 不再面对原始连线做多跳推理，只在这份事实上做工程判断。
/// </summary>
public static class FactsBuilder
{
    public static string Build(CircuitAnalyzer a, IReadOnlyList<RuleFinding> findings)
    {
        var root = new JsonObject
        {
            ["devices"] = Devices(a),
            ["nets"] = Nets(a),
            ["potentials"] = Potentials(a),
            ["motorCircuits"] = MotorCircuits(a),
            ["loads"] = Loads(a),
            ["safety"] = Safety(a),
            ["programFindings"] = Findings(findings),
            ["unknowns"] = Arr(Unknowns(a))
        };
        return root.ToJsonString();
    }

    private static JsonArray Devices(CircuitAnalyzer a)
    {
        var arr = new JsonArray();
        foreach (var n in a.Model.Nodes.Values.Where(n => !n.Type.StartsWith("Sheet_", StringComparison.Ordinal) && n.Type != "TextNote"))
        {
            var d = new JsonObject { ["id"] = n.Id, ["label"] = n.Label, ["type"] = n.Type };
            if (n.Attributes.Count > 0)
            {
                var attrs = new JsonObject();
                foreach (var kv in n.Attributes.Take(8)) attrs[kv.Key] = Trunc(kv.Value, 40);
                d["attrs"] = attrs;
            }
            arr.Add(d);
        }
        return arr;
    }

    /// <summary>网表：每个线号网络包含哪些“节点id:端子”。用 id 而不是位号，因为主触点和线圈常常同位号。</summary>
    private static JsonArray Nets(CircuitAnalyzer a)
    {
        var arr = new JsonArray();
        foreach (var net in a.Nets.Where(x => x.Ports.Count >= 2))
        {
            var o = new JsonObject();
            if (net.Wire.Length > 0) o["wire"] = net.Wire;
            o["ports"] = Arr(net.Ports.Select(p => $"{p.NodeId}:{p.Port}"));
            arr.Add(o);
        }
        return arr;
    }

    private static JsonArray Potentials(CircuitAnalyzer a)
    {
        var arr = new JsonArray();
        var claims = a.Groups.SelectMany(g => g.Claims)
            .Where(c => c.Pole.Length > 0)
            .GroupBy(c => (c.Pole, c.Source.NodeId))
            .Select(g => g.First());

        foreach (var c in claims)
        {
            arr.Add(new JsonObject
            {
                ["pole"] = c.Pole,
                ["domain"] = c.Domain,
                ["level"] = c.Level,
                ["node"] = c.Source.NodeId
            });
        }
        return arr;
    }

    private static JsonArray MotorCircuits(CircuitAnalyzer a)
    {
        var arr = new JsonArray();
        foreach (var m in a.Motors)
        {
            var mc = new JsonObject
            {
                ["motor"] = m.MotorId,
                ["label"] = a.Label(m.MotorId),
                ["peGrounded"] = m.PeGrounded
            };

            var chain = new JsonArray();
            foreach (var id in m.DeviceIds)
            {
                var n = a.Model.Nodes[id];
                var c = new JsonObject { ["id"] = id, ["type"] = n.Type };
                var rating = Rating(n);
                if (rating.Length > 0) c["rating"] = rating;
                chain.Add(c);
            }
            mc["chainFromMotor"] = chain;                    // 由电机向电源侧排列
            if (m.DriveIds.Count > 0) mc["drives"] = Arr(m.DriveIds);
            if (!m.Traceable) mc["note"] = "未能追溯到上游器件";

            var motor = a.Model.Nodes[m.MotorId];
            var power = motor.Attr("功率", "POWER", "额定电流");
            if (power.Length > 0) mc["motorData"] = Trunc(power, 40);
            arr.Add(mc);
        }
        return arr;
    }

    private static JsonArray Loads(CircuitAnalyzer a)
    {
        var arr = new JsonArray();
        foreach (var n in a.Model.Nodes.Values.Where(n => DeviceKnowledge.IsVoltageLoad(n.Type)))
        {
            var o = new JsonObject { ["id"] = n.Id, ["label"] = n.Label, ["type"] = n.Type };
            var rated = n.Attr("线圈电压", "额定电压", "工作电压", "电压", "Voltage");
            if (rated.Length > 0) o["ratedVoltage"] = Trunc(rated, 30);

            var supplied = a.SupplyVoltages(n.Id);
            if (supplied.Count > 0)
                o["suppliedVoltage"] = Arr(supplied.Select(s => $"{s.Domain}{s.Level:0.#}V({s.Poles})"));
            arr.Add(o);
        }
        return arr;
    }

    private static JsonObject Safety(CircuitAnalyzer a)
    {
        var estops = a.Model.Nodes.Values.Where(n => n.Type == "Button_EStop").Select(n => n.Id);

        var coils = new JsonArray();
        foreach (var c in a.CoilCoverages())
        {
            coils.Add(new JsonObject
            {
                ["coil"] = c.CoilId,
                ["label"] = a.Label(c.CoilId),
                ["hardwareEnergizable"] = c.HardwareEnergizable,
                ["drivenByPlcOutput"] = c.PlcDriven,
                ["cutByEStops"] = Arr(c.CutByEStops)
            });
        }

        var frs = new JsonArray();
        foreach (var fr in a.Model.Nodes.Values.Where(n => DeviceKnowledge.IsThermal(n.Type)))
        {
            var used = a.UsedPorts(fr.Id);
            frs.Add(new JsonObject
            {
                ["id"] = fr.Id,
                ["auxContactWired"] = used.Contains("95") || used.Contains("96"),
                ["auxToPlcInput"] = a.ReachesPlcInput(fr.Id)
            });
        }

        return new JsonObject { ["estops"] = Arr(estops), ["coils"] = coils, ["thermalRelays"] = frs };
    }

    private static JsonArray Findings(IReadOnlyList<RuleFinding> findings)
    {
        var arr = new JsonArray();
        foreach (var f in findings)
        {
            arr.Add(new JsonObject
            {
                ["ruleId"] = f.RuleId,
                ["severity"] = f.Severity,
                ["message"] = f.Message,
                ["nodes"] = Arr(f.NodeIds),
                ["needsHumanCheck"] = f.NeedsHumanCheck
            });
        }
        return arr;
    }

    /// <summary>已知缺失的输入。让 AI 明确说“无法判断”，而不是编一个结论。</summary>
    private static List<string> Unknowns(CircuitAnalyzer a)
    {
        var list = new List<string>
        {
            "未提供预期短路电流，无法判断断路器分断能力与选择性配合",
            "未提供电缆长度、截面、敷设方式，无法判断压降与载流量",
            "未提供环境温度、海拔等现场条件",
            "未提供接地系统形式（TN-S / TN-C-S 等）"
        };

        foreach (var m in a.Motors)
        {
            foreach (var id in m.DeviceIds)
            {
                var n = a.Model.Nodes[id];
                if (DeviceKnowledge.IsPowerPath(n.Type) && Rating(n).Length == 0)
                    list.Add($"{n.Label}（{id}）未标注额定电流/整定值，无法核对与电机的匹配");
            }
        }
        return list;
    }

    private static string Rating(CircuitNode n) => Trunc(n.Attr("额定电流", "整定", "电流", "规格", "型号"), 30);

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static JsonArray Arr(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var s in items) arr.Add(s);
        return arr;
    }
}

public sealed class RuleDefinition
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("check")] public string Check { get; set; } = "code";       // code = 程序判定；ai = 交给模型判断
    [JsonPropertyName("severity")] public string Severity { get; set; } = "warning";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("standard")] public string Standard { get; set; } = "";     // 依据的标准名称
    [JsonPropertyName("clause")] public string Clause { get; set; } = "";         // 条款号：必须由人工对照现行标准填写
    [JsonPropertyName("verified")] public bool Verified { get; set; }             // 条款号是否已人工核对
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
}

public sealed record RuleFinding(
    string RuleId,
    string Severity,
    string Message,
    IReadOnlyList<string> NodeIds,
    bool NeedsHumanCheck = false);

public static class RuleCatalog
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static List<RuleDefinition> Parse(string json)
        => JsonSerializer.Deserialize<List<RuleDefinition>>(json, Options) ?? new List<RuleDefinition>();

    /// <summary>从嵌入资源读取；资源缺失直接抛异常，不要带着空规则库继续审图。</summary>
    public static List<RuleDefinition> LoadEmbedded(string fileName = "audit_rules.json")
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = $"ElectricalModule.Resources.Prompts.{fileName}";
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"规则库资源未找到: {name}（检查生成操作是否为 EmbeddedResource）");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>给提示词用的规则清单：AI 只能引用这里的 id。</summary>
    public static string ToPromptList(IEnumerable<RuleDefinition> rules)
    {
        var sb = new StringBuilder();
        foreach (var r in rules.Where(r => r.Enabled))
            sb.AppendLine($"- `{r.Id}`（{(r.Check == "code" ? "程序已检查" : "需你判断")}）{r.Title}：{r.Summary}");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// 规则引擎：规则的元数据（严重程度、说明、依据）来自规则库 JSON，判定逻辑写在这里。
/// 单条规则抛异常不会影响其他规则，也不会让审图整体失败。
/// </summary>
public sealed class RuleEngine
{
    private static readonly HashSet<string> PhaseOrPositive = new(StringComparer.Ordinal) { "L1", "L2", "L3", "L", "+" };

    private static readonly Dictionary<string, Func<CircuitAnalyzer, RuleDefinition, IEnumerable<RuleFinding>>> Rules = new()
    {
        ["VOLT-MIX-01"] = VoltMix,
        ["SHORT-01"] = Short,
        ["VOLT-LEVEL-01"] = VoltLevel,
        ["MOTOR-PROT-01"] = MotorProt,
        ["MOTOR-OVERLOAD-01"] = MotorOverload,
        ["MOTOR-SWITCH-01"] = MotorSwitch,
        ["MOTOR-PHASE-01"] = MotorPhase,
        ["SAFE-ESTOP-01"] = SafeEStop,
        ["SAFE-OVERLOAD-02"] = SafeOverload,
        ["CTRL-INTERLOCK-01"] = Interlock,
        ["PE-01"] = Pe,
    };

    private readonly Dictionary<string, RuleDefinition> _defs;

    public RuleEngine(IEnumerable<RuleDefinition> catalog)
        => _defs = catalog.Where(d => d.Enabled && d.Check == "code").ToDictionary(d => d.Id, StringComparer.Ordinal);

    public List<RuleFinding> Run(CircuitAnalyzer a)
    {
        var all = new List<RuleFinding>();
        foreach (var (id, fn) in Rules)
        {
            if (!_defs.TryGetValue(id, out var def)) continue;
            try
            {
                all.AddRange(fn(a, def));
            }
            catch (Exception ex)
            {
                all.Add(new RuleFinding(id, "info", $"规则执行异常（已跳过）：{ex.Message}", Array.Empty<string>(), true));
            }
        }
        return all;
    }

    private static RuleFinding F(RuleDefinition d, string message, IReadOnlyList<string> nodeIds, bool human = false)
        => new(d.Id, d.Severity, message, nodeIds, human);

    // ═════════════ 电压 / 短路 ═════════════

    /// <summary>交流电位与直流电位出现在同一个导通群。</summary>
    private static IEnumerable<RuleFinding> VoltMix(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var g in a.Groups)
        {
            var ac = g.Claims.FirstOrDefault(c => c.Domain == "AC");
            var dc = g.Claims.FirstOrDefault(c => c.Domain == "DC");
            if (ac == null || dc == null) continue;

            yield return F(def,
                $"交流与直流电位连在同一导通网络：{a.Describe(ac.Source)}（交流）↔ {a.Describe(dc.Source)}（直流）",
                new[] { ac.Source.NodeId, dc.Source.NodeId });
        }
    }

    /// <summary>同一个导通群里出现两个不同电位极（中间没有负载隔开）。</summary>
    private static IEnumerable<RuleFinding> Short(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var g in a.Groups)
        {
            var poles = new HashSet<string>(g.Poles, StringComparer.Ordinal);

            // "L" 是“某一相”的占位（单相电源输入），与 L1/L2/L3 不冲突
            if (poles.Contains("L") && poles.Overlaps(new[] { "L1", "L2", "L3" })) poles.Remove("L");
            // PE 与 N 或 0V 等电位连接是常见做法；只有与相线/正极相连才算短路
            if (poles.Contains("PE") && !poles.Overlaps(PhaseOrPositive)) poles.Remove("PE");
            if (poles.Count < 2) continue;

            var sources = g.Claims.Where(c => c.Pole.Length > 0).GroupBy(c => c.Pole).Select(x => x.First()).ToList();
            yield return F(def,
                $"不同电位被直接短接（中间无负载）：{string.Join(" 与 ", sources.Select(c => $"{c.Pole}[{a.Describe(c.Source)}]"))}",
                sources.Select(c => c.Source.NodeId).Distinct().ToList());
        }
    }

    /// <summary>线圈/指示灯等的额定电压（含交直流类别）与实际接入的电位差不符。</summary>
    private static IEnumerable<RuleFinding> VoltLevel(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var n in a.Model.Nodes.Values.Where(n => DeviceKnowledge.IsVoltageLoad(n.Type)))
        {
            var rated = DeviceKnowledge.ParseVoltage(n.Attr("线圈电压", "额定电压", "工作电压", "电压", "Voltage"));
            if (rated == null) continue;

            var supplied = a.SupplyVoltages(n.Id);
            if (supplied.Count == 0) continue;               // 供电电位无法判定：不下结论

            var r = rated.Value;
            var ok = supplied.Any(s => s.Domain == r.Domain && Math.Abs(s.Level - r.Level) <= r.Level * 0.1);
            if (ok) continue;

            yield return F(def,
                $"{n.Label}（{n.Id}）额定 {r.Domain}{r.Level:0.#}V，实际接在 " +
                string.Join("、", supplied.Select(s => $"{s.Poles} 之间（{s.Domain}{s.Level:0.#}V）")),
                new[] { n.Id });
        }
    }

    // ═════════════ 电机回路 ═════════════

    private static IEnumerable<RuleFinding> MotorProt(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var m in a.Motors)
        {
            if (m.DriveIds.Count > 0) continue;               // 由变频器/软启动器供电：上游保护另行确认

            if (!m.Traceable)
            {
                yield return F(def,
                    $"{a.Label(m.MotorId)} 无法追溯到上游主回路器件（电机未接入主回路，或主回路端子不是 L1~L3/T1~T3 命名），其余电机规则已跳过",
                    new[] { m.MotorId }, human: true);
                continue;
            }

            var hasProtector = m.DeviceIds.Any(id => DeviceKnowledge.IsShortCircuitProtector(a.Model.Nodes[id].Type));
            if (!hasProtector)
                yield return F(def, $"{a.Label(m.MotorId)} 上游未发现断路器或熔断器（短路保护）", new[] { m.MotorId });
        }
    }

    private static IEnumerable<RuleFinding> MotorOverload(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var m in a.Motors.Where(m => m.Traceable && m.DriveIds.Count == 0))
        {
            var chain = m.DeviceIds.Select(id => a.Model.Nodes[id]).ToList();
            if (chain.Any(n => DeviceKnowledge.IsThermal(n.Type))) continue;

            // 电动机保护型断路器自带过载保护：属性里写明才采信
            var mpcb = chain.Any(n => DeviceKnowledge.IsBreaker(n.Type) &&
                n.Attributes.Values.Any(v => v.Contains("电动机保护") || v.Contains("热磁") ||
                                             v.Contains("MPCB", StringComparison.OrdinalIgnoreCase)));
            if (mpcb) continue;

            yield return F(def,
                $"{a.Label(m.MotorId)} 回路中没有热继电器，也未标注电动机保护型断路器（过载保护）；若使用其他电动机保护装置请确认",
                new[] { m.MotorId }, human: true);
        }
    }

    private static IEnumerable<RuleFinding> MotorSwitch(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var m in a.Motors.Where(m => m.Traceable && m.DriveIds.Count == 0))
        {
            if (m.DeviceIds.Any(id => DeviceKnowledge.IsContactor(a.Model.Nodes[id].Type))) continue;
            yield return F(def, $"{a.Label(m.MotorId)} 回路中没有接触器或驱动器，无法远程通断控制", new[] { m.MotorId });
        }
    }

    /// <summary>主回路 Tn→Ln、Tn→电机 U/V/W 的相序必须一一对应；正反转换相回路会合法地交叉，因此需要人工确认。</summary>
    private static IEnumerable<RuleFinding> MotorPhase(CircuitAnalyzer a, RuleDefinition def)
    {
        static (char Kind, int Idx)? Phase(CircuitNode n, string port)
        {
            if (DeviceKnowledge.IsPowerPath(n.Type))
            {
                if (DeviceKnowledge.IsOutputPort(port)) return ('T', port[1] - '0');
                if (DeviceKnowledge.IsInputPort(port)) return ('L', port[1] - '0');
            }
            if (n.Type == "Motor" && port.Length == 1)
            {
                var i = "UVW".IndexOf(char.ToUpperInvariant(port[0]));
                if (i >= 0) return ('M', i + 1);
            }
            return null;
        }

        var count = 0;
        foreach (var e in a.Model.Edges)
        {
            if (!a.Model.Nodes.TryGetValue(e.SourceId, out var sn) || !a.Model.Nodes.TryGetValue(e.TargetId, out var tn)) continue;
            var x = Phase(sn, e.SourcePort);
            var y = Phase(tn, e.TargetPort);
            if (x == null || y == null) continue;

            var (src, dst) = x.Value.Kind == 'T' ? (x.Value, y.Value) : (y.Value, x.Value);
            if (src.Kind != 'T' || dst.Kind == 'T' || src.Idx == dst.Idx) continue;

            if (++count > 10) yield break;
            yield return F(def,
                $"相序交叉：{a.Describe(new PortRef(e.SourceId, e.SourcePort))} → {a.Describe(new PortRef(e.TargetId, e.TargetPort))}（正反转/换相回路属正常，请确认）",
                new[] { e.SourceId, e.TargetId }, human: true);
        }
    }

    private static IEnumerable<RuleFinding> Pe(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var m in a.Motors.Where(m => !m.PeGrounded))
            yield return F(def,
                $"{a.Label(m.MotorId)} 的 PE 端子未连接到保护接地（未发现 PE 电位、接地符号或 PE 端子排）",
                new[] { m.MotorId }, human: true);
    }

    // ═════════════ 安全回路 ═════════════

    private static bool IsCoil(CircuitNode n) => DeviceKnowledge.IsContactorCoil(n.Type);

    private static IEnumerable<RuleFinding> SafeEStop(CircuitAnalyzer a, RuleDefinition def)
    {
        var estops = a.Model.Nodes.Values.Where(n => n.Type == "Button_EStop").ToList();
        var coverages = a.CoilCoverages();

        if (estops.Count == 0)
        {
            if (a.Motors.Count > 0 || coverages.Count > 0)
                yield return F(def, "图中未设置急停按钮；若急停位于其他图纸或安全回路中，请人工确认", Array.Empty<string>(), human: true);
            yield break;
        }

        // 硬件可通电的线圈：至少要有一个急停串在它的供电路径上
        foreach (var c in coverages.Where(c => c.HardwareEnergizable && c.CutByEStops.Count == 0))
        {
            var ids = new List<string> { c.CoilId };
            ids.AddRange(estops.Select(e => e.Id));
            yield return F(def,
                $"急停动作后线圈 {a.Label(c.CoilId)}（{c.CoilId}）仍可通电：没有任何急停串联在其供电回路中", ids);
        }

        // PLC 输出驱动的线圈：图上无法证明硬件切断，只能提示
        var plcDriven = coverages.Where(c => c.PlcDriven && !c.HardwareEnergizable).ToList();
        if (plcDriven.Count > 0)
            yield return F(def,
                $"线圈 {string.Join("、", plcDriven.Select(c => a.Label(c.CoilId)))} 由 PLC 输出驱动：请确认急停在硬件上切断其供电（或使用安全继电器），不能仅靠 PLC 程序实现",
                plcDriven.Select(c => c.CoilId).ToList(), human: true);
    }

    private static IEnumerable<RuleFinding> SafeOverload(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var fr in a.Model.Nodes.Values.Where(n => DeviceKnowledge.IsThermal(n.Type)))
        {
            var used = a.UsedPorts(fr.Id);
            if (!used.Contains("95") && !used.Contains("96"))
            {
                yield return F(def, $"热继电器 {fr.Label}（{fr.Id}）的保护触点 95/96 未接线", new[] { fr.Id });
                continue;
            }

            var circuit = a.Motors.FirstOrDefault(m => m.DeviceIds.Contains(fr.Id));
            if (circuit == null) continue;

            // 与该电机接触器同位号的线圈
            var contactorLabels = circuit.DeviceIds.Select(id => a.Model.Nodes[id])
                .Where(n => DeviceKnowledge.IsContactor(n.Type)).Select(n => n.Label).ToHashSet();
            var coils = a.Model.Nodes.Values.Where(n => IsCoil(n) && contactorLabels.Contains(n.Label)).ToList();
            if (coils.Count == 0) continue;

            var toPlc = a.ReachesPlcInput(fr.Id);
            foreach (var coil in coils)
            {
                if (!a.CanEnergize(coil.Id)) continue;                                         // 非硬件供电：无法分析
                if (!a.CanEnergize(coil.Id, new HashSet<string> { fr.Id })) continue;          // 触点已串入线圈回路
                if (toPlc) continue;                                                           // 已接入 PLC，由程序处理

                yield return F(def,
                    $"热继电器 {fr.Label} 的保护触点既未串入接触器线圈 {coil.Label}（{coil.Id}）回路，也未接入 PLC 输入：过载时无法切断接触器",
                    new[] { fr.Id, coil.Id });
            }
        }
    }

    /// <summary>同一电机由两个及以上接触器带动（正反转/星三角）：每个线圈回路应串入对方的常闭辅助触点。</summary>
    private static IEnumerable<RuleFinding> Interlock(CircuitAnalyzer a, RuleDefinition def)
    {
        foreach (var m in a.Motors)
        {
            var contactors = m.DeviceIds.Select(id => a.Model.Nodes[id]).Where(n => DeviceKnowledge.IsContactor(n.Type)).ToList();
            if (contactors.Count < 2) continue;

            foreach (var ka in contactors)
            {
                var coils = a.Model.Nodes.Values.Where(n => IsCoil(n) && n.Label == ka.Label).ToList();
                foreach (var kb in contactors.Where(c => c.Id != ka.Id && c.Label != ka.Label))
                {
                    var ncOfB = a.Model.Nodes.Values
                        .Where(n => n.Type == "KM_Contact_NC" && n.Label == kb.Label)
                        .Select(n => n.Id).ToHashSet();

                    foreach (var coil in coils)
                    {
                        if (!a.CanEnergize(coil.Id)) continue;
                        if (ncOfB.Count > 0 && !a.CanEnergize(coil.Id, ncOfB)) continue;   // 互锁已串入

                        yield return F(def,
                            $"{ka.Label} 与 {kb.Label} 同带电机 {a.Label(m.MotorId)}（疑似正反转/星三角），但 {ka.Label} 线圈回路未串入 {kb.Label} 的常闭辅助触点互锁；若两个接触器是串联冗余关系可忽略",
                            new[] { coil.Id, ka.Id, kb.Id }, human: true);
                    }
                }
            }
        }
    }
}


public sealed record AiParseResult(List<AuditIssue> Issues, int Dropped, bool Ok);

/// <summary>
/// 解析 AI 审图输出，并逐条做“事实核对”：targetId / evidence 引用的器件必须真实存在，
/// 否则视为编造，整条丢弃。这样 AI 的意见至少都指向图纸里真实存在的东西。
/// 假设 AuditIssue 的构造为 (TargetId, Severity, Message, FromLocalRule = false)，与现有代码一致。
/// </summary>
public static class AiAuditParser
{
    private static readonly HashSet<string> Severities = new(StringComparer.Ordinal) { "error", "warning", "info" };

    public static AiParseResult Parse(string? aiText, CircuitModel model, IEnumerable<RuleDefinition> catalog)
    {
        var issues = new List<AuditIssue>();
        var text = aiText ?? "";
        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start < 0 || end <= start) return new AiParseResult(issues, 0, false);

        JsonArray? arr;
        try
        {
            arr = JsonNode.Parse(text[start..(end + 1)],
                new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonArray;
        }
        catch (JsonException)
        {
            return new AiParseResult(issues, 0, false);
        }
        if (arr == null) return new AiParseResult(issues, 0, false);

        var knownRules = catalog.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var dropped = 0;

        foreach (var item in arr.OfType<JsonObject>())
        {
            var targetId = CircuitModel.Str(item["targetId"]);
            var message = CircuitModel.Str(item["message"]);
            if (message.Length == 0) { dropped++; continue; }

            // 核对：targetId 与 evidence 里的每一项都必须真实存在
            var grounded = targetId.Length == 0 || model.Nodes.ContainsKey(targetId);
            if (grounded && item["evidence"] is JsonArray evidence)
            {
                foreach (var e in evidence)
                {
                    var s = CircuitModel.Str(e);
                    var nodeId = s.Contains(':') ? s[..s.IndexOf(':')] : s;
                    if (nodeId.Length > 0 && !model.Nodes.ContainsKey(nodeId)) { grounded = false; break; }
                }
            }
            if (!grounded) { dropped++; continue; }

            var severity = CircuitModel.Str(item["severity"]).ToLowerInvariant();
            if (!Severities.Contains(severity)) severity = "warning";

            var ruleId = CircuitModel.Str(item["ruleId"]);
            var prefix = ruleId.Length > 0 && knownRules.Contains(ruleId) ? $"[{ruleId}] " : "";

            var low = CircuitModel.Str(item["confidence"]).Equals("low", StringComparison.OrdinalIgnoreCase);
            var human = CircuitModel.Str(item["needsHumanCheck"]).Equals("true", StringComparison.OrdinalIgnoreCase);
            var suffix = low || human ? "（AI 意见，需人工确认）" : "（AI 意见）";

            issues.Add(new AuditIssue(targetId, severity, $"{prefix}{message}{suffix}"));
        }
        return new AiParseResult(issues, dropped, true);
    }
}