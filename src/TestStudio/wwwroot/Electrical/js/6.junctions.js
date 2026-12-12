// Electrical - Junctions & Wire Numbers
// 1. T 型汇合点自动计算
// 2. junction-dot 管理
// 3. 导线编号
// 4. 悬空垃圾线清理

// 正交连线接线点(T型汇合自动打点)
let junctionTimer = null;
function scheduleJunctionUpdate() {
    clearTimeout(junctionTimer);
    junctionTimer = setTimeout(updateJunctions, 80);
}
function updateJunctions() {
    graph
        .getNodes()
        .filter(n => n.shape === "junction-dot")
        .forEach(n => graph.removeNode(n));
    const pointCount = new Map();
    graph.getEdges().forEach(edge => {
        [edge.getSourcePoint(), edge.getTargetPoint()].forEach(p => {
            const key = `${Math.round(p.x)}_${Math.round(p.y)}`;
            pointCount.set(key, (pointCount.get(key) || 0) + 1);
        });
    });
    pointCount.forEach((count, key) => {
        if (count >= 3) {
            const [x, y] = key.split("_").map(Number);
            graph.addNode({
                shape: "junction-dot",
                x: x - 4,
                y: y - 4,
                width: 8,
                height: 8,
                zIndex: 1000,
                attrs: { body: { fill: "#38BDF8", stroke: "none", rx: 4, ry: 4 } },
            });
        }
    });
}



graph.on("edge:connected", scheduleJunctionUpdate);

graph.on("edge:removed", scheduleJunctionUpdate);

graph.on("node:moved", scheduleJunctionUpdate);


// 导线网络变化后重算电位配色（L1/L2/L3/L/N/PE）
// 用防抖合并事件：批量加载 / 批量删除整图时只跑一次全图传播。

let potentialTimer = null;
function schedulePotentialUpdate() {
    clearTimeout(potentialTimer);
    potentialTimer = setTimeout(() => {
        if (typeof window.applyPotentialColors === "function") {
            window.applyPotentialColors(true);
        }
    }, 120);
}
window.schedulePotentialUpdate = schedulePotentialUpdate;

graph.on("edge:added", schedulePotentialUpdate);
graph.on("edge:removed", schedulePotentialUpdate);
graph.on("edge:connected", schedulePotentialUpdate);

// 保证新添加的元件、导线永远处于图框之上！
graph.on('node:added', ({ node }) => {
    const data = (node.getData && node.getData()) || node.data || {};

    if (data.isFrame) {
        node.setZIndex(window.CAD_LAYERS.FRAME);
        // 让图框沉底到 DOM 最前端（最底层）
        node.toBack();
        return;
    }
    if (node.shape === 'junction-dot') {
        node.setZIndex(window.CAD_LAYERS.JUNCTION);
        return;
    }
    // ★ 关键修复：背景层（底板/导轨/线槽/柜门）永远沉底，
    //   绝不能被强制提到 COMPONENTS 层去遮挡导轨上的器件。
    if (typeof isBackgroundSymbol === "function" && isBackgroundSymbol(node)) {
        node.setZIndex(window.CAD_LAYERS.BACKGROUND);
        return;
    }
    if (data.isDimension) {
        node.setZIndex(window.CAD_LAYERS.ANNOTATION);
        return;
    }

    // 加载图纸期间：尊重序列化数据里保存的层级，不重新分配
    if (window._suppressLayerAutoAssign) {
        if (typeof node.getZIndex() !== 'number') {
            node.setZIndex(window.CAD_LAYERS.COMPONENTS);
        }
        return;
    }

    // 正常放置：新元件浮在最上层
    node.setZIndex(typeof window.nextComponentZIndex === 'function'
        ? window.nextComponentZIndex()
        : window.CAD_LAYERS.COMPONENTS);
});

graph.on('edge:added', ({ edge }) => {
    edge.setZIndex(window.CAD_LAYERS.WIRES);
});


window.removeDanglingEdges = function () {
    const dangling = graph.getEdges().filter(e => {
        const sourceCell = e.getSourceCell();
        const targetCell = e.getTargetCell();

        // 如果一端连接了中断点，属于合法的悬空引出线，绝不删除！
        const isInterruptionWire = sourceCell?.data?.symbolType === "InterruptionPoint" || targetCell?.data?.symbolType === "InterruptionPoint";

        if (isInterruptionWire) return false;

        // 两端均无有效连接的废弃垃圾线才清理
        return !e.getSourceCellId() || !e.getTargetCellId();
    });
    graph.removeCells(dangling);
    return dangling.length;
};



