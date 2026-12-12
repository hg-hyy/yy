// ═══════════════════════════════════════════════════════════════
// 12.viewer.js —— 看图 / 改图壳（index.html?view=1）
// 产品前端 1.core…11.arch 原样加载（渲染与交互和产品 100% 同源），本层只做
// 三件事：① 套上「顶栏 + 文档列表」外壳 ② 把 .mindflow.json 灌进画布
// ③ 改完的活文档能下载或推回产品。不带 ?view=1 时整个文件直接 return，
// 产品行为零变化。
// ★ 这里**不加只读锁**：浏览器里就该和 studio 一样能拖拽、连线和改字，
//   保存走产品自己的通道（无宿主时自动退化成下载，见 1.core.js 的 doSave）。
// ═══════════════════════════════════════════════════════════════
(function () {
    "use strict";

    if (!document.documentElement.classList.contains("mf-viewer")) return;

    const g = window.graph;
    if (!g) return;                     // 前端结构异常，宁可不套外壳也不要报错

    const $ = (id) => document.getElementById(id);
    const params = new URLSearchParams(location.search);

    /** 会话内的文档列表（壳本身不落盘：保存交给产品或浏览器下载） */
    const docs = [];
    let cur = -1;
    let knownIds = new Set();       // 当前文档的 cell id，用来识别"产品自补的外来"节点
    let guardUntil = Date.now() + 2500;   // 只在此窗口内拦外来 cell（见 cell:added）


    // ────────────────── 外壳 ──────────────────

    function make(tag, attrs, kids) {
        const n = document.createElement(tag);
        for (const k in attrs || {}) {
            if (k === "class") n.className = attrs[k];
            else if (k === "text") n.textContent = attrs[k];
            else if (k.startsWith("on")) n.addEventListener(k.slice(2), attrs[k]);
            else if (attrs[k] !== null && attrs[k] !== undefined) n.setAttribute(k, attrs[k]);
        }
        (Array.isArray(kids) ? kids : kids ? [kids] : []).forEach((c) => c && n.appendChild(c));
        return n;
    }

    const bar = make("div", { id: "vwr-bar" });
    bar.appendChild(make("span", { class: "vwr-brand", text: "MindFlow 看图" }));
    bar.appendChild(make("span", { class: "vwr-badge edit", text: "可直接编辑" }));
    bar.appendChild(make("span", { id: "vwr-title", text: "未导入文档" }));
    bar.appendChild(make("span", { class: "vwr-spacer" }));

    const fileInput = make("input", { id: "vwr-file", type: "file", accept: ".json,application/json", multiple: "", hidden: "" });
    const btn = (id, label, onClick, cls) => {
        const b = make("button", { id: id, class: "vwr-btn" + (cls ? " " + cls : ""), type: "button", text: label });
        b.addEventListener("click", onClick);
        return b;
    };
    const idx = make("span", { id: "vwr-idx", class: "vwr-ind", text: "—" });
    const zoomInd = make("span", { id: "vwr-zoom", class: "vwr-ind", text: "100%" });

    bar.appendChild(btn("vwr-import", "导入 .mindflow.json", () => fileInput.click(), "primary"));
    bar.appendChild(make("span", { class: "vwr-sep" }));
    bar.appendChild(btn("vwr-prev", "‹", () => step(-1), "icon"));
    bar.appendChild(idx);
    bar.appendChild(btn("vwr-next", "›", () => step(1), "icon"));
    bar.appendChild(make("span", { class: "vwr-sep" }));
    bar.appendChild(btn("vwr-zout", "−", () => zoomBy(-0.1), "icon"));
    bar.appendChild(zoomInd);
    bar.appendChild(btn("vwr-zin", "＋", () => zoomBy(0.1), "icon"));
    bar.appendChild(btn("vwr-fit", "适应", fit));
    bar.appendChild(btn("vwr-actual", "100%", actual));
    bar.appendChild(make("span", { class: "vwr-sep" }));
    const btnDown = btn("vwr-download", "下载 JSON", downloadCurrent);
    bar.appendChild(btnDown);
    // 「送到产品画布」只在被产品的 MindFlowApiServer 托管时出现（probeHost 决定显隐）
    const btnEdit = btn("vwr-edit", "送到产品画布", pushToHost);
    btnEdit.hidden = true;
    bar.appendChild(btnEdit);
    bar.appendChild(btn("vwr-clear", "清空", clearAll));

    const side = make("aside", { id: "vwr-side" }, [
        make("div", { class: "vwr-side-head", text: "本次会话导入" }),
        make("div", { id: "vwr-list" }),
    ]);
    const main = make("div", { id: "vwr-main" });

    // 画布整体搬进 #vwr-main 与侧栏并排：元素本身不动，X6 与它的 ResizeObserver
    // 只认 #canvas-wrap 的实时尺寸，搬家后自动跟手。
    document.body.insertBefore(main, $("canvas-wrap"));
    main.appendChild(side);
    main.appendChild($("canvas-wrap"));
    document.body.insertBefore(bar, document.body.firstChild);
    document.body.appendChild(fileInput);

    const empty = make("div", { id: "vwr-empty" }, [
        make("div", { class: "ve-icon", text: "🗂" }),
        make("h2", { text: "把 .mindflow.json 拖进来" }),
        make("p", { text: "或" }),
        btn("vwr-import-2", "选择文件…", () => fileInput.click(), "primary"),
        make("p", { class: "ve-dim", text: "技能产物 / 产品保存的 MindFlow 文档都可直接打开（可多选）" }),
        make("p", { class: "ve-dim", text: "打开后就是编辑态：拖拽、连线、改字和产品里一致" }),
    ]);
    $("canvas-wrap").appendChild(empty);

    const drop = make("div", { id: "vwr-drop", text: "松开鼠标，导入文档", hidden: "" });
    $("canvas-wrap").appendChild(drop);

    // 产品自带的「新建」空文档在看图器里没意义，开局就是空画布 + 空状态
    clearCells();

    // 存档常把功能区收起（截图更干净），但在改图壳里功能区就是唯一工具栏，
    // 收着等于「没有工具栏」。开局一律展开；用户自己按过 ⌃ 之后本会话不再插手。
    let ribbonUserChoice = false;
    const rbToggle = document.getElementById("rb-toggle");
    if (rbToggle) rbToggle.addEventListener("click", () => { ribbonUserChoice = true; });

    // ────────────────── 键盘：只加壳的便利键 ──────────────────
    // 本壳不锁交互，产品快捷键（删除 / 撤销 / Ctrl+S / 打字即编辑）一律原样透传，
    // 这里只在「非输入态、无修饰键」时接管几个浏览键，其余不 preventDefault。
    function inField(target) {
        if (!target || !target.closest) return false;
        return !!target.closest(
            "#vwr-bar, #vwr-side, input, textarea, select, [contenteditable], " +
            "#text-editor, #rich-editor, #sum-editor");
    }
    document.addEventListener("keydown", (e) => {
        if (e.ctrlKey || e.metaKey || e.altKey || inField(e.target)) return;
        const k = e.key || "";
        if (k === "ArrowLeft") { step(-1); e.preventDefault(); }
        else if (k === "ArrowRight") { step(1); e.preventDefault(); }
        else if (k === "+" || k === "=") zoomBy(0.1);
        else if (k === "-" || k === "_") zoomBy(-0.1);
        else if (k === "0") fit();
    });

    // ────────────────── 视图控制 ──────────────────
    // 容器尺寸为 0（窗口未就绪 / 隐藏宿主）时 zoomToFit 会把图缩到 1%，所以先量容器，
    // 没尺寸就稍后重试 —— 导入顺序、WebView 首屏布局都不该影响初始呈现。
    function fit() {
        const wrap = $("canvas-wrap");
        if (!wrap || wrap.clientWidth < 80 || wrap.clientHeight < 80) return false;
        try { g.zoomToFit({ padding: 56, maxScale: 1.4 }); }
        catch (err) { try { g.centerContent(); } catch (e2) { /* ignoring */ } }
        return true;
    }
    function fitSoon(tries) {
        if (fit() || !(tries > 0)) return;
        setTimeout(() => fitSoon((tries || 8) - 1), 200);
    }
    function zoomBy(delta) { try { g.zoom(delta); } catch (err) { /* ignoring */ } }
    function actual() {
        try { g.zoomTo(1); }
        catch (err) { try { g.zoom(1 - g.zoom()); } catch (e2) { /* ignoring */ } }
    }
    // 走产品自己在用的 fromJSON 清空，不用本包里没有的 graph.clear()
    function clearCells() { try { g.fromJSON({ cells: [] }); } catch (err) { /* ignoring */ } }
    g.on("scale", ({ sx }) => { zoomInd.textContent = Math.round(sx * 100) + "%"; });

    // 产品启动补的「中心主题」走 setTimeout，?url= 命中缓存时它比导入更晚落地，
    // 结果在别人的图上多出一个游离根节点。本壳不新建文档，所以**刚导入的一小段时间内**
    // 凡是当前文档里没有的 cell 一律摘掉；窗口一过就是正常编辑态，
    // 用户新画的节点/连线直接记进 knownIds 收下。
    g.on("cell:added", ({ cell }) => {
        if (knownIds.has(cell.id)) return;
        if (Date.now() > guardUntil) {
            knownIds.add(cell.id);
            return;
        }
        setTimeout(() => {
            if (!g.getCellById(cell.id)) return;
            try { g.removeCell(cell); } catch (err) { /* ignoring */ }
            if (window.MF_REFRESH_COUNTS) window.MF_REFRESH_COUNTS();
        }, 0);
    });

    function status(text) {
        if (window.MF_STATUS) window.MF_STATUS(text);
    }

    // ────────────────── 文档导入 / 切换 ──────────────────
    function baseName(name) {
        return String(name || "").replace(/\\/g, "/").split("/").pop().replace(/\.(mindflow\.json|json)$/i, "") || "未命名";
    }

    function nodeCount(cells) {
        return cells.filter((c) => c && c.data && c.data.kind && c.shape !== "edge").length;
    }

    // ────────────────── 活文档：画布就是当前文档 ──────────────────
    // 序列化一律走产品自己的 MF_SERIALIZE（kind 过滤、mfDoc 字段全对它），
    // 壳里绝不拼第二份 schema。
    function liveDoc() {
        try { return window.MF_SERIALIZE ? window.MF_SERIALIZE() : null; }
        catch (err) { return null; }
    }

    /** 把画布上的改动收回列表项：切文档 / 下载 / 推送前都要先做，编辑才不会丢 */
    function captureCurrent() {
        const d = docs[cur];
        if (!d) return;
        const live = liveDoc();
        if (!live || !Array.isArray(live.cells)) return;
        const mf = live.mfDoc || d.data.mfDoc;
        d.data = { cells: live.cells, mfDoc: mf };
        d.count = nodeCount(live.cells);
        d.mode = mf && mf.mode ? mf.mode : d.mode;
        d.title = (mf && mf.title) || d.title;
        d.arch = !!(mf && mf.arch && typeof mf.arch === "object");
        knownIds = new Set(live.cells.map((c) => c.id));
        renderList();
    }

    /** 接受单份 {cells,mfDoc}、纯 X6 {cells}，或多份组成的数组 */
    function addText(text, name) {
        let data;
        try { data = JSON.parse(text); }
        catch (err) { status("解析失败：" + baseName(name)); return -1; }
        const raw = Array.isArray(data) ? data : [data];
        let first = -1;
        raw.forEach((item, i) => {
            if (!item || !Array.isArray(item.cells)) return;
            if (first < 0) first = docs.length;
            const mf = item.mfDoc || {};
            docs.push({
                name: raw.length > 1 ? baseName(name) + " · " + (mf.title || baseName(item.name) || (i + 1)) : baseName(name),
                title: mf.title || baseName(name),
                mode: mf.mode || "flow",
                arch: !!(mf.arch && typeof mf.arch === "object"),
                count: nodeCount(item.cells),
                data: { cells: item.cells, mfDoc: mf },
            });
        });
        if (first < 0) { status("不是 MindFlow 文档：" + baseName(name)); return -1; }
        renderList();
        load(first);
        status("已导入 " + docs.length + " 份文档");
        return first;
    }

    function load(i) {
        const d = docs[i];
        if (!d) return;
        if (cur !== i) {
            // 离开前把上一份的编辑收回列表；页签层也要在同一时刻收档，
            // 否则下面 clearCells + MF_RESTORE 会把上一张图从页签里抹掉。
            if (window.MF_TABS_CAPTURE) window.MF_TABS_CAPTURE();
            captureCurrent();
        }
        cur = i;
        knownIds = new Set(d.data.cells.map((c) => c.id));
        guardUntil = Math.max(guardUntil, Date.now() + 600);
        // 先清一次再灌：产品启动时会 setTimeout 补「中心主题」，它可能晚于导入落地，
        // 不清就会在别人的图里多出一个思维导图根节点。
        clearCells();
        try { window.MF_RESTORE(d.data); }
        catch (err) { status("载入失败：" + err.message); return; }
        if (window.MF_CLEAR_SELECTION) window.MF_CLEAR_SELECTION();
        if (!ribbonUserChoice && window.MF_SET_RIBBON_COLLAPSED) window.MF_SET_RIBBON_COLLAPSED(false, true);
        renderList();
        syncBar();
        // 等一轮渲染再适应窗口（restore 内部会跑 dagre / mind 布局）
        requestAnimationFrame(() => fitSoon(8));
    }

    function step(delta) {
        if (!docs.length) return;
        load((cur + delta + docs.length) % docs.length);
    }

    function clearAll() {
        docs.length = 0;
        cur = -1;
        clearCells();
        renderList();
        syncBar();
        status("已清空");
    }

    function downloadCurrent() {
        const d = docs[cur];
        if (!d) { status("没有可下载的文档"); return; }
        captureCurrent();
        const json = JSON.stringify({ cells: d.data.cells, mfDoc: d.data.mfDoc }, null, 2);
        if (window.MF_DOWNLOAD_TEXT) window.MF_DOWNLOAD_TEXT(json, baseName(d.title) + ".mindflow.json");
        status("已下载 " + baseName(d.title) + ".mindflow.json");
    }

    function renderList() {
        const list = $("vwr-list");
        list.textContent = "";
        docs.forEach((d, i) => {
            const item = make("div", { class: "vwr-item" + (i === cur ? " active" : "") });
            const rm = make("span", { class: "vi-x", text: "×", title: "从列表移除" });
            rm.addEventListener("click", (e) => {
                e.stopPropagation();
                docs.splice(i, 1);
                if (cur === i) { cur = -1; clearCells(); }
                else if (cur > i) cur--;
                renderList();
                syncBar();
            });
            item.appendChild(rm);
            item.appendChild(make("span", { class: "vi-name", text: d.title }));
            item.appendChild(make("span", {
                class: "vi-meta",
                text: (d.mode === "mind" ? "思维导图" : d.arch ? "架构 / 拓扑" : "流程图") + " · " + d.count + " 节点",
            }));
            item.addEventListener("click", () => load(i));
            list.appendChild(item);
        });
    }

    function syncBar() {
        const d = docs[cur];
        $("vwr-title").textContent = d ? d.title : (docs.length ? "未选择" : "未导入文档");
        idx.textContent = docs.length ? (cur + 1) + "/" + docs.length : "—";
        empty.style.display = docs.length > 0 ? "none" : "";
        $("vwr-prev").disabled = $("vwr-next").disabled = docs.length < 2;
        btnDown.disabled = !d;
    }

    // ────────────────── 文件入口：选择 / 拖放 / ?url= ──────────────────
    fileInput.addEventListener("change", () => {
        readFiles(Array.from(fileInput.files || []));
        fileInput.value = "";
    });

    function readFiles(files) {
        const json = files.filter((f) => /\.json$/i.test(f.name));
        if (!json.length) { status("请选择 .mindflow.json 文件"); return; }
        json.forEach((f) => {
            const r = new FileReader();
            r.onload = () => addText(String(r.result || ""), f.name);
            r.onerror = () => status("读取失败：" + f.name);
            r.readAsText(f, "utf-8");
        });
    }

    let dragDepth = 0;
    document.addEventListener("dragenter", (e) => {
        if (!e.dataTransfer || Array.prototype.indexOf.call(e.dataTransfer.types || [], "Files") < 0) return;
        dragDepth++;
        drop.hidden = false;
        e.preventDefault();
    });
    document.addEventListener("dragover", (e) => { e.preventDefault(); });
    document.addEventListener("dragleave", () => { if (--dragDepth <= 0) { dragDepth = 0; drop.hidden = true; } });
    document.addEventListener("drop", (e) => {
        dragDepth = 0;
        drop.hidden = true;
        if (!e.dataTransfer) return;
        e.preventDefault();
        readFiles(Array.from(e.dataTransfer.files || []));
    });

    const remote = params.get("url");
    if (remote && /^https?:$/.test(location.protocol)) {
        fetch(remote).then((r) => {
            if (!r.ok) throw new Error("HTTP " + r.status);
            return r.text();
        }).then((t) => addText(t, params.get("name") || remote))
          .catch((err) => status("远程加载失败：" + err.message));
    } else if (remote) {
        status("本地打开只能用「导入 / 拖放」，?url= 需要 http 服务");
    }

    // ────────────────── 产品联动（MindFlowApiServer，回环 127.0.0.1:5568） ──────────────────
    // 相对路径：http://127.0.0.1:5568/index.html 下同源可达；file:// 双击打开或第三方
    // 静态托管时探测失败 / 404 → 按钮保持隐藏，看图功能完全不受影响（静默降级）。
    let hostOnline = false;

    async function probeHost() {
        if (!/^https?:$/.test(location.protocol)) return;
        try {
            const res = await fetch("mindflow/status", { cache: "no-store" });
            if (!res.ok) return;
            const st = await res.json();
            if (!st || st.module !== "MindFlow") return;
            hostOnline = true;
            btnEdit.hidden = false;
            bar.insertBefore(make("span", { class: "vwr-badge host", text: "已连产品" }), bar.children[2]);
        } catch (err) { /* 独立使用，无产品 */ }
    }

    // 推的是**画布上的当前状态**（含浏览器里的每一处改动），不是当初导入的那份文本。
    async function pushToHost() {
        const d = docs[cur];
        if (!d) { status("没有可推送的文档"); return; }
        captureCurrent();
        btnEdit.disabled = true;
        status("正在推送到 TestStudio…");
        try {
            const res = await fetch("mindflow/import", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ json: JSON.stringify(d.data), title: d.title }),
            });
            const r = await res.json().catch(() => ({}));
            if (!r || !r.ok) throw new Error((r && r.error) || ("HTTP " + res.status));
            status(r.rendered
                ? "已在产品画布打开：" + r.title + "（" + r.cells + " 个图元）"
                : "已导入产品工作目录：" + (r.path || r.title));
        } catch (err) {
            status("推送失败：" + err.message + "（TestStudio 需在运行中）");
        } finally {
            btnEdit.disabled = false;
        }
    }

    probeHost();

    syncBar();

    // ────────────────── 对外入口（宿主注入 / 无头自检用） ──────────────────
    window.MF_VIEWER_LOAD = function (textOrObj, name) {
        const t = typeof textOrObj === "string" ? textOrObj : JSON.stringify(textOrObj);
        return addText(t, name || (docs.length ? "doc-" + (docs.length + 1) : "host"));
    };
    window.MF_VIEWER_STATUS = function () {
        const d = docs[cur];
        const live = liveDoc();
        return {
            total: docs.length, index: cur, title: d ? d.title : "",
            nodes: d ? d.count : 0, zoom: Math.round(g.zoom() * 100),
            editable: g.options.interacting !== false,
            ribbonVisible: !!(document.getElementById("ribbon") &&
                getComputedStyle(document.getElementById("ribbon")).display !== "none"),
            liveNodes: live && Array.isArray(live.cells) ? nodeCount(live.cells) : -1,
        };
    };
    window.MF_VIEWER_FIT = fit;
})();
