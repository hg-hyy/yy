#!/usr/bin/env node
// ============================================================
// probe-nodeselected-pos.mjs —— `nodeSelected` 载荷「坐标必带」契约（DOM 实测）
//
//   用户报障（2026-11-14）：
//     「属性对话框中元件的坐标全部是 0,0，修改参数后确定，元件就会移动到 0,0」
//
//   根因：`notifyWpfNodeUpdated()` 自己手搓了一份 nodeSelected 载荷，**没有 posX/posY**。
//     · 拖动 / 缩放 / 改属性都会走它 → 宿主 SelectedComponentInfo.PositionX 被写成 0；
//     · 属性对话框显示 0,0，点「确定」无条件 setComponentPosition ⇒ 元件真的被搬到原点。
//
//   本探针把 **所有** nodeSelected 发送点都跑一遍，逐条核对：
//     ① 载荷必须带 posX/posY，且与 `cell.getPosition()` 完全一致（不是缺省 0）；
//     ② 载荷必须带 width/height（弹窗「显示」Tab 尺寸区同源）；
//     ③ 修完连接点代号（端口标签）后，**插头号 pinText 一个字都不许变**
//        （2026-11-14 订正语义：连接点代号 = 端口标签 = PLC 地址；-X10:6 是插头号）。
//
//   用法：node probe-nodeselected-pos.mjs        PROJ_PATH=... 指定工程
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, mkdirSync } from "node:fs";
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

/** 找一页含尽量多样图元（普通元件 + 分布式 PLC IO）的图纸 */
function pickPage() {
    let best = null;
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j; try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const cells = (j.cells || []).filter((c) => c && c.shape !== "edge");
            if (!cells.length) continue;
            const T = (c) => String((c.data || {}).symbolType || "");
            const score = cells.length + (cells.some((c) => /^PLC_Distributed_/.test(T(c))) ? 6 : 0);
            if (!best || score > best.score) best = { score, proj, pg, ids: cells.map((c) => String(c.id)) };
        }
    }
    return best;
}

