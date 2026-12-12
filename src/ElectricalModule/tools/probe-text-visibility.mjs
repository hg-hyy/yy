#!/usr/bin/env node
// ============================================================
// probe-text-visibility.mjs —— 「文字必须看得见」诊断探针
//
//   用户报障（2026-11-14）：
//     「设备标识符，图框文本，黑色，白色下全部看不清了」
//
//   本探针在真实 Chromium 里把**所有文字图元**（tag=text）的字色拿出来，
//   分别与暗底 #0A0E1A / 白底 #FAF6EE 算 WCAG 对比度，回答：
//     ① 哪些文字被改成了 transparent / none（= 彻底没了）；
//     ② 哪些文字与当前底色对比度 < 1.5:1（= 看不清）；
//     ③ 切白底再切回暗底，字色是否还能复原（快照是否被污染）；
//   并各截一张暗底/白底整图 + 一张放大图，供人眼复核。
//
//   ★ 判据按 tagName 判定"这是文字"，与 5.interactions.js 的
//     transparentizeCellFills 同口径（selector 藏在 contentGroup.children 里）。
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";
import { listProjects } from "./probe-project.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const OUT = "C:/temp/text-visibility";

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
const note = (name, extra) => console.log(`  · ${name}${extra ? "  → " + extra : ""}`);

/** 页内 selector → tagName（与 5.interactions.js 的 __cellTagMap 同口径） */
function tagMapOf(cell) {
    const tag = Object.create(null);
    (function walk(list) {
        (list || []).forEach((n) => {
            if (!n) return;
            if (n.selector) tag[n.selector] = String(n.tagName || "").toLowerCase();
            if (Array.isArray(n.children)) walk(n.children);
        });
    })(cell.markup || []);
    return tag;
}
const hexRgb = (c) => {
    const m = /^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$/.exec(String(c || "").trim());
    if (!m) return null;
    let h = m[1];
    if (h.length === 3) h = h[0] + h[0] + h[1] + h[1] + h[2] + h[2];
    return [parseInt(h.slice(0, 2), 16), parseInt(h.slice(2, 4), 16), parseInt(h.slice(4, 6), 16)];
};
const relLum = (rgb) => {
    const f = (u) => { u /= 255; return u <= 0.03928 ? u / 12.92 : Math.pow((u + 0.055) / 1.055, 2.4); };
    return 0.2126 * f(rgb[0]) + 0.7152 * f(rgb[1]) + 0.0722 * f(rgb[2]);
};
const contrastOf = (a, b) => {
    if (!a || !b) return 0;
    const L1 = relLum(a), L2 = relLum(b);
    return (Math.max(L1, L2) + 0.05) / (Math.min(L1, L2) + 0.05);
};

/**
 * 选页：**优先挑"深色文字最多"的页**。
 *   用户报障的正是这类页（安装板/面板布置、总电源分配）——
 *   它们的设备标识符与图框文本本来就写成深色（#0F172A / #1E293B），
 *   在暗底上"深底深字"、在白底上又被填充映射表翻成白字，两副面孔都读不出来。
 *   随机挑一页很容易挑到"全浅色字"的正常页，探针就会假通过。
 */
function pickPage() {
    let best = null;
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j; try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const cells = j.cells || [];
            let darkText = 0, textN = 0;
            for (const c of cells) {
                const tag = tagMapOf(c);
                for (const [sel, a] of Object.entries(c.attrs || {})) {
                    if (!a || typeof a !== "object" || tag[sel] !== "text") continue;
                    textN += 1;
                    const rgb = hexRgb(a.fill);
                    if (rgb && relLum(rgb) < 0.25) darkText += 1;
                }
            }
            const score = darkText * 8 + textN * 0.5 + cells.length * 0.1;
            if (!best || score > best.score) {
                best = { score, darkText, textN, cells: cells.length, proj, pg };
            }
        }
    }
    return best;
}

