#!/usr/bin/env node
// ============================================================
// verify-clipboard-contract.js —— 画布「多选复制 / 跨图纸粘贴」契约（静态）
//
//   背景（用户需求）：多选元件跨图纸复制、粘贴。
//   实测过的两个真缺陷（都已修，见 probe-cross-page-clipboard.mjs）：
//    ① 原剪贴板存**活 cell 引用**，切页 loadDiagram→clearCells() 后引用变成空壳
//       （无 data / 无 position，全落 (30,30)）⇒ 跨图纸粘贴形同虚设；
//    ② 位号/线号用**全局计数器**，不看目标页已占用值 ⇒ 粘到已有 KM1/KM2 的页面
//       会再产一份重复位号。
//   修法：快照剪贴板（toJSON + createNode/createEdge 重建）+ 位号/线号按目标页分配。
//
//   本套件锁住这些关键点，防回归；行为验证由浏览器探针负责。
// ============================================================

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const JS = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js");

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
    if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
    else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const section = (t) => out.push("", "── " + t + " ──────────────────────────────");
const read = (n) => readFileSync(resolve(JS, n), "utf8");

const inter = read("5.interactions.js");
const junctions = read("6.junctions.js");
const menu = read("12.rightmenu.js");
const allSh = readFileSync(resolve(__dirname, "verify-all.sh"), "utf8");

// ============================================================
section("1. 快照剪贴板（跨图纸的命门）");

ok("复制走快照：nodes/edges 存 toJSON()，不是活引用",
    /nodes: nodes\.map\(n => n\.toJSON\(\)\)/.test(inter)
    && /edges: edges\.map\(e => e\.toJSON\(\)\)/.test(inter));
ok("粘贴用 createNode/createEdge 重建（与源页图元解耦）",
    /const created = graph\.createNode\(opts\)/.test(inter)
    && /const createdEdge = graph\.createEdge\(eopts\)/.test(inter));
ok("重建时重新分配 id（绝不复用源页 id）",
    /delete opts\.id;[^\n]*\n\s*opts\.id = freshId\('n'\)/.test(inter)
    && /delete eopts\.id;[^\n]*\n\s*eopts\.id = freshId\('e'\)/.test(inter));
ok("旧 id → 新 cell 映射表在（导线重连的前提）",
    /const oldToNewMap = new Map\(\)/.test(inter)
    && /oldToNewMap\.set\(snap\.id, created\)/.test(inter));
ok("导线重连按快照 source/target 的端口原样绑定",
    /eopts\.source = \{ cell: newSourceNode\.id, port: snap\.source\.port \}/.test(inter)
    && /eopts\.target = \{ cell: newTargetNode\.id, port: snap\.target\.port \}/.test(inter));
ok("只重连两端都在选区内的导线（半条线不克隆）",
    /oldToNewMap\.has\(sId\) && oldToNewMap\.has\(tId\)/.test(inter));

// ============================================================
section("2. 位号 / 线号按目标页分配");

ok("getNextDesignator 扫当前页同前缀最大值（∪ 计数器取大）",
    /maxSeen = Math\.max\(maxSeen, parseInt\(m\[1\], 10\)\)/.test(inter)
    && /Math\.max\(maxSeen, window\._designatorCounters\[prefix\] \|\| 0\) \+ 1/.test(inter));
ok("端子位号保持每图各自计数（行业惯例，不扫页）",
    /if \(symbolType === "Terminal"\) \{\s*\n\s*window\._terminalCounter \+= 1;/.test(inter));
ok("nextWireNumberForCurrentPage 存在且扫当前页线号",
    /window\.nextWireNumberForCurrentPage = function/.test(junctions)
    && /graph\.getEdges\(\) \|\| \[\]\)\.forEach/.test(junctions));
ok("nextWireNumber 本体未被改（线号重排依赖纯计数器）",
    /window\.nextWireNumber = function \(\) \{\s*\n\s*const r = window\.WIRE_NUMBER_RULE;\s*\n\s*r\.counter \+= r\.step;/.test(junctions));
ok("粘贴的新线号走 ForCurrentPage 版本",
    /const newWireNum = nextWireNumberForCurrentPage\(\)/.test(inter));
ok("布线/注释类符号不重排位号（跳线/T/拐角/中断点/电位点/铭牌/图框…）",
    /const ROUTING_TYPES = new Set\(\[/.test(inter)
    && /"Wire_Jumper", "TNode", "Corner", "InterruptionPoint", "Potential_Definition_Point"/.test(inter)
    && /symbolType && !ROUTING_TYPES\.has\(symbolType\)/.test(inter));

// ============================================================
section("3. 对外接口与右键入口");

ok("window.copySelectedCells / pasteClipboardCells / hasClipboardData 三件套暴露",
    /window\.copySelectedCells = function/.test(inter)
    && /window\.pasteClipboardCells = function/.test(inter)
    && /window\.hasClipboardData = function/.test(inter));
ok("Ctrl+C / Ctrl+V 快捷键委托给三件套（不再是两大坨内联逻辑）",
    /const count = window\.copySelectedCells\(\);/.test(inter)
    && /const count = window\.pasteClipboardCells\(\);/.test(inter));
ok("节点右键菜单有「复制到剪贴板 (可跨图纸)」",
    /text: "📋 复制到剪贴板 \(可跨图纸\)"/.test(menu));
ok("节点右键菜单有「粘贴剪贴板 (跨图纸)」",
    /text: "📌 粘贴剪贴板 \(跨图纸\)"/.test(menu));
ok("空白处右键按剪贴板非空条件显示粘贴项",
    /\.\.\.\(window\.hasClipboardData && window\.hasClipboardData\(\) \? \[\{/.test(menu));
ok("粘贴后刷新 T 节点 + 自动选中新图元",
    /scheduleJunctionUpdate\(\)/.test(inter)
    && /selection\.select\(newlyCreatedCells\)/.test(inter));

// ============================================================
section("4. 浏览器探针登记");

const probe = resolve(__dirname, "probe-cross-page-clipboard.mjs");
ok("probe-cross-page-clipboard.mjs 存在", existsSync(probe));
ok("探针已登记进 verify-all.sh（--with-browser 段）",
    /probe-cross-page-clipboard\.mjs/.test(allSh));
if (existsSync(probe)) {
    const p = readFileSync(probe, "utf8");
    ok("探针覆盖：翻页粘贴 / 位号不撞车 / 线号不撞车 / id 唯一 / 同轴铁律",
        /位号不与目标页已有位号撞车/.test(p) && /线号不与目标页已有线号重复/.test(p)
        && /图元 id 全图唯一/.test(p) && /同轴铁律/.test(p));
}

// ============================================================
section("5. 汇总");
out.push("", `合计：${pass} PASS / ${fail} FAIL`);
console.log(out.join("\n"));
process.exit(fail === 0 ? 0 : 1);
