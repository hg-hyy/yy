#!/usr/bin/env node
====
// MindFlow ⇄ mind-map(simple-mind-map) 双向互通验证
//
//   ★ 不靠猜：直接**抽取 mind-map 仓库源码原文**（markdownTo.js / toMarkdown.js /
//     utils.walk）在 Node 里离线执行，用它的真实解析器判定互通结果。
//
//   环境变量：
//     MINDMAP_SRC   mind-map 的 simple-mind-map/src 目录
//                   （默认 C:/Users/hg-hy/Desktop/mind-map/simple-mind-map/src）
//
//   用法：node verify-mindmap-bridge.mjs
====

import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath, pathToFileURL } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const MF_AI = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/js/4.ai.js");
const SAMPLE_MD = resolve(__dirname, "samples/mindflow-export-sample.md");
const MIND_SRC = process.env.MINDMAP_SRC || "C:/Users/hg-hy/Desktop/mind-map/simple-mind-map/src";
const WORKSPACE = "C:/Users/hg-hy/.workbuddy/binaries/node/workspace";
const BRIDGE = resolve(WORKSPACE, "bridge");

let pass = 0, fail = 0;
const failures = [];
function Check(name, ok, info) {
  if (ok) { pass++; console.log("[PASS] " + name); }
  else { fail++; failures.push(name + "  " + (info == null ? "" : info)); console.log("[FAIL] " + name + "  " + (info == null ? "" : info)); }
}
function Section(t) { console.log("\n════ " + t + " ════"); }

// ────────────── 1. 抽取 mind-map 源码原文，装配成可离线执行的模块 ──────────────
function prepareBridge() {
  const mdTo = resolve(MIND_SRC, "parse/markdownTo.js");
  const toMd = resolve(MIND_SRC, "parse/toMarkdown.js");
  const utils = resolve(MIND_SRC, "utils/index.js");
  for (const f of [mdTo, toMd, utils]) {
    if (!existsSync(f)) { console.error("找不到 mind-map 源码: " + f); process.exit(2); }
  }
  if (!existsSync(BRIDGE)) mkdirSync(BRIDGE, { recursive: true });

  // markdownTo.js：原文照抄（mdast 依赖由 workspace/node_modules 解析）
  const srcMdTo = readFileSync(mdTo, "utf8");
  writeFileSync(resolve(BRIDGE, "markdownTo.mjs"), srcMdTo, "utf8");

  // utils.walk：原文照抄（自包含，可安全离线执行）
  const srcUtils = readFileSync(utils, "utf8");
  const walkStart = srcUtils.indexOf("export const walk = (");
  const walkEnd = srcUtils.indexOf("//  广度优先遍历树");
  if (walkStart < 0 || walkEnd < 0) { console.error("无法从 utils/index.js 抽出 walk"); process.exit(2); }
  const walkSrc = srcUtils.slice(walkStart, walkEnd).trim();

  // toMarkdown.js：只把 '../utils' 换成桩模块（walk 用原文，富文本转换用恒等桩 —— DOM 依赖，且被测数据不走 richText）
  const srcToMd = readFileSync(toMd, "utf8")
    .replace(/import\s*\{[^}]*\}\s*from\s*'\.\.\/utils'/, "import { walk, nodeRichTextToTextWithWrap } from './_stubs.mjs'");
  writeFileSync(resolve(BRIDGE, "toMarkdown.mjs"), srcToMd, "utf8");

  writeFileSync(resolve(BRIDGE, "_stubs.mjs"),
    "// 由 verify-mindmap-bridge.mjs 生成：walk 为 mind-map 源码原文，富文本转换用恒等桩\n" +
    walkSrc + "\n\n" +
    "export const nodeRichTextToTextWithWrap = t => String(t == null ? '' : t)\n", "utf8");

  writeFileSync(resolve(BRIDGE, "package.json"), JSON.stringify({ type: "module" }, null, 2), "utf8");

  // MindFlow 的解析器：从 4.ai.js 抽原文（cleanText … window.MF_PARSE_MARKDOWN = parseMarkdownDoc;）
  const aiSrc = readFileSync(MF_AI, "utf8");
  const a = aiSrc.indexOf("function cleanText(s) {");
  const b = aiSrc.indexOf("window.MF_PARSE_MARKDOWN = parseMarkdownDoc;");
  if (a < 0 || b < 0) { console.error("无法从 4.ai.js 抽出 parseMarkdownDoc 相关源码"); process.exit(2); }
  const mfSrc = aiSrc.slice(a, b) + "\nexport { parseMarkdownDoc as mfParseDoc };\n";
  writeFileSync(resolve(BRIDGE, "mindflowParse.mjs"), "const window = {};\n" + mfSrc, "utf8");
}

