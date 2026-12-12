// MindFlow - 视图附加层：设置面板 / 大纲面板 / 小地图 / 水印
// 依赖 1.core（doc / graph / MF_S / MF_SCHEDULE_SAVE / MF_PUSH_UNDO）、
//      2.mindmap（MF_REBUILD_ALL_NODES / MF_REBUILD_EDGES / MF_LAYOUT_MIND / MF_SELECT_ONLY）。
// 设计要点：所有开关都落到 doc.settings 并随文档序列化；设置项一律「读时取值」，
//          改动后统一走 MF_APPLY_SETTINGS() 重算（避免把状态散落在各处）。
(function () {
    "use strict";

    const $id = (i) => document.getElementById(i);
    function doc() { return window.MF_DOC; }
    function graph() { return window.graph; }
    function S(key) { return window.MF_S ? window.MF_S(key) : null; }
    function setSetting(key, value) {
        const d = doc();
        d.settings = Object.assign({}, d.settings || {}, { [key]: value });
    }
    function mindNodes() {
        return graph().getNodes().filter(n => ((n.getData() || {}).kind) === "mind");
    }
    function flowNodes() {
        return graph().getNodes().filter(n => ((n.getData() || {}).kind) === "flow");
    }
    function childrenOf(id) {
        return mindNodes().filter(n => (n.getData() || {}).parentId === id);
    }
    function rootMind() {
        return mindNodes().find(n => !(n.getData() || {}).parentId) || null;
    }
    function centerOn(node) {
        try {
            const p = node.getPosition(), s = node.getSize();
            if (typeof graph().centerPoint === "function") {
                graph().centerPoint(p.x + s.width / 2, p.y + s.height / 2);
                return true;
            }
            if (typeof graph().centerCell === "function") { graph().centerCell(node); return true; }
        } catch (err) { /* ignoring */ }
        return false;
    }

    // ══════════════════════════ 设置面板 ══════════════════════════
    const CHECKBOXES = ["rootFoldable", "richTextEdit", "freeDrag", "edgeInherit", "alwaysShowFold",
        "liveRender", "typeToEdit", "watermark", "minimap", "gridVisible", "autoSave"];
    const RANGES = ["foldBtnSize", "maxTextWidth", "imgTextGap", "contentGap"];
    // 下拉：DOM id 与设置键不一定同名（如 #set-create → settings.createBehavior）
    const SELECTS = [{ id: "set-wheel", key: "wheel" }, { id: "set-create", key: "createBehavior" }];

    function settingsPanelEl() { return $id("settings-panel"); }

    // 统一入口：把 doc.settings 应用到图上 / DOM 上
    window.MF_APPLY_SETTINGS = function (silent) {
        const g = graph();
        // 节点自由拖拽
        try {
            g.options.interacting = g.options.interacting || {};
            g.options.interacting.nodeMovable = S("freeDrag") !== false;
        } catch (err) { /* ignoring */ }
        // 鼠标滚轮行为
        if (window.MF_SET_WHEEL_BEHAVIOR) window.MF_SET_WHEEL_BEHAVIOR(S("wheel"));
        // 画布网格（与功能区「画布」组共用同一开关）
        doc().gridVisible = S("gridVisible") !== false;
        if (window.MF_SYNC_CANVAS_UI) window.MF_SYNC_CANVAS_UI();
        // 水印 / 小地图
        applyWatermark(!!S("watermark"));
        applyMinimap(!!S("minimap"));
        // 展开收起按钮
        if (window.MF_REFRESH_STATIC_FOLD) window.MF_REFRESH_STATIC_FOLD();
        if (window.MF_REFRESH_FOLD_BADGES) window.MF_REFRESH_FOLD_BADGES();
        // 呈现相关（换行宽度 / 间距 / 连线继承）→ 整体重刷节点与连线
        try {
            if (window.MF_REBUILD_ALL_NODES) window.MF_REBUILD_ALL_NODES();
            if (window.MF_REBUILD_EDGES) window.MF_REBUILD_EDGES();
            if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
        } catch (err) { /* ignoring */ }
        syncSettingsUI();
        if (!silent) window.MF_SCHEDULE_SAVE();
    };

    function syncSettingsUI() {
        CHECKBOXES.forEach(k => {
            const el = $id("set-" + k);
            if (!el) return;
            if (k === "gridVisible") el.checked = doc().gridVisible !== false;
            else el.checked = !!S(k);
        });
        RANGES.forEach(k => {
            const el = $id("set-" + k);
            const out = $id("set-" + k + "-val");
            if (el) el.value = String(S(k));
            if (out) out.textContent = String(S(k));
        });
        SELECTS.forEach(s2 => {
            const el = $id(s2.id);
            if (el) el.value = String(S(s2.key));
        });
        // 功能区上的两个开关按钮与设置保持同步
        const mm = $id("btn-minimap"), wm = $id("btn-watermark");
        if (mm) mm.classList.toggle("active", !!S("minimap"));
        if (wm) wm.classList.toggle("active", !!S("watermark"));
    }
    window.MF_SYNC_SETTINGS_UI = syncSettingsUI;

    function bindSettingsPanel() {
        const panel = settingsPanelEl();
        if (!panel) return;
        CHECKBOXES.forEach(k => {
            const el = $id("set-" + k);
            if (!el) return;
            el.addEventListener("change", () => {
                window.MF_PUSH_UNDO();
                setSetting(k, el.checked);
                window.MF_APPLY_SETTINGS();
                window.MF_STATUS(el.checked ? "已开启：" + labelOf(k) : "已关闭：" + labelOf(k));
            });
        });
        RANGES.forEach(k => {
            const el = $id("set-" + k);
            const out = $id("set-" + k + "-val");
            if (!el) return;
            el.addEventListener("input", () => { if (out) out.textContent = el.value; });
            el.addEventListener("change", () => {
                window.MF_PUSH_UNDO();
                setSetting(k, +el.value);
                window.MF_APPLY_SETTINGS();
                window.MF_STATUS(labelOf(k) + "：" + el.value);
            });
        });
        SELECTS.forEach(s2 => {
            const el = $id(s2.id);
            if (!el) return;
            el.addEventListener("change", () => {
                window.MF_PUSH_UNDO();
                setSetting(s2.key, el.value);
                window.MF_APPLY_SETTINGS();
                window.MF_STATUS(labelOf(s2.key) + "：" + el.options[el.selectedIndex].text);
            });
        });
        const reset = $id("set-reset");
        if (reset) reset.addEventListener("click", () => {
            window.MF_PUSH_UNDO();
            doc().settings = Object.assign({}, window.MF_SETTINGS_DEFAULTS);
            window.MF_APPLY_SETTINGS();
            window.MF_STATUS("设置已恢复默认");
        });
        const close = $id("set-close");
        if (close) close.addEventListener("click", () => window.MF_SETTINGS_VISIBLE(false));
    }
    function labelOf(key) {
        const el = $id("set-" + key) ||
            ($id("set-" + key.replace(/Behavior$/, "")) || null);
        if (!el) return key;
        const row = el.closest ? el.closest(".set-row, .set-slider, .set-field") : null;
        const t = row ? row.querySelector("span, .set-name") : null;
        return (t && t.textContent) || key;
    }

    window.MF_SETTINGS_VISIBLE = function (on, silent) {
        const panel = settingsPanelEl();
        if (!panel) return;
        doc().settingsVisible = !!on;
        panel.style.display = doc().settingsVisible ? "flex" : "none";
        const btn = $id("btn-settings");
        if (btn) btn.classList.toggle("active", doc().settingsVisible);
        if (!silent) window.MF_SCHEDULE_SAVE();
    };
    window.MF_TOGGLE_SETTINGS = function () { window.MF_SETTINGS_VISIBLE(!doc().settingsVisible); };

    // ══════════════════════════ 大纲面板 ══════════════════════════
    let olTimer = null;
    function scheduleOutline(ms) {
        clearTimeout(olTimer);
        olTimer = setTimeout(refreshOutline, ms == null ? 140 : ms);
    }
    window.MF_REFRESH_OUTLINE = refreshOutline;

    function refreshOutline() {
        const panel = $id("outline-panel");
        const body = $id("ol-body");
        if (!panel || !body || panel.style.display === "none") return;
        const scrollTop = body.scrollTop;
        body.innerHTML = "";
        if (doc().mode === "mind") {
            const root = rootMind();
            if (!root) {
                body.innerHTML = '<div class="ol-note">（还没有主题）</div>';
                return;
            }
            body.appendChild(mindOlNode(root, 0));
        } else {
            const list = flowNodes();
            if (!list.length) {
                body.innerHTML = '<div class="ol-note">（还没有节点）</div>';
                return;
            }
            list.forEach(n => body.appendChild(flowOlRow(n)));
        }
        body.scrollTop = scrollTop;
    }

    function mindOlNode(node, depth) {
        const d = node.getData() || {};
        const kids = childrenOf(node.id);
        const row = document.createElement("div");
        row.className = "ol-item" + (isSelected(node.id) ? " active" : "");
        row.setAttribute("data-id", node.id);
        const head = document.createElement("span");
        head.className = "ol-head";
        const arrow = document.createElement("span");
        arrow.className = "ol-arrow" + (kids.length ? "" : " leaf");
        arrow.textContent = d.folded ? "▸" : "▾";
        arrow.setAttribute("data-fold", node.id);
        arrow.title = d.folded ? "展开" : "折叠";
        const dot = document.createElement("span");
        dot.className = "ol-dot";
        dot.textContent = depth === 0 ? "◆" : "•";
        const txt = document.createElement("span");
        txt.className = "ol-text";
        txt.textContent = d.text || "（空主题）";
        head.appendChild(arrow);
        head.appendChild(dot);
        head.appendChild(txt);
        if (d.note) {
            const nt = document.createElement("span");
            nt.className = "ol-note";
            nt.textContent = "📄";
            nt.title = d.note;
            head.appendChild(nt);
        }
        row.appendChild(head);
        const wrap = document.createElement("div");
        wrap.className = "ol-wrap";
        wrap.appendChild(row);
        if (kids.length) {
            const box = document.createElement("div");
            box.className = "ol-kids" + (d.folded ? " collapsed" : "");
            kids.forEach(k => box.appendChild(mindOlNode(k, depth + 1)));
            wrap.appendChild(box);
        }
        return wrap;
    }

    function flowOlRow(node) {
        const d = node.getData() || {};
        const row = document.createElement("div");
        row.className = "ol-item" + (isSelected(node.id) ? " active" : "");
        row.setAttribute("data-id", node.id);
        const head = document.createElement("span");
        head.className = "ol-head";
        const dot = document.createElement("span");
        dot.className = "ol-dot";
        const shapeTag = { terminator: "⬭", decision: "◇", data: "▱", circle: "○", note: "▭" }[d.shape] || "▭";
        dot.textContent = shapeTag;
        const txt = document.createElement("span");
        txt.className = "ol-text";
        txt.textContent = d.text || "（空节点）";
        head.appendChild(dot);
        head.appendChild(txt);
        row.appendChild(head);
        return row;
    }

    function isSelected(id) {
        const sel = window.MF_SELECTED_CELLS ? window.MF_SELECTED_CELLS() : [];
        return sel.some(c => c.id === id);
    }

    function bindOutline() {
        const panel = $id("outline-panel");
        const body = $id("ol-body");
        if (!panel || !body) return;
        const close = $id("ol-close");
        if (close) close.addEventListener("click", () => window.MF_SET_OUTLINE_VISIBLE(false));

        // 折叠全部 / 展开全部
        const foldAll = $id("ol-fold-toggle");
        if (foldAll) foldAll.addEventListener("click", () => {
            const nodes = mindNodes();
            if (!nodes.length) return;
            const anyExpanded = nodes.some(n => !(n.getData() || {}).folded && childrenOf(n.id).length);
            window.MF_PUSH_UNDO();
            nodes.forEach(n => {
                const d = n.getData() || {};
                if (!childrenOf(n.id).length) return;
                const folded = !!anyExpanded;      // 还有展开的 → 全部折叠
                if (!!d.folded !== folded) n.setData(Object.assign({}, d, { folded: folded }));
            });
            if (window.MF_APPLY_FOLD_VISIBILITY) window.MF_APPLY_FOLD_VISIBILITY();
            if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
            window.MF_SCHEDULE_SAVE();
            window.MF_STATUS(anyExpanded ? "大纲：已折叠全部" : "大纲：已展开全部");
            scheduleOutline(180);
        });

        // 导出大纲（Markdown 文件，交由宿主持久化）
        const print = $id("ol-print");
        if (print) print.addEventListener("click", () => {
            const text = window.exportOutline ? window.exportOutline() : "";
            if (!text.trim()) { window.MF_STATUS("大纲为空"); return; }
            if (window.postToHost) window.postToHost({ type: "exportOutline", text: text, title: doc().title });
            window.MF_STATUS("已导出大纲（Markdown）");
        });

        body.addEventListener("click", (e) => {
            const arrow = e.target.closest ? e.target.closest(".ol-arrow") : null;
            if (arrow && arrow.getAttribute("data-fold")) {
                e.stopPropagation();
                const n = graph().getCellById(arrow.getAttribute("data-fold"));
                if (!n) return;
                window.MF_PUSH_UNDO();
                const d = n.getData() || {};
                if (!childrenOf(n.id).length) return;
                n.setData(Object.assign({}, d, { folded: !d.folded }));
                if (window.MF_APPLY_FOLD_VISIBILITY) window.MF_APPLY_FOLD_VISIBILITY();
                if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
                window.MF_SCHEDULE_SAVE();
                scheduleOutline(120);
                return;
            }
            const item = e.target.closest ? e.target.closest(".ol-item") : null;
            if (!item) return;
            const node = graph().getCellById(item.getAttribute("data-id"));
            if (!node) return;
            window.MF_SELECT_ONLY(node);
            centerOn(node);
            scheduleOutline(60);
        });
        body.addEventListener("dblclick", (e) => {
            const item = e.target.closest ? e.target.closest(".ol-item") : null;
            if (!item) return;
            const node = graph().getCellById(item.getAttribute("data-id"));
            if (!node) return;
            window.MF_SELECT_ONLY(node);
            if (doc().mode === "mind" && window.MF_OPEN_RICH && S("richTextEdit") !== false) window.MF_OPEN_RICH(node);
            else if (window.MF_OPEN_EDITOR) window.MF_OPEN_EDITOR(node);
        });
        refreshOutline();
    }

    window.MF_SET_OUTLINE_VISIBLE = function (on, silent) {
        const panel = $id("outline-panel");
        if (!panel) return;
        doc().outlineVisible = !!on;
        panel.style.display = doc().outlineVisible ? "flex" : "none";
        const btn = $id("btn-outline");
        if (btn) btn.classList.toggle("active", doc().outlineVisible);
        if (doc().outlineVisible) refreshOutline();
        if (!silent) window.MF_SCHEDULE_SAVE();
    };
    window.MF_TOGGLE_OUTLINE = function () { window.MF_SET_OUTLINE_VISIBLE(!doc().outlineVisible); };

    // ══════════════════════════ 水印 ══════════════════════════
    function watermarkEl() { return $id("mf-watermark"); }
    function applyWatermark(on) {
        const el = watermarkEl();
        if (!el) return;
        el.classList.toggle("on", !!on);
        if (!on) return;
        const wrap = $id("canvas-wrap");
        if (!wrap) return;
        const w = wrap.clientWidth || 800, h = wrap.clientHeight || 600;
        const text = (doc().title || "MindFlow") + " · MindFlow";
        el.innerHTML = "";
        const cols = Math.max(2, Math.ceil(w / 260) + 1);
        const rows = Math.max(2, Math.ceil(h / 190) + 1);
        for (let r = 0; r < rows; r++) {
            for (let c = 0; c < cols; c++) {
                const sp = document.createElement("span");
                sp.textContent = text;
                sp.style.left = Math.round(c * 260 - 30) + "px";
                sp.style.top = Math.round(r * 190 - 20) + "px";
                el.appendChild(sp);
            }
        }
    }
    window.MF_REFRESH_WATERMARK = function () { applyWatermark(!!S("watermark")); };

    // ══════════════════════════ 小地图 ══════════════════════════
    let mmRaf = null;
    function minimapEl() { return $id("minimap"); }
    function applyMinimap(on) {
        const el = minimapEl();
        if (!el) return;
        el.style.display = on ? "block" : "none";
        // ★ 面板与小地图都贴右缘（panel z60 / minimap z58），常开会互相遮挡：
        //   小地图打开时把面板 max-height 压到小地图上方，两者永不同时占用右下角
        const wrap = $id("canvas-wrap");
        if (wrap) wrap.classList.toggle("mm-on", !!on);
        if (on) scheduleMinimap();
    }
    function scheduleMinimap() {
        if (mmRaf) return;
        mmRaf = setTimeout(() => { mmRaf = null; refreshMinimap(); }, 90);
    }
    window.MF_REFRESH_MINIMAP = refreshMinimap;

    function contentBBox() {
        let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
        graph().getNodes().forEach(n => {
            const d = n.getData() || {};
            if (!d.kind || d.foldedHidden) return;
            // ★ 被跨模式机制隐藏的图元（另一模式的残留）不参与 bbox，
            //   否则一个远处流程节点就能把小地图 bbox 撑爆（内容缩成一个点）
            if (window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(n)) return;
            const p = n.getPosition(), s = n.getSize();
            x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y);
            x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height);
        });
        if (!isFinite(x0)) return null;
        return { x: x0, y: y0, w: Math.max(1, x1 - x0), h: Math.max(1, y1 - y0) };
    }

    function refreshMinimap() {
        const el = minimapEl();
        if (!el || el.style.display === "none") return;
        const wrap = $id("canvas-wrap");
        const svg = $id("mm-svg"), viewEl = $id("mm-view");
        if (!wrap || !svg || !viewEl) return;
        const box = contentBBox();
        const cw = el.clientWidth || 200, ch = el.clientHeight || 140;
        if (!box) { svg.innerHTML = ""; viewEl.style.display = "none"; return; }
        const pad = 6;
        const scale = Math.min((cw - pad * 2) / box.w, (ch - pad * 2) / box.h);
        const ox = (cw - box.w * scale) / 2, oy = (ch - box.h * scale) / 2;
        const mapX = (gx) => ox + (gx - box.x) * scale;
        const mapY = (gy) => oy + (gy - box.y) * scale;
        // 节点
        const parts = [];
        const draw = (n, fill) => {
            const d = n.getData() || {};
            if (!d.kind || d.foldedHidden) return;
            // 与 contentBBox 同口径：跨模式隐藏的图元不画（否则另一模式的残留会出现在小地图上）
            if (window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(n)) return;
            const p = n.getPosition(), s = n.getSize();
            parts.push('<rect class="mm-n" x="' + (mapX(p.x)).toFixed(1) + '" y="' + (mapY(p.y)).toFixed(1) +
                '" width="' + Math.max(1.5, s.width * scale).toFixed(1) +
                '" height="' + Math.max(1.5, s.height * scale).toFixed(1) +
                '" rx="1" fill="' + fill + '"/>');
        };
        graph().getNodes().forEach(n => {
            const k = (n.getData() || {}).kind;
            if (k === "mind") {
                const depth = window.MF_DEPTH_OF ? window.MF_DEPTH_OF(n) : 0;
                draw(n, depth === 0 ? "#38BDF8" : depth === 1 ? "#818CF8" : "rgba(148,163,184,.5)");
            } else if (k === "flow") {
                draw(n, "#34D399");
            } else if (k === "mind-summary") {
                draw(n, "rgba(245,158,11,.55)");
            }
        });
        svg.setAttribute("viewBox", "0 0 " + cw + " " + ch);
        svg.innerHTML = parts.join("");
        // 视口框
        const origin = graph().localToGraph(0, 0);   // 图坐标原点在 wrap 内的像素位置
        const zoom = graph().zoom() || 1;
        const vx = (-origin.x) / zoom, vy = (-origin.y) / zoom;
        const vw = (wrap.clientWidth || 1) / zoom, vh = (wrap.clientHeight || 1) / zoom;
        const l = mapX(vx), t = mapY(vy);
        const w2 = Math.max(8, vw * scale), h2 = Math.max(8, vh * scale);
        viewEl.style.display = "block";
        viewEl.style.left = Math.round(l) + "px";
        viewEl.style.top = Math.round(t) + "px";
        viewEl.style.width = Math.round(w2) + "px";
        viewEl.style.height = Math.round(h2) + "px";
    }

    function bindMinimap() {
        const el = minimapEl();
        if (!el) return;
        let dragging = false;
        let dragId = null;
        function jumpTo(clientX, clientY) {
            const wrap = $id("canvas-wrap");
            const svg = $id("mm-svg");
            if (!wrap || !svg) return;
            const box = contentBBox();
            if (!box) return;
            const r = el.getBoundingClientRect();
            const cw = el.clientWidth || 200, ch = el.clientHeight || 140;
            const pad = 6;
            const scale = Math.min((cw - pad * 2) / box.w, (ch - pad * 2) / box.h);
            const ox = (cw - box.w * scale) / 2, oy = (ch - box.h * scale) / 2;
            const gx = box.x + (clientX - r.left - ox) / scale;
            const gy = box.y + (clientY - r.top - oy) / scale;
            const p = graph().localToGraph(gx, gy);    // 当前落在 wrap 内的像素
            // ★ translate 矩阵的 e/f 本身就是「屏幕像素」单位（渲染位移 = Δtx，与 zoom 无关），
            //   旧实现多除一个 zoom：zoom≈1（少主题）时看不出，主题一多加载自动 fit → zoom≈0.1，
            //   每次点击/拖动过冲 1/zoom 倍并复利发散（视图飞出百万像素，无法平移缩放的观感）
            const dx = ((wrap.clientWidth || 0) / 2 - p.x);
            const dy = ((wrap.clientHeight || 0) / 2 - p.y);
            try { graph().translateBy(dx, dy); } catch (err) { /* ignoring */ }
            scheduleMinimap();
        }
        function stopDrag(e) {
            if (!dragging) return;
            dragging = false;
            dragId = null;
            if (e && e.pointerId != null) { try { el.releasePointerCapture(e.pointerId); } catch (err) { /* ignoring */ } }
            // ★ 拖拽结束防御性恢复交互配置（幂等）：防止 X6 panning/mousewheel 活对象
            //   被任何异常路径改写后，主画布「无法平移/缩放」（用户实测现象）
            if (window.MF_REPAIR_INTERACTION) window.MF_REPAIR_INTERACTION();
        }
        // ★ 用 Pointer Events + setPointerCapture：捕获后即使指针拖出 WebView 边界，
        //   pointerup/pointercancel 也一定送达本元素 —— 消灭「dragging 卡死、
        //   鼠标一动视图就被拉走」的整类问题（旧实现 window.mouseup 在 WebView2 可能丢失）
        el.addEventListener("pointerdown", (e) => {
            if (e.button !== 0) return;
            e.preventDefault();
            dragging = true;
            dragId = e.pointerId;
            try { el.setPointerCapture(e.pointerId); } catch (err) { /* ignoring */ }
            jumpTo(e.clientX, e.clientY);
        });
        el.addEventListener("pointermove", (e) => {
            if (dragging && e.pointerId === dragId) jumpTo(e.clientX, e.clientY);
        });
        el.addEventListener("pointerup", stopDrag);
        el.addEventListener("pointercancel", stopDrag);
        window.addEventListener("blur", () => stopDrag(null));
    }

    // ══════════════════════════ Ribbon 视图组按钮 ══════════════════════════
    function bindRibbonButtons() {
        const ol = $id("btn-outline"), st = $id("btn-settings");
        const mm = $id("btn-minimap"), wm = $id("btn-watermark");
        if (ol) ol.addEventListener("click", () => window.MF_TOGGLE_OUTLINE());
        if (st) st.addEventListener("click", () => window.MF_TOGGLE_SETTINGS());
        if (mm) mm.addEventListener("click", () => {
            window.MF_PUSH_UNDO();
            setSetting("minimap", !S("minimap"));
            window.MF_APPLY_SETTINGS();
            window.MF_STATUS(S("minimap") ? "小地图：开" : "小地图：关");
        });
        if (wm) wm.addEventListener("click", () => {
            window.MF_PUSH_UNDO();
            setSetting("watermark", !S("watermark"));
            window.MF_APPLY_SETTINGS();
            window.MF_STATUS(S("watermark") ? "水印：开" : "水印：关");
        });
    }

    // ══════════════════════════ 联动刷新 ══════════════════════════
    function hookRefresh() {
        // 选区变化 → 大纲高亮
        const prevSel = window.MF_ON_SELECTION_CHANGED;
        window.MF_ON_SELECTION_CHANGED = function () {
            try { if (prevSel) prevSel(); } catch (err) { /* ignoring */ }
            scheduleOutline(80);
        };
        // 布局 / 增删 → 大纲 + 小地图
        ["MF_LAYOUT_MIND", "MF_LAYOUT_FLOW", "MF_REFRESH_EXTRAS"].forEach(fn => {
            const orig = window[fn];
            if (typeof orig !== "function") return;
            window[fn] = function () {
                const r = orig.apply(null, arguments);
                scheduleOutline(160);
                scheduleMinimap();
                return r;
            };
        });
        try {
            graph().on("cell:added", () => { scheduleOutline(180); scheduleMinimap(); });
            graph().on("cell:removed", () => { scheduleOutline(180); scheduleMinimap(); });
            graph().on("translate", scheduleMinimap);
            graph().on("scale", scheduleMinimap);
        } catch (err) { /* ignoring */ }
        window.addEventListener("resize", () => { scheduleMinimap(); window.MF_REFRESH_WATERMARK(); });
    }

    // ══════════════════════════ 启动 ══════════════════════════
    (function init() {
        bindSettingsPanel();
        bindOutline();
        bindMinimap();
        bindRibbonButtons();
        hookRefresh();
        syncSettingsUI();
        window.MF_APPLY_SETTINGS(true);
        window.MF_SET_OUTLINE_VISIBLE(!!doc().outlineVisible, true);
        window.MF_SETTINGS_VISIBLE(!!doc().settingsVisible, true);
        refreshOutline();
    })();
})();
