/**
 * ══════════════════════════════════════════════════════════════════════════
 *  R1 报表引擎（Round 6 需求 1）
 * ══════════════════════════════════════════════════════════════════════════
 *
 *  职责：**扫描全工程节点 / 导线**，产出各工程表单（*.f26）的行数据与逐页宏。
 *        不做任何"样例数据"硬编码 —— 表里出现的每一行都来自工程真实图元。
 *
 *  输入：
 *    pages = [{ id, title, higher, location, docType, pageIndex, pageDesc, cells }]
 *            · cells = 该页导出的 X6 cell 数组（节点 + 导线），直接来自产物 JSON
 *    meta  = { macros, structureManager, symbolNames }
 *            · symbolNames = { symbolType: "中文名" }（来自前端 __symbolNameFallback）
 *
 *  输出：{ [pageId]: { tables?, macros?, formAttrs? } }
 *    · tables    → 交给 window.updateTableForms({ tables }) 的行数据（按表单编号索引）
 *    · macros    → 追加到该页的占位符宏上下文（电缆图表页的 $(CABLE_*)）
 *    · formAttrs → 落图后直接覆盖的单元格（「续页」的表单标题）
 *
 *  A3 纸面容量：H=740 / TOP=68 / BOT=716 ⇒ 内容可用高 648px。
 *  applyTableRows 里 `if (ri >= g.rowCount) return;` —— **超出行会被静默丢弃**，
 *  所以每张表单的模板行数就是硬上限；超出时本引擎按「续页」拆到下一张同表单页。
 */

// 不进「部件汇总表」的 symbolType
const BOM_SKIP = new Set([
    // 纯标注 / 图框 —— 不是部件
    "TextNote", "A3_Landscape",
    // 安装板本体（钣金件，按柜体尺寸加工，不按部件编号采购）
    "Panel_Backplate", "Panel_Door",
    // 布线辅助图元 —— 不是可采购部件
    "Corner", "TNode", "TNode_Directional", "InterruptionPoint",
    "Wire_Jumper", "Cable_Marker", "Potential_Definition_Point",
    "Cable_Definition_Line",
]);
// 说明：Terminal / Ground_PE / Ground_Busbar 是真实器件（端子 / 接地端子 / 接地排）→ 保留；
//       Panel_CableDuct / Panel_DinRail 是安装辅材（线槽 / 导轨）→ 保留；
//       Graph_* 是面板图形符号（同一实物的面板画法）→ 在 collectParts 里单独排除，避免重复计数。

/** 芯线颜色序列（与 13.systemdef.js 的 CABLE_CORE_COLORS 对齐） */
const CORE_COLORS = ["BK", "BN", "BU", "GY", "YE", "GN", "RD", "VT", "OG", "WT", "PK", "TQ"];

const isNode = (c) => c && c.shape !== "edge" && !c.source && c.data;
const symOf = (c) => (c && c.data && c.data.symbolType) || "";
const atOf = (c) => (c && c.data && c.data.attributes) || {};
const labelOf = (c) => (c && c.data && c.data.label) || "";
const attrText = (c, sel) => {
    const a = (c && c.attrs) || {};
    const v = a[sel];
    return (v && typeof v.text === "string") ? v.text : "";
};
const posOf = (c) => (c && c.position) || { x: 0, y: 0 };
const sizeOf = (c) => (c && c.size) || { width: 0, height: 0 };
const centerOf = (c) => {
    const p = posOf(c), s = sizeOf(c);
    return { x: p.x + s.width / 2, y: p.y + s.height / 2 };
};
/** 截面："3x1.5mm²" → "1.5" */
const sectionOf = (spec) => {
    const m = /x\s*([0-9]+(?:\.[0-9]+)?)/i.exec(String(spec || ""));
    return m && m[1] ? m[1] : "";
};

/** 工程页标识：=高层代号+位置代号&文档类型/页号（与 verify-demo-project.js 的 fp() 同构） */
const pageTag = (p) => `=${p.higher}+${p.location}&${p.docType}/${p.pageIndex}`;

/**
 * 器件显示名：端子补上端子排前缀（Terminal 的 label 只是排内序号，
 * 单看 "1" 完全不知道是哪个端子排），其余直接取位号。
 */
function deviceName(cell) {
    if (!cell) return "";
    if (symOf(cell) === "Terminal") {
        const strip = atOf(cell)["端子排"] || "";
        return strip ? `${strip}-${labelOf(cell)}` : labelOf(cell);
    }
    return labelOf(cell);
}

