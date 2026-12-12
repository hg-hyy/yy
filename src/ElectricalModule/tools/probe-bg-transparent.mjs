#!/usr/bin/env node
// ============================================================
// probe-bg-transparent.mjs —— 「元件背景必须透明」回归探针
//
//   用户报障（2026-11-14）：
//     「元件的背景必须透明，否则黑色背景下元件背景是白色，白色背景下元件背景是黑色，
//       尤其是导线标签、灯、电机、接触器的触点圆弧、端子圆圈、图框底部」。
//
//   本探针在真实 Chromium 里回答三个问题：
//     ① 全图还有多少个**图形图元**带着"背景色族"的不透明填充（应为 0）；
//     ② 现场造 灯 / 电机 / 端子 / 接触器，逐个确认内部填充已是 none；
//     ③ 反向验证：人为把 fill 改回 #0A0E1A / #FFFFFF，transparentizeCellFills
//        必须把它改成 none（证明"新放/旧图"两条路径都被拦截）。
//
//   判据只认「图形图元」：text 的 fill 是字色，不在检查范围内（动了字就没了）。
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";
import { listProjects } from "./probe-project.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const OUT = "C:/temp/bg-transparent";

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

/** 选 cell 最多的一页（符号覆盖面最广） */
function pickPage() {
    let best = null;
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j; try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const n = (j.cells || []).length;
            if (!best || n > best.n) best = { n, proj, pg };
        }
    }
    return best;
}

