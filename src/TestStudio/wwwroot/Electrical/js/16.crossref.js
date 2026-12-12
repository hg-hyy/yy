// ══════════════════════════════════════════════════════════════════════════
// EPLAN 级「关联参考（Cross-Reference）」引擎
//
//   两类参考（用户需求：中断点、继电器必须有关联参考）：
//
//   1) 中断点关联参考
//      中断点（InterruptionPoint）表达"这根导线在别的页继续"。同一电位名
//      （L1 / N / PE / +24V / 0V …）在工程里出现多次时，每个中断点都要显示
//      **其它页的「页号.列号」**，读图人据此翻页追踪。
//        例：L1 出现在第 2 页第 3 列与第 5 页第 1 列
//            → 第 2 页那个写 "/5.1"，第 5 页那个写 "/2.3"
//
//   2) 设备关联参考（继电器 / 接触器 / 时间继电器 / 热继电器）
//      EPLAN 的"设备"是**跨页的整体**：KM1 的线圈在一页、主触点在另一页、
//      辅助触点在第三页。每个表示（representation）都要列出**其它表示**的
//      位置，这样不用翻页就能知道"这个继电器的触点在哪儿"。
//        例：KM1 线圈在 /2.4、主触点 /2.4、辅助触点 /5.2
//            → 线圈与主触点那两处写 "/5.2"，辅助触点写 "/2.4"
//
//   ── 本文件分三层，互不耦合 ─────────────────────────────────────────────
//     A. 纯算法   EPLAN_XREF.buildIndex(pages)   —— 不碰 X6 / DOM，可在 Node 里跑
//     B. 页索引   collectCurrentPageIndex()      —— 从活画布抽当前页设备清单
//     C. 宿主入口 computeProjectCrossRefs(json)  —— 算全工程，返回每页要写的参考
//                 applyProjectCrossRefs(json)    —— 算 + 直接写当前画布
//
//   ★ 参考文字格式与 5.interactions.js 的 getComponentCrossRef() 保持一致：
//     "/{页号}.{列号}"，列号由 getEplanPathNumber(x) 给出（0~9）。
// ══════════════════════════════════════════════════════════════════════════