/** 器件短名：端子收敛到端子排（用于「从 / 至」这种窄列） */
function shortName(cell) {
    if (!cell) return "";
    if (symOf(cell) === "Terminal") return atOf(cell)["端子排"] || labelOf(cell);
    return labelOf(cell);
}

/** 全工程索引：cellId → 页信息 */
function indexCells(pages) {
    const byId = new Map();
    for (const p of pages) {
        for (const c of p.cells) {
            if (!isNode(c) || !c.id) continue;
            byId.set(c.id, { cell: c, page: p, tag: pageTag(p) });
        }
    }
    return byId;
}

/** 一条导线的折线近似（cell 中心 → vertices → cell 中心），用于求交 */
function edgePath(edge, idx) {
    const s = idx.get(edge.source && edge.source.cell);
    const t = idx.get(edge.target && edge.target.cell);
    if (!s || !t) return null;
    const pts = [centerOf(s.cell)];
    for (const v of (edge.vertices || [])) pts.push({ x: v.x, y: v.y });
    pts.push(centerOf(t.cell));
    return { pts, src: s, tgt: t };
}

/**
 * 电缆定义线求交：水平蓝线（y = cableY，x ∈ [x1,x2]）穿过的导线。
 * 返回 [{ edge, above, below }]，above/below = 交点两侧的器件（用于「从 / 至」）。
 */
function crossingsOf(edge, edges, idx, line) {
    const out = [];
    for (const e of edges) {
        if (e === edge) continue;
        const path = edgePath(e, idx);
        if (!path) continue;
        const pts = path.pts;
        for (let i = 0; i + 1 < pts.length; i++) {
            const a = pts[i], b = pts[i + 1];
            if ((a.y - line.y) * (b.y - line.y) > 0) continue;   // 同一侧，不穿
            if (Math.abs(a.y - b.y) < 0.01) continue;            // 与电缆线平行，不穿
            const k = (line.y - a.y) / (b.y - a.y);
            const x = a.x + k * (b.x - a.x);
            if (x < line.x1 - 0.5 || x > line.x2 + 0.5) continue;
            // a 在上、b 在下 → above = 源侧器件；反之互换
            const above = a.y < b.y ? path.src : path.tgt;
            const below = a.y < b.y ? path.tgt : path.src;
            out.push({ edge: e, x, above, below });
            break;
        }
    }
    return out.sort((p, q) => p.x - q.x);
}

/** 电缆定义线的世界坐标线段（与 13.systemdef.js 的 cableDefinitionWorldLine 同构） */
function cableLineOf(c) {
    const p = posOf(c);
    const a = c.attrs || {};
    const x1 = (a.cableLine && Number(a.cableLine.x1)) || 0;
    let x2 = (a.cableLine && Number(a.cableLine.x2));
    if (!isFinite(x2) || x2 <= x1) x2 = sizeOf(c).width;
    const y = (a.cableLine && Number(a.cableLine.y1));
    return { x1: p.x + x1, x2: p.x + x2, y: p.y + (isFinite(y) ? y : sizeOf(c).height) };
}

// ── 1. 图纸目录 ────────────────────────────────────────────────────────────
function reportDrawingDirectory(pages, meta, cap) {
    const D = meta.macros.DATE_TODAY || "", U = meta.macros.SOURCE_ABBR || "";
    const rows = pages.map((p) => [pageTag(p), p.title, p.pageDesc || "", D, U]);
    return { pfx: "dir", rows: rows.slice(0, cap), total: rows.length, cap };
}

// ── 2. 结构标识符总览 ──────────────────────────────────────────────────────
function reportStructureOverview(pages, meta, cap) {
    const sm = meta.structureManager || {};
    const cnt = (fn) => { const m = new Map(); pages.forEach((p) => { const k = fn(p); m.set(k, (m.get(k) || 0) + 1); }); return m; };
    const usedHL = cnt((p) => p.higher), usedLoc = cnt((p) => p.location), usedDoc = cnt((p) => p.docType);
    const mk = (list, prefix, tag, used) => (list || []).map((x) => [
        prefix + x.Code, tag,
        (x.Description || "") + (used.get(x.Code) ? ` · ${used.get(x.Code)} 页` : ""),
    ]);
    const left = [
        ...mk(sm.HigherLevelFunctions, "=", "高层代号", usedHL),
        ...mk(sm.MountingLocations, "+", "位置代号", usedLoc),
    ];
    const right = mk(sm.DocumentTypes, "&", "文档类型", usedDoc);
    const n = Math.max(left.length, right.length);
    const rows = [];
    for (let i = 0; i < n && i < cap; i++) {
        rows.push([...(left[i] || ["", "", ""]), ...(right[i] || ["", "", ""])]);
    }
    return { pfx: "str", rows, total: n, cap };
}

