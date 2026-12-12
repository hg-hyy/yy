#!/usr/bin/env node
// ============================================================
// probe-plc-connpoint.mjs —— 分布式 PLC IO「连接点代号压端口」复现探针
//
//   用户报障（2026-11-14）：
//     「端口底部有个 I0.4，这个位置应该是连接点代号的位置，-X10:6 被端口遮挡」；
//     补充：「输出同样修改，连接点代号在端口顶部」。
//
//   本探针不改任何代码，只做两件事：
//     1) 在真实 Chromium 里 loadDiagram 一页含 PLC_Distributed_DI/DQ 的图纸；
//     2) 把该节点每个 <text> 的文本 + 相对节点原点的 bbox 全量 dump 出来，并截图。
//   ⇒ 用坐标而不是肉眼判断「谁的 y 和端口撞了、谁盖住谁」。
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";
import { listProjects } from "./probe-project.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const OUT = "C:/temp/plc-connpoint";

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

/** 找一页同时含分布式 DI 与 DQ 的图纸 */
function pickPage() {
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j; try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const cells = j.cells || [];
            const T = (c) => String((c.data || {}).symbolType || "");
            const di = cells.find((c) => T(c) === "PLC_Distributed_DI");
            const dq = cells.find((c) => T(c) === "PLC_Distributed_DQ");
            if (di && dq) return { proj, pg, di: String(di.id), dq: String(dq.id) };
        }
    }
    return null;
}

