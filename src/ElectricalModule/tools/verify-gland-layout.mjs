#!/usr/bin/env node
// ============================================================
// 格兰头布局回归（真 Chrome + 真画布）
//
//   验证 window.applySystemSymbolProps / setGlandPortsForSide /
//   applyGlandPreset / moveGlandPort / getGlandCounts ——
//   重点断言「同侧多个必须等距」（用户 2026-10-23 反馈：网格吸附把间距
//   压成 15/20 交替，看起来不均匀）。
//
//   用法：node verify-gland-layout.mjs [--browser "C:/.../chrome.exe"]
//   退出码 0 = 全过；1 = 有失败
// ============================================================
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");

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
async function waitJson(url, timeoutMs) {
    const deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        try { const r = await fetch(url); if (r.ok) return await r.json(); } catch { }
        await sleep(120);
    }
    throw new Error("等待 DevTools 端点超时");
}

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
    send(method, params = {}) {
        const id = ++this.id;
        return new Promise((resolve, reject) => {
            this.pending.set(id, { resolve, reject });
            this.ws.send(JSON.stringify({ id, method, params }));
            setTimeout(() => { if (this.pending.delete(id)) reject(new Error(method + " 超时")); }, 30000);
        });
    }
    async eval(expr) {
        const r = await this.send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true });
        if (r.exceptionDetails) throw new Error(r.exceptionDetails.text + " " + (r.exceptionDetails.exception && r.exceptionDetails.exception.description || ""));
        return r.result.value;
    }
}



