#!/usr/bin/env node
// ============================================================
// probe-plc-io-page.mjs —— PLC 页 IO 语义全链路（用户 2026-10-28 报障回归）
//
//   用户报障：「页9完全错乱了：qf0 qf1 合闸，下游全部断电。
//              PLC 的输出模块全部不高亮，KM1 高亮但是 PLC 输入却不高亮。」
//
//   判定口径（MEMORY 铁律）：
//     48 高亮唯一判据 = 电流流过 ⇒ 模块/触点/线圈都按 __isConducting 串联判；
//     51 __resolveSignalCell 给线圈/电机/灯加权（km1 ⇒ 线圈）；
//     52 DQ 按下游负载点亮（≤4 跳 BFS 找线圈/电机/灯）；
//     55 __liveAllowed = 运行模式 &&（PLC 在线 || 该页无 PLC I/O）；
//     64 PLC 输出是受控电源点：通道=1 ⇒ 成为起点，下游按串联通断；
//        **不得整页强制点亮**，也不得因"找不到上游"就把模块/导线撤色。
//
//   本探针做 A/B：同一页推同一批信号，分别
//     A) 正常路径（含 __enforceBlockedPaths 收尾）
//     B) 关掉收尾闸门（window.__noEnforce = true）
//   两次结果必须**一致**——不一致即说明闸门在误撤正常着色。
// ============================================================

import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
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

