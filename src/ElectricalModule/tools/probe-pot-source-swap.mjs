#!/usr/bin/env node
// ============================================================
// probe-pot-source-swap.mjs —— 「总入口改用电位连接点」后的全链路检测
//
//   用户 2026-10-27：把「总电源分配」页的 5 个电位图元换成 **电位连接点**
//   （Potential_Connection_Point，旧几何 20×20 引线+空心圆，只允许端点接线），
//   其他没动。本探针验证换符号后**电位语义 / 几何 / 着色 / 门控**是否仍然正确。
//
//   检测项：
//     A. 连接点不被"迁移"成 6×6（类型/尺寸/markup 保持）
//     B. 图上文字 = 位号 = 真源（potName.text / data.label / potentialName 三者一致）
//     C. 导线端点贴圆心（pos+10,+15），且仍是水平/垂直直线（不能斜）
//     D. 导线拿到电位（L1/L2/L3/N/PE），静态电位色 class 已加
//     E. __definedPots 含 L1/L2/L3/N（PE 按铁律排除）
//     F. QF0 分闸 → 门控 L1/L2/L3（跨页失电仍生效）
//     G. 页 8 的旧 PDP 加载后仍能迁移成 6×6（新类型不影响迁移）
//
//   用法：node probe-pot-source-swap.mjs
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
    const idxPower = pages.findIndex((p) => /总电源分配/.test(p.Title || ""));
    const idx24 = pages.findIndex((p) => /24V电源分配/.test(p.Title || ""));
    const pgPower = pages[idxPower] || pages[6];
    const pg24 = pages[idx24] || pages[7];
    console.log(`工程=${proj.ProjectName}`);
    console.log(`电源页=${pgPower.Title}   24V页=${pg24.Title}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "pswap-" + Date.now());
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

        await ev(`window.loadDiagram(${JSON.stringify(pgPower.JsonContent)})`);
        await sleep(1600);

        // ── A/B. 连接点保持自己（不被迁移）+ 文字与真源一致 ──
        const info = await ev(`(() => {
            const out = [];
            window.graph.getNodes().forEach(n => {
                const d = n.getData() || {};
                const t = String(d.symbolType || "");
                if (!/^Potential_(Definition|Connection)_Point$/.test(t)) return;
                const markup = (n.getMarkup && n.getMarkup()) || [];
                const kids = (((markup[0] || {}).children) || []).map(m => m && m.selector);
                const size = n.getSize();
                const pos = n.getPosition();
                const ports = n.getPorts() || [];
                const pa = (ports[0] && ports[0].args) || {};
                const attrs = n.getAttrs() || {};
                const view = window.graph.findViewByCell(n);
                const cls = view && view.container ? String(view.container.getAttribute("class") || "") : "";
                out.push({
                    id: n.id, type: t, label: String(d.label || ""), pot: String(d.potentialName || ""),
                    attrPot: String((d.attributes || {})["电位名称"] || ""),
                    potText: attrs.potName ? String(attrs.potName.text || "") : null,
                    w: Math.round(size.width), h: Math.round(size.height),
                    kids, portId: ports.length ? String(ports[0].id) : null,
                    anchor: { x: pos.x + Number(pa.x || 0), y: pos.y + Number(pa.y || 0) },
                    cls,
                });
            });
            return out;
        })()`);
        console.log(`电源页电位图元 ${info.length} 个：${info.map((x) => `${x.label}(${x.w}x${x.h})`).join(" ")}`);
        ok("A1 全部是电位连接点（未被迁移成 6×6）",
            info.length > 0 && info.every((x) => x.type === "Potential_Connection_Point" && x.w === 20 && x.h === 20),
            info.map((x) => `${x.type}:${x.w}x${x.h}`).join(" "));
        ok("A2 markup 是引线+空心圆（stem+ring，无 slashLine）",
            info.every((x) => x.kids.indexOf("ring") >= 0 && x.kids.indexOf("stem") >= 0),
            JSON.stringify(info[0] && info[0].kids));
        ok("B1 图上文字 = 位号（potName.text = data.label）",
            info.every((x) => String(x.potText).trim() === String(x.label).trim()),
            info.map((x) => `${x.label}/${x.potText}`).join(" "));
        ok("B2 位号 = potentialName（播种真源一致）",
            info.every((x) => String(x.label) === String(x.pot)),
            info.map((x) => `${x.label}/${x.pot}`).join(" "));
        ok("B3 属性表「电位名称」与位号一致（不能是残留的 +24V）",
            info.every((x) => String(x.attrPot) === String(x.label)),
            info.map((x) => `${x.label}/${x.attrPot}`).join(" "));

        // ── C/D. 导线贴圆心、直线、拿到电位 ──
        const wires = await ev(`(() => {
            const ids = new Set(window.graph.getNodes()
                .filter(n => /^Potential_Connection_Point$/.test(String((n.getData()||{}).symbolType||"")))
                .map(n => n.id));
            const anchors = new Map();
            window.graph.getNodes().forEach(n => {
                if (!ids.has(n.id)) return;
                const pos = n.getPosition(), sz = n.getSize();
                const ports = n.getPorts() || [];
                const pa = (ports[0] && ports[0].args) || { x: sz.width/2, y: sz.height/2 };
                anchors.set(n.id, { x: pos.x + Number(pa.x||0), y: pos.y + Number(pa.y||0) });
            });
            const out = [];
            window.graph.getEdges().forEach(e => {
                const s = e.getSource(), t = e.getTarget();
                const me = ids.has(String(s.cell)) ? s : (ids.has(String(t.cell)) ? t : null);
                if (!me) return;
                const pt = ids.has(String(s.cell)) ? e.getSourcePoint() : e.getTargetPoint();
                const other = ids.has(String(s.cell)) ? e.getTargetPoint() : e.getSourcePoint();
                const a = anchors.get(String(me.cell));
                const view = window.graph.findViewByCell(e);
                const cls = view && view.container ? String(view.container.getAttribute("class") || "") : "";
                out.push({
                    node: String(me.cell), port: String(me.port),
                    dx: +(pt.x - a.x).toFixed(2), dy: +(pt.y - a.y).toFixed(2),
                    potential: String((e.getData() || {}).potential || ""),
                    horizontal: Math.abs(other.y - pt.y) < 0.6,
                    vertical: Math.abs(other.x - pt.x) < 0.6,
                    cls,
                });
            });
            return out;
        })()`);
        ok("C1 导线端点精确贴在圆心端口上（偏差 < 0.6px）",
            wires.length > 0 && wires.every((w) => Math.abs(w.dx) < 0.6 && Math.abs(w.dy) < 0.6),
            wires.map((w) => `${w.dx}/${w.dy}`).join(" "));
        ok("C2 导线仍是水平/垂直直线（没有被拉斜）",
            wires.every((w) => w.horizontal || w.vertical),
            wires.map((w) => (w.horizontal ? "H" : w.vertical ? "V" : "斜")).join(""));
        ok("D1 每根导线都拿到电位",
            wires.length > 0 && wires.every((w) => !!String(w.potential).trim()),
            wires.map((w) => w.potential || "(空)").join(" "));

        // ── E. 已定义电位学习 ──
        const defined = await ev(`window.__definedPots || []`);
        const wantPots = ["L1", "L2", "L3", "N"];
        ok("E 已定义电位包含 L1/L2/L3/N（PE 按铁律排除）",
            wantPots.every((p) => (defined || []).map((x) => String(x).toUpperCase()).includes(p))
            && !(defined || []).map((x) => String(x).toUpperCase()).includes("PE"),
            JSON.stringify(defined));

        // ── F. 静态电位色 class（需要"运行模式"才会画：编辑模式按定版不上电/不施色） ──
        await ev("window.setRunMode && window.setRunMode(true); window.__plcLive = true;");
        // 静态电位色由宿主推信号/切模式触发；这里直接调一次，测的是"函数对连接点是否有效"
        await ev("window.__paintPotentialStatic && window.__paintPotentialStatic();");
        await sleep(500);
        const painted = await ev(`(() => {
            const out = [];
            window.graph.getNodes().forEach(n => {
                const d = n.getData() || {};
                if (!/^Potential_(Definition|Connection)_Point$/.test(String(d.symbolType || ""))) return;
                const v = window.graph.findViewByCell(n);
                out.push({ label: String(d.label || ""),
                           cls: v && v.container ? String(v.container.getAttribute("class") || "") : "",
                           color: v && v.container ? String(v.container.style.getPropertyValue("--pot-color") || "") : "" });
            });
            return out;
        })()`);
        ok("F1 电位图元已上静态电位色（cell-potential + --pot-color）",
            (painted || []).length > 0 && painted.every((x) => /cell-potential/.test(x.cls)),
            (painted || []).map((x) => `${x.label}:${/cell-potential/.test(x.cls) ? "✓" : "✗"}${x.color ? "(" + x.color + ")" : ""}`).join(" "));

        // ── G. QF0 分闸 → 上报的门控电位仍是 L1/L2/L3（跨页失电的数据源） ──
        await ev(`(() => {
            window.__msgs = [];
            window.chrome = window.chrome || {};
            window.chrome.webview = { postMessage: function (s) { try { window.__msgs.push(JSON.parse(s)); } catch (e) { } } };
        })()`);
        const gate = await ev(`(() => {
            const qf = window.graph.getNodes().find(n => String((n.getData()||{}).symbolType||"") === "Breaker_3P");
            if (!qf) return { ok: false, why: "没有断路器" };
            if (typeof window.setSwitchClosed !== "function") return { ok: false, why: "无 setSwitchClosed" };
            const nb = (window.graph.getConnectedEdges(qf) || []).map(e => {
                const fromSrc = String(e.getSourceCellId()) === String(qf.id);
                const o = fromSrc ? e.getTargetCell() : e.getSourceCell();
                const d = (o.getData && o.getData()) || {};
                return { port: String(fromSrc ? (e.getSource() || {}).port : (e.getTarget() || {}).port),
                         t: String(d.symbolType || ""), lb: String(d.label || "") };
            });
            window.__nb = nb;
            window.setSwitchClosed(String(qf.id), false);   // ★ 第一参数是 cellId，不是 node
            const msgs = (window.__msgs || []).filter(m => m && m.type === "switchGates");
            const pots = [];
            msgs.forEach(m => {
                let arr = [];
                if (Array.isArray(m.gates)) arr = m.gates;                    // ★ 真实协议：gates 就是电位名数组
                else if (m.gates && Array.isArray(m.gates.potentials)) arr = m.gates.potentials;
                else if (Array.isArray(m.potentials)) arr = m.potentials;
                arr.forEach(p => pots.push(String(p).toUpperCase()));
            });
            return { ok: true, closed: msgs.length ? msgs[msgs.length - 1].closed : null,
                     pots: [...new Set(pots)], msgCount: msgs.length,
                     neighbors: window.__nb || [],
                     defined: window.__definedPots || [] };
        })()`);
        ok("G QF0 分闸 ⇒ 上报门控 L1/L2/L3（换符号后电位语义链没断）",
            !!gate && gate.ok && gate.closed === false && ["L1", "L2", "L3"].every((p) => gate.pots.includes(p)),
            JSON.stringify(gate));

        // ── H. 页 8 旧 PDP 仍会迁移成 6×6 ──
        await ev(`window.loadDiagram(${JSON.stringify(pg24.JsonContent)})`);
        await sleep(1500);
        const mig = await ev(`(() => {
            const out = [];
            window.graph.getNodes().forEach(n => {
                const d = n.getData() || {};
                if (String(d.symbolType || "") !== "Potential_Definition_Point") return;
                const markup = (n.getMarkup && n.getMarkup()) || [];
                const kids = (((markup[0] || {}).children) || []).map(m => m && m.selector);
                const size = n.getSize();
                out.push({ label: String(d.label || ""), w: Math.round(size.width), h: Math.round(size.height),
                           slash: kids.indexOf("slashLine") >= 0, port: (n.getPorts() || []).map(p => String(p.id)) });
            });
            return out;
        })()`);
        ok("H 24V 页的旧 PDP 仍自动迁移成 6×6 斜划",
            (mig || []).length > 0 && mig.every((m) => m.w === 6 && m.h === 6 && m.slash && m.port[0] === "in"),
            JSON.stringify(mig));

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch (e) { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
