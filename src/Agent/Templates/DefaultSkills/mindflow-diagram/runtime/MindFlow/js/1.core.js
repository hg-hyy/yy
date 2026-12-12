// MindFlow - Core: 图初始化 / 宿主桥 / 撤销重做 / 选区 / 内联编辑 / 主题
// 模式约定: window.mode = 'mind' | 'flow'
(function () {
    "use strict";

    // ══════════════ 宿主桥（与 WPF 双向通信，同 Electrical 约定） ══════════════
    function postToHost(payload) {
        if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage(JSON.stringify(payload));
        }
    }
    window.postToHost = postToHost;

    // ══════════════ 文档状态 ══════════════
    const doc = {
        id: "mf-" + Date.now().toString(36),
        title: "未命名",
        mode: "mind",           // mind | flow
        // 流程图手工版面：true 时打开/切模式不再跑 dagre —— 架构图、拓扑图这类
        // 按坐标摆放的图被自动重排会散架（系统构成图必须原样恢复）。
        flowManualLayout: false,
        // 流程图连线形态：smooth 曲线 | straight 直线 | elbow 折线
        flowEdgeStyle: "smooth",
        // 流程图拖拽吸附画布网格
        flowSnap: false,
        // 架构图增强层（风格 / 类别 / 流向 / 图例 / 流光 / 日志）；旧档为 null
        arch: null,
        mindLayout: "mindmap",  // logic | mindmap | org
        mindEdgeType: "curve",  // curve | rounded | straight（旧档 smooth 自动回退 curve）
        theme: "ocean",
        // 视图折叠状态（随文档持久化）
        ribbonCollapsed: false,   // Ribbon 内容区是否最小化（页签行常驻）
        panelCollapsed: false,    // 旧属性面板收起态（面板已移除，仅保留字段兼容旧存档）
        // 画布：网格开关 / 网格样式（点阵 dot | 方格 mesh）
        gridVisible: true,
        gridType: "dot",
        // 鼠标左键行为：select（选择）| box（框选）| pan（平移）
        mouseMode: "select",
        // 视图开关
        outlineVisible: false,
        settingsVisible: false,
        // 设置项（详见 MF_SETTINGS_DEFAULTS）
        settings: null,
        // 基础样式（画布背景 / 连线默认 / 概要 / 关联线）
        baseStyle: {
            bg: null, edgeColor: null, edgeWidth: null, edgeDash: false,
            summaryColor: "#F59E0B", summaryWidth: 2,
            linkColor: "#0EA5E9", linkWidth: 2
        }
    };
    window.MF_DOC = doc;
    // ══════════════ 设置项默认值 ══════════════
    window.MF_SETTINGS_DEFAULTS = {
        rootFoldable: false,      // 根节点允许收起下级
        richTextEdit: true,       // 节点富文本编辑（关闭则双击用纯文本编辑器）
        freeDrag: true,           // 节点自由拖拽
        edgeInherit: true,        // 节点连线样式继承祖先节点
        alwaysShowFold: false,    // 始终显示展开收起按钮
        foldBtnSize: 18,          // 展开收起按钮大小
        maxTextWidth: 500,        // 节点文本自动换行宽度
        imgTextGap: 5,            // 节点内图片和文本的间距
        contentGap: 2,            // 节点内各种内容的间距
        liveRender: true,         // 文本编辑实时渲染效果
        typeToEdit: true,         // 键盘输入时自动进入文本编辑
        watermark: false,         // 显示水印
        minimap: false,           // 显示小地图
        autoSave: false,          // ★ 自动保存（1s 防抖静默落盘）—— 默认关闭，只有点「保存」/ Ctrl+S 才写盘
        wheel: "zoom",            // 鼠标滚轮行为：pan | zoom
        createBehavior: "edit"    // 创建新节点的行为：edit | select | none
    };
    doc.settings = Object.assign({}, window.MF_SETTINGS_DEFAULTS);
    // 读取单项设置（带默认值兜底）
    window.MF_S = function (key) {
        const s = doc.settings || (doc.settings = {});
        const v = s[key];
        return v === undefined || v === null ? window.MF_SETTINGS_DEFAULTS[key] : v;
    };
    const BASE_STYLE_DEFAULTS = {
        bg: null, edgeColor: null, edgeWidth: null, edgeDash: false,
        summaryColor: "#F59E0B", summaryWidth: 2, linkColor: "#0EA5E9", linkWidth: 2
    };
    // 画布背景预设（浅色 / 深色各半，方便做浅底导图）
    window.MF_CANVAS_BG_PRESETS = [
        "#0A0E1A", "#0F172A", "#111827", "#1E293B",
        "#F8FAFC", "#FFFFFF", "#F1F5F9", "#FEF3C7", "#ECFDF5", "#EFF6FF"
    ];

    // ══════════════ 主题色板 ══════════════
    const THEMES = {
        ocean:  { root: "#1D4ED8", rootText: "#FFFFFF", branches: ["#0EA5E9", "#8B5CF6", "#F59E0B", "#10B981", "#EF4444", "#EC4899", "#14B8A6", "#A855F7"] },
        forest: { root: "#166534", rootText: "#FFFFFF", branches: ["#22C55E", "#84CC16", "#EAB308", "#0D9488", "#F97316", "#4D7C0F", "#0EA5E9", "#D946EF"] },
        sunset: { root: "#B91C1C", rootText: "#FFFFFF", branches: ["#F97316", "#F59E0B", "#EF4444", "#EC4899", "#A855F7", "#FB7185", "#FBBF24", "#C026D3"] },
        grape:  { root: "#6D28D9", rootText: "#FFFFFF", branches: ["#8B5CF6", "#A855F7", "#D946EF", "#6366F1", "#3B82F6", "#C084FC", "#7C3AED", "#EC4899"] }
    };
    window.MF_THEMES = THEMES;
    function themeColors() { return THEMES[doc.theme] || THEMES.ocean; }

    // ══════════════ Graph 初始化 ══════════════
    // 思维导图贝塞尔连接器：方向感知 —— 子节点在右则向右引出，在左则向左引出，
    // 保证曲线贴合父/子节点边缘中点自然伸出
    X6.Graph.registerConnector("mind", function (s, t) {
        const dir = t.x >= s.x ? 1 : -1;
        const k = Math.max(30, Math.abs(t.x - s.x) * 0.5) * dir;
        return "M " + s.x + " " + s.y +
               " C " + (s.x + k) + " " + s.y + "," + (t.x - k) + " " + t.y + "," + t.x + " " + t.y;
    }, true);

    // 圆角折线（水平引出版，思维导图/逻辑结构用）：
    // 中线正交 S 路径 + 二次贝塞尔圆角。自绘路径不依赖 router —— 这个 min 包的
    // ortho 路由渲染会失败（连线整批消失），必须绕开。
    function mindRoundH(s, t) {
        const R0 = 14;
        const dir = t.x >= s.x ? 1 : -1;
        const dy = t.y - s.y;
        if (Math.abs(dy) < 1) return "M " + s.x + " " + s.y + " L " + t.x + " " + t.y;
        const r = Math.min(R0, Math.abs(dy) / 2);
        const midX = s.x + dir * Math.max(r, Math.abs(t.x - s.x) / 2);
        const sg = dy > 0 ? 1 : -1;
        return "M " + s.x + " " + s.y +
               " L " + (midX - dir * r) + " " + s.y +
               " Q " + midX + " " + s.y + " " + midX + " " + (s.y + sg * r) +
               " L " + midX + " " + (t.y - sg * r) +
               " Q " + midX + " " + t.y + " " + (midX + dir * r) + " " + t.y +
               " L " + t.x + " " + t.y;
    }
    // 圆角折线（垂直引出版，组织结构用）
    function mindRoundV(s, t) {
        const R0 = 14;
        const dx = t.x - s.x;
        if (Math.abs(dx) < 1) return "M " + s.x + " " + s.y + " L " + t.x + " " + t.y;
        const r = Math.min(R0, Math.abs(dx) / 2);
        const midY = s.y + Math.max(r, Math.abs(t.y - s.y) / 2);
        const sg = dx > 0 ? 1 : -1;
        return "M " + s.x + " " + s.y +
               " L " + s.x + " " + (midY - r) +
               " Q " + s.x + " " + midY + " " + (s.x + sg * r) + " " + midY +
               " L " + (t.x - sg * r) + " " + midY +
               " Q " + t.x + " " + midY + " " + t.x + " " + (midY + r) +
               " L " + t.x + " " + t.y;
    }
    X6.Graph.registerConnector("mindRound", mindRoundH, true);
    X6.Graph.registerConnector("mindRoundV", mindRoundV, true);

    const graph = new X6.Graph({
        container: document.getElementById("canvas"),
        background: { color: "#0A0E1A" },
        grid: { visible: true, type: "dot", size: 20, args: { color: "#1E293B", thickness: 1 } },
        // 滚轮默认 = 缩放（wheel:"zoom"）；panning 只管拖拽平移，不监听滚轮 ——
        // 两者同时监听 mouseWheel 会「又缩放又平移」。滚轮=平移时由 MF_SET_MOUSE_MODE 动态打开。
        mousewheel: { enabled: true, modifiers: null, minScale: 0.2, maxScale: 3 },
        panning: { enabled: true, eventTypes: ["leftMouseDown", "rightMouseDown"] },
        selecting: { enabled: true, rubberband: true, modifiers: null, showNodeSelectionBox: false, multiple: true, rubberEdge: true },
        connecting: {
            anchor: "center",
            connectionPoint: "anchor",
            allowBlank: false,
            allowLoop: false,
            allowNode: false,
            allowEdge: false,
            allowMulti: "withPort",
            highlight: true,
            snap: { radius: 24 },
            createEdge() {
                return graph.addEdge({
                    shape: "edge",
                    attrs: {
                        line: {
                            stroke: "#64748B",
                            strokeWidth: 1.6,
                            targetMarker: { name: "block", size: 8 }
                        }
                    },
                    connector: { name: window.MF_FLOW_CONNECTOR_NAME ? window.MF_FLOW_CONNECTOR_NAME() : "smooth" },
                    data: { kind: "flow-edge" },
                    zIndex: 10
                });
            },
            validateConnection({ sourceCell, targetCell, sourceMagnet, targetMagnet }) {
                if (!sourceMagnet || !targetMagnet) return false;
                if (!sourceCell || !targetCell) return false;
                if (sourceCell === targetCell) return false;
                // 同一对节点之间只留一条边
                const exist = graph.getEdges().some(e =>
                    (e.getSourceCellId() === sourceCell.id && e.getTargetCellId() === targetCell.id) ||
                    (e.getSourceCellId() === targetCell.id && e.getTargetCellId() === sourceCell.id));
                return !exist;
            }
        },
        highlighting: {
            magnetAdsorbed: { name: "stroke", args: { attrs: { stroke: "#38BDF8", strokeWidth: 3 } } }
        },
        interacting: {
            nodeMovable: true,
            edgeMovable: true,
            edgeLabelMovable: true
        }
    });
    window.graph = graph;

    // ══════════════ 框选 ══════════════
    // 结论（读 min 包源码 + 实测）：
    //   ① 本 min 包**不会**按 graph options 自动装配 selection（options.selecting 在包里零引用），
    //      但导出了类 `X6.Selection` —— 想要 getSelectedCells / cleanSelection 必须自己 graph.use。
    //   ② ★ 官方 Selection 的 `allowBlankMouseDown` 只认 `leftMouseDown`(button 0) 与
    //      `mouseWheelDown`(button 1)，**右键(button 2)永远起不了框**；而参考实现要求
    //      "选择模式 = 左键拖画布 + 右键框选"。所以框选改由下面自研的 #mf-rubber 承担，
    //      官方插件退化为"选区 API 提供者"，rubberband 一律关闭（避免两层框选打架）。
    try {
        if (X6.Selection && !graph.getPlugin("selection")) {
            graph.use(new X6.Selection({
                enabled: true,
                rubberband: false,          // ★ 框选交给自研层，见 MF_INIT_RUBBERBAND
                rubberNode: true,
                rubberEdge: false,
                multiple: true,
                movable: false,
                strict: false,
                showNodeSelectionBox: false,
                pointerEvents: "none",
                eventTypes: ["leftMouseDown"]
            }));
        }
    } catch (err) { /* ignoring */ }

    // ══════════════ 对齐参考线 ══════════════
    // min 包里带着 X6.Snapline（实测原型：enable/disable/toggleEnabled/isEnabled/setTolerance，
    // ★ 没有 setEnabled —— 用插件那套 setEnabled 会静默失效），但这里一直只 use 了 Selection，
    // 所以拖动框时从来没有过「和兄弟框对齐」的参考线。
    // ★ 与 flowSnap 网格吸附不冲突：Snapline 吸附到邻居的边/中线，网格吸附随后按 10px 取整；
    //   邻居本身也在网格上时两者重合。思维导图模式关闭（见 setMode），免得和 MF_LAYOUT_MIND 打架。
    let snaplinePlugin = null;
    try {
        if (X6.Snapline && !graph.getPlugin("snapline")) {
            snaplinePlugin = new X6.Snapline({
                enabled: true,
                sharp: false,
                tolerance: 8,
                anchor: true,
                resizing: false,
                rotation: false
            });
            graph.use(snaplinePlugin);
            snaplinePlugin.toggleEnabled(doc.mode === "flow");
        }
    } catch (err) { /* ignoring */ }
    window.MF_SET_SNAPLINE = function (on) {
        if (!snaplinePlugin) return;
        try { snaplinePlugin.toggleEnabled(!!on); } catch (err) { /* ignoring */ }
    };

    // ══════════════ 状态栏 ══════════════
    const $ = (id) => document.getElementById(id);
    window.MF_STATUS = function (text) { $("status-text").textContent = text; };
    // ══════════════ 轻提示（toast） ══════════════
    // 状态栏在窗口底部、改动时容易被忽略；"保存 / 导出 / 失败"这类**用户主动触发**的动作
    // 必须给出画布上看得见的反馈（"保存按钮无效"的本质就是点了没反应）。
    let toastTimer = null;
    window.MF_TOAST = function (text, kind) {
        const el = $("mf-toast");
        if (!el) { window.MF_STATUS(text); return; }
        el.textContent = text;
        el.className = "mf-toast show" + (kind ? " mf-toast-" + kind : "");
        clearTimeout(toastTimer);
        toastTimer = setTimeout(() => { el.className = "mf-toast"; }, 2400);
    };
    function refreshCounts() {
        const n = graph.getNodes().filter(n => n.getData() && n.getData().kind).length;
        $("status-count").textContent = n + " 节点";
        $("status-doc").textContent = doc.title;
        // 画布快照回传宿主：本地 API 的 /mindflow/status 据此报标题 / 模式 / 节点数
        //（只多一条消息，宿主未订阅该类型时忽略即可）
        postToHost({ type: "canvasStatus", title: doc.title || "", mode: doc.mode || "", nodes: n });
        if (window.MF_TAB_SYNC) window.MF_TAB_SYNC();   // 页签层：标题 / 节点数跟着刷新
    }
    window.MF_REFRESH_COUNTS = refreshCounts;
    graph.on("scale", ({ sx }) => { $("status-zoom").textContent = Math.round(sx * 100) + "%"; });

    // ══════════════ 画布尺寸自适应 ══════════════
    // ★ 宿主布局变化（如折叠左侧资源树 / 拖动 GridSplitter）会让 #canvas-wrap 变宽变窄，
    //   X6 画布若不跟手 graph.resize，超出旧矩形的区域就是 body 黑底且不可点（"黑色空气墙"）。
    //   用 ResizeObserver 盯容器（比 window resize 更可靠），尺寸变化去抖后重设画布；
    //   并代发一次 window resize，让小地图 / 水印等既有监听同步重算。
    (function () {
        const wrap = document.getElementById("canvas-wrap");
        if (!wrap) return;
        let lastW = -1, lastH = -1, raf = 0;
        const apply = () => {
            const w = wrap.clientWidth, h = wrap.clientHeight;
            if (!w || !h || (Math.abs(w - lastW) < 1 && Math.abs(h - lastH) < 1)) return;
            lastW = w; lastH = h;
            try { graph.resize(w, h); } catch (err) { /* ignoring */ }
            window.dispatchEvent(new Event("resize"));
        };
        const schedule = () => {
            cancelAnimationFrame(raf);
            raf = requestAnimationFrame(apply);
        };
        if (typeof ResizeObserver !== "undefined") new ResizeObserver(schedule).observe(wrap);
        window.addEventListener("resize", schedule);
        schedule();
    })();

    // ══════════════ 选区管理（自维护集合，不依赖 Selection 中间件） ══════════════
    // 本 X6 min 包的 selection:changed / getSelectedCells 不可靠 —— 自己在 node:click 上记账，
    // 高亮 / Tab 层级 / 属性面板全部以此为准；中间件可用时反向同步（框选也能工作）。
    const mfSelected = new Set();
    window.MF_ON_SELECTION_CHANGED = null;   // 2.mindmap.js 属性面板挂这里

    function applySelectionVisual() {
        graph.getNodes().forEach(n => {
            const view = graph.findViewByCell(n);
            if (view) view.container.classList.toggle("mf-selected", mfSelected.has(n.id));
        });
        graph.getEdges().forEach(e => {
            const view = graph.findViewByCell(e);
            if (view) view.container.classList.toggle("mf-edge-selected", mfSelected.has(e.id));
        });
    }
    function notifySelection() {
        applySelectionVisual();
        if (window.MF_ON_SELECTION_CHANGED) window.MF_ON_SELECTION_CHANGED();
    }
    function resolveSelected() {
        const out = [];
        mfSelected.forEach(id => {
            const c = graph.getCellById(id);
            if (c && c.isNode && c.isNode()) out.push(c);
        });
        return out;
    }
    // 自维护选区 → 官方 Selection 回写时的重入闸门（声明必须在 syncBuiltIn 之前）
    let syncingSelection = false;
    function syncBuiltIn(cells) {
        try {
            if (typeof graph.cleanSelection === "function") {
                // 自维护选区 → 回写官方 Selection 时，屏蔽它回抛的 selection:changed，
                // 否则选中"边"会被它按 isNode 过滤掉（关联线手柄依赖边选中）
                syncingSelection = true;
                graph.cleanSelection();
                if (cells && cells.length) graph.select(cells);
                syncingSelection = false;
            }
        } catch (err) { syncingSelection = false; }
    }
    window.MF_SELECTED_NODES = resolveSelected;
    // 全部选中单元（含边 —— 关联线选中删除用）
    window.MF_SELECTED_CELLS = function () {
        const out = [];
        mfSelected.forEach(id => {
            const c = graph.getCellById(id);
            if (c) out.push(c);
        });
        return out;
    };
    window.MF_SELECT_ONLY = function (cell) {
        mfSelected.clear();
        if (cell) mfSelected.add(cell.id);
        syncBuiltIn(cell ? [cell] : []);
        notifySelection();
    };
    window.MF_SELECT_MANY = function (nodes) {
        mfSelected.clear();
        (nodes || []).forEach(n => mfSelected.add(n.id));
        syncBuiltIn(nodes || []);
        notifySelection();
    };
    window.MF_CLEAR_SELECTION = function () {
        mfSelected.clear();
        syncBuiltIn([]);
        notifySelection();
    };

    // ══════════════ 自研框选（橡皮筋）══════════════
    // 为什么自己做：官方 Selection 的 allowBlankMouseDown 只认左键(button 0) / 中键(button 1)，
    //   **右键永远起不了框**；而三种鼠标模式（参考实现）正需要"选择 = 左键拖画布 + 右键框选"。
    // ★ 命中判定一律用**屏幕坐标**（节点 view 的 getBoundingClientRect）——
    //   免掉 graph 坐标 ↔ 屏幕坐标换算，缩放 / 平移下天然正确。
    (function initRubberband() {
        const wrap = document.getElementById("canvas-wrap");
        const host = document.getElementById("canvas");
        const box = document.getElementById("mf-rubber");
        if (!wrap || !host || !box) return;

        const THRESHOLD = 3;                      // 位移小于此值视为"单击空白"
        let active = false, additive = false;
        let sx = 0, sy = 0, cx = 0, cy = 0;       // 视口坐标

        // 当前模式下"起框"的鼠标键：-1 = 该模式不框选
        function buttonForMode() {
            const m = doc.mouseMode;
            return m === "box" ? 0 : m === "pan" ? -1 : 2;
        }
        window.MF_RUBBER_BUTTON = buttonForMode;

        function insideCell(target) {
            return !!(target && target.closest && target.closest(".x6-node, .x6-edge, .x6-cell"));
        }

        function paint() {
            const r = wrap.getBoundingClientRect();
            box.style.left = Math.round(Math.min(sx, cx) - r.left) + "px";
            box.style.top = Math.round(Math.min(sy, cy) - r.top) + "px";
            box.style.width = Math.round(Math.abs(cx - sx)) + "px";
            box.style.height = Math.round(Math.abs(cy - sy)) + "px";
        }

        // 矩形（视口坐标）命中的当前模式主题
        function hitNodes(x0, y0, x1, y1) {
            const lx = Math.min(x0, x1), rx = Math.max(x0, x1);
            const ty = Math.min(y0, y1), by = Math.max(y0, y1);
            return graph.getNodes().filter(n => {
                const d = n.getData() || {};
                if (d.kind !== "mind" && d.kind !== "flow") return false;
                if (d.foldedHidden) return false;
                const v = graph.findViewByCell(n);
                if (!v || !v.container || v.container.style.display === "none") return false;
                const r = v.container.getBoundingClientRect();
                if (r.width <= 0 || r.height <= 0) return false;
                return r.left <= rx && r.right >= lx && r.top <= by && r.bottom >= ty;
            });
        }

        function onDown(e) {
            if (e.button !== buttonForMode()) return;
            // 左键框选（box 模式）落在主题上时让给 X6 —— 那是"拖动主题"；
            // 右键在主题上没有别的语义，照样起框（否则从主题上起手会"框选无反应"）。
            if (e.button === 0 && insideCell(e.target)) return;
            active = true;
            additive = !!(e.ctrlKey || e.metaKey || e.shiftKey);
            sx = cx = e.clientX; sy = cy = e.clientY;
            // 拦住 panning widget 与原生右键菜单拿到这次按下
            e.preventDefault();
            e.stopImmediatePropagation();
            window.addEventListener("mousemove", onMove, true);
            window.addEventListener("mouseup", onUp, true);
        }

        function onMove(e) {
            if (!active) return;
            cx = e.clientX; cy = e.clientY;
            if (!box.classList.contains("on") &&
                (Math.abs(cx - sx) > THRESHOLD || Math.abs(cy - sy) > THRESHOLD)) {
                box.classList.add("on");
            }
            if (box.classList.contains("on")) paint();
            e.preventDefault();
            e.stopImmediatePropagation();
        }

        function onUp(e) {
            if (!active) return;
            active = false;
            window.removeEventListener("mousemove", onMove, true);
            window.removeEventListener("mouseup", onUp, true);
            box.classList.remove("on");
            const dragged = Math.abs(e.clientX - sx) > THRESHOLD || Math.abs(e.clientY - sy) > THRESHOLD;
            e.preventDefault();
            e.stopImmediatePropagation();
            if (!dragged) { window.MF_CLEAR_SELECTION(); return; }   // 空白单击 → 清选区
            const hits = hitNodes(sx, sy, e.clientX, e.clientY);
            if (additive) {
                const map = new Map(resolveSelected().map(n => [n.id, n]));
                hits.forEach(n => map.set(n.id, n));
                window.MF_SELECT_MANY(Array.from(map.values()));
            } else {
                window.MF_SELECT_MANY(hits);
            }
            MF_STATUS(hits.length ? "框选到 " + hits.length + " 个主题" : "框选范围内没有主题");
        }

        host.addEventListener("mousedown", onDown, true);
        // 选择模式下右键用于框选 → 抑制原生右键菜单
        wrap.addEventListener("contextmenu", (e) => {
            if (buttonForMode() === 2 && !insideCell(e.target)) e.preventDefault();
        });
    })();

    // 节点上附件图标（📄 / </>）的命中判定：把屏幕坐标换算到「节点局部坐标」再交给 2.mindmap 的几何表
    //（X6 不把 selector 写进 DOM，只能按几何反查）
    function attHitAt(node, e) {
        if (!window.MF_ATT_HIT || !e) return null;
        const view = graph.findViewByCell(node);
        if (!view || !view.container) return null;
        const r = view.container.getBoundingClientRect();
        const zoom = graph.zoom() || 1;
        return window.MF_ATT_HIT(node, (e.clientX - r.left) / zoom, (e.clientY - r.top) / zoom);
    }

    graph.on("node:click", ({ node, e }) => {
        // ★ 点节点上的 📄 / </> 图标 → 直接打开备注 / 代码对话框（图标即入口）
        if (doc.mode === "mind" && e && e.button === 0 && !(e.ctrlKey || e.metaKey)) {
            const hit = attHitAt(node, e);
            if (hit === "code" && window.MF_OPEN_CODE) {
                window.MF_SELECT_ONLY(node);
                window.MF_OPEN_CODE(node, { edit: true });
                return;
            }
            if (hit === "note" && window.MF_OPEN_NODE_CONTENT) {
                window.MF_SELECT_ONLY(node);
                window.MF_OPEN_NODE_CONTENT("note");
                return;
            }
        }
        if (e && (e.ctrlKey || e.metaKey)) {
            if (mfSelected.has(node.id)) mfSelected.delete(node.id); else mfSelected.add(node.id);
            syncBuiltIn(resolveSelected());
            notifySelection();
        } else {
            window.MF_SELECT_ONLY(node);
        }
    });
    graph.on("blank:click", () => window.MF_CLEAR_SELECTION());
    // 点击边选中（Delete 删除关联线等）
    graph.on("edge:click", ({ edge }) => {
        const k = (edge.getData() || {}).kind;
        if (k !== "mind-link" && k !== "flow-edge") return;
        mfSelected.clear();
        mfSelected.add(edge.id);
        syncBuiltIn([edge]);
        notifySelection();
    });
    // 框选同步（Selection 中间件 / 我们自己装的 X6.Selection 插件）
    graph.on("selection:changed", () => {
        try {
            if (syncingSelection) return;
            if (typeof graph.getSelectedCells !== "function") return;
            const cells = graph.getSelectedCells().filter(c => c.isNode());
            mfSelected.clear();
            cells.forEach(c => mfSelected.add(c.id));
            notifySelection();
        } catch (err) { /* ignoring */ }
    });

    // ══════════════ 撤销 / 重做（JSON 快照栈） ══════════════
    const undoStack = [], redoStack = [];
    let suspendSnapshot = false;
    function snapshot() {
        if (suspendSnapshot) return null;
        return JSON.stringify(serializeGraph());
    }
    function pushUndo() {
        const s = snapshot();
        if (s === null) return;
        undoStack.push(s);
        if (undoStack.length > 100) undoStack.shift();
        redoStack.length = 0;
    }
    window.MF_PUSH_UNDO = pushUndo;
    // 页签层按文档隔离撤销栈：切图时把这张图的栈取走、把目标图的栈换上，
    // 否则 Ctrl+Z 会把上一张图的内容倒回来（等于丢改动）。
    window.MF_TAKE_HISTORY = function () { return { undo: undoStack.slice(), redo: redoStack.slice() }; };
    window.MF_GIVE_HISTORY = function (h) {
        undoStack.length = 0;
        redoStack.length = 0;
        if (h && h.undo) h.undo.forEach(s => undoStack.push(s));
        if (h && h.redo) h.redo.forEach(s => redoStack.push(s));
    };
    // 外部预存快照（如拖拽开始时），移动结束后再入栈 —— 保证撤销回到拖拽前
    window.MF_SNAPSHOT_NOW = snapshot;
    window.MF_PUSH_UNDO_SNAPSHOT = function (s) {
        if (!s) return;
        undoStack.push(s);
        if (undoStack.length > 100) undoStack.shift();
        redoStack.length = 0;
    };
    window.undo = function () {
        if (!undoStack.length) { MF_STATUS("没有可撤销的操作"); return; }
        const cur = snapshot();
        const prev = undoStack.pop();
        if (cur !== null) redoStack.push(cur);
        suspendSnapshot = true;
        try { restoreGraph(JSON.parse(prev)); } finally { suspendSnapshot = false; }
        MF_STATUS("已撤销");
    };
    window.redo = function () {
        if (!redoStack.length) { MF_STATUS("没有可重做的操作"); return; }
        const cur = snapshot();
        const next = redoStack.pop();
        if (cur !== null) undoStack.push(next);
        suspendSnapshot = true;
        try { restoreGraph(JSON.parse(next)); } finally { suspendSnapshot = false; }
        MF_STATUS("已重做");
    };

    // ══════════════ 序列化（只保存业务节点/边，按 kind 过滤） ══════════════
    function serializeGraph() {
        const json = graph.toJSON();
        json.cells = json.cells.filter(c => {
            const d = c.data || {};
            return d.kind === "mind" || d.kind === "mind-edge" || d.kind === "mind-link" ||
                   d.kind === "mind-summary" || d.kind === "flow" || d.kind === "flow-edge";
        });
        json.mfDoc = {
            id: doc.id, title: doc.title, mode: doc.mode,
            flowManualLayout: !!doc.flowManualLayout,
            flowEdgeStyle: doc.flowEdgeStyle || "smooth",
            flowSnap: !!doc.flowSnap,
            arch: doc.arch ? Object.assign({}, doc.arch) : null,
            mindLayout: doc.mindLayout, mindEdgeType: doc.mindEdgeType, theme: doc.theme,
            panelCollapsed: !!doc.panelCollapsed,
            ribbonCollapsed: !!doc.ribbonCollapsed,
            gridVisible: doc.gridVisible !== false,
            gridType: doc.gridType || "dot",
            mouseMode: doc.mouseMode || "select",
            outlineVisible: !!doc.outlineVisible,
            settings: Object.assign({}, window.MF_SETTINGS_DEFAULTS, doc.settings || {}),
            baseStyle: Object.assign({}, doc.baseStyle)
        };
        return json;
    }
    window.MF_SERIALIZE = serializeGraph;

    function restoreGraph(data) {
        // 先清掉架构状态：fromJSON 会触发 node:added/edge:added，若沿用上一份文档的
        // 架构设置，会把刚恢复的节点按默认类别重染一遍。
        doc.arch = null;
        graph.fromJSON(data);
        mfSelected.clear(); applySelectionVisual();   // 节点实例已重建，清掉陈旧选区
        const m = data.mfDoc || {};
        if (m.mode) setMode(m.mode, true);
        doc.flowManualLayout = !!m.flowManualLayout;
        // 旧档没有 flowEdgeStyle：不强制改连线，保留原有 connector
        const hasEdgeStyle = Object.prototype.hasOwnProperty.call(m, "flowEdgeStyle");
        if (hasEdgeStyle) doc.flowEdgeStyle = m.flowEdgeStyle || "smooth";
        doc.flowSnap = !!m.flowSnap;
        if (m.mindLayout) { doc.mindLayout = m.mindLayout; $("mind-layout").value = m.mindLayout; }
        if (m.mindEdgeType) {
            doc.mindEdgeType = m.mindEdgeType;
            const es = $("mind-edge-type"); if (es) es.value = m.mindEdgeType;
        }
        if (m.theme) { doc.theme = m.theme; $("mind-theme").value = m.theme; }
        if (m.title) doc.title = m.title;
        if (m.id) doc.id = m.id;
        doc.panelCollapsed = !!m.panelCollapsed;
        doc.ribbonCollapsed = !!m.ribbonCollapsed;
        doc.gridVisible = m.gridVisible !== false;
        doc.gridType = m.gridType || "dot";
        doc.mouseMode = m.mouseMode || "select";
        doc.outlineVisible = !!m.outlineVisible;
        doc.settings = Object.assign({}, window.MF_SETTINGS_DEFAULTS, m.settings || {});
        // 网格显隐以文档字段为准（MF_APPLY_SETTINGS 会用 settings 覆盖它）；
        // 旧档没有该字段时仍沿用 settings，避免改变历史行为。
        if (Object.prototype.hasOwnProperty.call(m, "gridVisible")) doc.settings.gridVisible = doc.gridVisible;
        // 视图折叠状态恢复到 UI（属性面板 / 功能区）
        if (window.MF_SET_PROP_COLLAPSED) window.MF_SET_PROP_COLLAPSED(doc.panelCollapsed, true);
        if (window.MF_SET_RIBBON_COLLAPSED) window.MF_SET_RIBBON_COLLAPSED(doc.ribbonCollapsed, true);
        if (window.MF_SET_MOUSE_MODE) window.MF_SET_MOUSE_MODE(doc.mouseMode, true);
        if (window.MF_APPLY_SETTINGS) window.MF_APPLY_SETTINGS(true);
        if (window.MF_SET_OUTLINE_VISIBLE) window.MF_SET_OUTLINE_VISIBLE(doc.outlineVisible, true);
        doc.baseStyle = Object.assign({}, BASE_STYLE_DEFAULTS, m.baseStyle || {});
        doc.arch = (m.arch && typeof m.arch === "object") ? Object.assign({}, m.arch) : null;
        // 旧存档自愈：主题/布局参数恢复后，按当前呈现格式重建全部主题节点
        //（清除旧 attrs 残留如 label.refY —— 否则重建合并后 refY+y 叠加，文字出框）
        if (doc.mode === "mind" && window.MF_REBUILD_ALL_NODES) window.MF_REBUILD_ALL_NODES();
        if (doc.mode === "mind" && window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
        if (doc.mode === "flow" && !doc.flowManualLayout && window.MF_LAYOUT_FLOW) window.MF_LAYOUT_FLOW(false);
        if (doc.mode === "flow" && hasEdgeStyle && window.MF_APPLY_FLOW_EDGE_STYLE) {
            window.MF_APPLY_FLOW_EDGE_STYLE(doc.flowEdgeStyle, false);
        }
        if (window.MF_SYNC_FLOW_UI) window.MF_SYNC_FLOW_UI();
        if (window.MF_APPLY_BASE_STYLE) window.MF_APPLY_BASE_STYLE();
        if (window.MF_SYNC_CANVAS_UI) window.MF_SYNC_CANVAS_UI();
        if (window.MF_APPLY_MODE_VISIBILITY) window.MF_APPLY_MODE_VISIBILITY();
        if (window.MF_ARCH_ON_RESTORE) window.MF_ARCH_ON_RESTORE();
        // 绝对坐标连线的端点归属（详见 3.flowchart.js）：整档恢复后必须重算一次，
        // 否则拖动框时连线认不出自己连的是哪个框。
        if (window.MF_BIND_FLOW_EDGES) window.MF_BIND_FLOW_EDGES();
        refreshCounts();
        // 页签层（13.doctabs.js）：整档换血后要把画布认给正确的页签（同 id 就地收，
        // 不同 id 开新页签），否则切回来的会是旧内容。
        if (window.MF_TABS_ON_RESTORE) window.MF_TABS_ON_RESTORE();
    }
    window.MF_RESTORE = restoreGraph;

    // ══════════════ 文本测量（给节点自适应宽度） ══════════════
    // ★ 主测法用离屏 SVG `<text>.getBBox()` —— 与 X6 的实际渲染同一套字体/字距度量，
    //   比 canvas.measureText 更贴近真实墨迹宽度（canvas 量中文偏窄，会让"文字 + 右侧图标"
    //   的预留宽度算少，图标压到字上）。canvas 仅作兜底。
    const measureCanvas = document.createElement("canvas").getContext("2d");
    const measSvg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    measSvg.setAttribute("width", "0");
    measSvg.setAttribute("height", "0");
    measSvg.style.cssText = "position:absolute;left:-9999px;top:-9999px;width:0;height:0;overflow:visible;visibility:hidden";
    const measText = document.createElementNS("http://www.w3.org/2000/svg", "text");
    measText.setAttribute("x", "0");
    measText.setAttribute("y", "0");
    measSvg.appendChild(measText);
    const measCache = new Map();
    function mountMeas() {
        if (!measSvg.parentNode && document.body) document.body.appendChild(measSvg);
    }
    window.MF_MEASURE_TEXT = function (text, fontCss) {
        const t = String(text == null ? "" : text);
        const font = fontCss || '13px "Microsoft YaHei"';
        const lines = t.split("\n");
        const key = font + "\u0000" + t;
        let w = measCache.get(key);
        if (w == null) {
            w = 0;
            try {
                mountMeas();
                measText.setAttribute("font", font);
                measText.style.font = font;
                lines.forEach(l => {
                    measText.textContent = l;
                    const bb = measText.getBBox();
                    if (bb && bb.width > w) w = bb.width;
                });
            } catch (err) { w = 0; }
            if (!w) {
                measureCanvas.font = font;
                lines.forEach(l => { w = Math.max(w, measureCanvas.measureText(l).width); });
            }
            w = Math.ceil(w);
            if (measCache.size > 4000) measCache.clear();
            measCache.set(key, w);
        }
        return { width: w, lineHeight: 18, lines: lines.length };
    };

    // ══════════════ 内联文本编辑器 ══════════════
    const editorEl = document.getElementById("text-editor");
    let editingNode = null;
    function openEditor(node) {
        if (!node) return;
        editingNode = node;
        const bbox = graph.localToGraph(node.getPosition());
        const size = node.getSize();
        const zoom = graph.zoom();
        editorEl.style.display = "block";
        editorEl.style.left = (bbox.x) + "px";
        editorEl.style.top = (bbox.y) + "px";
        editorEl.style.width = Math.max(60, size.width * zoom) + "px";
        editorEl.style.height = Math.max(28, size.height * zoom) + "px";
        editorEl.style.fontSize = Math.round(13 * zoom) + "px";
        editorEl.value = node.getData().text || "";
        editorEl.focus();
        editorEl.select();
    }
    function closeEditor(commit) {
        if (!editingNode) return;
        const node = editingNode;
        editingNode = null;
        editorEl.style.display = "none";
        if (commit) {
            const text = editorEl.value.trim();
            if (text && text !== node.getData().text) {
                pushUndo();
                if (doc.mode === "mind" && window.MF_SET_MIND_TEXT) window.MF_SET_MIND_TEXT(node, text);
                else if (window.MF_SET_FLOW_TEXT) window.MF_SET_FLOW_TEXT(node, text);
                scheduleSave();
            }
        }
        document.getElementById("canvas").focus && document.getElementById("canvas").focus();
    }
    editorEl.addEventListener("keydown", (e) => {
        e.stopPropagation();
        if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); closeEditor(true); }
        if (e.key === "Escape") { e.preventDefault(); closeEditor(false); }
    });
    editorEl.addEventListener("blur", () => closeEditor(true));
    window.MF_OPEN_EDITOR = openEditor;

    // ══════════════ 保存 ══════════════
    // 双通道：
    //  ① 防抖自动固化（1s 无操作）—— 静默，不打扰；
    //  ② 用户点「保存」/ Ctrl+S —— 立即提交，并且**等待宿主回执**（savedOk / savedError）
    //     再给可见反馈。旧实现点保存只 post 一条消息、前端毫无反应，看起来就是"按钮无效"。
    let saveTimer = null;
    let saveNonce = 0;
    let pendingSaveNonce = 0;
    function scheduleSave() {
        if (window.MF_TAB_MARK_DIRTY) window.MF_TAB_MARK_DIRTY();   // 页签层：有改动还没落盘
        // 自动保存开关（默认关）：关闭时只在点「保存」/ Ctrl+S 时写盘
        try { if (!window.MF_S("autoSave")) return; } catch (err) { /* 设置未就绪则按关处理 */ }
        clearTimeout(saveTimer);
        saveTimer = setTimeout(() => doSave({ silent: true }), 1000);
    }
    window.MF_SCHEDULE_SAVE = scheduleSave;
    function hasHost() {
        return !!(window.chrome && window.chrome.webview && window.chrome.webview.postMessage);
    }
    function doSave(opts) {
        const silent = !!(opts && opts.silent);
        const json = JSON.stringify(serializeGraph());
        if (!silent) {
            // 立刻取消待执行的自动保存，避免同一次改动的两次提交互相覆盖
            clearTimeout(saveTimer);
            const btn = $("btn-save");
            if (btn) { btn.classList.add("rb-saving"); btn.textContent = "保存中…"; }
        }
        if (hasHost()) {
            if (!silent) pendingSaveNonce = ++saveNonce;
            postToHost({ type: "documentSaved", json: json, nonce: silent ? 0 : pendingSaveNonce });
        } else if (!silent) {
            // 无宿主（浏览器里直接预览 index.html）：退化成下载，别让按钮空转
            downloadText(json, (doc.title || "mindflow") + ".mindflow.json");
            if (window.MF_TAB_MARK_CLEAN) window.MF_TAB_MARK_CLEAN();
            finishSaveUI("已下载到本地（无宿主，浏览器预览模式）", "ok");
        }
        return json;
    }
    window.requestSave = function () { return doSave(); };
    window.MF_SAVE_NOW = function () { return doSave(); };
    function finishSaveUI(text, kind) {
        const btn = $("btn-save");
        if (btn) {
            btn.classList.remove("rb-saving");
            btn.textContent = "保存";
            if (kind === "ok") {
                btn.classList.add("rb-saved");
                setTimeout(() => btn.classList.remove("rb-saved"), 1200);
            }
        }
        pendingSaveNonce = 0;
        MF_STATUS(text);
        MF_TOAST(text, kind === "error" ? "error" : "ok");
    }
    // 浏览器预览模式下的下载兜底（也供导出功能复用）
    function downloadBlob(blob, filename) {
        try {
            const url = URL.createObjectURL(blob);
            const a = document.createElement("a");
            a.href = url;
            a.download = filename;
            document.body.appendChild(a);
            a.click();
            setTimeout(() => { URL.revokeObjectURL(url); a.remove(); }, 0);
            return true;
        } catch (err) { return false; }
    }
    function downloadText(text, filename) {
        return downloadBlob(new Blob([text], { type: "text/plain;charset=utf-8" }), filename);
    }
    // .vsdx 是二进制（OPC/ZIP），不能走文本通道
    function downloadBytes(bytes, filename) {
        return downloadBlob(new Blob([bytes], { type: "application/vnd.visio" }), filename);
    }
    function bytesToBase64(bytes) {
        let s = "";
        const CH = 0x8000;   // 分块：一次 fromCharCode 上万个参数会爆栈
        for (let i = 0; i < bytes.length; i += CH) s += String.fromCharCode.apply(null, bytes.subarray(i, i + CH));
        return btoa(s);
    }
    window.MF_DOWNLOAD_TEXT = downloadText;
    window.MF_HAS_HOST = hasHost;

    // ══════════════ 导出（JSON / Markdown / Visio） ══════════════
    // 两种格式共用一条链路：前端产出文本 → 交宿主弹「另存为」落盘；
    // 无宿主（浏览器预览）时退化为浏览器下载。
    // markdown **必须**走 4.ai.js 的 MindFlow Markdown（主题层级 + 备注/代码/标签/图标/图片
    // 围栏块 + 概要 + 关联线）—— 与 aiBuildMindMap 的解析规则一一对应，导出的 .md
    // 重新「打开」能还原成同一张图。流程图模式导出 ```mermaid，同样可被读回。
    function safeFileName(name, ext) {
        const base = String(name || "mindflow").replace(/[\\/:*?"<>|]+/g, "_").trim() || "mindflow";
        return base + ext;
    }
    window.MF_EXPORT_TEXT = function (format) {
        if (format === "markdown" || format === "md") {
            if (window.MF_BUILD_MARKDOWN) return window.MF_BUILD_MARKDOWN();
            const outline = window.exportOutline ? window.exportOutline() : "";
            return outline ? "# " + (doc.title || "思维导图") + "\n\n" + outline + "\n" : "";
        }
        return JSON.stringify(serializeGraph(), null, 2);
    };
    window.MF_EXPORT_NAME = function (format) {
        if (format === "vsdx") return safeFileName(doc.title, ".vsdx");
        return safeFileName(doc.title, (format === "markdown" || format === "md") ? ".md" : ".mindflow.json");
    };
    // Visio 走二进制：14.vsdx.js 产出 .vsdx 字节 → base64 交给宿主写盘（浏览器预览时直接下载）
    function exportVsdx() {
        if (!window.MF_BUILD_VSDX) { MF_TOAST("Visio 导出模块未加载", "error"); return; }
        MF_STATUS("正在导出 Visio…");
        window.MF_BUILD_VSDX().then(function (r) {
            const name = window.MF_EXPORT_NAME("vsdx");
            if (hasHost()) {
                postToHost({ type: "exportFile", format: "vsdx", base64: bytesToBase64(r.bytes), name: name, title: doc.title || "" });
                MF_STATUS("正在导出 Visio…");
            } else {
                downloadBytes(r.bytes, name);
                MF_STATUS("已下载 " + name);
                MF_TOAST("已下载 " + name, "ok");
            }
        }).catch(function (err) {
            const msg = (err && err.message) || err;
            MF_STATUS("导出 Visio 失败：" + msg);
            MF_TOAST("导出 Visio 失败：" + msg, "error");
        });
    }
    window.MF_EXPORT = function (format) {
        if (format === "vsdx") { exportVsdx(); return true; }
        const fmt = (format === "markdown" || format === "md") ? "markdown" : "json";
        const text = window.MF_EXPORT_TEXT(fmt);
        const name = window.MF_EXPORT_NAME(fmt);
        if (!text || !text.trim()) { MF_TOAST("没有可导出的内容", "error"); return false; }
        if (hasHost()) {
            postToHost({ type: "exportFile", format: fmt, text: text, name: name, title: doc.title || "" });
            MF_STATUS("正在导出 " + (fmt === "markdown" ? "Markdown" : "JSON") + "…");
        } else {
            downloadText(text, name);
            MF_STATUS("已下载 " + name);
            MF_TOAST("已下载 " + name, "ok");
        }
        return true;
    };

    // ══════════════ 模式切换 ══════════════
    function setMode(mode, silent) {
        doc.mode = mode;
        // 对齐参考线只在流程图模式开：思维导图由 MF_LAYOUT_MIND 整体重排，参考线会和它打架
        if (window.MF_SET_SNAPLINE) window.MF_SET_SNAPLINE(mode === "flow");
        if (mode === "flow" && window.MF_BIND_FLOW_EDGES) window.MF_BIND_FLOW_EDGES();
        // Ribbon 功能区：思维导图组 / 流程图组 随模式整体切换
        //（含「样式」页的思维导图专属组；画布 / 视图 / 文件组两种模式共用）
        const mindGroups = ["tb-mind", "tb-mind-ops", "tb-mind-link", "tb-mind-content",
            "tb-style-node", "tb-style-side", "tb-style-colors", "tb-style-border", "tb-style-branch"];
        const flowGroups = ["tb-flow", "tb-flow-layout", "tb-flow-ops", "tb-arch", "tb-arch-ops", "tb-arch-io"];
        mindGroups.forEach(id => {
            const el = document.getElementById(id);
            if (el) el.style.display = mode === "mind" ? "" : "none";
        });
        flowGroups.forEach(id => {
            const el = document.getElementById(id);
            if (el) el.style.display = mode === "flow" ? "" : "none";
        });
        document.getElementById("btn-mode-mind").classList.toggle("active", mode === "mind");
        document.getElementById("btn-mode-flow").classList.toggle("active", mode === "flow");
        // 流程图模式下「样式」页的思维导图组全部隐藏 → 自动跳回「开始」页
        if (mode === "flow") {
            const homeTab = document.querySelector('.rb-page-tab[data-page="home"]');
            if (homeTab) homeTab.click();
            if (window.MF_SYNC_FLOW_UI) window.MF_SYNC_FLOW_UI();
        }
        if (window.MF_ARCH_SYNC_UI) window.MF_ARCH_SYNC_UI();
        if (window.MF_ARCH_REFRESH_OVERLAYS) window.MF_ARCH_REFRESH_OVERLAYS();
        if (!silent) {
            pushUndo();
            if (mode === "mind" && window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(true);
            if (mode === "flow" && !doc.flowManualLayout && window.MF_LAYOUT_FLOW) window.MF_LAYOUT_FLOW(true);
            scheduleSave();
        }
        MF_STATUS(mode === "mind" ? "思维导图模式" : "流程图模式");
        if (window.MF_APPLY_MODE_VISIBILITY) window.MF_APPLY_MODE_VISIBILITY();
    }
    window.MF_SET_MODE = setMode;

    // ══════════════ 跨模式可见性 ══════════════
    // 同一张画布同时承载思维导图与流程图两套图元（按 data.kind 区分）。模板从空的
    // 「中心主题」起步，若不做区分，生成流程图时那个中心主题会留在画布中央与流程图重叠。
    // 隐藏标记记在 cell 的 __mfModeHidden 上 —— 只还原「被本机制隐藏」的图元，
    // 不碰折叠造成的隐藏（否则展开父级时会把折叠树全部点亮）。
    const FLOW_KINDS = { "flow": 1, "flow-edge": 1 };
    let modeVisResync = false;
    // ★★ 铁律（第 18 轮踩坑）：__mfModeHidden 只是给**别人**看的标记，判断"该不该显示"
    //    必须由本函数每次**全量重算**，不能因为"标记已是 true"就提前 return。
    //    踩坑现场：概要（updateSummaries）与关联线（updateLinkVisibility）在刷新时无条件
    //    `display = "" / setVisible(true)`，把流程图模式下已隐藏的脑图图元点亮，
    //    而标记还留着 true —— 之后所有 pass 都以为"已隐藏"，于是概要 + 关联线永久漏在
    //    流程图里（"思维导图中的会跑到流程图中"）。改为幂等：不同模式的一律压回隐藏。
    const belongsToMode = (kind, flowMode) => (!!FLOW_KINDS[kind]) === flowMode;
    // 供概要 / 关联线 / 折叠可见性等刷新路径查询：该图元是否被"跨模式"压着
    window.MF_IS_MODE_HIDDEN = function (cell) { return !!(cell && cell.__mfModeHidden); };
    window.MF_CELL_BELONGS_TO_MODE = function (cell) {
        const k = (cell && cell.getData ? (cell.getData() || {}) : {}).kind;
        return !k ? true : belongsToMode(k, doc.mode === "flow");
    };
    window.MF_APPLY_MODE_VISIBILITY = function () {
        const g = graph;          // ★ 本文件里 graph 是 X6.Graph 实例（不是取值函数）
        const flowMode = doc.mode === "flow";
        let restored = 0;
        g.getNodes().concat(g.getEdges()).forEach(c => {
            const k = (c.getData() || {}).kind;
            if (!k) return;
            if (!belongsToMode(k, flowMode)) {
                // 幂等压回：即使别的刷新路径刚把它点亮，这里也要再压一次（标记同步为 true）
                c.__mfModeHidden = true;
                const v = g.findViewByCell(c);
                if (v && v.container) v.container.style.display = "none";
                try { if (c.setVisible) c.setVisible(false); } catch (err) { /* ignoring */ }
            } else if (c.__mfModeHidden) {
                c.__mfModeHidden = false;
                restored++;
                const v = g.findViewByCell(c);
                if (v && v.container) v.container.style.display = "";
                try { if (c.setVisible) c.setVisible(true); } catch (err) { /* ignoring */ }
            }
        });
        // 回到思维导图模式时，上面把整片思维导图图元点亮了 —— 其中可能有「被折叠隐藏的
        // 后代」，必须按 folded 重新压回去。用延后 + 单次标记，避免与
        // MF_APPLY_FOLD_VISIBILITY（它末尾又会回调本函数）首尾互调形成死循环。
        if (restored && !flowMode && !modeVisResync &&
            window.MF_APPLY_FOLD_VISIBILITY) {
            modeVisResync = true;
            setTimeout(() => {
                modeVisResync = false;
                if (window.MF_APPLY_FOLD_VISIBILITY) window.MF_APPLY_FOLD_VISIBILITY();
            }, 0);
        }
        // 折叠钮 / 折叠徽标 / 关联线端点手柄都是脑图独占的 DOM 覆盖层 —— 每次切模式后重算一次
        if (window.MF_REFRESH_FOLD_BADGES) { try { window.MF_REFRESH_FOLD_BADGES(); } catch (err) { /* ignoring */ } }
        if (window.MF_REFRESH_LINK_HANDLES) { try { window.MF_REFRESH_LINK_HANDLES(); } catch (err) { /* ignoring */ } }
    };

    // ══════════════ 视图折叠：功能区最小化 / 右侧属性面板（对齐电气模块） ══════════════
    // Ribbon：页签行常驻，仅内容区（.rb-body）收起 —— Office 风格最小化
    window.MF_SET_RIBBON_COLLAPSED = function (collapsed, silent) {
        doc.ribbonCollapsed = !!collapsed;
        const rb = document.getElementById("ribbon");
        if (rb) rb.classList.toggle("rb-collapsed", doc.ribbonCollapsed);
        const btn = document.getElementById("rb-toggle");
        if (btn) {
            btn.textContent = doc.ribbonCollapsed ? "⌄" : "⌃";
            btn.title = (doc.ribbonCollapsed ? "展开功能区" : "最小化功能区") + " (Ctrl+F1)";
        }
        if (!silent) {
            scheduleSave();
            MF_STATUS(doc.ribbonCollapsed ? "功能区已收起" : "功能区已展开");
        }
    };
    window.MF_TOGGLE_RIBBON = function () { window.MF_SET_RIBBON_COLLAPSED(!doc.ribbonCollapsed); };

    // 属性面板：收起后只剩标题行胶囊；两个入口（面板上的 － / 功能区的"属性"）共用同一状态
    window.MF_SET_PROP_COLLAPSED = function (collapsed, silent) {
        doc.panelCollapsed = !!collapsed;
        const panel = document.getElementById("prop-panel");
        if (panel) panel.classList.toggle("pp-collapsed", doc.panelCollapsed);
        const t = document.getElementById("pp-toggle");
        if (t) {
            t.textContent = doc.panelCollapsed ? "＋" : "－";
            t.title = doc.panelCollapsed ? "展开属性面板" : "收起属性面板";
        }
        const rp = document.getElementById("rb-prop");
        if (rp) rp.classList.toggle("active", !doc.panelCollapsed);
        if (!silent) scheduleSave();
    };
    window.MF_TOGGLE_PROP = function () { window.MF_SET_PROP_COLLAPSED(!doc.panelCollapsed); };

    // ══════════════ 鼠标功能：选择 / 框选 / 平移（状态栏） ══════════════
    // 本 x6 min 包已核实：graph.options.panning / mousewheel 都是「活对象」（widget 直接读它），
    // graph.options.interacting 亦然（view.can 读它）；selection 以插件形式挂在 graph.getPlugin("selection")。
    //   select：左键拖动平移画布；右键拖动框选主题；单击选中（空白单击清选区）
    //   box   ：左键拖动框选主题；右键拖动平移画布
    //   pan   ：左键 / 右键拖动都平移画布；单击仍可选中
    // ★ `eventTypes` 只认 "leftMouseDown" / "mouseWheelDown"(中键) / "rightMouseDown" ——
    //   源码实测**没有** "leftMouseDownOnBlank" 这种值（Panning 的 onMouseDown 本来
    //   就挂在 `blank:mousedown` 上，"空白起手"是事件名自带的语义）。
    //   框选矩形由自研的 #mf-rubber 画（见上面的 MF_INIT_RUBBERBAND），
    //   官方 Selection 的 rubberband 恒关闭 —— 它的 eventTypes 不支持右键。
    function selectionPlugin() {
        try { return graph.getPlugin ? graph.getPlugin("selection") : null; } catch (err) { return null; }
    }
    window.MF_SET_MOUSE_MODE = function (mode, silent) {
        const m = mode === "box" || mode === "pan" ? mode : "select";
        doc.mouseMode = m;
        const pan = graph.options.panning || (graph.options.panning = {});
        // ★ 滚轮只能属于一方：滚轮=缩放时 panning 绝不能监听 mouseWheel，
        //   否则一次滚动「又缩放又平移」（widget 双双响应）。滚轮=平移时才交给 panning。
        const wheelZoom = (window.MF_S ? window.MF_S("wheel") : "zoom") !== "pan";
        const panWheel = wheelZoom ? [] : ["mouseWheel"];
        if (m === "pan") pan.eventTypes = ["leftMouseDown", "rightMouseDown"].concat(panWheel);
        else if (m === "box") pan.eventTypes = ["rightMouseDown"].concat(panWheel);
        else pan.eventTypes = ["leftMouseDown"].concat(panWheel);
        const sel = selectionPlugin();
        if (sel) {
            try { if (sel.disableRubberband) sel.disableRubberband(); } catch (err) { /* ignoring */ }
        }
        // 状态栏高亮
        const wrap = document.getElementById("mouse-modes");
        if (wrap) {
            Array.prototype.forEach.call(wrap.querySelectorAll(".mm-btn"), b => {
                b.classList.toggle("active", b.getAttribute("data-mode") === m);
            });
        }
        if (!silent) {
            MF_STATUS(m === "select" ? "鼠标：选择（左键拖动画布 · 右键框选主题）"
                : m === "box" ? "鼠标：框选（左键拖动框选主题 · 右键拖动画布）"
                : "鼠标：平移（左键 / 右键拖动平移画布）");
            scheduleSave();
        }
    };
    window.MF_SET_WHEEL_BEHAVIOR = function (behavior) {
        const zoom = behavior !== "pan";
        const mw = graph.options.mousewheel || (graph.options.mousewheel = {});
        mw.enabled = zoom;
        mw.modifiers = null;                 // 缩放画布时直接滚轮即可
        if (window.MF_SET_MOUSE_MODE) window.MF_SET_MOUSE_MODE(doc.mouseMode, true);
    };
    // 交互自愈（幂等）：重新套用鼠标模式 + 滚轮行为。小地图拖拽结束等场合调用，
    // 防 X6 panning/mousewheel 活对象被异常路径改写后主画布失去平移/缩放。
    window.MF_REPAIR_INTERACTION = function () {
        try { window.MF_SET_MOUSE_MODE(doc.mouseMode || "select", true); } catch (err) { /* ignoring */ }
        try { window.MF_SET_WHEEL_BEHAVIOR(window.MF_S ? window.MF_S("wheel") : "zoom"); } catch (err) { /* ignoring */ }
    };
    (function initMouseModes() {
        const wrap = document.getElementById("mouse-modes");
        if (!wrap) return;
        wrap.addEventListener("click", (e) => {
            const btn = e.target && e.target.closest ? e.target.closest(".mm-btn") : null;
            if (!btn) return;
            window.MF_SET_MOUSE_MODE(btn.getAttribute("data-mode"));
        });
        window.MF_SET_MOUSE_MODE(doc.mouseMode, true);
        try { window.MF_SET_WHEEL_BEHAVIOR(window.MF_S("wheel")); } catch (err) { /* ignoring */ }
    })();

    // ══════════════ 工具栏事件 ══════════════
    $("btn-mode-mind").addEventListener("click", () => setMode("mind"));
    $("btn-mode-flow").addEventListener("click", () => setMode("flow"));
    $("btn-undo").addEventListener("click", undo);
    $("btn-redo").addEventListener("click", redo);
    $("btn-save").addEventListener("click", () => doSave());
    $("btn-open").addEventListener("click", () => postToHost({ type: "requestOpen" }));
    // 导出：JSON 文档 / Markdown 大纲（两种模式共用，见 MF_EXPORT）
    const exportBtn = (id, fmt) => {
        const b = $(id);
        if (b) b.addEventListener("click", () => window.MF_EXPORT(fmt));
    };
    exportBtn("btn-export-json", "json");
    exportBtn("btn-export-md", "markdown");
    exportBtn("btn-export-vsdx", "vsdx");
    $("btn-fit").addEventListener("click", () => { graph.zoomToFit({ padding: 60, maxScale: 1.5 }); });
    $("btn-zin").addEventListener("click", () => graph.zoom(0.1));
    $("btn-zout").addEventListener("click", () => graph.zoom(-0.1));
    $("mind-layout").addEventListener("change", (e) => {
        doc.mindLayout = e.target.value;
        pushUndo();
        if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(true);
        scheduleSave();
    });
    $("mind-theme").addEventListener("change", (e) => {
        doc.theme = e.target.value;
        pushUndo();
        if (window.MF_RETHEME_MIND) window.MF_RETHEME_MIND();
        scheduleSave();
    });
    $("mind-edge-type").addEventListener("change", (e) => {
        doc.mindEdgeType = e.target.value;
        pushUndo();
        if (window.MF_REBUILD_EDGES) window.MF_REBUILD_EDGES();
        scheduleSave();
        MF_STATUS("连线类型： " + e.target.options[e.target.selectedIndex].text);
    });
    $("btn-add-child").addEventListener("click", () => window.MF_ADD_CHILD && window.MF_ADD_CHILD());
    $("btn-add-sibling").addEventListener("click", () => window.MF_ADD_SIBLING && window.MF_ADD_SIBLING());
    $("btn-fold").addEventListener("click", () => window.MF_TOGGLE_FOLD && window.MF_TOGGLE_FOLD());
    const btnDel = $("btn-delete");
    if (btnDel) btnDel.addEventListener("click", () => window.MF_DELETE_SELECTED && window.MF_DELETE_SELECTED());
    $("btn-auto-layout").addEventListener("click", () => {
        pushUndo();
        if (window.MF_LAYOUT_FLOW) window.MF_LAYOUT_FLOW(true);
        scheduleSave();
    });

    // ══════════════ 新建（思维导图 / 流程图） ══════════════
    // 换新文档 id：之后保存会落成新文件，旧图在磁盘上原样保留；
    // 清空前压撤销快照 —— 误点 Ctrl+Z 可完整找回（含 id / 标题）。
    window.MF_NEW_DOC = function (mode) {
        mode = mode === "flow" ? "flow" : "mind";
        const hadContent = serializeGraph().cells.length > 0;
        pushUndo();
        doc.id = "mf-" + Date.now().toString(36);
        doc.title = mode === "flow" ? "未命名流程图" : "未命名思维导图";
        doc.flowManualLayout = false;
        suspendSnapshot = true;
        try { graph.fromJSON({ cells: [] }); } finally { suspendSnapshot = false; }
        mfSelected.clear();
        applySelectionVisual();
        window.MF_SET_MODE(mode, true);        // mind 模式包装层会自动补「中心主题」
        if (window.MF_APPLY_MODE_VISIBILITY) window.MF_APPLY_MODE_VISIBILITY();
        if (window.MF_APPLY_BASE_STYLE) window.MF_APPLY_BASE_STYLE();
        if (window.MF_SYNC_CANVAS_UI) window.MF_SYNC_CANVAS_UI();
        refreshCounts();
        scheduleSave();
        MF_STATUS(mode === "flow"
            ? "新建流程图：点击功能区形状开始绘制"
            : "新建思维导图：选中中心主题按 Tab 添加子主题");
        return hadContent;
    };
    // 新建按钮 + 下拉菜单
    (function initNewDoc() {
        const newBtn = $("btn-new"), newPop = $("new-pop"), newHint = $("new-hint");
        if (!newBtn || !newPop) return;
        const closePop = () => { newPop.style.display = "none"; };
        newBtn.addEventListener("click", (e) => {
            e.stopPropagation();
            const show = newPop.style.display !== "block";
            if (show) {
                // 画布上有内容才提示「旧图保留在原文件」
                newHint.style.display = serializeGraph().cells.length > 0 ? "block" : "none";
                const r = newBtn.getBoundingClientRect();
                newPop.style.left = Math.max(8, Math.min(r.left, window.innerWidth - 190)) + "px";
                newPop.style.top = (r.bottom + 6) + "px";
            }
            newPop.style.display = show ? "block" : "none";
        });
        $("new-mind").addEventListener("click", () => { closePop(); window.MF_NEW_DOC("mind"); });
        $("new-flow").addEventListener("click", () => { closePop(); window.MF_NEW_DOC("flow"); });
        document.addEventListener("mousedown", (e) => {
            if (newPop.style.display === "block" && !newPop.contains(e.target) && e.target !== newBtn) closePop();
        });
        window.addEventListener("blur", closePop);
    })();

    // 功能区最小化 / 展开
    const rbToggleBtn = $("rb-toggle");
    if (rbToggleBtn) rbToggleBtn.addEventListener("click", () => window.MF_TOGGLE_RIBBON());
    // 双击页签栏空白处同样切换（Office 习惯）
    const rbTabbarEl = document.querySelector("#ribbon .rb-tabbar");
    if (rbTabbarEl) rbTabbarEl.addEventListener("dblclick", (e) => {
        if (e.target.closest("button, select, input, textarea")) return;
        window.MF_TOGGLE_RIBBON();
    });
    // 功能区"属性"按钮已随属性面板移除（节点样式收敛到功能区「样式」页）；
    // MF_TOGGLE_PROP 保留为空操作，兼容旧调用点
    window.MF_TOGGLE_PROP = function () { };
    // 首屏按文档状态初始化折叠 UI
    window.MF_SET_RIBBON_COLLAPSED(doc.ribbonCollapsed, true);

    // AI 生成：打开对话框（输入提示词后生成，见 4.ai.js）
    // 生成请求统一走这里，宿主（MindFlowViewModel）按 note / outline 组装上下文。
    window.MF_SEND_AI = function (mode, prompt, useOutline) {
        const note = String(prompt || "").trim();
        const outline = useOutline === false ? "" : (window.exportOutline ? window.exportOutline() : "");
        const post = window.postToHost || postToHost;
        post({ type: "aiGenerate", mode: mode || doc.mode, note: note, outline: outline });
        return { mode: mode || doc.mode, note: note, hasOutline: !!outline };
    };
    const aiBtn = $("btn-ai");
    if (aiBtn) aiBtn.addEventListener("click", () => {
        if (window.MF_OPEN_AI_DIALOG) window.MF_OPEN_AI_DIALOG();
        else MF_STATUS("AI 对话框未就绪");
    });

    // ══════════════ 快捷键 ══════════════
    // 禁用 F5 / Ctrl+R 刷新（宿主在 WebView2 加速键层也拦了一遍，这里是独立浏览器兜底）：
    // 整页 reload 会把撤销栈 / 未保存改动 / 面板状态全部撕掉
    document.addEventListener("keydown", (e) => {
        const k = (e.key || "").toLowerCase();
        if (k === "f5" || ((e.ctrlKey || e.metaKey) && k === "r")) {
            e.preventDefault();
            e.stopPropagation();
        }
    }, true);
    document.addEventListener("keydown", (e) => {
        if (editingNode) return;                    // 编辑中不响应
        if (e.target && (e.target.tagName === "INPUT" || e.target.tagName === "SELECT" || e.target.tagName === "TEXTAREA")) return;
        // 弹出层（代码对话框 / AI 对话框 / 节点内容弹窗 / 设置 / 大纲 / 图片浮层）里不把按键透给画布快捷键
        const popups = ["code-mask", "ai-mask", "nc-mask", "settings-panel", "outline-panel", "tb-pop"];
        for (const id of popups) {
            const el = document.getElementById(id);
            if (el && el.style.display !== "none" && el.style.display !== "") return;
        }
        const ae = document.activeElement;
        if (ae && ae.closest && (ae.closest("#rt-toolbar") || ae.closest(".rt-pop"))) return;
        const ctrl = e.ctrlKey || e.metaKey;
        // 键盘输入即进入文本编辑（设置项；单字符 + 无修饰键）
        if (doc.mode === "mind" && !ctrl && !e.altKey && !e.shiftKey &&
            e.key && e.key.length === 1 && e.key !== " " &&
            (!window.MF_S || window.MF_S("typeToEdit") !== false)) {
            const sel0 = window.MF_SELECTED_NODES();
            if (sel0.length === 1 && window.MF_OPEN_RICH_TYPE) {
                e.preventDefault();
                window.MF_OPEN_RICH_TYPE(sel0[0], e.key);
                return;
            }
        }
        if (ctrl && e.key === "F1") { e.preventDefault(); window.MF_TOGGLE_RIBBON(); return; }
        if (ctrl && e.key.toLowerCase() === "s") { e.preventDefault(); doSave(); return; }
        if (ctrl && e.key.toLowerCase() === "z") { e.preventDefault(); undo(); return; }
        if (ctrl && (e.key.toLowerCase() === "y" || (e.shiftKey && e.key.toLowerCase() === "z"))) { e.preventDefault(); redo(); return; }
        if (ctrl && e.key.toLowerCase() === "a") {
            e.preventDefault();
            // 只全选当前模式的图元（另一模式的图元处于隐藏态，选中后会误删）
            window.MF_SELECT_MANY && window.MF_SELECT_MANY(
                graph.getNodes().filter(n => ((n.getData() || {}).kind) === doc.mode));
            return;
        }
        if (doc.mode === "mind") {
            if (e.key === "Tab") { e.preventDefault(); window.MF_ADD_CHILD && window.MF_ADD_CHILD(); return; }
            if (e.key === "Enter") { e.preventDefault(); window.MF_ADD_SIBLING && window.MF_ADD_SIBLING(); return; }
            if (e.key === "Delete" || e.key === "Backspace") { e.preventDefault(); window.MF_DELETE_SELECTED && window.MF_DELETE_SELECTED(); return; }
            if (e.key === "F2") { e.preventDefault(); const sel = window.MF_SELECTED_NODES(); if (sel.length) openEditor(sel[0]); return; }
            if (e.key === " ") { e.preventDefault(); window.MF_TOGGLE_FOLD && window.MF_TOGGLE_FOLD(); return; }
        } else {
            if (e.key === "Delete" || e.key === "Backspace") { e.preventDefault(); window.MF_DELETE_SELECTED && window.MF_DELETE_SELECTED(); return; }
            if (e.key === "F2") { e.preventDefault(); const sel = window.MF_SELECTED_NODES(); if (sel.length) openEditor(sel[0]); return; }
        }
    });

    // ══════════════ 删除选区（节点 + 概要 + 选中边） ══════════════
    window.MF_DELETE_SELECTED = function () {
        const cells = window.MF_SELECTED_CELLS ? window.MF_SELECTED_CELLS() : [];
        const edges = cells.filter(c => c.isEdge && c.isEdge());
        const nodes = cells.filter(c => c.isNode && c.isNode());
        if (!cells.length) {
            // 兜底：Selection 中间件框选的边
            const more = (function () {
                try { return graph.getSelectedCells().filter(c => c.isEdge()); } catch (e) { return []; }
            })();
            if (more.length) {
                pushUndo();
                more.forEach(e => graph.removeCell(e));
                refreshCounts(); scheduleSave();
            }
            return;
        }
        pushUndo();
        if (doc.mode === "mind" && nodes.length && window.MF_REMOVE_MIND_NODES) {
            window.MF_REMOVE_MIND_NODES(nodes);
        } else {
            nodes.forEach(n => graph.removeCell(n));
        }
        edges.forEach(e => graph.removeCell(e));
        window.MF_CLEAR_SELECTION();
        refreshCounts(); scheduleSave();
        MF_STATUS("已删除");
    };

    // ══════════════ 宿主消息分发 ══════════════
    window.dispatchHostMessage = function (payload) {
        switch (payload.type) {
            case "loadDoc":
                if (payload.json) {
                    pushUndo();
                    restoreGraph(typeof payload.json === "string" ? JSON.parse(payload.json) : payload.json);
                    MF_STATUS("已打开 " + doc.title);
                    // ★ 回执宿主：loadDoc 已真正渲染（宿主可据此确认 / 触发重发）
                    postToHost({ type: "loadAck", title: doc.title || "" });
                }
                break;
            // 宿主保存回执：带 nonce 的是「用户点保存」的那一次 → 必须给可见反馈
            case "savedOk": {
                if (window.MF_TAB_MARK_CLEAN) window.MF_TAB_MARK_CLEAN();   // 页签层：改动已落盘
                const text = payload.time
                    ? "已保存 · " + payload.time + (payload.path ? " → " + payload.path : "")
                    : "已保存";
                if (payload.nonce && payload.nonce === pendingSaveNonce) finishSaveUI(text, "ok");
                else if (window.MF_TOAST) window.MF_TOAST("自动保存完成", "ok");
                break;
            }
            case "savedError": {
                if (window.MF_TAB_MARK_DIRTY) window.MF_TAB_MARK_DIRTY();   // 没存上，页签继续标脏
                const msg = "保存失败：" + (payload.message || "未知错误");
                if (payload.nonce && payload.nonce === pendingSaveNonce) finishSaveUI(msg, "error");
                else MF_TOAST(msg, "error");
                break;
            }
            case "exportOk": {
                MF_STATUS("已导出：" + (payload.path || payload.title || ""));
                MF_TOAST("已导出 " + (payload.format || "") + " → " + (payload.path || ""), "ok");
                break;
            }
            case "exportError":
                MF_TOAST("导出失败：" + (payload.message || "未知错误"), "error");
                break;
            case "aiMindMapMarkdown":
                if (window.aiBuildMindMap) {
                    window.aiBuildMindMap(payload.markdown || "", payload.title || "AI 思维导图");
                    postToHost({ type: "loadAck", title: payload.title || "" });
                }
                break;
            case "aiFlowchart":
                if (window.aiBuildFlowchart) window.aiBuildFlowchart(payload.text || "", payload.title || "AI 流程图");
                break;
            case "aiResult":
                MF_STATUS(payload.message || "AI 已返回");
                if (payload.message) postToHost({ type: "notify", text: payload.message });
                break;
        }
    };
    window.MF_BOOTSTRAP_READY = function () {
        postToHost({ type: "webReady" });
    };

    // ══════════════ 双击节点编辑 / 双击边改标签 ══════════════
    // 节点上的 📄 / </> 图标是备注 / 代码入口（单击即开）；双击节点本体进入文本编辑。
    graph.on("node:dblclick", ({ node }) => {
        const d = node.getData() || {};
        const rich = !window.MF_S || window.MF_S("richTextEdit") !== false;
        // 思维导图：进入富文本编辑（带格式工具条）；流程图 / 关闭富文本时：沿用纯文本内联编辑器
        if (d.kind === "mind" && rich && window.MF_OPEN_RICH) { window.MF_OPEN_RICH(node); return; }
        if (d.kind === "mind" || d.kind === "flow") openEditor(node);
    });
    graph.on("edge:dblclick", ({ edge }) => {
        if (doc.mode !== "flow") return;
        const text = window.prompt("连线文字（留空清除）：", edge.getLabelAt(0) ? edge.getLabelAt(0).attrs.text.text : "");
        if (text === null) return;
        pushUndo();
        if (text.trim()) {
            edge.setLabels([{ attrs: { text: { text: text.trim(), fill: "#CBD5E1", fontSize: 12 }, rect: { fill: "#0A0E1A", stroke: "#334155", rx: 3 } } }]);
        } else {
            edge.setLabels([]);
        }
        scheduleSave();
    });

    // 拖动结束自动保存
    graph.on("node:moved", () => {
        // 流程图中手工拖动过节点 = 版面被人工接管，之后打开不再自动重排
        if (doc.mode === "flow") doc.flowManualLayout = true;
        scheduleSave();
    });
    graph.on("edge:connected", ({ edge }) => {
        if (doc.mode === "flow") { pushUndo(); scheduleSave(); MF_STATUS("已连线"); }
    });

    refreshCounts();
})();

// ══════════════ 前端资源版本（用于确认应用是否加载了最新前端） ══════════════
// 页面右下角状态栏会显示它；index.html 里的 ?v=NN 与之配套，改前端时一起 +1，
// 避免 WebView2 复用旧缓存导致"改了没生效"。
window.MF_ASSETS_VERSION = "r34-2026-11-02";
(function () {
    try {
        const el = document.getElementById("status-build");
        if (el) el.textContent = "前端 " + window.MF_ASSETS_VERSION;
    } catch (err) { /* ignoring */ }
})();
