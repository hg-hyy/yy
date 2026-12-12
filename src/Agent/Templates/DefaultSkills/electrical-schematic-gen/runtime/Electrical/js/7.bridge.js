// Electrical - WPF / Host Bridge & Public API
// 1. WebView2/WPF 双向通信
// 2. 图纸保存/加载/导出
// 3. AI 图纸布局与审图结果
// 4. 语义导出、端口拾取、公共更新 API
// 5. SVG/PNG 导出
// 6. PLC 实时通电状态


//  与 WPF 双向通信
function postToHost(payload) {
    if (window.chrome && window.chrome.webview) window.chrome.webview.postMessage(JSON.stringify(payload));
}

// ★ 修改指示器（dirty flag）：画布内容发生任何变化时，节流通知宿主给对应 Tab 打上「*」。
//   · 节流 300ms：拖拽/连续放置时不会刷屏；
//   · window.__suppressDirtyNotify 为真时忽略（加载/还原图纸期间不算改动）；
//   · 宿主收到 {type:"diagramChanged"} 后把当前 Tab 置为已修改，保存时清除。
window.__suppressDirtyNotify = false;
(function installDirtyNotifier() {
    let timer = null;
    function notifyDirty() {
        if (window.__suppressDirtyNotify) return;
        if (timer) return;
        timer = setTimeout(function () {
            timer = null;
            if (window.__suppressDirtyNotify) return;
            postToHost({ type: "diagramChanged" });
        }, 300);
    }
    // 供加载流程 / 其他脚本显式抑制（防止 fromJSON 等内部写入被误判为用户改动）
    window.__markDiagramDirty = notifyDirty;
    window.__beginDirtySuppress = function (ms) {
        window.__suppressDirtyNotify = true;
        if (window.__dirtySuppressTimer) clearTimeout(window.__dirtySuppressTimer);
        window.__dirtySuppressTimer = setTimeout(function () {
            window.__dirtySuppressTimer = null;
            window.__suppressDirtyNotify = false;
        }, ms || 800);
    };
    if (typeof graph !== "undefined" && graph && graph.on) {
        ["cell:added", "cell:removed", "cell:change:*", "node:added", "node:removed", "edge:added", "edge:removed"]
            .forEach(function (evt) {
                try { graph.on(evt, notifyDirty); } catch (e) { /* 该事件在本 X6 版本不存在，忽略 */ }
            });
    }
})();

// ★ 导线样式归一：去除箭头 + 统一线宽 0.5
//   本工程所有业务导线（非尺寸标注）都是「无箭头、0.5 线宽」的工程制图样式，
//   与 createEdge / 自动连线 / 生成电缆 里的默认 attrs 保持一致。
//   但历史图纸、演示工程数据（.elecproj 由 build-demo-project.mjs 生成）里的
//   导线是「裸 JSON」——只有 source/target/data，没有 line 样式，
//   于是走的是 X6 Shape.Edge 的默认 attrs，会带一个 block 箭头（targetMarker），
//   看起来就是"每根导线末端都有个箭头"，且线宽也不是 0.5。
//   这里在加载时统一抹平：只清 marker、压线宽，**不动 stroke 颜色**
//   （电位配色 red/green/yellow/black 必须保留）。
window.normalizeWireStyle = function (edge) {
    if (!edge) return;
    try {
        if (typeof edge.isEdge === "function" && !edge.isEdge()) return;
        const d = (typeof edge.getData === "function") ? edge.getData() : (edge.data || {});
        // 尺寸标注线：自带 block 箭头 + extSource/extTarget，线宽体系独立 → 不碰
        if (d && d.isDimension) return;
        if (edge.shape === "dimension-edge") return;
        // 端子跳线：紫色虚线 + 两端圆形 marker，是"内部金属梳短接"的语义标记 → 不碰
        if (d && d.isTerminalJumper) return;
        // ★ 一律抹平（尺寸标注 / 端子跳线已在上方提前 return）。
        //   X6 的 attr(path, null) 实际把该键置为 undefined —— 渲染时 Object.assign
        //   会用 undefined 覆盖掉 Edge 默认的 targetMarker:'classic'，默认箭头才真正被抑制；
        //   若只是"键缺失"，'classic' 就会生效、箭头重新跑出来（这正是用户看到的现象）。
        //   注意：不能用 edge.attr("line/targetMarker") 做判据 —— 它会解析出默认的
        //   'classic'，永远非空，导致条件恒假、箭头清不掉。
        edge.attr("line/targetMarker", null);
        edge.attr("line/sourceMarker", null);
        const w = Number(edge.attr("line/strokeWidth"));
        if (!isFinite(w) || w !== 0.5) edge.attr("line/strokeWidth", 0.5);
    } catch (e) { /* 单条导线归一失败不影响整体加载 */ }
};

// 【保存/加载】导出为不含 junction-dot / 待放置幽灵的纯业务 JSON 
window.exportDiagram = function () {
    const json = window.exportDiagramSync();
    postToHost({ type: "diagramExported", json: json });
};

// ★ 同步导出：直接 return JSON 字符串，供宿主 ExecuteScriptAsync 一次性拉取。
//   规避「回调 + TaskCompletionSource」在窗口关闭(Unloaded)时来不及/收不到的问题。
window.exportDiagramSync = function () {
    const json = graph.toJSON();
    json.cells = json.cells.filter(c => c.shape !== "junction-dot" && !(c.data && c.data.__ghost));
    return JSON.stringify(json);
};

window.loadDiagram111 = function(jsonString) {
    // ★ 加载/还原图纸期间抑制 dirty 通知（这些内部写入不是用户改动）
    if (window.__beginDirtySuppress) window.__beginDirtySuppress();
    try {
        if (!jsonString) {
            graph.clearCells();
            return;
        }

        const data = typeof jsonString === "string" ? JSON.parse(jsonString) : jsonString;
        graph.fromJSON(data);

        // ★ 核心关键：加载新图纸后，重置撤销历史栈，避免跨图纸撤销！
        const history = graph.getPlugin('history');
        if (history && history.cleanHistory) {
            history.cleanHistory();
        }

        if (typeof scheduleJunctionUpdate === "function") {
            scheduleJunctionUpdate();
        }
    } catch (err) {
        console.error("加载图纸失败:", err);
    }
};





// 核心修复：工业级图纸加载与元数据智能水合引擎 (彻底解决元件隐形看不见Bug)

window.loadDiagram = function(jsonString) {
    if (!graph) return;

    // ★ 2026-10-25（用户第 1 条"按钮默认松开"）：每张图纸加载都复位手动态，
    //   否则上一张图纸按住的 SB 会带到这一张（PLC 输入跟着错）。
    try {
        if (window.__manual) {
            window.__manual.sb1 = false;
            window.__manual.sb2 = false;
            window.__manual.kmOn = false;
            window.__manual.qf = false;
            window.__manual.frTripped = false;
        }
        window.__plcRunning = false;
        // 影子状态随图纸重建（旧图的位不能带到新图）；随后宿主会做一次全量下发
        window.__plcSignalState = {};
        // ★ 2026-10-26：本页若有开关电源/变压器，学习"进线-出线"电位组（跨页电源链闭合用）
        try { window.__learnSupplyGroups && window.__learnSupplyGroups(); } catch (e) { }
    } catch (e) { }

    // ★ 加载/还原图纸期间抑制 dirty 通知（clearCells / fromJSON / 迁移 / 着色 / 适配
    //   这些内部写入都不算用户改动，不能把刚打开的图纸误标成「已修改」）
    if (window.__beginDirtySuppress) window.__beginDirtySuppress();

    try {
        if (!jsonString) {
            graph.clearCells();
            return;
        }

        const data = typeof jsonString === "string" ? JSON.parse(jsonString) : jsonString;
        const cells = data.cells || [];

        //  核心修复：遍历所有节点，自动水合补齐缺失的 markup、attrs 与 ports！
        cells.forEach(cell => {
            // 只处理节点，导线不需要补齐 markup
            if (cell.shape !== 'edge' && cell.shape !== 'dimension-edge') {
                const symbolType = cell.data?.symbolType;

                // 从我们完整的符号库 SYMBOL_DEFS 中查找对应定义
                const def = SYMBOL_DEFS[symbolType];

                if (def) {
                    // 1. 如果节点丢失了 markup，自动补齐真实的 SVG 几何结构！
                    if (!cell.markup || cell.markup.length === 0) {
                        cell.markup = def.markup;
                    }

                    // 2. 补齐缺失的 attrs（自愈旧图纸：老数据存盘时没带 attrs → 元件隐形）
                    //   ★★ 关键：用「def 默认 → 叠加保存值」的**合并**，而不是整份替换。
                    //     旧判据 `!cell.attrs.line1` 对本仓 140+ 个符号几乎恒为真（只有
                    //     Ground_General / Ground_Chassis 的 attrs 里才有 line1）→ 每次加载
                    //     都把保存内容整份丢掉：A3 图框标题栏文字、封面/目录表单、
                    //     元件的 spec 规格统统恢复成 def 默认值
                    //     （复现：改完标题栏 → 保存 → 重开 → 标题变回「三相异步电动机控制原理图」）。
                    //     合并后：老图纸缺的键仍由 def 补全（自愈能力不变），
                    //             新图纸存下来的文字/颜色/自定义布局不会再被抹掉。
                    if (!cell.attrs || Object.keys(cell.attrs).length === 0 || !cell.attrs.line1) {
                        let baseAttrs = {};
                        if (typeof def.attrs === 'function') {
                            baseAttrs = def.attrs(def.color || "#38BDF8");
                        } else if (def.attrs && typeof def.attrs === 'object') {
                            baseAttrs = JSON.parse(JSON.stringify(def.attrs));
                        }

                        // 保存值按 selector 粒度覆盖默认值（浅一层合并对象，非对象直接覆盖）
                        const savedAttrs = (cell.attrs && typeof cell.attrs === "object") ? cell.attrs : null;
                        if (savedAttrs) {
                            Object.keys(savedAttrs).forEach((sel) => {
                                const sv = savedAttrs[sel];
                                const bv = baseAttrs[sel];
                                if (sv && typeof sv === "object" && !Array.isArray(sv)
                                    && bv && typeof bv === "object" && !Array.isArray(bv)) {
                                    baseAttrs[sel] = Object.assign({}, bv, sv);
                                } else {
                                    baseAttrs[sel] = sv;
                                }
                            });
                        }

                        // ★ 安装底板 / 门板：旧图纸把 4 角孔 / 门锁 / 标题写死在绝对坐标，
                        //   新版改为跟随节点尺寸的相对定位（refDx/refDy + 百分比）——两者叠加
                        //   （cx:780 + refDx:-20 → 1560）会让角孔飞出板外。
                        //   ★★ 必须在这里（fromJSON 之前、纯数据阶段）修正：
                        //      若等 view 建好后再改 cell 的 attrs，X6 会把该节点的 <g>
                        //      重新 appendChild 到画布末尾 → 安装底板盖住柜内全部器件。
                        if (typeof window.normalizePanelPlateAttrs === "function") {
                            window.normalizePanelPlateAttrs(baseAttrs, def);
                        }

                        // 保留节点原本保存的 Label 位号与 Spec 规格
                        const labelText = cell.data?.label || cell.attrs?.label?.text;
                        if (labelText && baseAttrs.label) {
                            baseAttrs.label.text = labelText;
                        }

                        cell.attrs = baseAttrs;
                    }

                    // 3. 补齐物理端口定义
                    if (!cell.ports || !cell.ports.items || cell.ports.items.length === 0) {
                        if (typeof buildPortsConfig === 'function') {
                            cell.ports = buildPortsConfig(def, symbolType);
                        }
                    }

                    // 4. 补齐标准尺寸
                    //   ★★ 关键陷阱：X6 的 Node.preprocess 里**顶层 width/height 的优先级高于 size**——
                    //       { size:{width:920,height:540}, width:800 } → 最终尺寸被压成 800×540。
                    //      而本函数跑在 graph.fromJSON 之前，若这里无条件补顶层 width/height，
                    //      就会把调用方**显式声明的 size 整份覆盖掉**。
                    //      （复现：安装板页给底板声明 920×540 → 落图恒为 SYMBOL_DEFS 默认的 800×600，
                    //        连带 R8-3「底板不再贴顶」的版面诉求全部失效。）
                    //      修法：只有「既没有 size 也没有顶层 width/height」时才用 def 默认值补齐。
                    const hasW = (cell.size && cell.size.width) || cell.width;
                    const hasH = (cell.size && cell.size.height) || cell.height;
                    if (!hasW && def.width) cell.width = def.width;
                    if (!hasH && def.height) cell.height = def.height;

                    // 5. ★ 方向类符号：缺省朝向补齐（旧图纸没有 direction 字段时）
                    //   与 createComponentAt 的落图逻辑保持一致，Tab 旋转循环以此为起点。
                    if (def.defaultDirection && cell.data && !cell.data.direction) {
                        cell.data.direction = def.defaultDirection;
                    }
                }
            }
        });

        // 1. 先清空当前画布残留
        graph.clearCells();

        // 2. 加载已经满血水合的完整数据
        // ★ 加载期间冻结自动层级分配，保证用户手工调整过的元件层级被完整还原
        window._suppressLayerAutoAssign = true;
        try {
            graph.fromJSON({ cells: cells });
        } finally {
            window._suppressLayerAutoAssign = false;
        }

        // 2b. ★ 导线样式归一：去除 X6 默认箭头 + 统一线宽 0.5
        //     历史图纸 / 演示工程里的导线是裸 JSON（无 line attrs），会走 X6 默认样式
        //     而带上 block 箭头；这里逐条抹平（保留电位配色 stroke）。
        try {
            graph.getEdges().forEach(function (edge) {
                if (typeof window.normalizeWireStyle === "function") window.normalizeWireStyle(edge);
            });
        } catch (e) {
            console.warn("导线样式归一失败（已跳过）:", e);
        }

        // 3. 清理历史撤销栈，防止污染
        const history = graph.getPlugin('history');
        if (history && history.cleanHistory) {
            history.cleanHistory();
        }

        // 4a. 统一缩放坐标系归位：
        //     旧图纸是"只动外框、不缩放内部图元"的脏状态（scaleModel 缺失），
        //     这里按 symboldef 固有尺寸重新基准化 + 反推缩放，并让端口跟上。
        //     新图纸走的是同一段代码，只是命中后 no-op（幂等）。
        try {
            graph.getNodes().forEach((n) => {
                if (n.data?.isFrame) return;
                // ★ 旧版中断点（20×20 单端口 arrow 造型）原地迁移为
                //   "等腰三角形 + 贯穿直线 + 双隐藏端口" 新造型
                try {
                    if (typeof window.migrateInterruptionPoint === "function") {
                        window.migrateInterruptionPoint(n);
                    }
                } catch (e) { console.warn("中断点迁移失败（已跳过）:", e); }
                // ★ 矩形模块端口标签升级：老图纸的端子号飘在模块外侧，统一迁到模块内侧
                try {
                    if (typeof window.migrateModulePortLabels === "function") {
                        window.migrateModulePortLabels(n);
                    }
                } catch (e) { console.warn("模块端口标签迁移失败（已跳过）:", e); }
                // ★ 2026-10-26 Corner per-dir 端口水合（用户立项）：按 data.direction 一次设到位，
                //   图形/端口与方向数据同源（此前只存 direction、图形端口停在默认 topLeft，
                //   靠 2a 循环 rotateCorner 补——恢复路径 0 次退出 ⇒ 三者不同源）。
                try {
                    if (typeof window.hydrateCornerDirection === "function") {
                        window.hydrateCornerDirection(n);
                    }
                } catch (e) { console.warn("拐角方向水合失败（已跳过）:", e); }
                // ★ 2026-10-31 TNode / Terminal per-dir 水合（用户报障"dir=top 的 T 节点
                //   载图后图形/端口仍是向下"）：与 Corner 同约定 —— 按 data.direction
                //   一次设到位，方向数据 / 图形 / 端口三者同源。
                try {
                    if (typeof window.hydrateTNodeDirection === "function") {
                        window.hydrateTNodeDirection(n);
                    }
                } catch (e) { console.warn("T节点方向水合失败（已跳过）:", e); }
                try {
                    if (typeof window.hydrateTerminalDirection === "function") {
                        window.hydrateTerminalDirection(n);
                    }
                } catch (e) { console.warn("端子方向水合失败（已跳过）:", e); }
                // ★ 2026-10-26：切页/重绘后按钮按下态清零（pressed 残留会让 SB1"松开仍导通"）
                try {
                    if (window.__manual && window.__manual.pressed) delete window.__manual.pressed[String(n.id)];
                    if (window.__paintButton && /^Button_|^SB_|Switch|EStop/i.test(String((n.data || {}).symbolType || ""))) {
                        window.__paintButton(n, false);
                    }
                } catch (e) { }
                // ★ 注意：安装底板 / 门板的「绝对坐标 → 相对定位」数据归一**不在这里**，
                //   而在上面的水合阶段（graph.fromJSON 之前）由 normalizePanelPlateAttrs 完成。
                //   在这里（view 已建好）改 attrs 会让 X6 把该节点的 <g> 重新 append 到画布
                //   末尾 —— SVG 里越靠后越在上层，底板会把柜内器件全部盖住。
                if (typeof ensureNodeBaseData === "function") ensureNodeBaseData(n);
                if (typeof window.syncPortArgsFromBase === "function") window.syncPortArgsFromBase(n);
                if (typeof window.applyPortLabelPlacement === "function") window.applyPortLabelPlacement(n);
                if (typeof window.scheduleNodeVisualRefresh === "function") window.scheduleNodeVisualRefresh(n);
            });
        } catch (e) {
            console.warn("缩放基准归位失败（已跳过）:", e);
        }

        // 4a-2. ★ 导线连接点归位：凡连接到端口（含隐藏端口）的端子一律用 anchor 连接点。
        //     旧数据 / 旧默认值是 boundary —— 导线端点被推到隐藏端口透明圆 (r=4.5/5)
        //     的边缘，在中断点 / 端子 / T 节点 / 导线跳线上形成"连接处断开"的缝隙。
        try {
            graph.getEdges().forEach((edge) => {
                if (edge.getData && edge.getData()?.isDimension) return; // 尺寸标注有自己的锚定体系
                ["getSource", "getTarget"].forEach((getter) => {
                    const term = edge[getter] && edge[getter]();
                    if (!term || !term.cell || !term.port) return;      // 悬空端/连到元件体的不处理
                    if (term.connectionPoint && term.connectionPoint.name === "anchor") return;
                    const patch = { ...term, connectionPoint: { name: "anchor" } };
                    if (getter === "getSource") edge.setSource(patch);
                    else edge.setTarget(patch);
                });
            });
        } catch (e) {
            console.warn("导线连接点归位失败（已跳过）:", e);
        }

        // 4a-3. ★★ 走线模式归一（修用户报障："正交模式打开，拖动元件，导线倾斜"）。
        //   图纸里保存的 router / connector / data.manualRouting 是**上一次会话**的状态：
        //   可能因为当时手工拖过拐点、双击插过 T 节点、或者更早版本存下来的是 normal 直线。
        //   而全局走线开关的状态是"正交" → 两者不一致时，一拖元件导线就按 normal 直线重排，
        //   看起来就是"正交模式下导线歪了"。
        //   这里一律以全局模式为准重新归一（拐点保留，正交路由会正交地穿过拐点）。
        //   ★ 但**载入**是"读存盘资产"的语义：工程文件里明确锁定的走线
        //     （显式拐点 + data.manualRouting）的**拐点不重排** —— 否则每次打开工程，
        //     走线都会被正交路由器重排，相邻元件的短连接会被折出小台阶并互相叠线
        //     （用户报障："不允许导线共线"）。用户主动切换走线模式时才整图重排。
        //   ★ B2：锁定边的 router/connector 仍要归一到全局模式（自愈旧存档 normal 边），
        //     manhattan 逐对 A* 穿过同一组拐点，不改变已排好的路径。
        try {
            if (typeof window.applyWireRoutingToAll === "function") {
                window.applyWireRoutingToAll({ preserveLocked: true });
            }
        } catch (e) {
            console.warn("走线模式归一失败（已跳过）:", e);
        }

        // 4c. ★ 电缆标识水合（2026-10-18，修"系统电缆图没有电缆标识"）：
        //   蓝图 / AI / 旧存档里的边只要带了 cableSpec / cableUsage，就按产品的电缆标识
        //   口径重绘标签（「W26: 2*2*1.5mm² (电磁阀/报警信号)」）—— 与双击电缆 →
        //   电缆定义编辑器（setEdgeCableSpec → paintCableDefinition）同一条管道。
        //   · 只重绘"文本不一致"的边：已挂好标识的标签原样保留（不重置用户拖过的位置）；
        //   · 重绘后把原标签位置回贴（paintCableDefinition 用朝向默认几何，不含拖动位置）；
        //   · 蓝图只给 wireNumber 的边不受影响（依旧是线号码，由审图/校验报缺标识）。
        try {
            if (typeof window.paintCableDefinition === "function" && typeof window.cableDefinitionText === "function") {
                graph.getEdges().forEach((edge) => {
                    const d = (edge.getData && edge.getData()) || {};
                    if (d.isDimension || d.isGeometricPrimitive) return;
                    if (!d.cableSpec && !d.cableUsage) return;
                    const want = window.cableDefinitionText(d.wireNumber, d.cableSpec, d.cableUsage);
                    const lbs = (edge.getLabels && edge.getLabels()) || [];
                    const cur = lbs.length ? String(((lbs[0].attrs || {}).label || {}).text || "") : "";
                    if (cur === want) return;                       // 已挂好标识：原样保留
                    const prevPos = lbs.length ? lbs[0].position : null;
                    try { window.paintCableDefinition(edge); } catch (e) { return; }
                    if (prevPos) {
                        const now = (edge.getLabels && edge.getLabels()) || [];
                        if (now.length) {
                            try {
                                edge.setLabels([Object.assign({}, now[0], {
                                    position: Object.assign({}, prevPos),
                                })]);
                            } catch (e) { /* 位置回贴失败不影响标识本身 */ }
                        }
                    }
                });
            }
        } catch (e) {
            console.warn("电缆标识水合失败（已跳过）:", e);
        }

        // 4. 重新计算导线 T 节点汇合打点
        if (typeof scheduleJunctionUpdate === "function") {
            scheduleJunctionUpdate();
        }

        // 4b. 按图纸里保存的端子电位重新给导线着色（L1/L2/L3/L/N/PE）
        if (typeof window.applyPotentialColors === "function") {
            window.applyPotentialColors(true);
        }

        // 5. 自动全图自适应居中呈现！
        //    ★ 统一走 zoomToFitAndSync：适配完必须把真实倍率回执宿主，
        //      否则工具栏会一直停在旧的 100%（用户报障：启动时缩放倍率不对）。
        //    ★ 但"空图纸不参与适配"：X6 的 zoomToFit 在内容为空时，
        //      getContentArea() 退化成 0×0，适配比例会被 maxScale 顶满 ——
        //      新开一张空白图纸就会以 120% 呈现，还带着一个偏移的原点，
        //      看起来就是"程序启动时的缩放倍率不正确"。空图纸固定回 100% 并居中原点。
        const hasContent = Array.isArray(cells) && cells.length > 0;
        if (hasContent) {
            window.zoomToFitAndSync({ padding: 40, maxScale: 1.2 });
        } else {
            window.setGraphZoom(1);
            try { if (graph.centerPoint) graph.centerPoint(0, 0); } catch (e) { }
            window.syncZoomToHost(true);
        }

        // ★ 2026-10-27：历史图纸的电位定义点还是旧的「20×20 + 引线 + 空心圆」，
        //   这里原地迁移成 EPLAN 原厂 6×6 微型斜划（含端口 id 与导线引用）。
        //   必须在加命中框之前跑 —— 迁移会 setMarkup，把旧的 hitBox 一起换掉。
        try {
            if (typeof window.__migratePotentialPoints === "function") window.__migratePotentialPoints();
        } catch (e) { }

        // ★★ 2026-10-27：图纸**真正就位后**再学一次「本页已定义电位 + 电源链分组」。
        //   上面那次调用（本函数开头）发生在 fromJSON 之前，图还是空的 ⇒ __definedPots 永远为空
        //   ⇒ setSwitchClosed 判"某侧电位名属已定义电位 ⇒ 该侧是进线"失效，只能回退到
        //   端子奇偶（不可靠：QF0 进线在 2/4/6、QF1 在 1/3/5）。幂等，不会重复 push。
        try {
            if (typeof window.__learnSupplyGroups === "function") window.__learnSupplyGroups();
        } catch (e) { }

        // ★ 2026-10-27：电位源的 attributes["电位名称"] 可能是弹窗回写的**旧快照**
        //   （实测：图上 L1、属性表 +24V）。真源是 data.label ⇒ 加载后统一对齐，
        //   下次保存即可把脏字段净化掉。
        try {
            if (typeof window.__normalizePotentialSourceAttrs === "function") window.__normalizePotentialSourceAttrs();
        } catch (e) { }

        // ★★ 2026-10-27 用户报障「页7不高亮」的第二个真因：
        //   开关位置是**运行态**，却被写进图纸 JSON（data.closed=false），下次打开就带着上次
        //   调试的分闸位置 ⇒ QF0 天然分闸、整页不亮。图纸打开一律复位为**合闸**。
        // ★★ 2026-10-28 用户定版改为：**从持久化文件恢复**（runtime-state.json，
        //   由宿主在 loadDiagram 前下发到 window.__RUNTIME_STATE）——
        //   这样「qf0 分闸后切页再切回来」仍保持分闸；只有文件缺失/损坏才回退到一律合闸。
        try {
            const restored = (typeof window.__applyRuntimeState === "function")
                && window.__applyRuntimeState(window.__RUNTIME_STATE);
            if (!restored) {
                (graph.getNodes() || []).forEach(function (n) {
                    if (!window.__isSwitchType || !window.__isSwitchType(n)) return;
                    const d = (n.getData && n.getData()) || {};
                    if (d.closed === false) { try { window.mergeCellData(n, { closed: true }); } catch (e) { } }
                });
            }
            if (typeof window.__refreshSwitchRoles === "function") window.__refreshSwitchRoles();
        } catch (e) { }

        // ★ 2026-10-25：fromJSON 不会逐格触发 node:added ⇒ 这里补一遍全图命中矩形
        //   （否则只有 0.5px 描边能点中，用户"元件很难选中"）
        try {
            (graph.getNodes() || []).forEach(function (n) {
                if (typeof window.__ensureHitBox === "function") window.__ensureHitBox(n);
                // ★ 2026-10-27：历史文本节点（旧版 textAnchor=start / 缺 x/y）统一纠正为居中。
                //   注意必须按**节点实际尺寸**算 x/y（数值），百分比 refX 在 <text> 上不生效。
                window.__centerTextNote(n);
            });
        } catch (e) { }

        // ★★ 2026-11-14：fromJSON 同样**不会逐格触发 node:added** ⇒ 亮色底
        //   （含「点阵暖白」）下必须在这里补一遍配色适配。否则"切到白底再切页/开图"
        //   新载入的图元仍是深色基准色（#E2E8F0 近白文字 + #38BDF8 天线蓝导线）
        //   ⇒ 白底上直接看不见（用户报障「EPLAN 白色背景点阵，原理图看不清」）。
        //   放在 dirty 抑制窗口内执行，视觉层适配不会被标成「已修改」。
        try {
            // ★★ 2026-11-14 用户报障（元件背景不透明白/黑互换）：
            //   透明化与明暗**无关** —— 暗底上的 #FFFFFF 填充同样是一块白斑，
            //   所以这一步必须无条件跑；配色映射仍然只在浅色主题下做。
            if (typeof window.transparentizeAllFills === "function") window.transparentizeAllFills();
            if (typeof window.isLightCanvasTheme === "function" && window.isLightCanvasTheme()
                && typeof window.adaptAllCellColorsToTheme === "function") {
                window.adaptAllCellColorsToTheme();
            }
            // ★★★ 2026-11-14 用户报障「设备标识符 / 图框文本 黑白底都不清」：
            //   文字可读性与明暗**无关**（暗底上深色字同样读不出来），必须无条件跑。
            //   工程里已经存着"白底适配值"（如 #1E293B 字）的老数据也靠这一步自愈。
            if (typeof window.ensureAllTextReadable === "function") window.ensureAllTextReadable();
        } catch (e) { }

        // ★★ 2026-10-27：运行模式下"打开图纸即通电" —— 否则要等用户点一下开关才刷新，
        //   用户会判定整页不流动（页7/N·PE 干线报障的直接成因之一）。
        try {
            if (window.__runMode && (!window.__liveAllowed || window.__liveAllowed())) {
                window.applyManualState();
            }
        } catch (e) { }

        console.log(`[图纸加载] 成功加载并渲染 ${cells.length} 个电气对象，全部图形已满血显现！`);
        postToHost({ type: "statusNotice", message: "图纸加载成功，所有元器件已就位" });
    } catch (err) {
        console.error("加载图纸失败:", err, jsonString);
        postToHost({ type: "statusNotice", message: "加载图纸失败，请检查控制台错误" });
    }
};





// AI 自动生成 -> 无坐标 JSON -> Dagre 自动布局
// aiJson 结构: { nodes: [{id, type, label}], edges: [{source, target, sourcePort, targetPort}] }

window.applyAiGeneratedDiagram111 = function (aiJsonString) {
    const data = JSON.parse(aiJsonString);
    graph.clearCells();

    // 1. 初始化 Dagre 布局引擎
    const g = new dagre.graphlib.Graph();
    g.setGraph({ rankdir: "TB", nodesep: 50, ranksep: 80 });
    g.setDefaultEdgeLabel(() => ({}));

    const defCache = {};

    // 2. 注册节点尺寸供 Dagre 计算
    data.nodes.forEach(n => {
        let def = SYMBOL_DEFS[n.type];
        if (!def) {
            console.warn("未知元件类型，使用兜底通用矩形:", n.type);
            def = buildGenericDef({ ...n, ports: inferPortsFromEdges(n.id, data.edges) });
        }
        defCache[n.id] = def;
        g.setNode(n.id, { width: def.width || 120, height: def.height || 60 });
    });

    (data.edges || []).forEach(e => g.setEdge(e.source, e.target));
    dagre.layout(g);

    // 3. 将计算好坐标的节点添加到画布
    const idMap = {};
    data.nodes.forEach(n => {
        const pos = g.node(n.id);
        const def = defCache[n.id];
        let cellNode;

        const snappedX = window.snapToGridStep(pos.x - def.width / 2);
        const snappedY = window.snapToGridStep(pos.y - def.height / 2);

        if (def.custom) {
            // CAD 导入的自定义元件
            let coloredMarkup = def.markup.map(node => resolveCurrentColor(node, def.color, def.textColor || "#94A3B8"));
            coloredMarkup = coloredMarkup.map(node => scaleFontSize(node, def.textScale || 1));

            cellNode = graph.addNode({
                shape: "electrical-symbol",
                x: snappedX,
                y: snappedY,
                width: def.width,
                height: def.height,
                data: { symbolType: n.type, label: n.label || n.id, attributes: def.attributes || {} },
                markup: coloredMarkup,
                ports: buildAbsolutePortsConfig(def), // 使用 CAD 标定的绝对引脚位置
            });
            applyTextScale(cellNode, def.textScale);
        } else if (def.manual || !SYMBOL_DEFS[n.type]) {
            // 手动创建的通用元件
            cellNode = addGenericNode(def, pos.x, pos.y);
        } else {
            // 内置标准元器件 (QF, KM, FR 等)
            const attrs = def.attrs(def.color);
            if (attrs.label) attrs.label.text = n.label || n.id;

            cellNode = graph.addNode({
                shape: "electrical-symbol",
                x: snappedX,
                y: snappedY,
                width: def.width,
                height: def.height,
                data: { symbolType: n.type, label: n.label || n.id },
                attrs: attrs,
                markup: def.markup,
                ports: buildPortsConfig(def, n.type),
            });
        }
        idMap[n.id] = cellNode.id;
    });

    // 4. 建立导线连接与线号标注
    (data.edges || []).forEach(e => {
        if (!idMap[e.source] || !idMap[e.target]) {
            console.warn("跳过无效连线:", e);
            return;
        }

        const wireNumber = e.wireNumber || nextWireNumber();
        // 恢复用户拖动过的线号位置（若序列化数据里带上了）
        const labelPos = (e.data && e.data.labelPos) ||
            (Array.isArray(e.labels) && e.labels[0] && e.labels[0].position) || null;
        graph.addEdge({
            source: { cell: idMap[e.source], port: e.sourcePort },
            target: { cell: idMap[e.target], port: e.targetPort },
            attrs: { line: { stroke: "#38BDF8", strokeWidth: 0.5, targetMarker: null, sourceMarker: null } },
            labels: wireLabel(wireNumber, labelPos),
            data: Object.assign({ wireNumber }, labelPos ? { labelPos } : {}),
        });
    });

    // 5. 自动更新汇合接线点
    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
};


