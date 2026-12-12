#!/usr/bin/env node
// ============================================================
// probe-plc-output-path.mjs —— PLC 输出通道=1 时，整条"导电通路"要一起亮
//
//   用户 2026-10-28 报障：PLC 输出高亮、底部 KM1 线圈高亮，但中间的
//   **FR1 反馈触点（FR_Contact_NC）没有高亮**。
//   语义：DQ 通道=1 ⇒ 该支路从模块到负载整条导通（开关/触点按各自通断），
//         中间的触点、导线都应有电流 ⇒ 都要亮。
//
//   步骤：挑"同时含 DQ 模块 + FR 触点 + 线圈"的那一页 →
//        推一条 {线圈: active=true} 的信号（等价宿主 PushPlcSnapshot）→
//        断言 线圈 / FR 触点 / DQ 模块 / 其间导线 全部高亮。
// ============================================================

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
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
const ok = (name, cond, extra) => {
    console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
    cond ? pass++ : fail++;
};

function pickPage() {
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j; try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const cells = j.cells || [];
            const T = (c) => String((c.data || {}).symbolType || "");
            const dq = cells.find((c) => /PLC_Distributed_DQ|PLC_Output/i.test(T(c)));
            const frc = cells.find((c) => /FR_Contact/i.test(T(c)));
            const coil = cells.find((c) => /Coil/i.test(T(c)));
            if (dq && frc && coil) return { proj, pg, dq: dq.id, frc: frc.id, coil: coil.id };
        }
    }
    return null;
}

async function main() {
    const picked = pickPage();
    if (!picked) { console.error("没找到同时含 DQ + FR 触点 + 线圈的页面"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}  页面=${picked.pg.Title}`);
    console.log(`  DQ=${picked.dq}  FR触点=${picked.frc}  线圈=${picked.coil}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "plcout-" + Date.now());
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

        await ev(`window.setRunMode(true); window.__plcLive = true;`);
        await ev(`window.loadDiagram(${JSON.stringify(picked.pg.JsonContent)})`);
        await sleep(1500);

        // 推一条"线圈=1"的输出信号（与宿主 PushPlcSnapshot 同一条通道）
        await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(picked.coil)}, active: true }], false);`);
        await sleep(500);

        const r = await ev(`(() => {
            const st = (id) => {
                const c = window.graph.getCellById(id);
                if (!c) return "missing";
                const v = window.graph.findViewByCell(c);
                const cls = v && v.container ? String(v.container.getAttribute("class") || "") : "";
                return { live: /cell-live-energized/.test(cls),
                         wire: /wire-live/.test(cls),
                         cls: cls.replace(/x6-cell x6-node /, "") };
            };
            // 线圈与 FR 触点之间是否有导线被点亮
            const fc = window.graph.getCellById(${JSON.stringify(picked.frc)});
            let wireBetween = 0;
            (window.graph.getConnectedEdges(fc) || []).forEach(e => {
                const v = window.graph.findViewByCell(e);
                if (v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || ""))) wireBetween++;
            });
            return { coil: st(${JSON.stringify(picked.coil)}),
                     frc: st(${JSON.stringify(picked.frc)}),
                     dq: st(${JSON.stringify(picked.dq)}),
                     wireBetween,
                     conducting: window.__isConducting(window.graph.getCellById(${JSON.stringify(picked.frc)})) };
        })()`);
        console.log("  结果：" + JSON.stringify(r));

        ok("A1 输出位=1 ⇒ 线圈高亮", r?.coil?.live === true, JSON.stringify(r?.coil));
        ok("A2 同支路的 FR 反馈触点也高亮（电流确实流过它）", r?.frc?.live === true,
            `live=${r?.frc?.live} conducting=${r?.conducting} cls=${r?.frc?.cls}`);
        ok("A3 FR 触点两端的导线参与流动着色", (r?.wireBetween || 0) > 0, `wire=${r?.wireBetween}`);
        ok("A4 输出模块本身高亮", r?.dq?.live === true, JSON.stringify(r?.dq));

        // ── B. 热继动作（FR 触点断开）⇒ 通路不成立，线圈也不该亮 ──
        const tripped = await ev(`(() => {
            window.__manual.frTripped = true;
            window.applyPlcSignals([{ id: ${JSON.stringify(picked.coil)}, active: true }], false);
            const st = (id) => {
                const c = window.graph.getCellById(id);
                const v = c ? window.graph.findViewByCell(c) : null;
                const cls = v && v.container ? String(v.container.getAttribute("class") || "") : "";
                return /cell-live-energized/.test(cls);
            };
            // 只看**线圈这一侧**的导线：断点在 FR 触点，上游（24V 侧）导线仍然带电是正常的
            const coilCell = window.graph.getCellById(${JSON.stringify(picked.coil)});
            let wire = 0;
            (window.graph.getConnectedEdges(coilCell) || []).forEach(e => {
                const v = window.graph.findViewByCell(e);
                if (!(v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || "")))) return;
                // ★ 2026-10-28：0V/N/PE 回流干线本来就带电（铁律 88 回流受限 BFS），
                //   只统计**信号侧**（非回流）的导线是否被误点亮。
                const pot = String((e.getData() || {}).potential || "").toUpperCase();
                if (/^(N|0V|-24V|M24|24VCOM|PE)$/.test(pot)) return;
                wire++;
            });
            const guiding = window.__isConducting(window.graph.getCellById(${JSON.stringify(picked.frc)}));
            window.__manual.frTripped = false;   // 还原
            return { coilLive: st(${JSON.stringify(picked.coil)}), frcLive: st(${JSON.stringify(picked.frc)}), wire, guiding };
        })()`);
        console.log("  热继动作后：" + JSON.stringify(tripped));
        const dbg = await ev(`(() => {
            const coil = window.graph.getCellById(${JSON.stringify(picked.coil)});
            const nb = [];
            (window.graph.getConnectedEdges(coil) || []).forEach(e => {
                const o = (String(e.getSourceCellId()) === String(coil.id)) ? e.getTargetCell() : e.getSourceCell();
                const d = o ? (o.getData() || {}) : {};
                nb.push({ t: String(d.symbolType || ""), lb: String(d.label || ""), cond: o ? window.__isConducting(o) : null });
            });
            const pth = window.__collectSignalPath(coil);
            return { nb, src: pth.source ? String(((pth.source.getData()||{}).symbolType||"") + ":" + ((pth.source.getData()||{}).label||"")) : null,
                     blocked: pth.blocked, nodes: pth.nodes.length, edges: pth.edges.length };
        })()`);
        console.log("  [诊断] " + JSON.stringify(dbg));
        ok("B1 热继动作 ⇒ FR 触点不再导通", tripped?.guiding === false, `conducting=${tripped?.guiding}`);
        ok("B2 热继动作 ⇒ KM1 线圈不高亮（通路已断）", tripped?.coilLive === false, `coil=${tripped?.coilLive}`);
        ok("B3 热继动作 ⇒ 线圈侧导线不流动（断点在 FR，上游仍可带电）", (tripped?.wire || 0) === 0, `wire=${tripped?.wire}`);

        // ── C. 复位后恢复 ──
        const back = await ev(`(() => {
            window.applyPlcSignals([{ id: ${JSON.stringify(picked.coil)}, active: true }], false);
            const c = window.graph.getCellById(${JSON.stringify(picked.coil)});
            const v = window.graph.findViewByCell(c);
            return /cell-live-energized/.test(v && v.container ? String(v.container.getAttribute("class") || "") : "");
        })()`);
        ok("C1 热继复位 ⇒ 线圈重新点亮", back === true, `coil=${back}`);

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
