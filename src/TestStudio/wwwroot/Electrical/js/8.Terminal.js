
// 端子排集中配置批量应用与跳线生成


window.applyTerminalStripConfig = function (configJsonStr) {
    if (!graph) return;
    let configList;
    try {
        configList = typeof configJsonStr === "string" ? JSON.parse(configJsonStr) : configJsonStr;
    } catch (e) {
        console.error("解析端子排配置失败:", e);
        return;
    }

    // 1. 清理已有旧跳线线条 (带有 isTerminalJumper 标记的 Edge)
    const oldJumpers = graph.getEdges().filter(e => e.getData()?.isTerminalJumper);
    graph.removeCells(oldJumpers);

    const termMap = new Map();

    // 2. 批量回写每个端子节点的属性与图面文字 (与单点修改逻辑完全对齐！)
    configList.forEach(item => {
        const node = graph.getCellById(item.id);
        if (node && node.isNode()) {
            const s = String(item.strip || "XT").trim();
            const num = String(item.number || "1").trim();
            // 兼容读取 functionText 或 FunctionLabel
            const func = String(item.functionText || item.FunctionLabel || item.functionLabel || "").trim();
            const jGroup = String(item.jumperGroup || item.JumperGroup || "").trim();

            const pick = (camel, pascal, dflt) => item[camel] ?? item[pascal] ?? dflt;
            const curData = node.getData() || {};
            const attrs = { ...(curData.attributes || {}), "端子排": s, "功能": func };

            // ★ 电位字段：只有上游"明确给了值"才覆盖，缺省时保留端子原有电位。
            //    否则端子排编辑器一回写就把 L1/N/PE 全抹成空，导线配色整片失效。
            const rawPot = pick("potential", "Potential", undefined);
            let potKey;
            if (rawPot === undefined || rawPot === null) {
                potKey = curData.potential || "";
            } else {
                const norm = normalizePotential(rawPot);
                potKey = norm === "NONE" ? "" : norm;
            }

            const updatedData = {
                ...curData,
                attributes: attrs,
                strip: s,
                number: num,
                functionText: func,
                jumperGroup: jGroup,
                potential: potKey,
                saddleJumper: String(pick("saddleJumper", "SaddleJumper", "")).trim(),
                level: pick("level", "Level", 0),
                isMainTerminal: pick("isMainTerminal", "IsMainTerminal", false),
                category: String(pick("category", "Category", "")).trim(),
                partNumber: String(pick("partNumber", "PartNumber", "")).trim(),
                label: `${s}:${num}`
            };
            node.setData(updatedData, { overwrite: true });

            // ★ 图面文字智能更新：有专门槽位写专门槽位，没有则组合显示
            const currentAttrs = node.getAttrs ? node.getAttrs() : node.attrs;
            if (currentAttrs && currentAttrs.funcTag) {
                node.setAttrByPath("stripTag/text", s);
                node.setAttrByPath("label/text", num);
                node.setAttrByPath("funcTag/text", func);
            } else {
                const combinedText = func ? `${s}:${num}  ${func}` : `${s}:${num}`;
                node.setAttrByPath("label/text", combinedText);
            }

            termMap.set(item.id, { node, item: updatedData });
        }
    });

    // 3. ★ 核心算法：按跳线组 (jumperGroup) 分组，在同组端子之间画出梳状跳线桥！
    const jumperGroups = {};
    configList.forEach(item => {
        const jg = String(item.saddleJumper ?? item.SaddleJumper ?? item.jumperGroup ?? item.JumperGroup ?? "").trim().toUpperCase();
        const s = (item.strip || item.Strip || "XT").trim();
        if (jg !== "") {
            const gKey = `${s}_${jg}`;
            jumperGroups[gKey] = jumperGroups[gKey] || [];
            const mapped = termMap.get(item.id);
            if (mapped) jumperGroups[gKey].push(mapped);
        }
    });

    // 4. 自动画出 EPLAN 标准紫色梳状跳线桥
    Object.values(jumperGroups).forEach(groupItems => {
        if (groupItems.length < 2) return;

        // 按空间几何 X 坐标排序连接
        groupItems.sort((a, b) => a.node.getPosition().x - b.node.getPosition().x);

        for (let i = 0; i < groupItems.length - 1; i++) {
            const cur = groupItems[i];
            const next = groupItems[i + 1];

            graph.addEdge({
                router: { name: 'normal' },
                connector: { name: 'normal' },
                source: { cell: cur.node.id, port: '1' },
                target: { cell: next.node.id, port: '1' },
                zIndex: 35,
                attrs: {
                    line: {
                        stroke: "#A855F7",       // 高亮跳线紫
                        strokeWidth: 0.5,
                        strokeDasharray: "4,2",  // 虚线代表内部金属导电梳短接
                        targetMarker: { name: 'circle', r: 3, fill: "#A855F7" },
                        sourceMarker: { name: 'circle', r: 3, fill: "#A855F7" }
                    }
                },
                data: {
                    isTerminalJumper: true,
                    jumperGroup: cur.item.jumperGroup
                }
            });
        }
    });

    // 刷新汇合点计算
    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }

    console.log(`[端子排集中应用] 成功更新 ${configList.length} 个端子，生成 ${Object.keys(jumperGroups).length} 组金属跳线桥！`);
};

