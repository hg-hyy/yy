#!/usr/bin/env node
// ============================================================
// 蓝图静态同轴校验器（免起浏览器，抓坐标错）
//
//   逐边用「SYMBOL_DEFS 端口真源」重算两端世界坐标，断言同轴
//   （|dx|<=0.75 或 |dy|<=0.75）—— 即导线铁律①的 Node 侧预检。
//
//   ★ 自包含（2026-10-23）：符号真源 = skill 自带 runtime/Electrical/js/，
//     不再依赖 TestStudio 仓库；默认校验 skill 自带蓝本 runtime/blueprint.mjs。
//
//   用法：
//     node check-coords.mjs [build-script.mjs]
//
//   退出码：0 = 全部同轴；1 = 有不同轴/端口算不出；2 = 符号真源缺失或参数错。
// ============================================================
import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const HERE = dirname(fileURLToPath(import.meta.url));
const RUNTIME = resolve(HERE, "..", "runtime");
const JS = resolve(RUNTIME, "Electrical/js");
const DEF_FILES = ["2.symboldef.js", "3.graphdef.js", "13.systemdef.js"];
const DEFAULT_SCRIPT = resolve(RUNTIME, "blueprint.mjs");
const scriptPath = process.argv[2] ? resolve(process.argv[2]) : DEFAULT_SCRIPT;

// ── 1. 载入 SYMBOL_DEFS（打桩浏览器全局） ────────────────────────────
globalThis.window = globalThis;
globalThis.addEventListener = function () { };
globalThis.document = {
    addEventListener: function () { },
    createElement: function () { return { style: {} }; },
    getElementById: function () { return null; },
    body: {},
};
globalThis.snapToGridStep = function (v) { return Math.round(v / 10) * 10; };
globalThis.SYMBOL_DEFS = {};
globalThis.graph = { on: function () { }, getNodes: () => [], getEdges: () => [] };
let missingDefs = [];
for (const f of DEF_FILES) {
    const p = resolve(JS, f);
    if (!existsSync(p)) { missingDefs.push(f); continue; }
    try { (0, eval)(readFileSync(p, "utf8")); }
    catch (e) { console.log("⚠ " + f + " 载入中断（已载入的部分仍可用）: " + e.message); }
}
const DEFS = globalThis.SYMBOL_DEFS || {};
// 13.systemdef.js 末尾的 attachSystemCablePorts 可能因桩不全而中断 ⇒ 兜底按 PLAN 补
(function attachSysPortsFallback() {
    const snap = globalThis.snapToGridStep;
    const PLAN = {
        Sys_Cabinet: [
            { g: "bottom", at: 0.14 }, { g: "bottom", at: 0.28 }, { g: "bottom", at: 0.42 },
            { g: "bottom", at: 0.58 }, { g: "bottom", at: 0.72 }, { g: "bottom", at: 0.86 },
            { g: "left", at: 0.5 }, { g: "right", at: 0.5 }, { g: "bottom", at: 0.93 },
        ],
    };
    for (const [key, specs] of Object.entries(PLAN)) {
        const def = DEFS[key];
        if (!def || (Array.isArray(def.ports) && def.ports.length)) continue;
        const W = def.width, H = def.height;
        const bySide = {}; let seq = 0;
        for (const s of specs) {
            const id = "C" + (++seq);
            const vertical = (s.g === "left" || s.g === "right");
            const along = snap((vertical ? H : W) * s.at);
            const b = bySide[s.g] || (bySide[s.g] = { g: s.g, ids: [], xs: [], ys: [] });
            b.ids.push(id);
            b.xs.push(s.g === "left" ? 0 : s.g === "right" ? W : along);
            b.ys.push(s.g === "top" ? 0 : s.g === "bottom" ? H : along);
        }
        def.ports = Object.keys(bySide).map((k) => bySide[k]);
    }
})();
console.log("SYMBOL_DEFS:", Object.keys(DEFS).length, "项");
// ★ 修假绿（2026-10-23）：符号真源缺失时曾输出"✓ 全部同轴"退出 0，
//   后续 CDP 阶段才崩。真源不在直接判失败，不让错误流到下一步。
if (missingDefs.length || Object.keys(DEFS).length === 0) {
    console.error(`✗ 符号真源缺失（${JS}${missingDefs.length ? "，缺 " + missingDefs.join("/") : ""}）`);
    console.error("  skill 的 runtime/Electrical/ 不完整——请确认整个 skill 目录（含 runtime/）被完整拷贝。");
    process.exit(2);
}

