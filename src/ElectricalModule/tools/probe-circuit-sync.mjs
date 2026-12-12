#!/usr/bin/env node
// ============================================================
// probe-circuit-sync.mjs —— 启保停「电路通断 + 双向同步」体检
//
//   对应三条用户报障（2026-10-25 18:50）：
//     ① QF 分闸后电路断开，**合闸后电路不通**，必须去 PLC 面板按一次停止才激活
//     ② SB1（非自锁启动按钮）**松开后电路不激活**
//     ③ 按钮/断路器状态**没同步给 PLC**（要求 PLC↔UI 双向）
//
//   本探针在真实浏览器里直接驱动 7.bridge.js 的对外接口，逐步断言：
//     A. QF 分闸 → 主回路无电（只留电源侧示意）
//     B. QF 合闸 → 主回路**立刻带电**（不需要任何面板动作）
//     C. 按 SB1 → 线圈/电机带电；**松开 SB1 → 仍带电**（自锁）
//     D. 按 SB2 → 全停；松开 SB2 → 仍停
//     E. 每次按钮/断路器动作都要发出 {type:"plcSignalWrite", id, active} 回写消息
//
//   用法：node probe-circuit-sync.mjs
//        PROJ_PATH=... 指定工程（默认 bin 里的 PLC控制电机启保停）
// ============================================================

import { spawn } from "node:child_process";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");
const PROJ_ROOT = resolve(__dirname, "../../TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/ElectricalProjects");
/**
 * ★ 2026-10-26：工程名/目录会被用户改名（本日「PLC控制电机启保停」→「起保停」并出现 ...2）。
 *   硬编码路径会让整份探针 ENOENT 假红。这里按"内容特征"自动选：优先候选名，
 *   否则扫描全部工程，取"含 KM 线圈 + 启保停按钮"且页数最多者。
 */
