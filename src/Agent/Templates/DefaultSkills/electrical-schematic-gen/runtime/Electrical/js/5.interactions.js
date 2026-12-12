// Electrical - Interactions

//  页面加载时：检测并恢复刷新前暂存的图纸 
(function restoreCanvasState() {
    try {
        const cached = sessionStorage.getItem("_electrical_canvas_cache_");
        if (cached) {
            const data = JSON.parse(cached);
            graph.fromJSON(data);
            console.log("[系统] 已自动恢复刷新前的图纸数据");
            // 走线模式归一：恢复的图纸里保存的 router 是上一会话的状态，
            // 必须以当前全局走线模式为准（否则"正交模式下拖动元件导线倾斜"）。
            if (typeof window.applyWireRoutingToAll === "function") {
                try { window.applyWireRoutingToAll(); } catch (e) { /* 忽略 */ }
            }
            // 重新计算 T 型汇合点
            if (typeof scheduleJunctionUpdate === "function") {
                scheduleJunctionUpdate();
            }
        }
    } catch (err) {
        console.error("恢复画布状态失败:", err);
    }
})();

//  页面刷新/关闭前：自动保存画布到 sessionStorage 
window.addEventListener("beforeunload", () => {
    try {
        const json = graph.toJSON();
        // 过滤掉临时的汇合点与待放置幽灵
        json.cells = json.cells.filter(c => c.shape !== "junction-dot" && !(c.data && c.data.__ghost) && !(c.data && c.data.__previewEdge));
        sessionStorage.setItem("_electrical_canvas_cache_", JSON.stringify(json));
    } catch (err) {
        console.error("暂存画布数据失败:", err);
    }
});

window.addEventListener("keydown", e => {
    if (e.key === "F5" || (e.ctrlKey && e.key === "r")) {
        e.preventDefault(); // 阻止浏览器原生刷新行为
        console.log("已屏蔽原生刷新快捷键");
    }
});

// Backspace 拦截！
window.addEventListener(
    "keydown",
    function (e) {
        if (e.key === "Backspace") {
            const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
            // 只有在 HTML 自带的 input / textarea 内才允许退格文字
            if (activeTag === "input" || activeTag === "textarea") {
                return;
            }
            // 画布空白处按退格：强制拦截，不触发后退，不删除任何东西！
            e.preventDefault();
            e.stopPropagation();
            e.stopImmediatePropagation();
            return false;
        }
    },
    true,
);

//  拖放创建 
const container = document.getElementById("container");
container.addEventListener("dragover", e => {
    e.preventDefault();
    e.dataTransfer.dropEffect = "copy";
});

container.addEventListener("drop", e => {
    e.preventDefault();
    const nodeType = e.dataTransfer.getData("text");
    if (!nodeType) return;
    const p = graph.clientToLocal(e.clientX, e.clientY);
    createComponentAt(nodeType, p.x, p.y);
});

//  选中删除
window.lastSelectedCell = null;


//点击元件选中，前端与wpf交互
//  ★ 抽成具名函数 window.emitCellSelection(cell)：这样「设备导航树双击定位」等
//    程序化选中路径也能复用同一套上报口径（端子/PLC/普通元件/导线/图框分流），
//    右侧属性面板不会因为来源不同而拿到不一样的数据。
//
//  ★★ 2026-11-14 用户报障「属性对话框里坐标全是 0,0，点确定元件就跑到原点」：
//     根因是 `notifyWpfNodeUpdated()` 自己手搓了一份"精简版" nodeSelected 载荷 ——
//     **没有 posX / posY**，宿主 `HandleNodeSelected` 读不到就当 0 存进
//     SelectedComponentInfo，弹窗显示 0,0，点「确定」无条件 setComponentPosition ⇒ 元件被搬走。
//     拖动 / 缩放 / 改属性都会走 notifyWpfNodeUpdated，所以这个坑是常态触发。
//  ⇒ 位置与线样式（弹窗「显示」Tab 的三个输入框）**只能有一个取值口径**，就是这里。
//     任何新增的 nodeSelected 发送点都拼 `...canvasGeomOf(cell)`，不许再手搓 width/posX。
function canvasGeomOf(cell) {
    const size = (cell && typeof cell.getSize === "function") ? (cell.getSize() || {}) : {};
    const pos = (cell && typeof cell.getPosition === "function") ? (cell.getPosition() || {}) : {};
    const num = (v) => { const n = Number(v); return isFinite(n) ? n : null; };
    return {
        width: num(size.width) || 0,
        height: num(size.height) || 0,
        posX: Math.round((num(pos.x) || 0) * 100) / 100,
        posY: Math.round((num(pos.y) || 0) * 100) / 100,
        lineWidth: (() => { try { return num(cell.getAttrByPath("body/strokeWidth")); } catch (e) { return null; } })(),
        lineColor: (() => { try { const v = cell.getAttrByPath("body/stroke"); return v ? String(v) : null; } catch (e) { return null; } })(),
    };
}
window.canvasGeomOf = canvasGeomOf;

// ★★ 2026-11-14 用户需求：属性弹窗要有「PLC 插头号」编辑项 —— **只有 PLC IO 才显示**。
//   插头号 = `pinText` 丝印（如 `-X10:6`），与「连接点代号（端口标签 = PLC 地址，如 I0.0）」
//   是两回事（铁律 134）。判定不写死四个符号类型：**符号定义里声明了 pinText 图元**就算有，
//   这样以后新增带插头号的符号自动获得编辑入口，不用回来改这里。
function plcPlugInfo(cell) {
    try {
        const data = (cell && cell.getData && cell.getData()) || {};
        const def = (window.SYMBOL_DEFS || {})[data.symbolType];
        const hasPin = !!(def && (def.markup || []).some((m) => m && m.selector === "pinText"));
        if (!hasPin) return { isPlcIo: false, plugNumber: "", plugNumber2: "" };
        // ★★ 模拟量（AI/AQ）有两个端口 ⇒ **两个插头号不同**（-X10:4 / -X10:5）；
        //    数字量只有一个。属性弹窗据此决定显不显示第二个输入框。
        const hasPin2 = (def.markup || []).some((m) => m && m.selector === "pinText2");
        const v1 = cell.getAttrByPath("pinText/text");
        const v2 = hasPin2 ? cell.getAttrByPath("pinText2/text") : null;
        return {
            isPlcIo: true,
            plugNumber: v1 == null ? "" : String(v1),
            plugNumber2: v2 == null ? "" : String(v2),
        };
    } catch (e) {
        return { isPlcIo: false, plugNumber: "", plugNumber2: "" };
    }
}
window.plcPlugInfo = plcPlugInfo;

// 插头号写法归一（与 normalizeDistributedIoLayout 同一口径）：
//   "X10 6" / "X10:6" / "-X10 6" → "-X10:6"；纯数字/字母无前缀时补 "-"。
function normalizePlugNumber(v) {
    let s = String(v == null ? "" : v).trim();
    if (!s) return "";
    const m = s.match(/^(\S+?)[\s:]+(\S+)$/);
    if (m) {
        const head = m[1].charAt(0) === "-" ? m[1] : "-" + m[1];
        return head + ":" + m[2];
    }
    return s.charAt(0) === "-" ? s : "-" + s;
}

// 属性弹窗「PLC 插头号」的保存通道：只写 pinText / pinText2 丝印（不碰端口标签/通道地址）。
//   value2 仅模拟量（AI/AQ）传：同一通道两个端子的插头号不同（-X10:4 / -X10:5），
//   而连接点代号两端子相同（AIW16 / AIW16）—— 见 2.symboldef.js 版面注释。
window.setPlcPlugNumber = function (cellId, value, value2) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到图元 " + cellId };
    if (!plcPlugInfo(cell).isPlcIo) return { ok: false, message: "该元件没有 PLC 插头号" };
    const want = normalizePlugNumber(value);
    const cur = String(cell.getAttrByPath("pinText/text") || "");
    if (cur !== want) cell.setAttrByPath("pinText/text", want);   // cell:change:* → dirty 自动置位
    // 第二个插头号：没传（undefined/null）就完全不碰 —— 数字量元件没有这个字段，
    // 传空串是"用户清空了它"，照写（与第一个同语义）。
    let want2 = null;
    if (value2 !== undefined && value2 !== null) {
        want2 = normalizePlugNumber(value2);
        const cur2 = String(cell.getAttrByPath("pinText2/text") || "");
        if (cur2 !== want2) cell.setAttrByPath("pinText2/text", want2);
    }
    return { ok: true, value: want, value2: want2 };
};

window.emitCellSelection = function (cell) {
    if (!cell) return;
    window.lastSelectedCell = cell;

    // 分支 1：图框与标题栏选中
    if (cell.isNode && cell.isNode() && cell.data?.isFrame) {
        const attrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
        postToHost({
            type: "sheetFrameSelected",
            id: cell.id,
            titleBlock: {
                company: attrs.tCompany?.text || "",
                design: attrs.valDesign?.text || "",
                check: attrs.valCheck?.text || "",
                audit: attrs.valAudit?.text || "",
                mainTitle: attrs.valMainTitle?.text || "",
                subTitle: attrs.valSubTitle?.text || "",
                docNo: attrs.valDocNo?.text || "",
                projNo: attrs.valProjNo?.text || "",
                date: attrs.valDate?.text || ""
            }
        });
        return; // 拦截返回
    }

    // 分支 2：节点（Node）处理
    if (cell.isNode && cell.isNode() && cell.shape === "electrical-symbol") {
        const data = cell.getData() || {};
        const st = (data.symbolType || "").toLowerCase();
        const labelText = data.label || cell.getAttrByPath("label/text") || "";

        // 严格判断是否为接线端子
        const isTerminal = st.includes("terminal") ||
            data.symbolType === "Terminal" ||
            labelText.toUpperCase().startsWith("XT");

        // 分支 2-A：端子通道
        if (isTerminal) {
            let stripName = data.strip || "XT1";
            let termNum = data.number || "1";
            let funcText = data.functionText || "";
            let partNumber = data.partNumber || "";

            // 智能反查 "XT1:12" 这种形式
            if ((!data.strip || !data.number) && labelText.includes(":")) {
                const parts = labelText.split(":");
                stripName = parts[0].trim();
                termNum = parts[1].trim();
            }

            postToHost({
                type: "terminalSelected",
                id: cell.id,
                symbolType: data.symbolType || "Terminal",
                label: labelText,
                strip: stripName,
                number: termNum,
                functionText: funcText,
                partNumber: partNumber,
                direction: data.direction || "vertical",
                // 电位类型（L1/L2/L3/L/N/PE）—— 供电位下拉框回显
                potential: (typeof normalizePotential === "function")
                    ? (normalizePotential(data.potential) === "NONE" ? "" : normalizePotential(data.potential))
                    : (data.potential || ""),
                attributes: data.attributes || {}
            });
            return; 
        }

        //  核心分流：所有具有 plcConfig 的图元走向统一独立通道 
        const symbolDef = SYMBOL_DEFS[data.symbolType] || {};
        const plcConfig = symbolDef.plcConfig;

        if (plcConfig && plcConfig.isPlc !== false && plcConfig.channels) {
            const portList = [];
            const savedPorts = data.plcPorts || {};

            let moduleName = data.label || cell.getAttrByPath("label/text") || "PLC";
            if (plcConfig.isDistributed) {
                moduleName = (cell.getAttrByPath("bmkTag/text") || "").replace(/\n/g, "") || "Distributed_IO";
            }

            plcConfig.channels.forEach(ch => {
                const saved = savedPorts[ch.portId] || {};

                // 兜底获取当前图面上实际的文字显示，避免在没保存过的时候显示错乱
                let currentAddr = ch.defaultAddr;
                if (ch.addrPaths && ch.addrPaths.length > 0) {
                    const val = cell.getAttrByPath(ch.addrPaths[0]);
                    if (val !== undefined && val !== null) currentAddr = val;
                } else {
                    try {
                        const p = cell.getPort(ch.portId);
                        if (p && p.attrs && p.attrs.text && p.attrs.text.text) currentAddr = p.attrs.text.text;
                    } catch (e) { }
                }

                portList.push({
                    portId: ch.portId,
                    address: saved.address || currentAddr,
                    symbolicName: saved.symbolicName || "",
                    functionText: saved.functionText || "",
                    x: 0, y: 0
                });
            });

            // 此时向 WPF 推送的 portList 数量必定等于 channels 的长度，百分百满勤！
            postToHost({
                type: "plcModuleSelected",
                id: cell.id,
                moduleName: moduleName,
                symbolType: data.symbolType,
                attributes: data.attributes || {},
                ports: portList
            });
            return;
        }

        // 分支 2-C：普通元器件选中通道 (QF, KM, PLC 等)
        const geom = canvasGeomOf(cell);
        const size = { width: geom.width, height: geom.height };
        const attrs = (typeof cell.getAttrs === "function" ? cell.getAttrs() : cell.attrs) || {};
        const customLayouts = data.textLayouts || {};

        const labelX = customLayouts.label?.x ?? attrs.label?.x ?? (size.width / 2);
        const labelY = customLayouts.label?.y ?? attrs.label?.y ?? (size.height / 2);
        const labelFontSize = customLayouts.label?.fontSize ?? attrs.label?.fontSize ?? 11;

        const specX = customLayouts.spec?.x ?? attrs.spec?.x ?? (size.width / 2);
        const specY = customLayouts.spec?.y ?? attrs.spec?.y ?? (size.height / 2 + 15);
        const specFontSize = customLayouts.spec?.fontSize ?? attrs.spec?.fontSize ?? 9;

        // ★ 「显示」Tab 真实图形属性：位号/规格文字颜色 + 图元旋转角度
        const labelColor = customLayouts.label?.color ?? attrs.label?.fill ?? "";
        const specColor = customLayouts.spec?.color ?? attrs.spec?.fill ?? "";
        const rotation = (typeof cell.getAngle === "function" ? cell.getAngle() : 0) || 0;

        const portsList = [];
        if (typeof cell.getPorts === 'function') {
            cell.getPorts().forEach(p => {
                const args = p.args || {};
                const textAttrs = p.attrs?.text || {};
                portsList.push({
                    id: p.id,
                    name: textAttrs.text !== undefined ? textAttrs.text : p.id,
                    x: Math.round(args.x !== undefined ? args.x : 0),
                    y: Math.round(args.y !== undefined ? args.y : 0),
                    offsetX: Number(textAttrs.dx) || 0,
                    offsetY: Number(textAttrs.dy) || 0,
                    // ★ 端口组名 / 是否格兰头（电缆进线口）——供属性面板区分显示
                    group: p.group || "",
                    isGland: String(p.group || "") === "sys_gland",
                });
            });
        }

        postToHost({
            type: "nodeSelected",
            id: cell.id,
            symbolType: data.symbolType || null,
            // ★ 系统符号（Sys_*）→ 属性面板可显示「格兰头（电缆进线口）」工具区
            sheetKind: window.CURRENT_SHEET_KIND || "schematic",
            isSystemSymbol: window.__symbolKindOf(data.symbolType) === "system",
            label: getNodeLabelText(cell),
            // ★★ 尺寸 + 坐标 + 线宽/线色：唯一口径（漏 posX 就会把元件搬到 0,0）
            ...canvasGeomOf(cell),
            // ★ PLC 插头号（只有 pinText 图元的符号才有；弹窗据此决定是否显示该字段）
            ...plcPlugInfo(cell),
            // 控制箱（系统符号）：箱型 + 各侧格兰头数量 —— 供全局「控制箱」Tab 回显
            cabinetType: data.cabinetType || "",
            glands: (typeof window.getGlandCounts === "function") ? window.getGlandCounts(cell.id) : null,
            attributes: data.attributes || {},
            textLayout: {
                labelX: Number(labelX) || 0,
                labelY: Number(labelY) || 0,
                labelFontSize: Number(labelFontSize) || 11,
                labelColor: labelColor || "",
                specX: Number(specX) || 0,
                specY: Number(specY) || 0,
                specFontSize: Number(specFontSize) || 9,
                specColor: specColor || "",
                rotation: Number(rotation) || 0
            },
            ports: portsList
        });
        return;
    }

    // 分支 3：导线选中通道
    if (cell.isEdge && cell.isEdge()) {
        const data = cell.getData() || {};
        postToHost({
            type: "edgeSelected",
            id: cell.id,
            wireNumber: data.wireNumber || "",
            labelMode: data.labelMode || "center",
            labelPosRatio: data.labelPosRatio !== undefined ? data.labelPosRatio : 0.5
        });
        return;
    }
};

graph.on("cell:click", ({ cell }) => {
    try { window.emitCellSelection(cell); } catch (e) { /* 单次上报异常不影响画布 */ }
});


graph.on("blank:click", () => {
    window.lastSelectedCell = null;
    postToHost({ type: "nodeSelected" });
});


window.addEventListener("keydown", e => {
    if (e.key === "Delete") {
        if (!document.hasFocus()) return;
        const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
        if (activeTag === "input" || activeTag === "textarea") return;
        window.deleteSelectedCells();
        e.preventDefault();
    }
});

//  批量删除选中的所有元件与导线 
window.deleteSelectedCells = function () {
    // 1. 在 3.x 中通过插件实例获取选中内容，同时兼容 1.x/2.x 的历史 API
    const selection = graph.getPlugin("selection");
    let cells = [];

    if (selection && typeof selection.getSelectedCells === "function") {
        cells = selection.getSelectedCells();
    } else if (typeof graph.getSelectedCells === "function") {
        cells = graph.getSelectedCells();
    }

    // 容错：如果没触发多选框选，但点击选中了单个图元
    if ((!cells || cells.length === 0) && window.lastSelectedCell) {
        cells = [window.lastSelectedCell];
    }

    if (!cells || cells.length === 0) return;

    // 2. 收集所有选中节点关联的边（防止删了元件留下悬空的断线）
    const cellsToRemove = new Set(cells);
    cells.forEach(cell => {
        if (cell.isNode && cell.isNode()) {
            const connectedEdges = graph.getConnectedEdges(cell);
            connectedEdges.forEach(edge => cellsToRemove.add(edge));
        }
    });

    // 3. 执行批量删除
    graph.removeCells(Array.from(cellsToRemove));

    // 4. 清理选中状态 (3.x 同样需要通过 selection 实例清理)
    window.lastSelectedCell = null;
    if (selection && typeof selection.cleanSelection === "function") {
        selection.cleanSelection();
    } else if (typeof graph.cleanSelection === "function") {
        graph.cleanSelection();
    }

    // 5. 重新计算接线汇合点
    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }

    // 6. 通知 WPF 属性面板清空
    postToHost({ type: "nodeSelected", id: null });
    console.log(`[删除] 已批量清除 ${cellsToRemove.size} 个图元`);
};

document.getElementById("container").addEventListener("mousedown", () => window.focus());


// ★ 需求：允许手动调整导线走向
//
// 历史行为：鼠标滑过导线就弹出一个"红底白叉"的删除按钮（X6 button-remove）。
// 该按钮既是刺眼的错误感标记，又会和"拖拽调整走线"抢鼠标 —— 已彻底移除。
// 删除导线改用 Delete 键 / Ribbon「删除」按钮（CAD 通用习惯）。
//
// 新的交互（仅对**选中**的导线生效，不打扰浏览）：
//   · 拖动线段中间的方块  → 平移该段（自动插入拐点）—— X6 segments 工具
//   · 拖动已有点上的圆点  → 移动该拐点            —— X6 vertices 工具
//   · Alt + 单击线段      → 在该处插入一个拐点
//   · Alt + 单击拐点      → 删除该拐点
//   · 双击导线            → 仍然生成 T 型汇合节点（保持原有功能）

window.WIRE_ROUTING = { mode: "manhattan" };

// ══════════════════════════════════════════════════════════════════════
// 【走线手柄配置】—— 选中导线时出现的两个调节手柄，所有可调参数都在这里
//
//  · 拐点圆点（vertices）：导线每个已有拐点上一个小圆点，拖动它改变走向；
//  · 线段方块（segments）：每条线段中点一个圆角胶囊，拖动它把该段整体平移
//    （拖动时自动插入拐点，松手后该段脱离正交路由，走你拉的形状）。
//
//  怎么调（★ 调的是**运行中**的这份文件，不是 src 下的源码）：
//    …\src\TestStudio\bin\Debug\net10.0-windows10.0.19041.0\wwwroot\Electrical\js\5.interactions.js
//    （TestStudio 跑起来后读的是 bin 下的 wwwroot；改完 src 下的那份要再拷过来。）
//
//  怎么不重启就生效（三选一，按顺手程度排）：
//    ① 在画布上按 Ctrl+Shift+R（硬刷新）—— 绕过 WebView2 资源缓存重新拉全部
//       前端文件，图纸由宿主自动恢复（NavigationCompleted 里重推当前 Tab）；
//    ② 按 F12 打开 DevTools（宿主已开 AreDevToolsEnabled），勾上 Network 面板的
//       "Disable cache"，之后每次 Ctrl+R 都是最新的；
//    ③ F12 → Console 里执行 window.hardReloadFrontend() —— 带时间戳整页重导航，
//       缓存键必变，100% 拉到新文件（本文件末尾定义）。
//
//  可调参数速查：
//    vertices.args.attrs.r            拐点圆点半径（px，视觉直径 ≈ 2r + 描边）
//    vertices.args.attrs.fill         圆点填充色
//    vertices.args.attrs.stroke       圆点描边色（当前工程蓝 #38BDF8）
//    vertices.args.attrs.stroke-width 描边粗细
//    vertices.args.snapRadius         拖动手柄时的网格吸附半径（0 = 不吸附）
//    segments.args.attrs.width/height 线段胶囊的宽/高（px）
//    segments.args.attrs.rx/ry        胶囊圆角（≈ height/2 时是跑道形）
//    segments.args.attrs.x/y          胶囊中心偏移（保持 -width/2, -height/2 即居中）
//    segments.args.snapRadius         同上
//  嫌手柄变小后难点：可给线段方块加一圈"透明命中区"，见 canvas.css
//  「导线手动走向」节的注释配方（取消一行注释即用）。
//  注意：手柄视觉尺寸会随画布缩放同比放大（缩到 200% 就 ×2），觉得大时也可以
//  先用 Ctrl+滚轮把画布缩回 100% 看看是不是缩放造成的。
// ══════════════════════════════════════════════════════════════════════
const WIRE_VERTEX_TOOL = {
    name: "vertices",
    args: {
        snapRadius: 5,
        // 增删拐点统一交给 Alt+单击处理，避免与"双击生成 T 节点"互相抢夺事件
        addable: false,
        removable: false,
        stopPropagation: true,
        attrs: { r: 0.5, fill: "#0A0E1A", stroke: "#38BDF8", "stroke-width": 0.5, cursor: "move" },
    },
};

const WIRE_SEGMENT_TOOL = {
    name: "segments",
    args: {
        snapRadius: 5,
        stopPropagation: true,
        attrs: {
            width: 4, height: 1, x: -2, y: -0.5, rx: 0.2, ry: 0.2,
            fill: "#0A0E1A", stroke: "#38BDF8", "stroke-width": 0.5, cursor: "move",
        },
    },
};

// 尺寸标注线不允许改走向，避免破坏测量绑定
function isRoutingEnabled(edge) {
    return !!edge && edge.isEdge && edge.isEdge() && !(edge.getData && edge.getData()?.isDimension);
}

// 该边是否由"全局走线模式"统一管理（正交 / 自由折线）。
//   ★ 手画的直线 / 矩形 / 圆等几何图元必须排除：它们是"直线就是直线"，
//     强行套 manhattan 会把斜线掰成直角（`data.isGeometricPrimitive` 标记，见 6.junctions.js）。
function isRouterManagedEdge(edge) {
    if (!isRoutingEnabled(edge)) return false;
    const d = (edge.getData && edge.getData()) || {};
    if (d.isGeometricPrimitive) return false;
    return true;
}


// ★ 手工走线接管（修 bug：导线"拖不动 / 一拖就围成一个大矩形"）
//
//   早期现象：导线默认正交(manhattan)路由，用户拖动拐点后路由每次重算都按
//         90° 直角 + padding(15) 重新绕线，把用户拖到的位置再"折"回去。
//   实证（本工程 bundle 验证）：包装后的 manhattan 对
//         [source, ...vertices, target] **逐对 A\***，本就正交穿过用户拖到的每个
//         显式拐点 —— "折回去"的问题不存在；把边切成 normal 自由折线反而把
//         折点链拉成斜线段（用户报障："移动后导线不是直角"且多出杂拐点）。
//   现行做法：用户动了拐点只打 manualRouting 标记（语义 = "有显式拐点的存盘
//         资产"，载入归一时豁免整表重排），**路由恒保持 manhattan + rounded**；
//         碰到历史 normal 边（旧会话 / 旧存档）在此自愈回正交。
//   复位：全局切"正交/自由"时统一清掉标记（整图重排语义）；
//         单根导线可用 clearEdgeVertices() / 右键"恢复自动走线"回到全局模式。

let __applyingManualRouting = false;

function markEdgeManualRouting(edge) {
    if (__applyingManualRouting) return;
    // ★ Round 12：拐点显式化写入的 vertices 不触发"手工走线接管" ——
    //   接管会把导线切成 normal 自由折线并冻结自动重排；显式拐点应留在
    //   manhattan 上（逐段 A* 穿过拐点），保留受控的自动重排。
    if (__materializingBendVertices) return;
    if (!isRoutingEnabled(edge)) return;
    const d = edge.getData() || {};
    const routerName = edge.getRouter ? ((edge.getRouter() || {}).name) : "";
    const connectorName = edge.getConnector ? ((edge.getConnector() || {}).name) : "";
    // 目标形态跟随全局走线模式（当前锁定正交 = manhattan + rounded；
    //   normal 模式 = 自由折线）。**接管不再改路由形态去迁就拖动**：
    //   manhattan 逐对 A* 穿过显式拐点，拖动本就受控；历史 normal 边在
    //   正交模式下于此自愈回 manhattan+rounded（旧存档"移动后变斜线"根因）。
    const freeMode = !!(window.WIRE_ROUTING && window.WIRE_ROUTING.mode === "normal");
    const wantRouter = freeMode ? "normal" : "manhattan";
    const wantConnector = freeMode ? "normal" : "rounded";
    // 已接管且路由/连接器都已是目标形态 → 幂等返回，别重复写模型
    if (d.manualRouting && routerName === wantRouter && connectorName === wantConnector) return;
    __applyingManualRouting = true;
    try {
        if (!d.manualRouting) edge.setData(Object.assign({}, d, { manualRouting: true }));
        if (routerName !== wantRouter) {
            edge.setRouter(freeMode ? { name: "normal" } : window.manhattanWireRouter());
        }
        if (connectorName !== wantConnector && typeof edge.setConnector === "function") {
            edge.setConnector(freeMode
                ? { name: "normal" }
                : { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } });
        }
    } catch (err) {
        console.warn("手工走线接管失败:", err);
    } finally {
        __applyingManualRouting = false;
    }
}

// 按当前全局走线模式给单根导线套路由（复位用）
function applyGlobalRouterTo(edge) {
    if (!isRouterManagedEdge(edge)) return;
    if (window.WIRE_ROUTING.mode === "normal") {
        edge.setRouter({ name: "normal" });
        if (typeof edge.setConnector === "function") edge.setConnector({ name: "normal" });
    } else {
        edge.setRouter(window.manhattanWireRouter());
        // 圆角连接器只对正交折点有意义；自由折线用尖角
        if (typeof edge.setConnector === "function") edge.setConnector({ name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } });
    }
}


// ★★ 把"全局走线模式"重新套用到全图（复位每一根导线的"手工走线接管"）
//
//   用户报障："正交模式打开，拖动元件，导线倾斜！"
//   根因：图纸里保存的 `router` / `connector` / `data.manualRouting` 是**上一次会话**的
//         状态（可能因为当时拖过拐点、或双击插 T 节点、或是更早版本存下来的 normal 直线），
//         而全局模式开关的状态是"正交"。载入后两者不一致 →
//         一拖元件，被标了 manualRouting 的导线就按 normal 直线重排，看起来就是斜的。
//   做法：以**全局模式**为准重新归一（拐点保留：正交路由会正交地穿过拐点，
//         既不丢用户手工意图，也不会出现斜线段）。
//   ★ 只在"载入 / 切模式"这种整图语义的动作里调用；单根导线的手工接管在会话内依然有效。
//   ★ 两个调用场景语义不同，用 options.preserveLocked 区分（见下方 JSDoc）。

/**
 * 把"全局走线模式"重新套用到全图。
 *
 * @param {{preserveLocked?: boolean}} [options]
 *   preserveLocked=true —— **载入工程**语义：工程文件里带着「显式拐点 + manualRouting」
 *   的导线属于**存盘资产**：**显式拐点原样保留、不参与整表重排**（避免小台阶 / 共线），
 *   但 router / connector 仍归一到全局模式（B2：自愈历史 normal 边，详见下方）。
 *   省略（默认 false）—— **用户主动切换走线模式**语义：整图重排，手工接管一并复位。
 *
 *   为什么要分这两种语义：
 *   载入时如果无差别归一，正交路由器会为**每一个**元件让出净空
 *   （`__eplanSafeRouter` 实测 CLR=6 / 出体余量 M=10），相邻元件的短连接
 *   因此被折出十几像素的小台阶；多根导线的小台阶落在同一段直线上 →
 *   视觉上就是"两根导线叠着画"（用户报障的"导线共线"）。
 *   锁定走线直接穿过声明拐点，路径可预期、可回归，不会出现这种重排。
 *
 *   反向约束（不能误伤既有修复）：旧版本存下来的、**没有拐点**的
 *   `router: normal` 直线仍然照旧归一 —— 那才是"正交模式下拖元件导线倾斜"的根因。
 *
 *   ★ 全面审计修复（B2）：preserveLocked 分支从"整根跳过"改为"**保留显式拐点、
 *   只把 router/connector 归一到全局模式**"。旧行为下，带 manualRouting 标记的
 *   历史 normal 边载入后 router 仍是 normal（探针实测 w1 载入不变），一拖就斜、
 *   永不正交。manhattan 逐对 A* 穿过同一组显式拐点，归一只换路由器不改拐点，
 *   不会产生无拐点归一那种小台阶 / 共线重排 —— 正交约束是项目铁规，不能让
 *   任何一条受管导线以 normal 形态活到画布上。
 */

// 该边的 router/connector 是否已匹配全局走线模式（幂等判断，避免反复写模型）
function routerMatchesGlobalMode(edge, m) {
    const r = edge.getRouter ? ((edge.getRouter() || {}).name) : "";
    const c = edge.getConnector ? ((edge.getConnector() || {}).name) : "";
    return m === "normal" ? (r === "normal" && c === "normal") : (r === "manhattan" && c === "rounded");
}

window.applyWireRoutingToAll = function (options) {
    const preserveLocked = !!(options && options.preserveLocked);
    const m = window.WIRE_ROUTING.mode === "normal" ? "normal" : "manhattan";
    let n = 0, kept = 0, healed = 0;
    graph.getEdges().forEach((edge) => {
        if (!isRouterManagedEdge(edge)) return;
        const d = edge.getData() || {};
        const hasVerts = !!(edge.getVertices && (edge.getVertices() || []).length);
        if (preserveLocked && d.manualRouting === true && hasVerts) {
            // ★ B2：锁定走线保留显式拐点，但 router/connector 必须归一到全局模式
            //   （自愈旧会话 / 旧存档里残留下来的 normal 形态；已匹配则不写模型）
            if (!routerMatchesGlobalMode(edge, m)) { applyGlobalRouterTo(edge); healed += 1; }
            kept += 1;
            return;
        }
        // 全局模式切换 = 整图重排，手工走线标记随之失效并交还给全局模式
        if (d.manualRouting) {
            __applyingManualRouting = true;
            try { edge.setData(Object.assign({}, d, { manualRouting: false })); }
            finally { __applyingManualRouting = false; }
        }
        applyGlobalRouterTo(edge);
        n += 1;
    });
    window.__wireRoutingLastStats = { normalized: n, keptLocked: kept, healedLocked: healed, preserveLocked: preserveLocked };
    return n;
};

// 拖顶点 / 拖线段 → 接管路由（这是"导线能不能自由拖动"的关键钩子）
graph.on("edge:change:vertices", ({ edge }) => markEdgeManualRouting(edge));

// ★★ Round 12：把路由器自动绕出来的"折"落成显式拐点（拐点 = 拐点，不是隐式弯折）
//
//   用户需求：「不在依赖导线自己的弯折，不可控。导线改变方向强制使用：T节点，拐点。」
//   两端点不同轴时，manhattan / __eplanSafeRouter 必然产生折线段 —— 旧行为这些折
//   只存在于路由器的内部计算里：用户看不到、选不中、拖不动，元件一移又换成另一个折。
//   现在：交互成线后立即把路由结果里的中间点写回 edge 的 vertices：
//     · 折变成**可见、可拖动、可删除**的拐点（选中导线出现拐点手柄；Alt+单击删除）；
//     · x6 的 manhattan 按 [source, ...vertices, target] 逐段 A*，会正交地穿过这些
//       拐点 —— 元件拖动后仍按同一组拐点重排，既受控又不失去自动重排能力；
//     · 写入时用 __materializingBendVertices 抑制 markEdgeManualRouting 的
//       "手工走线接管"（那条路径会把导线切成 normal 自由折线并冻结重排）。
//
//   范围仅限**交互连线**（edge:connected）。自动连线 / AI 生成 / 阵列放置都以同轴
//   端口为对象，不会触发折线。
let __materializingBendVertices = false;

window.__computeWireRoutePoints = function (edge) {
    try {
        const view = graph.findViewByCell(edge);
        const fn = (typeof X6 !== "undefined" && X6.routerRegistry && typeof X6.routerRegistry.get === "function")
            ? X6.routerRegistry.get("manhattan") : null;
        if (typeof fn !== "function" || !view) return null;
        const pts = [edge.getSourcePoint(), edge.getTargetPoint()];
        const route = fn.call(view, pts, window.manhattanWireArgs(), view);
        return Array.isArray(route) ? route : null;
    } catch (e) { return null; }
};

// ═══════════════════════════════════════════════════════════════════════
// ★★★ 导线走线 4 大铁律 —— 运行时强制（2026-10-17 用户明确要求）
//
//   1) 移动元件后，两端端口在水平、垂直方向**都不对齐** ⇒ 该导线**自动删除**
//   2) 导线只允许水平/垂直 —— 不允许有任何折点（位置完全由两端端口决定）
//   3) 导线只通过端口自动连接（见 1.graph.js: allowNode/allowEdge=false，
//      悬空端仅中断点跨页信号）
//   4) 改变走向只能靠 T 节点 / 拐角 / 条线 / 十字接头 / 连接分线器
//      ⇒ 导线本身一旦出现折点即判违规（第 2 条兜底清除）
//
//   ★★ 适用范围（2026-10-18 范围修正，用户反馈"系统电缆图里端口无法对齐、
//      导线必须弯折"）：4 大铁律**只对电气原理图（schematic）强制**。
//      系统电缆连接图（system）的连线语义是"电缆拓扑"——两端是示意图符号
//      （Sys_*），端口天然不对齐，电缆**必须允许正交弯折**（manhattan 路由
//      + 显式拐点，拐点手柄可拖动调走向）；此时仅保留底线：不悬空 + 不走斜线。
//      布局图（graphic）不连导线，随原理图口径。
//      三处强制点（1.graph.js validateConnection / 本文件 applyWireIronRules /
//      7.bridge.js AI 落图）**共用下面这一个判据**，禁止各处各写一遍条件（会漂移）。
//
//   开关：window.WIRE_IRON_RULES = false 可整体退回旧行为（排查/兼容用）。
// ═══════════════════════════════════════════════════════════════════════
window.WIRE_IRON_RULES = (window.WIRE_IRON_RULES !== false);
window.WIRE_IRON_ALIGN_TOL = 0.75;   // 端口"对齐"判定的容差（图纸单位）

// 对齐类铁律（①不对齐即删 / ②同轴必须直线无拐点 / 连接闸门）是否当前生效。
//   system 图纸 = 系统电缆连接图：电缆允许正交弯折，对齐类铁律整体豁免。
window.wireIronApplies = function () {
    return window.WIRE_IRON_RULES !== false && window.CURRENT_SHEET_KIND !== "system";
};

function wireIronPortPos(cellId, portId) {
    try {
        const cell = graph.getCellById(cellId);
        if (!cell || !cell.getPort || !portId) return null;
        const port = cell.getPort(portId);
        if (!port) return null;
        if (typeof window.getPortWorldInfo === "function") {
            const info = window.getPortWorldInfo(cell, port);
            if (info && typeof info.x === "number") return { x: info.x, y: info.y };
        }
        const p = cell.getPosition(), a = port.args || {};
        return { x: p.x + (a.x || 0), y: p.y + (a.y || 0) };
    } catch (e) { return null; }
}

window.applyWireIronRules = function (reason) {
    if (!window.WIRE_IRON_RULES || !window.graph) return { removed: 0, straightened: 0 };
    const tol = window.WIRE_IRON_ALIGN_TOL;
    // ★ 系统电缆连接图：对齐类铁律（①删不对齐线 / ②清拐点）整体豁免 ——
    //   电缆两端天然不对齐、必须正交弯折；悬空检查（下方）仍然适用。
    const alignIron = window.CURRENT_SHEET_KIND !== "system";
    let removed = 0, straightened = 0;
    let edges = [];
    try { edges = graph.getEdges().slice(); } catch (e) { return { removed: 0, straightened: 0 }; }
    edges.forEach((edge) => {
        try {
            const d = (edge.getData && edge.getData()) || {};
            if (d.isDimension || d.isGeometricPrimitive) return;
            const s = edge.getSource ? edge.getSource() : {};
            const t = edge.getTarget ? edge.getTarget() : {};
            // ★★ 铁律：不允许导线悬空 —— 任一端没有落在元件端口上的导线一律删除
            //   （旧实现给中断点开了口子，用户能从断点拉出断头线）。
            if (!s || !t || !s.cell || !t.cell) {
                const wn0 = d.wireNumber || edge.id;
                try {
                    if (typeof edge.remove === "function") edge.remove({ ui: true });
                    else if (graph.removeCell) graph.removeCell(edge);
                } catch (e) { /* 忽略 */ }
                removed += 1;
                console.warn(`[导线铁律] 悬空导线已删除 ${wn0}`);
                return;
            }
            const sp = wireIronPortPos(s.cell, s.port);
            const tp = wireIronPortPos(t.cell, t.port);
            if (!sp || !tp) return;
            const dx = Math.abs(sp.x - tp.x), dy = Math.abs(sp.y - tp.y);
            // —— 铁律 1：两个方向都不对齐 ⇒ 删除这条导线（仅电气原理图；
            //    系统电缆连接图的电缆天然不对齐，允许保留并由 manhattan 弯折）
            if (alignIron && dx > tol && dy > tol) {
                const wn = d.wireNumber || edge.id;
                try {
                    if (typeof edge.remove === "function") edge.remove({ ui: true });
                    else if (graph.removeCell) graph.removeCell(edge);
                } catch (e) { /* 忽略 */ }
                removed += 1;
                console.warn(`[导线铁律1] 端口不再对齐，已删除导线 ${wn}（${s.cell}:${s.port} → ${t.cell}:${t.port}）`);
                return;
            }
            // —— 铁律 2：同轴端口之间必须是直线，任何折点一律清除（仅电气原理图；
            //    系统图的拐点是电缆的合法弯折，必须保留）
            const verts = (edge.getVertices && edge.getVertices()) || [];
            if (alignIron && verts.length) {
                try { edge.setVertices([], { ui: true }); straightened += 1; } catch (e) { /* 忽略 */ }
            }
        } catch (e) { /* 单条异常不影响其它导线 */ }
    });
    if (removed || straightened) {
        try { if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate(); } catch (e) { /* 忽略 */ }
    }
    return { removed: removed, straightened: straightened };
};

// 触发点：元件移动（去抖，拖拽结束后统一执行）/ 新增与连成导线 / 载图落定 / 松手
(function initWireIronRuleEnforcer() {
    if (!graph) return;
    let timer = 0;
    const schedule = (reason) => {
        if (!window.WIRE_IRON_RULES) return;
        if (timer) clearTimeout(timer);
        timer = setTimeout(() => { timer = 0; try { window.applyWireIronRules(reason); } catch (e) { /* 忽略 */ } }, 220);
    };
    // ★★ 触发点必须收窄：**只对"用户移动元件"和"新连成导线"生效**。
    //   绝不能挂 edge:added / node:added —— 载入既有图纸时每条边都会触发，
    //   而存量图纸里绝大多数导线是 L 形（两端不同轴），会被成片删除（等于毁图）。
    //   铁律 1 的语义是"**移动元件后**不对齐才删"，不是"打开图纸就清算"。
    graph.on("node:change:position", ({ options }) => {
        // 只认用户交互引起的移动（撤销/重做、载图/内部重排不算）
        if (options && options.ui === false) return;
        schedule("node-move");
    });
    graph.on("edge:connected", () => schedule("edge-connected"));
    if (typeof document !== "undefined" && document.addEventListener) {
        document.addEventListener("mouseup", () => schedule("mouseup"), true);
    }
})();

window.materializeWireBendVertices = function (edge) {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return 0;
    if ((edge.getData() || {}).isDimension) return 0;
    if ((edge.getVertices && edge.getVertices() || []).length) return 0;   // 已有显式拐点

    const route = window.__computeWireRoutePoints(edge);
    if (!route || route.length <= 2) return 0;

    const g = window.getGridStep ? window.getGridStep() : 10;
    const src = edge.getSourcePoint();
    const tgt = edge.getTargetPoint();
    const near = (p, q) => Math.abs(p.x - q.x) <= g / 2 && Math.abs(p.y - q.y) <= g / 2;
    const mids = [];
    for (let i = 1; i < route.length - 1; i += 1) {
        const raw = route[i];
        if (!raw) continue;
        const p = { x: Math.round(raw.x / g) * g, y: Math.round(raw.y / g) * g };
        if (near(p, src) || near(p, tgt)) continue;                 // 与端点重合无意义
        const last = mids[mids.length - 1];
        if (last && (last.x === p.x && last.y === p.y)) continue;   // 去重
        if (last) {
            // 与前一段共线 → 该点不是折点
            const prev = mids.length >= 2 ? mids[mids.length - 2] : src;
            if ((prev.x === last.x && last.x === p.x) || (prev.y === last.y && last.y === p.y)) {
                mids[mids.length - 1] = p;   // 延伸同一条射线，保留更靠外的点
                continue;
            }
        }
        mids.push(p);
    }
    if (!mids.length) return 0;

    __materializingBendVertices = true;
    try {
        edge.setVertices(mids);
    } catch (err) {
        return 0;
    } finally {
        __materializingBendVertices = false;
    }
    // ★ 标记为"软拐点"：它只是自动路由的产物，元件一移动就可能失效；路由器的
    //   软拐点重规划可以丢弃它（判据见 1.graph.js 的 manual / 60% 阈值）。
    try {
        const d = edge.getData() || {};
        if (!d._autoBends) edge.setData(Object.assign({}, d, { _autoBends: true }));
    } catch (e) { /* 忽略 */ }
    console.log(`[走线拐点] 导线 ${edge.id} 的自动折角已固化为 ${mids.length} 个显式拐点`);
    return mids.length;
};

graph.on("edge:connected", ({ edge }) => {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return;
    if ((edge.getData() || {}).isDimension) return;
    setTimeout(() => {
        try {
            if (graph.getCellById && graph.getCellById(edge.id) !== edge) return;  // 已被删除
            window.materializeWireBendVertices(edge);
        } catch (err) { /* 忽略 */ }
    }, 0);
});

// ★ Round 12：在所选导线"最长段"的中点插入一个显式拐点（ Ribbon「插入拐点」）。
//   与 Alt+单击等效，但不需要瞄着导线点。插入后可拖动拐点手柄改变走向；
//   拐点删除：Alt+单击拐点，或 Ribbon「清除拐点」。
window.insertWireVertexAtMidpoint = function () {
    if (!graph) return 0;
    const edges = (graph.getSelectedCells ? graph.getSelectedCells() : [])
        .filter(c => c && c.isEdge && c.isEdge());
    let made = 0;
    edges.forEach(edge => {
        try {
            if (!isRoutingEnabled(edge)) return;
            const verts = (edge.getVertices ? edge.getVertices() : []).slice();
            const chain = [edge.getSourcePoint(), ...verts, edge.getTargetPoint()];
            let bi = -1, bl = 0;
            for (let i = 0; i + 1 < chain.length; i += 1) {
                const a = chain[i], b = chain[i + 1];
                const len = Math.abs(b.x - a.x) + Math.abs(b.y - a.y);
                if (len > bl) { bl = len; bi = i; }
            }
            if (bi < 0) return;
            const a = chain[bi], b = chain[bi + 1];
            const g = window.getGridStep ? window.getGridStep() : 10;
            const mid = {
                x: Math.round(((a.x + b.x) / 2) / g) * g,
                y: Math.round(((a.y + b.y) / 2) / g) * g,
            };
            // 段太短（插了也是重合点）则跳过
            if (Math.abs(mid.x - a.x) < g && Math.abs(mid.y - a.y) < g) return;
            verts.splice(bi, 0, mid);
            edge.setVertices(verts);
            if (typeof attachWireRoutingTools === "function") attachWireRoutingTools(edge);
            made += 1;
        } catch (err) { /* 单条失败不阻塞其余 */ }
    });
    if (made) {
        postToHost({
            type: "statusNotice",
            message: `已在 ${made} 根导线的最长段中点插入拐点，拖动圆点可调整走向（Alt+单击拐点可删除）`,
        });
    }
    return made;
};

// 创建/载入时就自带拐点的导线（保存的图纸、AI 生成的走线）同样不该被正交路由重排。
// 注意两点：
//   1) graph.addEdge({vertices}) 只在建模阶段写入，不会触发 edge:change:vertices，必须特判；
//   2) edge:added 是在 addEdge 内部、**路由配置尚未最终落定**时触发的（此刻 setRouter
//      会被随后的 metadata 覆盖），所以延后一拍再处理，等整条边建完。
// （本工程里 setVertices 只由用户手势触发，不会误伤自动生成的走线。）
graph.on("edge:added", ({ edge }) => {
    if (!edge || !edge.isEdge || !edge.isEdge()) return;
    setTimeout(() => {
        try {
            if (graph.getCellById && graph.getCellById(edge.id) !== edge) return;   // 已被删除
            if (!(edge.getVertices && (edge.getVertices() || []).length)) return;
            markEdgeManualRouting(edge);
        } catch (err) { /* 忽略 */ }
    }, 0);
});

// 当前正挂着"走线手柄"的导线。用 Set 记录，
// 避免每次点空白就把全图导线都做一遍 removeTools（大图纸上会造成明显卡顿）
const routingToolEdges = new Set();

function attachWireRoutingTools(edge) {
    if (!isRoutingEnabled(edge)) return;
    // ★ 铁律 2：电气原理图的导线不允许调节位置 ⇒ 不挂线段/拐点手柄。
    //   ★ 系统电缆连接图豁免：电缆必须能弯折，选中电缆要出现拐点/线段手柄，
    //     供用户拖动调整走向（拖出来的新拐点由 markEdgeManualRouting 接管）。
    if (window.CURRENT_SHEET_KIND !== "system" && window.WIRE_IRON_RULES !== false) return;
    if (routingToolEdges.has(edge)) return;   // 幂等：重复点选不重复挂载
    try {
        edge.addTools([WIRE_VERTEX_TOOL, WIRE_SEGMENT_TOOL]);
        routingToolEdges.add(edge);
    } catch (err) {
        console.warn("导线走向工具挂载失败:", err);
    }
}

function detachWireRoutingTools(edge) {
    if (!edge || !edge.removeTools) return;
    if (!routingToolEdges.has(edge)) return;
    try { edge.removeTools(); } catch (err) { /* 忽略 */ }
    routingToolEdges.delete(edge);            // 无论成功与否都从登记表移除，避免 Set 泄漏
}

function detachAllWireRoutingTools() {
    Array.from(routingToolEdges).forEach(detachWireRoutingTools);
    // ★ 兜底：不管手柄是不是走本模块挂的，只要导线上还挂着工具就一并清掉。
    //   （选区残留 / 异常路径挂上的手柄绕过登记表，不清就是"点空白标识不消失"。）
    graph.getEdges().forEach((e) => {
        if (!e || typeof e.removeTools !== "function") return;
        try {
            const t = typeof e.getTools === "function" ? e.getTools() : null;
            if (t && (!Array.isArray(t) || t.length)) e.removeTools();
        } catch (err) { /* 忽略 */ }
    });
}

// X6 的 Selection 插件把 cell:selected / edge:selected 事件 trigger 在**插件实例**上，
// 不同版本是否再转发到 graph 并不一致。这里两条路都挂，保证一定收到（重复挂载幂等）。
function onSelectionEvent(evt, handler) {
    try { graph.on(evt, handler); } catch (e) { /* 忽略 */ }
    try {
        const sel = graph.getPlugin && graph.getPlugin("selection");
        if (sel && typeof sel.on === "function") sel.on(evt, handler);
    } catch (e) { /* 忽略 */ }
}

// 只在选中时挂工具 —— 鼠标滑过不再产生任何标记
onSelectionEvent("edge:selected", ({ edge }) => attachWireRoutingTools(edge));
onSelectionEvent("edge:unselected", ({ edge }) => detachWireRoutingTools(edge));
graph.on("edge:removed", ({ edge }) => detachWireRoutingTools(edge));

// ★ 导线标签选中高亮边框（需求1）：选中/取消选中同步线号标签描边。
//   登记表 + edge:change:labels 兜底重放在 6.junctions.js（applyWireLabelHighlight）。
onSelectionEvent("edge:selected", ({ edge }) => {
    try { if (window.applyWireLabelHighlight) window.applyWireLabelHighlight(edge, true); } catch (e) { /* 忽略 */ }
});
onSelectionEvent("edge:unselected", ({ edge }) => {
    try { if (window.applyWireLabelHighlight) window.applyWireLabelHighlight(edge, false); } catch (e) { /* 忽略 */ }
});

// ★★ 导线选区盒必须穿透（2026-10-17 用户报障：拖动导线后"卡住"——画布还能缩放、
//    双击线号还能改，就是点元件选不中；WPF 侧正常）
//   X6 Selection 插件给每个选中图元画一个绝对定位的 .x6-widget-selection-box。
//   选中**导线**时这个盒覆盖导线的**整个包围盒**（常常横跨半个图），而且默认可点
//   （点它 = 拖动整个选区）。于是"导线处于选中态"期间，任何落在该盒里的单击都被它
//   吃掉 → 元件永远选不中，用户看到的就是"卡住了"。缩放走的是 wheel（画布级），
//   双击线号走的是标签自己的命中，所以那两件事照常 —— 与用户描述完全一致。
//   修法：**选中项全是导线时把选区盒设为 click-through**（导线本来也不靠选区盒拖动，
//   它有自己的线段/拐点手柄）；选中里含元件时恢复可交互，保住"拖动整组选区"。
window.syncSelectionBoxHitTest = function () {
    try {
        const sel = graph.getPlugin && graph.getPlugin("selection");
        const cells = (sel && typeof sel.getSelectedCells === "function") ? (sel.getSelectedCells() || []) : [];
        const onlyEdges = cells.length > 0 && cells.every((c) => c && c.isEdge && c.isEdge());
        document.querySelectorAll(".x6-widget-selection-box").forEach((el) => {
            el.style.pointerEvents = onlyEdges ? "none" : "";
        });
    } catch (e) { /* 忽略 */ }
};
["cell:selected", "cell:unselected", "edge:selected", "edge:unselected", "blank:click"].forEach((evt) => {
    try { graph.on(evt, () => setTimeout(window.syncSelectionBoxHitTest, 0)); } catch (e) { /* 忽略 */ }
});

if (typeof document !== "undefined" && document.addEventListener) {
    document.addEventListener("mouseup", () => setTimeout(window.syncSelectionBoxHitTest, 0), true);
}

// 兜底：点选导线时也补一次（部分场景选区事件可能被拦截）
graph.on("edge:click", ({ edge }) => attachWireRoutingTools(edge));
graph.on("blank:click", () => { detachAllWireRoutingTools(); if (window.sweepWireLabelHighlight) window.sweepWireLabelHighlight(); });

// ★★ 点空白的第一时间（mousedown，不必等 click）就清干净：
//   ① 走线手柄（拐点圆点 / 线段方块）——用户反馈"移动导线后点空白，标识不消失"
//   ② 选区高亮框 —— 选区框 div 盖在画布上会拦截后续点击，
//      这正是"有概率无法选择元件"的根因（框残留时元件被它挡住点不中）。
//   选区清掉后若按下拖动，橡皮筋会在 mouseup 时重新选中新框住的图元，行为不受影响。
graph.on("blank:mousedown", () => {
    detachAllWireRoutingTools();
    if (window.sweepWireLabelHighlight) window.sweepWireLabelHighlight();
    try {
        const sel = graph.getPlugin("selection");
        if (sel && typeof sel.getSelectedCells === "function" && sel.getSelectedCells().length) {
            if (typeof sel.clean === "function") sel.clean();
            else if (typeof sel.cleanSelection === "function") sel.cleanSelection();
        }
    } catch (err) { /* 忽略 */ }
    window.lastSelectedCell = null;
});

// ★★ Bug C 修复：捕获层吞掉 mousedown 时的"点空白取消选中"安全网。
//
//   现象（用户报障）：选中导线后点击画布无法取消状态、无法做任何操作，
//         移动导线后恢复正常。
//   根因：待放置态(10.placement.js 拖放阵列) / CAD 绘图工具(14.sharps.js) /
//         标注工具(14.sharps.js) 在 container 上挂了 **capture mousedown**
//         并 stopPropagation+preventDefault → X6 的 blank 事件链从这里断掉 →
//         blank:mousedown / blank:click 不派发 → 选中态、走线手柄、线号高亮
//         全部残留（探针实证：s5 待放置态点图元无选中变化、s7 标注态点空白
//         选中态残留）。
//   判据（与 X6 blank:click 语义对齐，保证幂等、不误伤框选/点图元）：
//     · 左键、按下与抬起几乎同点(<5px)、间隔 <800ms；
//     · 落点必须落在 #container 画布区域内（排除菜单/面板等非画布 UI）；
//     · elementFromPoint 命中 .x6-cell / 选区盒 / 走线手柄类元素 → 是点图元，
//       交给 X6 自己的事件链处理，本兜底不干预。
//   动作与 blank:mousedown 完全一致且幂等：常态路径已清过时重复执行无副作用。
// ★ 磁点高亮兜底清扫（2026-10-17，配合 1.graph.js 的 connecting.highlight:false）
//   背景：X6 的 magnetAvailable / magnetAdsorbed 高亮是**把磁点元素 clone 到高亮层**。
//   unhighlight 按"元素身份"回收，一旦拖拽被异常打断（视图重建把端口元素换了新
//   DOM、鼠标在 WebView2 窗口外松开、边在落点被判非法后先被 remove），回收就对不上：
//   红圈永久留在端口上 —— 既"看着很奇怪"，又因为克隆带描边会**挡住端口的鼠标命中**
//   （点不动 / 吸不上 / 像是整块画布卡死，只能刷新恢复）。
//   这里在 mouseup / 空白单击 / 载图后统一扫一遍；只有画布上真存在高亮元素时才付出代价。
window.sweepMagnetHighlights = function (reason) {
    if (!window.graph || typeof window.graph.getNodes !== "function") return 0;
    let cells = 0;
    let orphans = 0;
    try {
        window.graph.getNodes().forEach((cell) => {
            const view = window.graph.findViewByCell(cell);
            if (!view || typeof view.unhighlight !== "function" || !view.container) return;
            cells += 1;
            // ★ unhighlight(null, {type}) 只清"以 cell 容器为锚点"的那一个高亮
            //   （X6 的 highlightAvailableMagnets 里对 container 也是这么用的），
            //   磁点上的高亮必须**逐个磁点元素**清 —— 这是最容易写错的一步。
            let els = [];
            try { els = Array.prototype.slice.call(view.container.querySelectorAll("[magnet]")); } catch (e) { els = []; }
            els.push(view.container);
            els.forEach((el) => {
                ["magnetAvailable", "magnetAdsorbed"].forEach((type) => {
                    try { view.unhighlight(el, { type }); } catch (e) { /* 该类型本就没有 */ }
                });
            });
            try { view.unhighlight(null, { type: "nodeAvailable" }); } catch (e) { /* 忽略 */ }
            // ★ 最后兜底：视图重建 / 元素被替换过时，X6 内部登记的元素身份对不上，
            //   上面的 unhighlight 会静默无效 → 直接把还挂在节点里的高亮克隆摘掉。
            try {
                const left = view.container.querySelectorAll('[class*="x6-highlight"]');
                for (let i = 0; i < left.length; i += 1) {
                    if (left[i].parentNode) { left[i].parentNode.removeChild(left[i]); orphans += 1; }
                }
            } catch (e) { /* 忽略 */ }
        });
    } catch (e) { /* 忽略 */ }
    if (reason && window.__eplanLogHighlightSweep) {
        console.log("[高亮清扫]", reason, "cells=" + cells, "orphans=" + orphans);
    }
    return cells;
};

// mouseup 之后延后一拍清扫：先让 X6 自己的 stop*/after* 流程正常回收，再收残渣。
//   ★ 必须用捕获阶段 —— X6/插件的 handler 多在冒泡阶段，且可能有 stopPropagation。
(function initMagnetHighlightWatchdog() {
    if (!graph || typeof document === "undefined") return;
    let pending = 0;
    document.addEventListener("mouseup", () => {
        if (pending) return;
        pending = window.setTimeout(() => {
            pending = 0;
            if (!document.querySelector('[class*="x6-highlight"]')) return;
            window.sweepMagnetHighlights("mouseup");
        }, 0);
    }, true);
    // 焦点丢失（Alt+Tab / 点在宿主面板上 / WebView2 失焦）时鼠标可能永远不上报 mouseup
    window.addEventListener("blur", () => {
        window.setTimeout(() => {
            if (!document.querySelector('[class*="x6-highlight"]')) return;
            window.sweepMagnetHighlights("blur");
        }, 0);
    });
    document.addEventListener("keydown", (e) => {
        if (e.key === "Escape" && document.querySelector('[class*="x6-highlight"]')) {
            window.sweepMagnetHighlights("escape");
        }
    }, true);
})();

(function initBlankClickSafetyNet() {
    if (!graph || typeof document === "undefined" || typeof document.elementFromPoint !== "function") return;
    let downAt = null;
    document.addEventListener("mousedown", (e) => {
        downAt = (e.button === 0 && e.target) ? { x: e.clientX, y: e.clientY, t: Date.now() } : null;
    }, true);
    document.addEventListener("mouseup", (e) => {
        try {
            if (e.button !== 0 || !downAt) return;
            const dt = Date.now() - downAt.t;
            const moved = Math.hypot(e.clientX - downAt.x, e.clientY - downAt.y);
            if (moved > 5 || dt > 800) return;                    // 拖动框选 / 长按，不干预
            const container = document.getElementById("container");
            if (container) {
                const r = container.getBoundingClientRect();
                if (e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom) return;
            }
            const el = document.elementFromPoint(e.clientX, e.clientY);
            if (el && typeof el.closest === "function" && el.closest(
                ".x6-cell, .x6-widget-selection, .x6-edge-tool, .x6-cell-tool, .x6-node-tool, .x6-widget-transform")) return;
            // 落到这里 = 画布空白处的真实单击（无论 blank 链是否被捕获层吞掉）
            detachAllWireRoutingTools();
            if (window.sweepWireLabelHighlight) window.sweepWireLabelHighlight();
            if (window.sweepMagnetHighlights) window.sweepMagnetHighlights("blank-click");
            try {
                const sel = graph.getPlugin("selection");
                if (sel && typeof sel.getSelectedCells === "function" && sel.getSelectedCells().length) {
                    if (typeof sel.clean === "function") sel.clean();
                    else if (typeof sel.cleanSelection === "function") sel.cleanSelection();
                }
            } catch (err) { /* 忽略 */ }
            window.lastSelectedCell = null;
        } finally {
            downAt = null;
        }
    }, true);
})();

// 清空画布 / 重新载入图纸后，登记表里的引用全部失效
graph.on("graph:clear", () => {
    routingToolEdges.clear();
    if (window.sweepWireLabelHighlight) window.sweepWireLabelHighlight();
    if (window.sweepMagnetHighlights) window.sweepMagnetHighlights("graph:clear");
});
// ------- Alt + 单击：插入 / 删除拐点 -------

function distToSegmentSq(p, a, b) {
    const dx = b.x - a.x, dy = b.y - a.y;
    const lenSq = dx * dx + dy * dy;
    if (lenSq === 0) return { d: Math.hypot(p.x - a.x, p.y - a.y), t: 0 };
    let t = ((p.x - a.x) * dx + (p.y - a.y) * dy) / lenSq;
    t = Math.max(0, Math.min(1, t));
    const projX = a.x + t * dx, projY = a.y + t * dy;
    return { d: Math.hypot(p.x - projX, p.y - projY), t, x: projX, y: projY };
}

// ★★ 2026-10-27 用户定版：**连接件直接放在导线上 → 打断导线并自动连接**。
//   适用：T 节点 / 端子 / 拐角 / 跳线 / 十字接头 / 分线器 / 电位定义点。
//   语义不是"浮在线上"（假连接），而是把这根导线在该点**真正断成两段**，
//   两段分别接到元件的两个主线端口（单端口元件如 6×6 电位定义点 → 两段接同一端口）。
//   已有 `splitWireAtPoint`（T 节点 / 划线端子共用）作底层，这里只做"找线 + 定端口 + 对齐"。
window.__INLINE_SYMBOL_TYPES = {
    TNode: 1, Terminal: 1, Corner: 1,
    Wire_Jumper: 1, Diagonal_Cross_Joint: 1,
    Line_Splitter_T: 1, Line_Splitter_Cross: 1,
    Potential_Definition_Point: 1,
};

window.attachInlineSymbolToWire = function (node, opts) {
    try {
        if (!node || !node.isNode || !node.isNode() || !graph) return null;
        const d = node.getData() || {};
        const type = String(d.symbolType || "");
        if (d.__ghost) return null;                       // 拖动预览的幽灵节点不打断
        // ★ 2026-10-28 修复：幽灵预览创建期间（__ghostSpawning=true）节点还没标 __ghost，
        //   createComponentAt 内部就调本函数打断导线——点选 T 节点（面板）即触发幽灵预览，
        //   落在导线附近就"凭空打断导线"。这里补 __ghostSpawning 门闸（与 autoConnect 一致）。
        if (window.__ghostSpawning) return null;
        if (!window.__INLINE_SYMBOL_TYPES[type]) return null;
        if (typeof window.splitWireAtPoint !== "function") return null;
        const ports = (node.getPorts && node.getPorts()) || [];
        if (!ports.length) return null;

        const size = node.getSize();
        const pos = node.getPosition();
        const center = { x: pos.x + size.width / 2, y: pos.y + size.height / 2 };
        const tol = (opts && opts.tol !== undefined) ? opts.tol : 12;

        // 1) 找最近的导线（几何投影；已连着本元件的线不再参与，避免二次打断）
        let best = null;
        (graph.getEdges() || []).forEach((edge) => {
            if (!edge || !edge.isEdge || !edge.isEdge()) return;
            const ed = edge.getData() || {};
            if (ed.isDimension || ed.isTerminalJumper) return;
            if (!graph.findViewByCell(edge)) return;
            const sCell = edge.getSourceCellId ? String(edge.getSourceCellId()) : "";
            const tCell = edge.getTargetCellId ? String(edge.getTargetCellId()) : "";
            if (sCell === String(node.id) || tCell === String(node.id)) return;
            const verts = (edge.getVertices && edge.getVertices()) || [];
            const chain = [edge.getSourcePoint(), ...verts, edge.getTargetPoint()];
            for (let i = 0; i < chain.length - 1; i += 1) {
                const a = chain[i], b = chain[i + 1];
                if (!a || !b) continue;
                const r = distToSegmentSq(center, a, b);
                // 断点落在端点附近（t≈0/1）没有意义：那是交叉/端点，不是"串进去"
                if (r.t < 0.02 || r.t > 0.98) continue;
                if (!best || r.d < best.d) best = { d: r.d, x: r.x, y: r.y, edge, axisEnd: null };
            }
        });
        if (!best || best.d > tol) return null;

        // 2) 元件居中贴到投影点（误差 < 0.5px 就不动，避免放置后轻微跳动）
        if (best.d > 0.5) node.position(best.x - size.width / 2, best.y - size.height / 2);

        // 3) 主线端口：按导线在该点的走向，取该轴两端端口（单端口元件两段接同一口）
        const axis = (typeof window.wireAxisAtPoint === "function")
            ? window.wireAxisAtPoint(best.edge, best.x, best.y) : "horizontal";
        const key = axis === "vertical" ? "y" : "x";
        const sorted = ports.slice().sort((a, b) => {
            const av = Number((a.args || {})[key] || 0);
            const bv = Number((b.args || {})[key] || 0);
            return av - bv;
        });
        const pMin = String(sorted[0].id);
        const pMax = String(sorted[sorted.length - 1].id);

        // 4) 真正打断 + 两段接到元件（断点必须精确落在吸附点，不吸网格）
        const res = window.splitWireAtPoint(best.edge, best.x, best.y, node, pMin, pMax, { snap: false });
        if (!res) return null;
        try { if (typeof window.scheduleJunctionUpdate === "function") window.scheduleJunctionUpdate(); } catch (e) { }
        try { if (typeof window.applyPotentialColors === "function") window.applyPotentialColors(true); } catch (e) { }
        return { axis: axis, portMin: pMin, portMax: pMax, before: res.before, after: res.after };
    } catch (e) { return null; }
};

// 兼容旧名（PDP 专用）：现在统一走"打断 + 自动连接"，不再只是贴上去。
window.__snapPdpToWire = function (node, tol) {
    const d = (node && node.getData && node.getData()) || {};
    if (String(d.symbolType || "") !== "Potential_Definition_Point") return false;
    return !!window.attachInlineSymbolToWire(node, { tol: (tol === undefined ? 12 : tol) });
};

// 拖动连接件松手 → 若落在导线上，打断并接进去
graph.on("node:moved", function (args) {
    try {
        const n = args && (args.node || args.cell);
        const d = (n && n.getData && n.getData()) || {};
        if (!window.__INLINE_SYMBOL_TYPES[String(d.symbolType || "")]) return;
        if (window.attachInlineSymbolToWire(n, { tol: 12 })) {
            if (typeof window.notifyWpfNodeUpdated === "function") window.notifyWpfNodeUpdated(n);
        }
    } catch (e) { }
});

// 在 localPt 处插入一个拐点，保持起止点不变
window.addEdgeVertexAt = function (edge, localPt) {
    if (!isRoutingEnabled(edge) || !localPt) return false;
    const view = graph.findViewByCell(edge);
    if (!view || typeof view.getClosestPoint !== "function") return false;

    const cp = view.getClosestPoint(localPt) || localPt;
    const verts = (edge.getVertices ? edge.getVertices() : []).slice();
    const grid = 10;
    const point = {
        x: Math.round(cp.x / grid) * grid,
        y: Math.round(cp.y / grid) * grid,
    };

    // 找到该点落在哪一段上，按路径顺序插入，保证拐点顺序正确
    const chain = [edge.getSourcePoint(), ...verts, edge.getTargetPoint()];
    let insertAt = verts.length;
    let bestD = Infinity;
    for (let i = 0; i < chain.length - 1; i += 1) {
        const { d } = distToSegmentSq(point, chain[i], chain[i + 1]);
        if (d < bestD) { bestD = d; insertAt = i; }
    }

    verts.splice(insertAt, 0, point);
    edge.setVertices(verts);
    // ★ 用户亲手插的拐点 = 硬拐点：路由器的"软拐点重规划"永不丢它
    try {
        const d0 = edge.getData() || {};
        if (!d0._hardVertices) edge.setData(Object.assign({}, d0, { _hardVertices: true }));
    } catch (e) { /* 忽略 */ }
    return true;
};

// 删除 localPt 附近的拐点（阈值按屏幕像素换算，缩放无关）
window.removeEdgeVertexNear = function (edge, localPt) {
    if (!isRoutingEnabled(edge)) return false;
    const verts = (edge.getVertices ? edge.getVertices() : []).slice();
    if (!verts.length) return false;

    const threshold = 14 / graph.zoom();
    let hit = -1;
    let bestD = Infinity;
    verts.forEach((v, i) => {
        const d = Math.hypot(v.x - localPt.x, v.y - localPt.y);
        if (d < threshold && d < bestD) { bestD = d; hit = i; }
    });
    if (hit < 0) return false;

    verts.splice(hit, 1);
    if (verts.length) edge.setVertices(verts);
    else if (edge.removeVertices) edge.removeVertices();
    else edge.setVertices([]);
    try {
        const d1 = edge.getData() || {};
        if (!d1._hardVertices) edge.setData(Object.assign({}, d1, { _hardVertices: true }));
    } catch (e) { /* 忽略 */ }
    return true;
};

// 一键恢复自动走线
window.clearEdgeVertices = function (edgeOrId) {
    const edge = typeof edgeOrId === "string" ? graph.getCellById(edgeOrId) : edgeOrId;
    if (!isRoutingEnabled(edge)) return false;
    __applyingManualRouting = true;   // 抑制 change:vertices 又把 manualRouting 打上
    try {
        if (edge.removeVertices) edge.removeVertices();
        else edge.setVertices([]);
        const d = edge.getData() || {};
        if (d.manualRouting) edge.setData(Object.assign({}, d, { manualRouting: false }));
    } finally {
        __applyingManualRouting = false;
    }
    applyGlobalRouterTo(edge);        // 交还给全局走线模式（正交 / 自由）
    detachWireRoutingTools(edge);
    if (graph.getPlugin("selection")?.select) graph.getPlugin("selection").select(edge);
    return true;
};

// 正交 / 自由 走线切换
// ★ Round 12（用户需求）：走线模式锁定为正交。
//   "自由折线"允许画任意角度的直线，是斜线导线的直接来源（用户截图报障）；
//   新规：导线改变方向只允许两种显式表达 —— T 节点（双击导线放置）与
//   拐点（Alt+单击插入 / 选中导线后拖拐点手柄），路由不再"自己弯"。
//   为兼容旧调用，函数签名保留，任何 "normal"/"free" 入参都归一到 manhattan。
window.setWireRoutingMode = function (mode) {
    const m = "manhattan";
    window.WIRE_ROUTING.mode = m;

    // ★ 同步 connecting 交互的默认路由，否则新画导线在连接完成时
    //   会被 connecting.router(manhattan) 覆盖，createEdge 里设的路由失效。
    const connecting = graph.options && graph.options.connecting;
    if (connecting) {
        connecting.router = window.manhattanWireRouter();
        connecting.connector = { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } };
    }

    // 全图按新模式归一（清掉"手工走线接管"，并把 router/connector 一起复位）
    window.applyWireRoutingToAll();

    postToHost({
        type: "wireRoutingModeChanged",
        mode: m,
        message: "导线走线：正交（已锁定）—— 改变方向请用 T 节点或拐点",
    });
    return m;
};

window.getWireRoutingMode = function () { return window.WIRE_ROUTING.mode; };

// Alt + 单击导线：加拐点；Alt + 单击已有拐点：删拐点
graph.on("edge:click", ({ edge, e }) => {
    if (!e.altKey || !isRoutingEnabled(edge)) return;
    e.stopPropagation();
    e.preventDefault();

    const local = graph.clientToLocal(e.clientX, e.clientY);

    // 先试"删除"（点得非常靠近某个拐点），否则插入新拐点
    if (window.removeEdgeVertexNear(edge, local)) {
        postToHost({ type: "statusNotice", message: "已删除该拐点" });
        return;
    }
    if (window.addEdgeVertexAt(edge, local)) {
        attachWireRoutingTools(edge);
        postToHost({ type: "statusNotice", message: "已插入拐点，可拖动它或拖动线段调整走向（Alt+单击拐点可删除）" });
    }
});

// ------- Alt + 单击板件内部：选中安装板 / 前面板 -------
// 板件本体只在"描边"上接收鼠标（否则 800×600 的实心底板会吃掉框选）。
// 当板件比视口还大、边框滚出屏幕时，用 Alt + 单击内部兜底选中，再去属性面板改宽高。
function findBackgroundSelectableAt(localPt) {
    if (typeof window.isBackgroundSelectable !== "function") return null;
    const plates = graph.getNodes()
        .filter(n => window.isBackgroundSelectable(n))
        .sort((a, b) => (b.getZIndex ? b.getZIndex() : 0) - (a.getZIndex ? a.getZIndex() : 0));

    for (const n of plates) {
        const pos = n.getPosition();
        const size = n.getSize();
        if (localPt.x >= pos.x && localPt.x <= pos.x + size.width &&
            localPt.y >= pos.y && localPt.y <= pos.y + size.height) {
            return n;
        }
    }
    return null;
}

graph.on("blank:click", ({ e }) => {
    if (!e || !e.altKey) return;
    const local = graph.clientToLocal(e.clientX, e.clientY);
    const plate = findBackgroundSelectableAt(local);
    if (!plate) return;

    e.stopPropagation();
    const sel = graph.getPlugin && graph.getPlugin("selection");
    if (sel && typeof sel.select === "function") sel.select(plate);

    postToHost({
        type: "statusNotice",
        message: `已选中板件 ${plate.data?.symbolType || "Panel"}，可在右侧属性面板直接修改宽 / 高`,
    });
});

// 双击导线生成 T 节点
window.createJunctionDotAt = function(rawX, rawY) {
    if (!graph) return null;

    // 1. 严格吸附到当前网格步长上（默认 5）
    const snappedX = window.snapToGridStep(rawX);
    const snappedY = window.snapToGridStep(rawY);

    // 2. 获取 T 节点定义 (优先使用功能完备的 4 方向 TNode，没有则回退小圆点)
    const tDef = SYMBOL_DEFS.TNode;

    let newNode;
    if (tDef) {
        // TNode 尺寸为 20×20，将中心对齐到点击的坐标点
        // ★ 必须用 tDef.width/2 而不是写死的 10：网格改成 5 之后，
        //   写死 10 会让 T 节点中心与导线错开半个格。
        const nodeX = snappedX - (Number(tDef.width) || 20) / 2;
        const nodeY = snappedY - (Number(tDef.height) || 20) / 2;

        newNode = graph.addNode({
            shape: "electrical-symbol",
            x: nodeX,
            y: nodeY,
            width: tDef.width,
            height: tDef.height,
            zIndex: 50, // 确保浮在导线上方
            data: {
                symbolType: "TNode",
                direction: "bottom" // 默认下分支，按 Tab 键可 4 向旋转
            },
            attrs: tDef.attrs ? tDef.attrs(tDef.color) : {
                lines: { d: "M 0 10 L 20 10 M 10 10 L 10 20", stroke: "#38BDF8", strokeWidth: 0.5 },
                dot: { cx: 10, cy: 10, r: 2.5, fill: "#38BDF8", stroke: "none" }
            },
            markup: tDef.markup,
            ports: buildPortsConfig ? buildPortsConfig(tDef) : []
        });
    } else {
        // 兜底方案：生成一个标准实心接线圆点 (junction-dot)
        newNode = graph.addNode({
            shape: "junction-dot",
            x: snappedX - 4,
            y: snappedY - 4,
            width: 8,
            height: 8,
            zIndex: 1000,
            attrs: {
                body: { fill: "#38BDF8", stroke: "none", rx: 4, ry: 4 }
            }
        });
    }

    // 3. 重新计算导线连接点与汇合状态
    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    return newNode;
};

// 注意：导线工具只在"选中"时挂着（见 attachWireRoutingTools），
// 这里**不能**在 mouseleave 时清理，否则鼠标一移开拐点手柄就消失了。



// ★★ 双击语义分流：导线 → 打 T 节点；电缆 → 插入 / 编辑电缆定义
//
//   用户需求原话："导线双击插入 T 节点，电缆双击插入电缆定义"。
//
//   "是电缆"的判定口径（满足其一即可）：
//     ① 线上已经挂了电缆定义（cableSpec / cableUsage / cableLabelRot / isIndustrialCable）；
//     ② 当前图纸是系统图 —— 系统电缆连接图里每一根连线按定义都是电缆；
//     ③ 两端都是系统示意图符号（Sys_*）。
//   其余（电气图 / 布局图里的普通连线）一律当"导线"，双击照旧打 T 节点。
//
//   ★ 反面：之前把"落在电缆定义标签上的双击"也走打断逻辑（兜底通道），
//     于是系统图里双击电缆会同时冒出 T 节点和一段复制过去的电缆定义 —— 用户报障。

window.isCableEdge = function (edge) {
    if (!edge || !edge.isEdge || !edge.isEdge()) return false;
    const d = (edge.getData && edge.getData()) || {};
    if (d.isDimension || d.isGeometricPrimitive) return false;
    // ① 已带电缆定义
    if (d.cableSpec || d.cableUsage || d.cableLabelRot || d.isIndustrialCable) return true;
    // ② 系统图：连线即电缆
    if (window.CURRENT_SHEET_KIND === "system") return true;
    // ③ 两端都是系统示意图符号
    try {
        const kindOfEnd = (term) => {
            const id = term && term.cell;
            if (!id || typeof graph.getCellById !== "function") return "";
            const c = graph.getCellById(id);
            const st = c && c.getData ? ((c.getData() || {}).symbolType) : "";
            return st ? window.__symbolKindOf(st) : "";
        };
        if (kindOfEnd(edge.getSource && edge.getSource()) === "system" &&
            kindOfEnd(edge.getTarget && edge.getTarget()) === "system") return true;
    } catch (e) { /* 忽略 */ }
    return false;
};

// 电缆定义编辑器（双击电缆进入；也可由右键菜单 / 宿主调用）
//   返回 {ok, spec, usage, message} —— 取消返回 {ok:false, cancelled:true}
window.editCableDefinition = function (edge) {
    if (!window.isCableEdge(edge)) return { ok: false, message: "不是电缆" };
    const d = (edge.getData && edge.getData()) || {};

    // 顺手把该电缆选中：编辑完可以直接 Tab 旋转朝向 / 用右侧属性面板继续改
    try {
        const selection = graph.getPlugin('selection');
        if (selection && selection.cleanSelection) selection.cleanSelection();
        if (selection && typeof selection.select === "function") selection.select(edge);
        window.lastSelectedCell = edge;
    } catch (err) { /* 忽略 */ }

    // 预填：已有定义 > 按两端元件智能推断 > 空
    let spec0 = String(d.cableSpec || "");
    let usage0 = String(d.cableUsage || "");
    if (!spec0 && !usage0) {
        try {
            const fromNode = graph.getCellById((edge.getSource() || {}).cell);
            const toNode = graph.getCellById((edge.getTarget() || {}).cell);
            const inf = (typeof window.inferCableForNodes === "function")
                ? window.inferCableForNodes(fromNode, toNode) : null;
            if (inf) { spec0 = inf.spec || ""; usage0 = inf.usage || ""; }
        } catch (e) { /* 忽略 */ }
    }

    return new Promise((resolve) => {
        const old = document.getElementById("elec-cable-dlg");
        if (old && old.parentNode) old.parentNode.removeChild(old);

        const host = window.getCablePresets ? window.getCablePresets() : [];
        const presets = (host && host.length ? host : (window.CABLE_PRESET_FALLBACK || [])).slice();

        const wrap = document.createElement("div");
        wrap.id = "elec-cable-dlg";
        wrap.style.cssText = "position:fixed;inset:0;z-index:99999;display:flex;align-items:center;" +
            "justify-content:center;background:rgba(2,6,23,.45)";
        wrap.innerHTML =
            '<div id="elec-cable-box" style="width:400px;max-width:92vw;background:#0B1220;border:1px solid #334155;' +
            'border-radius:10px;box-shadow:0 18px 48px rgba(0,0,0,.55);overflow:hidden;' +
            'font:13px/1.6 \'Microsoft YaHei\',Segoe UI,sans-serif;color:#E2E8F0">' +
            '<div style="padding:9px 14px;background:#77348b;font-weight:600;letter-spacing:.5px">电缆定义</div>' +
            '<div style="padding:14px">' +
            '<div style="opacity:.75;margin-bottom:4px">电缆型号 / 规格</div>' +
            '<input id="elec-cable-spec" list="elec-cable-presets" placeholder="如 5*4mm²" ' +
            'style="width:100%;box-sizing:border-box;padding:6px 8px;border-radius:6px;border:1px solid #334155;' +
            'background:#0F172A;color:#E2E8F0;outline:none" />' +
            '<div style="opacity:.75;margin:10px 0 4px">用途说明</div>' +
            '<input id="elec-cable-usage" placeholder="如 增压泵配电" ' +
            'style="width:100%;box-sizing:border-box;padding:6px 8px;border-radius:6px;border:1px solid #334155;' +
            'background:#0F172A;color:#E2E8F0;outline:none" />' +
            '<div id="elec-cable-tip" style="margin-top:8px;min-height:18px;font-size:12px;color:#94A3B8"></div>' +
            '<div style="margin-top:10px;text-align:right">' +
            '<button id="elec-cable-cancel" style="margin-right:8px;padding:5px 14px;border-radius:6px;' +
            'border:1px solid #334155;background:#1E293B;color:#E2E8F0;cursor:pointer">取消</button>' +
            '<button id="elec-cable-ok" style="padding:5px 14px;border-radius:6px;border:1px solid #77348b;' +
            'background:#77348b;color:#fff;cursor:pointer">确定</button>' +
            '</div></div></div>' +
            '<datalist id="elec-cable-presets">' +
            presets.map(p => '<option value="' + String(p).replace(/"/g, "&quot;") + '"></option>').join("") +
            '</datalist>';
        document.body.appendChild(wrap);

        const specEl = wrap.querySelector("#elec-cable-spec");
        const usageEl = wrap.querySelector("#elec-cable-usage");
        const tipEl = wrap.querySelector("#elec-cable-tip");
        specEl.value = spec0;
        usageEl.value = usage0;
        specEl.focus();
        specEl.select();
        tipEl.textContent = "直接选预置规格，或手填任意型号；双击导线本体仍可插入 T 节点。";

        let done = false;
        const close = (result) => {
            if (done) return;
            done = true;
            document.removeEventListener("keydown", onKey, true);
            if (wrap.parentNode) wrap.parentNode.removeChild(wrap);
            resolve(result);
        };
        const submit = () => {
            // 允许"选整条预置"（形如 "5*4mm² (增压泵配电)"）：自动拆成规格 + 用途
            let rawSpec = String(specEl.value || "").trim();
            let usage = String(usageEl.value || "").trim();
            const paren = rawSpec.indexOf("(");
            if (paren > 0) {
                if (!usage) usage = rawSpec.slice(paren + 1).replace(/\)\s*$/, "").trim();
                rawSpec = rawSpec.slice(0, paren).trim();
            }
            if (!rawSpec) { tipEl.textContent = "请填写电缆型号 / 规格"; tipEl.style.color = "#F87171"; return; }
            const wireNumber = (edge.getData() || {}).wireNumber || "";
            const res = window.setEdgeCableSpec(edge.id, wireNumber, rawSpec, usage);
            postToHost({
                type: "cableDefinitionChanged",
                edgeId: edge.id,
                wireNumber: wireNumber,
                spec: rawSpec,
                usage: usage,
            });
            close({ ok: true, spec: rawSpec, usage: usage, message: (res && res.message) || "" });
        };
        function onKey(ev) {
            if (ev.key === "Escape") { ev.preventDefault(); ev.stopPropagation(); close({ ok: false, cancelled: true }); }
            else if (ev.key === "Enter") { ev.preventDefault(); ev.stopPropagation(); submit(); }
        }
        wrap.querySelector("#elec-cable-ok").addEventListener("click", submit);
        wrap.querySelector("#elec-cable-cancel").addEventListener("click", () => close({ ok: false, cancelled: true }));
        wrap.addEventListener("mousedown", (ev) => { if (ev.target === wrap) close({ ok: false, cancelled: true }); });
        document.addEventListener("keydown", onKey, true);
    });
};

// ★★ 2026-10-25 「双击优先」守卫（用户报障：双击导线插 T 节点却掉出两个大箭头）
//
//   根因：左侧工具栏处于**待放置态**（典型：刚用过「中断点」，工具不自动解除）时，
//   双击导线的两下点击会先被"放置"逻辑吃掉 —— 一次点击落一个中断点（大箭头），
//   而 edge:dblclick 的 T 节点插入被吞掉。实测：工具待放置 + 拖动阵列每 40px 落一个，
//   拖 130px 直接落 3 个中断点（探针 probe-tnode-insert.mjs 可复现）。
//
//   修法：把"最近 900ms 内新落下的图元"记下来；双击落在导线上时，先把这次双击
//   顺带落下、且离双击点 ≤ 40px 的图元撤掉，并解除待放置态，再按用户语义插 T 节点。
//   （不动放置逻辑本身 —— 单击/拖动放置的既有功能与手感完全保留。）
(function initDoubleClickPriorityGuard() {
    const RECENT_MS = 900;
    window.__recentPlacements = [];

    graph.on("node:added", ({ node }) => {
        if (!node || !node.getPosition) return;
        const p = node.getPosition();
        const t = Date.now();
        // ★ 只记"工具栏待放置态下落下的图元"：这类才是双击手势误触的候选。
        //   手工拖放 / 粘贴 / 读盘水合出来的图元 pending 为空，绝不进清理名单。
        const byTool = !!window._pendingComponentType;
        window.__recentPlacements.push({ id: node.id, x: p.x, y: p.y, at: t, byTool });
        if (window.__recentPlacements.length > 24) window.__recentPlacements.shift();
    });

    /**
     * 撤销"本次双击顺带落下"的图元，返回被撤掉的数量。
     * ★ 判据用「是否由工具栏放置」+「时间窗」，不用距离：
     *   实测工具放置走的是"幽灵落定"，落点可能与鼠标点差出上百像素
     *   （幽灵停在它上一次跟到的位置），按距离清理会漏。
     */
    window.__cancelPlacementsOfThisGesture = function (localX, localY) {
        const now = Date.now();
        let removed = 0;
        for (const r of window.__recentPlacements || []) {
            if (!r.byTool || !r.at) continue;
            if (now - r.at > RECENT_MS) continue;
            const cell = graph.getCellById ? graph.getCellById(r.id) : null;
            if (cell) { graph.removeCell(cell); removed++; }
            r.at = 0;   // 标记已处理，防重复
        }
        if (removed > 0) {
            // 撤销同时解除待放置态：用户双击导线的意图是"放 T 节点"，不是继续掉元件
            window._pendingComponentType = null;
            const container = graph.container || document.getElementById("container");
            if (container) container.style.cursor = "default";
            postToHost({
                type: "statusNotice",
                message: `已按「双击导线 = 放 T 节点」处理，撤销了本次双击顺带落下的 ${removed} 个元件（待放置态已退出）`,
            });
        }
        return removed;
    };
})();

// 双击事件彻底解耦 (尺寸标注改文字 vs 电缆定义 vs 电气导线打T节点)
graph.on("edge:dblclick", ({ edge, e }) => {
    // 阻止原生事件冒泡
    e.stopPropagation();

    // ★★ 双击落在**标签**上 = 改标签文本，绝不是插 T 节点（用户反馈）
    if (e && e.target && e.target.closest && e.target.closest(".x6-edge-label")) {
        window.editEdgeLabelAtPoint(edge, e.target);
        return;
    }

    // 如果是尺寸标注线，只改尺寸文字，绝不生成 T 节点
    if (edge.shape === 'dimension-edge' || edge.data?.isDimension) {
        const currentLabels = edge.getLabels();
        const currentText = edge.data?.customText ||
            (currentLabels[0]?.attrs?.label?.text) ||
            `${edge.data?.measuredDistance || 0} mm`;

        const newVal = prompt("修改工程尺寸标注内容 (支持公差，如: 85±0.2 或 R15):", currentText);
        if (newVal !== null && newVal.trim() !== "") {
            const val = newVal.trim();
            // ★ 合并式写回：整体替换会丢掉 isDimension / measuredDistance，
            //   导致该标注不再被 refreshDimensionLabels 识别与刷新
            const dimData = edge.getData() || {};
            dimData.customText = val;
            dimData.isDimension = true;
            dimData.dimTextLocked = true;   // ★ 用户定制文字后，自动刷新不再覆盖
            edge.setData(dimData);
            edge.setLabels([
                {
                    attrs: {
                        label: { text: val }
                    }
                }
            ]);
            postToHost({ type: "statusNotice", message: `尺寸标注已更新为: ${val}` });
        }
        return; 
    }

    // ★ 电缆 → 插入 / 编辑电缆定义（**仅系统图**）。
    //   ★ 2026-10-25 用户定版：原理图双击导线 = 放 T 节点（哪怕导线上带了电缆定义/spec），
    //     只有系统图（CURRENT_SHEET_KIND === "system"）双击电缆才进电缆定义编辑器。
    //     旧实现不判图纸类型 ⇒ 原理图导线因携带 cableSpec 被误分流成"插电缆标识"。
    if (window.CURRENT_SHEET_KIND === "system" && window.isCableEdge(edge)) {
        window.editCableDefinition(edge);
        return;
    }

    // 只有点击真实的电气导线时，才生成 T 节点（并打断原导线、两段分别接到 T 节点主线上）
    const p = graph.clientToLocal(e.clientX, e.clientY);
    // ★ 双击优先：先撤掉这次双击顺带落下的元件（典型：中断点工具待放置态下的两个大箭头）
    if (typeof window.__cancelPlacementsOfThisGesture === "function") {
        window.__cancelPlacementsOfThisGesture(p.x, p.y);
    }
    const dot = window.breakWireWithTNode(edge, p.x, p.y);
    if (!dot) return;

    try {
        const selection = graph.getPlugin('selection');
        if (selection && selection.cleanSelection) selection.cleanSelection();
        graph.select(dot);
        window.lastSelectedCell = dot;
    } catch (err) { }

    postToHost({
        type: "statusNotice",
        message: "已在导线上生成 T 型节点并接通两段导线 (按 Tab 键可旋转方向)"
    });
});

// ★ 导线/电缆标签上的双击 = 导线/电缆本体上的双击（兜底通道）
//   电缆定义没有可见边框，只有"透明命中矩形 + 文字"，而它恰好压在导线上；
//   X6 的标签 mousedown 会 stopPropagation，被标签接住的双击就永远到不了
//   edge:dblclick。
//   这里在捕获阶段先接住落在标签上的双击，按标签所属连线走**同一套分流**：
//     · 电缆 → 打开电缆定义编辑器（不再打断成 T 节点，也不再复制出一段电缆定义）
//     · 导线 → 打断插 T 节点
function findEdgeByLabelElement(labelEl) {
    if (!labelEl || typeof graph.getEdges !== "function") return null;
    const edges = graph.getEdges() || [];
    for (let i = 0; i < edges.length; i++) {
        const e = edges[i];
        let v = null;
        try { v = graph.findViewByCell(e); } catch (err) { v = null; }
        if (v && v.container && v.container.contains(labelEl)) return e;
    }
    return null;
}

(function bindEdgeLabelDblClickFallthrough() {
    const host = graph.container || document.getElementById("container");
    if (!host) return;
    host.addEventListener("dblclick", (ev) => {
        const t = ev.target;
        const labelEl = (t && t.closest) ? t.closest(".x6-edge-label") : null;
        if (!labelEl) return;
        const edge = findEdgeByLabelElement(labelEl);
        if (!edge || !edge.isEdge || !edge.isEdge()) return;

        // 尺寸标注线走"改文字"分支，不插 T 节点
        const d = (edge.getData && edge.getData()) || {};
        if (edge.shape === "dimension-edge" || d.isDimension) return;

        // ★★ 电缆 → 电缆定义（仅系统图；原理图双击标签=改线号文本，双击导线=放 T 节点）
        if (window.CURRENT_SHEET_KIND === "system" && window.isCableEdge(edge)) {
            window.editCableDefinition(edge);
            ev.stopPropagation();
            return;
        }

        // ★★ 双击导线标签 = 修改标签文本（线号），绝不是插入 T 节点（用户反馈）
        window.editEdgeLabelAtPoint(edge, labelEl);
        ev.stopPropagation();
    }, true);
})();

// ★ 双击导线标签的就地编辑：改 data.wireNumber 并重刷标签（保留用户拖过的标签位置）
window.editEdgeLabelAtPoint = function (edge, labelEl) {
    if (!edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return false;
    const data = edge.getData() || {};
    let cur = "";
    try {
        const labels = edge.getLabels ? edge.getLabels() : [];
        cur = (labels[0] && labels[0].attrs && labels[0].attrs.label && labels[0].attrs.label.text) || "";
    } catch (err) { cur = ""; }
    if (!cur) cur = data.wireNumber || "";

    let val = null;
    try { val = window.prompt("修改导线标签文本（线号）：", String(cur)); } catch (err) { val = null; }
    if (val === null) return false;              // 取消 → 不动
    val = String(val).trim();
    if (!val || val === String(cur)) return false;

    // 走统一回写：data.wireNumber + applyWireLabel（保留拖动位置）
    if (typeof window.updateEdgeWireNumber === "function") {
        window.updateEdgeWireNumber(edge.id, val);
    } else {
        edge.setData(Object.assign({}, edge.getData() || {}, { wireNumber: val }));
        if (typeof applyWireLabel === "function") applyWireLabel(edge, val);
        else edge.setLabels(wireLabel(val));
    }
    postToHost({ type: "statusNotice", message: "导线标签已更新为: " + val });
    postToHost({
        type: "edgeSelected",
        id: edge.id,
        wireNumber: val,
        labelMode: (edge.getData() || {}).labelMode || "center",
        labelPosRatio: (edge.getData() || {}).labelPosRatio !== undefined ? (edge.getData() || {}).labelPosRatio : 0.5,
    });
    return true;
};


// ★★ 通用「导线中途打断」算法（T 节点 / 端子排穿越线共用同一份）
//
//   把一根导线在 (x,y) 处**真的断开成两段**，再用一个"两端口元件"（T 节点 /
//   端子）把两段接起来 —— 这样电气网表里才真的是"串进去一个元件"。
//   ★ 只把元件"浮"在导线上是**假连接**：原导线照样直通，两端根本没进元件。
//     （这就是"划线端子没有打断导线使用端子连接"的根因。）
//
//   端口约定：portMin = 主轴坐标**较小**那一侧的端口 id；portMax = 较大那一侧。
//     · TNode    ：1 = 主线小侧（左 / 上），2 = 主线大侧（右 / 下）
//                  —— 见 2.symboldef.js 的 TNODE_DIRECTIONS，四个方向都满足
//     · Terminal ：vertical → 1=(10,0) 上 / 2=(10,20) 下
//                  horizontal → 1=(0,10) 左 / 2=(20,10) 右
//                  —— 见 TERMINAL_DIRECTIONS，同样满足


// 判定导线在 (x,y) 附近的**实际走向**：返回 "horizontal" | "vertical"
//   ★ 不能只看端点主轴：manhattan 走线可能"横向进线 → 竖向走一段 → 横向出线"，
//     端点主轴和被点线段的方向可以完全相反。所以先按"离该点最近的声明线段"判，
//     再用**真实渲染路径**校正一次。
window.wireAxisAtPoint = function (edge, x, y) {
    if (!edge || (typeof edge.isEdge === "function" && !edge.isEdge())) return "horizontal";
    const sp = edge.getSourcePoint ? edge.getSourcePoint() : null;
    const tp = edge.getTargetPoint ? edge.getTargetPoint() : null;
    let horizontal = true;
    if (sp && tp) horizontal = Math.abs(tp.x - sp.x) >= Math.abs(tp.y - sp.y);

    const nearestAxis = (pts, init) => {
        let bestDist = Infinity;
        let axis = init;
        for (let i = 0; i + 1 < pts.length; i += 1) {
            const a = pts[i], b = pts[i + 1];
            const abx = b.x - a.x, aby = b.y - a.y;
            const len2 = abx * abx + aby * aby || 1;
            let t = ((x - a.x) * abx + (y - a.y) * aby) / len2;
            t = Math.max(0, Math.min(1, t));
            const d = Math.hypot(x - (a.x + t * abx), y - (a.y + t * aby));
            if (d < bestDist) { bestDist = d; axis = Math.abs(abx) >= Math.abs(aby); }
        }
        return axis;
    };

    const verts = (edge.getVertices && edge.getVertices()) || [];
    horizontal = nearestAxis([sp, ...verts, tp].filter(Boolean), horizontal);
    try {
        if (typeof window.edgeWorldPolyline === "function") {
            const pts = window.edgeWorldPolyline(edge);
            if (pts && pts.length > 1) horizontal = nearestAxis(pts, horizontal);
        }
    } catch (err) { /* 渲染路径不可用 → 用声明折线的判定 */ }
    return horizontal ? "horizontal" : "vertical";
};

// 在 (x,y) 处把 edge 打断成两段，分别接到 node 的 portMin / portMax
//   返回 { before, after, axis }；未打断返回 null
//   opts.snap === false → 打断点**不吸附网格**（划线端子用：必须精确落在交点上）
window.splitWireAtPoint = function (edge, x, y, node, portMin, portMax, opts) {
    if (!graph || !edge || typeof edge.isEdge !== "function" || !edge.isEdge()) return null;
    if (!node || !node.id) return null;
    // ★ 存活校验：拿不到 / 已不是同一对象 → 说明它已经被打断过了。
    //   （不能用 edge.graph / edge.getGraph()：本版 X6 没有这两个成员）
    if (typeof graph.getCellById !== "function" || graph.getCellById(edge.id) !== edge) return null;

    const pMin = portMin || "1";
    const pMax = portMax || "2";
    const doSnap = !(opts && opts.snap === false);
    const snappedX = doSnap ? window.snapToGridStep(x) : x;
    const snappedY = doSnap ? window.snapToGridStep(y) : y;
    const axis = window.wireAxisAtPoint(edge, snappedX, snappedY);
    const horizontal = axis === "horizontal";

    const srcTerminal = edge.getSource ? edge.getSource() : null;
    const tgtTerminal = edge.getTarget ? edge.getTarget() : null;
    if (!srcTerminal || !tgtTerminal) return null;

    // ★ 深拷贝必须容错：任一 getter 返回 undefined 时 JSON.parse(JSON.stringify(undefined))
    //   会抛 "undefined is not valid JSON"，把整个打断流程中断在半路。
    const safeClone = (v, fallback) => {
        try { return JSON.parse(JSON.stringify(v === undefined || v === null ? fallback : v)); }
        catch (e) { return fallback; }
    };
    const lineAttrs = safeClone(edge.getAttrs ? edge.getAttrs() : (edge.attrs || {}), {});
    const edgeLabels = safeClone(edge.getLabels ? edge.getLabels() : [], []);
    const edgeData = safeClone(edge.getData ? edge.getData() : (edge.data || {}), {});
    const router = edge.getRouter ? edge.getRouter() : undefined;
    const connector = edge.getConnector ? edge.getConnector() : undefined;
    const zIndex = edge.getZIndex ? edge.getZIndex() : 10;

    const sp = edge.getSourcePoint ? edge.getSourcePoint() : null;
    const tp = edge.getTargetPoint ? edge.getTargetPoint() : null;
    const verts = (edge.getVertices && edge.getVertices()) || [];
    // 判断 source 端是否在主轴的"小侧"（左 / 上）
    const srcIsFirst = (sp && tp) ? (horizontal ? sp.x <= tp.x : sp.y <= tp.y) : true;
    const snapAxis = horizontal ? snappedX : snappedY;

    // 拐点按"属于 source 侧 / target 侧"分成两组（getVertices() 本身就是源→目标路径序）
    const beforeVerts = [];
    const afterVerts = [];
    verts.forEach(v => {
        const a = horizontal ? v.x : v.y;
        const onSourceSide = srcIsFirst ? (a < snapAxis) : (a > snapAxis);
        (onSourceSide ? beforeVerts : afterVerts).push({ x: v.x, y: v.y });
    });

    // ★ 2026-10-28 修「放置 T 节点后导线上出现箭头」：
    //   X6 的边**默认带 targetMarker（箭头）**，本文件其它所有 addEdge 处
    //   （1.graph.js:948 / 10.placement.js:320,477 / 13.systemdef.js:1158,1974）
    //   都显式写了 targetMarker: null。唯独这里只深拷贝原边 attrs：
    //   原边若从未显式写过该键，新边就会落回 X6 默认值 ⇒ 打断后两段都长出箭头。
    //   处理：克隆后若**没有显式 marker**就补 null；原边显式配了 marker
    //   （如测量线 Dimension 的粉色箭头）则原样保留，避免误删。
    const cloneLineAttrs = () => {
        const cloned = JSON.parse(JSON.stringify(lineAttrs));
        cloned.line = cloned.line || {};
        if (cloned.line.targetMarker === undefined || cloned.line.targetMarker === null) {
            // 显式写 null 才能压住 X6 默认箭头（undefined 会被当"未设置"）
            cloned.line.targetMarker = null;
        }
        if (cloned.line.sourceMarker === undefined) {
            cloned.line.sourceMarker = null;
        }
        return cloned;
    };

    const mkSegment = (source, target, segVerts) => graph.addEdge({
        source: source,
        target: target,
        vertices: segVerts,
        router: router,
        connector: connector,
        zIndex: zIndex,
        attrs: cloneLineAttrs(),
        labels: JSON.parse(JSON.stringify(edgeLabels)),
        data: JSON.parse(JSON.stringify(edgeData)),
    });

    // ★ 端口要跟几何对得上：小侧那一段接 portMin，大侧那一段接 portMax。
    //   （老实现写死"source → 端口 1"，当 source 恰好在**大侧**时两段会互相穿越。）
    const firstPort = { cell: node.id, port: srcIsFirst ? pMin : pMax };
    const secondPort = { cell: node.id, port: srcIsFirst ? pMax : pMin };

    const before = mkSegment(srcTerminal, firstPort, beforeVerts);
    const after = mkSegment(secondPort, tgtTerminal, afterVerts);

    edge.remove();

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    return { before: before, after: after, axis: axis };
};


// 双击导线放 T 节点：在点击处打断原导线，生成 T 节点，
// 并把断开的两段分别接到 T 节点主线两端（端口 1 / 2，分支口为 3）。
//
//   ★ 谁走这里？只有"导线"（电气图 / 布局图里的普通连线）。
//     "电缆"（系统图连线 / 已带电缆定义的导线）双击走 `editCableDefinition`，
//     见上面的 `window.isCableEdge`。电缆要插 T 节点请用右键菜单
//     「⊞ 在此打断插入 T 型节点」。
//
//   ★ 健壮性（历史坑，别再拆掉）：
//       1) 双击可能连发（多击 / 合成事件）：第二次拿到的 edge 已被上一轮 remove()，
//          edge.getData() 变 undefined → JSON.parse(JSON.stringify(undefined)) 抛
//          SyntaxError，把"打断导线 + 接 T 节点"中断在半路，视觉上就是"没插进去"。
//       2) 导线可点区域只有 10 个图形单位宽，系统图自动适配后常缩到 40%~60%，
//          屏幕上只剩 4~6px —— 很难双击到。（已在 1.graph.js 里把命中带加宽到 16）

window.breakWireWithTNode = function (edge, rawX, rawY) {
    if (!graph || !edge || !edge.isEdge || !edge.isEdge()) return null;

    // ★ 存活校验：graph.getCellById(...) 不存在 / 已不是同一对象 → 说明它已经被打断过了。
    //   （不能用 edge.graph / edge.getGraph()：本版 X6 没有这两个成员）
    //   反向验证过：去掉这一段后，对已打断的导线重复调用会**悄悄多长出一个 T 节点**
    //   （双击连发时用户就会看到"凭空多出两个 T 节点"）。
    if (typeof graph.getCellById !== "function" || graph.getCellById(edge.id) !== edge) {
        return null;
    }

    const snappedX = window.snapToGridStep(rawX);
    const snappedY = window.snapToGridStep(rawY);

    // 1. 判定导线走向（水平 / 垂直）—— 抽到 wireAxisAtPoint，与划线端子共用
    const axis = window.wireAxisAtPoint(edge, snappedX, snappedY);

    // 2. 生成 T 节点（默认 bottom = 水平主线）
    const dot = window.createJunctionDotAt(snappedX, snappedY);
    if (!dot) return null;
    // 兜底的小圆点没有端口，无法接线 —— 维持旧的"只放在导线上"行为
    if (dot.shape !== "electrical-symbol" || dot.data?.symbolType !== "TNode") return dot;

    // 3. 垂直导线 → 旋转到主线为垂直的方向（left：主线竖直、分支朝左）
    if (axis === "vertical" && window.rotateTNode) {
        let guard = 0;
        while ((dot.getData()?.direction || "bottom") !== "left" && guard++ < 4) {
            window.rotateTNode(dot);
        }
    }

    // 4. 打断原导线，两段分别接到 T 节点主线两端（1 = 左/上，2 = 右/下）
    window.splitWireAtPoint(edge, snappedX, snappedY, dot, "1", "2");

    return dot;
};


// ★ 图纸类型（sheetKind）与符号库强限定
//   schematic = 电气图（仅电气符号）/ graphic = 布局图（仅图形符号）/ system = 系统图（仅系统符号）
//   图框 / 封面 / 目录与图纸内容无关 —— 三种图纸都放行。
//   WPF 侧在切换图纸、新建系统图后调用 window.setSheetKind(...) 下发当前类型。

window.CURRENT_SHEET_KIND = "schematic";

window.SHEET_KIND_LABEL = { schematic: "电气图", graphic: "布局图", system: "系统图" };
window.SYMBOL_KIND_LABEL = { schematic: "电气符号", graphic: "图形符号", system: "系统符号" };

// 符号类型 → 所属符号库种类（与 WPF ElectricalCatalog.ResolveKindOfType 的规则保持一致）
//   ★ 优先级：宿主符号库清单声明的 kind（JSON 驱动） > Id 前缀规则（兜底，保持向后兼容）
window.__symbolKindOf = function (type) {
    var t = String(type || "");
    var st = window.SYMBOL_LIBRARY_STATE;
    if (st && st.kindOverrides && Object.prototype.hasOwnProperty.call(st.kindOverrides, t)) {
        // 与 C# ElectricalCatalog.NormalizeKind 对齐：非法值一律回落电气图
        var declared = st.kindOverrides[t];
        return (declared === "graphic" || declared === "system") ? declared : "schematic";
    }
    if (t.indexOf("Sys_") === 0) return "system";
    if (t.indexOf("Graph_") === 0 || t.indexOf("Panel_") === 0 || t.indexOf("Physical_") === 0) return "graphic";
    return "schematic";
};

// 图框 / 封面 / 目录：与图纸内容无关，三种图纸通用
window.__FRAME_SYMBOL_TYPES = {
    A3_Landscape: 1, Sheet_A3_Landscape: 1, Project_Cover: 1, Directory_Page: 1,
    A4_Landscape: 1, A2_Landscape: 1,
};

// ★ 工程表格表单（EPLAN *.f26，9 张）：同样与图纸内容无关，三图通用。
//   与 1.graph.js 的注册表同源，禁止逐条手抄（契约 verify-tableforms-contract.js 守着）。
(window.ELECTRICAL_TABLE_FORMS || []).forEach(function (f) {
    if (f && f.symbolType) window.__FRAME_SYMBOL_TYPES[f.symbolType] = 1;
});

// ★ 命名归一化辅助（修「图框文本双击无法编辑」的根因）
//   SYMBOL_DEFS 与落库数据用的是 "A3_Landscape" / "Project_Cover" / "Directory_Page"，
//   而 5.interactions.js 的双击分支长期只认 "Sheet_A3_Landscape" / "Sheet_Project_Cover"
//   / "Sheet_Directory_Page" —— 这套名字在图里根本不存在，三个分支全是死代码，
//   双击标题栏文字没有任何反应。这里统一按「可选 Sheet_ 前缀」匹配两种命名。
window.__isTitleFrameSymbolType = function (type) {
    const t = String(type || "");
    if (!t) return false;
    return /^(Sheet_)?A[0-9]+_Landscape$/.test(t);
};
window.__isCoverSheetSymbolType = function (type) {
    const t = String(type || "");
    return t === "Project_Cover" || t === "Sheet_Project_Cover";
};
window.__isDirectorySheetSymbolType = function (type) {
    const t = String(type || "");
    return t === "Directory_Page" || t === "Sheet_Directory_Page";
};

// 找当前画布上的「标题栏图框」节点（封面/目录/表单的 selector 体系不同，不算）
window.__findTitleBlockFrameNode = function () {
    return graph.getNodes().find(function (n) {
        const d = (n.getData && n.getData()) || n.data || {};
        if (window.__isTableFormSymbolType && window.__isTableFormSymbolType(d.symbolType)) return false;
        return window.__isTitleFrameSymbolType(d.symbolType);
    }) || null;
};

// 按「文本内容 + 绝对坐标就近」反查 selector：多个字段文本相同时不猜第一个，
// 用 text 元素自身的 x/y 与 attr 绝对坐标比距离取最近（X6 会把 attr 的 x/y 写到元素上）
window.__matchSelectorByText = function (node, textElement) {
    const attrs = node.getAttrs ? node.getAttrs() : (node.attrs || {});
    const clicked = String(textElement.textContent || "");
    let fallback = null;
    const candidates = [];
    Object.keys(attrs).forEach(function (sel) {
        const a = attrs[sel];
        if (a && typeof a.text === "string" && a.text === clicked) {
            candidates.push([sel, a]);
            if (!fallback) fallback = sel;
        }
    });
    if (candidates.length <= 1) return fallback;
    const tx = parseFloat(textElement.getAttribute("x"));
    const ty = parseFloat(textElement.getAttribute("y"));
    let best = null, bestD = Infinity;
    candidates.forEach(function (pair) {
        const a = pair[1];
        const d = Math.hypot((Number(a.x) || 0) - tx, (Number(a.y) || 0) - ty);
        if (d < bestD) { bestD = d; best = pair[0]; }
    });
    return best || fallback;
};

// ★ 与图纸类型无关的"通用符号"：图框类 + 说明文本 + 电缆标记 + 接线件。
//   说明文本与电缆标记三图通用（系统图需要"电缆标记文本"，见需求）。
//   ★ TNode（T 型接线节点）：它是**导线自己的接线产物**，不是"电气符号库里的元件"。
//     双击系统图上的电缆同样要能打 T 节点（用户需求），若把它按
//     __symbolKindOf() 的前缀规则归到 schematic，任何"图纸-符号种类"一致性校验
//     都会把它判为非法。归到通用符号即可，三种图纸一律放行。
window.__COMMON_SYMBOL_TYPES = Object.assign({
    TextNote: 1, Cable_Marker: 1, TNode: 1, JunctionDot: 1, Corner: 1,
    // ★ EPLAN 级「工程标注 / 连接」图元：电缆定义线 / 电位定义点 / 设备连接点。
    //   它们是**画图辅助标注**而不是某一类专业符号（电缆定义线要横跨系统图上的
    //   动力回路、电位定义点三图都可能出现），因此三图通用；与 C# 侧
    //   ElectricalCatalog._commonTypes 必须保持一致。
    Cable_Definition_Line: 1, Potential_Definition_Point: 1, Potential_Connection_Point: 1, Device_Connection_Point: 1,
    // ★ 导线级连接件（与 TNode / JunctionDot / Corner 同类）：都是"导线自己的
    //   接线产物"而不是某一类专业元件 —— 连接分线器 T / 十字、跳线、十字接头、
    //   导线跨越跳线、电缆屏蔽层，三图通用（系统图上的电缆同样要分线/跨接/屏蔽）。
    //   与 C# 侧 ElectricalCatalog._commonTypes 必须保持一致。
    Line_Splitter_T: 1, Line_Splitter_Cross: 1, Jumper_Marker_Arrow: 1,
    Diagonal_Cross_Joint: 1, Wire_Jumper: 1, Cable_Shielding: 1,
}, window.__FRAME_SYMBOL_TYPES);

window.__isFrameSymbolType = function (type) {
    return !!window.__FRAME_SYMBOL_TYPES[String(type || "")];
};

window.__isCommonSymbolType = function (type) {
    return !!window.__COMMON_SYMBOL_TYPES[String(type || "")];
};

// 该符号能否放到指定图纸上（不传 sheetKind 时取当前图纸）
window.__isSymbolAllowedOnSheet = function (type, sheetKind) {
    if (!type) return false;
    if (window.__isCommonSymbolType(type)) return true;
    var kind = sheetKind || window.CURRENT_SHEET_KIND || "schematic";
    return window.__symbolKindOf(type) === kind;
};

// 放置被拒绝时统一的状态提示文案
window.__sheetRejectMessage = function (type) {
    var sheetLabel = window.SHEET_KIND_LABEL[window.CURRENT_SHEET_KIND] || "当前图纸";
    var wantLabel = window.SYMBOL_KIND_LABEL[window.CURRENT_SHEET_KIND] || "对应类型符号";
    var gotLabel = window.SYMBOL_KIND_LABEL[window.__symbolKindOf(type)] || "其它类型符号";
    return "放置被拒绝：当前是【" + sheetLabel + "】，只能放置" + wantLabel +
        "（「" + type + "」属于" + gotLabel + "）";
};

window.setSheetKind = function (kind) {
    var k = (kind === "graphic" || kind === "system") ? kind : "schematic";
    var changed = window.CURRENT_SHEET_KIND !== k;
    window.CURRENT_SHEET_KIND = k;
    // 换了图纸类型 → 之前挂起的待放置元件立即失效（否则会跨类型落到新图纸上）
    if (changed && window._pendingComponentType) {
        if (typeof window.cancelPendingComponent === "function") window.cancelPendingComponent();
    }
    return k;
};

//  点选放置
window._pendingComponentType = null;

window.setPendingComponent = function (type) {
    // ★ 强限定：图纸类型必须与符号种类一致，否则拒绝进入放置模式
    if (!window.__isSymbolAllowedOnSheet(type, window.CURRENT_SHEET_KIND)) {
        if (typeof postToHost === "function") {
            postToHost({ type: "statusNotice", message: window.__sheetRejectMessage(type) });
        }
        return false;
    }
    window._pendingComponentType = type;
    container.style.cursor = "crosshair"; // 视觉提示：进入放置模式
    return true;
};

window.cancelPendingComponent = function () {
    window._pendingComponentType = null;
    container.style.cursor = "default";
};

// 按 Esc 取消待放置模式
window.addEventListener("keydown", e => {
    if (e.key === "Escape") {
        if (window._pendingComponentType) window.cancelPendingComponent();
        if (window._pendingGlandSide && typeof window.setGlandPlacementMode === "function") {
            window.setGlandPlacementMode(null);
            if (typeof postToHost === "function") postToHost({ type: "statusNotice", message: "已退出放置端口模式" });
        }
    }
});

function scaleFontSize(node, factor) {
    const attrs = { ...(node.attrs || {}) };
    if (attrs["font-size"]) {
        attrs["font-size"] = (parseFloat(attrs["font-size"]) * factor).toString();
    }
    const result = { ...node, attrs };
    if (node.children && node.children.length) {
        result.children = node.children.map(c => scaleFontSize(c, factor));
    }
    return result;
}

window.updateTextScaleForType = function (symbolType, newScale) {
    if (SYMBOL_DEFS[symbolType]) SYMBOL_DEFS[symbolType].textScale = newScale;
    graph.getNodes().forEach(node => {
        if (node.data?.symbolType === symbolType) applyTextScale(node, newScale);
    });
};

//  旋转函数：4 个方向顺时针循环（顶点朝右 → 下 → 左 → 上），文字保持水平
//  ★ 新造型 = 等腰三角形 + 贯穿直线；端口在直线两端（隐藏），
//    水平类方向只允许左右拉线、垂直类方向只允许上下拉线（validateConnection 方向约束）
window.rotateInterruptionPoint = function (cell) {
    if (!cell || cell.data?.symbolType !== "InterruptionPoint") return;

    const data = cell.getData() || {};
    const cur = window.normalizeInterruptionDirection
        ? window.normalizeInterruptionDirection(data.direction)
        : "right";
    const order = window.INTERRUPTION_ROTATE_ORDER || ["right", "bottom", "left", "top"];
    const next = order[(order.indexOf(cur) + 1) % order.length];
    const cfg = window.INTERRUPTION_DIRECTIONS[next];

    window.mergeCellData(cell, { direction: next });

    // 切换几何与文字（markup 坐标 = 基准坐标，缩放由 contentGroup 变换承担）
    //   ★ markup 选择器已从旧的 triangle/axis 改成 arrow/stem（见 2.symboldef.js
    //     的 InterruptionPoint markup：stem=贯穿微导线 / arrow=实心三角箭头），
    //     方向表字段同步改名为 arrowD / stemD。旧写法写的是不存在的选择器，
    //     setAttrByPath 静默失败 → 方向数据变了但图形不变，表现为"Tab 旋转无效"。
    cell.setAttrByPath("arrow/d", cfg.arrowD);
    cell.setAttrByPath("stem/d", cfg.stemD);
    cell.setAttrByPath("label/x", cfg.label.x);
    cell.setAttrByPath("label/y", cfg.label.y);
    cell.setAttrByPath("label/textAnchor", cfg.label.anchor);
    cell.setAttrByPath("ref/x", cfg.ref.x);
    cell.setAttrByPath("ref/y", cfg.ref.y);
    cell.setAttrByPath("ref/textAnchor", cfg.ref.anchor);

    // 外框跟随新方向（横向 40×20 ↔ 纵向 20×40），并按新方向重基准化：
    // 基准尺寸/端口基准换成新方向固有值，用户缩放原样保留在缩放系数上，
    // 端口绝对坐标由 rebase 内部按「新基准 × 用户缩放」重算。
    // （★ 旧实现 resize 会被 bindSizeToScale 误判为缩放，垂直方向视觉长度被拉成 80；
    //   ★ 端口 args 必须由 rebase 最后统一写，先写自然坐标再重基准会被覆盖错乱）
    window.rebaseDirectionGeometry(cell, cfg, cfg.ports);

    // ★ Round 12：旋转后梳理越轴导线 + 按新方向重跑自动连线。
    //   旧行为只改几何/文字，不碰连线也不重连 —— 用户报障
    //   「中断点旋转后自动连线失效」（out 口被旧线占着，busyPorts 直接返回；
    //   且 autoConnectAfterManualAlign 只会把非 right 方向一律当 down 扫描）。
    if (typeof window.dropOffAxisInterruptionWires === "function") {
        window.dropOffAxisInterruptionWires(cell);
    }
    if (typeof window.autoConnectAfterManualAlign === "function") {
        window.autoConnectAfterManualAlign(cell);
    }

    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
};

//  端子旋转切换函数（垂直 ↔ 水平）
//  ★ 修复两处导致 Tab 旋转失败的问题：
//    1) TERMINAL_DIRECTIONS 是 2.symboldef.js 的文件级 const，跨文件不可见
//       → 必须用 window.TERMINAL_DIRECTIONS（否则 ReferenceError，旋转静默失败）；
//    2) 旧代码写 "leads/d"，但端子 markup 的选择器是 "leadLine"（line 元素，无 d 属性）
//       → 改为按 x1/y1/x2/y2 逐项写回，引线真正切换方向。
window.rotateTerminal = function (cell) {
    if (!cell || cell.data?.symbolType !== "Terminal") return;

    const currentDir = cell.data?.direction || "vertical";
    const nextDir = currentDir === "vertical" ? "horizontal" : "vertical";
    const cfg = window.TERMINAL_DIRECTIONS?.[nextDir];
    if (!cfg) return;

    window.mergeCellData(cell, { direction: nextDir });

    // 1. 切换贯穿引线方向（leadLine 是 line 元素：x1/y1/x2/y2）
    if (cfg.leadLine) {
        cell.setAttrByPath("leadLine/x1", cfg.leadLine.x1);
        cell.setAttrByPath("leadLine/y1", cfg.leadLine.y1);
        cell.setAttrByPath("leadLine/x2", cfg.leadLine.x2);
        cell.setAttrByPath("leadLine/y2", cfg.leadLine.y2);
    }

    // 2. 更新三行文字位置（端子排代号 / 端子号 / 工艺功能），永远保持水平可读
    if (cfg.label) {
        cell.setAttrByPath("label/x", cfg.label.x);
        cell.setAttrByPath("label/y", cfg.label.y);
        cell.setAttrByPath("label/textAnchor", cfg.label.textAnchor);
        if (cfg.label.dominantBaseline) cell.setAttrByPath("label/dominantBaseline", cfg.label.dominantBaseline);
    }
    if (cfg.stripTag) {
        cell.setAttrByPath("stripTag/x", cfg.stripTag.x);
        cell.setAttrByPath("stripTag/y", cfg.stripTag.y);
        cell.setAttrByPath("stripTag/textAnchor", cfg.stripTag.textAnchor);
    }
    if (cfg.funcTag) {
        cell.setAttrByPath("funcTag/x", cfg.funcTag.x);
        cell.setAttrByPath("funcTag/y", cfg.funcTag.y);
        cell.setAttrByPath("funcTag/textAnchor", cfg.funcTag.textAnchor);
    }

    // 3. 换方向后重基准化：端口基准换成新方向自然坐标，用户缩放保留，
    //    端口绝对坐标由 rebase 内部按「新基准 × 用户缩放」最后统一写回
    //    （★ 不要先 portProp 写自然坐标 —— 缩放过的节点会被写回错误位置）
    window.rebaseDirectionGeometry(cell, cfg, cfg.ports);

    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
};

//  T 节点方向旋转控制器 
window.rotateTNode = function (cell) {
    if (!cell || cell.data?.symbolType !== "TNode") return;

    const dirs = ["bottom", "left", "top", "right"];
    const currentDir = cell.data?.direction || "bottom";
    const nextDir = dirs[(dirs.indexOf(currentDir) + 1) % 4];
    const cfg = TNODE_DIRECTIONS[nextDir];

    window.mergeCellData(cell, { direction: nextDir });

    // 1. 切换 T 型线路径
    cell.setAttrByPath("lines/d", cfg.linesD);

    // 2. 动态迁移 3 个端子的物理坐标（分组保持 aux_port 隐藏不变）
    cfg.ports.forEach(p => {
        cell.portProp(p.id, "args", { x: p.x, y: p.y });
    });

    // ★ 换方向后重基准化：端口基准换成新方向自然坐标，用户缩放保留
    window.rebaseDirectionGeometry(cell, { width: 20, height: 20 }, cfg.ports);

    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
};

// ★ 2026-10-31（用户报障"dir=top 的 T 节点载图后图形/端口仍是向下"）：
//   T 节点方向**按 data.direction 一次设到位** —— rotateTNode（Tab 切换）与
//   loadDiagram 水合共用本函数。根因：蓝图/存盘在 loadDiagram **之前**就把
//   direction 预写进 data，2a 旋转循环见"方向已一致"直接跳过，而载图水合
//   此前只补了 Corner（hydrateCornerDirection）—— TNode 图形/端口停在默认
//   bottom（用户实测：0V 母排 dir=top 的 T 分支朝上接线、图形却画朝下）。
window.applyTNodeDirection = function (cell, dir) {
    if (!cell || ((cell.getData && cell.getData()) || cell.data || {}).symbolType !== "TNode") return false;
    const cfg = (window.TNODE_DIRECTIONS || {})[dir];
    if (!cfg) return false;
    window.mergeCellData(cell, { direction: dir });
    try { cell.setAttrByPath("lines/d", cfg.linesD); } catch (e) { }
    cfg.ports.forEach(function (p) {
        try { cell.portProp(p.id, "args", { x: p.x, y: p.y }); } catch (e) { }
    });
    try { window.rebaseDirectionGeometry(cell, { width: 20, height: 20 }, cfg.ports); } catch (e) { }
    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
    return true;
};

/** 水合：按 data.direction 把 T 节点图形/端口设到位（不切换方向）。loadDiagram 4a 迁移段调用。 */
window.hydrateTNodeDirection = function (cell) {
    if (!cell || ((cell.getData && cell.getData()) || cell.data || {}).symbolType !== "TNode") return false;
    const d = ((cell.getData && cell.getData()) || cell.data || {}).direction || "bottom";
    return window.applyTNodeDirection(cell, d);
};

// ★ 2026-10-31：端子方向水合（与 TNode 同根因 —— 存盘 dir=horizontal 的端子
//   载图后引线/文字停在 vertical 默认形态）。
window.applyTerminalDirection = function (cell, dir) {
    if (!cell || ((cell.getData && cell.getData()) || cell.data || {}).symbolType !== "Terminal") return false;
    const cfg = (window.TERMINAL_DIRECTIONS || {})[dir];
    if (!cfg) return false;
    window.mergeCellData(cell, { direction: dir });
    try {
        if (cfg.leadLine) {
            cell.setAttrByPath("leadLine/x1", cfg.leadLine.x1);
            cell.setAttrByPath("leadLine/y1", cfg.leadLine.y1);
            cell.setAttrByPath("leadLine/x2", cfg.leadLine.x2);
            cell.setAttrByPath("leadLine/y2", cfg.leadLine.y2);
        }
        ["label", "stripTag", "funcTag"].forEach(function (k) {
            if (!cfg[k]) return;
            Object.keys(cfg[k]).forEach(function (a) {
                try { cell.setAttrByPath(k + "/" + a, cfg[k][a]); } catch (e) { }
            });
        });
    } catch (e) { }
    try { window.rebaseDirectionGeometry(cell, cfg, cfg.ports); } catch (e) { }
    return true;
};

/** 水合：按 data.direction 把端子图形/端口/文字设到位（不切换方向）。 */
window.hydrateTerminalDirection = function (cell) {
    if (!cell || ((cell.getData && cell.getData()) || cell.data || {}).symbolType !== "Terminal") return false;
    const d = ((cell.getData && cell.getData()) || cell.data || {}).direction || "vertical";
    return window.applyTerminalDirection(cell, d);
};

//  EPLAN 拐角 (Corner) 方向旋转控制器 —— 5 个正交方向循环
//    topLeft(上→右) → topRight(上→左) → bottomRight(左→上) → bottomLeft(右→下) → leftBottom(左→下)
//  ★ leftBottom 是后补的第 5 向：4 个原始方向只覆盖 {上,右}{上,左}{左,上}{右,下}，
//    缺"导线自左来、末端折向下"这一组 —— 而母线末端收口正需要它。
/**
 * ★ 2026-10-26（用户立项实现"Corner per-dir 端口水合"）：方向 → 图形/端口一次到位。
 *   rotateCorner（Tab 切换）与 loadDiagram 水合共用本函数 —— **端口由 direction 直接决定**，
 *   不再依赖"水合后靠 2a 循环 rotateCorner 转到位"（旧路会造成方向数据与图形几何不同源）。
 *   rebase 幂等（固定 20×20 + 显式端口坐标）⇒ 一次到位 ≡ 循环旋转 N 次的终态。
 */
window.applyCornerDirection = function (cell, dir) {
    if (!cell) return false;
    const cfg = (window.CORNER_DIRECTIONS || {})[dir];
    if (!cfg) return false;
    window.mergeCellData(cell, { direction: dir });
    try { cell.setAttrByPath("cornerLine/d", cfg.d); } catch (e) { }
    cfg.ports.forEach(function (p) {
        try { cell.portProp(p.id, "args", { x: p.x, y: p.y }); } catch (e) { }
    });
    try { window.rebaseDirectionGeometry(cell, { width: 20, height: 20 }, cfg.ports); } catch (e) { }
    return true;
};

/** 水合：按 data.direction 把图形/端口设到位（不切换方向）。loadDiagram 4a 迁移段调用。 */
window.hydrateCornerDirection = function (cell) {
    if (!cell || (cell.getData && cell.getData() || cell.data || {}).symbolType !== "Corner") return false;
    const d = ((cell.getData && cell.getData()) || cell.data || {}).direction || "topLeft";
    return window.applyCornerDirection(cell, d);
};

window.rotateCorner = function (cell) {
    if (!cell || cell.data?.symbolType !== "Corner") return;

    const dirs = ["topLeft", "topRight", "bottomRight", "bottomLeft", "leftBottom"];
    const currentDir = cell.data?.direction || "topLeft";
    const nextDir = dirs[(dirs.indexOf(currentDir) + 1) % dirs.length];
    if (!window.applyCornerDirection(cell, nextDir)) return;

    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
};

// 键盘事件：Tab 键旋转元件方向
// ★ 需求：所有元件都要支持 Tab 键旋转方向。
//   带"方向定义"的元件（触点/线圈/端子/中断点/T 节点/拐角/指示灯/接触器/
//   连接分线器 T/十字/跳线/十字接头）走各自的方向切换，
//   其余任何元件统一走 X6 原生 90° 旋转（正交、保持中心、文字永远正立），真正做到无一例外。
function rotateByTab(cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    if (cell.data?.isFrame) return;

    const type = cell.data?.symbolType;

    // ★ 触点 / 线圈按"家族前缀"归类：KA_ / KM_ / KT_ / FR_ 都是继电器类。
    //   ★ Round 12 修复（用户报障："这些元件无法 Tab 旋转"）：
    //     带前缀的家族符号（KA_Relay_Coil / KA_Contact_NO / KM_Contactor_Coil /
    //     KT_Coil_OnDelay / KT_NO_OnDelay / KM_Contactor_Main …）的 markup 与
    //     裸类型 Relay_Coil / Contact_NO 并不一致（bodyRect / blade / delayArc
    //     等选择器对不上），rotateRelayCoil / rotateContact 的入口守卫只认裸
    //     类型 → 直接静默 return，Tab 按了没反应。
    //     这些符号统一改走 X6 原生 90° 旋转：几何 / 端口随节点整体旋转，
    //     文字姿态由 1.graph.js 的 contentGroup 引擎统一反向补偿保持水平。
    const isContact = /^(KA|KM|KT|FR)_(Contact|NO|NC)/.test(type || "")
        || /^(KA|KM|KT|FR)_(NO|NC)_/.test(type || "");
    const isCoil = /^(KA|KM|KT)_(Relay_Coil|Contactor_Coil|Coil_)/.test(type || "")
        || type === "KA_Relay_Coil";

    if (isContact || isCoil) {
        // 家族符号：原生正交旋转（含端口与文字 upright 补偿）
        window.rotateSelectedComponent(cell.id, 90);
    } else if (type === "Terminal") {
        window.rotateTerminal(cell);
    } else if (type === "InterruptionPoint") {
        window.rotateInterruptionPoint(cell);
    } else if (type === "TNode") {
        window.rotateTNode(cell);
    } else if (type === "Line_Splitter_T") {
        // 连接分线器（T）：3 臂方向循环
        window.rotateSplitterT(cell);
    } else if (type === "Line_Splitter_Cross") {
        // 连接分线器（十字）：4 向对称，仅推进 direction 状态
        window.rotateSplitterCross(cell);
    } else if (type === "Jumper_Marker_Arrow") {
        // 跳线：箭头朝向 4 向循环
        window.rotateJumperMarker(cell);
    } else if (type === "Diagonal_Cross_Joint") {
        // 十字接头：折线朝向 4 向循环
        window.rotateDiagonalCrossJoint(cell);
    } else if (type === "Corner") {
        window.rotateCorner(cell);
    } else if (type && type.startsWith("PilotLight_")) {
        window.rotatePilotLight(cell);
    } else {
        // 通用元件：整体正交旋转 90°
        window.rotateSelectedComponent(cell.id, 90);
    }
}
window.rotateByTab = rotateByTab;

window.addEventListener("keydown", e => {
    if (e.key !== "Tab") return;

    const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
    if (activeTag === "input" || activeTag === "textarea" || document.activeElement?.isContentEditable) return;
    if (e.ctrlKey || e.altKey || e.metaKey) return;

    // ★ 待放置幽灵优先：Tab 旋转跟随鼠标的预览元件（落定后回放该方向）
    if (window._ghostCell && graph.getCellById(window._ghostCell.id)) {
        e.preventDefault();
        rotateByTab(window._ghostCell);
        window._ghostTabCount = (window._ghostTabCount || 0) + 1;
        // ★ 2026-10-28：旋转幽灵后立即重算自动连线预览（方向变了，对齐端口也变）
        try { if (typeof window.__refreshGhostAutoConnect === "function") window.__refreshGhostAutoConnect(window._ghostCell); } catch (err) { }
        return;
    }

    // ★ 电缆定义优先：选中一根「带电缆定义的导线」时，Tab 旋转电缆定义的朝向
    //   （需求：电缆定义方向要和导线走向一致，支持 Tab 旋转）
    const isCableEdge = (c) => !!(c && c.isEdge && c.isEdge() &&
        (c.getData ? (c.getData() || {}) : {}).isIndustrialCable);
    const selectedCellsAll = (graph.getSelectedCells ? graph.getSelectedCells() : []) || [];
    const cableEdge = selectedCellsAll.find(isCableEdge) ||
        (isCableEdge(window.lastSelectedCell) ? window.lastSelectedCell : null);
    if (cableEdge && typeof window.rotateCableDefinition === "function") {
        e.preventDefault();
        window.rotateCableDefinition(cableEdge.id);
        return;
    }

    // 优先处理多选，其次处理最后选中的单个元件
    const selected = (typeof window.getSelectedNodeCells === "function")
        ? window.getSelectedNodeCells(true)
        : ((graph.getSelectedCells ? graph.getSelectedCells() : []) || []).filter(c => c.isNode && c.isNode());
    const targets = selected.length ? selected : (window.lastSelectedCell ? [window.lastSelectedCell] : []);

    const rotatable = targets.filter(c => c && c.isNode && c.isNode() && !c.data?.isFrame);
    if (!rotatable.length) return;

    e.preventDefault();
    rotatable.forEach(rotateByTab);

    // ★ 旋转后端口到达新朝向 —— 若恰好与邻近端口对齐则补自动连线
    //   （旋转对齐也是"手动对齐"的一种；已占用端口会被 busy 校验跳过）
    if (typeof window.autoConnectAfterManualAlign === "function") {
        rotatable.forEach(c => window.autoConnectAfterManualAlign(c));
    }
});

// 元件位号（Designator）自动编号计数器
const DESIGNATOR_PREFIXES = {
    Breaker_1P: "QF",
    Breaker_2P: "QF",
    Breaker_3P: "QF",
    KM_Contactor_Main: "KM",
    KM_Contactor_Coil: "KM",
    KM_Contact_NO: "KM",
    KM_Contact_NC: "KM",
    FR_ThermalRelay: "FR",
    FR_Contact_NC: "FR",
    FR_Contact_NO: "FR",
    Motor_1P: "M",
    Motor_3P: "M",
    PLC_Input: "PLC",
    PLC_Output: "PLC",
    Button_NO: "SB",
    Button_NC: "SB",
    Button_EStop: "SB",
    Fuse_1P: "FU",
    Fuse_3P: "FU",
    Terminal: "XT",
    InterruptionPoint: "U",
    TNode: "TN",
    PilotLight_Red: "HL",
    PilotLight_Green: "HL",
    PilotLight_Yellow: "HL",
    PowerSupply_24V: "PS",
    TextNote: "NOTE",
    KA_Relay_Coil: "KA",
    KA_Contact_NO: "KA",
    KA_Contact_NC: "KA",
    KT_Coil_OnDelay: "KT",
    KT_Coil_OffDelay: "KT",
    KT_NO_OnDelay: "KT",
    KT_NO_OffDelay: "KT",
    KT_NC_OffDelay: "KT",
    KT_NC_OnDelay: "KT",
    Switch_QS_3P: "QS",
    Ground_General: "GND",
    Ground_PE: "GND",
    Ground_Chassis: "GND",
    Contact_Changeover: "SPDT",
    Horn_Sounder: "HA",
    Switch_Selector: "SA",
    Transformer_CT: "CT",
    Fan_Motor: "FAN",
    Heater_Element: "EH",
    Surge_Arrester: "SPD",
    // 电缆标记：按 IEC 惯例用 -W 前缀（-W1 / -W2 ...）
    Cable_Marker: "-W",
    // 测量仪表：-P 前缀（-P1 / -P2 ...）
    Meter_Voltage: "-P",
    Meter_Current: "-P",
    // EPLAN 标注 / 连接图元
    //   电缆定义线：按 IEC 惯例走 -W（与 Cable_Marker 同族）
    Cable_Definition_Line: "-W",
    //   设备连接点：-U（黑盒设备引出脚，EPLAN 惯例 -U1:1）
    Device_Connection_Point: "-U",
    //   电位定义点：电位本身不带位号（位号只用于属性面板，避免与 L1/L2 相位混淆）
    Potential_Definition_Point: "-POT",
    Potential_Connection_Point: "-POT",
};

window._designatorCounters = {};

window._terminalCounter = 0;

/**
 * ★ 2026-10-25 位号分配改为「当前页已占用 ∪ 全局计数器」取大者 +1。
 *   原因：跨图纸粘贴（或切页后放置）时，纯计数器不知道目标页已有哪些位号 ——
 *   实测把 KM1/KM2 所在页的元件粘到已有 KM1/KM2 的控制页，会再产一份 KM1/KM2
 *   （同页重复位号，交叉引用全乱）。取页内最大值后，粘贴/放置都让位于既有编号。
 *   Terminal 例外：端子位号 XT:n 本就按"每张图各自从 1 开始"的行业惯例，不扫页。
 */
function getNextDesignator(symbolType, customPrefix) {
    if (symbolType === "Terminal") {
        window._terminalCounter += 1;
        return `XT:${window._terminalCounter}`;
    }

    // 其余元件原本的逻辑
    const prefix = customPrefix || DESIGNATOR_PREFIXES[symbolType] || "U";
    let maxSeen = 0;
    try {
        (graph.getNodes() || []).forEach(n => {
            const lb = String((n.getData && n.getData() || {}).label || "");
            const m = lb.match(new RegExp("^" + prefix + "(\\d+)$"));
            if (m) maxSeen = Math.max(maxSeen, parseInt(m[1], 10));
        });
    } catch (e) { /* 图未就绪时退回纯计数器 */ }
    const next = Math.max(maxSeen, window._designatorCounters[prefix] || 0) + 1;
    window._designatorCounters[prefix] = next;
    return `${prefix}${next}`;
}

// 支持连续放置端子
container.addEventListener("click", e => {
    if (!window._pendingComponentType) return;
    // ★ 2026-10-25 双击优先：双击的第二击不放置（双击导线 = 放 T 节点）
    if ((e.detail || 1) >= 2) return;
    // 拖动阵列放置（10.placement.js）刚结束时，本次 click 作废，避免重复放置
    if (window._suppressNextPlacementClick) {
        window._suppressNextPlacementClick = false;
        return;
    }

    const p = graph.clientToLocal(e.clientX, e.clientY);

    // ★ 有幽灵预览时：落定幽灵（保留 Tab 旋转好的方向），否则即时创建
    let placed = null;
    if (window._ghostCell && graph.getCellById(window._ghostCell.id)) {
        placed = window.finalizePlacementGhost();
        // 中断点落定后按当前方向补一次 down/side 寻端连线
        // （通用 autoConnectComponentPorts 已在 createComponentAt 内执行，但跳过中断点）
        if (placed && placed.data?.symbolType === "InterruptionPoint" && window.autoConnectInterruptionPoint) {
            const dir = window.normalizeInterruptionDirection(placed.data.direction);
            const axis = window.INTERRUPTION_DIRECTIONS?.[dir]?.axis;
            window.autoConnectInterruptionPoint(placed, axis === "vertical" ? "down" : "side");
        }
    } else {
        placed = createComponentAt(window._pendingComponentType, p.x, p.y);
    }

    // ★ 放置元件后弹出属性对话框（需求：放置元件时弹出对话框修改元件属性）
    //   ★ 2026-10-17 用户要求"每个图元放下都弹窗"：T 节点 / 端子 / 中断点 /
    //     电缆定义线 / 电位定义点 / 设备连接点 全部纳入（原先把它们排除，用户报"不弹窗"）。
    //     仅剩三类不弹：图框（整页底图）、手动自定义元件（自带建档流程）、
    //     电缆标记（一放下就自动求交打标，弹窗打断"放下→看结果"节奏）。
    //     拖动阵列 / Shift 连放（10.placement.js）不经过本分支，批量放置仍不弹窗。
    try {
        const st = placed && placed.data ? placed.data.symbolType : "";
        const skipDialog = !placed || st === "Cable_Marker" ||
            placed.data?.isFrame || placed.data?.manual;
        if (!skipDialog && typeof postToHost === "function") {
            postToHost({
                type: "componentPlaced",
                id: placed.id,
                symbolType: st,
                label: placed.data?.label || "",
                attributes: placed.data?.attributes || {},
            });
        }
    } catch (e) { /* 弹窗通知失败不影响放置 */ }

    // ★ 仅端子 (Terminal) 允许单击连续放置！
    //   T 节点 (TNode) 单击放置一个后即退出（连续放置改用"按下拖动"阵列，见 10.placement.js）
    if (window._pendingComponentType === "Terminal") {
        postToHost({
            type: "statusNotice",
            message: `已放置 ${window._pendingComponentType}，可继续点击放置（按 Esc 或右键退出）`,
        });
        // 连续放置：立刻生成下一个跟随幽灵
        window.spawnPlacementGhost("Terminal");
    } else {
        window._pendingComponentType = null;
        container.style.cursor = "default";
    }
});

// 右键点击画布也可以快速退出连续放置
container.addEventListener("contextmenu", e => {
    if (window._pendingComponentType) {
        e.preventDefault();
        window.cancelPendingComponent();
        postToHost({ type: "statusNotice", message: "已退出连续放置" });
    }
});

// ★ 捕获阶段兜底：右键 / 右键按下都强制退出端子连续放置模式
//   （X6 内部可能在冒泡前拦截 contextmenu，导致上面的监听器收不到）
window.addEventListener("contextmenu", e => {
    if (window._glandEdit) {
        e.preventDefault();
        e.stopPropagation();
        window.setGlandEditMode(null);
        postToHost({ type: "statusNotice", message: "已退出格兰头编辑模式" });
        return;
    }
    if (window._pendingGlandSide) {
        e.preventDefault();
        e.stopPropagation();
        window.setGlandPlacementMode(null);
        postToHost({ type: "statusNotice", message: "已退出放置端口模式" });
        return;
    }
    if (!window._pendingComponentType) return;
    e.preventDefault();
    e.stopPropagation();
    window.cancelPendingComponent();
    postToHost({ type: "statusNotice", message: "已退出连续放置" });
}, true);
window.addEventListener("mousedown", e => {
    if (e.button === 2 && window._pendingGlandSide) {
        e.preventDefault();
        window.setGlandPlacementMode(null);
        return;
    }
    if (e.button === 2 && window._pendingComponentType) {
        e.preventDefault();
        window.cancelPendingComponent();
        postToHost({ type: "statusNotice", message: "已退出连续放置" });
    }
}, true);

// 修改元件端口的位置与标签
window.updateCellPortConfig = function (cellId, portId, newName, x, y, offsetX, offsetY) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    // 1. 修改端口物理挂接坐标
    if (x !== undefined && y !== undefined) {
        cell.portProp(portId, 'args', { x: Number(x), y: Number(y) });
    }

    // 2. 修改端口显示的名称文本 (如 13 改为 23)
    if (newName !== undefined && newName !== null) {
        cell.portProp(portId, 'attrs/text/text', String(newName));
    }

    // 3. 修改端口文字相对圆点的偏移避让 (dx, dy)
    if (offsetX !== undefined || offsetY !== undefined) {
        cell.portProp(portId, 'label/position/args', {
            x: Number(offsetX) || 0,
            y: Number(offsetY) || 0
        });
    }

    // 4. 同步更新导线连接与 T 汇合点
    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }
};

// 修改端口显示的标签文本
window.updateCellPortLabel = function (cellId, portId, newLabelText) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    // 核心：仅修改 attrs/text/text，不动 args 坐标
    cell.portProp(portId, 'attrs/text/text', String(newLabelText));

    // 如果图元有持久化需求，记录到 cell.data 里
    const data = cell.getData() || {};
    data.customPortLabels = data.customPortLabels || {};
    data.customPortLabels[portId] = newLabelText;
    cell.setData(data);
};

// 仅修改端口物理挂接坐标 (绝对不影响标签内容！)
window.updateCellPortPosition = function (cellId, portId, newX, newY) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    const x = Number(newX);
    const y = Number(newY);

    if (isFinite(x) && isFinite(y)) {
        // 核心：仅修改 args 物理坐标
        cell.portProp(portId, 'args', { x: x, y: y });

        // 重新计算吸附在该端口上的导线走线和 T 型汇合点
        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }
    }
};

// 仅移动端口文字标签的视觉位置 (使用 dx/dy，绝对不触碰端口圆点和导线！)
window.updateCellPortLabelOffset = function (cellId, portId, dx, dy) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    const offsetX = Number(dx) || 0;
    const offsetY = Number(dy) || 0;

    // ★ 关键：直接修改 SVG text 节点的 dx 和 dy 属性！
    // 这样做 100% 只改变文字在屏幕上的视觉位置，X6 的物理端口 args {x, y} 毫发无损！
    cell.portProp(portId, 'attrs/text/dx', offsetX);
    cell.portProp(portId, 'attrs/text/dy', offsetY);

    console.log(`[端口排版] 端口 ${portId} 文字视觉偏移已更新为 dx: ${offsetX}, dy: ${offsetY}`);
};


// ★ 系统图「格兰头 / 电缆进线口」端口管理
//
//   需求：系统图中控制箱可增加格兰头（电缆进线口，端口），并可设置端口位置上/下/左/右。
//   实现：把格兰头作为 X6 端口动态挂到节点上（组 = sys_gland，可见小圆环、不显示端子号）。
//        端口随 X6 的 ports.items 一起保存进图纸 JSON，重新打开自动还原。

window.SYS_GLAND_STROKE = window.SYS_GLAND_STROKE || "#FACC15";
window.SYS_GLAND_R = window.SYS_GLAND_R || 4;
window.GLAND_SIDES = ["top", "bottom", "left", "right"];
window.GLAND_SIDE_LABEL = { top: "上", bottom: "下", left: "左", right: "右" };
window.GLAND_GROUP = "sys_gland";

// 端口组配置（老图纸没有这个组时补上）
window.buildGlandGroup = function () {
    return {
        position: "absolute",
        attrs: {
            circle: {
                r: window.SYS_GLAND_R,
                magnet: true,
                stroke: window.SYS_GLAND_STROKE,
                strokeWidth: 0.5,
                fill: "transparent",
            },
            text: { text: "", fontSize: 3.5, fill: "#94A3B8" },
        },
    };
};

window.ensureGlandGroup = function (cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return false;
    try {
        const groups = cell.prop("ports/groups") || {};
        if (!groups[window.GLAND_GROUP]) {
            cell.prop("ports/groups/" + window.GLAND_GROUP, window.buildGlandGroup());
            return true;
        }
    } catch (e) { /* 端口组结构异常时不阻塞 */ }
    return false;
};

window.isGlandPort = function (port) {
    return !!port && String(port.group || "") === window.GLAND_GROUP;
};

// 复用 cell:click 的"节点选中 → 通知宿主属性面板"通道（供端口变更后刷新用）
window.notifyNodeSelected = function (cell) {
    if (!cell) {
        if (typeof postToHost === "function") postToHost({ type: "nodeSelected" });
        return;
    }
    try { graph.trigger("cell:click", { cell: cell, e: null }); } catch (e) { }
};

// 沿边坐标夹取：吸附到当前网格步长，并留出边界余量
window.clampAlong = window.clampAlong || function (along, length) {
    const g = window.getGridStep();
    let a = Number(along);
    if (!isFinite(a)) a = length / 2;
    const lo = g;
    const hi = Math.max(lo, Math.round((length - g) / g) * g);
    a = Math.min(Math.max(lo, Math.round(a / g) * g), hi);
    return a;
}

// ── 格兰头（电缆进线口）均匀分布 + 控制箱类型预设（2026-10-23）──────────────
//   用户需求：① AddGlandPortCommand 上下左右每次加一个，同侧可加多个，自动**均匀分布**；
//            ② 不同控制箱的格兰头数量不同 → 用「箱型预设」数据表描述，一键应用。

/** 端口所属边（按 args 坐标判定；格兰头端口永远落在某条边上） */
window.glandPortSide = function (cell, port) {
    // ★ 先查记录：customGlands 里存了每个格兰头的 side（加端口/移动时写的），
    //   贴边分布后首点 x=4、缩放中间态 y=76/H=80 时，纯坐标判定会误判成 left（2026-10-23 实测）。
    const data0 = (cell.getData && cell.getData()) || {};
    if (Array.isArray(data0.customGlands)) {
        const hit = data0.customGlands.find(g => String(g.id) === String(port.id));
        if (hit && window.GLAND_SIDES.indexOf(hit.side) >= 0) return hit.side;
    }
    const size = cell.getSize();
    const W = Number(size.width) || 0, H = Number(size.height) || 0;
    const a = (port && port.args) || {};
    const x = Number(a.x) || 0, y = Number(a.y) || 0;
    if (x <= 0.01) return "left";
    if (Math.abs(x - W) <= 0.01) return "right";
    if (y <= 0.01) return "top";
    if (Math.abs(y - H) <= 0.01) return "bottom";
    // 兜底：离哪条边最近
    const dL = x, dR = Math.abs(W - x), dT = y, dB = Math.abs(H - y);
    const m = Math.min(dL, dR, dT, dB);
    return m === dL ? "left" : m === dR ? "right" : m === dT ? "top" : "bottom";
};

/**
 * 沿边均匀分布的位置（count 个）：等分 i/(n+1)，网格吸附，两端留边界余量，相邻去重。
 * 优点：间距恒等（视觉均匀），不贴角，不重叠（端口半径 4 时最小间距 ≥1 个网格）。
 */
window.glandLayoutPositions = function (length, count) {
    const L = Math.max(1, Number(length) || 0);
    const n = Math.max(0, Math.floor(Number(count) || 0));
    const out = [];
    if (!n) return out;
    // ★ 不做网格吸附：吸附会把等距位置量化成 15/20、20/25 交替（实测 12 个端口间距畸变）。
    //   ★ 贴边均分（2026-10-23 用户："右侧区域完全没有使用到"）：两端各留 4px 安全余量，
    //     首点落在 lo、末点落在 hi、中间等分 —— 既均匀又尽量铺满可用宽度；
    //     旧的"两端各留 1/(n+1)"会把 6 个点挤在中间 67%，两侧各空 ~48px。
    const r = 4;
    const lo = Math.min(r, L / 2);
    const hi = Math.max(L - r, L / 2);
    const span = Math.max(0, hi - lo);
    if (n === 1) { out.push(Math.round((lo + hi) / 2 * 100) / 100); return out; }
    for (let i = 0; i < n; i++) {
        const v = lo + (span * i) / (n - 1);
        out.push(Math.round(v * 100) / 100);
    }
    return out;
};

/** 重排某侧全部格兰头（端口 id 不变 ⇒ 已连导线端点自动跟随，不会断线） */
window.layoutGlandSide = function (cell, side) {
    if (!cell || !cell.isNode || !cell.isNode()) return 0;
    const s = window.GLAND_SIDES.indexOf(side) >= 0 ? side : "bottom";
    const size = cell.getSize();
    const W = Number(size.width) || 0, H = Number(size.height) || 0;
    const vertical = (s === "left" || s === "right");
    const L = vertical ? H : W;
    const ports = (cell.getPorts ? cell.getPorts() : [])
        .filter(p => String(p.group || "") === window.GLAND_GROUP && window.glandPortSide(cell, p) === s);
    if (!ports.length) return 0;
    const pos = window.glandLayoutPositions(L, ports.length);
    ports.sort((a, b) => (vertical
        ? (Number(a.args && a.args.y) || 0) - (Number(b.args && b.args.y) || 0)
        : (Number(a.args && a.args.x) || 0) - (Number(b.args && b.args.x) || 0)));
    const map = {};
    ports.forEach((p, i) => {
        map[String(p.id)] = vertical
            ? { x: (s === "left" ? 0 : W), y: pos[i] }
            : { x: pos[i], y: (s === "top" ? 0 : H) };
    });
    // 批量改 ports/items（一次重绘；逐端口 setPortProp 会把 12 个端口拆成 12 次渲染）
    try {
        const items = (cell.prop("ports/items") || []).map(it => {
            const a = map[String(it.id)];
            return a ? Object.assign({}, it, { args: a }) : it;
        });
        cell.prop("ports/items", items);
    } catch (e) { return 0; }
    return ports.length;
};

/**
 * 直接写系统符号几何（改尺寸路径专用，不走缩放矩阵）：body 矩形 width/height + label 居中。
 *   ★ X6 的 setAttrs 按 selector 整块替换会丢 fill/stroke/rx —— 用 attr("body/width", …) 单路径写入。
 *   ★ resize 不会触发 view:render 的几何校准，所以两个改尺寸入口（applySystemSymbolProps /
 *     setComponentSize 的系统符号分支）都必须显式调用本函数。
 */
window.writeDirectGeometry = function (cell, w, h) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    try {
        const attrs = (cell.getAttrs && cell.getAttrs()) || {};
        if (attrs.body) {
            cell.attr("body/width", w);
            cell.attr("body/height", h);
        }
        if (attrs.label) {
            cell.attr("label/x", w / 2);
            cell.attr("label/y", h / 2);
        }
        cell.__geoW = w; cell.__geoH = h;   // 同步 view:render 校准缓存，避免重复写
    } catch (e) { }
};

/**
 * 修改元件的线宽 / 线颜色（「显示」Tab 属性排列：线宽、线颜色）。
 *   仅对带 body 选择器的符号生效（矩形箱体 / 图元等）；X6 单路径写入，不动其它 attrs。
 */
window.setComponentLineStyle = function (cellId, width, color) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到元件" };
    try {
        if (width != null && isFinite(Number(width))) cell.attr("body/strokeWidth", Math.max(0.1, Number(width)));
        if (color) cell.attr("body/stroke", String(color));
        if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
        return { ok: true, message: "线样式已更新" };
    } catch (e) { return { ok: false, message: (e && e.message) || String(e) }; }
};

/**
 * 修改元件位置（「显示」Tab 属性排列：XY 坐标）—— 绝对画布坐标。
 */
window.setComponentPosition = function (cellId, x, y) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到元件" };
    try {
        cell.setPosition(Number(x) || 0, Number(y) || 0);
        if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
        return { ok: true, message: "位置已更新" };
    } catch (e) { return { ok: false, message: (e && e.message) || String(e) }; }
};

/**
 * 节点尺寸变化后统一重排格兰头（缩放引擎的通用后处理）。
 *   根因：bindSizeToScale 只按 data.portBase 换算**固定端口**，动态格兰头端口不在 portBase 里，
 *   缩放后停留在旧坐标（用户实测："格兰头按原尺寸分布"）。这里按新边长重排四侧；
 *   用户手动调过位置的（glandManualLayout）尊重手调，不覆盖。
 */
window.relayoutGlandsForNode = function (cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return 0;
    const data = (cell.getData && cell.getData()) || {};
    const size = cell.getSize();
    const baseW = Number(data.baseWidth) > 0 ? Number(data.baseWidth) : size.width;
    const baseH = Number(data.baseHeight) > 0 ? Number(data.baseHeight) : size.height;
    const kx = baseW > 0 ? size.width / baseW : 1;
    const ky = baseH > 0 ? size.height / baseH : 1;

    // 1) 固定端口（aux_port 等，视觉隐藏但箱间连线挂在上面）：按 portBase × 比例 重算到新轮廓
    const pb = data.portBase || {};
    if (Object.keys(pb).length) {
        try {
            const items = (cell.prop("ports/items") || []);
            const next = items.map(it => {
                if (String(it.group) === window.GLAND_GROUP) return it;
                const b = pb[String(it.id)];
                if (!b) return it;
                return Object.assign({}, it, { args: { x: Math.round(b.x * kx * 100) / 100, y: Math.round(b.y * ky * 100) / 100 } });
            });
            cell.prop("ports/items", next);
        } catch (e) { }
    }

    // 2) 格兰头四侧重排（用户手调过位置的不覆盖）
    if (data.glandManualLayout) return 0;
    let n = 0;
    window.GLAND_SIDES.forEach(side => { n += window.layoutGlandSide(cell, side); });
    if (n && typeof window.applyPortVisualScale === "function") { try { window.applyPortVisualScale(cell); } catch (e) { } }
    return n;
};

/** 设置某侧格兰头数量（0 = 清空该侧），随后自动均匀重排 */
window.setGlandPortsForSide = function (cellId, side, count) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, count: 0, message: "未找到元件" };
    const s = window.GLAND_SIDES.indexOf(side) >= 0 ? side : "bottom";
    window.ensureGlandGroup(cell);
    const size = cell.getSize();
    const W = Number(size.width) || 0, H = Number(size.height) || 0;
    const vertical = (s === "left" || s === "right");
    const L = vertical ? H : W;
    const cur = (cell.getPorts ? cell.getPorts() : [])
        .filter(p => String(p.group || "") === window.GLAND_GROUP && window.glandPortSide(cell, p) === s);
    const want = Math.max(0, Math.floor(Number(count) || 0));

    if (want > cur.length) {
        const used = new Set((cell.getPorts ? cell.getPorts() : []).map(p => String(p.id)));
        let n = 1;
        for (let k = cur.length; k < want; k++) {
            let id = "G" + n;
            while (used.has(id)) { n += 1; id = "G" + n; }
            used.add(id);
            const a = vertical ? { x: (s === "left" ? 0 : W), y: L / 2 } : { x: L / 2, y: (s === "top" ? 0 : H) };
            try {
                cell.addPort({ id: id, group: window.GLAND_GROUP, args: a, attrs: { text: { text: "" } } });
            } catch (e) { /* 单个端口失败不影响其它 */ }
        }
    } else if (want < cur.length) {
        // 从最靠后的位置删（连带清理挂在该端口上的导线）
        cur.sort((a, b) => (vertical
            ? (Number(a.args && a.args.y) || 0) - (Number(b.args && b.args.y) || 0)
            : (Number(a.args && a.args.x) || 0) - (Number(b.args && b.args.x) || 0)));
        cur.slice(want).reverse().forEach(p => window.removeGlandPortFromCell(cellId, String(p.id)));
    }
    window.layoutGlandSide(cell, s);
    if (typeof window.applyPortVisualScale === "function") { try { window.applyPortVisualScale(cell); } catch (e) { } }
    if (typeof window.scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
    // data.customGlands 与真实端口集合同步（便于审计 / 二次编辑）
    const data = (cell.getData && cell.getData()) || {};
    const glands = ((cell.getPorts ? cell.getPorts() : []) || [])
        .filter(p => String(p.group || "") === window.GLAND_GROUP)
        .map(p => ({
            id: String(p.id),
            side: window.glandPortSide(cell, p),
            along: Number((window.glandPortSide(cell, p) === "left" || window.glandPortSide(cell, p) === "right")
                ? (p.args && p.args.y) : (p.args && p.args.x)) || 0,
        }));
    window.mergeCellData(cell, { customGlands: glands });
    return { ok: true, count: glands.filter(g => g.side === s).length, message: window.GLAND_SIDE_LABEL[s] + "侧格兰头 = " + want };
};

/** 应用箱型预设：preset = { top, bottom, left, right }（未列出的边视为 0） */
window.applyGlandPreset = function (cellId, preset) {
    const p = preset || {};
    const res = [];
    window.GLAND_SIDES.forEach(side => {
        const n = Math.max(0, Math.floor(Number(p[side]) || 0));
        res.push(window.setGlandPortsForSide(cellId, side, n));
    });
    return { ok: res.every(r => r && r.ok), detail: res };
};

// ★ 控制箱类型 → 默认格兰头配置（按箱体功能：进线在上、出线在下；左右用于侧进）
//   数量按典型工程规模给出，可在数据表里直接改（无需改其它代码）。
window.SYS_CABINET_TYPES = {
    "APJB-01": { name: "仪表电源接线箱", tag: "APJB-01", glands: { top: 1, bottom: 8 } },
    "UPDB": { name: "仪表电源配电箱", tag: "UPDB", glands: { top: 2, bottom: 6 } },
    "PZ": { name: "正压柜", tag: "PZ", glands: { top: 2, bottom: 2 } },
    "JB": { name: "接线盒", tag: "JB", glands: { top: 0, bottom: 2 } },
    "EJB-01": { name: "通信信号接线箱", tag: "EJB-01", glands: { top: 1, bottom: 6 } },
    "AP1": { name: "操作柱", tag: "AP1", glands: { top: 0, bottom: 1 } },
    "GDS-01": { name: "GDS信号接线箱", tag: "GDS-01", glands: { top: 1, bottom: 8 } },
    "DJB-01": { name: "数字信号接线箱", tag: "DJB-01", glands: { top: 1, bottom: 12 } },
    "UPJB-01": { name: "公用电源接线箱", tag: "UPJB-01", glands: { top: 1, bottom: 8 } },
    "GPDB": { name: "公用电源配电箱", tag: "GPDB", glands: { top: 2, bottom: 10 } },
    "ACB": { name: "报警控制箱", tag: "ACB", glands: { top: 2, bottom: 4 } },
    "BCB": { name: "增压泵控制箱", tag: "BCB", glands: { top: 1, bottom: 3 } },
    // 原有系统图里的电机控制柜（非用户清单，但拓扑需要）
    "MCB": { name: "电机控制柜", tag: "MCB", glands: { top: 1, bottom: 3 } },
};

/**
 * 隐藏系统符号自带的固定电缆端口（Sys_Cabinet 的 C1..C9）。
 *   原因：固定端口与"动态格兰头"在箱体同一条边上，视觉会重叠；固定端口仍需保留
 *   （既有箱间连线可能挂在这些口上），所以只把圆点半径置 0 —— 端口仍在，只是不再显示。
 */
window.hideFixedCabinetPorts = function (cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return 0;
    try {
        const items = cell.prop("ports/items") || [];
        let n = 0;
        const patched = items.map(it => {
            if (String(it.group || "") === window.GLAND_GROUP) return it;
            const attrs = Object.assign({}, it.attrs || {});
            const circle = Object.assign({}, attrs.circle || {});
            if (circle.r === 0) return it;
            circle.r = 0;
            attrs.circle = circle;
            n += 1;
            return Object.assign({}, it, { attrs: attrs });
        });
        if (n) cell.prop("ports/items", patched);
        return n;
    } catch (e) { return 0; }
};

/** 套用箱型：改名（名称+编号）+ 应用默认格兰头配置 */
window.applyCabinetTypeToCell = function (cellId, typeKey) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到元件" };
    const t = (window.SYS_CABINET_TYPES || {})[typeKey];
    if (!t) return { ok: false, message: "未知箱型: " + typeKey };
    try {
        cell.setAttrByPath("label/text", t.name + " " + t.tag);
    } catch (e) { }
    window.mergeCellData(cell, { cabinetType: typeKey, symbolName: t.name, deviceTag: t.tag });
    // 固定电缆端口视觉隐藏（端口保留，既有连线不断），避免与动态格兰头重叠
    window.hideFixedCabinetPorts(cell);
    const r = window.applyGlandPreset(cellId, t.glands);
    return { ok: r.ok, message: t.name + "（" + t.tag + "）：格兰头 " +
        window.GLAND_SIDES.map(s => window.GLAND_SIDE_LABEL[s] + (t.glands[s] || 0)).join(" / ") };
};

// 在指定边新增一个格兰头端口（side: top/bottom/left/right）——同侧多个自动均匀分布
window.addGlandPortToCell = function (cellId, side, along) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, portId: "", message: "未找到要放置端口的元件" };

    const s = window.GLAND_SIDES.indexOf(side) >= 0 ? side : "bottom";
    const size = cell.getSize();
    const W = Number(size.width) || 0;
    const H = Number(size.height) || 0;
    const vertical = (s === "left" || s === "right");
    const L = vertical ? H : W;

    window.ensureGlandGroup(cell);

    // 现有该侧端口数 → 新端口加入后统一重排（均匀分布）
    const cur = (cell.getPorts ? cell.getPorts() : [])
        .filter(p => String(p.group || "") === window.GLAND_GROUP && window.glandPortSide(cell, p) === s);

    // 生成不与现有端口冲突的 id（G1, G2, ...）
    const used = new Set((cell.getPorts ? cell.getPorts() : []).map(p => String(p.id)));
    let n = 1, id = "G1";
    while (used.has(id)) { n += 1; id = "G" + n; }

    const a = window.clampAlong ? window.clampAlong(Number(along) || L / 2, L) : (Number(along) || L / 2);
    const pos = vertical ? { x: (s === "left" ? 0 : W), y: a } : { x: a, y: (s === "top" ? 0 : H) };

    try {
        if (typeof cell.addPort === "function") {
            cell.addPort({ id: id, group: window.GLAND_GROUP, args: pos, attrs: { text: { text: "" } } });
        } else {
            return { ok: false, portId: "", message: "当前画布不支持动态端口" };
        }
    } catch (e) {
        return { ok: false, portId: "", message: "添加端口失败: " + (e && e.message ? e.message : e) };
    }

    // ★ 同侧全部重排为均匀分布（含刚加的这个）
    window.layoutGlandSide(cell, s);

    // data.customGlands 同步
    const data = (cell.getData && cell.getData()) || {};
    const glands = ((cell.getPorts ? cell.getPorts() : []) || [])
        .filter(p => String(p.group || "") === window.GLAND_GROUP)
        .map(p => ({
            id: String(p.id),
            side: window.glandPortSide(cell, p),
            along: Number((window.glandPortSide(cell, p) === "left" || window.glandPortSide(cell, p) === "right")
                ? (p.args && p.args.y) : (p.args && p.args.x)) || 0,
        }));
    window.mergeCellData(cell, { customGlands: glands });

    if (typeof window.applyPortVisualScale === "function") { try { window.applyPortVisualScale(cell); } catch (e) { } }
    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();

    const total = cur.length + 1;
    return {
        ok: true, portId: id,
        message: "已在" + (window.GLAND_SIDE_LABEL[s] || s) + "侧添加格兰头（该侧共 " + total + " 个，已均匀分布）",
    };
};

// 删除一个格兰头端口（连同挂在该端口上的导线一起清理，避免留下断线）
window.removeGlandPortFromCell = function (cellId, portId) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到元件" };
    const pid = String(portId);

    try {
        graph.getConnectedEdges(cell).forEach(edge => {
            const s = edge.getSource ? edge.getSource() : {};
            const t = edge.getTarget ? edge.getTarget() : {};
            const hit = (s && s.cell === cell.id && String(s.port) === pid) ||
                (t && t.cell === cell.id && String(t.port) === pid);
            if (hit) graph.removeEdge(edge);
        });
    } catch (e) { /* 孤立导线清理失败不阻塞端口删除 */ }

    try {
        if (typeof cell.removePort === "function") cell.removePort(pid);
        else return { ok: false, message: "当前画布不支持动态端口" };
    } catch (e) {
        return { ok: false, message: "删除端口失败" };
    }

    const data = (cell.getData && cell.getData()) || {};
    if (Array.isArray(data.customGlands)) {
        window.mergeCellData(cell, { customGlands: data.customGlands.filter(g => String(g.id) !== pid) });
    }

    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
    return { ok: true, message: "已删除格兰头端口 " + pid };
};


/** 读取某元件的各侧格兰头数量（属性对话框打开时用） */
window.getGlandCounts = function (cellId) {
    const cell = graph.getCellById(cellId);
    const out = { top: 0, bottom: 0, left: 0, right: 0, total: 0 };
    if (!cell || !cell.isNode || !cell.isNode()) return out;
    (cell.getPorts ? cell.getPorts() : []).forEach(p => {
        if (String(p.group || "") !== window.GLAND_GROUP) return;
        const sd = window.glandPortSide(cell, p);
        out[sd] = (out[sd] || 0) + 1;
        out.total += 1;
    });
    return out;
};

/** 移动指定格兰头到目标边/位置（手动编辑用：吸附网格，不触发整侧重排） */
window.moveGlandPort = function (cellId, portId, side, along) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到元件" };
    const s = window.GLAND_SIDES.indexOf(side) >= 0 ? side : "bottom";
    const size = cell.getSize();
    const W = Number(size.width) || 0, H = Number(size.height) || 0;
    const vertical = (s === "left" || s === "right");
    const L = vertical ? H : W;
    const a = (window.clampAlong ? window.clampAlong(along, L) : Number(along) || L / 2);
    const pos = vertical ? { x: (s === "left" ? 0 : W), y: a } : { x: a, y: (s === "top" ? 0 : H) };
    try {
        const items = (cell.prop("ports/items") || []).map(it =>
            String(it.id) === String(portId) ? Object.assign({}, it, { args: pos }) : it);
        cell.prop("ports/items", items);
    } catch (e) { return { ok: false, message: "移动失败" }; }
    const data = (cell.getData && cell.getData()) || {};
    const glands = ((cell.getPorts ? cell.getPorts() : []) || [])
        .filter(p => String(p.group || "") === window.GLAND_GROUP)
        .map(p => {
            const sd = window.glandPortSide(cell, p);
            return { id: String(p.id), side: sd, along: Number((sd === "left" || sd === "right") ? (p.args && p.args.y) : (p.args && p.args.x)) || 0 };
        });
    window.mergeCellData(cell, { customGlands: glands, glandManualLayout: true });
    if (typeof window.applyPortVisualScale === "function") { try { window.applyPortVisualScale(cell); } catch (e) { } }
    return { ok: true, side: s, along: a, message: "格兰头 " + portId + " 已移到" + (window.GLAND_SIDE_LABEL[s] || s) + "侧" };
};

/** 高亮/取消高亮某个格兰头（编辑模式第二步选目标时给用户反馈） */
window.highlightGlandPort = function (cell, portId, on) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    try {
        const items = (cell.prop("ports/items") || []).map(it => {
            if (String(it.id) !== String(portId)) return it;
            const attrs = Object.assign({}, it.attrs || {});
            const circle = Object.assign({}, attrs.circle || {});
            circle.stroke = on ? "#FACC15" : window.SYS_GLAND_STROKE;
            circle.strokeWidth = on ? 1.5 : 0.5;
            circle.r = on ? (Number(window.SYS_GLAND_R) || 4) + 1.5 : (Number(window.SYS_GLAND_R) || 4);
            attrs.circle = circle;
            return Object.assign({}, it, { attrs: attrs });
        });
        cell.prop("ports/items", items);
    } catch (e) { }
};

/**
 * 应用控制箱属性（属性对话框「确定」后由宿主调用）：
 *   { width, height, cabinetType, glands: {top,bottom,left,right} }
 */
window.applySystemSymbolProps = function (cellId, props) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到元件" };
    const p = props || {};
    // 1) 尺寸 —— ★★ 系统符号**不用缩放矩阵**，直接在宽/高上改（2026-10-23 用户要求：
    //    缩放会累积误差、多个箱子尺寸不一致；矩形箱体就是加减法）：
    //      · scaleX/scaleY 清 1（内容无矩阵，isContentScalable 对 Sys_ 也恒 false）；
    //      · cell.resize 改外框；
    //      · body 矩形 / label 居中直接写新宽高（view:render 也会持续校准，加载旧数据同样正确）；
    //      · 固定端口按 portBase×比例 重算到新轮廓；格兰头按新边长贴边重排（见 relayoutGlandsForNode）。
    let sizeChanged = false;
    if (p.width && p.height) {
        const W = Math.round(Number(p.width)), H = Math.round(Number(p.height));
        try {
            const data = cell.getData() || {};
            data.scaleX = 1; data.scaleY = 1; data.currentScale = 1;
            cell.setData(data);
        } catch (e) { }
        try { cell.resize(W, H); } catch (e) { }
        if (typeof window.writeDirectGeometry === "function") window.writeDirectGeometry(cell, W, H);
        sizeChanged = true;
    }
    // 2) 箱型（改名 + 隐藏固定电缆端口）
    if (p.cabinetType !== undefined) {
        const t = (window.SYS_CABINET_TYPES || {})[p.cabinetType];
        if (t) {
            try { cell.setAttrByPath("label/text", t.name + " " + t.tag); } catch (e) { }
            window.mergeCellData(cell, { cabinetType: p.cabinetType, symbolName: t.name, deviceTag: t.tag });
        } else {
            window.mergeCellData(cell, { cabinetType: String(p.cabinetType || "") });
        }
    }
    window.hideFixedCabinetPorts(cell);
    // 3) 各侧数量（给了 glands 就按数量设置，否则只按新尺寸重排）
    if (p.glands) {
        window.GLAND_SIDES.forEach(side => {
            window.setGlandPortsForSide(cellId, side, Math.max(0, Math.floor(Number(p.glands[side]) || 0)));
        });
    } else {
        window.GLAND_SIDES.forEach(side => window.layoutGlandSide(cell, side));
    }
    if (typeof window.applyPortVisualScale === "function") { try { window.applyPortVisualScale(cell); } catch (e) { } }
    if (typeof window.notifyNodeSelected === "function") window.notifyNodeSelected(cell);
    return { ok: true, message: "控制箱属性已更新" };
};

/**
 * 命中测试：返回离画布点最近的格兰头端口 id（没有则 null）。
 * ★ 端口 args 是**节点相对坐标**，画布点击点是**绝对坐标** —— 必须先加 cell.position
 *   再比距离（2026-10-23 修：此前直接用相对坐标比较，永远选不中）。
 */
window.pickGlandAt = function (cell, pt, radius) {
    if (!cell || !cell.isNode || !cell.isNode()) return null;
    const pos = cell.getPosition();
    const R = Number(radius) || 18;
    let best = null, bestD = R;
    (cell.getPorts ? cell.getPorts() : []).forEach(p => {
        if (String(p.group || "") !== window.GLAND_GROUP) return;
        const a = p.args || {};
        const wx = pos.x + (Number(a.x) || 0);
        const wy = pos.y + (Number(a.y) || 0);
        const d = Math.hypot(wx - pt.x, wy - pt.y);
        if (d < bestD) { bestD = d; best = String(p.id); }
    });
    return best;
};

// ── 格兰头「编辑位置」模式（右键菜单进入）：先点格兰头 → 再点目标位置 ──
window._glandEdit = null;

window.setGlandEditMode = function (cellId) {
    if (cellId === null || cellId === undefined) {
        window._glandEdit = null;
        try { container.style.cursor = "default"; } catch (e) { }
        if (typeof postToHost === "function") postToHost({ type: "glandModeChanged", active: false });
        return null;
    }
    window._glandEdit = { cellId: String(cellId), portId: null };
    try { container.style.cursor = "crosshair"; } catch (e) { }
    if (typeof postToHost === "function") {
        postToHost({ type: "statusNotice", message: "编辑格兰头：先点击要移动的格兰头圆点，再点击箱体边上的目标位置（Esc / 右键退出）" });
        postToHost({ type: "glandModeChanged", active: true });
    }
    return window._glandEdit;
};

// ★「放置端口」交互模式：点 Ribbon「放置端口」后，在系统符号上单击即落一个格兰头
//   side: "auto"=按点击处最近的边自动判定；top/bottom/left/right = 固定边；null = 退出

window._pendingGlandSide = null;

window.setGlandPlacementMode = function (side) {
    if (side === null || side === undefined || side === false) {
        window._pendingGlandSide = null;
        container.style.cursor = "default";
        if (typeof postToHost === "function") postToHost({ type: "glandModeChanged", active: false });
        return null;
    }
    const s = (side === "auto") ? "auto" : (window.GLAND_SIDES.indexOf(side) >= 0 ? side : "auto");
    window._pendingGlandSide = s;
    // 与元件放置模式互斥
    if (typeof window.cancelPendingComponent === "function" && window._pendingComponentType) {
        window._pendingComponentType = null;
    }
    container.style.cursor = "crosshair";
    if (typeof postToHost === "function") {
        postToHost({ type: "glandModeChanged", active: true });
        postToHost({ type: "statusNotice", message: "放置端口：在系统符号上单击即可添加格兰头（电缆进线口）；右键 / Esc 退出" });
    }
    return s;
};

// 依据点击的世界坐标判定落在哪条边 + 沿边坐标
function glandPlacementFromPoint(cell, worldPt) {
    const pos = cell.getPosition();
    const size = cell.getSize();
    const lx = worldPt.x - pos.x;
    const ly = worldPt.y - pos.y;
    const d = {
        left: Math.abs(lx - 0),
        right: Math.abs(lx - size.width),
        top: Math.abs(ly - 0),
        bottom: Math.abs(ly - size.height),
    };
    let best = "bottom";
    Object.keys(d).forEach(k => { if (d[k] < d[best]) best = k; });
    const vertical = (best === "left" || best === "right");
    return { side: best, along: vertical ? ly : lx };
}

graph.on("node:click", ({ node, e }) => {
    // ── 格兰头编辑模式：第 1 步选格兰头，第 2 步点目标位置 ──
    const ed = window._glandEdit;
    if (ed && node && node.isNode && node.isNode() && node.id === ed.cellId) {
        const pt = graph.clientToLocal(e.clientX, e.clientY);
        if (!ed.portId) {
            const best = window.pickGlandAt(node, pt);
            if (best) {
                ed.portId = best;
                window.highlightGlandPort(node, best, true);
                postToHost({ type: "statusNotice", message: "已选中格兰头 " + best + "，请点击箱体边上的目标位置" });
            } else {
                postToHost({ type: "statusNotice", message: "没点中格兰头圆点，请点击箱体边上要移动的格兰头" });
            }
            return;
        }
        const hit = glandPlacementFromPoint(node, pt);
        const mv = window.moveGlandPort(node.id, ed.portId, hit.side, hit.along);
        window.highlightGlandPort(node, ed.portId, false);
        ed.portId = null;
        if (mv && mv.message) postToHost({ type: "statusNotice", message: mv.message + "（可继续点其它格兰头）" });
        return;
    }
    const mode = window._pendingGlandSide;
    if (!mode) return;
    if (!node || !node.isNode || !node.isNode()) return;

    // 只允许在系统符号上放格兰头（强限定：系统图端口只属于系统符号）
    const kind = window.__symbolKindOf(node.data && node.data.symbolType);
    if (kind !== "system") {
        if (typeof postToHost === "function") {
            postToHost({ type: "statusNotice", message: "放置被拒绝：格兰头（电缆进线口）只能放在系统符号（如控制箱）上" });
        }
        return;
    }

    let side = mode;
    let along = undefined;
    if (mode === "auto") {
        const hit = glandPlacementFromPoint(node, graph.clientToLocal(e.clientX, e.clientY));
        side = hit.side;
        along = hit.along;
    }
    const res = window.addGlandPortToCell(node.id, side, along);
    if (res && res.message && typeof postToHost === "function") {
        postToHost({ type: "statusNotice", message: res.message });
    }
    if (res && res.ok) {
        // ★ 打时间戳：系统图「设备→控制箱自动连电缆」的 node:click 钩子排在本钩子之后，
        //   若不加标记，刚放完格兰头的这次单击会被它当成"要连线"的第二次选择。
        window.__glandPlacedAt = Date.now();
        // 端口落定后自动退出放置模式，避免误连点
        window.setGlandPlacementMode(null);
        // 若当前选中的就是这个节点，刷新属性面板端口列表
        if (window.lastSelectedCell && window.lastSelectedCell.id === node.id && typeof window.notifyNodeSelected === "function") {
            window.notifyNodeSelected(node);
        }
    }
});


// ★ 电缆标记（Cable Marker）快速放置：内置常用电缆型号
//   需求：系统图增加电缆标记文本，内置 3x2.5mm² / 2x1.5mm² / 5x2.5mm²

window.CABLE_MARKER_SPECS = ["3x2.5mm²", "2x1.5mm²", "5x2.5mm²"];

window.placeCableMarker = function (spec, designator) {
    // ★ 铁律⑦（2026-10-26）：电缆标记（Cable_Marker）**仅限系统电缆连接图**；
    //   原理图表达电缆只能用电缆定义线（Cable_Definition_Line）。
    if (window.CURRENT_SHEET_KIND !== "system") {
        return { ok: false, message: "铁律⑦：原理图禁止电缆标记，请使用电缆定义线（Cable_Definition_Line）——电缆标记仅限系统电缆连接图" };
    }
    const def = SYMBOL_DEFS["Cable_Marker"];
    if (!def || typeof createComponentAt !== "function") return { ok: false, message: "电缆标记符号不可用" };

    const cont = document.getElementById("container");
    const rect = cont.getBoundingClientRect();
    const center = graph.clientToLocal(rect.left + rect.width / 2, rect.top + rect.height / 2);

    let node = null;
    try {
        node = createComponentAt("Cable_Marker", center.x, center.y);
    } catch (e) {
        return { ok: false, message: "放置电缆标记失败: " + (e && e.message ? e.message : e) };
    }
    if (!node) return { ok: false, message: "放置电缆标记失败" };

    const sp = String(spec || "").trim();
    if (sp) {
        try { node.setAttrByPath("spec/text", sp); } catch (e) { }
        const data = (node.getData && node.getData()) || {};
        const attrs = Object.assign({}, data.attributes || {}, { 电缆规格: sp });
        window.mergeCellData(node, { attributes: attrs });
    }
    if (designator) {
        try { node.setAttrByPath("label/text", designator); } catch (e) { }
        window.mergeCellData(node, { label: designator });
    }

    // 选中新放置的电缆标记（属性面板随之联动）
    window.lastSelectedCell = node;
    try {
        const sel = graph.getPlugin("selection");
        if (sel && sel.cleanSelection) sel.cleanSelection();
        if (sel && typeof sel.select === "function") sel.select(node);
    } catch (e) { }
    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();

    return { ok: true, nodeId: node.id, message: "已放置电缆标记" + (sp ? "：" + sp : "") };
};


// 修改元件位号/标签
window.updateCellLabel = function (cellId, newLabel) {
    const cell = graph.getCellById(cellId);
    if (!cell) return;

    const d0 = (cell.getData && cell.getData()) || {};
    const st0 = String(d0.symbolType || "");

    // ★★ 2026-10-27（用户实锤「双击改电位名，改的不是电位定义」）：
    //   电位定义点是个特例 ——
    //     ① 图面文字 selector 是 potName（不是 label），旧实现改 label/text 对它是空转；
    //     ② 电位的真源分散在三处：data.label（7.bridge.js 判进/出线与失电豁免）、
    //        data.potentialName（8.Terminal.js 导线电位播种）、attributes["电位名称"]（属性表/序列化）；
    //     ③ 名字变了，导线电位色与 PDP 自身描边色都要跟着变。
    //   ⇒ 统一交给 updatePotentialPoint 落 data + 改图面 + 上色，再全图重算导线电位。
    if (/^Potential_(Definition|Connection)_Point$/.test(st0) && typeof window.updatePotentialPoint === "function") {
        const name = String(newLabel == null ? "" : newLabel).trim();
        // data.label 与 potentialName 必须一致：前者给高亮/门控，后者给电位播种
        if (name) window.mergeCellData(cell, { label: name });
        const r = window.updatePotentialPoint(cellId,
            name || d0.label || d0.potentialName,
            d0.voltage, d0.crossSection, d0.wireColor);
        if (r && typeof window.applyPotentialColors === "function") {
            // 导线电位按新名字重播（改电位名 ⇒ 下游整条线的电位/颜色立即刷新）
            try { window.applyPotentialColors(true); } catch (e) { }
        }
        // 供电组/已定义电位是按 PDP 名字学的，改了名字要重学（否则分闸门控仍按旧名）
        try { if (typeof window.__learnSupplyGroups === "function") window.__learnSupplyGroups(); } catch (e) { }
        return;
    }

    // 更新业务数据 → 必须合并写回，否则会把 symbolType / attributes 一起抹掉
    window.mergeCellData(cell, { label: newLabel });

    // 针对内置元件（带有 selector: 'label' 的图元）
    const currentAttrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
    if (currentAttrs && currentAttrs.label) {
        cell.setAttrByPath("label/text", newLabel);
    }

    // 针对通用矩形元件 (GenericCustom)
    if (cell.shape === "electrical-symbol" && currentAttrs && currentAttrs.label) {
        cell.prop("attrs/label/text", newLabel);
    }
};

// 更新中断点的关联参考文字 (ref)
window.updateInterruptionRef = function (cellId, newRef) {
    const cell = graph.getCellById(cellId);
    if (!cell) return;

    // 合并写回（整体替换会丢掉 symbolType，中断点会"失去身份"）
    window.mergeCellData(cell, { ref: newRef });
    const currentAttrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
    if (currentAttrs && currentAttrs.ref) {
        cell.setAttrByPath("ref/text", newRef);
    }
};

// ★★ 2026-10-27 用户定版：「**端口旁边的才是连接点代号**」，顺序是
//   「**成对的上、下**」——同一列的上下两个端口成一对，依次串：
//     1¶2¶3¶4¶5¶6（1 上 / 2 下 → 3 上 / 4 下 → 5 上 / 6 下）
//   排序规则唯一实现（展示、弹窗回填、回写三处共用）：**先按列（x 升序），同列再按行（y 升序）**。
//   ★ 不能用"按端口组（top/bottom）分块"——那会得到 1¶3¶5¶2¶4¶6，与图纸上的上下对不上。
window.__sortPortsForDisplay = function (ports) {
    const pos = (p) => {
        const a = (p && p.args) || {};
        return { x: Number(a.x) || 0, y: Number(a.y) || 0 };
    };
    return (ports || []).slice().sort((a, b) => {
        const pa = pos(a), pb = pos(b);
        if (pa.x !== pb.x) return pa.x - pb.x;   // ① 列：从左到右
        return pa.y - pb.y;                      // ② 同列：上 → 下
    });
};

// ★★ 2026-10-27 用户定版：「**端口旁边的才是连接点代号**」。
//   · 唯一真源 = 端口标签 `port.attrs.text.text`（画在端口圆旁边的那几个 A1/A2）；
//   · 端口 `id` 是导线的挂接点，**绝不改**（改了整条线的端点就断了）；
//   · 旧实现把它当普通属性塞进 data.attributes["连接点代号"]，再被 formatSpecSummary
//     拼进"描述"文字 ⇒ 元件下方重复出现 A1¶A2，而端口旁边一个字都没变（用户实锤）。
//   入参两态：
//     · 数组（按 __sortPortsForDisplay 顺序的代号）/ 字符串 'A1¶A2'；
//     · [{id,name}, …]（宿主下发，按端口 id 精确匹配 —— 顺序漂移也不会串位）。
window.updateCellPortNames = function (cellId, names) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到图元 " + cellId };
    const ports = window.__sortPortsForDisplay((typeof cell.getPorts === "function") ? cell.getPorts() : []);
    if (!ports.length) return { ok: false, message: "该图元没有连接点" };

    // 归一成 Map<portId, name>
    // ★★ 2026-10-27 用户报障「端口显示 json 字符串」：宿主按既有约定**双序列化**下发
    //   （JS 收到的是字符串 '[{"id":"A1","name":"A1"}, …]'），旧实现只认数组 ⇒ 整串被
    //   按分隔符切开，每个端口拿到 `[{"id":"A1"` / `"name":"A1"}` 这种碎片，端口旁直接显示 JSON。
    //   ⇒ 先尝试 JSON.parse（兼容单/双序列化与直接对象），失败才当分隔符文本处理。
    let payload = names;
    if (typeof payload === "string") {
        const s = payload.trim();
        if (s.charAt(0) === "[" || s.charAt(0) === "{") {
            try {
                const parsed = JSON.parse(s);
                if (parsed) payload = parsed;
            } catch (e) { /* 不是 JSON：按 '1¶2¶3' 文本处理 */ }
        }
    }

    const byId = new Map();
    const seq = [];
    if (payload && typeof payload === "object" && !Array.isArray(payload)) {
        // 单个 {id,name}
        const pid = String(payload.id == null ? "" : payload.id).trim();
        if (pid) byId.set(pid, String(payload.name == null ? "" : payload.name).trim());
    } else if (Array.isArray(payload) && payload.some((x) => x && typeof x === "object")) {
        payload.forEach((x) => {
            if (!x || typeof x !== "object") return;
            const pid = String(x.id == null ? "" : x.id).trim();
            const nm = String(x.name == null ? "" : x.name).trim();
            if (pid) byId.set(pid, nm);
        });
    } else {
        let list = [];
        if (Array.isArray(payload)) list = payload;
        else {
            const s = String(payload == null ? "" : payload).trim();
            list = s ? s.split(/[¶,;，；\s]+/).map((x) => x.trim()).filter((x) => x !== "") : [];
        }
        seq.push(...list);
    }

    const applied = [];
    ports.forEach((p, i) => {
        const v = byId.has(String(p.id))
            ? byId.get(String(p.id))
            : (seq[i] === undefined ? "" : String(seq[i]).trim());
        // 空 = 该端口不改；以 { / [ 开头 = JSON 残片（解析失败兜底），宁可不改也不写到端口上
        if (!v || v.charAt(0) === "{" || v.charAt(0) === "[") { applied.push(""); return; }
        try { cell.portProp(p.id, "attrs/text/text", v); } catch (e) { }
        applied.push(v);
    });
    // 端口标签是 ports.items 的一部分（随 toJSON 序列化）→ 存盘/重开自动保留。
    // 历史数据里 data.attributes["连接点代号"] 是旧的"第二真源"，顺手清掉防再次混进描述。
    try {
        const d = cell.getData() || {};
        if (d.attributes && d.attributes["连接点代号"] !== undefined) {
            const attrs = Object.assign({}, d.attributes);
            delete attrs["连接点代号"];
            window.mergeCellData(cell, { attributes: attrs });
        }
    } catch (e) { }

    // ★★★ 2026-11-14 用户订正语义（推翻同日早些时候的实现）：
    //   **连接点代号 = 端口标签 = PLC 地址**（`Q0.0` / `I0.0`），通讯时用
    //   「设备标识符.连接点代号」（如 `A1.I0.0`）；而 `-X10:6` 是**插头号**，
    //   只在画布上有意义，与连接点代号毫无关系。
    //   ⇒ 本函数改「连接点代号」**只写上面的端口标签**，到此为止。
    //   ✗ 曾经在这里把同一个值同步进 pinText 丝印 —— 那是把连接点代号写成插头号，
    //     实测把图上的 `-X10:6` 覆盖成 `-I0.0`（插头号彻底丢失）。已撤销，别再犯。
    //   ✗ 也不要顺手写 addrText：那是**通道地址**的绘制态，由 9.plc.js 通道分配维护，
    //     从端口名写过去会让端口标签与通道表分叉。

    return { ok: true, count: ports.length, names: applied };
};

// 更新属性
window.updateCellAttributes = function (cellId, attributesJson) {
    const cell = graph.getCellById(cellId);
    if (!cell) return;
    try {
        const attrs = JSON.parse(attributesJson);

        // ★ 2026-10-27：「连接点代号」不是属性，是端口标签 → 转交 updateCellPortNames，
        //   且**不进** data.attributes（既防双真源，也防它经 formatSpecSummary 混进描述文字）。
        // ★★ 2026-10-27：电位源（定义点/连接点）的「电位名称」唯一真源是 data.label。
        //   弹窗回写的 attributes 是**开窗时的旧快照**，会把 updateCellLabel 刚改的新名字
        //   又覆盖回旧值（实测：图上显示 L1、属性表却还是默认的 +24V）⇒ 这里以 label 为准回正。
        try {
            const st = String(((cell.getData && cell.getData()) || {}).symbolType || "");
            if (/^Potential_(Definition|Connection)_Point$/.test(st)) {
                const lb = String(((cell.getData && cell.getData()) || {}).label || "").trim();
                if (lb) attrs["电位名称"] = lb;
            }
        } catch (e) { }

        const connKeys = ["连接点代号", "ConnectionPoint", "TerminalDesignation"];
        let connVal;
        connKeys.forEach((k) => {
            if (attrs[k] !== undefined) { if (connVal === undefined) connVal = attrs[k]; delete attrs[k]; }
        });
        if (connVal !== undefined && String(connVal).trim() !== "") {
            window.updateCellPortNames(cellId, connVal);
        }

        // 合并写回：整体替换会一同抹掉 symbolType / label / potential
        window.mergeCellData(cell, { attributes: attrs });

        // ★ 电缆定义线：属性对话框改完 → 同步铭牌四段文字（-W1 / 3x1.5mm² / 300/500V / 描述）
        const st = (cell.getData() || {}).symbolType;
        if (st === "Cable_Definition_Line" && typeof window.syncCableDefNameplate === "function") {
            window.syncCableDefNameplate(cell, attrs);
        }

        // 提取主要规格文字，更新到画布图元的 spec 文本上
        const summary = formatSpecSummary(attrs);

        // 如果该元件拥有 spec 属性选择器，实时刷新画布显示
        const currentAttrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
        if (currentAttrs && currentAttrs.spec) {
            cell.setAttrByPath("spec/text", summary);
        }
        console.log(`[属性同步] 元件 ${cellId} 属性已更新，画布规格显示为: ${summary}`);
    } catch (e) {
        console.error("更新属性失败", e);
    }
};

// ★ 更新元件的结构标识符（高层代号 = / 位置代号 +）
//   数据落 cell.data.higherLevel / cell.data.location（报表 / 关联参考 / 端子排汇总消费）；
//   若图元带 fullTag 显示选择器，同步重算 "=高层+位置-位号"。
//   ★ 必须走 mergeCellData：X6 setData 是整体替换，会抹掉 symbolType/attributes。
window.updateCellStructure = function (cellId, higherLevel, location, docType) {
    const cell = graph.getCellById(cellId);
    if (!cell) return { ok: false, message: "未找到图元 " + cellId };
    const h = String(higherLevel == null ? "" : higherLevel).trim();
    const l = String(location == null ? "" : location).trim();
    // ★ 文档类型(&)是**页级**结构，元件继承所在页并落 data.docType（供树/报表），
    //   但**不进**完整设备标识符（用户定版：=高层+位置-位号，见 C# FullDeviceTag）。
    const t = String(docType == null ? "" : docType).trim();
    window.mergeCellData(cell, { higherLevel: h, location: l, docType: t });
    window.__rebuildFullTagText(cell);
    return { ok: true, higherLevel: h, location: l, docType: t };
};

// ★ 重算图元上的「完整设备标识符」文本 = =高层 +位置 -位号（唯一实现，别处不要各写一遍）
window.__rebuildFullTagText = function (cell) {
    if (!cell) return "";
    const attrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
    if (!attrs || !attrs.fullTag) return "";
    const d = cell.getData() || {};
    const h = String(d.higherLevel == null ? "" : d.higherLevel).trim();
    const l = String(d.location == null ? "" : d.location).trim();
    const name = String(d.label == null ? "" : d.label).trim();
    const tagPart = name ? (name.indexOf("-") === 0 ? name : "-" + name) : "";
    const full = (h ? "=" + h : "") + (l ? "+" + l : "") + tagPart;
    try { cell.setAttrByPath("fullTag/text", full); } catch (e) { }
    return full;
};

// ★★ 结构标识符「改名」在画布上的落地（宿主 ApplyStructureRenamesAsync 调用）。
//   背景（用户 2026-10-27「修改后保存无效」）：结构库只是代号→描述的字典，
//   每个图元各存自己的 data.higherLevel / location / docType；只改字典不级联引用，
//   图上永远是旧代号，下次 SyncStructureIdentifiersFromCanvas 还会把旧代号加回库。
window.__renameStructureCode = function (kind, oldCode, newCode) {
    const prop = (kind === "Location") ? "location" : (kind === "DocType" ? "docType" : "higherLevel");
    const o = String(oldCode == null ? "" : oldCode).trim();
    const n = String(newCode == null ? "" : newCode).trim();
    if (!o || !n || o === n) return { changed: 0 };
    let changed = 0;
    (graph.getNodes() || []).forEach((cell) => {
        const d = cell.getData() || {};
        if (String(d[prop] == null ? "" : d[prop]).trim() !== o) return;
        const patch = {};
        patch[prop] = n;
        window.mergeCellData(cell, patch);
        window.__rebuildFullTagText(cell);
        changed++;
    });
    return { changed };
};

// ★ 更新元件功能文本（cell.data.functionText；报表 / 关联参考 / 端子工艺功能消费）
window.updateCellFunctionText = function (cellId, text) {
    const cell = graph.getCellById(cellId);
    if (!cell) return { ok: false, message: "未找到图元 " + cellId };
    const t = String(text == null ? "" : text);
    window.mergeCellData(cell, { functionText: t });
    const currentAttrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;
    if (currentAttrs && currentAttrs.funcText) cell.setAttrByPath("funcText/text", t);
    if (currentAttrs && currentAttrs.funcTag) cell.setAttrByPath("funcTag/text", t);
    return { ok: true };
};

// ★ 「部件」Tab（BOM）真实回写：部件分配表逐行落 cell.data.parts
//   （部件编号/订货号/数量/部件变量/项目单位数量/制造商/供应商）。
//   纯数据字段、无画布呈现 → 只 mergeCellData，不碰 attrs。
//   cell.data 随 graph.toJSON() 整体序列化进图纸 JSON → 存盘 / 重开图纸 / 重开对话框
//   （getCellDisplayInfo 回读）全程保留，实现「部件数据落盘」。
//   ★ 必须走 mergeCellData：X6 setData 是整体替换，会抹掉 symbolType/attributes。
//   ★ 只保留 7 个业务字段并过滤「部件编号为空」的占位行，防脏数据进存档；
//     传空数组 = 用户删完了所有行，语义正确（parts 置空）。
window.updateCellParts = function (cellId, partsJson) {
    const cell = graph.getCellById(cellId);
    if (!cell) return { ok: false, message: "未找到图元 " + cellId };

    // ★ 入参容错：宿主按 updateCellDisplayProps 同款口径双序列化传字符串字面量；
    //   若调用方直接传数组字面量也兼容（防"只序列化一次 → JSON.parse 抛错 → 误抹空"）。
    let list = [];
    try {
        if (Array.isArray(partsJson)) list = partsJson;
        else list = JSON.parse(partsJson || "[]") || [];
    } catch (e) { list = []; }
    if (!Array.isArray(list)) list = [];

    const num = (v, dflt) => {
        const n = Math.floor(Number(v));
        return isFinite(n) && n > 0 ? n : dflt;
    };
    const txt = (v) => String(v == null ? "" : v).trim();
    // ★ 字段名双形态兼容：宿主 C# 匿名类型序列化应为 camelCase（partNumber…），
    //   但若哪一天投影写成 PascalCase，这里也不能静默把整表过滤成空（曾因此"应用无效"）。
    const pick = (o, ...keys) => {
        for (const k of keys) { const v = o[k]; if (v !== undefined && v !== null) return v; }
        return undefined;
    };

    const parts = [];
    list.forEach((p) => {
        if (!p) return;
        const partNumber = txt(pick(p, "partNumber", "PartNumber"));
        if (!partNumber) return;                       // 空编号 = 占位行，不入档
        parts.push({
            partNumber: partNumber,
            orderNumber: txt(pick(p, "orderNumber", "OrderNumber")),
            count: num(pick(p, "count", "Count"), 1),
            partVariable: txt(pick(p, "partVariable", "PartVariable")) || "1",
            unitQty: num(pick(p, "unitQty", "UnitQty"), 1),
            manufacturer: txt(pick(p, "manufacturer", "Manufacturer")),
            supplier: txt(pick(p, "supplier", "Supplier"))
        });
    });

    window.mergeCellData(cell, { parts: parts });
    return { ok: true, count: parts.length };
};

// ★ 「显示」Tab（图形参数）真实回写：位号 / 规格 的 X·Y·字号·颜色。
//   data.textLayouts 记录自定义排版（导出 / 另存 / 反选回显一致），attrs 同步刷新画布。
window.updateCellDisplayProps = function (cellId, labelLayoutJson, specLayoutJson) {
    const cell = graph.getCellById(cellId);
    if (!cell) return { ok: false, message: "未找到图元 " + cellId };

    let label = {}, spec = {};
    try { label = JSON.parse(labelLayoutJson || "{}") || {}; } catch (e) { label = {}; }
    try { spec = JSON.parse(specLayoutJson || "{}") || {}; } catch (e) { spec = {}; }

    const merged = Object.assign({}, (cell.getData() || {}).textLayouts || {});

    const applyOne = (selector, lay) => {
        if (!lay) return;
        const num = (v) => (v === undefined || v === null || v === "" || !isFinite(Number(v))) ? null : Number(v);
        const x = num(lay.x), y = num(lay.y), fs = num(lay.fontSize);
        if (x !== null) cell.setAttrByPath(selector + "/x", x);
        if (y !== null) cell.setAttrByPath(selector + "/y", y);
        if (fs !== null && fs > 0) cell.setAttrByPath(selector + "/fontSize", fs);
        if (lay.color) cell.setAttrByPath(selector + "/fill", String(lay.color));
        merged[selector] = Object.assign({}, merged[selector] || {}, {
            x: x !== null ? x : (merged[selector] || {}).x,
            y: y !== null ? y : (merged[selector] || {}).y,
            fontSize: fs !== null ? fs : (merged[selector] || {}).fontSize,
            color: lay.color ? String(lay.color) : (merged[selector] || {}).color
        });
    };
    applyOne("label", label);
    applyOne("spec", spec);

    window.mergeCellData(cell, { textLayouts: merged });
    if (typeof scheduleNodeVisualRefresh === "function") scheduleNodeVisualRefresh(cell);
    return { ok: true };
};

// ★ 「显示」Tab 反查：把某个图元**真实的**图形参数回吐给宿主（放置元件后弹属性对话框时用）。
//   没有它，放置场景只能拿默认值 → 「显示」Tab 改 X/Y/字号要么不生效，
//   要么 RotationAngle 默认 0 把用户刚转好方向的图元转回去（setCellRotation 收绝对角）。
//   取值口径与 nodeSelected 通道（本文件分支 2-C）完全一致。
window.getCellDisplayInfo = function (cellId) {
    if (typeof graph === "undefined" || !graph) return null;
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return null;

    const data = cell.getData() || {};
    const size = cell.getSize();
    const attrs = (typeof cell.getAttrs === "function" ? cell.getAttrs() : cell.attrs) || {};
    const customLayouts = data.textLayouts || {};

    const labelX = customLayouts.label?.x ?? attrs.label?.x ?? (size.width / 2);
    const labelY = customLayouts.label?.y ?? attrs.label?.y ?? (size.height / 2);
    const labelFontSize = customLayouts.label?.fontSize ?? attrs.label?.fontSize ?? 11;

    const specX = customLayouts.spec?.x ?? attrs.spec?.x ?? (size.width / 2);
    const specY = customLayouts.spec?.y ?? attrs.spec?.y ?? (size.height / 2 + 15);
    const specFontSize = customLayouts.spec?.fontSize ?? attrs.spec?.fontSize ?? 9;

    // ★ 真实连接点（端口）列表：口径与 nodeSelected 通道（分支 2-C）完全一致。
    //   属性对话框「符号数据」Tab 的连接点图示 / 连接点数，以及「线圈」Tab 的
    //   连接点代号（A1¶A2…）都以它为准 —— 没有它，放置场景只能拿假默认值。
    const portsList = [];
    if (typeof cell.getPorts === 'function') {
        // ★ 2026-10-27：连接点代号按「上组全列 → 下组全列」排序输出（三相器件 1¶3¶5¶2¶4¶6），
        //   与回写通道 updateCellPortNames 共用同一个排序函数，保证弹窗看到的就是端口旁的顺序。
        const _rawPorts = cell.getPorts();
        const _sortedPorts = (typeof window.__sortPortsForDisplay === "function")
            ? window.__sortPortsForDisplay(_rawPorts) : _rawPorts;
        _sortedPorts.forEach(p => {
            const args = p.args || {};
            const textAttrs = p.attrs?.text || {};
            portsList.push({
                id: p.id,
                name: textAttrs.text !== undefined ? textAttrs.text : p.id,
                x: Math.round(args.x !== undefined ? args.x : 0),
                y: Math.round(args.y !== undefined ? args.y : 0),
                offsetX: Number(textAttrs.dx) || 0,
                offsetY: Number(textAttrs.dy) || 0,
                group: p.group || "",
                isGland: String(p.group || "") === "sys_gland",
            });
        });
    }

    // ★ 2026-10-27：电位源的「电位名称」以 label 为准（历史数据里这两个字段可能不一致）
    const attrsOut = Object.assign({}, data.attributes || {});
    try {
        if (/^Potential_(Definition|Connection)_Point$/.test(String(data.symbolType || ""))) {
            const lb = String(data.label || "").trim();
            if (lb) attrsOut["电位名称"] = lb;
        }
    } catch (e) { }

    return {
        label: (typeof getNodeLabelText === "function") ? getNodeLabelText(cell) : "",
        attributes: attrsOut,
        labelX: Number(labelX) || 0,
        labelY: Number(labelY) || 0,
        labelFontSize: Number(labelFontSize) || 11,
        labelColor: (customLayouts.label?.color ?? attrs.label?.fill) || "",
        specX: Number(specX) || 0,
        specY: Number(specY) || 0,
        specFontSize: Number(specFontSize) || 9,
        specColor: (customLayouts.spec?.color ?? attrs.spec?.fill) || "",
        rotation: (typeof cell.getAngle === "function" ? cell.getAngle() : 0) || 0,
        // ★ 符号变量（EPLAN Variant A~H）：空串 = 从未设置过，即原厂默认排版（等同变量 A）
        variant: data.currentVariant || "",
        // ★ 部件分配表（BOM）：属性对话框「部件」Tab 回显源（见 updateCellParts）。
        //   没有该字段（旧图纸 / 未分配部件）→ 空数组，对话框表格为空、不预置演示行。
        parts: Array.isArray(data.parts) ? data.parts : [],
        // ★ 真实连接点（端口）：对话框「符号数据」Tab 连接点图示 + 连接点代号回填源。
        ports: portsList,
        // ★ PLC 插头号（2026-11-14 用户需求）：放置弹窗走 getCellDisplayInfo 拉实况，
        //   必须带上这两个字段，否则「刚放置的 PLC IO」打开弹窗时该段不出现 / 插头号是空的。
        ...plcPlugInfo(cell),
    };
};

// ★ 显式设置图元旋转角（绝对角，度）：与 rotateSelectedComponent 同机制，
//   把「步进 90°」换成「目标角」，供属性对话框「方向 / 角度」直接输入；
//   保持包围盒中心不漂移（与旋转按钮一致）。
window.setCellRotation = function (cellId, angleDeg) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return { ok: false, message: "未找到图元" };
    const target = Number(angleDeg);
    if (!isFinite(target)) return { ok: false, message: "角度非法" };

    const norm = (a) => ((Number(a) % 360) + 360) % 360;
    const current = cell.getAngle ? cell.getAngle() : 0;
    let delta = norm(target) - norm(current);
    if (delta > 180) delta -= 360;
    if (delta < -180) delta += 360;
    if (Math.abs(delta) < 0.01) return { ok: true, angle: norm(target) };

    const before = cell.getBBox ? cell.getBBox() : null;
    cell.rotate(delta);
    if (before) {
        try {
            const after = cell.getBBox();
            const dx = (before.x + before.width / 2) - (after.x + after.width / 2);
            const dy = (before.y + before.height / 2) - (after.y + after.height / 2);
            if (Math.abs(dx) > 0.01 || Math.abs(dy) > 0.01) cell.position(after.x + dx, after.y + dy);
        } catch (e) { /* 自定义 shape 不支持 getBBox */ }
    }
    if (typeof ensureNodeBaseData === "function") ensureNodeBaseData(cell);
    if (typeof scheduleNodeVisualRefresh === "function") scheduleNodeVisualRefresh(cell);
    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
    if (typeof notifyWpfNodeUpdated === "function") notifyWpfNodeUpdated(cell);
    return { ok: true, angle: norm(target) };
};

// ★ 关联参考跳转定位：按位号（label）找图元 → 选中 + 视图居中 + 金色闪烁高亮。
//   切页后画布是异步 loadDiagram 的，找不到时由前端内部有界重试（宿主也可再次调用）。
window.focusCellByLabel = function (label) {
    if (typeof graph === "undefined" || !graph) return { ok: false, message: "画布未就绪" };
    const key = String(label == null ? "" : label).trim();
    if (!key) return { ok: false, message: "空标识" };
    const norm = (s) => String(s || "").trim().replace(/^-+/, "").toUpperCase();
    const want = norm(key);
    let hit = null;
    graph.getCells().forEach((c) => {
        if (hit) return;
        const d = (c.getData && c.getData()) || {};
        if (norm(d.label) === want) hit = c;
    });
    if (!hit) return { ok: false, message: "本页未找到 " + key };

    try {
        const selection = graph.getPlugin("selection");
        if (selection && selection.cleanSelection) selection.cleanSelection();
        if (selection && typeof selection.select === "function") selection.select(hit);
        window.lastSelectedCell = hit;
        if (typeof graph.centerCell === "function") graph.centerCell(hit, { padding: 120 });
        else if (typeof graph.centerContent === "function") graph.centerContent();
        // 金色呼吸高亮 1.6s 后自动撤除（不能常驻：会干扰后续审计红框）
        if (typeof window.setCellViewClass === "function") {
            window.setCellViewClass(hit, "cell-jump-flash", true);
            setTimeout(() => {
                try { window.setCellViewClass(hit, "cell-jump-flash", false); } catch (e) { /* 画布已销毁 */ }
            }, 1600);
        }
        return { ok: true, id: hit.id, label: key };
    } catch (e) {
        return { ok: false, message: String(e && e.message || e) };
    }
};

// ★ 设备导航树「双击设备 → 画布聚焦高亮」专用入口：
//   优先按 cell id 精确命中（同一张图上可能重号），命中不到再退化为按位号匹配，
//   与 focusCellByLabel 同一套「选中 + centerCell + 金色闪烁 + 上报宿主」行为。
window.focusCellByIdOrLabel = function (cellId, label) {
    if (typeof graph === "undefined" || !graph) return { ok: false, message: "画布未就绪" };

    let hit = null;
    const key = String(cellId == null ? "" : cellId).trim();
    if (key) {
        try { hit = graph.getCellById(key); } catch (e) { hit = null; }
    }
    if (!hit) {
        const want = String(label == null ? "" : label).trim().replace(/^-+/, "").toUpperCase();
        if (want) {
            graph.getCells().forEach((c) => {
                if (hit) return;
                const d = (c.getData && c.getData()) || {};
                if (String(d.label || "").trim().replace(/^-+/, "").toUpperCase() === want) hit = c;
            });
        }
    }
    if (!hit) return { ok: false, message: "本页未找到目标设备" };

    try {
        // 1. 程序化选中（cleanSelection 后单选，避免多选残留）
        const selection = graph.getPlugin("selection");
        if (selection && selection.cleanSelection) selection.cleanSelection();
        if (selection && typeof selection.select === "function") selection.select(hit);
        window.lastSelectedCell = hit;

        // 2. 画布居中
        if (typeof graph.centerCell === "function") graph.centerCell(hit, { padding: 120 });

        // 3. 金色闪烁高亮 1.6s（复用 cell-jump-flash，同关联参考跳转的视觉反馈）
        if (typeof window.setCellViewClass === "function") {
            window.setCellViewClass(hit, "cell-jump-flash", true);
            setTimeout(() => {
                try { window.setCellViewClass(hit, "cell-jump-flash", false); } catch (e) { /* 画布已销毁 */ }
            }, 1600);
        }

        // 4. ★ 复用 click 的统一上报口径 → 右侧属性面板/属性 Tab 与实际点击完全一致
        if (typeof window.emitCellSelection === "function") window.emitCellSelection(hit);

        return { ok: true, id: hit.id, label: label };
    } catch (e) {
        return { ok: false, message: String(e && e.message || e) };
    }
};

// ★ 设备导航树「右键删除设备 → 图纸同步删除」专用入口：
//   按 cell id 精确删除**单个**图元，并顺带清掉挂在它上面的导线
//   （与 Delete 键 / Ribbon「删除」按钮 deleteSelectedCells 同一套语义，
//    否则删了元件会留下悬空的断线）。
window.deleteCellById = function (cellId) {
    if (typeof graph === "undefined" || !graph) return { ok: false, message: "画布未就绪" };

    const key = String(cellId == null ? "" : cellId).trim();
    if (!key) return { ok: false, message: "缺少图元 id" };

    let hit = null;
    try { hit = graph.getCellById(key); } catch (e) { hit = null; }
    if (!hit) return { ok: false, message: "本页未找到目标图元" };

    // 收集关联边，避免删掉元件后留下悬空断线
    const toRemove = new Set([hit]);
    try {
        if (typeof hit.isNode === "function" && hit.isNode()) {
            graph.getConnectedEdges(hit).forEach((edge) => toRemove.add(edge));
        }
    } catch (e) { /* 无邻接边 */ }

    graph.removeCells(Array.from(toRemove));

    // 清理选中态（删的正是当前选中项时）
    if (window.lastSelectedCell === hit) window.lastSelectedCell = null;
    const selection = graph.getPlugin("selection");
    if (selection && typeof selection.cleanSelection === "function") selection.cleanSelection();
    else if (typeof graph.cleanSelection === "function") graph.cleanSelection();

    // 重新计算接线汇合点
    if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();

    // 通知 WPF 属性面板清空
    postToHost({ type: "nodeSelected", id: null });

    console.log(`[设备删除] 已移除图元 ${key}（含关联导线 ${toRemove.size - 1} 条）`);
    return { ok: true, id: key, removed: toRemove.size };
};

// 修改导线线号
window.updateEdgeWireNumber = function (edgeId, newWireNumber) {
    const edge = graph.getCellById(edgeId);
    if (!edge || !edge.isEdge()) return;

    edge.setData({ ...(edge.getData() || {}), wireNumber: newWireNumber });
    // 清空并重新生成线号标注（若用户拖动过线号，保留其拖动位置）
    if (typeof applyWireLabel === 'function') applyWireLabel(edge, newWireNumber);
    else edge.setLabels(wireLabel(newWireNumber));
};


// 节点双击编辑 (图框标题栏 + 说明文本 + 几何图元)
/**
 * ★ 2026-10-27 用户定版：**双击任何元件/文本 → 右侧属性面板**，不再就地编辑、不再弹 prompt。
 *   例外（不属于"元件属性"，另文处理）：A3 图框标题栏、Table_* 图纸表单、Sys_* 控制箱
 *   （控制箱有"格兰头"专用 Tab，暂留原对话框）。
 */
window.__openPropsFor = function (node) {
    try {
        if (!node || !node.isNode || !node.isNode()) return false;
        const d = (node.getData && node.getData()) || {};
        const t = String(d.symbolType || "");
        if (/^A3_/i.test(t)) return false;                 // 图框标题栏（图纸表单，非元件）
        if (/^Table_/i.test(t)) return false;              // 工程表格（图纸表单，非元件）

        // ★ 2026-10-27 用户定版②：双击弹**属性弹窗**（右侧属性面板后期删除）。
        //   三个核心参数：设备标识符（displayTag/fullTag）、连接点代号（ports，随 nodeSelected 上报）、
        //                 功能文本（functionText）。
        try { if (typeof window.emitCellSelection === "function") window.emitCellSelection(node); } catch (e) { }
        const attrs = (node.getAttrs ? node.getAttrs() : node.attrs) || {};
        const attrLabel = attrs.label && attrs.label.text !== undefined ? String(attrs.label.text) : "";

        // ★★ 2026-10-28 修「QF0 位置代号读到旧值 CAB1」（用户：属性对话框修改保存无效）：
        //   旧实现 `fullTag: d.fullDeviceTag || d.label` —— 读的是**历史残留字段**
        //   data.fullDeviceTag（写进去后就再也不随 data.higherLevel/location 更新），
        //   宿主再从这个旧文本里 ExtractStructureCode 反解出 +CAB1 ⇒ 面板/对话框永远显示旧位置代号。
        //   正解：按当前 data 实时拼（与 __rebuildFullTagText 完全同口径），
        //   同时把结构三元组原样上报，宿主不再靠文本反解。
        const _h = String(d.higherLevel == null ? "" : d.higherLevel).trim();
        const _l = String(d.location == null ? "" : d.location).trim();
        const _dt = String(d.docType == null ? "" : d.docType).trim();
        const _name = String(d.label == null ? "" : d.label).trim();
        const _tagPart = _name ? (_name.indexOf("-") === 0 ? _name : "-" + _name) : "";
        const _full = (_h ? "=" + _h : "") + (_l ? "+" + _l : "") + _tagPart;
        postToHost({
            type: "openDevicePropertiesDialog",
            id: node.id,
            symbolType: t,
            displayTag: String(d.label || attrLabel || ""),
            fullTag: _full || String(d.fullDeviceTag || d.label || attrLabel || ""),
            higherLevel: _h,
            location: _l,
            docType: _dt,
            functionText: String(d.functionText || ""),
            techParam: String(d.techParam || ""),
        });
        return true;
    } catch (e) { return false; }
};

graph.on("node:dblclick", ({ node, e }) => {
    e.stopPropagation();

    // ★ 统一入口（拦截所有就地编辑/弹窗分支）
    if (window.__openPropsFor(node)) return;

    // ★ 系统符号（控制箱）：双击打开「控制箱属性」对话框（常规 + 格兰头 Tab）
    if (node && node.isNode && node.isNode() &&
        window.__symbolKindOf(node.data && node.data.symbolType) === "system") {
        const sz = node.getSize();
        const counts = window.getGlandCounts(node.id);
        if (typeof postToHost === "function") {
            postToHost({
                type: "openSystemSymbolProps",
                cellId: node.id,
                symbolType: (node.getData() || {}).symbolType || "",
                label: (node.getData() || {}).label || "",
                cabinetType: (node.getData() || {}).cabinetType || "",
                width: Math.round(Number(sz.width) || 0),
                height: Math.round(Number(sz.height) || 0),
                glands: counts,
            });
        }
        return;
    }

    // 分支 1：A3 图框标题栏文字双击 (就地精准修改各格子文字)
    if (window.__isTitleFrameSymbolType(node.data?.symbolType)) {
        const target = e.target;
        if (target.tagName !== "text" && target.tagName !== "tspan") return;

        // 反查双击的是哪个 selector (如 valDesign, valMainTitle, valDocNo 等)
        const textElement = target.tagName === "tspan" ? target.parentElement : target;
        const matchedSelector = window.__matchSelectorByText(node, textElement);

        if (!matchedSelector) return;

        // 弹出简洁的原生修改框
        const oldVal = textElement.textContent;
        const newVal = prompt("修改标题栏内容:", oldVal);
        if (newVal !== null && newVal.trim() !== "") {
            const val = newVal.trim();
            const updateObj = {};
            updateObj[matchedSelector] = val;

            // 调用全局更新图框方法
            if (typeof window.updateSheetTitleBlock === "function") {
                window.updateSheetTitleBlock(updateObj);
            } else {
                node.setAttrByPath(`${matchedSelector}/text`, val);
            }

            // 同步通知 WPF 属性面板
            postToHost({
                type: "titleBlockUpdated",
                field: matchedSelector,
                value: val
            });
        }
        return;
    }

    // 封面页、目录页、任意文字直接双击就地编辑！
    const isSheetOrDoc = window.__isCoverSheetSymbolType(node.data?.symbolType) ||
        window.__isDirectorySheetSymbolType(node.data?.symbolType);

    if (isSheetOrDoc) {
        const target = e.target;
        if (target.tagName !== "text" && target.tagName !== "tspan") return;

        const textElement = target.tagName === "tspan" ? target.parentElement : target;
        const matchedSelector = window.__matchSelectorByText(node, textElement);

        if (!matchedSelector) return;

        const oldVal = textElement.textContent;
        const newVal = prompt("修改图纸文本内容:", oldVal);
        if (newVal !== null && newVal.trim() !== "") {
            const val = newVal.trim();
            // 瞬间回写 SVG text
            node.setAttrByPath(`${matchedSelector}/text`, val);
            postToHost({ type: "statusNotice", message: `已更新图面文字: ${val}` });
        }
        return;
    }


    // ★ 工程表格表单（Table_*）：内容是"线 + 文本"构造的，必须可编辑。
    //   分支 A：命中 <text>/<tspan> → 反查 selector → 就地改文字
    //           （同名文本用"属性锚点(x,y) 离点击点最近"消歧，避免改错格子）
    //   分支 B：命中表格空白格 → 按 formTable 登记的几何反算 (行, 列) → 写入该格
    //   两种改动都登记为"手工值"（setTableCellText 默认 manual），
    //   之后 Ribbon「更新报表」重刷宏 / 行数据时不会把它冲掉。
    if (window.__isTableFormSymbolType && window.__isTableFormSymbolType(node.data?.symbolType)) {
        const target = e.target;
        const isTextEl = !!target && (target.tagName === "text" || target.tagName === "tspan");
        const attrsNow = node.getAttrs ? node.getAttrs() : (node.attrs || {});
        const pt = graph.clientToLocal(e.clientX, e.clientY);
        const np = node.getPosition();
        const lx = pt.x - np.x, ly = pt.y - np.y;

        let selector = null, oldVal = "";

        if (isTextEl) {
            const textElement = target.tagName === "tspan" ? target.parentElement : target;
            const clicked = String(textElement.textContent || "");
            let best = null, bestD = Infinity;
            Object.keys(attrsNow).forEach((sel) => {
                const a = attrsNow[sel];
                if (!a || typeof a.text !== "string") return;
                if (a.text !== clicked) return;
                const ax = Number(a.x), ay = Number(a.y);
                if (!isFinite(ax) || !isFinite(ay)) return;
                const d2 = (ax - lx) * (ax - lx) + (ay - ly) * (ay - ly);
                if (d2 < bestD) { bestD = d2; best = sel; }
            });
            selector = best;
            oldVal = clicked;
        } else {
            const hit = (typeof window.tableCellFromLocalPoint === "function")
                ? window.tableCellFromLocalPoint(node, lx, ly) : null;
            if (hit && hit.selector) {
                selector = hit.selector;
                oldVal = String(node.getAttrByPath(selector + "/text") || "");
            }
        }

        if (!selector) return;

        const newVal = prompt("修改表格内容:", oldVal);
        if (newVal !== null && newVal !== oldVal) {
            if (typeof window.setTableCellText === "function") {
                window.setTableCellText(node, selector, newVal, { manual: true });
            } else {
                node.setAttrByPath(selector + "/text", newVal);
            }
            postToHost({ type: "statusNotice", message: `已更新表格内容: ${newVal === "" ? "(空)" : newVal}` });
        }
        return;
    }

    // 双击黑盒修改标识符
    if (node.data?.symbolType === "BlackBox_Location") {
        e.stopPropagation();
        const curBmk = node.data?.label || node.getAttrByPath("label/text") || "-U1";
        const newBmk = prompt("修改黑盒设备标识符 / 位置结构代号 (如 -U1 或 +FIELD):", curBmk);
        if (newBmk !== null && newBmk.trim() !== "") {
            const val = newBmk.trim();
            node.setAttrByPath("label/text", val);
            // ★ 只改 label 一个字段：必须走 mergeCellData。
            //   setData 是"整体替换"，会把 symbolType / attributes / 结构代号全抹掉 ——
            //   黑盒改一次名就失去身份（再双击走错分支、存盘后 markup 无法水合）。
            window.mergeCellData(node, { label: val });
            postToHost({ type: "statusNotice", message: `已更新黑盒标识: ${val}` });
        }
        return;
    }


    // 分支 2：工艺说明文本框 (TextNote / 支持多行长文本、固定宽度、自动折行)
    // ★ 修复要点：
    //   1) X6 的 cell.setData(obj) 是"整体替换"而不是合并 ——
    //      旧代码 node.setData({ label: val }) 会把 symbolType / attributes 全部抹掉，
    //      导致文本节点"改一次就失去身份"（再次双击走错分支、存盘后 markup 无法水合）。
    //   2) 正文取值以图面 attrs 为准，避免历史数据里 data.label 存的是位号(NOTE1)。
    //   3) 输入框延迟聚焦，避免与画布 mousedown→window.focus() 抢焦点。
    //   4) 支持 Esc 取消。
    if (node.data?.symbolType === "TextNote" || node.data?.isTextNote === true) {
        const attrsText = node.getAttrByPath("label/text");
        const rawCurrent = (attrsText !== undefined && attrsText !== null && attrsText !== "")
            ? attrsText
            : (node.data?.label || "");
        const currentText = String(rawCurrent);

        const pos = graph.localToClient(node.getPosition());
        const currentSize = node.getSize(); // 保持用户设定的固定宽度

        const textarea = document.createElement("textarea");
        textarea.value = currentText;
        textarea.placeholder = "请输入工艺说明 (支持多行回车，宽度固定)...";
        textarea.style.position = "fixed";
        textarea.style.left = `${pos.x}px`;
        textarea.style.top = `${pos.y}px`;
        textarea.style.width = `${currentSize.width}px`;
        textarea.style.height = `${currentSize.height}px`;
        textarea.style.zIndex = "99999";
        textarea.style.background = "#0A0E1A";
        textarea.style.color = "#E2E8F0";
        textarea.style.border = "1.5px solid #38BDF8";
        textarea.style.borderRadius = "3px";
        textarea.style.padding = "6px 8px";
        textarea.style.fontSize = "11px";
        textarea.style.fontFamily = "Arial, sans-serif";
        textarea.style.lineHeight = "1.4";
        textarea.style.outline = "none";
        textarea.style.boxSizing = "border-box";
        textarea.style.resize = "none";

        document.body.appendChild(textarea);

        let isTextareaDone = false;
        const finishTextareaEdit = (cancel) => {
            if (isTextareaDone) return;
            isTextareaDone = true;

            if (cancel) {
                textarea.remove();
                return;
            }

            const val = textarea.value.replace(/\s+$/, "");
            // ★ 允许完全删除文字：清空后就是空说明，不再回退占位文案
            const finalText = val;

            // ★ 合并式写回，绝不整体替换 data
            const data = node.getData() || {};
            data.label = finalText;
            node.setData(data);
            node.setAttrByPath("label/text", finalText);

            // 固定宽度，智能向下折算高度
            const fixedWidth = currentSize.width;
            const availableTextWidth = fixedWidth - 16;
            const charsPerLine = Math.max(10, Math.floor(availableTextWidth / 7.2));

            let totalLines = 0;
            finalText.split("\n").forEach(line => {
                const charCount = line.replace(/[^\x00-\xff]/g, "aa").length;
                totalLines += Math.max(1, Math.ceil(charCount / charsPerLine));
            });

            const newHeight = Math.max(40, Math.ceil((totalLines * 16 + 18) / 10) * 10);
            node.resize(fixedWidth, newHeight);

            // 通知 WPF 属性面板
            postToHost({
                type: "nodeSelected",
                id: node.id,
                symbolType: "TextNote",
                label: finalText,
                // ★ 同样必须带坐标（见 canvasGeomOf 注释），否则宿主记成 0,0
                ...canvasGeomOf(node),
                attributes: node.data?.attributes || {}
            });

            postToHost({ type: "statusNotice", message: "说明文本已更新" });
            textarea.remove();
        };

        textarea.addEventListener("blur", () => finishTextareaEdit(false));
        textarea.addEventListener("keydown", evt => {
            if (evt.key === "Escape") {
                evt.preventDefault();
                evt.stopPropagation();
                finishTextareaEdit(true);
                return;
            }
            // Enter 换行（多行说明）；Ctrl/Cmd + Enter 提交
            if (evt.key === "Enter" && (evt.ctrlKey || evt.metaKey)) {
                evt.preventDefault();
                textarea.blur();
            }
        });

        // 延迟聚焦：双击事件序列里画布会 window.focus()，同步 focus 会被抢走
        requestAnimationFrame(() => {
            try { textarea.focus(); textarea.setSelectionRange(textarea.value.length, textarea.value.length); } catch (err) { }
        });
        return;
    }

    // 分支 2b：EPLAN 标注 / 连接图元（电缆定义线 / 电位定义点 / 设备连接点）
    //   这三类图元的文字槽位由 13.systemdef.js 的引擎统一管理（含自动求交打标、
    //   按电位自动配色），双击语义必须走它们自己的入口；绝不能落到下面的
    //   "任意图元 label 单行编辑" 兜底分支 —— 那会把位号写进 label 槽位、破坏图面文字。
    if (typeof window.handleEplanSymbolDblClick === "function" &&
        window.handleEplanSymbolDblClick(node, e)) {
        return;
    }

    // 如果双击的是电气常规设备 (非图框、非说明框、非连接点)
    const isStandardComponent = !node.data?.isFrame &&
        node.data?.symbolType !== "TextNote" &&
        node.data?.symbolType !== "Device_Connection_Point";

    if (isStandardComponent) {
        e.stopPropagation();

        // 通知 WPF 弹出完整的 EPLAN 原厂级属性大对话框！
        const currentAttrs = node.getAttrs ? node.getAttrs() : node.attrs;
        const data = node.getData() || {};

        postToHost({
            type: "openDevicePropertiesDialog",
            id: node.id,
            symbolType: data.symbolType,
            displayTag: data.label || currentAttrs.label?.text || "-KM1",
            fullTag: data.fullDeviceTag || `=2+4-${data.label || "KM1"}`,
            functionText: data.functionText || "总电源",
            techParam: data.techParam || ""
        });
        return;
    }

    // 分支 3：绘制的几何图形 (矩形/电源控制箱、圆、或普通图元位号)
    // 覆盖在文字上方快速就地打字单行编辑
    const currentText = node.data?.label || node.getAttrByPath("label/text") || "";
    const view = graph.findViewByCell(node);
    if (!view || !view.container) return;

    // 找到文字的视口包围盒
    const textElem = view.container.querySelector("text") || view.container;
    const rect = textElem.getBoundingClientRect();

    const input = document.createElement("input");
    input.type = "text";
    input.value = currentText;

    const fontSize = node.getAttrByPath("label/fontSize") || 11;

    input.style.position = "fixed";
    input.style.left = `${Math.max(10, rect.left - 4)}px`;
    input.style.top = `${Math.max(10, rect.top - 2)}px`;
    input.style.minWidth = `${Math.max(80, rect.width + 16)}px`;
    input.style.height = `${Math.max(22, rect.height + 4)}px`;
    input.style.zIndex = "99999";
    input.style.background = "#0A0E1A";
    input.style.color = "#38BDF8";
    input.style.border = "1.5px solid #38BDF8";
    input.style.borderRadius = "3px";
    input.style.padding = "2px 6px";
    input.style.fontSize = `${fontSize}px`;
    input.style.fontFamily = "Arial, sans-serif";
    input.style.fontWeight = "bold";
    input.style.outline = "none";
    input.style.boxShadow = "0 0 8px rgba(56, 189, 248, 0.5)";

    document.body.appendChild(input);
    input.focus();
    input.select();

    let isInputDone = false;
    const finishInputEdit = () => {
        if (isInputDone) return;
        isInputDone = true;

        const val = input.value.trim();
        // ★ 允许完全删除文字：清空后就写空串，不再回退旧文字
        const finalText = val;

        // 回写图元
        node.setAttrByPath("label/text", finalText);

        const data = node.getData() || {};
        data.label = finalText;
        node.setData(data);

        // 同步通知 WPF
        postToHost({
            type: "nodeSelected",
            id: node.id,
            symbolType: data.symbolType || data.primitiveType || "custom",
            label: finalText,
            // ★ 同样必须带坐标（见 canvasGeomOf 注释），否则宿主记成 0,0
            ...canvasGeomOf(node),
            attributes: data.attributes || {}
        });

        input.remove();
    };

    input.addEventListener("blur", finishInputEdit, { once: true });
    input.addEventListener("keydown", evt => {
        if (evt.key === "Enter") {
            evt.preventDefault();
            input.blur();
        } else if (evt.key === "Escape") {
            evt.preventDefault();
            isInputDone = true;
            input.remove();
        }
    });
});


//  画布文本自由拖拽微调 
(function enableTextDragging() {
    let isDraggingText = false;
    let dragTarget = null; // { cell, selector, startMouse, startPos }

    // 鼠标在画布文本上按下
    graph.on('node:mousedown', ({ e, node, cell }) => {
        const target = e.target;
        // 识别点击的是否为位号文本 (label) 或规格文本 (spec)
        const selector = target.getAttribute('data-selector') || target.getAttribute('class');
        const isLabel = target.tagName === 'text' || target.tagName === 'tspan';

        if (!isLabel || !e.altKey) return; // 建议配合 Alt 键拖拽文字，防止与拖拽元件本身冲突

        e.stopPropagation(); // 阻止触发元件拖动
        const currentAttrs = cell.getAttrs ? cell.getAttrs() : cell.attrs;

        // 识别是哪个文本节点
        let textKey = 'label';
        if (currentAttrs.spec && (target.textContent === currentAttrs.spec.text)) {
            textKey = 'spec';
        }

        const startX = currentAttrs[textKey]?.x || 0;
        const startY = currentAttrs[textKey]?.y || 0;

        dragTarget = {
            cell,
            textKey,
            startClientX: e.clientX,
            startClientY: e.clientY,
            startX: Number(startX),
            startY: Number(startY)
        };
        isDraggingText = true;
    });

    window.addEventListener('mousemove', (e) => {
        if (!isDraggingText || !dragTarget) return;
        const scale = graph.zoom(); // 考虑缩放比例
        const dx = (e.clientX - dragTarget.startClientX) / scale;
        const dy = (e.clientY - dragTarget.startClientY) / scale;

        const newX = Math.round(dragTarget.startX + dx);
        const newY = Math.round(dragTarget.startY + dy);

        // 实时更新当前图元文本属性
        dragTarget.cell.setAttrByPath(`${dragTarget.textKey}/x`, newX);
        dragTarget.cell.setAttrByPath(`${dragTarget.textKey}/y`, newY);
    });

    window.addEventListener('mouseup', () => {
        if (!isDraggingText || !dragTarget) return;
        isDraggingText = false;

        // 提取最终坐标并通知 WPF 属性面板刷新
        const attrs = dragTarget.cell.getAttrs();
        const finalX = attrs[dragTarget.textKey]?.x;
        const finalY = attrs[dragTarget.textKey]?.y;

        postToHost({
            type: "textLayoutChanged",
            id: dragTarget.cell.id,
            targetType: dragTarget.textKey,
            x: finalX,
            y: finalY
        });

        dragTarget = null;
    });
})();

//  Ctrl + 拖拽即时克隆
(function initWorkingCtrlClone() {
    let cloneContext = null;

    // 1. 鼠标在节点上按下时：检测是否按住 Ctrl
    graph.on('node:mousedown', ({ e, node }) => {
        // 如果按了 Ctrl，记录下克隆上下文
        if (e.ctrlKey && node.shape === 'electrical-symbol') {
            const pos = node.getPosition();
            cloneContext = {
                targetNode: node,
                startX: pos.x,
                startY: pos.y,
                hasCloned: false, // 标记是否已经克隆
            };
        } else {
            cloneContext = null;
        }
    });

    // 2. 节点坐标开始改变时（真正拖拽发生的那一刻触发，单纯点击不会触发）
    graph.on('node:change:position', ({ node }) => {
        if (!cloneContext || cloneContext.targetNode !== node) return;

        // 只在第一次发生实质性位移时执行一次克隆
        if (!cloneContext.hasCloned) {
            cloneContext.hasCloned = true;

            // 核心做法：在原地立刻生成一个原图元的替身！
            const stayNode = node.clone();
            stayNode.setPosition(cloneContext.startX, cloneContext.startY);
            graph.addNode(stayNode);

            // 手中被拖着走的这个 node，自动分配全新的递增位号
            const symbolType = node.data?.symbolType;
            if (symbolType) {
                const newDesignator = getNextDesignator(symbolType);
                const data = node.getData() || {};
                data.label = newDesignator;
                node.setData(data);

                const attrs = node.getAttrs ? node.getAttrs() : node.attrs;
                if (attrs && attrs.label) {
                    node.setAttrByPath("label/text", newDesignator);
                }
            }
        }
    });

    // 3. 鼠标松开（拖拽结束或放弃拖拽）
    graph.on('node:mouseup', ({ node }) => {
        if (!cloneContext) return;

        const didClone = cloneContext.hasCloned;
        cloneContext = null;

        if (didClone) {
            // 对齐当前网格步长
            const pos = node.getPosition();
            node.setPosition(
                window.snapToGridStep(pos.x),
                window.snapToGridStep(pos.y)
            );

            if (typeof scheduleJunctionUpdate === 'function') {
                scheduleJunctionUpdate();
            }

            postToHost({
                type: "statusNotice",
                message: `已克隆放置新元件: ${node.data?.label || ''}`
            });

            // 避免松手瞬间触发画布连续放置逻辑
            window._blockPlacementClick = true;
            setTimeout(() => {
                window._blockPlacementClick = false;
            }, 100);
        }
    });
})();


//  Ctrl+C / Ctrl+V 高级剪贴板复制系统
//  ★ 2026-10-25 重写为「快照剪贴板」：原实现把**活 cell 引用**存进闭包，
//    用户切到另一张图纸时 loadDiagram 会 clearCells() —— 实测被 clear 掉的 cell
//    再 clone() 出来是空壳（无 data / 无 position，全部落到 (30,30)），
//    跨图纸粘贴形同虚设。现在存 toJSON() 快照，粘贴时用 graph.createNode/createEdge
//    重建，与源页图元彻底解耦；位号/线号一律按目标页已占用值分配。
(function initIndustrialClipboard() {
    let clipboardData = null;      // { center, nodes:[toJSON], edges:[toJSON], pasteCount }
    let currentMousePos = { x: 0, y: 0 };
    let clipSeq = 0;

    const freshId = (p) => `${p}-${Date.now().toString(36)}-${(clipSeq++).toString(36)}-${Math.random().toString(36).slice(2, 8)}`;

    // ★ 纯布线/注释类符号不参与位号重排：跳线、T 节点、拐角、中断点、电位点、电缆铭牌、
    //   文本注释、图框……它们的 label 是通用中文（"跨接"/"T"/"拐角"/电位名），不是设备位号，
    //   强行改写成 U1/U2 反而是脏数据；中断点/电位点保持原样还能让"同一电位"语义不丢。
    const ROUTING_TYPES = new Set([
        "Wire_Jumper", "TNode", "Corner", "InterruptionPoint", "Potential_Definition_Point",
        "Potential_Connection_Point",
        "Cable_Definition_Line", "TextNote", "A3_Landscape", "Connection_Def_Point",
        "Cable_Marker", "Jumper_Marker_Arrow", "Diagonal_Cross_Joint", "Line_Splitter_T",
        "Line_Splitter_Cross", "Line_Splitter_Corner", "Cable_Shielding",
    ]);

    // 1. 实时跟踪鼠标在画布中的逻辑坐标（供 Ctrl+V 精准就地放置）
    graph.on('mousemove', ({ e }) => {
        currentMousePos = graph.clientToLocal(e.clientX, e.clientY);
    });

    /** 复制当前选区（多选）→ 快照进剪贴板。返回复制数量（0 = 无有效选区）。 */
    window.copySelectedCells = function () {
        const selection = graph.getPlugin('selection');
        const selected = (selection && selection.getSelectedCells()) ||
            (graph.getSelectedCells && graph.getSelectedCells()) || [];

        // 过滤掉临时汇合圆点
        const validCells = selected.filter(c => c.shape !== 'junction-dot');
        if (validCells.length === 0) return 0;

        // 分离节点与导线
        const nodes = validCells.filter(c => c.isNode && c.isNode());
        const edges = validCells.filter(c => c.isEdge && c.isEdge());

        if (nodes.length === 0) return 0;

        // 计算所有选中节点的包围盒中心，供后续粘贴时计算相对位移
        let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
        nodes.forEach(n => {
            const pos = n.getPosition();
            const size = n.getSize();
            minX = Math.min(minX, pos.x);
            minY = Math.min(minY, pos.y);
            maxX = Math.max(maxX, pos.x + size.width);
            maxY = Math.max(maxY, pos.y + size.height);
        });

        const bboxCenter = {
            x: Math.round((minX + maxX) / 20) * 10,
            y: Math.round((minY + maxY) / 20) * 10
        };

        // ★ 存快照而不是活引用：切页 clearCells() 后活引用会变成空壳
        clipboardData = {
            center: bboxCenter,
            nodes: nodes.map(n => n.toJSON()),
            edges: edges.map(e => e.toJSON()),
            pasteCount: 0 // 记录连续粘贴次数，实现错落偏移
        };
        return nodes.length;
    };

    /** 剪贴板是否有可粘贴内容（右键菜单据此显示/禁用「粘贴」）。 */
    window.hasClipboardData = function () {
        return !!(clipboardData && clipboardData.nodes && clipboardData.nodes.length > 0);
    };

    /** 粘贴剪贴板到当前图纸（可跨图纸）。返回新图元数量。 */
    window.pasteClipboardCells = function () {
        if (!clipboardData || clipboardData.nodes.length === 0) return 0;

        clipboardData.pasteCount += 1;

        // 计算粘贴目标基准点：
        // 如果鼠标在画布可视区域内，粘贴到鼠标当前位置；否则按粘贴次数向右下阶梯偏移
        let targetBase = { x: 0, y: 0 };
        const isMouseValid = currentMousePos.x > 0 && currentMousePos.y > 0;

        if (isMouseValid && clipboardData.pasteCount === 1) {
            targetBase.x = window.snapToGridStep(currentMousePos.x);
            targetBase.y = window.snapToGridStep(currentMousePos.y);
        } else {
            const step = clipboardData.pasteCount * 30;
            targetBase.x = clipboardData.center.x + step;
            targetBase.y = clipboardData.center.y + step;
        }

        // 计算相对偏移量
        const offsetX = targetBase.x - clipboardData.center.x;
        const offsetY = targetBase.y - clipboardData.center.y;

        // 清理旧的选择高亮框
        const selection = graph.getPlugin('selection');
        if (selection && selection.cleanSelection) selection.cleanSelection();

        const oldToNewMap = new Map();
        const newlyCreatedCells = [];

        // 第一阶段：按快照重建元件节点（X6 v3 的 toJSON 是 position:{x,y}/size:{w,h}）
        clipboardData.nodes.forEach(snap => {
            const opts = Object.assign({}, snap);
            delete opts.id;                       // 重新分配 id，绝不复用源页 id
            opts.id = freshId('n');
            const created = graph.createNode(opts);
            const pos = snap.position || { x: 0, y: 0 };
            created.setPosition(
                window.snapToGridStep(pos.x + offsetX),
                window.snapToGridStep(pos.y + offsetY)
            );

            // 分配全新位号（getNextDesignator 已按当前页已占用值取大者 +1；布线类符号跳过）
            const symbolType = (snap.data || {}).symbolType;
            if (symbolType && !ROUTING_TYPES.has(symbolType)) {
                const newDesignator = getNextDesignator(symbolType);
                created.setData(Object.assign({}, snap.data || {}, { label: newDesignator }));
                if (typeof created.setAttrByPath === "function") {
                    created.setAttrByPath("label/text", newDesignator);
                }
            }

            graph.addNode(created);
            oldToNewMap.set(snap.id, created);
            newlyCreatedCells.push(created);
        });

        // 第二阶段：智能重连回路导线（自动映射到新克隆的元件端口）
        clipboardData.edges.forEach(snap => {
            const sId = snap.source && snap.source.cell;
            const tId = snap.target && snap.target.cell;

            // 只有当导线连接的两个元件都在本次被复制的选区中，才作为完整回路进行导线克隆
            if (sId && tId && oldToNewMap.has(sId) && oldToNewMap.has(tId)) {
                const newSourceNode = oldToNewMap.get(sId);
                const newTargetNode = oldToNewMap.get(tId);

                const eopts = Object.assign({}, snap);
                delete eopts.id;
                eopts.id = freshId('e');
                eopts.source = { cell: newSourceNode.id, port: snap.source.port };
                eopts.target = { cell: newTargetNode.id, port: snap.target.port };

                const createdEdge = graph.createEdge(eopts);

                // 分配新线号（按当前页已占用的线号取大者，避免跨图纸重复线号）
                const newWireNum = nextWireNumberForCurrentPage();
                createdEdge.setData(Object.assign({}, snap.data || {}, { wireNumber: newWireNum }));
                createdEdge.setLabels(wireLabel(newWireNum));

                graph.addEdge(createdEdge);
                newlyCreatedCells.push(createdEdge);
            }
        });

        // 第三阶段：自动选中刚粘贴出来的这批图元，供用户直接连续拖动微调
        if (newlyCreatedCells.length > 0 && selection && selection.select) {
            try {
                selection.select(newlyCreatedCells);
                window.lastSelectedCell = newlyCreatedCells[0];
            } catch (e) { }
        }

        // 更新导线 T 型节点
        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }

        return newlyCreatedCells.length;
    };

    window.addEventListener('keydown', (e) => {
        // 避免在文本输入框内打字时误触发图纸复制
        const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
        if (activeTag === "input" || activeTag === "textarea") return;

        // 1. 执行复制 (Ctrl + C)
        if (e.ctrlKey && (e.key === 'c' || e.key === 'C')) {
            const count = window.copySelectedCells();
            if (count > 0) {
                e.preventDefault();
                postToHost({
                    type: "statusNotice",
                    message: `已复制 ${count} 个元件到剪贴板（可切到其它图纸后 Ctrl+V 粘贴）`
                });
            }
            return;
        }

        // 2. 执行粘贴 (Ctrl + V)
        if (e.ctrlKey && (e.key === 'v' || e.key === 'V')) {
            if (!window.hasClipboardData()) return;
            e.preventDefault();
            const count = window.pasteClipboardCells();
            if (count > 0) {
                postToHost({
                    type: "statusNotice",
                    message: `已就地粘贴生成 ${count} 个新回路图元（位号/线号已按本图重排）`
                });
            }
        }
    });
})();


// 旋转接口：按步长 (默认 90°) 正交旋转
// ★ 旋转由 X6 原生 rotate 负责（自动带动端口坐标），文字姿态由 1.graph.js 的
//   contentGroup 引擎统一反向补偿，这里不再手工改写 label/body 属性。
window.rotateSelectedComponent = function (cellId, angleStep = 90) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;

    // 记录旋转前的包围盒中心，旋转后保持中心不漂移
    const before = cell.getBBox ? cell.getBBox() : null;

    const currentAngle = cell.getAngle ? cell.getAngle() : 0;
    const newAngle = ((currentAngle + angleStep) % 360 + 360) % 360;

    cell.rotate(angleStep);

    if (before) {
        try {
            const after = cell.getBBox();
            const dx = (before.x + before.width / 2) - (after.x + after.width / 2);
            const dy = (before.y + before.height / 2) - (after.y + after.height / 2);
            if (Math.abs(dx) > 0.01 || Math.abs(dy) > 0.01) {
                cell.position(after.x + dx, after.y + dy);
            }
        } catch (e) { /* 忽略：部分自定义 shape 不支持 getBBox */ }
    }

    if (typeof ensureNodeBaseData === 'function') ensureNodeBaseData(cell);
    if (typeof scheduleNodeVisualRefresh === 'function') scheduleNodeVisualRefresh(cell);

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    notifyWpfNodeUpdated(cell);
};

// 水平镜像翻转
window.flipComponentHorizontal = function (cellId) {
    applyComponentFlip(cellId, 'horizontal');
};

// 垂直镜像翻转
window.flipComponentVertical = function (cellId) {
    applyComponentFlip(cellId, 'vertical');
};

// ★ 端口视觉缩放：连接点圆半径 / 端子号字号随 scaleX/scaleY 同步缩放。
//   ★ 线宽【不缩放】——描边是出图属性，元件放大线条不变粗（详见本函数内注释）。
//   基准值始终取端口组（ports/groups）里的原始配置，当前值写在端口项 attrs 上，
//   组基准永不被改写 → 反复缩放不会累乘漂移。
function applyPortVisualScale(cell) {
    if (!cell || !cell.isNode || !cell.isNode()) return;
    const data = (cell.getData && cell.getData()) || {};
    // ★ 声明了符号级 `portCircleR` 的元件（分布式 PLC IO 的 DI/DQ/AI/AQ）不在本函数管辖内：
    //   它们的连接点代号是**固定丝印坐标**（见 normalizeDistributedIoLayout，不随 scale 变），
    //   端口圆若跟着缩放就会跟代号脱开。尺寸由符号定义一锤定音，这里整体跳过。
    const ownR = Number(((window.SYMBOL_DEFS || {})[data.symbolType] || {}).portCircleR);
    if (isFinite(ownR) && ownR > 0) return;
    const legacy = Number(data.currentScale);
    let sx = Number(data.scaleX);
    let sy = Number(data.scaleY);
    if (!isFinite(sx) || sx <= 0) sx = (isFinite(legacy) && legacy > 0) ? legacy : 1;
    if (!isFinite(sy) || sy <= 0) sy = (isFinite(legacy) && legacy > 0) ? legacy : 1;
    // 自适应图元（文本框 / 图框）不做内容缩放，端口同样保持原样
    if (typeof isContentScalable === "function" && !isContentScalable(cell)) return;

    const s = (sx + sy) / 2; // 圆点/字号取两轴平均
    let groups = {};
    try { groups = (cell.prop && cell.prop("ports/groups")) || {}; } catch (e) { return; }

    (cell.getPorts ? cell.getPorts() : []).forEach(p => {
        const g = groups[p.group] || {};
        const gCircle = g.attrs?.circle || {};
        const gText = g.attrs?.text || {};

        if (typeof gCircle.r === "number" && gCircle.r > 0) {
            const r = Math.max(2, Math.round(gCircle.r * s * 10) / 10);
            if (p.attrs?.circle?.r !== r) cell.portProp(p.id, "attrs/circle/r", r);
        }
        // ★ 描边宽度【不随元件缩放】：线宽是"出图属性"，元件放大 2 倍线条依旧是 1。
        //   这里刻意把每个端口的 circle.strokeWidth 压回组里的基准值，
        //   老图纸里那些已经被写上放大量（例如 2.6）的端口也在重绘时一并归位。
        if (typeof gCircle.strokeWidth === "number" && gCircle.strokeWidth > 0) {
            const sw = gCircle.strokeWidth;
            if (p.attrs?.circle?.strokeWidth !== sw) cell.portProp(p.id, "attrs/circle/strokeWidth", sw);
        }
        if (typeof gText.fontSize === "number" && gText.fontSize > 0) {
            const fs = Math.max(2, Math.round(gText.fontSize * s * 10) / 10);
            if (p.attrs?.text?.fontSize !== fs) cell.portProp(p.id, "attrs/text/fontSize", fs);
        }
    });
}

// 把端口绝对坐标按「基准坐标 × scaleX/scaleY + 镜像」重新算一遍，保持与几何一致。
// ★ 与 contentGroup 的变换矩阵用的是同一组 scaleX / scaleY，
//   所以内部图元与端口永远严丝合缝地贴在一起（不会出现导线飘在图形外的错位）。
function syncPortArgsFromBase(cell) {
    const data = (cell.getData && cell.getData()) || {};
    const legacy = Number(data.currentScale);
    let sx = Number(data.scaleX);
    let sy = Number(data.scaleY);
    if (!isFinite(sx) || sx <= 0) sx = (isFinite(legacy) && legacy > 0) ? legacy : 1;
    if (!isFinite(sy) || sy <= 0) sy = (isFinite(legacy) && legacy > 0) ? legacy : 1;
    const size = cell.getSize();
    const pb = data.portBase || {};

    (cell.getPorts ? cell.getPorts() : []).forEach(p => {
        const base = pb[p.id];
        if (!base) return;
        let x = base.x * sx;
        let y = base.y * sy;
        if (data.flipH) x = size.width - x;
        if (data.flipV) y = size.height - y;
        // 保留两位小数：取整会让大幅缩放后的端口逐渐偏离图形轮廓
        cell.portProp(p.id, 'args', { x: Math.round(x * 100) / 100, y: Math.round(y * 100) / 100 });
    });

    // ★ 端口视觉尺寸（圆点/端子号）同步缩放 —— 与位置同一收口点，永不掉队
    applyPortVisualScale(cell);
}
window.syncPortArgsFromBase = syncPortArgsFromBase;
window.applyPortVisualScale = applyPortVisualScale;

// 镜像
function applyComponentFlip(cellId, direction) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode()) return;
    if (cell.data?.isFrame) return;
    if (typeof isBackgroundSymbol === 'function' && isBackgroundSymbol(cell)) return;

    ensureNodeBaseData(cell);

    const data = cell.getData() || {};
    if (direction === 'horizontal') data.flipH = !data.flipH;
    if (direction === 'vertical') data.flipV = !data.flipV;
    cell.setData(data);

    // 端口跟随几何一起镜像（否则导线会连到"镜像前"的位置）
    syncPortArgsFromBase(cell);

    // contentGroup 的镜像矩阵由 view:render / scheduleNodeVisualRefresh 统一套用
    scheduleNodeVisualRefresh(cell);

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    notifyWpfNodeUpdated(cell);
}

function notifyWpfNodeUpdated(cell) {
    const data = (cell.getData && cell.getData()) || {};
    postToHost({
        type: "nodeSelected",
        id: cell.id,
        symbolType: data.symbolType || (cell.data && cell.data.symbolType) || null,
        label: getNodeLabelText(cell),
        // ★★ 必须与 emitCellSelection 同一口径（含 posX/posY/lineWidth/lineColor）：
        //   本函数在拖动 / 缩放 / 改属性后都会触发，载荷缺坐标 ⇒ 宿主把位置记成 0,0 ⇒
        //   属性对话框显示 0,0、点「确定」把元件搬回原点（2026-11-14 用户报障）。
        ...canvasGeomOf(cell),
        // ★ PLC 插头号：放置 / 改动后弹窗回显要用（否则刚放置的 IO 点插头号是空的）
        ...plcPlugInfo(cell),
        attributes: data.attributes || {},
        angle: cell.getAngle ? cell.getAngle() : 0,
        scale: Number(data.scaleX) > 0 ? Number(data.scaleX) : (Number(data.currentScale) > 0 ? Number(data.currentScale) : 1),
        scaleX: Number(data.scaleX) > 0 ? Number(data.scaleX) : 1,
        scaleY: Number(data.scaleY) > 0 ? Number(data.scaleY) : 1,
        flipH: !!data.flipH,
        flipV: !!data.flipV
    });
}

// 元件旋转
window.addEventListener('keydown', (e) => {
    const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
    if (activeTag === "input" || activeTag === "textarea") return;

    // 按 R 键正向旋转 90 度
    if (e.key === 'r' || e.key === 'R') {
        if (window.lastSelectedCell && window.lastSelectedCell.isNode()) {
            e.preventDefault();
            window.rotateSelectedComponent(window.lastSelectedCell.id, 90);
        }
    }
    // 按 Shift + R 逆向旋转 90 度
    if ((e.key === 'r' || e.key === 'R') && e.shiftKey) {
        if (window.lastSelectedCell && window.lastSelectedCell.isNode()) {
            e.preventDefault();
            window.rotateSelectedComponent(window.lastSelectedCell.id, -90);
        }
    }
});

// 元件缩放（按倍数）
// ★ 关键修复：缩放不去动 view.container / body / rotatableGroup 的 DOM 矩阵，
//   而是写入 data.scaleX / scaleY，由 1.graph.js 的 contentGroup 引擎整幅缩放
//   （线、圆、弧、路径、文字统统跟着变），端口按同一组系数同步换算。
//   外框 = 基准 × 缩放，内部图元间距随缩放等比变化 —— 这才是"同步缩放"。
window.scaleComponentSize = function (cellId, targetScale) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return;

    // 防止缩放图框与背景层
    if (cell.data?.isFrame) return;
    if (typeof isBackgroundSymbol === 'function' && isBackgroundSymbol(cell)) return;

    const scale = Number(targetScale);
    if (!isFinite(scale) || scale <= 0.05 || scale > 20) return;

    // 1. 建立/读取基准尺寸与基准端口坐标
    ensureNodeBaseData(cell);
    const data = cell.getData() || {};
    const baseWidth = Number(data.baseWidth) > 0 ? Number(data.baseWidth) : cell.getSize().width;
    const baseHeight = Number(data.baseHeight) > 0 ? Number(data.baseHeight) : cell.getSize().height;

    // 自适应图元（文本框）只改外框，不做内容缩放
    const scalable = (typeof isContentScalable === 'function') ? isContentScalable(cell) : true;

    data.scaleX = scalable ? scale : 1;
    data.scaleY = scalable ? scale : 1;
    data.currentScale = data.scaleX;
    data.scaleModel = window.SCALE_MODEL_VERSION;
    cell.setData(data);

    // 2. 调整外层节点包围盒（宽高按倍数走，不取整到 10 以免多次缩放累积误差）
    cell.resize(Math.round(baseWidth * scale), Math.round(baseHeight * scale));

    // 3. 端口坐标 = 基准坐标 × scaleX/scaleY（再叠加镜像）
    syncPortArgsFromBase(cell);

    // 4. 套用 contentGroup 的整体缩放矩阵（立即 + 下一帧补偿）
    scheduleNodeVisualRefresh(cell);

    // 5. 重新计算导线连接点与 T 汇合点
    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    // 6. 同步通知 WPF 属性面板
    notifyWpfNodeUpdated(cell);
};


// ★ 需求：安装板 / 前面板可设置尺寸大小（对任何元件都适用）
//   直接给定目标宽高（mm），而不是"缩放倍数"：
//     · scaleX = 宽 / baseWidth，scaleY = 高 / baseHeight，
//       这组系数**同时**作用于 contentGroup 与端口 —— 于是
//       安装板四角安装孔 (20/780) 的间距、1P 断路器触点间距等全部等比跟随，
//       不会再出现"只有外框变大、里面的图形和孔位纹丝不动"的脱节；
//     · 基准尺寸（symboldef 固有尺寸）保持不变，"改尺寸"与"按倍数缩放"
//       因此可以任意交替使用而不产生二次变形，来回改也能精确还原。
//     · 背景层板件（安装板 / 前面板）也允许改尺寸（scaleComponentSize 会拦截它们）

window.setComponentSize = function (cellId, targetWidth, targetHeight) {
    const cell = graph.getCellById(cellId);
    if (!cell || !cell.isNode || !cell.isNode()) return false;

    // 图框尺寸由纸张决定，不允许随意改
    if (cell.data?.isFrame) return false;

    const size = cell.getSize();
    const w = Math.round(Number(targetWidth));
    const h = Math.round(Number(targetHeight));
    if (!isFinite(w) || !isFinite(h)) return false;
    if (w < 4 || h < 4 || w > 20000 || h > 20000) return false;
    if (Math.abs(w - size.width) < 0.5 && Math.abs(h - size.height) < 0.5) return true;

    // ★★ 系统符号（控制箱等矩形箱体）单独走「直接几何」分支 —— 与 applySystemSymbolProps
    //   （控制箱属性对话框）同一条路径：只改 size + 重排端口/格兰头，不设 scaleX/scaleY、
    //   不套 contentGroup 矩阵。缩放（矩阵）与改尺寸（直写）两条路径彻底分离，不混用。
    if (cell.data && cell.data.symbolType && /^Sys_/.test(cell.data.symbolType)) {
        cell.resize(w, h);
        if (typeof window.writeDirectGeometry === "function") window.writeDirectGeometry(cell, w, h);
        if (typeof window.relayoutGlandsForNode === "function") window.relayoutGlandsForNode(cell);
        if (typeof scheduleNodeVisualRefresh === "function") scheduleNodeVisualRefresh(cell);
        if (typeof scheduleJunctionUpdate === "function") scheduleJunctionUpdate();
        return true;
    }

    // 1. 取基准尺寸（symboldef 固有尺寸；旧图纸会在这里被自动修正）
    ensureNodeBaseData(cell);
    const data = cell.getData() || {};
    const baseWidth = Number(data.baseWidth) > 0 ? Number(data.baseWidth) : size.width;
    const baseHeight = Number(data.baseHeight) > 0 ? Number(data.baseHeight) : size.height;

    // 2. 缩放系数：宽高各自独立 → 内部图元间距与端口一起等比变化
    const scalable = (typeof isContentScalable === 'function') ? isContentScalable(cell) : true;
    data.scaleX = scalable ? w / baseWidth : 1;
    data.scaleY = scalable ? h / baseHeight : 1;
    data.currentScale = data.scaleX;
    data.scaleModel = window.SCALE_MODEL_VERSION;
    cell.setData(data);

    // 3. 应用外框几何尺寸
    cell.resize(w, h);

    // 4. 端口按同一组系数换算，保证仍贴在图形轮廓上
    syncPortArgsFromBase(cell);

    // 5. 立即刷新内容变换矩阵
    scheduleNodeVisualRefresh(cell);

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }

    notifyWpfNodeUpdated(cell);
    return true;
};

// 别名，便于其它模块按直觉调用
window.resizeComponent = window.setComponentSize;


// 元件层级（Z-Order）调整 —— 供 Ribbon 的"置顶/置底/上移一层/下移一层"按钮调用
//   策略：把画布上的节点按"前景 / 背景"两个 band 分组，
//   在每个 band 内部重排后重新分配连续的 zIndex，
//   这样"上移/下移"永远能产生可见效果，也不会把背景板误提到器件之上。

window.ZORDER_LABELS = {
    top: "已置于顶层",
    bottom: "已置于底层",
    up: "已上移一层",
    down: "已下移一层",
};

window.changeZOrder = function (action) {
    if (typeof window.stampSymbolTypes === "function") window.stampSymbolTypes();
    if (!action || !window.ZORDER_LABELS[action]) return;

    const isFrameCell = (c) => !!(c && ((c.getData && c.getData() || c.data || {}).isFrame));

    // 目标：优先多选，其次最后单选
    const sel = (typeof window.getSelectedNodeCells === "function")
        ? window.getSelectedNodeCells(true)
        : ((graph.getSelectedCells ? graph.getSelectedCells() : []) || []).filter(c => c.isNode && c.isNode());
    let nodes = sel.filter(c => !isFrameCell(c));
    if (!nodes.length) {
        const last = window.lastSelectedCell;
        if (last && last.isNode && last.isNode() && !isFrameCell(last)) nodes = [last];
    }
    if (!nodes.length) {
        postToHost({ type: "statusNotice", message: "请先选中要调整层级的元件" });
        return;
    }

    const LAYERS = window.CAD_LAYERS;
    const zOf = (c) => {
        const z = c.getZIndex && c.getZIndex();
        return typeof z === "number" ? z : LAYERS.COMPONENTS;
    };
    const isBg = (n) => typeof isBackgroundSymbol === "function" && isBackgroundSymbol(n);

    const all = graph.getNodes().filter(n => !isFrameCell(n));
    const bands = { bg: [], fg: [] };
    all.forEach(n => { (isBg(n) ? bands.bg : bands.fg).push(n); });

    let moved = false;
    nodes.forEach(node => {
        const key = isBg(node) ? "bg" : "fg";
        const base = key === "bg" ? (LAYERS.FRAME + 1) : LAYERS.COMPONENTS;
        const band = bands[key].slice().sort((a, b) => zOf(a) - zOf(b));
        const i = band.indexOf(node);
        if (i < 0) return;

        let ordered;
        if (action === "top" || action === "bottom") {
            const rest = band.filter(n => n !== node);
            ordered = action === "top" ? rest.concat([node]) : [node].concat(rest);
        } else {
            const j = action === "up" ? i + 1 : i - 1;
            if (j < 0 || j >= band.length) return;   // 已在边界
            const arr = band.slice();
            const t = arr[i]; arr[i] = arr[j]; arr[j] = t;
            ordered = arr;
        }

        ordered.forEach((n, idx) => {
            const z = base + idx;
            if (zOf(n) !== z) { n.setZIndex(z); moved = true; }
        });
    });

    // 让 X6 按新的 zIndex 重新排序 DOM
    try { graph.sortCells && graph.sortCells(); } catch (e) { }

    // 背景层样式保持（sortCells / 重新挂载后 class 可能丢失）
    graph.getNodes().forEach(n => {
        if (isBg(n)) {
            const v = graph.findViewByCell(n);
            if (v && v.container) v.container.classList.add("x6-bg-layer");
        }
    });

    postToHost({
        type: "statusNotice",
        message: moved ? window.ZORDER_LABELS[action] : `${window.ZORDER_LABELS[action]}（已在边界）`,
    });
};

// 元件整体缩放快捷键：= / + 放大 5%，- / _ 缩小 5%
// ★ 另支持 "sc" 字母序列：600ms 内先按 S 再按 C → 放大 5%；先 C 后 S → 缩小 5%
window.__scChordState = { first: null, at: 0 };
window.addEventListener('keydown', (e) => {
    const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
    if (activeTag === "input" || activeTag === "textarea") return;
    if (e.ctrlKey || e.altKey || e.metaKey) return;

    const applyScaleStep = (dir) => {
        if (!(window.lastSelectedCell && window.lastSelectedCell.isNode() && !window.lastSelectedCell.data?.isFrame)) return;
        const cell = window.lastSelectedCell;
        const currentScale = cell.getData()?.currentScale || 1.0;
        window.scaleComponentSize(cell.id, Math.min(3.0, Math.max(0.4, currentScale + dir * 0.05)));
    };

    // --- "sc" 字母序列快捷键（sc = Scale Component）---
    const key = (e.key || "").toLowerCase();
    if (key === "s" || key === "c") {
        const now = Date.now();
        const chord = window.__scChordState;
        if (chord.first && chord.first !== key && (now - chord.at) < 600) {
            const dir = (chord.first === "s" && key === "c") ? 1 : -1; // s→c 放大，c→s 缩小
            chord.first = null; chord.at = 0;
            e.preventDefault();
            applyScaleStep(dir);
            return;
        }
        chord.first = key; chord.at = now;
        return; // 单个 s / c 不做任何事，等待序列完成
    }

    if (window.lastSelectedCell && window.lastSelectedCell.isNode() && !window.lastSelectedCell.data?.isFrame) {
        const cell = window.lastSelectedCell;
        const currentScale = cell.getData()?.currentScale || 1.0;

        // 按快捷键 "=" 或 "+"：放大 5%
        if (e.key === '=' || e.key === '+') {
            e.preventDefault();
            window.scaleComponentSize(cell.id, Math.min(3.0, currentScale + 0.05));
        }
        // 按快捷键 "-"：缩小 5%
        if (e.key === '-' || e.key === '_') {
            e.preventDefault();
            window.scaleComponentSize(cell.id, Math.max(0.4, currentScale - 0.05));
        }
    }
});



// 画布缩放
// 0. 把画布当前真实缩放上报宿主 —— 唯一的缩放回执出口
//    ★ 历史坑：只有 setGraphZoom/stepGraphZoom/zoomToFitGraph 会主动上报，
//      而 7.bridge.js 里 loadDiagram 末尾直接调 graph.zoomToFit(...)，
//      结果"启动时画布已经适配到 ~47%，工具栏却还写着 100%"。
//    ★ settled = 这是一个"稳定倍率"（适配窗口 / 宿主指定），不是滚轮微调出来的中间值。
//      宿主据此决定要不要把它加进缩放档位下拉里显示出来。
window.syncZoomToHost = function (settled) {
    try {
        const actualZoom = graph.zoom ? graph.zoom() : 1;
        postToHost({
            type: "zoomChanged",
            zoom: Math.round(actualZoom * 100),
            settled: !!settled,
        });
        return actualZoom;
    } catch (err) {
        console.error("上报缩放失败:", err);
        return 1;
    }
};

// 0b. 适配窗口 + 上报（所有 zoomToFit 调用点统一走这里）
window.zoomToFitAndSync = function (opts) {
    try {
        graph.zoomToFit(Object.assign({ padding: 40, maxScale: 1.2 }, opts || {}));
    } catch (e) { /* 忽略 */ }
    // ★ 必须显式回执：X6 只在"缩放值真的变了"时才发 scale 事件，
    //   而适配到同一比例（例如连点两次适应窗口）时不会发事件 ——
    //   只靠 graph.on('scale') 会漏报，工具栏就会停在旧值上。
    return window.syncZoomToHost(true);
};

// 1. 设置绝对缩放比例 (例如 1.0 为 100%, 2.0 为 200%, 0.5 为 50%)
window.setGraphZoom = function (scaleRatio) {
    try {
        const targetScale = Number(scaleRatio);
        if (!isFinite(targetScale) || targetScale <= 0.05 || targetScale >= 20) return;

        // ★ 核心修复：X6 3.x 设置绝对缩放的正确 API 是 scale(sx, sy) 或 zoomTo(scale)！
        if (typeof graph.zoomTo === 'function') {
            graph.zoomTo(targetScale);
        } else if (typeof graph.scale === 'function') {
            graph.scale(targetScale, targetScale);
        }

        // 重新校准 T 型汇合点
        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }

        const actualZoom = window.syncZoomToHost(true);
        console.log(`[视口缩放] 画布比例已设置为: ${Math.round(actualZoom * 100)}%`);
    } catch (err) {
        console.error("执行 setGraphZoom 异常:", err);
    }
};

// 2. 相对步进放大/缩小 (delta: 0.15 为放大, -0.15 为缩小)
window.stepGraphZoom = function (delta) {
    try {
        const step = Number(delta) || 0.1;
        // X6 原生 zoom(step) 支持相对增量缩放
        graph.zoom(step);

        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }

        window.syncZoomToHost(false);
    } catch (err) {
        console.error("执行 stepGraphZoom 异常:", err);
    }
};

// 3. 自适应窗口
window.zoomToFitGraph = function () {
    try {
        // 图框 / 封面 / 目录 / 表单都算"整页铺满"：isFrame 或注册表命中即可
        // （此前只认 "Sheet_A3_Landscape"，与实际命名 "A3_Landscape" 不符，
        //   导致图纸页永远走不到 50px 内边距那一档）
        const frameNode = graph.getNodes().find(function (n) {
            const d = n.data || {};
            if (d.isFrame === true) return true;
            return !!(window.__FRAME_SYMBOL_TYPES && window.__FRAME_SYMBOL_TYPES[d.symbolType]);
        });
        if (frameNode) {
            window.zoomToFitAndSync({ padding: 30, maxScale: 1.5 });
        } else {
            window.zoomToFitAndSync({ padding: 50, maxScale: 2.0 });
        }
    } catch (err) {
        console.error("执行 zoomToFitGraph 异常:", err);
    }
};

// 4. 监听滚轮缩放同步上报（滚轮/相对步进不算"稳定倍率"，settled=false：
//    宿主不会把 47%/48%/49% 这种中间值塞进缩放档位下拉里）
graph.on('scale', ({ sx }) => {
    postToHost({
        type: "zoomChanged",
        zoom: Math.round(sx * 100)
    });
});

// 画布背景主题与网格自适应切换引擎
window.CANVAS_THEMES = {
    // 1. 暗黑 CAD 工业黑 (默认)
    dark: {
        bg: "#0A0E1A",
        gridLine1: "#1E293B",
        gridLine2: "#334155",
        crosshair: "#fad026"
    },
    // 2. EPLAN 经典纸张浅灰白
    light: {
        bg: "#F8FAFC",
        gridLine1: "#E2E8F0",
        gridLine2: "#CBD5E1",
        crosshair: "#0284C7"
    },
    // 3. 经典纯黑 (AutoCAD 纯黑)
    pureBlack: {
        bg: "#000000",
        gridLine1: "#1A1A1A",
        gridLine2: "#2A2A2A",
        crosshair: "#00FF00"
    }
};

// ★★ Round 12：主题自适应配色引擎（用户报障：背景切到浅色后导线/文字看不清）
//
//   根因：setCanvasTheme 过去只换画布背景与网格线 —— 导线（#38BDF8 天蓝）、
//   文字（#E2E8F0 近白）、线号（#FACC15 黄）都是按深色底选的色，
//   切到 #F8FAFC 纸面后浅色文字直接"消失"、亮色导线糊成一片。
//
//   做法：维护一张「深色基准 → 浅色变体」的映射表，切主题时全图重写：
//     · 仅改写 fill / stroke 两类**颜色属性**，几何属性一律不碰；
//     · 首次改写前把原始颜色快照进 cell.__themeBaseAttrs（JS 对象，不随图纸序列化），
//       切回深色主题时按快照原样恢复（含用户后来设置的电位色等运行时颜色，
//       见 window.setThemedStrokeAttr —— 写入 themed 值时同步更新快照）；
//     · 新建 / 载入的图元若当前就是浅色主题，同样过一遍适配（node:added / edge:added）。
window.CANVAS_THEME_STATE = { key: "dark", isLight: false };
window.isLightCanvasTheme = function () { return !!window.CANVAS_THEME_STATE.isLight; };

// 深色基准 → 浅色变体（同色系加深，保证白底对比度）
window.CANVAS_THEME_COLOR_MAP = {
    // —— 文字 / 灰阶（深底浅字 → 浅底深字）——
    "#E2E8F0": "#1E293B", "#F8FAFC": "#0F172A", "#F1F5F9": "#1E293B",
    "#CBD5E1": "#334155", "#FACC15": "#B45309", "#FFFFFF": "#0F172A",
    "#FFF": "#0F172A", "#94A3B8": "#475569", "#64748B": "#475569",
    // —— 导线 / 电位色 ——
    "#38BDF8": "#0369A1", "#EAB308": "#A16207", "#22C55E": "#15803D",
    "#EF4444": "#B91C1C", "#2563EB": "#1E40AF", "#A3E635": "#4D7C0F",
    "#06B6D4": "#0E7490", "#22D3EE": "#0E7490",
    // —— 符号描边 palette ——
    "#F59E0B": "#B45309", "#10B981": "#047857", "#A855F7": "#7E22CE",
    "#F97316": "#C2410C", "#84CC16": "#4D7C0F", "#14B8A6": "#0F766E",
    "#0EA5E9": "#0369A1",
    // —— 深色填充块 → 浅色（盒内文字同步翻深，仍可读）——
    "#0A0E1A": "#FFFFFF", "#131929": "#FFFFFF", "#0F172A": "#FFFFFF",
    "#1E293B": "#F1F5F9", "#111111": "#FFFFFF", "#0D1117": "#FFFFFF",
    "#1A1E24": "#FFFFFF", "#1E1E1E": "#FFFFFF", "#0E3A52": "#E0F2FE",
    "#18181B": "#FFFFFF",
    // —— 2026-11-14 扫全符号库补漏（下面 6 个色原先没进表，白底上对比度 1.1~2.5:1）——
    //    判据：WCAG 正文 ≥4.5:1；实测暖白底 #FAF6EE 上的原对比度注在行尾。
    "#2DD4BF": "#0F766E",   // 电缆 TQ 芯线标签   1.73:1
    "#FB923C": "#C2410C",   // 电缆 OG 芯线标签   2.10:1
    "#F472B6": "#BE185D",   // 电缆 PK 芯线标签   2.46:1
    "#C084FC": "#7E22CE",   // PDP「+24V」电位名   2.45:1
    "#FBBF24": "#B45309",   // 铜排高光线         1.55:1
    "#DBEAFE": "#93C5FD",   // 复位槽刻线         1.13:1（白底上等于不可见）
    // ★ 故意**不补** #BAE6FD（安装板填充）/ #F0F9FF（安装孔填充）：
    //   它们本就是浅色面板底，白底上"融进背景"是对的，轮廓由 #0284C7 描边负责；
    //   映射成深色反而会让安装板变成一块深色补丁。
};

window.__normThemeHex = function (c) {
    if (typeof c !== "string") return null;
    const s = c.trim();
    if (!/^#[0-9a-fA-F]{3}$/.test(s) && !/^#[0-9a-fA-F]{6}$/.test(s)) return null;
    return s.toUpperCase();
};

// 把"深色基准色"解析成当前主题应使用的颜色（浅色主题命中映射表则替换）
window.resolveThemeColor = function (color) {
    const hex = window.__normThemeHex(color);
    if (!hex) return color;
    if (!window.isLightCanvasTheme()) return color;
    const mapped = window.CANVAS_THEME_COLOR_MAP[hex];
    return mapped || color;
};

// ── 文字配色：对比度驱动（★★★ 与"填充映射表"彻底分离）────────────────
//
//   ★★★ 2026-11-14 用户报障：
//     「设备标识符，图框文本，黑色，白色下全部看不清了」
//
//   根因不是某一个色号，是**用错了表**：
//     CANVAS_THEME_COLOR_MAP 是**填充**语义 —— 「深色底块 → 白色块」。
//     同一张表套到**文字**上，方向正好相反，于是同一个字两副面孔都瞎：
//       · 白底：#0F172A 字 → #FFFFFF 字 ⇒ 白底白字（1.08:1）；
//       · 暗底：原样保留 #0F172A ⇒ 深底深字（1.08:1），也瞎。
//     不进表的中性深色（#334155 / #475569 / #1E40AF / #4338CA / #0000FF）
//     同样在暗底上是"深底深字"。
//     表现为：安装板/面板布置页（本来就是白底深字设计）的 label（设备标识符）、
//     图框标题栏 tCompany/valDesign、以及 pinTag/pinLabel 一类引脚标签，
//     在**任意**底色下都读不出来。
//
//   做法：文字不再查表，只守一条不变式 ——
//     **与当前画布底色的对比度 ≥ 4.5:1，并尽量保住原色相**。
//     达标就不动（彩色标注保持原样，不会被改成灰）；
//     不达标就把 HSL 的亮度朝"远离底色"的方向推，推到刚好达标为止。
//
//   ★ 这条规则对"历史脏数据"同样成立：工程里已经把白底适配值（如 #1E293B）
//     写进 JsonContent 的，暗底下会被自动提亮回可读，
//     **不需要知道它原本是什么色** —— 这正是对比度驱动比映射表稳的地方。
window.CANVAS_TEXT_MIN_CONTRAST = 4.5;

function __hexToRgb(hex) {
    const s = String(hex || "").trim();
    const m = /^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$/.exec(s);
    if (!m) return null;
    let h = m[1];
    if (h.length === 3) h = h[0] + h[0] + h[1] + h[1] + h[2] + h[2];
    return [parseInt(h.slice(0, 2), 16), parseInt(h.slice(2, 4), 16), parseInt(h.slice(4, 6), 16)];
}

function __rgbToHex(rgb) {
    return "#" + rgb.map(v => ("0" + Math.max(0, Math.min(255, Math.round(v))).toString(16)).slice(-2)).join("").toUpperCase();
}

// 解析任意 CSS 颜色（#hex / rgb() / rgba()）→ [r,g,b,a]
function __parseCssColor(c) {
    const s = String(c || "").trim();
    const hex = window.__normThemeHex(s);
    if (hex) { const v = __hexToRgb(hex); return v ? v.concat([1]) : null; }
    const m = /^rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)\s*(?:,\s*([\d.]+)\s*)?\)$/i.exec(s);
    if (!m) return null;
    return [+m[1], +m[2], +m[3], m[4] === undefined ? 1 : +m[4]];
}

function __relLuminance(rgb) {
    const f = (u) => { u /= 255; return u <= 0.03928 ? u / 12.92 : Math.pow((u + 0.055) / 1.055, 2.4); };
    return 0.2126 * f(rgb[0]) + 0.7152 * f(rgb[1]) + 0.0722 * f(rgb[2]);
}

function __contrastRatio(a, b) {
    const L1 = __relLuminance(a), L2 = __relLuminance(b);
    const hi = Math.max(L1, L2), lo = Math.min(L1, L2);
    return (hi + 0.05) / (lo + 0.05);
}

function __rgbToHsl(rgb) {
    const r = rgb[0] / 255, g = rgb[1] / 255, b = rgb[2] / 255;
    const max = Math.max(r, g, b), min = Math.min(r, g, b);
    const l = (max + min) / 2;
    let h = 0, s = 0;
    if (max !== min) {
        const d = max - min;
        s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        if (max === r) h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
        else if (max === g) h = ((b - r) / d + 2) / 6;
        else h = ((r - g) / d + 4) / 6;
    }
    return [h, s, l];
}

function __hslToRgb(hsl) {
    const [h, s, l] = hsl;
    if (s === 0) { const v = l * 255; return [v, v, v]; }
    const hue2rgb = (p, q, t) => {
        if (t < 0) t += 1; if (t > 1) t -= 1;
        if (t < 1 / 6) return p + (q - p) * 6 * t;
        if (t < 1 / 2) return q;
        if (t < 2 / 3) return p + (q - p) * (2 / 3 - t) * 6;
        return p;
    };
    const q = l < 0.5 ? l * (1 + s) : l + s - l * s;
    const p = 2 * l - q;
    return [hue2rgb(p, q, h + 1 / 3) * 255, hue2rgb(p, q, h) * 255, hue2rgb(p, q, h - 1 / 3) * 255];
}

// 当前画布底色（真源：CANVAS_THEME_STATE.bg，由 syncCanvasToneByBackground 写入）
window.canvasBgHex = function () {
    const st = window.CANVAS_THEME_STATE || {};
    if (st.bg) return st.bg;
    const el = (typeof document !== "undefined") ? document.getElementById("container") : null;
    const c = (el && el.style && el.style.backgroundColor) ? el.style.backgroundColor : "";
    return c || "#0A0E1A";
};

// 把颜色推到与 bg 的对比度 ≥ target（保色相，只动亮度）
function __pushContrastTo(rgb, bg, target) {
    if (__contrastRatio(rgb, bg) >= target) return rgb;
    const hsl = __rgbToHsl(rgb);
    const bgLum = __relLuminance(bg);
    const goDark = bgLum > 0.35;                 // 亮底 → 压暗；暗底 → 提亮
    let lo = goDark ? 0 : hsl[2];
    let hi = goDark ? hsl[2] : 1;
    let best = goDark ? [0, 0, 0] : [255, 255, 255];
    for (let i = 0; i < 22; i++) {
        const mid = (lo + hi) / 2;
        const cur = __hslToRgb([hsl[0], hsl[1], mid]);
        if (__contrastRatio(cur, bg) >= target) {
            best = cur;
            if (goDark) lo = mid; else hi = mid;   // 收敛到"刚好达标"
        } else {
            if (goDark) hi = mid; else lo = mid;
        }
    }
    return best;
}

// 文字专用：返回"当前底色下可读"的字色；非 hex（rgba / 具名）原样返回
window.resolveTextColorForTheme = function (color) {
    const hex = window.__normThemeHex(color);
    if (!hex) return color;
    const rgb = __hexToRgb(hex);
    if (!rgb) return color;
    const bgRaw = window.canvasBgHex();
    const bg = (__parseCssColor(bgRaw) || [0x0A, 0x0E, 0x1A]).slice(0, 3);
    if (__contrastRatio(rgb, bg) >= window.CANVAS_TEXT_MIN_CONTRAST) return hex;
    return __rgbToHex(__pushContrastTo(rgb, bg, window.CANVAS_TEXT_MIN_CONTRAST));
};

// 底色不可读时的兜底前景（用于 base 已被写坏成 transparent/none 的自愈）
window.defaultTextColorForTheme = function (light) {
    return (light === undefined ? window.isLightCanvasTheme() : !!light) ? "#1E293B" : "#E2E8F0";
};

// 运行时写入 themed 颜色（同步刷新快照，保证切回深色不丢用户设置）
window.setThemedStrokeAttr = function (cell, path, color) {
    if (!cell || !path || typeof color !== "string") return;
    try { cell.setAttrByPath(path, color); } catch (e) { return; }
    if (!cell.__themeBaseAttrs) return;   // 没快照说明从未适配过，无需维护
    const key = path.indexOf("/") > 0 ? path : path;
    if (cell.__themeBaseAttrs && Object.prototype.hasOwnProperty.call(cell.__themeBaseAttrs, key)) {
        cell.__themeBaseAttrs[key] = color;
    }
};

// ── 背景填充透明化（"伪不透明" → 真透明）──────────────────────────────
//
//   ★★★ 2026-11-14 用户报障：
//     「元件的背景必须透明，否则黑色背景下元件背景是白色，白色背景下元件背景是黑色，
//       尤其是导线标签、灯、电机、接触器的触点圆弧、端子圆圈、图框底部」。
//
//   成因不是一处，而是同一套错误的两半：
//     · 符号库里大量图形图元把 **fill 写成"与画布底色同色"**（#0A0E1A / #131929），
//       用途只是"假装不透明地盖住穿过去的导线/网格"—— 灯的内部、电机外壳、
//       端子圆圈、图框标题栏、表格底、系统图箱体全是这么画的；
//     · 暗底下 #0A0E1A ≈ 底色 ⇒ 看着"透明"，其实是不透明的色块；
//       白底下 CANVAS_THEME_COLOR_MAP 把 #0A0E1A→#FFFFFF、#131929→#FFFFFF
//       ⇒ 立刻变成实心白块；而 #FFFFFF 自己又被映射成 #0F172A ⇒ 另一些元件变成黑块。
//       两条叠加，就是用户看到的"黑白互换"。
//
//   做法：**把背景色族的图形填充统一改成 "none"**，让画布底色真透出来。
//     · 只看**非文字**图元 —— text 的 fill 是"文字颜色"，动了字就没了；
//     · 只认白名单里的"背景色族" —— #38BDF8 这类真彩色填充（接点、母线、铜排）不碰；
//     · 同步改写 __themeBaseAttrs 快照 —— 否则下一次主题适配会把 none 又算回 #FFFFFF
//       （快照里存的还是 #0A0E1A，映射表一命中就白块复现）。
window.CANVAS_BG_FILLS = (function () {
    const m = Object.create(null);
    [
        "#0A0E1A", "#131929", "#0F172A", "#1E293B", "#111111", "#1E1E1E",
        "#0D1117", "#1A1E24", "#18181B", "#FFFFFF", "#FFF",
    ].forEach(function (h) { m[h] = true; });
    return m;
})();

// 该 selector 是否为"文字类"图元（fill 表示字色，不能透明化）
function __isTextTag(tag) {
    return tag === "text" || tag === "tspan" || tag === "textpath" || tag === "foreignobject";
}

// 半透明的"深色底衬"（rgba 形式，白名单管不到）—— 只认图框/表格类。
//   典型：图框顶部标尺那条 rgba(30,41,59,0.4)，白底上是一片灰蓝带、暗底上是一条深带，
//   两种底色下都不该存在（工程图框只需要边框与刻线）。
//   ★ 限定图框/表格类，是因为业务图元里的半透明块可能是**有意的高亮遮罩**，不能一律抹掉。
function __isTranslucentBgFill(raw, symbolType, isFrame) {
    const m = /^rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*(?:,\s*([\d.]+)\s*)?\)$/i.exec(String(raw || "").trim());
    if (!m) return false;
    const a = m[4] === undefined ? 1 : parseFloat(m[4]);
    if (!(a > 0 && a < 1)) return false;                 // 全不透 / 全透都不归这条管
    const r = +m[1], g = +m[2], b = +m[3];
    if (Math.max(r, g, b) > 80) return false;            // 只认深色衬底
    return isFrame === true || /Frame|Table|TitleBlock/.test(String(symbolType || ""));
}

// selector → tagName：只有拿到 markup 才能判断"这是图形还是文字"。
//   ★★★ selector 藏在 contentGroup.children 里！
//     wrapMarkupWithContentGroup() 把整份 markup 包进一个 <g>，`getMarkup()` 顶层
//     只有一个 contentGroup，真正带 selector 的图元全在 children 中。
//     只扫顶层 ⇒ 几乎所有 selector 都查不到 tagName ⇒ 文字会被当成图形处理。
//   必须递归展开。
window.__cellTagMap = function (cell) {
    // 缓存：markup 是"符号类型 → 图元清单"的静态表，同一 cell 在一次配色流程里
    // 会被问 3 遍（透明化 / 适配 / 文字兜底）。用 markup 引用做 key，换符号自动失效。
    const rawMk = (cell && cell.markup && Array.isArray(cell.markup)) ? cell.markup : null;
    if (cell && cell.__tagMapCache && rawMk && cell.__tagMapCacheMarkup === rawMk) return cell.__tagMapCache;

    const tagOf = Object.create(null);
    let mk = null;
    try { mk = (typeof cell.getMarkup === "function") ? cell.getMarkup() : null; } catch (e) { mk = null; }
    if (!Array.isArray(mk)) mk = rawMk;
    if (!Array.isArray(mk)) return tagOf;
    (function walk(list) {
        (list || []).forEach(function (n) {
            if (!n) return;
            if (n.selector) tagOf[n.selector] = String(n.tagName || "").toLowerCase();
            if (Array.isArray(n.children)) walk(n.children);
        });
    })(mk);
    if (cell) {
        cell.__tagMapCache = tagOf;
        cell.__tagMapCacheMarkup = rawMk || mk;
    }
    return tagOf;
};

window.transparentizeCellFills = function (cell) {
    if (!cell || typeof cell.getAttrs !== "function") return false;

    // 拿不到 markup 就整格跳过（宁可少改，也不能把文字颜色抹成 none）
    const tagOf = window.__cellTagMap(cell);
    if (!Object.keys(tagOf).length) return false;

    const attrs = cell.getAttrs();
    if (!attrs || typeof attrs !== "object") return false;
    const data = (typeof cell.getData === "function" ? cell.getData() : (cell.data || {})) || {};

    let changed = false;
    const next = Object.assign({}, attrs);
    Object.keys(attrs).forEach(function (sel) {
        const a = attrs[sel];
        if (!a || typeof a !== "object") return;
        const tag = tagOf[sel] || "";
        // ★ 拿不到 tagName 就整格跳过：判不准它是"图形"还是"文字"时，
        //   宁可不改 —— 改错文字色等于让字消失，比留一块底色严重得多。
        if (!tag) return;
        if (__isTextTag(tag)) return;                              // 文字：字色，别动
        const hex = window.__normThemeHex(a.fill);
        const hitHex = !!hex && !!window.CANVAS_BG_FILLS[hex];     // 纯色：背景色族
        const hitRgba = !hex && __isTranslucentBgFill(a.fill, data.symbolType, data.isFrame);
        if (!hitHex && !hitRgba) return;                           // 真彩色 / 有意义的高亮：别动
        // ★ 用 "transparent" 而不是 "none"：后者会让该 shapes 退出命中测试
        //   （SVG visiblePainted 要求 fill 不是 none），图框标题栏 tbHitBox 这类
        //   "整块底板专门用来接点击"的图元会直接点不动。transparent = 视觉全透但仍可命中。
        next[sel] = Object.assign({}, a, { fill: "transparent" });
        changed = true;
    });
    if (!changed) return false;

    try { cell.setAttrs(next); } catch (e) { return false; }

    // 快照同步：把已经拍进 __themeBaseAttrs 的旧底色也改成 transparent，
    // 否则下一轮 adapt 会把 resolveThemeColor("#0A0E1A") = "#FFFFFF" 写回去。
    //   ★★ 只同步**图形** selector：文字的字色快照必须保留原值，
    //     把文字快照改成 transparent 等于"记住这个字是透明的"，
    //     下一次 adapt 会原样写回 ⇒ 文字永久消失（且跟主题无关）。
    if (cell.__themeBaseAttrs) {
        Object.keys(cell.__themeBaseAttrs).forEach(function (key) {
            if (key.slice(-5) !== "/fill") return;
            const sel = key.slice(0, -5);
            const tag = tagOf[sel] || "";
            if (!tag || __isTextTag(tag)) return;      // 文字 / 未知：快照不许染色
            const hex = window.__normThemeHex(cell.__themeBaseAttrs[key]);
            if (hex && window.CANVAS_BG_FILLS[hex]) cell.__themeBaseAttrs[key] = "transparent";
        });
    }
    return true;
};

// 边的线号标签：body 矩形底色同属"伪不透明"，一并透明化
window.transparentizeEdgeLabels = function (edge) {
    if (!edge || typeof edge.getLabels !== "function") return false;
    const labels = edge.getLabels() || [];
    if (!labels.length) return false;
    let changed = false;
    const next = labels.map(function (lb) {
        const a = (lb && lb.attrs) || {};
        const body = a.body;
        if (!body || typeof body !== "object") return lb;
        const hex = window.__normThemeHex(body.fill);
        if (!hex || !window.CANVAS_BG_FILLS[hex]) return lb;
        changed = true;
        return Object.assign({}, lb, { attrs: Object.assign({}, a, { body: Object.assign({}, body, { fill: "transparent" }) }) });
    });
    if (!changed) return false;
    window.__suppressLabelPosPersist = true;
    try { edge.setLabels(next); } catch (e) { /* 忽略 */ }
    finally { window.__suppressLabelPosPersist = false; }
    return true;
};

// 全图透明化（载入 / 新节点 / 主题切换都会走）
window.transparentizeAllFills = function () {
    if (typeof graph === "undefined" || !graph || typeof graph.getCells !== "function") return 0;
    const prev = window.__suppressDirtyNotify;
    window.__suppressDirtyNotify = true;      // 这不是用户改动，别把图纸标脏
    let n = 0;
    try {
        graph.getCells().forEach(function (cell) {
            try {
                if (cell.isEdge && cell.isEdge()) { if (window.transparentizeEdgeLabels(cell)) n += 1; }
                else if (window.transparentizeCellFills(cell)) n += 1;
            } catch (e) { /* 忽略单格 */ }
        });
    } finally {
        window.__suppressDirtyNotify = prev;
    }
    return n;
};

// ── 文字可读性兜底（任何底色下都跑）──────────────────────────────────
//
//   与 adaptCellColorsToTheme 的分工：
//     · adaptCellColorsToTheme 走 __themeBaseAttrs 快照，负责"深色基准 ↔ 浅色"的**可逆**切换；
//     · 这里只用**当前 attrs** 作基准，算完写回，**不碰快照** —— 因为暗底下拍快照会把
//       运行时电位色一起拍成"基准"，切浅色时被误映射（历史坑，见 scheduleCellThemeAdapt 注释）。
//   两条路都收敛到同一个不变式：文字与画布底色的对比度 ≥ CANVAS_TEXT_MIN_CONTRAST。
window.ensureCellTextReadable = function (cell) {
    if (!cell || typeof cell.getAttrs !== "function") return false;
    if (cell.isEdge && cell.isEdge()) return false;
    const tagOf = window.__cellTagMap(cell);
    if (!Object.keys(tagOf).length) return false;
    const attrs = cell.getAttrs() || null;
    if (!attrs || typeof attrs !== "object") return false;

    let changed = false;
    Object.keys(attrs).forEach(function (sel) {
        if (!__isTextTag(tagOf[sel] || "")) return;
        const a = attrs[sel];
        if (!a || typeof a !== "object") return;
        const cur = a.fill;
        let next;
        if (cur === undefined || cur === null || cur === "transparent" || cur === "none" || cur === "") {
            // fill 缺失 = SVG 默认黑：在暗底上就是"黑字贴深底"，一样读不出来。
            //   典型：Switch_Selector_V / Transformer_CT 的 spec 文字 —— markup 里声明了
            //   text，attrs 却只给了 label，历史图纸里 spec.fill 就是空的。
            next = window.defaultTextColorForTheme();
        } else if (typeof cur === "string") {
            next = window.resolveTextColorForTheme(cur);
        } else {
            return;
        }
        if (next && next !== cur) {
            try { cell.setAttrByPath(sel + "/fill", next); changed = true; } catch (e) { /* 忽略 */ }
        }
    });
    return changed;
};

window.ensureEdgeLabelTextReadable = function (edge) {
    if (!edge || typeof edge.getLabels !== "function") return false;
    const labels = edge.getLabels() || [];
    if (!labels.length) return false;
    let changed = false;
    const next = labels.map(function (lb) {
        const a = (lb && lb.attrs) || {};
        const part = a.text || a.label;
        if (!part || typeof part.fill !== "string") return lb;
        const fix = window.resolveTextColorForTheme(part.fill);
        if (!fix || fix === part.fill) return lb;
        changed = true;
        const key = a.text ? "text" : "label";
        return Object.assign({}, lb, { attrs: Object.assign({}, a, { [key]: Object.assign({}, part, { fill: fix }) }) });
    });
    if (!changed) return false;
    window.__suppressLabelPosPersist = true;
    try { edge.setLabels(next); } catch (e) { return false; }
    finally { window.__suppressLabelPosPersist = false; }
    return true;
};

// 全图文字可读性（载入 / 背色变化 / 新节点都会走）
window.ensureAllTextReadable = function () {
    if (typeof graph === "undefined" || !graph || typeof graph.getCells !== "function") return 0;
    const prev = window.__suppressDirtyNotify;
    window.__suppressDirtyNotify = true;      // 纯配色修正，别把图纸标脏
    let n = 0;
    try {
        graph.getCells().forEach(function (cell) {
            try {
                if (cell.isEdge && cell.isEdge()) { if (window.ensureEdgeLabelTextReadable(cell)) n += 1; }
                else if (window.ensureCellTextReadable(cell)) n += 1;
            } catch (e) { /* 忽略单格 */ }
        });
    } finally {
        window.__suppressDirtyNotify = prev;
    }
    return n;
};

// 适配单个 cell 的颜色属性（节点 attrs；边另加 labels）
window.adaptCellColorsToTheme = function (cell) {
    if (!cell || typeof cell.getAttrs !== "function") return;
    // ★ 先透明化再算颜色：顺序反了会把 none 再映射成白块
    try {
        if (cell.isEdge && cell.isEdge()) window.transparentizeEdgeLabels(cell);
        else window.transparentizeCellFills(cell);
    } catch (e) { /* 忽略 */ }
    const light = window.isLightCanvasTheme();
    const attrs = cell.getAttrs() || null;
    if (attrs && typeof attrs === "object") {
        if (!cell.__themeBaseAttrs) {
            const snap = {};
            Object.keys(attrs).forEach(sel => {
                const a = attrs[sel];
                if (!a || typeof a !== "object") return;
                ["fill", "stroke"].forEach(p => {
                    if (typeof a[p] === "string") snap[sel + "/" + p] = a[p];
                });
            });
            cell.__themeBaseAttrs = snap;
        }
        const snap = cell.__themeBaseAttrs;
        const tagOf = window.__cellTagMap(cell);
        Object.keys(snap).forEach(key => {
            const sep = key.lastIndexOf("/");
            const sel = sep > 0 ? key.slice(0, sep) : key;
            const prop = sep > 0 ? key.slice(sep + 1) : "";
            const base = snap[key];
            const cur = attrs[sel] ? attrs[sel][prop] : undefined;
            let target;
            if (prop === "fill" && __isTextTag(tagOf[sel] || "")) {
                // ★★★ 文字：**不查填充映射表**，只保"与画布底色的对比度"。
                //   查表会把 #0F172A 字变成 #FFFFFF 字（白底白字）；不查表则暗底深底深字。
                //   见 resolveTextColorForTheme 顶部注释（用户报障 2026-11-14）。
                if (base === "transparent" || base === "none" || base === "") {
                    // 历史脏数据：快照被写成了透明 ⇒ 就地自愈，并修正快照
                    target = window.defaultTextColorForTheme(light);
                    snap[key] = target;
                } else {
                    target = window.resolveTextColorForTheme(base);
                }
            } else {
                target = light ? window.resolveThemeColor(base) : base;
            }
            if (typeof target === "string" && target !== cur) {
                try { cell.setAttrByPath(key, target); } catch (e) { /* 忽略 */ }
            }
        });
    }
    // 边的线号标签（body 底色 / 文字色）同样适配
    if (cell.isEdge && cell.isEdge() && typeof cell.getLabels === "function") {
        window.adaptEdgeLabelColorsToTheme(cell);
    }
};

// 适配边标签（线号）的配色；写入期间抑制 labelPos 持久化
window.__suppressLabelPosPersist = false;
window.adaptEdgeLabelColorsToTheme = function (edge) {
    const light = window.isLightCanvasTheme();
    const labels = (typeof edge.getLabels === "function" ? edge.getLabels() : []) || [];
    if (!labels.length) return;
    if (!edge.__themeBaseLabelColors) {
        edge.__themeBaseLabelColors = labels.map(lb => {
            const s = {};
            const a = (lb && lb.attrs) || {};
            Object.keys(a).forEach(sel => {
                const v = a[sel];
                if (v && typeof v === "object") {
                    ["fill", "stroke"].forEach(p => {
                        if (typeof v[p] === "string") s[sel + "/" + p] = v[p];
                    });
                }
            });
            return s;
        });
    }
    const snap = edge.__themeBaseLabelColors;
    let changed = false;
    const next = labels.map((lb, i) => {
        const s = snap[i] || {};
        const a = Object.assign({}, (lb && lb.attrs) || {});
        Object.keys(s).forEach(key => {
            const idx = key.indexOf("/");
            const sel = key.slice(0, idx), p = key.slice(idx + 1);
            if (!a[sel]) return;
            // 线号标签的字色同样走"对比度驱动"（body 是底色块，仍走填充映射表）
            const isTextPart = p === "fill" && (sel === "text" || sel === "label");
            const target = isTextPart
                ? window.resolveTextColorForTheme(s[key])
                : (light ? window.resolveThemeColor(s[key]) : s[key]);
            if (a[sel][p] !== target) {
                a[sel] = Object.assign({}, a[sel], { [p]: target });
                changed = true;
            }
        });
        return Object.assign({}, lb, { attrs: a });
    });
    if (changed) {
        window.__suppressLabelPosPersist = true;
        try { edge.setLabels(next); } catch (e) { /* 忽略 */ }
        finally { window.__suppressLabelPosPersist = false; }
    }
};

// 全图适配（切主题 / 载入后调用）
window.adaptAllCellColorsToTheme = function () {
    if (typeof graph === "undefined" || !graph || typeof graph.getCells !== "function") return 0;
    let n = 0;
    graph.getCells().forEach(cell => {
        try { window.adaptCellColorsToTheme(cell); n += 1; } catch (e) { /* 忽略 */ }
    });
    return n;
};

// 新建 / 载入（含 loadDiagram 的 fromJSON）出的图元：
//   ★ 2026-11-14：**透明化与主题无关** —— 暗底下 #FFFFFF 填充同样是白块，
//     所以无条件做透明化；配色映射仍然只在浅色主题下做（暗底下快照要留"深色基准"，
//     过早拍快照会把运行时电位色一起拍进去，切浅色时被误映射）。
function scheduleCellThemeAdapt(cell) {
    setTimeout(() => {
        try {
            if (graph.getCellById && graph.getCellById(cell.id) !== cell) return;
            if (cell.isEdge && cell.isEdge()) {
                window.transparentizeEdgeLabels(cell);
                window.ensureEdgeLabelTextReadable(cell);
            } else {
                window.transparentizeCellFills(cell);
                // ★ 文字可读性**任何底色下都做**：暗底上"深色字贴深色底"同样读不出来
                //   （用户报障 2026-11-14：设备标识符 / 图框文本 黑白底都不清）。
                window.ensureCellTextReadable(cell);
            }
            if (window.isLightCanvasTheme()) window.adaptCellColorsToTheme(cell);
        } catch (err) { /* 忽略 */ }
    }, 0);
}
graph.on("node:added", ({ node }) => scheduleCellThemeAdapt(node));
graph.on("edge:added", ({ edge }) => scheduleCellThemeAdapt(edge));


// ★ 网格状态唯一真源（类型 + 颜色 + 点阵配色）
//   旧实现 setGridSize / setCustomCanvasBackground / setCanvasTheme /
//   toggleCanvasGrid 各自硬编码 type:"doubleMesh" →
//   「切了点阵再调大小/背景」会被悄悄重置回双重网格（用户报障）。
//   现在所有重绘入口统一走 buildGridConfig()/redrawGrid()。

window._currentGridType = window._currentGridType || "doubleMesh";   // doubleMesh | mesh | dot
window._currentGridColor1 = window._currentGridColor1 || "#1E293B";
window._currentGridColor2 = window._currentGridColor2 || "#334155";
// ★ 2026-11-14：点色不再恒黑（原 #111111 在暗底 #0A0E1A 上对比度≈1.1:1，暗底点阵本来就是坏的），
//   改由 syncCanvasToneByBackground() 按背景明暗自适应；这里只留一个中性初值。
window._currentGridDotColor = window._currentGridDotColor || "rgba(148,163,184,0.40)";
window._currentGridDotThickness = window._currentGridDotThickness || 0.5;
window.DOT_GRID_BG = "#FAF6EE";                                      // 点阵网格配套暖白背景

window.buildGridConfig = function (size) {
    const s = (typeof size === "number") ? size : window.getGridStep();
    if (window._currentGridType === "dot") {
        return {
            size: s, visible: true, type: "dot",
            args: { color: window._currentGridDotColor, thickness: window._currentGridDotThickness }
        };
    }
    if (window._currentGridType === "mesh") {
        return { size: s, visible: true, type: "mesh", args: { color: window._currentGridColor2, thickness: 1 } };
    }
    return {
        size: s, visible: true, type: "doubleMesh",
        args: [
            { color: window._currentGridColor1, thickness: 1 },
            { color: window._currentGridColor2, thickness: 1.5, factor: 5 }
        ]
    };
};
window.redrawGrid = function (size) {
    if (typeof graph === "undefined" || !graph) return;
    if (typeof graph.clearGrid === "function") graph.clearGrid();
    const cfg = window.buildGridConfig(size);
    if (typeof graph.drawGrid === "function") graph.drawGrid(cfg);
    else if (typeof graph.setGrid === "function") graph.setGrid(cfg);
    if (typeof graph.showGrid === "function") graph.showGrid();
};
// ── 画布明暗的唯一真源 ─────────────────────────────────────────────────
//
//   ★★ 2026-11-14（用户报障：「EPLAN 白色背景点阵，原理图看不清」）
//
//   根因不是单点，而是**三条入口各做一半**：
//     ① `applyGridBackground` 只调线类网格色，点色恒 #111111（暗底上几乎不可见）；
//     ② `setCustomCanvasBackground` 只换底 + 重绘网格，**从不调 adaptAllCellColorsToTheme**
//        ⇒ 暖白底上 #E2E8F0 近白文字（对比度≈1.05:1，肉眼等于消失）、
//           #38BDF8 天线蓝导线糊成一片 ⇒ 这就是「原理图看不清」；
//     ③ `theme-light` CSS 类只有 setCanvasTheme 会打，端口文字 / 框选辅助色这些
//        DOM 层配色没跟着换。
//
//   做法：任何背景色变化一律走 syncCanvasToneByBackground()，它一次做齐四件事
//   （明暗状态 → 线/点网格色 → theme-light 类 → 全图图元配色）。
window.syncCanvasToneByBackground = function (bgHex) {
    if (!bgHex) return false;
    if (typeof isLightColor !== "function") return false;
    const light = isLightColor(bgHex);

    // 1) 明暗状态（key 只由 setCanvasTheme 维护，这里不覆盖）
    window.CANVAS_THEME_STATE.isLight = light;
    //    ★ 画布底色是"文字对比度"的唯一定标尺（resolveTextColorForTheme 读它）
    window.CANVAS_THEME_STATE.bg = bgHex;

    // 2) 线类网格：亮底用极淡墨线，暗底用钢蓝
    window._currentGridColor1 = light ? "rgba(2,6,23,0.10)" : "#1E293B";
    window._currentGridColor2 = light ? "rgba(2,6,23,0.20)" : "#334155";

    // 3) 点阵网格：亮底 = 淡暖灰点（EPLAN 纸张观感），暗底 = 浅灰点
    //    ★ 亮底 0.30 → 与暖白底对比 1.29:1，是「看得见格子但不抢戏」的底纹；
    //      原来 #111111 是 17.52:1 —— 比图元（1.1~2:1）抢眼十几倍，视线全被网格吃掉。
    //      暗底 0.32 → 3.08:1（原 #111111 在 #0A0E1A 上只有 1.02:1，等于没有点阵）。
    window._currentGridDotColor = light ? "rgba(41,37,28,0.30)" : "rgba(148,163,184,0.32)";
    window._currentGridDotThickness = 0.5;

    // 4) DOM 层配色（端口文字、框选辅助色）——原来只有切主题才打这个类
    const container = document.getElementById("container");
    [container, document.body].forEach(el => {
        if (!el || !el.classList) return;
        el.classList.toggle("theme-light", light);
    });

    // 5) ★ 先把"伪不透明填充"改成真透明 —— 与明暗无关，任何底色下都该透出底色
    //    （暗底上的 #FFFFFF 填充同样是一块白斑；这一步不能只在浅色分支做）
    window.transparentizeAllFills();

    // 6) 全图图元配色：相对「深色基准快照」双向切换，切回深色自动还原
    window.adaptAllCellColorsToTheme();

    // 7) ★ 文字可读性兜底：底色一变，文字与底色的对比度就要重新对账。
    //    放在 adapt 之后 —— adapt 走快照，可能把某格字色又按"旧映射"写回去。
    window.ensureAllTextReadable();
    return light;
};

// 设置画布背景色：只负责「底色」，配色全部交给 syncCanvasToneByBackground
window.applyGridBackground = function (hexColor) {
    if (!hexColor) return false;
    const container = document.getElementById("container");
    if (container) container.style.backgroundColor = hexColor;
    document.body.style.backgroundColor = hexColor;
    if (typeof graph !== "undefined" && graph && typeof graph.drawBackground === "function") {
        graph.drawBackground({ color: hexColor });
    }
    return window.syncCanvasToneByBackground(hexColor);
};

// 切换画布背景风格 (themeKey: "dark" | "light" | "pureBlack")
window.setCanvasTheme = function (themeKey) {
    const theme = window.CANVAS_THEMES[themeKey] || window.CANVAS_THEMES.dark;
    const key = themeKey in window.CANVAS_THEMES ? themeKey : "dark";

    // ★ 2026-11-14：整段收敛到唯一入口。
    //   旧实现用 "themeKey === light" 这个字符串判断是否打 theme-light 类，
    //   于是「点阵暖白底」（非 light 主题、但确实是亮底）永远拿不到浅色 CSS，
    //   端口文字仍是近白色 → 白底上消失。现在明暗一律按背景色实际明度算。
    window.CANVAS_THEME_STATE.key = key;
    window.applyGridBackground(theme.bg);

    // 主题里精心选定的线类网格色优先于自适应结果（点色仍由明暗自适应决定）
    if (graph) {
        window._currentGridColor1 = theme.gridLine1;
        window._currentGridColor2 = theme.gridLine2;
        window.redrawGrid();
    }

    // 十字光标颜色随主题
    if (typeof window.setCrosshairColor === "function") {
        try { window.setCrosshairColor(theme.crosshair); } catch (e) { /* 忽略 */ }
    }

    console.log(`[背景切换] 画布主题已切换为: ${themeKey} (${theme.bg})，图元配色已${window.CANVAS_THEME_STATE.isLight ? "适配为浅色主题" : "恢复为深色主题"}`);
};


// ★ 端口显隐（Ribbon「显示端口」按钮）
//
//   只切换画布根节点上的一个 CSS 类 —— **不新增/删除/移动任何端口对象**，
//   端口 DOM、端口 args 坐标、cell.ports 配置全部原样保留，所以：
//     · 已经连好的导线一根都不会断（导线挂在 cell+port id 上，与端口可见性无关）
//     · 隐藏期间端口仍有命中面积，依旧可以直接继续拉线
//   与「网格开关」同款会话级开关，不改图纸数据、不推撤销栈。

window._isPortVisible = true;

window.togglePortsVisibility = function (forceState) {
    if (!graph) return false;

    window._isPortVisible = (typeof forceState === "boolean") ? forceState : !window._isPortVisible;
    const hidden = !window._isPortVisible;

    const roots = [];
    try { if (graph.container) roots.push(graph.container); } catch (e) { }
    const byId = document.getElementById("container");
    if (byId && roots.indexOf(byId) < 0) roots.push(byId);
    roots.forEach(el => el.classList.toggle("ports-hidden", hidden));

    console.log(`[端口显隐] ${window._isPortVisible ? "显示" : "隐藏"}端口（导线连接保持不变）`);
    return window._isPortVisible;
};

// 网格开关切换
window._isGridVisible = true;
window.toggleCanvasGrid = function(forceState) {
    if (!graph) return;

    // 如果未传参则自动取反，传了布尔值则按指定的布尔值来
    window._isGridVisible = (typeof forceState === "boolean") ? forceState : !window._isGridVisible;

    if (window._isGridVisible) {
        // 1. 官方原生方法显示网格
        if (typeof graph.showGrid === 'function') {
            graph.showGrid();
        }

        // 2. ★ X6 3.x 官方设置网格样式的 API 是 drawGrid（没有 setGrid），
        //    且 size 必须显式带当前步长。类型/颜色统一走 buildGridConfig()
        //    （旧实现硬编码 doubleMesh，会把点阵/单线重置回去）。
        window.redrawGrid();

        console.log(`[网格系统] 参考网格已显示 (${window.getGridStep()}px / ${window.getGridStep() * 5}px)`);
    } else {
        // 3. 官方原生方法隐藏网格
        if (typeof graph.hideGrid === 'function') {
            graph.hideGrid();
        }
        console.log("[网格系统] 参考网格已隐藏");
    }

    return window._isGridVisible;
};


// 网格类型 (Grid Patterns) 动态热切换引擎
// typeKey: 'doubleMesh' (双线) | 'dot' (点阵) | 'mesh' (单线) | 'none' (关闭)
window.setGridType = function (typeKey = "doubleMesh") {
    if (!graph) return;

    try {
        // 1. 如果是关闭网格
        if (typeKey === "none") {
            graph.hideGrid();
            console.log("[网格系统] 已隐藏参考网格");
            return;
        }

        // 2. ★ 核心关键 1：先彻底清空旧网格的 DOM 缓存！
        if (typeof graph.clearGrid === 'function') {
            graph.clearGrid();
        }

        // 3. 确保显示网格
        graph.showGrid();

        // 4. ★ 核心关键 2：使用 drawGrid 强制重新生成 SVG Pattern 并即时重绘
        //    ★ 记住用户选择的类型（唯一真源 window._currentGridType）——
        //      之后调大小/换背景都按这个类型重绘，不再被重置回双重网格。
        const _gs = window.getGridStep();
        let gridConfig = {};

        switch (typeKey) {
            case "dot":
                // 点阵网格 (像 Altium Designer / EPLAN 纸张点阵)
                // ★ 用户需求：点阵网格配套「暖白背景」。
                //   但点色不再硬编码 #111111 —— 5px 间距的纯黑点在白底上会糊成
                //   一层灰雾（用户报障「原理图看不清」），改由
                //   applyGridBackground → syncCanvasToneByBackground 按明暗自适应。
                window._currentGridType = "dot";
                applyGridBackground(window.DOT_GRID_BG);
                gridConfig = window.buildGridConfig(_gs);
                break;

            case "mesh":
                // 单线方格 (经典等宽方块)
                window._currentGridType = "mesh";
                gridConfig = window.buildGridConfig(_gs);
                break;

            case "doubleMesh":
            default:
                // 双重主副网格 (5px 细线 + 25px 粗主线)
                window._currentGridType = "doubleMesh";
                gridConfig = window.buildGridConfig(_gs);
                break;
        }

        // 优先调用 drawGrid，若不存在则回退 setGrid
        if (typeof graph.drawGrid === 'function') {
            graph.drawGrid(gridConfig);
        } else if (typeof graph.setGrid === 'function') {
            graph.setGrid(gridConfig);
        }

        console.log(`[网格系统] 网格已强制重绘为: ${typeKey}`);
    } catch (err) {
        console.error("执行 setGridType 异常:", err);
    }
};


// 1. 动态设置网格大小 (大小 + 吸附步长同步联动)
// size: 网格基础像素大小 (如 5, 10, 15, 20)
// ★ 缺省值统一为 window.DEFAULT_GRID_SIZE(5)：旧代码写死 10，
//   于是"前端默认 5 / 宿主默认 10"两边长期不一致。
window.setGridSize = function (size) {
    if (!graph) return;
    const s = Math.max(2, Math.min(100, Number(size) || window.DEFAULT_GRID_SIZE));

    try {
        // 1. 更新全局吸附网格大小 (拖拽元件时自动按新步长对齐！)
        graph.setGridSize(s);

        // 2. 清理旧缓存并按新尺寸重绘网格
        //    ★ 类型走唯一真源 window._currentGridType（旧实现硬编码 doubleMesh，
        //      「切了点阵/单线再调大小」会被悄悄重置回双重网格——用户报障）
        window.redrawGrid(s);

        // 3. 回执宿主：让 Ribbon 上 5/10/20 的高亮与真实步长保持一致
        postToHost({ type: "gridSizeChanged", size: s });

        console.log(`[网格设置] 网格大小已更新为: ${s}px (吸附精度同步生效)`);
    } catch (e) {
        console.error("更新网格大小失败:", e);
    }
    return s;
};

// 2. 动态设置背景颜色 (带网格对比度 + 全图图元配色自适应)
// hexColor: 传入颜色代码，如 "#0F172A", "#FFFFFF", "#002B36"
window.setCustomCanvasBackground = function (hexColor) {
    if (!graph || !hexColor) return;

    try {
        // 1. 底色 + 明暗状态 + theme-light 类 + 全图图元配色（统一入口一次做齐）
        //    ★ 2026-11-14 修 bug：旧实现这里 log 用的是函数内**从未声明**的 isBright
        //      （它只存在于 applyGridBackground 的块级作用域）⇒ 必然 ReferenceError，
        //      被 catch 静默吞掉 ⇒ "自定义背景"这条路径的日志从来没打印过。
        //      现在由入口返回值给出真值。
        const light = applyGridBackground(hexColor);

        // 2. 按当前类型重绘网格（旧实现硬编码 doubleMesh，会重置用户选的类型）
        window.redrawGrid();

        console.log(`[背景定制] 自定义背景已生效: ${hexColor} (明暗自适应: ${light ? '亮色' : '暗色'})`);
    } catch (e) {
        console.error("更新自定义背景失败:", e);
    }
};

// 根据 RGB 计算色彩明度
function isLightColor(hex) {
    let c = hex.replace("#", "");
    if (c.length === 3) c = c.split("").map(x => x + x).join("");
    const r = parseInt(c.substr(0, 2), 16) || 0;
    const g = parseInt(c.substr(2, 2), 16) || 0;
    const b = parseInt(c.substr(4, 2), 16) || 0;
    // 工业灰度标准感知亮度公式
    const yiq = (r * 299 + g * 587 + b * 114) / 1000;
    return yiq >= 128;
}

// 网格开关快捷键
window.addEventListener('keydown', (e) => {
    const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
    if (activeTag === "input" || activeTag === "textarea") return;

    // Alt+ G (Grid) 切换网格
    if (e.altKey && (e.key === 'g' || e.key === 'G')) {
        e.preventDefault();
        const state = window.toggleCanvasGrid();
        postToHost({ type: "statusNotice", message: state ? "已显示参考网格" : "已隐藏参考网格" });
    }
});

// 依据原理图数据生成 2D 机柜布局

// 原理图符号类型 → 2D 物理器件库(Graph_*) 映射表
//   说明：原实现里引用的 SYMBOL_DEFS.Physical_* 在符号库中根本不存在，
//   导致 def.attrs 抛异常、整个布局生成中断；这里改用真实存在的 Graph_* 物理库。
//   rail: 1 = 上导轨(电源/保护)  2 = 中导轨(控制)  3 = 下导轨(端子/接地)
//   device: 面板操作器件（按钮/指示灯/选择开关），单独排一行

const PANEL_DEVICE_MAP = {
    Breaker_1P: { def: "Graph_Breaker_1P", rail: 1 },
    Breaker_2P: { def: "Graph_Breaker_2P", rail: 1 },
    Breaker_3P: { def: "Graph_Breaker_3P", rail: 1 },
    Breaker_4P: { def: "Graph_Breaker_4P", rail: 1 },
    Switch_QS_3P: { def: "Graph_Switch_QS", rail: 1 },
    Switch_QS: { def: "Graph_Switch_QS", rail: 1 },
    Disconnect_Switch: { def: "Graph_Switch_QS", rail: 1 },
    Fuse_1P: { def: "Graph_Fuse_1P", rail: 1 },
    Fuse_3P: { def: "Graph_Fuse_3P", rail: 1 },
    Fuse: { def: "Graph_Fuse_3P", rail: 1 },
    Surge_Arrester: { def: "Graph_Fuse_Terminal", rail: 1 },
    PowerSupply_24V: { def: "Graph_PowerSupply_PM207", rail: 1 },
    PowerSupply: { def: "Graph_PowerSupply_PM207", rail: 1 },

    KM_Contactor_Main: { def: "Graph_KM_Contactor", rail: 2 },
    KM_Contactor: { def: "Graph_KM_Contactor", rail: 2 },
    Contactor: { def: "Graph_KM_Contactor", rail: 2 },
    FR_ThermalRelay: { def: "Graph_FR_ThermalRelay", rail: 2 },
    ThermalRelay: { def: "Graph_FR_ThermalRelay", rail: 2 },
    Relay_Coil: { def: "Graph_Relay_Base", rail: 2 },
    KA_Relay_Coil: { def: "Graph_Relay_Base", rail: 2 },
    KT_Coil_OnDelay: { def: "Graph_TimeRelay", rail: 2 },
    KT_Coil_OffDelay: { def: "Graph_TimeRelay", rail: 2 },
    TimeRelay: { def: "Graph_TimeRelay", rail: 2 },
    PLC: { def: "Graph_PLC_ST40", rail: 2 },
    PLC_ST40: { def: "Graph_PLC_ST40", rail: 2 },

    Terminal: { def: "Graph_Terminal", rail: 3, strip: true },
    Ground_General: { def: "Graph_Ground_Busbar", rail: 3 },
    Ground_PE: { def: "Graph_Ground_Busbar", rail: 3 },
    Ground_Chassis: { def: "Graph_Ground_Busbar", rail: 3 },

    Button_NO: { def: "Graph_Button_NO", device: true },
    Button_NC: { def: "Graph_Button_NC", device: true },
    Button_EStop: { def: "Graph_Button_EStop", device: true },
    Switch_Selector: { def: "Graph_Switch_Selector", device: true },
    PilotLight_Red: { def: "Graph_PilotLight_Red", device: true },
    PilotLight_Green: { def: "Graph_PilotLight_Green", device: true },
    PilotLight_Yellow: { def: "Graph_PilotLight_Yellow", device: true },
    Socket: { def: "Graph_Socket", device: true },
};

// 面板器件行（按钮 / 指示灯 / 选择开关）基准 Y
const PANEL_DEVICE_ROW_Y = 545;

// ★ 暴露到 window，供 getPanelDeviceMapping()（1.graph.js）作为"清单没声明时"的兜底查表
window.PANEL_DEVICE_MAP = PANEL_DEVICE_MAP;

window.generate2DPanelLayoutFromSchematic = function (schematicJsonStr) {
    let schematicData;
    try {
        schematicData = typeof schematicJsonStr === "string" ? JSON.parse(schematicJsonStr) : schematicJsonStr;
    } catch (e) {
        console.error("解析原理图数据失败:", e);
        return;
    }
    if (!schematicData) return;

    // 确保物理器件库(Graph_*)也已带上 symbolType
    if (typeof window.stampSymbolTypes === "function") window.stampSymbolTypes();

    // 清理画布
    graph.clearCells();
    window.zIndexState = {};

    const PLATE_X = 50, PLATE_Y = 50;
    const PLATE_W = SYMBOL_DEFS.Panel_Backplate.width;    // 800
    const PLATE_H = SYMBOL_DEFS.Panel_Backplate.height;   // 600
    const RAIL_W = SYMBOL_DEFS.Panel_DinRail.width;       // 700
    const RAIL_H = SYMBOL_DEFS.Panel_DinRail.height;      // 35
    const RAIL_X = PLATE_X + 50;
    const RAIL_Y = { 1: 165, 2: 350, 3: 470 };
    const BG_Z = window.CAD_LAYERS.BACKGROUND;
    const COMP_Z = window.CAD_LAYERS.COMPONENTS;

    // ---- 1. 机柜底板（背景层，永远沉底且不拦截鼠标）----
    const backplate = graph.addNode({
        shape: "electrical-symbol",
        x: PLATE_X,
        y: PLATE_Y,
        width: PLATE_W,
        height: PLATE_H,
        zIndex: BG_Z,
        data: { symbolType: "Panel_Backplate", isBackgroundLayer: true, isLocked: true },
        attrs: SYMBOL_DEFS.Panel_Backplate.attrs(SYMBOL_DEFS.Panel_Backplate.color),
        markup: SYMBOL_DEFS.Panel_Backplate.markup,
    });
    backplate.prop("movable", false);

    // ---- 2. 三条标准 35mm DIN 导轨 + 底部线槽 ----
    const addBackgroundPanel = (def, x, y, w, h, typeName) => {
        const n = graph.addNode({
            shape: "electrical-symbol",
            x, y, width: w, height: h,
            zIndex: BG_Z + 1,
            data: { symbolType: typeName, isBackgroundLayer: true, isLocked: true },
            attrs: def.attrs(def.color),
            markup: def.markup,
        });
        n.prop("movable", false);
        return n;
    };

    [1, 2, 3].forEach((idx) => {
        addBackgroundPanel(SYMBOL_DEFS.Panel_DinRail, RAIL_X, RAIL_Y[idx], RAIL_W, RAIL_H, "Panel_DinRail");
    });
    // 上下两条走线槽，让装配图更接近真实机柜
    addBackgroundPanel(SYMBOL_DEFS.Panel_CableDuct, RAIL_X, 105, RAIL_W, SYMBOL_DEFS.Panel_CableDuct.height, "Panel_CableDuct");
    addBackgroundPanel(SYMBOL_DEFS.Panel_CableDuct, RAIL_X, 590, RAIL_W, SYMBOL_DEFS.Panel_CableDuct.height, "Panel_CableDuct");

    // ---- 3. 分类原理图元件 ----
    const cells = schematicData.cells || schematicData.nodes || [];

    // 每条轨道的排布游标：{ x, rowOffset }
    const cursor = {
        1: { x: RAIL_X + 25, row: 0 },
        2: { x: RAIL_X + 25, row: 0 },
        3: { x: RAIL_X + 25, row: 0 },
        device: { x: RAIL_X + 25 },
    };
    const GAP = 8;
    const ROW_STEP = 100;

    const placePhysical = (def, defName, label, spec, railIndex) => {
        if (!def || typeof def.attrs !== "function") return;
        const cur = cursor[railIndex];
        if (!cur) return;

        // 超出底板右边界 → 换行
        if (cur.x + def.width > PLATE_X + PLATE_W - 20) {
            cur.x = RAIL_X + 25;
            cur.row = (cur.row || 0) + 1;
        }

        const baseY = (railIndex === "device")
            ? PANEL_DEVICE_ROW_Y
            : (RAIL_Y[railIndex] + RAIL_H / 2 - def.height / 2 + (cur.row || 0) * ROW_STEP);

        let attrs;
        try {
            attrs = def.attrs(def.color);
        } catch (e) {
            attrs = {};
        }
        if (attrs.label) attrs.label.text = label || attrs.label.text || "";
        if (spec && attrs.spec) attrs.spec.text = spec;

        graph.addNode({
            shape: "electrical-symbol",
            x: cur.x,
            y: Math.round(baseY),
            width: def.width,
            height: def.height,
            zIndex: COMP_Z,
            data: { symbolType: defName, schematicLabel: label || "", physical: true },
            attrs: attrs,
            markup: def.markup,
        });

        cur.x += def.width + GAP;
    };

    let placed = 0;
    let terminalCount = 0;

    cells.forEach((c) => {
        if (!c || (c.shape && c.shape !== "electrical-symbol")) return;
        const symbolType = (c.data && c.data.symbolType) || c.type;
        const label = (c.data && c.data.label) || (c.attrs && c.attrs.label && c.attrs.label.text) || c.label || "";
        const spec = (c.attrs && c.attrs.spec && c.attrs.spec.text) || "";

        if (!symbolType) return;

        // ★ 映射表查询：宿主符号库清单（JSON）优先，内置硬编码表兜底
        //   —— 这样"导入 JSON 新增元件 + 声明 panelDevice"就能自动进 2D 机柜布局图
        const map = window.getPanelDeviceMapping(symbolType);
        if (!map) return;   // 无物理对应物的元件（电机/导线/标注等）跳过

        const def = SYMBOL_DEFS[map.def];
        if (!def) return;

        if (map.strip) {
            // 接线端子：合并为一根端子排，而不是逐个摆放（避免几百个 6px 薄片）
            terminalCount += 1;
            return;
        }

        placePhysical(def, map.def, label, spec, map.device ? "device" : map.rail);
        placed += 1;
    });

    // ---- 4. 端子排（如有接线端子）----
    if (terminalCount > 0) {
        const termDef = SYMBOL_DEFS.Graph_Terminal;
        if (termDef) {
            const count = Math.min(60, Math.max(4, terminalCount));
            const w = termDef.width || 6.2;
            const h = termDef.height || 42.5;
            const startX = RAIL_X + 25;
            const y = RAIL_Y[3] + RAIL_H / 2 - h / 2;
            for (let i = 0; i < count; i += 1) {
                const attrs = typeof termDef.attrs === "function" ? termDef.attrs(termDef.color) : {};
                if (attrs.label) attrs.label.text = `XT:${i + 1}`;
                graph.addNode({
                    shape: "electrical-symbol",
                    x: startX + i * (w + 1),
                    y: Math.round(y),
                    width: w,
                    height: h,
                    zIndex: COMP_Z,
                    data: { symbolType: "Graph_Terminal", physical: true, terminalIndex: i + 1 },
                    attrs: attrs,
                    markup: termDef.markup,
                });
            }
        }
    }

    // ---- 5. 自适应居中缩放 ----
    try {
        window.zoomToFitAndSync({ padding: 40, maxScale: 1.2 });
    } catch (e) { }

    postToHost({
        type: "statusNotice",
        message: `2D 机柜装配布局已生成：共映射 ${placed} 个物理器件${terminalCount ? `、${Math.min(60, Math.max(4, terminalCount))} 联端子排` : ""}`,
    });
    console.log("[2D机柜布局] 物理装配图已依据原理图全量生成！");
};

// 撤销
window.canvasUndo = function() {
    const history = graph.getPlugin('history');
    if (history && history.canUndo()) {
        history.undo();

        // 撤销后重新计算 T 节点汇合打点
        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }

        postToHost({ type: "statusNotice", message: "已撤销上一步操作 (Undo)" });
        return true;
    } else {
        postToHost({ type: "statusNotice", message: "已到达最开始状态，无法继续撤销" });
        return false;
    }
};

// 重做
window.canvasRedo = function() {
    const history = graph.getPlugin('history');
    if (history && history.canRedo()) {
        history.redo();

        if (typeof scheduleJunctionUpdate === 'function') {
            scheduleJunctionUpdate();
        }

        postToHost({ type: "statusNotice", message: "已恢复操作 (Redo)" });
        return true;
    } else {
        postToHost({ type: "statusNotice", message: "已是最新状态，无法重做" });
        return false;
    }
};

// 全局键盘快捷键捕获：Ctrl+Z (撤销) 与 Ctrl+Y / Ctrl+Shift+Z (重做)
window.addEventListener('keydown', (e) => {
    // 焦点在文本输入框/文本域打字时，放行浏览器自带文字撤销，不触发图纸撤销
    const activeTag = document.activeElement ? document.activeElement.tagName.toLowerCase() : "";
    if (activeTag === "input" || activeTag === "textarea") return;

    // 撤销：Ctrl + Z (且没有按 Shift)
    if (e.ctrlKey && (e.key === 'z' || e.key === 'Z') && !e.shiftKey) {
        e.preventDefault();
        window.canvasUndo();
        return;
    }

    // 重做：Ctrl + Y 或 Ctrl + Shift + Z
    if ((e.ctrlKey && (e.key === 'y' || e.key === 'Y')) ||
        (e.ctrlKey && e.shiftKey && (e.key === 'z' || e.key === 'Z'))) {
        e.preventDefault();
        window.canvasRedo();
        return;
    }

    // 导线标签拖动开关：Ctrl + L
    if (e.ctrlKey && (e.key === 'l' || e.key === 'L')) {
        e.preventDefault();
        window.toggleWireLabelDraggable();
        return;
    }

    // 保存：Ctrl + S → 请求宿主(WPF)保存当前图纸
    if (e.ctrlKey && !e.shiftKey && !e.altKey && (e.key === 's' || e.key === 'S')) {
        e.preventDefault();
        if (typeof postToHost === "function") postToHost({ type: "requestSave" });
        return;
    }

    // 打开：Ctrl + O → 请求宿主弹出打开图纸对话框
    if (e.ctrlKey && !e.shiftKey && !e.altKey && (e.key === 'o' || e.key === 'O')) {
        e.preventDefault();
        if (typeof postToHost === "function") postToHost({ type: "requestOpen" });
        return;
    }

    // 新建：Ctrl + N → 请求宿主新建图纸标签页
    if (e.ctrlKey && !e.shiftKey && !e.altKey && (e.key === 'n' || e.key === 'N')) {
        e.preventDefault();
        if (typeof postToHost === "function") postToHost({ type: "requestNew" });
        return;
    }

    // 全选：Ctrl + A → 选中画布全部图元（遵循框选过滤：图框/板件除外）
    if (e.ctrlKey && !e.shiftKey && !e.altKey && (e.key === 'a' || e.key === 'A')) {
        e.preventDefault();
        window.selectAllCanvasCells();
        return;
    }
});

// 全选画布图元（Ctrl+A）：与框选共享同一套过滤规则（图框 / 板件不可选）
window.selectAllCanvasCells = function () {
    try {
        const selection = graph.getPlugin("selection");
        if (!selection || typeof selection.select !== "function") return;
        const cells = graph.getCells().filter(c => {
            if (c.isNode()) {
                if (c.data?.isFrame) return false;
                if (typeof window.isBackgroundSymbol === "function" && window.isBackgroundSymbol(c)) return false;
                return true;
            }
            return c.isEdge();
        });
        if (typeof selection.clean === "function") selection.clean();
        if (cells.length) selection.select(cells);
        if (typeof postToHost === "function") {
            postToHost({ type: "statusNotice", message: `已全选 ${cells.length} 个图元` });
        }
    } catch (err) { /* 选择插件异常时静默失败 */ }
};


// 导线标签（线号）拖动开关
//   X6 只在 graph.options.interacting.edgeLabelMovable 为 true 时，
//   才允许 startLabelDragging —— 之前的写法把它放在了 Graph 配置最外层，
//   从未生效，所以"导线标签无法拖动"。这里提供运行时开关 + Ctrl+L 快捷键。

window._wireLabelDraggable = true;

window.setWireLabelDraggable = function (enabled) {
    const on = !!enabled;
    try {
        graph.options = graph.options || {};
        graph.options.interacting = graph.options.interacting || {};
        graph.options.interacting.edgeLabelMovable = on;
        if (graph.options.interacting.edgeLabelMovable !== on) {
            // 兜底：某些版本把 interacting 挂成 getter
            graph.options.interacting["edgeLabelMovable"] = on;
        }
    } catch (e) { }
    window._wireLabelDraggable = on;

    // 视觉提示：关闭时线号光标改为默认，避免"看起来能拖其实不能"
    try {
        graph.getEdges().forEach(edge => {
            const view = graph.findViewByCell(edge);
            if (!view) return;
            const labels = view.container.querySelectorAll('.x6-cell-label, .x6-edge-label');
            labels.forEach(el => {
                el.style.cursor = on ? 'move' : 'default';
                el.style.pointerEvents = on ? 'auto' : 'none';
            });
        });
    } catch (e) { }

    postToHost({
        type: "wireLabelDragChanged",
        enabled: on,
        message: on ? "导线标签拖动已开启（可直接拖动线号）" : "导线标签拖动已关闭",
    });
    return on;
};

window.toggleWireLabelDraggable = function () {
    return window.setWireLabelDraggable(!window._wireLabelDraggable);
};

window.isWireLabelDraggable = function () {
    return !!window._wireLabelDraggable;
};
// ═══════════════════════════════════════════════════════════════════
// ★ 状态栏坐标回传：鼠标在画布上的逻辑坐标 + 悬停节点坐标
//   （100ms 节流，宿主状态栏右侧显示）
// ═══════════════════════════════════════════════════════════════════
(function initPointerStatus() {
    if (window.__pointerStatusInit) return;
    window.__pointerStatusInit = true;

    const container = document.getElementById("container");
    if (!container) return;

    let lastSent = 0;
    container.addEventListener("mousemove", (e) => {
        const now = Date.now();
        if (now - lastSent < 100) return;
        lastSent = now;
        if (typeof postToHost !== "function" || typeof graph === "undefined") return;

        try {
            const p = graph.clientToLocal(e.clientX, e.clientY);
            const payload = {
                type: "canvasPointer",
                x: Math.round(p.x),
                y: Math.round(p.y),
            };

            // 悬停节点（图框/底件不报，避免噪音）
            const views = graph.findViewsFromPoint(p) || [];
            for (const v of views) {
                const cell = v && v.cell;
                if (!cell || !cell.isNode || !cell.isNode()) continue;
                const d = (cell.getData && cell.getData()) || {};
                if (d.isFrame || window.isBackgroundSymbol(cell)) continue;
                const pos = cell.getPosition();
                const size = cell.getSize();
                payload.node = {
                    label: d.label || d.symbolType || cell.shape || "",
                    x: Math.round(pos.x),
                    y: Math.round(pos.y),
                    w: Math.round(size.width),
                    h: Math.round(size.height),
                };
                break; // findViewsFromPoint 返回按 zIndex 降序，取最上层即可
            }

            postToHost(payload);
        } catch (err) { /* 坐标回传失败不影响画布 */ }
    }, { passive: true });
})();






// 核心算法：输入画布 X 坐标，返回所处 EPLAN 列路径号 (0 ~ 9)

window.getEplanPathNumber = function (xCoord) {
    const startX = 35;
    const totalW = 995;
    const colW = 99.5;

    if (xCoord < startX) return 0;
    if (xCoord > startX + totalW) return 9;

    const colIndex = Math.floor((xCoord - startX) / colW);
    return Math.max(0, Math.min(9, colIndex));
};

// 根据节点自动获取 EPLAN 坐标代号，例如第 1 页第 3 列 -> "/1.3"
window.getComponentCrossRef = function (cell, pageNum = 1) {
    if (!cell) return "/1.0";
    const pos = cell.getPosition();
    const pathNo = window.getEplanPathNumber(pos.x);
    return `/${pageNum}.${pathNo}`;
};

// ★ 元件悬浮提示（用户需求：鼠标在元件上悬浮时显示元件符号名称）
//   名称优先级：符号库清单里的名称 > 元件位号 / 属性名 > symbolType 兜底。
//   只对真正的电气符号生效（图框 / 板件 / 几何图元 / 注释预览不出提示）。

(function initSymbolHoverTip() {
    const CSS = [
        "position:fixed", "z-index:99999", "pointer-events:none",
        "background:#111827", "color:#E2E8F0", "border:1px solid #334155",
        "border-radius:4px", "padding:3px 8px", "font:12px/1.5 'Segoe UI',Arial,sans-serif",
        "white-space:nowrap", "box-shadow:0 2px 8px rgba(0,0,0,.45)", "display:none",
    ].join(";");

    function ensureTip() {
        let tip = document.getElementById("x6-symbol-tip");
        if (!tip) {
            tip = document.createElement("div");
            tip.id = "x6-symbol-tip";
            tip.style.cssText = CSS;
            document.body.appendChild(tip);
        }
        return tip;
    }
    function hideTip() {
        const tip = document.getElementById("x6-symbol-tip");
        if (tip) tip.style.display = "none";
    }
    function displayNameOf(node) {
        if (!node || typeof node.getData !== "function") return "";
        const d = node.getData() || {};
        if (!d.symbolType) return "";                       // 图框 / 几何图元等
        if (d.isFrame || d.__ghost || d.isEplanAnnotation) return "";
        // 名称优先级：符号库清单 > 内置 NAME_MAP/GRAPH_NAME_MAP 兜底 > 位号 > symbolType
        const meta = (window.SYMBOL_LIBRARY_STATE && window.SYMBOL_LIBRARY_STATE.symbolMeta) || {};
        const fb = window.__symbolNameFallback || {};
        const name = (meta[d.symbolType] && meta[d.symbolType].name)
            || (fb[d.symbolType] && fb[d.symbolType].name)
            || "";
        const label = d.label || (d.attributes && (d.attributes["名称"] || d.attributes["显示设备标识符"])) || "";
        // ★ 名称与位号相同（如清单缺失且位号被当名称）时不重复拼接
        const parts = [...new Set([name, label].filter(Boolean))];
        return parts.join("  ") || d.symbolType;
    }
    // ★ 暴露给探针 / 契约测试：直接验证"取符号名"逻辑（不依赖 X6 mouseenter 模拟的脆弱性）
    window.getSymbolHoverName = displayNameOf;
    function moveTip(e) {
        const tip = document.getElementById("x6-symbol-tip");
        if (!tip || tip.style.display === "none") return;
        const x = Math.min(e.clientX + 14, window.innerWidth - 180);
        const y = Math.min(e.clientY + 16, window.innerHeight - 40);
        tip.style.left = x + "px";
        tip.style.top = y + "px";
    }

    // ★ 双保险：
    //   (1) X6 的 node:mouseenter —— 本版 X6 的 mouseenter 是原生非冒泡事件，
    //       委托条件苛刻（relatedTarget 必须在别的 cell 上），实测经常不触发；
    //   (2) 容器级原生 mousemove 委托（主通道）—— 与十字光标同款链路，鼠标
    //       每次移动都会冒泡到 graph.container，e.target.closest(".x6-cell")
    //       找到元件 → findViewByElem 拿 view → 显示/隐藏 tip。稳定可靠。
    let hoverCell = null;
    function showTipFor(cell) {
        const text = displayNameOf(cell);
        if (!text) { hideTip(); return; }
        const tip = ensureTip();
        tip.textContent = text;
        tip.style.display = "block";
    }
    if (graph.container) {
        graph.container.addEventListener("mousemove", (e) => {
            const el = (e.target && e.target.closest) ? e.target.closest(".x6-cell") : null;
            const view = el ? graph.findViewByElem(el) : null;
            const cell = (view && view.cell) || null;
            if (cell !== hoverCell) {
                hoverCell = cell;
                if (cell) showTipFor(cell); else hideTip();
            }
            if (cell) moveTip(e);
        }, true);   // 捕获阶段：不受任何 stopPropagation 影响
        graph.container.addEventListener("mouseleave", hideTip);
    }
    graph.on("node:mouseenter", ({ e, cell }) => {           // 兜底通道（能用则更快显示）
        if (cell !== hoverCell) {
            hoverCell = cell || null;
            showTipFor(cell);
        }
        if (e) moveTip(e);
    });
    graph.on("node:mouseleave", () => { hoverCell = null; hideTip(); });
    graph.on("node:removed", hideTip);
    graph.on("blank:mousedown", hideTip);
})();


// 连接分线器（T 型）方向旋转控制器
//   ★ 三个引出臂：水平通臂 armH + 垂直分臂 armV + 中心圆点；
//     方向循环 bottom → left → top → right（分臂朝下/左/上/右）。
//   ★ 端口 1/2 是通臂两端、端口 3 是分臂末端，随方向整体迁移。
//   ★ 必须用 mergeCellData 增量合并：旧写法 cell.setData({direction}) 会整块替换
//     data（symbolType / label / attributes / 缩放基准全部丢失 → 元件"失去身份"）。
window.rotateSplitterT = function (cell) {
    if (!cell || cell.data?.symbolType !== "Line_Splitter_T") return;

    const dirs = ["bottom", "left", "top", "right"];
    const curDir = cell.data?.direction || "bottom";
    const nextDir = dirs[(dirs.indexOf(curDir) + 1) % dirs.length];

    // 分臂指向与三端口坐标（中心恒为 10,10，本体 20×20）
    const TABLE = {
        bottom: { armH: { x1: 0, y1: 10, x2: 20, y2: 10 }, armV: { x1: 10, y1: 10, x2: 10, y2: 20 }, ports: [{ id: "1", x: 0, y: 10 }, { id: "2", x: 20, y: 10 }, { id: "3", x: 10, y: 20 }] },
        left: { armH: { x1: 0, y1: 10, x2: 10, y2: 10 }, armV: { x1: 10, y1: 0, x2: 10, y2: 20 }, ports: [{ id: "1", x: 10, y: 20 }, { id: "2", x: 10, y: 0 }, { id: "3", x: 0, y: 10 }] },
        top: { armH: { x1: 0, y1: 10, x2: 20, y2: 10 }, armV: { x1: 10, y1: 0, x2: 10, y2: 10 }, ports: [{ id: "1", x: 0, y: 10 }, { id: "2", x: 20, y: 10 }, { id: "3", x: 10, y: 0 }] },
        right: { armH: { x1: 10, y1: 10, x2: 20, y2: 10 }, armV: { x1: 10, y1: 0, x2: 10, y2: 20 }, ports: [{ id: "1", x: 10, y: 0 }, { id: "2", x: 10, y: 20 }, { id: "3", x: 20, y: 10 }] },
    };
    const cfg = TABLE[nextDir];

    window.mergeCellData(cell, { direction: nextDir });

    // 1. 切换两条引出臂
    cell.setAttrByPath("armH", cfg.armH);
    cell.setAttrByPath("armV", cfg.armV);

    // 2. 三端口坐标随方向迁移
    cfg.ports.forEach(p => cell.portProp(p.id, "args", { x: p.x, y: p.y }));

    // 3. 重基准化（端口基准换成新方向自然坐标，用户缩放保留）
    window.rebaseDirectionGeometry(cell, { width: 20, height: 20 }, cfg.ports);

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }
};

// 连接分线器（十字）方向旋转控制器
//   ★ 十字 4 向全通，几何对 90° 旋转呈对称（臂线始终是贯穿十字），
//     因此旋转只推进 direction 状态（供属性面板/生成器读取），几何保持不变。
window.rotateSplitterCross = function (cell) {
    if (!cell || cell.data?.symbolType !== "Line_Splitter_Cross") return;

    const dirs = ["bottom", "left", "top", "right"];
    const curDir = cell.data?.direction || "bottom";
    const nextDir = dirs[(dirs.indexOf(curDir) + 1) % dirs.length];

    // 同样必须增量合并，不能用 setData 整块替换
    window.mergeCellData(cell, { direction: nextDir });

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }
};

// 跳线（Jumper_Marker_Arrow）方向旋转控制器
//   ★ 10×10：竖线 stem + 半框箭头 arrowHead，4 个端口位于四条边中点（旋转对称）。
//     方向循环：bottom(↓) → right(→) → top(↑) → left(←)（顺时针）。
window.rotateJumperMarker = function (cell) {
    if (!cell || cell.data?.symbolType !== "Jumper_Marker_Arrow") return;

    const dirs = ["bottom", "right", "top", "left"];
    const curDir = cell.data?.direction || "bottom";
    const nextDir = dirs[(dirs.indexOf(curDir) + 1) % dirs.length];

    const TABLE = {
        bottom: { stem: { x1: 5, y1: 0, x2: 5, y2: 10 }, arrowD: "M 0 5 L 5 10 L 10 5" },
        right: { stem: { x1: 0, y1: 5, x2: 10, y2: 5 }, arrowD: "M 5 0 L 10 5 L 5 10" },
        top: { stem: { x1: 5, y1: 0, x2: 5, y2: 10 }, arrowD: "M 0 5 L 5 0 L 10 5" },
        left: { stem: { x1: 0, y1: 5, x2: 10, y2: 5 }, arrowD: "M 5 0 L 0 5 L 5 10" },
    };
    const cfg = TABLE[nextDir];

    window.mergeCellData(cell, { direction: nextDir });
    cell.setAttrByPath("stem", cfg.stem);
    cell.setAttrByPath("arrowHead/d", cfg.arrowD);

    // 端口在四条边中点，与方向无关，无需迁移；仅刷新结点
    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }
};

// 十字接头（Diagonal_Cross_Joint）方向旋转控制器
//   ★ 10×10 折线（0,5 → 5,10 → 5,0 → 10,5），4 个边中点端口（旋转对称）。
//     4 个朝向对应折线的 0°/90°/180°/270° 旋转。
window.rotateDiagonalCrossJoint = function (cell) {
    if (!cell || cell.data?.symbolType !== "Diagonal_Cross_Joint") return;

    const dirs = ["bottom", "right", "top", "left"];
    const curDir = cell.data?.direction || "bottom";
    const nextDir = dirs[(dirs.indexOf(curDir) + 1) % dirs.length];

    const TABLE = {
        bottom: "M 0 5 L 5 10 L 5 0 L 10 5",
        right: "M 5 0 L 10 5 L 0 5 L 5 10",
        top: "M 10 5 L 5 0 L 5 10 L 0 5",
        left: "M 5 10 L 0 5 L 10 5 L 5 0",
    };

    window.mergeCellData(cell, { direction: nextDir });
    cell.setAttrByPath("lightningLine/d", TABLE[nextDir]);

    if (typeof scheduleJunctionUpdate === 'function') {
        scheduleJunctionUpdate();
    }
};


// ══════════════════════════════════════════════════════════════════════
// 【热更新】整页重载前端（改完 wwwroot 下的 js/css 后调用，不用重启 TestStudio）
//
//  为什么需要它：WebView2 用 SetVirtualHostNameToFolderMapping 把 wwwroot 映射成
//  https://electrical.studio/，这些资源会进 Chromium 的 HTTP 缓存 —— 直接改磁盘上的
//  文件后按 F5（常规刷新）很可能拿到的还是旧缓存。Ctrl+Shift+R 硬刷新能解决绝大多数
//  情况；本函数是"必中"的后手：给 URL 挂一个时间戳参数，缓存键必变，浏览器只能重新读盘。
//
//  怎么用（任选一）：
//    · 画布页面按 Ctrl+Shift+R（硬刷新，首选，无需任何工具）；
//    · F12 打开 DevTools → Console 执行 hardReloadFrontend()；
//    · 宿主 C# 侧调用 _webView.ExecuteScriptAsync("hardReloadFrontend()")。
//
//  重载后图纸不会丢：宿主的 NavigationCompleted 处理器会检测到页面重建，
//  自动把当前 Tab 的 JsonContent 重推一遍（见 ElectricalDesignViewModel.cs
//  SetCanvasHost 里的"页面被整页重载后画布已空 → 重推当前图纸"分支），
//  并抑制一次「已修改」标记。前端 window 上的临时状态（选择集/手柄）会重置，
//  这正是一次干净的重新开始。
// ══════════════════════════════════════════════════════════════════════
window.hardReloadFrontend = function () {
    try {
        var url = new URL(window.location.href);
        url.searchParams.set("_ts", String(Date.now()));
        window.location.href = url.toString();
    } catch (e) {
        // URL 构造失败（极端环境）时退回字符串拼接，同样保证参数变化
        var sep = window.location.href.indexOf("?") >= 0 ? "&" : "?";
        window.location.href = window.location.href + sep + "_ts=" + Date.now();
    }
};

// ══════════════════════════════════════════════════════════════════════
// 【接缝·命令面收敛】单入口批量通道（2026-11-13 第二期）
//
//  背景：宿主侧同一件业务动作往往要连续下发 8~10 条细粒度命令
//  （属性对话框「应用」= label + structure + functionText + portNames +
//    displayProps + rotation + symbolVariant + attributes + terminal + parts），
//  每一条都是一次 ExecuteScriptAsync 往返（JS eval + IPC + 各自重绘），
//  而且是 await 串行 ⇒ 用户点一下「应用」要等十次往返。
//
//  收敛方式：**不复制任何 setter 逻辑**，只把它们组合进一次往返里，
//  顺序与原宿主代码逐条一致 ⇒ 副作用顺序不变，行为等价。
//  ⇒ 往后的新增/修改只需扩这里和 patch 的字段，不必再加一条 window.* 命令。
//
//  入参口径（与宿主 CanvasPatch 一一对应，全部可选）：
//    {
//      label: "QF0",
//      structure: { higher, location, docType },
//      functionText: "…",
//      portNames: [{ id, name }] | "1¶2¶3",
//      displayProps: { label: {x,y,fontSize,color}, spec: {x,y,fontSize,color} },
//      rotation: 90,
//      symbolVariant: "变量 B",
//      attributes: { "额定电流": "16A" },        // 真对象，内部再 stringify
//      terminal: { strip, number, func, part, potential },
//      parts: [{ partNumber, orderNumber, … }]
//    }
//
//  返回：true = 全部成功；false = 至少一步失败（细节见 console.warn，宿主记 debug 日志）。
// ══════════════════════════════════════════════════════════════════════
window.applyCellPatch = function (cellId, patch) {
    if (!graph || !cellId) return false;
    var cell = graph.getCellById(cellId);
    if (!cell) return false;

    var p = patch;
    if (typeof p === "string") {
        try { p = JSON.parse(p); } catch (e) { return false; }
    }
    if (!p || typeof p !== "object") return false;

    var failed = [];
    var call = function (name, args) {
        try {
            var fn = window[name];
            if (typeof fn !== "function") { failed.push(name + ":未定义"); return; }
            fn.apply(window, args);
        } catch (e) {
            failed.push(name + ":" + ((e && e.message) || String(e)));
        }
    };
    var jsonOf = function (v) { return (typeof v === "string") ? v : JSON.stringify(v); };

    // ① 位号
    if (p.label !== undefined) call("updateCellLabel", [cellId, p.label]);
    // ② 结构三元组（=高层 +位置 &文档类型）
    if (p.structure) {
        call("updateCellStructure", [cellId,
            p.structure.higher == null ? "" : p.structure.higher,
            p.structure.location == null ? "" : p.structure.location,
            p.structure.docType == null ? "" : p.structure.docType]);
    }
    // ③ 功能文本
    if (p.functionText !== undefined) call("updateCellFunctionText", [cellId, p.functionText]);
    // ④ 连接点代号 → 端口标签（真源 = port.attrs.text.text）
    if (p.portNames && p.portNames.length !== 0) call("updateCellPortNames", [cellId, jsonOf(p.portNames)]);
    // ⑤ 显示排版（位号 / 规格 的 X·Y·字号·颜色）
    if (p.displayProps) {
        call("updateCellDisplayProps", [cellId,
            JSON.stringify(p.displayProps.label || {}),
            JSON.stringify(p.displayProps.spec || {})]);
    }
    // ⑥ 旋转角
    if (p.rotation !== undefined && p.rotation !== null) call("setCellRotation", [cellId, p.rotation]);
    // ⑦ 符号变量（空串 = 用户没动过 → 跳过，与宿主原判断一致）
    if (p.symbolVariant) call("applySymbolVariant", [cellId, p.symbolVariant]);
    // ⑧ 属性键值表
    if (p.attributes) call("updateCellAttributes", [cellId, JSON.stringify(p.attributes)]);
    // ⑨ 端子四段 + 电位
    if (p.terminal) {
        var t = p.terminal;
        call("updateSingleTerminalProps", [cellId,
            t.strip == null ? "" : t.strip,
            t.number == null ? "" : t.number,
            t.func == null ? "" : t.func,
            t.part == null ? "" : t.part,
            t.potential == null ? "" : t.potential]);
    }
    // ⑩ 部件分配表（BOM）
    if (p.parts) call("updateCellParts", [cellId, JSON.stringify(p.parts)]);

    if (failed.length) {
        try { console.warn("[applyCellPatch] 部分步骤失败:", failed); } catch (e) { }
        return false;
    }
    return true;
};

// ══════════════════════════════════════════════════════════════════════
// 【接缝·命令面收敛】通用批量通道：N 条任意无返回值命令 → 1 次往返。
//
//  用法：window.canvasBatch([{ fn: "setGridSize", args: [5] }, …])
//  · 逐条 try/catch，一条失败不影响后续（与原宿主逐条 await 的容错一致）；
//  · 返回结构化回执（宿主据此记日志），不吞异常也不中断整批；
//  · 需要**读取返回值**的调用不要放进来 —— 批量通道只承担"命令"，
//    查询仍走单条（需拿到结果的调用天然无法批量）。
// ══════════════════════════════════════════════════════════════════════
window.canvasBatch = function (ops) {
    var list = ops;
    if (typeof list === "string") {
        try { list = JSON.parse(list); } catch (e) { return { ok: false, ran: 0, count: 0, failed: ["parse"] }; }
    }
    if (!Array.isArray(list)) return { ok: false, ran: 0, count: 0, failed: ["not-array"] };

    var failed = [], ran = 0;
    list.forEach(function (op) {
        if (!op || !op.fn) { failed.push("(空操作)"); return; }
        try {
            var fn = window[op.fn];
            if (typeof fn !== "function") { failed.push(op.fn + ":未定义"); return; }
            fn.apply(window, op.args || []);
            ran++;
        } catch (e) {
            failed.push(op.fn + ":" + ((e && e.message) || String(e)));
        }
    });
    if (failed.length) { try { console.warn("[canvasBatch] 失败:", failed); } catch (e) { } }
    return { ok: failed.length === 0, ran: ran, count: list.length, failed: failed };
};
