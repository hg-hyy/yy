// MindFlow - 流程图引擎
// 标准流程图形状（起止/过程/判断/数据/连接点/备注）+ 端口连线 + dagre 自动布局
(function () {
    "use strict";

    function doc() { return window.MF_DOC; }
    function graph() { return window.graph; }

    // ══════════════ 形状规格 ══════════════
    const SHAPES = {
        terminator: { w: 140, h: 46, rx: 23, text: "开始", fill: "#14532D", stroke: "#22C55E" },
        process:    { w: 160, h: 56, rx: 6,  text: "处理步骤", fill: "#16213A", stroke: "#38BDF8" },
        decision:   { w: 170, h: 90, rx: 0,  text: "是否通过？", fill: "#3B2A0A", stroke: "#F59E0B" },
        data:       { w: 160, h: 56, rx: 0,  text: "输入/输出", fill: "#1E1B4B", stroke: "#818CF8" },
        circle:     { w: 70,  h: 70, rx: 0,  text: "A", fill: "#134E4A", stroke: "#14B8A6" },
        note:       { w: 150, h: 60, rx: 4,  text: "备注", fill: "#422006", stroke: "#CA8A04", dashed: true },
        // 图标瓦片（stack-diagram 风格）：图标 + 名称 + 角色副标题
        tile:       { w: 168, h: 104, rx: 10, text: "服务", fill: "#FFFFFF", stroke: "#CBD5E1", tile: true }
    };
    window.MF_FLOW_SHAPES = SHAPES;

    function polygonPoints(shape, w, h) {
        if (shape === "decision") return "0," + (h / 2) + " " + (w / 2) + ",0 " + w + "," + (h / 2) + " " + (w / 2) + "," + h;
        if (shape === "data") return (w * 0.14) + ",0 " + w + ",0 " + (w * 0.86) + "," + h + " 0," + h;
        return null;
    }

    // ══════════════ 端口组 ══════════════
    const PORT_GROUPS = {
        top:    { position: { name: "top" },    attrs: { circle: { magnet: true, r: 5, fill: "#0A0E1A", stroke: "#38BDF8", strokeWidth: 1.5, class: "mf-port" } }, zIndex: 10 },
        right:  { position: { name: "right" },  attrs: { circle: { magnet: true, r: 5, fill: "#0A0E1A", stroke: "#38BDF8", strokeWidth: 1.5, class: "mf-port" } }, zIndex: 10 },
        bottom: { position: { name: "bottom" }, attrs: { circle: { magnet: true, r: 5, fill: "#0A0E1A", stroke: "#38BDF8", strokeWidth: 1.5, class: "mf-port" } }, zIndex: 10 },
        left:   { position: { name: "left" },   attrs: { circle: { magnet: true, r: 5, fill: "#0A0E1A", stroke: "#38BDF8", strokeWidth: 1.5, class: "mf-port" } }, zIndex: 10 }
    };

    // ══════════════ 连线形态 ══════════════
    // 自绘路径，不依赖 router（min 包的 orth 路由会整批丢线）。
    // 第三参数 routePoints = 用户拖出的顶点（X6 vertices）；有了顶点就按折线穿过，
    // 这是 stack-diagram 的正交连线、架构图 spec 的锚点走线所必需的。
    function dedupePoints(pts) {
        const out = [];
        (pts || []).forEach(p => {
            if (!p || typeof p.x !== "number" || typeof p.y !== "number") return;
            const q = out[out.length - 1];
            if (q && Math.abs(q.x - p.x) < 0.5 && Math.abs(q.y - p.y) < 0.5) return;
            out.push({ x: p.x, y: p.y });
        });
        return out;
    }

    function roundedPolyline(pts, R0) {
        const list = dedupePoints(pts);
        if (!list.length) return "";
        let d = "M " + list[0].x + " " + list[0].y;
        for (let i = 1; i < list.length - 1; i++) {
            const p = list[i - 1], c = list[i], n = list[i + 1];
            const inLen = Math.hypot(c.x - p.x, c.y - p.y);
            const outLen = Math.hypot(n.x - c.x, n.y - c.y);
            if (inLen < 0.5 || outLen < 0.5) { d += " L " + c.x + " " + c.y; continue; }
            const r = Math.min(R0, inLen / 2, outLen / 2);
            const ux = (c.x - p.x) / inLen, uy = (c.y - p.y) / inLen;
            const vx = (n.x - c.x) / outLen, vy = (n.y - c.y) / outLen;
            d += " L " + (c.x - ux * r) + " " + (c.y - uy * r) +
                 " Q " + c.x + " " + c.y + " " + (c.x + vx * r) + " " + (c.y + vy * r);
        }
        const z = list[list.length - 1];
        return d + " L " + z.x + " " + z.y;
    }

    function flowStraight(s, t, route) {
        const pts = dedupePoints([{ x: s.x, y: s.y }].concat(route || []).concat([{ x: t.x, y: t.y }]));
        if (pts.length <= 2) return "M " + s.x + " " + s.y + " L " + t.x + " " + t.y;
        return "M " + pts.map(p => p.x + " " + p.y).join(" L ");
    }

    // 圆角折线：有顶点时先按顶点补齐正交拐点，再统一圆角；无顶点时主轴位移大的一侧优先。
    function flowElbow(s, t, route) {
        const R0 = 12;
        if (route && route.length) {
            const must = dedupePoints([{ x: s.x, y: s.y }].concat(route).concat([{ x: t.x, y: t.y }]));
            const pts = [must[0]];
            let horiz = null;
            for (let i = 1; i < must.length; i++) {
                const a = pts[pts.length - 1], b = must[i];
                if (Math.abs(a.x - b.x) > 0.5 && Math.abs(a.y - b.y) > 0.5) {
                    if (horiz === null) {
                        // 第一段按位移主轴决定先竖后横 / 先横后竖
                        if (Math.abs(b.y - a.y) >= Math.abs(b.x - a.x)) pts.push({ x: a.x, y: b.y });
                        else pts.push({ x: b.x, y: a.y });
                    } else {
                        pts.push(horiz ? { x: b.x, y: a.y } : { x: a.x, y: b.y });
                    }
                }
                pts.push({ x: b.x, y: b.y });
                const q = pts[pts.length - 2], w = pts[pts.length - 1];
                if (Math.abs(q.x - w.x) > 0.5) horiz = true;
                else if (Math.abs(q.y - w.y) > 0.5) horiz = false;
            }
            return roundedPolyline(pts, R0);
        }
        const dx = t.x - s.x, dy = t.y - s.y;
        if (Math.abs(dx) < 1 || Math.abs(dy) < 1) return flowStraight(s, t);
        const r = Math.min(R0, Math.abs(dx) / 2, Math.abs(dy) / 2);
        if (Math.abs(dy) >= Math.abs(dx)) {
            const sgY = dy > 0 ? 1 : -1, sgX = dx > 0 ? 1 : -1;
            const midY = s.y + dy / 2;
            return "M " + s.x + " " + s.y +
                   " L " + s.x + " " + (midY - sgY * r) +
                   " Q " + s.x + " " + midY + " " + (s.x + sgX * r) + " " + midY +
                   " L " + (t.x - sgX * r) + " " + midY +
                   " Q " + t.x + " " + midY + " " + t.x + " " + (midY + sgY * r) +
                   " L " + t.x + " " + t.y;
        }
        const sgX = dx > 0 ? 1 : -1, sgY = dy > 0 ? 1 : -1;
        const midX = s.x + dx / 2;
        return "M " + s.x + " " + s.y +
               " L " + (midX - sgX * r) + " " + s.y +
               " Q " + midX + " " + s.y + " " + midX + " " + (s.y + sgY * r) +
               " L " + midX + " " + (t.y - sgY * r) +
               " Q " + midX + " " + t.y + " " + (midX + sgX * r) + " " + t.y +
               " L " + t.x + " " + t.y;
    }
    X6.Graph.registerConnector("flowStraight", flowStraight, true);
    X6.Graph.registerConnector("flowElbow", flowElbow, true);

    const CONNECTOR_OF = { straight: "flowStraight", elbow: "flowElbow", smooth: "smooth" };
    window.MF_FLOW_CONNECTOR_NAME = function () {
        return CONNECTOR_OF[doc().flowEdgeStyle] || "smooth";
    };

    window.MF_APPLY_FLOW_EDGE_STYLE = function (style, persist) {
        if (!CONNECTOR_OF[style]) style = "smooth";
        const name = CONNECTOR_OF[style];
        const changed = doc().flowEdgeStyle !== style;
        if (persist && changed) window.MF_PUSH_UNDO();
        doc().flowEdgeStyle = style;
        const edges = graph().getEdges().filter(e => (e.getData() || {}).kind === "flow-edge");
        edges.forEach(e => {
            const c = e.getConnector();
            if (!c || c.name !== name) e.setConnector({ name: name });
        });
        if (persist) window.MF_SCHEDULE_SAVE();
        return edges.length;
    };

    window.MF_SYNC_FLOW_UI = function () {
        const es = document.getElementById("flow-edge-style");
        if (es) es.value = doc().flowEdgeStyle || "straight";
        const sb = document.getElementById("btn-flow-snap");
        if (sb) sb.classList.toggle("active", !!doc().flowSnap);
    };

    // ══════════════ 节点创建 ══════════════
    function iconUri(name, color) {
        if (window.MF_ARCH_ICON_URI) return window.MF_ARCH_ICON_URI(name, color);
        return "data:image/svg+xml," + encodeURIComponent(
            '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="' +
            (color || "#9FB0C9") + '" stroke-width="1.6"><circle cx="12" cy="12" r="8.5"/></svg>');
    }
    function iconInk() {
        return window.MF_ARCH_ICON_COLOR ? window.MF_ARCH_ICON_COLOR() : "#9FB0C9";
    }

    function makeFlowNode(shape, text, x, y, fixedSize) {
        const g = graph();
        const sp = SHAPES[shape] || SHAPES.process;
        const w = (fixedSize && fixedSize.w) || sp.w;
        const h = (fixedSize && fixedSize.h) || sp.h;
        const isEllipse = shape === "circle";
        const isPoly = !!polygonPoints(shape, w, h);
        const isTile = shape === "tile";
        const subText = (fixedSize && fixedSize.sub) || (isTile ? "service" : "");
        const iconName = (fixedSize && fixedSize.icon) || "server";

        const markup = [];
        if (isPoly) markup.push({ tagName: "polygon", selector: "body" });
        else if (isEllipse) markup.push({ tagName: "ellipse", selector: "body" });
        else markup.push({ tagName: "rect", selector: "body" });
        if (isTile) markup.push({ tagName: "image", selector: "icon" });
        markup.push({ tagName: "text", selector: "label" });
        markup.push({ tagName: "text", selector: "sub" });

        const bodyAttrs = {
            fill: sp.fill, stroke: sp.stroke, strokeWidth: isTile ? 1.2 : 1.6,
            class: "mf-body", cursor: "move"
        };
        if (sp.dashed) bodyAttrs.strokeDasharray = "6 3";
        let attrs;
        if (isPoly) {
            bodyAttrs.points = polygonPoints(shape, w, h);
        } else if (isEllipse) {
            bodyAttrs.refCx = "50%"; bodyAttrs.refCy = "50%";
            bodyAttrs.refRx = "50%"; bodyAttrs.refRy = "50%";
        } else {
            bodyAttrs.refWidth = "100%"; bodyAttrs.refHeight = "100%";
            bodyAttrs.rx = sp.rx; bodyAttrs.ry = sp.rx;
        }
        const labelAttrs = {
            text: text, fill: "#E2E8F0", fontSize: 13,
            refX: "50%", refY: isTile ? "64%" : "50%",
            textAnchor: "middle", textVerticalAnchor: "middle",
            textWrap: { width: -18, height: -12, ellipsis: true },
            fontFamily: "Microsoft YaHei"
        };
        const subAttrs = {
            text: subText || "", fill: "#94A3B8", fontSize: 10,
            refX: "50%", refY: isTile ? "82%" : "66%",
            textAnchor: "middle", textVerticalAnchor: "middle",
            textWrap: { width: -18, height: -8, ellipsis: true },
            fontFamily: "Consolas, Microsoft YaHei"
        };
        attrs = { body: bodyAttrs, label: labelAttrs, sub: subAttrs };
        if (isTile) {
            attrs.icon = {
                "xlink:href": iconUri(iconName, iconInk()),
                width: 34, height: 34, x: -17, y: 14, refX: "50%",
                pointerEvents: "none", preserveAspectRatio: "xMidYMid meet"
            };
        }

        const data = { kind: "flow", shape: shape, text: text };
        if (subText) data.sub = subText;
        if (isTile) data.archIcon = iconName;
        const node = g.addNode({
            shape: "rect",
            x: x, y: y, width: w, height: h,
            markup: markup,
            attrs: attrs,
            ports: {
                groups: PORT_GROUPS,
                items: [
                    { id: "p-top", group: "top" },
                    { id: "p-right", group: "right" },
                    { id: "p-bottom", group: "bottom" },
                    { id: "p-left", group: "left" }
                ]
            },
            data: data,
            zIndex: 100
        });
        return node;
    }

    window.MF_MAKE_FLOW_NODE = makeFlowNode;

    function viewportCenter() {
        const g = graph();
        try {
            const area = g.getGraphArea ? g.getGraphArea() : null;   // 可视区域（本地坐标）
            if (area) return { x: area.x + area.width / 2 - 80, y: area.y + area.height / 2 - 28 };
        } catch (e) { /* ignoring */ }
        return { x: 320, y: 260 };
    }

    window.MF_ADD_FLOW_NODE = function (shape) {
        window.MF_PUSH_UNDO();
        const c = viewportCenter();
        const node = makeFlowNode(shape, (SHAPES[shape] || SHAPES.process).text, c.x, c.y);
        window.MF_SELECT_ONLY(node);
        window.MF_REFRESH_COUNTS();
        window.MF_SCHEDULE_SAVE();
        window.MF_STATUS("已添加「" + shape + "」节点，从节点边缘小圆点拖出即可连线");
    };

    window.MF_SET_FLOW_TEXT = function (node, text) {
        const d = node.getData() || {};
        node.setData(Object.assign({}, d, { text: text }));
        node.attr("label/text", text);
        // 换行/变长文字按内容增高，避免 textWrap 竖向裁字
        if (window.MF_FIT_FLOW_TEXT) window.MF_FIT_FLOW_TEXT([node], true);
        window.MF_SCHEDULE_SAVE();
    };

    // 旧节点没有 sub 选择器时补一个 text 节点，再写副标题（架构图的 title + sub 卡片）
    function ensureSubMarkup(node) {
        try {
            const mk = node.getMarkup ? node.getMarkup() : null;
            if (mk && !mk.some(m => m && m.selector === "sub")) {
                node.setMarkup(mk.concat([{ tagName: "text", selector: "sub" }]));
            }
        } catch (err) { /* ignoring */ }
    }

    window.MF_SET_FLOW_SUB = function (node, sub, quiet) {
        if (!node || !node.getData) return;
        const d = node.getData() || {};
        if (d.kind !== "flow") return;
        const text = String(sub == null ? "" : sub);
        ensureSubMarkup(node);
        node.setData(Object.assign({}, d, { sub: text }));
        node.attr("sub/text", text);
        if (d.shape !== "tile") {
            node.attr("label/refY", text ? "42%" : "50%");
            node.attr("sub/refY", "66%");
        }
        if (!quiet) {
            if (window.MF_FIT_FLOW_TEXT) window.MF_FIT_FLOW_TEXT([node], true);
            window.MF_SCHEDULE_SAVE();
        }
    };

    window.MF_SET_FLOW_ICON = function (node, name, quiet) {
        if (!node || !node.getData) return;
        const d = node.getData() || {};
        if (d.shape !== "tile") return;
        const names = window.MF_ARCH_ICON_NAMES || ["server", "browser", "internet", "user", "device"];
        const icon = names.indexOf(name) >= 0 ? name : "server";
        node.setData(Object.assign({}, d, { archIcon: icon }));
        node.attr({ icon: { "xlink:href": iconUri(icon, iconInk()) } });
        if (!quiet) window.MF_SCHEDULE_SAVE();
    };

    // ══════════════ 文字适配（只增高，不改宽度/坐标） ══════════════
    function shapeTextWidth(node, w) {
        const shape = (node.getData() || {}).shape;
        if (shape === "decision") return Math.max(60, w * 0.58);
        if (shape === "circle") return Math.max(40, w * 0.72);
        if (shape === "data") return Math.max(60, w - 34);
        return Math.max(60, w - 20);
    }

    function wrapByChar(text, maxW, font) {
        const out = [];
        String(text == null ? "" : text).split("\n").forEach(par => {
            let line = "", width = 0;
            for (const ch of par) {
                const cw = (window.MF_MEASURE_TEXT(ch, font) || {}).width || 0;
                if (line && width + cw > maxW) { out.push(line); line = ch; width = cw; }
                else { line += ch; width += cw; }
            }
            out.push(line);
        });
        return out;
    }

    window.MF_FIT_FLOW_TEXT = function (nodes, quiet) {
        const list = nodes && nodes.length ? nodes
            : graph().getNodes().filter(n => (n.getData() || {}).kind === "flow");
        let changed = 0;
        list.forEach(n => {
            const d = n.getData() || {};
            if (d.kind !== "flow" || !d.text) return;
            if (d.shape === "tile") return;   // 图标瓦片保持固定比例
            const s = n.getSize();
            const la = n.attr("label") || {};
            const fs = la.fontSize || 13;
            const lh = la.lineHeight || Math.round(fs * 1.4);
            const font = fs + 'px "' + (la.fontFamily || "Microsoft YaHei") + '"';
            const lines = wrapByChar(d.text, shapeTextWidth(n, s.width), font);
            const needH = Math.max(26, lines.length * lh + (d.sub ? 16 : 0) + 14);
            if (needH > s.height + 1) {
                n.resize(s.width, needH);
                changed++;
            }
        });
        if (changed) window.MF_SCHEDULE_SAVE();
        if (!quiet) {
            window.MF_STATUS(changed ? "已按文字适配 " + changed + " 个节点的高度" : "文字都在节点内，无需适配");
        }
        return changed;
    };

    // ══════════════ 层级（分组框压底 / 元素置顶） ══════════════
    window.MF_FLOW_ZORDER = function (kind) {
        const sel = (window.MF_SELECTED_NODES ? window.MF_SELECTED_NODES() : [])
            .filter(n => (n.getData() || {}).kind === "flow");
        if (!sel.length) { window.MF_STATUS("请先选中流程图节点"); return; }
        window.MF_PUSH_UNDO();
        sel.forEach(n => {
            if (kind === "front" && typeof n.toFront === "function") n.toFront();
            else if (kind === "back" && typeof n.toBack === "function") n.toBack();
        });
        window.MF_SCHEDULE_SAVE();
        window.MF_STATUS(kind === "front" ? "已置于顶层" : "已置于底层");
    };

    // ══════════════ dagre 自动布局 ══════════════
    window.MF_LAYOUT_FLOW = function (fitView) {
        const g = graph();
        // 主动自动布局 = 版面交回 dagre；之后打开按保存的坐标即可，无需再排。
        doc().flowManualLayout = false;
        const nodes = g.getNodes().filter(n => (n.getData() || {}).kind === "flow");
        const edges = g.getEdges().filter(e => (e.getData() || {}).kind === "flow-edge");
        if (!nodes.length) return;
        if (typeof dagre === "undefined" || !dagre.graphlib) {
            window.MF_STATUS("dagre 未加载，无法自动布局");
            return;
        }
        const rankdir = (document.getElementById("flow-rankdir") || {}).value || "TB";
        const dg = new dagre.graphlib.Graph();
        dg.setGraph({ rankdir: rankdir, nodesep: 48, ranksep: 70, marginx: 40, marginy: 40 });
        dg.setDefaultEdgeLabel(() => ({}));
        nodes.forEach(n => {
            const s = n.getSize();
            dg.setNode(n.id, { width: s.width, height: s.height });
        });
        edges.forEach(e => {
            const s = e.getSourceCellId(), t = e.getTargetCellId();
            if (s && t && dg.hasNode(s) && dg.hasNode(t)) dg.setEdge(s, t);
        });
        try {
            dagre.layout(dg);
        } catch (err) {
            window.MF_STATUS("布局失败：" + err.message);
            return;
        }
        nodes.forEach(n => {
            const pos = dg.node(n.id);
            if (pos && typeof pos.x === "number") {
                n.setPosition(pos.x - pos.width / 2, pos.y - pos.height / 2);
            }
        });
        window.MF_BIND_FLOW_EDGES();      // 版面整体挪了，端点归属要重算
        if (fitView) setTimeout(() => { try { g.zoomToFit({ padding: 60, maxScale: 1.2 }); } catch (e) { /* ignoring */ } }, 50);
        window.MF_STATUS("已自动布局（" + (rankdir === "TB" ? "自上而下" : "自左向右") + "）");
    };

    // ══════════════ 拖动：分组框带子节点 / 绝对坐标连线跟随 / 网格吸附 ══════════════
    // 系统构成图是「无文字大框 + 框内子块 + 绝对坐标连线」的版面：
    // X6 的坐标端点不会跟着节点走，分组框也不会带子节点，必须在这里补齐。
    let flowDrag = null;

    function isFlowContainer(node) {
        const d = node.getData() || {};
        if (d.kind !== "flow") return false;
        if (d.container === true) return true;
        if (d.text) return false;
        const s = node.getSize();
        return s.width >= 280 && s.height >= 140;
    }

    // ══════════════ 绝对连线端点绑定 ══════════════
    // 技能产出的 flow 边只有坐标（source/target 没有 cell），画布无从得知它连在哪个框上。
    // 旧实现按下瞬间用「端点是否落在被拖框 ±2px」猜归属：线头留白就脱手、别人家的线头
    // 压在框上就误跟、只是穿过该框的线段干脆不动 —— 拖动后连线必乱。
    // 改为按下前把每个端点反查成 {节点 id, 贴在哪条边, 该边上的比例}，拖动时按绑定重算锚点。
    // ★ 绑定只活在运行时：不写进 edge.data、不进 .mindflow.json ——
    //   技能产物的 schema 与「重开零漂移」校验因此完全不受影响。
    const BIND_TOL = 8;
    const bindMap = new Map();          // edgeId -> { s: bind|null, t: bind|null }
    let binding = false;                // 抑制重绑的闸门（见 MF_BIND_FLOW_EDGES）

    function rectOf(n) {
        const p = n.getPosition(), s = n.getSize();
        return { x: p.x, y: p.y, w: s.width, h: s.height };
    }

    function anchorOf(r, side, frac) {
        const f = Math.max(0, Math.min(1, frac));
        if (side === "t") return { x: r.x + r.w * f, y: r.y };
        if (side === "b") return { x: r.x + r.w * f, y: r.y + r.h };
        if (side === "l") return { x: r.x, y: r.y + r.h * f };
        return { x: r.x + r.w, y: r.y + r.h * f };
    }

    // 点贴在哪条边上：四条边各取垂距，落在该边跨度内（含容差）且垂距最小的一条
    function sideOf(r, p) {
        const yIn = p.y >= r.y - BIND_TOL && p.y <= r.y + r.h + BIND_TOL;
        const xIn = p.x >= r.x - BIND_TOL && p.x <= r.x + r.w + BIND_TOL;
        const cands = [
            { side: "l", d: Math.abs(p.x - r.x), frac: (p.y - r.y) / r.h, ok: yIn },
            { side: "r", d: Math.abs(p.x - (r.x + r.w)), frac: (p.y - r.y) / r.h, ok: yIn },
            { side: "t", d: Math.abs(p.y - r.y), frac: (p.x - r.x) / r.w, ok: xIn },
            { side: "b", d: Math.abs(p.y - (r.y + r.h)), frac: (p.x - r.x) / r.w, ok: xIn }
        ].filter(c => c.ok && c.d <= BIND_TOL && isFinite(c.frac));
        if (!cands.length) return null;
        cands.sort((a, b) => a.d - b.d);
        return { side: cands[0].side, frac: cands[0].frac };
    }

    // 端点归属：取垂距最近的 flow 节点（点落在框内时距离 0，也算连在它上）
    function bindEndpoint(p) {
        if (!p || typeof p.x !== "number" || typeof p.y !== "number") return null;
        let bestId = null, bestR = null, bestD = Infinity;
        graph().getNodes().forEach(n => {
            if ((n.getData() || {}).kind !== "flow") return;
            const r = rectOf(n);
            const dx = Math.max(r.x - p.x, 0, p.x - (r.x + r.w));
            const dy = Math.max(r.y - p.y, 0, p.y - (r.y + r.h));
            const d = Math.hypot(dx, dy);
            if (d < bestD) { bestD = d; bestId = n.id; bestR = r; }
        });
        if (!bestId || bestD > BIND_TOL) return null;
        const s = sideOf(bestR, p);
        return s ? { id: bestId, side: s.side, frac: s.frac } : null;
    }

    window.MF_BIND_FLOW_EDGES = function () {
        if (binding) return;
        binding = true;
        try {
            bindMap.clear();
            if (doc().mode !== "flow") return;
            graph().getEdges().forEach(e => {
                if ((e.getData() || {}).kind !== "flow-edge") return;
                const b = { s: bindEndpoint(e.getSource()), t: bindEndpoint(e.getTarget()) };
                if (b.s || b.t) bindMap.set(e.id, b);
            });
        } finally { binding = false; }
    };

    function bindOneEdge(e) {
        if (binding) return;
        if (doc().mode !== "flow" || (e.getData() || {}).kind !== "flow-edge") return;
        const b = { s: bindEndpoint(e.getSource()), t: bindEndpoint(e.getTarget()) };
        if (b.s || b.t) bindMap.set(e.id, b); else bindMap.delete(e.id);
    }

    function nodeById(id) {
        const n = graph().getCellById(id);
        return n && n.isNode && n.isNode() ? n : null;
    }

    // 绑定覆盖率（状态栏 / 自检探针读它：绝对边里有多少认出了归属）
    window.MF_FLOW_BIND_STATS = function () {
        const total = graph().getEdges().filter(e => (e.getData() || {}).kind === "flow-edge").length;
        return { bound: bindMap.size, total: total };
    };

    // 把 [端点 …顶点… 端点] 整条链重新正交化：每一跳若为斜线就补一个直角拐点。
    // 走向与 flowElbow 一致 —— 首跳按位移主轴定先横先竖，其后按上一段方向交替。
    function orthogonalize(s, verts, t) {
        const must = [{ x: s.x, y: s.y }].concat(verts).concat([{ x: t.x, y: t.y }]);
        const pts = [{ x: must[0].x, y: must[0].y }];
        let horiz = null;
        for (let i = 1; i < must.length; i++) {
            const a = pts[pts.length - 1], b = { x: must[i].x, y: must[i].y };
            if (Math.abs(a.x - b.x) > 0.5 && Math.abs(a.y - b.y) > 0.5) {
                pts.push(horiz === null
                    ? (Math.abs(b.y - a.y) >= Math.abs(b.x - a.x) ? { x: a.x, y: b.y } : { x: b.x, y: a.y })
                    : (horiz ? { x: b.x, y: a.y } : { x: a.x, y: b.y }));
            }
            pts.push(b);
            horiz = Math.abs(pts[pts.length - 2].x - b.x) > 0.5;
        }
        return dedupePoints(pts.slice(1, -1));
    }

    // 活动 = 底框 + 编号条 + 标题，三个独立 cell 叠在一起；拖其中任意一块都要整体走。
    function flowGroupOf(node) {
        const g = graph();
        let rootId = null, m;
        if ((m = /^(.*)_(t|num)$/.exec(node.id))) rootId = m[1];
        else if ((m = /^(tag|rv)_(.+)$/.exec(node.id))) rootId = m[2];
        if (!rootId) return [node];
        const root = g.getCellById(rootId);
        if (!root || (root.getData() || {}).kind !== "flow") return [node];
        const out = [];
        [rootId, rootId + "_num", rootId + "_t", "tag_" + rootId, "rv_" + rootId].forEach(id => {
            const n = g.getCellById(id);
            if (n && n.isNode && n.isNode()) out.push(n);
        });
        return out.length ? out : [node];
    }

    function captureFlowDrag(node) {
        const g = graph();
        const start = node.getPosition();
        const size = node.getSize();
        const group = flowGroupOf(node);
        let box = { x: start.x, y: start.y, w: size.width, h: size.height };
        group.forEach(n => {
            if (n.id === node.id) return;
            const p = n.getPosition(), s = n.getSize();
            const x0 = Math.min(box.x, p.x), y0 = Math.min(box.y, p.y);
            box = {
                x: x0, y: y0,
                w: Math.max(box.x + box.w, p.x + s.width) - x0,
                h: Math.max(box.y + box.h, p.y + s.height) - y0
            };
        });
        const inner = [];
        if (isFlowContainer(node)) {
            g.getNodes().forEach(n => {
                if (n.id === node.id || (n.getData() || {}).kind !== "flow") return;
                const p = n.getPosition(), s = n.getSize();
                if (p.x >= box.x - 1 && p.y >= box.y - 1 &&
                    p.x + s.width <= box.x + box.w + 1 && p.y + s.height <= box.y + box.h + 1) {
                    inner.push(n);
                }
            });
        }
        group.forEach(n => {
            if (n.id !== node.id && !inner.some(x => x.id === n.id)) inner.push(n);
        });
        // 拖动集合：被拖框本身 + 同组（编号条/标题/阶段门/评审）+ 容器内的框
        const movedIds = new Set([node.id]);
        inner.forEach(n => movedIds.add(n.id));
        group.forEach(n => movedIds.add(n.id));
        const edges = [];
        g.getEdges().forEach(e => {
            if ((e.getData() || {}).kind !== "flow-edge") return;
            const b = bindMap.get(e.id);
            const sHit = b && b.s && movedIds.has(b.s.id);
            const tHit = b && b.t && movedIds.has(b.t.id);
            if (!sHit && !tHit) return;      // 两端都不属于拖动集合：线不动（旧写法会误跟）
            const src = e.getSource(), tgt = e.getTarget();
            edges.push({
                edge: e, b: b,
                src: { x: src.x, y: src.y },
                tgt: { x: tgt.x, y: tgt.y },
                verts: (e.getVertices() || []).map(v => ({ x: v.x, y: v.y }))
            });
        });
        return {
            node: node,
            start: start,
            inner: inner,
            movedIds: movedIds,
            positions: new Map(inner.map(n => [n.id, n.getPosition()])),
            edges: edges,
            snapshot: window.MF_SNAPSHOT_NOW ? window.MF_SNAPSHOT_NOW() : null
        };
    }

    // 拖动后重画连线：绑定到拖动集合的那一端，锚点按「同一条边的同一比例」重算到新框边；
    // 另一端保持原样（不回坐，免得替用户挪线头）。顶点按「离哪端近归哪端」整段跟着平移，
    // 最后把整条链重新正交化 —— 拖完依然横平竖直，不会出斜段，也不会只补一个拐角。
    function reflowFlowEdge(rec, dx, dy, movedIds) {
        const sBind = rec.b.s, tBind = rec.b.t;
        const sMoved = !!(sBind && movedIds.has(sBind.id));
        const tMoved = !!(tBind && movedIds.has(tBind.id));
        let s = { x: rec.src.x, y: rec.src.y };
        let t = { x: rec.tgt.x, y: rec.tgt.y };
        if (sMoved) {
            const n = nodeById(sBind.id);
            if (n) s = anchorOf(rectOf(n), sBind.side, sBind.frac);
        }
        if (tMoved) {
            const n = nodeById(tBind.id);
            if (n) t = anchorOf(rectOf(n), tBind.side, tBind.frac);
        }
        const half = Math.ceil(rec.verts.length / 2);
        const verts = rec.verts.map((v, i) => (i < half ? sMoved : tMoved)
            ? { x: v.x + dx, y: v.y + dy }
            : { x: v.x, y: v.y });
        rec.edge.setSource(s);
        rec.edge.setTarget(t);
        rec.edge.setVertices(orthogonalize(s, verts, t));
    }

    graph().on("node:mousedown", ({ node }) => {
        if (doc().mode !== "flow") return;
        if (!node || (node.getData() || {}).kind !== "flow") return;
        flowDrag = captureFlowDrag(node);
    });

    graph().on("node:moving", ({ node }) => {
        if (doc().mode !== "flow" || !flowDrag || flowDrag.node.id !== node.id) return;
        // ★ x/y 是「已按画布网格取整的指针坐标」，不是节点位置 —— 取节点实际位置再吸附
        const p = node.getPosition();
        let nx = p.x, ny = p.y;
        if (doc().flowSnap) {
            const gs = graph().getGridSize() || 10;
            nx = Math.round(nx / gs) * gs;
            ny = Math.round(ny / gs) * gs;
            if (p.x !== nx || p.y !== ny) node.setPosition(nx, ny);
        }
        const dx = nx - flowDrag.start.x, dy = ny - flowDrag.start.y;
        if (!dx && !dy) return;
        flowDrag.inner.forEach(n => {
            const p0 = flowDrag.positions.get(n.id);
            n.setPosition(p0.x + dx, p0.y + dy);
        });
        flowDrag.edges.forEach(rec => reflowFlowEdge(rec, dx, dy, flowDrag.movedIds));
    });

    graph().on("node:moved", ({ node }) => {
        if (doc().mode !== "flow" || !flowDrag || flowDrag.node.id !== node.id) return;
        // 拖拽前快照入栈 —— 撤销回到拖拽前，而不是回到拖拽中的某一帧
        if (flowDrag.snapshot) window.MF_PUSH_UNDO_SNAPSHOT(flowDrag.snapshot);
        flowDrag = null;
        window.MF_BIND_FLOW_EDGES();      // 让绑定跟着新几何走，下一次拖动才认得准
        window.MF_SCHEDULE_SAVE();
        window.MF_REFRESH_COUNTS();
    });

    // ══════════════ 绑定的刷新时机 ══════════════
    // 手工拖端点 / 新建连线 / 删框都会改变归属；拖动过程中不重算（正被我们改写），
    // 松手后由 node:moved 统一重绑一次。整档恢复（含撤销、宿主下发）在
    // 1.core.js 的 restoreGraph 末尾调 MF_BIND_FLOW_EDGES。
    graph().on("edge:change:source", ({ edge }) => { if (!flowDrag) bindOneEdge(edge); });
    graph().on("edge:change:target", ({ edge }) => { if (!flowDrag) bindOneEdge(edge); });
    graph().on("edge:added", ({ edge }) => { if (!flowDrag) bindOneEdge(edge); });
    graph().on("node:removed", () => { setTimeout(window.MF_BIND_FLOW_EDGES, 0); });

    function setFlowSnap(on, persist) {
        const next = !!on;
        if (persist && doc().flowSnap !== next) window.MF_PUSH_UNDO();
        doc().flowSnap = next;
        const b = document.getElementById("btn-flow-snap");
        if (b) b.classList.toggle("active", next);
        if (persist) {
            window.MF_SCHEDULE_SAVE();
            window.MF_STATUS(next ? "已开启拖动吸附（画布网格）" : "已关闭拖动吸附");
        }
    }

    // ══════════════ 工具箱事件 ══════════════
    document.querySelectorAll(".shape-btn").forEach(btn => {
        btn.addEventListener("click", () => {
            window.MF_ADD_FLOW_NODE(btn.getAttribute("data-shape"));
        });
    });

    const flowEdgeSel = document.getElementById("flow-edge-style");
    if (flowEdgeSel) {
        flowEdgeSel.addEventListener("change", () => {
            window.MF_APPLY_FLOW_EDGE_STYLE(flowEdgeSel.value, true);
            window.MF_STATUS("连线样式：" + flowEdgeSel.options[flowEdgeSel.selectedIndex].text);
        });
    }
    const flowSnapBtn = document.getElementById("btn-flow-snap");
    if (flowSnapBtn) flowSnapBtn.addEventListener("click", () => setFlowSnap(!doc().flowSnap, true));
    const flowFitBtn = document.getElementById("btn-flow-fit");
    if (flowFitBtn) {
        flowFitBtn.addEventListener("click", () => {
            const sel = (window.MF_SELECTED_NODES ? window.MF_SELECTED_NODES() : [])
                .filter(n => (n.getData() || {}).kind === "flow");
            window.MF_FIT_FLOW_TEXT(sel);
        });
    }
    const flowFitAllBtn = document.getElementById("btn-flow-fit-all");
    if (flowFitAllBtn) flowFitAllBtn.addEventListener("click", () => window.MF_FIT_FLOW_TEXT());
    const flowBackBtn = document.getElementById("btn-flow-back");
    if (flowBackBtn) flowBackBtn.addEventListener("click", () => window.MF_FLOW_ZORDER("back"));
    const flowFrontBtn = document.getElementById("btn-flow-front");
    if (flowFrontBtn) flowFrontBtn.addEventListener("click", () => window.MF_FLOW_ZORDER("front"));
    // 端点归属纯靠坐标判定，版面被大幅挪动后可能猜错 —— 给用户一个手动重算的出口。
    // 只重算「哪条线连着哪个框」，不改任何线形，所以不进撤销栈、不落盘。
    const flowRebindBtn = document.getElementById("btn-flow-rebind");
    if (flowRebindBtn) flowRebindBtn.addEventListener("click", () => {
        window.MF_BIND_FLOW_EDGES();
        const st = window.MF_FLOW_BIND_STATS();
        window.MF_STATUS("已重绑连线：" + st.bound + "/" + st.total + " 条认到了图形上");
    });

    // ══════════════ 对外：按 spec 重建（AI 生成入口用） ══════════════
    // spec = { nodes: [{id, shape, text}], edges: [{from, to, label}] }
    window.MF_BUILD_FLOW_SPEC = function (title, spec) {
        const g = graph();
        {
            const toRemove = [
                ...g.getNodes().filter(n => (n.getData() || {}).kind === "flow"),
                ...g.getEdges().filter(e => (e.getData() || {}).kind === "flow-edge")
            ];
            toRemove.forEach(c => g.removeCell(c));
            doc().title = title || "流程图";
            const created = {};
            (spec.nodes || []).forEach(nd => {
                const shape = SHAPES[nd.shape] ? nd.shape : "process";
                const fixed = Object.assign({}, nd.size || {});
                if (nd.sub) fixed.sub = nd.sub;
                if (nd.icon) fixed.icon = nd.icon;
                const node = makeFlowNode(shape, nd.text || "", 0, 0, fixed);
                if (nd.kind && window.MF_ARCH_APPLY_KIND_TO_NODE) {
                    window.MF_ARCH_APPLY_KIND_TO_NODE(node, nd.kind, true);
                }
                if (nd.sub && window.MF_SET_FLOW_SUB) window.MF_SET_FLOW_SUB(node, nd.sub, true);
                if (nd.icon && window.MF_SET_FLOW_ICON) window.MF_SET_FLOW_ICON(node, nd.icon, true);
                created[nd.id] = node;
            });
            (spec.edges || []).forEach(ed => {
                const s = created[ed.from], t = created[ed.to];
                if (!s || !t) return;
                const edge = g.addEdge({
                    shape: "edge",
                    source: { cell: s.id, port: "p-bottom" },
                    target: { cell: t.id, port: "p-top" },
                    connector: { name: window.MF_FLOW_CONNECTOR_NAME ? window.MF_FLOW_CONNECTOR_NAME() : "smooth" },
                    attrs: { line: { stroke: "#64748B", strokeWidth: 1.6, targetMarker: { name: "block", size: 8 } } },
                    data: { kind: "flow-edge" },
                    zIndex: 10
                });
                if (ed.label) {
                    edge.setLabels([{ attrs: { text: { text: ed.label, fill: "#CBD5E1", fontSize: 12 }, rect: { fill: "#0A0E1A", stroke: "#334155", rx: 3 } } }]);
                }
                if (ed.flow && window.MF_ARCH_APPLY_FLOW_TO_EDGE) {
                    window.MF_ARCH_APPLY_FLOW_TO_EDGE(edge, ed.flow, true);
                }
            });
        }
        window.MF_LAYOUT_FLOW(true);
        window.MF_REFRESH_COUNTS();
        const n = (spec.nodes || []).length;
        window.MF_STATUS("已生成流程图：" + n + " 节点 / " + (spec.edges || []).length + " 条连线");
    };

    window.MF_SYNC_FLOW_UI();
})();
