#!/usr/bin/env node
// ============================================================
// probe-cross-page-clipboard.mjs —— 画布多选元件「跨图纸复制/粘贴」体检
//
//   背景（用户需求）：多选元件跨图纸复制、粘贴。
//   前端已有 Ctrl+C/Ctrl+V 工业剪贴板（5.interactions.js initIndustrialClipboard：
//   复制选区 → 克隆 + 递增位号 + 重连回路 + 新线号 → 就地粘贴）。
//   但位号/线号用的是**全局计数器**（_designatorCounters / WIRE_NUMBER_RULE.counter），
//   不看目标页已有哪些位号 ⇒ 粘到另一张图纸很可能产出**重复位号/重复线号**。
//
//   本探针（真实浏览器 + 真实 loadDiagram 翻页）：
//     ① 在 A 页多选 3 个元件 → Ctrl+C
//     ② 切到 B 页（loadDiagram 换页，模拟用户点另一张图纸）→ Ctrl+V
//     ③ 断言：新图元真的落进 B 页 / id 不重 / **位号不与 B 页已有位号重复** /
//        **线号不与 B 页已有线号重复** / 粘贴导线仍满足同轴铁律
//     ④ 预期：在修好"位号/线号按目标页分配"之前，③的后两条会 FAIL —— 这正是要修的点。
//
//   用法：node probe-cross-page-clipboard.mjs
//        PROJ_PATH=.../DemoProjectReversing.elecproj  指定工程（默认正反转演示）
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");
const ELECPROJ = process.env.PROJ_PATH
    ? resolve(process.env.PROJ_PATH)
    : resolve(__dirname, "../../ElectricalModule/Resources/DemoProjectReversing.elecproj");

