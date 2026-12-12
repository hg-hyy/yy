#!/usr/bin/env node
// ============================================================
// probe-cad-export-color.mjs —— 「导出 DWG 后文字看不清」诊断探针
//
//   用户报障（2026-11-14）：
//     「导出dwg，打开后文字蓝色，看不清」
//
//   机理：DWG/DXF 用 ACI（AutoCAD 颜色索引）着色。前端 exportCadEntities()
//   把 CSS 颜色**按色相粗分**成 ACI —— 其中
//       `b > 140 && r < 160  → ACI 5（纯蓝 0,0,255）`
//   而 CAD 模型空间默认**黑底**，纯蓝在黑底上的 WCAG 对比度只有 ≈2.4:1
//   （ACI 7 白是 21:1、ACI 3 绿 15:1、ACI 2 黄 19:1）。所以"映射到 5"就等于"看不见"。
//
//   本探针在真实 Chromium 里加载真实工程页，调**产品自己的** exportCadEntities()，
//   把每条 TEXT 实体的 ACI 拿出来，按"该 ACI 在 CAD 黑底上的对比度"分档，
//   报出：① ACI 分布；② 落在低对比档（5 蓝 / 1 红 / 8 深灰）的文字样本与原 CSS 色。
//
//   使用方法：
//     node probe-cad-export-color.mjs            # 抽查代表页（图框/安装板/PLCCPU/控制回路）
//     node probe-cad-export-color.mjs --all      # 全量页
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, mkdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";
import { listProjects } from "./probe-project.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");

const CANDIDATES = [
    process.env.CHROME_PATH,
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
].filter(Boolean);
const findBrowser = () => CANDIDATES.find((p) => existsSync(p));
const freePort = () => new Promise((res, rej) => {
    const s = net.createServer(); s.unref();
    s.on("error", rej);
    s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
});
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

class Cdp {
    constructor(ws) {
        this.ws = ws; this.id = 0; this.pending = new Map();
        ws.addEventListener("message", (ev) => {
            const m = JSON.parse(ev.data);
            if (m.id && this.pending.has(m.id)) {
                const { resolve, reject } = this.pending.get(m.id);
                this.pending.delete(m.id);
                m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result);
            }
        });
    }
    send(method, params = {}, sessionId) {
        const id = ++this.id;
        const payload = { id, method, params };
        if (sessionId) payload.sessionId = sessionId;
        return new Promise((resolve, reject) => {
            this.pending.set(id, { resolve, reject });
            this.ws.send(JSON.stringify(payload));
        });
    }
}

let pass = 0, fail = 0;
function ok(name, cond, extra) {
    if (cond) { pass++; console.log(`  ✓ ${name}`); }
    else { fail++; console.log(`  ✗ ${name}${extra ? "  → " + extra : ""}`); }
}

// ---------------------------------------------------------------- ACI 语义
// AutoCAD 索引色（1~9）在**黑底模型空间**里的实际 RGB。
// 对比度 = 与 (0,0,0) 的 WCAG 比值；<3 基本读不出，3~4.5 勉强，>4.5 可读。
const ACI_RGB = {
    1: [255, 0, 0], 2: [255, 255, 0], 3: [0, 255, 0], 4: [0, 255, 255],
    5: [0, 0, 255], 6: [255, 0, 255], 7: [255, 255, 255], 8: [128, 128, 128],
    9: [192, 192, 192],
};
const relLum = (rgb) => {
    const f = (u) => { u /= 255; return u <= 0.03928 ? u / 12.92 : Math.pow((u + 0.055) / 1.055, 2.4); };
    return 0.2126 * f(rgb[0]) + 0.7152 * f(rgb[1]) + 0.0722 * f(rgb[2]);
};
const contrastOnBlack = (aci) => {
    const c = ACI_RGB[aci];
    if (!c) return 21;                       // 15~255 是调色板，多为亮色，不在此判
    return (relLum(c) + 0.05) / 0.05;
};
const ACI_NAMES = {
    1: "红", 2: "黄", 3: "绿", 4: "青", 5: "蓝(★低对比)", 6: "品红", 7: "白/黑(自适应)",
    8: "深灰", 9: "浅灰",
};

