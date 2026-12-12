#!/usr/bin/env node
// ============================================================
// probe-live-power-page.mjs —— 「总电源分配」页在运行模式下是否真的高亮
//
//   用户 2026-10-27 报障：「页7不高亮」。
//   本探针把"运行模式 + 画布重绘"这条链完整跑一遍并打印内部量：
//     · __runMode / __liveAllowed() / __manual.qf（总闸聚合值）
//     · QF0 的 data.closed / __isConducting
//     · __propagatePower() 的 sources（=0 就是"整页无电"的判据）与 dead 电位
//     · cell-live-energized / wire-live 的实际容器数量（像素级着色只看 class）
//
//   用法：node probe-live-power-page.mjs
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
    // ★ 2026-10-28：工程/页号会随用户改图变化，不再按标题硬找 ——
    //   跨工程挑"同时有 3P 断路器 + ≥2 个电位连接点"的那一页（电源分配页的稳定特征）。
    const { listProjects } = await import("./probe-project.mjs");
    let proj = null, pg = null;
    for (const it of listProjects()) {
        for (const p of it.proj.Pages || []) {
            let j; try { j = JSON.parse(p.JsonContent || "{}"); } catch { continue; }
            const cells = j.cells || [];
            const br = cells.filter((c) => /Breaker_3P/i.test((c.data || {}).symbolType || "")).length;
            const pots = cells.filter((c) => /^Potential_(Definition|Connection)_Point$/i.test((c.data || {}).symbolType || "")).length;
            if (br >= 1 && pots >= 2) { proj = it.proj; pg = p; break; }
        }
        if (pg) break;
    }
    if (!pg) {
        proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
        pg = (proj.Pages || [])[6];
    }
    console.log(`工程=${proj.ProjectName}   页面=${pg.Title}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "livepower-" + Date.now());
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

        await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
        await sleep(1600);

        // ── A. 页内开关与总闸聚合值 ───────────────────────────────────────
        const sw = await ev(`(() => {
            const nodes = window.graph.getNodes();
            const qfs = nodes.filter(n => /Breaker|QS_|Fuse/i.test(String((n.getData()||{}).symbolType||"")));
            return {
                count: qfs.length,
                items: qfs.map(n => ({ id: n.id, t: String((n.getData()||{}).symbolType||""),
                                       closed: (n.getData()||{}).closed,
                                       conducting: window.__isConducting ? window.__isConducting(n) : null })),
                manualQf: window.__manual ? window.__manual.qf : null,
            };
        })()`);
        console.log(`  开关 ${sw.count} 个：${JSON.stringify(sw.items)}  __manual.qf=${sw.manualQf}`);
        ok("A1 页内断路器 data.closed 为合闸", sw.count > 0 && sw.items.every((x) => x.closed !== false),
            JSON.stringify(sw.items.map((x) => `${x.t}:closed=${x.closed}`)));
        ok("A2 断路器 __isConducting=true", sw.items.every((x) => x.conducting !== false),
            JSON.stringify(sw.items.map((x) => x.conducting)));

        // ── B. 电源种子（sources=0 ⇒ 整页必然不亮） ──────────────────────
        const pw = await ev(`(() => {
            const r = window.__propagatePower();
            return { sources: r.sources, dead: Array.from(r.dead || []),
                     liveNodes: r.liveNodes ? r.liveNodes.size : -1,
                     liveEdges: r.liveEdges ? r.liveEdges.size : -1 };
        })()`);
        console.log(`  __propagatePower ⇒ ${JSON.stringify(pw)}`);
        ok("B1 页 7 存在电源种子（sources > 0）", pw && pw.sources > 0, `sources=${pw && pw.sources} dead=${JSON.stringify(pw && pw.dead)}`);
        ok("B2 无失效电位（dead 为空）", pw && pw.dead.length === 0, JSON.stringify(pw && pw.dead));

        // ── C. 运行模式重绘（宿主真实入口） ─────────────────────────────
        const paint = await ev(`(() => {
            // ★ 只切模式，**不手工调 applyManualState** —— 复刻宿主真实路径：
            //   图纸打开/切运行模式后应该自己亮（旧实现没有任何触发点 ⇒ 用户判"整页不流动"）。
            window.setRunMode(true);
            window.__plcLive = true;
            const ret = { auto: true };
            const cls = { pot: 0, live: 0, wire: 0, btn: 0 };
            window.graph.getNodes().forEach(n => {
                const v = window.graph.findViewByCell(n);
                const c = v && v.container ? String(v.container.getAttribute("class") || "") : "";
                if (/cell-potential/.test(c)) cls.pot++;
                if (/cell-live-energized/.test(c)) cls.live++;
            });
            window.graph.getEdges().forEach(e => {
                const v = window.graph.findViewByCell(e);
                const c = v && v.container ? String(v.container.getAttribute("class") || "") : "";
                if (/wire-live/.test(c)) cls.wire++;
            });
            return { ret, cls, manualQf: window.__manual.qf, runMode: window.__runMode,
                     liveAllowed: window.__liveAllowed ? window.__liveAllowed() : null };
        })()`);
        console.log(`  applyManualState ⇒ ${JSON.stringify(paint.ret)}  class=${JSON.stringify(paint.cls)}`);
        ok("C1 运行模式允许通电（__liveAllowed = true）", paint.liveAllowed === true, String(paint.liveAllowed));
        ok("C2 电源侧元件被点亮（cell-live-energized > 0）", paint.cls.live > 0, `live=${paint.cls.live} pot=${paint.cls.pot}`);
        ok("C3 有导线被点亮（wire-live > 0）", paint.cls.wire > 0, `wire=${paint.cls.wire}`);

        // ── D. QF0 分闸 → 合闸 往返（回归：分闸后恢复不了高亮） ─────────
        const round = await ev(`(() => {
            const qf = window.graph.getNodes().find(n => /Breaker_3P/i.test(String((n.getData()||{}).symbolType||"")));
            if (!qf) return { ok: false, why: "无 QF" };
            window.setSwitchClosed(String(qf.id), false);
            const afterOpen = { sources: window.__propagatePower().sources, qf: window.__manual.qf };
            window.setSwitchClosed(String(qf.id), true);
            const afterClose = { sources: window.__propagatePower().sources, qf: window.__manual.qf };
            window.applyManualState();
            let live = 0, wire = 0;
            window.graph.getNodes().forEach(n => {
                const v = window.graph.findViewByCell(n);
                if (v && v.container && /cell-live-energized/.test(String(v.container.getAttribute("class") || ""))) live++;
            });
            window.graph.getEdges().forEach(e => {
                const v = window.graph.findViewByCell(e);
                if (v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || ""))) wire++;
            });
            return { ok: true, afterOpen, afterClose, live, wire, gates: JSON.stringify(window.__switchGates || {}) };
        })()`);
        console.log(`  分/合闸往返 ⇒ ${JSON.stringify(round)}`);
        ok("D1 分闸后 sources 仍 > 0（进线侧电网仍带电）", round.ok && round.afterOpen.sources > 0,
            `sources=${round.afterOpen && round.afterOpen.sources}`);
        ok("D2 重新合闸后恢复高亮", round.ok && round.afterClose.qf === true && round.live > 0 && round.wire > 0,
            `qf=${round.afterClose && round.afterClose.qf} live=${round.live} wire=${round.wire}`);

        // ── E. 端口圆点可见性（用户报障：拐点/电位定义点/母线定义出现圆圈） ──
        const dots = await ev(`(() => {
            const types = ["Corner", "Busbar_WE", "TNode", "Potential_Definition_Point", "Potential_Connection_Point"];
            const out = [];
            types.forEach(t => {
                const n = window.graph.getNodes().find(x => String((x.getData()||{}).symbolType||"") === t);
                if (!n) { out.push({ t, skip: true }); return; }
                const v = window.graph.findViewByCell(n);
                if (!v || !v.container) { out.push({ t, skip: "noView" }); return; }
                const rows = [];
                v.container.querySelectorAll(".x6-port").forEach(pr => {
                    const c = pr.querySelector("circle");
                    if (!c) { rows.push({ noCircle: true }); return; }
                    const cs = getComputedStyle(c);
                    rows.push({
                        r: c.getAttribute("r"),
                        stroke: cs.stroke, fill: cs.fill,
                        sw: cs.strokeWidth, vis: cs.visibility, op: cs.opacity,
                        // 可见判据：纯字符串比较（模板字符串里写正则容易被二次转义坑）
                        shown: (() => {
                            const sw = parseFloat(cs.strokeWidth) || 0;
                            const st = String(cs.stroke || ""), fl = String(cs.fill || "");
                            const stInvisible = st === "none" || st.indexOf("rgba(0, 0, 0, 0") === 0 || st === "transparent";
                            const flInvisible = fl === "none" || fl === "transparent" || fl.indexOf("rgba(0, 0, 0, 0") === 0;
                            return cs.visibility !== "hidden" && Number(cs.opacity) > 0.01
                                && ((sw > 0 && !stInvisible) || !flInvisible);
                        })(),
                    });
                });
                out.push({ t, cls: String(v.container.getAttribute("class") || ""), rows });
            });
            return out;
        })()`);
        console.log("  端口圆点：" + JSON.stringify(dots));
        const visible = (dots || []).filter((d) => !d.skip && (d.rows || []).some((r) => r.shown));
        ok("E1 连接件/母线/电位点的端口圆点不可见（只留命中区）",
            visible.length === 0, visible.map((d) => d.t + ":" + JSON.stringify(d.rows)).join(" | "));

        // ── D2. N/PE 网络逐段诊断（哪一段没亮、接在谁身上） ──
        const net = await ev(`(() => {
            const g = window.graph;
            const pot = (n) => String(((n.getData && n.getData()) || {}).label || "").toUpperCase();
            const type = (n) => String(((n.getData && n.getData()) || {}).symbolType || "");
            const rows = [];
            ["N", "PE"].forEach(target => {
                const seeds = g.getNodes().filter(n => /Potential_(Definition|Connection)_Point|Busbar|InterruptionPoint/i.test(type(n)) && pot(n) === target);
                seeds.forEach(sd => {
                    (g.getConnectedEdges(sd) || []).forEach(e => {
                        const other = String(e.getSourceCellId()) === String(sd.id) ? e.getTargetCell() : e.getSourceCell();
                        const v = g.findViewByCell(e);
                        rows.push({ net: target, from: type(sd) + ":" + pot(sd),
                                    edgePot: String((e.getData() || {}).potential || "-"),
                                    to: other ? type(other) + ":" + pot(other) : "(none)",
                                    live: !!(v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || ""))) });
                    });
                });
            });
            return rows;
        })()`);
        console.log("  N/PE 逐段：" + JSON.stringify(net));
        // ── F. N / PE 回流干线也要流动（用户报障：n线不流动、pe不流动） ──
        const ret = await ev(`(() => {
            const out = [];
            window.graph.getEdges().forEach(e => {
                const p = String((e.getData() || {}).potential || "").toUpperCase();
                if (!/^(N|PE)$/.test(p)) return;
                const v = window.graph.findViewByCell(e);
                const cls = v && v.container ? String(v.container.getAttribute("class") || "") : "";
                out.push({ pot: p, live: /wire-live/.test(cls) });
            });
            return out;
        })()`);
        console.log("  N/PE 导线：" + JSON.stringify(ret));
        ok("F1 N / PE 回流干线也参与通电着色（不是只有静态电位色）",
            (ret || []).length > 0 && (ret || []).every((x) => x.live),
            (ret || []).map((x) => `${x.pot}:${x.live ? "✓" : "✗"}`).join(" "));

        // ── G. 设备标识符改名（用户报障：修改 QF0 设备标识符无法保存） ──
        const ren = await ev(`(() => {
            const c = window.graph.getCellById("qf0");
            if (!c) return { ok: false, why: "no qf0" };
            const oldLabel = String((c.getData() || {}).label || "");
            window.updateCellLabel("qf0", "QF9");
            const d = c.getData() || {}, a = c.getAttrs() || {};
            const json = window.graph.toJSON();
            const saved = (json.cells || []).find(x => String(x.id) === "qf0") || {};
            const labelText = saved.attrs && saved.attrs.label ? String(saved.attrs.label.text || "") : null;
            const dataLabel = String(d.label || "");   // ★ 必须在还原前取：d 是活对象，还原后就变回去了
            window.updateCellLabel("qf0", oldLabel);   // 还原
            const back = String((c.getData() || {}).label || "");
            return { ok: true, oldLabel,
                     dataLabel,
                     attrText: a.label ? String(a.label.text || "") : null,
                     jsonLabel: String((saved.data || {}).label || ""),
                     labelText, back };
        })()`);
        console.log("  改设备标识符：" + JSON.stringify(ren));
        ok("G1 updateCellLabel 落 data.label（存档可见）",
            ren.ok && ren.dataLabel === "QF9" && ren.jsonLabel === "QF9", JSON.stringify(ren));
        ok("G2 图面文字 label.text 同步", ren.ok && ren.attrText === "QF9" && ren.labelText === "QF9", `attr=${ren.attrText}`);

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
