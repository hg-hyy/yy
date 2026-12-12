#!/usr/bin/env node
// ====
// audit-local.mjs —— TestStudio 电气原理图「本地审图」脚本（无浏览器，纯文件）
//
//   输入：.elecproj 工程文件（JSON）
//   输出：审图事实 + 程序可判定的问题清单（programFindings）
//
//   检查项（与产品内 ExecuteAiAuditAsync 的本地规则对齐，可离线跑的这部分）：
//     · 结构类：NODE_ID_DUP / EDGE_NODE_MISSING / EDGE_PORT_MISSING /
//               EDGE_SELF_LOOP / NODE_ISOLATED / WIRE_EMPTY
//     · 悬空类：DANGLING_PORT（元件有端子没接线）
//     · 走线四铁律（仅电气原理图 schematic 页）：
//         WIRE-IRON-01 端口不对齐（水平/垂直都差 >0.75 仍连着）
//         WIRE-IRON-02/04 导线自身出折（vertices 非空 = 带折点自由走线）
//     · 系统电缆连接图（system 页）：铁律 5 电缆标识（spec+usage 缺失）、
//       斜线电缆（任一段既非水平也非垂直）
//
//   判给 AI 的工程判断（控制逻辑/选型/保护缺失/ruleId=none 的明显问题）
//   不在本脚本范围 —— 由调用方（agent）按 references/audit-prompt.md 完成。
//
//   用法：
//     node audit-local.mjs <工程.elecproj>              # 人读摘要
//     node audit-local.mjs <工程.elecproj> --json out.json   # 完整事实 JSON
//
//   退出码：0 = 无 error 级问题；1 = 有 error 级问题；2 = 用法/文件错误。
// ====

import { readFileSync, writeFileSync } from "node:fs";
import { basename } from "node:path";

const ALIGN_TOL = 0.75; // 端口对齐容差（与产品铁律一致）

/** 线段方向：H=水平 V=垂直 SLANT=斜线 ZERO=零长（重复点） */
function segDir(a, b) {
  const dx = Math.abs(b.x - a.x);
  const dy = Math.abs(b.y - a.y);
  if (dx <= ALIGN_TOL && dy <= ALIGN_TOL) return "ZERO";
  if (dy <= ALIGN_TOL) return "H";
  if (dx <= ALIGN_TOL) return "V";
  return "SLANT";
}

function fail(msg) {
  console.error("错误: " + msg);
  process.exit(2);
}

const args = process.argv.slice(2);
let projPath = null;
let jsonOut = null;
for (let i = 0; i < args.length; i++) {
  if (args[i] === "--json") jsonOut = args[++i];
  else if (!args[i].startsWith("--")) projPath = args[i];
}
if (!projPath) fail("用法: node audit-local.mjs <工程.elecproj> [--json out.json]");

let proj;
try {
  proj = JSON.parse(readFileSync(projPath, "utf8").replace(/^\uFEFF/, ""));
} catch (e) {
  fail(`无法解析 ${projPath}: ${e.message}`);
}

const pages = proj.Pages || proj.pages || [];
if (pages.length === 0) fail("工程里没有 Pages（不是有效的 .elecproj？）");

// ── 工具 ────────────────────────────────────────────────────────────────────
const isEdge = (c) => c && (c.source != null || c.target != null);
const portRef = (p) => (p && typeof p === "object" ? { cell: p.cell, port: p.port } : { cell: p, port: null });

/** 端口世界坐标：节点 position + ports.items[].args（group=absolute）*/
function portWorld(node, portId) {
  const items = node?.ports?.items;
  if (Array.isArray(items)) {
    const it = items.find((p) => String(p.id) === String(portId));
    if (it?.args) {
      return { x: node.position.x + it.args.x, y: node.position.y + it.args.y };
    }
  }
  const base = node?.data?.portBase?.[portId];
  if (base) return { x: node.position.x + base.x, y: node.position.y + base.y };
  return null;
}

function portIds(node) {
  const items = node?.ports?.items;
  if (Array.isArray(items)) return items.map((p) => String(p.id));
  const base = node?.data?.portBase;
  return base ? Object.keys(base) : [];
}

const isFrameNode = (n) => !!n?.data?.isFrame || n?.data?.symbolType === "A3_Landscape";

// ── 主循环 ──────────────────────────────────────────────────────────────────
const findings = [];
const devices = [];
const wires = [];
const potentials = new Set();
const stats = { pages: pages.length, devices: 0, wires: 0, errors: 0, warnings: 0 };

function add(code, severity, page, message, extra = {}) {
  findings.push({ code, severity, page, ...extra, message });
  if (severity === "error") stats.errors++;
  else stats.warnings++;
}