// ── 3. 部件汇总表 ──────────────────────────────────────────────────────────
function collectParts(pages, meta) {
    const groups = new Map();
    for (const p of pages) {
        for (const c of p.cells) {
            if (!isNode(c)) continue;
            const st = symOf(c);
            if (!st || st.startsWith("Table_") || st.startsWith("Sys_")) continue;
            if (st.startsWith("Graph_")) continue;      // 面板图形符号 = 同一实物的面板画法
            if (BOM_SKIP.has(st)) continue;
            const at = atOf(c);
            const key = at["订货编号"] || at["型号"] || st;
            if (!groups.has(key)) {
                groups.set(key, {
                    order: at["订货编号"] || "", model: at["型号"] || st, st,
                    desc: meta.symbolNames[st] || st,
                    mfr: at["制造商"] || at["品牌"] || at["供应商"] || "",
                    n: 0, labels: [], locs: new Set(),
                });
            }
            const g = groups.get(key);
            g.n++;
            if (labelOf(c)) g.labels.push(deviceName(c));
            if (p.location) g.locs.add(p.location);
        }
    }
    return [...groups.values()].sort((a, b) => b.n - a.n || a.model.localeCompare(b.model));
}

function reportPartSummary(parts, from, cap) {
    const slice = parts.slice(from, from + cap);
    const rows = slice.map((g) => {
        // 位置列（70px 窄列）放「位置代号」而不是位号列表 —— 与 EPLAN 部件汇总表一致
        const locs = [...g.locs];
        const loc = locs.length <= 2 ? locs.map((l) => "+" + l).join(",")
            : locs.slice(0, 2).map((l) => "+" + l).join(",") + "…";
        return [
            g.order, String(g.n), g.desc, g.model, g.mfr, "", "0.00", loc,
        ];
    });
    // 不足 cap 行时补空行，保证网格线完整（applyTableRows 只覆盖 rows.length 行）
    while (rows.length < cap) rows.push(new Array(8).fill(""));
    return rows;
}

// ── 4. 电缆总览 + 5. 电缆图表 ──────────────────────────────────────────────
function collectCables(pages, idx) {
    const out = [];
    for (const p of pages) {
        const edges = p.cells.filter((c) => c.shape === "edge");
        for (const c of p.cells) {
            if (!isNode(c) || symOf(c) !== "Cable_Definition_Line") continue;
            const line = cableLineOf(c);
            const hits = crossingsOf(c, edges, idx, line);
            const up = [], dn = [];
            hits.forEach((h) => {
                const u = shortName(h.above.cell), d = shortName(h.below.cell);
                if (u && !up.includes(u)) up.push(u);
                if (d && !dn.includes(d)) dn.push(d);
            });
            out.push({
                node: c, page: p, line, hits,
                name: attrText(c, "tagBmk") || atOf(c)["显示设备标识符"] || "",
                spec: attrText(c, "tagSpec") || atOf(c)["规格型号"] || "",
                volt: attrText(c, "tagVoltage") || atOf(c)["额定电压"] || "",
                func: attrText(c, "tagDesc") || atOf(c)["功能文本"] || "",
                cores: (c.data && c.data.cableCoreCount) || hits.length || 0,
                from: up, to: dn,
            });
        }
    }
    // ★ 同名电缆跨页合并：同一根电缆常见于「原理图页（芯数/规格权威）」+「系统电缆连接图（拓扑标注）」，
    //   逐页独立记录会让电缆总览出现重复行。按电缆号去重，保留芯数最大的一条（原理图页通常最大）。
    const merged = [];
    const byName = new Map();
    for (const rec of out) {
        const key = (rec.name || "").trim();
        if (!key) { merged.push(rec); continue; }
        const prev = byName.get(key);
        if (!prev) { byName.set(key, rec); merged.push(rec); continue; }
        if ((rec.cores || 0) > (prev.cores || 0)) {
            const i = merged.indexOf(prev);
            if (i >= 0) merged[i] = rec;
            byName.set(key, rec);
        }
    }
    return merged;
}

