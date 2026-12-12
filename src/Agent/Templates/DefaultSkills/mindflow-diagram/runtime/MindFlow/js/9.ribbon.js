// MindFlow - Ribbon 附加区：节点内容（备注 / 代码 / 标签 / 图片）+ 画布（背景色 / 网格）
// 依赖 1.core（doc / graph / MF_PUSH_UNDO / MF_SCHEDULE_SAVE）与 2.mindmap（MF_SET_NODE_CONTENT）。
// ★ 设计要点：备注 / 代码 / 标签 / 图片 / 概要 的**唯一入口**都在功能区（属性面板已移除这五项）；
//   节点上的 📄 / </> 只是"有这个内容"的状态指示，同时也是可点开的入口（几何见 2.mindmap 的 MF_ATT_HIT）。
(function () {
    "use strict";

    function doc() { return window.MF_DOC; }
    function graph() { return window.graph; }
    function $id(i) { return document.getElementById(i); }

    // 当前单选中的思维导图主题
    function currentMind() {
        if (!window.MF_SELECTED_NODES) return null;
        const sel = window.MF_SELECTED_NODES().filter(n => ((n.getData() || {}).kind) === "mind");
        return sel.length === 1 ? sel[0] : null;
    }
    window.MF_CURRENT_MIND = currentMind;

    // ══════════════ 功能页页签（Excel：开始 / 样式 / 视图） ══════════════
    (function initRibbonPages() {
        const bar = $id("rb-pagebar");
        if (!bar) return;
        const pages = {
            home: $id("rb-page-home"),
            style: $id("rb-page-style"),
            view: $id("rb-page-view"),
        };
        function activate(name) {
            if (!pages[name]) return;
            Array.prototype.forEach.call(bar.querySelectorAll(".rb-page-tab"), t => {
                t.classList.toggle("active", t.getAttribute("data-page") === name);
            });
            Object.keys(pages).forEach(k => {
                if (pages[k]) pages[k].classList.toggle("active", k === name);
            });
        }
        bar.addEventListener("click", (e) => {
            const t = e.target && e.target.closest ? e.target.closest(".rb-page-tab") : null;
            if (t) activate(t.getAttribute("data-page"));
        });
        // 切到流程图模式时「样式」页的思维导图组全部隐藏 → 自动跳回「开始」页
        const origSetMode = window.MF_SET_MODE;
        window.MF_SET_MODE = function (mode, silent) {
            const r = origSetMode(mode, silent);
            if (mode === "flow") activate("home");
            return r;
        };
    })();

    // ══════════════ 节点内容弹窗（备注 / 标签共用） ══════════════
    const mask = $id("nc-mask");
    const titleEl = $id("nc-title"), textEl = $id("nc-text");
    const hintEl = $id("nc-hint"), subjectEl = $id("nc-subject");
    let kind = "note", target = null;

    function openFor(k) {
        const n = currentMind();
        if (!n) {
            window.MF_STATUS(window.MF_SELECTED_NODES().length > 1
                ? "一次只能编辑一个主题，请单选" : "请先选中一个主题");
            return;
        }
        kind = k;
        target = n;
        const d = n.getData() || {};
        if (k === "note") {
            titleEl.textContent = "备注";
            textEl.placeholder = "输入备注内容…";
            textEl.value = d.note || "";
            if (hintEl) hintEl.textContent = "备注不显示在节点上；鼠标悬浮主题时以气泡展示（Shift+Enter 换行）";
        } else {
            titleEl.textContent = "标签";
            textEl.placeholder = "多个标签用逗号分隔，如：P0,冒烟";
            textEl.value = (d.tags || []).map(t => (t && t.text) || "").filter(Boolean).join(",");
            if (hintEl) hintEl.textContent = "标签显示在主题下方，颜色自动分配";
        }
        if (subjectEl) subjectEl.textContent = d.text ? d.text : "主题";
        mask.style.display = "flex";
        setTimeout(() => { textEl.focus(); textEl.select(); }, 0);
    }
    function close() { mask.style.display = "none"; target = null; }
    window.MF_OPEN_NODE_CONTENT = openFor;
    window.MF_CLOSE_NODE_CONTENT = close;

    // 弹窗里写回时用实时引用（fromJSON 会重建 cell，旧引用会游离）
    function liveTarget() {
        if (!target) return null;
        return graph().getCellById(target.id) || null;
    }

    function save() {
        const n = liveTarget();
        if (!n) { close(); return; }
        if (kind === "note") {
            const v = textEl.value.trim();
            if (v !== ((n.getData() || {}).note || "")) {
                window.MF_SET_NODE_CONTENT(n, { note: v || null });
                window.MF_STATUS("备注已保存");
            }
        } else {
            const texts = textEl.value.split(/[,，;；]/).map(s => s.trim()).filter(Boolean);
            const tags = texts.map((t, i) => ({
                text: t, bg: window.MF_PALETTE[(i * 3 + 2) % window.MF_PALETTE.length]
            }));
            window.MF_SET_NODE_CONTENT(n, { tags: tags.length ? tags : null });
            window.MF_STATUS(texts.length ? "已保存 " + texts.length + " 个标签" : "已清空标签");
        }
        window.MF_SELECT_ONLY(n);
        if (window.MF_PROP_REFRESH) window.MF_PROP_REFRESH();
        close();
    }
    function removeIt() {
        const n = liveTarget();
        if (!n) { close(); return; }
        window.MF_SET_NODE_CONTENT(n, kind === "note" ? { note: null } : { tags: null });
        window.MF_SELECT_ONLY(n);
        if (window.MF_PROP_REFRESH) window.MF_PROP_REFRESH();
        window.MF_STATUS(kind === "note" ? "已删除备注" : "已删除标签");
        close();
    }

    if (mask) {
        $id("nc-ok").addEventListener("click", save);
        $id("nc-del").addEventListener("click", removeIt);
        $id("nc-cancel").addEventListener("click", close);
        $id("nc-x").addEventListener("click", close);
        mask.addEventListener("mousedown", (e) => { if (e.target === mask) close(); });
        textEl.addEventListener("keydown", (e) => {
            e.stopPropagation();
            if (e.key === "Escape") { e.preventDefault(); close(); return; }
            if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); save(); }
        });
    }

    // ══════════════ 节点内容：功能区按钮 ══════════════
    const bnNote = $id("btn-note"), bnCode = $id("btn-code"), bnTags = $id("btn-tags");
    if (bnNote) bnNote.addEventListener("click", () => openFor("note"));
    if (bnTags) bnTags.addEventListener("click", () => openFor("tags"));
    if (bnCode) bnCode.addEventListener("click", () => {
        const n = currentMind();
        if (!n) {
            window.MF_STATUS(window.MF_SELECTED_NODES().length > 1
                ? "一次只能编辑一个主题，请单选" : "请先选中一个主题");
            return;
        }
        if (window.MF_OPEN_CODE) window.MF_OPEN_CODE(n, { edit: true });
    });

    // ══════════════ 节点内容：图片浮层（URL / 本地文件 / 移除） ══════════════
    // 图片从属性面板搬到功能区后，用一个贴着按钮的浮层承载三种来源；
    // 真正的写入统一走 2.mindmap 的 MF_SET_NODE_IMAGE（与属性面板逻辑同源）。
    (function initImagePop() {
        const pop = $id("tb-pop"), btn = $id("btn-image");
        if (!pop || !btn) return;
        const sub = $id("tbp-sub"), urlEl = $id("tbp-url");
        const prev = $id("tbp-preview"), fileEl = $id("tbp-file");
        const wrap = $id("canvas-wrap");

        function target() { return currentMind(); }

        function syncPreview() {
            const n = target();
            const d = n ? (n.getData() || {}) : {};
            const url = (d.image && d.image.url) || "";
            if (document.activeElement !== urlEl) {
                urlEl.value = url && url.indexOf("data:") !== 0 ? url : "";
            }
            if (url) { prev.src = url; prev.classList.add("on"); }
            else { prev.removeAttribute("src"); prev.classList.remove("on"); }
            if (sub) sub.textContent = n ? "「" + (d.text || "主题") + "」" : "未选中主题";
        }
        function place() {
            if (!wrap) return;
            const r = btn.getBoundingClientRect();
            // 按钮被隐藏（切到流程图模式 / 功能区最小化）→ 直接收起浮层
            if (r.width <= 0 || r.height <= 0) { close(); return; }
            const wr = wrap.getBoundingClientRect();
            pop.style.left = Math.max(6, Math.round(r.left - wr.left)) + "px";
            pop.style.top = Math.round(r.bottom - wr.top + 6) + "px";
        }
        function open() {
            const n = target();
            if (!n) {
                window.MF_STATUS(window.MF_SELECTED_NODES().length > 1
                    ? "一次只能编辑一个主题，请单选" : "请先选中一个主题");
                return;
            }
            pop.style.display = "block";
            btn.classList.add("active");
            syncPreview();
            place();
        }
        function close() {
            pop.style.display = "none";
            btn.classList.remove("active");
        }
        window.MF_OPEN_IMAGE_POP = open;
        window.MF_CLOSE_IMAGE_POP = close;

        btn.addEventListener("click", (e) => {
            e.stopPropagation();
            if (pop.style.display === "block") close(); else open();
        });
        pop.addEventListener("mousedown", (e) => e.stopPropagation());
        urlEl.addEventListener("keydown", (e) => {
            e.stopPropagation();
            if (e.key === "Enter") { e.preventDefault(); $id("tbp-use-url").click(); }
            if (e.key === "Escape") { e.preventDefault(); close(); }
        });
        $id("tbp-use-url").addEventListener("click", () => {
            const n = target(); if (!n) return;
            const url = urlEl.value.trim();
            if (!url) { window.MF_STATUS("请先粘贴图片 URL"); return; }
            window.MF_SET_NODE_IMAGE(n, url, "图片已插入");
            setTimeout(syncPreview, 80);
        });
        $id("tbp-local").addEventListener("click", () => fileEl.click());
        fileEl.addEventListener("change", (e) => {
            const f = e.target.files && e.target.files[0];
            e.target.value = "";
            if (!f) return;
            const n = target(); if (!n) return;
            const reader = new FileReader();
            reader.onload = () => {
                if (window.MF_SET_NODE_IMAGE) window.MF_SET_NODE_IMAGE(n, String(reader.result), "已插入本地图片");
                setTimeout(syncPreview, 80);
            };
            reader.readAsDataURL(f);
        });
        $id("tbp-clear").addEventListener("click", () => {
            const n = target(); if (!n) return;
            window.MF_SET_NODE_IMAGE(n, null);
            syncPreview();
        });
        // 点浮层 / 按钮之外 → 关闭；画布平移缩放 / 窗口变化 → 重新贴按钮
        document.addEventListener("mousedown", (e) => {
            if (pop.style.display !== "block") return;
            if (pop.contains(e.target) || btn.contains(e.target)) return;
            close();
        }, true);
        window.addEventListener("resize", () => { if (pop.style.display === "block") place(); });
        // 切模式 / 功能区最小化会让按钮移位或消失 → 重新贴一次（place() 自己会收起）
        ["btn-mode-mind", "btn-mode-flow", "rb-toggle"].forEach(id => {
            const b = $id(id);
            if (b) b.addEventListener("click", () => {
                if (pop.style.display === "block") setTimeout(place, 80);
            });
        });
        if (window.graph) {
            window.graph.on("translate", () => { if (pop.style.display === "block") place(); });
            window.graph.on("scale", () => { if (pop.style.display === "block") place(); });
        }
        // 选区变化时刷新浮层内容（浮层开着才有意义）
        const prevSelHook = window.MF_ON_SELECTION_CHANGED;
        window.MF_ON_SELECTION_CHANGED = function () {
            if (prevSelHook) prevSelHook();
            if (pop.style.display === "block") syncPreview();
        };
    })();

    // ══════════════ 画布：背景色 + 网格 ══════════════
    // 网格颜色随背景亮度自动切换，避免"浅底看不见网格 / 深底网格太扎眼"
    function isLight(hex) {
        const h = String(hex || "").replace("#", "");
        if (h.length < 6) return false;
        const r = parseInt(h.slice(0, 2), 16), g = parseInt(h.slice(2, 4), 16), b = parseInt(h.slice(4, 6), 16);
        if (isNaN(r) || isNaN(g) || isNaN(b)) return false;
        return (0.299 * r + 0.587 * g + 0.114 * b) > 150;
    }
    function paintGrid(bg) {
        const type = doc().gridType === "mesh" ? "mesh" : "dot";
        const light = isLight(bg);
        if (doc().gridVisible === false) { graph().hideGrid(); return; }
        graph().showGrid();
        graph().drawGrid({
            type: type,
            size: 20,
            args: type === "mesh"
                ? { color: light ? "#E2E8F0" : "#1E293B", thickness: 1 }
                : { color: light ? "#CBD5E1" : "#243046", thickness: 2 }
        });
    }
    window.MF_APPLY_GRID = function () {
        try { paintGrid((doc().baseStyle || {}).bg || "#0A0E1A"); } catch (err) { /* ignoring */ }
    };

    // 让功能区画布控件与 doc 状态一致（打开文档 / 恢复快照后调用）
    window.MF_SYNC_CANVAS_UI = function () {
        const cur = (doc().baseStyle || {}).bg || "#0A0E1A";
        const bgEl = $id("cv-bg");
        if (bgEl) bgEl.value = /^#[0-9a-fA-F]{6}$/.test(cur) ? cur : "#0A0E1A";
        const gb = $id("cv-grid");
        if (gb) gb.classList.toggle("active", doc().gridVisible !== false);
        const gt = $id("cv-grid-type");
        if (gt) gt.value = doc().gridType === "mesh" ? "mesh" : "dot";
        const presets = $id("cv-bg-presets");
        if (presets) {
            Array.prototype.forEach.call(presets.children, el => {
                const c = (el.getAttribute("data-color") || "").toUpperCase();
                el.classList.toggle("active", c === String(cur).toUpperCase());
            });
        }
        window.MF_APPLY_GRID();
    };

    (function initCanvas() {
        const bgEl = $id("cv-bg"), presets = $id("cv-bg-presets");
        const gridBtn = $id("cv-grid"), gridType = $id("cv-grid-type");
        if (!bgEl || !presets) return;

        (window.MF_CANVAS_BG_PRESETS || []).forEach(c => {
            const sw = document.createElement("div");
            sw.className = "cv-sw";
            sw.style.background = c;
            sw.title = c;
            sw.setAttribute("data-color", c);
            sw.addEventListener("click", () => setBg(c));
            presets.appendChild(sw);
        });

        function repaint() {
            if (window.MF_APPLY_BASE_STYLE) window.MF_APPLY_BASE_STYLE();
            else window.MF_APPLY_GRID();
        }
        function setBg(color) {
            window.MF_PUSH_UNDO();
            doc().baseStyle = Object.assign({}, doc().baseStyle || {}, { bg: color });
            repaint();
            window.MF_SYNC_CANVAS_UI();
            window.MF_SCHEDULE_SAVE();
            window.MF_STATUS("画布背景：" + color);
        }
        // 拖取色盘时只做视觉预览（不写数据、不入撤销栈），确认后才落库
        bgEl.addEventListener("input", () => {
            const c = bgEl.value.toUpperCase();
            try { graph().drawBackground({ color: c }); } catch (err) { /* ignoring */ }
            try { paintGrid(c); } catch (err) { /* ignoring */ }
        });
        bgEl.addEventListener("change", () => setBg(bgEl.value.toUpperCase()));

        gridBtn.addEventListener("click", () => {
            window.MF_PUSH_UNDO();
            doc().gridVisible = doc().gridVisible === false;
            // 与设置面板共用同一个状态，否则下次 MF_APPLY_SETTINGS 会把旧值写回来
            doc().settings = Object.assign({}, doc().settings || {}, { gridVisible: doc().gridVisible });
            window.MF_SYNC_CANVAS_UI();
            window.MF_SCHEDULE_SAVE();
            window.MF_STATUS(doc().gridVisible ? "网格已显示" : "网格已隐藏");
        });
        gridType.addEventListener("change", () => {
            window.MF_PUSH_UNDO();
            doc().gridType = gridType.value;
            window.MF_SYNC_CANVAS_UI();
            window.MF_SCHEDULE_SAVE();
            window.MF_STATUS(gridType.value === "mesh" ? "网格：方格" : "网格：点阵");
        });

        try { window.MF_SYNC_CANVAS_UI(); } catch (err) { /* ignoring */ }
    })();
})();
