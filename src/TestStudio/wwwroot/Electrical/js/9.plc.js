
// EPLAN 级：PLC 模块与 I/O 分配列表 (Assignment List) 智能扫描引擎


// 原理图中的分散式 PLC 点位分配物理通道与关联参考
window.assignChannelToDistributedPlc = function (cellId, channelData) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    // 1. 持久化数据
    const data = cell.getData() || {};
    data.address = channelData.address;               // I0.4
    data.functionText = channelData.functionText;     // 排风扇合控制
    data.plugName = channelData.plugName || "-X10";   // -X10
    data.terminalNo = channelData.terminalNo || "6";  // 6
    data.crossRef = channelData.crossRef || "/11.1";  // 关联参考总览页
    cell.setData(data);

    // 2. 实时刷新图面上的丝印 —— **按符号定义给的路径写**，不硬编码 selector：
    //    DI/DQ 的地址是 addrText，AI/AQ 是 aiw1+aiw2 / aqw1+aqw2；写死 "addrText/text"
    //    在模拟量上等于没写（图上地址永不更新，跟历史 bug 同一个形状）。
    const st = String((cell.getData() || {}).symbolType || "");
    const cfg = (window.SYMBOL_DEFS || {})[st] && window.SYMBOL_DEFS[st].plcConfig;
    const ch = cfg && cfg.channels && cfg.channels[0];
    const putAll = (paths, val) => {
        (paths || []).forEach((p) => { try { cell.setAttrByPath(p, val); } catch (e) { } });
    };
    putAll(ch && (ch.addrPaths || (ch.addrPath ? [ch.addrPath] : [])), channelData.address);
    putAll(ch && (ch.funcPaths || (ch.funcPath ? [ch.funcPath] : [])), channelData.functionText);
    // ★ 插头号（`-X10:6`）是**另一份数据**。旧注释把它叫"连接点代号"是错的
    //   （用户 2026-11-14 订正：连接点代号 = 端口标签 = PLC 地址，由上面的 addrPaths 画）。
    //   模拟量两个端子的插头号不同，第二个由 __autoNumberDistributedIo 负责。
    cell.setAttrByPath("pinText/text", `${channelData.plugName}:${channelData.terminalNo}`);
    cell.setAttrByPath("bmkTag/text", `-A1\n${channelData.crossRef}`);

    console.log(`[PLC分配] 成功将通道 ${channelData.address} 分配给图元 ${cellId}`);
    postToHost({ type: "statusNotice", message: `已分配 PLC 通道: ${channelData.address} (${channelData.functionText})` });
};

// A. 单通道独立修改（响应右侧面板）
/**
 * ★ 2026-10-28 地基：分布式 IO 放置时自动编号。
 * ★★★ 2026-11-14 用户订正语义并定版版面：
 *   - **连接点代号 = 端口标签 = PLC 地址**（DI → `I0.0`、DQ → `Q0.0`、AI → `AIW16`、AQ → `AQW16`）；
 *     通讯时用「设备标识符.连接点代号」（`A1.I0.0`）。
 *   - **插头号**是另一份数据（`-X10:6`），只在画布上有意义。
 *     ✗ 旧实现在这里把 `X10:1` 写进端口标签 —— 那是插头号冒充连接点代号，本次订正。
 *   - 模拟量两个端子：**连接点代号相同**（AIW16 / AIW16）、**插头号不同**（-X10:4 / -X10:5）。
 *   - 编号只在"新建/放置"时自动，后续可经属性弹窗（连接点代号 / 插头号）修改。
 */
