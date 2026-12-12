using Core.Models;

namespace ElectricalModule.Services;

/// <summary>
/// 设备导航树构建器（IEC 81346 层级，EPLAN 设备导航器口径）。
///
/// ★ 为什么能从 ViewModel 搬出来（2026-11-13 接缝收敛 第三期「先拆状态再搬逻辑」）：
///   原 <c>RefreshDeviceTree</c> 把三类东西混在一个方法里：
///     ① **纯数据**：工程模型（Pages / DeviceDefinitions / StructureManager）；
///     ② **UI 状态**：`ActiveNavTab` 守卫、`DeviceTreeNodes` 集合、筛选器索引、符号库可读名；
///     ③ **副作用**：先 `SyncStructureIdentifiersFromCanvas()` 把画布结构刷回库。
///   搬家的关键不是"挪代码"，而是把 ②③ 从 ① 里**拆出去**：本类只吃纯数据（工程 + 筛选 + 取名函数），
///   返回一棵 <see cref="DeviceTreeNode"/>；VM 负责守卫、清空集合、先同步结构库、再把结果挂上去。
///
/// ★ 层级：工程项目 → （无结构标识符区 / ≡ 高层代号 ➔ + 位置代号）→ - 设备 → 复合设备子项
/// </summary>
public static class ElectricalDeviceTreeBuilder
{
    /// <summary>
    /// 构建整棵设备导航树。
    /// </summary>
    /// <param name="project">工程模型（唯一数据源）。</param>
    /// <param name="filterIndex">筛选器：0=全部 / 1=仅已放置 / 2=仅未放置（UI 状态，由调用方传入）。</param>
    /// <param name="symbolTypeToName">
    /// 符号类型 → 可读名（如 Breaker_1P → 断路器）。由调用方从符号库解析；
    /// 找不到返回空串即可（节点次级说明会退回功能文本）。
    /// </param>
    public static DeviceTreeNode BuildProjectTree(
        ElectricalProjectModel project,
        int filterIndex = 0,
        Func<string, string>? symbolTypeToName = null)
    {
        var resolveName = symbolTypeToName ?? (_ => "");

        var projectRoot = new DeviceTreeNode
        {
            Name = project.ProjectName,
            DisplayText = project.ProjectName,
            NodeType = "Project",
            IconGlyph = "📁",
            IconColor = "#E2E8F0",
            IsExpanded = true,
            // 工程根节点不属于任何结构 —— 在它上面右键「新建...」= 建一个无结构标识符的设备
            HLevel = "",
            Location = ""
        };

        // ── 1. 扫描工程内所有图纸，提取已放置的电气设备实体 ─────────────────
        var entries = new List<DeviceEntry>();
        foreach (var page in project.Pages)
        {
            entries.AddRange(ElectricalDeviceLedger.ExtractDevicesFromPage(page));
        }

        // ── 1b. 同一台设备的多种"表示"（原理图 Breaker_1P + 2D 布局 Graph_Breaker_1P，
        //        或线圈 KA_Relay_Coil + 触点 KA_Contact_NO）在设备导航器里只应出现一次：
        //        按 (结构 + 位号) 去重，优先保留电气原理图表示（非 Graph_ 前缀）。
        var byKey = new Dictionary<string, DeviceEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var key = $"{e.HLevel}\u0001{e.Location}\u0001{NormalizeTag(e.Tag)}";
            if (!byKey.TryGetValue(key, out var existing))
            {
                byKey[key] = e;
                continue;
            }

            // ★ 复合设备（端子排 -X / 母线 -WE / 电缆 -W）：同一台设备在工程里的多个落点
            //   必须**合并子项** —— 典型场景是一个端子排的端子在多张图纸上各画几个，
            //   直接「保留一个」会把后面几页的端子整批丢掉（EPLAN 里它们同属一个 -X1）。
            if (e.Category != "General"
                && string.Equals(existing.Category, e.Category, StringComparison.OrdinalIgnoreCase))
            {
                byKey[key] = existing with
                {
                    SubItems = existing.SubItems
                        .Concat(e.SubItems)
                        .GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList()
                };
                continue;
            }

            var eIsGraph = (e.SymbolType ?? "").StartsWith("Graph_", StringComparison.OrdinalIgnoreCase);
            var oldIsGraph = (existing.SymbolType ?? "").StartsWith("Graph_", StringComparison.OrdinalIgnoreCase);
            if (oldIsGraph && !eIsGraph) byKey[key] = e;   // 原理图表示优先于 2D 布局表示
        }
        entries = byKey.Values.ToList();

