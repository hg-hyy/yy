#!/usr/bin/env node
// ============================================================
// 演示工程 → PLC I/O 拓扑提取（TIA SCL 测试链路 · 第一步）
//
//   与应用内 ExecuteGeneratePlcCodeAsync 的前半段等价：
//     逐页 loadDiagram(elecproj 页) → exportWireList() → exportDiagramSync()
//     → 按 VM ExtractCurrentDiagramModelAsync 的同构映射产出 nodes/edges。
//   区别是「项目级」：把所有含 PLC 符号的页合并成一份 nodes/edges
//     （应用里一次只看当前页，SCL 需要整个项目的 DI/DQ/AI/AQ）。
//   产出交给 scl-cli（C#）跑真实生产代码：
//     ElectricalService.ExtractPlcIoContext / IoListBuilder.FromContext /
//     IoListValidator.Validate / SclStaticValidator.Validate。
//
// 用法：
//   node export-demo-scl.mjs [--project ../Resources/DemoProject.elecproj]
//                            [--out out/demo-scl]
//
// 产物（--out 目录）：
//   nodes.json  SelectedComponentInfo[]（Id/Name/SymbolType/Category/Attributes）
//   edges.json  WireListRow[]（From/WireNumber/To，端点串为 "位号:端口"）
//   pages.json  每页贡献（标题/符号数/边数/PLC 位号清单），供报告引用
// ============================================================
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { openCdpPage } from "./export-demo-dwg.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));

const argValue = (name, dft) => {
  const i = process.argv.indexOf("--" + name);
  return i >= 0 && process.argv[i + 1] ? process.argv[i + 1] : dft;
};

const PROJECT = resolve(argValue("project", resolve(__dirname, "../Resources/DemoProject.elecproj")));
const OUT = resolve(argValue("out", resolve(__dirname, "out/demo-scl")));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");

if (!existsSync(PROJECT)) { console.error("找不到演示工程: " + PROJECT); process.exit(2); }
if (!existsSync(INDEX_HTML)) { console.error("找不到前端页面: " + INDEX_HTML); process.exit(2); }

const project = JSON.parse(readFileSync(PROJECT, "utf8"));

// ── 1. 挑出含 PLC 符号的页（DI/DQ/AI/AQ + 硬件总览） ────────────────
const plcPages = [];
for (const pg of project.Pages || []) {
  let cells = [];
  try {
    const jc = typeof pg.JsonContent === "string" ? JSON.parse(pg.JsonContent) : pg.JsonContent;
    cells = (jc && jc.cells) || [];
  } catch { continue; }
  const hasPlc = cells.some((c) => String((c.data && c.data.symbolType) || "").startsWith("PLC"));
  if (hasPlc) plcPages.push({ title: pg.Title, pageIndex: pg.PageIndex, cells });
}
if (plcPages.length === 0) { console.error("演示工程里没有含 PLC 符号的页"); process.exit(2); }
console.log(`── 演示工程：${project.Name || project.ProjectName || "(未命名)"}｜含 PLC 符号的页 ${plcPages.length} 个`);
for (const p of plcPages) console.log(`   · [${p.pageIndex}] ${p.title}`);

// ── 2. 逐页真渲染 → 导出 ────────────────────────────────────────────
const page = await openCdpPage(INDEX_HTML, "window.graph && window.SYMBOL_DEFS && window.exportDiagramSync");
const { ev, close } = page;

const allNodes = [];
const allEdges = [];
const allChannels = [];
const channelKeys = new Set();
const pageReports = [];
const bad = [];