window.__autoNumberDistributedIo = function (node, type) {
    if (!node || !graph) return;
    const isDI = type === "PLC_Distributed_DI";
    const isDQ = type === "PLC_Distributed_DQ";
    const isAI = type === "PLC_Distributed_AI";
    const isAQ = type === "PLC_Distributed_AQ";
    const isAnalog = isAI || isAQ;   // 双端口：两个端子、两个插头号

    // 1) 统计同类型已有实例（排除本节点）
    //    数字量还要解析出已用到的最大端子号，避免删过实例后重号；
    //    模拟量每实例占**两个**连续端子号，用实例数推进更稳（不去猜已用号）。
    let maxN = 0;
    let count = 0;
    (graph.getNodes() || []).forEach(function (n) {
        if (n.id === node.id) return;
        if ((n.getData ? n.getData() : {}).symbolType !== type) return;
        count++;
        if (isAnalog) return;
        const pick = function (t) {
            const m = String(t || "").match(/:(\d+)$/);
            if (m) { const v = parseInt(m[1], 10); if (v > maxN) maxN = v; }
        };
        try { pick(n.getAttrByPath && n.getAttrByPath("pinText/text")); } catch (e) { }
        // 兼容旧图纸：那时端口标签里写的才是 "X10:6"
        (n.getPorts ? n.getPorts() : []).forEach(function (p) {
            pick(p && p.attrs && p.attrs.text && p.attrs.text.text);
        });
    });
    const seq = isAnalog ? count + 1 : Math.max(maxN + 1, count + 1);

    // 2) 地址（= 连接点代号 = 端口标签）
    let addr = "";
    if (isDI) addr = "I0." + (seq - 1);
    else if (isDQ) addr = "Q0." + (seq - 1);
    else if (isAI) addr = "AIW" + (16 + (seq - 1) * 2);
    else if (isAQ) addr = "AQW" + (16 + (seq - 1) * 2);

    const ports = node.getPorts ? node.getPorts() : [];

    // 3) 端口标签 ← 地址（★ 两个端子写同一个值：同一通道的正负端共用连接点代号）
    if (addr) {
        ports.forEach(function (p) {
            try { node.portProp(p.id, "attrs/text/text", addr); } catch (e) { }
        });
    }

    // 4) 插头号（与连接点代号彻底分开）
    //    数字量：-X10:seq
    //    模拟量：-X10:4 / -X10:5、-X10:6 / -X10:7 …（每实例两个连续端子号，从 4 起）
    const base = isAnalog ? (4 + (seq - 1) * 2) : seq;
    try { node.setAttrByPath("pinText/text", "-X10:" + base); } catch (e) { }
    if (isAnalog) {
        try { node.setAttrByPath("pinText2/text", "-X10:" + (base + 1)); } catch (e) { }
    }

    // 5) 地址丝印：按符号定义给的路径写（DI/DQ → addrText；AI/AQ → aiw1+aiw2 / aqw1+aqw2），
    //    别在这里硬编码 selector —— 新增符号只改定义就能跟上。
    if (addr) {
        try {
            const cfg = (window.SYMBOL_DEFS || {})[type] && SYMBOL_DEFS[type].plcConfig;
            const ch = cfg && cfg.channels && cfg.channels[0];
            const paths = (ch && (ch.addrPaths || (ch.addrPath ? [ch.addrPath] : []))) || [];
            paths.forEach(function (p) { try { node.setAttrByPath(p, addr); } catch (e) { } });
        } catch (e) { }
        try {
            const d = node.getData ? node.getData() : {};
            d.plcPorts = d.plcPorts || {};
            const pid = ports.length ? ports[0].id : "IN";
            d.plcPorts[pid] = Object.assign({}, d.plcPorts[pid], { address: addr });
            node.setData(d);
        } catch (e) { }
    }
};