// 确保扫描函数提取的字段与之一致：
window.scanAllTerminalsOnGraph = function () {
    if (!graph) return "[]";

    const terminals = [];
    const allNodes = graph.getNodes();

    allNodes.forEach(node => {
        if (node.getData()?.isFrame) return;

        const data = node.getData() || {};
        const st = (data.symbolType || "").toLowerCase();
        const labelText = data.label || node.getAttrByPath("label/text") || "";

        const isTerminalNode = st.includes("terminal") ||
            labelText.toUpperCase().startsWith("XT") ||
            data.symbolType === "Terminal";


        if (isTerminalNode) {
            const pos = node.getPosition();

            // 优先读取已持久化的属性
            let stripName = data.strip || "XT";
            let termNum = data.number || "1";
            let funcText = data.functionText ?? data.attributes?.["功能"] ?? node.getAttrByPath("funcTag/text") ?? "";

            if (!data.strip || !data.number) {
                if (labelText.includes(":")) {
                    const parts = labelText.split(":");
                    stripName = parts[0].trim();
                    termNum = parts[1].trim();
                }
            }

            terminals.push({
                Id: node.id,
                Strip: stripName,
                Number: termNum,
                FunctionText: funcText,
                JumperGroup: data.jumperGroup || "",
                // 没存过就是 undefined，不会出现在 JSON 里，C# 保留默认值
                Potential: data.potential,
                SaddleJumper: data.saddleJumper,
                Level: data.level,
                IsMainTerminal: data.isMainTerminal,
                Category: data.category,
                PartNumber: data.partNumber,
                X: Math.round(pos.x),
                Y: Math.round(pos.y)
            });
        }
    });

    terminals.sort((a, b) => (Math.abs(a.Y - b.Y) > 15 ? a.Y - b.Y : a.X - b.X));
    return JSON.stringify(terminals);
};

// 右侧属性栏单个端子属性更新 
window.updateSingleTerminalProps = function (cellId, strip, number, funcText, part, potential) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    const s = String(strip || "XT").trim();
    const num = String(number || "1").trim();
    const func = String(funcText || "").trim();
    const p = String(part || "").trim();

    // 1. 深度持久化回写节点数据
    const data = cell.getData() || {};
    data.strip = s;
    data.number = num;
    data.functionText = func;
    data.partNumber = p;
    data.label = `${s}:${num}`;
    // ★ 电位类型（L1/L2/L3/L/N/PE）：undefined 表示调用方未提供，保持原值
    if (potential !== undefined && potential !== null) {
        const key = normalizePotential(potential);
        data.potential = key === "NONE" ? "" : key;
    }
    cell.setData(data);

    // 2. 实时刷新图面上所有的文字标签 (无论图元怎么定义，统统更新)
    const currentAttrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;

    if (currentAttrs && currentAttrs.funcTag) {
        // 如果有专门的工艺功能文本槽位
        cell.setAttrByPath("stripTag/text", s);
        cell.setAttrByPath("label/text", num);
        cell.setAttrByPath("funcTag/text", func);
    } else {
        // 兜底合并显示：例如 "XT:1  压力"
        const combinedText = func ? `${s}:${num}  ${func}` : `${s}:${num}`;
        cell.setAttrByPath("label/text", combinedText);
    }

    // 3. 电位变化 → 重算导线配色
    if (typeof window.applyPotentialColors === "function") {
        window.applyPotentialColors(true);
    }

    console.log(`[端子属性更新] 端子 ${cellId} -> 排: ${s}, 号: ${num}, 功能: ${func}，订货号：${p}，电位：${data.potential || "未定义"}`);
    return data.potential || "";
};


