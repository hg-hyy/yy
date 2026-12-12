#!/usr/bin/env node
// ============================================================
// probe-textnote-center.mjs —— 说明文本（TextNote）居中回归探针
//
//   用户 2026-10-27 报障：「文本还是不居中」。
//   ★ 实测根因（已修）：X6 的 `<text>` **不认** `refX: "50%"` 这类百分比，
//     旧实现把文字排到 cell 原点 (0,0) ⇒ 水平偏 -70px、垂直偏 -25px（正好半个框）。
//     正解 = 给**数值 x/y**（140×50 的中心是 70/25），并在尺寸变化时重算。
//
//   本探针只认"量出来的几何"，不看属性值：
//     A. 加载图纸后，每个 TextNote 的 text bbox 中心 ≈ 文本框 body 中心（容差 1px）
//     B. 拖大文本框（140×50 → 220×80）后仍然居中（node:change:size 钩子）
//     C. 新建文本（SYMBOL_DEFS 默认 attrs）落图即居中
//     D. 文本定位必须是数值 x/y（百分比 refX 是历史坑，别再回来）
//
//   用法：node probe-textnote-center.mjs
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";
import { resolveProj } from "./probe-project.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");
const ELECPROJ = resolveProj();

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
const ok = (name, cond, extra) => {
    console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
    cond ? pass++ : fail++;
};

async function main() {
    const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
    const pages = proj.Pages || [];
    const page = pages.find((p) => /"symbolType":"TextNote"/.test(p.JsonContent || "")) || pages[0];
    console.log(`工程=${proj.ProjectName}  页=${page.Title}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "txt-" + Date.now());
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

        // 量"文字块中心 vs 文本框中心"（局部坐标，容差 1px）
        const measure = (cellId) => `(function(){
            const c = window.graph.getCellById(${JSON.stringify(cellId)});
            if (!c) return null;
            const v = window.graph.findViewByCell(c);
            if (!v || !v.container) return null;
            const size = c.getSize();
            const t = v.container.querySelector("text");
            const body = v.container.querySelector("rect");
            const tb = t ? t.getBBox() : null;
            const bb = body ? body.getBBox() : null;
            const at = c.getAttrs() || {};
            const lb = at.label || {};
            return {
                size: { w: Math.round(size.width), h: Math.round(size.height) },
                text: tb ? { x: +tb.x.toFixed(2), y: +tb.y.toFixed(2), w: +tb.width.toFixed(2), h: +tb.height.toFixed(2) } : null,
                body: bb ? { x: +bb.x.toFixed(2), y: +bb.y.toFixed(2), w: +bb.width.toFixed(2), h: +bb.height.toFixed(2) } : null,
                attr: { x: lb.x, y: lb.y, refX: lb.refX, refY: lb.refY, textAnchor: lb.textAnchor, textVerticalAnchor: lb.textVerticalAnchor },
                dx: (tb && bb) ? +((tb.x + tb.width / 2) - (bb.x + bb.width / 2)).toFixed(2) : null,
                dy: (tb && bb) ? +((tb.y + tb.height / 2) - (bb.y + bb.height / 2)).toFixed(2) : null,
            };
        })()`;

        await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
        await sleep(1500);

        const notes = await ev(`window.graph.getNodes()
            .filter(n => String((n.getData()||{}).symbolType||"") === "TextNote")
            .map(n => ({ id: n.id, text: String((n.getData()||{}).label || "").slice(0, 16),
                         w: Math.round(n.getSize().width), h: Math.round(n.getSize().height) }))`);
        console.log(`TextNote ${notes.length} 个：${(notes || []).map((n) => `${n.w}x${n.h}`).join(", ")}`);
        if (!notes.length) {
            ok("找到 TextNote", false, "0 个");
            console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
            return;
        }

        // ── A. 加载后全部居中（历史图纸由 loadDiagram 后处理纠正） ──
        const rowsA = [];
        for (const n of notes) {
            const m = await ev(measure(n.id));
            if (m) rowsA.push({ id: n.id, text: n.text, ...m });
        }
        rowsA.forEach((r) => {
            if (Math.abs(r.dx) >= 1 || Math.abs(r.dy) >= 1) {
                console.log(`  ✗ ${r.text || r.id} size=${r.size.w}x${r.size.h} dx=${r.dx} dy=${r.dy} attr=${JSON.stringify(r.attr)}`);
            }
        });
        ok("A. 加载图纸后每个 TextNote 都像素级居中（|dx|,|dy| < 1px）",
            rowsA.every((r) => Math.abs(r.dx) < 1 && Math.abs(r.dy) < 1),
            rowsA.map((r) => `${r.text || r.id}:${r.dx}/${r.dy}`).join("  "));

        // ── B. 拖大文本框后仍然居中（数值 x/y 必须由 node:change:size 重算） ──
        const bigId = notes[notes.length - 1].id;
        const beforeB = await ev(measure(bigId));
        await ev(`(() => { const c = window.graph.getCellById(${JSON.stringify(bigId)});
            c.resize(220, 80); return true; })()`);
        await sleep(260);
        const afterB = await ev(measure(bigId));
        ok("B. 改尺寸（220×80）后仍然居中",
            afterB && Math.abs(afterB.dx) < 1 && Math.abs(afterB.dy) < 1,
            `${beforeB.size.w}x${beforeB.size.h} → ${afterB.size.w}x${afterB.size.h}，dx=${afterB.dx} dy=${afterB.dy}`);

        // ── C. 新建文本（SYMBOL_DEFS 默认 attrs）落图即居中 ──
        const newId = await ev(`(() => {
            const fn = (typeof createComponentAt === "function") ? createComponentAt
                     : (window.createComponentAt || null);
            if (typeof fn !== "function") return null;
            const n = fn("TextNote", 900, 900);
            return n ? n.id : null;
        })()`);
        if (newId) {
            await sleep(260);
            const m = await ev(measure(newId));
            ok("C. 新建文本落图即居中（默认 attrs 就是 w/2, h/2）",
                m && Math.abs(m.dx) < 1 && Math.abs(m.dy) < 1,
                m ? `size=${m.size.w}x${m.size.h} dx=${m.dx} dy=${m.dy} attr=${JSON.stringify(m.attr)}` : "无测量");
        } else {
            console.log("  （无 createComponentAt 入口，跳过新建文本测量）");
        }

        // ── D. 所有文本节点的 x/y 必须是数值（百分比 refX 是历史坑，别再回来） ──
        const pctBad = rowsA.filter((r) => typeof r.attr.x !== "number" || typeof r.attr.y !== "number"
            || String(r.attr.refX) === "50%" || String(r.attr.refY) === "50%");
        ok("D. 文本定位用数值 x/y（不再依赖 refX/refY 百分比）", pctBad.length === 0,
            pctBad.length ? JSON.stringify(pctBad.slice(0, 2).map((r) => r.attr)) : "全部为数值");

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch (e) { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