// ---------------------------------------------------------------- 选页
/** 代表页：覆盖「图框标题栏」「安装板标识符」「PLC 端口标签」「控制回路」四类文字来源 */
function pickPages(all) {
    const want = [/安装|布置|面板/, /PLC|CPU|IO/, /控制|主回路|电机/, /电源|分配|总配/];
    const picked = [];
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            const title = String(pg.Title || "");
            if (!pg.JsonContent) continue;
            for (const re of want) {
                if (re.test(title) && !picked.some((x) => x.pg === pg)) {
                    picked.push({ proj, pg });
                    re.__used = true;
                }
            }
        }
    }
    if (!picked.length) {
        for (const { proj } of listProjects()) {
            for (const pg of proj.Pages || []) {
                if (pg.JsonContent) { picked.push({ proj, pg }); break; }
            }
            if (picked.length) break;
        }
    }
    return all ? allPages() : picked.slice(0, 6);
}
function allPages() {
    const out = [];
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) if (pg.JsonContent) out.push({ proj, pg });
    }
    return out;
}

// ---------------------------------------------------------------- 页内采集
// ★ 这里刻意**复刻** cadAciFromCss，而不是调用它（它在 7.bridge.js 里是模块内函数，
//   没挂到 window）。复刻版本一旦与产品实现漂移，本探针就会自说自话 ——
//   所以下面 FIRST_ASSERT 会真正调 exportCadEntities()，用产品产出的 color 对账。
const COLLECT = `(() => {
  // ★ 判据直接用**产品实现**（7.bridge.js 已把 cadAciFromCss / cadAciForText 挂到 window）。
  //   复刻一份映射在后端算，等于"自己考自己"；第三层才退化到复刻，并在报告里标出来。
  const aciFn = (typeof window.cadAciForText === "function") ? window.cadAciForText : null;
  const aci = (css, fb) => {
    if (aciFn) return aciFn(css);
    if (!css || css === "none" || css === "transparent") return fb || 7;
    const m = /rgba?\\(\\s*(\\d+)\\s*,\\s*(\\d+)\\s*,\\s*(\\d+)/i.exec(css);
    if (!m) return fb || 7;
    const r = +m[1], g = +m[2], b = +m[3];
    const max = Math.max(r, g, b), min = Math.min(r, g, b);
    if (max - min < 24) { if (max >= 190) return 7; if (max <= 70) return 7; return 8; }
    if (b > 150 && g >= b && r < 150) return 4;
    if (r > 150 && g > 150 && b < 110) return 2;
    if (g > 140 && r < 150 && b < 150) return 3;
    if (b > 140 && r < 160) return 5;
    if (r > 150 && b > 150) return 6;
    if (r > 150 && g < 140) return 1;
    return fb || 8;
  };

  // ① 产品真实产出
  const raw = JSON.parse(window.exportCadEntities() || "{}");
  const ents = raw.entities || [];
  const blocks = raw.blocks || [];
  const texts = ents.filter(function (e) { return String(e.type || "").toLowerCase() === "text"; });
  const inserts = ents.filter(function (e) { return String(e.type || "").toLowerCase() === "insert"; });
  const dist = {};
  texts.forEach(function (e) { const c = Number(e.color) || 0; dist[c] = (dist[c] || 0) + 1; });

  // ★ 线条/图形图元的 ACI 分布 —— 上一轮只查 TEXT，表格框线（#334155 slate 蓝灰）
  //   被旧映射判成 ACI 5 蓝、全页线条变蓝的漏网就是这里。线条同样要过黑底可读闸门。
  const shapeEnts = ents.filter(function (e) {
    const t = String(e.type || "").toLowerCase();
    return t !== "text" && t !== "insert";
  });
  const shapeDist = {};
  shapeEnts.forEach(function (e) { const c = Number(e.color) || 0; shapeDist[c] = (shapeDist[c] || 0) + 1; });

  // 块自检：块内文字最终也会进 DWG，同样要过可读性闸门
  const blockTextColors = {};
  const blockShapeColors = {};
  let blockEntN = 0, emptyBlocks = 0;
  blocks.forEach(function (b) {
    const inner = b.entities || [];
    blockEntN += inner.length;
    if (!inner.length) emptyBlocks += 1;
    inner.forEach(function (e) {
      const t = String(e.type || "").toLowerCase();
      const c = Number(e.color) || 0;
      if (t === "text") { blockTextColors[c] = (blockTextColors[c] || 0) + 1; return; }
      blockShapeColors[c] = (blockShapeColors[c] || 0) + 1;
    });
  });

  // ② 逐条回查原 CSS 色（导出时会清选中态，这里重新扫一遍 SVG 文字）
  const svg = document.querySelector("#container svg.x6-graph-svg") || document.querySelector("#container svg");
  const rows = [];
  if (svg) {
    const els = svg.querySelectorAll("text");
    for (let i = 0; i < els.length; i += 1) {
      const el = els[i];
      if (el.closest(".x6-port-body")) continue;
      if (el.closest('[class*="x6-widget"]')) continue;
      if (el.closest(".x6-cell-tools")) continue;
      const cs = getComputedStyle(el);
      if (cs.display === "none" || cs.visibility === "hidden") continue;
      if (parseFloat(cs.opacity || "1") === 0) continue;
      const fill = (cs.fill || "").toLowerCase();
      if (!fill || fill === "none" || fill.indexOf("rgba(0, 0, 0, 0)") === 0 || fill.indexOf("transparent") === 0) continue;
      rows.push({
        text: String(el.textContent || "").trim().slice(0, 18),
        fill: fill,
        aci: aci(fill, 7),
        cls: String(el.getAttribute("class") || "").slice(0, 40),
      });
    }
  }
  const byFill = {};
  rows.forEach(function (r) {
    const k = r.fill + " → " + r.aci;
    if (!byFill[k]) byFill[k] = { fill: r.fill, aci: r.aci, n: 0, sample: [] };
    byFill[k].n += 1;
    if (byFill[k].sample.length < 3) byFill[k].sample.push(r.text);
  });

  return JSON.stringify({
    theme: window.isLightCanvasTheme && window.isLightCanvasTheme() ? "light" : "dark",
    usedProductMapper: !!aciFn,
    textEntities: texts.length,
    dist: dist,
    totalEntities: ents.length,
    liveTextEls: rows.length,
    byFill: Object.values(byFill).sort(function (a, b) { return b.n - a.n; }),
    blocks: blocks.length,
    inserts: inserts.length,
    blockEntities: blockEntN,
    emptyBlocks: emptyBlocks,
    blockNames: blocks.map(function (b) { return b.name; }).slice(0, 6),
    blockTextColors: blockTextColors,
    shapeEnts: shapeEnts.length,
    shapeDist: shapeDist,
    blockShapeColors: blockShapeColors,
  });
})()`;