window.applyAiGeneratedDiagram = function(aiJsonString) {
    let data;
    try {
        data = typeof aiJsonString === "string" ? JSON.parse(aiJsonString) : aiJsonString;
    } catch (e) {
        console.error("AI 原理图 JSON 解析失败:", e);
        return;
    }

    graph.clearCells();

    // 1. 初始化 Dagre 布局引擎（自顶向下 TB 排版）
    const g = new dagre.graphlib.Graph();
    g.setGraph({
        rankdir: "TB",
        nodesep: 40,   // 同层元件水平间距
        ranksep: 70,   // 层间垂直间距
        marginx: 80,
        marginy: 60
    });
    g.setDefaultEdgeLabel(() => ({}));

    const defCache = {};

    // 2. 注册节点尺寸
    data.nodes.forEach(n => {
        let def = SYMBOL_DEFS[n.type];
        if (!def) {
            console.warn("未知元件类型，使用兜底通用矩形:", n.type);
            def = buildGenericDef({ ...n, ports: inferPortsFromEdges(n.id, data.edges) });
        }
        defCache[n.id] = def;
        g.setNode(n.id, { width: def.width || 100, height: def.height || 60 });
    });

    // 建立拓扑依赖进行几何计算
    (data.edges || []).forEach(e => g.setEdge(e.source, e.target));
    dagre.layout(g);

    // 3. 将计算好坐标的节点添加到画布，强行吸附到 10px 网格
    const idMap = {};
    data.nodes.forEach(n => {
        const pos = g.node(n.id);
        const def = defCache[n.id];

        const snappedX = window.snapToGridStep(pos.x - def.width / 2);
        const snappedY = window.snapToGridStep(pos.y - def.height / 2);

        let attrs = def.attrs ? def.attrs(def.color) : {};
        if (attrs.label) attrs.label.text = n.label || n.id;

        // 绑定属性与规格
        if (n.attributes && attrs.spec) {
            attrs.spec.text = formatSpecSummary(n.attributes);
        }

        const cellNode = graph.addNode({
            id: n.id,
            shape: "electrical-symbol",
            x: snappedX,
            y: snappedY,
            width: def.width,
            height: def.height,
            zIndex: window.CAD_LAYERS.COMPONENTS,
            data: {
                symbolType: n.type,
                label: n.label || n.id,
                attributes: n.attributes || {}
            },
            attrs: attrs,
            markup: def.markup,
            ports: def.ports ? buildPortsConfig(def, n.type) : []
        });

        idMap[n.id] = cellNode.id;
    });

    // ★★★ 3b. 端口对齐后处理（导线铁律：两端端口必须同 x 或同 y）
    //   Dagre 只保证"层级关系"，**不保证端口坐标对齐**；不处理就会生成 L 形/斜向导线，
    //   与铁律冲突（这类线用户一挪元件就会被删，视觉上也是绕行）。
    //   做法：逐边把**下游节点**平移，使两端端口同轴；每轮所有边都尝试一次，
    //   最多 3 轮（移动可能波及其它边），位移取"两个轴里更小的那个"。
    //   ★ 适用范围仅**电气原理图**（2026-10-18 修正）：系统电缆连接图是拓扑布局，
    //     设备位置由图面拓扑决定，为了对齐去平移节点会扭曲整张系统图 ——
    //     系统图的电缆允许正交弯折，不做对齐后处理。
    const __aiPortPos = function (cell, pid) {
        try {
            if (!cell) return null;
            const p = cell.getPosition();
            if (!pid) {
                const sz = cell.getSize();
                return { x: p.x + sz.width / 2, y: p.y + sz.height / 2 };
            }
            const port = cell.getPort && cell.getPort(String(pid));
            if (!port) return null;
            const a = port.args || { x: 0, y: 0 };
            return { x: p.x + (a.x || 0), y: p.y + (a.y || 0) };
        } catch (err) { return null; }
    };
    (function alignAiPorts() {
        if (window.WIRE_IRON_RULES === false) return;
        if (window.CURRENT_SHEET_KIND === "system") return;   // 拓扑布局不许为对齐而平移
        const tol = 0.75;
        const list = (data.edges || []).slice();
        if (!list.length) return;
        for (let pass = 0; pass < 3; pass += 1) {
            let moved = 0;
            list.forEach((e) => {
                const a = idMap[e.source] ? graph.getCellById(idMap[e.source]) : null;
                const b = idMap[e.target] ? graph.getCellById(idMap[e.target]) : null;
                if (!a || !b || a === b) return;
                const sp = __aiPortPos(a, e.sourcePort);
                const tp = __aiPortPos(b, e.targetPort);
                if (!sp || !tp) return;
                const dx = Math.abs(sp.x - tp.x), dy = Math.abs(sp.y - tp.y);
                if (dx <= tol || dy <= tol) return;
                const pos = b.getPosition();
                const nx = window.snapToGridStep(pos.x + (sp.x - tp.x));
                const ny = window.snapToGridStep(pos.y + (sp.y - tp.y));
                if (Math.abs(nx - pos.x) <= Math.abs(ny - pos.y)) b.setPosition(nx, pos.y);
                else b.setPosition(pos.x, ny);
                moved += 1;
            });
            if (!moved) break;
        }
    })();

    // 4. 建立导线连接，自动配置线号与正交折线
    let __aiDropped = 0;
    const __aiEdges = [];
    (data.edges || []).forEach(e => {
        if (!idMap[e.source] || !idMap[e.target]) return;

        const wireNum = e.wireNumber || nextWireNumber();
        const labelPos2 = (e.data && e.data.labelPos) ||
            (Array.isArray(e.labels) && e.labels[0] && e.labels[0].position) || null;
        // ★ 系统图"示意图符号"（Sys_* / TextNote）不显示端子号：
        //   未给 sourcePort/targetPort 时按"连到元件体"处理，X6 会把端点落到元件外框边界，
        //   从而不会出现"一片悬空端子"。
        //   （Sys_* 现在带隐藏磁吸端口，供手动连电缆用；AI 生成的系统图仍按边界连接。）
        // ★ 铁律：两端端口无法对齐的导线不生成（转向应由 T 节点/拐角等连接件承担）
        //   ★ 适用范围仅电气原理图（2026-10-18 修正）：系统电缆连接图的电缆天然
        //     不对齐，丢边会把整张拓扑图的电缆删光 —— 系统图一律生成，由 manhattan
        //     路由器正交弯折。
        if (window.WIRE_IRON_RULES !== false && window.CURRENT_SHEET_KIND !== "system") {
            const sa = graph.getCellById(idMap[e.source]);
            const sb = graph.getCellById(idMap[e.target]);
            const sp2 = __aiPortPos(sa, e.sourcePort);
            const tp2 = __aiPortPos(sb, e.targetPort);
            if (sp2 && tp2 && Math.abs(sp2.x - tp2.x) > 0.75 && Math.abs(sp2.y - tp2.y) > 0.75) {
                __aiDropped += 1;
                return;
            }
        }
        const srcTerm = e.sourcePort ? { cell: idMap[e.source], port: String(e.sourcePort) } : { cell: idMap[e.source] };
        const tgtTerm = e.targetPort ? { cell: idMap[e.target], port: String(e.targetPort) } : { cell: idMap[e.target] };

        const addedEdge = graph.addEdge({
            shape: "edge",
            source: srcTerm,
            target: tgtTerm,
            router: window.manhattanWireRouter(),
            connector: { name: "rounded", args: { radius: (window.WIRE_CORNER_RADIUS || 0.5) } },
            zIndex: window.CAD_LAYERS.WIRES,
            attrs: {
                // ★ 与画布 createEdge() 的默认导线一致：无箭头 + 线宽 0.5
                line: { stroke: window.WIRE_DEFAULT_STROKE || "#38BDF8", strokeWidth: 0.5, targetMarker: null, sourceMarker: null }
            },
            labels: wireLabel(wireNum, labelPos2),
            data: Object.assign({ wireNumber: wireNum }, labelPos2 ? { labelPos: labelPos2 } : {})
        });
        // 系统图：登记下来，稍后把路由折角固化为显式拐点（见下方 4b）
        if (window.CURRENT_SHEET_KIND === "system" && addedEdge) {
            __aiEdges.push(addedEdge);
        }
        // ★ 系统图：给电缆挂完整标识（2026-10-18，修"系统电缆图没有电缆标识"）。
        //   wireNumber 形如 "W1 5×10mm²" → 拆成 线号 "W1" + 规格 "5×10mm²"；
        //   AI 另给 spec / usage 字段时优先用（预设清单写法，括号里可带用途）。
        //   与双击电缆 → 电缆定义编辑器走同一条管道（setEdgeCableSpec）。
        if (window.CURRENT_SHEET_KIND === "system" && addedEdge && typeof window.setEdgeCableSpec === "function") {
            try {
                const parts = String(wireNum || "").trim().split(/\s+/);
                const code = parts[0] || String(wireNum || "");
                const specFromNum = parts.length > 1 ? parts.slice(1).join(" ") : "";
                const spec = e.spec || specFromNum || "";
                const usage = e.usage || "";
                if (spec || usage) window.setEdgeCableSpec(addedEdge.id, code, spec, usage);
            } catch (err) { /* 标识挂载失败不影响连线本身 */ }
        }
    });

    if (__aiDropped) {
        console.warn(`[导线铁律] AI 拓扑中有 ${__aiDropped} 条导线两端端口无法对齐，已跳过；` +
            "请让模型改用 T 节点 / 拐角 / 条线 / 十字接头 / 连接分线器 表达转向。");
    }

    // 4b. 系统电缆连接图：把每根电缆的路由折角固化为显式拐点。
    //   与交互连线的 materializeWireBendVertices 同语义 —— 弯折变成可见、可拖动、
    //   可删除的拐点；不固化则折角只存在于路由器内部计算里，用户选不中、调不了，
    //   元件一移动又换成另一个折（用户需求："导线必须弯折"且弯折要可控）。
    if (__aiEdges.length && typeof window.materializeWireBendVertices === "function") {
        setTimeout(() => {
            __aiEdges.forEach((edge) => {
                try {
                    if (graph.getCellById && graph.getCellById(edge.id) !== edge) return;  // 已被删除
                    window.materializeWireBendVertices(edge);
                } catch (err) { /* 单条失败不影响其余 */ }
            });
        }, 0);
    }

    // 5. 重新计算 T 型汇合点并自适应居中
    if (typeof scheduleJunctionUpdate === "function") {
        scheduleJunctionUpdate();
    }
    // ★ 必须写成 window.zoomToFitAndSync：它是挂在 window 上的工具函数，
    //   graph 上没有这个方法（写成 graph.xxx 会直接抛 is not a function，
    //   把整个 AI 落图流程打断）。
    // ★ 2026-10-25：AI 落图同样补命中矩形
    try {
        (graph.getNodes() || []).forEach(function (n) {
            if (typeof window.__ensureHitBox === "function") window.__ensureHitBox(n);
        });
    } catch (e) { }

    window.zoomToFitAndSync({ padding: 40, maxScale: 1.2 });
};



// 兜底：如果 AI 给了未知 type 又没按规则提供 ports，从 edges 里反推这个节点用到了哪些端口
function inferPortsFromEdges(nodeId, edges) {
    const ids = new Set();
    (edges || []).forEach(e => {
        if (e.source === nodeId && e.sourcePort) ids.add(e.sourcePort);
        if (e.target === nodeId && e.targetPort) ids.add(e.targetPort);
    });
    return Array.from(ids).map((id, i) => ({ id, side: i % 2 === 0 ? "top" : "bottom" }));
}


// AI 审图结果高亮
window.highlightIssues = function (cellIdsJson) {
    const ids = JSON.parse(cellIdsJson);
    // ★ 类挂在视图容器上（模型没有 addClass/removeClass）
    graph.getCells().forEach(c => window.setCellViewClass(c, "cell-error", false));
    ids.forEach(id => {
        const cell = graph.getCellById(id);
        if (cell) window.setCellViewClass(cell, "cell-error", true);
    });
};

// 规则检查:悬空引脚检测数据导出给 C# 
window.getDanglingPortsReport = function () {
    const connectedPorts = new Set();
    graph.getEdges().forEach(e => {
        const s = e.getSource();
        const t = e.getTarget();
        if (s && s.cell && s.port) connectedPorts.add(`${s.cell}:${s.port}`);
        if (t && t.cell && t.port) connectedPorts.add(`${t.cell}:${t.port}`);
    });
    // 系统示意图符号（Sys_*）的"电缆连接口 / 格兰头"不是原理图电气端子，
    // 不参与悬空端子审计；aux_port / sys_gland 组同理。
    const IGNORE_GROUPS = { aux_port: 1, sys_gland: 1, interruption_port: 1 };
    const report = [];
    graph.getNodes().forEach(node => {
        if (node.shape !== "electrical-symbol") return;
        if (window.__symbolKindOf && window.__symbolKindOf(node.data?.symbolType) === "system") return;
        const portItems = node.getPorts ? node.getPorts() : [];
        portItems.forEach(p => {
            if (IGNORE_GROUPS[p.group]) return;
            if (!connectedPorts.has(`${node.id}:${p.id}`)) {
                report.push({ nodeId: node.id, portId: p.id, symbolType: node.data?.symbolType });
            }
        });
    });
    postToHost({ type: "danglingReport", report });
};

// 对齐算法
window.alignComponents = function (alignType) {
    // 兼容获取选中图元
    const selection = graph.getPlugin("selection");
    const selectedCells = (selection && selection.getSelectedCells()) || (graph.getSelectedCells && graph.getSelectedCells()) || [];

    const selectedNodes = selectedCells.filter(cell => cell.isNode());
    if (selectedNodes.length < 2) return;

    const firstBBox = selectedNodes[0].getBBox();
    selectedNodes.forEach((node, index) => {
        if (index === 0 && (alignType === "Left" || alignType === "Top")) return;
        const bbox = node.getBBox();
        switch (alignType) {
            case "Left":
                node.setPosition(firstBBox.x, bbox.y);
                break;
            case "Right":
                node.setPosition(firstBBox.x + firstBBox.width - bbox.width, bbox.y);
                break;
            case "Top":
                node.setPosition(bbox.x, firstBBox.y);
                break;
            case "Bottom":
                node.setPosition(bbox.x, firstBBox.y + firstBBox.height - bbox.height);
                break;
            case "CenterH":
                node.setPosition(bbox.x, firstBBox.y + (firstBBox.height - bbox.height) / 2);
                break;
            case "CenterV":
                node.setPosition(firstBBox.x + (firstBBox.width - bbox.width) / 2, bbox.y);
                break;
        }
    });
    scheduleJunctionUpdate();
};

window.enterPortPickMode = function (svgMarkup, wCad, hCad) {
    graph.clearCells();
    const node = graph.addNode({
        shape: "rect",
        x: 50,
        y: 50,
        width: wCad,
        height: hCad,
        markup: [{ tagName: "foreignObject", selector: "fo" }],
        attrs: { fo: { width: wCad, height: hCad, html: svgMarkup } },
    });
    window._pinPickTarget = node;
    window._pinPickList = [];
};

window.addPickedPin = function (localX, localY, portId) {
    window._pinPickList.push({ id: portId, x: localX, y: localY });
};

window.exportPickedPins = function () {
    postToHost({ type: "pinsPicked", pins: window._pinPickList });
};

// 画布点击时若处于标定模式，记录相对坐标并弹出输入框要求填端口名
graph.on("node:click", ({ e, node }) => {
    if (node !== window._pinPickTarget) return;
    const local = graph.clientToLocal(e.clientX, e.clientY);
    const portId = prompt("输入端口编号，如 A1 / 1 / U");
    if (portId) addPickedPin(local.x - node.getBBox().x, local.y - node.getBBox().y, portId);
});

window.addEventListener("error", e => {
    postToHost({ type: "jsError", message: e.message, stack: e.error?.stack || "" });
});

// SVG 字符串 → X6 JSON Markup 转换器 
function svgStringToJsonMarkup_old(svgString) {
    const parser = new DOMParser();
    const doc = parser.parseFromString(`<svg xmlns="http://www.w3.org/2000/svg">${svgString}</svg>`, "image/svg+xml");

    const parserError = doc.querySelector("parsererror");
    if (parserError) {
        console.error("SVG markup 解析失败:", parserError.textContent, svgString);
        return null;
    }

    function convert(el) {
        const attrs = {};
        for (const attr of el.attributes) attrs[attr.name] = attr.value;
        const children = Array.from(el.children).map(convert);
        const node = { tagName: el.tagName, attrs };

        if (children.length) {
            node.children = children;
        } else if (el.textContent && el.textContent.trim()) {
            // 关键修复：<text>/<tspan> 这类叶子节点的文字内容是 DOM 文本节点，
            // 不在 children 遍历范围内，之前会被整体丢弃——这里显式保留成 X6 支持的 textContent 字段
            node.textContent = el.textContent;
        }

        return node;
    }

    return Array.from(doc.documentElement.children).map(convert);
}

function svgStringToJsonMarkup(svgString) {
    const parser = new DOMParser();
    const doc = parser.parseFromString(`<svg xmlns="http://www.w3.org/2000/svg">${svgString}</svg>`, "image/svg+xml");

    const parserError = doc.querySelector("parsererror");
    if (parserError) {
        console.error("SVG markup 解析失败:", parserError.textContent, svgString);
        return null;
    }

    const SVG_NS = "http://www.w3.org/2000/svg";

    // CAD 文字选择器序号：每次转换从 0 重新计数，保证同一份 markup 内唯一
    // （X6 的 up() 遇到重复 selector 直接抛 TypeError）。用途见下方 convert()。
    let cadTextSeq = 0;

    function convert(el) {
        const attrs = {};
        for (const attr of el.attributes) {
            if (attr.name === "xmlns") continue; // 命名空间已经通过 ns 字段表达，不需要再当成普通属性
            attrs[attr.name] = attr.value;
        }

        const node = { tagName: el.tagName, attrs };

        // ★ 每段 SVG <text> 打唯一 selector（2026-10-15 修复"CAD 文字被 X6 全局
        //   attrs.text 覆盖成 14px 黑字"）：
        //   X6 基础配置 attrs.text = { fontSize:14, fill:"#000000",
        //   fontFamily:"Arial, helvetica, sans-serif", textAnchor:"middle",
        //   textVerticalAnchor:"middle", refX:.5, refY:.5 } 按标签名命中节点内
        //   所有 <text>，且在 markup 属性之后逐属性覆盖——转换器算好的字号
        //   （稀疏图纸 3.5px 保底）、currentColor 填充、逐段文字的对齐全部作废，
        //   长标题按 14px 排版还会溢出节点框（320 宽节点实测溢出到 554px）。
        //   特定 selector 的 attrs 在通用 'text' 之后应用、逐属性取胜，故由
        //   1.graph.js createComponentAt 用 cadtextN 把每段文字的最终样式
        //   （resolveCurrentColor/scaleFontSize 之后）回填到节点级 attrs。
        if (el.tagName === "text") node.selector = "cadtext" + (cadTextSeq++);

        // 关键修复：foreignObject 内部的元素（div 等）namespaceURI 不是 SVG 命名空间，
        // 需要显式标记 ns，让 X6 用 createElementNS(HTML_NS, tagName) 创建真实的 HTML 元素，
        // 而不是把整段 HTML 拍扁成字符串塞进某个属性里
        if (el.namespaceURI && el.namespaceURI !== SVG_NS) {
            node.ns = el.namespaceURI;
        }

        const children = Array.from(el.children).map(convert);
        if (children.length) {
            node.children = children;
        } else if (el.textContent && el.textContent.trim()) {
            node.textContent = el.textContent;
        }

        return node;
    }

    // ★ 展平嵌套 <svg>（2026-10-15 修复"导入元件比例不正确"）：
    //   CAD 导入模板自带一层 <svg viewBox="0 0 W H"> 外壳。若原样转成 markup，
    //   X6 渲染出的嵌套 <svg> 没有 width/height，会按"100% 视口"自动适配
    //   **画布大小**而不是节点框——节点尺寸 1778×1930 只是个选择框，图元实际
    //   尺度由浏览器窗口决定；用户一把节点拖小，contentGroup scale 再把整幅
    //   图缩成拇指盖（实测"放大1000倍才看得清"）。
    //   展平后图元直接在节点坐标系里 1:1 渲染，节点框才是内部尺度的唯一真源，
    //   与内置符号（markup 无 svg 外壳）行为一致。
    function flatten(nodes) {
        const out = [];
        for (const n of nodes) {
            // 外壳 svg（带 viewBox）→ 用其子节点替换自身；
            // foreignObject 等场景里的 svg 也一并展平，语义不变
            if (n.tagName === "svg") {
                if (n.children && n.children.length) out.push(...flatten(n.children));
                continue;
            }
            if (n.children && n.children.length) n.children = flatten(n.children);
            out.push(n);
        }
        return out;
    }

    return flatten(Array.from(doc.documentElement.children).map(convert));
}

// 临时元件的渲染支持

// 灰色系，和内置/CAD导入元件的彩色区分开，一眼看出这是 AI 临时生成的
const GENERIC_COLOR = "#94A3B8";

function buildGenericDef(nodeData) {
    const bySide = { top: [], bottom: [], left: [], right: [] };
    (nodeData.ports || []).forEach(p => {
        const side = ["top", "bottom", "left", "right"].includes(p.side) ? p.side : "bottom";
        bySide[side].push(p.id);
    });
    // 简单按最长边的端口数量估算宽度，保证端口不会挤在一起
    const maxOnHorizontal = Math.max(bySide.top.length, bySide.bottom.length, 1);
    const maxOnVertical = Math.max(bySide.left.length, bySide.right.length, 1);
    return {
        width: Math.max(100, maxOnHorizontal * 28),
        height: Math.max(60, maxOnVertical * 24),
        color: GENERIC_COLOR,
        label: nodeData.label || nodeData.id,
        portsBySide: bySide,
    };
}

function addGenericNode(def, x, y) {
    const snappedX = window.snapToGridStep(x - def.width / 2);
    const snappedY = window.snapToGridStep(y - def.height / 2);
    return graph.addNode({
        shape: "electrical-symbol",
        x: snappedX,
        y: snappedY,
        width: def.width,
        height: def.height,
        data: { symbolType: "GenericCustom" },
        markup: [
            { tagName: "rect", selector: "body" },
            { tagName: "text", selector: "label" },
        ],
        attrs: {
            body: {
                width: def.width,
                height: def.height,
                fill: "#131929",
                stroke: def.color,
                strokeWidth: 0.5,
                strokeDasharray: "4,2",
                rx: 6,
                ry: 6,
            },
            label: {
                text: def.label,
                x: def.width / 2,
                y: def.height / 2,
                fill: "#E2E8F0",
                fontSize: 11,
                fontWeight: "bold",
                textAnchor: "middle",
            },
        },
        ports: buildSidePortsConfig(def),
    });
}

//需要输出每个节点的 attributes（如额定电流、线圈电压、功率），
//形如 { "id": "KM1", "type": "...", "label": "KM1", "attributes": { "额定电流": "25A" } }。 
//没有属性时，依赖属性的规则（VOLT - LEVEL-01、过载保护里的"电动机保护型断路器"判断）会自动跳过，
//不会误报，但也就查不出对应问题。

// 语义层导出：只给 AI 看电气逻辑相关的字段
window.exportSemanticDiagram = function () {
    const nodes = graph
        .getNodes()
        .filter(n => n.shape === "electrical-symbol")
        .map(n => ({ id: n.id, type: n.data?.symbolType || "Unknown", label: getNodeLabelText(n) }));
    const edges = graph
        .getEdges()
        .map(e => {
            const s = e.getSource(),
                t = e.getTarget();
            return {
                source: s && s.cell,
                sourcePort: s && s.port,
                target: t && t.cell,
                targetPort: t && t.port,
                wireNumber: e.data?.wireNumber || null,
            };
        })
        .filter(e => e.source && e.target);
    return JSON.stringify({ nodes, edges });
};


// CAD (OpenCADStudio) 导出：把画布上的矢量图元翻译成 DWG 实体定义
//   坐标链路：SVG 元素用户坐标 → 画布本地坐标 → CAD 世界坐标
//   （CAD 的 Y 轴向上，因此需要翻转 Y 并整体平移到正象限）
//   输出字段严格遵循 OCS entities_create 规范：
//     Line        start / end
//     Circle      center / radius
//     LwPolyline  vertices / closed
//     Text        value / position / height / rotation_deg
//   均附带 layer 与 color(ACI 索引)。


window.CAD_EXPORT_LAYERS = {
    FRAME: "OCS_FRAME",
    BACKPLATE: "OCS_BACKPLATE",
    SYMBOLS: "OCS_SYMBOLS",
    WIRES: "OCS_WIRES",
    TEXT: "OCS_TEXT",
};

// 把 CSS 颜色映射到 AutoCAD 颜色索引 (ACI)
//
// ★★★ 判据必须走 HSV 的饱和度 + 色相，不能用"通道差/通道阈值"（2026-11-14 用户报障：
//    「导出 dwg，打开后文字蓝色，看不清」）。
//    旧实现两条规则把**蓝灰**误判成**纯蓝**：
//      · 无彩色判据 `max-min < 24` —— `#94A3B8`（插头号色，人眼就是灰）差值 36，判成"有色"；
//      · 色相判据 `b > 140 && r < 160` —— 于是它落进"蓝"分支 → ACI 5 = rgb(0,0,255)。
//    ACI 5 是**纯蓝**，而 CAD 模型空间默认**黑底**，纯蓝对黑底的 WCAG 对比度只有 2.44:1
//    （ACI 7 白 21:1、ACI 2 黄 19:1、ACI 3 绿 15:1）⇒ 实测 6 页里 398/668 条文字全变纯蓝，
//    整张图"字是蓝的、看不清"。
//    新判据：饱和度 sat=(max-min)/max < 0.30 一律按中性灰处理（`#94A3B8` = 0.196 ✓，
//    `#38BDF8` 亮青蓝 = 0.774 仍判有色），色相按 HSL 角度分档，与屏幕观感一致。
// ★ 灰阶按"亮度"分：≥0.50 → ACI 9 浅灰；<0.50 → ACI 7。
//   深色字（白纸黑字的稿子）在 CAD 黑底上必须翻成白，所以下限直接给 7 而不是 8（深灰在黑底只有 5.3:1，
//   字小的时候依然糊）。ACI 8 只在调用方明确要求时才用。
function cadAciFromCss(css, fallback) {
    if (!css || css === "none" || css === "transparent") return fallback || 7;
    const m = /rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)/i.exec(css);
    if (!m) return fallback || 7;
    const r = +m[1], g = +m[2], b = +m[3];
    const max = Math.max(r, g, b), min = Math.min(r, g, b);
    // ★ 必须用 HSL 饱和度，不能用 HSV 的 (max-min)/max —— HSV 对**暗色**饱和度虚高：
    //   slate 蓝灰 #334155（表格/图框框线主色）HSV sat=0.40 被判"有彩"、hue 215 → ACI 5 蓝，
    //   这就是"表格类图纸线条全部变成蓝色"的根因。HSL 下它 sat=0.25 → 走中性 → 白。正确。
    const rn = max / 255, mn = min / 255;
    const l = (rn + mn) / 2;
    const sat = (rn === mn) ? 0 : (l > 0.5 ? (rn - mn) / (2 - rn - mn) : (rn - mn) / (rn + mn));
    // 感知亮度（0~1），比 (r+g+b)/3 更贴近肉眼
    const lum = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255;

    if (sat < 0.30) {                        // 近中性：白 / 灰 / 黑
        if (lum >= 0.80) return 7;           // 白 → ACI 7（黑底显白、白底显黑，CAD 的标准前景）
        if (lum >= 0.55) return 9;           // 浅灰
        return 7;                            // 深色（白纸黑字的稿子）→ 黑底上必须翻成白
    }

    let hue = 0;
    const d = max - min;
    if (max === r) hue = ((g - b) / d) % 6;
    else if (max === g) hue = (b - r) / d + 2;
    else hue = (r - g) / d + 4;
    hue *= 60;
    if (hue < 0) hue += 360;

    if (hue >= 20 && hue < 70) return 2;     // 黄
    if (hue >= 70 && hue < 165) return 3;    // 绿
    // ★ 青/蓝合并：ACI 5 蓝 rgb(0,0,255) 在 CAD 黑底上对比度只有 2.4:1，
    //   是整个 ACI 色板里唯一"落上去必看不清"的颜色 —— 任何 hue 都不许映射到 5。
    //   蓝/青一律归 ACI 4 青（黑底 16:1）。深蓝（#1E40AF 这类引脚/规格字）同规则。
    if (hue >= 165 && hue < 265) return 4;   // 青（含蓝：5 蓝在黑底不可读）
    if (hue >= 265 && hue < 330) return 6;   // 品红
    if (hue >= 330 || hue < 20) return 1;    // 红
    return fallback || 8;
}

// ★★★ 文字专用：再加一道「CAD 黑底可读」闸门。
//    纯蓝（ACI 5）与深灰（ACI 8）在黑底上读不出，文字一律抬到可读档：
//    5 → 7（白）；8 → 9（浅灰）。彩色（红/黄/绿/青/品红）对比度都 > 4.3:1，原样保留 ——
//    这样"四行定版"的绿代号 / 粉功能文本在 DWG 里仍然是彩色，只有蓝与深灰被纠正。
function cadAciForText(css) {
    const aci = cadAciFromCss(css, 7);
    if (aci === 5) return 7;
    if (aci === 8) return 9;
    return aci;
}

// 供探针/测试复用（避免探针"复刻一份判据"后与产品实现漂移）
window.cadAciFromCss = cadAciFromCss;
window.cadAciForText = cadAciForText;