// 工业标准：线号 (Wire Number) 智能排版生成器
// mode: 'center' (居中压线) | 'offset' (偏置不压线：水平在线上侧，垂直在线右侧)
// posRatio: 沿线相对位置 (0.2 靠起点, 0.5 居中, 0.8 靠终点)

function createWireLabelConfig(wireNumber, mode = "center", posRatio = 0.5, isVertical = false, customPos = null) {
    // 1. 计算相对导线的偏移量 (dx, dy)
    let offsetX = 0;
    let offsetY = 0;

    if (mode === "offset") {
        if (isVertical) {
            // 垂直导线：摆在导线正右侧 8px 处
            offsetX = 16;
            offsetY = 0;
        } else {
            // 水平导线：摆在导线正上方 8px 处
            offsetX = 0;
            offsetY = -12;
        }
    }

    // ★ 若该导线曾被用户手动拖动过线号，则优先沿用拖动后的位置，
    //   避免重绘/重算时线号"跳回原处"（需求：导线标签允许拖动）
    const position = (customPos && typeof customPos === "object")
        ? JSON.parse(JSON.stringify(customPos))
        : {
            distance: posRatio, // 沿线距离：0.2, 0.5, 0.8
            offset: { x: offsetX, y: offsetY }
        };

    return [
        {
            position: position,
            attrs: {
                // ★ 移除外边框：只留深色底（压线模式遮导线），不再描边
                body: {
                    fill: mode === "center" ? "#0A0E1A" : "transparent",
                    stroke: "none",
                    strokeWidth: 0,
                    rx: 2, ry: 2,
                    refWidth: "100%", refHeight: "100%",
                    refX: -3, refY: -2,
                    refWidth2: 6, refHeight2: 4
                },
                label: {
                    text: wireNumber,
                    fill: "#FACC15",
                    fontSize: 3.5,
                    fontFamily: "Arial, sans-serif",
                    fontWeight: "bold",
                    textAnchor: "middle",
                    textVerticalAnchor: "middle"
                }
            }
        }
    ];
}

// 默认生成线号时沿用当前偏置规则
// ★ Round 12（用户需求）：导线标签默认不压线 —— 水平导线标签在导线上方，
//   垂直导线标签在导线右侧。isVertical 在成线时还未知，由
//   window.autoPositionWireLabel(edge) 在 edge:connected / edge:added 后
//   按真实几何补正 offset（用户手动拖动过的标签不覆盖，见 getEdgeLabelPos）。
function wireLabel(wireNumber, customPos) {
    return createWireLabelConfig(wireNumber, "offset", 0.5, false, customPos);
}

// 按导线真实几何补正线号标签的偏置方向（水平→上侧，垂直→右侧）
window.autoPositionWireLabel = function (edge) {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return false;
    // 用户手动拖动过的标签沿用拖动位置，不自动补正
    if (getEdgeLabelPos(edge)) return false;
    const labels = edge.getLabels ? edge.getLabels() : [];
    if (!labels.length) return false;
    const lb = labels[0];
    if (!lb || !lb.attrs || !lb.attrs.label || !lb.position || typeof lb.position !== "object") return false;
    // 显式指定过"压线"排版的（labelMode=center）保持压线
    if ((edge.getData() || {}).labelMode === "center") return false;

    const src = edge.getSourcePoint ? edge.getSourcePoint() : null;
    const tgt = edge.getTargetPoint ? edge.getTargetPoint() : null;
    if (!src || !tgt) return false;
    const isVertical = Math.abs(tgt.y - src.y) > Math.abs(tgt.x - src.x);
    const off = (lb.position.offset && typeof lb.position.offset === "object")
        ? Object.assign({}, lb.position.offset)
        : {};
    if (isVertical) { off.x = 16; off.y = 0; }   // 垂直：正右侧
    else { off.x = 0; off.y = -12; }             // 水平：正上方
    try {
        edge.setLabels([Object.assign({}, lb, {
            position: Object.assign({}, lb.position, { offset: off, auto: true })
        })]);
        return true;
    } catch (e) { return false; }
};

// 读取该导线被拖动后保存的线号位置
function getEdgeLabelPos(edge) {
    const d = (edge && edge.getData && edge.getData()) || {};
    return d.labelPos || null;
}