async function main() {
    mkdirSync(OUT, { recursive: true });
    const picked = pickPage();
    if (!picked) { console.error("没找到任何工程页"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}  页面=${picked.pg.Title}  cells=${picked.n}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "bgtr-" + Date.now());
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
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram && window.transparentizeAllFills)")) break; }

        // ★ 暗底（默认主题）下先加载一次 —— 用户报的"暗底下是白块"就发生在这一态
        await ev(`window.loadDiagram(${JSON.stringify(picked.pg.JsonContent)})`);
        await sleep(1600);

        // ── ① 全图残留的不透明"背景填充" ─────────────────────────────
        const scanExpr = `(() => {
          try {
            const BAD = [];
            const BG = window.CANVAS_BG_FILLS || {};
            const isText = (t) => t === "text" || t === "tspan" || t === "textpath" || t === "foreignobject";
            (window.graph.getCells() || []).forEach(function (c) {
                const d = (c.getData && c.getData()) || {};
                const type = d.symbolType || c.shape || "";
                if (c.isEdge && c.isEdge()) {
                    (c.getLabels ? c.getLabels() : []).forEach(function (lb, i) {
                        const a = (lb && lb.attrs) || {};
                        const body = a.body;
                        if (!body) return;
                        const hex = window.__normThemeHex(body.fill);
                        if (hex && BG[hex]) BAD.push({ type: type || "edge", sel: "label[" + i + "].body", tagName: "rect", fill: hex });
                    });
                    return;
                }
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
                Object.keys(attrs).forEach(function (sel) {
                    const a = attrs[sel];
                    if (!a || typeof a !== "object") return;
                    const tag = tagOf[sel] || "";
                    if (!tag || isText(tag)) return;   // 未知 / 文字：与实现同口径（保守跳过）
                    const hex = window.__normThemeHex(a.fill);
                    if (hex && BG[hex]) BAD.push({ type: type, sel: sel, tagName: tag, fill: hex });
                });
            });
            const byFill = {};
            BAD.forEach(function (b) { byFill[b.fill] = (byFill[b.fill] || 0) + 1; });
            return JSON.stringify({ total: BAD.length, byFill: byFill, sample: BAD.slice(0, 12) });
          } catch (e) { return JSON.stringify({ total: -1, error: String((e && e.message) || e) }); }
        })()`;
        const scan = JSON.parse(await ev(scanExpr) || '{"total":-1,"error":"ev returned undefined"}');

        console.log("\n===== ① 全图「伪不透明填充」残留（暗底）=====");
        console.log(JSON.stringify(scan, null, 2));
        ok("暗底载入后，全图图形图元不再带背景色族填充", scan.total === 0, `残留 ${scan.total} 处`);

        // ── ② 现场造 灯 / 电机 / 端子 / 接触器 ─────────────────────────
        const made = JSON.parse(await ev(`(() => {
            const out = {};
            try {
                window.__suppressPlacementAutoConnect = true;
                const types = ["PilotLight_Red", "Motor_1P", "Terminal", "KM_Contactor_Full", "BusBar_3P"];
                types.forEach(function (t, i) {
                    if (typeof window.createComponentAt !== "function") { out.error = "no createComponentAt"; return; }
                    try {
                        const c = window.createComponentAt(t, 60 + i * 90, 40);
                        out[t] = c && c.id ? c.id : null;
                    } catch (e) { out[t] = "ERR:" + String((e && e.message) || e); }
                });
            } catch (e) { out.error = String((e && e.message) || e); }
            return JSON.stringify(out);
        })()`) || "{}");
        if (made.error) console.log(`  [造节点失败] ${made.error}`);
        await sleep(1000);

        const scan2 = JSON.parse(await ev(`(() => {
            const BG = window.CANVAS_BG_FILLS || {};
            const isText = (t) => t === "text" || t === "tspan" || t === "textpath";
            const BAD = [];
            (window.graph.getCells() || []).forEach(function (c) {
                const d = (c.getData && c.getData()) || {};
                if (c.isEdge && c.isEdge()) return;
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
                Object.keys(attrs).forEach(function (sel) {
                    const a = attrs[sel];
                    if (!a || typeof a !== "object") return;
                    const tag = tagOf[sel] || "";
                    if (!tag || isText(tag)) return;
                    const hex = window.__normThemeHex(a.fill);
                    if (hex && BG[hex]) BAD.push({ type: d.symbolType || c.shape || "", sel: sel, fill: hex });
                });
            });
            return JSON.stringify({ total: BAD.length, sample: BAD.slice(0, 10) });
        })()`) || '{"total":-1}');
        console.log("\n===== ② 新放置元件后的残留 =====");
        console.log(JSON.stringify(scan2, null, 2));
        ok("新放置的灯/电机/端子/接触器不再产生实色背景", scan2.total === 0, `残留 ${scan2.total} 处`);

        // 逐符号点名核对（用户明确点到的几类）
        const spot = (id, sels) => `(() => {
            const c = window.graph.getCellById(${JSON.stringify(id)});
            if (!c) return JSON.stringify({ missing: true });
            const attrs = c.getAttrs() || {};
            const out = {};
            ${JSON.stringify(sels)}.forEach(function (s) { out[s] = attrs[s] ? String(attrs[s].fill) : "(无此图元)"; });
            return JSON.stringify(out);
        })()`;
        const checks = [
            ["灯 lightCircle", made["PilotLight_Red"], ["lightCircle"]],
            ["电机 motorBody", made["Motor_1P"], ["motorBody"]],
            ["端子 body", made["Terminal"], ["body"]],
            ["接触器 coilBody", made["KM_Contactor_Full"], ["coilBody"]],
        ];
        for (const [name, id, sels] of checks) {
            if (!id || String(id).startsWith("ERR")) { ok(`${name} 已创建`, false, String(id)); continue; }
            const r = JSON.parse(await ev(spot(id, sels)) || "{}");
            const clear = (v) => v === "none" || v === "transparent";
            const bad = sels.filter((s) => !clear(r[s]) && r[s] !== "(无此图元)");
            ok(`${name} 填充已透明`, bad.length === 0, JSON.stringify(r));
        }

        // ── ③ 反向验证：人为写回背景色，必须被改回 none ───────────────
        const revert = JSON.parse(await ev(`(() => {
            const c = window.graph.getCellById(${JSON.stringify(made["PilotLight_Red"] || "")});
            if (!c) return JSON.stringify({ error: "no cell" });
            const before = String(c.getAttrByPath("lightCircle/fill"));
            c.setAttrByPath("lightCircle/fill", "#0A0E1A");       // 模拟旧图纸/旧快照
            c.setAttrByPath("lightCircle2/fill", "#FFFFFF");      // 不存在的 selector，应无副作用
            const mid = String(c.getAttrByPath("lightCircle/fill"));
            window.transparentizeCellFills(c);
            const after = String(c.getAttrByPath("lightCircle/fill"));
            // 文字颜色绝不能被误伤
            const labelFill = String(c.getAttrByPath("label/fill"));
            return JSON.stringify({ before: before, mid: mid, after: after, labelFill: labelFill });
        })()`) || "{}");
        console.log("\n===== ③ 反向验证（人为写回 #0A0E1A）=====");
        console.log(JSON.stringify(revert, null, 2));
        ok("旧图纸式的 #0A0E1A 填充会被归一成 transparent（不是 none，保住命中区）",
            revert.after === "transparent", JSON.stringify(revert));
        ok("文字颜色未被误伤（label 仍有字色）",
            !!revert.labelFill && revert.labelFill !== "none" && revert.labelFill !== undefined,
            String(revert.labelFill));

        // ── ④ DOM 实测：图中已渲染图形元素的 fill ─────────────────────
        const domExpr = `(() => {
          try {
            const BG = window.CANVAS_BG_FILLS || {};
            const stat = {};
            const bad = [];
            document.querySelectorAll(".x6-node rect, .x6-node circle, .x6-node path, .x6-node polygon, .x6-node ellipse").forEach(function (el) {
                const f = getComputedStyle(el).fill || "";
                if (!f || f === "none") return;
                const m = f.match(/rgba?\\((\\d+),\\s*(\\d+),\\s*(\\d+)/);
                if (!m) return;
                if (/rgba\\([^)]*,\\s*0(\\.0+)?\\)/.test(f)) return;
                const hex = "#" + [1,2,3].map(function(i){return ("0"+parseInt(m[i],10).toString(16)).slice(-2);}).join("").toUpperCase();
                const key = BG[hex] ? "★BG " + hex : hex;
                stat[key] = (stat[key] || 0) + 1;
                if (BG[hex]) {
                    const node = el.closest(".x6-node");
                    const cell = node ? window.graph.findViewByCell ? null : null : null;
                    bad.push({
                        hex: hex,
                        tagName: el.tagName,
                        cls: String(el.getAttribute("class") || ""),
                        port: String(el.getAttribute("port") || ""),
                        selector: String(el.getAttribute("data-selector") || ""),
                        parentCls: el.parentNode ? String(el.parentNode.getAttribute("class") || "") : "",
                        nodeCls: node ? String(node.getAttribute("class") || "") : "",
                        outer: el.outerHTML.slice(0, 240),
                    });
                }
            });
            return JSON.stringify({ stat: stat, bad: bad.slice(0, 10) });
          } catch (e) { return JSON.stringify({ stat: {}, bad: [], error: String((e && e.message) || e) }); }
        })()`;
        const domRes = JSON.parse(await ev(domExpr) || '{"stat":{}}');
        const domFill = domRes.stat || {};
        console.log("\n===== ④ DOM 实测 fill 分布（★BG = 背景色族残留）=====");
        console.log(JSON.stringify(domRes, null, 2));
        const bgKeys = Object.keys(domFill).filter((k) => k.indexOf("★BG") === 0);
        ok("DOM 层没有解析为背景色族的实色填充", bgKeys.length === 0, bgKeys.join(", "));

        // ── ④b 导线标签（用户点名的第一个）────────────────────────────
        //   线号标签的底色是 label.attrs.body.fill，默认常是 #FFFFFF/#0A0E1A，
        //   不透明时在白底上是一块黑、在暗底上是一块白 —— 与元件底色同一套毛病。
        const lbl = JSON.parse(await ev(`(() => {
            const nodes = (window.graph.getNodes() || []).filter(function (n) {
                return typeof n.getPorts === "function" && (n.getPorts() || []).length > 0;
            });
            const a = nodes[0], b = nodes[1];
            if (!a || !b) return JSON.stringify({ error: "带端口的节点不足（" + nodes.length + "）" });
            const pa = (a.getPorts() || [])[0], pb = (b.getPorts() || [])[0];
            const e = window.graph.addEdge({
                source: { cell: a.id, port: pa.id },
                target: { cell: b.id, port: pb.id },
                labels: [{ attrs: { body: { fill: "#0A0E1A", stroke: "#64748B", refX: 4, refY: 4 }, label: { text: "L1", fill: "#E2E8F0" } } }],
                data: { isTestProbeEdge: true }
            });
            const before = String(((e.getLabels()[0] || {}).attrs || {}).body.fill);
            window.transparentizeEdgeLabels(e);
            const after = String(((e.getLabels()[0] || {}).attrs || {}).body.fill);
            const txt = String((((e.getLabels()[0] || {}).attrs || {}).label || {}).fill);
            try { e.remove(); } catch (err) { }
            return JSON.stringify({ before: before, after: after, labelFill: txt });
        })()`) || "{}");
        console.log("\n===== ④b 导线标签底色 =====");
        console.log(JSON.stringify(lbl, null, 2));
        if (lbl.error) ok("导线标签可检验", false, lbl.error);
        else {
            ok("导线标签 body 底色被透明化", lbl.after === "transparent", JSON.stringify(lbl));
            ok("导线标签的文字色未被误伤", !!lbl.labelFill && lbl.labelFill !== "transparent", String(lbl.labelFill));
        }

        // ── ④c 白底（用户原话：「白色背景下元件背景是黑色」）────────────
        await ev(`window.applyGridBackground("#FAF6EE")`);
        await sleep(900);
        const whiteScan = JSON.parse(await ev(scanExpr) || '{"total":-1}');
        console.log("\n===== ④c 白底（#FAF6EE）下的残留 =====");
        console.log(JSON.stringify(whiteScan, null, 2));
        ok("白底下全图也没有背景色族填充", whiteScan.total === 0, `残留 ${whiteScan.total} 处`);
        // 白底 / 暗底各截一张（就是用户描述问题的两个场景）
        const shoot = async (name, zoom) => {
            try {
                if (zoom) {
                    // 居中到"电机 / 接触器 / 灯"所在区域，放大后细节才看得清
                    await ev(`(() => {
                        const T = (n) => String(((n.getData && n.getData()) || {}).symbolType || "");
                        const ns = window.graph.getNodes() || [];
                        const t = ns.find(n => /Motor/.test(T(n))) || ns.find(n => /KM_Contactor/.test(T(n))) || ns[0];
                        if (t) window.graph.centerCell(t);
                        if (window.graph.zoomTo) window.graph.zoomTo(${zoom});
                        return 0;
                    })()`);
                    await sleep(700);
                }
                await cdp.send("Page.enable", {}, sessionId);
                const shot = await cdp.send("Page.captureScreenshot", { format: "png" }, sessionId);
                writeFileSync(resolve(OUT, name + ".png"), Buffer.from(shot.data, "base64"));
                console.log(`  截图：${resolve(OUT, name + ".png")}`);
            } catch (e) { console.log("  截图失败：" + String((e && e.message) || e)); }
        };
        await shoot("light");
        await shoot("light-zoom", 2.2);
        await ev(`window.applyGridBackground("#0A0E1A")`);
        await sleep(600);
        await shoot("dark");
        await shoot("dark-zoom", 2.2);

        // ── ⑤ 透明化的代价：命中区不能被一起弄没 ─────────────────────
        //   图框标题栏 tbHitBox 是"整块底板专门用来接点击"的图元：它原来靠实色 fill 铺满，
        //   改成 fill:none 会退出 SVG 命中测试（visiblePainted），标题栏直接点不动。
        //   所以我们一律写 "transparent"。这条断言就是那个决定的守门人。
        const hit = JSON.parse(await ev(`(() => {
            const res = {};
            try {
                const frames = (window.graph.getCells() || []).filter(function (c) {
                    const d = (c.getData && c.getData()) || {};
                    return d.isFrame === true || /Frame/.test(String(d.symbolType || ""));
                });
                res.frames = frames.length;
                if (!frames.length) return JSON.stringify(res);
                const c = frames[0];
                res.fill = String(c.getAttrByPath("tbHitBox/fill") || "");
                const v = window.graph.findViewByCell(c);
                if (!v || !v.container) return JSON.stringify(res);
                const rects = Array.prototype.slice.call(v.container.querySelectorAll("rect"));
                const el = rects.filter(function (r) {
                    const x = Number(r.getAttribute("x")), y = Number(r.getAttribute("y"));
                    return Math.abs(x - 35) < 0.8 && Math.abs(y - 660) < 0.8;
                })[0];
                if (!el) return JSON.stringify(res);
                res.found = true;
                res.pe = getComputedStyle(el).pointerEvents;
                res.cssFill = getComputedStyle(el).fill;
            } catch (e) { res.error = String((e && e.message) || e); }
            return JSON.stringify(res);
        })()`) || "{}");
        console.log("\n===== ⑤ 图框标题栏命中区 =====");
        console.log(JSON.stringify(hit, null, 2));
        if (hit.found) {
            ok("图框标题栏 tbHitBox 已透明", hit.fill === "transparent" && /rgba\(0,\s*0,\s*0,\s*0\)/.test(String(hit.cssFill || "")), JSON.stringify(hit));
            ok("透明化没有把命中区弄失效（pointer-events 仍可用）",
                String(hit.pe).toLowerCase() !== "none", String(hit.pe));
        } else {
            ok("本页有图框可供命中区检验", false, "未找到 tbHitBox rect（页面可能没有图框）");
        }

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
        process.exitCode = fail ? 1 : 0;
    } finally {
        try { child.kill(); } catch { }
    }
}

main().catch((e) => { console.error(e); process.exit(2); });