for (const page of pages) {
  const kind = page.SheetKind || page.sheetKind || "schematic";
  const title = page.Title || page.PageName || "(未命名页)";
  let cells = [];
  if (page.JsonContent) {
    try {
      const g = typeof page.JsonContent === "string" ? JSON.parse(page.JsonContent) : page.JsonContent;
      cells = g.cells || [];
    } catch (e) {
      add("PAGE_JSON_BROKEN", "error", title, `页面 JsonContent 解析失败: ${e.message}`);
      continue;
    }
  }

  const nodes = cells.filter((c) => !isEdge(c) && c.shape && c.shape !== "edge");
  const edges = cells.filter(isEdge);
  const byId = new Map();
  for (const n of nodes) {
    if (byId.has(n.id)) add("NODE_ID_DUP", "error", title, `节点 id 重复: ${n.id}`, { targetId: n.id });
    byId.set(n.id, n);
  }

  // 器件清单（图框/说明文本不算器件）
  for (const n of nodes) {
    if (isFrameNode(n)) continue;
    const d = n.data || {};
    devices.push({
      id: n.id,
      label: d.label ?? n.attrs?.text?.text ?? "",
      type: d.symbolType ?? n.shape,
      attributes: d.attributes ?? {},
      ports: portIds(n),
      page: title,
    });
    stats.devices++;
  }

  // 电位来源：边的 data.potential + 位号像电位的器件（中断点 L1/L2/L3/N/PE/24V/0V…）
  for (const e of edges) {
    const p = e.data?.potential;
    if (p) potentials.add(String(p));
  }

  const attached = new Set(); // `${nodeId}:${portId}` 已接线端子
  const nodeTouched = new Set();

  for (const e of edges) {
    const s = portRef(e.source);
    const t = portRef(e.target);
    const d = e.data || {};
    const wireNumber = d.wireNumber ?? null;

    if (!s.cell || !t.cell) {
      add("EDGE_NODE_MISSING", "error", title, `导线 ${e.id} 缺少 source/target`, { wireNumber });
      continue;
    }
    const sn = byId.get(s.cell);
    const tn = byId.get(t.cell);
    if (!sn || !tn) {
      add("EDGE_NODE_MISSING", "error", title,
        `导线 ${e.id ?? "(无id)"} 引用了不存在的节点: ${!sn ? s.cell : t.cell}`, { wireNumber });
      continue;
    }
    if (s.cell === t.cell) {
      add("EDGE_SELF_LOOP", "error", title, `导线 ${e.id} 自连环路: ${s.cell}`, { targetId: s.cell, wireNumber });
    }
    if (s.port != null && !portIds(sn).includes(String(s.port))) {
      add("EDGE_PORT_MISSING", "error", title,
        `导线 ${e.id} 的起点端口不存在: ${s.cell}:${s.port}`, { targetId: s.cell, wireNumber });
    }
    if (t.port != null && !portIds(tn).includes(String(t.port))) {
      add("EDGE_PORT_MISSING", "error", title,
        `导线 ${e.id} 的终点端口不存在: ${t.cell}:${t.port}`, { targetId: t.cell, wireNumber });
    }

    nodeTouched.add(s.cell);
    nodeTouched.add(t.cell);
    if (s.port != null) attached.add(`${s.cell}:${s.port}`);
    if (t.port != null) attached.add(`${t.cell}:${t.port}`);

    const vertices = Array.isArray(e.vertices) ? e.vertices : [];
    const sp = s.port != null ? portWorld(sn, s.port) : null;
    const tp = t.port != null ? portWorld(tn, t.port) : null;

    wires.push({
      page: title,
      id: e.id ?? "(无id)",
      from: `${s.cell}:${s.port ?? "?"}`,
      to: `${t.cell}:${t.port ?? "?"}`,
      wireNumber,
      potential: d.potential ?? null,
      cableSpec: d.cableSpec ?? null,
      cableUsage: d.cableUsage ?? null,
      vertices: vertices.length,
    });
    stats.wires++;

    if (kind === "schematic") {
      // 铁律①：两端端口必须同 x 或同 y（水平/垂直都不对齐 ⇒ 违规）
      if (sp && tp) {
        const dx = Math.abs(sp.x - tp.x);
        const dy = Math.abs(sp.y - tp.y);
        if (dx > ALIGN_TOL && dy > ALIGN_TOL) {
          add("WIRE-IRON-01", "error", title,
            `导线 ${wireNumber ?? e.id} 两端端口不对齐仍连接: ${s.cell}:${s.port} → ${t.cell}:${t.port}（dx=${dx.toFixed(2)}, dy=${dy.toFixed(2)}）`,
            { targetId: s.cell, wireNumber });
        }
      }
      // 铁律②/④：逐段判走向。vertices 只是共线途经点不算折（合规蓝本大量存在）；
      //   出现斜线段、或 H↔V 换向（导线自身折弯）才算违反。
      const poly = [sp, ...vertices, tp].filter(Boolean);
      if (poly.length >= 2) {
        const dirs = [];
        for (let i = 1; i < poly.length; i++) dirs.push(segDir(poly[i - 1], poly[i]));
        const real = dirs.filter((x) => x !== "ZERO");
        if (real.includes("SLANT")) {
          add("WIRE-IRON-02", "error", title,
            `导线 ${wireNumber ?? e.id} 含斜线段（导线只允许水平或垂直）`,
            { targetId: s.cell, wireNumber });
        } else if (new Set(real).size > 1) {
          add("WIRE-IRON-04", "error", title,
            `导线 ${wireNumber ?? e.id} 本体折弯换向（换向只能走 T 节点/拐角/条线/十字接头，导线自身不出折）`,
            { targetId: s.cell, wireNumber });
        }
      }
      // 线号缺失
      if (!wireNumber) {
        add("WIRE_EMPTY", "warning", title,
          `导线 ${e.id}（${s.cell}:${s.port} → ${t.cell}:${t.port}）没有线号`, { targetId: s.cell });
      }
    }

    if (kind === "system") {
      // 铁律⑤：系统页每根电缆必须挂标识（规格 + 用途）
      if (!d.cableSpec || !d.cableUsage) {
        add("CABLE-SPEC-MISSING", "error", title,
          `电缆 ${wireNumber ?? e.id}（${s.cell} → ${t.cell}）缺少电缆标识：${!d.cableSpec ? "规格(spec)" : ""}${!d.cableSpec && !d.cableUsage ? " + " : ""}${!d.cableUsage ? "用途(usage)" : ""}`,
          { targetId: s.cell, wireNumber });
      }
      // 系统页豁免对齐，但不得有斜线电缆：逐段检查正交
      const poly = [sp, ...vertices, tp].filter(Boolean);
      for (let i = 1; i < poly.length; i++) {
        if (segDir(poly[i - 1], poly[i]) === "SLANT") {
          add("CABLE-SLANTED", "error", title,
            `电缆 ${wireNumber ?? e.id} 第 ${i} 段是斜线（系统页允许正交弯折，不允许斜线）`,
            { targetId: s.cell, wireNumber });
          break;
        }
      }
    }
  }

  // 孤岛器件（有端子、没接任何线）
  for (const n of nodes) {
    if (isFrameNode(n)) continue;
    if (portIds(n).length > 0 && !nodeTouched.has(n.id)) {
      add("NODE_ISOLATED", "warning", title,
        `器件 ${n.data?.label ?? n.id}（${n.id}）没有任何连线，是孤岛节点`, { targetId: n.id });
    }
  }

  // 悬空端子：有端口定义但没接线
  for (const n of nodes) {
    if (isFrameNode(n)) continue;
    const dangling = portIds(n).filter((p) => !attached.has(`${n.id}:${p}`));
    if (dangling.length > 0) {
      add("DANGLING_PORT", "warning", title,
        `器件 ${n.data?.label ?? n.id}（${n.id}）有 ${dangling.length} 个未接线端子: ${dangling.join(", ")}`,
        { targetId: n.id });
    }
  }
}