// 统一的"应用线号"入口：自动沿用已保存的拖动位置
function applyWireLabel(edge, wireNumber) {
    if (!edge || !edge.isEdge || !edge.isEdge()) return;
    edge.setLabels(wireLabel(wireNumber, getEdgeLabelPos(edge)));
}
window.applyWireLabel = applyWireLabel;
window.getEdgeLabelPos = getEdgeLabelPos;

// ★ 删除导线线号标签（用户需求：线号标签可以删除）
//   清除线号文本、线号数据，并把标签置空 —— 导线本体保留，仅去掉线号标注。
window.removeWireLabel = function (edge) {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return false;
    const data = Object.assign({}, edge.getData() || {});
    delete data.wireNumber;
    delete data.labelPos;
    edge.setData(data);
    edge.setLabels([]);
    return true;
};

// 记录用户拖动后的线号位置（X6 拖动会把 position 写回 label 模型）
//   ★ auto:true 是「按几何自动补正」产生的 position（见 autoPositionWireLabel），
//     不是用户手动拖动 —— 不能落成 labelPos，否则重开图纸/导线转向后
//     标签不再跟随导线方向（水平上/垂直右）补正。
//   ★ __suppressLabelPosPersist：主题适配改写标签配色期间也跳过持久化。
graph.on('edge:change:labels', ({ edge }) => {
    if (!edge || !edge.isEdge || !edge.isEdge()) return;
    if (window.__suppressLabelPosPersist === true) return;
    const labels = edge.getLabels ? edge.getLabels() : [];
    const pos = labels && labels[0] && labels[0].position;
    if (!pos || typeof pos !== 'object') return;
    if (pos.auto === true) return;
    const d = edge.getData() || {};
    try {
        d.labelPos = JSON.parse(JSON.stringify(pos));
    } catch (e) {
        d.labelPos = pos;
    }
    edge.setData(d);
});

// ★ 导线标签选中高亮边框（用户需求1：选中导线时给线号标签加高亮边框）
//   实现要点：
//   1) 边框挂在 label attrs.body 上（基线 stroke:"none"/strokeWidth:0），选中时切金色
//      描边；取消选中恢复 none。deep-copy 后整体 setLabels，position（含用户拖动过的
//      位置）原样保留。
//   2) 状态登记表 wireLabelHighlighted：edge:selected/unselected 维护；
//      edge:change:labels 兜底重放 —— 任何重设标签的路径（线号重排 / 拖动标签 /
//      主题适配改写配色 / 复制导线）都会把描边抹掉，此刻按登记表补回，幂等
//      （描边已是目标值则直接返回，不会递归触发 change:labels）。
//   3) 主题适配协同：adaptEdgeLabelColorsToTheme 的基准色快照（__themeBaseLabelColors）
//      绝不能捕获高亮描边 —— 否则"取消选中后再切主题"会把边框当基准色恢复成常驻。
//      因此高亮应用时同步把快照里 body/stroke 基准钉回 "none"；若高亮期间发生主题
//      改写（setLabels），change:labels 重放会把金色描边抢回来，高亮不丢。
const WIRE_LABEL_HL = { stroke: "#FACC15", strokeWidth: 0.6 };
const wireLabelHighlighted = new Set();

window.applyWireLabelHighlight = function (edge, selected) {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return false;
    if (selected) wireLabelHighlighted.add(edge); else wireLabelHighlighted.delete(edge);
    const labels = edge.getLabels ? edge.getLabels() : [];
    if (!labels.length) return false;
    const lb0 = labels[0];
    if (!lb0 || !lb0.attrs || !lb0.attrs.body) return false;
    const body = lb0.attrs.body;
    const wantStroke = selected ? WIRE_LABEL_HL.stroke : "none";
    const wantW = selected ? WIRE_LABEL_HL.strokeWidth : 0;
    if (body.stroke === wantStroke && body.strokeWidth === wantW) return true;   // 幂等
    const next = JSON.parse(JSON.stringify(labels));
    const nb = next[0].attrs.body;
    nb.stroke = wantStroke;
    nb.strokeWidth = wantW;
    // 主题基准快照防污染（见上方要点3）
    if (edge.__themeBaseLabelColors && edge.__themeBaseLabelColors[0]) {
        edge.__themeBaseLabelColors[0]["body/stroke"] = "none";
    }
    try { edge.setLabels(next); } catch (e) { return false; }
    return true;
};

