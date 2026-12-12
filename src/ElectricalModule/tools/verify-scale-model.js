#!/usr/bin/env node
// ====
// 静态契约：统一缩放模型（scaleX / scaleY）
//
//   背景：旧实现里"外框尺寸"与"内容缩放"是两套互不相干的机制 ——
//   setComponentSize 只把端口按比例搬走、却没缩放 contentGroup，
//   于是安装板四角安装孔、断路器三相触点间距全部纹丝不动。
//
//   修复后唯一权威模型：
//     baseWidth/baseHeight = 符号固有尺寸（markup 自己的坐标系）
//     scaleX/scaleY        = 外框 / 基准，**同时**作用于 contentGroup 与端口
//     外框尺寸 ≡ baseWidth × scaleX
//
//   本脚本只做源码级契约检查（运行时行为由 verify-scale-dom.mjs 用真实浏览器验证）：
//   任何一条被破坏，缩放就会重新退化成"只变外框、内部不相随"。
// ====

import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = dirname(fileURLToPath(import.meta.url));
const JS = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js");

const read = (f) => readFileSync(resolve(JS, f), "utf8");
const graph = read("1.graph.js");
const inter = read("5.interactions.js");
const sym = read("2.symboldef.js");
const bridge = read("7.bridge.js");

let pass = 0,
  fail = 0;
function check(name, cond, detail) {
  if (cond) {
    pass++;
    console.log("PASS  " + name + (detail ? "   [" + detail + "]" : ""));
  } else {
    fail++;
    console.log("FAIL  " + name + (detail ? "   -> " + detail : ""));
  }
}

// ---------------------------------------------------------------------------
console.log("== 1.graph.js：模型定义与内容变换 ==");
// ---------------------------------------------------------------------------
check("定义了缩放模型版本号 SCALE_MODEL_VERSION", /window\.SCALE_MODEL_VERSION\s*=\s*2/.test(graph));
check("定义了 isContentScalable 判定", /function isContentScalable\(cell\)/.test(graph));
check(
  "isContentScalable 覆盖 ignoreContentScale",
  /ignoreContentScale/.test(graph.split("function isContentScalable")[1]?.slice(0, 700) ?? ""),
);
check("isContentScalable 排除图框", /data\.isFrame\)\s*return false/.test(graph));
check("ensureNodeBaseData 写入 scaleX / scaleY", /data\.scaleX\s*=\s*scaleX/.test(graph) && /data\.scaleY\s*=\s*scaleY/.test(graph));
check("ensureNodeBaseData 维护 currentScale 兼容别名", /data\.currentScale\s*=\s*scaleX/.test(graph));
check("nodeVisualState 返回 scaleX / scaleY", /scaleX:\s*sx/.test(graph) && /scaleY:\s*sy/.test(graph));
check(
  "nodeContentTransformString 用 scaleX/scaleY（而非单一 scale）",
  /const sxN = Number\(st\.scaleX\)/.test(graph) && /const syN = Number\(st\.scaleY\)/.test(graph) && /scale\(\$\{sx\} \$\{sy\}\)/.test(graph),
);

// ---------------------------------------------------------------------------
console.log("\n== 端口换算：与内容变换共用同一组系数 ==");
// ---------------------------------------------------------------------------
const syncBody = inter.split("function syncPortArgsFromBase")[1]?.slice(0, 900) ?? "";
check("syncPortArgsFromBase 按 scaleX 换算 x", /base\.x \* sx/.test(syncBody));
check("★ syncPortArgsFromBase 按 scaleY 换算 y（旧版只用单一 scale）", /base\.y \* sy/.test(syncBody));
check("syncPortArgsFromBase 不再残留单一 scale 乘法", !/base\.y \* scale\b/.test(syncBody));

// ---------------------------------------------------------------------------
console.log("\n== 按倍数缩放 ==");
// ---------------------------------------------------------------------------
const scaleFn = inter.split("window.scaleComponentSize")[1]?.slice(0, 1400) ?? "";
check("scaleComponentSize 写入 scaleX 与 scaleY", /data\.scaleX\s*=/.test(scaleFn) && /data\.scaleY\s*=/.test(scaleFn));
check("scaleComponentSize 外框 = 基准 × 倍数", /cell\.resize\(Math\.round\(baseWidth \* scale\), Math\.round\(baseHeight \* scale\)\)/.test(scaleFn));
check("scaleComponentSize 仍受图框/背景层拦截", /isBackgroundSymbol\(cell\)\) return/.test(scaleFn));