        // ── 2. 并入「工程设备库」里已定义但还没落画布的实体（功能定义建档产物）──
        //      EPLAN 设备导航器展示的是"工程里所有已经定义的设备"，未放置的也要在树上，
        //      只是双击时只提示不跳转（灰色图标区分）。
        var placedTags = new HashSet<string>(
            entries.Select(e => NormalizeTag(e.Tag)), StringComparer.OrdinalIgnoreCase);
        foreach (var def in project.DeviceDefinitions)
        {
            if (string.IsNullOrWhiteSpace(def.DisplayTag)) continue;
            if (placedTags.Contains(NormalizeTag(def.DisplayTag))) continue;
            entries.Add(new DeviceEntry(
                PageId: "",
                PageTitle: "",
                CellId: "",
                Tag: def.DisplayTag,
                HLevel: def.HigherLevel ?? "",
                Location: def.Location ?? "",
                IsPlaced: false,
                SubText: string.IsNullOrWhiteSpace(def.FunctionText) ? def.KindBadge : def.FunctionText,
                SymbolType: "DeviceLibrary"));
        }

        // ── 3. 筛选器：全部 / 仅已放置 / 仅未放置 ────────────────────────────
        entries = filterIndex switch
        {
            1 => entries.Where(e => e.IsPlaced).ToList(),
            2 => entries.Where(e => !e.IsPlaced).ToList(),
            _ => entries
        };

        // ── 4. 分叉 A：无高层代号的设备 —— 直接按位置代号聚合（截图上半部 +JB3 → U21/U22/X1）──
        var structure = project.StructureManager;
        foreach (var lGrp in entries.Where(e => NoHigherLevel(e.HLevel))
                                    .GroupBy(e => string.IsNullOrWhiteSpace(e.Location) ? "" : e.Location)
                                    .OrderBy(g => g.Key))
        {
            projectRoot.Children.Add(BuildLocationNode(
                lGrp.Key, lGrp.ToList(), withHLevel: false, hLevelCode: "", structure, resolveName));
        }

        // ── 5. 分叉 B：带高层代号的设备 —— ≡ 高层 ➔ + 位置 ➔ 设备（截图下半部 GP → GPDB → F1/F2…）──
        foreach (var hGrp in entries.Where(e => !NoHigherLevel(e.HLevel))
                                    .GroupBy(e => e.HLevel)
                                    .OrderBy(g => g.Key))
        {
            var hDesc = structure?.HigherLevelFunctions.FirstOrDefault(h => h.Code == hGrp.Key)?.Description;
            var hNode = new DeviceTreeNode
            {
                Name = hGrp.Key,
                DisplayText = string.IsNullOrEmpty(hDesc) ? $"≡ {hGrp.Key}" : $"≡ {hGrp.Key} ({hDesc})",
                NodeType = "HigherLevel",
                IconGlyph = "=",
                IconColor = "#F59E0B",
                IsExpanded = true,
                HLevel = hGrp.Key,
                Location = ""
            };

            foreach (var lGrp in hGrp.GroupBy(e => string.IsNullOrWhiteSpace(e.Location) ? "" : e.Location)
                                     .OrderBy(g => g.Key))
            {
                hNode.Children.Add(BuildLocationNode(
                    lGrp.Key, lGrp.ToList(), withHLevel: true, hLevelCode: hGrp.Key, structure, resolveName));
            }

            projectRoot.Children.Add(hNode);
        }