window.exportCadEntities = function () {
    const out = { entities: [], blocks: [], bounds: null, counts: {}, skipped: 0 };

    // 导出前先清空选中态：否则选择框、缩放手柄、吸附线都会被当成"几何"一起导出。
    // 导出结束后自动恢复原来的选择。
    let restoreIds = null;
    try {
        const cells = (function () {
            const pl = graph.getPlugin ? graph.getPlugin("selection") : null;
            if (pl && typeof pl.getSelectedCells === "function") return pl.getSelectedCells();
            if (typeof graph.getSelectedCells === "function") return graph.getSelectedCells();
            return [];
        })();
        if (cells && cells.length) {
            restoreIds = cells.map((c) => c.id).filter(Boolean);
            graph.cleanSelection();
        }
    } catch (e) { restoreIds = null; }

    try {
        const svg = document.querySelector("#container svg.x6-graph-svg") ||
            document.querySelector("#container svg");

        // ★ 参考坐标系取 X6 自己的 stage（与 graph 的 client/local 换算语义一致），
        //   这样导出坐标不受当前缩放/平移影响。viewport 是 stage 的父级、两者等价；
        //   都取不到才退化到 svg（此时坐标会被当前缩放影响，仅作兜底）。
        const gview = graph.view || null;
        const ref = (gview && (gview.stage || gview.viewport)) ||
            (svg && svg.querySelector("g.x6-graph-svg-stage, g.x6-graph-svg-viewport")) ||
            svg;

        if (!ref || typeof ref.getScreenCTM !== "function") return JSON.stringify(out);

        const C = ref.getScreenCTM();
        if (!C) return JSON.stringify(out);
        const Cinv = C.inverse();

        const applyM = (M, x, y) => ({ x: M.a * x + M.c * y + M.e, y: M.b * x + M.d * y + M.f });

        const raw = [];
        // ★ 元件分组：真元件（OCS_SYMBOLS 层）在 DWG 里必须是**块**（BLOCK + INSERT），
        //   用户在 CAD 里才能整体框选、整体移动、双击进块编辑。
        //   图框 / 底板 / 导线保持散图元 —— 图框标题栏常要单独改字，成块反而不好改。
        const nodeGroups = [];

        const collectFrom = (container, layer, isEdge, sink) => {
            const outList = sink || raw;
            if (!container) return;
            const els = container.querySelectorAll("line,rect,circle,ellipse,polyline,polygon,path,text");
            for (let i = 0; i < els.length; i += 1) {
                const el = els[i];

                // 端口的"连接点"图形（x6-port-body）是交互提示，不是图纸内容，跳过；
                // 但端口上的端子号文字（x6-port-label）有意义，继续导出。
                if (el.closest(".x6-port-body")) { out.skipped += 1; continue; }

                // 选择框 / 缩放手柄 / 吸附线等 widget 图层一律不导出。
                // 注意：真实类名形如 x6-widget-selection、x6-widget-transform，
                // 用 closest(".x6-widget-") 会按"类名完全等于"去匹配，永远匹配不到，
                // 必须用属性包含选择器。
                if (el.closest('[class*="x6-widget"]')) continue;
                if (el.closest(".x6-cell-tools")) continue;

                const tag = el.tagName.toLowerCase();
                // 线号底色框不导出，只保留其文字
                if (tag === "rect" && el.closest(".x6-edge-label")) continue;

                const cs = window.getComputedStyle(el);
                if (cs.display === "none" || cs.visibility === "hidden") continue;
                if (parseFloat(cs.opacity || "1") === 0) continue;
                if (cs.strokeOpacity === "0" && cs.fillOpacity === "0") continue;

                const strokeW = parseFloat(cs.strokeWidth || "1");
                const hasStroke = !!cs.stroke && cs.stroke !== "none" && strokeW > 0 && cs.strokeOpacity !== "0";
                const fillRaw = (cs.fill || "").toLowerCase();
                const hasFill = !!fillRaw && fillRaw !== "none" &&
                    fillRaw.indexOf("rgba(0, 0, 0, 0)") < 0 &&
                    fillRaw.indexOf("transparent") < 0 &&
                    cs.fillOpacity !== "0";

                if (tag !== "text" && !hasStroke && !hasFill) { out.skipped += 1; continue; }
                if (tag === "text" && !hasFill) { out.skipped += 1; continue; }

                const S = el.getScreenCTM ? el.getScreenCTM() : null;
                if (!S) { out.skipped += 1; continue; }
                const M = Cinv.multiply(S);

                const color = cadAciFromCss(hasStroke ? cs.stroke : cs.fill, isEdge ? 4 : 7);
                const sx = Math.hypot(M.a, M.b);
                const sy = Math.hypot(M.c, M.d);

                if (tag === "line") {
                    const p1 = applyM(M, parseFloat(el.getAttribute("x1")) || 0, parseFloat(el.getAttribute("y1")) || 0);
                    const p2 = applyM(M, parseFloat(el.getAttribute("x2")) || 0, parseFloat(el.getAttribute("y2")) || 0);
                    outList.push({ type: "LwPolyline", layer, color, closed: false, vertices: [p1, p2] });
                } else if (tag === "rect") {
                    const x = parseFloat(el.getAttribute("x")) || 0, y = parseFloat(el.getAttribute("y")) || 0;
                    const w = parseFloat(el.getAttribute("width")) || 0, h = parseFloat(el.getAttribute("height")) || 0;
                    if (w > 0 && h > 0) {
                        outList.push({
                            type: "LwPolyline", layer, color, closed: true,
                            vertices: [applyM(M, x, y), applyM(M, x + w, y), applyM(M, x + w, y + h), applyM(M, x, y + h)],
                        });
                    }
                } else if (tag === "circle") {
                    const cx = parseFloat(el.getAttribute("cx")) || 0, cy = parseFloat(el.getAttribute("cy")) || 0;
                    const r = parseFloat(el.getAttribute("r")) || 0;
                    if (r > 0) {
                        const skewed = Math.abs(M.b) > 1e-3 || Math.abs(M.c) > 1e-3;
                        if (!skewed && Math.abs(sx - sy) < 1e-3) {
                            outList.push({ type: "Circle", layer, color, center: applyM(M, cx, cy), radius: r * sx });
                        } else {
                            const pts = [];
                            for (let k = 0; k < 32; k += 1) {
                                const a = (k / 32) * Math.PI * 2;
                                pts.push(applyM(M, cx + r * Math.cos(a), cy + r * Math.sin(a)));
                            }
                            outList.push({ type: "LwPolyline", layer, color, closed: true, vertices: pts });
                        }
                    }
                } else if (tag === "ellipse") {
                    const ex = parseFloat(el.getAttribute("cx")) || 0, ey = parseFloat(el.getAttribute("cy")) || 0;
                    const rx = parseFloat(el.getAttribute("rx")) || 0, ry = parseFloat(el.getAttribute("ry")) || 0;
                    if (rx > 0 && ry > 0) {
                        const pts = [];
                        for (let k = 0; k < 32; k += 1) {
                            const a = (k / 32) * Math.PI * 2;
                            pts.push(applyM(M, ex + rx * Math.cos(a), ey + ry * Math.sin(a)));
                        }
                        outList.push({ type: "LwPolyline", layer, color, closed: true, vertices: pts });
                    }
                } else if (tag === "polyline" || tag === "polygon") {
                    const nums = (el.getAttribute("points") || "").trim().split(/[\s,]+/);
                    const pts = [];
                    for (let t = 0; t + 1 < nums.length; t += 2) {
                        pts.push(applyM(M, parseFloat(nums[t]) || 0, parseFloat(nums[t + 1]) || 0));
                    }
                    if (pts.length >= 2) {
                        outList.push({ type: "LwPolyline", layer, color, closed: tag === "polygon", vertices: pts });
                    }
                } else if (tag === "path") {
                    let len = 0;
                    try { len = el.getTotalLength(); } catch (e) { len = 0; }
                    if (!isFinite(len) || len <= 0) { out.skipped += 1; continue; }
                    const steps = Math.max(8, Math.min(240, Math.ceil(len / 3)));
                    const pts = [];
                    for (let s = 0; s <= steps; s += 1) {
                        const pt = el.getPointAtLength((len * s) / steps);
                        pts.push(applyM(M, pt.x, pt.y));
                    }
                    outList.push({ type: "LwPolyline", layer, color, closed: false, vertices: pts });
                } else if (tag === "text") {
                    const txt = (el.textContent || "").trim();
                    if (!txt) continue;
                    let bb = null;
                    try { bb = el.getBBox(); } catch (e) { bb = null; }
                    if (!bb || bb.height <= 0) { out.skipped += 1; continue; }

                    // ★ 字高取「字号」而不是 bbox 高度：
                    //   浏览器 text.getBBox() 含升部/降部，实测是字号的 1.07~1.14 倍
                    //   （Chrome：12px 字 → bbox 13.41）。直接拿 bbox 高度当 CAD 字高，
                    //   整张图纸的文字会被整体放大约 12%，这就是"导出 DWG 后字体太大"的根因。
                    //   注意字号在元素自身用户坐标系里度量，仍需乘 sy 换算到画布坐标。
                    let fontSize = parseFloat(cs.fontSize) || 0;
                    if (!isFinite(fontSize) || fontSize <= 0) fontSize = bb.height;
                    const h = Math.abs(fontSize * sy);
                    if (!isFinite(h) || h <= 0.2) { out.skipped += 1; continue; }

                    // ★ 锚点取「文字基线左端」，不是视觉包围盒左下角：
                    //   CAD TEXT 的插入点(10/20)就是基线起点，而 bbox 底边在基线之下
                    //   （含降部），拿它当锚点会让整行文字在 DWG 里向上偏移、双击也点不中。
                    //   X6 的 <text> 一定带 x/y（基线坐标），按 text-anchor 反推基线左端；
                    //   拿不到 x/y 才退化为 bbox 左下角（再扣掉约 20% 降部）。
                    let ax = parseFloat(el.getAttribute("x"));
                    let ay = parseFloat(el.getAttribute("y"));
                    if (!isFinite(ax) || !isFinite(ay)) {
                        ax = bb.x;
                        ay = bb.y + bb.height - fontSize * 0.2;
                    } else {
                        const ta = (cs.textAnchor || el.getAttribute("text-anchor") || "start").toLowerCase();
                        if (ta === "middle" || ta === "center") ax = ax - bb.width / 2;
                        else if (ta === "end") ax = ax - bb.width;
                    }
                    const anchorPoint = applyM(M, ax, ay);   // 基线左端
                    const rot = (Math.atan2(M.b, M.a) * 180) / Math.PI;
                    outList.push({
                        type: "Text",
                        layer: layer === window.CAD_EXPORT_LAYERS.SYMBOLS ? window.CAD_EXPORT_LAYERS.TEXT : layer,
                        // ★ 文字用 cadAciForText（带"CAD 黑底可读"闸门），不走图形那套映射：
                        //   图形可以是深灰/纯蓝的细线，文字不行 —— 读不出就是废图。
                        color: cadAciForText(cs.fill),
                        value: txt,
                        position: anchorPoint,
                        height: Math.round(h * 100) / 100,
                        rotation_deg: Math.round(rot * 100) / 100,
                    });
                }
            }
        };

        // ---- 逐 cell 收集（便于按元件类别分配图层）----
        graph.getNodes().forEach((node) => {
            const view = graph.findViewByCell(node);
            if (!view || !view.container) return;
            const d = (node.getData && node.getData()) || {};
            const typeName = d.symbolType || "";
            let layer = window.CAD_EXPORT_LAYERS.SYMBOLS;
            if (d.isFrame || /frame|sheet|a3|landscape|border|titleblock/i.test(typeName)) {
                layer = window.CAD_EXPORT_LAYERS.FRAME;
            } else if (typeof isBackgroundSymbol === "function" && isBackgroundSymbol(node)) {
                layer = window.CAD_EXPORT_LAYERS.BACKPLATE;
            }

            if (layer !== window.CAD_EXPORT_LAYERS.SYMBOLS) {
                collectFrom(view.container, layer, false);
                return;
            }

            // ★ 真元件：先收进自己的桶，后面整桶包成一个 BLOCK
            const bucket = [];
            collectFrom(view.container, layer, false, bucket);
            if (!bucket.length) return;
            nodeGroups.push({
                layer,
                label: (typeof getNodeLabelText === "function")
                    ? String(getNodeLabelText(node) || "")
                    : typeName,
                symbolType: typeName,
                entities: bucket,
            });
        });

        graph.getEdges().forEach((edge) => {
            const view = graph.findViewByCell(edge);
            if (!view || !view.container) return;
            collectFrom(view.container, window.CAD_EXPORT_LAYERS.WIRES, true);
        });

        if (!raw.length && !nodeGroups.length) return JSON.stringify(out);

        // ---- 统计边界（画布本地坐标）----
        let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
        const allRaw = raw.concat(...nodeGroups.map((g) => g.entities));
        allRaw.forEach((e) => {
            // 圆只存了圆心，包围盒必须把半径也算进去，否则靠边的大圆会被平移裁掉
            if (e.type === "Circle" && e.center) {
                const r = Number(e.radius) || 0;
                minX = Math.min(minX, e.center.x - r);
                maxX = Math.max(maxX, e.center.x + r);
                minY = Math.min(minY, e.center.y - r);
                maxY = Math.max(maxY, e.center.y + r);
                return;
            }
            const pts = e.vertices || (e.position ? [e.position] : []);
            pts.forEach((p) => {
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y;
                if (p.y > maxY) maxY = p.y;
            });
        });
        if (!isFinite(minX)) return JSON.stringify(out);

        // ---- 转换为 CAD 世界坐标：Y 翻转 + 平移到正象限 ----
        const PAD = 20;
        const conv = (p) => [
            Math.round((p.x - minX + PAD) * 1000) / 1000,
            Math.round((maxY - p.y + PAD) * 1000) / 1000,
        ];
        const r3 = (v) => Math.round(v * 1000) / 1000;

        // 单条图元 → CAD 坐标
        const toCad = (e) => {
            if (e.type === "LwPolyline") {
                return {
                    type: "LwPolyline", layer: e.layer, color: e.color, closed: !!e.closed,
                    vertices: e.vertices.map(conv),
                };
            }
            if (e.type === "Circle") {
                return {
                    type: "Circle", layer: e.layer, color: e.color,
                    center: conv(e.center), radius: r3(e.radius),
                };
            }
            return {
                type: "Text", layer: e.layer, color: e.color, value: e.value,
                position: conv(e.position), height: e.height,
                rotation_deg: -e.rotation_deg,       // Y 翻转后旋转方向取反
            };
        };

        // 块内图元：整体平移 -dx/-dy（块定义必须是相对坐标，基点由 INSERT 平移回来）
        const shift = (e, dx, dy) => {
            if (e.type === "LwPolyline") {
                return Object.assign({}, e, {
                    vertices: e.vertices.map((p) => [r3(p[0] - dx), r3(p[1] - dy)]),
                });
            }
            if (e.type === "Circle") {
                return Object.assign({}, e, {
                    center: [r3(e.center[0] - dx), r3(e.center[1] - dy)],
                });
            }
            return Object.assign({}, e, {
                position: [r3(e.position[0] - dx), r3(e.position[1] - dy)],
            });
        };

        // 一桶实体的包围盒（CAD 坐标；圆要把半径算进去）
        const bboxOf = (ents) => {
            let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
            ents.forEach((e) => {
                if (e.type === "Circle") {
                    const r = Number(e.radius) || 0;
                    x0 = Math.min(x0, e.center[0] - r); x1 = Math.max(x1, e.center[0] + r);
                    y0 = Math.min(y0, e.center[1] - r); y1 = Math.max(y1, e.center[1] + r);
                    return;
                }
                const pts = e.vertices || (e.position ? [e.position] : []);
                pts.forEach((p) => {
                    x0 = Math.min(x0, p[0]); x1 = Math.max(x1, p[0]);
                    y0 = Math.min(y0, p[1]); y1 = Math.max(y1, p[1]);
                });
            });
            return isFinite(x0) ? { x0, y0, x1, y1 } : null;
        };

        // 块名：ASCII 安全、唯一、带位号便于在 CAD 块列表里认出来
        const blockName = (seq, label, symbolType) => {
            const ascii = String(label || symbolType || "SYM")
                .replace(/[^\x20-\x7E]/g, "")
                .replace(/[^A-Za-z0-9_\-]/g, "")
                .slice(0, 32);
            return "ELEC_" + String(seq).padStart(4, "0") + (ascii ? "_" + ascii : "");
        };

        const finalEntities = [];
        const finalBlocks = [];
        let seq = 0;

        // 散图元（图框 / 底板 / 导线）
        raw.forEach((e) => finalEntities.push(toCad(e)));

        // 元件 → 块定义 + 块引用
        nodeGroups.forEach((g) => {
            const cadEnts = g.entities.map(toCad);
            const bb = bboxOf(cadEnts);
            if (!bb) return;
            seq += 1;
            const name = blockName(seq, g.label, g.symbolType);
            // 基点取包围盒中心：CAD 里选中块时夹点落在元件中央，最符合直觉
            const bx = r3((bb.x0 + bb.x1) / 2);
            const by = r3((bb.y0 + bb.y1) / 2);
            finalBlocks.push({
                name,
                layer: g.layer,
                base: [bx, by],
                entities: cadEnts.map((e) => shift(e, bx, by)),
            });
            finalEntities.push({
                type: "Insert",
                name,
                layer: g.layer,
                color: 7,                 // 块引用本体不显色（真正着色的是块内图元）
                position: [bx, by],
                rotation_deg: 0,          // 旋转/缩放已烘进块内坐标，这里必须是单位变换
                scale_x: 1,
                scale_y: 1,
            });
        });

        const counts = {};
        finalEntities.forEach((e) => { counts[e.layer] = (counts[e.layer] || 0) + 1; });

        out.entities = finalEntities;
        out.blocks = finalBlocks;
        out.bounds = {
            minX: Math.round(minX * 1000) / 1000,
            minY: Math.round(minY * 1000) / 1000,
            maxX: Math.round(maxX * 1000) / 1000,
            maxY: Math.round(maxY * 1000) / 1000,
        };
        out.counts = counts;
        return JSON.stringify(out);
    } catch (err) {
        console.error("CAD 几何导出失败:", err);
        out.error = String(err && err.message ? err.message : err);
        return JSON.stringify(out);
    } finally {
        // 恢复导出前被临时取消的选择
        if (restoreIds && restoreIds.length) {
            try { graph.select(restoreIds); } catch (e) { }
        }
    }
};


window.exportWireList = function () {
    const label = id => {
        const n = graph.getCellById(id);
        return n ? getNodeLabelText(n) : id;
    };
    const rows = graph
        .getEdges()
        .map(e => {
            const s = e.getSource(),
                t = e.getTarget();
            if (!s) return null;

            const fromStr = s.cell ? `${label(s.cell)}:${s.port || "in"}` : "悬空";
            // 目标端是空白坐标时，显示为 [外部/悬空]
            const toStr = t.cell ? `${label(t.cell)}:${t.port || "in"}` : `[开放端(${Math.round(t.x)},${Math.round(t.y)})]`;

            return {
                from: fromStr,
                wireNumber: e.data?.wireNumber || "",
                to: toStr,
            };
        })
        .filter(Boolean);
    return JSON.stringify(rows);
};

function getNodeLabelText(node) {
    // 内置/AI 临时元件的 label 存在 attrs.label.text 里；
    // CAD 导入元件没有这个 attrs 结构，回退用元件类型名兜底
    const attrs = node.getAttrs ? node.getAttrs() : node.attrs;
    // ★ 位号真源优先级：可见 label 文字 → data.label（分散式 PLC 点只写这里，如 "-A1/11.1"）
    //   → 符号类型兜底。以前直接回落 symbolType 会让所有分散式 DI 点共用同一个
    //   "PLC_Distributed_DI" 假位号，导线清单/关联参考/PLC I/O 提取全部分不清通道。
    return (attrs && attrs.label && attrs.label.text) || node.data?.label || node.data?.symbolType || node.id;
}

// 导出为 SVG 
window.exportDiagramToSvg = async function () {
    try {
        // 先清理框选蓝框，避免导出辅助框
        const selection = graph.getPlugin("selection");
        if (selection && typeof selection.cleanSelection === "function") {
            selection.cleanSelection();
        }

        const exportPlugin = graph.getPlugin("export");
        let svgStr = "";

        if (exportPlugin && typeof exportPlugin.toSVG === "function") {
            // 兼容 3.x 的回调与 Promise 两种模式
            await new Promise(resolve => {
                const res = exportPlugin.toSVG(
                    result => {
                        svgStr = result;
                        resolve();
                    },
                    {
                        preserveDimensions: true,
                        copyStyles: false,
                    },
                );
                // 如果返回的是 Promise
                if (res && typeof res.then === "function") {
                    res.then(r => {
                        if (r && typeof r === "string") svgStr = r;
                        resolve();
                    }).catch(resolve);
                }
            });
        }

        // 兜底保障：如果 export 插件序列化返回空，直接提取画布原生 SVG DOM！
        if (!svgStr || svgStr.trim().length < 50) {
            console.warn("[导出] 插件返回空，启用原生 SVG 提取兜底");
            const svgElem = graph.container.querySelector("svg.x6-graph-svg");
            if (svgElem) {
                const clone = svgElem.cloneNode(true);
                // 移除辅助工具层
                clone.querySelectorAll(".x6-graph-svg-tools, .x6-widget-selection-rubberband").forEach(el => el.remove());
                svgStr = new XMLSerializer().serializeToString(clone);
            }
        }

        postToHost({
            type: "diagramSvgExported",
            svg: svgStr || "",
        });
    } catch (err) {
        console.error("导出 SVG 失败:", err);
        postToHost({ type: "diagramSvgExported", svg: "" });
    }
};

// 导出为 PNG (支持高清渲染)
window.exportDiagramToPng = async function () {
    try {
        const selection = graph.getPlugin("selection");
        if (selection && typeof selection.cleanSelection === "function") {
            selection.cleanSelection();
        }

        const exportPlugin = graph.getPlugin("export");
        let dataUri = "";

        if (exportPlugin && typeof exportPlugin.toPNG === "function") {
            await new Promise(resolve => {
                const res = exportPlugin.toPNG(
                    result => {
                        dataUri = result;
                        resolve();
                    },
                    {
                        padding: 20,
                        backgroundColor: "#0A0E1A",
                        quality: 1,
                        copyStyles: false,
                    },
                );
                if (res && typeof res.then === "function") {
                    res.then(r => {
                        if (r && typeof r === "string") dataUri = r;
                        resolve();
                    }).catch(resolve);
                }
            });
        }

        // 兜底保障：若插件未生成，基于 SVG 快速转 Canvas 生成 PNG
        if (!dataUri || !dataUri.startsWith("data:image/png")) {
            console.warn("[导出] 插件生成 PNG 失败，启用 Canvas 渲染兜底");
            dataUri = await renderGraphToCanvasPng();
        }

        postToHost({
            type: "diagramPngExported",
            dataUri: dataUri || "",
        });
    } catch (err) {
        console.error("导出 PNG 失败:", err);
        postToHost({ type: "diagramPngExported", dataUri: "" });
    }
};

// 将 SVG 转为 PNG DataUri (解决 foreignObject 和跨域黑屏)
function renderGraphToCanvasPng() {
    return new Promise(resolve => {
        try {
            const svgElem = graph.container.querySelector("svg.x6-graph-svg");
            if (!svgElem) return resolve("");

            const bbox = graph.getContentBBox(); // 获取所有元件的真实包围盒
            const padding = 30;
            const x = Math.max(0, bbox.x - padding);
            const y = Math.max(0, bbox.y - padding);
            const w = bbox.width + padding * 2;
            const h = bbox.height + padding * 2;

            const clone = svgElem.cloneNode(true);
            clone.setAttribute("viewBox", `${x} ${y} ${w} ${h}`);
            clone.setAttribute("width", w);
            clone.setAttribute("height", h);
            clone.style.backgroundColor = "#0A0E1A";

            const svgString = new XMLSerializer().serializeToString(clone);
            const img = new Image();
            const svgBlob = new Blob([svgString], { type: "image/svg+xml;charset=utf-8" });
            const url = URL.createObjectURL(svgBlob);

            img.onload = function () {
                const canvas = document.createElement("canvas");
                canvas.width = w;
                canvas.height = h;
                const ctx = canvas.getContext("2d");
                ctx.fillStyle = "#0A0E1A";
                ctx.fillRect(0, 0, w, h);
                ctx.drawImage(img, 0, 0);
                URL.revokeObjectURL(url);
                resolve(canvas.toDataURL("image/png"));
            };
            img.onerror = function () {
                URL.revokeObjectURL(url);
                resolve("");
            };
            img.src = url;
        } catch (e) {
            console.error("Canvas 渲染失败:", e);
            resolve("");
        }
    });
}

// ★ 批量应用 PLC 信号（宿主把 OnSignalStateChanged 按 200ms 节流后整批推入）
//   list: [{ id: "元件ID", active: true|false }, ...]
//   返回 { applied } 供宿主日志/断言。
/**
 * ★ 2026-10-25 用户要求「整个链路都高亮」：不再只点亮映射到的元件，
 *   而是沿导线**传播**（元件 → 相连导线 → 相邻元件 → …，最多 MAX_HOPS 跳），
 *   这样 QF1 / FR1 / 线圈 / 辅助触点 / 电机 只要在通电路径上就自动亮。
 *   · 每批信号先**全图清空**再重算（避免"某元件失电把共享导线摘掉、另一端仍带电"的残留问题）
 *   · MAX_HOPS=3 ≈ 元件-线-元件-线-元件，足以覆盖一条串联支路，又不会把整张图点亮
 */
// ★ 设备位号提取：'KM1 线圈' → 'KM1'、'FR1 95/96' → 'FR1'、'QF1' → 'QF1'
//   用途：同一接触器的「主触点 / 辅助触点 / 线圈」在图上互不相连（电气上不接线），
//   但它们属于同一台设备 —— 线圈得电时主触点也应视为动作，主回路才能一起点亮。
window.__deviceTag = function (cell) {
    try {
        const d = (cell && cell.getData && cell.getData()) || {};
        const lb = String(d.label || d.tag || "").trim();
        if (!lb) return "";
        const m = lb.match(/^([A-Za-z]{1,3}\d{1,3}[A-Za-z]?)/);
        return m ? m[1].toUpperCase() : "";
    } catch (e) { return ""; }
};

/**
 * ★ 断路器/隔离开关 手动合闸 / 分闸（不接 PLC 的手动元件）
 *   合闸：触刀竖直（l1..l3 x2=x1, y2=45）+ 下游通电
 *   分闸：触刀倾斜（x2=x1+14, y2=30，断口清晰）+ 下游断电
 */
// ══════════════════════════════════════════════════════════════════════════
//  ★ 2026-10-25 手动电路仿真（本 demo 无 PLC I/O，全靠手动操作）
//    QF 合闸 → SB1 启动（自锁）→ KM 线圈得电 → 主触点闭合 → 电机转
//    SB2 停止（常闭，按下即断开）→ 线圈失电 → 全停
// ══════════════════════════════════════════════════════════════════════════
// ★ 2026-10-25 用户定版：按钮状态**按元件各自记录**（旧实现用全局 sb1/sb2，
//   同型按钮会互相影响：按 SB1 连 SB2 一起变）。sb1/sb2 改为从逐元件状态**派生**。
window.__manual = { qf: false, sb1: false, sb2: false, kmOn: false, pressed: {}, position: {}, frTripped: false };
/**
 * ★★★ 2026-10-28：**每轮绘制定稿后的线圈通电表**（cellId → true/false）。
 *   触点/主触点判"线圈有没有电"只能看它，不能看视图 class ——
 *   class 在绘制过程中会出现"先亮后撤"的中间态（受控电源点先点亮、enforce 再撤），
 *   触点若回头看 class 就会跟着假亮（用户报「FR1 动作后 KM1 触点依然高亮」）。
 *   写入点：paintNode（点亮）/ __enforceBlockedPaths（撤色）/ clearAll（清空）。
 */
window.__coilLive = {};

/**
 * ★★★ 2026-10-28：`__manual.frTripped` 历史上被写成两种形态 ——
 *   右键菜单写 `true/false`（布尔），`__applyRuntimeState` 写 `{ <cellId>: true }`（对象）。
 *   而 `!!{}` 恒为 true ⇒ 加载过 runtime-state 之后 running 永远 false（触点全不闭合）；
 *   反过来某些路径读不到 ⇒ running 永远 true（FR 动作后触点照样高亮）。
 *   这里统一成**按元件/位号查询**，并把旧布尔形态当"全部动作"兼容。
 */
window.__frTrippedAny = function () {
    const m = window.__manual && window.__manual.frTripped;
    if (m === true) return true;
    if (!m || typeof m !== "object") return false;
    return Object.keys(m).some(function (k) { return !!m[k]; });
};
window.__frTrippedOf = function (cell) {
    const m = window.__manual && window.__manual.frTripped;
    if (m === true) return true;
    if (!m || typeof m !== "object") return false;
    if (!cell) return window.__frTrippedAny();
    const id = String((cell && cell.id) || cell);
    if (m[id]) return true;
    const tag = window.__deviceTag ? window.__deviceTag(cell) : "";
    if (tag && m["tag:" + tag]) return true;
    // ★★★ 2026-10-28 用户报障「FR1 动作后线圈仍高亮、FR1 辅助触点不同步」：
    //   右键只在 `frTripped[FR 主极 cellId]` 上登记，而查询方是 **95/96 辅助触点** /
    //   KM 触点（不同 cell）⇒ 按 id 查必然 miss ⇒ FR 常闭被判"未动作" ⇒ 回路仍通。
    //   ⇒ 按**位号**反查：登记的元件若与本元件同设备（FR1）即视为同一台热继动作。
    const t = String(((cell && cell.getData && cell.getData()) || {}).symbolType || "");
    for (const k of Object.keys(m)) {
        if (!m[k] || k.indexOf("tag:") === 0) continue;
        const c2 = (typeof graph !== "undefined" && graph.getCellById) ? graph.getCellById(k) : null;
        if (!c2) continue;
        const t2 = String(((c2.getData && c2.getData()) || {}).symbolType || "");
        if (!/FR_|Thermal/i.test(t2)) continue;
        const tg2 = window.__deviceTag ? window.__deviceTag(c2) : "";
        if (tag && tg2 === tag) return true;
    }
    // 兜底：本元件自身就是热继部件，且本页确有热继动作 ⇒ 视为动作（单热继工程）
    if (/FR_Thermal|ThermalRelay|FR_Contact/i.test(t))
        return Object.keys(m).some(function (k) { return !!m[k]; });
    return false;
};

/** 按钮种类：momentary=普通按钮（只有"按下"，自动弹回）/ latch=自锁+急停（按下/松开）/ rotary=旋转按钮（自动/手动/停止） */
window.__btnKindOf = function (cell) {
    const t = String((((cell && cell.getData && cell.getData()) || {}).symbolType) || "");
    if (/Button_EStop/i.test(t)) return "latch";
    if (/Switch_Selector/i.test(t)) return "rotary";
    if (/Button_NO|Button_NC|^Button_|^SB_/i.test(t)) return "momentary";
    return "";
};

/** 该按钮当前是否处于按下态（逐元件）。 */
window.__btnPressed = function (cell) {
    return !!(cell && window.__manual.pressed && window.__manual.pressed[String(cell.id)]);
};

/** 设置按下态（逐元件），并同步派生 sb1/sb2。 */
window.__setBtnPressed = function (cell, on) {
    if (!cell) return;
    window.__manual.pressed[String(cell.id)] = !!on;
    window.__refreshButtonRoles();
};

/**
 * ★ 2026-10-25 用户报障「任何一个开关闭合都会影响另一个」：
 *   `__manual.qf` 原来是**全局单值**，setSwitchClosed 直接 `qf = closed` ——
 *   多路断路器/隔离开关时，分掉任意一路就把"总闸状态"整盘改掉（等于互相牵连）。
 *   现在 qf 改为**由所有开关的 closed 派生**：只要有一路合闸，qf 即为 true。
 */
window.__isSwitchType = function (cell) {
    const t = String((((cell && cell.getData && cell.getData()) || {}).symbolType) || "");
    return /Breaker|QF_|QS_|Fuse|Switch_QS|Switch_Selector/i.test(t);
};

window.__refreshSwitchRoles = function () {
    let anyClosed = false, total = 0;
    (graph.getNodes() || []).forEach(function (n) {
        if (!window.__isSwitchType(n)) return;
        total++;
        // ★★ 2026-10-27 用户报障「页7不高亮」的真因之一：
        //   旧写法只认 `closed === true`，而图纸里断路器**通常没有 closed 字段**
        //   （未操作过）⇒ anyClosed=false ⇒ __manual.qf=false ⇒ applyManualState 直接
        //   返回「QF 分闸」，整页只剩电源侧亮、下游与线圈全灭。
        //   语义修正：**没有显式 closed=false 就视为合闸**（图纸默认是在合闸位置画的）。
        if ((((n.getData && n.getData()) || {}).closed) !== false) anyClosed = true;
    });
    // 无开关的页面不该被"总闸"卡住（否则 24V 分配这类页永远点不亮负载）
    window.__manual.qf = (total === 0) ? true : anyClosed;
    return window.__manual.qf;
};

/** 由逐元件状态派生 sb1/sb2（供启保停的 kmOn 逻辑使用）。 */
window.__refreshButtonRoles = function () {
    let no = false, nc = false;
    (graph.getNodes() || []).forEach(function (n) {
        if (!window.__btnPressed(n)) return;
        const t = String(((n.getData && n.getData()) || {}).symbolType || "");
        if (/Button_NO/i.test(t)) no = true;
        else if (/Button_NC|Button_EStop/i.test(t)) nc = true;
    });
    window.__manual.sb1 = no;
    window.__manual.sb2 = nc;
};

/** 找出图上各角色元件（按 symbolType） */
window.__manualRoles = function () {
    const r = { coils: [], mains: [], aux: [], sb1: [], sb2: [], motors: [], breakers: [], frs: [], terminals: [] };
    (graph.getNodes() || []).forEach(function (n) {
        const d = (n.getData && n.getData()) || {};
        const t = String(d.symbolType || "");
        const lb = String(d.label || "");
        if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(t)) r.coils.push(n);
        else if (/KM_Contactor_Main|Contactor_Main/i.test(t)) r.mains.push(n);
        else if (/KM_Contact_|KA_Contact_/i.test(t)) r.aux.push(n);
        else if (/Button_NO/i.test(t) || /启动/.test(lb)) r.sb1.push(n);
        else if (/Button_NC|Button_EStop/i.test(t) || /停止/.test(lb)) r.sb2.push(n);
        else if (/Motor/i.test(t)) r.motors.push(n);
        else if (/Breaker|QF_|QS_|Fuse/i.test(t)) r.breakers.push(n);
        else if (/FR_Thermal|FR_Contact/i.test(t)) r.frs.push(n);
        else if (/^Terminal/i.test(t)) r.terminals.push(n);
    });
    return r;
};

/**
 * 把按钮触点画成"按下"的样子。
 * ★ 2026-10-25 用户报障「激活时图形符号错误」：旧实现一律改 moving/y2，
 *   而 Button_NO 的动触点是 **line(30,42 → 17,18)** —— 改 y2 只会把它水平拽平，
 *   根本不是"闭合"；Button_NC 的动触点叫 **blade**，压根没被处理。
 *   现在按符号逐一给**正确几何**：
 *     Button_NO：松开 斜张 (30,42→17,18) / 按下 竖直闭合 (30,42→30,18)
 *     Button_NC：松开 闭合 blade(20,40→27,15) / 按下 弹开 (20,40→33,24)
 *     Button_EStop：松开 闭合 blade(15,25→33,35) / 按下 弹开 (15,25→33,20)
 */
window.__paintButton = function (cell, pressed) {
    const t = String(((cell.getData && cell.getData()) || {}).symbolType || "");
    try {
        if (/Button_NO/i.test(t)) {
            cell.setAttrByPath("moving/x2", pressed ? 30 : 17);
            cell.setAttrByPath("moving/y2", 18);
        } else if (/Button_NC/i.test(t)) {
            cell.setAttrByPath("blade/x2", pressed ? 33 : 27);
            cell.setAttrByPath("blade/y2", pressed ? 24 : 15);
        } else if (/Button_EStop/i.test(t)) {
            cell.setAttrByPath("blade/x2", 33);
            cell.setAttrByPath("blade/y2", pressed ? 20 : 35);
        }
    } catch (e) { }
    try { window.setCellViewClass(cell, "cell-btn-pressed", pressed); } catch (e) { }
};

/** 按当前手动状态重算整图（自锁逻辑：kmOn 由 SB1/SB2 改变，掉电/分闸时才清零） */
// ══════════════════════════════════════════════════════════════════════════
//  ★ 两种工作模式（2026-10-25 用户定版）
//    "MANUAL" 手动模式：右键按下按钮 / 合闸断路器（本 demo 无 PLC I/O）
//    "PLC"    PLC 模式：在 PLC 通讯面板操作变量（SB/KM 由 PLC 信号驱动）
//    断路器（QF）在两种模式下都手动合闸
// ══════════════════════════════════════════════════════════════════════════
window.__mode = "MANUAL";
/** 当前图纸是否含 PLC 分布式 I/O 触点（用于自动区分「PLC 图」与「手动图」）。 */
window.__hasPlcIo = function () {
    try {
        return (graph.getNodes() || []).some(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            return /PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(t);
        });
    } catch (e) { return false; }
};
window.setDiagramMode = function (m) {
    window.__mode = (String(m).toUpperCase() === "PLC") ? "PLC" : "MANUAL";
    return window.__mode;
};

// ══════════════════════════════════════════════════════════════════════════
//  ★ 2026-10-25 物理通断传播（用户三连报障的公共根因）
//    报障① QF 分闸再合闸后电路不通，得去 PLC 面板按一次停止才激活
//    报障② SB1 松开后电路不激活（SB1 本是非自锁按钮）
//    报障③ 按钮/断路器状态没同步给 PLC（UI 改了 PLC 不知道）
//
//  旧模型的病根：把"带电"和"线圈得电(kmOn)"绑成一个全或无的开关 ——
//  QF 合闸后主回路依旧不亮（要等 kmOn），而面板 200ms 一次的重绘又会用
//  PLC 信号表整图清空，于是"必须去面板动一下"才亮。
//
//  新模型：**电源侧 → 沿导线传播 → 遇不导通元件为止**（物理事实，永远成立）；
//  PLC/手动信号只负责"线圈/电机/触点"这一层。两个方向各管一段，互不清除。
// ══════════════════════════════════════════════════════════════════════════

/** 元件当前是否导通（电源能否穿过它继续传播）。 */
/**
 * ★ 2026-10-26 跨页电位总闸（用户报障「QF0 没合闸后续导线、元件却高亮」）：
 *   中断点跨页传递电源，但每页画布独立 —— 页1 的 QF0 分闸，页3 的中断点仍无条件当电源，
 *   24V 控制回路（经页2 PSU）与 380V 主回路全亮。语义修正：**任一断路器未合闸 ⇒
 *   主电位（非 PE）的中断点不当电源起点**（PSU 也来自主电位，24V 跟随断电）。
 *   状态记在 __switchStates（全局，跨页共享；loadDiagram 不重置 —— 合闸状态跨页有效）。
 */
window.__switchStates = window.__switchStates || {};