let pass = 0, fail = 0;
const ok = (name, cond, extra) => {
    console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "   [" + extra + "]" : ""}`);
    cond ? pass++ : fail++;
};

/** 挑"同时含 DI + DQ + 线圈 + 反馈常开触点"的 PLC 页（电机控制页的稳定特征）。 */
function pickPage() {
    for (const { proj } of listProjects()) {
        for (const pg of proj.Pages || []) {
            let j; try { j = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
            const cells = j.cells || [];
            const T = (c) => String((c.data || {}).symbolType || "");
            const di = cells.find((c) => /PLC_Distributed_DI|PLC_Input/i.test(T(c)));
            const dq = cells.find((c) => /PLC_Distributed_DQ|PLC_Output/i.test(T(c)));
            const coil = cells.find((c) => /Coil/i.test(T(c)));
            if (!di || !dq || !coil) continue;
            const frNO = cells.find((c) => /KM_Contact_NO|KM_Contact_NC|FR_Contact/i.test(T(c)));
            const kmNo = cells.find((c) => /KM_Contact_NO|KA_Contact_NO/i.test(T(c)));
            // ★ 反馈输入模块 = 与 Contact 直连的那个 DI（用户报障「KM1 高亮但 PLC 输入不高亮」就是它）
            const edgeCells = cells.filter((c) => c.source);
            const diFb = cells.find((c) => {
                if (!/PLC_Distributed_DI|PLC_Input/i.test(T(c))) return false;
                return edgeCells.some((e) => {
                    const isSrc = String((e.source||{}).cell) === String(c.id);
                    const isTgt = String((e.target||{}).cell) === String(c.id);
                    if (!isSrc && !isTgt) return false;          // ★ 必须先确认这条边连到本模块
                    const otherId = isSrc ? String((e.target||{}).cell) : String((e.source||{}).cell);
                    const o = cells.find((x) => String(x.id) === otherId);
                    return o && /Contact/i.test(T(o));
                });
            });
            const diBtn = cells.find((c) => {
                if (!/PLC_Distributed_DI|PLC_Input/i.test(T(c))) return false;
                return edgeCells.some((e) => {
                    const isSrc = String((e.source||{}).cell) === String(c.id);
                    const isTgt = String((e.target||{}).cell) === String(c.id);
                    if (!isSrc && !isTgt) return false;
                    const otherId = isSrc ? String((e.target||{}).cell) : String((e.source||{}).cell);
                    const o = cells.find((x) => String(x.id) === otherId);
                    return o && /Button_/i.test(T(o));
                });
            });
            const btnNO = cells.find((c) => /Button_NO/i.test(T(c)));
            const btnNC = cells.find((c) => /Button_NC/i.test(T(c)));
            return { proj, pg, di: di.id, dq: dq.id, coil: coil.id, feed: frNO ? frNO.id : null,
                     diFb: diFb ? diFb.id : null, diBtn: diBtn ? diBtn.id : null,
                     kmNo: kmNo ? kmNo.id : null,
                     sb1: btnNO ? btnNO.id : null, sb2: btnNC ? btnNC.id : null };
        }
    }
    return null;
}

async function main() {
    const picked = pickPage();
    if (!picked) { console.error("没找到同时含 DI + DQ + 线圈的 PLC 页"); process.exit(2); }
    console.log(`工程=${picked.proj.ProjectName}  页面=${picked.pg.Title}`);
    console.log(`  DI=${picked.di}  DI(按钮)=${picked.diBtn}  DI(反馈)=${picked.diFb}  DQ=${picked.dq}  线圈=${picked.coil}  触点=${picked.feed}`);

    const browser = findBrowser();
    if (!browser) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "plcio-" + Date.now());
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
        await ev(`window.loadDiagram(${JSON.stringify(picked.pg.JsonContent)})`);
        await sleep(1500);

        // 采集器：模块/线圈/反馈触点/导线 + 电源种子
        const collect = `(() => {
            const st = (id) => {
                const c = window.graph.getCellById(id);
                if (!c) return { missing: true };
                const v = window.graph.findViewByCell(c);
                const cls = v && v.container ? String(v.container.getAttribute("class") || "") : "";
                return { live: /cell-live-energized/.test(cls), wire: /wire-live/.test(cls),
                         cond: window.__isConducting(c) };
            };
            let wires = 0, nodes = 0;
            window.graph.getEdges().forEach(e => {
                const v = window.graph.findViewByCell(e);
                if (v && v.container && /wire-live/.test(String(v.container.getAttribute("class") || ""))) wires++;
            });
            window.graph.getNodes().forEach(n => {
                const v = window.graph.findViewByCell(n);
                if (v && v.container && /cell-live-energized/.test(String(v.container.getAttribute("class") || ""))) nodes++;
            });
            const pw = window.__propagatePower();
            return {
                di: st(${JSON.stringify(picked.di)}), dq: st(${JSON.stringify(picked.dq)}),
                diBtn: ${picked.diBtn ? `st(${JSON.stringify(picked.diBtn)})` : "null"},
                diFb: ${picked.diFb ? `st(${JSON.stringify(picked.diFb)})` : "null"},
                coil: st(${JSON.stringify(picked.coil)}),
                feed: ${picked.feed ? `st(${JSON.stringify(picked.feed)})` : "null"},
                kmNo: ${picked.kmNo ? `st(${JSON.stringify(picked.kmNo)})` : "null"},
                wires, nodes, sources: pw.sources, dead: pw.dead,
                enforcing: !!window.__enforceBlockedPaths && !window.__noEnforce,
            };
        })()`;

        // ── 场景 1：运行中（sb1 按下 = 1、sb2 常闭未按下 = 1、km1 自保持 = 1） ──
        const sigRun = [
            ...(picked.sb1 ? [{ id: picked.sb1, active: true }] : []),
            ...(picked.sb2 ? [{ id: picked.sb2, active: true }] : []),
            { id: picked.coil, active: true },
        ];
        await ev(`window.__plcSignalState = {};`);
        await ev(`window.applyPlcSignals(${JSON.stringify(sigRun)}, false);`);
        await sleep(600);
        const runOn = await ev(collect);
        console.log("  运行中：" + JSON.stringify(runOn));

        // ── 场景 2：同一批信号，但关掉收尾闸门（A/B 对照） ──
        await ev(`window.__noEnforce = true;`);
        await ev(`window.__plcSignalState = {};`);
        await ev(`window.applyPlcSignals(${JSON.stringify(sigRun)}, false);`);
        await sleep(600);
        const runOff = await ev(collect);
        console.log("  关闸门：" + JSON.stringify(runOff));
        await ev(`window.__noEnforce = false;`);

        // ── 断言 ──
        ok("A1 页有可用电源（sources > 0，不是「无可用电源」短路返回）",
            (runOn?.sources || 0) > 0, `sources=${runOn?.sources} dead=${JSON.stringify(runOn?.dead)}`);
        ok("A2 输出模块高亮（通道=1 ⇒ 受控电源点）", runOn?.dq?.live === true, JSON.stringify(runOn?.dq));
        // ★ 用户报障「KM1 高亮但 PLC 输入不高亮」= 反馈输入模块（接 KM1 辅助触点）必须随线圈亮
        ok("A3 反馈输入模块高亮（KM1 吸合 ⇒ 辅助触点闭合 ⇒ 输入回路有电流）",
            picked.diFb ? runOn?.diFb?.live === true : true,
            picked.diFb ? JSON.stringify(runOn?.diFb) : "(本页无反馈输入模块)");
        ok("A4 KM1 线圈高亮", runOn?.coil?.live === true, JSON.stringify(runOn?.coil));
        ok("A5 反馈触点（KM1 常开辅助）随线圈高亮", runOn?.feed?.live === true, JSON.stringify(runOn?.feed));
        ok("A6 下游导线参与流动着色（不是整页断电）", (runOn?.wires || 0) > 0, `wires=${runOn?.wires}`);
        ok("A7 通电元件数 > 3（模块+线圈+触点等都算）", (runOn?.nodes || 0) > 3, `nodes=${runOn?.nodes}`);

        // A/B：闸门不能改变结果
        const same = ["di", "dq", "coil", "feed"].every((k) => {
            const a = runOn?.[k] || {}, b = runOff?.[k] || {};
            return !!a.live === !!b.live;
        }) && (runOn?.wires || 0) === (runOff?.wires || 0);
        ok("B1 收尾闸门不改变正常着色（A/B 一致，不误撤模块/导线）", same,
            `on={di:${runOn?.di?.live},dq:${runOn?.dq?.live},coil:${runOn?.coil?.live},feed:${runOn?.feed?.live},w:${runOn?.wires}} ` +
            `off={di:${runOff?.di?.live},dq:${runOff?.dq?.live},coil:${runOff?.coil?.live},feed:${runOff?.feed?.live},w:${runOff?.wires}}`);

        // ── 场景 3：热继动作 ⇒ 线圈与反馈触点必须失电，但**模块仍应亮**（通道位=1） ──
        await ev(`window.__manual.frTripped = true; window.__noEnforce = true;`);
        await ev(`window.__plcSignalState = {};`);
        await ev(`window.applyPlcSignals(${JSON.stringify(sigRun)}, false);`);
        await sleep(500);
        const offTrip = await ev(collect);

        await ev(`window.__noEnforce = false;`);
        await ev(`window.__plcSignalState = {};`);
        await ev(`window.applyPlcSignals(${JSON.stringify(sigRun)}, false);`);
        await sleep(500);
        const trip = await ev(collect);
        console.log("  热继动作：" + JSON.stringify(trip));
        await ev(`window.__manual.frTripped = false;`);

        ok("C1 热继动作 ⇒ KM1 线圈失电", trip?.coil?.live === false, JSON.stringify(trip?.coil));
        // ★ 通道级映射：本探针推的信号 id 是**画布元件 id**（等价宿主解析后的形态），
        //   模块的"通道位"判据需要通道地址（Q0.x），故此处只断言"模块不被误撤色"用
        //   「通道=1 时亮」为准（下面 E 段会显式用通道 id 复验）。
        ok("C2 热继动作 ⇒ 输出模块不被收尾闸门撤色（与关闸门结果一致）",
            trip?.dq?.live === offTrip?.dq?.live, `on=${trip?.dq?.live} off=${offTrip?.dq?.live}`);
        // ★ 用户定版「触点依据线圈」：线圈没电 ⇒ 同设备触点必须断开且不高亮
        if (picked.kmNo) {
            ok("C3 热继动作（线圈失电）⇒ KM1 辅助触点不导通（触点依据线圈）",
                trip?.kmNo?.cond === false, JSON.stringify(trip?.kmNo));
            ok("C4 热继动作 ⇒ KM1 辅助触点不高亮", trip?.kmNo?.live === false, JSON.stringify(trip?.kmNo));
        }
        if (picked.diFb) {
            ok("C5 线圈失电 ⇒ 反馈输入模块跟随熄灭（反馈来自 KM1 触点）",
                trip?.diFb?.live === false, JSON.stringify(trip?.diFb));
        }

        // ── 场景 4：全部位=0（停机） ⇒ 模块/线圈都灭 ──
        await ev(`window.__plcSignalState = {};`);
        await ev(`window.applyPlcSignals(${JSON.stringify(sigRun.map((s) => ({ ...s, active: false })))}, false);`);
        await sleep(500);
        const stop = await ev(collect);
        console.log("  停机：" + JSON.stringify(stop));
        ok("D1 全位=0 ⇒ 输出模块不亮", stop?.dq?.live === false, JSON.stringify(stop?.dq));
        ok("D2 全位=0 ⇒ 线圈不亮", stop?.coil?.live === false, JSON.stringify(stop?.coil));

        // ── E. 跨页门控：断电 → 清门控 → 必须完全恢复（用户「qf0 qf1 合闸下游全断电」） ──
        await ev(`window.__applyGatedPots(["L1","L2","L3","+24V","0V"]); window.applyPlcSignals(${JSON.stringify(sigRun)}, false);`);
        await sleep(500);
        const gated = await ev(collect);
        console.log("  门控全站：" + JSON.stringify(gated));
        ok("E1 门控 L1/L2/L3/+24V/0V ⇒ 整页无电（sources=0、无导线流动）",
            (gated?.sources || 0) === 0 && (gated?.wires || 0) === 0,
            `sources=${gated?.sources} wires=${gated?.wires}`);

        await ev(`window.__applyGatedPots([]); window.applyPlcSignals(${JSON.stringify(sigRun)}, false);`);
        await sleep(600);
        const restored = await ev(collect);
        console.log("  清门控后：" + JSON.stringify(restored));
        ok("E2 清门控（合闸）⇒ 电源/导线/模块全部恢复", (restored?.sources || 0) > 0
            && (restored?.wires || 0) > 10 && restored?.dq?.live === true,
            `sources=${restored?.sources} wires=${restored?.wires} dq=${restored?.dq?.live}`);

        // ── F. 通道级映射（用户定版：设备标识符.连接点代号，如 PLC1.I0.0） ──
        const chans = await ev(`(() => {
            const out = [];
            window.graph.getNodes().forEach(n => {
                const d = n.getData() || {};
                const t = String(d.symbolType || "");
                if (!/PLC_/i.test(t)) return;
                const lb = String(d.label || "").trim();
                (n.getPorts() || []).forEach(p => {
                    const tx = String((((p.attrs || {}).text || {}).text) || "").trim();
                    if (!/^[IQM]/.test(tx) || tx.indexOf(".") < 0) return;
                    out.push({ mod: String(n.id), type: t, label: lb, ch: tx, sig: lb + "." + tx });
                });
            });
            return out;
        })()`);
        console.log("  通道清单：" + JSON.stringify(chans));
        ok("F1 画布通道可被「设备标识符.连接点代号」唯一寻址",
            Array.isArray(chans) && chans.length > 0
            && chans.every((c) => {
                const back = chans.filter((x) => x.sig === c.sig);
                return back.length === 1;
            }), `${(chans || []).length} 个通道`);

        const dqCh = (chans || []).find((c) => /Output|_DQ/i.test(c.type));
        if (dqCh) {
            await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: ${JSON.stringify(dqCh.sig)}, active: true }], false);`);
            await sleep(500);
            const chOn = await ev(collect);
            console.log("  通道 " + dqCh.sig + "=1 → " + JSON.stringify(chOn));
            ok("F2 输出通道=1 ⇒ 该通道模块点亮（按通道寻址，不靠元件位号）",
                chOn?.dq?.live === true, `${dqCh.sig} dq=${chOn?.dq?.live}`);
            // 关闸门对照：判断是"没送到"还是"被收尾闸门撤了"
            await ev(`window.__noEnforce = true; window.__plcSignalState = {}; window.applyPlcSignals([{ id: ${JSON.stringify(dqCh.sig)}, active: true }], false);`);
            await sleep(450);
            const chNoEnf = await ev(collect);
            await ev(`window.__noEnforce = false;`);
            console.log("  关闸门后：" + JSON.stringify({ coil: chNoEnf?.coil, frc: chNoEnf?.feed, wires: chNoEnf?.wires }));
            ok("F3 输出通道=1 ⇒ 下游线圈/触点被送电（受控电源点）",
                chOn?.coil?.live === true, `coil=${chOn?.coil?.live} (关闸门=${chNoEnf?.coil?.live})`);

            await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: ${JSON.stringify(dqCh.sig)}, active: false }], false);`);
            await sleep(400);
            const chOff = await ev(collect);
            ok("F4 输出通道=0 ⇒ 模块与下游都熄灭", chOff?.dq?.live === false && chOff?.coil?.live === false,
                `dq=${chOff?.dq?.live} coil=${chOff?.coil?.live}`);
        }

        // ── G. 输入/输出判据分离（用户 2026-10-28 定版） ──
        //   输入（DI）看 **UI 电路是否导通**；输出（DQ）看 **PLC 位**。
        //   G1：回路断开（KM1 未吸合 ⇒ 反馈触点断开）+ PLC 位=1 ⇒ 输入模块**不亮**
        //   G2：回路闭合（KM1 吸合 ⇒ 触点闭合）+ PLC 位=0 ⇒ 输入模块**亮**
        const diCh = (chans || []).find((c) => c.mod === picked.diFb && /Input|_DI/i.test(c.type));
        if (diCh) {
            await ev(`window.__manual.kmOn = false; window.__plcSignalState = {};` +
                     `window.applyPlcSignals([{ id: ${JSON.stringify(diCh.sig)}, active: true }], false);`);
            await sleep(500);
            const g0 = await ev(collect);
            console.log("  回路断开 + 位=1：" + JSON.stringify({ diFb: g0?.diFb, kmNo: g0?.kmNo }));
            ok("G1 回路断开（线圈未吸合）⇒ 输入模块不亮（输入看回路，不看 PLC 位）",
                g0?.diFb?.live === false, `${diCh.sig} diFb=${g0?.diFb?.live} cond=${g0?.kmNo?.cond}`);

            await ev(`window.__manual.kmOn = true; window.__plcSignalState = {};` +
                     `window.applyPlcSignals([{ id: ${JSON.stringify(diCh.sig)}, active: false }], false);`);
            await sleep(550);
            const g1 = await ev(collect);
            console.log("  回路闭合 + 位=0：" + JSON.stringify({ diFb: g1?.diFb, kmNo: g1?.kmNo }));
            ok("G2 回路闭合（线圈吸合 ⇒ 反馈触点通）⇒ 输入模块亮（不看 PLC 位）",
                g1?.diFb?.live === true, `${diCh.sig} diFb=${g1?.diFb?.live} cond=${g1?.kmNo?.cond}`);
            await ev(`window.__manual.kmOn = false; window.__plcSignalState = {};`);
        }

        // ── H. 设备标识符 A1 + 通道地址（分布式 IO 只是 A1 的一部分） ──
        //    A1 是 DI 模块的位号，但 Q0.0 属于 PLC-DQ1；正确语义应按**设备内通道地址**唯一命中。
        const a1On = await ev(`window.__manual.kmOn = false; window.__plcSignalState = {};` +
            `window.applyPlcSignals([{ id: "A1.Q0.0", active: true }], false);`);
        await sleep(500);
        const h0 = await ev(collect);
        console.log("  A1.Q0.0=1 → " + JSON.stringify({ dq: h0?.dq, coil: h0?.coil }));
        ok("H1 通道写成「A1.Q0.0」（设备标识符≠模块位号）仍能命中对应输出通道",
            h0?.dq?.live === true, `dq=${h0?.dq?.live}`);
        ok("H2 且该通道下游被送电", h0?.coil?.live === true, `coil=${h0?.coil?.live}`);

        const h1 = await ev(`window.__plcSignalState = {};` +
            `window.applyPlcSignals([{ id: "A1.Q0.0", active: false }], false);`);
        await sleep(400);
        const h1r = await ev(collect);
        ok("H3 A1.Q0.0=0 ⇒ 模块与下游熄灭", h1r?.dq?.live === false && h1r?.coil?.live === false,
            `dq=${h1r?.dq?.live} coil=${h1r?.coil?.live}`);

        // ── I. 输出通道=0 ⇒ 下游负载（指示灯）不得亮 ──
        const lampInfo = await ev(`(() => {
            const g = window.graph;
            const lamp = g.getNodes().find(n => /Lamp|Light|HL_/i.test(String(((n.getData&&n.getData())||{}).symbolType||"")));
            if (!lamp) return null;
            // 找它上游最近的 PLC 输出模块
            let mod = null, q = [lamp], seen = new Set([String(lamp.id)]);
            for (let h = 0; h < 4 && q.length && !mod; h++) {
                const nq = [];
                q.forEach(c => (g.getConnectedEdges(c) || []).forEach(e => {
                    const o = (String(e.getSourceCellId()) === String(c.id)) ? e.getTargetCell() : e.getSourceCell();
                    if (!o || seen.has(String(o.id))) return;
                    seen.add(String(o.id));
                    const t = String(((o.getData&&o.getData())||{}).symbolType||"");
                    if (/PLC_Distributed_DQ|PLC_Output/i.test(t)) { mod = o; return; }
                    nq.push(o);
                }));
                q = nq;
            }
            const ch = mod ? ((mod.getPorts() || []).map(p => String((((p.attrs||{}).text||{}).text)||"")).filter(Boolean)[0] || "") : "";
            const lb = mod ? String(((mod.getData&&mod.getData())||{}).label || "") : "";
            return { lamp: String(lamp.id), mod: mod ? String(mod.id) : "", ch, sig: lb && ch ? lb + "." + ch : ch };
        })()`);
        if (lampInfo && lampInfo.mod) {
            const readLamp = `(() => { const c = window.graph.getCellById(${JSON.stringify(lampInfo.lamp)});
                const v = c ? window.graph.findViewByCell(c) : null;
                return { live: !!(v && v.container && /cell-live-energized/.test(String(v.container.getAttribute("class")||""))),
                         lamp: !!(v && v.container && /cell-live-lamp/.test(String(v.container.getAttribute("class")||""))) }; })()`;
            await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: ${JSON.stringify(lampInfo.sig)}, active: false }], false);`);
            await sleep(500);
            const l0 = await ev(readLamp);
            console.log("  " + lampInfo.sig + "=0 → 灯 " + JSON.stringify(l0));
            ok("I1 输出通道=0 ⇒ 指示灯不亮（模块不导通，电流不穿过）",
                l0 && l0.live === false, JSON.stringify(l0));

            await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: ${JSON.stringify(lampInfo.sig)}, active: true }], false);`);
            await sleep(500);
            const l1 = await ev(readLamp);
            console.log("  " + lampInfo.sig + "=1 → 灯 " + JSON.stringify(l1));
            ok("I2 输出通道=1 ⇒ 指示灯亮", l1 && l1.live === true, JSON.stringify(l1));
            await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: ${JSON.stringify(lampInfo.sig)}, active: false }], false);`);
        } else {
            console.log("  （本页没有由 PLC 输出驱动的指示灯，跳过 I 段）");
        }

        // ── J. 画布 ↔ PLC 写回链路的寻址（2026-10-28 用户报障「画布点按钮 PLC 全无反应」）──
        //    旧实现按**元件 id** 查映射（sb1）⇒ 映射表里只有通道地址（A1.I0.0）
        //    ⇒ 宿主日志 `[PlcWrite] SKIP no mapping: sb1=True`、输入同步 0 个位。
        const j1 = await ev(`(() => { const r = window.__channelOfCell ? window.__channelOfCell("sb1") : null; return r ? { sig: r.sig, kind: r.kind } : null; })()`);
        console.log("  __channelOfCell(sb1) = " + JSON.stringify(j1));
        ok("J1 元件 → 所在 PLC 通道（sb1 ⇒ A1.I0.0）", !!(j1 && /I0\.0$/i.test(j1.sig || "")), JSON.stringify(j1));

        const j2 = await ev(`(() => { const r = window.__switchForChannel ? window.__switchForChannel("A1.I0.2") : null; return r ? String(r.id) : null; })()`);
        console.log("  __switchForChannel(A1.I0.2) = " + String(j2));
        ok("J2 反馈通道不当开关源（上游是 KM1 触点，不是操作元件）", j2 === null, String(j2));

        const j3 = await ev(`window.__getSwitchStates(["A1.I0.0","A1.I0.1","A1.I0.2"])`);
        console.log("  __getSwitchStates(通道地址) = " + JSON.stringify(j3));
        ok("J3 宿主按通道地址问开关状态可解析（旧实现恒空 ⇒ 输入同步 0 个位）",
            !!(j3 && j3["A1.I0.0"] !== undefined && j3["A1.I0.0"] !== null), JSON.stringify(j3));
        ok("J4 反馈输入通道不下发输入位（值为 null）", !!(j3 && j3["A1.I0.2"] === null), JSON.stringify(j3));

        // J5~J7：输入镜像（画布 → PLC）—— 反馈通道随 KM1 触点闭合/断开
        const j5 = await ev(`(() => { const c = window.__contactForChannel ? window.__contactForChannel("A1.I0.2") : null; return c ? String(c.id) : null; })()`);
        console.log("  __contactForChannel(A1.I0.2) = " + String(j5));
        ok("J5 反馈通道定位到上游触点（没有现场接线时由触点闭合决定该输入位）", !!j5, String(j5));

        // J6~J8：数字孪生 —— 画布就是现场，输入位（含触点反馈）必须镜像给 PLC
        await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: "A1.Q0.0", active: true }], false);`);
        await sleep(700);
        const m1 = await ev(`JSON.stringify(window.__inputMirror || {})`);
        console.log("  输入镜像(默认=数字孪生) = " + m1);
        ok("J6 默认镜像触点通道：运行中反馈位 = 1（画布即现场，PLC 侧不再恒 0）",
            /"A1\.I0\.2":true/.test(String(m1)), String(m1));

        await ev(`window.__mirrorContacts = false; window.__inputMirror = {}; window.applyPlcSignals([{ id: "A1.Q0.0", active: true }], false);`);
        await sleep(700);
        const m2 = await ev(`JSON.stringify(window.__inputMirror || {})`);
        console.log("  输入镜像(关掉触点镜像=现场硬接线项目) = " + m2);
        ok("J7 __mirrorContacts=false ⇒ 触点通道只读，不写 PLC",
            !/"A1\.I0\.2"/.test(String(m2)), String(m2));

        await ev(`window.__mirrorContacts = true; window.__inputMirror = {}; window.applyPlcSignals([{ id: "A1.Q0.0", active: false }], false);`);
        await sleep(700);
        const m3 = await ev(`JSON.stringify(window.__inputMirror || {})`);
        console.log("  输入镜像(停机) = " + m3);
        ok("J8 停机 ⇒ 反馈位镜像回 0", /"A1\.I0\.2":false/.test(String(m3)), String(m3));
        await ev(`window.__inputMirror = {};`);

        // ── K. 热继动作 ⇒ KM1 线圈失电，主触点/辅助触点/反馈回路必须一起灭 ──
        //    用户 2026-10-28 报障：「fr1动作，KM1线圈断开，km1触点依然高亮，导致反馈回路高亮，
        //    PLC 信号正常。km1主触点、辅助触点没有同步线圈，违反铁律 108」。
        const kExpr = `(() => {
            const T = (c) => String(((c.getData&&c.getData())||{}).symbolType||"");
            const cls = (c) => { const v = c ? window.graph.findViewByCell(c) : null; return v && v.container ? String(v.container.getAttribute("class")||"") : ""; };
            const nodes = window.graph.getNodes();
            const coil = nodes.find(n => /Coil/i.test(T(n)));
            const main = nodes.find(n => /KM_Contactor_Main/i.test(T(n)));
            const aux  = nodes.find(n => /KM_Contact_NO|KA_Contact_NO/i.test(T(n)));
            const fb   = nodes.find(n => /PLC_Distributed_DI|PLC_Input/i.test(T(n)) && /I0\\.2/.test(((n.getPorts()||[]).map(pp=>((((pp.attrs||{}).text||{}).text)||"")).join(","))));
            const lit = (c) => c ? /cell-live-energized/.test(cls(c)) : null;
            const fbWire = fb ? (window.graph.getConnectedEdges(fb)||[]).filter(e => /wire-live/.test(cls(e))).length : null;
            const frnc = nodes.find(n => /FR_Contact/i.test(T(n)));
            return { coil: lit(coil), main: lit(main), aux: lit(aux), fb: lit(fb), fbWire,
                     mainCond: main ? window.__isConducting(main) : null,
                     auxCond: aux ? window.__isConducting(aux) : null,
                     frncCond: frnc ? window.__isConducting(frnc) : null,
                     frncTripped: frnc && window.__frTrippedOf ? window.__frTrippedOf(frnc) : null };
        })()`;

        // 主回路要合闸才能验证"主触点随线圈"——先把 QF1 合上
        await ev(`(() => {
            const T = (c) => String(((c.getData&&c.getData())||{}).symbolType||"");
            const qf = window.graph.getNodes().find(n => /Breaker/i.test(T(n)));
            if (qf && window.setSwitchClosed) window.setSwitchClosed(String(qf.id), true);
            window.__manual.qf = true;      // 手动状态机的总闸位
        })()`);
        await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: "A1.Q0.0", active: true }], false);`);
        await sleep(700);
        const kRun = await ev(kExpr);
        console.log("  运行中：线圈/主触点/辅助触点/反馈模块/反馈线 = " + JSON.stringify(kRun));
        ok("K0 运行中：线圈点亮、主触点/辅助触点闭合、反馈输入高亮",
            !!(kRun && kRun.coil && kRun.mainCond && kRun.auxCond && kRun.aux && kRun.fb), JSON.stringify(kRun));

        const kTripRet = await ev(`(() => {
            const T = (c) => String(((c.getData&&c.getData())||{}).symbolType||"");
            const fr = window.graph.getNodes().find(n => /FR_Thermal|ThermalRelay/i.test(T(n)));
            window.__manual.frTripped = {};
            if (fr) window.__manual.frTripped[String(fr.id)] = true;
            const ret = window.applyManualState();
            return JSON.stringify(ret) + " liveAllowed=" + window.__liveAllowed();
        })()`);
        console.log("  applyManualState() → " + kTripRet);
        await sleep(800);
        const kTrip = await ev(kExpr);
        console.log("  热继动作：线圈/主触点/辅助触点/反馈模块/反馈线 = " + JSON.stringify(kTrip));
        ok("K1 热继动作 ⇒ KM1 线圈失电", !!(kTrip && kTrip.coil === false), JSON.stringify(kTrip));
        ok("K2 热继动作 ⇒ KM1 主触点断开且不再高亮（随线圈，铁律 108）",
            !!(kTrip && kTrip.main === false && kTrip.mainCond === false), JSON.stringify(kTrip));
        ok("K3 热继动作 ⇒ KM1 辅助触点断开且不再高亮",
            !!(kTrip && kTrip.aux === false && kTrip.auxCond === false), JSON.stringify(kTrip));
        ok("K4 热继动作 ⇒ 反馈输入模块熄灭", !!(kTrip && kTrip.fb === false), JSON.stringify(kTrip));
        ok("K5 热继动作 ⇒ 反馈回路导线不再流动着色", !!(kTrip && kTrip.fbWire === 0), JSON.stringify(kTrip));
        // ★ 2026-10-28 用户二次报障：右键只在 FR 主极 cellId 上登记，95/96 触点按 id 查不到
        ok("K6 FR 主极动作 ⇒ 95/96 常闭触点同步断开（按位号反查，不靠 cellId 相同）",
            !!(kTrip && kTrip.frncTripped === true && kTrip.frncCond === false), JSON.stringify(kTrip));

        // ★ K7：真实场景 —— 热继动作后 PLC 轮询仍在推 Q0.0=1（程序还没反应/仍在运行位）
        await ev(`window.__plcSignalState = {}; window.applyPlcSignals([{ id: "A1.Q0.0", active: true }], false);`);
        await sleep(800);
        const kReapply = await ev(kExpr);
        console.log("  热继动作 + PLC 仍推 Q0.0=1：= " + JSON.stringify(kReapply));
        ok("K7 热继动作后 PLC 仍报 Q0.0=1 ⇒ 线圈/主触点/辅助触点/反馈模块一律不再点亮",
            !!(kReapply && kReapply.coil === false && kReapply.main === false
               && kReapply.aux === false && kReapply.fb === false && kReapply.fbWire === 0),
            JSON.stringify(kReapply));

        await ev(`(() => {
            const T = (c) => String(((c.getData&&c.getData())||{}).symbolType||"");
            const fr = window.graph.getNodes().find(n => /FR_Thermal|ThermalRelay/i.test(T(n)));
            window.__manual.frTripped = {};
            window.applyManualState();
        })()`);
        await sleep(600);

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