// ── 2. 从构建脚本抽 PAGES 并求值（打桩 helper，与蓝本同构） ──────────
if (!existsSync(scriptPath)) { console.error("找不到 " + scriptPath); process.exit(2); }
// ★ 行尾归一：Windows 检出（autocrlf）可能是 CRLF，"\n];" 锚点会匹配不上
const script = readFileSync(scriptPath, "utf8").replace(/\r\n/g, "\n");
const start = script.indexOf("const PAGES = [");
if (start < 0) { console.error("脚本里找不到 const PAGES = ["); process.exit(2); }
const end = script.indexOf("\n];", start) + 3;
const helpers = `
var RAIL_GROOVE_CY = 17.5;
var SYM_H = { Graph_Breaker_3P:81, Graph_Breaker_2P:81, Graph_KM_Contactor:85, Graph_FR_ThermalRelay:110, Graph_Terminal:42.5, Graph_Terminal_PE:48.6 };
function n(id, type, x, y, label, attributes, extra) {
  return Object.assign({ id: id, type: type, x: x, y: y, label: label, attributes: attributes || null }, extra || {});
}
function w(from, fromPort, to, toPort, wireNumber, vertices, potential, spec, usage) {
  var cell = { from: from, fromPort: fromPort, to: to, toPort: toPort, wireNumber: wireNumber, vertices: vertices || null };
  if (potential) cell.potential = potential;
  if (spec) cell.spec = spec;
  if (usage) cell.usage = usage;
  return cell;
}
function PDP(id, x, y, pot, voltage, section, color) {
  return n(id, "Potential_Definition_Point", x + 7, y + 12, pot, { "电位名称": pot, "电压等级": voltage, "导线截面": section, "导线颜色": color });
}
function XT(id, x, y, label, strip, func) {
  return n(id, "Terminal", x, y, label, { "端子排": strip, "功能": func }, { attrs: { stripTag: { text: strip } } });
}
function railCenterY(railY, type) { return Math.round((railY + RAIL_GROOVE_CY - SYM_H[type] / 2) * 10) / 10; }
`;
let PAGES;
try {
    PAGES = (0, eval)(helpers + script.slice(start, end).replace(/^const PAGES = /, "var PAGES = ") + "\n;PAGES;");
} catch (e) { console.error("PAGES 求值失败: " + e.message); process.exit(2); }
console.log("蓝图:", scriptPath.split(/[\\/]/).pop(), " 页数:", PAGES.length, "\n");

// ── 3. 端口世界坐标（方向表优先 → def.ports 分组 → Sys PLAN） ─────────
function portWorld(node, portId) {
    const def = DEFS[node.type];
    if (!def) return null;
    const W = node.width || def.width, H = node.height || def.height;
    const dirTables = {
        InterruptionPoint: globalThis.INTERRUPTION_DIRECTIONS,
        TNode: globalThis.TNODE_DIRECTIONS,
        Corner: globalThis.CORNER_DIRECTIONS,
        Terminal: globalThis.TERMINAL_DIRECTIONS,
    };
    const dir = node.dir || def.defaultDirection;
    const tbl = dirTables[node.type];
    if (tbl && dir && tbl[dir] && Array.isArray(tbl[dir].ports)) {
        for (const p of tbl[dir].ports) {
            if (String(p.id) === String(portId)) return { x: node.x + p.x, y: node.y + p.y };
        }
    }
    if (Array.isArray(def.ports)) {
        for (const grp of def.ports) {
            const i = (grp.ids || []).map(String).indexOf(String(portId));
            if (i < 0) continue;
            const x = grp.xs && grp.xs[i] !== undefined ? grp.xs[i] : (grp.g === "right" ? W : 0);
            const y = grp.ys && grp.ys[i] !== undefined ? grp.ys[i] : (grp.g === "bottom" ? H : 0);
            return { x: node.x + x, y: node.y + y };
        }
    }
    return null;
}

