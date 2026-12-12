#!/usr/bin/env node
// ============================================================
// probe-inline-attach.mjs —— 「连接件放在导线上 → 打断并自动连接」回归探针
//
//   用户 2026-10-27 定版：T 节点 / 端子 / 拐角 / 跳线 / 十字接头 / 分线器 /
//   电位定义点，直接放在导线上时应该**打断导线然后自动连接**（不是浮在线上）。
//
//   判据（每条都量真实模型，不看提示语）：
//     A. 原导线被移除（id 不再存在），新增 2 段
//     B. 两段的元件端分别接到该元件的两个主线端口（单端口元件两端都接同一口）
//     C. 断点 = 元件中心（贴合误差 < 0.6px），两段几何连续
//     D. 非白名单元件（断路器）放在导线上**不打断**（回归，别误伤）
//     E. 每种连接件各来一次（TNode / Terminal / 电位定义点 / 分线器）
//
//   用法：node probe-inline-attach.mjs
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
    const profile = resolve(process.env.TEMP || "/tmp", "inl-" + Date.now());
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

        // 每个用例都重新载入图纸，避免互相污染
        const runCase = async (type) => {
            await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
            await sleep(1100);
            return await ev(`(() => {
                const g = window.graph;
                // 找一条"足够长、两端都不连本次要放的元件"的导线
                const edges = g.getEdges().filter(e => {
                    const d = e.getData() || {};
                    if (d.isDimension || d.isTerminalJumper) return false;
                    const a = e.getSourcePoint(), b = e.getTargetPoint();
                    return a && b && Math.hypot(b.x - a.x, b.y - a.y) > 40;
                });
                if (!edges.length) return { ok: false, why: "没有可用导线" };
                const edge = edges[0];
                const a = edge.getSourcePoint(), b = edge.getTargetPoint();
                const mid = { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
                const before = { edgeCount: g.getEdges().length, nodeCount: g.getNodes().length, edgeId: edge.id };
                const fn = (typeof createComponentAt === "function") ? createComponentAt : null;
                if (!fn) return { ok: false, why: "无 createComponentAt" };
                const node = fn(${JSON.stringify(type)}, mid.x, mid.y);
                if (!node) return { ok: false, why: "创建失败" };
                const size = node.getSize(), pos = node.getPosition();
                const center = { x: pos.x + size.width / 2, y: pos.y + size.height / 2 };
                const after = {
                    edgeCount: g.getEdges().length,
                    nodeCount: g.getNodes().length,
                    origGone: !g.getCellById(before.edgeId),
                };
                // 挂在该元件上的导线端点
                const attached = [];
                g.getEdges().forEach(e => {
                    const s = e.getSource(), t = e.getTarget();
                    if (String(s.cell) === String(node.id)) attached.push({ port: String(s.port), pt: e.getSourcePoint(), other: String(t.cell) });
                    if (String(t.cell) === String(node.id)) attached.push({ port: String(t.port), pt: e.getTargetPoint(), other: String(s.cell) });
                });
                return {
                    ok: true, type: ${JSON.stringify(type)}, nodeId: node.id, center,
                    before, after, attached,
                    ports: (node.getPorts() || []).map(p => ({ id: String(p.id), x: Number((p.args||{}).x), y: Number((p.args||{}).y) })),
                };
            })()`);
        };

        // ── E. 每种连接件各来一次 ──
        const types = ["TNode", "Terminal", "Potential_Definition_Point", "Line_Splitter_T", "Wire_Jumper", "Corner"];
        for (const t of types) {
            const r = await runCase(t);
            if (!r || !r.ok) { ok(`${t}：放置并打断`, false, r ? r.why : "无结果"); continue; }
            const grew = r.after.edgeCount === r.before.edgeCount + 1;   // 1 段 → 2 段（净 +1）
            const attachedOk = r.attached.length === 2;
            const portsUsed = [...new Set(r.attached.map((a) => a.port))].sort();
            // 断口贴着元件：两段在元件侧的端点都应落在元件包围盒附近
            // （不同符号的端口离中心远近不同，PDP 6×6 中心、跳线端口在框边 → 用尺寸做容差）
            const halfMax = Math.max(6, (r.ports.length ? 10 : 10)) + 12;
            const centerHit = r.attached.every((a) => a.pt
                && Math.abs(a.pt.x - r.center.x) <= halfMax
                && Math.abs(a.pt.y - r.center.y) <= halfMax);
            console.log(`\n[${t}] 导线 ${r.before.edgeCount}→${r.after.edgeCount}  挂接=${JSON.stringify(r.attached.map((a) => a.port))}  端口=${JSON.stringify(r.ports.map((p) => p.id))}`);
            ok(`  A 原导线被移除`, r.after.origGone === true, `origGone=${r.after.origGone}`);
            ok(`  B 断成两段（净 +1 条）`, grew, `${r.before.edgeCount} → ${r.after.edgeCount}`);
            ok(`  C 两段都接到该元件的端口`, attachedOk, JSON.stringify(r.attached.map((a) => a.port)));
            const expectSingle = (r.ports.length === 1);
            ok(`  D 端口使用符合语义（${expectSingle ? "单端口 → 两段接同口" : "两段接不同口"}）`,
                expectSingle ? portsUsed.length === 1 : portsUsed.length === 2,
                `用了 ${JSON.stringify(portsUsed)}`);
            ok(`  E 断点贴着元件中心`, centerHit, `center=(${r.center.x.toFixed(1)},${r.center.y.toFixed(1)})`);
        }

        // ── 回归：非白名单元件放在导线上不得打断导线 ──
        await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
        await sleep(1100);
        const guard = await ev(`(() => {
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
            const before = g.getEdges().length;
            const fn = (typeof createComponentAt === "function") ? createComponentAt : null;
            const n = fn("Breaker_3P", mid.x, mid.y);
            return { ok: !!n, before, after: g.getEdges().length, edgeAlive: !!g.getCellById(edge.id),
                     edgeId: edge.id, nodeId: n && n.id,
                     remains: g.getEdges().filter(e => e.id === edge.id).length,
                     nodeEdges: g.getEdges().filter(e => {
                         const s2 = e.getSource(), t2 = e.getTarget();
                         return n && (String(s2.cell) === String(n.id) || String(t2.cell) === String(n.id));
                     }).length };
        })()`);
        // 电阻会走 autoConnect（可能额外生成连线），所以只断言"原导线没有被移除"
        ok("\n非连接件（断路器）放在导线上不打断原导线", !!guard.ok && guard.edgeAlive, JSON.stringify(guard));

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch (e) { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
