#!/usr/bin/env node
// 用法：node draw.mjs <spec.mjs> [--out dir] [--name 名称] [--scale 1.5] [--dry] [--svg] [--vsdx]
// spec.mjs 约定：export default ({ Diagram, C }) => { ...; return d; }
import { existsSync, mkdirSync, writeFileSync } from "node:fs";
import { basename, dirname, extname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const argv = process.argv.slice(2);
const VALUE_FLAGS = new Set(["--out", "--name", "--scale", "--padding", "--settle", "--mindflow"]);
function flag(name) { return argv.includes(name); }
function val(name, def) {
  const i = argv.indexOf(name);
  return i >= 0 && argv[i + 1] && !argv[i + 1].startsWith("--") ? argv[i + 1] : def;
}
let specArg = null;
for (let i = 0; i < argv.length; i++) {
  const a = argv[i];
  if (a.startsWith("--")) { if (VALUE_FLAGS.has(a)) i++; continue; }
  specArg = a;
  break;
}
if (!specArg) {
  console.error("用法: node draw.mjs <spec.mjs> [--out dir] [--name 名称] [--scale 1.5] [--dry] [--svg] [--vsdx]");
  process.exit(2);
}
const specPath = resolve(specArg);
if (!existsSync(specPath)) {
  console.error("找不到 spec 文件: " + specPath);
  process.exit(2);
}

const skillDir = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const builder = await import(pathToFileURL(resolve(skillDir, "scripts/lib/builder.mjs")).href);
const { Diagram, C } = builder;
const { render } = await import(pathToFileURL(resolve(skillDir, "scripts/lib/render.mjs")).href);

let mod;
try {
  mod = await import(pathToFileURL(specPath).href + "?t=" + Date.now());
} catch (e) {
  console.error("加载 spec 失败: " + (e?.stack || e));
  process.exit(2);
}
const make = mod.default ?? mod.build ?? mod.diagram;
if (!make) { console.error("spec 必须 export default ({ Diagram, C }) => Diagram"); process.exit(2); }

let d;
try {
  d = typeof make === "function" ? await make({ Diagram, C, orthoPoints: builder.orthoPoints, routePoints: builder.routePoints }) : make;
} catch (e) {
  console.error("执行 spec 失败: " + (e?.stack || e));
  process.exit(2);
}
if (!d || typeof d.spec !== "function" || !Array.isArray(d.cells)) {
  console.error("spec 必须返回 Diagram 实例");
  process.exit(2);
}

let spec;
try {
  spec = d.spec();
} catch (e) {
  console.error(e.message);
  if (e.details) console.error("  " + e.details.join("\n  "));
  process.exit(1);
}

const nodes = spec.cells.filter((c) => c.shape !== "edge").length;
const edges = spec.cells.filter((c) => c.shape === "edge").length;
console.log(`[mindflow] 静态校验通过 · 节点 ${nodes} · 连线 ${edges} · 画布 ${spec.width}×${spec.height}`);

if (flag("--dry")) process.exit(0);

const name = (val("--name") || spec.title || basename(specPath, extname(specPath))).replace(/[\\/:*?"<>|]/g, "_");
const outDir = resolve(val("--out") || process.env.MINDFLOW_OUT || defaultOutDir());
mkdirSync(outDir, { recursive: true });
const scale = Number(val("--scale", spec.width > 2600 ? "1.2" : "1.5")) || 1.5;

const t0 = Date.now();
let result;
try {
  result = await render(spec, {
    scale,
    padding: Number(val("--padding", spec.mode === "mind" ? "70" : "12")),
    settle: Number(val("--settle", "450")),
    outDir,
    mindflowDir: val("--mindflow"),
    png: !flag("--no-png"),
    svg: flag("--svg"),
    json: !flag("--no-json"),
    autofit: !flag("--no-autofit"),
  });
} catch (e) {
  console.error("渲染失败: " + (e?.stack || e));
  process.exit(2);
}

const pngPath = resolve(outDir, name + ".png");
const svgPath = resolve(outDir, name + ".svg");
const vsdxPath = resolve(outDir, name + ".vsdx");
const jsonPath = resolve(outDir, name + ".mindflow.json");
if (result.png) writeFileSync(pngPath, result.png);
if (result.svg) writeFileSync(svgPath, result.svg, "utf8");
let docObj = null;
if (result.doc) {
  const cells = result.doc.cells.map((c) => {
    const o = { ...c };
    if (o.position) { o.x = o.position.x; o.y = o.position.y; delete o.position; }
    if (o.size) { o.width = o.size.width; o.height = o.size.height; delete o.size; }
    return o;
  });
  docObj = { cells, mfDoc: result.doc.mfDoc };
  writeFileSync(jsonPath, JSON.stringify(docObj, null, 2), "utf8");
}
if (docObj && flag("--vsdx")) {
  const { buildVsdx } = await import(pathToFileURL(resolve(skillDir, "scripts/lib/vsdx.mjs")).href);
  const { buffer, stats } = buildVsdx(docObj, { title: name });
  writeFileSync(vsdxPath, buffer);
  console.log(`[mindflow] VSDX ${vsdxPath} · ${buffer.length} bytes · 形状 ${stats.shapeCount} · 页面 ${stats.pageW.toFixed(2)}×${stats.pageH.toFixed(2)} in`);
}

const c = result.check;
const fit = result.fit;
console.log(`[mindflow] 渲染完成 ${Date.now() - t0}ms · 画布 ${result.meta.width}×${result.meta.height} @${result.meta.scale}x`);
console.log(`[mindflow] 斜线段 ${c.diagonal} · 文字出框 ${c.clipped}/${c.nodes} · 越界 ${c.outside} · JS 错误 ${(c.errs || []).length}`);
if (fit && fit.changed) console.log(`[mindflow] 自动缩字: ${fit.before.count} 处 → ${fit.after.count} 处（调整 ${fit.changed} 次）`);
if (c.diagonalIds?.length) console.log(`[mindflow] 斜线: ${c.diagonalIds.join(", ")}`);
if (c.clippedItems?.length) {
  c.clippedItems.forEach((it) => console.log(`[mindflow] 出框: ${it.id} "${it.text}" (${it.over}px,${it.overV}px)`));
}
if (c.outsideItems?.length) {
  c.outsideItems.forEach((it) => console.log(`[mindflow] 越界: ${it.id} "${it.text}" @(${it.x},${it.y})`));
}
if ((c.errs || []).length) c.errs.forEach((e) => console.log(`[mindflow] JS 错误: ${e}`));
if (result.png) console.log("[mindflow] PNG  " + pngPath);
if (result.svg) console.log("[mindflow] SVG  " + svgPath);
if (result.doc) console.log("[mindflow] JSON " + jsonPath);

if (c.diagonal || c.outside || (c.errs || []).length || c.clipped) process.exit(1);

function defaultOutDir() {
  const docs = resolve(process.cwd(), "docs/mindflow-diagrams");
  return existsSync(resolve(process.cwd(), "docs")) ? docs : resolve(process.cwd(), "mindflow-out");
}
