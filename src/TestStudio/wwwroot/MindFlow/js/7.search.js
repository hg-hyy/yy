// MindFlow - Search: 主题搜索（实时高亮 + 上/下一个定位，支持自动展开祖先）
(function () {
    "use strict";

    function graph() { return window.graph; }
    function $id(i) { return document.getElementById(i); }

    const input = $id("mf-search");
    const countEl = $id("search-count");
    if (!input) return;

    let hits = [];
    let idx = -1;

    function allMindNodes() {
        return graph().getNodes().filter(n => {
            const d = n.getData() || {};
            return d.kind === "mind" && !d.foldedHidden;
        });
    }

    function isVisible(n) {
        return !(window.MF_IS_NODE_HIDDEN && window.MF_IS_NODE_HIDDEN(n));
    }

    function clearMarks() {
        graph().getNodes().forEach(n => {
            const v = graph().findViewByCell(n);
            if (v && v.container) v.container.classList.remove("mf-search-hit", "mf-search-cur");
        });
    }

    function paintMarks() {
        clearMarks();
        hits.forEach((n, i) => {
            const v = graph().findViewByCell(n);
            if (!v || !v.container) return;
            v.container.classList.add("mf-search-hit");
            if (i === idx) v.container.classList.add("mf-search-cur");
        });
    }

    // 命中被折叠隐藏的节点时，自动展开它的祖先链
    function expandAncestors(node) {
        let changed = false;
        let pid = (node.getData() || {}).parentId;
        while (pid) {
            const p = graph().getCellById(pid);
            if (!p) break;
            const pd = p.getData() || {};
            if (pd.folded) {
                p.setData(Object.assign({}, pd, { folded: false }), { overwrite: true });
                changed = true;
            }
            pid = pd.parentId;
        }
        if (!changed) return;
        if (window.MF_APPLY_FOLD_VISIBILITY) window.MF_APPLY_FOLD_VISIBILITY();
        if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
        if (window.MF_REFRESH_FOLD_BADGES) window.MF_REFRESH_FOLD_BADGES();
        if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
        window.MF_SCHEDULE_SAVE();
    }

    function centerOn(node) {
        const p = node.getPosition(), s = node.getSize();
        try {
            if (typeof graph().centerPoint === "function") {
                graph().centerPoint(p.x + s.width / 2, p.y + s.height / 2);
                return;
            }
            if (typeof graph().centerCell === "function") { graph().centerCell(node); return; }
        } catch (err) { /* ignoring */ }
    }

    function updateCount() {
        if (!countEl) return;
        countEl.textContent = hits.length ? ((idx + 1) + "/" + hits.length) : "0/0";
        countEl.classList.toggle("no-hit", hits.length === 0 && !!input.value.trim());
    }

    function run(keepIndex) {
        const kw = input.value.trim();
        clearMarks();
        if (!kw) { hits = []; idx = -1; updateCount(); return; }
        const lower = kw.toLowerCase();
        hits = allMindNodes().filter(n => String((n.getData() || {}).text || "").toLowerCase().indexOf(lower) >= 0);
        idx = hits.length ? 0 : -1;
        if (keepIndex && hits.length && idx >= 0) { /* 保持首个 */ }
        paintMarks();
        updateCount();
        if (!hits.length) window.MF_STATUS("没有匹配的主题");
        else { window.MF_STATUS("找到 " + hits.length + " 个匹配主题（Enter 下一个）"); }
    }

    function jump(step) {
        if (!hits.length) return;
        idx = (idx + step + hits.length) % hits.length;
        const node = hits[idx];
        expandAncestors(node);
        paintMarks();
        centerOn(node);
        if (window.MF_SELECT_ONLY) window.MF_SELECT_ONLY(node);
        updateCount();
        window.MF_STATUS("第 " + (idx + 1) + "/" + hits.length + " 个：「" + String((node.getData() || {}).text || "") + "」");
    }

    function clearAll() {
        input.value = "";
        hits = [];
        idx = -1;
        clearMarks();
        updateCount();
    }
    window.MF_SEARCH_CLEAR = clearAll;
    window.MF_SEARCH_RUN = run;
    window.MF_SEARCH_JUMP = jump;
    window.MF_SEARCH_HITS = function () { return hits.slice(); };

    input.addEventListener("input", () => run(false));
    input.addEventListener("keydown", (e) => {
        e.stopPropagation();
        if (e.key === "Enter") { e.preventDefault(); jump(e.shiftKey ? -1 : 1); }
        else if (e.key === "Escape") { e.preventDefault(); clearAll(); input.blur(); }
    });

    const prev = $id("search-prev"), next = $id("search-next");
    if (prev) prev.addEventListener("click", () => jump(-1));
    if (next) next.addEventListener("click", () => jump(1));

    document.addEventListener("keydown", (e) => {
        const ctrl = e.ctrlKey || e.metaKey;
        if (ctrl && (e.key === "f" || e.key === "F")) {
            e.preventDefault();
            input.focus();
            input.select();
        }
    });

    // 数据变化（布局/折叠/编辑）后重置命中态，避免残留高亮
    window.MF_SEARCH_REFRESH_MARKS = function () { if (input.value.trim()) run(true); };
    updateCount();
})();
