using Core.Models;
using System.Text.Json;

namespace ElectricalModule.Services;

/// <summary>
/// 设备台账（设备导航树 / 报表 / 关联参考的共同数据源）—— 从图纸 JSON 抽取"真实电气设备"。
///
/// ★ 为什么从 ViewModel 搬出来（2026-11-13 接缝收敛 第二期）：
///   这段逻辑是**纯业务**（输入 = 图纸 JSON，输出 = 设备条目），完全不碰画布、不碰对话框、
///   不碰 WPF。留在 1.2 万行的 VM 里既无法单测，也无法被报表 / 校验 / 导出复用。
///   搬出来后：VM 只负责"把结果挂到树节点上"，抽取规则只在这里一处。
///
/// ★ 判据全部来自真实工程数据实测（见各常量的注释），改动前先读注释。
/// </summary>
public static class ElectricalDeviceLedger
{
    /// <summary>
    /// 非设备图元（图形/标注/图框/表格/安装板物理件）——设备导航器不得把它们当设备列出。
    /// ★ 依据真实工程数据实测：一张 315 图元的样例工程里，Corner 拐角 27 / TNode 40 /
    ///   InterruptionPoint 中断点 58 / TextNote 18 / A3_Landscape 图框 15 / Table_* 表格 9 /
    ///   Panel_*（线槽·导轨·底板）9 —— 这些都不是"电气设备实体"，必须剔除，
    ///   否则设备导航树会被几何图元淹没（用户报障的观感问题）。
    /// </summary>
    private static readonly HashSet<string> NonDeviceSymbolTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        // 几何 / 布线图元
        "Corner", "TNode", "Wire_Jumper",
        // 标注与连接图元
        "TextNote", "InterruptionPoint", "Potential_Definition_Point", "Potential_Connection_Point",
        "Device_Connection_Point", "Connection_Def_Point", "Cable_Marker",
        // 电位符号（不是设备，是网络的电位标记）
        "Ground_PE",
    };

    /// <summary>非设备图元的类型前缀（图框 A3_/A4_…、表格 Table_*、安装板物理件 Panel_*）。</summary>
    private static readonly string[] NonDeviceSymbolPrefixes =
    {
        "A0_", "A1_", "A2_", "A3_", "A4_", "Table_", "Panel_", "Frame"
    };

    /// <summary>该图元是否属于"真正的电气设备实体"（进设备导航器的准入判定）。</summary>
    public static bool IsRealDeviceSymbol(string symbolType, string label)
    {
        if (string.IsNullOrWhiteSpace(symbolType)) return false;
        if (NonDeviceSymbolTypes.Contains(symbolType)) return false;
        foreach (var p in NonDeviceSymbolPrefixes)
        {
            if (symbolType.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return !string.IsNullOrWhiteSpace(label);
    }

    /// <summary>批量抽取（多页 → 一份台账）。单页坏数据不影响其它页。</summary>
    public static List<DeviceEntry> ExtractDevices(IEnumerable<DiagramTabItem> pages)
    {
        var all = new List<DeviceEntry>();
        if (pages == null) return all;
        foreach (var page in pages)
        {
            if (page == null) continue;
            all.AddRange(ExtractDevicesFromPage(page));
        }
        return all;
    }

    /// <summary>
    /// 从单张图纸的 X6 序列化 JSON 中抽取所有已放置的**真实电气设备**。
    /// ★ 三重准入：① shape 必须是 electrical-symbol；② 不是图框（isFrame / A3_ 图框符号）；
    ///   ③ <see cref="IsRealDeviceSymbol"/> 剔除几何图元（Corner/TNode）、标注（TextNote/中断点/电位定义点）、
    ///      表格与安装板物理件（Table_*/Panel_*）—— 否则设备导航树会被几十个"拐角/T/线槽"淹没。
    /// ★ 复合设备（端子排 -X / 母线 -WE / 电缆 -W）走独立分支：它们不是一个图元，
    ///   端子排要按 attrs.stripTag 归并（同一排的 N 个端子合成一个设备 + N 条子项），
    ///   母线按 bolt* 数出分接连接点，电缆按 cableCoreCount / colorMark* 列出芯线。
    /// </summary>
    public static List<DeviceEntry> ExtractDevicesFromPage(DiagramTabItem page)
    {
        var result = new List<DeviceEntry>();
        if (page == null || string.IsNullOrWhiteSpace(page.JsonContent) || page.JsonContent == "{\"cells\":[]}")
            return result;

        try
        {
            using var doc = JsonDocument.Parse(page.JsonContent);
            if (!doc.RootElement.TryGetProperty("cells", out var cells)) return result;

            foreach (var cell in cells.EnumerateArray())
            {
                var shape = cell.TryGetProperty("shape", out var s) ? s.GetString() : "";
                if (shape != "electrical-symbol") continue;

                var hasData = cell.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object;
                if (!hasData) continue;
                if (d.TryGetProperty("isFrame", out var f) && f.ValueKind == JsonValueKind.True) continue;

                var symbolType = d.TryGetProperty("symbolType", out var stEl) ? stEl.GetString() ?? "" : "";

                var cellId = cell.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(cellId)) continue;

                var attrs = cell.TryGetProperty("attrs", out var ael) && ael.ValueKind == JsonValueKind.Object
                    ? ael
                    : default;

                // 位号：优先 data.label，其次 attrs.label.text（实测数据里 290/315 走 data.label）
                var label = d.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(label)) label = AttrText(attrs, "label");
                label = (label ?? "").Trim();

                var hLevel = d.TryGetProperty("higherLevel", out var hl) ? hl.GetString() ?? "" : "";
                var loc = d.TryGetProperty("location", out var lc) ? lc.GetString() ?? "" : "";
                // ★ 实测：样例工程里 315/315 图元的 data.higherLevel / data.location 都是空的，
                //   结构代号全部落在**图纸**上 —— 所以必须继承页级结构，否则所有设备都会掉进
                //   「无结构标识符」区，用户看不到 ≡ GP → + GPDB → -F1 的层次。
                if (string.IsNullOrWhiteSpace(hLevel)) hLevel = page.HigherLevel ?? "";
                if (string.IsNullOrWhiteSpace(loc)) loc = page.Location ?? "";
                var func = d.TryGetProperty("functionText", out var ft) ? ft.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(func)
                    && d.TryGetProperty("attributes", out var ats)
                    && ats.ValueKind == JsonValueKind.Object
                    && ats.TryGetProperty("功能文本", out var fte))
                {
                    func = fte.GetString() ?? "";
                }

                switch (ClassifyComposite(symbolType))
                {
                    // ── 端子排（-X）：位号取 attrs.stripTag（如 XT21），data.label 只是端子序号 ──
                    case "TerminalStrip":
                    {
                        var strip = AttrText(attrs, "stripTag");
                        if (string.IsNullOrWhiteSpace(strip)) strip = label;   // Graph_Terminal：label 本身就是 XT1
                        if (string.IsNullOrWhiteSpace(strip)) continue;        // 既无排号也无位号 → 不成设备

                        var funcTag = AttrText(attrs, "funcTag");
                        var seq = (label ?? "").Trim().TrimStart('-');
                        var pins = new List<DeviceSubItem>();
                        // label 就是端子序号（"1"/"2"/…）；与排号同名时（Graph_Terminal）说明这片没有独立端子行
                        if (!string.IsNullOrWhiteSpace(seq)
                            && !string.Equals(seq, strip, StringComparison.OrdinalIgnoreCase))
                        {
                            pins.Add(new DeviceSubItem(
                                Tag: seq,
                                Text: seq,
                                SubText: string.IsNullOrWhiteSpace(funcTag) ? "(端子)" : $"(端子 · {funcTag})",
                                StatusGlyph: "⚃ ",
                                StatusColor: "#E2E8F0",
                                CrossRefPath: $"{page.FullPagePath}.{seq}",
                                PageId: page.Id,
                                CellId: cellId,
                                HasPart: true,
                                NodeKind: "TerminalPin"));
                        }

                        result.Add(new DeviceEntry(
                            PageId: page.Id,
                            PageTitle: page.Title,
                            CellId: cellId,
                            Tag: strip,
                            HLevel: hLevel,
                            Location: loc,
                            IsPlaced: true,
                            SubText: string.IsNullOrWhiteSpace(funcTag) ? "端子排" : funcTag,
                            SymbolType: symbolType)
                        {
                            Category = "TerminalStrip",
                            CrossRefPath = page.FullPagePath,
                            HasPart = true,
                            SubItems = pins
                        });
                        continue;
                    }

                    // ── 母线（-WE）：位号 = data.label（如「PE 母排」），子项 = bolt* 分接连接点 ──
                    case "Busbar":
                    {
                        if (string.IsNullOrWhiteSpace(label)) continue;
                        var bolts = CountIndexedAttrs(attrs, "bolt");
                        var taps = new List<DeviceSubItem>();
                        for (var i = 1; i <= bolts; i++)
                        {
                            taps.Add(new DeviceSubItem(
                                Tag: $"tap{i}",
                                Text: $"{i}",
                                SubText: "(母线连接点)",
                                StatusGlyph: "⚃ ",
                                StatusColor: "#E2E8F0",
                                CrossRefPath: $"{page.FullPagePath}.{i}",
                                PageId: page.Id,
                                CellId: cellId,
                                HasPart: true,
                                NodeKind: "BusbarPin"));
                        }

                        result.Add(new DeviceEntry(
                            PageId: page.Id,
                            PageTitle: page.Title,
                            CellId: cellId,
                            Tag: label,
                            HLevel: hLevel,
                            Location: loc,
                            IsPlaced: true,
                            SubText: string.IsNullOrWhiteSpace(func) ? "母线" : func,
                            SymbolType: symbolType)
                        {
                            Category = "Busbar",
                            CrossRefPath = page.FullPagePath,
                            HasPart = true,
                            SubItems = taps
                        });
                        continue;
                    }

                    // ── 电缆（-W）：位号 = data.label（如 -W2），子项 = 各芯线（colorMark* / cableCoreCount）──
                    case "Cable":
                    {
                        if (string.IsNullOrWhiteSpace(label)) continue;

                        var cores = CollectIndexedAttrTexts(attrs, "colorMark");
                        var coreCount = 0;
                        if (d.TryGetProperty("cableCoreCount", out var ccc) && ccc.ValueKind == JsonValueKind.Number)
                        {
                            coreCount = ccc.GetInt32();
                        }
                        if (coreCount <= 0) coreCount = cores.Count;   // 无芯数声明 → 用颜色标记个数兜底

                        var subs = new List<DeviceSubItem>();
                        for (var i = 0; i < coreCount; i++)
                        {
                            var coreName = i < cores.Count ? cores[i] : $"{i + 1}";
                            // 绿黄双色芯线按 IEC 惯例标注 PE
                            var coreTag = coreName.Equals("GNYE", StringComparison.OrdinalIgnoreCase)
                                ? $"{coreName} PE"
                                : coreName;
                            subs.Add(new DeviceSubItem(
                                Tag: coreTag,
                                Text: coreTag,
                                SubText: "(芯线/导线)",
                                StatusGlyph: "⚃ ",
                                StatusColor: "#E2E8F0",
                                CrossRefPath: $"{page.FullPagePath}.{i + 1}",
                                PageId: page.Id,
                                CellId: cellId,
                                HasPart: true,
                                NodeKind: "CableCore"));
                        }

                        var spec = d.TryGetProperty("cableSpec", out var csp) ? csp.GetString() ?? "" : "";
                        result.Add(new DeviceEntry(
                            PageId: page.Id,
                            PageTitle: page.Title,
                            CellId: cellId,
                            Tag: label,
                            HLevel: hLevel,
                            Location: loc,
                            IsPlaced: true,
                            SubText: !string.IsNullOrWhiteSpace(func)
                                ? func
                                : (!string.IsNullOrWhiteSpace(spec) ? spec : "电缆"),
                            SymbolType: symbolType)
                        {
                            Category = "Cable",
                            CrossRefPath = page.FullPagePath,
                            HasPart = true,
                            SubItems = subs
                        });
                        continue;
                    }
                }

                // ── 普通设备 ──
                if (!IsRealDeviceSymbol(symbolType, label)) continue;

                result.Add(new DeviceEntry(
                    PageId: page.Id,
                    PageTitle: page.Title,
                    CellId: cellId,
                    Tag: label,
                    HLevel: hLevel,
                    Location: loc,
                    IsPlaced: true,
                    SubText: func,
                    SymbolType: symbolType));
            }
        }
        catch
        {
            // 单页 JSON 坏数据不影响整棵树（历史脏数据容错）
        }

        return result;
    }

    /// <summary>读取 X6 attrs 下某键的 text（如 attrs.stripTag.text → "XT21"）。</summary>
    private static string AttrText(JsonElement attrs, string key)
    {
        if (attrs.ValueKind != JsonValueKind.Object) return "";
        if (!attrs.TryGetProperty(key, out var el)) return "";
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("text", out var t))
            return (t.GetString() ?? "").Trim();
        return "";
    }

    /// <summary>数出 attrs 下形如 bolt0/bolt1/... 的成员个数（母线连接点数量）。</summary>
    private static int CountIndexedAttrs(JsonElement attrs, string prefix)
    {
        if (attrs.ValueKind != JsonValueKind.Object) return 0;
        var n = 0;
        foreach (var prop in attrs.EnumerateObject())
        {
            if (prop.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                prop.Name.Length > prefix.Length &&
                int.TryParse(prop.Name.Substring(prefix.Length), out _))
            {
                n++;
            }
        }
        return n;
    }

    /// <summary>按数字序收集 attrs 下 colorMark1..N 的 text（电缆芯线颜色代号，如 BK / BN / GNYE）。</summary>
    private static List<string> CollectIndexedAttrTexts(JsonElement attrs, string prefix)
    {
        var pairs = new List<(int Index, string Text)>();
        if (attrs.ValueKind != JsonValueKind.Object) return new List<string>();
        foreach (var prop in attrs.EnumerateObject())
        {
            if (!prop.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(prop.Name.Substring(prefix.Length), out var idx)) continue;
            var txt = prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("text", out var t)
                ? (t.GetString() ?? "").Trim()
                : "";
            if (txt.Length > 0) pairs.Add((idx, txt));
        }
        return pairs.OrderBy(x => x.Index).Select(x => x.Text).ToList();
    }

    /// <summary>
    /// 复合设备分类（EPLAN 里的"一族连接件"）：端子排 / 母线 / 电缆；普通设备返回 "General"。
    /// ★ 这三类在真实工程里**不是一个图元**：端子排由 N 个独立 Terminal 组成（各自的
    ///   attrs.stripTag 才是端子排代号），母线是一根带上若干分接螺栓，电缆是一根多芯线。
    /// </summary>
    public static string ClassifyComposite(string? symbolType)
    {
        var st = symbolType ?? "";
        if (st.Equals("Terminal", StringComparison.OrdinalIgnoreCase) ||
            st.Equals("Graph_Terminal", StringComparison.OrdinalIgnoreCase))
            return "TerminalStrip";
        if (st.Contains("Busbar", StringComparison.OrdinalIgnoreCase))
            return "Busbar";
        if (st.Equals("Cable_Definition_Line", StringComparison.OrdinalIgnoreCase))
            return "Cable";
        return "General";
    }

}