// 页面内：把每个 cell 的文字图元字色拿出来（含 selector / fill / 快照值）
const COLLECT = `(() => {
  const BGL = "#0A0E1A", BGW = "#FAF6EE";
  const isText = (t) => t === "text" || t === "tspan" || t === "textpath" || t === "foreignobject";
  const parse = (c) => {
    if (!c || typeof c !== "string") return null;
    let s = c.trim().toLowerCase();
    if (s === "transparent" || s === "none" || s === "") return { k: s || "empty" };
    if (s[0] === "#") {
      if (s.length === 4) s = "#" + s[1]+s[1]+s[2]+s[2]+s[3]+s[3];
      if (s.length === 7) return { r: parseInt(s.slice(1,3),16), g: parseInt(s.slice(3,5),16), b: parseInt(s.slice(5,7),16) };
      return null;
    }
    const m = /^rgba?\\(\\s*(\\d+)\\s*,\\s*(\\d+)\\s*,\\s*(\\d+)\\s*(?:,\\s*([\\d.]+)\\s*)?\\)$/.exec(s);
    if (!m) return null;
    return { r:+m[1], g:+m[2], b:+m[3], a: m[4] === undefined ? 1 : parseFloat(m[4]) };
  };
  const lum = (v) => {
    const f = (u) => { u /= 255; return u <= 0.03928 ? u/12.92 : Math.pow((u+0.055)/1.055, 2.4); };
    return 0.2126*f(v.r) + 0.7152*f(v.g) + 0.0722*f(v.b);
  };
  const contrast = (a, b) => {
    const L1 = Math.max(lum(a), lum(b)), L2 = Math.min(lum(a), lum(b));
    return (L1 + 0.05) / (L2 + 0.05);
  };
  const bgDark = { r:0x0A, g:0x0E, b:0x1A }, bgLight = { r:0xFA, g:0xF6, b:0xEE };
  const dark = !!window.isLightCanvasTheme() === false;

  const rows = [];
  (window.graph.getCells() || []).forEach(function (c) {
    if (c.isEdge && c.isEdge()) {
      (c.getLabels ? c.getLabels() : []).forEach(function (lb, i) {
        const a = (lb && lb.attrs) || {};
        const t = a.label || {};
        if (t.text === undefined) return;
        rows.push({ kind: "edgeLabel", type: "EdgeLabel", sel: "label[" + i + "]", fill: String(t.fill), text: String(t.text).slice(0, 24) });
      });
      return;
    }
    const d = (c.getData && c.getData()) || {};
    const type = String(d.symbolType || c.shape || "");
    const mk = (c.getMarkup ? c.getMarkup() : null) || [];
    const tagOf = {};
    (function walk(list) {
      (list || []).forEach(function (m) {
        if (!m) return;
        if (m.selector) tagOf[m.selector] = String(m.tagName || "").toLowerCase();
        if (Array.isArray(m.children)) walk(m.children);
      });
    })(mk);
    const attrs = (c.getAttrs ? c.getAttrs() : null) || {};
    const snap = c.__themeBaseAttrs || null;
    Object.keys(attrs).forEach(function (sel) {
      const a = attrs[sel];
      if (!a || typeof a !== "object") return;
      if (!isText(tagOf[sel] || "")) return;
      rows.push({
        kind: "node", type: type, sel: sel, fill: String(a.fill),
        snap: snap ? String(snap[sel + "/fill"]) : "(无快照)",
        text: String(a.text || "").replace(/\\n/g, "⏎").slice(0, 24),
      });
    });
  });

  const invisible = [], lowContrast = [], blindBoth = [];
  rows.forEach(function (r) {
    const p = parse(r.fill);
    if (!p || p.k === "transparent" || p.k === "none" || p.k === "empty" || (p.a !== undefined && p.a === 0)) {
      invisible.push(r); return;
    }
    if (p.r === undefined) return;
    r.crDark = Math.round(contrast(p, bgDark) * 100) / 100;
    r.crLight = Math.round(contrast(p, bgLight) * 100) / 100;
    // 「当前主题下看不清」= 与**当前底色**的对比度不足；
    // 「两种底色都看不清」才是设计缺陷（同一字色不可能同时适配黑白底）。
    const cur = dark ? r.crDark : r.crLight;
    if (Math.max(r.crDark, r.crLight) < 3.0) blindBoth.push(r);
    else if (cur < 3.0) lowContrast.push(r);
  });

  // 按 selector 汇总（同一 selector 多次出现只报一次）
  const uniq = (arr) => {
    const m = {};
    arr.forEach(function (r) {
      const k = r.type + "|" + r.sel + "|" + r.fill;
      if (!m[k]) m[k] = Object.assign({}, r, { n: 1 });
      else m[k].n += 1;
    });
    return Object.values(m).sort(function (a, b) { return b.n - a.n; });
  };

  return JSON.stringify({
    theme: dark ? "dark" : "light",
    totalText: rows.length,
    invisible: uniq(invisible).slice(0, 30),
    invisibleCount: invisible.length,
    lowContrast: uniq(lowContrast).slice(0, 80),
    lowContrastCount: lowContrast.length,
    blindBoth: uniq(blindBoth).slice(0, 30),
    blindBothCount: blindBoth.length,
    // 快照被写成 transparent 的证据（= 文字被"记住"成透明）
    snapTransparent: uniq(rows.filter(function (r) { return String(r.snap) === "transparent"; }).map(function (r) { return { type: r.type, sel: r.sel, fill: r.snap, n: 1 }; })).slice(0, 20),
  });
})()`;

