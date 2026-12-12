#!/usr/bin/env node
// ============================================================
// probe-dblclick-props.mjs —— 双击弹属性弹窗 + 三个核心参数回写 体检
//
//   用户 2026-10-27 定版：
//     ① 双击任何元件/文本 → 统一弹「属性(元件)」**弹窗**（右侧属性面板后期删除）；
//        不允许再出现就地 prompt / 别的弹窗（例外：A3 图框、Table_ 表格）。
//     ② 三个核心参数 = 设备标识符 / 连接点代号 / 功能文本，必须改得动、存得下。
//     ③ 双击 PDP 改的是**电位名**（真源 cell.data.label），不是 attrs 文本。
//
//   本探针只跑前端（真实浏览器 + 真实 DOM 双击 + 真实 postMessage 通道），
//   宿主侧 WPF 弹窗不在覆盖范围内；但"宿主点确定后下发的 5 条回写指令"
//   在 JS 侧的真实效果全部覆盖。
//
//   用法：node probe-dblclick-props.mjs      PROJ_PATH=... 指定工程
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
    const pages = proj.Pages || [];
    const findPage = (re) => pages.find((p) => re.test(p.Title || "")) || null;
    // ★ 2026-10-28：图纸会改版/改标题 ⇒ 页A 按**内容特征**挑（含 3P 断路器 + ≥2 个电位源），
    //   不再"标题找不到就退 pages[6]"，否则整段断言静默跳过（假绿/假红）。
    const cellsOf = (p) => { try { return (JSON.parse(p.JsonContent || "{}").cells) || []; } catch { return []; } };
    const T = (c) => String((c.data || {}).symbolType || "");
    const pgPower = findPage(/总电源分配/) || pages.find((p) => {
        const cs = cellsOf(p);
        return cs.some((c) => /Breaker_3P/i.test(T(c)))
            && cs.filter((c) => /^Potential_(Definition|Connection)_Point$/i.test(T(c))).length >= 2;
    }) || pages[0];
    const pgMotor = findPage(/电机控制|控制回路|输入回路/) || pages.find((p) => {
        const cs = cellsOf(p);
        return cs.some((c) => /Coil/i.test(T(c))) && cs.some((c) => /Motor|Lamp|PLC_Distributed/i.test(T(c)));
    }) || pages[0];
    console.log(`工程=${proj.ProjectName}`);
    console.log(`页A=${pgPower.Title}   页B=${pgMotor.Title}`);

    const browser = findBrowser();
    const port = await freePort();
    const profile = resolve(process.env.TEMP || "/tmp", "dlg-" + Date.now());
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

        // ── 装探针：真实宿主通道（chrome.webview.postMessage）+ prompt 计数 ──
        await ev(`(() => {
            window.__msgs = [];
            window.__promptCount = 0;
            window.__promptArgs = [];
            const raw = window.prompt;
            window.prompt = function (msg, def) {
                window.__promptCount++;
                window.__promptArgs.push(String(msg || ""));
                return null;   // 用户"取消"：就地编辑分支不会改图
            };
            window.__rawPrompt = raw;
            window.chrome = window.chrome || {};
            window.chrome.webview = {
                postMessage: function (s) { try { window.__msgs.push(JSON.parse(s)); } catch (e) { } }
            };
        })()`);

        // 真实 DOM 双击（走 X6 事件代理，与用户操作同一条路径）。
        // ★ 取点策略：bbox 中心可能落在「符号本体与位号文字之间的空白」（PDP 的 cell
        //   只有符号本体大小，文字外溢到 bbox 之外），X6 认不出图元 ⇒ 假红。
        //   因此先按 5×5 网格找**第一个命中本 cell 的点**（= 用户鼠标落点），找不到才用中心。
        const dblclickExpr = `(function(cellId){
            const cell = window.graph.getCellById(cellId);
            if (!cell) return { ok:false, why:"no cell" };
            const view = window.graph.findViewByCell(cell);
            if (!view || !view.container) return { ok:false, why:"no view" };
            const r = view.container.getBoundingClientRect();
            if (r.width < 2 || r.height < 2) return { ok:false, why:"zero box" };
            const own = (el) => {
                const cellEl = el && el.closest ? el.closest(".x6-cell") : null;
                return !!(cellEl && String(cellEl.getAttribute("data-cell-id") || "") === String(cellId));
            };
            let x = r.left + r.width / 2, y = r.top + r.height / 2, el = document.elementFromPoint(x, y);
            if (!own(el)) {
                let found = false;
                for (const fx of [0.5, 0.25, 0.75, 0.15, 0.85]) {
                    for (const fy of [0.5, 0.25, 0.75, 0.15, 0.85]) {
                        const px = r.left + r.width * fx, py = r.top + r.height * fy;
                        const cand = document.elementFromPoint(px, py);
                        if (own(cand)) { x = px; y = py; el = cand; found = true; break; }
                    }
                    if (found) break;
                }
                if (!found) el = view.container;
            }
            const fire = (type) => el.dispatchEvent(new MouseEvent(type, {
                bubbles: true, cancelable: true, view: window, clientX: x, clientY: y, button: 0, detail: type === "dblclick" ? 2 : 1
            }));
            fire("mousedown"); fire("mouseup"); fire("click");
            fire("mousedown"); fire("mouseup"); fire("click");
            fire("dblclick");
            return { ok:true, x: Math.round(x), y: Math.round(y), tag: el.tagName };
        })`;

        const loadPage = async (page) => {
            await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
            await sleep(1200);
        };

        // 双击测试工具：清消息 → 双击 → 汇总
        const dbl = async (cellId, label) => {
            await ev("window.__msgs = []; window.__promptCount = 0;");
            const r = await ev(`${dblclickExpr}(${JSON.stringify(cellId)})`);
            await sleep(260);
            const msgs = await ev("window.__msgs");
            const prompts = await ev("window.__promptCount");
            const dlg = (msgs || []).filter((m) => m.type === "openDevicePropertiesDialog");
            const sel = (msgs || []).filter((m) => m.type === "nodeSelected" || m.type === "sheetFrameSelected");
            return { label, hit: r, dlg, sel, prompts, all: msgs || [] };
        };

        // 找一个可双击的元件（按 symbolType 正则 / 谓词）
        const pickCell = async (pred) => {
            const list = await ev(`(() => window.graph.getNodes().map(n => {
                const d = n.getData() || {};
                return { id: n.id, symbolType: String(d.symbolType||""), label: String(d.label||""), isFrame: !!d.isFrame,
                         hasSel: !!(n.getMarkup && n.getMarkup()[0] && (n.getMarkup()[0].children||[]).length) };
            }))()`);
            return (list || []).filter((c) => { try { return pred(c); } catch { return false; } });
        };

        // ═══════════ 页 A：总电源分配（PDP / 断路器 / 文本 / 图框） ═══════════
        await loadPage(pgPower);

        // ★ 2026-10-27：电位源有两种图元（6×6 定义点 / 20×20 连接点），双击链路口径一致
        const pfps = await pickCell((c) => /^Potential_(Definition|Connection)_Point$/i.test(c.symbolType));
        const qfs = await pickCell((c) => /^Breaker_/i.test(c.symbolType));
        const texts = await pickCell((c) => /^TextNote$/i.test(c.symbolType));
        const frames = await pickCell((c) => /^A3_/i.test(c.symbolType) || c.isFrame);
        console.log(`\n页A 元件：PDP ${pfps.length} / 断路器 ${qfs.length} / 文本 ${texts.length} / 图框 ${frames.length}`);

        // ── A1 断路器：双击 → 属性弹窗 ──
        if (qfs.length) {
            const r = await dbl(qfs[0].id, qfs[0].label);
            ok("双击断路器 → 属性弹窗（1 次）", r.dlg.length === 1, `${r.dlg.length} 次 / prompt ${r.prompts}`);
            ok("  不弹就地编辑框（prompt = 0）", r.prompts === 0, `prompt ${r.prompts}`);
            const p = r.dlg[0] || {};
            ok("  payload.id 正确", p.id === qfs[0].id, String(p.id));
            ok("  payload.symbolType 正确", /^Breaker_/i.test(String(p.symbolType || "")), String(p.symbolType));
            ok("  payload.displayTag = 设备标识符（非空）", !!String(p.displayTag || "").trim(), String(p.displayTag));
            ok("  payload.functionText 字段存在", "functionText" in p, JSON.stringify(p.functionText));
            ok("  先发选中事件（带连接点代号）", r.sel.length >= 1, r.sel.map((m) => m.type).join(","));
        } else {
            ok("页A 找到断路器", false, "0 个");
        }

        // ── A2 PDP：双击 → 属性弹窗，displayTag = 电位名 ──
        if (pfps.length) {
            const target = pfps.find((x) => String(x.label).trim() !== "") || pfps[0];
            const r = await dbl(target.id, target.label);
            ok("双击电位定义点 → 属性弹窗（1 次）", r.dlg.length === 1, `${r.dlg.length} 次`);
            const p = r.dlg[0] || {};
            ok("  displayTag = 电位名（data.label）", String(p.displayTag || "") === String(target.label || ""),
                `payload="${p.displayTag}" data.label="${target.label}"`);
            ok("  不弹就地编辑框（prompt = 0）", r.prompts === 0, `prompt ${r.prompts}`);
            if (r.dlg.length !== 1) {
                console.log(`     诊断: hit=${JSON.stringify(r.hit)} msgs=${JSON.stringify((r.all || []).map((m) => m.type))}`);
                const diag = await ev(`(() => {
                    const c = window.graph.getCellById(${JSON.stringify(target.id)});
                    const v = window.graph.findViewByCell(c);
                    const box = v.container.getBoundingClientRect();
                    const hitEls = Array.from(v.container.querySelectorAll("[data-hit='1']")).map(e => e.tagName + "." + (e.getAttribute("class")||""));
                    const pts = [];
                    for (const fx of [0.2, 0.5, 0.8]) for (const fy of [0.2, 0.5, 0.8]) {
                        const x = box.left + box.width * fx, y = box.top + box.height * fy;
                        const el = document.elementFromPoint(x, y);
                        const cid = el && el.closest ? (el.closest(".x6-cell") || {}).getAttribute?.("data-cell-id") : null;
                        pts.push({ fx, fy, tag: el ? el.tagName : null, cls: el ? (el.getAttribute("class")||"").slice(0,30) : null, cell: cid || "" });
                    }
                    return { box: { w: Math.round(box.width), h: Math.round(box.height), l: Math.round(box.left), t: Math.round(box.top) },
                             hitEls, pts };
                })()`);
                console.log("     " + JSON.stringify(diag));
            }
        }

        // ── A3 文本：双击 → 属性弹窗（不就地编辑） ──
        if (texts.length) {
            const r = await dbl(texts[0].id, "TextNote");
            ok("双击文本 → 属性弹窗（不就地编辑）", r.dlg.length === 1 && r.prompts === 0,
                `dlg ${r.dlg.length} / prompt ${r.prompts}`);
        } else {
            console.log("  （页A 无 TextNote，跳过文本双击）");
        }

        // ── A4 图框：保留自身行为（不回属性弹窗） ──
        if (frames.length) {
            const r = await dbl(frames[0].id, "A3");
            ok("双击图框 → 不发元件属性弹窗（保留标题栏编辑）", r.dlg.length === 0, `${r.dlg.length} 次`);
        }

        // ═══════════ 页 B：电机控制（按钮 / 线圈 / 触点 / 热继） ═══════════
        await loadPage(pgMotor);
        const btns = await pickCell((c) => /^Button_/i.test(c.symbolType));
        const coils = await pickCell((c) => /KM_Contactor_Coil/i.test(c.symbolType));
        const frs = await pickCell((c) => /FR_/i.test(c.symbolType));
        console.log(`\n页B 元件：按钮 ${btns.length} / 线圈 ${coils.length} / 热继 ${frs.length}`);

        if (btns.length) {
            const r = await dbl(btns[0].id, btns[0].label);
            ok("双击按钮 → 属性弹窗（1 次，无 prompt）", r.dlg.length === 1 && r.prompts === 0,
                `dlg ${r.dlg.length} / prompt ${r.prompts}`);
        }
        if (coils.length) {
            const r = await dbl(coils[0].id, coils[0].label);
            ok("双击线圈 → 属性弹窗（1 次，无 prompt）", r.dlg.length === 1 && r.prompts === 0,
                `dlg ${r.dlg.length} / prompt ${r.prompts}`);
        }
        if (frs.length) {
            const r = await dbl(frs[0].id, frs[0].label);
            ok("双击热继电器 → 属性弹窗（1 次，无 prompt）", r.dlg.length === 1 && r.prompts === 0,
                `dlg ${r.dlg.length} / prompt ${r.prompts}`);
        }

        // ═══════ 三核心参数回写：模拟宿主点「确定」后下发的 5 条指令 ═══════
        //   设备标识符 → updateCellLabel
        //   连接点代号 → updateCellAttributes({连接点代号: ...})  [弹窗 SaveModel 走 UpsertCanvasAttribute]
        //   功能文本   → updateCellFunctionText
        //   结构标识符 → updateCellStructure（高层/位置，属标识符的组成部分）
        console.log("\nC. 三个核心参数回写（模拟宿主下发）");
        const writeTarget = coils[0] || qfs[0] || btns[0];
        if (!writeTarget) {
            ok("找到回写测试目标", false, "无");
        } else {
            const before = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const d = c.getData() || {};
                const a = c.getAttrs() || {};
                return { label: String(d.label||""), symbolType: String(d.symbolType||""),
                         attrCount: Object.keys(d.attributes||{}).length,
                         ports: (a.ports && a.ports.groups && Object.keys(a.ports.groups).length) || 0 };
            })()`);

            // ① 设备标识符
            await ev(`window.updateCellLabel(${JSON.stringify(writeTarget.id)}, "KM9");`);
            await sleep(80);
            const r1 = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const d = c.getData() || {}, a = c.getAttrs() || {};
                const domTexts = Array.from(c.findView(window.graph)?.container?.querySelectorAll("text") || []).map(t => t.textContent.trim());
                return { dataLabel: String(d.label||""), attrLabel: a.label ? String(a.label.text||"") : null,
                         symbolType: String(d.symbolType||""), attrCount: Object.keys(d.attributes||{}).length,
                         domTexts: domTexts.filter(Boolean).slice(0, 8) };
            })()`);
            ok("① 设备标识符改得动（data.label）", r1.dataLabel === "KM9", `data.label="${r1.dataLabel}"`);
            ok("  画布文字同步（attrs.label.text 或 DOM）",
                (r1.attrLabel === null || r1.attrLabel === "KM9") && (r1.domTexts.includes("KM9") || r1.attrLabel === "KM9"),
                `attrLabel="${r1.attrLabel}" dom=${JSON.stringify(r1.domTexts.slice(0, 4))}`);
            ok("  身份未丢（symbolType 保持）", r1.symbolType === before.symbolType && !!r1.symbolType,
                `${before.symbolType} → ${r1.symbolType}`);
            ok("  属性表未丢（attributes 条数不变）", r1.attrCount === before.attrCount, `${before.attrCount} → ${r1.attrCount}`);

            // ② 结构标识符（完整设备标识符 = 高层+位置-位号）
            await ev(`window.updateCellStructure(${JSON.stringify(writeTarget.id)}, "E1", "LOC1");`);
            await sleep(80);
            const r2 = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const d = c.getData() || {}, a = c.getAttrs() || {};
                return { higher: String(d.higherLevel||""), loc: String(d.location||""),
                         fullTag: a.fullTag ? String(a.fullTag.text||"") : null };
            })()`);
            ok("② 结构标识符落 cell.data", r2.higher === "E1" && r2.loc === "LOC1", `=E1+LOC1`);
            ok("  完整标识符文本 =高层+位置-位号",
                r2.fullTag === null || r2.fullTag === "=E1+LOC1-KM9", `fullTag="${r2.fullTag}"`);

            // ②-2 ★ 结构标识符「改名」在画布上的级联（用户报障"修改后保存无效"）
            const rn = await ev(`(() => {
                const res1 = window.__renameStructureCode("HigherLevel", "E1", "E9");
                const res2 = window.__renameStructureCode("Location", "LOC1", "LOC9");
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const d = c.getData() || {}, a = c.getAttrs() || {};
                return { h1: res1 && res1.changed, h2: res2 && res2.changed,
                         higher: String(d.higherLevel||""), loc: String(d.location||""),
                         fullTag: a.fullTag ? String(a.fullTag.text||"") : null };
            })()`);
            ok("②-2 改名级联：图元 data.higherLevel / location 同步改写",
                rn.h1 === 1 && rn.h2 === 1 && rn.higher === "E9" && rn.loc === "LOC9",
                `changed=${rn.h1}/${rn.h2} ⇒ =${rn.higher}+${rn.loc}`);
            ok("  完整标识符文本随之刷新，且不含 & 段",
                rn.fullTag === null || (rn.fullTag === "=E9+LOC9-KM9" && rn.fullTag.indexOf("&") < 0),
                `fullTag="${rn.fullTag}"`);
            // 还原（后续 ⑤ 断言仍按 =E1+LOC1 校验存档）
            await ev(`window.__renameStructureCode("HigherLevel", "E9", "E1"); window.__renameStructureCode("Location", "LOC9", "LOC1");`);
            await sleep(60);

            // ③ 功能文本
            await ev(`window.updateCellFunctionText(${JSON.stringify(writeTarget.id)}, "主接触器线圈");`);
            await sleep(80);
            const r3 = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const d = c.getData() || {}, a = c.getAttrs() || {};
                return { ft: String(d.functionText||""),
                         funcText: a.funcText ? String(a.funcText.text||"") : null,
                         funcTag: a.funcTag ? String(a.funcTag.text||"") : null };
            })()`);
            ok("③ 功能文本落 cell.data", r3.ft === "主接触器线圈", `functionText="${r3.ft}"`);
            ok("  功能文本同步到图元文字",
                r3.funcText === null || r3.funcText === "主接触器线圈",
                `funcText="${r3.funcText}"`);

            // ④ 连接点代号 = **端口标签**（端口旁边那几个字），不是属性表条目
            //   用户定版 2026-10-27：「端口旁边的才是连接点代号」，且顺序「上组全列 → 下组全列」。
            const portBefore = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const info = window.getCellDisplayInfo(c.id);
                return { names: (info.ports||[]).map(p => p.name), ids: (info.ports||[]).map(p => p.id) };
            })()`);
            ok("④ 端口有真实连接点代号", portBefore.names.length > 0 && portBefore.names.every(n => String(n).trim() !== ""),
                JSON.stringify(portBefore.names));

            // ★ 用户 2026-10-27：「整个是允许改变的」——整串代号都能改（不限个数/位置）
            const newNames = portBefore.names.map((n, i) => (i === 0 ? "9" : i === 1 ? "7" : n));
            const fullRename = portBefore.names.map((_, i) => String(11 + i));   // 全部改成 11/12/13…
            // 走宿主真实链路：弹窗把"连接点代号"当普通属性发下来 → 前端必须转成端口标签
            await ev(`window.updateCellAttributes(${JSON.stringify(writeTarget.id)}, ${JSON.stringify(JSON.stringify({ "连接点代号": newNames.join("¶") }))});`);
            await sleep(120);
            const r4 = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const d = c.getData() || {};
                const info = window.getCellDisplayInfo(c.id);
                const attrs = c.getAttrs() || {};
                const specText = attrs.spec ? String(attrs.spec.text || "") : "";
                const view = window.graph.findViewByCell(c);
                // 端口旁的标签是真实 DOM（.x6-port-label）——"数据改了但界面没变"是用户原话
                const domLabels = view && view.container
                    ? Array.from(view.container.querySelectorAll(".x6-port-label")).map(e => e.textContent.trim()).filter(Boolean)
                    : [];
                return { names: (info.ports||[]).map(p => p.name),
                         ids: (info.ports||[]).map(p => p.id),
                         hasAttrKey: (d.attributes||{})["连接点代号"] !== undefined,
                         specText, domLabels, symbolType: String(d.symbolType||"") };
            })()`);
            ok("  连接点代号落到**端口标签**上", r4.names[0] === "9" && r4.names[1] === "7",
                `${JSON.stringify(portBefore.names)} → ${JSON.stringify(r4.names)}`);
            ok("  端口 id 不变（导线挂接点不能断）", JSON.stringify(r4.ids) === JSON.stringify(portBefore.ids),
                JSON.stringify(r4.ids));
            ok("  不再写 data.attributes[连接点代号]（消灭第二真源）", r4.hasAttrKey === false,
                r4.hasAttrKey ? "仍存在" : "已清除");
            ok("  不再混进「描述」文字（spec 不含代号）",
                !/9\s*7|A1|¶/.test(r4.specText), `spec="${r4.specText}"`);
            ok("  端口旁边的标签**真的刷新了**（DOM 也要变，不能只改数据）",
                r4.domLabels.length > 0 && r4.domLabels.includes("9") && r4.domLabels.includes("7"),
                `DOM=${JSON.stringify(r4.domLabels.slice(0, 8))}`);
            ok("  改属性后身份未丢", r4.symbolType === before.symbolType, r4.symbolType);

            // ④-1 「整个都允许改」：一次把全部端口代号换掉，全部生效 + DOM 全变
            await ev(`window.updateCellAttributes(${JSON.stringify(writeTarget.id)}, ${JSON.stringify(JSON.stringify({ "连接点代号": fullRename.join("¶") }))});`);
            await sleep(140);
            const r4b = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const info = window.getCellDisplayInfo(c.id);
                const view = window.graph.findViewByCell(c);
                const domLabels = view && view.container
                    ? Array.from(view.container.querySelectorAll(".x6-port-label")).map(e => e.textContent.trim()).filter(Boolean) : [];
                return { names: (info.ports||[]).map(p => p.name), ids: (info.ports||[]).map(p => p.id), domLabels };
            })()`);
            ok("④-1 整串代号一起改，全部端口都生效",
                JSON.stringify(r4b.names) === JSON.stringify(fullRename),
                `${JSON.stringify(r4b.names)}`);
            ok("  整串改名后 DOM 标签同步（端口旁边全部变）",
                fullRename.every((n) => r4b.domLabels.includes(n)),
                `DOM=${JSON.stringify(r4b.domLabels.slice(0, 8))}`);
            ok("  整串改名不影响端口 id（导线/PLC 映射仍能对上）",
                JSON.stringify(r4b.ids) === JSON.stringify(portBefore.ids), JSON.stringify(r4b.ids));
            // 还原成原代号，避免后面 ⑤ 断言拿到 11/12
            await ev(`window.updateCellAttributes(${JSON.stringify(writeTarget.id)}, ${JSON.stringify(JSON.stringify({ "连接点代号": newNames.join("¶") }))});`);
            await sleep(100);

            // ④-1b ★ 用户报障「端口显示 json 字符串」：宿主按既有约定**双序列化**下发
            //   （JS 收到的是字符串 '[{"id":"A1","name":"13"}]'），必须按 id 解析，
            //   绝不能把 JSON 碎片当代号写到端口上。
            const dblPayload = JSON.stringify(JSON.stringify([
                { id: portBefore.ids[0], name: "13" },
                { id: portBefore.ids[1], name: "14" },
            ]));
            await ev(`window.updateCellPortNames(${JSON.stringify(writeTarget.id)}, ${dblPayload});`);
            await sleep(140);
            const r4c = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(writeTarget.id)});
                const info = window.getCellDisplayInfo(c.id);
                const view = window.graph.findViewByCell(c);
                const domLabels = view && view.container
                    ? Array.from(view.container.querySelectorAll(".x6-port-label")).map(e => e.textContent.trim()).filter(Boolean) : [];
                return { names: (info.ports||[]).map(p => p.name), domLabels };
            })()`);
            const jsonish = (arr) => (arr || []).some((s) => /[\[\]{}"]/.test(String(s)));
            ok("④-1b 宿主双序列化下发（JSON 字符串）按 id 正确解析",
                r4c.names[0] === "13" && r4c.names[1] === "14",
                JSON.stringify(r4c.names));
            ok("  端口绝不显示 JSON 残片（无 {}[]\" 字符）",
                !jsonish(r4c.names) && !jsonish(r4c.domLabels),
                `DOM=${JSON.stringify(r4c.domLabels.slice(0, 6))}`);
            // 还原成 ④ 的值，供 ⑤ 存档断言使用
            await ev(`window.updateCellAttributes(${JSON.stringify(writeTarget.id)}, ${JSON.stringify(JSON.stringify({ "连接点代号": newNames.join("¶") }))});`);
            await sleep(100);


            // ④-2 三相器件顺序：「成对的上、下」⇒ 同列上下成对依次串（1¶2¶3¶4¶5¶6）
            const br = await pickCell((c) => /^Breaker_3P$/i.test(c.symbolType));
            if (br.length) {
                const order = await ev(`(() => {
                    const info = window.getCellDisplayInfo(${JSON.stringify(br[0].id)});
                    return { names: (info.ports||[]).map(p => p.name),
                             groups: (info.ports||[]).map(p => p.group),
                             xs: (info.ports||[]).map(p => p.x),
                             ys: (info.ports||[]).map(p => p.y) };
                })()`);
                // 判据：x 非递减（列优先）；同一列内 y 递增（上→下）
                const colsOk = order.xs.every((v, i) => i === 0 || order.xs[i - 1] <= v);
                let pairsOk = true;
                for (let i = 1; i < order.xs.length; i++) {
                    if (order.xs[i] === order.xs[i - 1] && !(order.ys[i - 1] < order.ys[i])) pairsOk = false;
                }
                // 三相断路器：6 个端口应正好是 3 列 × 2 行
                const threePairs = order.xs.length === 6
                    && JSON.stringify([...new Set(order.xs)]) === JSON.stringify([...new Set(order.xs)].sort((a, b) => a - b))
                    && new Set(order.xs).size === 3;
                ok("④-2 连接点代号「成对的上、下」（同列上下成对，1¶2¶3¶4¶5¶6）",
                    colsOk && pairsOk && threePairs,
                    `names=${JSON.stringify(order.names)} xs=${JSON.stringify(order.xs)} ys=${JSON.stringify(order.ys)}`);
            }

            // ⑤ 存档判据：toJSON 里能读到三处改动（连接点代号看 ports.items 的标签）
            const saved = await ev(`(() => {
                const j = window.graph.toJSON();
                const cell = (j.cells||[]).find(c => c.id === ${JSON.stringify(writeTarget.id)}) || {};
                const d = cell.data || {};
                const items = ((cell.ports||{}).items) || [];
                return { label: d.label, higher: d.higherLevel, loc: d.location,
                         ft: d.functionText,
                         portLabels: items.map(it => ((it.attrs||{}).text||{}).text || "") };
            })()`);
            ok("⑤ 存档序列化包含三核心参数 + 端口标签",
                saved.label === "KM9" && saved.higher === "E1" && saved.ft === "主接触器线圈"
                && saved.portLabels[0] === "9" && saved.portLabels[1] === "7",
                JSON.stringify(saved));
        }

        // ═══════ PDP 电位名回写（用户核心报障：双击改的不是电位定义） ═══════
        await loadPage(pgPower);
        const pdp2 = await pickCell((c) => /^Potential_(Definition|Connection)_Point$/i.test(c.symbolType) && String(c.label).trim() !== "");
        if (pdp2.length) {
            const id = pdp2[0].id, oldName = pdp2[0].label;
            // 改名前先记下该 PDP 所连导线的电位，改名后应整体跟着变
            const beforeEdge = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(id)});
                const edges = window.graph.getEdges().filter(e => {
                    const s = e.getSourceCellId && e.getSourceCellId();
                    const t = e.getTargetCellId && e.getTargetCellId();
                    return s === c.id || t === c.id;
                });
                return edges.map(e => String((e.getData()||{}).potential || ""));
            })()`);

            // ★ 测试值必须落在 normalizePotential 的配色白名单内（L1/L2/L3/L/N/PE/+24V/0V）：
            //   白名单外的名字（如 L9）会被判成无电位 ⇒ 导线退回默认色，属既有设计
            //   （POTENTIAL_COLORS 只收录标准电位），不是本次回写链路的缺陷。
            const NEWPOT = "L2";
            await ev(`window.updateCellLabel(${JSON.stringify(id)}, ${JSON.stringify(NEWPOT)});`);
            await sleep(200);
            const r = await ev(`(() => {
                const c = window.graph.getCellById(${JSON.stringify(id)});
                const d = c.getData() || {}, a = c.getAttrs() || {};
                const edges = window.graph.getEdges().filter(e => {
                    const s = e.getSourceCellId && e.getSourceCellId();
                    const t = e.getTargetCellId && e.getTargetCellId();
                    return s === c.id || t === c.id;
                });
                return { label: String(d.label||""),
                         potName: String(d.potentialName||""),
                         attrPot: String((d.attributes||{})["电位名称"]||""),
                         potText: a.potName ? String(a.potName.text||"") : null,
                         potFill: a.potName ? String(a.potName.fill||"") : null,
                         symbolType: String(d.symbolType||""),
                         edgePots: edges.map(e => String((e.getData()||{}).potential || "")) };
            })()`);
            ok("PDP 改电位名 = 改真源 data.label", r.label === NEWPOT, `"${oldName}" → "${r.label}"`);
            ok("  data.potentialName 同步（8.Terminal 导线电位播种用）", r.potName === NEWPOT, `"${r.potName}"`);
            ok("  attributes[电位名称] 同步（属性表/序列化用）", r.attrPot === NEWPOT, `"${r.attrPot}"`);
            ok("  图面文字 selector = potName 已跟着改（不是 label）", r.potText === NEWPOT, `potName.text="${r.potText}"`);
            ok("  电位色随名字重算（potName.fill 非空）", !!String(r.potFill || "").trim(), String(r.potFill));
            ok("  所连导线电位跟着改名",
                beforeEdge.length === 0 || r.edgePots.every((p) => p === NEWPOT),
                `${JSON.stringify(beforeEdge)} → ${JSON.stringify(r.edgePots)}`);
            ok("  改后仍是电位源（symbolType 未丢）", /^Potential_(Definition|Connection)_Point$/.test(r.symbolType), r.symbolType);
            // 还原，避免污染后续（探针不落盘，纯内存）
            await ev(`window.updateCellLabel(${JSON.stringify(id)}, ${JSON.stringify(oldName)});`);
        }

        console.log(`\n结果：${pass} PASS / ${fail} FAIL`);
    } finally {
        try { child.kill(); } catch (e) { }
    }
}

main().then(() => process.exit(fail ? 1 : 0)).catch((e) => { console.error(e); process.exit(2); });