async function main() {
    mkdirSync(OUT, { recursive: true });
    const picked = pickPage();
    if (!picked) { console.error("没找到同时含 PLC_Distributed_DI/DQ 的页"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}  页面=${picked.pg.Title}`);
    console.log(`  DI=${picked.di}   DQ=${picked.dq}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "plccp-" + Date.now());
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
            if (r?.exceptionDetails) console.error("  [页面异常]", (r.exceptionDetails.exception?.description || "").slice(0, 400));
            return r?.result?.value;
        };
        for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }

        await ev(`window.loadDiagram(${JSON.stringify(picked.pg.JsonContent)})`);
        await sleep(1600);

        // ★ 2026-11-14 用户定版版面：工作区不一定有模拟量 IO，这里**现场造**一个 AI + 一个 AQ。
        //   只存在于本探针的内存图里（不保存、不写回工程），用于验证双端口版面：
        //   两个端口 → 两个插头号（不同）→ 两个连接点代号（相同）→ 一个功能文本。
        const made = JSON.parse(await ev(`(() => {
            const out = {};
            try {
                window.__suppressPlacementAutoConnect = true;
                if (typeof window.createComponentAt !== "function") { out.error = "no createComponentAt"; }
                else {
                    ["PLC_Distributed_AI", "PLC_Distributed_AQ"].forEach((t, i) => {
                        const c = window.createComponentAt(t, 80 + i * 160, 80);
                        out[t] = c && c.id ? c.id : null;
                    });
                }
            } catch (e) { out.error = String((e && e.message) || e); }
            return JSON.stringify(out);
        })()`) || "{}");
        if (made.error) console.log(`  [造模拟量节点失败] ${made.error}`);
        await sleep(900);

        // 每个文字相对节点原点的坐标（含 anchor / font-size），端口中心也一并取
        const dumpExpr = (id) => `(() => {
            const cell = window.graph.getCellById(${JSON.stringify(id)});
            if (!cell) return null;
            const view = window.graph.findViewByCell(cell);
            if (!view || !view.container) return null;
            const node = view.container.querySelector(".x6-node") || view.container;
            const nr = node.getBoundingClientRect();
            const scale = nr.width / (cell.getSize().width || 1);
            const texts = [];
            node.querySelectorAll("text").forEach(t => {
                const r = t.getBoundingClientRect();
                texts.push({
                    txt: (t.textContent || "").trim(),
                    cls: String(t.getAttribute("class") || ""),
                    x: +(((r.left + r.width / 2) - nr.left) / scale).toFixed(2),
                    y: +(((r.top + r.height / 2) - nr.top) / scale).toFixed(2),
                    w: +(r.width / scale).toFixed(2),
                    h: +(r.height / scale).toFixed(2),
                    fs: t.getAttribute("font-size") || (t.style && t.style.fontSize) || "",
                    anchor: t.getAttribute("text-anchor") || "",
                    fill: getComputedStyle(t).fill,
                    opacity: getComputedStyle(t).opacity,
                    display: getComputedStyle(t).display,
                });
            });
            const ports = (cell.getPorts() || []).map(p => {
                const g = node.querySelector('[port="' + p.id + '"]') || node.querySelector('[port-group="' + (p.group || "") + '"]');
                const r = g ? g.getBoundingClientRect() : null;
                return {
                    id: p.id, group: p.group,
                    text: String((((p.attrs || {}).text || {}).text) || ""),
                    r: +Number((((p.attrs || {}).circle || {}).r) ?? NaN).toFixed(2),
                    label: p.label && p.label.position ? p.label.position.name + JSON.stringify(p.label.position.args || {}) : "",
                    cx: r ? +(((r.left + r.width / 2) - nr.left) / scale).toFixed(2) : null,
                    cy: r ? +(((r.top + r.height / 2) - nr.top) / scale).toFixed(2) : null,
                };
            });
            const d = cell.getData() || {};
            return {
                size: cell.getSize(), type: d.symbolType, texts, ports,
                // 功能文本的真源值（空值时不渲染 ⇒ 颜色断言要能区分"没写"和"写错了"）
                funcText: (cell.getAttrByPath && (cell.getAttrByPath("funcText/text") || "")) || "",
            };
        })()`;

        const di = await ev(dumpExpr(picked.di));
        const dq = await ev(dumpExpr(picked.dq));
        const ai = made.PLC_Distributed_AI ? await ev(dumpExpr(made.PLC_Distributed_AI)) : null;
        const aq = made.PLC_Distributed_AQ ? await ev(dumpExpr(made.PLC_Distributed_AQ)) : null;
        console.log("\n===== DI =====");
        console.log(JSON.stringify(di, null, 2));
        console.log("\n===== DQ =====");
        console.log(JSON.stringify(dq, null, 2));
        if (ai) { console.log("\n===== AI ====="); console.log(JSON.stringify(ai, null, 2)); }
        if (aq) { console.log("\n===== AQ ====="); console.log(JSON.stringify(aq, null, 2)); }

        // 截图：把节点分别放大截出来（模拟量是现场造的，也截，方便肉眼复核双端口版面）
        const shots = [["di", picked.di], ["dq", picked.dq]];
        if (made.PLC_Distributed_AI) shots.push(["ai", made.PLC_Distributed_AI]);
        if (made.PLC_Distributed_AQ) shots.push(["aq", made.PLC_Distributed_AQ]);
        for (const [name, id] of shots) {
            const box = await ev(`(() => {
                const cell = window.graph.getCellById(${JSON.stringify(id)});
                const v = cell && window.graph.findViewByCell(cell);
                if (!v || !v.container) return null;
                const n = v.container.querySelector(".x6-node") || v.container;
                const r = n.getBoundingClientRect();
                return { x: r.left - 40, y: r.top - 40, width: r.width + 80, height: r.height + 80 };
            })()`);
            if (!box) continue;
            await ev(`(() => { const c = window.graph.getCellById(${JSON.stringify(id)}); window.graph.zoomTo(3); if (window.graph.centerCell) window.graph.centerCell(c); return 0; })()`);
            await sleep(400);
            const box2 = await ev(`(() => {
                const cell = window.graph.getCellById(${JSON.stringify(id)});
                const v = cell && window.graph.findViewByCell(cell);
                if (!v || !v.container) return null;
                const n = v.container.querySelector(".x6-node") || v.container;
                const r = n.getBoundingClientRect();
                return { x: Math.max(0, r.left - 40), y: Math.max(0, r.top - 40), width: r.width + 80, height: r.height + 80 };
            })()`);
            const shot = await cdp.send("Page.captureScreenshot", {
                format: "png",
                clip: { ...box2, scale: 2 },
                captureBeyondViewport: true,
            }, sessionId);
            writeFileSync(resolve(OUT, name + ".png"), Buffer.from(shot.data, "base64"));
            await ev(`window.graph.zoomTo(1); 0`);
            await sleep(300);
        }
        console.log(`\n截图输出：${shots.map(([n]) => `${OUT}/${n}.png`).join("  ")}`);

        // ───────── 断言：用坐标证明「代号不再被端口咬、也没有第二份文字叠着」 ─────────
        let p = 0, f = 0;
        const ok = (name, cond, extra) => {
            console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
            cond ? p++ : f++;
        };
        const visible = (x) => (x.texts || []).filter((t) => t.display !== "none" && t.w > 0 && t.txt);
        // 三色分工的实测值（用户 2026-11-14 定版：代号绿 / 功能文本粉）
        const GREEN = "rgb(16, 185, 129)", PINK = "rgb(244, 114, 182)";
        // 连接点代号丝印：以 "-" 开头的短文本，且不是位号（"-A1/11.1" 含 "/"）。
        // ★ 不再死认 "-X10:x" 形式 —— 代号是可编辑的用户数据（有人会把插头改成 -I/-S 系列），
        //   断言该盯的是**位置**（贴在端口内侧第一行），不是代号的具体写法。
        const pinOf = (x, port) => visible(x)
            .filter((t) => t.txt.charAt(0) === "-" && t.txt.indexOf("/") < 0)
            .sort((a, b) => Math.abs(a.y - ((port && port.cy) || 0)) - Math.abs(b.y - ((port && port.cy) || 0)))[0];
        const overlaps = (a, b) => {
            const ix = Math.min(a.x + a.w / 2, b.x + b.w / 2) - Math.max(a.x - a.w / 2, b.x - b.w / 2);
            const iy = Math.min(a.y + a.h / 2, b.y + b.h / 2) - Math.max(a.y - a.h / 2, b.y - b.h / 2);
            return ix > 0.3 && iy > 0.3;
        };

        if (di && dq) {
            const diPort = (di.ports || [])[0] || {}, dqPort = (dq.ports || [])[0] || {};
            const diPin = pinOf(di, diPort), dqPin = pinOf(dq, dqPort);
            ok("DI 找到连接点代号丝印", !!diPin, diPin && diPin.txt);
            ok("DQ 找到连接点代号丝印", !!dqPin, dqPin && dqPin.txt);
            // ★ 数据侧体检（不计入代码回归）：代号若被写成「-I0.0」这种"负号 + 纯地址"，
            //   说明历史上被属性弹窗把端口标签（通道地址）回写进了丝印 —— 真代号已丢失，
            //   只能由用户在属性弹窗里重设一次。代码侧已加闸门（见 verify-plc-io-layout.js）。
            [["DI", diPin], ["DQ", dqPin]].forEach(([nm, t]) => {
                if (t && /^-[IQAM]\d+(\.\d+)?$/i.test(t.txt)) {
                    console.log(`  ! ${nm} 代号 "${t.txt}" 像被历史逻辑写坏的地址（请重设连接点代号；代码侧已加闸门）`);
                }
            });
            ok("★ DI 代号在端口下方且让开一个字号（端口圆不再咬掉中间的字符）",
                !!diPin && diPin.y - diPort.cy >= 3, `pinY=${diPin && diPin.y} portY=${diPort.cy}`);
            ok("★ DQ 代号在端口上方且让开一个字号",
                !!dqPin && dqPort.cy - dqPin.y >= 3, `pinY=${dqPin && dqPin.y} portY=${dqPort.cy}`);
            ok("★ 端口标签不再额外绘制（画出来就是第二份代号/地址 ⇒ 旧版糊成 \"610.0\"）",
                (di.texts || []).filter((t) => t.cls && /x6-port-label/.test(t.cls)).every((t) => t.display === "none") &&
                (dq.texts || []).filter((t) => t.cls && /x6-port-label/.test(t.cls)).every((t) => t.display === "none"));

            // ★ 用户 2026-11-14 定版：分布式 PLC IO 端口圆半径 = 2（全局真源仍 0.5）
            ok("★ DI 端口圆半径为 2（符号级 portCircleR 生效）", diPort.r === 2, `r=${diPort.r}`);
            ok("★ DQ 端口圆半径为 2（符号级 portCircleR 生效）", dqPort.r === 2, `r=${dqPort.r}`);
            ok("★ 放大到 r=2 后代号仍不被圆点咬住（留净距 ≥ 0.5）",
                !!diPin && (diPin.y - diPort.cy) - diPort.r - diPin.h / 2 >= 0.5 &&
                !!dqPin && (dqPort.cy - dqPin.y) - dqPort.r - dqPin.h / 2 >= 0.5,
                `DI 净距=${diPin && +((diPin.y - diPort.cy) - diPort.r - diPin.h / 2).toFixed(2)} ` +
                `DQ 净距=${dqPin && +((dqPort.cy - dqPin.y) - dqPort.r - dqPin.h / 2).toFixed(2)}`);

            [["DI", di], ["DQ", dq]].forEach(([nm, x]) => {
                const vis = visible(x);
                const bad = [];
                for (let i = 0; i < vis.length; i++) {
                    for (let j = i + 1; j < vis.length; j++) {
                        if (overlaps(vis[i], vis[j])) bad.push(`${vis[i].txt}×${vis[j].txt}`);
                    }
                }
                ok(`★ ${nm} 可见文字两两不重叠（版面不再糊成一团）`, bad.length === 0, bad.join(" / ") || "无重叠");
                // ★ 老图纸的 attrs 里存的是旧色（功能文本 #CBD5E1、DQ 代号 #FACC15），
                //   normalizeDistributedIoLayout 必须把配色也归一 —— 否则同一张图里
                //   "新放的粉色、老的是灰白"，看着像两种符号。
                ok(`★ ${nm} 旧实例配色已归一（连接点代号绿 / 功能文本粉）`,
                    vis.some((t) => t.fill === GREEN) &&
                    (String(x.funcText || "").trim() === "" || vis.some((t) => t.fill === PINK)),
                    `绿=${vis.filter((t) => t.fill === GREEN).map((t) => t.txt).join(",") || "无"} ` +
                    `粉=${vis.filter((t) => t.fill === PINK).map((t) => t.txt).join(",") || `无（功能文本为空：'${x.funcText || ""}'）`}`);
            });
        }

        // ───── 模拟量双端口（用户 2026-11-14 定版） ─────
        //   约定：两个端口 / 两个插头号（不同）/ 两个连接点代号（相同）/ 功能文本一个；
        //         输入方向同数字量，输出与输入相反。
        const findRe = (x, re) => visible(x).filter((t) => re.test(t.txt));
        if (ai && aq) {
            [["AI", ai, /^AIW\d+$/], ["AQ", aq, /^AQW\d+$/]].forEach(([nm, x, codeRe]) => {
                const isInput = nm === "AI";
                const pins = findRe(x, /^-X10:\d+$/).sort((a, b) => a.x - b.x);
                const codes = findRe(x, codeRe).sort((a, b) => a.x - b.x);
                const funcs = findRe(x, /^温度传感器$/);
                const ports = (x.ports || []).slice().sort((a, b) => (a.cx || 0) - (b.cx || 0));
                const pinY = pins[0] && pins[0].y, codeY = codes[0] && codes[0].y, funcY = funcs[0] && funcs[0].y;

                ok(`${nm} 有两个端口且同高横向分开`,
                    ports.length === 2 && Math.abs(ports[0].cy - ports[1].cy) < 1 && Math.abs(ports[0].cx - ports[1].cx) > 10,
                    ports.map((p) => `${p.cx},${p.cy}`).join(" | "));
                ok(`${nm} 插头号两个、**互不相同**、同一行`,
                    pins.length === 2 && pins[0].txt !== pins[1].txt && Math.abs(pins[0].y - pins[1].y) < 1.5,
                    pins.map((t) => `${t.txt}@${t.x}`).join(" | "));
                ok(`${nm} 连接点代号两个、**内容相同**、同一行（同一通道两端子共用代号）`,
                    codes.length === 2 && codes[0].txt === codes[1].txt && Math.abs(codes[0].y - codes[1].y) < 1.5,
                    codes.map((t) => `${t.txt}@${t.x}`).join(" | "));
                ok(`${nm} 功能文本只有一个且跨两列居中`,
                    funcs.length === 1 && Math.abs(funcs[0].x - x.size.width / 2) < 3,
                    funcs.length ? `${funcs[0].txt}@${funcs[0].x}` : "没找到");
                ok(`★★ ${nm} 从上到下顺序${isInput ? "：端口 → 插头号 → 连接点代号 → 功能文本" : "与输入相反：功能文本 → 连接点代号 → 插头号 → 端口"}`,
                    isInput
                        ? (!!ports[0] && pinY > ports[0].cy && codeY > pinY && funcY > codeY)
                        : (!!ports[0] && funcY < codeY && codeY < pinY && pinY < ports[0].cy),
                    `port=${ports[0] && ports[0].cy} pin=${pinY} code=${codeY} func=${funcY}`);
                ok(`${nm} 连接点代号绿色、功能文本粉色（三色分工）`,
                    codes[0] && codes[0].fill === GREEN && funcs[0] && funcs[0].fill === PINK,
                    `code=${codes[0] && codes[0].fill} func=${funcs[0] && funcs[0].fill}`);

                const vis = visible(x);
                const bad = [];
                for (let i = 0; i < vis.length; i++) {
                    for (let j = i + 1; j < vis.length; j++) {
                        if (overlaps(vis[i], vis[j])) bad.push(`${vis[i].txt}×${vis[j].txt}`);
                    }
                }
                ok(`★ ${nm} 可见文字两两不重叠`, bad.length === 0, bad.join(" / ") || "无重叠");
            });
        } else {
            ok("模拟量节点已造出（AI / AQ）", false, "createComponentAt 不可用或造节点失败");
        }

        console.log(`\n结果：${p} PASS / ${f} FAIL`);
        return f;
    } finally {
        try { child.kill(); } catch { }
    }
}

main().then((f) => process.exit(f ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
