#!/usr/bin/env node
// ============================================================
// probe-supply-group-24v.mjs —— 电源链闭合：QF0 分闸后 +24V 必须一起失电
//
//   用户 2026-10-28 报障：
//     ① 页7 QF0 分闸后切页再回来显示合闸（运行态被整文件覆盖，见 C# MergeRuntimeStateByPage）；
//     ② QF0 分闸后，页8 开关电源不高亮，但上下两端导线仍高亮；
//     ③ 页9 SB2 回路 / SB1·KM1 上端仍高亮（24V 从中断点传过去了）。
//
//   ②③ 的共同根因：供电装置分组只看了**1 跳邻居**，现场画法是
//   `电源 → 导线 → 拐点/端子 → 中断点`（2~3 跳）⇒ 出不了组 ⇒ 电源链闭合失效
//   ⇒ +24V 永远被当成电源种子，QF0 分闸也照样给 8/9/10 页送电。
//
//   本探针：在"24V 电源分配"页上
//     A. 学到的电源组必须包含 进线电位 与 +24V/0V（≥2 个电位）
//     B. 下发"QF0 分闸 ⇒ L1/L2/L3 失效"后，+24V / 0V 一并进入 dead
//     C. 该页不应再有 wire-live 与点亮元件（整页失电）
//     D. 撤销门控后恢复供电（可逆，别把页面永久点死）
//
//   用法：node probe-supply-group-24v.mjs
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";
import { listProjects } from "./probe-project.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");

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

/** 在所有工程里找"含开关电源的那一页"，返回 { proj, page } */
function pickSupplyPage() {
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j;
            try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const cells = j.cells || [];
            const hasPsu = cells.some((c) => /PowerSupply|PSU|Transformer|SMPS|Power_Module/i.test((c.data || {}).symbolType || ""));
            const has24 = cells.some((c) => {
                const lb = String((c.data || {}).label || "").toUpperCase();
                return lb === "+24V" || lb === "0V";
            });
            if (hasPsu && has24) return { proj, page: pg };
        }
    }
    return null;
}

async function main() {
    const picked = pickSupplyPage();
    if (!picked) { console.error("没找到含开关电源 + 24V 电位的页面"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}   页面=${picked.page.Title}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "sup24-" + Date.now());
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
        await ev(`window.loadDiagram(${JSON.stringify(picked.page.JsonContent)})`);
        await sleep(1500);

        // ── A. 电源链分组 ──
        const groups = await ev(`(() => {
            window.__supplyGroups = [];          // 重新学一遍，排除历史残留
            const n = window.__learnSupplyGroups();
            return { count: n, groups: window.__supplyGroups };
        })()`);
        console.log("  电源组：" + JSON.stringify(groups));
        const flat = (groups?.groups || []).flat().map((x) => String(x).toUpperCase());
        ok("A1 学到电源组（≥1 组，且每组≥2 个电位）",
            (groups?.count || 0) > 0 && (groups.groups || []).every((g) => g.length >= 2),
            JSON.stringify(groups?.groups));
        ok("A2 组内含 +24V（进线↔出线已连成一组）", flat.includes("+24V"), JSON.stringify(flat));

        // ── B. QF0 分闸 ⇒ 门控 L1/L2/L3 ⇒ +24V/0V 必须一起失效 ──
        const gated = await ev(`(() => {
            window.__applyGatedPots && window.__applyGatedPots(["L1","L2","L3"]);
            const r = window.__propagatePower();
            return { sources: r.sources, dead: Array.from(r.dead || []) };
        })()`);
        console.log("  门控后：" + JSON.stringify(gated));
        const dead = (gated?.dead || []).map((x) => String(x).toUpperCase());
        ok("B1 门控 L1/L2/L3 ⇒ +24V 进入 dead（电源链闭合）",
            dead.includes("+24V") && dead.includes("0V"), JSON.stringify(dead));

        // ── C. 整页失电（无导线带电、无元件点亮） ──
        const dark = await ev(`(() => {
            window.applyManualState();
            let wire = 0, live = 0;
            window.graph.getEdges().forEach(e => {
                const v = window.graph.findViewByCell(e);
                if (v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || ""))) wire++;
            });
            window.graph.getNodes().forEach(n => {
                const v = window.graph.findViewByCell(n);
                if (v && v.container && /cell-live-energized/.test(String(v.container.getAttribute("class") || ""))) live++;
            });
            return { wire, live };
        })()`);
        console.log("  失电检查：" + JSON.stringify(dark));
        ok("C1 门控后该页无导线流动、无元件点亮", dark && dark.wire === 0 && dark.live === 0, JSON.stringify(dark));

        // ── D. 撤销门控 ⇒ 恢复（别把页面永久点死） ──
        const back = await ev(`(() => {
            window.__applyGatedPots && window.__applyGatedPots([]);
            const r = window.__propagatePower();
            window.applyManualState();
            let wire = 0;
            window.graph.getEdges().forEach(e => {
                const v = window.graph.findViewByCell(e);
                if (v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || ""))) wire++;
            });
            return { sources: r.sources, dead: Array.from(r.dead || []), wire };
        })()`);
        console.log("  撤销门控：" + JSON.stringify(back));
        ok("D1 撤销门控后恢复供电（+24V 不再 dead 且导线重新流动）",
            back && !(back.dead || []).map((x) => String(x).toUpperCase()).includes("+24V") && back.wire > 0,
            JSON.stringify(back));

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