/**
 * ★★★ 2026-10-28 用户定版「**触点依据线圈**」：
 *   接触器/继电器的触点（主触点、13-14 辅助、自锁 Aux）是否闭合，唯一依据是
 *   **同一设备标识符的线圈是否真的通电**（即线圈已被电流点亮），而不是"PLC 位=1"
 *   或"锁存位 kmOn 还是 true"。
 *   旧实现只看 `running = kmOn || __plcRunning` ⇒ 用户实测「KM1 线圈没电，触点却高亮」，
 *   甚至主回路跟着假带电（PLC 推 1 但 DQ 通道/上游已断）。
 *
 *   · 找到同设备线圈且视图已就绪 ⇒ 返回 true/false（线圈亮=吸合）
 *   · 找不到线圈 / 视图未就绪 ⇒ 返回 null（调用方退回 running，保持旧图纸兼容）
 */
window.__coilEnergized = function (cell) {
    try {
        if (!cell || !graph) return null;
        const tag = window.__deviceTag ? window.__deviceTag(cell) : "";
        if (!tag) return null;
        const coils = (graph.getNodes() || []).filter(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!/Coil/i.test(t)) return false;
            return (window.__deviceTag(n) || "") === tag;
        });
        if (!coils.length) return null;
        // 同设备多线圈（少见）：任一通电即吸合
        let lit = false, anyView = false;
        coils.forEach(function (c) {
            // ★★★ 2026-10-28（用户报障「FR1 动作后 KM1 触点依然高亮」）：
            //   视图 class 是**本轮绘制过程中的中间态**——线圈可能先被"受控电源点"点亮，
            //   再由 __enforceBlockedPaths 撤色（FR 串在回流侧/主极断开）。此时若触点回头看
            //   class，就会看到"上一刻的亮" ⇒ 触点/主触点跟着假亮、反馈回路整条绿。
            //   ⇒ 以 `__coilLive`（每轮绘制后**定稿**的线圈通电表）为准，class 只作兜底。
            const live = window.__coilLive || {};
            if (Object.prototype.hasOwnProperty.call(live, String(c.id))) {
                anyView = true;
                if (live[String(c.id)]) lit = true;
                return;
            }
            const v = graph.findViewByCell(c);
            if (!v || !v.container) return;
            anyView = true;
            if (String(v.container.getAttribute("class") || "").indexOf("cell-live-energized") >= 0) lit = true;
        });
        return anyView ? lit : null;
    } catch (e) { return null; }
};

/**
 * ★★★ 2026-10-28 用户报障「PLC 没输出，指示灯却亮了」：
 *   `__propagatePower` 从 24V 出发时把 **PLC 输出模块当成永远导通**的元件，
 *   电流于是"穿过"模块直接点亮下游的灯 —— 但输出通道=0 时模块内部是不通的。
 *
 * 返回：true = 该模块有通道位为 1；false = 有位数据但全为 0；
 *       null = 该模块没有任何通道位数据（未映射/未轮询）⇒ 调用方按"直通"处理，不劣化旧图纸。
 */
window.__channelBitOf = function (mod) {
    try {
        if (!mod || !mod.getPorts) return null;
        const st = window.__plcSignalState || {};
        const keys = Object.keys(st);
        if (!keys.length) return null;
        const ports = mod.getPorts() || [];
        const chans = [];
        ports.forEach(function (p) {
            const tx = String((((p.attrs || {}).text || {}).text) || "").trim().toUpperCase();
            if (tx) chans.push(tx);
        });
        if (!chans.length) return null;
        let known = false, on = false;
        keys.forEach(function (k) {
            const ku = String(k).trim().toUpperCase();
            chans.forEach(function (ch) {
                if (ku === ch || (ku.length > ch.length && ku.slice(-(ch.length + 1)) === "." + ch)) {
                    known = true;
                    if (st[k] === true) on = true;
                }
            });
        });
        return known ? on : null;
    } catch (e) { return null; }
};

window.__isConducting = function (cell) {
    try {
        const d = (cell.getData && cell.getData()) || {};
        const t = String(d.symbolType || "");
        // ★★★ 2026-10-28 用户定版「触点依据线圈」的另一半：
        //   热继动作（过载跳闸）⇒ 线圈回路必然断开 ⇒ 接触器释放 ⇒ 线圈与全部触点都不导通。
        //   旧实现只让 FR 触点断开，`running` 仍按 kmOn/PLC 位成立 ⇒ 用户看到
        //   「KM1 线圈没电，触点却高亮」（触点被判定为"线圈已吸合"）。
        const frTripped = window.__frTrippedAny ? window.__frTrippedAny() : false;
        const running = !frTripped && (!!window.__manual.kmOn || !!window.__plcRunning);
        // ★ 2026-10-25：开关类统一用 __isSwitchType（含 Switch_QS / Switch_Selector，
        //   旧正则 /QS_/ 漏掉了 "Switch_QS" 这类写法 ⇒ 旋转开关永远"导通"）。
        if (window.__isSwitchType && window.__isSwitchType(cell)) return d.closed === true;
        if (/Button_NO/i.test(t)) return window.__btnPressed(cell);               // 常开按钮：按下才通
        if (/Button_NC|Button_EStop/i.test(t)) return !window.__btnPressed(cell); // 常闭按钮：按下即断
        // ★ 2026-10-26 用户报障「热继电器的辅助触点没有高亮」：
        //   热继辅助触点是**独立于接触器**的：正常运行时常闭触点是闭合的（电流流过 ⇒ 应该高亮），
        //   只有热继**动作（过载跳闸）**才断开。旧实现把 FR_Contact_NC 跟 running 绑定 ⇒
        //   电机一运行这个触点反而被判成断开，既不亮也把输出支路切断。
        if (/FR_Contact|FR_Thermal|ThermalRelay/i.test(t)) {
            const tripped = window.__frTrippedOf ? window.__frTrippedOf(cell) : false;
            if (/FR_Contact_NO/i.test(t)) return tripped;      // 常开辅助触点：动作才闭合
            return !tripped;                                    // 常闭触点 / 热继主极：未动作即通
        }
        // ★★★ 2026-10-28 用户报障「PLC 没输出，指示灯却亮了」：
        //   主 BFS 是**无向**的，0V 网络（Corner/TNode 默认导通）会把电流"反向"送到灯的 X2 侧，
        //   于是输出通道=0 时灯照样进 liveNodes。铁律 62：**N/0V/PE 是电流终点，不是通路**。
        //   ⇒ 这类电位图元一律不导通（回流干线由独立的受限 BFS 负责流动着色，不受影响）。
        if (/Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint|InterconnectionPoint/i.test(t)) {
            const lb = window.__potentialLabelOf ? window.__potentialLabelOf(cell) : "";
            if (/^(N|0V|-24V|M24|24VCOM|PE)$/i.test(lb) || /PE|地|EARTH/i.test(lb)) return false;
            return true;
        }
        // ★★★ 2026-10-28「输入结束是 PLC 输入 IO，输出开始是 PLC 输出 IO」：
        //   输入模块是**电流终点**（采样端，不导电）；输出模块是**受控电源点**（通道=1 才通）。
        if (/PLC_Distributed_DI|PLC_Input|PLC_CPU/i.test(t)) return false;
        if (/PLC_Distributed_DQ|PLC_Output/i.test(t)) {
            const bit = window.__channelBitOf(cell);
            return (bit === null) ? true : bit;      // 无映射数据 ⇒ 直通（不劣化旧图纸）
        }
        // 线圈**自身**：由驱动位 / 拓扑锁存决定（它不能依据自己，否则自锁死循环）
        if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(t)) return running;
        // ★★★ 触点依据线圈（用户 2026-10-28）：同设备线圈真的通电才闭合。
        //   coilLit === null（无同设备线圈 / 视图未就绪）时退回 running，保持旧图纸兼容。
        const coilLit = window.__coilEnergized(cell);
        const eff = (coilLit === null) ? running : coilLit;
        if (/KM_Contact_NC|KA_Contact_NC/i.test(t)) return !eff;
        if (/KM_Contactor_Main|KM_Contact_NO|KA_Contact_NO/i.test(t)) return eff;
        // ★ 2026-10-26 用户报障「SB1 断开底部仍高亮」根因①：KM_Aux_LADNxx 辅助触点漏判定
        //   ⇒ 落到"默认直通"→ KM1 未吸合时自锁触点仍导通，电流绕自锁支路灌到汇合点。
        //   LADN02=双常开（自锁）→ 随吸合导通；LADN11/LADN20=含常闭（互锁用）→ 吸合即断。
        if (/KM_Aux_|KA_Aux_/i.test(t)) {
            if (/LADN11|LADN20/i.test(t)) return !eff;
            return eff;
        }
        return true;    // 端子 / 热继 / 电位点 / 母线 / 其它：默认直通
    } catch (e) { return true; }
};

/** 从电源点（电位定义点 / 母线）沿导线传播；遇不导通元件停在它的进线侧。 */
/**
 * ★ 2026-10-25（用户报障：输出模块/线圈一直不亮）：
 *   PLC 映射表里的 NodeId 可能是**位号**（如 `km1`），而画布元件的 id 是 `kmc`
 *   —— 直接 getCellById 拿不到 ⇒ 该位永远不点亮/不写回。这里加**位号兜底解析**：
 *   `km1` ↔ 标签 "KM1 线圈"，`sb1` ↔ "SB1 启动"。
 */
/**
 * ★ 2026-10-28 信号标识 v1 核心：按「位号.端子」精确命中（区分同设备多部件）。
 *   - 入参 "KM1.A1" → 找 label=="KM1" 且端口集合含 "A1" 的元件，唯一命中；
 *   - 0 命中 = 未绑定；≥2 命中 = 冲突（都返回 null，由调用方告警）；
 *   - 端口匹配用端口 id（IEC 端子标记，如 A1/A2/13/14/95/96），绝不用加权猜。
 *   相比旧 __resolveSignalCell（位号加权猜，线圈+4），这里靠端子天然区分：
 *   KM1.A1=线圈 / KM1.13=反馈常开 / KM1.L1=主触点，不再需要"猜谁优先级高"。
 */
/**
 * ★★★ 2026-10-28 用户定版「**信号映射只映射 PLC IO 通道**」：
 *   左侧 = UI 中的**通道地址**（就是 PLC 模块端口上印的文字，如 Q0.0 / Q0.1 / I0.2），
 *   右侧 = PLC 实际地址（如 DB1.DBX0.0）。
 *   不再按元件位号（km1 / sb1）映射 —— 位号在多通道/反馈场景必然歧义。
 *
 *   本函数建立"通道地址 → {模块, 端口}"索引，供着色与写值共用。
 */
window.__channelIndex = function () {
    const idx = new Map();
    try {
        (graph.getNodes() || []).forEach(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!/PLC_/i.test(t)) return;
            (n.getPorts ? n.getPorts() : []).forEach(function (p) {
                const tx = String((((p.attrs || {}).text || {}).text) || "").trim().toUpperCase();
                // 通道地址形态：Q0.0 / I0.1 / M10.0 / QW2 / DB1.DBX0.0
                if (!/^[IQM]\d|^DB\d+\./.test(tx)) return;
                const hit = { mod: n, port: String(p.id), type: t };
                // 键 ①「位号.连接点代号」（用户定版写法，如 PLC1.I0.0）
                const tag = String(((n.getData && n.getData()) || {}).label || "").trim().toUpperCase();
                if (tag) {
                    const k2 = tag + "." + tx;
                    if (!idx.has(k2)) idx.set(k2, []);
                    idx.get(k2).push(hit);
                }
                // 键 ② 纯通道地址（兼容只填 Q0.0 的旧数据）
                if (!idx.has(tx)) idx.set(tx, []);
                idx.get(tx).push(hit);
            });
        });
    } catch (e) { }
    return idx;
};

/**
 * ★★★ 2026-10-28 用户设计定版：**PLC 是一个设备（设备标识符 A1）**，分布式 IO 模块
 *   （DI/DQ，符号各自 label 为 PLC-DI2 / PLC-DQ1 / U21 …）只是它的一部分。
 *   因此通道寻址统一写「**A1.<通道地址>**」（A1.Q0.0 / A1.I0.2），
 *   **不按模块符号的 label 分隔**。
 *
 *   本函数解析规则：
 *     ① 精确命中（位号.通道 / 纯通道）
 *     ② 找不到 ⇒ 去掉第一段（设备标识符），用**通道地址**在整页匹配
 *        （同一设备内通道地址唯一：Q0.0 / I0.2）；命中多个则该地址有歧义，返回空。
 */
window.__lookupChannel = function (key) {
    try {
        const k = String(key || "").trim().toUpperCase();
        if (!k) return [];
        const idx = window.__channelIndex ? window.__channelIndex() : new Map();
        // ① 精确
        if (idx.has(k)) {
            const hit = idx.get(k);
            // 去掉"纯通道"重复登记的同一个模块
            return hit.filter(function (h, i) {
                return hit.findIndex(function (x) { return String(x.mod.id) === String(h.mod.id) && String(x.port) === String(h.port); }) === i;
            });
        }
        // ② 剥设备标识符：A1.Q0.0 → Q0.0（通道地址自身含点，按"第一段之后"取）
        const parts = k.split(".");
        if (parts.length >= 3) {
            const cand = parts.slice(1).join(".");
            if (idx.has(cand)) {
                const hit = idx.get(cand);
                return hit.filter(function (h, i) {
                    return hit.findIndex(function (x) { return String(x.mod.id) === String(h.mod.id) && String(x.port) === String(h.port); }) === i;
                });
            }
        }
        return [];
    } catch (e) { return []; }
};

/**
 * ★★★ 2026-10-28 用户报障「PLC 面板能控制 PLC、PLC 程序改值面板也同步，但画布这边不动」
 *   根因：**画布 ↔ PLC 的写回链路还在用"元件 id"寻址**（`sb1` / `qf1`），
 *   而映射表自铁律 106 起只存**通道地址**（`A1.I0.0`）⇒ 宿主查不到映射，
 *   日志里就是 `[PlcWrite] SKIP no mapping: sb1=True` / `已按画布开关状态同步 0 个输入位`。
 *   PLC 面板走的是地址直连，所以面板一切正常 —— 断层只在画布这一侧。
 *
 *   本函数：**元件 → 它所在的那条 PLC 通道**（`{sig:"A1.I0.0", ch:"I0.0", dev:"A1", mod, kind}`）。
 *   沿无源件（端子/拐角/T/母线/电位点/中断点）走 BFS ≤6 跳，撞到 PLC 模块即读
 *   模块 label（=设备标识符 A1）+ 端口文字（=通道地址 I0.0）拼出通道键。
 */
window.__channelOfCell = function (cellOrId) {
    try {
        if (!graph) return null;
        const start = (cellOrId && cellOrId.getData) ? cellOrId
            : (graph.getCellById ? graph.getCellById(String(cellOrId)) : null);
        if (!start) return null;
        const MOD = /PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i;
        const PASSTHRU = /Terminal|TNode|Corner|Jumper|Cross|Busbar|Potential|Connection|Separator|InterruptionPoint|InterconnectionPoint/i;
        const chanOfModule = function (mod) {
            const d2 = (mod.getData && mod.getData()) || {};
            const dev2 = String(d2.label || "").trim();
            const chans2 = (mod.getPorts ? mod.getPorts() : []).map(function (p) {
                return String((((p.attrs || {}).text || {}).text) || "").trim();
            }).filter(function (x) { return !!x; });
            const ch2 = chans2[0] || "";
            if (!ch2) return null;
            const t2 = String(d2.symbolType || "");
            return {
                mod: String(mod.id), dev: dev2, ch: ch2,
                sig: dev2 ? (dev2 + "." + ch2) : ch2,
                kind: /_DQ|PLC_Output/i.test(t2) ? "DQ" : "DI"
            };
        };
        // 起点本身就是模块 ⇒ 直接返回它自己的通道（宿主兜底查询常这么用）
        if (MOD.test(String(((start.getData && start.getData()) || {}).symbolType || ""))) return chanOfModule(start);
        const seen = new Set([String(start.id)]);
        let frontier = [start], hops = 0;
        while (frontier.length && hops++ < 6) {
            const next = [];
            for (const cur of frontier) {
                const es = graph.getConnectedEdges(cur) || [];
                for (const e of es) {
                    if (!e) continue;
                    const other = (String(e.getSourceCellId()) === String(cur.id)) ? e.getTargetCell() : e.getSourceCell();
                    if (!other || seen.has(String(other.id))) continue;
                    seen.add(String(other.id));
                    const t = String(((other.getData && other.getData()) || {}).symbolType || "");
                    if (MOD.test(t)) {
                        const r = chanOfModule(other);
                        if (r) return r;      // 该模块没填通道地址 ⇒ 继续找（别整个放弃）
                        continue;
                    }
                    if (PASSTHRU.test(t)) next.push(other);
                }
            }
            frontier = next;
        }
        return null;
    } catch (e) { return null; }
};

/**
 * 通道 → 该通道上的**操作元件**（按钮 / 断路器 / 旋转开关 / 熔断器）。
 * 用途：宿主问"这条输入通道现在在画布上是按下还是松开"，画布上点它又要写回 PLC。
 */
window.__switchForChannel = function (sig) {
    try {
        const hits = (window.__lookupChannel ? window.__lookupChannel(sig) : []) || [];
        if (!hits.length) return null;
        const mod = hits[0].mod;
        if (!mod) return null;
        const SW = /Button_|Breaker|QF_|QS_|Switch_|Fuse/i;
        // ★ 只穿"纯导体"：触点/热继**不穿**（它们不是操作元件）。
        //   否则反馈通道（KM1 13-14 → I0.2）会一路走到电源侧，把断路器误当成本通道的开关。
        const PASSTHRU = /Terminal|TNode|Corner|Jumper|Cross|Busbar|Potential|Connection|Separator|InterruptionPoint|InterconnectionPoint/i;
        const seen = new Set([String(mod.id)]);
        let frontier = [mod], hops = 0;
        while (frontier.length && hops++ < 4) {
            const next = [];
            for (const cur of frontier) {
                const es = graph.getConnectedEdges(cur) || [];
                for (const e of es) {
                    if (!e) continue;
                    const other = (String(e.getSourceCellId()) === String(cur.id)) ? e.getTargetCell() : e.getSourceCell();
                    if (!other || seen.has(String(other.id))) continue;
                    seen.add(String(other.id));
                    const t = String(((other.getData && other.getData()) || {}).symbolType || "");
                    if (SW.test(t)) return other;
                    if (PASSTHRU.test(t)) next.push(other);
                }
            }
            frontier = next;
        }
        return null;
    } catch (e) { return null; }
};

/**
 * 通道 → 该通道上游的**触点 / 热继**（接触器辅助触点、热继辅助触点、主触点）。
 * ★ 用途（用户 2026-10-28「反馈输入依然是0」）：现场没有把 KM1 的 13-14 真接到 I0.2，
 *   这条通道的"现场值"只能由画布**按触点是否闭合**给出（触点依据线圈，铁律 108）。
 *   否则 PLC 那一侧永远读 0，面板与画布对不上。
 */
window.__contactForChannel = function (sig) {
    try {
        const hits = (window.__lookupChannel ? window.__lookupChannel(sig) : []) || [];
        if (!hits.length) return null;
        const mod = hits[0].mod;
        if (!mod) return null;
        const CT = /KM_Contact|KA_Contact|KM_Aux|KA_Aux|FR_Contact|Contact_|Switch_Rotary/i;
        const PASSTHRU = /Terminal|TNode|Corner|Jumper|Cross|Busbar|Potential|Connection|Separator|InterruptionPoint|InterconnectionPoint/i;
        const seen = new Set([String(mod.id)]);
        let frontier = [mod], hops = 0;
        while (frontier.length && hops++ < 4) {
            const next = [];
            for (const cur of frontier) {
                const es = graph.getConnectedEdges(cur) || [];
                for (const e of es) {
                    if (!e) continue;
                    const other = (String(e.getSourceCellId()) === String(cur.id)) ? e.getTargetCell() : e.getSourceCell();
                    if (!other || seen.has(String(other.id))) continue;
                    seen.add(String(other.id));
                    const t = String(((other.getData && other.getData()) || {}).symbolType || "");
                    if (CT.test(t)) return other;
                    if (PASSTHRU.test(t)) next.push(other);
                }
            }
            frontier = next;
        }
        return null;
    } catch (e) { return null; }
};

/**
 * ★★★ 2026-10-28（数字孪生定版）：把画布上**每条输入通道的现场值**镜像给 PLC ——
 *   只写变化过的通道（去重）。画布就是"现场"，PLC 只认 DB 位。
 *     · 通道上有按钮/断路器/旋转开关 ⇒ 用它的状态（常开按下=1、常闭未按下=1、合闸=1）
 *     · 通道上游是接触器/热继触点 ⇒ 用**触点是否闭合**（触点依据线圈，铁律 108）
 *   调用点：applyPlcSignals / applyManualState 收尾（PLC 轮询回来的每次重绘后）。
 *   只在「运行模式 && PLC 在线」下发，且与上一次下发值相同就跳过（防抖/防环）。
 */
window.__inputMirror = {};
/**
 * ★★★ 2026-10-28 用户定版（数字孪生，推翻上一版的"现场硬接线只读"）：
 *   **这套原理图不接真实 IO，画布本身就是"现场"** —— 全部信号都在 **DB 块**里，
 *   输入位（start / stop / 运行反馈 / 热继动作…）**统一由画布按电路状态写入**。
 *   ⇒ 触点驱动的通道也必须镜像（KM1 吸合 ⇒ 13-14 闭合 ⇒ 反馈位 = 1），
 *     否则 PLC 侧那条输入永远是 0（用户报「反馈输入依然是 0」的真因）。
 *   仅当某项目确实接了现场硬接线时，才把这个开关置 false（画布只读，不盖现场值）。
 */
window.__mirrorContacts = true;
window.__syncChannelInputs = function () {
    try {
        if (!window.__runMode || !window.__plcLive) return;
        if (!graph) return;
        const seenSig = new Set();
        const out = [];
        (graph.getNodes() || []).forEach(function (mod) {
            const t = String(((mod.getData && mod.getData()) || {}).symbolType || "");
            if (!/PLC_Distributed|PLC_Input|PLC_CPU/i.test(t)) return;
            if (/_DQ|PLC_Output/i.test(t)) return;
            const dev = String(((mod.getData && mod.getData()) || {}).label || "").trim();
            (mod.getPorts ? mod.getPorts() : []).forEach(function (p) {
                const ch = String((((p.attrs || {}).text || {}).text) || "").trim();
                if (!ch || seenSig.has(ch)) return;
                seenSig.add(ch);
                const sig = dev ? (dev + "." + ch) : ch;
                let val = null;
                const sw = window.__switchForChannel ? window.__switchForChannel(sig) : null;
                if (sw) {
                    const st = (sw.getData && sw.getData()) || {};
                    const t2 = String(st.symbolType || "");
                    if (/Button_NO/i.test(t2)) val = window.__btnPressed(sw);
                    else if (/Button_NC|Button_EStop/i.test(t2)) val = !window.__btnPressed(sw);
                    else if (/Breaker|QF_|QS_|Fuse|Switch_/i.test(t2)) val = (st.closed !== false);
                }
                // 触点通道：数字孪生下面板就是现场 ⇒ 按触点通断写入（现场硬接线项目可关掉该开关）
                if (val === null && window.__mirrorContacts) {
                    const ct = window.__contactForChannel ? window.__contactForChannel(sig) : null;
                    if (ct) val = !!window.__isConducting(ct);
                }
                if (val === null) return;
                if (window.__inputMirror[sig] === val) return;
                window.__inputMirror[sig] = val;
                out.push({ type: "plcSignalWrite", id: sig, active: val, mirror: true });
            });
        });
        out.forEach(function (m) { try { postToHost(m); } catch (e) { } });
    } catch (e) { }
};

window.__resolveBySignal = function (signalId) {
    try {
        const raw = String(signalId || "").trim();
        if (!raw) return null;
        // 支持 "KM1.A1" 与 "KM1/A1" 两种写法（分隔符 . 定版，兼容 / 旧数据）
        const m = raw.match(/^(.+?)[./](.+)$/);
        if (!m) return null;
        const tag = m[1].trim();
        const terminal = m[2].trim();
        if (!tag || !terminal) return null;
        const tagKey = tag.toLowerCase().replace(/\s+/g, "");
        const termKey = terminal.toLowerCase();
        let hit = null, count = 0;
        (graph.getNodes() || []).forEach(function (n) {
            const lb = String(((n.getData && n.getData()) || {}).label || "").toLowerCase().replace(/\s+/g, "");
            if (lb !== tagKey) return;
            const ports = n.getPorts ? n.getPorts() : [];
            // ★★ 2026-10-28 用户定版：连接点代号既可以是端口 id（A1/13/1），
            //   也可以是端口上印的**通道地址**（Q0.0 / I0.1）—— PLC 模块的通道就这么寻址。
            const has = ports.some(function (p) {
                const idKey = String(p.id || "").trim().toLowerCase();
                const txKey = String((((p.attrs || {}).text || {}).text) || "").trim().toLowerCase();
                return idKey === termKey || (txKey && txKey === termKey);
            });
            if (has) { count++; hit = n; }
        });
        return count === 1 ? hit : null;   // 唯一命中才返回；0/≥2 都返回 null
    } catch (e) { return null; }
};

window.__resolveSignalCell = function (id) {
    try {
        const raw = String(id || "");
        if (!raw) return null;
        const direct = graph.getCellById(raw);
        if (direct) return direct;
        // ★ 2026-10-28 信号标识 v1：优先「位号.端子」精确命中（区分同设备多部件），
        //   命中不到再退回旧的位号加权猜（兼容不含端子的旧映射 NodeId）。
        if (raw.indexOf(".") >= 0 || raw.indexOf("/") >= 0) {
            const bySignal = window.__resolveBySignal(raw);
            if (bySignal) return bySignal;
        }
        const key = raw.toLowerCase().replace(/\s+/g, "");
        const nodes = graph.getNodes() || [];
        // ★ 2026-10-26（用户报障「PLC 输出 1 时不高亮」的真实原因之一）：
        //   同一台设备在图上有多部件（KM1 主触点 / KM1 线圈 / KM1 辅助），标签都叫 "KM1"。
        //   映射里的 km1 代表**线圈得电**，必须优先落到线圈（旧实现按节点顺序取，先命中主触点
        //   ⇒ 线圈永远不被信号点亮，输出模块的"负载已点亮"判据也就永远不成立）。
        const scoreOf = function (n, exact) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            let s = 0;
            if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil|Motor|Lamp|Light|HL_/i.test(t)) s += 4;
            if (exact) s += 2;
            return s;
        };
        let hit = null, best = -1;
        for (let i = 0; i < nodes.length; i++) {
            const lb = String(((nodes[i].getData && nodes[i].getData()) || {}).label || "").toLowerCase().replace(/\s+/g, "");
            if (!lb) continue;
            const exact = lb === key;
            const prefix = lb.indexOf(key) === 0;
            if (!exact && !prefix) continue;
            const sc = scoreOf(nodes[i], exact);
            if (sc > best) { best = sc; hit = nodes[i]; }
        }
        return hit;
    } catch (e) { return null; }
};

/**
 * ★ 2026-10-26 用户报障①「QF0 分闸后 24V 电源分配与电机控制依然高亮」：
 *   电位名的"死亡"必须沿**供电装置**传递 —— QF0 断开 ⇒ L1/N 失效 ⇒ 24V 开关电源
 *   无输入 ⇒ +24V/0V 失效 ⇒ 引用 +24V 的页面（含控制回路）全部失电。
 *   做法：浏览到含供电装置的页面时**学习**"该装置挂接的电位组"，再做闭合传播。
 *   （跨页：学到的组常驻内存，切页不清空；电位死亡状态每次现算，避免"开一次永久黑"。）
 */
/**
 * ★ 2026-10-26：宿主在**打开工程时把全部页面的电源链分组**一次性下发（JS 只加载单页，
 *   无法自己跨页学习）。这样"总闸分闸 ⇒ 全站 +24V 失效"在未浏览过电源页时也成立。
 */
window.__applySupplyGroups = function (groups, definedPots) {
    try {
        if (Array.isArray(definedPots)) {
            window.__definedPots = window.__definedPots || [];
            const knownP = new Set(window.__definedPots.map(function (x) { return String(x).toUpperCase(); }));
            definedPots.forEach(function (p) {
                const u = String(p).toUpperCase();
                if (!u || knownP.has(u)) return;
                knownP.add(u);
                window.__definedPots.push(u);
            });
        }
        window.__supplyGroups = window.__supplyGroups || [];
        const known = new Set(window.__supplyGroups.map(function (g) { return g.slice().sort().join("|"); }));
        (groups || []).forEach(function (g) {
            if (!Array.isArray(g) || g.length < 2) return;
            const arr = g.map(function (x) { return String(x).toUpperCase(); });
            const key = arr.slice().sort().join("|");
            if (known.has(key)) return;
            known.add(key);
            window.__supplyGroups.push(arr);
        });
        return window.__supplyGroups.length;
    } catch (e) { return 0; }
};

/**
 * ★ 2026-10-27 铁律 65 补强（用户报障「QF0 分闸只对第 7 页生效」）：
 *   门控原本只在"用户点分闸那一刻"记进 __switchGates（JS 内存）。一旦前端重载或换会话，
 *   而当前页又没有那个断路器 ⇒ 门控全丢 ⇒ 下游页按"有电源"处理。
 *   宿主扫描**全部页面**的断路器状态，把"未合闸断路器 3 跳内的电位名"下发到这里。
 */
window.__hostGatedPots = window.__hostGatedPots || [];
window.__applyGatedPots = function (names) {
    try {
        const arr = (names || []).map(function (x) { return String(x).toUpperCase(); })
            .filter(function (x) { return x && !/PE|地|EARTH/.test(x); });
        window.__hostGatedPots = arr;
        // 立刻按新门控重画（切页后宿主会再调一次 applyPlcSignals，这里保证即时生效）
        if (window.__runMode) { try { window.applyManualState(); } catch (e) { } }
        return arr.length;
    } catch (e) { return 0; }
};

/**
 * ★ 2026-10-27 铁律 61（用户报障「第 7 页 N 线没有高亮」）：
 *   **电位色（静态）= 该点有电压**，与**电流（动态流动）**是两件事。
 *   铁律 62 把 N/0V 排除出电源种子后，它们不再给负载供电（正确），但"N 线本身带电位"
 *   这件事仍要显示出来 —— 否则第 7 页 PDP N→U10→U12 那段会全黑。
 *   做法：以 PDP 为起点，只沿**导体**（拐角/中断点/端子/母线/连接点）走，
 *   遇控制元件（断路器/按钮/接触器/热继/PLC 模块）或负载即停，给走过的导线与节点
 *   打静态电位色（不流动、不发光）。控制元件下游由电流判定负责。
 */
window.__isConductorNode = function (cell) {
    const t = String((((cell && cell.getData && cell.getData()) || {}).symbolType) || "");
    if (!t) return false;
    if (/Potential_Definition_Point|InterruptionPoint|Corner|TNode|Terminal|Busbar|Jumper|Connection_Point|Separator/i.test(t)) return true;
    if (/Cable_Definition_Line/i.test(t)) return true;
    return false;
};

window.__paintPotentialStatic = function () {
    try {
        // ① 清掉上一轮
        (graph.getEdges() || []).forEach(function (e) { try { window.setCellViewClass(e, "wire-potential", false); } catch (err) { } });
        (graph.getNodes() || []).forEach(function (n) { try { window.setCellViewClass(n, "cell-potential", false); } catch (err) { } });

        const colorOf = function (lb) {
            const c = (typeof window.getPotentialStroke === "function") ? window.getPotentialStroke(lb) : "#38BDF8";
            return c || "#38BDF8";
        };
        const paint = function (cell, color) {
            const v = graph.findViewByCell(cell);
            if (!v || !v.container) return;
            v.container.style.setProperty("--pot-color", color);
            window.setCellViewClass(cell, cell.isEdge && cell.isEdge() ? "wire-potential" : "cell-potential", true);
        };

        (graph.getNodes() || []).forEach(function (start) {
            const d = (start.getData && start.getData()) || {};
            const t = String(d.symbolType || "");
            if (!/Potential_(Definition|Connection)_Point|Busbar/i.test(t)) return;
            if (/^Busbar_Connection_Point$/i.test(t)) return;     // 母线连接点不是定义点（电位连接点算）
            const lb = String(d.label || "").trim().toUpperCase();
            if (!lb) return;

            // ★ 失电时次级 PDP 不显示电位（+24V/0V 随 PSU 输入一起死）；
            //   但**电网侧**（进线）PDP 仍常亮 —— 用 feedPots 豁免。
            const gated = new Set(), feedLive = new Set();
            Object.keys(window.__switchGates || {}).forEach(function (k) {
                const g = window.__switchGates[k];
                if (!g || g.closed === true) return;
                (g.potentials || []).forEach(function (p) { if (!/PE|地|EARTH/i.test(String(p))) gated.add(String(p).toUpperCase()); });
                (g.feedPots || []).forEach(function (p) { if (!/PE|地|EARTH/i.test(String(p))) feedLive.add(String(p).toUpperCase()); });
            });
            (window.__hostGatedPots || []).forEach(function (p) { gated.add(String(p).toUpperCase()); });
            (window.__supplyGroups || []).forEach(function (grp) {
                if (grp && grp.some(function (p) { return gated.has(String(p).toUpperCase()); }))
                    grp.forEach(function (p) { gated.add(String(p).toUpperCase()); });
            });
            if (gated.has(lb) && !feedLive.has(lb)) return;

            const color = colorOf(lb);
            paint(start, color);

            const seen = new Set([String(start.id)]);
            let frontier = [start];
            for (let hop = 0; hop < 8 && frontier.length; hop++) {
                const next = [];
                frontier.forEach(function (c) {
                    (graph.getConnectedEdges(c) || []).forEach(function (e) {
                        if (!e) return;
                        const other = (String(e.getSourceCellId()) === String(c.id)) ? e.getTargetCell() : e.getSourceCell();
                        if (!other || seen.has(String(other.id))) return;
                        seen.add(String(other.id));
                        paint(e, color);                          // 导线着色（静态）
                        if (!window.__isConductorNode(other)) return;   // 停在控制元件/负载前
                        paint(other, color);
                        next.push(other);
                    });
                });
                frontier = next;
            }
        });
        return true;
    } catch (e) { return false; }
};