// 兜底重放：标签被任何路径重设后，按登记表补回/移除高亮
graph.on("edge:change:labels", ({ edge }) => {
    try { window.applyWireLabelHighlight(edge, wireLabelHighlighted.has(edge)); } catch (e) { /* 忽略 */ }
});

// 兜底清扫：选区被 silent 清理（blank:mousedown → sel.clean()）时 edge:unselected
// 可能不触发，点空白/清画布时按真实选区状态复核一遍（幂等）。
window.sweepWireLabelHighlight = function () {
    let sel = [];
    try {
        const s = graph.getPlugin && graph.getPlugin("selection");
        sel = (s && typeof s.getSelectedCells === "function") ? s.getSelectedCells() : [];
    } catch (e) { /* 忽略 */ }
    Array.from(wireLabelHighlighted).forEach((edge) => {
        try {
            if (graph.getCellById && graph.getCellById(edge.id) !== edge) {
                wireLabelHighlighted.delete(edge);           // 已不在图上
            } else if (sel.indexOf(edge) < 0) {
                window.applyWireLabelHighlight(edge, false);
            }
        } catch (e) { /* 忽略 */ }
    });
};

// ★ 成线 / 载入后按真实几何补正线号标签偏置（水平在上、垂直在右）
//   延后一拍：等 X6 把 router 跑完、源/目标点落定再读几何。
function scheduleWireLabelAutoPosition(edge) {
    setTimeout(() => {
        try {
            if (graph.getCellById && graph.getCellById(edge.id) !== edge) return;  // 已被删除
            window.autoPositionWireLabel(edge);
        } catch (err) { /* 忽略 */ }
    }, 0);
}
graph.on("edge:connected", ({ edge }) => scheduleWireLabelAutoPosition(edge));
graph.on("edge:added", ({ edge }) => {
    if (edge && edge.isEdge && edge.isEdge()) scheduleWireLabelAutoPosition(edge);
});


// ============ 供 WPF 调用的修改线号排版与位置的通用接口 ============
// edgeId: 导线 ID
// wireNumber: 线号文本 (如 A104)
// mode: "center" (压线) | "offset" (不压线)
// posRatio: 0.2 (起点) | 0.5 (居中) | 0.8 (终点)
window.updateEdgeWireNumberLayout = function (edgeId, wireNumber, mode = "center", posRatio = 0.5) {
    const edge = graph.getCellById(edgeId);
    if (!edge || !edge.isEdge()) return;

    // 判断该导线在空间上主要是垂直走线还是水平走线
    const sourcePt = edge.getSourcePoint();
    const targetPt = edge.getTargetPoint();
    const isVertical = Math.abs(targetPt.y - sourcePt.y) > Math.abs(targetPt.x - sourcePt.x);

    // 记录数据（用户显式指定排版 → 清除此前手动拖动的位置）
    const data = edge.getData() || {};
    data.wireNumber = wireNumber;
    data.labelMode = mode;
    data.labelPosRatio = Number(posRatio);
    data.labelPos = null;
    edge.setData(data);

    // 重新应用排版配置
    edge.setLabels(createWireLabelConfig(wireNumber, mode, Number(posRatio), isVertical));
    console.log(`[线号排版] 导线 ${edgeId} 线号 ${wireNumber} 已更新为 mode: ${mode}, pos: ${posRatio}`);
};



// ============ 工业标准：动态线号生成引擎 (大小写全兼容稳健版) ============
window.WIRE_NUMBER_RULE = {
    prefix: "A",
    startNumber: 101,
    digits: 3,
    step: 1,
    counter: 100
};

// 1. 接收规则配置 (同时兼容 Prefix / prefix, StartNumber / startNumber)
window.setWireNumberRule = function (cfg) {
    if (!cfg) return;
    try {
        // 如果传进来的是字符串，先解析
        const data = typeof cfg === "string" ? JSON.parse(cfg) : cfg;

        // ★ 核心修复：彻底兼容大小写！
        const p = data.prefix !== undefined ? data.prefix : data.Prefix;
        const s = data.startNumber !== undefined ? data.startNumber : data.StartNumber;
        const d = data.digits !== undefined ? data.digits : data.Digits;
        const st = data.step !== undefined ? data.step : data.Step;

        if (p !== undefined) window.WIRE_NUMBER_RULE.prefix = String(p);
        if (d !== undefined) window.WIRE_NUMBER_RULE.digits = Number(d) || 3;
        if (st !== undefined) window.WIRE_NUMBER_RULE.step = Number(st) || 1;

        if (s !== undefined) {
            window.WIRE_NUMBER_RULE.startNumber = Number(s);
            // 计数器初始化为起点减去步长，确保第一次 next 时刚好是起始值
            window.WIRE_NUMBER_RULE.counter = Number(s) - window.WIRE_NUMBER_RULE.step;
        }
    } catch (e) {
        console.error("解析线号规则失败:", e, cfg);
    }
};

