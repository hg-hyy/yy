#!/usr/bin/env node
// ============================================================
// probe-pdp-symbol.mjs —— 电位定义点（EPLAN 6×6 微型斜划）回归探针
//
//   用户 2026-10-27 定版：PDP 换成 EPLAN 原厂 6×6 —— 45° 斜划、无圆圈、
//   单点 (3,3) 直接吸附在导线与点阵交点上（"直接放置在导线上即可"）。
//
//   覆盖：
//     A. 历史图纸原地迁移：size 6×6 / markup 有 slashLine 无 ring / 端口 id "in"
//     B. 迁移不动几何：吸附点世界坐标不变（导线那一头原地不动，不能断）
//     C. 导线仍挂在 PDP 上（port = "in"，不是旧 "1"）
//     D. 电位文字保留（L1/L2/L3 不能因为换符号丢字）
//     E. 贴在导线上也算赋值：把 PDP 挪到导线中点 → applyPotentialColors 后该导线有电位
//     F. 新建 PDP：6×6、label = 电位名、中心落在网格交点、命中框放大
//
//   用法：node probe-pdp-symbol.mjs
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
    const page = pages.find((p) => /"symbolType":"Potential_Definition_Point"/.test(p.JsonContent || ""));
    if (!page) { console.error("工程里没有电位定义点"); process.exit(2); }
    console.log(`工程=${proj.ProjectName}  页=${page.Title}`);

    // 旧图纸里的"真值"：吸附点 = position + portBase/端口 args
    const j0 = JSON.parse(page.JsonContent);
    const oldPdps = (j0.cells || []).filter((c) => (c.data || {}).symbolType === "Potential_Definition_Point");
    const oldAnchor = {};
    oldPdps.forEach((c) => {
        const args = ((c.ports || {}).items || [])[0]?.args || {};
        const pb = (c.data || {}).portBase || {};
        const pbV = Object.values(pb)[0] || {};
        oldAnchor[c.id] = {
            x: (c.position?.x || 0) + (args.x !== undefined ? args.x : (pbV.x || 0)),
            y: (c.position?.y || 0) + (args.y !== undefined ? args.y : (pbV.y || 0)),
            label: (c.data || {}).label || "",
        };
    });
    console.log(`旧 PDP ${oldPdps.length} 个（吸附点基准：${Object.values(oldAnchor).map((a) => `${a.label}@${a.x},${a.y}`).join(" / ")}）`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "pdp-" + Date.now());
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

        await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
        await sleep(1600);

        // ── A. 迁移结果：6×6 / slashLine / 无 ring / 端口 in ──
        const info = await ev(`(() => {
            const out = [];
            window.graph.getNodes().forEach(n => {
                const d = n.getData() || {};
                if (String(d.symbolType || "") !== "Potential_Definition_Point") return;
                const markup = (n.getMarkup && n.getMarkup()) || [];
                const kids = (((markup[0] || {}).children) || []).map(m => m && m.selector);
                const size = n.getSize();
                const ports = n.getPorts() || [];
                const attrs = n.getAttrs() || {};
                out.push({
                    id: n.id, label: String(d.label || ""),
                    w: Math.round(size.width), h: Math.round(size.height),
                    kids, portIds: ports.map(p => String(p.id)),
                    portArgs: ports.map(p => ({ x: p.args && p.args.x, y: p.args && p.args.y })),
                    pos: n.getPosition(),
                    potText: attrs.potName ? String(attrs.potName.text || "") : null,
                    specText: attrs.voltageSpec ? String(attrs.voltageSpec.text || "") : null,
                    slashStroke: attrs.slashLine ? String(attrs.slashLine.stroke || "") : null,
                });
            });
            return out;
        })()`);
        const migLog = await ev("window.__pdpMigrateLog || []");
        if (migLog && migLog.length) console.log("  迁移日志: " + JSON.stringify(migLog.slice(0,6)));
        console.log(`迁移后 PDP ${info.length} 个`);
        ok("A1 全部迁移成 6×6", info.length > 0 && info.every((p) => p.w === 6 && p.h === 6),
            info.map((p) => `${p.label}:${p.w}x${p.h}`).join(" "));
        ok("A2 markup 有 slashLine 且无 ring（无圆圈）",
            info.every((p) => p.kids.indexOf("slashLine") >= 0 && p.kids.indexOf("ring") < 0),
            JSON.stringify(info[0] && info[0].kids));
        ok("A3 端口 id 统一为 in", info.every((p) => p.portIds.length === 1 && p.portIds[0] === "in"),
            JSON.stringify(info.map((p) => p.portIds)));

        // ── B. 吸附点世界坐标不变（导线那一头不能动） ──
        const driftBad = [];
        info.forEach((p) => {
            const before = oldAnchor[p.id];
            if (!before) return;
            const ax = p.pos.x + (p.portArgs[0] ? Number(p.portArgs[0].x) : 0);
            const ay = p.pos.y + (p.portArgs[0] ? Number(p.portArgs[0].y) : 0);
            const dx = Math.abs(ax - before.x), dy = Math.abs(ay - before.y);
            if (dx > 0.51 || dy > 0.51) driftBad.push({ label: p.label, dx: +dx.toFixed(2), dy: +dy.toFixed(2) });
        });
        ok("B 迁移后吸附点世界坐标不变（导线不会移位/断开）", driftBad.length === 0,
            driftBad.length ? JSON.stringify(driftBad) : "全部 0 偏移");

        // ── C. 导线仍挂在 PDP 上（port = in） ──
        const conns = await ev(`(() => {
            const ids = new Set(window.graph.getNodes().filter(n => String((n.getData()||{}).symbolType||"") === "Potential_Definition_Point").map(n => n.id));
            const out = [];
            window.graph.getEdges().forEach(e => {
                const s = e.getSource(), t = e.getTarget();
                if (ids.has(String(s.cell))) out.push({ pdp: s.cell, port: String(s.port) });
                if (ids.has(String(t.cell))) out.push({ pdp: t.cell, port: String(t.port) });
            });
            return out;
        })()`);
        ok("C 挂接导线的端口引用已迁移到 in", conns.length > 0 && conns.every((c) => c.port === "in"),
            `${conns.length} 条：${JSON.stringify(conns.map((c) => c.port))}`);

        // ── D. 电位文字保留 ──
        const textBad = info.filter((p) => !String(p.potText || "").trim());
        ok("D 电位名文字保留（不因换符号丢字）", textBad.length === 0,
            info.map((p) => `${p.label}→${p.potText}`).join(" "));

        // ── E. 贴在导线上也算赋值（几何播种） ──
        const stick = await ev(`(() => {
            // 找一条"两端都不连 PDP"的普通导线，把某个 PDP 挪到它中点
            const pdp = window.graph.getNodes().find(n => String((n.getData()||{}).symbolType||"") === "Potential_Definition_Point");
            if (!pdp) return { ok: false, why: "无 PDP" };
            const pdpIds = new Set(window.graph.getNodes().filter(n => String((n.getData()||{}).symbolType||"") === "Potential_Definition_Point").map(n => n.id));
            const edge = window.graph.getEdges().find(e => {
                const s = e.getSource(), t = e.getTarget();
                if (pdpIds.has(String(s.cell)) || pdpIds.has(String(t.cell))) return false;
                const a = e.getSourcePoint(), b = e.getTargetPoint();
                return a && b && Math.hypot(b.x - a.x, b.y - a.y) > 40;
            });
            if (!edge) return { ok: false, why: "没有可用的普通导线" };
            const a = edge.getSourcePoint(), b = edge.getTargetPoint();
            const mid = { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
            const size = pdp.getSize();
            const ports = pdp.getPorts() || [];
            const pa = (ports[0] && ports[0].args) || { x: size.width / 2, y: size.height / 2 };
            pdp.position(mid.x - Number(pa.x), mid.y - Number(pa.y));
            const before = String((edge.getData() || {}).potential || "");
            window.applyPotentialColors();
            const after = String((edge.getData() || {}).potential || "");
            const pdpPot = String((pdp.getData() || {}).potentialName || (pdp.getData() || {}).label || "");
            return { ok: true, edgeId: edge.id, before, after, pdpPot,
                     stickDist: Math.hypot(pdp.getPosition().x + Number(pa.x) - mid.x, pdp.getPosition().y + Number(pa.y) - mid.y) };
        })()`);
        if (stick && stick.ok) {
            ok("E 贴在导线中间也算赋值（几何播种生效）",
                stick.after !== "" && stick.after.toUpperCase() === String(stick.pdpPot).toUpperCase(),
                `PDP=${stick.pdpPot} 该导线电位 ${stick.before || "(空)"} → ${stick.after || "(空)"}，贴合误差=${stick.stickDist}`);
        } else {
            ok("E 贴在导线中间也算赋值（几何播种生效）", false, stick ? stick.why : "无结果");
        }

        // ── F. 新建 PDP：尺寸/文字/网格/命中框 ──
        const created = await ev(`(() => {
            const fn = (typeof createComponentAt === "function") ? createComponentAt : null;
            if (!fn) return { ok: false, why: "无 createComponentAt" };
            const n = fn("Potential_Definition_Point", 300, 300);
            if (!n) return { ok: false, why: "创建失败" };
            const size = n.getSize();
            const ports = n.getPorts() || [];
            const pa = (ports[0] && ports[0].args) || {};
            const pos = n.getPosition();
            const d = n.getData() || {};
            const attrs = n.getAttrs() || {};
            const markup = (n.getMarkup && n.getMarkup()) || [];
            const kids = (((markup[0] || {}).children) || []).map(m => m && m.selector);
            return {
                ok: true, id: n.id, w: size.width, h: size.height,
                cx: pos.x + Number(pa.x || 0), cy: pos.y + Number(pa.y || 0),
                portId: ports.length ? String(ports[0].id) : null,
                label: String(d.label || ""), potName: String(d.potentialName || ""),
                potText: attrs.potName ? String(attrs.potName.text || "") : null,
                hasSlash: kids.indexOf("slashLine") >= 0,
                hit: attrs.hitBox ? { w: attrs.hitBox.width, h: attrs.hitBox.height } : null,
            };
        })()`);
        if (created && created.ok) {
            ok("F1 新建 PDP 是 6×6 且斜划 markup", created.w === 6 && created.h === 6 && created.hasSlash,
                `${created.w}x${created.h} slash=${created.hasSlash}`);
            ok("F2 label = 电位名（不是 -POT1 位号）",
                /^\+\d|^L\d|^N$|^PE$/i.test(created.label) && created.label === created.potName,
                `label="${created.label}" potentialName="${created.potName}"`);
            ok("F3 中心吸附在网格交点（10 的倍数）",
                created.cx % 10 === 0 && created.cy % 10 === 0, `中心=(${created.cx},${created.cy})`);
            ok("F4 命中框放大到 14×14（6×6 太难点）",
                !!created.hit && created.hit.w === 14 && created.hit.h === 14, JSON.stringify(created.hit));
        } else {
            ok("F 新建 PDP", false, created ? created.why : "无结果");
        }

        // ── G. 新符号「电位连接点」（旧几何保留形态，只允许导线端点接线，紫色） ──
        await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
        await sleep(1100);
        const conn = await ev(`(() => {
            const fn = (typeof createComponentAt === "function") ? createComponentAt : null;
            if (!fn) return { ok: false, why: "无 createComponentAt" };
            const g = window.graph;
            const edge = g.getEdges().find(e => {
                const d = e.getData() || {};
                if (d.isDimension || d.isTerminalJumper) return false;
                const a = e.getSourcePoint(), b = e.getTargetPoint();
                return a && b && Math.hypot(b.x - a.x, b.y - a.y) > 40;
            });
            if (!edge) return { ok: false, why: "没有可用导线" };
            const a = edge.getSourcePoint(), b = edge.getTargetPoint();
            const mid = { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
            const beforeEdges = g.getEdges().length;
            const n = fn("Potential_Connection_Point", mid.x, mid.y);
            if (!n) return { ok: false, why: "创建失败" };
            const size = n.getSize();
            const ports = n.getPorts() || [];
            const attrs = n.getAttrs() || {};
            const markup = (n.getMarkup && n.getMarkup()) || [];
            const kids = (((markup[0] || {}).children) || []).map(m => m && m.selector);
            const d = n.getData() || {};
            return {
                ok: true, id: n.id, w: size.width, h: size.height,
                portId: ports.length ? String(ports[0].id) : null,
                portArgs: ports.length ? { x: Number(ports[0].args.x), y: Number(ports[0].args.y) } : null,
                kids, ringStroke: attrs.ring ? String(attrs.ring.stroke || "") : null,
                label: String(d.label || ""), potentialName: String(d.potentialName || ""),
                beforeEdges, afterEdges: g.getEdges().length,
                origEdgeAlive: !!g.getCellById(edge.id), edgeId: edge.id,
            };
        })()`);
        if (conn && conn.ok) {
            ok("G1 电位连接点 = 旧几何（20×20 引线+空心圆）", conn.w === 20 && conn.h === 20
                && conn.kids.indexOf("ring") >= 0 && conn.kids.indexOf("stem") >= 0,
                `${conn.w}x${conn.h} kids=${JSON.stringify(conn.kids)}`);
            ok("G2 端口在圆心 (10,15) 且 id=1", conn.portId === "1"
                && conn.portArgs && conn.portArgs.x === 10 && conn.portArgs.y === 15,
                `port=${conn.portId} args=${JSON.stringify(conn.portArgs)}`);
            ok("G3 颜色为紫色（不再是黑色）", /#A855F7/i.test(String(conn.ringStroke || "")), String(conn.ringStroke));
            ok("G4 放在导线上**不打断**导线（只允许端点接线）",
                conn.origEdgeAlive === true, `原线存活=${conn.origEdgeAlive}，导线数 ${conn.beforeEdges} → ${conn.afterEdges}`);
            ok("G5 label = 电位名（与定义点同规则）", !!conn.label && conn.label === conn.potentialName,
                `label="${conn.label}"`);

            // G6 端点接线后能当电位源（播种生效）
            const seed = await ev(`(() => {
                const g = window.graph;
                const conn = g.getCellById(${JSON.stringify(conn.id)});
                if (!conn) return { ok: false, why: "连接点没了" };
                // 现场新建一个端子当接线对端（本页可能没现成的）
                const fn = (typeof createComponentAt === "function") ? createComponentAt : null;
                if (!fn) return { ok: false, why: "无 createComponentAt" };
                const other = fn("Terminal", 520, 520);
                if (!other) return { ok: false, why: "端子创建失败" };
                const op = (other.getPorts() || [])[0];
                if (!op) return { ok: false, why: "端子无端口" };
                const d0 = conn.getData() || {};
                window.mergeCellData(conn, { potentialName: "L2", label: "L2" });
                const e = g.addEdge({ source: { cell: other.id, port: String(op.id) }, target: { cell: conn.id, port: "1" } });
                window.applyPotentialColors();
                const after = String((e.getData() || {}).potential || "");
                return { ok: true, edgePotential: after };
            })()`);
            ok("G6 端点接线后视为电位源（导线拿到 L2）",
                !!seed && seed.ok && String(seed.edgePotential).toUpperCase() === "L2",
                seed && seed.ok ? `导线电位=${seed.edgePotential}` : (seed ? seed.why : "无结果"));
        } else {
            ok("G 电位连接点", false, conn ? conn.why : "无结果");
        }

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch (e) { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
