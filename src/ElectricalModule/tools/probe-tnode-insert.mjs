#!/usr/bin/env node
// ============================================================
// probe-tnode-insert.mjs —— 双击导线插 T 节点「产生两个大箭头」复现台
//
//   用户报障（2026-10-25 截图）：双击导线插入 T 节点，结果是两个大红色箭头
//   （形似 InterruptionPoint 的实心三角 arrow markup，bottom 向几何 20×40）。
//
//   本探针用**真实 CDP 双击**（不是直接调函数）复现：
//     ① 载入用户现场工程（默认 bin 里的 PLC控制电机启保停.elecproj）
//     ② 选一条最长导线，取 40% 处的点
//     ③ 真双击两次（第二次专门测"双击连发"）
//     ④ 每轮 dump 新增节点：symbolType / 尺寸 / 位置 / direction / markup 选择器
//     ⑤ 断言：每次双击只应新增 **1 个 TNode**，且不得出现 InterruptionPoint
//
//   用法：node probe-tnode-insert.mjs
//        PROJ_PATH=...  指定工程；PAGE_TITLE=... 指定页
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
// ★ 2026-10-26：工程目录会被改名 ⇒ 统一用 probe-project.mjs 按内容解析
const ELECPROJ = resolveProj();

const CANDIDATES = [
    process.env.CHROME_PATH,
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
].filter(Boolean);
const findBrowser = () => {
    const cli = process.argv.indexOf("--browser");
    if (cli >= 0 && process.argv[cli + 1]) return process.argv[cli + 1];
    const hit = CANDIDATES.find((p) => existsSync(p));
    if (!hit) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    return hit;
};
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