window.__learnSupplyGroups = function () {
    try {
        // ★ 2026-10-26：顺带学习"本页定义过的电位名"（PDP/母线）——
        //   setSwitchClosed 判进/出线时要用（"某侧电位是已定义电位 ⇒ 该侧是进线"）。
        window.__definedPots = window.__definedPots || [];
        const knownPot = new Set(window.__definedPots.map(function (x) { return String(x).toUpperCase(); }));
        (graph.getNodes() || []).forEach(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!/Potential_(Definition|Connection)_Point|Busbar/i.test(t)) return;
            if (/^Busbar_Connection_Point$/i.test(t)) return;
            const lb = String(((n.getData && n.getData()) || {}).label || "").trim();
            if (!lb || /PE|地|EARTH/i.test(lb.toUpperCase())) return;
            if (knownPot.has(lb.toUpperCase())) return;
            knownPot.add(lb.toUpperCase());
            window.__definedPots.push(lb.toUpperCase());
        });
        window.__supplyGroups = window.__supplyGroups || [];
        const known = new Set(window.__supplyGroups.map(function (g) { return g.slice().sort().join("|"); }));
        // ★★ 2026-10-28 用户报障「QF0 分闸后页8 开关电源两端导线仍高亮 / 页9 SB2 回路、
        //   SB1·KM1 上端都亮（24V 从中断点传过去了）」的根因：
        //   分组只看了供电装置的**直接邻居（1 跳）**，而现场画法是
        //   `电源 → 导线 → 拐点/端子 → 中断点`（2~3 跳）⇒ 收集到的电位不足 2 个 ⇒ 不出组
        //   ⇒ 电源链闭合失效 ⇒ +24V 永远当电源种子，QF0 分闸也照样送电到 8/9/10 页。
        //   现在改成**最多 3 跳的受限 BFS**：只穿过"永远导体"，遇控制元件/负载立即停，
        //   电位标记（PDP/连接点/母线/中断点）只收集、不再往外扩。
        const __isControlForGroup = function (c) {
            const t = String(((c.getData && c.getData()) || {}).symbolType || "");
            if (window.__isSwitchType && window.__isSwitchType(c)) return true;
            return /Button_|Motor|Coil|Lamp|Light|HL_|FR_|ThermalRelay|KM_|KA_|Contactor|Relay/i.test(t);
        };
        (graph.getNodes() || []).forEach(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            // 供电装置：开关电源 / 变压器 / 电源模块
            if (!/PowerSupply|PSU|Transformer|SMPS|Power_Module/i.test(t)) return;
            const pots = new Set();
            const seenG = new Set([String(n.id)]);
            let frontier = [n];
            for (let hop = 0; hop < 3 && frontier.length; hop += 1) {
                const next = [];
                frontier.forEach(function (cur) {
                    (graph.getConnectedEdges(cur) || []).forEach(function (e) {
                        if (!e) return;
                        const other = (String(e.getSourceCellId()) === String(cur.id)) ? e.getTargetCell() : e.getSourceCell();
                        if (!other || seenG.has(String(other.id))) return;
                        seenG.add(String(other.id));
                        const t2 = String(((other.getData && other.getData()) || {}).symbolType || "");
                        const lb2 = String(((other.getData && other.getData()) || {}).label || "").toUpperCase().trim();
                        if (/Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint/i.test(t2)) {
                            if (lb2 && !/PE|地|EARTH/.test(lb2)) pots.add(lb2);
                            return;                       // 电位标记：只收不走
                        }
                        if (__isControlForGroup(other)) return;   // 控制元件：不穿
                        next.push(other);
                    });
                });
                frontier = next;
            }
            if (pots.size < 2) return;             // 至少一路进线 + 一路出线才算供电装置
            const arr = Array.from(pots);
            const key = arr.slice().sort().join("|");
            if (known.has(key)) return;
            known.add(key);
            window.__supplyGroups.push(arr);
        });
        return window.__supplyGroups.length;
    } catch (e) { return 0; }
};

/**
 * ★★ 2026-10-28 电位名统一读取（多真源）—— 修「N / PE 干线不流」。
 *
 *   用户报障：供电正常时，N 线与 PE 干线的导线不进入流动着色。
 *   根因：回流受限 BFS 的种子判定只读 `data.label`，
 *   而 PDP / 电位连接点的名字按铁律 70 散落在四处：
 *     · data.label             —— PDP 相名（旧数据多在这里）
 *     · data.potentialName     —— 部分版本写这里
 *     · data.attributes["电位名称"]（或 ["电位"]）—— 属性对话框回写的主真源
 *     · attrs.potName.text / attrs.label.text —— 图面 selector
 *   只要名字落在后三者之一，旧实现就取不到 ⇒ 没有种子 ⇒ 整条回流干线不着色。
 *   （16.crossref.js 的 potentialOf 早就按多真源取，这里补齐同一口径。）
 */
window.__potentialLabelOf = function (cell) {
    try {
        if (!cell) return "";
        const data = (cell.getData && cell.getData()) || {};
        const attrsObj = (cell.getAttrs && cell.getAttrs()) || {};
        const dataAttrs = data.attributes || {};
        const raw =
            data.potentialName ||
            dataAttrs["电位名称"] ||
            dataAttrs["电位"] ||
            data.label ||
            (attrsObj.potName && attrsObj.potName.text) ||
            (attrsObj.label && attrsObj.label.text) ||
            "";
        return String(raw).toUpperCase().trim();
    } catch (e) {
        return "";
    }
};

/**
 * ★★ 2026-10-28 用户定版：开关运行态走**持久化文件**（runtime-state.json）。
 *
 *   背景（用户报障「qf0 分闸后切换页再切回来自动合闸」）：
 *   旧设计（2026-10-27）在 loadDiagram 里"图纸打开一律复位为合闸"，
 *   是为了不让上次调试的分闸位置带进新图纸（那时没有持久化文件，
 *   带进来就永远是分闸、整页不亮）。现在有了独立的运行态文件，
 *   切页/切工程/重启都能恢复，就没有必要一律复位了。
 *
 *   文件：`<bin>/TestStudio/ElectricalProjects/<工程名>/runtime-state.json`
 *   结构：{ switches: { <cellId>: { closed: false } }, pressed: {...}, frTripped: {...} }
 *   语义：只记录"与默认合闸/松开不同的项"，默认状态不写（文件小、diff 可读）。
 */
window.__collectRuntimeState = function () {
    try {
        const switches = {};
        const switchIds = [];   // ★ 本页**所有**开关 id —— 宿主据此做按页合并（否则切页会互相覆盖）
        (graph.getNodes() || []).forEach(function (n) {
            if (!window.__isSwitchType || !window.__isSwitchType(n)) return;
            const d = (n.getData && n.getData()) || {};
            switchIds.push(String(n.id));
            // 只存"分闸"这一种偏离默认的状态（默认即合闸）
            if (d.closed === false) switches[String(n.id)] = { closed: false };
        });
        const pressed = {};
        const psrc = (window.__manual && window.__manual.pressed) || {};
        Object.keys(psrc).forEach(function (k) { if (psrc[k]) pressed[k] = true; });
        const frTripped = {};
        // ★ 2026-10-28：兼容旧布尔形态（`true` 表示"有热继动作"，但没有具体元件）
        {
            const raw = window.__manual && window.__manual.frTripped;
            const fsrc = (raw && typeof raw === "object") ? raw : {};
            Object.keys(fsrc).forEach(function (k) { if (fsrc[k]) frTripped[k] = true; });
            if (raw === true && !Object.keys(frTripped).length) {
                (graph.getNodes() || []).forEach(function (n) {
                    const t = String(((n.getData && n.getData()) || {}).symbolType || "");
                    if (/FR_Thermal|ThermalRelay|FR_Contact/i.test(t)) frTripped[String(n.id)] = true;
                });
            }
        }
        return { switches, switchIds, pressed, frTripped };
    } catch (e) {
        return { switches: {}, switchIds: [], pressed: {}, frTripped: {} };
    }
};

/**
 * 恢复运行态。返回 true 表示文件里确实有记录（即使全是默认值，也算恢复过）；
 * 返回 false 表示 state 为空/损坏 ⇒ 调用方走"一律复位合闸"兜底。
 */
window.__applyRuntimeState = function (state) {
    if (!state || typeof state !== "object") return false;
    try {
        const sw = state.switches || {};
        (graph.getNodes() || []).forEach(function (n) {
            if (!window.__isSwitchType || !window.__isSwitchType(n)) return;
            const id = String(n.id);
            const want = sw[id];
            try {
                window.mergeCellData(n, { closed: !(want && want.closed === false) });
            } catch (e) { }
        });
        if (!window.__manual) window.__manual = {};
        // 按压态：文件里有的 = 按下，没有的 = 松开（逐元件，绝不整体覆盖）
        window.__manual.pressed = {};
        const p = state.pressed || {};
        Object.keys(p).forEach(function (k) { if (p[k]) window.__manual.pressed[k] = true; });
        window.__manual.frTripped = {};
        const f = state.frTripped || {};
        Object.keys(f).forEach(function (k) { if (f[k]) window.__manual.frTripped[k] = true; });
        return true;
    } catch (e) {
        return false;
    }
};

/**
 * ★★ 2026-10-28 用户定版（电流传播元规则）：
 *   「根据 **设备标识符.连接点代号** 传播电流；跨页用**中断点/电位定义点**传播；
 *     下游依据上游；PLC 按 **IO** 通道位。」
 *
 *   现状缺陷：BFS 是**节点级**的 —— 电流只要到达某个节点，就把该节点的**所有**导线
 *   一起点亮。对两端元件（线圈 A1/A2、触点 13/14）没问题；对**多极元件**（三相断路器
 *   1/3/5–2/4/6、电机 U/V/W）就错了：一相得电会把三根相线全部点亮（反之亦然）。
 *
 *   本函数给出"电流从 portId 进入元件后，从哪个端口流出"—— 即同一部件内部的端口对：
 *     · 两端元件（端口 < 3）⇒ 返回 null（不限制，保持原行为）；
 *     · 多端口元件 ⇒ 按**几何**找对面边上的同列/同行端口（上↔下、左↔右）。
 *   端口 id 就是连接点代号（1/2/3、A1/A2、13/14、L1/T1…），与 PLC 映射的 PortId 同源。
 */
window.__portPairOf = function (cell, portId) {
    try {
        if (!cell || !cell.getPorts) return null;
        const ports = cell.getPorts() || [];
        if (ports.length < 3) return null;
        const self = ports.find(function (x) { return String(x.id) === String(portId); });
        if (!self) return null;
        const size = (cell.getSize && cell.getSize()) || { width: 0, height: 0 };
        const cx = Number(size.width) / 2, cy = Number(size.height) / 2;
        const sideOf = function (q) {
            const b = q.args || {};
            const qx = Number(b.x) || 0, qy = Number(b.y) || 0;
            return (Math.abs(qy - cy) >= Math.abs(qx - cx))
                ? (qy < cy ? "top" : "bottom")
                : (qx < cx ? "left" : "right");
        };
        // ★ 只对**多极元件**做内部配对：端口必须"成对分布在两条对边上"（上=下 ≥2 或 左=右 ≥2）。
        //   ——三相断路器/电机是 3+3；端子排、T 节点、母线连接点是"整件等电位"，必须全互连，
        //   否则会把端子排/分线器的同电位端口切断（实测会把 SB1 下端导线留在亮态）。
        const cnt = { top: 0, bottom: 0, left: 0, right: 0 };
        ports.forEach(function (q) { cnt[sideOf(q)] += 1; });
        const vertical = cnt.top === cnt.bottom && cnt.top >= 2;
        const horizontal = cnt.left === cnt.right && cnt.left >= 2;
        if (!vertical && !horizontal) return null;
        if (vertical && horizontal) return null;      // 四边都有 ⇒ 分布不规则，不敢配对

        const a = self.args || {};
        const x = Number(a.x) || 0, y = Number(a.y) || 0;
        const side = sideOf(self);
        let best = null, bestD = Infinity;
        ports.forEach(function (q) {
            if (String(q.id) === String(portId)) return;
            const b = q.args || {};
            const qx = Number(b.x) || 0, qy = Number(b.y) || 0;
            const qs = sideOf(q);
            const okSide = (side === "bottom" && qs === "top") || (side === "top" && qs === "bottom")
                        || (side === "right" && qs === "left") || (side === "left" && qs === "right");
            if (!okSide) return;
            // 对面边上，取"同列/同行"最近的那个（三相：1↔2、3↔4、5↔6）
            const d = (side === "bottom" || side === "top") ? Math.abs(qx - x) : Math.abs(qy - y);
            if (d < bestD) { bestD = d; best = q; }
        });
        return best ? String(best.id) : null;
    } catch (e) { return null; }
};

/** 导线挂在 cellId 上的那个端口 id（设备标识符.连接点代号 的"连接点代号"部分）。 */
window.__portOnCell = function (edge, cellId) {
    try {
        const sp = edge.getSource ? edge.getSource() : null;
        const tp = edge.getTarget ? edge.getTarget() : null;
        if (sp && String(sp.cell) === String(cellId)) return String(sp.port || "");
        if (tp && String(tp.cell) === String(cellId)) return String(tp.port || "");
    } catch (e) { }
    return "";
};

window.__propagatePower = function () {
    const liveNodes = new Set();
    const liveEdges = new Set();
    const reachedLoads = new Set();   // ★ 电流到达的负载（线圈/电机/灯）
    const visited = new Set();
    //   ★ 2026-10-26：电源点必须包含 InterruptionPoint（电位中断点 = 电源引入点，
    //     跨页参考的"出"端就是供电起点）。只认 PDP/Busbar 时，用中断点引电的图纸
    //     会"合闸后仍不带电"（用户报障「开关 bug」的根因）。
    //   ★ 2026-10-26 用户定版①：**断路器分闸只影响同路后续**——本页靠逐元件 __isConducting
    //     （QF 截断自己下游）；跨页靠 __switchGates（setSwitchClosed 时 BFS 收集 QF 出口下游
    //     的电位名）——IP 电位属未合闸 QF 下游 ⇒ 不当电源（只断同路）。
    //   ★ 语义②：PE/保护地**只作回流参考、不当电源起点**（防从 PE 反灌电机/线圈上游）。
    const gatedPots = new Set();
    // ★ 2026-10-26：进线侧电位名单独记一份 —— 断路器分闸时，**电网侧的电位定义点仍带电**，
    //   只有引用同一电位的其它页面/中断点才失电（用户定版：QF0 底部进线要保持高亮）。
    const feedLivePots = new Set();
    Object.keys(window.__switchGates || {}).forEach(function (k) {
        const g = window.__switchGates[k];
        if (!g || g.closed === true) return;
        (g.potentials || []).forEach(function (pn) {
            if (!/PE|地|EARTH/i.test(String(pn).toUpperCase())) gatedPots.add(String(pn).toUpperCase());
        });
        (g.feedPots || []).forEach(function (pn) {
            if (!/PE|地|EARTH/i.test(String(pn).toUpperCase())) feedLivePots.add(String(pn).toUpperCase());
        });
    });
    // ★ 宿主下发的跨页门控（断路器在别的页分闸）
    (window.__hostGatedPots || []).forEach(function (pn) { gatedPots.add(String(pn).toUpperCase()); });
    // ★ 2026-10-26：电源链闭合 —— 供电装置的任一路电位失效 ⇒ 同组电位全部失效
    try {
        if (!window.__supplyGroups || !window.__supplyGroups.length) window.__learnSupplyGroups();
        let changed = true;
        let guard = 0;
        while (changed && guard++ < 8) {
            changed = false;
            (window.__supplyGroups || []).forEach(function (grp) {
                if (!grp || grp.length < 2) return;
                if (!grp.some(function (p2) { return gatedPots.has(String(p2).toUpperCase()); })) return;
                grp.forEach(function (p2) {
                    const u = String(p2).toUpperCase();
                    if (!gatedPots.has(u)) { gatedPots.add(u); changed = true; }
                });
            });
        }
    } catch (e) { }

    const queue = (graph.getNodes() || []).filter(function (n) {
        const t = String(((n.getData && n.getData()) || {}).symbolType || "");
        if (!/Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint/i.test(t)) return false;
        // ★ 连接点（Busbar_Connection_Point 等）不是电源——曾被 /Busbar/ 误匹配，
        //   经 PE 反灌电机/线圈上游（语义③负载穿透后暴露）。
        if (/^Busbar_Connection_Point$/i.test(t)) return false;
        // ★ 2026-10-28：与回流 BFS 统一走多真源读取（原来只读 data.label，
        //   电位名存在 attributes["电位名称"] / potentialName 时会被漏判成"无标签"）。
        const lb = window.__potentialLabelOf(n);
        if (/PE|地|EARTH/i.test(lb)) return false;                 // 语义②：PE 不供电
        // ★ 2026-10-27 铁律 62：**N / 0V 只作回流终点，不作电源起点**。
        //   旧实现把 0V 也当种子 ⇒ 电流从返回端反灌，PLC 输出=0 时灯与 DQ 模块照样亮
        //   （用户报障"输出一直高亮"的真因）。正极/相线才供给电流，回流线不算。
        if (/^(N|0V|-24V|M24|24VCOM)$/i.test(lb)) return false;
        if (gatedPots.size === 0) return true;
        if (!gatedPots.has(lb)) return true;
        // ★ 2026-10-26 用户定版「QF0 底部进线、上部输出」：进线侧的**电位定义点**是电网侧，
        //   分闸后它本身仍带电（只是不再往下送电）；故障只往引用该电位的下一级传。
        return /Potential_(Definition|Connection)_Point|Busbar/i.test(t) && feedLivePots.has(lb);
    });

    const seedCount = queue.length;      // ★ 必须在 BFS 前取：循环会把 queue 吃空
    // ★★ 2026-10-28 用户定版「按 设备标识符.连接点代号 传播电流」：
    //   记录"电流从哪个连接点进入该元件"，出队时只放行 {进入端口, 其配对端口} 上的导线。
    //   去重键也要带端口，否则三相电机第二/三相会被 visited 挡掉（只亮一相）。
    const inPortOf = new Map();          // cellId -> 进入端口 id
    const visitKey = function (id, port) { return String(id) + "|" + String(port || ""); };
    while (queue.length) {
        const cell = queue.shift();
        if (!cell) continue;
        const inPort = inPortOf.get(String(cell.id)) || "";
        if (visited.has(visitKey(cell.id, inPort))) continue;
        visited.add(visitKey(cell.id, inPort));

        // ★ 负载（电机/线圈/灯）不参与"电源侧带电"着色，也不作为通路径：
        //   它们的动作由线圈得电（kmOn）/ PLC 信号决定。否则电机经 PE 线也会被点亮
        //   （PE 也是电源点），出现"停机后电机仍带电"的假象。
        const tt = String(((cell.getData && cell.getData()) || {}).symbolType || "");
        // ★ 2026-10-26 用户定版③：**负载穿透** —— 电流穿过电机/线圈/灯继续向下游传播
        //   （旧实现停在负载进线侧不穿）。仍记录 reachedLoads 供动作层使用。
        if (/Motor|KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil|Lamp|Light|HL_/i.test(tt)) {
            reachedLoads.add(cell.id);
        }
        // ★ 2026-10-26 用户定版④：**按钮着色（通路时带绿光）**——按钮不再特判，
        //   走下方通用路径：__isConducting 判通断（按下/常闭），导通即点亮+传播。
        //   按压视觉（cell-btn-pressed）由 __paintButton 叠加表达。

        // ★ 元件高亮的唯一条件是电流流过了它。
        //   QF1 分闸就不该亮（旧实现把"不导通但带电"也算亮，导致 KM1 没吸合也高亮）；
        //   合闸才亮；KM1 触点是否亮取决于 PLC 输出（=kmOn/__plcRunning 是否让它导通）。
        //   注意：导线仍然算亮 —— 电流确实流到了断路器的进线侧。
        if (!window.__isConducting(cell)) continue;

        liveNodes.add(cell.id);
        // 已在上方判定导通：电流会继续往相邻元件传播
        // ★ 端口级：同一部件内部只在 {进入端口 ↔ 配对端口} 之间导流（三相 1↔2 / 3↔4 / 5↔6）
        const pairPort = (typeof window.__portPairOf === "function")
            ? window.__portPairOf(cell, inPort) : null;
        (graph.getConnectedEdges(cell) || []).forEach(function (edge) {
            if (!edge) return;
            const myPort = (typeof window.__portOnCell === "function")
                ? window.__portOnCell(edge, cell.id) : "";
            const allow = (!inPort || !pairPort) ? true
                : (String(myPort) === String(inPort) || String(myPort) === String(pairPort));
            if (!allow) return;                       // 该连接点无电流 ⇒ 导线不流动、也不再往外送
            liveEdges.add(edge.id);
            const other = (String(edge.getSourceCellId()) === String(cell.id))
                ? edge.getTargetCell() : edge.getSourceCell();
            if (other) {
                const otherPort = (typeof window.__portOnCell === "function")
                    ? window.__portOnCell(edge, other.id) : "";
                if (!visited.has(visitKey(other.id, otherPort))) {
                    inPortOf.set(String(other.id), otherPort);
                    queue.push(other);
                }
            }
        });
    }
    // ★★ 2026-10-27 用户报障「定位连接点到 QF0 导线不流动，N 线不流动，PE 不流动」：
    //   铁律 62 规定 N/0V/PE **不作电源种子**（否则从回流端反灌，灯与 DQ 在输出=0 时常亮）。
    //   但它们的**干线**（电位连接点/母线 → 干线导线 → 到第一个控制元件为止）在供电时确实是
    //   带电导体，必须画成流动，否则输入侧只剩静态电位色，整段看着"没电"。
    //   做法：从 N/0V/PE 的定义点做**受限 BFS** ——
    //     · 只走"永远导体"（端子/拐角/T/母线/连接点/中断点），
    //     · 遇到控制元件（开关/按钮/线圈/电机/灯/热继/接触器）**只画到它为止**，绝不进入、绝不穿透
    //   ⇒ 既满足"回流干线要流动"，又不会重现反灌 bug。
    if (seedCount > 0) {
        const isControlEl = function (c) {
            const t = String(((c.getData && c.getData()) || {}).symbolType || "");
            if (window.__isSwitchType && window.__isSwitchType(c)) return true;
            return /Button_|Motor|Coil|Lamp|Light|HL_|FR_|ThermalRelay|KM_|KA_|Contactor|Relay/i.test(t);
        };
        const retSeeds = (graph.getNodes() || []).filter(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!/Potential_(Definition|Connection)_Point|Busbar|InterconnectionPoint|InterruptionPoint/i.test(t)) return false;
            // ★ 2026-10-28 修「N / PE 干线不流」：原来只读 data.label，
            //   名字若存在 attributes["电位名称"] / potentialName / 图面 potName 就取不到，
            //   种子为空 ⇒ 整条回流干线不着色。改走多真源读取。
            const lb = window.__potentialLabelOf(n);
            // ★ 同时放宽名字白名单：现场常用 N1/N2、PE1、COM、PE线 等写法，
            //   旧的严格等值表（^(N|0V|...|PE|...)$）会把它们全判成"不是回流线"。
            if (!/^(N[0-9]*|N线|0V|0V[0-9]*|M24|-24V|24VCOM|COM|PE[0-9_]*|PE线|保护地|EARTH|GND)$/.test(lb)) return false;
            return !gatedPots.has(lb);
        });
        const seen2 = new Set();
        const q2 = retSeeds.slice();
        while (q2.length) {
            const cur = q2.shift();
            if (!cur || seen2.has(cur.id)) continue;
            seen2.add(cur.id);
            if (isControlEl(cur)) continue;          // 控制元件本身不进入（线画到它为止）
            (graph.getConnectedEdges(cur) || []).forEach(function (e) {
                if (!e || !e.isEdge || !e.isEdge()) return;
                const ed = e.getData() || {};
                if (ed.isDimension || ed.isTerminalJumper) return;
                const other = (String(e.getSourceCellId()) === String(cur.id))
                    ? e.getTargetCell() : e.getSourceCell();
                liveEdges.add(e.id);                 // 到控制元件的那一段也算"有电"
                if (other && !isControlEl(other) && !seen2.has(other.id)) q2.push(other);
            });
        }
    }

    return { liveNodes: liveNodes, liveEdges: liveEdges, reachedLoads: reachedLoads, sources: seedCount, dead: gatedPots };
};

/** 把传播结果画上：导线 wire-live + 元件 cell-live-energized（含动作类）。 */
window.__paintPowerPath = function (precomputed) {
    const prop = precomputed || window.__propagatePower();
    prop.liveEdges.forEach(function (id) {
        const e = graph.getCellById(id);
        if (e && e.isEdge && e.isEdge()) {
            try { window.setCellViewClass(e, "wire-live", true); } catch (err) { }
        }
    });
    prop.liveNodes.forEach(function (id) {
        const c = graph.getCellById(id);
        if (!c || !c.isNode || !c.isNode()) return;
        const t = String(((c.getData && c.getData()) || {}).symbolType || "");
        try { window.setCellViewClass(c, "cell-live-energized", true); } catch (err) { }
        if (/Motor/i.test(t)) { try { window.setCellViewClass(c, "cell-live-motor", true); window.__syncMotorGear(c, true); } catch (err) { } }
        if (/KM_|KA_|Contactor|Relay|Breaker|Fuse|FR_/i.test(t)) { try { window.setCellViewClass(c, "cell-live-contactor", true); } catch (err) { } }
        if (/Lamp|Light|HL_/i.test(t)) { try { window.setCellViewClass(c, "cell-live-lamp", true); } catch (err) { } }
    });
    return prop;
};

/**
 * ★ 2026-10-28 回流干线诊断（用户报「N / PE 干线不流」时用）。
 *   画布 F12 Console 执行：  JSON.stringify(window.__diagReturnPath(), null, 2)
 *   看三项即可定位：
 *     · sources   = 主电源种子数；为 0 说明整页无电（回流也不会画）
 *     · seeds     = 被识别成 N/0V/PE 的图元（空 ⇒ 名字没读到，检查 __potentialLabelOf）
 *     · seedEdges = 每个种子连的边数 / 其中进了 liveEdges 的数量
 *                   （edges 有、live=0 ⇒ BFS 没走到，多半 isControlEl 判定过宽）
 */
window.__diagReturnPath = function () {
    try {
        const pw = window.__propagatePower();
        const RE_SEED_TYPE = /Potential_(Definition|Connection)_Point|Busbar|InterconnectionPoint|InterruptionPoint/i;
        const RE_RETURN = /^(N[0-9]*|N线|0V|0V[0-9]*|M24|-24V|24VCOM|COM|PE[0-9_]*|PE线|保护地|EARTH|GND)$/;
        const seeds = (graph.getNodes() || []).filter(function (n) {
            const t = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!RE_SEED_TYPE.test(t)) return false;
            return RE_RETURN.test(window.__potentialLabelOf(n));
        });
        return {
            sources: pw.sources,
            liveEdges: pw.liveEdges.size,
            totalEdges: (graph.getEdges() || []).length,
            gated: Array.from(pw.dead || []),
            seeds: seeds.map(function (n) {
                const d = (n.getData && n.getData()) || {};
                return { id: n.id, type: d.symbolType, label: window.__potentialLabelOf(n), rawLabel: d.label };
            }),
            seedEdges: seeds.map(function (n) {
                const cell = graph.getCellById(n.id);
                if (!cell) return { label: window.__potentialLabelOf(n), edges: -1, live: -1 };
                const es = (graph.getConnectedEdges(cell) || []).map(function (e) { return e.id; });
                return {
                    label: window.__potentialLabelOf(n),
                    edges: es.length,
                    live: es.filter(function (id) { return pw.liveEdges.has(id); }).length
                };
            })
        };
    } catch (e) {
        return { error: String(e) };
    }
};

/**
 * ★ 2026-10-25（用户报障②"元件很难选中"）：
 *   电气符号的 markup 由 SYMBOL_DEFS 提供（只有 path/line/text，描边 0.5px），
 *   继承的 rect 底图被 markup 覆盖掉了 ⇒ 命中区只剩那几根细线，点半天选不上。
 *   这里给每个元件在 contentGroup **底部**塞一块透明命中矩形（1 次性、幂等）。
 *   图框 / 表格 / 黑盒（内部穿透）/ 背景硬件不走这条路。
 */
(function installSymbolHitBox() {
    const SKIP_TYPE = /^(A3_|Table_|BlackBox_|Graph_|Panel_|Physical_)/;
    window.__ensureHitBox = function (cell) {
        try {
            if (!cell || !cell.isNode || !cell.isNode()) return;
            const d = (cell.getData && cell.getData()) || {};

            // ★★ 2026-10-27 用户报障「拐点、电位定义点、母线定义出现了端口圆圈」：
            //   这些图元的端口只是**吸附点**，没有接线含义；而 .cell-potential / .cell-live-energized
            //   会把子元素 stroke-width 提到 2 并染成电位色，端口圆点跟着被染 ⇒ 凭空多出个圈。
            //   给这类图元打 no-port-dot，CSS 把端口圆点永久透明（命中区保留）。
            try {
                // ★★ 2026-10-28 用户报障「中断点有 2 个圆圈疑似端口」：
                //   中断点是 10×10 的小符号，两端各有一个端口吸附点；.cell-potential /
                //   .cell-live-energized 会把子元素描边提到 2px 并染电位色，两个端口圆点
                //   就被染成两个显眼的圈，看着像多出来的接线口。它本来就不是用户手动接线
                //   的元件（导线自动吸附），故与 Corner/PDP/母线同列打 no-port-dot。
                //   CSS 只是把圆点透明化，命中区仍在，吸附/连线的行为不变。
                const NO_DOT = /^(Corner|TNode|Wire_Jumper|Line_Splitter_T|Line_Splitter_Cross|Diagonal_Cross_Joint|Potential_(Definition|Connection)_Point|Busbar_WE|Busbar_Connection_Point|InterruptionPoint)$/;
                const v0 = graph.findViewByCell(cell);
                if (v0 && v0.container) v0.container.classList.toggle("no-port-dot", NO_DOT.test(String(d.symbolType || "")));
            } catch (e0) { }
            if (d.isFrame || d.pointerThrough) return;
            if (SKIP_TYPE.test(String(d.symbolType || ""))) return;
            if (typeof isBackgroundSymbol === "function" && isBackgroundSymbol(cell)) return;
            const markup = cell.getMarkup ? cell.getMarkup() : null;
            if (!markup || markup.length !== 1) return;
            const g = markup[0];
            if (!g || g.selector !== "contentGroup" || !Array.isArray(g.children)) return;
            if (g.children.some(function (m) { return m && m.selector === "hitBox"; })) return;

            const children = g.children.slice();
            children.unshift({ tagName: "rect", selector: "hitBox" });
            g.children = children;
            cell.setMarkup(markup);
            // ★ 嵌套在 contentGroup.children 里的元素**不会**得到 data-selector 属性，
            //   所以给命中框额外打一个 data-hit，供 CSS 精确排除（防被通电样式染色成绿框）。
            // ★★ 2026-10-27：电位定义点只有 6×6（EPLAN 微型斜划），1:1 的命中框在
            //   150% DPI 下几乎点不中 ⇒ 单独放大到 14×14（中心不变，仍以 (3,3) 为准）。
            const isPdp = /^Potential_Definition_Point$/.test(String(d.symbolType || ""));
            cell.attr("hitBox", isPdp
                ? {
                    x: -4, y: -4, width: 14, height: 14,
                    fill: "transparent", stroke: "none",
                    "data-hit": "1",
                    style: { pointerEvents: "all" },
                }
                : {
                    x: 0, y: 0,
                    refWidth: "100%", refHeight: "100%",
                    fill: "transparent", stroke: "none",
                    "data-hit": "1",
                    style: { pointerEvents: "all" },
                });
        } catch (e) { /* 命中框失败不影响绘图 */ }
    };
    graph.on("node:added", function (args) { window.__ensureHitBox(args && args.node); });
})();

/**
 * ★★ 2026-10-27（用户报障「文本还是不居中」的最终解法）：
 *   说明文本（TextNote）的文字居中，**不能靠 refX/refY 百分比** ——
 *   X6 的 <text> 只认数值 x/y，百分比会被忽略，文字直接排到 cell 原点 (0,0)
 *   （实测 dx=-70 / dy=-25，正好偏移半个框）。故：
 *     · 默认 attrs 给 140×50 的中心 (70,25)（见 2.symboldef.js）；
 *     · 尺寸一变（拖角改大小 / 改字号后自动增高）就按新尺寸重算 x/y；
 *     · 历史图纸（旧版 textAnchor=start 或 x 缺失）在 loadDiagram 后统一纠正。
 *   resize 必须挂钩子：数值坐标不会自动跟随框大小（实测 140→220 后偏 -40px）。
 */
window.__centerTextNote = function (cell) {
    try {
        if (!cell || !cell.isNode || !cell.isNode()) return;
        const d = (cell.getData && cell.getData()) || {};
        if (String(d.symbolType || "") !== "TextNote" && d.isTextNote !== true) return;
        const size = cell.getSize();
        const half = (v) => Math.round((Number(v) || 0) / 2 * 100) / 100;
        cell.attr("label/refX", 0);
        cell.attr("label/refY", 0);
        cell.attr("label/x", half(size.width));
        cell.attr("label/y", half(size.height));
        cell.attr("label/textAnchor", "middle");
        cell.attr("label/textVerticalAnchor", "middle");
    } catch (e) { }
};
graph.on("node:change:size", function (args) {
    window.__centerTextNote(args && (args.node || args.cell));
});

