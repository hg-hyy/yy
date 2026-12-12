#!/usr/bin/env node
// ====
// 接缝表面积盘点（不是断言套件，是"改哪里"的作业清单）
//
//   接缝收敛第一阶段已经把"怎么执行"收敛掉了（VM 只有 RunScriptAsync 一个出口）。
//   第二阶段是收敛"能执行什么"——把 100+ 个细粒度 window.* 命令合并成
//   领域级命令（如"应用单元格显示属性"一揽子，而不是 8 个 setter）。
//
//   本脚本不做断言，只回答三个问题：
//     ① 现在宿主一共调用多少个画布函数？调用点多少？
//     ② 哪些函数在 JS 里根本没有定义（拼写错误 / 死调用 / 已被删）？
//     ③ 按领域前缀分组后，哪些组可以直接合并（给出候选清单）？
//
//   用法：
//     node report-seam-surface.js              # 打印摘要
//     node report-seam-surface.js --write      # 另存 seam-surface-report.md
// ====

import { readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve, join, relative } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = resolve(__dirname, "../..");
const MOD = resolve(SRC, "ElectricalModule");
const JS = resolve(SRC, "TestStudio/wwwroot/Electrical/js");

const walk = (dir, ext) => {
  const out = [];
  for (const name of readdirSync(dir)) {
    const p = join(dir, name);
    const st = statSync(p);
    if (st.isDirectory()) {
      if (["obj", "bin", "node_modules", "tools"].includes(name)) continue;
      out.push(...walk(p, ext));
    } else if (name.endsWith(ext)) out.push(p);
  }
  return out;
};

// ─────────── ① 宿主侧调用面 ───────────
const csFiles = walk(MOD, ".cs");
const calls = new Map();      // fn -> {count, files:Set}
const msgTypes = new Map();   // postToHost type -> count
// 逐行去注释：注释里写的 window.xxx() 不算调用（否则自己写的修复说明会被当成死调用）
const codeOnly = (s) =>
  s.split(/\r?\n/).map((ln) => {
    const t = ln.trim();
    if (t.startsWith("//") || t.startsWith("/*") || t.startsWith("*")) return "";
    return ln.replace(/(^|\s)\/\/.*$/, "$1");
  }).join("\n");