// ★ 需求：端子电位类型 (L / N / PE) —— 按类型给所连导线着色
//
//   三相：L1=黄 / L2=绿 / L3=红 / PE=黄绿虚线
//   单相：L=红 / N=蓝（黑色在深色画布上看不见）/ PE=黄绿虚线
//   （表定义见 1.graph.js 的 window.POTENTIAL_COLORS）
//
// 传播规则：
//   · 种子 = 直接连在"带电位端子"上的导线
//   · 穿透 = 端子 / T 节点 / 汇合点 / 跨接件 / 中断点（同一条导体，电位继续传）
//   · 阻断 = 断路器、接触器、继电器等真实元件（两端是不同电位，绝不穿透）
//   · 冲突 = 一根导线连到多种电位时，按 POTENTIAL_PRIORITY 裁定（PE 优先）


// 允许电位穿过的"纯连接件"类型
window.POTENTIAL_PASSTHROUGH_TYPES = {
    Terminal: true,
    TNode: true,
    "junction-dot": true,
    Wire_Jumper: true,
    InterruptionPoint: true,
    // ★ 导线级连接件与 TNode / Wire_Jumper 同类：电位原样穿透，不阻断传播链
    //   （连接分线器 T / 十字、跳线标记、十字接头）。
    Line_Splitter_T: true,
    Line_Splitter_Cross: true,
    Jumper_Marker_Arrow: true,
    Diagonal_Cross_Joint: true,
    // ★★ Corner（拐角）：**纯几何折弯**，不是元件、只有 2 个端口，两侧导线同属一根。
    //    此前漏登记 → 电位在拐角处断链：220V 页「进线中断点 → 竖线 → 拐角 → 水平母线」
    //    这条链上，拐角之后的所有线段都拿不到电位，整根 L1/N 分配母线渲染成默认天蓝
    //    #38BDF8（用户报障：L1 母线不是黄色）。补上后电位沿折弯原样穿透。
    Corner: true,
};

// ★★ 端口通道分组：某些"穿透件"内部是**两条互相绝缘的通道**，电位只能沿同一条通道穿透。
//    Wire_Jumper（导线跨接）就是典型：V1↔V2 是一根跨接导线、H1↔H2 是另一根，
//    两根线在这里"跨过"彼此、并不相连。
//    若按"整节点全通"传播，L1 支路的电位会窜到 N 母线上（反之亦然），
//    最终全页导线被 POTENTIAL_PRIORITY 判成同一个电位（N 优先级高于 L1 → 全变蓝）。
//    未列入本表的穿透件 = 全部端口互通（TNode / Terminal / Corner / 中断点 / 分线器…）。
window.POTENTIAL_PORT_CHANNELS = {
    Wire_Jumper: [["V1", "V2"], ["H1", "H2"]],
};

/** 取一条导线接在 cellId 上的那个端口 id（拿不到返回 null） */
function edgeEndPort(edge, cellId) {
    try {
        const s = edge.getSource && edge.getSource();
        if (s && s.cell === cellId) return s.port;
        const t = edge.getTarget && edge.getTarget();
        if (t && t.cell === cellId) return t.port;
    } catch (e) { /* 忽略 */ }
    return null;
}

function potentialRank(pot) {
    const order = window.POTENTIAL_PRIORITY || [];
    const idx = order.indexOf(String(pot || "").toUpperCase());
    return idx < 0 ? order.length : idx;   // 越靠前优先级越高
}

function normalizePotential(raw) {
    const key = String(raw || "").trim().toUpperCase().replace(/\s+/g, "");
    if (!key) return "NONE";
    // 1) 直接命中配色表：交流（L1/L2/L3/L/N/PE）+ 直流（+24V / 0V）
    if (window.POTENTIAL_COLORS[key]) return key;
    if (window.POTENTIAL_DC_COLORS && window.POTENTIAL_DC_COLORS[key]) return key;
    // 2) 中文/英文别名（地→PE、零→N、火→L）
    if (key === "地" || key === "接地" || key === "GND" || key === "E") return "PE";
    if (key === "零" || key === "零线" || key === "中性线") return "N";
    if (key === "火" || key === "火线" || key === "相") return "L";
    // 3) 直流别名归一（+24V / 0V 的各种常见写法）
    if (key === "24V+" || key === "+24" || key === "24V" || key === "P24" || key === "L+") return "+24V";
    if (key === "M" || key === "24V-" || key === "-24V" || key === "0" || key === "0VDC" || key === "N24") return "0V";
    return "NONE";
}