async function main() {
    mkdirSync("C:/temp/nodeselected", { recursive: true });
    const picked = pickPage();
    if (!picked) { console.error("没有找到含图元的图纸页"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}  页面=${picked.pg.Title}  图元=${picked.ids.length}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "ns-" + Date.now());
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

        // 宿主消息旁路：把 postToHost 发出去的东西接住（headless 里没有 WebView2）
        await ev(`(() => {
            window.__msgs = [];
            window.chrome = window.chrome || {};
            window.chrome.webview = { postMessage: (s) => { try { window.__msgs.push(JSON.parse(s)); } catch (e) { } } };
            return 1;
        })()`);

        await ev(`window.loadDiagram(${JSON.stringify(picked.pg.JsonContent)})`);
        await sleep(1600);

        let p = 0, f = 0;
        const ok = (name, cond, extra) => {
            console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
            cond ? p++ : f++;
        };

        // ── 两条上报路径逐图元跑一遍 ──
        const ids = await ev(`window.graph.getNodes().map(c => c.id)`);
        const bad = [];
        const missing = [];
        let checked = 0;
        for (const id of (ids || []).slice(0, 12)) {
            for (const fn of ["emitCellSelection", "notifyWpfNodeUpdated"]) {
                const got = await ev(`(() => {
                    window.__msgs = [];
                    const c = window.graph.getCellById(${JSON.stringify(id)});
                    if (!c || typeof window.${fn} !== "function") return null;
                    window.${fn}(c);
                    const m = (window.__msgs || []).find(x => x && x.type === "nodeSelected" && x.id);
                    if (!m) return null;
                    const p = c.getPosition();
                    return {
                        id: m.id, fn: "${fn}",
                        posX: m.posX, posY: m.posY,
                        wantX: Math.round(p.x * 100) / 100, wantY: Math.round(p.y * 100) / 100,
                        width: m.width, height: m.height,
                    };
                })()`);
                if (!got) continue;
                checked++;
                if (typeof got.posX !== "number" || typeof got.posY !== "number") missing.push(`${got.fn}(${got.id})`);
                else if (got.posX !== got.wantX || got.posY !== got.wantY) bad.push(`${got.fn}(${got.id}) 载荷 ${got.posX},${got.posY} ≠ 实际 ${got.wantX},${got.wantY}`);
            }
        }

        ok("★★ 每条 nodeSelected 载荷都带 posX/posY（缺失 = 宿主记成 0,0，元件被搬回原点）",
            checked > 0 && missing.length === 0, missing.length ? "缺字段: " + missing.slice(0, 5).join(", ") : `核对了 ${checked} 条`);
        ok("★★ 载荷里的坐标与 cell.getPosition() 完全一致（不是兜底 0）",
            bad.length === 0, bad.slice(0, 3).join(" | ") || "全部一致");

        // ── 连接点代号 → 端口标签；插头号一个字都不许动 ──
        const pinCheck = await ev(`(() => {
            const cells = window.graph.getNodes().filter(c => /^PLC_Distributed_(DI|DQ)$/.test(((c.getData() || {}).symbolType) || ""));
            if (!cells.length) return { skipped: true };
            const c = cells[0];
            const before = c.getAttrByPath("pinText/text");
            const beforeAddr = c.getAttrByPath("addrText/text");
            c.portProp("IN", "attrs/text/text", "I9.9");
            try { c.portProp("OUT", "attrs/text/text", "Q9.9"); } catch (e) { }
            window.updateCellPortNames(c.id, JSON.stringify([{ id: c.getPorts()[0].id, name: "I9.9" }]));
            return {
                pinBefore: before, pinAfter: c.getAttrByPath("pinText/text"),
                addrBefore: beforeAddr, addrAfter: c.getAttrByPath("addrText/text"),
            };
        })()`);
        if (pinCheck && !pinCheck.skipped) {
            ok("★★ 改连接点代号后插头号 pinText 不变（连接点代号 ≠ 插头号，2026-11-14 订正语义）",
                pinCheck.pinBefore === pinCheck.pinAfter,
                `before=${pinCheck.pinBefore} after=${pinCheck.pinAfter}`);
            ok("★ 也不从端口名反写 addrText（通道地址由 9.plc.js 通道分配维护）",
                pinCheck.addrBefore === pinCheck.addrAfter,
                `before=${pinCheck.addrBefore} after=${pinCheck.addrAfter}`);
        } else {
            console.log("  - 本页没有分布式 PLC IO，跳过「代号不影响插头号」两条");
        }

        // ── PLC 插头号：只有 PLC IO 才有，且只写 pinText（不碰连接点代号） ──
        const plug = await ev(`(() => {
            const nodes = window.graph.getNodes();
            const typeOf = (c) => String(((c.getData() || {}).symbolType) || "");
            const io = nodes.find((c) => /^PLC_Distributed_(DI|DQ|AI|AQ)$/.test(typeOf(c)));
            const plain = nodes.find((c) => typeOf(c) && !/^PLC_/.test(typeOf(c)));
            const out = {};
            if (io) {
                const port0 = (io.getPorts() || [])[0] || {};
                const portText = (port0.attrs || {}).text && (port0.attrs.text || {}).text;
                const r = window.setPlcPlugNumber(io.id, "X20:8");
                const info = window.getCellDisplayInfo(io.id) || {};
                out.io = {
                    type: typeOf(io),
                    isPlcIo: window.plcPlugInfo(io).isPlcIo,
                    setOk: !!(r && r.ok), want: r && r.value,
                    afterPin: io.getAttrByPath("pinText/text"),
                    portBefore: portText,
                    portAfter: ((((io.getPorts() || [])[0] || {}).attrs || {}).text || {}).text,
                    dispIsPlcIo: info.isPlcIo, dispPlug: info.plugNumber,
                };
            }
            if (plain) {
                const r = window.setPlcPlugNumber(plain.id, "X99:1");
                out.plain = {
                    type: typeOf(plain),
                    isPlcIo: window.plcPlugInfo(plain).isPlcIo,
                    setOk: !!(r && r.ok),
                    dispIsPlcIo: (window.getCellDisplayInfo(plain.id) || {}).isPlcIo,
                };
            }
            return out;
        })()`);

        if (plug && plug.io) {
            ok("★ PLC IO 被识别为「有插头号」（弹窗才显示该编辑项）", plug.io.isPlcIo === true, plug.io.type);
            ok("★ 改写插头号写法归一：X20:8 → -X20:8", plug.io.afterPin === "-X20:8", `实际=${plug.io.afterPin}`);
            ok("★★ 改插头号**不碰连接点代号**（端口标签 = PLC 地址）",
                plug.io.portBefore === plug.io.portAfter, `端口标签 ${plug.io.portBefore} → ${plug.io.portAfter}`);
            ok("★ getCellDisplayInfo 带 isPlcIo/plugNumber（放置弹窗靠它回显）",
                plug.io.dispIsPlcIo === true && plug.io.dispPlug === "-X20:8",
                `isPlcIo=${plug.io.dispIsPlcIo} plug=${plug.io.dispPlug}`);
        } else {
            console.log("  - 本页没有分布式 PLC IO，跳过插头号 3 条");
        }
        if (plug && plug.plain) {
            ok("★★ 普通元件没有插头号：isPlcIo=false 且写入被拒（其他元件不显示该字段）",
                plug.plain.isPlcIo === false && plug.plain.setOk === false &&
                plug.plain.dispIsPlcIo !== true,
                `${plug.plain.type} isPlcIo=${plug.plain.isPlcIo} setOk=${plug.plain.setOk}`);
        }

        console.log(`\n结果：${p} PASS / ${f} FAIL`);
        return f;
    } finally {
        try { child.kill(); } catch { }
    }
}

main().then((f) => process.exit(f ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