window.updateSinglePlcPortConfig = function (cellId, portId, address, symbolicName, funcText) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    const data = cell.getData() || {};
    data.plcPorts = data.plcPorts || {};

    const addr = String(address || "").trim();
    const func = String(funcText || "").trim();
    data.plcPorts[portId] = { address: addr, symbolicName: String(symbolicName || "").trim(), functionText: func };
    cell.setData(data);

    // [映射引擎] 依靠定义处提供的 Path 来更新 SVG，支持多位置同名同步 (如 AIW16 一次性刷两个引脚)
    // ★ 2026-10-28 修复：地址丝印路径要同时认 addrPath（单数，DI/DQ 用）和 addrPaths（复数，AI/AQ 用）。
    //   旧实现只判 addrPaths ⇒ DI/DQ 走 else 分支，把地址误写到端口标签(port.attrs.text.text)
    //   而非 addrText 丝印，图上 I0.4 永不更新（"地址改了图不变"的根因）。
    const config = SYMBOL_DEFS[data.symbolType]?.plcConfig;
    if (config && config.channels) {
        const ch = config.channels.find(c => c.portId === portId);
        if (ch) {
            const paths = ch.addrPaths || (ch.addrPath ? [ch.addrPath] : []);
            if (paths.length) {
                paths.forEach(p => cell.setAttrByPath(p, addr));
            } else {
                try { cell.portProp(portId, 'attrs/text/text', addr !== "" ? addr : portId); } catch (e) { }
            }
            const fpaths = ch.funcPaths || (ch.funcPath ? [ch.funcPath] : []);
            if (fpaths.length) {
                fpaths.forEach(p => cell.setAttrByPath(p, func));
            }
        }
    }

    if (typeof scheduleJunctionUpdate === 'function') scheduleJunctionUpdate();
    return true;
};

// B. 扫描全图生成分配列表 (Assignment List)
// ★ 透明器件：导线经过它们只是换向/续接，不是现场设备。拓扑反查必须穿透它们，
//   否则 PLC 输出点的「关联设备」会停留在拐角/中断点上（旧版只做单跳，就有这个问题）。
const PLC_TRANSPARENT_TYPES = ["Corner", "TNode", "Terminal", "Wire_Jumper", "InterruptionPoint"];