window.normalizePotential = normalizePotential;

// ★ 2026-10-27（EPLAN 6×6 微型电位定义点）：PDP 的吸附点世界坐标。
//   新符号端口在 (3,3)、旧符号在 (10,15) —— 一律读端口 args，缺端口才退化为框中心。
function pdpWorldPoint(node) {
    try {
        const ports = (node.getPorts && node.getPorts()) || [];
        const pos = node.getPosition();
        const sz = node.getSize();
        const a = (ports[0] && ports[0].args) || null;
        return {
            x: pos.x + (a && a.x !== undefined ? Number(a.x) : sz.width / 2),
            y: pos.y + (a && a.y !== undefined ? Number(a.y) : sz.height / 2),
        };
    } catch (e) { return null; }
}

// 导线是否"穿过"某点（点到折线各段最短距离 ≤ tol）——新版 PDP 是贴在导线上的标注，
// 不要求导线端点连到它，所以播种必须按几何判定。
function edgePassesPoint(edge, pt, tol) {
    try {
        if (!edge || !pt) return false;
        if (!graph.findViewByCell(edge)) return false;
        const verts = (edge.getVertices && edge.getVertices()) || [];
        const chain = [edge.getSourcePoint(), ...verts, edge.getTargetPoint()];
        for (let i = 0; i < chain.length - 1; i += 1) {
            const a = chain[i], b = chain[i + 1];
            if (!a || !b) continue;
            const dx = b.x - a.x, dy = b.y - a.y;
            const lenSq = dx * dx + dy * dy;
            let t = lenSq === 0 ? 0 : ((pt.x - a.x) * dx + (pt.y - a.y) * dy) / lenSq;
            t = Math.max(0, Math.min(1, t));
            const d = Math.hypot(pt.x - (a.x + t * dx), pt.y - (a.y + t * dy));
            if (d <= tol) return true;
        }
        return false;
    } catch (e) { return false; }
}

function edgeEndCellIds(edge) {
    const ids = [];
    try {
        const s = edge.getSource && edge.getSource();
        const t = edge.getTarget && edge.getTarget();
        if (s && s.cell) ids.push(s.cell);
        if (t && t.cell) ids.push(t.cell);
    } catch (e) { /* 忽略 */ }
    return ids;
}

function paintWirePotential(edge, potential) {
    if (!edge || !edge.isEdge || !edge.isEdge()) return;
    if (edge.getData && edge.getData()?.isDimension) return;      // 标注线不染色
    if (edge.getData && edge.getData()?.isTerminalJumper) return; // 跳线桥保持紫色

    const key = normalizePotential(potential);
    const stroke = window.getPotentialStroke(key);
    const theme = window.POTENTIAL_COLORS[key] || {};

    // ★ Round 12：写入一律用"深色基准色"（快照语义），浅色主题的显示色由
    //   adaptCellColorsToTheme 现算 —— 保证切回深色主题能恢复原色。
    if (typeof window.setThemedStrokeAttr === "function") {
        window.setThemedStrokeAttr(edge, "line/stroke", stroke);
    } else {
        edge.attr("line/stroke", stroke);
    }
    if (typeof window.isLightCanvasTheme === "function" && window.isLightCanvasTheme()
        && typeof window.adaptCellColorsToTheme === "function") {
        window.adaptCellColorsToTheme(edge);
    }
    // ★ PE = 黄绿**虚线**（theme.dash）；其余电位与默认态一律实线（显式置 null 抹掉残留）
    edge.attr("line/strokeDasharray", theme.dash || null);
    // theme.dark 电位在深色画布上加一层淡描边，避免"看不见"
    //   （N 已由黑改蓝，一般不再触发；保留机制兜底其它深色电位）
    // ★ 类挂在视图容器上（模型没有 addClass/removeClass，直接调会抛
    //   "edge.removeClass is not a function" —— 任何导线/直线一创建
    //   都会经 edge:added → 全图电位重算走到这里）
    const dark = !!theme.dark;
    window.setCellViewClass(edge, "wire-potential-dark", dark);

    const data = edge.getData() || {};
    const prev = data.potential;
    // 只在真正有电位时记录，避免给每根导线都写入 "potential":"NONE" 污染图纸数据
    if (key === "NONE") {
        if (prev === undefined || prev === "" || prev === "NONE") return;
        delete data.potential;
    } else {
        if (prev === key) return;
        data.potential = key;
    }
    edge.setData(data);
}

