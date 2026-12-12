// MindFlow - Extra: 概要 / 关联线 / 基础样式面板 / 备注·代码悬浮提示
// 依赖 1.core（graph/doc）与 2.mindmap（树查询/可见性）。
(function () {
    "use strict";

    function doc() { return window.MF_DOC; }
    function graph() { return window.graph; }
    function nodeById(id) { return graph().getCellById(id); }
    function $id(i) { return document.getElementById(i); }

    // ══════════════ 概要（mind-summary）：括号 + 文字，包裹同级主题 ══════════════
    function summaryNodes() {
        return graph().getNodes().filter(n => (n.getData() || {}).kind === "mind-summary");
    }

    // 概要创建的唯一出处（快捷键 / 属性面板 / Markdown 导入共用）。
    //   ids  = 被包裹的主题 id 数组；text = 概要文字（默认「概要」）；返回概要 cell（失败 null）。
    //   ★ 不推撤销 —— 由调用方在**改动前**存快照。
    window.MF_ADD_SUMMARY_FOR = function (ids, text) {
        const g = graph();
        const cells = (ids || []).map(id => g.getCellById(id))
            .filter(n => n && (n.getData() || {}).kind === "mind");
        if (!cells.length) { window.MF_STATUS("概要：没有可包裹的主题"); return null; }
        const pid = (cells[0].getData() || {}).parentId || null;
        if (!cells.every(n => ((n.getData() || {}).parentId || null) === pid)) {
            window.MF_STATUS("概要只能包裹同一父主题下的同级主题");
            return null;
        }
        const node = g.addNode({
            shape: "rect",
            width: 110, height: 60, x: 0, y: 0,
            markup: [
                { tagName: "path", selector: "bracket" },
                { tagName: "rect", selector: "sumbg" },
                { tagName: "text", selector: "text" }
            ],
            attrs: {
                bracket: { d: "", stroke: (doc().baseStyle || {}).summaryColor || "#F59E0B",
                    strokeWidth: (doc().baseStyle || {}).summaryWidth || 2, fill: "none" },
                sumbg: { x: 0, y: 0, width: 10, height: 10, rx: 6, ry: 6,
                    fill: (doc().baseStyle || {}).summaryColor || "#F59E0B", stroke: "none" },
                text: { x: 0, refY: "50%", text: text || "概要", fontSize: 12.5, fontWeight: 600,
                    fill: "#FFFFFF", textAnchor: "middle", textVerticalAnchor: "middle" }
            },
            data: { kind: "mind-summary", wrapIds: cells.map(n => n.id), text: text || "概要" },
            zIndex: 150
        });
        updateSummaries();
        window.MF_SCHEDULE_SAVE();
        return node;
    };

    window.MF_ADD_SUMMARY = function () {
        const sel = window.MF_SELECTED_NODES().filter(n => (n.getData() || {}).kind === "mind");
        if (sel.length < 2) { window.MF_STATUS("请按住 Ctrl 先选中两个及以上主题"); return; }
        window.MF_PUSH_UNDO();
        const node = window.MF_ADD_SUMMARY_FOR(sel.map(n => n.id), "概要");
        if (!node) return;
        window.MF_SELECT_ONLY(node);
        window.MF_STATUS("已添加概要（双击可直接改文字）");
    };

    // ══════════════ 概要几何（括号 + 文字块） ══════════════
    // 结构：[尖括号(朝外)] + [圆角文字块]，文字块贴在被包裹主题的外侧。
    // 左半边（wrap 主题在根左侧）整体镜像：括号尖朝左，文字块移到节点内右侧。
    const SUM = { BKT_W: 28, GAP: 6, BOX_H: 26, PAD_X: 12, MIN_BOX_W: 52 };
    function summaryTextW(text) {
        const w = window.MF_MEASURE_TEXT(text || "概要", '600 12.5px "Microsoft YaHei"').width;
        return Math.max(SUM.MIN_BOX_W, w + SUM.PAD_X * 2);
    }
    function summaryGeometry(node, sideLeft) {
        const d = node.getData() || {};
        const boxW = summaryTextW(d.text || "概要");
        const W = SUM.BKT_W + SUM.GAP + boxW;
        // ★ 括号占位恒为「一侧的 34 宽」：右侧概要占局部 [0, 34]，左侧概要镜像后占 [W-34, W]。
        //   所以文字块永远落在**远离被包裹主题**的那一侧 —— 右侧概要文字靠右、左侧概要文字靠左。
        //   （早先两侧都写死 34，左侧概要的文字块直接压在镜像后的括号上。）
        const boxX = sideLeft ? 0 : (SUM.BKT_W + SUM.GAP);
        return { W: W, boxW: boxW, boxX: boxX, boxMidX: boxX + boxW / 2, left: !!sideLeft };
    }
    window.MF_SUMMARY_GEOMETRY = summaryGeometry;
    window.MF_SUMMARY_TEXT_W = summaryTextW;

    const SUM_MARKUP = [
        { tagName: "path", selector: "bracket" },
        { tagName: "rect", selector: "sumbg" },
        { tagName: "text", selector: "text" }
    ];
    // 旧存档的概要只有 bracket + text 两个选择器 —— 补上文字块 rect，否则文字会按新坐标漂到框外
    function ensureSummaryMarkup(s) {
        const mk = s.getMarkup ? s.getMarkup() : (s.store && s.store.get("markup")) || [];
        if ((mk || []).some(m => m && m.selector === "sumbg")) return;
        try { s.setMarkup(SUM_MARKUP.map(m => Object.assign({}, m))); } catch (err) { /* ignoring */ }
    }

    function updateSummaries() {
        const base = doc().baseStyle || {};
        summaryNodes().forEach(s => {
            const d = s.getData() || {};
            ensureSummaryMarkup(s);
            // ★ 跨模式：概要属于思维导图，流程模式下必须保持隐藏（否则"跑到流程图里"）。
            //   这里不能无条件点亮 —— 详见 1.core.js MF_APPLY_MODE_VISIBILITY 的注释。
            const modeHidden = !!s.__mfModeHidden || (window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(s));
            if (modeHidden) {
                const mv = graph().findViewByCell(s);
                if (mv && mv.container) mv.container.style.display = "none";
                try { s.setVisible(false); } catch (err) { /* ignoring */ }
                return;
            }
            const wrapped = (d.wrapIds || []).map(id => nodeById(id))
                .filter(n => n && n.getData && (n.getData() || {}).kind === "mind" &&
                    !(n.getData() || {}).foldedHidden && !window.MF_IS_NODE_HIDDEN(n));
            const v = graph().findViewByCell(s);
            if (!wrapped.length) {
                if (v && v.container) v.container.style.display = "none";
                try { s.setVisible(false); } catch (err) { /* ignoring */ }
                return;
            }
            let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
            wrapped.forEach(n => {
                const p = n.getPosition(), z = n.getSize();
                minX = Math.min(minX, p.x); minY = Math.min(minY, p.y);
                maxX = Math.max(maxX, p.x + z.width); maxY = Math.max(maxY, p.y + z.height);
            });
            const first = wrapped[0].getData() || {};
            const left = first.side === "L" && doc().mindLayout !== "org";
            const geo = summaryGeometry(s, left);
            const H = Math.max(Math.max(24, maxY - minY), SUM.BOX_H + 8);
            s.resize(geo.W, H);
            const gx = left ? minX - geo.W + 6 : maxX + 6;
            s.setPosition(gx, minY);
            const col = base.summaryColor || "#F59E0B";
            const bw = base.summaryWidth || 2;
            // 括号：上/下横线 + 侧边弧线 + 中点尖（尖朝被包裹主题的反方向）
            const pathD = "M 4 4 L 12 4 Q 20 4 20 14 L 20 " + (H / 2 - 10).toFixed(1) +
                " Q 20 " + (H / 2).toFixed(1) + " 28 " + (H / 2).toFixed(1) +
                " Q 20 " + (H / 2).toFixed(1) + " 20 " + (H / 2 + 10).toFixed(1) +
                " L 20 " + (H - 14) + " Q 20 " + (H - 4) + " 12 " + (H - 4) + " L 4 " + (H - 4);
            s.attr("bracket/d", pathD);
            s.attr("bracket/stroke", col);
            s.attr("bracket/strokeWidth", bw);
            // 左侧时括号整体镜像（尖朝左、贴到节点右半），文字块的 x 由 geo.boxX 承担（此时为 0）
            s.attr("bracket/transform", left ? "translate(" + geo.W + ",0) scale(-1,1)" : null);
            // 文字块（圆角实心块 + 白字）—— 让它看起来就是一个"主题"
            s.attr("sumbg/x", Math.round(geo.boxX));
            s.attr("sumbg/y", Math.round(H / 2 - SUM.BOX_H / 2));
            s.attr("sumbg/width", Math.round(geo.boxW));
            s.attr("sumbg/height", SUM.BOX_H);
            s.attr("sumbg/rx", 6);
            s.attr("sumbg/ry", 6);
            s.attr("sumbg/fill", col);
            s.attr("text/text", d.text || "概要");
            // ★★ 铁律（第 17 轮踩坑）：X6 的 refX / refY 不是「可选的补充定位」，而是
            //     transform: translate(refX×W, refY×H) —— 它与绝对 x / y **叠加**。
            //     概要文字创建时只写了 x，却留着 X6 给 <text> 的默认 refX = 0.5，
            //     于是实际落点 = x + W/2，整段文字被推到橙色块右边外面（"这是概要测试" 溢出）。
            //     与主题 label 统一：绝对 x / y 一律清空，水平/垂直都只给百分比。
            s.attr("text/x", null);
            s.attr("text/y", null);
            s.attr("text/refX", (geo.boxMidX / geo.W * 100).toFixed(4) + "%");
            s.attr("text/refY", "50%");
            s.attr("text/fill", "#FFFFFF");
            if (v && v.container) v.container.style.display = "";
            try { s.setVisible(true); } catch (err) { /* ignoring */ }
        });
    }

    // ══════════════ 双击概要 → 就地编辑文字 ══════════════
    // 概要现在长成"括号 + 圆角文字块"，双击即在该块上覆盖一个输入框（与主题一致的就地编辑体验），
    // 不再弹 window.prompt。
    const sumEditor = $id("sum-editor");
    let sumEditingId = null;
    function liveCell(id) { return graph().getCellById(id); }

    function closeSumEditor(commit) {
        if (!sumEditor || sumEditor.style.display === "none") return;
        const id = sumEditingId;
        sumEditingId = null;
        sumEditor.style.display = "none";
        const val = sumEditor.value;
        sumEditor.value = "";
        const node = id ? liveCell(id) : null;
        if (commit && node) {
            const old = (node.getData() || {}).text || "概要";
            const text = val.trim() || "概要";
            if (text !== old) {
                window.MF_PUSH_UNDO();
                node.setData(Object.assign({}, node.getData() || {}, { text: text }), { overwrite: true });
                window.MF_STATUS("概要文字：" + text);
            }
        }
        updateSummaries();
        window.MF_SCHEDULE_SAVE();
    }
    window.MF_CLOSE_SUMMARY_EDIT = closeSumEditor;
    window.MF_SUMMARY_IS_EDITING = function () { return !!sumEditingId; };

    window.MF_EDIT_SUMMARY = function (node) {
        if (!sumEditor || !node) return false;
        if (sumEditingId === node.id) return true;
        closeSumEditor(true);
        const view = graph().findViewByCell(node);
        if (!view || !view.container) return false;
        const d = node.getData() || {};
        const wrapped = (d.wrapIds || []).map(liveCell)
            .filter(n => n && n.getData && (n.getData() || {}).kind === "mind");
        const first = wrapped[0] ? (wrapped[0].getData() || {}) : {};
        const left = first.side === "L" && doc().mindLayout !== "org";
        const geo = summaryGeometry(node, left);
        const zoom = graph().zoom() || 1;
        const r = view.container.getBoundingClientRect();
        const wr = document.getElementById("canvas-wrap").getBoundingClientRect();
        const size = node.getSize();
        // ★ 与主题富文本编辑器（6.richtext.js MF_OPEN_RICH）同一套做法：直接量**渲染后的**矩形。
        //   概要 markup[1] 就是橙色圆角块（sumbg），拿它的 getBoundingClientRect 最精确 ——
        //   旧实现用「节点视图 bbox + boxX×zoom」推算，而节点 <g> 的 bbox 受括号 path 影响、
        //   与节点自身的逻辑框并不重合，实测编辑框整体右下偏约 5px（用户看到的"偏移"）。
        const sumbg = view.container.querySelector("rect");
        let bx, by, bw, bh;
        if (sumbg) {
            const br = sumbg.getBoundingClientRect();
            bx = Math.round(br.left - wr.left);
            by = Math.round(br.top - wr.top);
            bw = Math.max(20, Math.round(br.width));
            bh = Math.max(16, Math.round(br.height));
        } else {
            bx = Math.round(r.left - wr.left + geo.boxX * zoom);
            by = Math.round(r.top - wr.top + (size.height / 2 - SUM.BOX_H / 2) * zoom);
            bw = Math.max(52, Math.round(geo.boxW * zoom));
            bh = Math.round(SUM.BOX_H * zoom);
        }
        sumEditingId = node.id;
        sumEditor.style.display = "block";
        sumEditor.style.left = bx + "px";
        sumEditor.style.top = by + "px";
        sumEditor.style.width = bw + "px";
        sumEditor.style.height = bh + "px";
        // 字号 / 行高 / 圆角跟随缩放；行高 = 块高 → 文字垂直居中（与 SVG 里的 middle 对齐）
        sumEditor.style.fontSize = Math.round(12.5 * zoom) + "px";
        sumEditor.style.lineHeight = bh + "px";
        sumEditor.style.borderRadius = Math.round(6 * zoom) + "px";
        sumEditor.style.background = (doc().baseStyle || {}).summaryColor || "#F59E0B";
        sumEditor.value = d.text || "概要";
        sumEditor.focus();
        sumEditor.select();
        window.MF_STATUS("编辑概要文字（Enter 完成 · Esc 取消）");
        return true;
    };

    if (sumEditor) {
        sumEditor.addEventListener("keydown", (e) => {
            e.stopPropagation();
            if (e.key === "Enter") { e.preventDefault(); closeSumEditor(true); }
            if (e.key === "Escape") { e.preventDefault(); closeSumEditor(false); }
        });
        sumEditor.addEventListener("blur", () => closeSumEditor(true));
        sumEditor.addEventListener("mousedown", (e) => e.stopPropagation());
    }

    // 双击概要改文字
    graph().on("node:dblclick", ({ node }) => {
        if (doc().mode !== "mind") return;
        const d = node.getData() || {};
        if (d.kind !== "mind-summary") return;
        window.MF_EDIT_SUMMARY(node);
    });

    // ══════════════ 关联线（mind-link）：任意两主题间虚线 + 文字 ══════════════
    let linkFrom = null;
    function clearLinkSource() {
        if (!linkFrom) return;
        const v = graph().findViewByCell(linkFrom);
        if (v) v.container.classList.remove("mf-link-source");
        linkFrom = null;
    }
    window.MF_SET_LINK_MODE = function (on) {
        doc().linkMode = !!on;
        clearLinkSource();
        const btn = $id("btn-link-mode");
        if (btn) btn.classList.toggle("active", !!on);
        window.MF_STATUS(on ? "关联模式：点击起点主题，再点目标主题（Esc 取消）" : "已退出关联模式");
    };

    // 关联线创建的唯一出处（交互点击 / Markdown 导入共用）。
    //   ★ 不推撤销 —— 由调用方在**改动前**存快照（导入时整个文档只存一次）。
    window.MF_ADD_LINK_FOR = function (fromId, toId, label) {
        const g = graph();
        const a = g.getCellById(fromId), b = g.getCellById(toId);
        if (!a || !b || a.id === b.id) return null;
        if ((a.getData() || {}).kind !== "mind" || (b.getData() || {}).kind !== "mind") return null;
        const base = doc().baseStyle || {};
        const edge = g.addEdge({
            shape: "edge",
            // ★ 必须给 connectionPoint: boundary —— 否则端点落在节点"中心"，
            //   箭头会被主题盖住（看起来"关联线没有箭头"）。
            source: { cell: a.id, connectionPoint: { name: "boundary" } },
            target: { cell: b.id, connectionPoint: { name: "boundary" } },
            connector: { name: "smooth" },
            attrs: {
                line: {
                    stroke: base.linkColor || "#0EA5E9", strokeWidth: base.linkWidth || 2,
                    strokeDasharray: "6 4", targetMarker: { name: "block", size: 8 }
                }
            },
            data: { kind: "mind-link" },
            zIndex: 40
        });
        try {
            edge.setLabels([{ attrs: { text: { text: label || "关联", fill: "#CBD5E1", fontSize: 11 },
                rect: { fill: "#0A0E1A", stroke: "#334155", rx: 3 } } }]);
        } catch (err) { /* ignoring */ }
        if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
        return edge;
    };
    graph().on("node:click", ({ node }) => {
        if (doc().mode !== "mind" || !doc().linkMode) return;
        const d = node.getData() || {};
        if (d.kind !== "mind") return;
        if (!linkFrom) {
            linkFrom = node;
            const v = graph().findViewByCell(node);
            if (v) v.container.classList.add("mf-link-source");
            window.MF_STATUS("已选起点「" + (d.text || "") + "」，再点目标主题");
            return;
        }
        if (node.id === linkFrom.id) { clearLinkSource(); return; }
        window.MF_PUSH_UNDO();
        const edge = window.MF_ADD_LINK_FOR(linkFrom.id, node.id, null);
        clearLinkSource();
        window.MF_SET_LINK_MODE(false);
        if (!edge) return;
        window.MF_SCHEDULE_SAVE();
        window.MF_SELECT_ONLY(edge);
        window.MF_STATUS("已创建关联线（选中后拖两端圆点可调整连线，双击改文字，Delete 删除）");
    });
    // 双击关联线改文字；输入 - 删除
    graph().on("edge:dblclick", ({ edge }) => {
        if (doc().mode !== "mind") return;
        const d = edge.getData() || {};
        if (d.kind !== "mind-link") return;
        const cur = edge.getLabelAt(0) ? edge.getLabelAt(0).attrs.text.text : "";
        const text = window.prompt("关联线文字（输入 - 删除关联线）：", cur);
        if (text === null) return;
        window.MF_PUSH_UNDO();
        if (text.trim() === "-") {
            graph().removeCell(edge);
            window.MF_CLEAR_SELECTION();
        } else if (text.trim()) {
            edge.setLabels([{ attrs: { text: { text: text.trim(), fill: "#CBD5E1", fontSize: 11 },
                rect: { fill: "#0A0E1A", stroke: "#334155", rx: 3 } } }]);
        }
        window.MF_SCHEDULE_SAVE();
    });
    // 关联线可见性：仅当端点仍绑定在主题上、且该主题被折叠隐藏时才隐藏
    //（自由端点 —— 用户拖动调整过 —— 不参与隐藏判断）
    // ★ 跨模式：关联线属于思维导图，流程模式下恒隐藏（同概要，见 updateSummaries 注释）。
    function updateLinkVisibility() {
        const modeHiddenByMode = window.MF_DOC && window.MF_DOC.mode === "flow";
        graph().getEdges().forEach(e => {
            if ((e.getData() || {}).kind !== "mind-link") return;
            const sid = e.getSourceCellId ? e.getSourceCellId() : null;
            const tid = e.getTargetCellId ? e.getTargetCellId() : null;
            const s = sid ? nodeById(sid) : null;
            const t = tid ? nodeById(tid) : null;
            const hidden = modeHiddenByMode || !!e.__mfModeHidden ||
                (s && window.MF_IS_NODE_HIDDEN(s)) || (t && window.MF_IS_NODE_HIDDEN(t));
            const v = graph().findViewByCell(e);
            if (v && v.container) v.container.style.display = hidden ? "none" : "";
        });
    }

    // 旧存档的关联线端点没带 connectionPoint（端点落在节点中心 → 箭头被主题盖住）——
    // 打开文档后自动补成 boundary，只做一次（打 termFixed 标记）
    function ensureLinkTerminals() {
        graph().getEdges().forEach(e => {
            if ((e.getData() || {}).kind !== "mind-link") return;
            const d = e.getData() || {};
            if (d.termFixed) return;
            const s = Object.assign({}, e.getSource() || {});
            const t = Object.assign({}, e.getTarget() || {});
            let changed = false;
            if (s.cell && !s.connectionPoint) { s.connectionPoint = { name: "boundary" }; e.setSource(s); changed = true; }
            if (t.cell && !t.connectionPoint) { t.connectionPoint = { name: "boundary" }; e.setTarget(t); changed = true; }
            e.setData(Object.assign({}, d, { termFixed: true }));
            if (changed && window.MF_STATUS) { /* 静默自愈，不打扰用户 */ }
        });
    }

    // ══════════════ 关联线端点手柄：拖动调整连线 ══════════════
    // X6 的 edge view 里没有现成的端点手柄（本 min 包无 tools 插件），
    // 改为在画布上叠两个 DOM 圆点，位置由 SVG path 的首尾点算得；
    // 拖动时把端点写成"自由点坐标"，松手若落在主题上则重新吸附（boundary）。
    const handleLayer = $id("ml-handles");
    let handleEdgeId = null;
    let dragState = null;

    function selectedLinkEdge() {
        const cells = window.MF_SELECTED_CELLS ? window.MF_SELECTED_CELLS() : [];
        const edges = cells.filter(c => c.isEdge && c.isEdge() && (c.getData() || {}).kind === "mind-link");
        return edges.length === 1 ? edges[0] : null;
    }
    function endpointScreenPoints(edge) {
        const view = graph().findViewByCell(edge);
        if (!view || !view.container) return null;
        const path = view.container.querySelector("path");
        if (!path || typeof path.getTotalLength !== "function") return null;
        const total = path.getTotalLength();
        if (!total) return null;
        const ctm = path.getScreenCTM && path.getScreenCTM();
        if (!ctm) return null;
        const p0 = path.getPointAtLength(0).matrixTransform(ctm);
        const p1 = path.getPointAtLength(total).matrixTransform(ctm);
        return { s: { x: p0.x, y: p0.y }, t: { x: p1.x, y: p1.y } };
    }
    function refreshHandles() {
        if (!handleLayer) return;
        // 跨模式：关联线属于思维导图，流程图模式下不显示端点手柄
        if (doc().mode !== "mind") { handleLayer.style.display = "none"; handleEdgeId = null; return; }
        const edge = selectedLinkEdge();
        if (!edge) { handleLayer.style.display = "none"; handleEdgeId = null; return; }
        const pts = endpointScreenPoints(edge);
        const wrapEl = document.getElementById("canvas-wrap");
        if (!pts || !wrapEl) { handleLayer.style.display = "none"; return; }
        const wr = wrapEl.getBoundingClientRect();
        handleLayer.style.display = "block";
        handleEdgeId = edge.id;
        const hs = handleLayer.children;
        if (hs[0]) { hs[0].style.left = Math.round(pts.s.x - wr.left) + "px"; hs[0].style.top = Math.round(pts.s.y - wr.top) + "px"; }
        if (hs[1]) { hs[1].style.left = Math.round(pts.t.x - wr.left) + "px"; hs[1].style.top = Math.round(pts.t.y - wr.top) + "px"; }
    }
    window.MF_REFRESH_LINK_HANDLES = refreshHandles;

    function findCellAt(p) {
        const nodes = graph().getNodes().filter(n => {
            const k = (n.getData() || {}).kind;
            return k === "mind" || k === "mind-summary";
        });
        for (let i = nodes.length - 1; i >= 0; i--) {
            const n = nodes[i];
            if (window.MF_IS_NODE_HIDDEN && window.MF_IS_NODE_HIDDEN(n)) continue;
            const pos = n.getPosition(), sz = n.getSize();
            if (p.x >= pos.x - 6 && p.x <= pos.x + sz.width + 6 &&
                p.y >= pos.y - 6 && p.y <= pos.y + sz.height + 6) return n;
        }
        return null;
    }
    function setFreeFlag(edge, free) {
        const d = edge.getData() || {};
        if (free && !d.dragFree) edge.setData(Object.assign({}, d, { dragFree: true }));
        else if (!free && d.dragFree) {
            const nd = Object.assign({}, d);
            delete nd.dragFree;
            edge.setData(nd, { overwrite: true });
        }
    }
    function onDragMove(e) {
        if (!dragState) return;
        const edge = graph().getCellById(dragState.edgeId);
        if (!edge) return;
        const p = graph().clientToLocal({ x: e.clientX, y: e.clientY });
        const term = { x: Math.round(p.x), y: Math.round(p.y) };
        dragState.moved = true;
        if (dragState.which === "source") edge.setSource(term);
        else edge.setTarget(term);
        setFreeFlag(edge, true);
        refreshHandles();
    }
    function onDragEnd(e) {
        document.removeEventListener("mousemove", onDragMove, true);
        document.removeEventListener("mouseup", onDragEnd, true);
        if (!dragState) return;
        const st = dragState;
        dragState = null;
        const edge = graph().getCellById(st.edgeId);
        if (!edge || !st.moved) return;
        const p = graph().clientToLocal({ x: e.clientX, y: e.clientY });
        const hit = findCellAt(p);
        if (hit) {
            const term = { cell: hit.id, connectionPoint: { name: "boundary" } };
            if (st.which === "source") edge.setSource(term);
            else edge.setTarget(term);
            window.MF_STATUS("关联线端点已吸附到「" + ((hit.getData() || {}).text || "主题") + "」");
        } else {
            window.MF_STATUS("关联线端点已调整（拖到主题上可重新吸附）");
        }
        const s = edge.getSource() || {}, t = edge.getTarget() || {};
        if (s.cell && t.cell) setFreeFlag(edge, false);
        updateLinkVisibility();
        window.MF_SCHEDULE_SAVE();
        setTimeout(refreshHandles, 0);
    }
    function startHandleDrag(e, which) {
        if (!handleEdgeId) return;
        const edge = graph().getCellById(handleEdgeId);
        if (!edge) return;
        e.preventDefault();
        e.stopPropagation();
        window.MF_PUSH_UNDO();
        dragState = { edgeId: edge.id, which: which, moved: false };
        document.addEventListener("mousemove", onDragMove, true);
        document.addEventListener("mouseup", onDragEnd, true);
    }
    if (handleLayer) {
        ["source", "target"].forEach(which => {
            const el = document.createElement("div");
            el.className = "ml-handle";
            el.setAttribute("data-end", which);
            el.title = which === "source" ? "拖动调整起点（拖到主题上可重新吸附）"
                : "拖动调整终点（拖到主题上可重新吸附）";
            el.addEventListener("mousedown", (ev) => startHandleDrag(ev, which));
            handleLayer.appendChild(el);
        });
    }

    // Esc 退出关联模式
    document.addEventListener("keydown", (e) => {
        if (e.key === "Escape" && doc().linkMode) window.MF_SET_LINK_MODE(false);
    });

    // ══════════════ 汇总刷新（布局 / 折叠 / 撤销后调用） ══════════════
    window.MF_REFRESH_EXTRAS = function () {
        updateSummaries();
        updateLinkVisibility();
        ensureLinkTerminals();
        refreshHandles();
    };
    window.MF_HAS_EXTRAS = function () {
        return summaryNodes().length > 0 ||
            graph().getEdges().some(e => (e.getData() || {}).kind === "mind-link");
    };

    // 选择变化 / 画布变动时刷新手柄（X6 渲染走 rAF 批处理，事件时刻 path 未必已更新，故加轮询兜底）
    const origSelChanged = window.MF_ON_SELECTION_CHANGED;
    window.MF_ON_SELECTION_CHANGED = function () {
        if (origSelChanged) origSelChanged();
        refreshHandles();
    };
    try {
        graph().on("translate", refreshHandles);
        graph().on("scale", refreshHandles);
    } catch (err) { /* ignoring */ }
    setInterval(() => { try { refreshHandles(); } catch (err) { /* ignoring */ } }, 150);

    // ══════════════ 基础样式面板 ══════════════
    (function initBaseStyle() {
        const panel = $id("base-panel");
        const btn = $id("btn-base-style");
        if (!panel || !btn) return;
        const open = () => { panel.style.display = panel.style.display === "none" ? "" : "none"; };
        btn.addEventListener("click", open);
        const close = $id("bs-close");
        if (close) close.addEventListener("click", () => { panel.style.display = "none"; });

        function buildSwatches(container, getActive, onPick) {
            container.innerHTML = "";
            const mk = (color, label) => {
                const sw = document.createElement("div");
                sw.className = "pp-swatch" + (color && color === getActive() ? " active" : "");
                if (color) sw.style.background = color;
                else { sw.style.background = "#1E293B"; sw.textContent = "✕"; sw.classList.add("pp-swatch-clear"); }
                sw.title = label;
                sw.addEventListener("click", () => onPick(color || null));
                container.appendChild(sw);
            };
            mk(null, "恢复默认");
            window.MF_PALETTE.forEach(c => mk(c, c));
        }
        function setBase(patch) {
            window.MF_PUSH_UNDO();
            doc().baseStyle = Object.assign({}, doc().baseStyle || {}, patch);
            window.MF_APPLY_BASE_STYLE();
            window.MF_SCHEDULE_SAVE();
        }

        buildSwatches($id("bs-bg-colors"), () => (doc().baseStyle || {}).bg, c => setBase({ bg: c }));
        buildSwatches($id("bs-edge-colors"), () => (doc().baseStyle || {}).edgeColor, c => setBase({ edgeColor: c }));
        buildSwatches($id("bs-summary-colors"), () => (doc().baseStyle || {}).summaryColor, c => setBase({ summaryColor: c }));
        buildSwatches($id("bs-link-colors"), () => (doc().baseStyle || {}).linkColor, c => setBase({ linkColor: c }));

        $id("bs-edge-width").addEventListener("change", (e) =>
            setBase({ edgeWidth: e.target.value ? +e.target.value : null }));
        $id("bs-edge-style").addEventListener("change", (e) => {
            const v = e.target.value;
            setBase(v === "" ? { edgeDash: null } : { edgeDash: v === "dash" });
        });
        $id("bs-summary-width").addEventListener("change", (e) =>
            setBase({ summaryWidth: e.target.value ? +e.target.value : null }));
        $id("bs-link-width").addEventListener("change", (e) =>
            setBase({ linkWidth: e.target.value ? +e.target.value : null }));
    })();

    window.MF_APPLY_BASE_STYLE = function () {
        const b = doc().baseStyle || {};
        const bg = b.bg || "#0A0E1A";
        try {
            if (graph().drawBackground) graph().drawBackground({ color: bg });
            else document.getElementById("canvas-wrap").style.background = b.bg || "";
        } catch (err) { /* ignoring */ }
        // 网格颜色跟随背景明暗（浅底 → 深网格；深底 → 浅网格）
        if (window.MF_APPLY_GRID) window.MF_APPLY_GRID();
        // 底部状态栏也跟随背景明暗，浅色画布时保持可读
        try {
            const wrap = document.getElementById("canvas-wrap");
            if (wrap) wrap.classList.toggle("mf-light-canvas", isLightColor(bg));
        } catch (err) { /* ignoring */ }
        if (window.MF_REBUILD_EDGES) window.MF_REBUILD_EDGES();
        window.MF_REFRESH_EXTRAS();
        // 图例 / 追踪日志 / 光点跟随背景明暗与网格重绘
        if (window.MF_ARCH_REFRESH_OVERLAYS) window.MF_ARCH_REFRESH_OVERLAYS();
    };
    function isLightColor(hex) {
        const h = String(hex || "").replace("#", "");
        if (h.length < 6) return false;
        const r = parseInt(h.slice(0, 2), 16), g = parseInt(h.slice(2, 4), 16), b = parseInt(h.slice(4, 6), 16);
        if (isNaN(r) || isNaN(g) || isNaN(b)) return false;
        return (0.299 * r + 0.587 * g + 0.114 * b) > 150;
    }

    // 工具栏：关联 / 概要
    const btnLink = $id("btn-link-mode");
    if (btnLink) btnLink.addEventListener("click", () => window.MF_SET_LINK_MODE(!doc().linkMode));
    const btnSummary = $id("btn-summary");
    if (btnSummary) btnSummary.addEventListener("click", () => window.MF_ADD_SUMMARY());

    // ══════════════ 备注 / 代码悬浮提示 ══════════════
    (function initTip() {
        const tip = $id("mf-tip");
        const canvasEl = graph().container;
        if (!tip) return;
        function cellFromDom(el) {
            const gEl = el && el.closest ? el.closest(".x6-node") : null;
            if (!gEl) return null;
            const id = gEl.getAttribute("data-cell-id");
            if (!id) return null;
            const cell = graph().getCellById(id);
            if (!cell || !cell.isNode || !cell.isNode()) return null;
            const d = cell.getData() || {};
            return d.kind === "mind" ? cell : null;
        }
        function hide() { tip.style.display = "none"; tip.innerHTML = ""; }
        canvasEl.addEventListener("mouseover", (e) => {
            if (doc().mode !== "mind") return;
            const cell = cellFromDom(e.target);
            if (!cell) { hide(); return; }
            const d = cell.getData() || {};
            if (!d.note && !d.code) { hide(); return; }
            tip.innerHTML = "";
            if (d.note) {
                const head = document.createElement("div");
                head.className = "mf-tip-head";
                head.textContent = "备注";
                tip.appendChild(head);
                const p = document.createElement("div");
                p.className = "mf-tip-note";
                p.textContent = d.note;
                tip.appendChild(p);
                if (d.code) {
                    const hint = document.createElement("div");
                    hint.className = "mf-tip-hint";
                    hint.textContent = "含代码 · 选中主题后点功能区「代码」查看";
                    tip.appendChild(hint);
                }
            } else if (d.code) {
                const head = document.createElement("div");
                head.className = "mf-tip-head";
                head.textContent = "代码（选中主题后点功能区「代码」查看）";
                tip.appendChild(head);
                const pre = document.createElement("pre");
                const lines = String(d.code).split("\n");
                pre.textContent = lines.slice(0, 10).join("\n") + (lines.length > 10 ? "\n…" : "");
                tip.appendChild(pre);
            }
            tip.style.display = "block";
            const tw = tip.offsetWidth || 240;
            const th = tip.offsetHeight || 60;
            const x = Math.min(e.clientX + 16, window.innerWidth - tw - 10);
            const y = Math.min(e.clientY + 16, window.innerHeight - th - 10);
            tip.style.left = Math.max(6, x) + "px";
            tip.style.top = Math.max(6, y) + "px";
        });
        canvasEl.addEventListener("mouseout", (e) => {
            const gEl = e.target && e.target.closest ? e.target.closest(".x6-node") : null;
            if (gEl) hide();
        });
    })();
})();