async function main() {
    if (!existsSync(ELECPROJ)) { console.error("工程不存在: " + ELECPROJ); process.exit(2); }
    const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
    const wantTitle = process.env.PAGE_TITLE;
    const page = (proj.Pages || []).find((p) => !wantTitle || String(p.Title).includes(wantTitle)) || proj.Pages[0];
    console.log(`工程=${proj.ProjectName}  页=${page.Title}`);

    const browser = findBrowser();
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "tnode-" + Date.now());
    const child = spawn(browser, [
        "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
        "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
        "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
    ], { stdio: "ignore" });

    let exitCode = 0;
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
            if (r?.exceptionDetails) console.error("  [页面异常]", (r.exceptionDetails.exception?.description || "").slice(0, 240));
            return r?.result?.value;
        };
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }

        await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
        await sleep(1400);

        // 取一条最长导线 + 40% 处点（VERTICAL=1 时只挑竖直导线 —— 用户截图就是竖直导线）
        const pick = await ev(`(() => {
            const g = window.graph;
            const wantVertical = ${process.env.VERTICAL === "1" ? "true" : "false"};
            const edges = g.getEdges().filter(e => !((e.getData()||{}).isDimension));
            if (!edges.length) return { error: "页内没有导线" };
            let best = null, bestLen = -1;
            for (const e of edges) {
                const sp = e.getSourcePoint(), tp = e.getTargetPoint();
                if (!sp || !tp) continue;
                const len = Math.hypot(tp.x - sp.x, tp.y - sp.y);
                const vertical = Math.abs(tp.y - sp.y) > Math.abs(tp.x - sp.x);
                if (wantVertical && !vertical) continue;
                if (len > bestLen) { bestLen = len; best = e; }
            }
            if (!best) return { error: wantVertical ? "页内没有竖直导线" : "页内没有导线" };
            const sp = best.getSourcePoint(), tp = best.getTargetPoint();
            const local = { x: sp.x + (tp.x - sp.x) * 0.4, y: sp.y + (tp.y - sp.y) * 0.4 };
            const screen = g.localToClient ? g.localToClient(local.x, local.y) : g.localToGraph ? null : null;
            return {
                edgeId: best.id, len: Math.round(bestLen),
                wireNumber: (best.getData()||{}).wireNumber || "",
                local, screen, sheetKind: window.CURRENT_SHEET_KIND,
            };
        })()`);
        if (pick.error) { console.error(pick.error); process.exit(2); }
        console.log(`选中导线 ${pick.edgeId}（线号 ${pick.wireNumber || "-"}，长 ${pick.len}），取点 local=(${Math.round(pick.local.x)},${Math.round(pick.local.y)}) sheetKind=${pick.sheetKind}`);

        const dump = async () => ev(`(() => {
            const g = window.graph;
            const nodes = g.getNodes();
            const byType = {};
            nodes.forEach(n => { const t = ((n.getData()||{}).symbolType) || n.shape; byType[t] = (byType[t]||0)+1; });
            return { total: nodes.length, edges: g.getEdges().length, byType };
        })()`);

        const before = await dump();
        console.log(`双击前：节点 ${before.total} / 导线 ${before.edges}`);

        // ★ TOOL=1：复现用户现场"左侧工具栏处于待放置态（中断点）"再双击导线
        //   期望：双击优先 —— 仍然只落 1 个 TNode，且不得残留 InterruptionPoint
        if (process.env.TOOL === "1") {
            const armed = await ev("window.setPendingComponent ? window.setPendingComponent('InterruptionPoint') : 'no-api'");
            console.log(`  已装备中断点工具: ${JSON.stringify(armed)}  pending=${await ev("window._pendingComponentType || null")}`);
        }

        // 真实双击：两次 press/release，第二次 clickCount=2 → Chrome 生成 dblclick
        const sx = Math.round(pick.screen ? pick.screen.x : pick.local.x);
        const sy = Math.round(pick.screen ? pick.screen.y : pick.local.y);
        const dblclick = async (x, y) => {
            await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", clickCount: 1 }, sessionId);
            await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", clickCount: 1 }, sessionId);
            await sleep(60);
            await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", clickCount: 2 }, sessionId);
            await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", clickCount: 2 }, sessionId);
        };

        await dblclick(sx, sy);
        await sleep(700);
        const after1 = await dump();
        const newTypes1 = {};
        for (const [k, v] of Object.entries(after1.byType)) {
            const d = v - (before.byType[k] || 0);
            if (d) newTypes1[k] = d;
        }
        console.log(`第 1 次双击后：节点 ${after1.total}（+${after1.total - before.total}）/ 导线 ${after1.edges}（${after1.edges - before.edges >= 0 ? "+" : ""}${after1.edges - before.edges}）  新增类型=${JSON.stringify(newTypes1)}`);

        // 第二次（测双击连发）
        await dblclick(sx, sy);
        await sleep(700);
        const after2 = await dump();
        const newTypes2 = {};
        for (const [k, v] of Object.entries(after2.byType)) {
            const d = v - (after1.byType[k] || 0);
            if (d) newTypes2[k] = d;
        }
        console.log(`第 2 次双击后：节点 ${after2.total}（+${after2.total - after1.total}）/ 导线 ${after2.edges}  新增类型=${JSON.stringify(newTypes2)}`);

        // 新增图的细节（TNode / InterruptionPoint 全都列出来）
        const detail = await ev(`(() => {
            const g = window.graph;
            return g.getNodes()
                .filter(n => ["TNode","InterruptionPoint","junction-dot"].includes(((n.getData()||{}).symbolType) || n.shape))
                .map(n => {
                    const d = n.getData() || {};
                    const sz = n.getSize ? n.getSize() : {};
                    const pos = n.getPosition ? n.getPosition() : {};
                    const attrOf = (sel) => {
                        try { return n.attr(sel + "/d") || ""; } catch (err) { return ""; }
                    };
                    return {
                        type: d.symbolType || n.shape, dir: d.direction || "-",
                        x: Math.round(pos.x), y: Math.round(pos.y),
                        w: sz.width, h: sz.height,
                        angle: n.getAngle ? n.getAngle() : 0,
                        dLines: attrOf("lines"), dArrow: attrOf("arrow"),
                        markup: (n.getMarkup ? n.getMarkup() : []).map(m => m.selector).join("/"),
                    };
                });
        })()`);

        console.log("");
        console.log("── 页内 T 节点 / 中断点 / 汇合点明细 ──");
        for (const d of detail) {
            console.log(`  ${String(d.type).padEnd(18)} dir=${String(d.dir).padEnd(7)} pos=(${d.x},${d.y}) size=${d.w}x${d.h} angle=${d.angle}  markup=[${d.markup}]`);
            if (d.dLines) console.log(`      lines/d = ${d.dLines}`);
            if (d.dArrow) console.log(`      arrow/d = ${d.dArrow}`);
        }

        // 判据
        const recent = await ev(`(window.__recentPlacements || []).map(r => ({ id: (r.id||"").slice(0,8), x: Math.round(r.x), y: Math.round(r.y), ageMs: Date.now() - r.at }))`);
        console.log("  最近放置记录:", JSON.stringify(recent));
        const ipLeft = await ev(`window.graph.getNodes().filter(n => ((n.getData()||{}).symbolType) === "InterruptionPoint").length`);
        const okType1 = (newTypes1.TNode || 0) === 1 && !newTypes1.InterruptionPoint && ipLeft === 0;
        if (process.env.TOOL === "1") console.log(`  工具待放置态下：残留中断点 ${ipLeft} 个（必须为 0）`);
        const okType2 = (newTypes2.TNode || 0) <= 1 && !newTypes2.InterruptionPoint;
        console.log("");
        console.log(`  第 1 次双击：${okType1 ? "✓ 只新增 1 个 TNode" : "✗ 异常 —— 期望 1 个 TNode、0 个 InterruptionPoint"}`);
        console.log(`  第 2 次双击：${okType2 ? "✓ 最多 1 个 TNode" : "✗ 异常 —— 双击连发多插了图元"}`);
        if (!okType1 || !okType2) exitCode = 1;
    } finally {
        child.kill();
    }
    process.exit(exitCode);
}

main().catch((e) => { console.error("探针异常:", e); process.exit(2); });