window.scanAllPlcChannelsOnGraph = function () {
    if (!graph) return "[]";
    const channels = [];
    const edges = graph.getEdges();

    const labelOf = (cell) => {
        if (!cell) return "?";
        const a = cell.getAttrs ? cell.getAttrs() : cell.attrs;
        return (a && a.label && a.label.text) || (cell.getData() || {}).label
            || (cell.getData() || {}).symbolType || cell.id;
    };

    graph.getNodes().forEach(node => {
        const data = node.getData() || {};
        const config = SYMBOL_DEFS[data.symbolType]?.plcConfig;

        if (!config || config.isPlc === false || !config.channels) return;

        // 分散式点位的模块位号：data.label（构建器按通道写入，如 -A1/11.1）
        //   → bmkTag 丝印（老图只写了它）→ Distributed_IO 兜底。
        //   注：AI/AQ 符号用 tagA2/tagA3 做 titlePath，没有 bmkTag，只能靠 data.label。
        let nodeLabel = data.label || node.getAttrByPath("label/text") || "PLC";
        if (config.isDistributed) {
            nodeLabel = data.label
                || (node.getAttrByPath("bmkTag/text") || "").replace(/\n/g, "")
                || "Distributed_IO";
        }

        config.channels.forEach(ch => {
            // ── 地址真源（优先级从高到低）───────────────────────
            //   1) data.plcPorts：PLC 管理器里保存过的确认值
            //   2) data.attributes["地址"]：属性面板维护的结构化地址
            //      （符号默认丝印可能与它不同步——DI 的 addrPath 只认复数形 addrPaths，
            //       且演示工程里 4 个 DI 点丝印都停留在默认值 I0.4，
            //       而导线号 I0.0~I0.3 与 attributes 一致，以 attributes 为准）
            //   3) addrPath / addrPaths 指向的可见丝印文本
            //   4) 符号定义里的 defaultAddr
            let currentAddr = ch.defaultAddr;
            const attrPaths = ch.addrPaths || (ch.addrPath ? [ch.addrPath] : []);
            if (attrPaths.length > 0) {
                const val = node.getAttrByPath(attrPaths[0]);
                if (val !== undefined && val !== null && val !== "") currentAddr = val;
            }
            const attrAddr = data.attributes && (data.attributes["地址"] || data.attributes["Address"]);
            if (attrAddr) currentAddr = attrAddr;

            // ── 智能拓扑反查：从本通道端口出发，穿透明器件找真实现场设备 ──
            // 端口命中：精确相等，或 portId 包含实际端口号（容忍 AIW16+ 实际接在 4 端口）。
            // p 为空时不能命中——includes("") 会命中所有通道。
            const portHit = (p) => !!p && (p === ch.portId || (ch.portId || "").indexOf(p) >= 0);
            const startIds = [];
            edges.forEach(e => {
                const s = e.getSource(), t = e.getTarget();
                if (s && s.cell === node.id && portHit(s.port)) startIds.push(e.getTargetCellId());
                else if (t && t.cell === node.id && portHit(t.port)) startIds.push(e.getSourceCellId());
            });

            const targets = [];
            const visited = new Set([node.id]);
            const queue = startIds.filter(id => id && !visited.has(id));
            queue.forEach(id => visited.add(id));
            while (queue.length > 0) {
                const cid = queue.shift();
                const cell = graph.getCellById(cid);
                if (!cell || !cell.isNode || !cell.isNode()) continue;
                const st = ((cell.getData() || {}).symbolType) || "";
                if (PLC_TRANSPARENT_TYPES.indexOf(st) < 0) {
                    // PLC 点接到 PLC 点不算现场设备（留给 C# 侧告警）
                    if (st.indexOf("PLC") !== 0) targets.push(cid);
                    continue;
                }
                edges.forEach(e => {
                    const a = e.getSourceCellId(), b = e.getTargetCellId();
                    const nxt = a === cid ? b : (b === cid ? a : null);
                    if (nxt && !visited.has(nxt)) { visited.add(nxt); queue.push(nxt); }
                });
            }

            let connectedTarget = "悬空", connectedCellId = "", connectedType = "", extraTargets = 0;
            if (targets.length > 0) {
                const tc = graph.getCellById(targets[0]);
                connectedTarget = labelOf(tc);
                connectedCellId = targets[0];
                connectedType = ((tc.getData() || {}).symbolType) || "";
                extraTargets = targets.length - 1;   // 一个通道带多个负载：交给 C# 侧告警
            }

            const saved = (data.plcPorts && data.plcPorts[ch.portId]) || {};
            const attrFunc = data.attributes && (data.attributes["功能"] || data.attributes["Function"]);
            channels.push({
                CellId: node.id,
                PortId: ch.portId,
                ModuleName: nodeLabel,
                Type: ch.type,
                Address: saved.address || currentAddr,
                SymbolicAddress: saved.symbolicName || (connectedTarget !== "悬空"
                    ? String(connectedTarget).replace(/[^a-zA-Z0-9_]/g, "_") : ""),
                FunctionText: saved.functionText || attrFunc || (connectedTarget !== "悬空"
                    ? connectedTarget + " 控制回路" : ""),
                DataType: saved.dataType || ch.defaultDataType || "BOOL",
                ConnectedTarget: connectedTarget,
                ConnectedCellId: connectedCellId,
                ConnectedSymbolType: connectedType,
                ExtraTargets: extraTargets,
            });
        });
    });

    channels.sort((a, b) => String(a.Address).localeCompare(String(b.Address)));
    return JSON.stringify(channels);
};

// C. 批量回写更新（响应对话框确认）
// ================= 新增：批量更新单一模块的所有通道 (响应右侧面板下拉框批量操作) =================
window.updateAllPlcPortsConfig = function (cellId, portsJsonStr) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    let ports;
    try { ports = typeof portsJsonStr === "string" ? JSON.parse(portsJsonStr) : portsJsonStr; }
    catch (e) { return false; }

    const data = cell.getData() || {};
    data.plcPorts = data.plcPorts || {};
    const config = SYMBOL_DEFS[data.symbolType]?.plcConfig;

    // 遍历右侧面板传来的所有通道，逐一覆盖并刷新文字渲染
    ports.forEach(p => {
        const portId = p.PortId || p.portId;
        const addr = String(p.Address || p.address || "").trim();
        const sym = String(p.SymbolicName || p.symbolicName || "").trim();
        const func = String(p.FunctionText || p.functionText || "").trim();

        data.plcPorts[portId] = { address: addr, symbolicName: sym, functionText: func };

        if (config && config.channels) {
            const ch = config.channels.find(c => c.portId === portId);
            if (ch) {
                if (ch.addrPaths) {
                    ch.addrPaths.forEach(path => cell.setAttrByPath(path, addr));
                } else {
                    try { cell.portProp(portId, 'attrs/text/text', addr !== "" ? addr : portId); } catch (e) { }
                }
                if (ch.funcPaths) {
                    ch.funcPaths.forEach(path => cell.setAttrByPath(path, func));
                }
            }
        }
    });

    cell.setData(data);
    if (typeof scheduleJunctionUpdate === 'function') scheduleJunctionUpdate();
    return true;
};


