// ═══════════════════════════════════════════════════════════════
// 13.doctabs.js —— 文档页签栏（ribbon 下方）
// 一张画布同时开多份 MindFlow 文档：页签 = 一份文档（按 mfDoc.id 认），
// 各自带撤销栈与视图位置；切换 = 先收当前、再灌目标。
// 右键出「关闭左侧 / 关闭右侧 / 关闭所有」，双击空白处按当前模式新建。
// 宿主 loadDoc 与看图壳导入都走 restoreGraph → MF_TABS_ON_RESTORE 归位，
// 所以本层不需要改 .mindflow.json 的格式，也不碰渲染管线。
// ═══════════════════════════════════════════════════════════════
(function () {
    "use strict";

    const g = window.graph;
    const doc = window.MF_DOC;
    const bar = document.getElementById("doc-tabs");
    const list = document.getElementById("doc-tab-list");
    if (!g || !doc || !bar || !list) return;

    /** @type {{id:string,title:string,data:Object|null,hist:Object|null,view:Object|null,dirty:boolean}[]} */
    const tabs = [];
    let active = -1;
    let swapping = false;       // 切换 / 归位过程中屏蔽钩子回灌
    let pendingHostId = null;   // 宿主 loadDoc 预登记的文档 id（见下方 dispatchHostMessage 包装）

    const $ = (id) => document.getElementById(id);

    // ────────────────── 画布 ↔ 页签 ──────────────────
    function liveData() {
        try { return window.MF_SERIALIZE ? window.MF_SERIALIZE() : null; }
        catch (err) { return null; }
    }
    function liveId() {
        const d = liveData();
        return (d && d.mfDoc && d.mfDoc.id) || doc.id;
    }
    function liveView() {
        try { const t = g.translate(); return { sx: g.zoom(), tx: t.tx, ty: t.ty }; }
        catch (err) { return null; }
    }
    function applyView(v) {
        if (!v) return;
        try {
            g.zoomTo(v.sx);
            if (typeof g.setTranslation === "function") g.setTranslation(v.tx, v.ty);
            else g.translate(v.tx, v.ty);
        } catch (err) { /* 视图位置尽力恢复，量不到就算了 */ }
    }
    function takeHist() { return window.MF_TAKE_HISTORY ? window.MF_TAKE_HISTORY() : null; }
    function giveHist(h) { if (window.MF_GIVE_HISTORY) window.MF_GIVE_HISTORY(h); }
    function indexOfId(id) {
        for (let i = 0; i < tabs.length; i++) if (tabs[i].id === id) return i;
        return -1;
    }

    /** 空档：还没收过内容也没改过 —— 外来文档应当接管它，而不是另开一页签 */
    function isPristine(i) {
        const t = tabs[i];
        return !!t && t.data === null && !t.dirty;
    }

    /** 把画布现状收进当前页签（切走 / 关闭 / 外部换血前都要先做，改动才不会丢） */
    function store(i) {
        const t = tabs[i];
        if (!t || i !== active || isPristine(i)) return;
        const d = liveData();
        if (d) { t.data = d; t.title = doc.title || t.title; }
        t.hist = takeHist();
        t.view = liveView();
    }

    // ────────────────── 切换 / 新建 / 关闭 ──────────────────
    function activate(i) {
        if (i === active || !tabs[i]) return;
        store(active);
        const t = tabs[i];
        swapping = true;
        try {
            active = i;
            giveHist(t.hist);
            window.MF_RESTORE(t.data || { cells: [], mfDoc: { id: t.id, title: t.title, mode: doc.mode } });
            applyView(t.view);
            if (window.MF_CLEAR_SELECTION) window.MF_CLEAR_SELECTION();
        } catch (err) {
            MF_STATUS("切换失败：" + err.message);
        } finally {
            swapping = false;
        }
        render();
        MF_STATUS(t.title + "（" + (t.dirty ? "有未保存改动" : "已保存") + "）");
    }

    function newTab(mode) {
        store(active);
        const m = mode === "flow" || mode === "mind" ? mode : doc.mode;
        const t = { id: doc.id, title: doc.title, data: null, hist: null, view: liveView(), dirty: false };
        tabs.push(t);
        active = tabs.length - 1;
        swapping = true;
        try {
            giveHist(null);
            window.MF_NEW_DOC(m);   // 换新 id、清画布、切模式（mind 会补中心主题）
        } finally {
            swapping = false;
        }
        t.id = doc.id;
        t.title = doc.title;
        t.hist = takeHist();
        render();
        return t;
    }

    /** 批量关闭：一次确认（多个页签逐个弹确认太吵），关闭态由调用方给索引 */
    function closeMany(indices) {
        const set = new Set(indices.filter(i => i >= 0 && i < tabs.length));
        if (!set.size) return;
        const dirty = [...set].filter(i => tabs[i].dirty).length;
        if (dirty && !window.confirm("关闭这 " + set.size + " 个页签？其中 " + dirty + " 个有未保存改动，关掉就丢。")) return;

        const wasActive = active;
        if (set.has(wasActive)) store(wasActive);
        const removedBefore = [...set].filter(i => i < wasActive).length;
        for (let i = tabs.length - 1; i >= 0; i--) if (set.has(i)) tabs.splice(i, 1);

        if (!tabs.length) { newTab(); return; }
        if (set.has(wasActive)) {
            active = -1;
            activate(Math.min(wasActive - removedBefore, tabs.length - 1));
        } else {
            active = wasActive - removedBefore;
            render();
        }
    }

    // ────────────────── 右键菜单 ──────────────────
    let menu = null;
    function closeMenu() {
        if (menu) menu.style.display = "none";
    }
    function openMenu(x, y, i) {
        if (!menu) {
            menu = document.createElement("div");
            menu.id = "dt-menu";
            document.body.appendChild(menu);
            document.addEventListener("mousedown", (e) => { if (menu && !menu.contains(e.target)) closeMenu(); }, true);
            window.addEventListener("blur", closeMenu);
            document.addEventListener("keydown", (e) => { if (e.key === "Escape") closeMenu(); }, true);
        }
        menu.textContent = "";
        const items = [
            ["关闭左侧", i > 0, () => closeMany(Array.from({ length: i }, (_, k) => k))],
            ["关闭右侧", i < tabs.length - 1, () => closeMany(Array.from({ length: tabs.length - 1 - i }, (_, k) => i + 1 + k))],
            ["关闭所有", tabs.length > 0, () => closeMany(tabs.map((_, k) => k))],
        ];
        items.forEach(([label, enabled, fn]) => {
            const it = document.createElement("div");
            it.className = "dtm-item" + (enabled ? "" : " disabled");
            it.textContent = label;
            if (enabled) it.addEventListener("click", () => { closeMenu(); fn(); });
            menu.appendChild(it);
        });
        menu.style.display = "block";
        const r = menu.getBoundingClientRect();
        menu.style.left = Math.max(4, Math.min(x, window.innerWidth - r.width - 6)) + "px";
        menu.style.top = Math.max(4, Math.min(y, window.innerHeight - r.height - 6)) + "px";
    }

    // ────────────────── 渲染 ──────────────────
    function render() {
        list.textContent = "";
        tabs.forEach((t, i) => {
            const el = document.createElement("div");
            el.className = "dt-tab" + (i === active ? " active" : "") + (t.dirty ? " dirty" : "");
            el.title = t.title + (t.dirty ? " · 有未保存改动" : "") + "（右键可批量关闭）";

            const name = document.createElement("span");
            name.className = "dt-name";
            name.textContent = t.title || "未命名";

            const x = document.createElement("button");
            x.className = "dt-x";
            x.type = "button";
            x.textContent = "×";
            x.title = "关闭页签";
            x.addEventListener("click", (e) => { e.stopPropagation(); closeMany([i]); });

            el.appendChild(name);
            el.appendChild(x);
            el.addEventListener("click", () => activate(i));
            el.addEventListener("contextmenu", (e) => { e.preventDefault(); openMenu(e.clientX, e.clientY, i); });
            list.appendChild(el);
        });
        const a = list.children[active];
        if (a && a.scrollIntoView) {
            try { a.scrollIntoView({ block: "nearest", inline: "nearest" }); } catch (err) { /* 老浏览器忽略 */ }
        }
    }

    // 多图时页签栏横向滚动：竖向滚轮挪到横向，免得右侧页签点不到
    list.addEventListener("wheel", (e) => {
        if (list.scrollWidth <= list.clientWidth) return;
        e.preventDefault();
        list.scrollLeft += (e.deltaY || e.deltaX);
    }, { passive: false });

    // 双击空白处新建（双击页签本体是切换；双击 ＋ 由它自己的 click 处理）
    bar.addEventListener("dblclick", (e) => {
        if (e.target.closest(".dt-tab, button")) return;
        newTab();
    });
    const btnNew = $("doc-tab-new");
    if (btnNew) btnNew.addEventListener("click", () => newTab());

    // ────────────────── 与产品核心的接缝 ──────────────────
    window.MF_TABS_CAPTURE = function () { store(active); };
    window.MF_TAB_SYNC = function () {
        const t = tabs[active];
        if (!t || t.title === doc.title) return;
        // restoreGraph 里 refreshCounts 跑在页签归位之前：此时画布可能已经是外来文档，
        // 而 active 还停在上一张页签上，不拦住就会把别人的标题写进旧页签。
        if (swapping || pendingHostId || doc.id !== t.id) return;
        t.title = doc.title || t.title;
        render();
    };
    window.MF_TAB_MARK_DIRTY = function () {
        if (swapping) return;      // 切换 / 新建过程中的 scheduleSave 不算用户改动
        const t = tabs[active];
        if (!t || t.dirty) return;
        t.dirty = true;
        render();
    };
    window.MF_TAB_MARK_CLEAN = function () {
        const t = tabs[active];
        if (!t || !t.dirty) return;
        t.dirty = false;
        render();
    };

    // 整档换血（宿主 loadDoc / 看图壳导入 / 撤销重做）后把画布认给正确的页签。
    // 规则：id 相同就地收；id 不同且当前页签还是空的（起始页签）就地接管；
    //       否则给它开一个新页签 —— 这样产品里双击打开第二个文件不会顶掉第一张图。
    window.MF_TABS_ON_RESTORE = function () {
        if (swapping) return;
        const id = pendingHostId || liveId();
        pendingHostId = null;
        const live = liveData();
        const cur = tabs[active];
        const at = indexOfId(id);

        if (at < 0 && cur && cur.data === null && !cur.dirty) {
            giveHist(null);          // 载入点之前不留撤销：Ctrl+Z 不该把刚打开的整张图撤没
            cur.id = id;
            cur.title = doc.title;
            cur.data = live;
            cur.hist = takeHist();
            render();
            return;
        }
        if (at < 0) {
            // 注意：此处绝不能再 store(active) —— 画布上已经是进来的那份文档了，
            // 收下去会把「上一张图」覆盖成新内容。收档只发生在换血之前
            // （宿主 loadDoc 走 dispatchHostMessage 包装，看图壳走 MF_TABS_CAPTURE）。
            tabs.push({ id: id, title: doc.title, data: live, hist: null, view: liveView(), dirty: false });
            active = tabs.length - 1;
            giveHist(null);          // 新页签不背上一张图的撤销栈
            tabs[active].hist = takeHist();
            render();
            return;
        }
        active = at;
        tabs[at].data = live;
        tabs[at].title = doc.title;
        tabs[at].hist = takeHist();
        render();
    };

    // 撤销 / 重做属于「本页签内部的历史」：屏蔽页签归位，免得恢复旧快照时被当成外来文档另开一页签。
    ["undo", "redo"].forEach((name) => {
        const orig = window[name];
        if (typeof orig !== "function") return;
        window[name] = function () {
            if (swapping) return orig.apply(this, arguments);
            const before = JSON.stringify(liveData());
            swapping = true;
            try { orig.apply(this, arguments); } finally { swapping = false; }
            if (JSON.stringify(liveData()) !== before) {
                store(active);
                window.MF_TAB_MARK_DIRTY();
            }
        };
    });

    // 宿主推文档进来：先收好当前页签，再让核心换画布（否则手上的改动会被顶没）。
    // 预登记文档 id，供 MF_TABS_ON_RESTORE 判断「接管 / 就地收 / 另开一页签」。
    const origDispatch = window.dispatchHostMessage;
    window.dispatchHostMessage = function (payload) {
        if (payload && payload.type === "loadDoc" && payload.json) {
            store(active);
            try {
                const j = typeof payload.json === "string" ? JSON.parse(payload.json) : payload.json;
                pendingHostId = (j && j.mfDoc && j.mfDoc.id) || null;
            } catch (err) { pendingHostId = null; }
        }
        return origDispatch ? origDispatch.apply(this, arguments) : undefined;
    };

    // ────────────────── 开局 ──────────────────
    tabs.push({ id: doc.id, title: doc.title, data: null, hist: null, view: liveView(), dirty: false });
    active = 0;
    render();

    // 无头自检 / 宿主注入用
    window.MF_TABS_STATUS = function () {
        return {
            total: tabs.length, index: active,
            titles: tabs.map(t => t.title), dirty: tabs.map(t => t.dirty),
            ids: tabs.map(t => t.id), cells: tabs.map(t => (t.data && t.data.cells ? t.data.cells.length : -1)),
            activeId: active >= 0 ? tabs[active].id : null,
        };
    };
    window.MF_TABS_NEW = newTab;
    window.MF_TABS_ACTIVATE = activate;
    window.MF_TABS_CLOSE = (i) => closeMany([i]);
})();