// 核心：全图电位着色
window.applyPotentialColors = function (silent) {
    if (!graph) return 0;

    const edges = graph.getEdges ? graph.getEdges() : [];
    const wires = edges.filter(e => e.isEdge && e.isEdge() &&
        !e.getData()?.isDimension && !e.getData()?.isTerminalJumper);

    // 先全部恢复默认色，再按电位重新着色（保证删掉电位后能退回默认色）
    wires.forEach(edge => {
        paintWirePotential(edge, "NONE");
    });

    // 1. 收集种子：带电位端子所连的所有导线
    //    ★ Round 5：电位源不只有"端子"——
    //      · 电位定义点（Potential_Definition_Point）把电位写在 data.potentialName；
    //      · 中断点（InterruptionPoint）把跨页电位名写在 data.label。
    //      这两类图元此前不参与播种 → 从 PDP / 中断点出发的整条电位分配全部失效
    //      （"总进线用了电位定义点，导线却还是默认蓝"的根因）。
    //    ★ Round 10（R10-5）：**导线自己**也能声明电位（data.potential）。
    //      此前只有节点能当种子，而电位传播只沿 POTENTIAL_PASSTHROUGH_TYPES
    //      白名单（端子/T节点/跨接/拐角/中断点…）前进，真实器件一律视为电位分界。
    //      于是「+24V → 触点 → 线圈」这类支路里，"触点输出端 → 线圈输入端"这一段
    //      落在传播链之外，保持默认天蓝 #38BDF8，整条支路红→蓝→青变两次色
    //      （用户报障："导线颜色为何变化 2 次"）。
    //      那段在电气上就是"被开关切换的 +24V"，让导线自带电位即可补齐断链。
    const assigned = new Map();   // edgeId -> potential
    const queue = [];             // { edge, pot }

    graph.getEdges().forEach(edge => {
        if (!edge.isEdge || !edge.isEdge()) return;
        if (edge.getData()?.isDimension || edge.getData()?.isTerminalJumper) return;
        const selfPot = normalizePotential((edge.getData() || {}).potential);
        if (selfPot !== "NONE") queue.push({ edge, pot: selfPot });
    });

    graph.getNodes().forEach(node => {
        const data = (node.getData && node.getData()) || {};
        let raw = data.potential;
        if (!raw && /^Potential_(Definition|Connection)_Point$/.test(String(data.symbolType || ""))) {
            // ★ 2026-10-27：新型 PDP（6×6 微型斜划）的电位名在 data.potentialName；
            //   新放置的节点可能只有 attributes["电位名称"]（defaultAttributes）→ 兜底读它。
            raw = data.potentialName
                || (data.attributes || {})["电位名称"]
                || data.label;
        }
        if (!raw && data.symbolType === "InterruptionPoint") raw = data.label;
        const key = normalizePotential(raw);
        if (key === "NONE") return;

        graph.getEdges().forEach(edge => {
            if (!edge.isEdge || !edge.isEdge()) return;
            if (edge.getData()?.isDimension || edge.getData()?.isTerminalJumper) return;
            if (edgeEndCellIds(edge).indexOf(node.id) >= 0) {
                queue.push({ edge, pot: key });
            }
        });

        // ★★ 2026-10-27 用户定版：「（电位定义点）直接放置在导线上即可」——
        //   新符号是"贴在导线上"的标注，**不要求导线端点连到它**。
        //   这里补一条几何播种：PDP 中心落在导线路径上（≤4px）即视为该导线被赋电位，
        //   否则"拖到导线中间"的 PDP 完全不起作用（电位/颜色都不动）。
        if (data.symbolType === "Potential_Definition_Point") {
            const pt = pdpWorldPoint(node);
            if (pt) {
                graph.getEdges().forEach(edge => {
                    if (!edge || !edge.isEdge || !edge.isEdge()) return;
                    if (edge.getData()?.isDimension || edge.getData()?.isTerminalJumper) return;
                    if (edgeEndCellIds(edge).indexOf(node.id) >= 0) return;  // 已按端点播种
                    if (edgePassesPoint(edge, pt, 4)) queue.push({ edge, pot: key });
                });
            }
        }
    });

    // 2. 广度传播
    let guard = 0;
    const GUARD_MAX = 20000;
    while (queue.length && guard < GUARD_MAX) {
        guard += 1;
        const { edge, pot } = queue.shift();
        const prev = assigned.get(edge.id);
        if (prev !== undefined && potentialRank(pot) >= potentialRank(prev)) continue;
        assigned.set(edge.id, pot);

        edgeEndCellIds(edge).forEach(cellId => {
            const cell = graph.getCellById ? graph.getCellById(cellId) : null;
            if (!cell) return;

            // (a) 导线直接连导线
            if (cell.isEdge && cell.isEdge()) {
                if (!cell.getData()?.isDimension && !cell.getData()?.isTerminalJumper) {
                    queue.push({ edge: cell, pot });
                }
                return;
            }

            // (b) 只穿透"纯连接件"，真实元件是电位分界
            const data = (cell.getData && cell.getData()) || {};
            const typeKey = data.symbolType || cell.shape;
            if (!window.POTENTIAL_PASSTHROUGH_TYPES[typeKey]) return;

            // ★ 多通道穿透件（如导线跨接）：只允许沿**进来时那条通道**继续，
            //   避免两条绝缘通道之间的电位互相窜。
            let allowPorts = null;
            const channels = window.POTENTIAL_PORT_CHANNELS && window.POTENTIAL_PORT_CHANNELS[typeKey];
            if (channels) {
                const inPort = edgeEndPort(edge, cellId);
                for (let gi = 0; gi < channels.length; gi++) {
                    if (channels[gi].indexOf(inPort) >= 0) { allowPorts = channels[gi]; break; }
                }
            }

            graph.getEdges().forEach(other => {
                if (other.id === edge.id) return;
                if (other.getData()?.isDimension || other.getData()?.isTerminalJumper) return;
                if (edgeEndCellIds(other).indexOf(cellId) < 0) return;
                if (allowPorts && allowPorts.indexOf(edgeEndPort(other, cellId)) < 0) return;
                queue.push({ edge: other, pot });
            });
        });
    }

    // 3. 落色
    assigned.forEach((pot, edgeId) => {
        const edge = graph.getCellById ? graph.getCellById(edgeId) : null;
        if (edge) paintWirePotential(edge, pot);
    });

    // 4. 端子自身也按电位着色，一眼能看出哪根是 L1 / PE
    graph.getNodes().forEach(node => {
        const data = (node.getData && node.getData()) || {};
        const key = normalizePotential(data.potential);
        try {
            if (key === "NONE") {
                // 电位已清除 → 还原端子图元原本的描边色
                // （用独立的 _potentialPainted 标记，避免"原色本身就是 undefined"时还原不掉）
                if (data._potentialPainted) {
                    node.setAttrByPath("body/stroke", data._origBodyStroke);
                    node.setAttrByPath("leadLine/stroke", data._origLeadStroke);
                    delete data._potentialPainted;
                    node.setData(data);
                }
                return;
            }

            // 首次着色前先备份原始描边，保证日后清除电位能完整还原
            if (!data._potentialPainted) {
                data._origBodyStroke = node.getAttrByPath ? node.getAttrByPath("body/stroke") : undefined;
                data._origLeadStroke = node.getAttrByPath ? node.getAttrByPath("leadLine/stroke") : undefined;
                data._potentialPainted = true;
                node.setData(data);
            }

            const stroke = window.getPotentialStroke(key);
            node.setAttrByPath("body/stroke", stroke);
            if (data._origLeadStroke !== undefined) {
                node.setAttrByPath("leadLine/stroke", stroke);
            }
        } catch (e) { /* 端子图元可能没有这两个槽位 */ }
    });

    if (!silent && assigned.size) {
        postToHost({
            type: "statusNotice",
            message: `电位配色已更新：${assigned.size} 根导线按 L/N/PE 着色`,
        });
    }
    return assigned.size;
};