        return projectRoot;
    }

    private static bool NoHigherLevel(string? h)
        => string.IsNullOrWhiteSpace(h) || h == "<空标识符>";

    /// <summary>位置代号节点（+ JB3），设备按位号排序挂在下面。</summary>
    private static DeviceTreeNode BuildLocationNode(
        string locationCode,
        List<DeviceEntry> devices,
        bool withHLevel,
        string hLevelCode,
        ProjectStructureManager? structure,
        Func<string, string> resolveName)
    {
        var desc = structure?.MountingLocations.FirstOrDefault(l => l.Code == locationCode)?.Description;
        var isUnassigned = string.IsNullOrWhiteSpace(locationCode);

        var node = new DeviceTreeNode
        {
            Name = isUnassigned ? "无结构标识符" : locationCode,
            DisplayText = isUnassigned
                ? "无结构标识符"
                : (string.IsNullOrEmpty(desc) ? $"+ {locationCode}" : $"+ {locationCode} ({desc})"),
            NodeType = "Location",
            IconGlyph = withHLevel ? "▣" : (isUnassigned ? "□" : "▣"),
            IconColor = isUnassigned ? "#64748B" : "#38BDF8",
            IsExpanded = true,
            // ★ 「+ 位置代号」节点自身不带高层代号时按空串处理；在它上面右键「新建...」
            //   新设备会继承「(高层代号) + 位置代号」这一对结构标识符。
            HLevel = hLevelCode ?? "",
            Location = isUnassigned ? "" : locationCode
        };

        foreach (var dev in devices.OrderBy(d => d.Tag))
        {
            // 次级说明：功能文本优先，没有就退化为符号库里的可读名（如 Breaker_1P → 断路器）
            var sub = string.IsNullOrWhiteSpace(dev.SubText)
                ? (resolveName(dev.SymbolType) ?? "")
                : dev.SubText;

            var devNode = new DeviceTreeNode
            {
                Name = dev.Tag,
                DisplayText = FormatDeviceTag(dev.Tag),
                SubText = sub ?? "",
                NodeType = "Device",
                IconGlyph = dev.IsPlaced ? "■" : "□",
                IconColor = dev.IsPlaced ? "#10B981" : "#64748B",
                TargetPageId = dev.PageId ?? "",
                TargetCellId = dev.CellId ?? "",
                IsPlaced = dev.IsPlaced,
                HLevel = dev.HLevel ?? "",
                Location = dev.Location ?? ""
            };

            // ★ 复合设备（端子排 -X / 母线 -WE / 电缆 -W）：深度展开真实端子 / 连接点 / 芯线
            //   （端子排会变成 [-] -XT21 → ⚃ 1 / ⚃ 2 …，双击每个端子能跳到它所在图元）
            BuildComplexDeviceSubTree(devNode, dev);

            // AddChild 会顺手绑定 Parent（跨页引用路径的拼装依赖它）
            node.AddChild(devNode);
        }

        return node;
    }

    /// <summary>
    /// ★★★ 复合设备深度展开（EPLAN 原厂级）★★★
    /// 把 <see cref="DeviceEntry.SubItems"/> 里**从真实图纸抽出来的**端子 / 母线连接点 /
    /// 电缆芯线挂到设备节点下，每项都带自己的 (TargetPageId, TargetCellId) —— 双击即可定位。
    /// ★ 子项全部来自工程数据（端子按 attrs.stripTag 归并、母线按 bolt* 连接点、
    ///   电缆按 cableCoreCount / colorMark* 芯线），**不再造写死的 1..4 / 1..15**。
    /// </summary>
    private static void BuildComplexDeviceSubTree(DeviceTreeNode parentDeviceNode, DeviceEntry dev)
    {
        if (dev.Category == "General") return;

        parentDeviceNode.DeviceCategory = dev.Category;
        parentDeviceNode.IconGlyph = "[-] ";          // EPLAN 复合设备主行统一「[-] -X1」
        parentDeviceNode.IconColor = "#10B981";       // 绿色＝真实设备实体
        parentDeviceNode.CrossRefPath = dev.CrossRefPath;
        parentDeviceNode.HasPartAssigned = dev.HasPart;

        // (1) 定义行：端子排定义 / 母线 / 电缆定义 —— EPLAN 树里的第一行
        var (defText, defGlyph, defColor) = dev.Category switch
        {
            "TerminalStrip" => ("(端子排定义)", "■||| ", "#38BDF8"),
            "Busbar" => ("(母线)", "⚃ ", "#E2E8F0"),
            "Cable" => ("(电缆定义)", "||| ", "#38BDF8"),
            _ => ("(定义)", "⚃ ", "#94A3B8")
        };
        parentDeviceNode.AddChild(new DeviceTreeNode
        {
            Name = dev.Tag + "#def",
            DisplayText = defText,
            SubText = dev.SubText,
            NodeType = "DeviceDefinition",
            StatusIconGlyph = defGlyph,
            StatusIconColor = defColor,
            CrossRefPath = dev.CrossRefPath,
            HasPartAssigned = dev.HasPart,
            TargetPageId = dev.PageId,
            TargetCellId = dev.CellId,
            IsPlaced = dev.IsPlaced,
            HLevel = dev.HLevel,
            Location = dev.Location,
            IsExpanded = false
        });

        // (2) 真实子项：端子 / 母线连接点 / 电缆芯线
        foreach (var sub in dev.SubItems)
        {
            parentDeviceNode.AddChild(new DeviceTreeNode
            {
                Name = $"{dev.Tag}#{sub.Tag}",
                DisplayText = sub.Text,
                SubText = sub.SubText,
                NodeType = sub.NodeKind,
                StatusIconGlyph = sub.StatusGlyph,
                StatusIconColor = sub.StatusColor,
                CrossRefPath = sub.CrossRefPath,
                HasPartAssigned = sub.HasPart,
                TargetPageId = sub.PageId,
                TargetCellId = sub.CellId,
                IsPlaced = true,
                HLevel = dev.HLevel,
                Location = dev.Location,
                IsExpanded = false
            });
        }
    }

    /// <summary>位号归一化（去前缀 '-'，转大写）——用于"设备库已定义 vs 画布已放置"去重。</summary>
    public static string NormalizeTag(string? tag)
        => (tag ?? "").Trim().TrimStart('-').ToUpperInvariant();

    /// <summary>设备位号显示文本：补 '-' 前缀（"-QF0"），结构标识符/位置代号原样返回。</summary>
    public static string FormatDeviceTag(string? tag)
    {
        var t = (tag ?? "").Trim();
        if (t.Length == 0) return "";
        if (t.StartsWith("-")) return t;
        if (t.Contains('+') || t.Contains('=')) return t;
        return "-" + t;
    }
}