// ================= 支持批量应用 PLC 分配列表 =================
window.applyPlcAssignmentList = function (configJsonStr) {
    if (!graph) return;

    let list;
    try {
        // 1. 安全解析：处理可能出现的转义或双重字符串化
        list = typeof configJsonStr === "string" ? JSON.parse(configJsonStr) : configJsonStr;
        if (typeof list === "string") {
            list = JSON.parse(list); // 如果解开依然是字符串，再解一次
        }
    } catch (e) {
        console.error("[PLC] 解析分配列表 JSON 失败:", e);
        return;
    }

    if (!Array.isArray(list)) {
        console.error("[PLC] 数据格式错误，期望一个数组！");
        return;
    }

    const nodeChannelsMap = new Map();

    // 2. 遍历 C# 传回的表格数据，防御性兼容大小写
    list.forEach(item => {
        // ★ 核心修复：无论是 PascalCase 还是 camelCase 全部接盘兼容
        const cellId = item.CellId || item.cellId;
        const portId = item.PortId || item.portId;

        // 如果数据连归属的模块 ID 都没有，直接丢弃
        if (!cellId || !portId) return;

        const address = item.Address || item.address || "";
        const symbolic = item.SymbolicAddress || item.symbolicAddress || item.SymbolicName || item.symbolicName || "";
        const funcText = item.FunctionText || item.functionText || "";
        const dataType = item.DataType || item.dataType || "BOOL";

        // 安全初始化内部对象
        if (!nodeChannelsMap.has(cellId)) {
            nodeChannelsMap.set(cellId, {});
        }

        nodeChannelsMap.get(cellId)[portId] = {
            address: address,
            symbolicName: symbolic,
            functionText: funcText,
            dataType: dataType
        };
    });

    let successCount = 0;

    // 3. 遍历整理好的映射表，回写图面渲染
    nodeChannelsMap.forEach((channelsData, cellId) => {
        const node = graph.getCellById(cellId);

        if (node && node.isNode()) {
            const data = node.getData() || {};
            data.plcPorts = data.plcPorts || {};

            // 找到该模块在 SYMBOL_DEFS 中的统一定义
            const config = SYMBOL_DEFS[data.symbolType]?.plcConfig;

            for (const [portId, cfg] of Object.entries(channelsData)) {
                // 合并持久化数据
                data.plcPorts[portId] = { ...data.plcPorts[portId], ...cfg };

                // 执行 SVG 文字刷新
                if (config && config.channels) {
                    const ch = config.channels.find(c => c.portId === portId);
                    if (ch) {
                        // 刷新地址 (例如 I0.0, AIW16)
                        if (ch.addrPaths) {
                            ch.addrPaths.forEach(p => node.setAttrByPath(p, cfg.address));
                        } else {
                            try { node.portProp(portId, 'attrs/text/text', cfg.address !== "" ? cfg.address : portId); } catch (e) { }
                        }

                        // 刷新工艺功能描述文本
                        if (ch.funcPaths) {
                            ch.funcPaths.forEach(p => node.setAttrByPath(p, cfg.functionText));
                        }
                    }
                }
            }
            node.setData(data);
            successCount++;
        }
    });

    console.log(`[PLC 管理] 分配列表成功同步！共刷新了 ${successCount} 个 PLC 模块。`);

    // 如果存在自动排版/连线微调，触发它
    if (typeof scheduleJunctionUpdate === 'function') scheduleJunctionUpdate();
};