// 设置单个端子的电位类型
window.setTerminalPotential = function (cellId, potential) {
    const cell = graph.getCellById ? graph.getCellById(cellId) : null;
    if (!cell || !cell.isNode || !cell.isNode()) return "";

    const key = normalizePotential(potential);
    const data = cell.getData() || {};
    data.potential = key === "NONE" ? "" : key;
    cell.setData(data);

    window.applyPotentialColors(true);
    postToHost({
        type: "terminalPotentialChanged",
        id: cellId,
        potential: key,
        message: key === "NONE" ? "已清除该端子电位" : `端子电位已设为 ${key}（${window.getPotentialLabel(key)}），相连导线已着色`,
    });
    return key;
};

window.getTerminalPotential = function (cellId) {
    const cell = graph.getCellById ? graph.getCellById(cellId) : null;
    if (!cell) return "NONE";
    return normalizePotential((cell.getData() || {}).potential);
};

// 按顺序给一批端子批量分配电位（例：三相 L1/L2/L3/N/PE）
window.assignPotentialSequence = function (cellIdsJson, sequenceJson) {
    let ids, seq;
    try {
        ids = typeof cellIdsJson === "string" ? JSON.parse(cellIdsJson) : cellIdsJson;
        seq = typeof sequenceJson === "string" ? JSON.parse(sequenceJson) : sequenceJson;
    } catch (e) {
        console.error("电位批量分配参数解析失败:", e);
        return 0;
    }
    if (!Array.isArray(ids) || !Array.isArray(seq) || !ids.length || !seq.length) return 0;

    let applied = 0;
    ids.forEach((id, i) => {
        const cell = graph.getCellById ? graph.getCellById(id) : null;
        if (!cell || !cell.isNode || !cell.isNode()) return;
        const key = normalizePotential(seq[i % seq.length]);
        const data = cell.getData() || {};
        data.potential = key === "NONE" ? "" : key;
        cell.setData(data);
        applied += 1;
    });

    window.applyPotentialColors(true);
    postToHost({
        type: "statusNotice",
        message: `已为 ${applied} 个端子按 ${seq.join(" / ")} 分配电位，导线配色已同步`,
    });
    return applied;
};

