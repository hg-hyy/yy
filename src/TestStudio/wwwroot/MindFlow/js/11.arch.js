// MindFlow - 架构图增强层
// 整合三份源码能力：
//   arch-diagram            终端蓝图：类别色 / 流向类型 / 图例 / 实时追踪日志 / 连线流光
//   architecture-diagram    深色架构：语义组件色板 / 安全域 · 区域边界 / 深色网格
//   stack-diagram           工程图纸：白底图标瓦片 / 分组框 / 正交连线 / 方格纸背景
// 设计要点：所有视觉花样都落在既有 flow / flow-edge 图元的 attrs + data 上，
//           因此随文档一起序列化；背景色仍由「画布」组自由调整。
(function () {
    "use strict";

    const $ = id => document.getElementById(id);
    function doc() { return window.MF_DOC; }
    function graph() { return window.graph; }
    function status(msg) { if (window.MF_STATUS) window.MF_STATUS(msg); }
    function save() { if (window.MF_SCHEDULE_SAVE) window.MF_SCHEDULE_SAVE(); }
    function undo() { if (window.MF_PUSH_UNDO) window.MF_PUSH_UNDO(); }

    function isLight(hex) {
        const h = String(hex || "").replace("#", "");
        if (h.length < 6) return false;
        const r = parseInt(h.slice(0, 2), 16), g = parseInt(h.slice(2, 4), 16), b = parseInt(h.slice(4, 6), 16);
        if (isNaN(r) || isNaN(g) || isNaN(b)) return false;
        return (0.299 * r + 0.587 * g + 0.114 * b) > 150;
    }
    function hexToRgba(hex, alpha) {
        const h = String(hex || "").replace("#", "");
        if (h.length < 6) return hex;
        const r = parseInt(h.slice(0, 2), 16), g = parseInt(h.slice(2, 4), 16), b = parseInt(h.slice(4, 6), 16);
        if (isNaN(r) || isNaN(g) || isNaN(b)) return hex;
        return "rgba(" + r + "," + g + "," + b + "," + alpha + ")";
    }
    function esc(s) {
        return String(s == null ? "" : s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
    }

    // ══════════════ 风格预设 ══════════════
    const STYLES = {
        blueprint: {
            label: "终端蓝图",
            bg: "#0B0F14", grid: "dot", icon: "#C9D1D9",
            panel: "#0E141B", ink: "#E6EDF3", dim: "#7D8590", line: "#3A4450",
            font: '"Cascadia Mono","JetBrains Mono","Consolas","Microsoft YaHei",monospace',
            group: { region: "#E8B25D", security: "#FF7B72", zone: "#5AD1E6", stack: "#79A8FF" },
            kinds: {
                generic:  { label: "通用", fill: "#0E141B", stroke: "#3A4450", text: "#E6EDF3", sub: "#7D8590" },
                frontend: { label: "前端", fill: "#0E1A21", stroke: "#5AD1E6", text: "#E6EDF3", sub: "#5AD1E6" },
                backend:  { label: "后端", fill: "#0E1B17", stroke: "#6FDC8C", text: "#E6EDF3", sub: "#6FDC8C" },
                database: { label: "数据", fill: "#181226", stroke: "#B48CFF", text: "#E6EDF3", sub: "#B48CFF" },
                cloud:    { label: "云",   fill: "#1F180C", stroke: "#E8B25D", text: "#E6EDF3", sub: "#E8B25D" },
                security: { label: "安全", fill: "#22100F", stroke: "#FF7B72", text: "#E6EDF3", sub: "#FF7B72" },
                bus:      { label: "消息", fill: "#231407", stroke: "#FF9E3D", text: "#E6EDF3", sub: "#FF9E3D" },
                external: { label: "外部", fill: "#0E141B", stroke: "#7D8590", text: "#C9D1D9", sub: "#7D8590" }
            },
            flows: {
                call:     { label: "调用", color: "#79A8FF", dash: false },
                write:    { label: "写入", color: "#6FDC8C", dash: false },
                read:     { label: "读取", color: "#5AD1E6", dash: false },
                event:    { label: "事件", color: "#E8B25D", dash: true },
                feedback: { label: "反馈", color: "#FF7B72", dash: true },
                deploy:   { label: "依赖", color: "#7D8590", dash: true }
            }
        },
        slate: {
            label: "深色架构",
            bg: "#020617", grid: "mesh", icon: "#E2E8F0",
            panel: "#0F172A", ink: "#F8FAFC", dim: "#94A3B8", line: "#334155",
            font: '"JetBrains Mono","Consolas","Microsoft YaHei",monospace',
            group: { region: "#FBBF24", security: "#FB7185", zone: "#22D3EE", stack: "#94A3B8" },
            kinds: {
                generic:  { label: "通用", fill: "#1E293B", stroke: "#94A3B8", text: "#F8FAFC", sub: "#CBD5E1" },
                frontend: { label: "前端", fill: "#083344", stroke: "#22D3EE", text: "#F8FAFC", sub: "#A5F3FC" },
                backend:  { label: "后端", fill: "#064E3B", stroke: "#34D399", text: "#F8FAFC", sub: "#A7F3D0" },
                database: { label: "数据库", fill: "#4C1D95", stroke: "#A78BFA", text: "#F8FAFC", sub: "#DDD6FE" },
                cloud:    { label: "云",   fill: "#78350F", stroke: "#FBBF24", text: "#F8FAFC", sub: "#FDE68A" },
                security: { label: "安全", fill: "#881337", stroke: "#FB7185", text: "#F8FAFC", sub: "#FECDD3" },
                bus:      { label: "消息", fill: "#7C2D12", stroke: "#FB923C", text: "#F8FAFC", sub: "#FED7AA" },
                external: { label: "外部", fill: "#1E293B", stroke: "#94A3B8", text: "#F8FAFC", sub: "#CBD5E1" }
            },
            flows: {
                call:     { label: "调用", color: "#22D3EE", dash: false },
                write:    { label: "写入", color: "#34D399", dash: false },
                read:     { label: "读取", color: "#A78BFA", dash: false },
                event:    { label: "事件", color: "#FB923C", dash: true },
                feedback: { label: "反馈", color: "#FB7185", dash: true },
                deploy:   { label: "依赖", color: "#94A3B8", dash: true }
            }
        },
        stack: {
            label: "工程图纸",
            bg: "#F7F9FA", grid: "mesh", icon: "#3D4660",
            panel: "#FFFFFF", ink: "#0F172A", dim: "#64748B", line: "#CBD5E1",
            font: '"Microsoft YaHei","PingFang SC",sans-serif',
            group: { region: "#F59E0B", security: "#E11D48", zone: "#2563EB", stack: "#94A3B8" },
            kinds: {
                generic:  { label: "节点", fill: "#FFFFFF", stroke: "#CBD5E1", text: "#0F172A", sub: "#64748B" },
                frontend: { label: "前端", fill: "#EFF6FF", stroke: "#2563EB", text: "#0F172A", sub: "#1D4ED8" },
                backend:  { label: "后端", fill: "#ECFDF5", stroke: "#059669", text: "#0F172A", sub: "#047857" },
                database: { label: "数据库", fill: "#F5F3FF", stroke: "#7C3AED", text: "#0F172A", sub: "#6D28D9" },
                cloud:    { label: "云",   fill: "#FFFBEB", stroke: "#D97706", text: "#0F172A", sub: "#B45309" },
                security: { label: "安全", fill: "#FFF1F2", stroke: "#E11D48", text: "#0F172A", sub: "#BE123C" },
                bus:      { label: "消息", fill: "#FFF7ED", stroke: "#EA580C", text: "#0F172A", sub: "#C2410C" },
                external: { label: "外部", fill: "#F8FAFC", stroke: "#94A3B8", text: "#0F172A", sub: "#64748B" }
            },
            flows: {
                call:     { label: "主流程", color: "#2563EB", dash: false },
                write:    { label: "写入", color: "#059669", dash: false },
                read:     { label: "读取", color: "#7C3AED", dash: false },
                event:    { label: "事件", color: "#EA580C", dash: true },
                feedback: { label: "反馈", color: "#E11D48", dash: true },
                deploy:   { label: "部署", color: "#94A3B8", dash: true }
            }
        }
    };
    window.MF_ARCH_STYLES = STYLES;

    const ARCH_DEFAULTS = {
        style: "blueprint", flowing: false, legend: true, trace: false,
        defaultKind: "generic", defaultFlow: "call"
    };
    const KIND_ORDER = ["generic", "frontend", "backend", "database", "cloud", "security", "bus", "external"];
    const FLOW_ORDER = ["call", "write", "read", "event", "feedback", "deploy"];
    const GROUP_ORDER = ["region", "security", "zone", "stack"];
    const GROUP_LABEL = { region: "区域", security: "安全域", zone: "网络域", stack: "分组框" };

    function peek() { return doc().arch || ARCH_DEFAULTS; }
    function ensureArch() {
        if (!doc().arch) doc().arch = Object.assign({}, ARCH_DEFAULTS);
        return doc().arch;
    }
    function styleOf() { return STYLES[peek().style] || STYLES.blueprint; }

    // ══════════════ 内置图标（来自 stack-diagram 的 generic 图标集，按主题着色） ══════════════
    const ICON_BODY = {
        server: '<rect x="3.5" y="4" width="17" height="7" rx="1.5"/><rect x="3.5" y="13" width="17" height="7" rx="1.5"/><path d="M7 7.5h.01M7 16.5h.01M11 7.5h3M11 16.5h3"/>',
        browser: '<rect x="2.5" y="4" width="19" height="13" rx="1.5"/><path d="M8 21h8M12 17v4"/>',
        internet: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.8 2.6 4.2 5.6 4.2 9S14.8 18.4 12 21c-2.8-2.6-4.2-5.6-4.2-9S9.2 5.6 12 3z"/>',
        user: '<circle cx="12" cy="8" r="3.6"/><path d="M4.5 20.5c1.4-3.6 4.2-5.4 7.5-5.4s6.1 1.8 7.5 5.4"/>',
        device: '<rect x="3" y="5" width="13" height="10" rx="1.5"/><path d="M6 19h7"/><rect x="17.5" y="8" width="4" height="11" rx="1.2"/>'
    };
    const ICON_NAMES = Object.keys(ICON_BODY);
    window.MF_ARCH_ICON_NAMES = ICON_NAMES;
    window.MF_ARCH_ICON_COLOR = function () { return styleOf().icon || "#9FB0C9"; };
    window.MF_ARCH_ICON_URI = function (name, color) {
        const body = ICON_BODY[name] || ICON_BODY.server;
        const svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="' +
            (color || "#9FB0C9") + '" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round">' +
            body + "</svg>";
        return "data:image/svg+xml;charset=utf-8," + encodeURIComponent(svg);
    };

    function flowNodes() {
        return graph().getNodes().filter(n => (n.getData() || {}).kind === "flow");
    }
    function flowEdges() {
        return graph().getEdges().filter(e => (e.getData() || {}).kind === "flow-edge");
    }
    function selectedFlowNodes() {
        return (window.MF_SELECTED_NODES ? window.MF_SELECTED_NODES() : [])
            .filter(n => (n.getData() || {}).kind === "flow");
    }
    function selectedFlowEdges() {
        return (window.MF_SELECTED_CELLS ? window.MF_SELECTED_CELLS() : [])
            .filter(c => c && c.isEdge && c.isEdge() && (c.getData() || {}).kind === "flow-edge");
    }
    // 绝对坐标端点（系统构成图常见）没有 cellId —— 按「贴边 24px 内」反查归属节点
    function nodeAtPoint(p) {
        if (!p || typeof p.x !== "number" || typeof p.y !== "number") return null;
        let best = null, bestD = Infinity;
        flowNodes().forEach(n => {
            if (isGroupNode(n)) return;
            const pos = n.getPosition(), sz = n.getSize();
            const dx = Math.max(pos.x - p.x, 0, p.x - (pos.x + sz.width));
            const dy = Math.max(pos.y - p.y, 0, p.y - (pos.y + sz.height));
            const d = Math.max(dx, dy);
            if (d < bestD) { bestD = d; best = n; }
        });
        return bestD <= 24 ? best : null;
    }

    // ══════════════ 元素类别 / 流向类型 / 分组框 ══════════════
    function applyKind(node, kind, quiet) {
        const d = node.getData ? (node.getData() || {}) : {};
        if (d.kind !== "flow") return false;
        if (d.container === true || d.archGroup) return false;   // 容器用「分组框」上色，不属于元素
        const st = styleOf();
        const k = st.kinds[kind] || st.kinds.generic;
        const isTile = d.shape === "tile";
        node.setData(Object.assign({}, d, { archKind: kind }));
        node.attr({
            body: {
                fill: k.fill, stroke: k.stroke,
                strokeWidth: isTile ? 1.2 : 1.6,
                strokeDasharray: d.shape === "note" ? "6 3" : null
            },
            label: { fill: k.text, fontFamily: st.font },
            sub: { fill: k.sub, fontFamily: st.font }
        });
        try {
            (node.getPorts() || []).forEach(p => {
                node.portProp(p.id, "attrs/circle/stroke", k.stroke);
                node.portProp(p.id, "attrs/circle/fill", st.bg);
            });
        } catch (err) { /* ignoring */ }
        if (isTile) {
            const icon = d.archIcon || "server";
            node.attr({ icon: { "xlink:href": window.MF_ARCH_ICON_URI(icon, st.icon) } });
        }
        if (!quiet) { save(); refreshOverlays(); }
        return true;
    }
    window.MF_ARCH_APPLY_KIND_TO_NODE = applyKind;

    function applyFlow(edge, type, quiet) {
        if (!edge || !edge.isEdge || !edge.isEdge()) return false;
        const d = edge.getData() || {};
        if (d.kind !== "flow-edge") return false;
        const st = styleOf();
        const f = st.flows[type] || st.flows.call;
        edge.setData(Object.assign({}, d, { archFlow: type }));
        edge.attr({
            line: {
                stroke: f.color, strokeWidth: 1.8,
                strokeDasharray: f.dash ? "6 4" : null,
                targetMarker: { name: "block", size: 8, fill: f.color }
            }
        });
        const labels = edge.getLabels() || [];
        if (labels.length) {
            edge.setLabels(labels.map(l => {
                const a = Object.assign({}, l.attrs || {});
                a.text = Object.assign({}, a.text || {}, { fill: f.color });
                a.rect = Object.assign({}, a.rect || {}, { fill: st.panel, stroke: st.line });
                return Object.assign({}, l, { attrs: a });
            }));
        }
        if (!quiet) { save(); refreshOverlays(); }
        return true;
    }
    window.MF_ARCH_APPLY_FLOW_TO_EDGE = applyFlow;

    function isGroupNode(node) {
        const d = node && node.getData ? (node.getData() || {}) : {};
        return !!d.archGroup || d.container === true;
    }

    function applyGroup(node, type, quiet) {
        const d = node.getData ? (node.getData() || {}) : {};
        if (d.kind !== "flow") return false;
        const st = styleOf();
        const color = st.group[type] || st.group.stack;
        const dash = type === "stack" ? null : (type === "region" ? "10 6" : "6 4");
        // 容器不是元素：清掉类别，避免图例/Mermaid 把它当成一个组件
        // ★ X6 的 setData 默认是浅合并，删键必须 overwrite
        const next = Object.assign({}, d, { archGroup: type, container: true });
        delete next.archKind;
        node.setData(next, { overwrite: true });
        node.attr({
            body: {
                fill: hexToRgba(color, type === "security" ? 0.035 : 0.06),
                stroke: color, strokeWidth: 1.4, strokeDasharray: dash,
                rx: type === "region" ? 12 : 8, ry: type === "region" ? 12 : 8
            },
            label: {
                fill: color, fontSize: 12, fontFamily: st.font,
                refX: 16, refY: 18, textAnchor: "start", textVerticalAnchor: "middle"
            }
        });
        try { if (node.toBack) node.toBack(); } catch (err) { /* ignoring */ }
        if (!quiet) { save(); refreshOverlays(); }
        return true;
    }

    function applyKindToSelection(kind) {
        const st = styleOf();
        const label = (st.kinds[kind] || st.kinds.generic).label;
        const sel = selectedFlowNodes();
        if (!sel.length) {
            ensureArch().defaultKind = kind;
            status("新节点默认类别：" + label + "（选中节点后再选一次可套用）");
            return;
        }
        undo();
        sel.forEach(n => applyKind(n, kind, true));
        save();
        refreshOverlays();
        status("已给 " + sel.length + " 个节点套用「" + label + "」");
    }

    function applyFlowToSelection(type) {
        const st = styleOf();
        const f = st.flows[type] || st.flows.call;
        const sel = selectedFlowEdges();
        if (!sel.length) {
            ensureArch().defaultFlow = type;
            status("新连线默认流向：" + f.label + "（选中连线后再选一次可套用）");
            return;
        }
        undo();
        sel.forEach(e => applyFlow(e, type, true));
        save();
        refreshOverlays();
        status("已给 " + sel.length + " 条连线套用「" + f.label + "」");
    }

    function applyGroupToSelection(type) {
        const sel = selectedFlowNodes();
        if (!sel.length) { status("请先选中要作为「" + (GROUP_LABEL[type] || type) + "」的节点（建议无文字的矩形框）"); return; }
        undo();
        sel.forEach(n => applyGroup(n, type, true));
        save();
        refreshOverlays();
        status("已把 " + sel.length + " 个节点设为" + (GROUP_LABEL[type] || type));
    }

    // ══════════════ 风格：背景 / 网格 / 字体 / 重新上色 ══════════════
    function recolorMarked() {
        flowNodes().forEach(n => {
            const d = n.getData() || {};
            if (d.archKind) applyKind(n, d.archKind, true);
            if (d.archGroup) applyGroup(n, d.archGroup, true);
        });
        flowEdges().forEach(e => {
            const d = e.getData() || {};
            if (d.archFlow) applyFlow(e, d.archFlow, true);
        });
    }

    window.MF_ARCH_APPLY_STYLE = function (name, persist) {
        if (!STYLES[name]) name = "blueprint";
        const a = ensureArch();
        const changed = a.style !== name;
        if (persist && changed) undo();
        a.style = name;
        const st = STYLES[name];
        doc().baseStyle = Object.assign({}, doc().baseStyle || {}, { bg: st.bg });
        doc().gridType = st.grid;
        doc().gridVisible = true;
        doc().settings = Object.assign({}, doc().settings || {}, { gridVisible: true });
        if (window.MF_APPLY_BASE_STYLE) window.MF_APPLY_BASE_STYLE();
        if (window.MF_SYNC_CANVAS_UI) window.MF_SYNC_CANVAS_UI();
        recolorMarked();
        refreshOverlays();
        syncUi();
        if (persist) save();
        if (persist) status("架构风格：" + st.label + "（背景可在「画布」组继续调整）");
        return st;
    };

    window.MF_ARCH_APPLY_ALL = function () {
        const a = ensureArch();
        undo();
        flowNodes().forEach(n => {
            const d = n.getData() || {};
            if (isGroupNode(n)) {
                applyGroup(n, d.archGroup || "stack", true);
                return;
            }
            applyKind(n, d.archKind || a.defaultKind, true);
        });
        flowEdges().forEach(e => {
            const d = e.getData() || {};
            applyFlow(e, d.archFlow || a.defaultFlow, true);
        });
        save();
        refreshOverlays();
        status("已套用「" + styleOf().label + "」到全部流程图元");
    };

    // ══════════════ 图标瓦片 ══════════════
    window.MF_ARCH_ADD_TILE = function () {
        ensureArch();
        if (!window.MF_ADD_FLOW_NODE) return;
        window.MF_ADD_FLOW_NODE("tile");
        const sel = selectedFlowNodes().filter(n => (n.getData() || {}).shape === "tile");
        if (sel.length) {
            applyKind(sel[0], peek().defaultKind, true);
            if (window.MF_SET_FLOW_ICON) window.MF_SET_FLOW_ICON(sel[0], "server", true);
            save();
            refreshOverlays();
        }
        status("已添加图标节点；选中后点「换图标」可在 5 个内置图标间切换");
    };

    window.MF_ARCH_CYCLE_ICON = function () {
        const sel = selectedFlowNodes().filter(n => (n.getData() || {}).shape === "tile");
        if (!sel.length) { status("请先选中图标节点"); return; }
        undo();
        sel.forEach(n => {
            const cur = (n.getData() || {}).archIcon || "server";
            const next = ICON_NAMES[(ICON_NAMES.indexOf(cur) + 1) % ICON_NAMES.length];
            if (window.MF_SET_FLOW_ICON) window.MF_SET_FLOW_ICON(n, next, true);
        });
        save();
        status("图标已切换：" + ((sel[0].getData() || {}).archIcon || "server"));
    };

    // ══════════════ 流光 / 图例 / 追踪日志 ══════════════
    function setFlowing(on) {
        ensureArch().flowing = !!on;
        packetSync();
        syncUi();
        save();
        status(on ? "连线流光已开启（光点沿每条连线移动）" : "连线流光已关闭");
    }
    function setLegend(on) {
        ensureArch().legend = !!on;
        refreshOverlays();
        syncUi();
        save();
        status(on ? "图例已显示" : "图例已隐藏");
    }
    function setTrace(on) {
        ensureArch().trace = !!on;
        if (on) {
            const rows = $("arch-trace-rows");
            if (rows) rows.innerHTML = "";
            traceIdx = 0;
            traceTick();
        }
        refreshOverlays();
        syncUi();
        save();
        status(on ? "追踪日志已开启（按连线轮播事件）" : "追踪日志已关闭");
    }
    window.MF_ARCH_SET_FLOWING = setFlowing;
    window.MF_ARCH_SET_LEGEND = setLegend;
    window.MF_ARCH_SET_TRACE = setTrace;

    // 光点：直接给每条边的 <path> 挂 animateMotion，X6 重绘后由 900ms 看门狗补回
    function packetSync() {
        const on = !!doc().arch && !!doc().arch.flowing && doc().mode === "flow";
        const NS = "http://www.w3.org/2000/svg";
        flowEdges().forEach(e => {
            let gEl = null;
            try {
                const v = graph().findViewByCell(e);
                gEl = v && v.container;
            } catch (err) { /* ignoring */ }
            if (!gEl) return;
            let path = null;
            try { path = gEl.querySelector("path"); } catch (err) { /* ignoring */ }
            let circle = gEl.querySelector("circle.mf-packet");
            if (!on || !path) {
                if (circle) circle.remove();
                return;
            }
            const d = path.getAttribute("d") || "";
            if (!d) { if (circle) circle.remove(); return; }
            if (!circle) {
                circle = document.createElementNS(NS, "circle");
                circle.setAttribute("r", "3.4");
                circle.setAttribute("class", "mf-packet");
                const am = document.createElementNS(NS, "animateMotion");
                am.setAttribute("repeatCount", "indefinite");
                am.setAttribute("rotate", "auto");
                circle.appendChild(am);
                gEl.appendChild(circle);
            }
            const stroke = e.attr("line/stroke") || "#79A8FF";
            circle.setAttribute("fill", stroke);
            circle.style.filter = "drop-shadow(0 0 3px " + stroke + ")";
            const am = circle.querySelector("animateMotion");
            if (am && am.getAttribute("path") !== d) {
                am.setAttribute("path", d);
                let len = 0;
                try { len = path.getTotalLength(); } catch (err) { len = 0; }
                const dur = Math.max(1.4, Math.min(7, (len || 300) / 130));
                am.setAttribute("dur", dur.toFixed(2) + "s");
                try { am.beginElement(); } catch (err) { /* ignoring */ }
            }
        });
    }

    function nameOf(id, pt) {
        let cell = id ? graph().getCellById(id) : null;
        if (!cell && pt) cell = nodeAtPoint(pt);
        if (!cell) return "外部";
        const d = cell.getData ? (cell.getData() || {}) : {};
        const name = String(d.text || d.sub || "").split("\n")[0].trim();
        return name ? (name.length > 16 ? name.slice(0, 16) + "…" : name) : "节点";
    }
    function edgeLabel(edge) {
        return (edge.getLabels() || []).map(l => l.attrs && l.attrs.text && l.attrs.text.text)
            .filter(Boolean).join(" ");
    }

    let traceIdx = 0;
    function traceTick() {
        const a = doc().arch;
        if (!a || !a.trace || doc().mode !== "flow") return;
        const edges = flowEdges();
        if (!edges.length) return;
        const edge = edges[traceIdx++ % edges.length];
        const d = edge.getData() || {};
        const st = styleOf();
        const f = st.flows[d.archFlow] || null;
        const from = nameOf(edge.getSourceCellId(), edge.getSource());
        const to = nameOf(edge.getTargetCellId(), edge.getTarget());
        const rows = $("arch-trace-rows");
        if (!rows) return;
        const now = new Date();
        const time = now.toTimeString().slice(0, 8);
        const row = document.createElement("div");
        row.className = "at-row";
        row.innerHTML = '<span class="at-t">' + time + '</span>' +
            '<span class="at-f" style="color:' + (f ? f.color : st.dim) + '">' + esc(f ? f.label : "流向") + '</span>' +
            '<span class="at-w">' + esc(from) + ' → ' + esc(to) + '</span>' +
            '<span class="at-d">' + esc(edgeLabel(edge) || (f ? f.label : "")) + '</span>';
        rows.appendChild(row);
        while (rows.children.length > 6) rows.firstChild.remove();
    }

    function renderLegend() {
        const box = $("arch-legend");
        if (!box) return;
        const st = styleOf();
        const kinds = [], flows = [], groups = [];
        flowNodes().forEach(n => {
            const d = n.getData() || {};
            if (isGroupNode(n)) {
                if (d.archGroup && groups.indexOf(d.archGroup) < 0) groups.push(d.archGroup);
                return;
            }
            if (d.archKind && kinds.indexOf(d.archKind) < 0) kinds.push(d.archKind);
        });
        flowEdges().forEach(e => {
            const d = e.getData() || {};
            if (d.archFlow && flows.indexOf(d.archFlow) < 0) flows.push(d.archFlow);
        });
        kinds.sort((a, b) => KIND_ORDER.indexOf(a) - KIND_ORDER.indexOf(b));
        flows.sort((a, b) => FLOW_ORDER.indexOf(a) - FLOW_ORDER.indexOf(b));
        groups.sort((a, b) => GROUP_ORDER.indexOf(a) - GROUP_ORDER.indexOf(b));

        let html = '<div class="al-head">图例<span class="al-style">' + esc(st.label) + '</span></div>';
        if (kinds.length) {
            html += '<div class="al-sec">元素</div><div class="al-items">';
            kinds.forEach(k => {
                const c = st.kinds[k] || st.kinds.generic;
                html += '<span class="al-item"><i class="al-swatch" style="background:' + c.fill +
                    ';border-color:' + c.stroke + '"></i>' + esc(c.label) + '</span>';
            });
            html += "</div>";
        }
        if (groups.length) {
            html += '<div class="al-sec">分组</div><div class="al-items">';
            groups.forEach(g => {
                html += '<span class="al-item"><i class="al-swatch" style="background:transparent;border-color:' +
                    st.group[g] + '"></i>' + esc(GROUP_LABEL[g] || g) + '</span>';
            });
            html += "</div>";
        }
        if (flows.length) {
            html += '<div class="al-sec">流向</div><div class="al-items">';
            flows.forEach(f => {
                const c = st.flows[f] || st.flows.call;
                html += '<span class="al-item"><i class="al-line' + (c.dash ? " dash" : "") +
                    '" style="border-color:' + c.color + '"></i>' + esc(c.label) + '</span>';
            });
            html += "</div>";
        }
        if (!kinds.length && !flows.length && !groups.length) {
            html += '<div class="al-empty">给节点 / 连线套用类别后自动生成</div>';
        }
        box.innerHTML = html;
    }

    function refreshOverlays() {
        const active = !!doc().arch && doc().mode === "flow";
        const a = peek();
        const bg = (doc().baseStyle || {}).bg || "#0A0E1A";
        const light = isLight(bg);
        const lg = $("arch-legend");
        if (lg) {
            const on = active && a.legend;
            lg.classList.toggle("on", on);
            lg.classList.toggle("mf-arch-light", light);
            if (on) renderLegend();
        }
        const tr = $("arch-trace");
        if (tr) {
            const on = active && a.trace;
            tr.classList.toggle("on", on);
            tr.classList.toggle("mf-arch-light", light);
        }
        packetSync();
    }
    window.MF_ARCH_REFRESH_OVERLAYS = refreshOverlays;
    window.MF_ARCH_RENDER_LEGEND = renderLegend;
    window.MF_ARCH_TRACE_TICK = traceTick;

    // ══════════════ 正交折线（把选中连线变成经过顶点的 Z 形路径） ══════════════
    window.MF_ARCH_ORTHOGONALIZE = function () {
        const edges = selectedFlowEdges();
        if (!edges.length) { status("请先选中流程图连线"); return; }
        let n = 0;
        undo();
        edges.forEach(e => {
            const s = e.getSource(), t = e.getTarget();
            if (!s || !t || typeof s.x !== "number" || typeof t.x !== "number") return;
            const verts = Math.abs(t.x - s.x) >= Math.abs(t.y - s.y)
                ? [{ x: (s.x + t.x) / 2, y: s.y }, { x: (s.x + t.x) / 2, y: t.y }]
                : [{ x: s.x, y: (s.y + t.y) / 2 }, { x: t.x, y: (s.y + t.y) / 2 }];
            e.setVertices(verts);
            e.setConnector({ name: "flowStraight" });
            n++;
        });
        doc().flowEdgeStyle = "straight";
        if (window.MF_SYNC_FLOW_UI) window.MF_SYNC_FLOW_UI();
        save();
        packetSync();
        status("已把 " + n + " 条连线转成正交折线");
    };

    // ══════════════ arch-diagram spec 导入 ══════════════
    const KIND_BY_COLOR = { blue: "frontend", cyan: "frontend", green: "backend", purple: "database", amber: "cloud", orange: "bus", red: "security", text: "external", dim: "external", faint: "external" };
    const GROUP_BY_COLOR = { red: "security", amber: "region", cyan: "zone", blue: "zone", green: "stack", purple: "stack", orange: "stack", text: "stack", dim: "stack", faint: "stack" };

    function kindFromNode(nd, spec) {
        if (nd.kind && STYLES.blueprint.kinds[nd.kind]) return nd.kind;
        const layer = (spec.layers || []).find(l => l.id === nd.layer) || null;
        const c = nd.color || (layer && layer.color);
        return KIND_BY_COLOR[c] || "generic";
    }
    function groupTypeFromColor(c) { return GROUP_BY_COLOR[c] || "stack"; }
    function flowTypeOf(flowId, edge, spec) {
        const f = (spec.flows || []).find(x => x.id === flowId) || null;
        const text = String((f && (f.label || f.id)) || flowId || edge.flow || "");
        if (/反馈|回馈|feedback|loop|return/i.test(text)) return "feedback";
        if (/写|write|store|persist/i.test(text)) return "write";
        if (/读|read|query|fetch/i.test(text)) return "read";
        if (/事件|异步|event|async|queue|消息/i.test(text)) return "event";
        if (/依赖|部署|deploy|dev|ci|build/i.test(text)) return "deploy";
        if (f) {
            if (f.dash) return "event";
            const c = f.color;
            if (c === "green") return "write";
            if (c === "purple" || c === "cyan") return "read";
            if (c === "red") return "feedback";
            if (c === "amber" || c === "orange") return "event";
            if (c === "dim" || c === "faint") return "deploy";
        }
        return "call";
    }
    function anchorPoint(ref, map, otherRef) {
        if (Array.isArray(ref)) return { x: +ref[0], y: +ref[1], side: ref[2] || null };
        const m = /^([\w-]+)(?:\.([tblr]))?(?:@(-?[\d.]+)(px)?)?$/.exec(String(ref || ""));
        if (!m) return null;
        const node = map[m[1]];
        if (!node) return null;
        const p = node.getPosition(), sz = node.getSize();
        let side = m[2];
        if (!side) {
            const o = otherRef ? anchorPoint(otherRef, map, null) : null;
            if (o) {
                const dx = o.x - (p.x + sz.width / 2), dy = o.y - (p.y + sz.height / 2);
                side = Math.abs(dy) >= Math.abs(dx) ? (dy > 0 ? "b" : "t") : (dx > 0 ? "r" : "l");
            } else side = "b";
        }
        const v = m[3] != null ? +m[3] : null, px = !!m[4];
        const along = (lo, hi) => v == null ? (lo + hi) / 2 : px ? (v >= 0 ? lo + v : hi + v) : lo + v * (hi - lo);
        let x, y;
        if (side === "l" || side === "r") {
            x = side === "l" ? p.x : p.x + sz.width;
            y = along(p.y, p.y + sz.height);
        } else {
            y = side === "t" ? p.y : p.y + sz.height;
            x = along(p.x, p.x + sz.width);
        }
        return { x: x, y: y, side: side };
    }
    function defaultRoute(s, t) {
        const V = side => side === "t" || side === "b";
        const va = s.side ? V(s.side) : true;
        const vz = t.side ? V(t.side) : va;
        if (va && vz) {
            const y = (s.y + t.y) / 2;
            return [{ x: s.x, y: y }, { x: t.x, y: y }];
        }
        if (!va && !vz) {
            const x = (s.x + t.x) / 2;
            return [{ x: x, y: s.y }, { x: x, y: t.y }];
        }
        return va ? [{ x: s.x, y: t.y }] : [{ x: t.x, y: s.y }];
    }

    window.MF_ARCH_IMPORT_SPEC = function (spec, opts) {
        if (!spec || typeof spec !== "object") throw new Error("spec 不是对象");
        const g = graph();
        const keep = opts && opts.keep;
        if (!keep) {
            g.getNodes().filter(n => (n.getData() || {}).kind === "flow").forEach(n => g.removeCell(n));
            g.getEdges().filter(e => (e.getData() || {}).kind === "flow-edge").forEach(e => g.removeCell(e));
        }
        const a = ensureArch();
        a.style = STYLES[spec.style] ? spec.style : "blueprint";

        const map = {};
        (spec.groups || []).forEach(gr => {
            if (!gr || !gr.id) return;
            const node = window.MF_MAKE_FLOW_NODE("process", gr.label || "", +gr.x || 0, +gr.y || 0,
                { w: +gr.w || 300, h: +gr.h || 200 });
            node.setData(Object.assign({}, node.getData() || {}, { container: true }));
            applyGroup(node, groupTypeFromColor(gr.color), true);
            map[gr.id] = node;
        });
        (spec.nodes || []).forEach(nd => {
            if (!nd || !nd.id) return;
            const text = nd.title || nd.id;
            const node = window.MF_MAKE_FLOW_NODE(nd.shape || "process", text, +nd.x || 0, +nd.y || 0,
                { w: +nd.w || 220, h: +nd.h || 80, sub: nd.sub || "" });
            applyKind(node, kindFromNode(nd, spec), true);
            if (nd.sub && window.MF_SET_FLOW_SUB) window.MF_SET_FLOW_SUB(node, nd.sub, true);
            map[nd.id] = node;
        });
        (spec.edges || []).forEach(ed => {
            if (!ed) return;
            const s = anchorPoint(ed.from, map, ed.to);
            const t = anchorPoint(ed.to, map, ed.from);
            if (!s || !t) return;
            const edge = g.addEdge({
                shape: "edge",
                source: { x: s.x, y: s.y },
                target: { x: t.x, y: t.y },
                connector: { name: "flowStraight" },
                attrs: { line: { stroke: "#64748B", strokeWidth: 1.8, targetMarker: { name: "block", size: 8 } } },
                data: { kind: "flow-edge" },
                zIndex: 10
            });
            const verts = ed.via && ed.via.length
                ? ed.via.map(p => ({ x: +p[0], y: +p[1] }))
                : defaultRoute(s, t);
            if (verts.length) edge.setVertices(verts);
            if (ed.label) {
                edge.setLabels([{ attrs: { text: { text: ed.label, fill: "#CBD5E1", fontSize: 11 }, rect: { fill: "#0E141B", stroke: "#3A4450", rx: 3 } } }]);
            }
            applyFlow(edge, flowTypeOf(ed.flow, ed, spec), true);
        });

        if (spec.title) doc().title = spec.title;
        doc().flowManualLayout = true;
        doc().flowEdgeStyle = "straight";
        const rows = $("arch-trace-rows");
        if (rows) rows.innerHTML = "";   // 旧图的追踪行没有意义了
        traceIdx = 0;
        window.MF_ARCH_APPLY_STYLE(a.style, false);
        if (window.MF_SYNC_FLOW_UI) window.MF_SYNC_FLOW_UI();
        refreshOverlays();
        save();
        setTimeout(() => {
            try { g.zoomToFit({ padding: 60, maxScale: 1.1 }); } catch (err) { /* ignoring */ }
        }, 80);
        const n = (spec.nodes || []).length, e2 = (spec.edges || []).length, gr2 = (spec.groups || []).length;
        status("已导入架构 spec：" + n + " 节点 / " + gr2 + " 分组 / " + e2 + " 连线");
        return { nodes: n, groups: gr2, edges: e2 };
    };

    // ══════════════ Mermaid 导出 ══════════════
    window.MF_ARCH_EXPORT_MERMAID = function () {
        const nodes = flowNodes().filter(n => !isGroupNode(n));
        if (!nodes.length) { status("没有流程图节点"); return ""; }
        const st = styleOf();
        const ids = new Map();
        const lines = ["flowchart LR"];
        const usedKinds = [];
        nodes.forEach((n, i) => {
            const id = "N" + (i + 1);
            ids.set(n.id, id);
            const d = n.getData() || {};
            const label = String(d.text || d.sub || "节点").replace(/"/g, "'").replace(/\n/g, "<br/>");
            lines.push("  " + id + '["' + label + '"]');
            if (d.archKind) {
                if (usedKinds.indexOf(d.archKind) < 0) usedKinds.push(d.archKind);
                lines.push("  class " + id + " " + d.archKind);
            }
        });
        flowEdges().forEach(e => {
            let s = ids.get(e.getSourceCellId());
            let t = ids.get(e.getTargetCellId());
            if (!s) { const n = nodeAtPoint(e.getSource()); if (n) s = ids.get(n.id); }
            if (!t) { const n = nodeAtPoint(e.getTarget()); if (n) t = ids.get(n.id); }
            if (!s || !t) return;
            const d = e.getData() || {};
            const f = st.flows[d.archFlow];
            const arrow = f && f.dash ? "-.->" : "-->";
            const lbl = (edgeLabel(e) || (f ? f.label : "")).replace(/\|/g, "/").replace(/\n/g, " ");
            lines.push("  " + s + " " + arrow + (lbl ? "|" + lbl + "|" : "") + " " + t);
        });
        usedKinds.forEach(k => {
            const c = st.kinds[k] || st.kinds.generic;
            lines.push("  classDef " + k + " fill:" + c.fill + ",stroke:" + c.stroke + ",color:" + c.text);
        });
        const text = lines.join("\n");
        if (window.MF_DOWNLOAD_TEXT) {
            window.MF_DOWNLOAD_TEXT(text, (doc().title || "mindflow") + ".mmd");
            status("已导出 Mermaid（.mmd）");
        }
        return text;
    };

    // ══════════════ UI 绑定 ══════════════
    function fillSelects() {
        const kindSel = $("arch-kind");
        if (kindSel && kindSel.options.length === 0) {
            kindSel.innerHTML = '<option value="">元素类别…</option>' +
                KIND_ORDER.map(k => '<option value="' + k + '">' + STYLES.blueprint.kinds[k].label + "</option>").join("");
        }
        const flowSel = $("arch-flow");
        if (flowSel && flowSel.options.length === 0) {
            flowSel.innerHTML = '<option value="">流向类型…</option>' +
                FLOW_ORDER.map(k => '<option value="' + k + '">' + STYLES.blueprint.flows[k].label + "</option>").join("");
        }
        const groupSel = $("arch-group");
        if (groupSel && groupSel.options.length === 0) {
            groupSel.innerHTML = '<option value="">分组框…</option>' +
                GROUP_ORDER.map(k => '<option value="' + k + '">' + GROUP_LABEL[k] + "</option>").join("");
        }
    }

    function syncUi() {
        fillSelects();
        const a = peek();
        const styleSel = $("arch-style");
        if (styleSel) styleSel.value = a.style;
        const fl = $("btn-arch-flowing");
        if (fl) fl.classList.toggle("active", !!a.flowing);
        const lg = $("btn-arch-legend");
        if (lg) lg.classList.toggle("active", !!a.legend);
        const tr = $("btn-arch-trace");
        if (tr) tr.classList.toggle("active", !!a.trace);
    }
    window.MF_ARCH_SYNC_UI = syncUi;

    function bind() {
        fillSelects();
        const styleSel = $("arch-style");
        if (styleSel) styleSel.addEventListener("change", () => window.MF_ARCH_APPLY_STYLE(styleSel.value, true));
        const kindSel = $("arch-kind");
        if (kindSel) kindSel.addEventListener("change", () => {
            const v = kindSel.value;
            if (v) applyKindToSelection(v);
            kindSel.value = "";
        });
        const flowSel = $("arch-flow");
        if (flowSel) flowSel.addEventListener("change", () => {
            const v = flowSel.value;
            if (v) applyFlowToSelection(v);
            flowSel.value = "";
        });
        const groupSel = $("arch-group");
        if (groupSel) groupSel.addEventListener("change", () => {
            const v = groupSel.value;
            if (v) applyGroupToSelection(v);
            groupSel.value = "";
        });
        const bTile = $("btn-arch-tile");
        if (bTile) bTile.addEventListener("click", window.MF_ARCH_ADD_TILE);
        const bIcon = $("btn-arch-icon");
        if (bIcon) bIcon.addEventListener("click", window.MF_ARCH_CYCLE_ICON);
        const bTrace = $("btn-arch-trace");
        if (bTrace) bTrace.addEventListener("click", () => setTrace(!peek().trace));
        const bLegend = $("btn-arch-legend");
        if (bLegend) bLegend.addEventListener("click", () => setLegend(!peek().legend));
        const bFlow = $("btn-arch-flowing");
        if (bFlow) bFlow.addEventListener("click", () => setFlowing(!peek().flowing));
        const bApply = $("btn-arch-apply");
        if (bApply) bApply.addEventListener("click", window.MF_ARCH_APPLY_ALL);
        const bOrtho = $("btn-arch-ortho");
        if (bOrtho) bOrtho.addEventListener("click", window.MF_ARCH_ORTHOGONALIZE);
        const bMermaid = $("btn-arch-mermaid");
        if (bMermaid) bMermaid.addEventListener("click", window.MF_ARCH_EXPORT_MERMAID);
        const bSpec = $("btn-arch-spec");
        const specFile = $("arch-spec-file");
        if (bSpec && specFile) {
            bSpec.addEventListener("click", () => specFile.click());
            specFile.addEventListener("change", () => {
                const f = specFile.files && specFile.files[0];
                if (!f) return;
                const reader = new FileReader();
                reader.onload = () => {
                    try {
                        window.MF_ARCH_IMPORT_SPEC(JSON.parse(String(reader.result || "{}")));
                    } catch (err) {
                        status("Spec 导入失败：" + (err && err.message ? err.message : err));
                    }
                    specFile.value = "";
                };
                reader.readAsText(f);
            });
        }
    }

    // 新图元默认带上类别（只在架构层已启用时；恢复旧档时 doc.arch 尚未赋值，不会误染）
    try {
        graph().on("node:added", ({ node }) => {
            const a = doc().arch;
            if (!a || !node || !node.getData) return;
            const d = node.getData() || {};
            if (d.kind !== "flow" || d.archKind) return;
            if (d.container === true || d.archGroup) return;
            applyKind(node, a.defaultKind || "generic", true);
            refreshOverlays();
        });
        graph().on("edge:added", ({ edge }) => {
            const a = doc().arch;
            if (!a || !edge || !edge.getData) return;
            const d = edge.getData() || {};
            if (d.kind !== "flow-edge" || d.archFlow) return;
            applyFlow(edge, a.defaultFlow || "call", true);
            refreshOverlays();
        });
        graph().on("node:moved", () => setTimeout(packetSync, 80));
        graph().on("edge:added", () => setTimeout(packetSync, 80));
        let packetTimer = 0;
        graph().on("cell:changed", () => {
            if (packetTimer) return;
            packetTimer = setTimeout(() => { packetTimer = 0; packetSync(); }, 220);
        });
    } catch (err) { /* ignoring */ }

    setInterval(packetSync, 900);
    setInterval(traceTick, 1800);

    window.MF_ARCH_ON_RESTORE = function () {
        if (doc().arch) doc().arch = Object.assign({}, ARCH_DEFAULTS, doc().arch);
        refreshOverlays();
        syncUi();
        if (doc().arch && doc().arch.flowing) setTimeout(packetSync, 180);
    };

    bind();
    syncUi();
})();
