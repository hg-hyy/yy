#!/usr/bin/env node
// 把已保存的 .mindflow.json 导出为 SVG（供 Visio / Illustrator / draw.io 使用）。
// 用法：node svg.mjs <文件.mindflow.json> [--out 目录]
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { basename, dirname, resolve } from "node:path";
import { render } from "./lib/render.mjs";

const args = process.argv.slice(2);
const fileArg = args.find((a) => !a.startsWith("--"));
if (!fileArg) {
  console.error("用法: node svg.mjs <文件.mindflow.json> [--out 目录]");
  process.exit(2);
}
const path = resolve(fileArg);
if (!existsSync(path)) {
  console.error("找不到文件: " + path);
  process.exit(2);
}
const outIdx = args.indexOf("--out");
const outDir = resolve(outIdx >= 0 && args[outIdx + 1] ? args[outIdx + 1] : dirname(path));

const doc = JSON.parse(readFileSync(path, "utf8"));
const mfDoc = doc.mfDoc || {};
const mode = mfDoc.mode || "flow";
const spec = {
  title: mfDoc.title || "diagram",
  mode,
  width: 1600,
  height: 900,
  autoSize: mode === "mind",
  cells: doc.cells,
  mfDoc,
};

const result = await render(spec, {
  png: false,
  json: false,
  svg: true,
  scale: 1,
  outDir,
  settle: 700,
});
if (!result.svg) {
  console.error("SVG 导出失败: " + (result.svgError || "empty result"));
  process.exit(1);
}

const out = resolve(outDir, basename(path).replace(/\.mindflow\.json$/i, "") + ".svg");
writeFileSync(out, result.svg, "utf8");
console.log(`[mindflow] SVG  ${out} · ${Buffer.byteLength(result.svg)} bytes · 斜线段 ${result.check.diagonal} · 文字出框 ${result.check.clipped} · JS 错误 ${(result.check.errs || []).length}`);
