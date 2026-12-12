// 从真实工程 dump 两页几何（1 页原理图 + 1 页表格类：封面/图纸目录），
// 供 dxf-block-check --merge 做「Merge → Build → DXF → DWG 回转」的端到端核对。
// 用法：node probe-cad-multipage.mjs [--out=C:/temp/cad-multipage]
import { readFileSync, mkdirSync, writeFileSync, readdirSync, existsSync } from "node:fs";
import { resolve, dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { spawn } from "node:child_process";
import { listProjects } from "./probe-project.mjs";

const HERE = dirname(fileURLToPath(import.meta.url));
const WEB_ROOT = resolve(HERE, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = join(WEB_ROOT, "index.html");

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
function freePort() {
    return new Promise((res) => {
        const s = createServer();
        s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
    });
}
import { createServer } from "node:http";

function findBrowser() {
    const cands = [
        "C:/Program Files/Google/Chrome/Application/chrome.exe",
        "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
        "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
        "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    ];
    for (const p of cands) if (existsSync(p)) return p;
    return null;
}

class Cdp {
    constructor(ws) { this.ws = ws; this.id = 0; this.pending = new Map(); }
    async send(method, params = {}, sessionId) {
        const id = ++this.id;
        this.ws.send(JSON.stringify({ id, method, params, sessionId }));
        return new Promise((resolve2, reject) => {
            this.pending.set(id, { resolve: resolve2, reject });
            const onMsg = (ev) => {
                const m = JSON.parse(ev.data);
                if (m.id === id) {
                    this.ws.removeEventListener("message", onMsg);
                    this.pending.delete(id);
                    m.error ? reject(new Error(JSON.stringify(m.error))) : resolve2(m.result);
                }
            };
            this.ws.addEventListener("message", onMsg);
        });
    }
}

async function main() {
    const outArg = process.argv.find((a) => a.startsWith("--out="));
    const outDir = outArg ? outArg.slice("--out=".length) : "C:/temp/cad-multipage";

    // 选页：一页原理图（元件多），一页表格类（封面/目录）
    let schematic = null, table = null;
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            if (!pg.JsonContent) continue;
            const t = String(pg.Title || "");
            if (!table && /封面|目录|首页/.test(t)) table = { proj, pg };
            if (!schematic && !/封面|目录|首页/.test(t)) {
                try {
                    const g = JSON.parse(pg.JsonContent);
                    schematic = { proj, pg, n: (g.cells || []).length };
                } catch { /* 忽略 */ }
            }
        }
        if (schematic && table) break;
    }
    if (!schematic) { console.error("找不到原理图页"); process.exit(1); }
    // 元件最多的原理图页
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            if (!pg.JsonContent) continue;
            const t = String(pg.Title || "");
            if (/封面|目录|首页/.test(t)) continue;
            try {
                const g = JSON.parse(pg.JsonContent);
                if ((g.cells || []).length > schematic.n) schematic = { proj, pg, n: (g.cells || []).length };
            } catch { /* 忽略 */ }
        }
    }
    console.log(`原理图页：${schematic.proj.ProjectName} / ${schematic.pg.Title}（${schematic.n} cells）`);
    console.log(`表格类页：${table ? table.proj.ProjectName + " / " + table.pg.Title : "(无，跳过)"}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "cadmulti-" + Date.now());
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
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram && window.exportCadEntities)")) break; }

        mkdirSync(outDir, { recursive: true });
        const pages = [schematic];
        if (table) pages.push(table);
        let idx = 0;
        for (const { proj, pg } of pages) {
            idx += 1;
            await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
            await sleep(1800);
            const rawJson = await ev("window.exportCadEntities()");
            if (!rawJson) { console.error(`✗ 第 ${idx} 页导出为空`); process.exit(1); }
            const f = `${outDir}/page${idx}.json`;
            writeFileSync(f, rawJson, "utf8");
            const parsed = JSON.parse(rawJson);
            console.log(`  · page${idx}（${proj.ProjectName}/${pg.Title}）：实体 ${parsed.entities.length} / 块 ${parsed.blocks.length} → ${f}`);
        }
        console.log("dump 完成");
    } finally {
        try { child.kill(); } catch { /* 忽略 */ }
    }
}

main().catch((e) => { console.error(e); process.exit(1); });