// 网表（按线号聚合）与器件速查，方便 AI 做工程判断
const nets = {};
for (const w of wires) {
  const key = w.wireNumber ?? "(无线号)";
  (nets[key] ??= []).push(`${w.from} → ${w.to} [${w.page}]`);
}
for (const p of potentials) if (!nets[p]) nets[p] = [];

const deviceById = {};
for (const d of devices) (deviceById[d.id] ??= []).push(d);

const facts = {
  file: basename(projPath),
  projectName: proj.ProjectName ?? proj.projectName ?? "",
  stats,
  devices,
  wires,
  nets,
  potentials: [...potentials],
  programFindings: findings,
  unknowns: [
    "短路电流、分断能力、压降、接地系统型式等现场数据不在图纸内——涉及这些的判断只能提示，不得猜测",
    "未标注额定值的器件不做选型结论",
  ],
};

if (jsonOut) {
  writeFileSync(jsonOut, JSON.stringify(facts, null, 2), "utf8");
  console.log(`事实 JSON 已写入: ${jsonOut}`);
}

// ── 人读摘要 ────────────────────────────────────────────────────────────────
const bySeverity = findings.filter((f) => f.severity === "error");
const warnings = findings.filter((f) => f.severity === "warning");
console.log(`\n===== 本地审图: ${basename(projPath)} =====`);
console.log(`页面 ${stats.pages} | 器件 ${stats.devices} | 导线 ${stats.wires} | 电位 ${potentials.size}`);
console.log(`程序判定: ${bySeverity.length} error / ${warnings.length} warning\n`);
if (bySeverity.length) {
  console.log("── error（必须处理）──");
  for (const f of bySeverity) console.log(`  [${f.code}] ${f.page} | ${f.message}`);
}
if (warnings.length) {
  console.log("── warning（建议处理）──");
  for (const f of warnings) console.log(`  [${f.code}] ${f.page} | ${f.message}`);
}
if (!findings.length) console.log("本地规则未发现问题（工程判断部分由 AI 按 audit-prompt.md 完成）。");
console.log("");
process.exit(bySeverity.length ? 1 : 0);