function reportCableOverview(cables, cap) {
    const rows = cables.map((c) => [
        c.name,
        `=${c.page.higher}+${c.page.location}` + (c.from.length ? " " + c.from.slice(0, 2).join(",") : ""),
        c.to.slice(0, 3).join(","),
        c.spec, c.cores ? String(c.cores) : "", sectionOf(c.spec), "",
        c.func,
    ]);
    while (rows.length < Math.min(cap, Math.max(1, rows.length))) rows.push(new Array(8).fill(""));
    return { pfx: "cab", rows: rows.slice(0, cap), total: cables.length, cap };
}

function reportCableDiagram(cables, cap) {
    const rows = [];
    for (const c of cables) {
        const n = Math.max(c.cores, c.hits.length, 1);
        for (let i = 0; i < n; i++) {
            const h = c.hits[i] || null;
            const up = h ? h.above : null, dn = h ? h.below : null;
            rows.push([
                c.func, up ? up.tag : "", up ? deviceName(up.cell) : "", h ? "1" : "",
                CORE_COLORS[i] || ("C" + (i + 1)),
                dn ? deviceName(dn.cell) : "", dn ? "2" : "", dn ? dn.tag : "",
                c.name, c.spec, String(i + 1), "",
            ]);
        }
    }
    return { pfx: "cdg", rows: rows.slice(0, cap), total: rows.length, cap };
}

// ── 6. 端子排总览 ──────────────────────────────────────────────────────────
function collectStrips(pages) {
    const strips = new Map();
    for (const p of pages) {
        for (const c of p.cells) {
            if (!isNode(c) || symOf(c) !== "Terminal") continue;
            const at = atOf(c);
            const name = at["端子排"] || (c.data && c.data.strip) || "(未分组)";
            if (!strips.has(name)) strips.set(name, { name, func: "", items: [], page: p });
            const s = strips.get(name);
            s.items.push({ cell: c, label: labelOf(c), func: at["功能"] || "", pot: at["电位"] || at["电位名称"] || "" });
            if (!s.func && at["功能"]) s.func = at["功能"];
        }
    }
    return [...strips.values()];
}

function reportTerminalStripOverview(strips, cap, diagTag) {
    const rows = strips.map((s) => {
        const pe = s.items.filter((x) => /PE|保护接地|接地/i.test(x.func + x.pot + x.label)).length;
        const nn = s.items.filter((x) => /^N\b|中性/i.test(x.func + x.pot)).length;
        return [
            s.name, s.func, "1", String(s.items.length), String(pe), String(nn),
            String(s.items.length), diagTag || "",
        ];
    });
    return { pfx: "tso", rows: rows.slice(0, cap), total: strips.length, cap };
}

// ── 7. 端子图表 ────────────────────────────────────────────────────────────
function reportTerminalDiagram(pages, idx, cap) {
    const rows = [];
    for (const p of pages) {
        const edges = p.cells.filter((c) => c.shape === "edge");
        for (const c of p.cells) {
            if (!isNode(c) || symOf(c) !== "Terminal") continue;
            const side = (port) => {
                const e = edges.find((x) => (x.source && x.source.cell === c.id && String(x.source.port) === port)
                    || (x.target && x.target.cell === c.id && String(x.target.port) === port));
                if (!e) return { wire: "", other: null };
                const otherId = (e.source && e.source.cell === c.id) ? (e.target && e.target.cell) : (e.source && e.source.cell);
                return { wire: (e.data && e.data.wireNumber) || "", other: idx.get(otherId) || null };
            };
            const top = side("1"), bot = side("2");
            rows.push([
                deviceName(c), "", "", "1", "",
                top.other ? deviceName(top.other.cell) : "",
                bot.other ? deviceName(bot.other.cell) : "",
                "2", "", "",
                bot.wire, bot.other ? bot.other.tag : "",
            ]);
        }
    }
    return { pfx: "tdg", rows: rows.slice(0, cap), total: rows.length, cap };
}

// ── 电缆图表页的占位符宏 ───────────────────────────────────────────────────
function cableMacros(cables) {
    if (!cables.length) return null;
    const c = cables[0];
    return {
        CABLE_NAME: c.name, CABLE_SPEC: c.spec, CABLE_FUNC: c.func,
        CABLE_CORES: c.cores ? String(c.cores) : "", CABLE_SECTION: sectionOf(c.spec),
        // 演示工程未登记电缆长度 —— 用 "—" 明确表示"未填"，避免宏原样残留 $(CABLE_LENGTH)
        CABLE_LENGTH: "—", CABLE_VOLTAGE: c.volt,
    };
}