/**
 * ★★ 2026-10-27 用户定版：EPLAN 原厂 **6×6 微型电位定义点**（45° 斜划、无圆圈、
 *   单点 (3,3) 直接吸附在导线与点阵交点上）。
 *   历史图纸里 markups/attrs/ports 都随 graph.toJSON() 落盘，改 SYMBOL_DEFS 对已存在的
 *   节点**无效** ⇒ 加载后原地迁移（幂等，已是新符号直接跳过）：
 *     · 吸附点世界坐标不变（旧端口位置 → 新 (3,3)），导线那一头不会动；
 *     · 端口 id "1" → "in"，同步改所有挂接导线的 source/target.port（否则导线脱开）；
 *     · portBase / baseWidth / baseHeight 先改成新值，再改 size（否则缩放钩子按旧
 *       portBase 把端口算到框外）；
 *     · markup + attrs 换新，文字内容（电位名 / 规格）保留。
 */
window.__migratePotentialPoints = function () {
    try {
        if (!graph) return 0;
        const def = (window.SYMBOL_DEFS || {}).Potential_Definition_Point;
        if (!def) return 0;
        const portDecl = (def.ports && def.ports[0]) || {};
        const NEW_ID = (portDecl.ids && portDecl.ids[0]) || "in";
        const NEW_W = def.width, NEW_H = def.height;
        const NEW_PT = {
            x: (portDecl.xs && portDecl.xs[0] !== undefined) ? portDecl.xs[0] : NEW_W / 2,
            y: (portDecl.ys && portDecl.ys[0] !== undefined) ? portDecl.ys[0] : NEW_H / 2,
        };
        let migrated = 0;
        const log = (window.__pdpMigrateLog = []);

        (graph.getNodes() || []).forEach(function (cell) {
            const d = (cell.getData && cell.getData()) || {};
            if (String(d.symbolType || "") !== "Potential_Definition_Point") return;
            const markup = (cell.getMarkup && cell.getMarkup()) || [];
            const kids = (((markup[0] || {}).children) || []).map(function (m) { return m && m.selector; });
            const size = cell.getSize();
            const isNew = kids.indexOf("slashLine") >= 0
                && Math.round(size.width) === NEW_W && Math.round(size.height) === NEW_H;
            if (isNew) return;

            try {
                // 1) 旧吸附点世界坐标（旧端口 args 优先，退化为框中心）
                const oldPorts = (cell.getPorts && cell.getPorts()) || [];
                const oldPort = oldPorts[0];
                const pos = cell.getPosition();
                const oldArgs = (oldPort && oldPort.args) || {};
                const anchor = {
                    x: pos.x + (Number(oldArgs.x) || size.width / 2),
                    y: pos.y + (Number(oldArgs.y) || size.height / 2),
                };
                const oldIds = oldPorts.map(function (p) { return String(p.id); });

                // 2) 缩放基准先换（否则 node:change:size 的缩放钩子按旧 portBase 重排端口）
                const pb = {};
                pb[NEW_ID] = { x: NEW_PT.x, y: NEW_PT.y };
                window.mergeCellData(cell, {
                    portBase: pb,
                    baseWidth: NEW_W,
                    baseHeight: NEW_H,
                    scaleX: 1,
                    scaleY: 1,
                    currentScale: 1,
                    portBaseScaleCleared: true,
                    flipH: false,
                    flipV: false,
                });

                // 3) 位置/尺寸：保持吸附点不动
                cell.position(anchor.x - NEW_PT.x, anchor.y - NEW_PT.y);
                cell.size(NEW_W, NEW_H);

                // 4) 端口：先补新口 → 改导线引用 → 删旧口（避免出现"端口不存在"的空窗）
                const newPortItem = {
                    id: NEW_ID,
                    group: "aux_port",
                    args: { x: NEW_PT.x, y: NEW_PT.y },
                    attrs: { text: { text: "" }, circle: { r: 4.5, stroke: "none" } },
                };
                try {
                    if (typeof cell.addPort === "function") {
                        cell.addPort(newPortItem);
                    } else {
                        cell.prop("ports/items", oldPorts.map(function (p) {
                            return { id: p.id, group: p.group, args: p.args, attrs: p.attrs };
                        }).concat([newPortItem]));
                    }
                } catch (e) { log.push("addPort:" + e.message); }

                (graph.getEdges() || []).forEach(function (e) {
                    ["source", "target"].forEach(function (key) {
                        const end = (key === "source") ? e.getSource() : e.getTarget();
                        if (!end || String(end.cell) !== String(cell.id)) return;
                        if (String(end.port) === NEW_ID) return;
                        if (oldIds.length && oldIds.indexOf(String(end.port)) < 0) return;
                        try { e.prop(key + "/port", NEW_ID); } catch (err) { log.push("edgePort:" + err.message); }
                    });
                });

                try {
                    if (typeof cell.removePort === "function") {
                        oldIds.forEach(function (pid) {
                            if (pid !== NEW_ID) cell.removePort(pid);
                        });
                    } else {
                        cell.prop("ports/items", [newPortItem]);
                    }
                } catch (e) { log.push("removePort:" + e.message); }

                // 5) markup + attrs 换新（旧 stem/ring 清掉，防脏数据重新落盘）
                //   ★ 必须保留 electrical-symbol 的 contentGroup 外壳，直接塞 def.markup
                //     会把 shape 的渲染结构拆掉（setMarkup 抛错 = 符号还是旧样式）。
                try {
                    cell.setMarkup([{
                        tagName: "g",
                        selector: "contentGroup",
                        children: JSON.parse(JSON.stringify(def.markup)),
                    }]);
                } catch (e) { log.push("setMarkup:" + e.message); }
                cell.attr("stem", null);
                cell.attr("ring", null);
                cell.attr("hitBox", null);
                const newAttrs = def.attrs("#0F172A");
                const pName = String(d.label || d.potentialName || (d.attributes || {})["电位名称"] || "").trim();
                if (pName) newAttrs.potName.text = pName;
                const v = String(d.voltage || (d.attributes || {})["电压"] || (d.attributes || {})["电压等级"] || "").trim();
                const sec = String(d.crossSection || (d.attributes || {})["截面"] || (d.attributes || {})["导线截面"] || "").trim();
                if (v || sec) newAttrs.voltageSpec.text = ((v ? v + " " : "") + sec).trim();
                cell.attr(newAttrs);

                // 6) 属性表键名统一到新版（电压 / 截面）
                const attrs = Object.assign({}, d.attributes || {});
                delete attrs["电压等级"];
                delete attrs["导线截面"];
                delete attrs["导线颜色"];
                if (pName) attrs["电位名称"] = pName;
                if (v) attrs["电压"] = v;
                if (sec) attrs["截面"] = sec;
                window.mergeCellData(cell, { attributes: attrs });

                // 7) 命中框（setMarkup 会丢）
                if (typeof window.__ensureHitBox === "function") window.__ensureHitBox(cell);
                migrated++;
            } catch (e) { /* 单个失败不影响整页 */ }
        });
        return migrated;
    } catch (e) { return 0; }
};

/**
 * ★ 2026-10-27：把电位源（定义点 / 连接点）的三处真源对齐 ——
 *   data.label（唯一真源） = data.potentialName = attributes["电位名称"]。
 *   成因：属性弹窗回写的 attributes 是开窗时的旧快照，会把新改的电位名覆盖回旧值
 *   （用户看到"图上 L1、属性表 +24V"）。幂等，只在真的不一致时写一次。
 */
window.__normalizePotentialSourceAttrs = function () {
    let fixed = 0;
    try {
        (graph.getNodes() || []).forEach(function (cell) {
            const d = (cell.getData && cell.getData()) || {};
            if (!/^Potential_(Definition|Connection)_Point$/.test(String(d.symbolType || ""))) return;
            const lb = String(d.label || d.potentialName || "").trim();
            if (!lb) return;
            const attrs = d.attributes || {};
            const samePotName = String(d.potentialName || "") === lb;
            const sameAttr = String(attrs["电位名称"] || "") === lb;
            if (samePotName && sameAttr) return;
            window.mergeCellData(cell, {
                potentialName: lb,
                attributes: Object.assign({}, attrs, { "电位名称": lb }),
            });
            fixed++;
        });
    } catch (e) { }
    return fixed;
};

/**
 * ★ UI → PLC 写回（用户报障③：按钮/断路器状态没同步给 PLC）。
 *   只对有映射的元件生效（映射表在 C# 侧维护）；宿主收到后走 ForceWriteSignalAsync
 *   → 真机写位 → PLC 程序重算 → 轮询回推 → 画布按真实值重绘，形成闭环。
 */
/**
 * ★ 2026-10-25（用户第 1 条）：把画布上**开关类**元件的实际状态交出去，供宿主写 PLC 输入。
 *   常开按钮：按下=1 / 松开=0；常闭按钮：未按下=1 / 按下=0；断路器：合闸=1 / 分闸=0。
 *   非开关类（线圈/电机/灯）返回 null ⇒ 宿主跳过（它们是输出，不是输入）。
 *   按钮默认松开 ⇒ 图纸一加载就是 NO=0 / NC=1，不必等用户点一次才对齐。
 */
window.__getSwitchStates = function (ids) {
    const out = {};
    (ids || []).forEach(function (id) {
        const key = String(id);
        // ★★★ 2026-10-28（用户报障「画布按钮按下 PLC 不动」）：
        //   宿主传进来的是**映射的通道地址**（A1.I0.0），不是画布 id ⇒ getCellById 必然空。
        //   ⇒ ① 先按画布 id 找；② 找不到就按通道地址解析出该通道上的操作元件再取值。
        let c = graph.getCellById ? graph.getCellById(key) : null;
        if (!c || !(c.isNode && c.isNode())) {
            const sw = window.__switchForChannel ? window.__switchForChannel(key) : null;
            c = sw || null;
        }
        if (!c) { out[key] = null; return; }
        const d = (c.getData && c.getData()) || {};
        const t = String(d.symbolType || "");
        if (/Button_NO/i.test(t)) out[key] = window.__btnPressed(c);
        else if (/Button_NC|Button_EStop/i.test(t)) out[key] = !window.__btnPressed(c);
        // ★ 铁律 87：没有显式 closed=false 就算合闸（图纸普遍不写这个字段）
        else if (/Breaker|QF_|QS_|Fuse|Switch_/i.test(t)) out[key] = (d.closed !== false);
        else out[key] = null;     // 输出类，不作输入下发
    });
    return out;
};

window.__writeSignalToPlc = function (cellId, active) {
    try {
        let val = !!active;
        // ★ 2026-10-25 报障：SB2 松开后 PLC=0 但 UI 仍激活 —— 常闭按钮（停止/急停）
        //   在 PLC 侧按"常闭接线"取值：未按下 = 1、按下 = 0。不取反的话，松开停止按钮
        //   等于告诉 PLC "停止被按下"，程序里运行位被拉掉，与画布手册状态直接打架。
        const cell = (graph.getCellById ? graph.getCellById(String(cellId)) : null);
        const t = String(((cell && cell.getData && cell.getData()) || {}).symbolType || "");
        if (/Button_NC|Button_EStop/i.test(t)) val = !val;
        // ★★★ 2026-10-28（铁律 106 的落地）：写回要用**通道地址**寻址，不能用元件 id。
        //   旧实现 post {id: cellId} ⇒ 宿主 `Mappings.ContainsKey("sb1")` 必失败 ⇒
        //   日志 `[PlcWrite] SKIP no mapping: sb1=True`，画布点按钮 PLC 全无反应。
        let target = String(cellId);
        try {
            const ch = window.__channelOfCell ? window.__channelOfCell(cellId) : null;
            if (ch && ch.sig) target = ch.sig;
        } catch (e) { }
        postToHost({ type: "plcSignalWrite", id: target, cellId: String(cellId), active: val });
    } catch (e) { }
};

// ★ 2026-10-25（用户定版）：**编辑模式 / 运行模式**
//   编辑模式（默认）= 普通绘图：不连 PLC、元件不上电、不通电高亮；
//   运行模式 = 才允许连 PLC、才做通断传播与通电着色。
window.__runMode = false;
/**
 * ★ 2026-10-25（用户第 2 条）：PLC 断开后必须**取消所有高亮**（画布回到普通外观）。
 *   与 setRunMode(false) 的区别：模式不变，只清视觉。
 */
window.clearLiveStates = function () {
    try {
        (graph.getNodes() || []).forEach(function (n) {
            ["cell-live-energized", "cell-live-motor", "cell-live-button",
             "cell-live-contactor", "cell-live-lamp"].forEach(function (cls) {
                try { window.setCellViewClass(n, cls, false); } catch (e) { }
            });
            try { window.__syncMotorGear(n, false); } catch (e) { }
        });
        (graph.getEdges() || []).forEach(function (ed) {
            try { window.setCellViewClass(ed, "wire-live", false); } catch (e) { }
        });
    } catch (e) { }
    window.__plcSignalState = {};
    window.__plcRunning = false;
    return true;
};

/**
 * ★ 2026-10-25（用户第 2 条"PLC 断开也要取消高亮"）：
 *   上电条件 = **运行模式** 且（PLC/仿真在线 或 这张图根本没有 PLC I/O）。
 *   这样断开连接后即使有零星的定时重绘，画布也不会再亮起来。
 */
window.__liveAllowed = function () {
    if (!window.__runMode) return false;
    if (window.__plcLive) return true;
    try { return !window.__hasPlcIo(); } catch (e) { return false; }
};

window.setRunMode = function (on) {
    window.__runMode = !!on;
    // ★★ 2026-10-27 用户报障「页7不高亮 / N·PE 干线不流」的第三个成因：
    //   切到运行模式后**没有任何一处触发重绘**（只有点开关/PLC 推信号才画）。
    //   没有 PLC I/O 的页（如总电源分配）永远不会自己亮 ⇒ 看着"整页没电"。
    //   这里切模式即重绘一次（编辑模式仍不施色）。
    if (window.__runMode) {
        try { if (window.__liveAllowed()) window.applyManualState(); } catch (e) { }
    }
    if (!window.__runMode) {
        // 关掉运行模式 ⇒ 立刻清掉所有通电着色，回到"普通绘图"外观
        try {
            (graph.getNodes() || []).forEach(function (n) {
                ["cell-live-energized", "cell-live-motor", "cell-live-button",
                 "cell-live-contactor", "cell-live-lamp", "cell-btn-pressed"].forEach(function (cls) {
                    try { window.setCellViewClass(n, cls, false); } catch (e) { }
                });
                try { window.__syncMotorGear(n, false); } catch (e) { }
            });
            // 按压态一并复位，避免按钮/文字残留黄光
            window.__manual.pressed = {};
            window.__refreshButtonRoles();
            (graph.getEdges() || []).forEach(function (ed) {
                try { window.setCellViewClass(ed, "wire-live", false); } catch (e) { }
            });
        } catch (e) { }
    }
    return window.__runMode;
};

window.applyManualState = function () {
    const r = window.__manualRoles();
    const m = window.__manual;

    // 编辑模式 / 未连接 PLC 的 PLC 图：只画按钮原有姿态，不做通电传播
    if (!window.__liveAllowed()) { window.__paintButtonAll(); return { on: false, reason: window.__runMode ? "PLC 未连接" : "编辑模式" }; }

    // 总闸分闸 ⇒ 全图无电（电源侧保留示意）
    if (!m.qf) { m.kmOn = false; }

    // 清空
    (graph.getNodes() || []).forEach(function (n) {
        ["cell-live-energized", "cell-live-motor", "cell-live-button",
         "cell-live-contactor", "cell-live-lamp"].forEach(function (cls) {
            try { window.setCellViewClass(n, cls, false); } catch (e) { }
        });
        try { window.__syncMotorGear(n, false); } catch (e) { }
    });
    (graph.getEdges() || []).forEach(function (e) {
        try { window.setCellViewClass(e, "wire-live", false); } catch (e) { }
    });

    // 电源侧"有电"示意 —— ★ 2026-10-26 修正：必须服从失电语义。
    //   旧实现无条件把 PDP/母线点亮 ⇒ 总闸分闸后「+24V / 0V / 连接点」仍亮，
    //   与"全站失电"自相矛盾（用户报障①的一部分）。
    const pwPre = window.__propagatePower();
    if (pwPre.sources > 0) {
        const dead = pwPre.dead || new Set();
        (graph.getNodes() || []).forEach(function (n) {
            const d = (n.getData && n.getData()) || {};
            const t = String(d.symbolType || "");
            if (!/Potential_(Definition|Connection)_Point|Busbar/i.test(t)) return;
            if (/^Busbar_Connection_Point$/i.test(t)) return;          // 连接点不是电源
            const lb = String(d.label || "").toUpperCase().trim();
            if (lb && dead.has(lb)) return;                    // 该电位已失效（总闸分闸等）
            window.setCellViewClass(n, "cell-live-energized", true);
        });
    }

    // 按钮永远按当前按压状态上色（不依赖通电）
    window.__paintButtonAll();

    // ★ 2026-10-25（用户报障：「不停按 SB1 竟然导致电路断开」）：
    //   手动态下用**拓扑迭代**求解自锁 —— 线圈能否得电完全由"当前开关状态 + KM 自保持触点"
    //   决定（真·启保停）：SB1 按下 ⇒ 线圈通 ⇒ kmOn=true ⇒ KM 常开辅助触点闭合 ⇒
    //   松开 SB1 后仍有一条并联通路 ⇒ 保持。旧实现靠一个 kmOn 布尔假自锁，反复按会抖。
    // ★ 2026-10-25（用户报障：连按 SB1 竟然把电路按断开了）：
    //   改用**经典启保停三行模型**——置位 / 复位 / 保持，与 PLC 是否在线无关。
    //   旧实现在 PLC 在线时禁止前端锁存（plcOwnsOutput），现场程序又没写自保持 ⇒
    //   松开启动就掉电；而反复按时每次都是一次"置位→掉电"，看起来就是"按几次就断开"。
    // ★ 2026-10-26（用户报障①「QF0 分闸后一切仍高亮」）：**整页无可用电源 ⇒ 运行态复位**。
    //   总闸分闸后 L1/L2/L3 失效，经电源链闭合后 +24V/0V 一并失效 ⇒ 本页连电源起点都没有，
    //   此时无论前后锁过什么，线圈/电机都不可能得电。
    if (pwPre.sources === 0) { m.kmOn = false; window.__plcRunning = false; }

    if (!m.qf) m.kmOn = false;      // 总闸（全部开关）断开 ⇒ 复位
    if (m.sb1) m.kmOn = true;       // 启动按钮按下 ⇒ 置位
    if (m.sb2) m.kmOn = false;      // 停止按钮按下 ⇒ 复位
    if (window.__plcRunning) m.kmOn = true;   // PLC 算出的运行位也可以点亮（附加）

    // ★ 2026-10-25：电源侧 → 主回路 永远按**物理通断**画（QF 合闸即亮到断点为止），
    //   与线圈是否得电解耦 —— 报障①"QF 合闸后电路不通"就是这两者被绑死造成的。
    window.__paintPotentialStatic();      // ★ 电位色（静态）
    window.__paintPowerPath(pwPre);

    if (!m.qf) {
        // ★ 2026-10-28：提前返回的分支也必须收尾（触点随线圈 + 模块重算 + 输入镜像），
        //   否则"分闸/停机"这条路上触点会残留上一帧的亮色（用户报 FR 动作后触点仍高亮）。
        try { window.__syncContactsToCoils && window.__syncContactsToCoils(); } catch (e) { }
        try { window.__paintIoModules(null); } catch (e) { }
        try { window.__syncChannelInputs(); } catch (e) { }
        return { on: false, reason: "QF 分闸" };
    }

    // ── 线圈得电后，控制回路（线圈/辅助触点/主触点/电机/热继/端子）整段点亮
    if (!m.kmOn) {
        window.__paintPotentialStatic();
        try { window.__syncContactsToCoils && window.__syncContactsToCoils(); } catch (e) { }
        try { window.__paintIoModules(null); } catch (e) { }
        try { window.__syncChannelInputs(); } catch (e) { }
        return { on: false, motors: r.motors.length };
    }

    const targets = r.coils.concat(r.mains, r.aux, r.motors, r.frs, r.terminals);
    const signals = targets.map(function (n) { return { id: n.id, active: true }; });
    window.applyPlcSignals(signals, true);   // ★ fromManual=true：直接绘制，不再转回手动状态机
    // ★ 2026-10-25：手动态也要刷新 PLC I/O 模块（否则本地按下时输入/输出模块不跟着变，
    //   只有等轮询推信号才更新 ⇒ 用户看到"多次按下结果不一致"）
    // ★ 2026-10-28：右键热继「动作」后，回流侧无向 BFS 仍可能把线圈点亮 ⇒ 统一复核撤色
    if (!window.__noEnforce) { try { window.__enforceBlockedPaths(); } catch (e) { } }
    // ★ 2026-10-28「触点依据线圈」：线圈撤色后同设备触点/主触点一起撤色，再重算模块
    try { window.__syncContactsToCoils && window.__syncContactsToCoils(); } catch (e) { }
    try { window.__paintIoModules(null); } catch (e) { }
    // ★ 2026-10-28：画布状态变了 ⇒ 把输入通道的现场值镜像给 PLC（反馈触点随线圈）
    try { window.__syncChannelInputs(); } catch (e) { }
    return { on: true, motors: r.motors.length };
};

/** 所有按钮按**各自**的按压状态重绘（不再按角色统一刷） */
window.__paintButtonAll = function () {
    (graph.getNodes() || []).forEach(function (n) {
        const t = String(((n.getData && n.getData()) || {}).symbolType || "");
        if (/Button_NO|Button_NC|Button_EStop/i.test(t)) {
            window.__paintButton(n, window.__btnPressed(n));
        }
    });
};

/**
 * ★ 右键「按下 / 松开」（按钮类元件）
 *   SB1（常开启动）：按下 ⇒ 线圈得电并**自锁**（松开后保持）
 *   SB2（常闭停止）：按下 ⇒ 线圈失电，松开后仍停机（需重新按启动）
 */
window.pressButton = function (cellId, pressed) {
    const cell = graph.getCellById(String(cellId));
    if (!cell) return false;
    const d = (cell.getData && cell.getData()) || {};
    const t = String(d.symbolType || "");
    const lb = String(d.label || "");
    const isStart = /Button_NO/i.test(t) || /启动/.test(lb);
    const isStop = /Button_NC|Button_EStop/i.test(t) || /停止/.test(lb);

    // ★ 2026-10-25（用户第 2 条"UI 只读取 PLC 计算结果"）：
    //   PLC 在线时，前端**不再自己锁存运行态**，只把按钮姿态 + 输入位改掉，
    //   等 PLC 算完把 运行位 推回来才点亮（否则就是前端的假状态）。
    const kind = window.__btnKindOf(cell);
    window.__setBtnPressed(cell, !!pressed);
    if (isStart) {
        // ★ 2026-10-25：启动即置位（自保持由 kmOn 保持，松开不清零）——
        //   不再受 "PLC 在线就不许前端锁存" 的限制，否则现场程序没写自保持就必掉电。
        if (pressed && window.__manual.qf) window.__manual.kmOn = true;
    } else if (isStop) {
        if (pressed) {
            // ★ 启保停铁律：**停止优先、按下即断**（常闭按钮一断，自保持回路立刻失电）。
            //   PLC 在线时也立刻断 —— 不等 PLC 扫描周期，避免"按了停止还亮着"的错觉；
            //   PLC 随后若算出 0 会把这个状态再确认一遍，若算出 1（程序有问题）也会被推回来。
            window.__manual.kmOn = false;
            if (window.__plcSignalState) {
                (graph.getNodes() || []).forEach(function (nn) {
                    const t = String(((nn.getData && nn.getData()) || {}).symbolType || "");
                    if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(t)) {
                        window.__plcSignalState[String(nn.id)] = false;
                    }
                });
                window.__plcRunning = false;
            }
        }
    }
    // ★ 2026-10-25 报障③：按钮是**点动**的 —— 按下写 true、松开写 false，
    //   自锁由 PLC 程序（或 KM 自保持回路）完成，不能靠前端假自锁。
    window.__writeSignalToPlc(cellId, !!pressed);

    window.applyManualState();
    try {
        const rr = window.__manualRoles();
        const kmOn = !!window.__manual.kmOn;
        const mk = (arr) => arr.map(function (n) { return { id: n.id, active: kmOn }; });
        const signals = mk(rr.coils).concat(mk(rr.mains), mk(rr.aux), mk(rr.motors), mk(rr.frs), mk(rr.terminals));
        window.__lastPlcSignals = signals;
        if (window.__onManualSignal) window.__onManualSignal(signals);
    } catch (e) { }
    try { window.__markDiagramDirty && window.__markDiagramDirty(); } catch (e) { }

    // ★ 2026-10-25 用户定版「普通按钮只有一个动作：按下」：
    //   点动按钮按下后 ~260ms 自动弹回（模拟松手），并补发一次 0 给 PLC。
    //   ★ 连按修复：每次按下先撤销上一次未触发的释放定时器，否则"上一次的释放"
    //     会在这一次按下期间触发 → 视觉/状态抖动（用户报障"按下后动作两次"）。
    const idKey = String(cellId);
    if (!window.__btnReleaseTimers) window.__btnReleaseTimers = {};
    if (window.__btnReleaseTimers[idKey]) {
        clearTimeout(window.__btnReleaseTimers[idKey]);
        window.__btnReleaseTimers[idKey] = null;
    }
    if (kind === "momentary" && pressed && !window.__btnEcho) {
        window.__btnReleaseTimers[idKey] = setTimeout(function () {
            window.__btnReleaseTimers[idKey] = null;
            const c2 = graph.getCellById(idKey);
            if (!c2) return;
            window.pressButton(idKey, false);
        }, 260);
    }
    return true;
};

/**
 * ★ 2026-10-25：旋转按钮（Switch_Selector / _V）—— 自动 / 手动 / 停止 三档。
 *   位置存在 data.position，档位文字更新到 spec 标签上（不改图形几何）。
 */
window.setSelectorPosition = function (cellId, pos) {
    const cell = graph.getCellById(String(cellId));
    if (!cell) return false;
    const p = String(pos || "自动");
    if (["自动", "手动", "停止"].indexOf(p) < 0) return false;
    window.__manual.position[String(cellId)] = p;
    const d = cell.getData() || {};
    d.position = p;
    cell.setData(d);
    try { cell.setAttrByPath("spec/text", p); } catch (e) { }
    try { window.__markDiagramDirty && window.__markDiagramDirty(); } catch (e) { }
    postToHost({ type: "statusNotice", message: `旋转按钮已切到「${p}」档` });
    if (window.__runMode) window.applyManualState();
    return true;
};

window.setSwitchClosed = function (cellId, closed) {
    const cell = graph.getCellById(String(cellId));
    if (!cell) return false;
    const d = cell.getData() || {};
    d.closed = !!closed;
    cell.setData(d);
    // ★ 跨页同路关联（2026-10-26 语义①：断路器只断同路）：记全局开关状态 +
    //   BFS 收集该开关**下游**的电位名（中断点 label），跨页判定"同路"用。
    window.__switchStates = window.__switchStates || {};
    window.__switchStates[String(cellId)] = !!closed;
    try {
        window.__switchGates = window.__switchGates || {};
        // ★ 2026-10-26 用户定版：「QF0 底部是进线、上部是输出，分闸后**上部**取消高亮」。
        //   端子号奇偶不可靠 —— 同一 Breaker_3P 符号在本工程被正接/反接混用
        //   （QF0 进线在 2/4/6，QF1 进线在 1/3/5）。改为按**图纸语义**判进/出线：
        //     ① 某一侧挂着电位定义点 PDP / 母线（电位在此"定义"）⇒ 该侧是进线；
        //     ② 否则某一侧的电位名属于"已知被定义过的电位"（__definedPots）⇒ 该侧进线；
        //     ③ 都判不出 ⇒ 回退 IEC 端子号（1/3/5 进线、2/4/6 出线）。
        //   门控（跨页失电）取**两侧电位名并集**：本工程 QF0 出线侧的中断点被标成 U7/U8/U9
        //   （器件位号），下一页却用 "L1" 引用同一路 —— 只门控一侧会漏掉跨页。
        //   但**画布显示**上，进线侧的"电位定义点"仍算带电（电网侧始终有电）。
        const typeOf2 = function (c) { return String(((c.getData && c.getData()) || {}).symbolType || ""); };
        const potInfo = function (c) {
            const t = typeOf2(c);
            if (!/Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint/i.test(t)) return null;
            if (/^Busbar_Connection_Point$/i.test(t)) return null;
            const lb = String(((c.getData && c.getData()) || {}).label || "").trim().toUpperCase();
            if (!lb || /PE|地|EARTH/.test(lb)) return null;
            return { label: lb, isPd: /Potential_(Definition|Connection)_Point|Busbar/i.test(t) };
        };
        const portOf = function (e2, fromSource) {
            try {
                const st = e2.getSource ? e2.getSource() : (e2.getData() || {}).source;
                const tt = e2.getTarget ? e2.getTarget() : (e2.getData() || {}).target;
                return fromSource ? (st && st.port) : (tt && tt.port);
            } catch (err) { return null; }
        };
        const parityOf = function (portId) {
            const m = String(portId == null ? "" : portId).match(/\d+/);
            if (!m) return "even";                 // 端子号不可解析 ⇒ 归入出线组（保守）
            return parseInt(m[0], 10) % 2 === 1 ? "odd" : "even";
        };

        // 两侧（按端子奇偶分组）各扫 2 跳内的电位信息
        const sideOf = { odd: { pots: new Set(), hasPd: false, cells: [] },
                         even: { pots: new Set(), hasPd: false, cells: [] } };
        (graph.getConnectedEdges(cell) || []).forEach(function (e2) {
            if (!e2) return;
            const fromSrc = String(e2.getSourceCellId()) === String(cell.id);
            const other = fromSrc ? e2.getTargetCell() : e2.getSourceCell();
            if (!other) return;
            const g = parityOf(portOf(e2, fromSrc));
            sideOf[g].cells.push(other);
            const seen2 = new Set([String(cell.id)]);
            let fr = [other], hop = 0;
            while (fr.length && hop++ < 2) {
                const nx = [];
                fr.forEach(function (c) {
                    if (!c || seen2.has(String(c.id))) return;
                    seen2.add(String(c.id));
                    const pi = potInfo(c);
                    if (pi) { sideOf[g].pots.add(pi.label); if (pi.isPd) sideOf[g].hasPd = true; }
                    if (pi || /Corner|TNode|Terminal|Jumper|Connection|Separator|Busbar/i.test(typeOf2(c))) {
                        (graph.getConnectedEdges(c) || []).forEach(function (e3) {
                            if (!e3) return;
                            const o3 = (String(e3.getSourceCellId()) === String(c.id)) ? e3.getTargetCell() : e3.getSourceCell();
                            if (o3 && !seen2.has(String(o3.id))) nx.push(o3);
                        });
                    }
                });
                fr = nx;
            }
        });

        const definedPots = new Set((window.__definedPots || []).map(function (x) { return String(x).toUpperCase(); }));
        ["odd", "even"].forEach(function (k) {
            if (sideOf[k].hasPd) sideOf[k].pots.forEach(function (p) { definedPots.add(String(p).toUpperCase()); });
        });
        const feedGroup = (function () {
            const byPdp = ["odd", "even"].find(function (k) { return sideOf[k].hasPd; });
            if (byPdp) return byPdp;
            const byName = ["odd", "even"].find(function (k) {
                return Array.from(sideOf[k].pots).some(function (p) { return definedPots.has(String(p).toUpperCase()); });
            });
            if (byName) return byName;
            if (sideOf.odd.cells.length && !sideOf.even.cells.length) return "odd";
            if (sideOf.even.cells.length && !sideOf.odd.cells.length) return "even";
            return "odd";                          // 回退 IEC：奇数端子 = 进线
        })();
        const outGroup = feedGroup === "odd" ? "even" : "odd";

        // 门控集合 = 两侧并集（跨页用）
        const pots = new Set();
        ["odd", "even"].forEach(function (k) {
            sideOf[k].pots.forEach(function (p) { pots.add(p); });
        });
        // 进线侧电位名（该侧的电位定义点在画布上仍算带电）
        const feedPots = Array.from(sideOf[feedGroup].pots);
        const outPots = Array.from(sideOf[outGroup].pots);

        window.__switchGates[String(cellId)] = {
            closed: !!closed,
            potentials: Array.from(pots),
            feedPots: feedPots,
            outPots: outPots,
            feedSide: feedGroup,
            outSide: outGroup,
        };
        // ★ 2026-10-27：**分闸即上报**（不等保存）。宿主据此把门控下发给其它页，
        //   前端重载/换页也不会丢；并回显到状态栏，便于确认是否真的学到了门控。
        try { postToHost({ type: "switchGates", id: String(cellId), closed: !!closed, gates: Array.from(pots) }); } catch (e) { }
        try {
            const nm = String(((cell.getData && cell.getData()) || {}).label || cellId);
            postToHost({
                type: "statusNotice",
                message: closed
                    ? `${nm} 已合闸`
                    : `${nm} 已分闸${pots.size ? "，门控电位：" + Array.from(pots).join("/") : "（未收集到下游电位）"}`,
            });
        } catch (e) { }
    } catch (e) { }
    try {
        ["l1", "l2", "l3"].forEach(function (k) {
            const x = k === "l1" ? 20 : (k === "l2" ? 60 : 100);
            cell.attr(k, closed ? { x1: x, y1: 15, x2: x, y2: 45 }
                                : { x1: x, y1: 15, x2: x + 14, y2: 30 });
        });
    } catch (e) { }
    try { window.__markDiagramDirty && window.__markDiagramDirty(); } catch (e) { }
    // ★ 2026-10-27（用户报障「QF1 分闸后 KM1 反馈触点那条路还亮」）：
    //   反馈触点的通断挂在 running（kmOn/plcRunning）上。断路器分闸后线圈支路已无电，
    //   若 kmOn 还留着上一次的锁存值，反馈触点就会一直"闭合"、那条 +24V 支路保持点亮。
    //   判据：分闸的断路器 6 跳内存在线圈/电机 ⇒ 该断路器控制了这台负载 ⇒ 运行态复位。
    if (!closed) {
        try {
            const seen2 = new Set([String(cell.id)]);
            let fr2 = [cell], hop2 = 0, hitsCoil = false;
            while (fr2.length && hop2++ < 6 && !hitsCoil) {
                const nx2 = [];
                fr2.forEach(function (c2) {
                    (graph.getConnectedEdges(c2) || []).forEach(function (e4) {
                        if (!e4) return;
                        const o4 = (String(e4.getSourceCellId()) === String(c2.id)) ? e4.getTargetCell() : e4.getSourceCell();
                        if (!o4 || seen2.has(String(o4.id))) return;
                        seen2.add(String(o4.id));
                        const t4 = String(((o4.getData && o4.getData()) || {}).symbolType || "");
                        if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil|Motor/i.test(t4)) { hitsCoil = true; return; }
                        nx2.push(o4);
                    });
                });
                fr2 = nx2;
            }
            if (hitsCoil) {
                window.__manual.kmOn = false;
                window.__plcRunning = false;
                if (window.__plcSignalState) {
                    (graph.getNodes() || []).forEach(function (nn) {
                        const tt = String(((nn.getData && nn.getData()) || {}).symbolType || "");
                        if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(tt)) window.__plcSignalState[String(nn.id)] = false;
                    });
                }
            }
        } catch (e) { }
    }

    // ★ 只改**这一个**开关的 closed，总闸状态由全部开关派生（不再互相影响）
    window.__refreshSwitchRoles();
    if (!closed && !window.__plcLive && !window.__manual.qf) window.__manual.kmOn = false;   // 全部开关断开 ⇒ 停机

    // ★ 2026-10-25 报障③：断路器合/分闸同样写回 PLC（有映射才写，无映射由 C# 侧忽略并记日志）
    window.__writeSignalToPlc(cellId, !!closed);

    // ★ 与 PLC 信号表打通：把"手动 KM 得电"翻译成等价的 PLC 信号，
    //   这样面板 400ms 定时刷新时（它读 service.Snapshot）看到的值与手动一致，
    //   不会反过来把画面冲掉；用户说的"必须在面板切换 SB1 才亮"就是这个断层。
    try {
        const rr = window.__manualRoles();
        const kmOn = !!window.__manual.kmOn;
        const mk = (arr) => arr.map(function (n) { return { id: n.id, active: kmOn }; });
        const signals = mk(rr.coils).concat(mk(rr.mains), mk(rr.aux), mk(rr.motors), mk(rr.frs), mk(rr.terminals));
        window.__lastPlcSignals = signals;
        if (window.__onManualSignal) window.__onManualSignal(signals);
    } catch (e) { }

    window.applyManualState();
    return true;
};

    // ★ 2026-10-25（用户报障：SB2 的输入模块 / 输出模块一直不高亮）：
    //   I/O 模块必须**按自己通道的信号**点：泛化 BFS 会把整排模块一起点亮
    //   （共用 24V 母线/公共端，两跳内互相可达），看起来就是"全都亮"或"全都不亮"。
    //   这里的判据：模块 2 跳内是否连着一个**已映射且该位为 1** 的元件。