// ---------------------------------------------------------------------------
console.log("\n== 直接改宽高（安装板 / 前面板） ==");
// ---------------------------------------------------------------------------
const setSizeFn = inter.split("window.setComponentSize")[1]?.slice(0, 2200) ?? "";
check("★ setComponentSize 由宽高反算 scaleX", /data\.scaleX\s*=\s*scalable \? w \/ baseWidth/.test(setSizeFn));
check("★ setComponentSize 由宽高反算 scaleY", /data\.scaleY\s*=\s*scalable \? h \/ baseHeight/.test(setSizeFn));
check(
  "★ setComponentSize 不再把 baseWidth 改写成用户目标尺寸（那会破坏可逆性）",
  !/data\.baseWidth\s*=\s*w\b/.test(setSizeFn),
);
check("setComponentSize 后端口按同一组系数换算", /syncPortArgsFromBase\(cell\)/.test(setSizeFn));
check("setComponentSize 后刷新内容变换", /scheduleNodeVisualRefresh\(cell\)/.test(setSizeFn));

// ---------------------------------------------------------------------------
console.log("\n== 拖动手柄：宽高必须各自独立换算 ==");
// ---------------------------------------------------------------------------
const bindFn = graph.split("function bindSizeToScale")[1]?.slice(0, 2200) ?? "";
check("★ 拖动改宽时用宽/基准算 scaleX", /const sx = size\.width \/ data0\.baseWidth/.test(bindFn));
check("★ 拖动改高时用高/基准算 scaleY（旧版没有这一条，纵向永远不同步）", /const sy = size\.height \/ data0\.baseHeight/.test(bindFn));
check("拖动同步后调用 syncPortArgsFromBase", /syncPortArgsFromBase/.test(bindFn));
check("自适应图元（文本框）跳过缩放补偿", /if \(!isContentScalable\(node\)\) return;/.test(bindFn));

// ---------------------------------------------------------------------------
console.log("\n== 方向切换后缩放不丢 ==");
// ---------------------------------------------------------------------------
const normFn = graph.split("window.normalizeComponentScale")[1]?.slice(0, 2000) ?? "";
check("normalizeComponentScale 保留 scaleX / scaleY", /prevSx/.test(normFn) && /prevSy/.test(normFn));
check("normalizeComponentScale 重新基准化后重设外框", /cell\.resize\(Math\.round\(data\.baseWidth \* prevSx\)/.test(normFn));
check("normalizeComponentScale 打上 scaleModel 版本", /data\.scaleModel = window\.SCALE_MODEL_VERSION/.test(normFn));

// ---------------------------------------------------------------------------
console.log("\n== 自适应图元 ==");
// ---------------------------------------------------------------------------
check("TextNote 声明 ignoreContentScale（避免双重缩放把字拉变形）", /SYMBOL_DEFS\.TextNote[\s\S]{0,400}?ignoreContentScale:\s*true/.test(sym));
check(
  "文本框确实用 100% 引用跟随外框",
  /SYMBOL_DEFS\.TextNote[\s\S]{0,900}?refWidth:\s*"100%"/.test(sym),
);

// ---------------------------------------------------------------------------
console.log("\n== 旧图纸自愈 ==");
// ---------------------------------------------------------------------------
check("loadDiagram 里对全图做基准归位", /ensureNodeBaseData\(n\)/.test(bridge) && /syncPortArgsFromBase\(n\)/.test(bridge));
check(
  "旧数据判据是 scaleModel 版本号（不会误伤正常节点）",
  /Number\(data0\.scaleModel\) !== window\.SCALE_MODEL_VERSION/.test(graph) ||
    /const legacy = Number\(data\.scaleModel\) !== window\.SCALE_MODEL_VERSION/.test(graph),
);

console.log("\nRESULT  pass=" + pass + "  fail=" + fail);
process.exitCode = fail ? 1 : 0;
