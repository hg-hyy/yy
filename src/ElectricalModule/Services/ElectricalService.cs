using Core.Models;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ElectricalModule.Services;


/// <summary>
/// 把 WireListRow（From/To 为 "位号:端子"）整理成可遍历的端子图。
/// PLC I/O 提取和选型校核都需要“沿导线找对端器件”，共用这一份。
/// </summary>
public  class WireGraph
{
    public readonly record struct Endpoint(string Label, string Port);

    public Dictionary<string, SelectedComponentInfo> ByName { get; } = new(StringComparer.Ordinal);
    public Dictionary<Endpoint, List<Endpoint>> Neighbors { get; } = new();
    public ILookup<string, Endpoint> EndpointsByLabel { get; private set; } =
        Array.Empty<Endpoint>().ToLookup(e => e.Label);

    public static Endpoint Parse(string? text)
    {
        var s = text?.Trim() ?? "";
        var i = s.IndexOf(':');
        return i < 0 ? new Endpoint(s, "") : new Endpoint(s[..i].Trim(), s[(i + 1)..].Trim());
    }

    public static WireGraph Build(IEnumerable<SelectedComponentInfo> nodes, IEnumerable<WireListRow> edges)
    {
        var g = new WireGraph();

        foreach (var n in nodes)
        {
            if (!string.IsNullOrEmpty(n.Name) && !g.ByName.ContainsKey(n.Name))
                g.ByName[n.Name] = n;
        }

        var all = new List<Endpoint>();
        foreach (var e in edges)
        {
            var a = Parse(e.From);
            var b = Parse(e.To);
            if (a.Label.Length == 0 || b.Label.Length == 0) continue;
            g.Link(a, b);
            g.Link(b, a);
            all.Add(a);
            all.Add(b);
        }

        g.EndpointsByLabel = all.Distinct().ToLookup(e => e.Label);
        return g;
    }

    public IReadOnlyList<Endpoint> Next(Endpoint e)
        => Neighbors.TryGetValue(e, out var list) ? list : Array.Empty<Endpoint>();

    private void Link(Endpoint a, Endpoint b)
    {
        if (!Neighbors.TryGetValue(a, out var list))
            Neighbors[a] = list = new List<Endpoint>();
        list.Add(b);
    }
}


public static class ElectricalService
{