window.__paintIoModules = function (list) {
    try {
        {
            const effectiveList = Array.isArray(list) ? list : [];
            const activeSet = new Set(effectiveList.filter(function (s) { return s && s.active; })
                .map(function (s) { return String(s.id); }));
            const mappedSet = new Set(effectiveList.map(function (s) { return String(s.id); }));
            // ★★★ 2026-10-28 用户报障「一个输入和一个输出通道 UI 和 PLC 没对上（UI 高亮、PLC=0）」
            //   根因：UI 的 IO 通道亮度是**前端自己按回路闭合/下游负载算**的，与 PLC 实际位无关。
            //   正解：**只要该通道有 PLC 位数据（映射被轮询到），亮度一律以 PLC 位为准**；
            //        连"从没收到过该通道"（未映射/未轮询）才退回前端估算。
            const up = function (x) { return String(x || "").trim().toUpperCase(); };
            const reportedKeys = new Set();
            const activeKeys = new Set();
            (effectiveList || []).forEach(function (s) {
                if (!s) return;
                if (s.id) reportedKeys.add(up(s.id));
                if (s.srcId) reportedKeys.add(up(s.srcId));
                if (s.active) {
                    if (s.id) activeKeys.add(up(s.id));
                    if (s.srcId) activeKeys.add(up(s.srcId));
                }
            });
            (graph.getNodes() || []).forEach(function (mod) {
                const mt = String(((mod.getData && mod.getData()) || {}).symbolType || "");
                if (!/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(mt)) return;
                // ★★★ 2026-10-28「UI 必须和 PLC 对上」：
                //   只要该模块的**任一通道**收到过 PLC 位数据（映射已被轮询），模块亮度
                //   **一律以 PLC 位为准**，不再用前端估算（回路闭合/下游负载）。
                //   这就是用户报的「UI 高亮、PLC=0」——旧实现纯前端算，天然对不上。
                {
                    const d0 = (mod.getData && mod.getData()) || {};
                    const portTexts0 = (mod.getPorts ? mod.getPorts() : []).map(function (p) {
                        return up((((p.attrs || {}).text || {}).text));
                    }).filter(function (x) { return !!x; });
                    const bitKeys = [up(mod.id), up(d0.address), up(d0.label)].concat(portTexts0)
                        .filter(function (x) { return !!x; });
                    // ★ 用户设计：通道可写成「A1.Q0.0」（A1 = PLC 设备标识符，分布式 IO 只是它的一部分）
                    //   ⇒ 匹配时既要精确等值，也要认「<任意设备标识符>.<通道地址>」这种带前缀的写法。
                    const chanMatch = function (set) {
                        return bitKeys.some(function (k) {
                            if (set.has(k)) return true;
                            for (const cand of set) {
                                if (cand.length > k.length && cand.slice(-(k.length + 1)) === "." + k) return true;
                            }
                            return false;
                        });
                    };
                    const hasBit = chanMatch(reportedKeys);
                    // ★★★ 2026-10-28 用户纠正（定版，优先级最高）：
                    //   **输入（DI）看 UI 电路是否导通**（按钮按下/触点闭合 ⇒ 有电流 ⇒ 亮），
                    //   **输出（DQ）才看 PLC 位**（通道=1 才亮，并向下游送电）。
                    //   上一版把两者都按 PLC 位判 ⇒ 输入侧与图纸回路表现不一致（用户判错）。
                    if (hasBit && /Output|_DQ/i.test(mt)) {
                        const bitOn = chanMatch(activeKeys);
                        try { window.setCellViewClass(mod, "cell-live-energized", bitOn); } catch (e) { }
                        return;
                    }
                }
                // ★ 判据（按模块类型）：
                //   DI 输入模块 → 看**一跳内的按钮**：常开按下 / 常闭未按下 = 该通道位为 1 ⇒ 亮；
                //   DQ 输出模块 → 看**一跳内的线圈**是否得电（kmOn / PLC 运行位）⇒ 亮；
                //   都没有就直接相连的元件时，退回"一跳内已映射元件是否 active"。
                const hop1 = [];
                (graph.getConnectedEdges(mod) || []).forEach(function (edge) {
                    if (!edge) return;
                    const other = (String(edge.getSourceCellId()) === String(mod.id)) ? edge.getTargetCell() : edge.getSourceCell();
                    if (other) hop1.push(other);
                });
                const hop1Mapped = hop1.filter(function (c) { return mappedSet.has(String(c.id)); });
                const running = !!window.__manual.kmOn || !!window.__plcRunning;
                let on = null;
                if (/Output|_DQ/i.test(mt)) {
                    // ★ 根因③（2026-10-26 用户报障「PLC 输出 1 却没有高亮」）：DQ 模块亮的
                    //   **直接判据 = 信号位本身**（PLC 推 Q0.0=1 ⇒ 通道亮）。旧实现只看
                    //   "一跳内线圈是否已亮"——DQ 与线圈之间串了 FR 常闭触点（两跳）就断，
                    //   线圈链一断 DQ 连坐不亮。信号位驱动优先，线圈判据作补充。
                    //   匹配三路：① 解析后的画布 id ② 全局 __switchStates 无关——这里是信号表
                    //   ② 模块 address（Q0.0 等）③ 模块 label 位号（PLC-DQ1）——映射 NodeId 形式不定
                    const modId = String(mod.id);
                    const modAddr = String(((mod.getData && mod.getData()) || {}).address || "").toUpperCase();
                    const modLabel = String(((mod.getData && mod.getData()) || {}).label || "").toLowerCase().replace(/\s+/g, "");
                    if (activeSet.has(modId)
                        || (modAddr && effectiveList.some(function (s2) { return s2 && s2.active && String(s2.id || "").toUpperCase() === modAddr; }))
                        || (modLabel && effectiveList.some(function (s2) {
                            return s2 && s2.active && String(s2.id || "").toLowerCase().replace(/\s+/g, "") === modLabel;
                        }))) {
                        on = true;
                    }
                    // ★ 2026-10-26 用户报障③「PLC 输出 1 时一直不高亮」根因：
                    //   旧判据只看**一跳内**的线圈，而 DQ 与线圈之间常串 FR 常闭触点/中间端子
                    //   （本工程 dq1→FR1 常闭→KM1 线圈 两跳）⇒ coils 恒为空 ⇒ DQ 永不点亮。
                    //   现在沿"非负载"元件向下游 BFS（≤4 跳）找它驱动的负载（线圈/电机/灯）。
                    const loads = [];
                    {
                        const seenL = new Set([String(mod.id)]);
                        let ql = [mod];
                        let hopL = 0;
                        while (ql.length && hopL++ < 4) {
                            const nq = [];
                            ql.forEach(function (c) {
                                (graph.getConnectedEdges(c) || []).forEach(function (e3) {
                                    if (!e3) return;
                                    const other = (String(e3.getSourceCellId()) === String(c.id)) ? e3.getTargetCell() : e3.getSourceCell();
                                    if (!other || seenL.has(String(other.id))) return;
                                    seenL.add(String(other.id));
                                    const t3 = String(((other.getData && other.getData()) || {}).symbolType || "");
                                    if (/Coil|Motor|Lamp|Light|HL_/i.test(t3)) { loads.push(other); return; }
                                    // 中间件（触点/端子/模块/热继）继续往下找
                                    if (/Contact|FR_|Thermal|Terminal|TNode|Corner|Jumper|Busbar|Connection|PLC_/i.test(t3)) nq.push(other);
                                });
                            });
                            ql = nq;
                        }
                    }
                    // ★★ 2026-10-28 用户定版「信号映射只映射 PLC IO 通道」：
                    //   映射的左侧 = UI 中的**通道地址**（就是模块端口上的文字，如 Q0.0 / Q0.1），
                    //   右侧 = PLC 实际地址（DB1.DBX0.0）。通道位=1 时，该通道所在模块直接亮，
                    //   不再依赖"映射位落在哪个元件上"（旧模型按位号猜，反馈/多通道必错）。
                    if (on !== true) {
                        const portTexts = (mod.getPorts ? mod.getPorts() : []).map(function (p) {
                            const tx = (p && p.attrs && p.attrs.text) ? p.attrs.text.text : "";
                            return String(tx || "").trim().toUpperCase();
                        }).filter(function (x) { return !!x; });
                        if (portTexts.length) {
                            const chHit = effectiveList.some(function (s2) {
                                if (!s2 || !s2.active) return false;
                                const key = String(s2.srcId || s2.id || "").trim().toUpperCase();
                                return key && portTexts.indexOf(key) >= 0;
                            });
                            // ★ 只在命中时置 true；未命中必须保持 null，让后面"下游负载/running"兜底继续生效
                            if (chHit) on = true;
                        }
                    }
                    if (on === null && loads.length) {
                        // 输出通道亮的条件 = 它驱动的负载确实已点亮（含同设备位号联动点亮）
                        on = loads.some(function (c) {
                            const v = graph.findViewByCell(c);
                            return !!(v && v.container && String(v.container.getAttribute("class") || "").includes("cell-live-energized"));
                        });
                        // 兜底：PLC 运行位为 1 且本页只有一个输出模块时，直接跟随运行位
                        if (!on && running) {
                            const dqCount = (graph.getNodes() || []).filter(function (n) {
                                return /PLC_Output|_DQ/i.test(String(((n.getData && n.getData()) || {}).symbolType || ""));
                            }).length;
                            on = dqCount <= 1;
                        }
                    }
                } else {
                    // ★ 2026-10-26 语义⑤（用户拍板）：DI **沿导电路径找按钮**（一跳几何邻接不够——
                    //   按钮与 DI 之间隔端子/T 节点/拐角时旧判据失效）。沿导通的无源件 BFS（≤8 跳）。
                    const btns = [];
                    {
                        const seenD = new Set([String(mod.id)]);
                        const qd = [mod];
                        let hopsD = 0;
                        while (qd.length && hopsD++ < 8) {
                            const c = qd.shift();
                            (graph.getConnectedEdges(c) || []).forEach(function (e2) {
                                if (!e2) return;
                                const other = (String(e2.getSourceCellId()) === String(c.id)) ? e2.getTargetCell() : e2.getSourceCell();
                                if (!other || seenD.has(String(other.id))) return;
                                seenD.add(String(other.id));
                                const t2 = String(((other.getData && other.getData()) || {}).symbolType || "");
                                // ★★ 2026-10-28 用户报障「KM1 高亮但 PLC 输入不高亮」：
                                //   DI 通道亮的物理事实是"该输入回路有电流流过"（铁律 48），
                                //   串在这条回路上的不只是按钮，还有**接触器辅助触点 / 热继辅助触点**
                                //   （KM1 的 13-14 反馈接 DI）。旧判据只认 Button_ ⇒ 反馈输入永不亮。
                                if (/Button_|Switch_|Contact|FR_Contact|FR_Thermal|ThermalRelay/i.test(t2)) { btns.push(other); return; }
                                // 只沿永远导体继续（铁律 68：端子/拐点/T/母线/电位点/中断点/继电器座），
                                // 不穿开关/负载/线圈 —— 中断点 InterruptionPoint 也是跨页导体，必须放行。
                                if (/Terminal|TNode|Corner|Jumper|Cross|Busbar|Potential|Connection|Separator|InterruptionPoint|InterconnectionPoint/i.test(t2)) qd.push(other);
                            });
                        }
                    }
                    if (btns.length) {
                        on = btns.some(function (c) {
                            const t2 = String(((c.getData && c.getData()) || {}).symbolType || "");
                            // 按钮：按"实际状态"（常闭未按下=1 / 常开按下=1）
                            if (/Button_NC|Button_EStop/i.test(t2)) return !window.__btnPressed(c);
                            if (/Button_NO/i.test(t2)) return window.__btnPressed(c);
                            // 触点（接触器/热继辅助、旋转开关）：按串联通断判定（铁律 48/66）
                            return window.__isConducting(c);
                        });
                    }
                }
                if (on === null && hop1Mapped.length > 0) {
                    // 有直接相连的映射元件 ⇒ 只看它们（避免经公共 24V 母线串到别的通道）
                    on = hop1Mapped.some(function (c) { return activeSet.has(String(c.id)); });
                } else if (on === null) {
                    // ② 没有直接相连的（中间隔了端子/母线）⇒ 再放宽到两跳
                    on = false;
                    const seen = new Set([mod.id]);
                    let frontier = [mod];
                    for (let hop = 0; hop < 2 && !on; hop++) {
                        const next = [];
                        frontier.forEach(function (c) {
                            (graph.getConnectedEdges(c) || []).forEach(function (edge) {
                                if (!edge) return;
                                const other = (String(edge.getSourceCellId()) === String(c.id)) ? edge.getTargetCell() : edge.getSourceCell();
                                if (!other || seen.has(other.id)) return;
                                seen.add(other.id);
                                if (activeSet.has(String(other.id))) on = true;
                                if (!mappedSet.has(String(other.id))) next.push(other);
                            });
                        });
                        frontier = next;
                    }
                }
                try { window.setCellViewClass(mod, "cell-live-energized", on); } catch (e) { }
            });
        }
    } catch (e) { }
};

/**
 * ★★ 2026-10-28 用户报障「FR1 动作后下游没有断电，线圈回路没有断电」的根因与解法：
 *
 *   铁律 64：**PLC 输出是受控电源点** —— 通道=1 只是"给了电源"，
 *   电流能不能流到负载，还要看这条支路上串着的元件是否导通（常闭触点、热继、按钮…）。
 *   旧实现把"被驱动元件"（映射解析出的线圈）**直接点亮**，等于假设导线永远通 ⇒
 *   热继动作（FR 触点断开）后线圈照样亮、下游导线照样流动，与电气事实相反。
 *
 *   本函数从被驱动元件**向上游**找电源端（PLC 模块 / 电位源），只沿**导通**元件走：
 *     · 找到电源端 ⇒ 返回这条路径（nodes/edges），由调用方按"通路"着色；
 *     · 半路撞到断开的元件（FR 动作 / 按钮未按下 / 开关分闸）⇒ blocked=true，
 *       调用方**什么都不点亮**（电路确实断了）；
 *     · 都找不到（映射指向孤立元件）⇒ source=null 且 blocked=false，调用方维持旧行为。
 */
window.__collectSignalPath = function (cell, allowPot) {
    const empty = { source: null, blocked: false, nodes: [], edges: [] };
    try {
        if (!cell || !graph) return empty;
        // allowPot 默认 true；调用方先按 false 跑一趟"只找 PLC 模块"——
        // ★ 2026-10-28：按钮/触点在电源侧常直接挂 +24V 电位点，若电位点优先命中，
        //   就会画错那一侧、DI/DQ 模块反而不亮（用户报「PLC 反馈回路输入不高亮」）。
        if (allowPot === undefined) allowPot = true;
        const MODULE = /PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i;
        const POT = /Potential_(Definition|Connection)_Point|Busbar/i;
        // 取"这条导线挂在 other 上的那个端口号"——用来区分模块的**输出/输入脚**与**公共端(M/0V)**
        const portOn = function (edge, cellId) {
            try {
                const sp = edge.getSource ? edge.getSource() : null;
                const tp = edge.getTarget ? edge.getTarget() : null;
                if (sp && String(sp.cell) === String(cellId)) return String(sp.port || "");
                if (tp && String(tp.cell) === String(cellId)) return String(tp.port || "");
            } catch (e) { }
            return "";
        };
        const prev = new Map();
        let frontier = [cell], hops = 0, blocked = false, source = null;
        const seen = new Set([String(cell.id)]);
        while (frontier.length && hops < 8 && !source) {
            hops += 1;
            const next = [];
            for (const cur of frontier) {
                const es = graph.getConnectedEdges(cur) || [];
                for (const e of es) {
                    if (!e) continue;
                    const other = (String(e.getSourceCellId()) === String(cur.id)) ? e.getTargetCell() : e.getSourceCell();
                    if (!other || seen.has(String(other.id))) continue;
                    seen.add(String(other.id));
                    const t = String(((other.getData && other.getData()) || {}).symbolType || "");
                    if (POT.test(t)) {
                        // ★ 回流端（N/0V/PE/M24…）**不是电源端**，也不能穿透（铁律 62）——
                        //   否则从线圈的 A2 侧"向上找电源"会一路找到 0V 电位点，
                        //   于是"通路已断"永远判不出来，热继动作后线圈照样被判有电。
                        const lb = String(((other.getData && other.getData()) || {}).label || "").toUpperCase().trim();
                        const isReturn = /^(N|0V|-24V|M24|24VCOM|PE)$/.test(lb) || /PE|地|EARTH/.test(lb);
                        if (isReturn) continue;
                    }
                    if (MODULE.test(t)) {
                        // ★ 模块的**公共端（M / 0V / COM / L-）不是电源入点**：
                        //   线圈的回流侧最终会走到模块公共端，若把它当电源端，
                        //   "A1 侧被 FR 切断"就永远判不出来（热继动作后线圈仍亮）。
                        const pid = portOn(e, other.id).toUpperCase();
                        if (/^(M|M0|COM|0V|N|L-|-)$/.test(pid)) continue;
                        prev.set(String(other.id), { cell: cur, edge: e });
                        source = other;
                        break;
                    }
                    if (POT.test(t)) {
                        if (allowPot) {
                            prev.set(String(other.id), { cell: cur, edge: e });
                            source = other;
                            break;
                        }
                        continue;        // 只找模块的第一趟：电位点既不算源，也**不能穿透**
                    }
                    if (!window.__isConducting(other)) { blocked = true; continue; }   // 断点：这侧走不通
                    prev.set(String(other.id), { cell: cur, edge: e });
                    next.push(other);
                }
                if (source) break;
            }
            frontier = next;
        }
        const nodes = [], edges = [];
        let curId = source ? String(source.id) : null;
        while (curId) {
            const node = graph.getCellById(curId);
            if (node) nodes.push(node);
            const p = prev.get(curId);
            if (!p) break;
            if (p.edge) edges.push(p.edge);
            curId = String(p.cell.id);
        }
        return { source: source, blocked: blocked && !source, nodes: nodes, edges: edges };
    } catch (e) { return empty; }
};

/**
 * ★★ 2026-10-28：**"通路被断开元件切断"的最终闸门**。
 *
 *   为什么需要它：`__propagatePower` 是**无向** BFS，回流侧（0V/N 经其它负载可达）
 *   会把一个"正向已被 FR 动作切断"的线圈从反方向点亮（用户报「FR1 动作后线圈回路没有断电」）。
 *   逐个节点复核更可靠：凡是"向上游找不到电源端、且半路撞到断开元件"的点，
 *   一律撤掉通电着色与其相邻导线。
 *
 *   调用点：applyPlcSignals 收尾 / applyManualState 收尾（右键动作、复位后同样生效）。
 */
/**
 * ★★ 2026-10-28：**负载是否真的"两端接通"**（电源侧 + 回流侧都必须通）。
 *
 *   用户报「FR1 动作后线圈回路没有断电」——因为 FR 常闭触点串在**回流侧**，
 *   从线圈往上找电源仍能找到 DQ 模块（走另一端子），单路径搜索判不出"回路断了"。
 *   正确判据：按**端口分侧**（A1/A2），一侧能导通到电源端、另一侧能导通到回流端，
 *   两端都通才算有电；任何一侧被 FR 动作/按钮未按下/开关分闸切断 ⇒ 负载不该亮。
 */
window.__loadPathOk = function (loadCell) {
    try {
        if (!loadCell || !graph) return { ok: true };
        const MODULE = /PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i;
        // ★ 2026-10-28 用户定版「电位也可以是中断点」：回流端判定必须含中断点，
        //   否则从灯的 X2 侧找不到 0V 中断点 ⇒ 误判"回路不通" ⇒ 灯被收尾闸门撤色。
        const POT = /Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint|InterconnectionPoint/i;
        const isReturn = function (lb) {
            return /^(N|0V|-24V|M24|24VCOM|PE|M|M0|COM)$/.test(lb) || /PE|地|EARTH/.test(lb);
        };
        const portOn = function (edge, cellId) {
            try {
                const sp = edge.getSource ? edge.getSource() : null;
                const tp = edge.getTarget ? edge.getTarget() : null;
                if (sp && String(sp.cell) === String(cellId)) return String(sp.port || "");
                if (tp && String(tp.cell) === String(cellId)) return String(tp.port || "");
            } catch (e) { }
            return "";
        };
        const sides = new Map();
        (graph.getConnectedEdges(loadCell) || []).forEach(function (e) {
            const pid = portOn(e, loadCell.id) || "_";
            if (!sides.has(pid)) sides.set(pid, []);
            sides.get(pid).push(e);
        });
        if (sides.size < 2) return { ok: true };      // 只有一端（或端口不可知）→ 不拦

        // 单侧探测：返回 { found:是否到达目标端, blocked:半路是否撞到断开元件 }
        const probeSide = function (edges, wantReturn) {
            const seen = new Set([String(loadCell.id)]);
            let frontier = [];
            edges.forEach(function (e) {
                const o = (String(e.getSourceCellId()) === String(loadCell.id)) ? e.getTargetCell() : e.getSourceCell();
                if (o && !seen.has(String(o.id))) { seen.add(String(o.id)); frontier.push(o); }
            });
            let hops = 0, blocked = false;
            while (frontier.length && hops < 8) {
                hops += 1;
                const next = [];
                for (const cur of frontier) {
                    const d = (cur.getData && cur.getData()) || {};
                    const t = String(d.symbolType || "");
                    const lb = String(d.label || "").toUpperCase().trim();
                    if (POT.test(t)) {
                        if (isReturn(lb)) { if (wantReturn) return { found: true, blocked: blocked }; continue; }
                        if (!wantReturn) return { found: true, blocked: blocked };
                        continue;
                    }
                    if (MODULE.test(t)) {
                        // ★★★ 2026-10-28 用户报障「PLC 没输出，指示灯却亮了」：
                        //   电源侧的模块**必须有输出**（通道位=1）才算"通"；通道全 0 视为阻断。
                        //   否则 loadPathOk 会认为"能到达模块 ⇒ 两端都通" ⇒ 灯不被撤色。
                        if (!wantReturn && /Output|_DQ/i.test(t)) {
                            const b = window.__channelBitOf ? window.__channelBitOf(cur) : null;
                            if (b === false) { blocked = true; continue; }
                        }
                        // 模块：输出/输入脚 = 电源侧；公共端(M/0V/COM) = 回流侧
                        const modEdges = graph.getConnectedEdges(cur) || [];
                        let isCommon = false;
                        modEdges.forEach(function (e3) {
                            const pid = portOn(e3, cur.id).toUpperCase();
                            if (/^(M|M0|COM|0V|N|L-|-)$/.test(pid)) isCommon = true;
                        });
                        if (wantReturn ? isCommon : !isCommon) return { found: true, blocked: blocked };
                        continue;
                    }
                    if (!window.__isConducting(cur)) { blocked = true; continue; }   // 断点：这侧走不通
                    (graph.getConnectedEdges(cur) || []).forEach(function (e2) {
                        const o2 = (String(e2.getSourceCellId()) === String(cur.id)) ? e2.getTargetCell() : e2.getSourceCell();
                        if (o2 && !seen.has(String(o2.id))) { seen.add(String(o2.id)); next.push(o2); }
                    });
                }
                frontier = next;
            }
            return { found: false, blocked: blocked };
        };

        const keys = Array.from(sides.keys());
        let anyBlocked = false;
        for (let i = 0; i < keys.length; i += 1) {
            for (let j = 0; j < keys.length; j += 1) {
                if (i === j) continue;
                const a = probeSide(sides.get(keys[i]), false);
                const b = probeSide(sides.get(keys[j]), true);
                if (a.found && b.found) return { ok: true, blocked: false };
                if (a.blocked || b.blocked) anyBlocked = true;
            }
        }
        // ★ 判据要"宁可不判"：只有**确有断开元件**时才撤色，
        //   读不出回流端（图纸没画 0V 点/公共端）时保持原样，避免把正常回路误判成断电。
        return { ok: !anyBlocked, blocked: anyBlocked };
    } catch (e) { return { ok: true }; }
};

window.__enforceBlockedPaths = function () {
    try {
        (graph.getNodes() || []).forEach(function (n) {
            const v = graph.findViewByCell(n);
            if (!v || !v.container) return;
            const cls = String(v.container.getAttribute("class") || "");
            if (cls.indexOf("cell-live-energized") < 0) return;
            const t0 = String(((n.getData && n.getData()) || {}).symbolType || "");
            // ★★ 2026-10-28 用户报障「PLC 的输出模块全部不高亮」的真因：
            //   闸门把模块也当"下游节点"复核 —— 从 DQ 出发向上找电源端时，
            //   0V（回流端）被跳过、输出侧又在 FR 触点处被判断开 ⇒ blocked 且无 source
            //   ⇒ **模块被撤色、相邻导线被清空**（整页看着"下游全部断电"）。
            //   模块亮灭的唯一判据是它自己的通道位（__paintIoModules，铁律 52/64），闸门不得插手。
            if (/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(t0)) return;
            // 负载（线圈/电机/灯）：按"电源侧 + 回流侧都通"判定（FR 可能串在回流侧）
            if (/Coil|Motor|Lamp|Light|HL_/i.test(t0)) {
                const r0 = window.__loadPathOk(n);
                if (r0 && r0.ok) return;
                if (/Coil/i.test(t0)) window.__coilLive[String(n.id)] = false;   // ★ 定稿：线圈失电
                window.setCellViewClass(n, "cell-live-energized", false);
                window.setCellViewClass(n, "cell-live-contactor", false);
                window.setCellViewClass(n, "cell-live-lamp", false);
                window.setCellViewClass(n, "cell-live-motor", false);
                try { window.__syncMotorGear(n, false); } catch (e) { }
                (graph.getConnectedEdges(n) || []).forEach(function (e2) {
                    try { window.setCellViewClass(e2, "wire-live", false); } catch (e3) { }
                });
                return;
            }
            // ★★ 2026-10-28 用户报障「页9 完全错乱、下游全部断电」的第二个真因：
            //   闸门原来对**所有已上色的节点**（触点/端子/继电器座…）逐个"向上找电源"，
            //   而向上搜索遇到回流侧/跨页中断点时判据不稳 ⇒ 大片正常节点被判 blocked，
            //   连相邻导线一起被清 ⇒ 整页看着像断电。
            //   收敛为：**只处理负载**（线圈/电机/灯）—— 那是"电流是否流过"的唯一可疑点；
            //   其余节点的亮灭一律交给 __propagatePower / PLC 通道位，闸门不插手。
        });

        // ══════════════════════════════════════════════════════════════════════
        // ★★★ 2026-10-28 用户报障（第二段）：**线圈撤色后，同设备的主触点/辅助触点
        //   必须一起撤色**（铁律 108「触点依据线圈」），否则会出现
        //   「FR1 动作 ⇒ KM1 线圈熄灭，但 KM1 主触点/辅助触点依然高亮 ⇒ 反馈回路整条绿」。
        //   根因：触点在绘制过程中按**上一刻的线圈 class** 判成"吸合"，随后线圈被本闸门
        //   撤色，触点却没人回收（闸门原来只处理负载）。
        //   现在按 __coilLive 定稿表复核：设备线圈没电 ⇒ 触点/主触点撤色，并清掉这一段
        //   反馈支路的导线（断路支路没有电流流过，铁律 48）。
        // ══════════════════════════════════════════════════════════════════════
        {
            // ★ 定义见下方 window.__syncContactsToCoils（applyPlcSignals 收尾统一调用）
            try { window.__syncContactsToCoils && window.__syncContactsToCoils(); } catch (e0) { }
        }
    } catch (e) { }
};

/**
 * ★★★ 2026-10-28（用户报障「FR1 动作，KM1 线圈断开，km1 触点依然高亮，导致反馈回路高亮」）：
 *   **触点依据线圈**的收尾闸门（铁律 108 的 UI 侧落地）。
 *
 *   为什么必须单列一步：绘制过程中线圈会被"受控电源点"先点亮（paintNode 写入 true），
 *   随后 `__enforceBlockedPaths` 因回流侧断开（FR 主极/95-96）把线圈撤色；
 *   触点却按**上一刻的亮**判成"吸合"，没人回收 ⇒ 主触点/辅助触点/反馈回路整条绿。
 *
 *   本函数在**所有绘制动作之后**执行：
 *     ① 用视图定稿回写 `__coilLive`（`__coilEnergized` 的唯一真源）；
 *     ② 设备线圈没电 ⇒ 同设备主触点/辅助触点撤色，并清掉它们连着的导线
 *        （断路支路没有电流，铁律 48）。
 *   调用点：`applyPlcSignals` 收尾（applyManualState 内部也走这里）。
 */
window.__syncContactsToCoils = function () {
    try {
        if (!graph || !graph.getNodes) return 0;
        const clsOf = function (c) {
            const v = c ? graph.findViewByCell(c) : null;
            return v && v.container ? String(v.container.getAttribute("class") || "") : "";
        };
        const tagLit = {};
        (graph.getNodes() || []).forEach(function (n) {
            const t1 = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!/Coil/i.test(t1)) return;
            const wasLit = !!window.__coilLive[String(n.id)];
            const isLit = clsOf(n).indexOf("cell-live-energized") >= 0;
            window.__coilLive[String(n.id)] = isLit;      // ① 以视图定稿，清除中间态残留
            const tg = window.__deviceTag ? window.__deviceTag(n) : "";
            if (tg) tagLit[tg] = tagLit[tg] || isLit;
            if (wasLit && !isLit) {
                // 线圈刚被撤色 ⇒ 同设备的触点下一轮必须重新判定
                tagLit[tg] = false;
            }
        });
        let cleared = 0;
        (graph.getNodes() || []).forEach(function (n) {
            const t2 = String(((n.getData && n.getData()) || {}).symbolType || "");
            if (!/KM_Contactor_Main|KM_Contact|KM_Aux|KA_Contact|KA_Aux|Relay_Contact/i.test(t2)) return;
            const tg2 = window.__deviceTag ? window.__deviceTag(n) : "";
            if (!tg2 || tagLit[tg2]) return;              // 线圈有电 ⇒ 触点该闭合
            if (clsOf(n).indexOf("cell-live-energized") < 0) return;
            window.setCellViewClass(n, "cell-live-energized", false);
            window.setCellViewClass(n, "cell-live-contactor", false);
            (graph.getConnectedEdges(n) || []).forEach(function (e4) {
                try { window.setCellViewClass(e4, "wire-live", false); } catch (e5) { }
            });
            cleared++;
        });
        return cleared;
    } catch (e) { return 0; }
};