// ── 4. 逐边断言 ─────────────────────────────────────────────────────
// 铁律①~④只约束原理图；系统图/安装板/表单页豁免（与前端 wireIronApplies() 同源，
// 2026-10-18 范围修正：system 页两端天然不对齐，L/Z 形由程序自动路由并固化拐点）
const EXEMPT_KINDS = new Set(["system", "graphic", "table"]);
const TOL = 0.75;
let bad = 0, edges = 0, exemptEdges = 0;
const exemptPages = [];
for (const p of PAGES) {
    const kind = String(p.sheetKind || "").toLowerCase();
    if (EXEMPT_KINDS.has(kind)) {
        exemptEdges += (p.edges || []).length;
        exemptPages.push(`${p.id}(${kind})`);
        continue;
    }
    const byId = {};
    for (const nd of (p.nodes || [])) byId[nd.id] = nd;
    for (const e of (p.edges || [])) {
        edges++;
        const a = byId[e.from], b = byId[e.to];
        if (!a || !b) { console.log(`✗ [${p.id}] ${e.from}→${e.to} 节点缺失`); bad++; continue; }
        const pa = portWorld(a, e.fromPort), pb = portWorld(b, e.toPort);
        if (!pa || !pb) {
            console.log(`✗ [${p.id}] ${a.type}.${e.fromPort} → ${b.type}.${e.toPort} 端口算不出`);
            bad++;
            continue;
        }
        const dx = Math.abs(pa.x - pb.x), dy = Math.abs(pa.y - pb.y);
        if (dx > TOL && dy > TOL) {
            console.log(`✗ [${p.id}] ${e.wireNumber}: ${a.type}#${e.from}(${e.fromPort})@(${pa.x},${pa.y}) → `
                + `${b.type}#${e.to}(${e.toPort})@(${pb.x},${pb.y}) dx=${dx.toFixed(2)} dy=${dy.toFixed(2)}`);
            bad++;
        }
    }
}
console.log(`\n共 ${edges} 条边，不同轴 ${bad} 条`);
if (exemptEdges > 0) console.log(`另豁免 ${exemptEdges} 条（${exemptPages.join(", ")}——铁律⑥不约束对齐）`);

// ── 铁律 7 lint（2026-10-24 用户新增）：末分支 TNode(3) → IP ─────────────
//   IP 的语义是「跨页电位延续」。若 IP 只有这一条边（末端孤 IP），先提示确认：
//   该电位在本页之后若无页继续使用，应改用 Corner 拐点闭合（不要把 T 节点 + IP 当收口）。
//   ★ 仅告警，不影响退出码（跨页判断需要全工程上下文，留给设计者确认）。
const ipIncoming = new Map();
for (const p of PAGES) {
    for (const e of (p.edges || [])) {
        const k = p.id + ":" + e.to;
        ipIncoming.set(k, (ipIncoming.get(k) || 0) + 1);
    }
}
let rule7Hits = 0;
for (const p of PAGES) {
    const byId = {};
    for (const nd of (p.nodes || [])) byId[nd.id] = nd;
    for (const e of (p.edges || [])) {
        const a = byId[e.from], b = byId[e.to];
        if (!a || !b) continue;
        if (a.type === "TNode" && String(e.fromPort) === "3" && b.type === "InterruptionPoint") {
            const used = ipIncoming.get(p.id + ":" + e.to) || 0;
            if (used <= 1) {
                console.log(`⚠ [铁律7] ${p.title}：TNode(${a.id}).3 → IP(${b.id}) 末端孤 IP —— `
                    + `若该电位本页之后无页继续使用，改用 Corner 拐点闭合`);
                rule7Hits++;
            }
        }
    }
}
if (rule7Hits > 0)
    console.log(`⚠ 铁律7 lint：${rule7Hits} 处「末分支 TNode+IP」疑似 —— 无后续页时请改 Corner 收口`);

console.log(bad ? "✗ 蓝图有坐标错误，先修再上浏览器" : "✓ 全部同轴，可进入生成阶段");
process.exit(bad ? 1 : 0);