// ────────────── 主流程 ──────────────
prepareBridge();
const { transformMarkdownTo } = await import(pathToFileURL(resolve(BRIDGE, "markdownTo.mjs")).href);
const { transformToMarkdown } = await import(pathToFileURL(resolve(BRIDGE, "toMarkdown.mjs")).href);
const { mfParseDoc } = await import(pathToFileURL(resolve(BRIDGE, "mindflowParse.mjs")).href);

const sampleMd = readFileSync(SAMPLE_MD, "utf8");

// 把 mind-map 树压成 "层级:text(概要)" 签名
function mmSig(node) {
  const rows = [];
  const walk = (n, d) => {
    const data = n.data || {};
    const g = data.generalization;
    const gTxt = Array.isArray(g) ? g.map(x => x.text).join("|") : (g && g.text) || "";
    rows.push(d + ":" + (data.text || "") + (gTxt ? "(" + gTxt + ")" : "") + (data.note ? "[note]" : ""));
    (n.children || []).forEach(k => walk(k, d + 1));
  };
  if (node) walk(node, 0);
  return rows.join(" ; ");
}

// ══════════════ A. MindFlow 导出 → mind-map 打开 ══════════════
Section("A. MindFlow 导出 .md → mind-map 打开");
const mmTree = transformMarkdownTo(sampleMd);
console.log("mind-map 读到的树：\n  " + mmSig(mmTree).split(" ; ").join("\n  "));

Check("A1 主题层级被 mind-map 正确读出（9 个主题）",
  (function () {
    let n = 0; const walk = x => { n++; (x.children || []).forEach(walk); };
    if (mmTree) walk(mmTree);
    return n === 9;
  })(),
  "节点数=" + (function () { let n = 0; const walk = x => { n++; (x.children || []).forEach(walk); }; if (mmTree) walk(mmTree); return n; })());

Check("A2 概要在 mind-map 侧**丢失**（其 .md 解析器只看 heading/list，围栏块整块忽略）",
  !/\u6982\u8981|三条用例|只覆盖正常用例/.test(mmSig(mmTree)),
  mmSig(mmTree));

Check("A3 关联线在 mind-map 侧**丢失**（mind-map 的 markdown 格式本身不含关联线）",
  !/关联/.test(mmSig(mmTree)), mmSig(mmTree));