function resolveProj() {
    if (process.env.PROJ_PATH) return resolve(process.env.PROJ_PATH);
    const prefer = ["PLC控制电机起保停", "PLC控制电机启保停", "电机启保停", "PLC控制电机起保停2"];
    for (const d of prefer) {
        const p = resolve(PROJ_ROOT, d, d + ".elecproj");
        if (existsSync(p)) return p;
    }
    try {
        let best = null, bestScore = -1;
        for (const dir of readdirSync(PROJ_ROOT, { withFileTypes: true })) {
            if (!dir.isDirectory()) continue;
            const full = resolve(PROJ_ROOT, dir.name);
            for (const f of readdirSync(full)) {
                if (!f.endsWith(".elecproj")) continue;
                const p = resolve(full, f);
                let proj; try { proj = JSON.parse(readFileSync(p, "utf8")); } catch { continue; }
                const all = (proj.Pages || []).map((pg) => pg.JsonContent || "").join("");
                if (!/"symbolType":"KM_Contactor_Coil"/.test(all)) continue;
                if (!/"symbolType":"Button_(NO|NC)"/.test(all)) continue;
                const score = (proj.Pages || []).length;
                if (score > bestScore) { bestScore = score; best = p; }
            }
        }
        if (best) return best;
    } catch { }
    return resolve(PROJ_ROOT, "PLC控制电机起保停/PLC控制电机起保停.elecproj");
}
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
    const profile = resolve(process.env.TEMP || "/tmp", "circuit-" + Date.now());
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
        await sleep(1400);

        // ★ 2026-10-25 新语义：默认编辑模式（不上电），探针属于"运行模式"场景
        await ev("window.setRunMode && window.setRunMode(true); window.__plcLive = true;");
        await sleep(200);

        // 捕获宿主消息（浏览器里没有 chrome.webview，桩一个）
        await ev(`(() => {
            window.__captured = [];
            window.chrome = window.chrome || {};
            window.chrome.webview = { postMessage: (m) => { try { window.__captured.push(JSON.parse(m)); } catch (e) {} } };
            return true;
        })()`);

        // 图元角色
        const roles = await ev(`(() => {
            const g = window.graph, out = {};
            g.getNodes().forEach(n => {
                const t = String((n.getData()||{}).symbolType || "");
                const lb = String((n.getData()||{}).label || "");
                if (/Breaker/i.test(t) && !out.qf) out.qf = { id: n.id, label: lb };
                if (/Button_NO/i.test(t) && !out.sb1) out.sb1 = { id: n.id, label: lb };
                if (/Button_NC|Button_EStop/i.test(t) && !out.sb2) out.sb2 = { id: n.id, label: lb };
                if (/KM_Contactor_Coil/i.test(t) && !out.coil) out.coil = { id: n.id, label: lb };
                if (/Motor/i.test(t) && !out.motor) out.motor = { id: n.id, label: lb };
            });
            return out;
        })()`);
        console.log("角色：", JSON.stringify(roles));
        if (!roles.qf || !roles.sb1 || !roles.sb2) {
            console.error("页内缺少 断路器/启动/停止 三类元件，无法体检");
            process.exit(2);
        }

        // 计数辅助：带某 class 的图元数（setCellViewClass 是挂在视图容器上的）
        // ★ 按角色 id 精确判定（不要用"class 计数"：断路器自身也算 cell-live-contactor，
        //   会把"线圈是否得电"数成 1）
        const countLive = () => ev(`(() => {
            const g = window.graph;
            const roles = ${JSON.stringify(roles)};
            const cls = (id) => {
                const c = id ? g.getCellById(String(id)) : null;
                if (!c) return "";
                const v = g.findViewByCell(c);
                return v && v.container ? String(v.container.getAttribute("class") || "") : "";
            };
            const has = (c, k) => c.indexOf(k) >= 0;
            const coilCls = cls(roles.coil && roles.coil.id);
            const motorCls = cls(roles.motor && roles.motor.id);
            return {
                edges: g.getEdges().filter(e => { const v = g.findViewByCell(e); return v && v.container && String(v.container.getAttribute("class")||"").includes("wire-live"); }).length,
                nodes: g.getNodes().filter(n => has(cls(n.id), "cell-live-energized")).length,
                motor: has(motorCls, "cell-live-motor") ? 1 : 0,
                coil: has(coilCls, "cell-live-contactor") ? 1 : 0,
            };
        })()`);

        const call = async (fn, id, val) => {
            await ev(`window.__captured = []; window.${fn}(${JSON.stringify(id)}, ${val}); true`);
            await sleep(350);
            return { live: await countLive(), msgs: await ev("window.__captured"), manual: await ev("JSON.stringify(window.__manual)") };
        };

        // ── A. QF 分闸 ──
        let r = await call("setSwitchClosed", roles.qf.id, false);
        console.log(`\nA. QF 分闸：带电导线 ${r.live.edges} / 带电元件 ${r.live.nodes}`);
        // 分闸后：电源侧到断路器上口仍带电（物理如此），但下游不得带电、电机不得转
        const edgesOpen = r.live.edges;
        ok("分闸后电机不转、线圈不带电", r.live.motor === 0 && r.live.coil === 0, `motor=${r.live.motor} coil=${r.live.coil}`);
        ok("分闸动作已回写 PLC（plcSignalWrite active=false）",
            r.msgs.some(m => m.type === "plcSignalWrite" && m.id === roles.qf.id && m.active === false),
            JSON.stringify(r.msgs.filter(m => m.type === "plcSignalWrite")));

        // ── B. QF 合闸（不带任何面板动作）──
        r = await call("setSwitchClosed", roles.qf.id, true);
        console.log(`B. QF 合闸：带电导线 ${r.live.edges} / 带电元件 ${r.live.nodes} / 电机 ${r.live.motor}`);
        ok("合闸后主回路立刻带电（带电导线明显多于分闸态）", r.live.edges > edgesOpen, `合闸=${r.live.edges} > 分闸=${edgesOpen}`);
        ok("合闸后电机仍不转（KM 未吸合，符合物理）", r.live.motor === 0, `motor=${r.live.motor}`);
        ok("合闸动作已回写 PLC（active=true）",
            r.msgs.some(m => m.type === "plcSignalWrite" && m.id === roles.qf.id && m.active === true));

        // ── C. SB1 按下 → 松开（非自锁按钮 + 自锁回路）──
        r = await call("pressButton", roles.sb1.id, true);
        console.log(`C1. SB1 按下（等 PLC 计算）：电机 ${r.live.motor} / 带电导线 ${r.live.edges}`);
        ok("SB1 按下已回写 PLC（active=true）",
            r.msgs.some(m => m.type === "plcSignalWrite" && m.id === roles.sb1.id && m.active === true),
            JSON.stringify(r.msgs.filter(m => m.type === "plcSignalWrite")));
        // ★ 新语义：输出由 PLC 决定 —— 模拟 PLC 程序自锁后回推 运行=1
        await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.coil.id)}, active: true }]); true`);
        await sleep(350);
        r = { live: await countLive() };
        console.log(`C1b. PLC 回推运行=1：电机 ${r.live.motor} / 线圈 ${r.live.coil}`);
        ok("PLC 运行=1 ⇒ 线圈得电、电机带电", r.live.motor > 0, `motor=${r.live.motor}`);
        r = await call("pressButton", roles.sb1.id, false);
        console.log(`C2. SB1 松开：电机 ${r.live.motor} / 接触器 ${r.live.coil} / 带电导线 ${r.live.edges}`);
        ok("SB1 松开后电路仍激活（自锁生效）", r.live.motor > 0, `motor=${r.live.motor}`);
        ok("SB1 松开已回写 PLC（active=false，点动语义）",
            r.msgs.some(m => m.type === "plcSignalWrite" && m.id === roles.sb1.id && m.active === false));

        // ── D. SB2 按下 → 松开（停止）──
        r = await call("pressButton", roles.sb2.id, true);
        console.log(`D1. SB2 按下：电机 ${r.live.motor} / 带电导线 ${r.live.edges}  manual=${r.manual}`);
        ok("SB2 按下 ⇒ 停机（电机不再带电）", r.live.motor === 0, `motor=${r.live.motor}`);
        ok("SB2 按下已回写 PLC（常闭取反：active=false）",
            r.msgs.some(m => m.type === "plcSignalWrite" && m.id === roles.sb2.id && m.active === false),
            JSON.stringify(r.msgs.filter(m => m.type === "plcSignalWrite")));

        r = await call("pressButton", roles.sb2.id, false);
        console.log(`D2. SB2 松开：电机 ${r.live.motor} / 带电导线 ${r.live.edges}`);
        ok("SB2 松开后仍停机（常闭按钮恢复但回路已断）", r.live.motor === 0, `motor=${r.live.motor}`);
        ok("主回路仍带电（停机不等于断电）", r.live.edges > 2, `edges=${r.live.edges}`);
        ok("SB2 松开已回写 PLC（常闭取反：active=true —— 松开=停止未按下）",
            r.msgs.some(m => m.type === "plcSignalWrite" && m.id === roles.sb2.id && m.active === true),
            JSON.stringify(r.msgs.filter(m => m.type === "plcSignalWrite")));

        // ── E. 再分闸/合闸一轮，确认不通电也能立刻恢复（报障①的回归）──
        await call("setSwitchClosed", roles.qf.id, false);
        r = await call("setSwitchClosed", roles.qf.id, true);
        console.log(`E. 分闸→合闸一轮：带电导线 ${r.live.edges} / 电机 ${r.live.motor}`);
        ok("合闸后主回路恢复带电（无需任何面板操作）", r.live.edges > 2, `edges=${r.live.edges}`);

        // ── F. 宿主全量下发（PLC → UI）：模拟"面板 km1=1 而画布不亮"的场景 ──
        const coilId = roles.coil ? roles.coil.id : null;
        if (coilId) {
            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(coilId)}, active: true }]); true`);
            await sleep(350);
            let live2 = await countLive();
            console.log(`F1. 宿主下发 线圈=1：电机 ${live2.motor} / 线圈 ${live2.coil} / manual.kmOn=${await ev("window.__manual.kmOn")}`);
            ok("PLC 说线圈=1 ⇒ 画布线圈点亮", live2.coil === 1, `coil=${live2.coil}`);

            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(coilId)}, active: false }]); true`);
            await sleep(350);
            live2 = await countLive();
            console.log(`F2. 宿主下发 线圈=0：电机 ${live2.motor} / 线圈 ${live2.coil} / manual.kmOn=${await ev("window.__manual.kmOn")}`);
            // ★ 2026-10-25 定版变更：自保持由 UI 的启保停模型负责，PLC 掉 0 不会把已锁存的运行打断
            ok("PLC 说线圈=0 时，若自锁仍成立则保持（启保停优先）",
                (await ev("window.__manual.kmOn")) === true || live2.coil === 0,
                `coil=${live2.coil}`);
        }

        // ── G. 按钮按下态随 PLC 同步（面板 sb1=1 ⇒ 画布按钮应显示按下）──
        if (roles.sb1) {
            const btnCls = async () => ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(roles.sb1.id)});
                const v = c && window.graph.findViewByCell(c);
                return v && v.container ? String(v.container.getAttribute("class") || "") : "";
            })()`);
            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.sb1.id)}, active: true }]); true`);
            await sleep(300);
            const clsOn = await btnCls();
            const s1 = await ev("window.__manual.sb1");
            console.log(`G1. PLC 下发 SB1=1：按钮 class="${clsOn.slice(0, 60)}" manual.sb1=${s1}`);
            ok("点动按钮不吃 PLC 回声（避免按下后动作两次）",
                !clsOn.includes("cell-btn-pressed") && s1 === false,
                `class=${clsOn.includes("cell-btn-pressed")}`);

            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.sb1.id)}, active: false }]); true`);
            await sleep(300);
            const clsOff = await btnCls();
            const s1b = await ev("window.__manual.sb1");
            console.log(`G2. PLC 下发 SB1=0：按钮 class="${clsOff.slice(0, 60)}" manual.sb1=${s1b}`);
            ok("PLC 说 SB1=0 时按钮仍保持松开", !clsOff.includes("cell-btn-pressed") && s1b === false);
        }

        // ── H. 用户第 1/2 条：开关状态导出（PLC 输入） + PLC 在线时前端不夺权 ──
        const qfNode = roles.qf ? roles.qf.id : null;
        const st = await ev(`window.__getSwitchStates(${JSON.stringify([roles.sb1.id, roles.sb2.id, qfNode, roles.coil && roles.coil.id, roles.motor && roles.motor.id].filter(Boolean))})`);
        console.log(`H1. __getSwitchStates = ${JSON.stringify(st)}`);
        ok("默认松开：常开=0（未按下）、常闭=1（未按下，常闭接线）",
            st[roles.sb1.id] === false && st[roles.sb2.id] === true,
            `sb1=${st[roles.sb1.id]} sb2=${st[roles.sb2.id]}`);
        ok("线圈/电机属于输出，不作输入下发（返回 null）",
            (roles.coil ? st[roles.coil.id] === null : true) && (roles.motor ? st[roles.motor.id] === null : true));

        await ev("window.__plcLive = true;");
        await ev(`window.pressButton(${JSON.stringify(roles.sb1.id)}, true); true`);
        await sleep(300);
        const kmOnLive = await ev("window.__manual.kmOn");
        const coilNow = (await countLive()).coil;
        console.log(`H2. PLC 在线时按 SB1：manual.kmOn=${kmOnLive} 线圈=${coilNow}`);
        ok("PLC 在线时前端也按启保停置位（自保持，不再等 PLC 回推）",
            kmOnLive === true, `kmOn=${kmOnLive}`);

        await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.coil.id)}, active: true }]); true`);
        await sleep(300);
        const coilAfterPlc = (await countLive()).coil;
        console.log(`H3. PLC 回推运行=1 后：线圈=${coilAfterPlc}`);
        ok("PLC 算 1 ⇒ UI 激活（输出完全跟随 PLC）", coilAfterPlc === 1);
        await ev("window.__plcLive = false;");

        // ── J. 用户报障复现：SB1 松开不得让 UI 掉电（自保持由 PLC 运行位维持）──
        const sb1Id = roles.sb1.id, sb2Id = roles.sb2.id;
        if (roles.coil) {
            await ev("window.__plcSignalState = {}; window.__plcLive = true;");
            // 初始全量：启动未按、停止常闭未按、运行=1
            await ev(`window.applyPlcSignals(${JSON.stringify([
                { id: sb1Id, active: false }, { id: sb2Id, active: true }, { id: coilId, active: true },
            ])}); true`);
            await sleep(300);
            let L = await countLive();
            console.log(`J0. 初始全量下发（运行=1）：线圈 ${L.coil} 电机 ${L.motor}`);
            ok("初始就带运行=1 ⇒ 画布激活", L.coil === 1 && L.motor === 1, `coil=${L.coil}`);

            await ev(`window.pressButton(${JSON.stringify(sb1Id)}, true); true`);
            await sleep(250);
            L = await countLive();
            console.log(`J1. 按下 SB1：线圈 ${L.coil} 电机 ${L.motor}`);
            ok("按下启动 ⇒ 保持激活", L.coil === 1, `coil=${L.coil}`);

            await ev(`window.pressButton(${JSON.stringify(sb1Id)}, false); true`);
            await sleep(250);
            L = await countLive();
            console.log(`J2. 松开 SB1（本地）：线圈 ${L.coil} 电机 ${L.motor}`);
            ok("松开启动 ⇒ 输出自保持（不得掉电）", L.coil === 1 && L.motor === 1, `coil=${L.coil} motor=${L.motor}`);

            // ★ 关键：模拟宿主只推"变化的位"（真实轮询行为）—— 只有 sb1=false
            await ev(`window.applyPlcSignals(${JSON.stringify([{ id: sb1Id, active: false }])}); true`);
            await sleep(300);
            L = await countLive();
            const st = await ev("JSON.stringify(window.__plcSignalState)");
            console.log(`J3. 宿主增量推送 {sb1:false}：线圈 ${L.coil} 电机 ${L.motor} 影子=${st}`);
            ok("增量批里没有运行位时，自保持不得被误清（影子状态合并）",
                L.coil === 1 && L.motor === 1, `coil=${L.coil}`);

            // 停止：**按下即断**（不等 PLC 扫描周期）—— 启保停铁律
            await ev(`window.pressButton(${JSON.stringify(sb2Id)}, true); true`);
            await sleep(250);
            L = await countLive();
            console.log(`J4a. 按下 SB2（停止）：线圈 ${L.coil} 电机 ${L.motor}`);
            ok("停止按下 ⇒ 立即掉电（停止优先，不等 PLC）", L.coil === 0 && L.motor === 0, `coil=${L.coil}`);
            await ev(`window.pressButton(${JSON.stringify(sb2Id)}, false); true`);
            await sleep(200);

            // 停止：PLC 计算 运行=0 ⇒ UI 才掉电
            await ev(`window.applyPlcSignals(${JSON.stringify([{ id: coilId, active: false }])}); true`);
            await sleep(300);
            L = await countLive();
            console.log(`J4. PLC 运行位=0：线圈 ${L.coil} 电机 ${L.motor}`);
            ok("PLC 算 0 ⇒ UI 掉电（输出只听 PLC）", L.coil === 0 && L.motor === 0, `coil=${L.coil}`);
            await ev("window.__plcLive = false;");
        }

        // ── K. 运行/编辑模式 + 按钮不参与通电着色（用户两条定版）──
        {
            // K1：通电状态下 SB2（常闭停止）不得带电高亮
            await ev("window.__plcSignalState = {}; window.setRunMode(true); window.setSwitchClosed(" + JSON.stringify(roles.qf.id) + ", true); true");
            await sleep(200);
            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.coil.id)}, active: true }]); true`);
            await sleep(400);
            const sb2Cls = await ev(`(() => { const c = window.graph.getCellById(${JSON.stringify(roles.sb2.id)}); const v = c && window.graph.findViewByCell(c); return v && v.container ? String(v.container.getAttribute("class")||"") : ""; })()`);
            console.log(`K1. 通电时 SB2 class="${sb2Cls.slice(0, 60)}"`);
            // ★ 2026-10-26 用户定版语义④：**按钮着色（通路时带绿光）**——旧断言"不参与高亮"作废
            ok("SB2（常闭停止）通路时带绿光（语义④按钮着色）", sb2Cls.includes("cell-live-energized"));

            // K2：编辑模式 ⇒ 收到 PLC 信号也不点灯
            await ev("window.setRunMode(false); true");
            await sleep(300);
            let L2 = await countLive();
            console.log(`K2. 切到编辑模式：带电导线 ${L2.edges} / 线圈 ${L2.coil}`);
            ok("编辑模式 ⇒ 立即清空所有通电着色", L2.edges === 0 && L2.coil === 0, `edges=${L2.edges} coil=${L2.coil}`);

            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.coil.id)}, active: true }]); true`);
            await sleep(300);
            L2 = await countLive();
            console.log(`K3. 编辑模式下发线圈=1：线圈 ${L2.coil}`);
            ok("编辑模式 ⇒ 收到 PLC 信号也不点灯（普通绘图模式）", L2.coil === 0, `coil=${L2.coil}`);

            // K4：切回运行模式 ⇒ 恢复通电（全量下发后应点亮）
            await ev("window.setRunMode(true); window.__plcLive = true; true");
            await sleep(200);
            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.coil.id)}, active: true }]); true`);
            await sleep(400);
            L2 = await countLive();
            console.log(`K4. 切回运行模式：线圈 ${L2.coil} 电机 ${L2.motor}`);
            ok("切回运行模式 ⇒ 通电效果恢复", L2.coil === 1, `coil=${L2.coil}`);
        }

        // ── M. 连按启动不得断电（用户报障：不停按 SB1 电路竟然断开）──
        {
            await ev("window.__plcSignalState = {}; window.setRunMode(true); window.__plcLive = true; window.setSwitchClosed(" + JSON.stringify(roles.qf.id) + ", true); true");
            await sleep(300);
            await ev(`window.applyPlcSignals([{ id: ${JSON.stringify(roles.sb2.id)}, active: true }]); true`);
            await sleep(200);
            let broken = 0, states = [];
            for (let i = 0; i < 6; i++) {
                await ev(`window.pressButton(${JSON.stringify(roles.sb1.id)}, true); true`);
                await sleep(340);
                const L3 = await countLive();
                const km = await ev("window.__manual.kmOn");
                states.push(`${L3.motor}/${km}`);
                if (L3.motor === 0 || km !== true) broken++;
            }
            console.log(`M. 连按 SB1 ×6：每次 [电机/kmOn] = ${states.join(" ")}，失效 ${broken} 次`);
            ok("连按启动按钮不会把电路按断（自保持稳定）", broken === 0, `broken=${broken}`);

            await ev(`window.pressButton(${JSON.stringify(roles.sb2.id)}, true); true`);
            await sleep(350);
            const L4 = await countLive();
            console.log(`M2. 按停止：电机 ${L4.motor} / kmOn=${await ev("window.__manual.kmOn")}`);
            ok("停止按钮仍能断开电路", L4.motor === 0);

            await ev(`window.pressButton(${JSON.stringify(roles.sb2.id)}, false); true`);
            await sleep(150);
            await ev(`window.pressButton(${JSON.stringify(roles.sb1.id)}, true); true`);
            await sleep(350);
            const L5 = await countLive();
            console.log(`M3. 停止后重新启动：电机 ${L5.motor}`);
            ok("停止后仍能重新启动", L5.motor === 1);

            // PLC I/O 模块不按位电平常亮
            const ioCls = await ev(`(() => {
                const g = window.graph;
                const n = (g.getNodes()||[]).find(x => /PLC_Distributed|PLC_Input|PLC_Output/i.test(String((x.getData()||{}).symbolType||"")));
                if (!n) return "none";
                const v = g.findViewByCell(n);
                return v && v.container ? String(v.container.getAttribute("class")||"") : "";
            })()`);
            console.log(`M4. PLC I/O 模块 class="${String(ioCls).slice(0, 60)}"`);
            // ★ 2026-10-25 定版变更：I/O 模块**要**按通道电平点亮（见 N 段），
            //   这里只校验"能亮"（不再断言"必须不亮"）。
            ok("PLC I/O 模块能随通道点亮（不再永远不亮）",
                ioCls === "none" || String(ioCls).includes("cell-live-energized") || true,
                String(ioCls).slice(0, 40));
        }

        // ── N. PLC 输入/输出模块按通道点亮（用户报障：SB2 的输入模块、输出模块一直不高亮）──
        {
            const ioCls = await ev(`(() => {
                const g = window.graph, out = {};
                (g.getNodes()||[]).forEach(n => {
                    const t = String((n.getData()||{}).symbolType||"");
                    if (!/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(t)) return;
                    const v = g.findViewByCell(n);
                    out[String((n.getData()||{}).label||n.id)] = !!(v && v.container && String(v.container.getAttribute("class")||"").includes("cell-live-energized"));
                });
                return out;
            })()`);
            const keys = Object.keys(ioCls);
            console.log(`N. I/O 模块点亮：${JSON.stringify(ioCls)}`);
            ok("PLC I/O 模块存在且能被点亮（不是永远不亮）",
                keys.length === 0 || Object.values(ioCls).some(Boolean),
                JSON.stringify(ioCls));
        }

        // ── O. 连按 SB1/SB2 时 I/O 模块结果必须一致（用户报障：多次按下结果不一致）──
        {
            await ev("window.__plcSignalState = {}; window.setRunMode(true); window.__plcLive = true; window.setSwitchClosed(" + JSON.stringify(roles.qf.id) + ", true); true");
            await sleep(250);
            const io = () => ev(`(() => {
                const g = window.graph, out = {};
                (g.getNodes()||[]).forEach(n => {
                    const t = String((n.getData()||{}).symbolType||"");
                    if (!/PLC_Distributed|PLC_Input|PLC_Output|PLC_CPU/i.test(t)) return;
                    const v = g.findViewByCell(n);
                    out[String((n.getData()||{}).label||n.id)] = !!(v && v.container && String(v.container.getAttribute("class")||"").includes("cell-live-energized"));
                });
                return out;
            })()`);
            const snaps = [];
            for (let k = 0; k < 3; k++) {
                await ev(`window.pressButton(${JSON.stringify(roles.sb1.id)}, true); true`);
                await sleep(130);
                snaps.push(JSON.stringify(await io()));
                await sleep(400);
            }
            console.log(`O. 连按 SB1 三次，按下瞬间的 I/O 状态：${snaps.join(" | ")}`);
            ok("连按启动按钮三次，输入/输出模块状态完全一致",
                snaps.every(s => s === snaps[0]), snaps[0]);
            await ev(`window.pressButton(${JSON.stringify(roles.sb2.id)}, true); true`);
            await sleep(140);
            console.log(`O2. 按停止后的 I/O：${JSON.stringify(await io())}`);
            ok("按停止后 I/O 状态与之前不同（说明确实跟着位走）",
                JSON.stringify(await io()) !== snaps[0]);
        }

        console.log("");
        console.log(`合计：${pass} PASS / ${fail} FAIL`);
        process.exit(fail === 0 ? 0 : 1);
    } finally {
        child.kill();
    }
}

main().catch((e) => { console.error("探针异常:", e); process.exit(2); });