async function main() {
    const browser = findBrowser();
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "gland-layout-profile-" + Date.now());
    const child = spawn(browser, [
        "--headless=new", "--disable-gpu", "--no-sandbox", "--disable-dev-shm-usage",
        `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`,
        "--allow-file-access-from-files",
        "about:blank",
    ], { stdio: "ignore" });

    let ok = 0, bad = 0;
    const check = (name, cond, detail = "") => {
        if (cond) { ok++; console.log(`  ✓ ${name}`); }
        else { bad++; console.log(`  ✗ ${name} ${detail}`); }
    };

    try {
        const list = await waitJson(`http://127.0.0.1:${port}/json/list`, 20000);
        const target = list.find((t) => t.type === "page");
        if (!target) throw new Error("无页面目标");
        const ws = new WebSocket(target.webSocketDebuggerUrl);
        await new Promise((res, rej) => { ws.addEventListener("open", res); ws.addEventListener("error", rej); });
        const cdp = new Cdp(ws);
        await cdp.send("Runtime.enable");

        // 直接开真实画布页（index.html 自带 x6/dagre 与全部脚本，与产品同源）
        await cdp.send("Page.enable");
        await cdp.send("Page.navigate", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
        await sleep(3000);

        const ready = await cdp.eval("!!(window.SYMBOL_DEFS && window.graph && window.applySystemSymbolProps)");
        check("前端就绪（SYMBOL_DEFS + graph + 格兰头 API）", ready === true);
        if (!ready) throw new Error("前端未就绪");

        // 建一个系统符号（走 loadDiagram 水合，与 build/产品一致）
        await cdp.eval(`window.loadDiagram(JSON.stringify({cells:[{
            shape:"electrical-symbol", id:"t_cab", position:{x:80,y:80},
            size:{width:220,height:76}, zIndex:100,
            data:{symbolType:"Sys_Cabinet", label:"测试控制箱"}
        }]}))`);
        await sleep(300);

        const r1 = await cdp.eval(`window.applySystemSymbolProps("t_cab", { width: 260, height: 90, glands: { top: 2, bottom: 9, left: 1, right: 1 } })`);
        check("applySystemSymbolProps 返回 ok", r1 && r1.ok === true);

        const st = await cdp.eval(`(() => { const c = graph.getCellById("t_cab"); const s = c.getSize(); return { w: s.width, h: s.height }; })()`);
        check("尺寸已改为 260×90", Math.abs(st.w - 260) < 0.5 && Math.abs(st.h - 90) < 0.5, JSON.stringify(st));

        // ★ 尺寸必须走缩放引擎 setComponentSize（只 resize 不改图形 —— 2026-10-23 用户报障）
        const scaleA = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const d = c.getData() || {};
            const b = c.getAttrByPath ? (c.getAttrByPath("body") || {}) : {};
            const l = c.getAttrByPath ? (c.getAttrByPath("label") || {}) : {};
            return { scaleX: d.scaleX, scaleY: d.scaleY, bodyW: b.width, bodyH: b.height,
                     lx: l.x, ly: l.y, fill: b.fill, stroke: b.stroke, rx: b.rx,
                     scalable: window.isContentScalable ? window.isContentScalable(c) : null };
        })()`);
        check("系统符号不走缩放：scaleX=scaleY=1、isContentScalable=false",
            scaleA.scaleX === 1 && scaleA.scaleY === 1 && scaleA.scalable === false,
            JSON.stringify(scaleA));
        check("body 直接写成 260×90（加减法，不是矩阵）",
            Math.abs(scaleA.bodyW - 260) < 0.5 && Math.abs(scaleA.bodyH - 90) < 0.5,
            JSON.stringify(scaleA));
        check("label 居中到 (130,45)",
            Math.abs(scaleA.lx - 130) < 0.5 && Math.abs(scaleA.ly - 45) < 0.5,
            JSON.stringify(scaleA));
        check("body 填充/描边/圆角保留",
            scaleA.fill === "#0B1220" && !!scaleA.stroke && scaleA.rx === 3,
            JSON.stringify(scaleA));

        // ★ 渲染层：contentGroup 上不应有 scale 变换（内容 1:1，几何直接跟随 size）
        await sleep(400);
        const rendered = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const view = graph.findViewByCell ? graph.findViewByCell(c) : null;
            if (!view) return { tr: "", why: "no view" };
            let g = view.__contentGroup || null;
            if (!g && typeof view.findOne === "function") {
                try {
                    const r = view.findOne("contentGroup");
                    g = Array.isArray(r) ? r[0] : (r && r.elems ? r.elems[0] : r);
                } catch (e) { }
            }
            return { tr: (g && g.getAttribute && g.getAttribute("transform")) || "", hasGroup: !!g };
        })()`);
        check("contentGroup 无 scale 变换（内容不缩放）",
            rendered.hasGroup && !/scale\((?!1\.?0*\s)/.test(rendered.tr || ""),
            JSON.stringify(rendered));

        const cnt = await cdp.eval(`window.getGlandCounts("t_cab")`);
        check("格兰头数量 上2/下9/左1/右1 共13",
            cnt.top === 2 && cnt.bottom === 9 && cnt.left === 1 && cnt.right === 1 && cnt.total === 13,
            JSON.stringify(cnt));

        const gaps = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab"); const s = c.getSize();
            const g = (c.getPorts()||[]).filter(p=>String(p.group)==="sys_gland")
                .filter(p=>Math.abs((p.args||{}).y - s.height) <= 0.01)
                .map(p=>p.args.x).sort((a,b)=>a-b);
            const d = g.slice(1).map((v,i)=>v-g[i]);
            return { n: g.length, min: d.length?Math.min(...d):0, max: d.length?Math.max(...d):0 };
        })()`);
        check("下侧 9 个等距（波动 < 0.02）",
            gaps.n === 9 && Math.abs(gaps.max - gaps.min) < 0.02,
            JSON.stringify(gaps));

        // 单独改某侧数量
        await cdp.eval(`window.setGlandPortsForSide("t_cab", "bottom", 3)`);
        const cnt2 = await cdp.eval(`window.getGlandCounts("t_cab")`);
        check("下侧改为 3 个后总数 7", cnt2.bottom === 3 && cnt2.total === 7, JSON.stringify(cnt2));

        // 箱型预设
        await cdp.eval(`window.applyGlandPreset("t_cab", { top: 1, bottom: 12 })`);
        const cnt3 = await cdp.eval(`window.getGlandCounts("t_cab")`);
        const gap3 = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab"); const s = c.getSize();
            const g = (c.getPorts()||[]).filter(p=>String(p.group)==="sys_gland")
                .filter(p=>Math.abs((p.args||{}).y - s.height) <= 0.01)
                .map(p=>p.args.x).sort((a,b)=>a-b);
            const d = g.slice(1).map((v,i)=>v-g[i]);
            return { n: g.length, min: d.length?Math.min(...d):0, max: d.length?Math.max(...d):0 };
        })()`);
        check("按预设 上1/下12（左右清空）", cnt3.top === 1 && cnt3.bottom === 12 && cnt3.left === 0 && cnt3.right === 0, JSON.stringify(cnt3));
        check("12 个等距（波动 < 0.02）", gap3.n === 12 && Math.abs(gap3.max - gap3.min) < 0.02, JSON.stringify(gap3));

        // ★ 路径分离验证：setComponentSize（Ribbon 缩放入口）对系统符号也必须走「直接几何」——
        //   不设矩阵、body 直写、端口/格兰头按新尺寸（与对话框同一条路）
        await cdp.eval(`(() => { window.setComponentSize("t_cab", 200, 70); return true; })()`);
        await sleep(300);
        const viaEngine = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const d = c.getData() || {};
            const b = c.getAttrByPath ? (c.getAttrByPath("body") || {}) : {};
            const s = c.getSize();
            return { scaleX: d.scaleX, scaleY: d.scaleY, w: s.width, h: s.height, bodyW: b.width, bodyH: b.height };
        })()`);
        check("setComponentSize 对系统符号走直写（scaleX=1、body=200×70）",
            viaEngine.scaleX === 1 && viaEngine.scaleY === 1 &&
            Math.abs(viaEngine.bodyW - 200) < 0.5 && Math.abs(viaEngine.bodyH - 70) < 0.5,
            JSON.stringify(viaEngine));

        // ★ 用户场景复现：直接 resize（拖拽/其它路径，不经 applySystemSymbolProps）——
        //   缩放引擎只换算固定端口，格兰头必须由 node:change:size 后处理自动重排到新宽度
        await cdp.eval(`window.setGlandPortsForSide("t_cab", "bottom", 5)`);
        await cdp.eval(`(() => { graph.getCellById("t_cab").resize(300, 80); return true; })()`);
        await sleep(400);   // node:change:size 后处理延后一帧
        const auto = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const s = c.getSize();
            const g = (c.getPorts()||[]).filter(p=>String(p.group)==="sys_gland")
                .filter(p=>Math.abs((p.args||{}).y - s.height) <= 0.01)
                .map(p=>p.args.x).sort((a,b)=>a-b);
            const d = g.slice(1).map((v,i)=>v-g[i]);
            return { n: g.length, max: g.length?Math.max(...g):0,
                     spread: d.length?Math.max(...d)-Math.min(...d):0, w: s.width, h: s.height };
        })()`);
        check("直接 resize 后格兰头自动重排（新宽 300、5 个、等距、最右点接近箱沿）",
            auto.n === 5 && auto.w === 300 && auto.spread < 0.02 && auto.max > 290,
            JSON.stringify(auto));

        // ★ 线宽 / 线颜色 / XY 坐标（「显示」Tab 属性排列）
        await cdp.eval(`(() => { const r1 = window.setComponentLineStyle("t_cab", 1.5, "#FF0000"); const r2 = window.setComponentPosition("t_cab", 300, 200); return r1.ok && r2.ok; })()`);
        const style = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const pos = c.getPosition();
            const b = c.getAttrByPath("body") || {};
            return { sw: b.strokeWidth, stroke: b.stroke, x: pos.x, y: pos.y };
        })()`);
        check("线宽 1.5 / 线颜色 #FF0000 / 位置 (300,200) 生效",
            style.sw === 1.5 && style.stroke === "#FF0000" && style.x === 300 && style.y === 200,
            JSON.stringify(style));

        // ★ 命中测试：用端口的**世界坐标**点击应能选中（曾因相对/绝对坐标混用永远选不中）
        const picked = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const pos = c.getPosition();
            const g = (c.getPorts()||[]).filter(p=>String(p.group)==="sys_gland");
            const p = g[0];
            const wx = pos.x + Number(p.args.x), wy = pos.y + Number(p.args.y);
            return { id: String(p.id), hit: window.pickGlandAt(c, { x: wx, y: wy }), miss: window.pickGlandAt(c, { x: wx + 60, y: wy + 60 }) };
        })()`);
        check("pickGlandAt 命中端口（世界坐标）", picked.hit === picked.id, JSON.stringify(picked));
        check("pickGlandAt 远处不误命中", picked.miss === null, JSON.stringify(picked));

        // 手动移动一个格兰头
        const moved = await cdp.eval(`(() => {
            const c = graph.getCellById("t_cab");
            const bottom = (c.getPorts()||[]).filter(p=>String(p.group)==="sys_gland")
                .filter(p=>Math.abs((p.args||{}).y - c.getSize().height) <= 0.01);
            const id = String(bottom[0].id);
            const r = window.moveGlandPort("t_cab", id, "left", 40);
            const after = (c.getPorts()||[]).find(p=>String(p.id)===id);
            return { r, x: after.args.x, y: after.args.y, id };
        })()`);
        check("手动移动：移到了左侧 y≈40",
            moved.r && moved.r.ok && Math.abs(moved.x) < 0.01 && Math.abs(moved.y - 40) < 0.01,
            JSON.stringify(moved));

        // 清理
        await cdp.eval("(() => { try { graph.clearCells && graph.clearCells(); } catch (e) { } return true; })()");
        ws.close();
    } finally {
        try { child.kill(); } catch { }
    }

    console.log("");
    console.log(`结果：${ok} 通过 / ${bad} 失败`);
    if (bad) process.exitCode = 1;
}

main().catch((e) => { console.error("ERROR:", e.message); process.exitCode = 1; });