window.applyPlcSignals = function (list, fromManual) {
    if (!Array.isArray(list)) return { applied: 0 };

    // ★ 图纸类型自动识别（无需在面板上加模式切换）：
    //   · 图上有 PLC 分布式输入/输出触点（PLC_Distributed_DI/DQ、PLC_Input/Output）
    //     ⇒ **PLC 图**，PLC 信号直接驱动（断路器仍要手动合闸，见下方 anyOpen 总闸逻辑）
    //   · 否则 ⇒ **手动图**（纯按钮+接触器），转交手动物理状态机
    //   fromManual=true 表示正从 applyManualState 内部调用，直接绘制不再转发
    if (!fromManual && window.__manual && window.__manual.qf && !window.__hasPlcIo()) {
        window.applyManualState(); return { applied: 0, manual: true };
    }

    // ★★ 2026-10-25 关键修复（用户报障："SB1 松开导致 UI 侧输出取消激活"）：
    //   宿主只推**变化位**（轮询按 change 发事件）。旧实现拿这批增量算 anyCoil ⇒
    //   "松开 SB1"那一批里只有 sb1=false、没有 km1，anyCoil=false ⇒ 运行态被清空、
    //   画布瞬间掉电。**启保停的自保持应该由 PLC 的运行位维持**，与按钮点动解耦。
    //   现在维护一份全量影子状态：每批先合并、再按全量重绘（也顺带修好"增量重绘"的脆弱性）。
    let effectiveList = list;
    if (!fromManual) {
        window.__plcSignalState = window.__plcSignalState || {};
        (list || []).forEach(function (s) {
            if (s && s.id) window.__plcSignalState[String(s.id)] = !!s.active;
        });
        effectiveList = Object.keys(window.__plcSignalState).map(function (id) {
            return { id: id, active: window.__plcSignalState[id] };
        });
        // ★ 映射里的位号 → 画布元件 id（兜底解析，保证"输出位"能落到线圈上）
        effectiveList = effectiveList.map(function (s) {
            const c = window.__resolveSignalCell(s.id);
            return (c && String(c.id) !== String(s.id)) ? { id: String(c.id), active: !!s.active, srcId: s.id } : s;
        });
    }
    // 编辑模式 / 未连接：收到任何 PLC 信号都不点灯
    if (!window.__liveAllowed()) return { applied: 0, reason: window.__runMode ? "PLC 未连接" : "编辑模式" };

    const MAX_HOPS = 3;

    const clearAll = function () {
        if (typeof graph === "undefined" || !graph.getNodes) return;
        window.__coilLive = {};     // ★ 本轮通电表随清屏重置（触点判据的唯一真源）
        graph.getNodes().forEach(function (n) {
            ["cell-live-energized", "cell-live-motor", "cell-live-button",
             "cell-live-contactor", "cell-live-lamp"].forEach(function (cls) {
                try { window.setCellViewClass(n, cls, false); } catch (e) { }
            });
            try { window.__syncMotorGear(n, false); } catch (e) { }
        });
        (graph.getEdges() || []).forEach(function (ed) {
            try { window.setCellViewClass(ed, "wire-live", false); } catch (e) { }
        });
    };

    // 单个元件按类型挂动作类（原 updateComponentLiveState 的元件部分）
    const paintNode = function (cell) {
        const st = String(((cell.getData && cell.getData()) || {}).symbolType || "");
        const isMotor = /Motor/i.test(st);
        // ★ 2026-10-26 语义④（用户拍板）：按钮**通路时带绿光**（不再跳过着色）；
        //   按压视觉（cell-btn-pressed）叠加表达。
        // ★ 2026-10-25（用户报障「SB2 的输入模块 / 输出模块一直不高亮」）：
        //   PLC I/O 模块**要按信号点亮** —— 它是被映射元件的邻接元件，信号有效的
        //   那一批会用 paintFrom 沿导线把它一起点亮（位=1 的模块亮、位=0 的不亮）。
        //   ⚠ 曾经在这里 return 掉，导致"连着信号的模块永远不亮"，已回退。
        const isContactor = /KM_|KA_|Contactor|Relay_Coil|Relay|Breaker|Fuse|QF_|QS_|FR_Thermal|FR_Contact/i.test(st);
        const isLamp = /Lamp|Light|HL_|Lighting|SoundLight/i.test(st);
        window.setCellViewClass(cell, "cell-live-energized", true);
        // ★ 2026-10-28：线圈通电表（触点/主触点判"线圈有没有电"的唯一真源，见 __coilLive）
        if (/Coil/i.test(st)) window.__coilLive[String(cell.id)] = true;
        if (isMotor) { window.setCellViewClass(cell, "cell-live-motor", true); try { window.__syncMotorGear(cell, true); } catch (e) { } }
        // ★ 2026-10-25：按钮不挂 cell-live-button（曾导致"一直像在被按"），
        //   按下态由 pressButton → __paintButton → cell-btn-pressed 表达。
        if (isContactor) window.setCellViewClass(cell, "cell-live-contactor", true);
        if (isLamp) window.setCellViewClass(cell, "cell-live-lamp", true);
        if (isContactor) {
            try {
                if (cell.getAttrByPath && cell.getAttrByPath("movingContact/x2") !== undefined) {
                    cell.setAttrByPath("movingContact/x2", 20);
                }
            } catch (e) { }
        }
    };

    // 沿导线 BFS 传播
    const paintFrom = function (start) {
        const seen = {};            // cellId -> 已访问
        const tagSeen = {};         // 设备位号 -> 是否已展开同设备部件
        let frontier = [start];
        let hops = 0;
        const startIds = new Set((effectiveList || []).filter(function (s) { return s && s.active; }).map(function (s) { return String(s.id); }));
        while (frontier.length && hops <= MAX_HOPS) {
            const next = [];
            frontier.forEach(function (cell) {
                if (!cell || seen[cell.id]) return;
                seen[cell.id] = true;
                const isEdge = (typeof cell.isEdge === "function" && cell.isEdge());
                if (isEdge) {
                    window.setCellViewClass(cell, "wire-live", true);
                } else {
                    // ★ 2026-10-26 用户报障③「SB1 下端导线一直高亮」根因：
                    //   信号着色（paintFrom）原来只对**断路器**判通断，按钮/触点一律穿透
                    //   —— 信号从 SB2 出发 3 跳就穿过未按下的 SB1，把它下端到 DI 的导线点亮。
                    //   现在统一走 __isConducting：不导通 ⇒ 既不着色也不继续传播。
                    // ★★ 2026-10-28「输入通道/输出通道都看回路是否闭合」：
                    //   负载（线圈/电机/灯）是电流的**终点**，不要求它"导通"（线圈本身不分断/合）；
                    //   只要通路把它送到了，它就该亮。断点在上游（FR 动作、开关分闸、按钮未按）
                    //   ⇒ 走不到这里 ⇒ 仍然不亮（热继动作后线圈照样熄灭）。
                    const isLoadCell = /Coil|Motor|Lamp|Light|HL_/i.test(
                        String(((cell.getData && cell.getData()) || {}).symbolType || ""));
                    if (!isLoadCell && !window.__isConducting(cell)) return;
                    paintNode(cell);
                    if (isLoadCell) return;      // 负载不再往外送（电流到此为止）
                    // ★ 同设备部件联动：'KM1 线圈' 得电 ⇒ 'KM1' 主触点也点亮（图上两者无导线，靠位号关联）
                    const tag = window.__deviceTag(cell);
                    if (tag && !tagSeen[tag]) {
                        tagSeen[tag] = true;
                        (graph.getNodes() || []).forEach(function (n) {
                            if (!n || n.id === cell.id) return;
                            if (!seen[n.id] && window.__deviceTag(n) === tag) next.push(n);
                        });
                    }
                }
                // ★ 通断统一由 __isConducting 判定（上一行已判，导通才继续向相邻元件传播）

                (graph.getConnectedEdges(cell) || []).forEach(function (edge) {
                    if (!edge) return;
                    if (!seen[edge.id]) {
                        window.setCellViewClass(edge, "wire-live", true);
                        seen[edge.id] = true;
                    }
                    const other = (String(edge.getSourceCellId()) === String(cell.id))
                        ? edge.getTargetCell() : edge.getSourceCell();
                    if (other && !seen[other.id]) next.push(other);
                });
            });
            frontier = next;
            hops++;
        }
    };

    /**
     * ★★ 2026-10-28「输入/输出通道都看回路是否闭合」：
     *   从 PLC 通道所在模块出发，沿**导通**元件正向送电（铁律 64 受控电源点）：
     *     · 导线点亮；
     *     · 中间元件（触点/端子/热继）必须 __isConducting 才继续；
     *     · 负载（线圈/电机/灯）是终点 —— 到了就点亮，不再往外走。
     *   不做这一步，通道=1 只会点亮模块本身，下游永远不会亮。
     */
    const paintChannelPath = function (mod) {
        const seenP = new Set([String(mod.id)]);
        const queue = [mod];
        let guard = 0;
        while (queue.length && guard++ < 300) {
            const cur = queue.shift();
            (graph.getConnectedEdges(cur) || []).forEach(function (e) {
                if (!e) return;
                const other = (String(e.getSourceCellId()) === String(cur.id)) ? e.getTargetCell() : e.getSourceCell();
                if (!other || seenP.has(String(other.id))) return;
                const t = String(((other.getData && other.getData()) || {}).symbolType || "");
                const isLoad = /Coil|Motor|Lamp|Light|HL_/i.test(t);
                // ★ 2026-10-28 用户定版：「电位也可以是中断点」——
                //   输入回路起点（+24V）与输出回路终点（0V）都可能是**中断点**（跨页引用）。
                //   电位点/中断点/母线：点亮这一段并**停**，绝不穿透（否则会串到同一 24V 母线的别路）。
                const isPot = /Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint|InterconnectionPoint/i.test(t);
                if (!isLoad && !isPot && !window.__isConducting(other)) return;   // 断点：回路不闭合
                seenP.add(String(other.id));
                try { window.setCellViewClass(e, "wire-live", true); } catch (err) { }
                try { paintNode(other); } catch (err) { }
                if (!isLoad && !isPot) queue.push(other);
            });
        }
    };

    // （手动模式路由在函数开头已处理，勿重复判断，否则 applyManualState→applyPlcSignals 会无限递归）
    window.__lastPlcSignals = effectiveList;      // ★ 供合闸/分闸后重算（全量）
    clearAll();

    // ★★ 2026-10-26 修「开关 bug」：**删除全局总闸阻塞**（任一 Breaker 分闸 ⇒ 整图无电）。
    //    多断路器工程（控制回路 QF + 主回路 QF）里它把两个回路耦合：一个分闸全图死，
    //    表现为"合闸了线圈也不亮 / 一动开关全局失效"。逐元件通断由 __propagatePower +
    //    __isConducting 处理（断路器分闸只切断自己的下游，电源侧仍带电）——A/B 段已验证。
    //    保留 10-25 语义："QF 合闸电路才有电"由断路器自身不导通保证，不再全局拦截。

    // ★ 2026-10-25：物理电源路径永远先画（QF 合闸即主回路带电），
    //   PLC 信号只叠加"线圈/触点/电机"这一层 —— 面板 200ms 重绘也不会把主回路擦黑。
    try {
        const activeIds = (effectiveList || []).filter(function (s) { return s && s.active; }).map(function (s) { return String(s.id); });
        // ★★ 2026-10-28 通道级映射：active 的是**通道/模块**，不是线圈本身 ⇒
        //   还要看"该通道模块下游（≤4 跳，只穿非负载件）有没有线圈/电机/灯"，
        //   有则同样视为"输出通道=1 ⇒ 负载得电"（铁律 64 受控电源点）。
        const loadsUnder = function (mod) {
            const out = [];
            const seenL = new Set([String(mod.id)]);
            let ql = [mod], hop = 0;
            while (ql.length && hop++ < 4) {
                const nq = [];
                ql.forEach(function (c) {
                    (graph.getConnectedEdges(c) || []).forEach(function (e) {
                        if (!e) return;
                        const other = (String(e.getSourceCellId()) === String(c.id)) ? e.getTargetCell() : e.getSourceCell();
                        if (!other || seenL.has(String(other.id))) return;
                        seenL.add(String(other.id));
                        const t2 = String(((other.getData && other.getData()) || {}).symbolType || "");
                        if (/Coil|Motor|Lamp|Light|HL_/i.test(t2)) { out.push(other); return; }
                        if (/Contact|FR_|Thermal|Terminal|TNode|Corner|Jumper|Busbar|Connection|InterruptionPoint|PLC_/i.test(t2)) nq.push(other);
                    });
                });
                ql = nq;
            }
            return out;
        };
        const anyCoil = (graph.getNodes() || []).some(function (nn) {
            const t = String(((nn.getData && nn.getData()) || {}).symbolType || "");
            return /KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(t) && activeIds.indexOf(String(nn.id)) >= 0;
        }) || activeIds.some(function (id) {
            const m = graph.getCellById(String(id));
            if (!m) return false;
            const mt = String(((m.getData && m.getData()) || {}).symbolType || "");
            if (!/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(mt)) return false;
            if (/Input|_DI/i.test(mt)) return false;              // 输入通道不送电
            return loadsUnder(m).some(function (c) {
                const t3 = String(((c.getData && c.getData()) || {}).symbolType || "");
                return /KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(t3);
            });
        });
        window.__plcRunning = anyCoil;      // 供 __isConducting 判定主触点/常闭辅助触点
        // ★ 2026-10-25 修正：只记录 PLC 的线圈位，**不再直接覆盖** kmOn ——
        //   自保持由拓扑求解（applyManualState）决定，否则 PLC 一推 0 就把自锁抹掉，
        //   表现为"连按 SB1 电路断开"。

        // ★ 2026-10-25 二轮：**按钮的按下态也要跟着 PLC 走**（用户截图：面板 sb1=1，
        //   画布按钮却还是松开样子）。常开按钮：1=按下；常闭按钮：0=按下（常闭接线）。
        try {
            (graph.getNodes() || []).forEach(function (nn) {
                const dd = (nn.getData && nn.getData()) || {};
                const tt = String(dd.symbolType || "");
                const isNo = /Button_NO/i.test(tt);
                const isNc = /Button_NC|Button_EStop/i.test(tt);
                if (!isNo && !isNc) return;
                const hit = (effectiveList || []).find(function (s) { return s && String(s.id) === String(nn.id); });
                if (!hit) return;
                const pressed = isNc ? !hit.active : !!hit.active;
                // ★ 2026-10-25 报障「按下后动作两次」：点动按钮**不吃 PLC 回声** ——
                //   本地按下已经画过一次，轮询把 1 再推回来又会重画一次（看起来动了两次）；
                //   自锁/急停/旋转才需要由 PLC 回推同步。
                if (window.__btnKindOf(nn) === "momentary") return;
                window.__manual.pressed[String(nn.id)] = pressed;
                window.__btnEcho = true;
                try { window.__paintButton(nn, pressed); } finally { window.__btnEcho = false; }
            });
            window.__refreshButtonRoles();
        } catch (e) { }
    } catch (e) { }
    window.__paintPotentialStatic();
    const pwSig = window.__paintPowerPath();

    // ★ 2026-10-26 用户报障「QF0 分闸后电机控制页还是高亮」：
    //   轮询会把 PLC 的位（km1=1 / sb2=1）推上来，旧实现在这一步无条件 paintFrom ⇒
    //   即使整页已无电源，信号仍把线圈/输入模块点亮。**无电则任何位都不能点亮画布**。
    if (pwSig.sources === 0) {
        try { clearAll(); } catch (e) { }
        try { window.__paintButtonAll(); } catch (e) { }
        try {
            (graph.getNodes() || []).forEach(function (n) {
                const tt = String(((n.getData && n.getData()) || {}).symbolType || "");
                if (/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(tt)) {
                    window.setCellViewClass(n, "cell-live-energized", false);
                }
            });
        } catch (e) { }
        window.__plcRunning = false;
        try { window.__plcSignalState = {}; } catch (e) { }
        return { applied: 0, reason: "无可用电源" };
    }

    // ★ 2026-10-25：**拓扑自锁**同样要点亮控制回路 —— kmOn=true 时即使 PLC 这轮推的
    //   线圈位是 0（现场程序没写自保持），画布仍按"线圈得电"点亮（启保停自保持优先）。
    // ★ 2026-10-26：本页无可用电源（总闸分闸）时，PLC 说 1 也不点亮（无电不可能动作）。
    if (!fromManual && window.__manual && window.__manual.kmOn && pwSig.sources > 0) {
        try {
            const rr2 = window.__manualRoles();
            (rr2.coils || []).concat(rr2.mains || [], rr2.aux || [], rr2.motors || [], rr2.frs || [])
                .forEach(function (nn) {
                    // ★★ 2026-10-28：**通路被断开元件切断时不画**（铁律 64 同源）——
                    //   热继动作后 FR 常闭断开，kmOn 还是上一次的锁存值，旧实现照样
                    //   paintFrom 把线圈与下游点亮（用户报「FR1 动作后线圈回路没有断电」）。
                    try {
                        const pth = (typeof window.__collectSignalPath === "function")
                            ? window.__collectSignalPath(nn) : null;
                        if (pth && pth.blocked) return;
                    } catch (e) { }
                    try { paintFrom(nn); } catch (e) { }
                });
        } catch (e) { }
    }

    let n = 0;
    (effectiveList || []).forEach(function (s) {
        if (!s || !s.id || !s.active) return;
        // ★★ 2026-10-28「信号映射只映射 PLC IO 通道」：先按 **通道地址**（设备标识符.连接点代号
        //   如 PLC1.Q0.0 / PLC-DQ1.Q0.0，或纯地址 Q0.0）解析 —— 与"元件 id 是否解析成功"无关，
        //   保证 ①通道所在模块亮 ②按方向送电：输入(电位→模块) / 输出(模块→负载→回流)。
        {
            const srcKey = String(s.srcId || s.id || "").trim().toUpperCase();
            const chHits = (window.__lookupChannel ? window.__lookupChannel(srcKey) : []) || [];
            if (chHits.length) {
                chHits.forEach(function (h) {
                    try { paintNode(h.mod); } catch (e) { }
                    try { paintChannelPath(h.mod); } catch (e) { }
                });
                n++;
                return;
            }
        }
        const cell = graph.getCellById(String(s.id));
        if (!cell) {
            // ★★ 2026-10-28 通道级映射：信号 id 可能是**通道地址**（Q0.0 / Q0.1），
            //   而不是画布元件 id ⇒ 解析到模块端口，模块点亮；
            //   输出通道（DQ）作为**受控电源点**从模块正向送电（铁律 64），
            //   输入通道（DI）只亮模块本身（回路电流由现场按钮/触点决定）。
            const key = String(s.id || "").trim().toUpperCase();
            const hits = (window.__channelIndex ? window.__channelIndex().get(key) : null) || [];
            hits.forEach(function (h) {
                try { paintNode(h.mod); } catch (e) { }
                if (!/Input|_DI/i.test(h.type)) {
                    try { paintChannelPath(h.mod); } catch (e) { }
                }
            });
            if (hits.length) n++;
            return;
        }
        // ★★ 2026-10-28 通道级映射：解析到 **PLC 模块** 时，模块就是"受控电源点"（铁律 64）——
        //   输出通道=1 ⇒ 从模块正向送电（下游按串联通断）；输入通道只亮模块本身。
        //   不能走下面的"向上找电源端"通路判定（模块本身不是负载，会误判 blocked）。
        {
            const mt = String(((cell.getData && cell.getData()) || {}).symbolType || "");
            if (/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(mt)) {
                try { paintNode(cell); } catch (e) { }
                if (!/Input|_DI/i.test(mt)) { try { paintChannelPath(cell); } catch (e) { } }
                n++;
                return;
            }
        }
        // ★★★ 2026-10-28 铁律 48「高亮唯一判据 = 电流流过」：
        //   宿主/手动状态机推来的 active 列表包含 mains/aux/触点/端子，**不代表它们有电流**。
        //   不导通的元件（触点依据线圈：线圈没电 ⇒ 触点断开）绝不能上色，
        //   否则用户会看到"KM1 线圈没电、触点却高亮"。
        if (typeof window.__isConducting === "function" && !window.__isConducting(cell)) {
            try { window.setCellViewClass(cell, "cell-live-energized", false); } catch (e) { }
            try { window.setCellViewClass(cell, "cell-live-contactor", false); } catch (e) { }
            return;
        }
        // ★★ 2026-10-28：**先判通路，再上色**（铁律 64）——
        //   从被驱动元件向上游找电源端，只沿导通元件走：
        //     · 有电源端 ⇒ 只把这条**通路**（模块/触点/导线/线圈）点亮；
        //     · 撞到断开的元件（FR 动作、按钮未按下、开关分闸）⇒ 一律不亮（电路确实断）；
        //     · 找不到电源端（映射指向孤立元件）⇒ 维持旧行为：点亮自身 + 泛化扩散。
        let pathInfo = { source: null, blocked: false, nodes: [], edges: [] };
        if (typeof window.__collectSignalPath === "function") {
            pathInfo = window.__collectSignalPath(cell, false);          // 先只找 PLC 模块
            if (!pathInfo.source) {
                const alt = window.__collectSignalPath(cell, true);      // 再允许电位源
                if (alt.source) pathInfo = alt;
                else pathInfo.blocked = pathInfo.blocked || alt.blocked;
            }
        }
        const isBtnCell = /^Button_|^SB_|Switch|EStop/i.test(String(((cell.getData && cell.getData()) || {}).symbolType || ""));

        if (pathInfo && pathInfo.source && pathInfo.nodes.length) {
            pathInfo.nodes.forEach(function (nn) {
                const tt = String(((nn.getData && nn.getData()) || {}).symbolType || "");
                if (/^Button_|^SB_|Switch|EStop/i.test(tt)) return;   // 按钮不参与通电着色
                try { paintNode(nn); } catch (e) { }
            });
            pathInfo.edges.forEach(function (ee) {
                try { window.setCellViewClass(ee, "wire-live", true); } catch (e) { }
            });
        } else if (pathInfo && pathInfo.blocked) {
            // 通路被断开元件切断：什么都不点亮（线圈/下游都应失电）
            try { window.setCellViewClass(cell, "cell-live-energized", false); } catch (e) { }
            // ★ 该元件已被撤色后，enforce 的"已上色才复核"会跳过它 ⇒ 相邻导线必须在这里一起清，
            //   否则会残留 1~2 段仍在流动的线（探针 B3 实测）。
            (graph.getConnectedEdges(cell) || []).forEach(function (ee) {
                try { window.setCellViewClass(ee, "wire-live", false); } catch (e2) { }
            });
        } else {
            try {
                const t = String(((cell.getData && cell.getData()) || {}).symbolType || "");
                if (!isBtnCell) {
                    window.setCellViewClass(cell, "cell-live-energized", true);
                    if (/KM_Contactor_Coil|KA_Relay_Coil|Relay_Coil/i.test(t))
                        window.setCellViewClass(cell, "cell-live-contactor", true);
                    if (/Motor/i.test(t)) { window.setCellViewClass(cell, "cell-live-motor", true); window.__syncMotorGear(cell, true); }
                    if (/Lamp|Light|HL_/i.test(t)) window.setCellViewClass(cell, "cell-live-lamp", true);
                }
            } catch (e) { }
            paintFrom(cell);
        }
        n++;
    });
    // ★★ 触点依据线圈：本轮线圈刚上色，主触点/自锁触点这一轮才闭合 ⇒ 补一次正向传播（幂等）。
    //   不做这一步，主回路会永远停在上色前的"触点未闭合"状态（整段不亮）。
    try {
        if (typeof window.__propagatePower === "function") {
            const pw2 = window.__propagatePower();
            if (pw2.sources > 0) window.__paintPowerPath(pw2);
        }
    } catch (e) { }
    if (!window.__noEnforce) { try { window.__enforceBlockedPaths(); } catch (e) { } }
    // ★ 2026-10-28「触点依据线圈」收尾：线圈撤色后同设备触点/主触点一起撤色（铁律 108）
    try { window.__syncContactsToCoils && window.__syncContactsToCoils(); } catch (e) { }
    try { window.__paintIoModules(effectiveList); } catch (e) { }
    // ★ 2026-10-28（用户报障「反馈输入依然是0」）：着色定稿后把输入通道的现场值镜像给 PLC
    //   （按钮/断路器看操作状态；接触器/热继触点看是否闭合）。去重 + 只在运行模式&在线时下发。
    try { window.__syncChannelInputs(); } catch (e) { }

    return { applied: n };
};

// ★ 电机齿轮：在视图容器里动态插入/移除一个带齿感的小圆环（CSS 只转它）
window.__syncMotorGear = function (cell, on) {
    var view = (typeof graph !== "undefined" && graph.findViewByCell) ? graph.findViewByCell(cell) : null;
    if (!view || !view.container) return;
    var box = view.container;
    var existing = box.querySelector(".motor-gear");
    if (!on) {
        if (existing && existing.parentNode) existing.parentNode.removeChild(existing);
        return;
    }
    if (existing) return;                      // 已注入
    var NS = "http://www.w3.org/2000/svg";
    var mk = function (tag, attrs) {
        var el = document.createElementNS(NS, tag);
        Object.keys(attrs).forEach(function (k) { el.setAttribute(k, attrs[k]); });
        return el;
    };
    var g = document.createElementNS(NS, "g");
    g.setAttribute("class", "motor-gear");
    g.appendChild(mk("circle", { cx: 40, cy: 42, r: 8, fill: "none", stroke: "#8B5CF6",
                                 "stroke-width": 1.3, "stroke-dasharray": "2.6 1.8" }));
    g.appendChild(mk("circle", { cx: 40, cy: 42, r: 2.4, fill: "#8B5CF6" }));
    var inner = box.querySelector(":scope > g") || box;
    inner.appendChild(g);
};

// PLC 信号实时驱动：图元通电动画与变色
//   ★ 2026-10-25：按符号类型分三类动作（用户要求"UI 要看到开关动作、电机运行"）
//     · 电机 Motor_*  → cell-live-motor（整体旋转，像转子转动）
//     · 按钮 Button_*/SB_*/Switch* → cell-live-button（上下按压往复）
//     · 接触器/继电器 KM_*/KA_*/Relay_Coil → cell-live-contactor（吸合微动 + 动触点拉直）
//   动作全部走 CSS（transform），不改模型数据；发光仍由 cell-live-energized 提供。
window.updateComponentLiveState = function (cellId, isActive) {
    const cell = graph.getCellById(cellId);
    if (!cell) return;

    // ★ 导线（edge）：通电时流动光效（也可直接把信号映射到 edge id）
    if (typeof cell.isEdge === "function" && cell.isEdge()) {
        window.setCellViewClass(cell, "wire-live", isActive);
        return;
    }

    // ★ 元件通电 → 与它相连的所有导线一起流动（不需要逐条映射导线，符合"电流从元件流出"的直觉）
    try {
        if (typeof graph !== "undefined" && graph.getConnectedEdges) {
            (graph.getConnectedEdges(cell) || []).forEach(function (edge) {
                try { window.setCellViewClass(edge, "wire-live", isActive); } catch (e2) { }
            });
        }
    } catch (e1) { /* 画布/连接查询异常不影响元件动画 */ }

    const st = String(((cell.getData && cell.getData()) || {}).symbolType || "");
    const isLamp = /Lamp|Light|HL_|Lighting|SoundLight/i.test(st);
    const isMotor = /Motor/i.test(st);
    const isButton = /^Button_|^SB_|Switch|EStop/i.test(st);
    // ★ 2026-10-25 用户要求"整个链路都要高亮"：断路器/熔断器/热继/辅助触点/线圈 全算接触器类
    const isContactor = /KM_|KA_|Contactor|Relay_Coil|Relay|Breaker|Fuse|QF_|QS_|FR_Thermal/i.test(st);

    // 基础带电态（发光 + 脉冲）
    window.setCellViewClass(cell, "cell-live-energized", isActive);
    // 分类动作
    // ★ 电机齿轮：运行时把齿轮元素注入到视图容器（只转齿轮，不转整元件）
    if (isMotor) {
        try { window.__syncMotorGear(cell, isActive); } catch (e3) { }
    }
    if (isLamp) window.setCellViewClass(cell, "cell-live-lamp", isActive);
    if (isMotor) window.setCellViewClass(cell, "cell-live-motor", isActive);
    if (isButton) window.setCellViewClass(cell, "cell-live-button", isActive);
    if (isContactor) window.setCellViewClass(cell, "cell-live-contactor", isActive);

    // 接触器动触头：只有真的存在该属性时才拉直/弹开（不同符号路径不同，失败忽略）
    if (isContactor) {
        try {
            if (cell.getAttrByPath && cell.getAttrByPath("movingContact/x2") !== undefined) {
                cell.setAttrByPath("movingContact/x2", isActive ? 20 : 12);
            }
        } catch (e) { /* 该符号无动触点属性 */ }
    }
};



window.addEventListener("keydown", e => {
    // 按 Alt + C 快速开启/关闭十字准星
    if (e.altKey && (e.key === "c" || e.key === "C")) {
        e.preventDefault();
        const state = window.toggleCrosshair();
        postToHost({ type: "statusNotice", message: state ? "已启用 CAD 十字光标" : "已恢复标准光标" });
    }
});


// 修改元件上任意文本的位置与字号
// targetType: 'label' (位号) | 'spec' (规格) | 'port' (端口文字)
// portId: 仅当 targetType === 'port' 时传入具体的端口 ID (如 'DI0', 'A1')
window.updateElementTextLayout = function (cellId, targetType, { x, y, fontSize }) {
    const cell = graph.getCellById(cellId);
    if (!cell) return;

    if (targetType === "port") {
        // 修改指定端口文字的位置与大小
        if (!x && !y && !fontSize) return;
        const currentPort = cell.getPort(targetType);

        // 动态更新端口 Label 偏移
        if (x !== undefined || y !== undefined) {
            cell.setPortProp(portId, 'label/position/args', {
                x: Number(x) || 0,
                y: Number(y) || 0
            });
        }
        if (fontSize !== undefined) {
            cell.setPortProp(portId, 'attrs/text/fontSize', Number(fontSize));
        }
    } else {
        // 修改 label 或 spec 节点文字
        const selector = targetType; // 'label' 或 'spec'
        if (x !== undefined) cell.setAttrByPath(`${selector}/x`, Number(x));
        if (y !== undefined) cell.setAttrByPath(`${selector}/y`, Number(y));
        if (fontSize !== undefined) cell.setAttrByPath(`${selector}/fontSize`, Number(fontSize));
    }

    // 存入 data.customTextLayouts，确保导出和另存时不丢失自定义布局
    const data = cell.getData() || {};
    data.textLayouts = data.textLayouts || {};
    data.textLayouts[targetType] = { x, y, fontSize };
    cell.setData(data);
};






// 独立、纯净的项目封面与目录生成函数


// 1. 生成项目封面
window.createProjectCoverSheet = function() {
    graph.clearCells();

    const def = SYMBOL_DEFS.Project_Cover;
    const node = graph.addNode({
        shape: "electrical-symbol",
        x: 0,
        y: 0,
        width: def.width,
        height: def.height,
        zIndex: -999,
        data: {
            symbolType: "Project_Cover",
            isFrame: true
        },
        attrs: def.attrs(def.color),
        markup: def.markup
    });

    node.toBack();
    node.prop('movable', false);
    window.zoomToFitAndSync({ padding: 30, maxScale: 1 });
    console.log("[工程图集] 项目封面页已生成并居中");
};

// 2. 生成图纸目录详细页
window.createProjectDirectorySheet = function() {
    graph.clearCells();

    const def = SYMBOL_DEFS.Directory_Page;
    const node = graph.addNode({
        shape: "electrical-symbol",
        x: 0,
        y: 0,
        width: def.width,
        height: def.height,
        zIndex: -999,
        data: {
            symbolType: "Directory_Page",
            isFrame: true
        },
        attrs: def.attrs(def.color),
        markup: def.markup
    });

    node.toBack();
    node.prop('movable', false);
    window.zoomToFitAndSync({ padding: 30, maxScale: 1 });
    console.log("[工程图集] 图纸目录详细页已生成并居中");
};


// 图框
window.insertStandardA3Border = function (metadata = {}) {
    // 去重也要认新旧两种命名（Sheet_A3_Landscape 老数据），否则会叠两张框
    const existingBorders = graph.getNodes().filter(n =>
        typeof window.__isTitleFrameSymbolType === "function"
            ? window.__isTitleFrameSymbolType(n.data?.symbolType)
            : n.data?.symbolType === "A3_Landscape");
    graph.removeCells(existingBorders);

    const def = SYMBOL_DEFS.A3_Landscape;
    const attrs = def.attrs(def.color);

    // 动态填充 C# DiagramMetadata 数据
    if (metadata.title) attrs.valMainTitle.text = metadata.title;
    if (metadata.description) attrs.valSubTitle.text = metadata.description || "电气控制原理图";
    if (metadata.author) attrs.valDesign.text = metadata.author;
    if (metadata.company) attrs.tCompany.text = metadata.company;
    if (metadata.createTime) attrs.valDate.text = metadata.createTime.split(' ')[0];

    const borderNode = graph.addNode({
        shape: "electrical-symbol",
        x: 0,
        y: 0,
        width: def.width,
        height: def.height,
        zIndex: -999,
        data: {
            symbolType: "A3_Landscape",
            isFrame: true
        },
        attrs: attrs,
        markup: def.markup,
        ports: []
    });

    // 强行压到 SVG DOM 树的最顶头（视觉渲染的最底层）
    borderNode.toBack();
    // 锁定禁止被意外拖动位移
    borderNode.prop('movable', false);
    // 自适应居中展示
    window.zoomToFitAndSync({ padding: 30, maxScale: 1 });
};

// 动态更新图框标题栏各栏目文本
// fieldMap: 键值对象，例如 { valTitle: "新图名", valDesign: "张三", valDocNo: "DWG-002" }
window.updateSheetTitleBlock = function (fieldMap) {
    // 找到当前画布上的图框节点（兼容 A3_Landscape / Sheet_A3_Landscape 两种命名，
    // 封面/目录/表单的 selector 体系不同，不在这里更新）
    const frameNode = (typeof window.__findTitleBlockFrameNode === "function")
        ? window.__findTitleBlockFrameNode()
        : graph.getNodes().find(n => n.data?.symbolType === "A3_Landscape");
    if (!frameNode) return;

    // 批量更新图元内部各个 text 的文字
    Object.entries(fieldMap).forEach(([fieldKey, textVal]) => {
        frameNode.setAttrByPath(`${fieldKey}/text`, textVal);
    });

    // 将最新的标题栏数据存入 frameNode.data.titleBlockData，防止导出/保存时丢失
    const data = frameNode.getData() || {};
    data.titleBlockData = { ...(data.titleBlockData || {}), ...fieldMap };
    frameNode.setData(data);

    console.log("[图框] 标题栏数据已更新:", fieldMap);
};

