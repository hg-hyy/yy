#!/usr/bin/env node
// 把已保存的 .mindflow.json 直接导出为 Visio 原生 .vsdx（不依赖 draw.io / Visio）。
// 用法：node vsdx.mjs <文件.mindflow.json> [--out 目录] [--name 文件名]
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { basename, dirname, resolve } from "node:path";
import { buildVsdx } from "./lib/vsdx.mjs";

const args = process.argv.slice(2);
const fileArg = args.find((a) => !a.startsWith("--"));
if (!fileArg) {
  console.error("用法: node vsdx.mjs <文件.mindflow.json> [--out 目录] [--name 文件名]");
  process.exit(2);
}
const path = resolve(fileArg);
if (!existsSync(path)) {
  console.error("找不到文件: " + path);
  process.exit(2);
}
function val(name, def) {
  const i = args.indexOf(name);
  return i >= 0 && args[i + 1] && !args[i + 1].startsWith("--") ? args[i + 1] : def;
}
const outDir = resolve(val("--out", dirname(path)));
const name = (val("--name") || basename(path).replace(/\.mindflow\.json$/i, "")).replace(/[\\/:*?"<>|]/g, "_");

const doc = JSON.parse(readFileSync(path, "utf8"));
const { buffer, stats } = buildVsdx(doc, { title: doc.mfDoc?.title || name });
mkdirSync(outDir, { recursive: true });
const out = resolve(outDir, name + ".vsdx");
writeFileSync(out, buffer);
console.log(
  `[mindflow] VSDX ${out} · ${buffer.length} bytes · 形状 ${stats.shapeCount} · 页面 ${stats.pageW.toFixed(2)}×${stats.pageH.toFixed(2)} in`
);
