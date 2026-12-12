#!/usr/bin/env node
// ============================================================
// probe-button-ui.mjs —— 按钮视觉/边框/文字发光 与 断开清高亮的体检
//
//   对应用户 2026-10-25 晚的六条：
//     1. SB1 启动几个字一直发光（编辑模式也是）
//     2. PLC 断开要取消高亮
//     3. 元件边框还在高亮（命中框被通电样式染成绿框）
//     4. SB1 按下/松开影响 SB2、KM；激活时图形符号错误
//     5. 统一按钮逻辑（普通=按下；自锁/急停=按下+松开；旋转=自动/手动/停止）
//
//   判据：真实 DOM 计算样式（stroke / filter）+ 逐元件按压状态 + 触点几何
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

let pass = 0, fail = 0;
const ok = (name, cond, extra) => {
    console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
    cond ? pass++ : fail++;
};

async function main() {
    const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
    // ★ 选页：优先「PLC 输入回路」类标题，否则找含按钮/开关元件的页，最后才第一页
    //   （2026-10-26：三个探针都硬编码第一页，工程第一页是「项目封面」时整段假红）
    //   ★ 内容匹配必须查 cell 的 symbolType（2026-10-26：「图纸目录」页的表格文本里
    //     含"SB1/启动"字样，泛匹配会误选报表页）
    const pickPage = (proj) =>
        (proj.Pages || []).find((p) => /PLC\s*输入回路|PLC输入回路|输入回路|控制回路|启保停|电机控制/.test(p.Title || "")) ||
        (proj.Pages || []).find((p) => /"symbolType":"(Breaker_|Button_|KM_Contactor)/.test(p.JsonContent || "")) ||
        (proj.Pages || [])[0];
    const page = pickPage(proj);
    console.log(`工程=${proj.ProjectName}  页=${page.Title}`);

    const browser = findBrowser();
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "btnui-" + Date.now());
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
            if (r?.exceptionDetails) console.error("  [页面异常]", (r.exceptionDetails.exception?.description || "").slice(0, 240));
            return r?.result?.value;
        };
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }

        await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
        await sleep(1400);

        const roles = await ev(`(() => {
            const g = window.graph, out = {};
            g.getNodes().forEach(n => {
                const t = String((n.getData()||{}).symbolType || "");
                if (/Breaker/i.test(t) && !out.qf) out.qf = n.id;
                if (/Button_NO/i.test(t) && !out.sb1) out.sb1 = n.id;
                if (/Button_NC/i.test(t) && !out.sb2) out.sb2 = n.id;
                if (/KM_Contactor_Coil/i.test(t) && !out.coil) out.coil = n.id;
            });
            return out;
        })()`);
        console.log("角色:", JSON.stringify(roles));

        // ── A. 命中框：即使带电也不得被染色成绿框 ──
        await ev("window.setRunMode(true); window.setSwitchClosed(" + JSON.stringify(roles.qf) + ", true); window.applyPlcSignals([{ id: " + JSON.stringify(roles.coil) + ", active: true }]); true");
        await sleep(700);
        const hitStyle = await ev(`(() => {
            const r = document.querySelector('[data-hit="1"]');
            if (!r) return { found: false };
            const cs = getComputedStyle(r);
            return { found: true, stroke: cs.stroke, strokeWidth: cs.strokeWidth, filter: cs.filter, opacity: cs.opacity };
        })()`);
        console.log("A. 命中框计算样式:", JSON.stringify(hitStyle));
        ok("命中框存在（可选中）", hitStyle.found === true);
        ok("命中框不带描边（不会出现多出来的绿框）",
            hitStyle.found && (hitStyle.stroke === "none" || hitStyle.strokeWidth === "0px"),
            `stroke=${hitStyle.stroke} w=${hitStyle.strokeWidth}`);

        // ── B. 文字不发光（SB1 标签）──
        const textStyle = await ev(`(() => {
            const g = window.graph;
            const n = g.getCellById(${JSON.stringify(roles.sb1)});
            const v = n && g.findViewByCell(n);
            const t = v && v.container.querySelector("text");
            if (!t) return { found: false };
            return { found: true, filter: getComputedStyle(t).filter, cls: String(v.container.getAttribute("class")||"") };
        })()`);
        console.log("B. SB1 文字:", JSON.stringify(textStyle));
        ok("SB1 文字不吃发光滤镜", textStyle.found && (textStyle.filter === "none" || textStyle.filter === ""), `filter=${textStyle.filter}`);

        // ── C. 逐元件按压：按 SB1 不得影响 SB2 的按下态 ──
        const before = await ev(`(() => ({
            sb1: window.__btnPressed(window.graph.getCellById(${JSON.stringify(roles.sb1)})),
            sb2: window.__btnPressed(window.graph.getCellById(${JSON.stringify(roles.sb2)})),
        }))()`);
        await ev("window.__plcLive = false; window.pressButton(" + JSON.stringify(roles.sb1) + ", true); true");
        await sleep(120);
        const during = await ev(`(() => ({
            sb1: window.__btnPressed(window.graph.getCellById(${JSON.stringify(roles.sb1)})),
            sb2: window.__btnPressed(window.graph.getCellById(${JSON.stringify(roles.sb2)})),
        }))()`);
        await sleep(420);   // 点动自动弹回
        const after = await ev(`(() => ({
            sb1: window.__btnPressed(window.graph.getCellById(${JSON.stringify(roles.sb1)})),
            sb2: window.__btnPressed(window.graph.getCellById(${JSON.stringify(roles.sb2)})),
        }))()`);
        console.log(`C. 按压态 before=${JSON.stringify(before)} during=${JSON.stringify(during)} after=${JSON.stringify(after)}`);
        ok("按下 SB1 ⇒ SB1 为按下、SB2 不受影响", during.sb1 === true && during.sb2 === false);
        ok("普通按钮（点动）按下后自动弹回", after.sb1 === false, `after.sb1=${after.sb1}`);

        // ── D. 触点几何：Button_NO 按下时 moving 竖直闭合 ──
        const geom = await ev(`(() => {
            const g = window.graph;
            const n = g.getCellById(${JSON.stringify(roles.sb1)});
            const read = () => ({ x1: n.attr("moving/x1"), y1: n.attr("moving/y1"), x2: n.attr("moving/x2"), y2: n.attr("moving/y2") });
            const open = read();
            window.pressButton(${JSON.stringify(roles.sb1)}, true);
            const closed = read();
            window.pressButton(${JSON.stringify(roles.sb1)}, false);
            return { open, closed };
        })()`);
        console.log(`D. moving 松开=${JSON.stringify(geom.open)} 按下=${JSON.stringify(geom.closed)}`);
        ok("按下时动触点竖直闭合（x2≈x1，接通上下引线）",
            Math.abs(Number(geom.closed.x2) - Number(geom.closed.x1)) < 0.6,
            `x1=${geom.closed.x1} x2=${geom.closed.x2}`);

        // ── E. 按钮逻辑分型 ──
        const kinds = await ev(`(() => ({
            sb1: window.__btnKindOf(window.graph.getCellById(${JSON.stringify(roles.sb1)})),
            sb2: window.__btnKindOf(window.graph.getCellById(${JSON.stringify(roles.sb2)})),
            rotaryApi: typeof window.setSelectorPosition,
        }))()`);
        console.log("E. 按钮分型:", JSON.stringify(kinds));
        ok("普通按钮识别为 momentary（只有按下、自动弹回）", kinds.sb1 === "momentary" && kinds.sb2 === "momentary");
        ok("旋转按钮三档接口存在", kinds.rotaryApi === "function");

        // ── F. 断开/退出运行模式后高亮全清 ──
        // 模拟"宿主断开"：__plcLive=false，然后清高亮
        await ev("window.__plcLive = false; true");
        const clrRet = await ev("(function(){ try { return String(window.clearLiveStates ? window.clearLiveStates() : 'no-fn'); } catch(e) { return 'throw:'+e.message; } })()");
        const immediate = await ev(`(() => { const g = window.graph; const c = g.getCellById(${JSON.stringify(roles.coil)}); const v = c && g.findViewByCell(c); return v && v.container ? String(v.container.getAttribute("class")||"") : ""; })()`);
        await sleep(300);
        console.log("F0. clearLiveStates 返回:", clrRet, " 立即读取线圈 class:", JSON.stringify(immediate.slice(0, 60)));
        const afterClear = await ev(`(() => {
            const g = window.graph;
            const has = (id) => { const c = g.getCellById(id); const v = c && g.findViewByCell(c); return v && v.container ? String(v.container.getAttribute("class")||"") : ""; };
            return { coil: has(${JSON.stringify(roles.coil)}), wire: g.getEdges().filter(e => { const v = g.findViewByCell(e); return v && v.container && String(v.container.getAttribute("class")||"").includes("wire-live"); }).length };
        })()`);
        console.log("F. clearLiveStates 后:", JSON.stringify(afterClear));
        ok("断开后高亮全部取消（线圈无 live 类、导线无 wire-live）",
            !afterClear.coil.includes("cell-live-energized") && afterClear.wire === 0);

        // ── G. 任何开关动作不得牵连其它开关（用户报障："任何一个开关闭合都会影响另一个"）──
        {
            const multi = "C:/Users/Administrator/Desktop/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/ElectricalProjects/十字路口红绿灯PLC控制/十字路口红绿灯PLC控制.elecproj";
            if (existsSync(multi)) {
                const p2 = JSON.parse(readFileSync(multi, "utf8"));
                const pg2 = (p2.Pages || []).find((x) => String(x.Title).includes("PLC 输入回路"));
                if (pg2) {
                    await ev(`window.loadDiagram(${JSON.stringify(pg2.JsonContent)})`);
                    await sleep(1200);
                    await ev("window.setRunMode(true); window.__plcLive = true; true");
                    const list = await ev(`(() => {
                        const g = window.graph, out = [];
                        (g.getNodes()||[]).forEach(n => {
                            const t = String((n.getData()||{}).symbolType || "");
                            if (/Button_|Switch_/i.test(t)) out.push({ id: n.id, t, label: String((n.getData()||{}).label||"") });
                        });
                        return out;
                    })()`);
                    const st = () => ev(`(() => {
                        const g = window.graph, out = {};
                        (g.getNodes()||[]).forEach(n => {
                            const t = String((n.getData()||{}).symbolType || "");
                            if (!/Button_|Switch_/i.test(t)) return;
                            out[n.id] = { closed: (n.getData()||{}).closed === true, pressed: window.__btnPressed(n) };
                        });
                        return out;
                    })()`);
                    let bad = [];
                    for (const s of list) {
                        const before = await st();
                        if (/Switch_/i.test(s.t)) await ev(`window.setSwitchClosed(${JSON.stringify(s.id)}, true); true`);
                        else await ev(`window.pressButton(${JSON.stringify(s.id)}, true); true`);
                        await sleep(320);
                        const after = await st();
                        for (const k of Object.keys(after)) {
                            if (k === s.id) continue;
                            if (JSON.stringify(after[k]) !== JSON.stringify(before[k])) bad.push(`${s.label}→${k}`);
                        }
                        if (/Switch_/i.test(s.t)) { await ev(`window.setSwitchClosed(${JSON.stringify(s.id)}, false); true`); await sleep(200); }
                    }
                    console.log(`G. 多开关独立性（${list.length} 个开关）：牵连 ${bad.length} 处 ${bad.join(",")}`);
                    ok("任何开关动作都不牵连其它开关", bad.length === 0, bad.slice(0, 4).join(","));
                }
            }
        }

        console.log("");
        console.log(`合计：${pass} PASS / ${fail} FAIL`);
        process.exit(fail === 0 ? 0 : 1);
    } finally {
        child.kill();
    }
}

main().catch((e) => { console.error("探针异常:", e); process.exit(2); });