// 2. ★ 统一全局的 nextWireNumber，废除一切历史硬编码计数器！
window.nextWireNumber = function () {
    const r = window.WIRE_NUMBER_RULE;
    r.counter += r.step;

    // 智能补零对齐位数
    let numStr = String(r.counter);
    while (numStr.length < r.digits) {
        numStr = "0" + numStr;
    }

    return `${r.prefix}${numStr}`;
};

/**
 * ★ 2026-10-25 供「跨图纸粘贴」使用：按「当前页已占用线号 ∪ 全局计数器」取大者 +step。
 *   为什么不直接改 nextWireNumber：线号重排（renumberAllWires）依赖纯计数器从
 *   startNumber 重新起算，改了一起坏。粘贴是唯一"凭空造新线号"的入口，单独用它。
 */
window.nextWireNumberForCurrentPage = function () {
    const r = window.WIRE_NUMBER_RULE;
    let maxSeen = r.startNumber - r.step;
    try {
        (graph.getEdges() || []).forEach(e => {
            const w = String((e.getData && e.getData() || {}).wireNumber || "");
            const m = w.match(new RegExp("^" + r.prefix + "(\\d+)$"));
            if (m) maxSeen = Math.max(maxSeen, parseInt(m[1], 10));
        });
    } catch (e) { /* 图未就绪时退回纯计数器 */ }
    const next = Math.max(maxSeen, r.counter) + r.step;
    r.counter = next;

    let numStr = String(next);
    while (numStr.length < r.digits) {
        numStr = "0" + numStr;
    }
    return `${r.prefix}${numStr}`;
};


// 3. 一键对全图所有导线按当前规则“重新智能编号” (EPLAN Wire Renumbering)
window.renumberAllWires = function () {
    const edges = graph.getEdges();
    if (!edges || edges.length === 0) return 0;

    // 计数器复位回起点 - 1
    window.WIRE_NUMBER_RULE.counter = window.WIRE_NUMBER_RULE.startNumber - window.WIRE_NUMBER_RULE.step;

    // 按照从上到下、从左到右的空间几何顺序给导线排序
    edges.sort((a, b) => {
        const aPt = a.getSourcePoint();
        const bPt = b.getSourcePoint();
        if (Math.abs(aPt.y - bPt.y) > 20) {
            return aPt.y - bPt.y; // Y 轴从上到下
        }
        return aPt.x - bPt.x;     // X 轴从左到右
    });

    // 重新派发线号并刷新图面 Label
    edges.forEach(edge => {
        const newNumber = nextWireNumber();
        const data = edge.getData() || {};
        data.wireNumber = newNumber;
        edge.setData(data);

        // 获取该导线当前的排版模式
        const mode = data.labelMode || "center";
        const posRatio = data.labelPosRatio !== undefined ? data.labelPosRatio : 0.5;
        const sourcePt = edge.getSourcePoint();
        const targetPt = edge.getTargetPoint();
        const isVertical = Math.abs(targetPt.y - sourcePt.y) > Math.abs(targetPt.x - sourcePt.x);

        edge.setLabels(createWireLabelConfig(newNumber, mode, posRatio, isVertical));
    });

    console.log(`[线号重排] 已为全图 ${edges.length} 条导线重新编号`);
    return edges.length;
};