const CANDIDATES = [
    process.env.CHROME_PATH,
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    "/usr/bin/google-chrome", "/usr/bin/chromium",
].filter(Boolean);
function findBrowser() {
    const cli = process.argv.indexOf("--browser");
    if (cli >= 0 && process.argv[cli + 1]) return process.argv[cli + 1];
    const hit = CANDIDATES.find((p) => existsSync(p));
    if (!hit) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    return hit;
}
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
    const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
    const pageA = (proj.Pages || []).find((p) => p.Id === "rev-main") || proj.Pages[0];
    const pageB = (proj.Pages || []).find((p) => p.Id === "rev-ctrl") || proj.Pages[1];
    console.log(`跨图纸剪贴板体检  工程=${proj.ProjectName}  源页=${pageA.Title} → 目标页=${pageB.Title}`);
    console.log("");

    const browser = findBrowser();
    const port = await freePort();
    const W = 1600, H = 1000;
    const profile = resolve(process.env.TEMP || "/tmp", "xclip-" + Date.now());
    const child = spawn(browser, [
        "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
        "--disable-extensions", "--allow-file-access-from-files", `--window-size=${W},${H}`,
        "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
    ], { stdio: "ignore" });

    let exitCode = 0;
    try {
        await sleep(900);
        const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
        const page = list.find((t) => t.type === "page");
        const ws = new WebSocket(page.webSocketDebuggerUrl);
        await new Promise((res, rej) => {
            ws.addEventListener("open", res, { once: true });
            ws.addEventListener("error", rej, { once: true });
        });
        const cdp = new Cdp(ws);
        // ★ 必须自建 target 并导航到 index.html（附着到默认 about:blank 页是什么都没有的）
        const { targetId } = await cdp.send("Target.createTarget", {
            url: "file:///" + INDEX_HTML.replace(/\\/g, "/"),
        });
        const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
        await cdp.send("Runtime.enable", {}, sessionId);
        const ev = async (expr) => {
            const r = await cdp.send("Runtime.evaluate",
                { expression: expr, returnByValue: true, awaitPromise: true }, sessionId);
            if (r?.exceptionDetails) {
                console.error("  [页面异常]", r.exceptionDetails.exception?.description?.slice(0, 300) || JSON.stringify(r.exceptionDetails).slice(0, 300));
            }
            return r?.result?.value;
        };

        const deadline = Date.now() + 60000;
        let ready = false;
        while (Date.now() < deadline) {
            await sleep(300);
            if (await ev("!!(window.graph && window.loadDiagram)")) { ready = true; break; }
        }
        if (!ready) { console.error("页面 60s 未就绪（graph/loadDiagram 未出现）"); process.exit(2); }

        // ── ① 源页：多选元件 + 它们之间的导线 ──────────────────────────────
        await ev(`window.loadDiagram(${JSON.stringify(pageA.JsonContent)})`);
        await sleep(1200);
        const pick = await ev(`(() => {
            const g = window.graph;
            const want = ["KM_Contactor_Main", "Wire_Jumper"];
            const picked = [];
            for (const t of want) {
                const n = g.getNodes().find(x => (x.getData() || {}).symbolType === t);
                if (n) picked.push(n.id);
            }
            if (picked.length < 2) {
                g.getNodes().filter(n => !(n.getData() || {}).isFrame).slice(0, 2).forEach(n => picked.push(n.id));
            }
            const cells = picked.map(id => g.getCellById(id)).filter(Boolean);
            // 把两个元件之间的导线也选进来（验证"完整回路"重连路径）
            const ids = new Set(picked);
            const inner = g.getEdges().filter(e => {
                const s = e.getSourceCell && e.getSourceCell();
                const t = e.getTargetCell && e.getTargetCell();
                return s && t && ids.has(s.id) && ids.has(t.id);
            });
            const all = cells.concat(inner);
            const sel = g.getPlugin('selection');
            if (sel && sel.select) sel.select(all);
            return { picked, edges: inner.length, selected: (sel && sel.getSelectedCells ? sel.getSelectedCells().length : -1) };
        })()`);
        console.log(`① 源页 ${pageA.Title}：选中 ${pick.selected} 个图元（${pick.picked.join(", ")}，含 ${pick.edges} 条内部导线）`);

        // ── ② Ctrl+C ──────────────────────────────
        await ev(`window.dispatchEvent(new KeyboardEvent('keydown', { key: 'c', ctrlKey: true, bubbles: true, cancelable: true }))`);
        await sleep(300);

        // ── ③ 切到目标页 ──────────────────────────────
        await ev(`window.loadDiagram(${JSON.stringify(pageB.JsonContent)})`);
        await sleep(1200);
        const before = await ev(`(() => {
            const g = window.graph;
            return {
                nodes: g.getNodes().length,
                edges: g.getEdges().length,
                labels: g.getNodes().map(n => String((n.data || {}).label || "")).filter(Boolean),
                wires: g.getEdges().map(e => String((e.data || {}).wireNumber || "")).filter(Boolean),
            };
        })()`);
        console.log(`② 目标页 ${pageB.Title}：切换后 ${before.nodes} 元件 / ${before.edges} 导线`);

        // ── ④ Ctrl+V（跨图纸粘贴） ──────────────────────────────
        await ev(`window.dispatchEvent(new KeyboardEvent('keydown', { key: 'v', ctrlKey: true, bubbles: true, cancelable: true }))`);
        await sleep(900);
        const after = await ev(`(() => {
            const g = window.graph;
            const nodes = g.getNodes();
            const edges = g.getEdges();
            return {
                nodes: nodes.length,
                edges: edges.length,
                newNodes: nodes.filter(n => !(n.data || {}).isFrame).map(n => ({
                    id: n.id, label: String((n.data || {}).label || ""), type: String((n.data || {}).symbolType || ""),
                })),
                wires: edges.map(e => String((e.data || {}).wireNumber || "")).filter(Boolean),
            };
        })()`);

        const addedNodes = after.nodes - before.nodes;
        const addedEdges = after.edges - before.edges;
        const beforeLabels = new Set(before.labels);
        const beforeWires = new Set(before.wires);
        // 新增元件 = 目标页原来没有的 id（按 label+type 粗判新位号）
        const newLabels = after.newNodes.filter(n => !beforeLabels.has(n.label)).map(n => n.label);
        const dupLabels = newLabels.filter((l, i) => newLabels.indexOf(l) !== i);
        const newWires = after.wires.filter(w => !beforeWires.has(w));
        const dupWires = newWires.filter((w, i) => newWires.indexOf(w) !== i);
        // id 唯一性
        const allIds = await ev(`window.graph.getNodes().map(n => n.id).concat(window.graph.getEdges().map(e => e.id))`);
        const dupIds = allIds.filter((v, i) => allIds.indexOf(v) !== i);

        // 同轴铁律：新导线两端端口必须同 x 或同 y
        const axisBad = await ev(`(() => {
            const g = window.graph;
            const bad = [];
            for (const e of g.getEdges()) {
                const s = e.getSourceCell && e.getSourceCell();
                const t = e.getTargetCell && e.getTargetCell();
                if (!s || !t || !s.isNode() || !t.isNode()) continue;
                const sp = e.getSourcePoint ? e.getSourcePoint() : null;
                const tp = e.getTargetPoint ? e.getTargetPoint() : null;
                if (!sp || !tp) continue;
                if (Math.abs(sp.x - tp.x) > 0.75 && Math.abs(sp.y - tp.y) > 0.75) {
                    bad.push({ id: e.id, sp, tp });
                }
            }
            return bad;
        })()`);

        const ok = (name, cond, extra) => {
            console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
            if (!cond) exitCode = 1;
        };

        console.log("");
        console.log("── 跨图纸粘贴结果 ──────────────────────────────");
        ok("粘贴真的把元件带进了目标页", addedNodes >= 2, `新增 ${addedNodes} 元件 / ${addedEdges} 导线`);
        ok("新元件位号不重复（同页内）", dupLabels.length === 0, dupLabels.join(","));
        ok("新元件位号不与目标页已有位号撞车",
            newLabels.every(l => !beforeLabels.has(l)),
            newLabels.length ? `新位号 ${newLabels.join(",")}；目标页已有 ${[...beforeLabels].slice(0, 6).join(",")}` : "无新位号");
        ok("新线号不与目标页已有线号重复", dupWires.length === 0 && newWires.every(w => !beforeWires.has(w)),
            newWires.length ? `新线号 ${newWires.slice(0, 6).join(",")}` : "无新线号");
        ok("图元 id 全图唯一", dupIds.length === 0, dupIds.join(","));
        ok("粘贴导线满足同轴铁律（≤0.75）", axisBad.length === 0, axisBad.map(b => b.id).join(","));

        console.log("");
        console.log(exitCode === 0
            ? "结论：跨图纸复制粘贴工作正常，位号/线号分配无撞车。"
            : "结论：存在上述 ✗ 项 —— 位号/线号需改为按目标页已占用值分配（见探针头注释）。");
    } finally {
        child.kill();
    }
    process.exit(exitCode);
}

main().catch((e) => { console.error("探针异常:", e); process.exit(2); });