async function main() {
    const useAll = process.argv.includes("--all");
    // --dump=<dir>：把第一页的 exportCadEntities() 原始 JSON 落盘，
    // 供 dxf-block-check --json 做"真实工程 → DXF → DWG → 回转"的端到端核对。
    const dumpArg = process.argv.find((a) => a.startsWith("--dump="));
    const dumpDir = dumpArg ? dumpArg.slice("--dump=".length) : null;
    const pages = pickPages(useAll);
    if (!pages.length) { console.error("没找到任何工程页"); process.exit(2); }

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "cadcol-" + Date.now());
    const child = spawn(browser, [
        "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
        "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
        "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
    ], { stdio: "ignore" });

    const badTexts = [];   // 汇总：黑底上读不出的 TEXT
    const allBlockChecks = [];
    let dumped = false;
    let totalText = 0;

    try {
        await sleep(900);
        const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
        const target = list.find((t) => t.type === "page");
        const ws = new WebSocket(target.webSocketDebuggerUrl);
        await new Promise((res, rej) => {
            ws.addEventListener("open", res, { once: true });
            ws.addEventListener("error", rej, { once: true });
        });
        const cdp = new Cdp(ws);
        const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
        const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
        await cdp.send("Runtime.enable", {}, sessionId);
        const ev = async (expr) => {
            const r = await cdp.send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true }, sessionId);
            if (r?.exceptionDetails) console.error("  [页面异常]", (r.exceptionDetails.exception?.description || "").slice(0, 300));
            return r?.result?.value;
        };
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram && window.exportCadEntities)")) break; }

        console.log(`\n检查 ${pages.length} 页。判据：ACI 在黑底上的对比度 ≥ 3.0（≈ 能读）。\n`);

        for (const { proj, pg } of pages) {
            await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
            await sleep(1600);

            if (dumpDir && !dumped) {
                // 只 dump 一页（第一页）：多页会互相覆盖，最后一个才是"某页"，容易误判
                dumped = true;
                const rawJson = await ev("window.exportCadEntities()");
                if (rawJson) {
                    const { mkdirSync, writeFileSync } = await import("node:fs");
                    mkdirSync(dumpDir, { recursive: true });
                    const f = `${dumpDir}/export.json`;
                    writeFileSync(f, rawJson, "utf8");
                    console.log(`  · 已落盘真实几何：${f}（${(rawJson.length / 1024).toFixed(1)} KB）`);
                }
            }

            const r = JSON.parse((await ev(COLLECT)) || "{}");
            totalText += r.textEntities || 0;

            const distLine = Object.keys(r.dist || {})
                .sort((a, b) => r.dist[b] - r.dist[a])
                .map((k) => `${k}:${r.dist[k]}${ACI_NAMES[k] ? "(" + ACI_NAMES[k] + ")" : ""}`)
                .join("  ");
            console.log(`— ${proj.ProjectName} / ${pg.Title}  [${r.theme}]  TEXT ${r.textEntities} / 实体 ${r.totalEntities}`
                + ` / 块 ${r.blocks}（块内 ${r.blockEntities} 图元）/ 块引用 ${r.inserts}`);
            console.log(`    ACI 分布（顶层文字）：${distLine || "(无)"}`);
            if ((r.blockNames || []).length) console.log(`    块名：${r.blockNames.join(", ")}`);

            const bad = [];
            for (const g of r.byFill || []) {
                const cr = contrastOnBlack(g.aci);
                if (cr < 3.0) {
                    bad.push(g);
                    console.log(`    ✗ ${g.fill} → ACI ${g.aci}（${ACI_NAMES[g.aci] || "?"}，黑底对比 ${cr.toFixed(2)}:1）×${g.n}  样本：${g.sample.join(" / ")}`);
                }
            }
            for (const [aciStr, n] of Object.entries(r.blockTextColors || {})) {
                const aciNum = Number(aciStr);
                const cr = contrastOnBlack(aciNum);
                if (cr < 3.0) {
                    bad.push({ fill: `(块内文字)`, aci: aciNum, n, sample: [] });
                    console.log(`    ✗ 块内文字 ACI ${aciNum}（${ACI_NAMES[aciNum] || "?"}，黑底对比 ${cr.toFixed(2)}:1）×${n}`);
                }
            }
            // 线条/图形（顶层 + 块内）：表格框线全蓝漏网教训 —— 线条同样要过黑底闸门
            const shapeGroups = [r.shapeDist || {}, r.blockShapeColors || {}];
            for (const gsrc of shapeGroups) {
                for (const [aciStr, n] of Object.entries(gsrc)) {
                    const aciNum = Number(aciStr);
                    const cr = contrastOnBlack(aciNum);
                    if (cr < 3.0) {
                        bad.push({ fill: `(线条/图形)`, aci: aciNum, n, sample: [] });
                        console.log(`    ✗ 线条/图形 ACI ${aciNum}（${ACI_NAMES[aciNum] || "?"}，黑底对比 ${cr.toFixed(2)}:1）×${n}`);
                    }
                }
            }
            if (!bad.length) console.log("    ✓ 没有低对比字色/线色（含块内）");
            badTexts.push({ page: `${proj.ProjectName} / ${pg.Title}`, bad, textN: r.textEntities });

            allBlockChecks.push({ page: `${proj.ProjectName} / ${pg.Title}`, r });
        }

        // ---- 判据 ----
        console.log("\n===== 汇总 =====");
        const badPages = badTexts.filter((p) => p.bad.length);
        const badTotal = badPages.reduce((s, p) => s + p.bad.reduce((t, g) => t + g.n, 0), 0);
        const aci5 = badPages.reduce((s, p) => s + p.bad.filter((g) => g.aci === 5).reduce((t, g) => t + g.n, 0), 0);
        console.log(`扫描文字实体 ${totalText} 个；低对比 ${badTotal} 个（其中 ACI 5 蓝 ${aci5} 个）`);

        ok("导出的 TEXT 没有落在 CAD 黑底读不出的 ACI（5 蓝 / 1 红 / 8 深灰）",
            badTotal === 0, `${badTotal} 个，涉及 ${badPages.length} 页`);
        ok("特别地：没有 TEXT 被映射成 ACI 5 蓝", aci5 === 0, `${aci5} 个`);

        // ---- 线条（表格框线全蓝的事故出口）----
        const shapeAci5 = badPages.reduce((s, p) =>
            s + p.bad.filter((g) => g.aci === 5 && g.fill === "(线条/图形)").reduce((t, g) => t + g.n, 0), 0);
        ok("线条/图形（含块内）没有落在 CAD 黑底读不出的 ACI —— 表格框线不许变蓝",
            shapeAci5 === 0 && !badPages.some((p) => p.bad.some((g) => g.fill === "(线条/图形)")),
            `ACI 5 线条 ${shapeAci5} 个`);

        // ---- 块（用户要求：导出后元件在 DWG 里必须是块）----
        console.log("\n===== 块结构 =====");
        const withBlocks = allBlockChecks.filter((p) => p.r.blocks > 0);
        const totalBlocks = allBlockChecks.reduce((s, p) => s + (p.r.blocks || 0), 0);
        const totalInserts = allBlockChecks.reduce((s, p) => s + (p.r.inserts || 0), 0);
        const emptyBlocks = allBlockChecks.reduce((s, p) => s + (p.r.emptyBlocks || 0), 0);
        const dupNames = allBlockChecks.flatMap((p) => {
            const names = p.r.blockNames || [];
            return names.filter((n, i) => names.indexOf(n) !== i).map((n) => `${p.page}:${n}`);
        });
        console.log(`含元件的页 ${withBlocks.length}/${allBlockChecks.length}；块定义 ${totalBlocks} 个；块引用 ${totalInserts} 个`);

        ok("有元件的页都产出了块（不是全都摊成散图元）", withBlocks.length > 0, `${withBlocks.length} 页`);
        ok("块定义数 == 块引用数（每个元件恰好一条 INSERT）",
            totalBlocks === totalInserts, `${totalBlocks} vs ${totalInserts}`);
        ok("没有空块（块内至少 1 个图元）", emptyBlocks === 0, `${emptyBlocks} 个空块`);

        const usedMapper = allBlockChecks.every((p) => p.r.usedProductMapper);
        ok("判据用的是产品自己的 cadAciForText（不是探针复刻）", usedMapper,
            usedMapper ? "" : "有页退化成复刻映射，结论可信度下降");

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch { /* 忽略 */ }
    }
    process.exit(fail ? 1 : 0);
}

main().catch((e) => { console.error(e); process.exit(2); });