// =========================================================================
// 核心自动化：全图导线自动生成并放置连接定义点 (EPLAN 放置定义点)
// =========================================================================
window.autoPlaceConnectionDefinitionPoints = function () {
    if (!graph) return 0;

    // 1. 先清理画布上已有的旧连接定义点，防止重复叠加
    const oldPoints = graph.getNodes().filter(n => n.data?.symbolType === "Connection_Def_Point");
    graph.removeCells(oldPoints);

    // 2. 获取全图所有的电气导线 (排除尺寸标注线和跳线)
    const edges = graph.getEdges().filter(e => !e.data?.isDimension && !e.data?.isTerminalJumper);
    if (edges.length === 0) return 0;

    let placedCount = 0;

    edges.forEach(edge => {
        const wireNumber = edge.getData()?.wireNumber || "L1";

        // 获取该导线在空间上的几何中点
        const sourcePt = edge.getSourcePoint();
        const targetPt = edge.getTargetPoint();
        const midX = Math.round((sourcePt.x + targetPt.x) / 20) * 10;
        const midY = Math.round((sourcePt.y + targetPt.y) / 20) * 10;

        // 3. 在导线中点自动放置一个标准的连接定义点图元 (45° 红色斜切线)
        const def = SYMBOL_DEFS.Connection_Def_Point;
        const attrs = def ? def.attrs(def.color) : {};
        if (attrs.connLabel) attrs.connLabel.text = wireNumber;

        graph.addNode({
            shape: "electrical-symbol",
            x: midX - 10, // 居中对齐到导线上
            y: midY - 10,
            width: 20,
            height: 20,
            zIndex: 45, // 浮在导线上方
            data: {
                symbolType: "Connection_Def_Point",
                label: wireNumber,
                associatedEdgeId: edge.id
            },
            attrs: attrs,
            markup: def.markup,
            ports: []
        });

        placedCount++;
    });

    console.log(`[自动放置定义点] 成功在 ${placedCount} 根导线上自动生成连接定义点！`);
    postToHost({ type: "statusNotice", message: `已自动放置 ${placedCount} 个连接定义点！` });

    return placedCount;
};



// =========================================================================
// 触点映像与双向交叉引用计算引擎 (Contact Image Engine)
// =========================================================================

// 1. 扫描并自动生成全图接触器/继电器的触点映像
window.updateAllContactImages = function () {
    if (!graph) return;

    // 清理已有的旧触点映像辅助图元 (data.isContactImage)
    const oldImages = graph.getNodes().filter(n => n.data?.isContactImage);
    graph.removeCells(oldImages);

    // 找出全图所有线圈 (主功能)
    const coilNodes = graph.getNodes().filter(n => {
        const st = n.data?.symbolType || "";
        return st === "KM_Contactor_Coil" || st === "KA_Relay_Coil" || st === "Contactor";
    });

    // 找出全图所有分散触点 (辅助功能: 主触头、常开NO、常闭NC)
    const contactNodes = graph.getNodes().filter(n => {
        const st = n.data?.symbolType || "";
        return st === "KM_Contact_NO" || st === "KM_Contact_NC" ||
            st === "KM_Contactor_Main" || st === "KA_Contact_NO" || st === "KA_Contact_NC";
    });

    coilNodes.forEach(coilNode => {
        const coilLabel = (coilNode.data?.label || coilNode.getAttrByPath("label/text") || "KM1").replace(/^-/, "");
        const coilPos = coilNode.getPosition();

        // 寻找归属于该线圈的所有触点 (位号相同，如都叫 KM1)
        const matchedContacts = contactNodes.filter(c => {
            const cLabel = (c.data?.label || c.getAttrByPath("label/text") || "").replace(/^-/, "");
            return cLabel === coilLabel;
        });

        if (matchedContacts.length === 0) return;

        // ★ 核心算法：提取每个触点的端子号、类型与所处的 EPLAN 路径列号
        const contactRows = [];
        matchedContacts.forEach(cnt => {
            const cntPos = cnt.getPosition();
            const pathNo = window.getEplanPathNumber ? window.getEplanPathNumber(cntPos.x) : Math.floor(cntPos.x / 100);
            const pageNo = cnt.data?.pageIndex || 1; // 所在页码
            const refStr = `/ ${pageNo}.${pathNo}`;  // 交叉引用语法: / 1.7 或 / 6.2

            const st = cnt.data?.symbolType || "";
            const isMain = st.includes("Main");
            const isNC = st.includes("NC");

            // 读取端子编号
            let pinL = "13", pinR = "14";
            if (isMain) { pinL = "1"; pinR = "2"; }
            else if (isNC) { pinL = "21"; pinR = "22"; }

            contactRows.push({
                isMain: isMain,
                isNC: isNC,
                pinL: pinL,
                pinR: pinR,
                refText: refStr
            });

            // ★ 反向标注：把触点身上的参考文字自动刷新为线圈的位置！
            const coilPathNo = window.getEplanPathNumber ? window.getEplanPathNumber(coilPos.x) : Math.floor(coilPos.x / 100);
            cnt.setAttrByPath("spec/text", `/ 1.${coilPathNo}`);
        });

        // 2. ★ 在线圈左侧 (x - 65, y) 动态生成 100% 还原截图的“触点映像”图元！
        renderContactImageVisual(coilNode, contactRows);
    });

    console.log(`[触点映像] 交叉关联参考计算完成，已更新 ${coilNodes.length} 台线圈的映像表！`);
};