    // 本机规则：悬空引脚检查（保持不变）
    public static List<DanglingPortIssue> ParseDanglingReport(string json)
    {
        var result = new List<DanglingPortIssue>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                result.Add(new DanglingPortIssue(
                    item.GetProperty("nodeId").GetString() ?? "",
                    item.GetProperty("portId").GetString() ?? "",
                    item.TryGetProperty("symbolType", out var st) ? st.GetString() : null));
            }
        }
        catch { }
        return result;
    }

    // AI 审图结果解析：从模型输出中提取合法的 JSON 数组（容错处理夹带文字的情况）
    public static List<AuditIssue> ParseAuditIssues(string aiText)
    {
        var result = new List<AuditIssue>();
        int start = aiText.IndexOf('[');
        int end = aiText.LastIndexOf(']');
        if (start < 0 || end < 0 || end <= start) return result;

        try
        {
            var arrText = aiText[start..(end + 1)];
            using var doc = JsonDocument.Parse(arrText);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                result.Add(new AuditIssue(
                    el.TryGetProperty("targetId", out var tid) ? tid.GetString() ?? "" : "",
                    el.TryGetProperty("severity", out var sev) ? sev.GetString() ?? "info" : "info",
                    el.TryGetProperty("message", out var msg) ? msg.GetString() ?? "" : ""
                ));
            }
        }
        catch { /* 解析失败返回空列表，交由上层提示“AI 返回格式异常” */ }
        return result;
    }


    /// <summary>
    /// 根据额定电流查找 GB/T 安全载流量与推荐铜导线截面 (多芯穿管/线槽明敷安全基准)
    /// </summary>
    public static string RecommendWireCrossSection(double currentA)
    {
        if (currentA <= 12) return "BVR 1.5 mm²";
        if (currentA <= 19) return "BVR 2.5 mm²";
        if (currentA <= 26) return "BVR 4.0 mm²";
        if (currentA <= 35) return "BVR 6.0 mm²";
        if (currentA <= 50) return "BVR 10 mm²";
        if (currentA <= 70) return "BVR 16 mm²";
        if (currentA <= 95) return "BVR 25 mm²";
        if (currentA <= 125) return "BVR 35 mm²";
        return "BVR 50 mm² 以上 (需双并或铜排)";
    }

 
    //   - 主回路器件端子按 L1~L3（进线）/ T1~T3（出线）命名，否则上游追溯会找不到器件（会给出提示，不会误判）
    //   - 电机的 Attributes 里功率/额定电流写在 key 含“功率”“电流”的属性中；断路器/接触器/热继电器的额定电流写在“额定电流”“规格”等属性中
    //   - 下面的系数（BreakerFactor 等）是通用经验值

    public class ElectricalSizingResult
    {
        public string MotorId { get; set; } = "";
        public string MotorLabel { get; set; } = "";
        public double PowerKw { get; set; }
        public double RatedCurrentA { get; set; }
        public string CurrentSource { get; set; } = "";            // 新增：电流来自属性还是按功率估算
        public string RecommendedBreaker { get; set; } = "";
        public string RecommendedContactor { get; set; } = "";
        public string RecommendedThermalRelay { get; set; } = "";
        public string RecommendedWireCrossSection { get; set; } = "";
        public List<string> Errors { get; set; } = new();          // 新增：图纸实配器件与计算值不匹配
        public List<string> Warnings { get; set; } = new();
    }

    public sealed record MotorSizing(
        double Ie, double? BreakerAmp, int? ContactorAmp, string? ContactorModel,
        double ThermalMin, double ThermalMax, string Cable);

    // ───── 参数（按企业标准调整）─────
    private const double RatedVoltageV = 380;
    private const double PowerFactor = 0.85;      // 经验值，小功率电机实际偏低
    private const double Efficiency = 0.88;
    private const double BreakerFactor = 1.3;     // 断路器额定电流 ≈ 1.3×Ie，再取标准值
    private const double ContactorFactor = 1.25;  // 接触器 AC-3 额定电流留 25% 裕量
    private const double CabinetDerating = 0.8;   // 柜内成束敷设/环境温度降容系数

    private static readonly double[] BreakerSeries = { 6, 10, 16, 20, 25, 32, 40, 50, 63, 80, 100, 125, 160, 200, 250 };

    // AC-3 额定电流 → 常见 CJX2 系列型号；品牌不同请自行替换
    private static readonly Dictionary<int, string> ContactorModels = new()
    {
        [9] = "CJX2-0910",
        [12] = "CJX2-1210",
        [18] = "CJX2-1810",
        [25] = "CJX2-2510",
        [32] = "CJX2-3210",
        [40] = "CJX2-4011",
        [50] = "CJX2-5011",
        [65] = "CJX2-6511",
        [80] = "CJX2-8011",
        [95] = "CJX2-9511"
    };

    private static readonly HashSet<string> PowerPathTypes = new(StringComparer.Ordinal)
    {
        "Breaker_1P", "Breaker_2P", "Breaker_3P", "Switch_QS", "Fuse_1P", "Fuse_3P",
        "KM_Contactor_Main", "KM_Contactor_Full", "FR_ThermalRelay"
    };

    /// <summary>从文本提取功率（kW）。必须带单位；allowBareNumber 仅用于明确是“功率”属性的纯数字，此时按 kW 计并标记 assumedUnit。</summary>
    public static bool TryParsePowerKw(string? text, bool allowBareNumber, out double kw, out bool assumedUnit)
    {
        kw = 0;
        assumedUnit = false;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var m = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*(kW|千瓦|W|瓦)", RegexOptions.IgnoreCase);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
        {
            var unit = m.Groups[2].Value;
            kw = unit.Equals("W", StringComparison.OrdinalIgnoreCase) || unit == "瓦" ? v / 1000.0 : v;
            return kw > 0;
        }

        if (allowBareNumber)
        {
            var b = Regex.Match(text.Trim(), @"^\d+(?:\.\d+)?$");
            if (b.Success && double.TryParse(b.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bare))
            {
                kw = bare;
                assumedUnit = true;
                return kw > 0;
            }
        }
        return false;
    }

    /// <summary>兼容旧调用（BOM 在用）：解析失败返回 0。</summary>
    public static double ExtractPowerKw(string text)
        => TryParsePowerKw(text, true, out var kw, out _) ? kw : 0;

    /// <summary>三相 380V 额定电流：Ie = P / (√3·U·cosφ·η)，与注释一致（约 2.03 A/kW）。</summary>
    public static double CalculateMotorRatedCurrent(double powerKw)
    {
        if (powerKw <= 0) return 0;
        return Math.Round(powerKw * 1000 / (Math.Sqrt(3) * RatedVoltageV * PowerFactor * Efficiency), 1);
    }

    private static double? PickStandard(double need, double[] series)
    {
        foreach (var s in series)
            if (s >= need) return s;
        return null;
    }

    /// <summary>按额定电流给出一套选型建议（BOM 也应调用它，保证两处结果一致）。</summary>
    public static MotorSizing SizeMotor(double ie)
    {
        var breaker = PickStandard(ie * BreakerFactor, BreakerSeries);

        int? contactorAmp = null;
        foreach (var k in ContactorModels.Keys.OrderBy(k => k))
        {
            if (k >= ie * ContactorFactor) { contactorAmp = k; break; }
        }

        // 电缆要同时满足负载电流和上级保护整定（电缆载流量不能低于保护器额定值），再考虑降容
        var protect = breaker ?? ie * BreakerFactor;
        var cable = RecommendWireCrossSection(Math.Max(ie, protect) / CabinetDerating);

        return new MotorSizing(
            ie, breaker, contactorAmp,
            contactorAmp is { } c ? ContactorModels[c] : null,
            Math.Round(ie * 0.8, 1), Math.Round(ie * 1.2, 1), cable);
    }

    public static List<ElectricalSizingResult> AnalyzeSizing(List<SelectedComponentInfo> nodes, List<WireListRow> edges)
    {
        var results = new List<ElectricalSizingResult>();
        var graph = WireGraph.Build(nodes, edges);

        foreach (var motor in nodes.Where(n => n.SymbolType == "Motor"))
        {
            var r = new ElectricalSizingResult { MotorId = motor.Id, MotorLabel = motor.Name };
            results.Add(r);

            var powerKw = ReadPowerKw(motor, r.Warnings);
            double? nameplate = ReadAmpNumbers(motor).Where(x => x > 0).Cast<double?>().FirstOrDefault();

            // 不再静默按 3.0kW 兜底：没有数据就明确告诉用户
            if (powerKw == null && nameplate == null)
            {
                r.Warnings.Add("未找到功率或额定电流，已跳过选型计算（请在电机属性中填写，如 功率=5.5kW 或 额定电流=11A）");
                r.RecommendedBreaker = r.RecommendedContactor = r.RecommendedThermalRelay = r.RecommendedWireCrossSection = "-";
                continue;
            }

            double ie;
            if (nameplate.HasValue)
            {
                ie = nameplate.Value;
                r.CurrentSource = "属性中的额定电流";
                if (powerKw.HasValue)
                {
                    var calc = CalculateMotorRatedCurrent(powerKw.Value);
                    if (Math.Abs(calc - ie) / ie > 0.25)
                        r.Warnings.Add($"属性中的额定电流 {ie:0.#}A 与按功率 {powerKw.Value:0.##}kW 估算的 {calc:0.#}A 差异较大，请核对");
                }
            }
            else
            {
                ie = CalculateMotorRatedCurrent(powerKw!.Value);
                r.CurrentSource = $"按功率估算：380V，cosφ={PowerFactor}，η={Efficiency}";
            }

            r.PowerKw = powerKw ?? 0;
            r.RatedCurrentA = ie;

            var s = SizeMotor(ie);
            r.RecommendedBreaker = s.BreakerAmp is { } b
                ? $"额定电流 {b:0.#}A（≥ {BreakerFactor}×Ie，取标准值；电动机保护型断路器请按 Ie 整定）"
                : "超出常用规格范围，需人工选型";
            r.RecommendedContactor = s.ContactorModel is { } cm
                ? $"{cm}（AC-3 额定 ≥ {ie * ContactorFactor:0.#}A；常见 CJX2 系列，请按实际品牌核对）"
                : "超出 95A，需人工选型";
            r.RecommendedThermalRelay = $"整定范围需覆盖 {s.ThermalMin}A ~ {s.ThermalMax}A，按 {ie:0.#}A 整定";
            r.RecommendedWireCrossSection = s.Cable;

            // 真正的“校核”：把图纸上实际连在电机回路里的器件与上面的计算值比对
            CheckUpstreamDevices(r, ie, TraceUpstreamDevices(motor, graph));
        }

        return results;
    }

    // ───── 上游器件追溯 ─────

    private static bool IsOutputPort(string p) => p.Length >= 2 && (p[0] == 'T' || p[0] == 't') && char.IsDigit(p[1]);
    private static bool IsInputPort(string p) => p.Length >= 2 && (p[0] == 'L' || p[0] == 'l') && char.IsDigit(p[1]);

    /// <summary>
    /// 从电机出发，沿导线只往电源侧走：到达器件的出线端子(T*) → 记录该器件 → 再从它的进线端子(L*)继续。
    /// 从进线端子到达的器件属于“下游分支”（例如同一断路器带的另一台电机），不会被收进来。
    /// 接线端子和 T 节点视为透明。
    /// </summary>
    private static List<SelectedComponentInfo> TraceUpstreamDevices(SelectedComponentInfo motor, WireGraph g)
    {
        var result = new List<SelectedComponentInfo>();
        var seenDevices = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<WireGraph.Endpoint>();
        var queue = new Queue<WireGraph.Endpoint>(g.EndpointsByLabel[motor.Name]);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur)) continue;

            foreach (var o in g.Next(cur))
            {
                if (!g.ByName.TryGetValue(o.Label, out var node)) continue;
                var type = node.SymbolType ?? "";

                if (type is "Terminal" or "TNode")
                {
                    foreach (var sibling in g.EndpointsByLabel[o.Label].Where(e => e.Port != o.Port))
                        queue.Enqueue(sibling);
                    continue;
                }

                if (!PowerPathTypes.Contains(type) || !IsOutputPort(o.Port)) continue;

                if (seenDevices.Add(node.Name)) result.Add(node);
                foreach (var input in g.EndpointsByLabel[node.Name].Where(e => IsInputPort(e.Port)))
                    queue.Enqueue(input);
            }
        }
        return result;
    }

    private static void CheckUpstreamDevices(ElectricalSizingResult r, double ie, List<SelectedComponentInfo> chain)
    {
        var breakers = chain.Where(d => d.SymbolType is "Breaker_1P" or "Breaker_2P" or "Breaker_3P" or "Switch_QS_3P").ToList();
        var contactors = chain.Where(d => d.SymbolType is "KM_Contactor_Main" or "Contactor_Full").ToList();
        var thermals = chain.Where(d => d.SymbolType == "FR_ThermalRelay").ToList();

        if (breakers.Count == 0)
            r.Warnings.Add("电机上游未找到断路器/隔离开关（也可能是主回路端子不是 L1~L3/T1~T3 命名，导致无法追溯）");
        if (contactors.Count == 0)
            r.Warnings.Add("电机上游未找到接触器（使用变频器/软启动器时可忽略）");
        if (thermals.Count == 0)
            r.Warnings.Add("电机上游未找到热继电器（使用变频器/软启动器/电动机保护断路器时可忽略）");

        foreach (var d in breakers)
        {
            var amps = ReadAmpNumbers(d);
            if (amps.Count == 0) { r.Warnings.Add($"{d.Name} 未标注额定电流，无法比对（在属性中填写，如 额定电流=25A）"); continue; }
            if (amps[0] < ie)
                r.Errors.Add($"{d.Name} 额定 {amps[0]:0.#}A 小于电机额定电流 {ie:0.#}A，运行时会误跳闸");
        }

        foreach (var d in contactors)
        {
            var amps = ReadAmpNumbers(d);
            if (amps.Count == 0) { r.Warnings.Add($"{d.Name} 未标注额定电流，无法比对"); continue; }
            if (amps[0] < ie)
                r.Errors.Add($"{d.Name} 额定 {amps[0]:0.#}A 小于电机额定电流 {ie:0.#}A，接触器容量不足");
            else if (amps[0] < ie * ContactorFactor)
                r.Warnings.Add($"{d.Name} 额定 {amps[0]:0.#}A 低于推荐裕量 {ie * ContactorFactor:0.#}A（频繁启停或带载启动时建议留足裕量）");
        }

        foreach (var d in thermals)
        {
            var amps = ReadAmpNumbers(d);
            if (amps.Count == 0) { r.Warnings.Add($"{d.Name} 未标注整定范围/电流，无法比对（如 整定电流=9-13A）"); continue; }

            if (amps.Count >= 2)
            {
                var lo = amps.Min();
                var hi = amps.Max();
                if (ie < lo || ie > hi)
                    r.Errors.Add($"{d.Name} 整定范围 {lo:0.#}~{hi:0.#}A 不覆盖电机额定电流 {ie:0.#}A");
            }
            else if (Math.Abs(amps[0] - ie) / ie > 0.15)
            {
                r.Warnings.Add($"{d.Name} 整定值 {amps[0]:0.#}A 与电机额定电流 {ie:0.#}A 偏差超过 15%");
            }
        }
    }

    // ───── 属性读取 ─────

    private static readonly string[] CurrentKeys = { "额定电流", "整定", "电流", "Current", "In", "Ie" };
    private static readonly string[] SpecKeys = { "规格", "型号", "SPEC", "MODEL" };

    private static bool KeyMatches(string key, string pattern)
        => pattern.Length <= 2
            ? key.Equals(pattern, StringComparison.OrdinalIgnoreCase)       // "In"/"Ie" 必须整词匹配，避免命中 Input 等
            : key.Contains(pattern, StringComparison.OrdinalIgnoreCase);

    // 分断/短路/漏电电流不是额定电流，必须排除
    private static bool IsExcludedCurrentKey(string key)
        => key.Contains("分断") || key.Contains("短路") || key.Contains("漏") ||
           key.Contains("Icu", StringComparison.OrdinalIgnoreCase) || key.Contains("Ics", StringComparison.OrdinalIgnoreCase);

    private static double Num(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static List<double> AmpWithUnit(string v)
        => Regex.Matches(v, @"(\d+(?:\.\d+)?)\s*A(?![A-Za-z])", RegexOptions.IgnoreCase)
                .Select(m => Num(m.Groups[1].Value)).ToList();

    /// <summary>读取器件的电流数值：区间写法 "9-13A" 返回两个数；单值返回一个数；读不到返回空。</summary>
    private static List<double> ReadAmpNumbers(SelectedComponentInfo d)
    {
        foreach (var pattern in CurrentKeys)
        {
            foreach (var a in d.Attributes.Where(a => KeyMatches(a.Key, pattern) && !IsExcludedCurrentKey(a.Key)))
            {
                var v = a.Value ?? "";

                var range = Regex.Match(v, @"(\d+(?:\.\d+)?)\s*[-~～—]\s*(\d+(?:\.\d+)?)");
                if (range.Success) return new List<double> { Num(range.Groups[1].Value), Num(range.Groups[2].Value) };

                var withUnit = AmpWithUnit(v);
                if (withUnit.Count > 0) return withUnit;

                var bare = Regex.Matches(v, @"\d+(?:\.\d+)?");
                if (bare.Count > 0) return bare.Select(m => Num(m.Value)).ToList();
            }
        }

        // 规格/型号里只接受带 A 单位的数值，避免把型号里的数字当成电流
        foreach (var pattern in SpecKeys)
        {
            foreach (var a in d.Attributes.Where(a => KeyMatches(a.Key, pattern)))
            {
                var withUnit = AmpWithUnit(a.Value ?? "");
                if (withUnit.Count > 0) return withUnit;
            }
        }
        return new List<double>();
    }

    private static double? ReadPowerKw(SelectedComponentInfo motor, List<string> warnings)
    {
        foreach (var a in motor.Attributes.Where(a =>
                     a.Key.Contains("功率") || a.Key.Contains("POWER", StringComparison.OrdinalIgnoreCase) ||
                     a.Key.Contains("kW", StringComparison.OrdinalIgnoreCase)))
        {
            if (TryParsePowerKw(a.Value, true, out var kw, out var assumed))
            {
                if (assumed) warnings.Add($"属性「{a.Key}」的值“{a.Value}”未写单位，已按 kW 计");
                return kw;
            }
        }

        foreach (var a in motor.Attributes.Where(a => SpecKeys.Any(k => KeyMatches(a.Key, k))))
        {
            if (TryParsePowerKw(a.Value, false, out var kw, out _)) return kw;
        }

        // 位号里必须写明单位（如 "M1 5.5kW"）才采信；"M1" 不会再被当成 1kW
        return TryParsePowerKw(motor.Name, false, out var nameKw, out _) ? nameKw : null;
    }



    /// <summary>
    /// 导出规范化的物料 BOM 表 (CSV 格式)
    /// </summary>
    public static string GenerateBomCsv(List<SelectedComponentInfo> nodes)
    {
        var sb = new StringBuilder();
        // ★ 「订货号」列来自元件属性键值表（订货号 / 订货编号），与「部件」Tab 的部件汇总表同源同义。
        sb.AppendLine("序号,物料分类,位号清单,数量,元件名称,规格型号,订货号,技术参数/选型线径");

        // 排除掉文本框、纯端子和 T 节点等非采购料号
        var targetNodes = nodes.Where(n => n.SymbolType != "TextNote" && n.SymbolType != "TNode").ToList();

        // 按照 "型号" + "元件类型" 进行合并归纳
        var grouped = targetNodes.GroupBy(n => new
        {
            Type = n.SymbolType ?? "Unknown",
            Model = n.Attributes.FirstOrDefault(a => a.Key == "型号")?.Value ?? "-",
            Spec = n.Attributes.FirstOrDefault(a => a.Key.Contains("规格") || a.Key.Contains("功率") || a.Key.Contains("电流"))?.Value ?? "-",
            OrderNo = n.Attributes.FirstOrDefault(a => a.Key.Contains("订货"))?.Value ?? ""
        }).ToList();

        int index = 1;
        foreach (var g in grouped)
        {
            var first = g.First();
            string category = first.Category;
            string designators = string.Join(";", g.Select(x => x.Name));
            int qty = g.Count();
            string name = first.Name.Split(new[] { ' ', '1', '2', '3', '4', '5' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? first.Name;

            // 附带建议线径
            string wireTip = "";
            if (first.SymbolType == "Motor")
            {
                double kw = ExtractPowerKw(first.Attributes.FirstOrDefault(a => a.Key.Contains("功率"))?.Value ?? "");
                if (kw > 0) wireTip = $"推荐进线: {SizeMotor(CalculateMotorRatedCurrent(kw)).Cable}";
            }

            string orderNo = string.IsNullOrEmpty(g.Key.OrderNo) ? g.Key.Model : g.Key.OrderNo;
            sb.AppendLine($"{index++},{category},{designators},{qty},{name},{g.Key.Model},{orderNo},{g.Key.Spec} {wireTip}");
        }

        return sb.ToString();
    }

    /// <summary>解析图纸中 PLC 模块的 DI/DQ 接线，穿透端子排和 T 节点找到真正的现场设备，并给出触点性质。</summary>
    public static PlcIoContext ExtractPlcIoContext(List<SelectedComponentInfo> nodes, List<WireListRow> edges)
    {
        var ctx = new PlcIoContext();

        var plcLabels = nodes
            .Where(n => n.SymbolType?.StartsWith("PLC", StringComparison.OrdinalIgnoreCase) == true && !string.IsNullOrEmpty(n.Name))
            .Select(n => n.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (plcLabels.Count == 0) return ctx;

        var graph = WireGraph.Build(nodes, edges);

        foreach (var plcLabel in plcLabels)
        {
            foreach (var plcEnd in graph.EndpointsByLabel[plcLabel])
            {
                var m = Regex.Match(plcEnd.Port, @"^D([IQ])(\d+)$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;

                var isInput = m.Groups[1].Value.Equals("I", StringComparison.OrdinalIgnoreCase);
                var idx = int.Parse(m.Groups[2].Value);
                var pin = plcEnd.Port.ToUpperInvariant();
                var list = isInput ? ctx.Inputs : ctx.Outputs;

                foreach (var far in graph.Next(plcEnd))
                {
                    var device = ResolveFieldDevice(far, graph);
                    var devName = device?.Name ?? far.Label;

                    var existing = list.FirstOrDefault(x => x.Pin == pin);
                    if (existing != null)
                    {
                        if (existing.ConnectedDevice != devName || existing.Module != plcLabel)
                            ctx.Warnings.Add($"{pin} 重复接线：{existing.Module}→{existing.ConnectedDevice}，{plcLabel}→{devName}");
                        continue;
                    }

                    var (role, contact, desc) = DescribeDevice(device, far.Label);
                    list.Add(new PlcIoPinMapping
                    {
                        Module = plcLabel,
                        Pin = pin,
                        Index = idx,
                        Address = $"%{(isInput ? "I" : "Q")}{idx / 8}.{idx % 8}",   // 位号超过 7 时进位到下一个字节
                        ConnectedDevice = devName,
                        DeviceType = device?.SymbolType ?? "",
                        Role = role,
                        Contact = contact,
                        FunctionDescription = desc
                    });

                    if (!isInput && !ctx.Actuators.Contains(devName)) ctx.Actuators.Add(devName);
                }
            }
        }

        ctx.Inputs = ctx.Inputs.OrderBy(i => i.Index).ToList();
        ctx.Outputs = ctx.Outputs.OrderBy(o => o.Index).ToList();

        ctx.SafetyCircuits.AddRange(ctx.Inputs
            .Where(i => i.Role is "EStop" or "Overload")
            .Select(i => $"{i.ConnectedDevice} → {i.Address}（{(i.Contact.Length == 0 ? "触点性质未知" : i.Contact + " 接入")}）"));

        if (!ctx.Inputs.Any(i => i.Role == "EStop"))
            ctx.Warnings.Add("未检测到接入 PLC 的急停输入：请确认急停是否已在硬件回路中直接切断负载，不要仅依赖 PLC 程序实现急停");

        return ctx;
    }

    /// <summary>
    /// 从前端通道扫描（window.scanAllPlcChannelsOnGraph → PlcChannelModel 列表）构建 IO 上下文。
    /// 通道的 portId / 类型 / 地址以前端 SYMBOL_DEFS.plcConfig 为真源，同时覆盖
    /// 集中式（DI0.0 / Q0.0 / AIW16+）与分散式（IN / OUT / 4）两种画法——旧的
    /// ExtractPlcIoContext 只认 ^D[IQ]\d+$ 端口命名，对这两种画法都取不到任何 I/O。
    /// 设备角色与触点性质由 DescribeDevice 按符号类型判定（不再依赖位号字符串）。
    /// 前端已在扫描阶段穿透拐角 / T 节点 / 端子 / 中断点，这里只消费 ConnectedCellId。
    /// </summary>
    public static PlcIoContext ExtractPlcIoContextFromChannels(
        List<PlcChannelModel>? channels, List<SelectedComponentInfo> nodes)
    {
        var ctx = new PlcIoContext();
        if (channels == null || channels.Count == 0) return ctx;

        // cellId → 节点（画布 UUID 是稳定主键；位号标签会重名，不能当键）
        var byId = nodes
            .Where(n => !string.IsNullOrEmpty(n.Id))
            .GroupBy(n => n.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (var ch in channels)
        {
            var type = (ch.Type ?? "").Trim().ToUpperInvariant();
            var isInput = type is "DI" or "AI";
            var isOutput = type is "DQ" or "AQ";
            if (!isInput && !isOutput) continue;

            var address = (ch.Address ?? "").Trim();
            if (address.Length == 0)
            {
                ctx.Warnings.Add($"通道 {ch.ModuleName}.{ch.PortId}（{type}）没有地址，已跳过");
                continue;
            }

            if (string.IsNullOrEmpty(ch.ConnectedCellId) || !byId.TryGetValue(ch.ConnectedCellId, out var device))
            {
                ctx.Warnings.Add($"通道 {ch.ModuleName}.{ch.PortId}（{type} {address}）未接到现场设备（{ch.ConnectedTarget}），已跳过");
                continue;
            }
            if (device.SymbolType?.StartsWith("PLC", StringComparison.OrdinalIgnoreCase) == true)
            {
                ctx.Warnings.Add($"通道 {ch.ModuleName}.{ch.PortId}（{type} {address}）接到另一个 PLC 点而非现场设备，已跳过");
                continue;
            }

            var (role, contact, desc) = DescribeDevice(device, ch.ConnectedTarget);
            if (ch.ExtraTargets > 0)
                desc += $"（该通道还带 {ch.ExtraTargets} 个其他负载，请确认是否为并联）";

            var idx = 0;
            if (Plc.IoAddress.TryParseBit(address, out var bit))
            {
                idx = bit.Byte * 8 + bit.Bit;
                address = bit.Text;                       // 归一成 %I0.0 形式
            }
            else
            {
                var m = Regex.Match(address, @"(\d+)\s*$");   // 模拟量字通道：AIW16 → 16
                if (m.Success) idx = int.Parse(m.Groups[1].Value);
            }

            var pin = string.IsNullOrEmpty(ch.PortId) ? address : ch.PortId;
            var func = string.IsNullOrEmpty(ch.FunctionText) ? desc : $"{desc}｜{ch.FunctionText}";
            var list = isInput ? ctx.Inputs : ctx.Outputs;

            var existing = list.FirstOrDefault(x => x.Pin == pin && x.Module == (ch.ModuleName ?? ""));
            if (existing != null)
            {
                ctx.Warnings.Add($"{ch.ModuleName}.{pin} 重复接线：{existing.ConnectedDevice} 与 {ch.ConnectedTarget}");
                continue;
            }

            var analog = type is "AI" or "AQ";
            var wordType = string.IsNullOrEmpty(ch.DataType) ? (analog ? "WORD" : "Bool") : ch.DataType;
            list.Add(new PlcIoPinMapping
            {
                Module = ch.ModuleName ?? "",
                Pin = pin,
                Index = idx,
                Address = address,
                ConnectedDevice = ch.ConnectedTarget ?? "",
                DeviceType = device.SymbolType ?? "",
                Role = role,
                Contact = contact,
                FunctionDescription = func,
                DataType = wordType
            });

            if (analog)
            {
                ctx.Warnings.Add($"模拟量通道 {ch.ConnectedTarget}（{address}，{wordType}）：地址为图纸标注的 EPLAN 字通道记法，"
                    + $"导入 TIA 前需按硬件组态核对成 %IW/%QW 形式，并确认工程量量程与数据类型");
            }
            else if (!isInput && !ctx.Actuators.Contains(ch.ConnectedTarget ?? ""))
                ctx.Actuators.Add(ch.ConnectedTarget ?? "");
        }

        ctx.Inputs = ctx.Inputs.OrderBy(i => i.Index).ToList();
        ctx.Outputs = ctx.Outputs.OrderBy(o => o.Index).ToList();

        ctx.SafetyCircuits.AddRange(ctx.Inputs
            .Where(i => i.Role is "EStop" or "Overload")
            .Select(i => $"{i.ConnectedDevice} → {i.Address}（{(i.Contact.Length == 0 ? "触点性质未知" : i.Contact + " 接入")}）"));

        if (!ctx.Inputs.Any(i => i.Role == "EStop"))
            ctx.Warnings.Add("未检测到接入 PLC 的急停输入：请确认急停是否已在硬件回路中直接切断负载，不要仅依赖 PLC 程序实现急停");

        return ctx;
    }

    /// <summary>沿导线越过接线端子、T 节点，找到第一个真正的现场设备（不是 PLC 本身）。</summary>
    private static SelectedComponentInfo? ResolveFieldDevice(WireGraph.Endpoint start, WireGraph graph)
    {
        var seen = new HashSet<WireGraph.Endpoint>();
        var queue = new Queue<WireGraph.Endpoint>();
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            var ep = queue.Dequeue();
            if (!seen.Add(ep)) continue;
            if (!graph.ByName.TryGetValue(ep.Label, out var node)) continue;

            var type = node.SymbolType ?? "";
            if (type.StartsWith("PLC", StringComparison.OrdinalIgnoreCase)) continue;

            if (type is "Terminal" or "TNode" or "Wire_Jumper")
            {
                // 透明器件：从它的其他端子继续往前找
                foreach (var sibling in graph.EndpointsByLabel[ep.Label].Where(e => e.Port != ep.Port))
                    foreach (var next in graph.Next(sibling))
                        queue.Enqueue(next);
                continue;
            }
            return node;
        }
        return null;
    }
    /// <summary>按元件类型（而不是位号字符串）判断设备角色与触点性质。</summary>
    private static (string Role, string Contact, string Description) DescribeDevice(SelectedComponentInfo? dev, string fallbackLabel)
    {
        var type = dev?.SymbolType ?? "";
        var label = dev?.Name ?? fallbackLabel;

        return type switch
        {
            "Button_EStop" => ("EStop", "NC", "急停按钮（常闭：回路完好=TRUE，急停动作=FALSE）"),
            "Button_NC" => ("Stop", "NC", "停止按钮（常闭：未按=TRUE，按下=FALSE）"),
            "Button_NO" => ("Start", "NO", "启动按钮（常开：按下=TRUE）"),
            "FR_Contact_NC" or "FR_ThermalRelay" => ("Overload", "NC", "热继电器常闭触点（正常=TRUE，过载=FALSE）"),
            "FR_Contact_NO" => ("Overload", "NO", "热继电器常开触点（过载=TRUE）"),
            "KM_Contact_NO" or "KA_Contact_NO" => ("Feedback", "NO", "接触器/继电器常开辅助触点（吸合反馈=TRUE）"),
            "KM_Contact_NC" or "KA_Contact_NC" => ("Feedback", "NC", "接触器/继电器常闭辅助触点（释放反馈=TRUE）"),
            "Switch_Selector" or "Switch_Selector_V" => ("Selector", "", "旋钮选择开关"),
            "KM_Contactor_Coil" or "KA_Relay_Coil" => ("Coil", "", "接触器/继电器线圈（输出驱动）"),
            "Horn_Sounder" => ("Alarm", "", "蜂鸣器（输出驱动）"),
            "Solenoid_Valve" => ("Valve", "", "电磁阀（输出驱动）"),
            _ when type.StartsWith("PilotLight", StringComparison.Ordinal) => ("Indicator", "", "指示灯（输出驱动）"),
            _ => ("Other", "", $"{label} 信号（类型 {(type.Length == 0 ? "未知" : type)}，触点性质需人工确认）")
        };
    }

    // 原理图符号类型 -> 2D 物理元件库符号类型的物理字典
    private static readonly Dictionary<string, string> SchematicToPhysicalMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // 断路器
        { "Breaker_1P", "Graph_Breaker_1P" },
        { "Breaker_2P", "Graph_Breaker_2P" },
        { "Breaker_3P", "Graph_Breaker_3P" },
        // 开关与熔断
        { "Switch_QS_3P", "Graph_Switch_QS" },
        { "Fuse_1P", "Graph_Fuse_1P" },
        { "Fuse_3P", "Graph_Fuse_3P" },
        // 控制器与驱动
        { "KM_Contactor_Main", "Graph_KM_Contactor" },
        { "KM_Contactor_Full", "Graph_KM_Contactor" },
        { "FR_ThermalRelay", "Graph_FR_ThermalRelay" },
        { "PowerSupply_24V", "Graph_PowerSupply_PM207" },
        { "PLC", "Graph_PLC_ST40" },
        { "PLC_Input", "Graph_PLC_EM_AE08" },
        { "PLC_Output", "Graph_PLC_EM_DQ16" },
        { "KA_Relay_Coil", "Graph_Relay_Base" },
        { "KT_Coil_OnDelay", "Graph_TimeRelay" },
        { "Terminal", "Graph_Terminal" }
    };

    /// <summary>
    /// 根据原理图拓扑数据，智能推算并生成 2D 柜体装配布局 JSON
    /// </summary>
    public static string Generate2DLayoutJson(List<SelectedComponentInfo> schematicNodes, List<ComponentTemplate> footprintLibrary)
    {
        var cells = new List<object>();

        // 1. 自动规划底板 (800×600)
        double panelW = 800;
        double panelH = 600;
        cells.Add(new
        {
            shape = "electrical-symbol",
            id = "Backplate_1",
            x = 50,
            y = 50,
            width = panelW,
            height = panelH,
            zIndex = -20,
            data = new { symbolType = "Panel_Backplate", isLocked = true }
        });

        // 2. 自动布置三道标准 DIN 导轨与 PVC 走线槽
        double railX = 100;
        double railWidth = 700;
        double[] railY = { 150, 310, 470 }; // 第一层(动力), 第二层(PLC与控制), 第三层(端子排)

        for (int i = 0; i < railY.Length; i++)
        {
            // 导轨
            cells.Add(new
            {
                shape = "electrical-symbol",
                id = $"DinRail_{i + 1}",
                x = railX,
                y = railY[i],
                width = railWidth,
                height = 35,
                zIndex = -10,
                data = new { symbolType = "Panel_DinRail" }
            });

            // 导轨上方走线槽 (Cable Duct)
            cells.Add(new
            {
                shape = "electrical-symbol",
                id = $"CableDuct_{i + 1}",
                x = railX,
                y = railY[i] - 55,
                width = railWidth,
                height = 40,
                zIndex = -15,
                data = new { symbolType = "Panel_CableDuct" }
            });
        }

        // 3. 遍历原理图元件，按电气层级自动“卡扣”排布到导轨上
        double topRailCursorX = railX + 30;
        double midRailCursorX = railX + 30;
        double botRailCursorX = railX + 30;
        double spacing = 8; // 器件间隙

        foreach (var node in schematicNodes)
        {
            var symType = node.SymbolType ?? "";

            // 忽略掉非物理机柜元件 (如电机、指示灯、按钮、说明文本等在柜外或门板的器件)
            if (symType.Contains("Motor") || symType.Contains("TextNote") || symType.Contains("TNode") || symType.Contains("InterruptionPoint"))
                continue;

            // 匹配物理封装
            string physicalType = SchematicToPhysicalMap.TryGetValue(symType, out var mapped) ? mapped : "Graph_Breaker_1P";
            var footprint = footprintLibrary.FirstOrDefault(f => f.Id == physicalType);
            double w = footprint?.Width ?? 45;
            double h = footprint?.Height ?? 80;

            // 规则 A：隔离开关、断路器、接触器、热继电器、电源 -> 放在上导轨 (动力层)
            if (symType.Contains("Breaker") || symType.Contains("Switch") || symType.Contains("KM") || symType.Contains("FR") || symType.Contains("PowerSupply"))
            {
                cells.Add(CreatePhysicalCell(node.Id, physicalType, node.Name, topRailCursorX, railY[0] - (h - 35) / 2, w, h));
                topRailCursorX += w + spacing;
            }
            // 规则 B：PLC 控制器、扩展模块、中间继电器、安全继电器 -> 放在中导轨 (信号控制层)
            else if (symType.Contains("PLC") || symType.Contains("Relay") || symType.Contains("KT") || symType.Contains("KA"))
            {
                cells.Add(CreatePhysicalCell(node.Id, physicalType, node.Name, midRailCursorX, railY[1] - (h - 35) / 2, w, h));
                midRailCursorX += w + spacing;
            }
            // 规则 C：接线端子 -> 紧凑排布在最底导轨 (进出线层)
            else if (symType.Contains("Terminal"))
            {
                cells.Add(CreatePhysicalCell(node.Id, physicalType, node.Name, botRailCursorX, railY[2] - (h - 35) / 2, w, h));
                botRailCursorX += w + 2; // 端子紧凑并排
            }
        }

        return JsonSerializer.Serialize(new { cells });
    }

    private static object CreatePhysicalCell(string id, string physicalType, string label, double x, double y, double w, double h)
    {
        return new
        {
            shape = "electrical-symbol",
            id = $"2D_{id}",
            x = Math.Round(x),
            y = Math.Round(y),
            width = w,
            height = h,
            zIndex = 10,
            data = new
            {
                symbolType = physicalType,
                schematicId = id,
                label = label
            },
            attrs = new
            {
                label = new { text = label }
            }
        };
    }

    private static string ReadPromptFromResource(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = $"ElectricalModule.Resources.Prompts.{fileName}";
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"提示词资源未找到: {name}（检查生成操作是否为 EmbeddedResource）");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>TIA SCL 程序生成提示词（嵌入资源 Resources/Prompts/plc_tia_scl.md）。</summary>
    public static string ReadPlcTiaPrompt() => ReadPromptFromResource("plc_tia_scl.md");

    public static Task<string> BuildComponentnPromptAsync()
    {
        var baseContent = ReadPromptFromResource("component.md");
        return Task.FromResult(baseContent);
    }

    public static Task<string> BuildGenerationPromptAsync(ComponentRegistry registry)
    => Task.FromResult(ComponentTablePromptFormatter.Apply(ReadPromptFromResource("generation.md"), registry));

    public static Task<string> BuildMultisheetGenerationPromptAsync(ComponentRegistry registry)
        => Task.FromResult(ComponentTablePromptFormatter.Apply(ReadPromptFromResource("multisheet_generation.md"), registry));

    /// <summary>
    /// 系统电缆连接图提示词（嵌入资源 Resources/Prompts/system.md）。输出仍为 {nodes,edges} 语义拓扑。
    /// ★ 刻意**不**套用 {{COMPONENT_TABLE}}：系统图只允许使用示意图符号族（Sys_*），
    ///   注入原理图元件表会诱导模型误用带端子的元件，导致"系统图一片悬空端子"。
    ///   Sys_* 清单直接写在该提示词文件里（新增示意图符号时需同步该文件）。
    /// </summary>
    public static Task<string> BuildSystemCablePromptAsync(ComponentRegistry registry)
        => Task.FromResult(ReadPromptFromResource("system.md"));

    public static Task<string> BuildAuditPromptAsync(ComponentRegistry registry, IEnumerable<RuleDefinition> rules, string? userRules = null)
    {
        var text = ReadPromptFromResource("postrule.md")
            .Replace("{{RULE_CATALOG}}", RuleCatalog.ToPromptList(rules), StringComparison.Ordinal);

        var sb = new StringBuilder(ComponentTablePromptFormatter.Apply(text, registry));   // 替换 {{COMPONENT_TABLE}}
        if (!string.IsNullOrWhiteSpace(userRules))
        {
            sb.AppendLine();
            sb.AppendLine("# 本次审查强制执行的补充标准与规则（用户输入/优先级最高）");
            sb.AppendLine(userRules.Trim());
        }
        return Task.FromResult(sb.ToString());
    }

    /// <summary>
    /// 将 AI 返回的多页项目数据转化为 UI 上独立的 Tab 标签页列表
    /// </summary>
    public static List<DiagramTabItem> BuildTabsFromProjectDto(MultiSheetProjectDto project, List<ComponentTemplate> footprintLibrary)
    {
        var resultTabs = new List<DiagramTabItem>();
        int totalSheets = project.Sheets.Count;

        var allSchematicNodes = new List<SelectedComponentInfo>();

        foreach (var sheet in project.Sheets)
        {
            var tab = new DiagramTabItem
            {
                Title = $"{sheet.PageIndex:D2}_{sheet.Title}",
                Metadata = new DiagramMetadata
                {
                    Title = sheet.Title,
                    Company = project.Company,
                    Author = project.Designer,
                    Description = $"{project.ProjectName} - {sheet.Title}"
                }
            };

            // 1. 为每张图纸组装 X6 图元（包含自动插入的 A3 图框）
            var cells = new List<object>();

            // 注入带独立页码/图名的标准 A3 图框
            cells.Add(CreateA3BorderNode(sheet, project, totalSheets));

            // 2. 根据图样类别分别构建专有页面逻辑
            if (sheet.SheetType == "COVER")
            {
                cells.AddRange(BuildCoverPageCells(project));
            }
            else if (sheet.SheetType == "INDEX")
            {
                cells.AddRange(BuildIndexPageCells(sheet.TableData));
            }
            else
            {
                // 普通电气回路页：将 nodes 和 edges 装载进图框内可用作图区
                cells.AddRange(BuildCircuitCells(sheet));

                // 收集所有元件，供后续生成 2D 柜体布局
                foreach (var n in sheet.Nodes)
                {
                    allSchematicNodes.Add(new SelectedComponentInfo
                    {
                        Id = n.Id,
                        Name = n.Label,
                        SymbolType = n.Type,
                        Category = "原理图器件"
                    });
                }
            }

            tab.JsonContent = JsonSerializer.Serialize(new { cells });
            resultTabs.Add(tab);
        }

        // 3. 压轴：第 10 页自动追加由全图元件智能派生的 2D 机柜装配图
        if (allSchematicNodes.Count > 0)
        {
            var panel2DJson = Generate2DLayoutJson(allSchematicNodes, footprintLibrary);
            var panelTab = new DiagramTabItem
            {
                Title = "10_2D机柜安装板布局",
                SheetKind = ElectricalCatalog.KindGraphic, // ★ 布局图：仅可放置图形符号
                JsonContent = panel2DJson,
                Metadata = new DiagramMetadata
                {
                    Title = "2D机柜安装板布局图",
                    SheetKind = ElectricalCatalog.KindGraphic,
                    Company = project.Company,
                    Author = project.Designer,
                    Description = "由电气原理图全量元件映射生成的 2D 物理装配图"
                }
            };
            resultTabs.Add(panelTab);
        }

        return resultTabs;
    }

    /// <summary>
    /// 注入带有本页精准页码、图号、图名的标准 A3 横向工程图框
    /// </summary>
    private static object CreateA3BorderNode(SheetDefinitionDto sheet, MultiSheetProjectDto project, int totalSheets)
    {
        return new
        {
            shape = "electrical-symbol",
            id = $"Frame_{sheet.PageIndex}",
            x = 0,
            y = 0,
            width = 1188,
            height = 840,
            zIndex = -999,
            data = new { symbolType = "Sheet_A3_Landscape", isFrame = true },
            attrs = new
            {
                tCompany = new { text = project.Company },
                valMainTitle = new { text = project.ProjectName },
                valSubTitle = new { text = sheet.Title },
                valDesign = new { text = project.Designer },
                valDocNo = new { text = sheet.DocNo },
                valProjNo = new { text = project.ProjectNo },
                valDate = new { text = DateTime.Now.ToString("yyyy-MM-dd") },
                valSheet = new { text = $"{sheet.PageIndex} / {totalSheets}" } // 精准分页号
            }
        };
    }

    private static List<object> BuildCoverPageCells(MultiSheetProjectDto project)
    {
        var cells = new List<object>();
        // 在图纸中央放置大号工程大标题
        cells.Add(new
        {
            shape = "electrical-symbol",
            id = "Cover_Title",
            x = 240,
            y = 300,
            width = 700,
            height = 100,
            zIndex = 10,
            markup = new[] { new { tagName = "text", selector = "title" } },
            attrs = new
            {
                title = new
                {
                    text = project.ProjectName,
                    fontSize = 28,
                    fontWeight = "bold",
                    fill = "#38BDF8",
                    textAnchor = "middle",
                    refX = "50%",
                    refY = "50%"
                }
            }
        });
        return cells;
    }

    private static List<object> BuildIndexPageCells(List<Dictionary<string, string>>? tableData)
    {
        var cells = new List<object>();

        // 自动排布标准的目录表格行
        double startY = 180;

        if (tableData != null)
        {
            foreach (var row in tableData)
            {
                string p = row.GetValueOrDefault("page", "");
                string name = row.GetValueOrDefault("name", "");
                string doc = row.GetValueOrDefault("docNo", "");

                cells.Add(new
                {
                    shape = "electrical-symbol",
                    x = 150,
                    y = startY,
                    width = 880,
                    height = 28,
                    zIndex = 5,

                    markup = new[]
                    {
                    new { tagName = "rect", selector = "body" },
                    new { tagName = "text", selector = "col1" },
                    new { tagName = "text", selector = "col2" },
                    new { tagName = "text", selector = "col3" }
                },

                    attrs = new
                    {
                        body = new
                        {
                            fill = "rgba(30, 41, 59, 0.4)",
                            stroke = "#334155",
                            strokeWidth = 1
                        },

                        col1 = new
                        {
                            text = $"第 {p} 页",
                            fill = "#38BDF8",
                            refX = 30,
                            refY = 8,
                            fontSize = 11
                        },

                        col2 = new
                        {
                            text = name,
                            fill = "#F1F5F9",
                            refX = 200,
                            refY = 8,
                            fontSize = 11,
                            fontWeight = "bold"
                        },

                        col3 = new
                        {
                            text = doc,
                            fill = "#94A3B8",
                            refX = 700,
                            refY = 8,
                            fontSize = 11
                        }
                    }
                });

                startY += 32;
            }
        }

        return cells;
    }

    private static List<object> BuildCircuitCells(SheetDefinitionDto sheet)
    {
        var cells = new List<object>();
        // 自动按图框绘图区边距布局器件 (x: 100~1080, y: 120~720)
        double currentX = 140;
        double currentY = 180;

        foreach (var node in sheet.Nodes)
        {
            cells.Add(new
            {
                shape = "electrical-symbol",
                id = node.Id,
                x = currentX,
                y = currentY,
                width = 90,
                height = 60,
                zIndex = 10,
                data = new { symbolType = node.Type, label = node.Label, attributes = node.Attributes },
                attrs = new
                {
                    label = new { text = node.Label }
                }
            });

            currentX += 130;
            if (currentX > 950)
            {
                currentX = 140;
                currentY += 140;
            }
        }

        foreach (var edge in sheet.Edges)
        {
            cells.Add(new
            {
                shape = "edge",
                source = new { cell = edge.Source, port = edge.SourcePort },
                target = new { cell = edge.Target, port = edge.TargetPort },
                router = new { name = "manhattan", args = new { step = 10, padding = 15 } },
                connector = new { name = "rounded", args = new { radius = 4 } },
                zIndex = 5,
                attrs = new
                {
                    line = new { stroke = "#38BDF8", strokeWidth = 1.5, targetMarker = (object?)null }
                },
                labels = new[]
                {
                    new
                    {
                        attrs = new
                        {
                            label = new { text = edge.WireNumber, fill = "#FACC15", fontSize = 9, fontWeight = "bold" },
                            body = new { fill = "#0A0E1A", stroke = "none" }
                        }
                    }
                },
                data = new { wireNumber = edge.WireNumber }
            });
        }

        return cells;
    }
}