// 边端点的位号（"位号:端口" → "位号"）；对不上电气符号表只告警不失败：
// 图框页上的 Graph_* 符号（L1/N/PS1…）本就不是 electrical-symbol，
// VM 的节点映射不收，边端点自然对不上——与应用内行为一致。
const lab = (s) => String(s || "").split(":")[0];
const findBad = (nodes, rows) => {
  const set = new Set(nodes.map((n) => n.Name).filter(Boolean));
  return rows.filter((r) =>
    (lab(r.from) && !set.has(lab(r.from))) ||
    (lab(r.to) && !set.has(lab(r.to)) && !/^\[/.test(lab(r.to))));
};

try {
  for (const p of plcPages) {
    // 与 gen-electrical-dwg.mjs 相同的载入方式；等画布稳定后再导出
    await ev(`window.loadDiagram(${JSON.stringify({ cells: p.cells })}); true`);
    let prev = -1;
    for (let i = 0; i < 40; i++) {
      await ev(`new Promise(function(r){ setTimeout(function(){ r(true); }, 150); })`);
      const n = await ev(`graph.getCells().length`);
      if (n === prev && n > 0) break;
      prev = n;
    }

    const wireRaw = await ev(`window.exportWireList()`);
    const rows = JSON.parse(wireRaw || "[]");
    const diagramRaw = await ev(`window.exportDiagramSync()`);
    const doc = JSON.parse(diagramRaw || '{"cells":[]}');

    // ── 与 VM ExtractCurrentDiagramModelAsync 完全同构的节点映射 ──
    //    （含 data.label 回退：分散式 PLC 点只把位号写在 data.label）
    const nodes = [];
    for (const cell of doc.cells || []) {
      if (cell.shape !== "electrical-symbol") continue;
      const data = cell.data || {};
      const attrs = cell.attrs || {};
      let name = (attrs.label && typeof attrs.label.text === "string") ? attrs.label.text : "";
      if (!name && typeof data.label === "string") name = data.label;
      const info = {
        Id: cell.id || "",
        Name: name,
        SymbolType: data.symbolType || "",
        Category: "",
        Attributes: [],
      };
      if (data.attributes && typeof data.attributes === "object") {
        for (const [k, v] of Object.entries(data.attributes)) info.Attributes.push({ Key: k, Value: String(v == null ? "" : v) });
      }
      nodes.push(info);
    }

    // ── PLC 通道扫描（前端 scanAllPlcChannelsOnGraph，穿透透明器件）──
    const chRaw = await ev(`window.scanAllPlcChannelsOnGraph()`);
    const pageChannels = JSON.parse(chRaw || "[]").map((c) => Object.assign({}, c, { PageIndex: p.pageIndex, PageTitle: p.title }));
    for (const c of pageChannels) {
      const key = c.CellId + "|" + c.PortId;
      if (channelKeys.has(key)) continue;          // 跨页 cellId 撞车时保留首个
      channelKeys.add(key);
      allChannels.push(c);
    }

    allNodes.push(...nodes);
    allEdges.push(...rows);
    const pageBad = findBad(nodes, rows);
    bad.push(...pageBad);
    pageReports.push({
      pageIndex: p.pageIndex,
      title: p.title,
      symbolCount: nodes.length,
      edgeCount: rows.length,
      danglingEndpoints: pageBad.length,
      plcLabels: [...new Set(nodes.filter((n) => n.SymbolType.startsWith("PLC")).map((n) => n.Name))],
    });
    console.log(`   ✔ [${p.pageIndex}] ${p.title}：符号 ${nodes.length}｜导线 ${rows.length}`);
  }
} finally {
  await close();
}

if (bad.length) {
  console.log(`⚠ ${bad.length} 条导线端点在电气符号表外（多为图框页 Graph_* 符号，符合预期），前 3 条:`);
  for (const b of bad.slice(0, 3)) console.log("   " + b.from + "  —(W" + (b.wireNumber || "?") + ")—  " + b.to);
}

mkdirSync(OUT, { recursive: true });
writeFileSync(resolve(OUT, "nodes.json"), JSON.stringify(allNodes, null, 1), "utf8");
writeFileSync(resolve(OUT, "edges.json"), JSON.stringify(allEdges, null, 1), "utf8");
writeFileSync(resolve(OUT, "channels.json"), JSON.stringify(allChannels, null, 1), "utf8");
writeFileSync(resolve(OUT, "pages.json"), JSON.stringify({ project: project.Name || "", pages: pageReports }, null, 1), "utf8");

console.log(`\n── 提取完成 ─────────────────────────────`);
console.log(`节点（符号）: ${allNodes.length}｜导线: ${allEdges.length}｜PLC 通道: ${allChannels.length}`);
const wired = allChannels.filter((c) => c.ConnectedTarget && c.ConnectedTarget !== "悬空");
console.log(`已接现场设备的通道: ${wired.length}（悬空 ${allChannels.length - wired.length}）`);
for (const c of wired) console.log(`   · ${c.Type} ${String(c.Address).padEnd(7)} ${String(c.ModuleName).padEnd(11)} → ${c.ConnectedTarget}（${c.ConnectedSymbolType}）`);
console.log(`PLC 位号: ${[...new Set(allNodes.filter((n) => n.SymbolType.startsWith("PLC")).map((n) => n.Name).filter(Boolean))].join(", ") || "无"}`);
console.log(`产物目录: ${OUT}`);