// ══════════════════════════════════════════════════════════════════════════
//  对外入口
// ══════════════════════════════════════════════════════════════════════════
export const ROW_CAP = {
    F06_001: 26,   // 图纸目录    headH 30 + 26×23 = 628
    F24_001: 23,   // 结构标识符总览 headH 34 + 23×26 = 632
    F02_001: 23,   // 部件汇总表   headH 40 + 23×26 = 638
    F10_003: 26,   // 电缆总览    headH 24 + 26×24 = 648
    F09_002: 21,   // 电缆图表    （信息条 76 + headH 28 + 21×26）
    F14_001: 22,   // 端子排总览   headH 54 + 22×26 = 626
    F13_001: 28,   // 端子图表    headH 30 + 28×22 = 646
};

export function buildReport(pages, meta) {
    const idx = indexCells(pages);
    const cables = collectCables(pages, idx);
    const parts = collectParts(pages, meta);
    const strips = collectStrips(pages);

    // 端子图表页（跨页报表：端子排总览的「端子图的图页」列要指向它）
    const termDiagPage = pages.find((p) => p.form === "Table_TerminalDiagram");
    const cableDiagPage = pages.find((p) => p.form === "Table_CableDiagram");

    const dir = reportDrawingDirectory(pages, meta, ROW_CAP.F06_001);
    const str = reportStructureOverview(pages, meta, ROW_CAP.F24_001);
    const cab = reportCableOverview(cables, ROW_CAP.F10_003);
    const tso = reportTerminalStripOverview(strips, ROW_CAP.F14_001, termDiagPage ? pageTag(termDiagPage) : "");
    // 端子图表是**跨页报表**：一行一只端子，取全工程的端子（不是页内）
    const tdg = reportTerminalDiagram(pages, idx, ROW_CAP.F13_001);

    const bomPages = [];
    for (let i = 0; i * ROW_CAP.F02_001 < parts.length; i++) {
        bomPages.push(reportPartSummary(parts, i * ROW_CAP.F02_001, ROW_CAP.F02_001));
    }
    if (!bomPages.length) bomPages.push(new Array(ROW_CAP.F02_001).fill(new Array(8).fill("")));

    // 逐页下发
    const perPage = {};
    const pageWith = (form) => pages.find((p) => p.form === form);
    const put = (p, obj) => { if (!p) return; perPage[p.id] = Object.assign(perPage[p.id] || {}, obj); };

    put(pageWith("Table_DrawingDirectory"), { tables: { F06_001: dir } });
    put(pageWith("Table_StructureOverview"), { tables: { F24_001: str } });
    put(pageWith("Table_CableOverview"), { tables: { F10_003: cab } });
    put(pageWith("Table_TerminalStripOverview"), { tables: { F14_001: tso } });

    // 部件汇总表：按页拆（第 1 页 + 续页），续页覆盖表单标题
    const bomHosts = pages.filter((p) => p.form === "Table_PartSummary");
    bomHosts.forEach((p, i) => {
        const rows = bomPages[i] || new Array(ROW_CAP.F02_001).fill(new Array(8).fill(""));
        put(p, { tables: { F02_001: { pfx: "bom", rows } } });
        if (i > 0) put(p, { formAttrs: { formTitle: i === 1 ? "部件汇总表（续）" : `部件汇总表（续 ${i}）` } });
    });

    // 电缆图表：跨页报表 —— 全工程电缆的芯线接续表 + 信息条宏（取首根作代表）
    if (cableDiagPage) {
        put(cableDiagPage, {
            tables: { F09_002: reportCableDiagram(cables, ROW_CAP.F09_002) },
            macros: cableMacros(cables),
        });
    }

    // 端子图表：跨页报表 —— 全工程端子
    if (termDiagPage) put(termDiagPage, { tables: { F13_001: tdg } });

    const stats = {
        pages: pages.length,
        rows: {
            图纸目录: dir.total, 结构标识符总览: str.total, 部件汇总表: parts.length,
            电缆总览: cables.length,
            电缆图表: cables.reduce((s, c) => s + Math.max(c.cores, c.hits.length, 1), 0),
            端子排总览: strips.length, 端子图表: tdg.total,
        },
        bomPages: bomPages.length,
        parts: parts.map((g) => ({ key: g.order || g.model, n: g.n, desc: g.desc })),
        cables: cables.map((c) => ({ name: c.name, spec: c.spec, cores: c.cores, from: c.from, to: c.to, page: c.page.title })),
        strips: strips.map((s) => ({ name: s.name, n: s.items.length, func: s.func })),
    };

    return { perPage, stats };
}