// 清除全图电位
window.clearAllPotentials = function () {
    graph.getNodes().forEach(node => {
        const data = (node.getData && node.getData()) || {};
        if (!data.potential) return;
        data.potential = "";
        node.setData(data);
    });
    window.applyPotentialColors(true);
    postToHost({ type: "statusNotice", message: "已清除全图端子电位，导线恢复默认色" });
};

// 端子排集中配置后自动重算电位配色
const _origApplyTerminalStripConfig = window.applyTerminalStripConfig;
window.applyTerminalStripConfig = function (configJsonStr) {
    const ret = _origApplyTerminalStripConfig.apply(this, arguments);
    try { window.applyPotentialColors(true); } catch (e) { console.warn(e); }
    return ret;
};


// 端子排布方向切换（垂直 / 水平）
// 复用 5.interactions.js 里的 rotateTerminal：只有方向不同才真正切换。

window.setTerminalDirection = function (cellId, direction) {
    const cell = graph.getCellById ? graph.getCellById(cellId) : null;
    if (!cell || !cell.isNode || !cell.isNode()) return false;

    const want = direction === "horizontal" ? "horizontal" : "vertical";
    const cur = (cell.getData() || {}).direction || "vertical";
    if (cur === want) return true;

    if (typeof window.rotateTerminal === "function") {
        window.rotateTerminal(cell);              // 内部就是 vertical <-> horizontal 互切
    } else {
        const data = cell.getData() || {};
        data.direction = want;
        cell.setData(data);
    }

    if (typeof window.scheduleJunctionUpdate === "function") window.scheduleJunctionUpdate();
    return true;
};

// 取当前选中的端子节点 id（按空间位置从上到下、从左到右排序，便于按顺序分配 L1/L2/L3）
window.getSelectedTerminalIds = function () {
    const sel = (typeof window.getSelectedNodeCells === "function")
        ? window.getSelectedNodeCells(true)
        : [];

    const isTerminalNode = (n) => {
        const data = (n.getData && n.getData()) || {};
        const st = String(data.symbolType || "").toLowerCase();
        const label = String(data.label || "").toUpperCase();
        return st.includes("terminal") || label.startsWith("XT");
    };

    const list = sel.filter(isTerminalNode);
    list.sort((a, b) => {
        const pa = a.getPosition(), pb = b.getPosition();
        return Math.abs(pa.y - pb.y) > 15 ? pa.y - pb.y : pa.x - pb.x;
    });
    return list.map(n => n.id);
};