/// <summary>
/// 复合设备（端子排 / 母线 / 电缆）展开出来的**具体子项**：
/// 单个端子、母线连接点、电缆芯线 —— 每一项都挂着自己的 (页, 图元) 落点，
/// 所以双击子项能直接跳到画布上对应的那个图元。
/// </summary>
public sealed record DeviceSubItem(
    string Tag,          // 子项标识：端子序号 "1" / 芯线 "BK N"
    string Text,         // 主显示文本："1" / "BK N"
    string SubText,      // 次级说明："(端子,带鞍形跳线,2个连接点)" / "(芯线/导线)"
    string StatusGlyph,  // "⚃ " 立方体 / "||| " 电缆定义
    string StatusColor,
    string CrossRefPath, // "=GP+GPDB&EFS1/1.3"
    string PageId,
    string CellId,
    bool HasPart,
    string NodeKind);    // "TerminalPin" / "BusbarPin" / "CableCore" / "DeviceDefinition"

/// <summary>设备树条目（画布已放置元件 与 设备库已定义未放置 的统一中间形态）。</summary>
/// <param name="Category">
/// 复合设备分类：General（普通设备）/ TerminalStrip（端子排 -X）/ Busbar（母线 -WE）/ Cable（电缆 -W）。
/// 非 General 的条目会走设备导航器的复合设备深度展开。
/// </param>
/// <param name="SubItems">复合设备的真实子项（端子 / 母线连接点 / 电缆芯线）。</param>
/// <param name="CrossRefPath">跨页引用路径（EPLAN 风格 `=高层+位置&amp;页/序号`）。</param>
/// <param name="HasPart">是否已分配部件（决定条目左侧的 🛒 徽标）。</param>
public sealed record DeviceEntry(
    string PageId,
    string PageTitle,
    string CellId,
    string Tag,
    string HLevel,
    string Location,
    bool IsPlaced,
    string SubText,
    string SymbolType)
{
    public string Category { get; init; } = "General";
    public string CrossRefPath { get; init; } = "";
    public bool HasPart { get; init; } = true;
    public List<DeviceSubItem> SubItems { get; init; } = new();
}
