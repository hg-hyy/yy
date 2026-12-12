#!/usr/bin/env node
// 重开校验：把已保存的 .mindflow.json 再喂给真实 MindFlow，比对节点/连线几何是否漂移。
// 用法：node verify.mjs <文件.mindflow.json>
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { render } from "./lib/render.mjs";

const file = process.argv[2];
if (!file) {
  console.error("用法: node verify.mjs <文件.mindflow.json>");
  process.exit(2);
}
const path = resolve(file);
const doc = JSON.parse(readFileSync(path, "utf8"));
const mfDoc = doc.mfDoc || {};
const mode = mfDoc.mode || "flow";

const spec = {
  title: mfDoc.title || "verify",
  mode,
  width: 1600,
  height: 900,
  autoSize: mode === "mind",
  cells: doc.cells,
  mfDoc,
};

const result = await render(spec, {
  png: false,
  json: true,
  autofit: false,
  scale: 1,
  outDir: dirname(path),
  settle: 700,
});

const before = norm(doc);
const after = norm(result.doc);
const problems = [];
// 思维导图位置由「重测文本宽度」驱动，重开时字形度量可差 1~2px，属渲染噪声
const tol = mode === "mind" ? 3 : 0.5;
for (const id of before.nodes.keys()) {
  if (!after.nodes.has(id)) { problems.push(`丢失节点 ${id}`); continue; }
  const a = before.nodes.get(id), b = after.nodes.get(id);
  if (Math.abs(a.x - b.x) > tol || Math.abs(a.y - b.y) > tol) problems.push(`节点位移 ${id}: (${a.x},${a.y}) → (${b.x},${b.y})`);
  if (Math.abs(a.w - b.w) > tol || Math.abs(a.h - b.h) > tol) problems.push(`节点尺寸变化 ${id}: ${a.w}×${a.h} → ${b.w}×${b.h}`);
}
for (const id of after.nodes.keys()) if (!before.nodes.has(id)) problems.push(`多出节点 ${id}`);

if (mode !== "mind") {
  for (const id of before.edges.keys()) {
    if (!after.edges.has(id)) { problems.push(`丢失连线 ${id}`); continue; }
    const a = before.edges.get(id), b = after.edges.get(id);
    if (!samePts(a.s, b.s) || !samePts(a.t, b.t) || a.v.length !== b.v.length) {
      problems.push(`连线端点变化 ${id}`);
    } else if (a.v.some((p, i) => !samePts(p, b.v[i]))) problems.push(`连线折点变化 ${id}`);
  }
} else if (before.edges.size !== after.edges.size) {
  problems.push(`思维导图连线数变化 ${before.edges.size} → ${after.edges.size}`);
}

const c = result.check;
console.log(`[mindflow] 重开校验 · 节点 ${before.nodes.size}/${after.nodes.size} · 连线 ${before.edges.size}/${after.edges.size}`);
console.log(`[mindflow] 斜线段 ${c.diagonal} · 文字出框 ${c.clipped} · JS 错误 ${(c.errs || []).length} · 几何问题 ${problems.length}`);
if (problems.length) problems.slice(0, 20).forEach((p) => console.log("[mindflow] " + p));
if (c.clippedItems?.length) c.clippedItems.forEach((it) => console.log(`[mindflow] 出框: ${it.id} "${it.text}" (${it.over}px,${it.overV}px)`));

if (problems.length || c.diagonal || c.clipped || (c.errs || []).length) process.exit(1);
console.log("[mindflow] 重开稳定：几何零漂移");

function norm(d) {
  const nodes = new Map(), edges = new Map();
  for (const cell of d.cells || []) {
    if (cell.shape === "edge") {
      edges.set(cell.id, {
        s: pt(cell.source), t: pt(cell.target),
        v: (cell.vertices || []).map(pt),
      });
    } else {
      const x = cell.x ?? cell.position?.x;
      const y = cell.y ?? cell.position?.y;
      const w = cell.width ?? cell.size?.width;
      const h = cell.height ?? cell.size?.height;
      nodes.set(cell.id, { x, y, w, h });
    }
  }
  return { nodes, edges };
}

function pt(p) { return { x: p?.x ?? 0, y: p?.y ?? 0 }; }
function samePts(a, b) { return a && b && Math.abs(a.x - b.x) <= 0.5 && Math.abs(a.y - b.y) <= 0.5; }