async function main() {
    mkdirSync(OUT, { recursive: true });
    const picked = pickPage();
    if (!picked) { console.error("没找到任何工程页"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}  页面=${picked.pg.Title}  cells=${picked.cells}  深色文字=${picked.darkText}/${picked.textN}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "txvis-" + Date.now());
    const child = spawn(browser, [
        "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
        "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
        "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
    ], { stdio: "ignore" });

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
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }

        const shoot = async (name, zoom) => {
            try {
                if (zoom === "fit") {
                    await ev(`(() => { if (window.graph.zoomToFit) window.graph.zoomToFit({ padding: 8 }); else if (window.graph.zoomToFit) window.graph.zoomToFit(); return 0; })()`);
                    await sleep(700);
                } else if (zoom) {
                    await ev(`(() => { if (window.graph.zoomTo) window.graph.zoomTo(${zoom}); return 0; })()`);
                    await sleep(600);
                }
                await cdp.send("Page.enable", {}, sessionId);
                const shot = await cdp.send("Page.captureScreenshot", { format: "png" }, sessionId);
                writeFileSync(resolve(OUT, name + ".png"), Buffer.from(shot.data, "base64"));
                console.log(`  截图：${resolve(OUT, name + ".png")}`);
            } catch (e) { console.log("  截图失败：" + String((e && e.message) || e)); }
        };

        const report = (title, r) => {
            console.log(`\n===== ${title} =====`);
            console.log(`文字图元 ${r.totalText} 个；不可见 ${r.invisibleCount}；当前底色对比不足 ${r.lowContrastCount}；两底都看不见 ${r.blindBothCount}`);
            if (r.invisibleCount) console.log("  不可见（transparent/none）：\n" + JSON.stringify(r.invisible, null, 2));
            if (r.blindBothCount) console.log("  ★ 两种底色都看不清：\n" + JSON.stringify(r.blindBoth, null, 2));
            if (r.lowContrastCount) console.log("  当前底色对比不足：\n" + JSON.stringify(r.lowContrast, null, 2));
            if ((r.snapTransparent || []).length) console.log("  ★ 快照被写成 transparent：\n" + JSON.stringify(r.snapTransparent, null, 2));
        };

        // ── 暗底 ──────────────────────────────────────────────
        await ev(`window.loadDiagram(${JSON.stringify(picked.pg.JsonContent)})`);
        await sleep(1800);
        let r = JSON.parse(await ev(COLLECT) || "{}");
        report("① 暗底（默认主题）", r);
        await shoot("dark-fit", "fit");
        await shoot("dark");
        await shoot("dark-zoom", 2.0);

        // ── 白底 ──────────────────────────────────────────────
        await ev(`window.applyGridBackground("#FAF6EE")`);
        await sleep(1200);
        const rw = JSON.parse(await ev(COLLECT) || "{}");
        report("② 白底（#FAF6EE）", rw);
        await shoot("light-fit", "fit");
        await shoot("light");
        await shoot("light-zoom", 2.0);

        // ── 切回暗底（可逆性）──────────────────────────────────
        await ev(`window.applyGridBackground("#0A0E1A")`);
        await sleep(1200);
        const rd = JSON.parse(await ev(COLLECT) || "{}");
        report("③ 切回暗底", rd);

        ok("暗底：没有文字被改成 transparent/none", r.invisibleCount === 0, `${r.invisibleCount} 处`);
        ok("暗底：没有文字在当前底色下看不清", r.lowContrastCount === 0, `${r.lowContrastCount} 处`);
        ok("白底：没有文字被改成 transparent/none", rw.invisibleCount === 0, `${rw.invisibleCount} 处`);
        ok("白底：没有文字在当前底色下看不清", rw.lowContrastCount === 0, `${rw.lowContrastCount} 处`);
        ok("没有字色在两种底色下都看不清", (r.blindBothCount || 0) === 0 && (rw.blindBothCount || 0) === 0,
            `暗 ${r.blindBothCount} / 白 ${rw.blindBothCount}`);
        ok("切回暗底：字色可复原（不可见为 0）", rd.invisibleCount === 0, `${rd.invisibleCount} 处`);
        ok("快照里没有文字项被记成 transparent",
            !(r.snapTransparent || []).length && !(rw.snapTransparent || []).length,
            `${(r.snapTransparent || []).length}/${(rw.snapTransparent || []).length}`);

        // ── ④ 脏数据自愈 ─────────────────────────────────────────────
        //   用户报障的两个真身：
        //     ① 工程 JsonContent 里存着"白底适配值"（#0F172A/#1E293B 字）——
        //        暗底上深底深字，白底上又被填充表翻成 #FFFFFF 白字；
        //     ② 历史上被透明化写成 fill:transparent 的文字。
        //   两者都必须靠 ensureCellTextReadable 就地救回来（不依赖"原来是什么色"）。
        const healExpr = `(() => {
            const frames = (window.graph.getCells() || []).filter(function (c) {
                const d = (c.getData && c.getData()) || {};
                return d.isFrame === true || /Frame/.test(String(d.symbolType || ""));
            });
            const f = frames[0];
            if (!f) return JSON.stringify({ error: "本页没有图框" });
            const orig1 = String(f.getAttrByPath("tCompany/fill"));
            const orig2 = String(f.getAttrByPath("valDesign/fill"));
            f.setAttrByPath("tCompany/fill", "#0F172A");        // ① 白底深色字（脏数据）
            f.setAttrByPath("valDesign/fill", "transparent");    // ② 被透明化污染
            window.ensureCellTextReadable(f);
            const out = {
                darkish: String(f.getAttrByPath("tCompany/fill")),
                healed: String(f.getAttrByPath("valDesign/fill")),
                bg: window.canvasBgHex(),
                light: !!window.isLightCanvasTheme(),
            };
            f.setAttrByPath("tCompany/fill", orig1);
            f.setAttrByPath("valDesign/fill", orig2);
            return JSON.stringify(out);
        })()`;
        const heal = async (label) => {
            const h = JSON.parse(await ev(healExpr) || "{}");
            if (h.error) { ok(`${label}：本页有图框可供自愈验证`, false, h.error); return; }
            const bg = hexRgb(h.bg) || [10, 14, 26];
            const cr1 = contrastOf(hexRgb(h.darkish), bg);
            const cr2 = contrastOf(hexRgb(h.healed), bg);
            ok(`${label}：#0F172A 脏字被校正到可读（≥4.5:1）`, cr1 >= 4.4, `fill=${h.darkish} cr=${cr1.toFixed(2)}`);
            ok(`${label}：被写成 transparent 的文字自动恢复`, h.healed !== "transparent" && cr2 >= 4.4, `fill=${h.healed} cr=${cr2.toFixed(2)}`);
        };
        console.log("\n===== ④ 脏数据自愈（暗底）=====");
        await heal("暗底");
        await ev(`window.applyGridBackground("#FAF6EE")`);
        await sleep(1000);
        console.log("===== ④ 脏数据自愈（白底）=====");
        await heal("白底");

        // ── ⑤ 全量页扫描（--all）：一页不难，难的是 100 页都不难 ─────────
        if (process.argv.includes("--all")) {
            console.log("\n===== ⑤ 全量页扫描（暗底 + 白底）=====");
            const scanOne = async (proj, pg, waitA, waitB) => {
                await ev(`window.applyGridBackground("#0A0E1A")`);
                await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
                await sleep(waitA);
                const a = JSON.parse(await ev(COLLECT) || "{}");
                await ev(`window.applyGridBackground("#FAF6EE")`);
                await sleep(waitB);
                const b = JSON.parse(await ev(COLLECT) || "{}");
                const bad = (a.lowContrastCount || 0) + (a.invisibleCount || 0)
                    + (b.lowContrastCount || 0) + (b.invisibleCount || 0);
                return { bad, a, b };
            };
            let totalPages = 0, badPages = 0, flaky = 0;
            const suspects = [];
            for (const { proj } of listProjects()) {
                for (const pg of proj.Pages || []) {
                    if (!pg.JsonContent) continue;
                    totalPages += 1;
                    const r1 = await scanOne(proj, pg, 650, 450);
                    if (r1.bad) suspects.push({ proj, pg, r1 });
                }
            }
            // ★ 复检：首轮的 650ms 在某些重页上不够（cell 还没建完就取样 ⇒ 假阳性）。
            //   失败页用 3 倍等待重跑一次，仍失败才算真失败。
            for (const s of suspects) {
                const r2 = await scanOne(s.proj, s.pg, 1900, 1400);
                if (!r2.bad) { flaky += 1; console.log(`  ~ ${s.proj.ProjectName} / ${s.pg.Title}：首轮假阳性，复检通过`); continue; }
                badPages += 1;
                console.log(`  ✗ ${s.proj.ProjectName} / ${s.pg.Title}：暗 ${r2.a.lowContrastCount}+${r2.a.invisibleCount}，白 ${r2.b.lowContrastCount}+${r2.b.invisibleCount}`);
                if (r2.a.lowContrast?.length) console.log("     暗 " + JSON.stringify(r2.a.lowContrast.slice(0, 3)));
                if (r2.b.lowContrast?.length) console.log("     白 " + JSON.stringify(r2.b.lowContrast.slice(0, 3)));
                if (r2.a.invisible?.length) console.log("     暗(不可见) " + JSON.stringify(r2.a.invisible.slice(0, 3)));
                if (r2.b.invisible?.length) console.log("     白(不可见) " + JSON.stringify(r2.b.invisible.slice(0, 3)));
            }
            console.log(`  共 ${totalPages} 页，首轮可疑 ${suspects.length} 页，假阳性 ${flaky} 页`);
            ok(`全量 ${totalPages} 页：两种底色下都无看不清的文字`, badPages === 0, `${badPages} 页有问题`);
        }

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
        process.exitCode = fail ? 1 : 0;
    } finally {
        try { child.kill(); } catch { }
    }
}

main().catch((e) => { console.error(e); process.exit(2); });
