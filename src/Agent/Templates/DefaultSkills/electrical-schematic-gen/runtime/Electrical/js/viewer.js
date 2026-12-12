// ============================================================
// 电气原理图查看器 — UI 层（viewer.js）
//
// 运行环境：viewer.html（复用产品 Electrical 前端全栈 + X6 bundle）。
// 本文件只做三件事：
//   1) 导入：文件选择 / 拖放 / URL 参数 → 解析 .elecproj（三种形态）
//   2) 查看：工程页列表 → window.loadDiagram（与产品同一水合引擎）→ 缩放/平移/翻页
//   3) 反哺：被 TestStudio 产品托管时，可把工程推回产品编辑（POST /electrical/import）
//
// ★ 字段读取一律 pick(o, "Pascal", "camel")：.elecproj 落盘是 PascalCase，
//   但经 C#→JS 双序列化边界的载荷可能是 camelCase（全仓铁律 10）。
// ============================================================
(function () {
    "use strict";

    // ---------- 小工具 ----------
    const $ = (id) => document.getElementById(id);
    const pick = (o, ...keys) => {
        for (const k of keys) { if (o && o[k] != null && o[k] !== "") return o[k]; }
        return undefined;
    };
    const esc = (s) => String(s == null ? "" : s).replace(/[&<>"']/g,
        (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

    // ---------- DOM ----------
    const el = {
        shell: $("viewer-shell"),
        projName: $("proj-name"),
        hostBadge: $("host-badge"),
        btnImport: $("btn-import"),
        btnImport2: $("btn-import-2"),
        btnDemo: $("btn-demo"),
        btnPush: $("btn-push"),
        btnPrev: $("btn-prev"),
        btnNext: $("btn-next"),
        pageIndicator: $("page-indicator"),
        btnZoomIn: $("btn-zoom-in"),
        btnZoomOut: $("btn-zoom-out"),
        btnFit: $("btn-fit"),
        btnClear: $("btn-clear"),
        zoomIndicator: $("zoom-indicator"),
        sidebar: $("viewer-sidebar"),
        sidebarEmpty: $("sidebar-empty"),
        emptyState: $("empty-state"),
        dropOverlay: $("drop-overlay"),
        fileInput: $("file-input"),
        statusLeft: $("status-left"),
        statusRight: $("status-right"),
    };

    // ---------- 状态 ----------
    /** @type {{id:string,name:string,raw:any,pages:any[],collapsed:boolean}[]} */
    const projects = [];
    let currentProjectId = null;
    let currentPageKey = null;   // `${projectId}::${pageIndex}`
    let hostApi = null;          // 被 TestStudio 托管时的 API 基址（"" 表示同源）
    let pageSeq = 0;

    // ---------- Toast ----------
    function toast(msg, kind = "info", ms = 3200) {
        let box = $("viewer-toasts");
        if (!box) {
            box = document.createElement("div");
            box.id = "viewer-toasts";
            document.body.appendChild(box);
        }
        const t = document.createElement("div");
        t.className = `viewer-toast ${kind}`;
        t.textContent = msg;
        box.appendChild(t);
        setTimeout(() => { t.style.opacity = "0"; t.style.transition = "opacity .3s"; }, ms - 350);
        setTimeout(() => t.remove(), ms);
    }

    // ---------- 解析：三种形态 ----------
    function nameWithoutExt(fileName) {
        return String(fileName || "未命名工程").replace(/\.(elecproj|project\.json|json)$/i, "");
    }

    function pageJsonContent(page) {
        const jc = pick(page, "JsonContent", "jsonContent");
        if (typeof jc === "string") return jc;
        if (jc && typeof jc === "object") return JSON.stringify(jc);
        return null;
    }

    /**
     * 把任意受支持形态规整成工程对象数组。
     *   ① 数组（工作区备份 workspace.json）      → 多工程
     *   ② {ProjectName, Pages[]}                → 单工程
     *   ③ {graphData|cells|nodes}（单图纸包裹）  → 单工程单页
     */
    function normalizeImport(text, fileName) {
        let data;
        try { data = JSON.parse(text); }
        catch (e) { throw new Error(`不是合法的 JSON 文件：${e.message}`); }

        const asProject = (p) => ({
            id: `p${++pageSeq}`,
            name: String(pick(p, "ProjectName", "projectName") ?? nameWithoutExt(fileName)),
            raw: p,
            pages: (pick(p, "Pages", "pages") ?? []).map((pg, i) => ({
                index: i,
                pageIndex: pick(pg, "PageIndex", "pageIndex") ?? i + 1,
                title: pick(pg, "Title", "title") ?? `第 ${i + 1} 页`,
                docType: pick(pg, "DocType", "docType") ?? "",
                higherLevel: pick(pg, "HigherLevel", "higherLevel") ?? "",
                location: pick(pg, "Location", "location") ?? "",
                // ★ 图纸类型：查看器按页下发 setSheetKind —— 系统电缆连接图（system）的
                //   电缆允许正交弯折，若停留在默认 schematic，一次 mouseup 就会触发
                //   applyWireIronRules 把弯折电缆删掉/捋直（2026-10-18 修）。
                sheetKind: pick(pg, "SheetKind", "sheetKind") ?? "schematic",
                json: pageJsonContent(pg),
            })).filter((pg) => pg.json),
            collapsed: false,
        });

        if (Array.isArray(data)) {
            const list = data.filter((p) => p && (pick(p, "Pages", "pages") || pick(p, "ProjectName", "projectName")));
            if (!list.length) throw new Error("工作区备份里没有可显示的工程");
            return list.map(asProject);
        }

        if (data && (pick(data, "Pages", "pages") || pick(data, "ProjectName", "projectName"))) {
            return [asProject(data)];
        }

        // 单图纸：graphData 可能是对象或字符串；或裸 {cells}
        if (data && (data.graphData || data.cells || data.nodes)) {
            const gd = data.graphData ?? data;
            const json = typeof gd === "string" ? gd : JSON.stringify(gd);
            const md = data.metadata ?? {};
            return [{
                id: `p${++pageSeq}`,
                name: String(pick(md, "title") ?? nameWithoutExt(fileName)),
                raw: data,
                pages: [{
                    index: 0, pageIndex: 1,
                    title: String(pick(md, "title") ?? nameWithoutExt(fileName)),
                    docType: "", higherLevel: "", location: "", json,
                }],
                collapsed: false,
            }];
        }

        throw new Error("无法识别的文件格式（需要 .elecproj 工程 / 工作区备份 / 含 graphData 或 cells 的图纸）");
    }

    // ---------- 导入 ----------
    function importText(text, fileName) {
        let incoming;
        try { incoming = normalizeImport(text, fileName); }
        catch (e) { toast(`导入失败：${e.message}`, "err", 5000); return 0; }

        let added = 0, skipped = 0;
        for (const proj of incoming) {
            if (projects.some((p) => p.name === proj.name)) { skipped++; continue; }
            projects.push(proj);
            added++;
        }
        renderSidebar();
        if (added > 0) {
            el.emptyState.hidden = true;
            const first = projects.find((p) => p.pages.length > 0);
            if (first) {
                selectProject(first.id);
                selectPage(first.pages[0]);
            }
            el.projName.textContent = first ? first.name : "未导入工程";
            el.projName.classList.remove("empty");
        }
        if (skipped > 0) toast(`已跳过 ${skipped} 个同名工程`, "info");
        if (added > 0) toast(`已导入 ${added} 个工程`, "ok");
        return added;
    }

    function importFiles(fileList) {
        const files = Array.from(fileList || []);
        if (!files.length) return;
        let done = 0;
        files.forEach((f) => {
            const reader = new FileReader();
            reader.onload = () => { importText(String(reader.result), f.name); done++; };
            reader.onerror = () => toast(`读取文件失败：${f.name}`, "err");
            reader.readAsText(f, "utf-8");
        });
    }

    // ---------- 侧栏渲染 ----------
    function renderSidebar() {
        el.sidebarEmpty.style.display = projects.length ? "none" : "";
        // 清掉旧分节（保留 sidebarEmpty）
        Array.from(el.sidebar.querySelectorAll(".proj-section")).forEach((n) => n.remove());

        for (const proj of projects) {
            const sec = document.createElement("div");
            sec.className = "proj-section" + (proj.collapsed ? " collapsed" : "");
            sec.dataset.projId = proj.id;

            const head = document.createElement("div");
            head.className = "proj-head";
            head.innerHTML =
                `<span class="tw">▼</span><span class="pname">${esc(proj.name)}</span>` +
                `<span class="count">${proj.pages.length} 页</span>`;
            head.title = proj.name;
            head.addEventListener("click", () => {
                proj.collapsed = !proj.collapsed;
                sec.classList.toggle("collapsed", proj.collapsed);
                if (!proj.collapsed) selectProject(proj.id);
            });

            const ul = document.createElement("ul");
            ul.className = "page-list";
            for (const pg of proj.pages) {
                const li = document.createElement("li");
                li.className = "page-item";
                li.dataset.pageKey = `${proj.id}::${pg.index}`;
                li.title = `${pg.title}${pg.docType ? " · " + pg.docType : ""}`;
                li.innerHTML =
                    `<span class="pno">${esc(pg.pageIndex)}</span>` +
                    `<span class="ptitle">${esc(pg.title)}</span>` +
                    (pg.docType ? `<span class="pdoc">${esc(pg.docType)}</span>` : "");
                li.addEventListener("click", () => { selectProject(proj.id); selectPage(pg); });
                ul.appendChild(li);
            }

            sec.appendChild(head);
            sec.appendChild(ul);
            el.sidebar.appendChild(sec);
        }
        syncActiveMarks();
    }

    function syncActiveMarks() {
        el.sidebar.querySelectorAll(".page-item").forEach((li) => {
            li.classList.toggle("active", li.dataset.pageKey === currentPageKey);
        });
        const proj = currentProject();
        el.btnPrev.disabled = !proj || proj.pages.length < 2;
        el.btnNext.disabled = !proj || proj.pages.length < 2;
    }

    function currentProject() {
        return projects.find((p) => p.id === currentProjectId) ?? null;
    }

    function selectProject(projId) {
        if (currentProjectId === projId) return;
        currentProjectId = projId;
        const proj = currentProject();
        if (proj) {
            el.projName.textContent = proj.name;
            el.projName.classList.remove("empty");
        }
    }

    // ---------- 页渲染 ----------
    function selectPage(pg) {
        if (!pg || !pg.json) { toast("该页没有可显示的图纸数据", "err"); return; }
        currentPageKey = `${currentProjectId}::${pg.index}`;
        syncActiveMarks();

        el.statusLeft.textContent = `正在加载「${pg.title}」…`;
        try {
            // ★ 先下发图纸类型再加载：系统图的电缆走正交弯折（对齐铁律豁免），
            //   原理图/布局图维持铁律口径（与产品 SwitchToTab 的顺序一致）。
            if (typeof window.setSheetKind === "function") {
                window.setSheetKind(pg.sheetKind || "schematic");
            }
            window.loadDiagram(pg.json);
        } catch (e) {
            toast(`图纸加载失败：${e.message}`, "err", 5000);
            el.statusLeft.textContent = "加载失败";
            return;
        }

        const proj = currentProject();
        const pos = proj ? proj.pages.findIndex((p) => p.index === pg.index) : -1;
        el.pageIndicator.textContent = proj ? `${pos + 1} / ${proj.pages.length}` : "—";

        // 结构标识符：=高层代号+位置代号&文档类型
        const sid = (pg.higherLevel || pg.location || pg.docType)
            ? `=${pg.higherLevel || "-"}+${pg.location || "-"}&${pg.docType || "-"}`
            : "—";
        el.statusLeft.textContent = `${sid} · ${pg.title}`;

        let cells = 0;
        try { cells = window.graph.getCells().length; } catch (e) { /* ignore */ }
        el.statusRight.textContent = `第 ${pg.pageIndex} 页 · ${cells} 个图元`;

        requestAnimationFrame(() => fitToWindow());
    }

    function stepPage(delta) {
        const proj = currentProject();
        if (!proj || proj.pages.length < 2) return;
        const cur = proj.pages.find((p) => `${proj.id}::${p.index}` === currentPageKey);
        const idx = cur ? proj.pages.indexOf(cur) : 0;
        const next = proj.pages[(idx + delta + proj.pages.length) % proj.pages.length];
        selectPage(next);
    }

    // ---------- 缩放 ----------
    function updateZoomLabel() {
        let s = 1;
        try { s = window.graph.zoom(); } catch (e) { /* ignore */ }
        el.zoomIndicator.textContent = `${Math.round(s * 100)}%`;
    }
    function zoomBy(factor) {
        try {
            const s = window.graph.zoom();
            const ns = Math.min(8, Math.max(0.1, s * factor));
            window.graph.zoomTo(ns);
        } catch (e) { /* ignore */ }
    }
    function fitToWindow() {
        try {
            if (typeof window.graph.zoomToFit === "function")
                window.graph.zoomToFit({ padding: 36, maxScale: 2 });
            else if (typeof window.graph.scaleContentToFit === "function")
                window.graph.scaleContentToFit();
        } catch (e) { /* ignore */ }
        updateZoomLabel();
    }

    // ---------- 宿主（TestStudio 产品）联动 ----------
    async function probeHost() {
        // 相对路径：被产品 ElectricalApiServer 托管时同源可达；独立静态托管时 404 → 静默降级
        try {
            const res = await fetch("electrical/status", { cache: "no-store" });
            if (!res.ok) return;
            const st = await res.json();
            if (!st || st.module !== "Electrical") return;
            hostApi = "";
            el.hostBadge.hidden = false;
            el.btnDemo.hidden = false;
            el.btnPush.hidden = false;
        } catch (e) { /* 独立使用，无产品 */ }
    }

    async function loadDemoFromHost() {
        if (hostApi === null) return;
        try {
            const res = await fetch("electrical/demo", { cache: "no-store" });
            if (!res.ok) throw new Error(`HTTP ${res.status}`);
            const text = await res.text();
            importText(text, "DemoProjectReversing.elecproj");
        } catch (e) {
            toast(`加载内置演示失败：${e.message}`, "err");
        }
    }

    async function pushToHost() {
        const proj = currentProject();
        if (!proj || hostApi === null) return;
        el.btnPush.disabled = true;
        el.statusLeft.textContent = "正在推送到 TestStudio 产品…";
        try {
            const res = await fetch("electrical/import", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ json: JSON.stringify(proj.raw), name: proj.name }),
            });
            const r = await res.json().catch(() => ({}));
            if (r && r.ok) toast(`已推送到产品：${r.project}（${r.pages} 页）`, "ok", 5000);
            else toast(`推送失败：${(r && r.error) || res.status}`, "err", 5000);
        } catch (e) {
            toast(`推送失败：${e.message}`, "err", 5000);
        } finally {
            el.btnPush.disabled = false;
            const pg = proj.pages.find((p) => `${proj.id}::${p.index}` === currentPageKey);
            if (pg) selectPage(pg);
        }
    }

    // ---------- 事件装配 ----------
    function bind() {
        el.btnImport.addEventListener("click", () => el.fileInput.click());
        el.btnImport2.addEventListener("click", () => el.fileInput.click());
        el.fileInput.addEventListener("change", (e) => {
            importFiles(e.target.files);
            e.target.value = "";   // 允许重复选同一文件
        });
        el.btnDemo.addEventListener("click", loadDemoFromHost);
        el.btnPush.addEventListener("click", pushToHost);
        el.btnPrev.addEventListener("click", () => stepPage(-1));
        el.btnNext.addEventListener("click", () => stepPage(1));
        el.btnZoomIn.addEventListener("click", () => zoomBy(1.2));
        el.btnZoomOut.addEventListener("click", () => zoomBy(1 / 1.2));
        el.btnFit.addEventListener("click", fitToWindow);
        el.btnClear.addEventListener("click", () => {
            projects.length = 0;
            currentProjectId = null;
            currentPageKey = null;
            renderSidebar();
            try { window.loadDiagram(null); } catch (e) { /* ignore */ }
            el.emptyState.hidden = false;
            el.projName.textContent = "未导入工程";
            el.projName.classList.add("empty");
            el.pageIndicator.textContent = "—";
            el.statusLeft.textContent = "就绪 — 等待导入";
            el.statusRight.textContent = "";
        });

        // 拖放（整个 shell）
        let dragDepth = 0;
        el.shell.addEventListener("dragenter", (e) => {
            if (!e.dataTransfer || !Array.from(e.dataTransfer.types).includes("Files")) return;
            dragDepth++;
            el.dropOverlay.hidden = false;
        });
        el.shell.addEventListener("dragleave", () => {
            dragDepth = Math.max(0, dragDepth - 1);
            if (dragDepth === 0) el.dropOverlay.hidden = true;
        });
        el.shell.addEventListener("dragover", (e) => e.preventDefault());
        el.shell.addEventListener("drop", (e) => {
            e.preventDefault();
            dragDepth = 0;
            el.dropOverlay.hidden = true;
            if (e.dataTransfer && e.dataTransfer.files.length) importFiles(e.dataTransfer.files);
        });

        // 键盘：←/→ 翻页，+/−/0 缩放
        document.addEventListener("keydown", (e) => {
            if (e.target && /INPUT|TEXTAREA|SELECT/.test(e.target.tagName)) return;
            switch (e.key) {
                case "ArrowLeft": stepPage(-1); break;
                case "ArrowRight": stepPage(1); break;
                case "+": case "=": zoomBy(1.2); break;
                case "-": case "_": zoomBy(1 / 1.2); break;
                case "0": fitToWindow(); break;
            }
        });

        // 画布缩放 → 百分比指示
        try {
            window.graph.on("scale", updateZoomLabel);
            window.graph.on("resize", updateZoomLabel);
        } catch (e) { /* ignore */ }

        // URL 参数：?url=<.elecproj 地址> / ?demo=1（需产品托管）
        const q = new URLSearchParams(location.search);
        const url = q.get("url");
        const wantDemo = q.get("demo") === "1";
        if (url) {
            fetch(url, { cache: "no-store" })
                .then((r) => { if (!r.ok) throw new Error(`HTTP ${r.status}`); return r.text(); })
                .then((t) => importText(t, decodeURIComponent(url.split("/").pop())))
                .catch((e) => toast(`加载 ${url} 失败：${e.message}`, "err", 6000));
        } else if (wantDemo) {
            probeHost().then(loadDemoFromHost);
        }
    }

    // ---------- 启动 ----------
    function start() {
        bind();
        probeHost();
        updateZoomLabel();
        // 供自动化验收（headless Chrome / CDP）使用
        window.__viewer = {
            importText,
            projects: () => projects.map((p) => ({ name: p.name, pages: p.pages.length })),
            currentPageKey: () => currentPageKey,
            selectPageByIndex: (projIdx, pageIdx) => {
                const p = projects[projIdx];
                if (p && p.pages[pageIdx]) { selectProject(p.id); selectPage(p.pages[pageIdx]); return true; }
                return false;
            },
            cellCount: () => { try { return window.graph.getCells().length; } catch (e) { return -1; } },
            statusText: () => el.statusLeft.textContent,
        };
        console.log("[viewer] 电气原理图查看器就绪（EPLAN_JS_BUILD =", window.EPLAN_JS_BUILD, "）");
    }

    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start);
    else start();
})();