(function initEplanCrossRef() {

    // 哪些符号是"设备表示"，以及它在设备里的角色。
    //   只有出现在这张表里的 symbolType 才参与"设备关联参考"。
    window.EPLAN_XREF_DEVICE_TYPES = {
        // 继电器 KA
        KA_Relay_Coil: "coil",
        KA_Contact_NO: "contact",
        KA_Contact_NC: "contact",
        // 接触器 KM
        KM_Contactor_Coil: "coil",
        KM_Contactor_Main: "main",
        KM_Contactor_Full: "combo",
        KM_Contact_NO: "contact",
        KM_Contact_NC: "contact",
        KM_Aux_LADN02: "contact",
        KM_Aux_LADN11: "contact",
        KM_Aux_LADN20: "contact",
        // 时间继电器 KT
        KT_Coil_OnDelay: "coil",
        KT_Coil_OnDelay_H: "coil",
        KT_Coil_OffDelay: "coil",
        KT_NO_OnDelay: "contact",
        KT_NO_OffDelay: "contact",
        KT_NC_OnDelay: "contact",
        KT_NC_OffDelay: "contact",
        // 热继电器 FR
        FR_ThermalRelay: "relay",
        FR_Contact_NO: "contact",
        FR_Contact_NC: "contact",
    };

    // 参考文字写到哪个属性选择器
    window.EPLAN_XREF_SELECTORS = {
        interruption: "ref",   // 中断点：ref/text（与 SYMBOL_DEFS.InterruptionPoint 的 ref 一致）
        device: "xref",        // 设备：xref/text（本轮给线圈/触点新增的文本位）
    };

    // ── A. 纯算法 ─────────────────────────────────────────────────────────

    /** EPLAN 列号（0~9）。与 5.interactions.js 的 getEplanPathNumber 同源，缺省时本地兜底。 */
    function pathNumber(x) {
        if (typeof window.getEplanPathNumber === "function") return window.getEplanPathNumber(x);
        const startX = 35, totalW = 995, colW = 99.5;
        if (x < startX) return 0;
        if (x > startX + totalW) return 9;
        return Math.max(0, Math.min(9, Math.floor((x - startX) / colW)));
    }

    /** 一个 cell 的 (x,y) —— 兼容 position / 顶层 x,y 两种写法 */
    function cellPos(c) {
        if (c && c.position && typeof c.position.x === "number") return c.position;
        if (c && typeof c.x === "number") return { x: c.x, y: c.y };
        return { x: 0, y: 0 };
    }

    /** 取 attrs 里某个选择器的文本 */
    function attrText(c, selector) {
        const a = (c && c.attrs) || {};
        const v = a[selector];
        if (v == null) return "";
        if (typeof v === "string") return v;
        return typeof v.text === "string" ? v.text : "";
    }

    /** 中断点的电位名：优先 data.attributes.电位，其次 attrs.label.text */
    function potentialOf(c) {
        const d = (c && c.data) || {};
        const attrs = d.attributes || {};
        const raw = attrs["电位"] || attrs["电位名称"] || attrText(c, "label");
        return String(raw || "").trim();
    }

    /** 设备位号：data.label 优先，其次 attrs.label.text */
    function designatorOf(c) {
        const d = (c && c.data) || {};
        const raw = d.label || attrText(c, "label");
        return String(raw || "").trim();
    }

    /**
     * 纯算法：把整个工程编译成"每页每个图元该写什么参考文字"。
     *
     * @param {Array} pages 形如
     *        [{ id, pageIndex, higher, location, docType, title, cells | json }]
     *        cells 可以是已解析的数组，json 是 JsonContent 字符串（二选一）。
     * @returns {Object} { [pageId]: { [cellId]: { kind, ref } } }
     */
    window.EPLAN_XREF = {
        buildIndex: function (pages) {
            const list = Array.isArray(pages) ? pages : [];
            const out = {};

            // 1) 展开每页的 cells，收集两类"锚点"
            //    锚点 = { pageId, pageIndex, col, cellId, role, key, label }
            const interruptions = [];   // key = 电位名
            const devices = [];         // key = 位号

            list.forEach(function (p, pi) {
                const pageId = p && p.id != null ? String(p.id) : "page" + pi;
                const pageIndex = Number(p && (p.pageIndex != null ? p.pageIndex : p.PageIndex)) || (pi + 1);
                let cells = p && p.cells;
                if (!cells && p && typeof p.json === "string") {
                    try { cells = (JSON.parse(p.json) || {}).cells || []; } catch (e) { cells = []; }
                }
                if (!Array.isArray(cells)) cells = [];

                cells.forEach(function (c) {
                    if (!c || c.shape === "edge") return;
                    const d = c.data || {};
                    const st = d.symbolType;
                    if (!st) return;
                    const pos = cellPos(c);
                    const col = pathNumber(pos.x);

                    if (st === "InterruptionPoint") {
                        const pot = potentialOf(c);
                        if (!pot) return;
                        interruptions.push({
                            pageId: pageId, pageIndex: pageIndex, col: col,
                            cellId: c.id, key: pot.toUpperCase(), label: pot,
                        });
                        return;
                    }
                    const role = window.EPLAN_XREF_DEVICE_TYPES[st];
                    if (role) {
                        const des = designatorOf(c);
                        if (!des) return;
                        devices.push({
                            pageId: pageId, pageIndex: pageIndex, col: col,
                            cellId: c.id, key: des.toUpperCase(), label: des, role: role,
                        });
                    }
                });
            });

            // 2) 同 key 归组 → 每个成员列出"其它成员"的 页.列
            //
            //    ★ 用户 Round 7：**中断点只在跨页时才用** —— 同一页内部的电位延续
            //      （母线进线 → 四路分支出线）不写关联参考。此前把同页兄弟中断点也列进去，
            //      于是整页参考全是 "/1.0 /1.2 …"（指回本页），既无意义又满屏噪点。
            //      故 interruptions 走 crossPageOnly=true，devices（继电器线圈↔触点）
            //      仍保留同页兄弟表示（EPLAN 里同页触点本来就是互相引用的）。
            function assign(anchors, kind, crossPageOnly) {
                const groups = {};
                anchors.forEach(function (a) {
                    (groups[a.key] = groups[a.key] || []).push(a);
                });
                Object.keys(groups).forEach(function (key) {
                    const members = groups[key];
                    members.forEach(function (self) {
                        const seen = {};
                        const refs = [];
                        members.forEach(function (other) {
                            if (other === self) return;
                            if (crossPageOnly && other.pageId === self.pageId) return;
                            const token = "/" + other.pageIndex + "." + other.col;
                            if (seen[token]) return;
                            seen[token] = true;
                            refs.push({ token: token, pageIndex: other.pageIndex, col: other.col });
                        });
                        if (!refs.length) return;   // 只有一个表示 → 没有"其它页"可指
                        refs.sort(function (a, b) {
                            return a.pageIndex - b.pageIndex || a.col - b.col;
                        });
                        const bucket = out[self.pageId] = out[self.pageId] || {};
                        bucket[self.cellId] = {
                            kind: kind,
                            ref: refs.map(function (r) { return r.token; }).join(" "),
                        };
                    });
                });
            }

            assign(interruptions, "interruption", true);
            assign(devices, "device", false);
            return out;
        },

        // 供探针 / 契约测试直接使用的工具
        pathNumber: pathNumber,
        potentialOf: potentialOf,
        designatorOf: designatorOf,
    };

    // ── B. 页索引（从活画布抽） ───────────────────────────────────────────

    /**
     * 把当前画布导出的 JSON 编译成"纯算法"需要的一页数据结构。
     * @param {string} pageId
     * @param {number} pageIndex
     * @param {string} jsonContent  exportDiagramSync() 的结果
     */
    window.EPLAN_XREF.pageFromJson = function (pageId, pageIndex, jsonContent) {
        return { id: pageId, pageIndex: pageIndex, json: jsonContent };
    };

    // ── C. 宿主入口 ───────────────────────────────────────────────────────

    /**
     * ★ Round 10（R10-1）：关联参考点击跳转。
     *
     *   用户报障「关联参考点击可以跳转」。参考文字（中断点的 ref / 线圈触点的 xref）
     *   此前只是纯文本，鼠标点上没有任何反应。这里让它变成可点的超文本：
     *     1) 在画布上挂一个 click 监听，命中"参考文本"就解析光标落点所在的 token；
     *     2) token 形如 "/9.0" = 第 9 页第 0 列 → 组装成宿主消息
     *        { type:"navigateToCrossReference", pageIndex, column, token, label }；
     *     3) 没有宿主（探针 / 静态运行）时退化成状态栏提示，不抛错。
     *
     *   ⚠ 一条参考里可能有多个 token（整条电位横跨十几页）。这里按"指针 x 落在
     *     哪个 token 的字宽区间"判定点中了哪一个：字号固定 PORT_LABEL_FONT，
     *     等宽近似（0.55em/字符）足以定位；判不出来就取第一个 token。
     */
    window.EPLAN_XREF_TOKENS = /(\d{1,2})\s*[.\-]\s*(\d{1,2})/g;

    window.__parseCrossReferenceTokens = function (text) {
        const out = [];
        if (!text) return out;
        let m;
        window.EPLAN_XREF_TOKENS.lastIndex = 0;
        while ((m = window.EPLAN_XREF_TOKENS.exec(text)) !== null) {
            out.push({ pageIndex: Number(m[1]), column: Number(m[2]), token: "/" + m[1] + "." + m[2] });
        }
        window.EPLAN_XREF_TOKENS.lastIndex = 0;
        return out;
    };

    /** 指针在参考文本里落中的 token（判不出 → 第一个） */
    window.__crossReferenceTokenAt = function (textEl, clientX) {
        const tokens = window.__parseCrossReferenceTokens(textEl.textContent || "");
        if (!tokens.length) return null;
        const raw = (textEl.textContent || "");
        if (tokens.length === 1) return tokens[0];
        const fs = parseFloat(getComputedStyle(textEl).fontSize || "3.5") || 3.5;
        const cw = fs * 0.55;
        let acc = 0;
        let idx = raw.indexOf(tokens[0].token);
        for (let i = 0; i < tokens.length; i++) {
            if (idx < 0) return tokens[0];             // 正文里找不到该 token → 兜底第一个
            acc += tokens[i].token.length * cw;
            if (clientX <= acc) return tokens[i];
            // ★ 指针越过最后一个 token 的右缘 → 命中最后一个。
            //   少了这一句，循环末轮 tokens[i+1] 是 undefined，读 .token 直接 TypeError ——
            //   而"长参考越过图框"恰恰是本轮要修的情形，等于把最需要跳转的那批点废掉。
            if (i + 1 >= tokens.length) return tokens[i];
            const gap = raw.slice(idx + tokens[i].token.length, raw.indexOf(tokens[i + 1].token, idx + 1));
            if (gap) acc += gap.length * cw;
            idx = raw.indexOf(tokens[i + 1].token, idx + 1);
        }
        return tokens[0];
    };

    /** 从一次画布 click 里挑出参考文本（可能是 tspan，往上找到 <text>） */
    function refTextFromTarget(target) {
        let el = target;
        while (el && el !== document.body) {
            if (el.tagName === "text" || el.tagName === "tspan") {
                const cellView = (typeof graph !== "undefined" && graph && graph.findViewByElem) ? graph.findViewByElem(el) : null;
                if (cellView && (cellView.cell.getData() || {}).symbolType) {
                    const d = cellView.cell.getData() || {};
                    if (d.symbolType === "InterruptionPoint" || window.EPLAN_XREF_DEVICE_TYPES[d.symbolType]) {
                        return textElFor(cellView, el);
                    }
                }
            }
            el = el.parentElement;
        }
        return null;
    }

    /** 取该图元承载参考文字的那个 <text>（中断点 ref / 设备 xref） */
    function textElFor(cellView, leaf) {
        const top = leaf.tagName === "text" ? leaf : leaf.closest ? leaf.closest("text") : null;
        if (!top) return null;
        const cls = String(top.getAttribute("class") || "");
        if (cls.indexOf("ref") >= 0 || cls.indexOf("xref") >= 0) {
            const g = top.parentElement;
            const ea = String(g && g.getAttribute("class") || "");
            if (ea.indexOf("ref") >= 0 || ea.indexOf("xref") >= 0) return top;
        }
        // <g class="x6-cell-..."><g class="ref"><text>… 兜底：整图搜 ref/xref 文本
        const cand = cellView.container.querySelector('g.ref text, g.xref text');
        return cand || top;
    }

    window.__installCrossRefClickToJump = function () {
        // ★ 沙箱 / 探针环境没有 X6 的 graph 全局，trigger 不到 click；
        //   用 typeof 兜住，别把纯算法沙箱求值炸掉（契约套件要在 Node 里跑本文件）。
        if (typeof graph === "undefined" || !graph || window.__xrefClickInstalled) return false;
        window.__xrefClickInstalled = true;
        graph.on("cell:click", function (args) {
            try {
                const e = args && args.e;
                const target = (e && (e.target || (e.detail && e.detail.event && e.detail.event.target))) || null;
                if (!target) return;
                const textEl = refTextFromTarget(target);
                if (!textEl) return;
                const view = graph.findViewByElem(textEl);
                const cell = view && view.cell ? view.cell : null;
                if (!cell) return;
                const d = cell.getData() || {};
                const sel = d.symbolType === "InterruptionPoint" ? "ref" : "xref";
                const text = cell.getAttrByPath ? (cell.getAttrByPath(sel + "/text") || "") : "";
                const box = textEl.getBoundingClientRect ? textEl.getBoundingClientRect() : null;
                const cx = box ? e.clientX - box.left : 0;
                const tok = window.__crossReferenceTokenAt(textEl, cx);
                if (!tok) return;
                const payload = {
                    type: "navigateToCrossReference",
                    pageIndex: tok.pageIndex,
                    column: tok.column,
                    token: tok.token,
                    label: d.label || d.potentialName || "",
                    fromPageId: cell.id,
                };
                postToHost(payload);
                // 无宿主（探针）时给一条可见反馈，方便回归断言捕获
                if (!(window.chrome && window.chrome.webview)) {
                    postToHost({ type: "statusNotice", message: "跳转到 " + tok.token });
                }
                window.__lastCrossRefJump = payload;
            } catch (err) { /* 点击参考文本失败不能拖垮画布交互 */ }
        });
        return true;
    };

    /**
     * ★ Round 10（R10-1）：参考文字不得越出图框。
     *
     *   图幅可用绘图区 x 35..1030（A3 内框）。中断点常被放在右侧边缘（x≈980），
     *   而 bottom/right 方向的 ref 是 **anchor=start、x=+12**，于是
     *   「/9.0 /9.2 /9.4 /9.6 /9.8 /10.0 /11.1 /11.5 /13.1」这类长参考会一路
     *   写到 x≈1080 —— 越过内框右边界、压住标题栏，读图时根本看不全
     *   （用户报障「中断点关联参考错误」的观感来源之一）。
     *
     *   修法：按图元 x 判断还能往右写多宽——
     *     · 右侧余量够 → 维持符号自身声明的 ref 几何；
     *     · 右侧余量不够 → **翻到符号左侧**（anchor=end，x=-12），文字向左铺开，
     *       左侧有整整 900px 可用空间，任何参考都写得下。
     *   同时把冲刺在小数点后面的空格抹平，token 更紧凑。
     */
    const REF_MAX_EDGE = 1024;   // 内框右边界 1030 留 6px 安全距
    function writeRefAligned(cell, selector, ref, posX) {
        if (!cell) return false;
        if (!cell.attrs) cell.attrs = {};
        const text = String(ref || "").replace(/\s+/g, " ").trim();
        let at = cell.attrs[selector];
        if (at == null || typeof at !== "object") at = { text: text };
        else at = Object.assign({}, at, { text: text });
        // 只在参考真的会写不下时才翻转锚点，别动正常情形
        const est = text.length * 2.1;             // 字号 3.5、0.6em/字符的粗略字宽
        const rightRoom = REF_MAX_EDGE - (posX + 12);
        if (est > rightRoom) {
            at.textAnchor = "end";
            at.x = -12;
        }
        cell.attrs[selector] = at;
        return true;
    }

    /**
     * 把一条参考写进 cell 的 attrs（selector/text），返回是否真的改了。
     *   ★ Round 10（R10-1）：内部走 writeRefAligned —— 右边缘的图元会把参考
     *     翻到符号左侧，避免长参考越出图框右边界。
     */
    function writeRef(cell, selector, text, posX) {
        if (!cell) return false;
        const cur = cell.attrs && cell.attrs[selector];
        const prev = cur && typeof cur === "object" ? cur.text : cur;
        if (String(prev == null ? "" : prev) === String(text || "")) return false;
        return writeRefAligned(cell, selector, text, posX);
    }

    /**
     * 宿主入口：算全工程关联参考，返回 JSON 字符串
     *   { ok:true, pages: { [pageId]: { [cellId]: { kind, ref } } }, count }
     * 宿主拿到后可逐页回写 .elecproj（或只对当前页 applyProjectCrossRefs）。
     */
    window.computeProjectCrossRefs = function (pagesJson) {
        let pages;
        try { pages = typeof pagesJson === "string" ? JSON.parse(pagesJson) : pagesJson; }
        catch (e) { return JSON.stringify({ ok: false, error: "解析失败: " + e.message }); }
        try {
            const index = window.EPLAN_XREF.buildIndex(pages);
            let count = 0;
            Object.keys(index).forEach(function (pid) {
                count += Object.keys(index[pid]).length;
            });
            return JSON.stringify({ ok: true, pages: index, count: count });
        } catch (e) {
            return JSON.stringify({ ok: false, error: String(e && e.message || e) });
        }
    };

    /**
     * 把参考写进当前活画布（当前页）。返回改写的图元数。
     *   index = computeProjectCrossRefs 里 pages 字段的内容
     *   currentPageId = 当前页 id（不传则按 graph 上所有 cell 尝试匹配）
     */
    window.applyCrossRefIndex = function (index, currentPageId) {
        if (!index || typeof graph === "undefined" || !graph) return 0;
        const sel = window.EPLAN_XREF_SELECTORS;
        let changed = 0;

        // index 可能是 { pages: {...} } 或直接 {...}
        const pagesMap = index.pages || index;

        // 1) 收集本页所有候选 cellId（两种写法：按 currentPageId 取，或平铺所有页）
        const wanted = {};
        if (currentPageId && pagesMap[currentPageId]) {
            Object.assign(wanted, pagesMap[currentPageId]);
        } else {
            Object.keys(pagesMap).forEach(function (pid) {
                Object.assign(wanted, pagesMap[pid] || {});
            });
        }

        // 2) 写回
        Object.keys(wanted).forEach(function (cellId) {
            const info = wanted[cellId];
            const cell = graph.getCellById(cellId);
            if (!cell) return;
            const selector = info.kind === "interruption" ? sel.interruption : sel.device;
            // ★ 取当前图元 x，供"右边缘翻转锚点"判定（R10-1）
            const pos = typeof cell.getPosition === "function"
                ? cell.getPosition()
                : (cell.position || { x: 0 });
            if (writeRef(cell, selector, info.ref, pos.x || 0)) changed++;
        });

        if (changed && typeof scheduleJunctionUpdate === "function") {
            try { scheduleJunctionUpdate(); } catch (e) { /* 忽略 */ }
        }
        return changed;
    };

    /**
     * 一步到位：算 + 写当前画布。
     *   pagesJson = [{ id, pageIndex, json }, ...]（当前页也要包含）
     *   currentPageId 缺省时按平铺匹配
     */
    window.applyProjectCrossRefs = function (pagesJson, currentPageId) {
        const raw = window.computeProjectCrossRefs(pagesJson);
        let res;
        try { res = JSON.parse(raw); } catch (e) { return { ok: false, changed: 0, error: String(e) }; }
        if (!res.ok) return { ok: false, changed: 0, error: res.error };
        const changed = window.applyCrossRefIndex(res.pages, currentPageId);
        return { ok: true, changed: changed, total: res.count };
    };

    // 便捷：从活画布导出当前页的页索引（供宿主逐页收集）
    window.collectCurrentPageIndex = function (pageId, pageIndex) {
        const json = (typeof window.exportDiagramSync === "function") ? window.exportDiagramSync() : '{"cells":[]}';
        return { id: pageId, pageIndex: pageIndex, json: json };
    };

    // ★ Round 10（R10-1）：装上"点参考文字跳页"监听（幂等）。
    //   放在 initEplanCrossRef 尾部 + 图元接口之后，并额外在 loadDiagram 后由宿主再调一次。
    window.__installCrossRefClickToJump();
    if (!window.__xrefInstallerHooked) {
        window.__xrefInstallerHooked = true;
        const _origLoad = window.loadDiagram;
        if (typeof _origLoad === "function") {
            window.loadDiagram = function (json) {
                const r = _origLoad(json);
                try { window.__installCrossRefClickToJump(); } catch (e) { /* 忽略 */ }
                return r;
            };
        }
    }

})();
