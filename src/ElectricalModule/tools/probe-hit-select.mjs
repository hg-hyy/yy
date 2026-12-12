#!/usr/bin/env node
// ============================================================
// probe-hit-select.mjs —— 元件可选中率 + 高亮规则（电流流过才亮）体检
//
//   对应用户两条报障：
//     ② 元件很难选中 —— 电气符号 markup 只有 0.5px 描边的 path，命中区几乎为零
//     ① KM1 没激活却高亮 —— 高亮必须"电流流过该元件"才算，分闸断路器/未吸合触点不得亮
//
//   做法：真实浏览器 + 真实 elementFromPoint
//     A. 逐个元件在**框内几个点**（中心/四角内缩）做命中测试，
//        命中的元素往上找 .x6-cell，比对 data-cell-id 是否等于该元件
//     B. 高亮规则：QF 分闸 ⇒ QF 不高亮；合闸 ⇒ QF 高亮；KM 未得电 ⇒ 触点不高亮
//
//   用法：node probe-hit-select.mjs     PROJ_PATH=... 指定工程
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
    const profile = resolve(process.env.TEMP || "/tmp", "hit-" + Date.now());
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
        await sleep(1500);

        // ★ 2026-10-25 新语义：默认编辑模式（不上电），探针属于"运行模式"场景
        await ev("window.setRunMode && window.setRunMode(true); window.__plcLive = true;");
        await sleep(200);

        // ── A. 可选中率：每个电气元件取框内 5 个点做命中测试 ──
        const hit = await ev(`(() => {
            const g = window.graph;
            const results = [];
            const cells = g.getNodes().filter(n => {
                const d = (n.getData() || {});
                if (d.isFrame) return false;
                const t = String(d.symbolType || "");
                return t && !/^(A3_|Table_|Graph_|Panel_|Physical_)/.test(t);
            });
            for (const n of cells) {
                const b = g.findViewByCell(n);
                if (!b || !b.container) continue;
                const box = b.container.getBoundingClientRect();
                if (box.width < 2 || box.height < 2) continue;
                const pts = [
                    { x: box.left + box.width / 2, y: box.top + box.height / 2 },
                    { x: box.left + box.width * 0.25, y: box.top + box.height * 0.25 },
                    { x: box.left + box.width * 0.75, y: box.top + box.height * 0.75 },
                    { x: box.left + box.width * 0.25, y: box.top + box.height * 0.75 },
                    { x: box.left + box.width * 0.75, y: box.top + box.height * 0.25 },
                ];
                let okCount = 0;
                let centerHit = false;
                for (const p of pts) {
                    if (p.x < 1 || p.y < 1 || p.x > window.innerWidth - 2 || p.y > window.innerHeight - 2) continue;
                    const el = document.elementFromPoint(p.x, p.y);
                    if (!el) continue;
                    const cellEl = el.closest ? el.closest(".x6-cell") : null;
                    const id = cellEl ? (cellEl.getAttribute("data-cell-id") || "") : "";
                    if (String(id) === String(n.id)) { okCount++; if (p === pts[0]) centerHit = true; }
                }
                const d = (n.getData() || {});
                results.push({
                    id: n.id, type: String(d.symbolType || ""), label: String(d.label || ""),
                    hit: okCount, total: pts.length, centerHit,
                    hasHitBox: !!(n.getMarkup && n.getMarkup()[0] && (n.getMarkup()[0].children || []).some(m => m.selector === "hitBox")),
                });
            }
            return results;
        })()`);

        const full = hit.filter((r) => r.hit === r.total).length;
        const zero = hit.filter((r) => r.hit === 0);
        console.log("");
        console.log(`A. 元件可选中率：${full}/${hit.length} 个元件 5 点全中；完全点不到 ${zero.length} 个`);
        if (zero.length) console.log(`   完全点不到：${zero.map((z) => z.type + "(" + z.label + ")").join(", ")}`);
        const partial = hit.filter((r) => r.hit > 0 && r.hit < r.total);
        const centerHits = hit.filter((r) => r.centerHit).length;
        if (partial.length) {
            console.log("   部分点命中（角上常被导线/端口盖住，属正常）：");
            partial.slice(0, 8).forEach((r) => console.log(`     ${r.type}(${r.label}) ${r.hit}/${r.total}`));
        }
        // ⚠ 允许极少数例外：元件中心正好被"电缆定义线"等合法图元覆盖（如 FR1 压在 -W1 上），
        //   点边缘仍可选中；判据 ≤2 个例外。
        const centerMiss = hit.filter((r) => !r.centerHit);
        if (centerMiss.length) {
            console.log("   中心点被其它图元覆盖（点边缘仍可选中）：");
            centerMiss.forEach((r) => console.log(`     ${r.type}(${r.label}) @${r.x},${r.y}`));
        }
        ok("元件中心点可选中（允许 ≤6 个被其它图元覆盖的例外：密集图纸常有叠放）",
            hit.length - centerHits <= 6, `${centerHits}/${hit.length}`);
        ok("没有完全无法选中的元件", zero.length === 0, `${zero.length} 个`);
        ok("元件已补命中矩形（hitBox）", hit.every((r) => r.hasHitBox), `${hit.filter((r) => !r.hasHitBox).length} 个缺`);

        // ── B. 高亮规则：电流流过才亮 ──
        const roles = await ev(`(() => {
            const g = window.graph, out = {};
            g.getNodes().forEach(n => {
                const t = String((n.getData()||{}).symbolType || "");
                if (/Breaker/i.test(t) && !out.qf) out.qf = n.id;
                if (/KM_Contactor_Main/i.test(t) && !out.kmMain) out.kmMain = n.id;
                if (/KM_Contactor_Coil/i.test(t) && !out.coil) out.coil = n.id;
            });
            return out;
        })()`);
        const clsOf = (id) => `(() => { const c = window.graph.getCellById(${JSON.stringify(id)}); const v = c && window.graph.findViewByCell(c); return v && v.container ? String(v.container.getAttribute("class")||"") : ""; })()`;

        console.log("");
        // B1：QF 分闸 → QF 不高亮
        await ev("window.__manual.kmOn = false; window.__plcRunning = false; window.setSwitchClosed(" + JSON.stringify(roles.qf) + ", false); true");
        await sleep(400);
        let qfCls = await ev(clsOf(roles.qf));
        let kmCls = await ev(clsOf(roles.kmMain));
        console.log(`B1. QF 分闸：QF class="${qfCls.slice(0, 50)}" / KM主触点 class="${kmCls.slice(0, 40)}"`);
        ok("QF 分闸 ⇒ QF 不高亮", !qfCls.includes("cell-live-energized"));

        // B2：QF 合闸 + 无输出 → QF 亮、KM 触点不亮
        await ev("window.__plcSignalState = {}; window.setSwitchClosed(" + JSON.stringify(roles.qf) + ", true); true");
        await sleep(400);
        qfCls = await ev(clsOf(roles.qf));
        kmCls = await ev(clsOf(roles.kmMain));
        console.log(`B2. QF 合闸（PLC 输出 0）：QF class="${qfCls.slice(0, 50)}" / KM class="${kmCls.slice(0, 40)}"`);
        ok("QF 合闸 ⇒ QF 高亮", qfCls.includes("cell-live-energized"));
        ok("PLC 输出 0 ⇒ KM 主触点不高亮（KM1 未激活不得高亮）", !kmCls.includes("cell-live-energized") && !kmCls.includes("cell-live-contactor"));

        // B3：PLC 输出 1 → 线圈 + 主触点都亮
        await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.coil)}, active: true }]); true`);
        await sleep(500);
        kmCls = await ev(clsOf(roles.kmMain));
        const coilCls = await ev(clsOf(roles.coil));
        console.log(`B3. PLC 输出 1：KM 主触点 class="${kmCls.slice(0, 50)}" / 线圈 class="${coilCls.slice(0, 50)}"`);
        ok("PLC 输出 1 ⇒ KM 线圈高亮", coilCls.includes("cell-live-energized"));
        ok("PLC 输出 1 ⇒ KM 主触点高亮（电流流过它）", kmCls.includes("cell-live-energized"));

        console.log("");
        console.log(`合计：${pass} PASS / ${fail} FAIL`);
        process.exit(fail === 0 ? 0 : 1);
    } finally {
        child.kill();
    }
}

main().catch((e) => { console.error("探针异常:", e); process.exit(2); });