Check("A4 围栏块正文没有污染成主题（note/code/路径不乱入节点文字）",
  !/expect\(page|waitForURL|登录功能测试\//.test(mmSig(mmTree)), mmSig(mmTree));

// ══════════════ B. mind-map 导出 → MindFlow 打开 ══════════════
Section("B. mind-map 导出 .md → MindFlow 打开");

// 用 mind-map 的真实模型造树：根 + 3 个子主题；其中「正常用例」带自身概要（无 range，叶子形态）
// 以及根上带一个 range 概要（覆盖第 0..2 个子主题）—— 这是 mind-map 的两种概要用例
const mmDoc = {
  data: { text: "登录功能测试" },
  children: [
    {
      data: { text: "正常用例", generalization: [{ text: "只覆盖正常用例" }] },
      children: [{ data: { text: "输入正确的用户名密码", note: "登录成功后应校验跳转地址。" } }]
    },
    { data: { text: "异常用例" }, children: [{ data: { text: "密码错误给出明确提示" } }] }
  ]
};
const mmMd = transformToMarkdown(mmDoc);
console.log("mind-map 导出的 Markdown：\n" + mmMd.split("\n").map(l => "  | " + l).join("\n"));

Check("B1 mind-map 把概要写成「主题行后的 [文字]」",
  /# 正常用例 \[只覆盖正常用例\]/.test(mmMd), JSON.stringify(mmMd.split("\n")[2]));

const back = mfParseDoc(mmMd);
console.log("MindFlow 解析到 " + back.entries.length + " 个主题：" +
  back.entries.map(e => e.text).join(" / "));

Check("B2 MindFlow 读出 mind-map 的标题层级（5 个主题）",
  back.entries.length === 5 && back.entries[0].text === "登录功能测试",
  JSON.stringify(back.entries.map(e => e.text)));

Check("B3 `[概要]` 后缀被剥掉，不再混进主题正文",
  !back.entries.some(e => /[\[\]]/.test(e.text)),
  JSON.stringify(back.entries.map(e => e.text)));

Check("B4 `[只覆盖正常用例]` 还原成「正常用例」自身（self）的概要",
  (function () {
    const hit = back.entries.find(e => e.text === "正常用例");
    return !!hit && hit.summaries.length === 1 &&
      hit.summaries[0].text === "只覆盖正常用例" && hit.summaries[0].self === true;
  })(),
  JSON.stringify(back.entries.map(e => [e.text, e.summaries])));

Check("B5 mind-map 的备注（裸段落）落到宿主主题的 note，且不多出一个主题",
  back.entries.some(e => e.text === "输入正确的用户名密码" && e.meta.note === "登录成功后应校验跳转地址。") &&
  !back.entries.some(e => e.text === "登录成功后应校验跳转地址。"),
  JSON.stringify(back.entries.map(e => [e.text, e.meta.note || "-"])));

// ★ 不能为了兼容 mind-map 把旧行为打坏：没有任何 `#` 的纯文本大纲仍按主题解析
const plainOutline = mfParseDoc("甲\n乙\n丙");
Check("B6 纯文本大纲（无 `#`）仍按主题解析（旧行为不回退）",
  plainOutline.entries.length === 3 && plainOutline.entries.map(e => e.text).join("/") === "甲/乙/丙",
  JSON.stringify(plainOutline.entries.map(e => e.text)));

// ══════════════ C. 概要正文被拍平成一行 / 目标路径定位失败时的容错 ══════════════
Section("C. 概要容错：正文与「目标:」被拍平成一行（用户现象）");
const flatMd = [
  "# 登录功能测试", "",
  "```generalization", "只覆盖正常用例 目标: 登录功能测试/正常用例", "```", "",
  "## 正常用例", "## 异常用例", ""
].join("\n");
const flat = mfParseDoc(flatMd);
const flatSum = (flat.entries.find(e => e.text === "登录功能测试") || {}).summaries || [];
Check("C1 一行里的「文字 目标: 路径」被拆开 —— 概要正文不含 `目标:`",
  flatSum.length === 1 && flatSum[0].text === "只覆盖正常用例",
  JSON.stringify(flatSum));
Check("C2 同一行里的「目标: 路径」被解析成 targets（覆盖范围不会被放大）",
  flatSum.length === 1 && flatSum[0].targets.length === 1 &&
  flatSum[0].targets[0] === "登录功能测试/正常用例",
  JSON.stringify(flatSum[0] && flatSum[0].targets));

console.log("\n──────────────────────────────────────────");
console.log("mind-map 源码: " + MIND_SRC);
console.log("pass=" + pass + " fail=" + fail + (fail ? "  失败: " + failures.join(" ‖ ") : ""));
process.exit(fail ? 1 : 0);
