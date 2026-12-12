// MindFlow - RichText: 双击主题弹出格式工具条 + contenteditable 覆盖层编辑
// data.rich 模型见 2.mindmap.js（richLinesOf）：[{ t, b, i, u, s, c, bg, sz, sup, sub }]
// 本文件只负责"编辑态"：HTML <-> runs 转换、覆盖层定位、工具条命令。
(function () {
    "use strict";

    function graph() { return window.graph; }
    function $id(i) { return document.getElementById(i); }

    const wrap = $id("canvas-wrap");
    const editor = $id("rich-editor");
    const toolbar = $id("rt-toolbar");
    const colorPop = $id("rt-color-pop");
    const bgPop = $id("rt-bg-pop");
    if (!wrap || !editor || !toolbar) return;

    let editing = null;       // 正在编辑的节点
    let snapshot = "";        // 打开时的 innerHTML —— 没改动就不写撤销栈
    let align = "left";       // 节点级对齐
    let savedRange = null;

    // ══════════════ HTML <-> runs ══════════════
    function rgbToHex(c) {
        const m = /rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)/.exec(c || "");
        if (!m) return (c && c !== "transparent") ? c : null;
        return "#" + [1, 2, 3].map(i => (+m[i]).toString(16).padStart(2, "0")).join("").toUpperCase();
    }

    function runsToHtml(runs) {
        const box = document.createElement("div");
        let cur = null, curKey = "";
        (runs || []).forEach(r => {
            const parts = String(r.t == null ? "" : r.t).split("\n");
            parts.forEach((p, i) => {
                if (i > 0) { box.appendChild(document.createElement("br")); cur = null; curKey = ""; }
                if (!p) return;
                const key = [r.b, r.i, r.u, r.s, r.c, r.bg, r.sz, r.sup, r.sub].join("|");
                const plain = !r.b && !r.i && !r.u && !r.s && !r.c && !r.bg && !r.sz && !r.sup && !r.sub;
                if (plain) { box.appendChild(document.createTextNode(p)); cur = null; curKey = ""; return; }
                if (!cur || key !== curKey) {
                    cur = document.createElement("span");
                    if (r.b) cur.style.fontWeight = "700";
                    if (r.i) cur.style.fontStyle = "italic";
                    const deco = [r.u ? "underline" : "", r.s ? "line-through" : ""].filter(Boolean).join(" ");
                    if (deco) cur.style.textDecoration = deco;
                    if (r.c) cur.style.color = r.c;
                    if (r.bg) cur.style.backgroundColor = r.bg;
                    if (r.sup || r.sub) { cur.style.verticalAlign = r.sup ? "super" : "sub"; cur.style.fontSize = "72%"; }
                    else if (r.sz) cur.style.fontSize = r.sz + "px";
                    box.appendChild(cur);
                    curKey = key;
                }
                cur.appendChild(document.createTextNode(p));
            });
        });
        return box.innerHTML;
    }

    function htmlToRuns(root) {
        const out = [];
        function same(a, b) {
            return a.b === b.b && a.i === b.i && a.u === b.u && a.s === b.s &&
                a.c === b.c && a.bg === b.bg && a.sz === b.sz && a.sup === b.sup && a.sub === b.sub;
        }
        function push(t, s) {
            if (!t) return;
            const last = out[out.length - 1];
            if (last && !/\n$/.test(last.t) && same(last, s)) { last.t += t; return; }
            out.push(Object.assign({ t: t }, s));
        }
        function newline() {
            const last = out[out.length - 1];
            if (last && !/\n$/.test(last.t)) last.t += "\n";
        }
        function walk(node, st) {
            if (node.nodeType === 3) { push(node.nodeValue, st); return; }
            if (node.nodeType !== 1) return;
            const tag = node.tagName.toLowerCase();
            if (tag === "br") { newline(); return; }
            const s = Object.assign({}, st);
            if (tag === "b" || tag === "strong") s.b = true;
            if (tag === "i" || tag === "em") s.i = true;
            if (tag === "u") s.u = true;
            if (tag === "s" || tag === "strike" || tag === "del") s.s = true;
            if (tag === "sup") s.sup = true;
            if (tag === "sub") s.sub = true;
            if (tag === "font" && node.getAttribute("color")) s.c = node.getAttribute("color");
            const cs = node.style || {};
            if (cs.fontWeight && (cs.fontWeight === "bold" || parseInt(cs.fontWeight, 10) >= 600)) s.b = true;
            if (cs.fontStyle === "italic") s.i = true;
            const deco = (cs.textDecorationLine || cs.textDecoration || "") + "";
            if (deco.indexOf("underline") >= 0) s.u = true;
            if (deco.indexOf("line-through") >= 0) s.s = true;
            if (cs.color) { const h = rgbToHex(cs.color); if (h) s.c = h; }
            if (cs.backgroundColor && cs.backgroundColor !== "transparent" && cs.backgroundColor !== "rgba(0, 0, 0, 0)")
                s.bg = rgbToHex(cs.backgroundColor);
            if (cs.fontSize && cs.fontSize.indexOf("%") < 0) {
                const px = Math.round(parseFloat(cs.fontSize));
                if (px > 0) s.sz = px;
            }
            if (cs.verticalAlign === "super") s.sup = true;
            if (cs.verticalAlign === "sub") s.sub = true;
            const block = tag === "div" || tag === "p";
            if (block && node.previousSibling) newline();
            Array.prototype.forEach.call(node.childNodes, c => walk(c, s));
            if (block && node.nextSibling) newline();
        }
        Array.prototype.forEach.call(root.childNodes, c => walk(c, {}));
        const cleaned = out.filter(r => r.t.length);
        if (cleaned.length) {
            cleaned[0].t = cleaned[0].t.replace(/^\n+/, "");
            cleaned[cleaned.length - 1].t = cleaned[cleaned.length - 1].t.replace(/\n+$/, "");
        }
        return cleaned.filter(r => r.t.length);
    }

    window.MF_RUNS_TO_HTML = runsToHtml;
    window.MF_HTML_TO_RUNS = htmlToRuns;

    // ══════════════ 覆盖层定位 ══════════════
    function nodeStyle(node) {
        const d = node.getData() || {};
        const depth = window.MF_DEPTH_OF ? window.MF_DEPTH_OF(node) : 0;
        return window.MF_RESOLVED_STYLE
            ? window.MF_RESOLVED_STYLE(d, depth)
            : { fontSize: 14, color: "#E2E8F0", fill: "#16213A", radius: 6 };
    }

    function placeToolbar() {
        if (!editing) { toolbar.style.display = "none"; return; }
        const view = graph().findViewByCell(editing);
        if (!view || !view.container) { toolbar.style.display = "none"; return; }
        toolbar.style.display = "flex";
        const r = view.container.getBoundingClientRect();
        const tw = toolbar.offsetWidth || 400;
        const th = toolbar.offsetHeight || 34;
        let left = r.left + r.width / 2 - tw / 2;
        left = Math.max(4, Math.min(Math.max(4, window.innerWidth - tw - 4), left));
        let top = r.top - th - 10;
        if (top < 4) top = r.bottom + 10;
        toolbar.style.left = Math.round(left) + "px";
        toolbar.style.top = Math.round(top) + "px";
    }

    function saveRange() {
        const sel = window.getSelection();
        if (sel && sel.rangeCount && sel.anchorNode && editor.contains(sel.anchorNode)) {
            savedRange = sel.getRangeAt(0).cloneRange();
        }
    }
    function restoreRange() {
        editor.focus();
        if (!savedRange) return;
        try {
            const sel = window.getSelection();
            sel.removeAllRanges();
            sel.addRange(savedRange);
        } catch (err) { /* ignoring */ }
    }

    // ══════════════ 打开 / 提交 / 取消 ══════════════
    window.MF_OPEN_RICH = function (node) {
        if (!node || !node.isNode || !node.isNode()) return;
        if (editing && editing.id === node.id) return;
        commit();
        const view = graph().findViewByCell(node);
        if (!view || !view.container) return;
        const d = node.getData() || {};
        const st = nodeStyle(node);
        const depth = window.MF_DEPTH_OF ? window.MF_DEPTH_OF(node) : 0;
        const r = view.container.getBoundingClientRect();
        const wr = wrap.getBoundingClientRect();
        const zoom = graph().zoom() || 1;
        const runs = (Array.isArray(d.rich) && d.rich.length) ? d.rich : [{ t: d.text || "" }];
        align = d.richAlign === "center" || d.richAlign === "right"
            ? d.richAlign : (depth === 0 ? "center" : "left");

        editing = node;
        editor.style.display = "block";
        editor.style.left = Math.round(r.left - wr.left) + "px";
        editor.style.top = Math.round(r.top - wr.top) + "px";
        editor.style.width = Math.max(60, Math.round(r.width)) + "px";
        editor.style.minHeight = Math.max(28, Math.round(r.height)) + "px";
        editor.style.fontSize = Math.round(st.fontSize * zoom) + "px";
        editor.style.color = st.color;
        editor.style.background = (!st.fill || st.fill === "transparent") ? "#16213A" : st.fill;
        editor.style.borderRadius = Math.round((st.radius || 6) * zoom) + "px";
        editor.style.textAlign = align;
        editor.innerHTML = runsToHtml(runs);
        // 设置项「文本编辑实时渲染效果」：关闭时编辑态只显示纯文本观感（格式仍会被记录）
        editor.classList.toggle("no-live", !!(window.MF_S && window.MF_S("liveRender") === false));
        snapshot = editor.innerHTML;
        placeToolbar();
        editor.focus();
        const sel = window.getSelection();
        if (sel) {
            const range = document.createRange();
            range.selectNodeContents(editor);
            sel.removeAllRanges();
            sel.addRange(range);
            savedRange = range.cloneRange();
        }
        sync();
        window.MF_STATUS("编辑主题：选中文字后用上方工具条设格式（Enter 完成 · Shift+Enter 换行 · Esc 取消）");
    };

    // ══════════════ 键盘直接输入即改名（设置项「键盘输入时自动进入文本编辑」） ══════════════
    // 选中主题后敲入一个字符 → 用该字符作为初始内容打开编辑器（提交即覆盖，取消则原样保留）
    function escapeHtml(s) {
        return String(s == null ? "" : s)
            .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
    }
    window.MF_OPEN_RICH_TYPE = function (node, ch) {
        if (ch === undefined || ch === null || ch === "") { if (node) window.MF_OPEN_RICH(node); return; }
        window.MF_OPEN_RICH(node);
        if (!editing || editing.id !== node.id) return;
        editor.innerHTML = escapeHtml(ch);
        snapshot = "";                       // 视为已改动 → 提交时一定写回
        editor.focus();
        try {
            const range = document.createRange();
            range.selectNodeContents(editor);
            range.collapse(false);           // 光标落在字符之后
            const sel = window.getSelection();
            sel.removeAllRanges();
            sel.addRange(range);
            savedRange = range.cloneRange();
        } catch (err) { /* ignoring */ }
    };

    function commit() {
        if (!editing) return;
        const node = editing;
        editing = null;
        editor.style.display = "none";
        toolbar.style.display = "none";
        hidePops();
        if (editor.innerHTML === snapshot) { editor.innerHTML = ""; return; }
        const runs = htmlToRuns(editor);
        const plain = runs.map(r => r.t).join("").replace(/\n+/g, " ").replace(/\s+/g, " ").trim();
        editor.innerHTML = "";
        window.MF_SET_NODE_CONTENT(node, {
            rich: runs.length ? runs : null,
            text: runs.length ? plain : "",
            richAlign: align
        });
        if (window.MF_ON_SELECTION_CHANGED) window.MF_ON_SELECTION_CHANGED();
    }

    function cancel() {
        if (!editing) return;
        editing = null;
        editor.style.display = "none";
        toolbar.style.display = "none";
        editor.innerHTML = "";
        hidePops();
    }
    window.MF_CLOSE_RICH = function (commitIt) { commitIt ? commit() : cancel(); };
    window.MF_RICH_IS_EDITING = function () { return !!editing; };

    // ══════════════ 工具条命令 ══════════════
    function sync() {
        ["bold", "italic", "underline", "strikeThrough", "superscript", "subscript"].forEach(c => {
            const btn = toolbar.querySelector('[data-cmd="' + c + '"]');
            if (!btn) return;
            let on = false;
            try { on = document.queryCommandState(c); } catch (err) { /* ignoring */ }
            btn.classList.toggle("active", !!on);
        });
    }
    function exec(cmd, val) {
        restoreRange();
        try { document.execCommand(cmd, false, val == null ? null : val); } catch (err) { /* ignoring */ }
        saveRange();
        sync();
    }

    toolbar.querySelectorAll("[data-cmd]").forEach(btn => {
        btn.addEventListener("click", () => exec(btn.getAttribute("data-cmd")));
    });

    // 点工具条时不要丢掉编辑器里的选区（select 除外，它需要自己获得焦点）
    toolbar.addEventListener("mousedown", (e) => {
        saveRange();
        if (e.target.tagName === "SELECT") return;
        e.preventDefault();
    });

    $id("rt-size").addEventListener("change", (e) => {
        const v = e.target.value;
        e.target.value = "";
        if (!v) return;
        restoreRange();
        try { document.execCommand("fontSize", false, "7"); } catch (err) { /* ignoring */ }
        Array.prototype.forEach.call(editor.querySelectorAll('font[size="7"]'), f => {
            f.removeAttribute("size");
            f.style.fontSize = v + "px";
        });
        saveRange();
        sync();
        placeToolbar();
    });

    $id("rt-align").addEventListener("click", () => {
        align = align === "left" ? "center" : align === "center" ? "right" : "left";
        editor.style.textAlign = align;
        window.MF_STATUS("对齐：" + (align === "left" ? "左" : align === "center" ? "居中" : "右"));
    });

    $id("rt-clear").addEventListener("click", () => {
        restoreRange();
        try { document.execCommand("removeFormat"); } catch (err) { /* ignoring */ }
        // removeFormat 清不掉的（背景色 / 字号 / 上下标）手工清
        Array.prototype.forEach.call(editor.querySelectorAll("span, font"), el => {
            el.style.background = "";
            el.style.backgroundColor = "";
            el.style.fontSize = "";
            el.style.verticalAlign = "";
            if (el.tagName === "FONT") el.removeAttribute("color");
            if (!el.getAttribute("style")) el.removeAttribute("style");
        });
        saveRange();
        sync();
        window.MF_STATUS("已清除选中文字的格式");
    });

    // ── 颜色弹层 ──
    function hidePops() {
        if (colorPop) colorPop.style.display = "none";
        if (bgPop) bgPop.style.display = "none";
    }
    function buildPop(pop, onPick) {
        pop.innerHTML = "";
        const clear = document.createElement("div");
        clear.className = "rt-sw rt-sw-clear";
        clear.textContent = "✕";
        clear.title = "清除";
        clear.addEventListener("click", () => onPick(null));
        pop.appendChild(clear);
        (window.MF_PALETTE || []).forEach(c => {
            const sw = document.createElement("div");
            sw.className = "rt-sw";
            sw.style.background = c;
            sw.title = c;
            sw.addEventListener("click", () => onPick(c));
            pop.appendChild(sw);
        });
    }
    function showPop(pop, btn) {
        const open = pop.style.display === "flex";
        hidePops();
        if (open) return;
        const r = btn.getBoundingClientRect();
        pop.style.display = "flex";
        pop.style.left = Math.round(r.left) + "px";
        pop.style.top = Math.round(r.bottom + 6) + "px";
    }
    if (colorPop && bgPop) {
        buildPop(colorPop, (c) => {
            exec("foreColor", c || "inherit");
            window.MF_STATUS(c ? ("文字颜色 " + c) : "已清除文字颜色");
        });
        buildPop(bgPop, (c) => {
            if (c) exec("hiliteColor", c);
            else {
                exec("hiliteColor", "transparent");
            }
            window.MF_STATUS(c ? ("背景颜色 " + c) : "已清除背景颜色");
        });
        $id("rt-color").addEventListener("click", () => showPop(colorPop, $id("rt-color")));
        $id("rt-bg").addEventListener("click", () => showPop(bgPop, $id("rt-bg")));
    }

    // ══════════════ 编辑器事件 ══════════════
    editor.addEventListener("keydown", (e) => {
        e.stopPropagation();
        if (e.key === "Escape") { e.preventDefault(); cancel(); return; }
        if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); commit(); return; }
    });
    editor.addEventListener("keyup", saveRange);
    editor.addEventListener("mouseup", saveRange);
    editor.addEventListener("input", () => { saveRange(); });
    editor.addEventListener("paste", (e) => {
        e.preventDefault();
        const txt = (e.clipboardData || window.clipboardData).getData("text/plain") || "";
        try { document.execCommand("insertText", false, txt); } catch (err) { /* ignoring */ }
    });
    editor.addEventListener("mousedown", (e) => e.stopPropagation());

    document.addEventListener("selectionchange", () => {
        if (!editing) return;
        const sel = window.getSelection();
        if (sel && sel.anchorNode && editor.contains(sel.anchorNode)) { saveRange(); sync(); }
    });

    // 点编辑器 / 工具条之外 → 提交（capture 阶段，先于画布本身的事件）
    document.addEventListener("mousedown", (e) => {
        if (!editing) return;
        const t = e.target;
        if (editor.contains(t) || toolbar.contains(t)) return;
        if (t && t.closest && t.closest(".rt-pop")) return;
        commit();
    }, true);

    // 画布缩放 / 平移后重新对齐覆盖层
    if (graph()) {
        graph().on("scale", () => { if (editing) repaint(); });
        graph().on("translate", () => { if (editing) repaint(); });
    }
    function repaint() {
        const node = editing;
        if (!node) return;
        const view = graph().findViewByCell(node);
        if (!view || !view.container) { commit(); return; }
        const r = view.container.getBoundingClientRect();
        const wr = wrap.getBoundingClientRect();
        const zoom = graph().zoom() || 1;
        const st = nodeStyle(node);
        editor.style.left = Math.round(r.left - wr.left) + "px";
        editor.style.top = Math.round(r.top - wr.top) + "px";
        editor.style.width = Math.max(60, Math.round(r.width)) + "px";
        editor.style.minHeight = Math.max(28, Math.round(r.height)) + "px";
        editor.style.fontSize = Math.round(st.fontSize * zoom) + "px";
        placeToolbar();
    }
    window.MF_RICH_REPAINT = repaint;
})();