for (const f of csFiles) {
  const s = codeOnly(readFileSync(f, "utf8"));
  for (const m of s.matchAll(/window\.([A-Za-z_]\w*)\s*\(/g)) {
    const e = calls.get(m[1]) ?? { count: 0, files: new Set() };
    e.count++;
    e.files.add(relative(MOD, f));
    calls.set(m[1], e);
  }
}

// ─────────── ② 画布侧定义面 ───────────
const jsFiles = readdirSync(JS).filter((n) => n.endsWith(".js"));
const defined = new Set();
const jsSource = new Map();
for (const n of jsFiles) {
  const s = readFileSync(join(JS, n), "utf8");
  jsSource.set(n, s);
  for (const m of s.matchAll(/window\.([A-Za-z_]\w*)\s*=/g)) defined.add(m[1]);
}
for (const [, s] of jsSource) {
  for (const m of s.matchAll(/postToHost\s*\(\s*\{[^}]*?\btype:\s*"([A-Za-z_]\w*)"/g)) {
    msgTypes.set(m[1], (msgTypes.get(m[1]) ?? 0) + 1);
  }
}

// ─────────── ③ 领域分组（合并候选）───────────
const GROUP_RULES = [
  ["命令面收敛入口（第二期）", /^(applyCellPatch|canvasBatch)$/],
  ["单元格显示属性", /^updateCell(Attributes|Parts|Label|Structure|DisplayProps|Port.*)$/],
  ["导出（图/清单/规格）", /^export[A-Z]/],
  ["AI 落图", /^(applyAiGeneratedDiagram|applySymbolManifest|applySymbolVariant|applyPlcSignals|loadDiagram|setSheetKind)$/],
  ["选中/编辑动作", /^(deleteSelectedCells|canvasUndo|canvasRedo|changeZOrder|toggle.*|clear.*)$/],
  ["视图与画布状态", /^(setGraphZoom|stepGraphZoom|zoomToFitGraph|setGridSize|setWireRoutingMode|setCanvasTheme|toggleCanvasGrid|setGridType|syncZoomToHost|zoomToFitAndSync)$/],
  ["端子/PLC 配置", /(Terminal|Plc)/],
  ["查询（应改为批量快照）", /^(get|scan)/i],
];

const groups = GROUP_RULES.map(([name, re]) => ({
  name,
  members: [...calls.keys()].filter((fn) => re.test(fn)).sort(),
}));
const grouped = new Set(groups.flatMap((g) => g.members));
const ungrouped = [...calls.keys()].filter((fn) => !grouped.has(fn)).sort();

// ─────────── 输出 ───────────
const totalCalls = [...calls.values()].reduce((a, b) => a + b.count, 0);
const missing = [...calls.keys()].filter((fn) => !defined.has(fn)).sort();
const unused = [...defined].filter((fn) => !calls.has(fn)).sort();

const L = [];
L.push("# 画布接缝表面积报告");
L.push("");
L.push("> 由 `tools/report-seam-surface.js` 生成。用途：把「114 个细粒度命令」拆成可合并的组。");
L.push("");
L.push("## 总览");
L.push("");
L.push("| 指标 | 数值 |");
L.push("|---|---|");
L.push(`| 宿主调用的不同画布函数 | ${calls.size} |`);
L.push(`| 宿主调用点合计 | ${totalCalls} |`);
L.push(`| 画布已定义 window.* 函数 | ${defined.size} |`);
L.push(`| 上行消息类型（postToHost） | ${msgTypes.size} |`);
L.push(`| 调用了但画布未定义（疑似死调用/拼错） | ${missing.length} |`);
L.push(`| 画布定义但宿主不调用（多为画布内部 API，非缺陷） | ${unused.length} |`);
L.push("");
L.push("## 收敛进度（第二期，2026-11-13）");
L.push("");
L.push("已落地的两个**领域入口**（新代码优先走它们，不要再为「多个字段一起改」新增 window.*）：");
L.push("");
L.push("| 入口 | 取代什么 | 效果 |");
L.push("|---|---|---|");
L.push("| `applyCellPatch(cellId, patch)` | 10 条 `updateCell*` / `setCellRotation` / `applySymbolVariant` / `updateSingleTerminalProps` | 属性对话框「应用」10 次往返 → **1 次** |");
L.push("| `canvasBatch([{fn,args}…])` | 任意 N 条无返回值命令 | N 次往返 → **1 次**（逐条 try/catch） |");
L.push("");
L.push("已批量化到位的调用点：`ApplyDevicePropertiesFromDialogAsync`（10 → 1，断言在 `verify-seam-contract.js` E 组）。");
L.push("仍待收敛的组见下方「合并候选」；**查询类不能进批量通道**（需要拿返回值），只能做批量快照。");
L.push("");
L.push("## 合并候选（按领域分组）");
L.push("");
for (const g of groups) {
  if (!g.members.length) continue;
  const n = g.members.reduce((a, fn) => a + calls.get(fn).count, 0);
  L.push(`### ${g.name} —— ${g.members.length} 个函数 / ${n} 个调用点`);
  L.push("");
  L.push("```");
  for (const fn of g.members) L.push(`${fn}  (${calls.get(fn).count})`);
  L.push("```");
  L.push("");
}
L.push("## 未归组（需逐个确认归属）");
L.push("");
L.push("```");
for (const fn of ungrouped) L.push(`${fn}  (${calls.get(fn).count})   ${[...calls.get(fn).files].join(", ")}`);
L.push("```");
L.push("");
L.push("## 调用了但画布未定义");
L.push("");
L.push(missing.length ? "```\n" + missing.join("\n") + "\n```" : "（无）");
L.push("");
L.push("## 画布定义但宿主不调用（信息项：多数由画布内部或其它 JS 调用，不必处理）");
L.push("");
L.push("```");
L.push(unused.join(", "));
L.push("```");
L.push("");

const md = L.join("\n");
if (process.argv.includes("--write")) {
  const out = resolve(__dirname, "seam-surface-report.md");
  writeFileSync(out, md, "utf8");
  console.log("报告已写入 " + out);
}
console.log(`函数 ${calls.size} 个 / 调用点 ${totalCalls} 个 / 未定义 ${missing.length} 个 / 未被调用 ${unused.length} 个`);
for (const g of groups) {
  if (!g.members.length) continue;
  const n = g.members.reduce((a, fn) => a + calls.get(fn).count, 0);
  console.log(`  ${g.name}: ${g.members.length} 函数 / ${n} 调用点`);
}
console.log(`  未归组: ${ungrouped.length} 函数`);
if (missing.length) console.log("  未定义: " + missing.join(", "));