// 2. 渲染截图同款的触点映像视觉列表 (主触头弧、常开触头、端子号、草绿色跨页码)
function renderContactImageVisual(coilNode, contactRows) {
    const pos = coilNode.getPosition();
    const rowH = 14; // 每行高度 14px
    const totalH = Math.max(30, contactRows.length * rowH + 10);
    const imgWidth = 70;

    // 放置在线圈左侧偏左 75px 位置
    const imgX = Math.round(pos.x - imgWidth - 10);
    const imgY = Math.round(pos.y);

    const markup = [];
    const attrs = {};

    contactRows.forEach((row, i) => {
        const y = i * rowH + 8;
        const prefix = `r${i}_`;

        // 1. 左侧端子号 (如 1, 3, 13)
        markup.push({ tagName: "text", selector: `${prefix}pinL` });
        attrs[`${prefix}pinL`] = {
            text: row.pinL, x: 12, y: y + 3,
            fill: "#0F172A", fontSize: 7, textAnchor: "end", fontFamily: "Arial"
        };

        // 2. 中间触头符号 (主触头带半圆弧，辅助带斜刀)
        if (row.isMain) {
            // 主触头带圆弧标志 (完全复刻截图第 1、2 行)
            markup.push({ tagName: "path", selector: `${prefix}arc` });
            markup.push({ tagName: "line", selector: `${prefix}blade` });
            attrs[`${prefix}arc`] = { d: `M 14 ${y - 3} A 2.5 2.5 0 0 1 14 ${y + 3} Z`, fill: "none", stroke: "#2563EB", strokeWidth: 1.2 };
            attrs[`${prefix}blade`] = { x1: 15, y1: y + 3, x2: 24, y2: y - 2, stroke: "#2563EB", strokeWidth: 1.2 };
        } else {
            // 常开/常闭辅助触头 (复刻截图第 3 行)
            markup.push({ tagName: "line", selector: `${prefix}blade` });
            attrs[`${prefix}blade`] = { x1: 15, y1: y + 3, x2: 24, y2: y - 2, stroke: "#2563EB", strokeWidth: 1.2 };
        }

        // 3. 右侧端子号 (如 2, 4, 14)
        markup.push({ tagName: "text", selector: `${prefix}pinR` });
        attrs[`${prefix}pinR`] = {
            text: row.pinR, x: 28, y: y + 3,
            fill: "#0F172A", fontSize: 7, textAnchor: "start", fontFamily: "Arial"
        };

        // 4. ★★★ 草绿色跨页交叉引用 (如 / 1.7, / 6.2，完全复刻截图) ★★★
        markup.push({ tagName: "text", selector: `${prefix}ref` });
        attrs[`${prefix}ref`] = {
            text: row.refText, x: 42, y: y + 3,
            fill: "#65A30D", fontSize: 7.5, fontWeight: "bold", fontFamily: "Courier New", textAnchor: "start"
        };
    });

    // 生成触点映像节点 (置底穿透，不干涉正常画线)
    graph.addNode({
        shape: "electrical-symbol",
        x: imgX,
        y: imgY,
        width: imgWidth,
        height: totalH,
        zIndex: 5,
        data: { isContactImage: true, associatedCoilId: coilNode.id },
        markup: markup,
        attrs: attrs,
        ports: []
    });
}

// 当元器件移动时，毫秒级重新计算并刷新触点映像
graph.on('node:moved', () => {
    if (window._contactImageTimer) clearTimeout(window._contactImageTimer);
    window._contactImageTimer = setTimeout(() => {
        window.updateAllContactImages();
    }, 80);
});

// 加载图纸完成后自动构建一次触点映像
graph.on('render:done', () => {
    window.updateAllContactImages();
});


window.graph = graph;
