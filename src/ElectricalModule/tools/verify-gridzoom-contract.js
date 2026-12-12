#!/usr/bin/env node
// ====
// 网格步长 / 缩放回执 / 电缆预置 —— 静态契约验证
//
//   浏览器套件（gridzoom-probe.html）只能验证前端运行时行为；
//   这里补上"源码级契约"，把宿主侧（C#）与跨文件约定也钉死：
//     · 网格步长只有一个真源，任何地方都不许再硬编码 10 去吸附
//     · 缩放回执必须带 settled 标记，宿主才能把"适应窗口"的 47% 显示出来
//     · 电缆预置清单必须由宿主下发（CommonCablePresets → setCablePresets）
//     · 自动连接必须走"按元件推断芯数"的推断函数
//
//   用法：node verify-gridzoom-contract.js
// ====

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ROOT = resolve(__dirname, "../..");
const JS = resolve(ROOT, "TestStudio/wwwroot/Electrical/js");
const R = (p) => resolve(ROOT, p);

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};

const files = {};
const readJs = (n) => {
  if (!(n in files)) files[n] = readFileSync(resolve(JS, n), "utf8");
  return files[n];
};
const readAny = (rel) => readFileSync(R(rel), "utf8");

// 去掉注释与字符串字面量后统计（避免把注释里的说明误当成代码）
const stripComments = (s) => s.replace(/\/\*[\s\S]*?\*\//g, "").replace(/(^|[^:])\/\/[^\n]*/g, "$1");

// ---------------------------------------------------------------- 网格真源
const g1 = readJs("1.graph.js");
ok("1.graph.js 定义 DEFAULT_GRID_SIZE = 5", /window\.DEFAULT_GRID_SIZE\s*=\s*5\s*;/.test(g1));
ok("1.graph.js 定义 getGridStep()", /window\.getGridStep\s*=\s*function/.test(g1));
ok("1.graph.js 定义 snapToGridStep()", /window\.snapToGridStep\s*=\s*function/.test(g1));
ok("X6 Graph 初始 grid.size = 5", /grid:\s*\{[\s\S]{0,80}?size:\s*5\s*,/.test(g1));
ok("导线命中带被加宽（wrap strokeWidth > 10）", /X6\.Shape\.Edge\.config\([\s\S]{0,120}?wrap[\s\S]{0,60}?strokeWidth:\s*(1[1-9]|[2-9]\d)/.test(g1));

// ------------------------------------------------- 不许再有硬编码 10 的吸附
const SNAP_FILES = ["1.graph.js", "5.interactions.js", "6.junctions.js", "7.bridge.js",
  "10.placement.js", "11.shortcuts.js", "12.rightmenu.js", "13.systemdef.js"];
const offenders = [];
for (const f of SNAP_FILES) {
  const body = stripComments(readJs(f));
  const lines = body.split("\n");
  lines.forEach((ln, i) => {
    // 「Math.round(x / 10) * 10」这种网格取整 —— 现在一律不允许
    if (/Math\.round\(\s*[^)]*\/\s*10\s*\)\s*\*\s*10/.test(ln)) offenders.push(f + ":" + (i + 1) + "  " + ln.trim());
    // grid 配置里写死 size: 10
    if (/\bsize:\s*10\b/.test(ln)) offenders.push(f + ":" + (i + 1) + "  " + ln.trim());
  });
}
// 唯一豁免：文本框自适应高度里的 /10 取整（和网格无关）
const realOffenders = offenders.filter((s) => !/newHeight|totalLines/.test(s));
ok("全工程不再有硬编码 10 的网格吸附 / 网格尺寸", realOffenders.length === 0,
  realOffenders.length ? realOffenders.join(" | ") : "0 处");

// ------------------------------------------------------------ 网格 API 契约
const i5 = readJs("5.interactions.js");
ok("toggleCanvasGrid 走 redrawGrid()（size 由 buildGridConfig 统一带 getGridStep()）",
  /toggleCanvasGrid[\s\S]{0,900}?window\.redrawGrid\(\)/.test(i5));
ok("buildGridConfig 三种网格类型都显式带上 size（getGridStep 唯一真源）",
  /buildGridConfig[\s\S]{0,1200}?window\.getGridStep\(\)/.test(i5) &&
  (i5.match(/size:\s*s,/g) || []).length >= 1);
ok("★ 网格类型唯一真源 _currentGridType：setGridSize/setCustomCanvasBackground/setCanvasTheme/toggleCanvasGrid 不得硬编码 doubleMesh",
  /window\._currentGridType\s*=\s*window\._currentGridType\s*\|\|/.test(i5) &&
  (i5.match(/size:\s*s,\s*visible:\s*true,\s*type:\s*"doubleMesh"/g) || []).length === 1);   // 仅 buildGridConfig 内 1 处
ok("setGridSize 缺省值用 DEFAULT_GRID_SIZE(5) 而不是 10",
  /Number\(size\)\s*\|\|\s*window\.DEFAULT_GRID_SIZE/.test(i5));
ok("setGridSize 会把真实步长回执宿主（gridSizeChanged）",
  /type:\s*"gridSizeChanged",\s*\n?\s*size:\s*s/.test(i5));
// ★ 2026-11-14：规则被用户报障修正 —— 恒黑点（#111111）在暖白底上 5px 一点，
//   视觉上就是一层灰雾；换到暗底（#0A0E1A）它对比度只有 1.1:1，等于没有。
//   现改为按背景明暗自适应，「暖白底」这条用户需求不变。
ok("★ 点阵网格配套暖白背景；点色按背景明暗自适应（不再恒黑 #111111）",
  /DOT_GRID_BG\s*=\s*"#FAF6EE"/.test(i5) &&
  !/_currentGridDotColor\s*=\s*"#111111"/.test(i5) &&
  /_currentGridDotColor\s*=\s*light\s*\?/.test(i5));
ok("setGridType 切点阵时应用 DOT_GRID_BG 背景",
  /case\s*"dot"[\s\S]{0,400}?applyGridBackground\(window\.DOT_GRID_BG\)/.test(i5));

// ------------------------------------------------------------ 画布明暗统一入口
//   「EPLAN 白色背景点阵，原理图看不清」的三条根因逐条钉死：
//   ① 点阵只换底不换图元配色；② 明暗靠 "light" 字符串判定，点阵暖白漏判；
//   ③ theme-light CSS 类只有切主题才打。另修 setCustomCanvasBackground 的裸引用 bug。
const b7src = readJs("7.bridge.js");
ok("★ 存在画布明暗唯一入口 syncCanvasToneByBackground（背景色变化必须走它）",
  /window\.syncCanvasToneByBackground\s*=\s*function/.test(i5));
ok("★ 暖白底也会全图适配图元配色（否则 #E2E8F0 近白文字在白底上=看不见）",
  /syncCanvasToneByBackground[\s\S]{0,1800}?window\.adaptAllCellColorsToTheme\(\)/.test(i5));
ok("★ 明暗按背景实际明度判定，不靠 \"light\" 字符串（点阵暖白不是 light 主题）",
  /syncCanvasToneByBackground[\s\S]{0,400}?isLightColor\(bgHex\)/.test(i5) &&
  !/themeKey === "light"/.test(i5));
ok("★ theme-light CSS 类随背景明暗切换（端口文字 / 框选辅助色）",
  /syncCanvasToneByBackground[\s\S]{0,1400}?classList\.toggle\("theme-light",\s*light\)/.test(i5));
ok("★ setGridType 的 dot 分支不再自己写死点色（统一交给入口自适应）",
  !/case\s*"dot"[\s\S]{0,300}?window\._currentGridDotColor\s*=\s*"#/.test(i5));
ok("★ setCustomCanvasBackground 用入口返回值，不再裸引用 isBright（原来必然 ReferenceError 被 catch 吞掉）",
  /const light = applyGridBackground\(hexColor\)/.test(i5) &&
  !/\$\{isBright \?/.test(i5));
ok("★ 载入图纸后补一次亮色适配（fromJSON 不触发 node:added，白底切页会漏适配）",
  /isLightCanvasTheme[\s\S]{0,220}?adaptAllCellColorsToTheme/.test(b7src));
ok("★ 悬浮提示名称有 NAME_MAP 兜底（清单 symbolMeta 查不到也能显示符号名）",
  /__symbolNameFallback/.test(readJs("11.shortcuts.js")) &&
  /__symbolNameFallback/.test(i5));

// ------------------------------------------------------------ 缩放回执契约
ok("存在 syncZoomToHost()", /window\.syncZoomToHost\s*=\s*function/.test(i5));
ok("syncZoomToHost 回执里带 settled 标记", /zoomChanged[\s\S]{0,120}?settled:\s*!!settled/.test(i5));
ok("存在 zoomToFitAndSync() 且内部回执", /window\.zoomToFitAndSync\s*=\s*function[\s\S]{0,400}?return window\.syncZoomToHost\(true\)/.test(i5));
ok("setGraphZoom 按稳定倍率回执（settled=true）", /const actualZoom = window\.syncZoomToHost\(true\)/.test(i5));
ok("stepGraphZoom 按中间值回执（settled=false）", /window\.syncZoomToHost\(false\)/.test(i5));

const b7 = readJs("7.bridge.js");
const bareFit = (stripComments(b7).match(/(?<!window\.)\bgraph\.zoomToFit\(/g) || []);
ok("7.bridge.js 里不再有裸 graph.zoomToFit()（一律走 window.zoomToFitAndSync）",
  bareFit.length === 0, bareFit.length + " 处");
ok("7.bridge.js 用的是 window.zoomToFitAndSync（不是 graph.zoomToFitAndSync）",
  !/graph\.zoomToFitAndSync/.test(stripComments(b7)) && /window\.zoomToFitAndSync/.test(b7));
ok("loadDiagram 区分空图纸（空图纸不再走 zoomToFit）",
  /const hasContent = Array\.isArray\(cells\) && cells\.length > 0/.test(b7));

// ------------------------------------------------- 电缆定义命中区域契约
const s13 = readJs("13.systemdef.js");
ok("电缆定义标签 markup = 透明命中矩形 + 文字",
  /markup:\s*\[\s*\{[^}]*tagName:\s*"rect"[^}]*selector:\s*"hit"[^}]*\}\s*,\s*\{[^}]*tagName:\s*"text"/.test(s13));
ok("命中矩形不可见（fill transparent / stroke none）",
  /fill:\s*"transparent"[\s\S]{0,80}?stroke:\s*"none"/.test(s13));
ok("标签文字显式开启 pointer-events（否则无命中区域）",
  /pointerEvents:\s*"visiblePainted"/.test(s13));
ok("电缆定义标记命中矩形+文字（无 body 底框）",
  /paintCableDefinition[\s\S]*?\n\}/.test(s13) &&
  !/selector:\s*"body"/.test((/function paintCableDefinition[\s\S]*?\n\}/.exec(s13) || [""])[0]));

// -------------------------------------------------------- 预置清单与芯数推断
ok("13.systemdef.js 提供 setCablePresets / getCablePresets",
  /window\.setCablePresets\s*=\s*function/.test(s13) && /window\.getCablePresets\s*=\s*function/.test(s13));
ok("存在芯数解析 cableCoreCount()", /window\.cableCoreCount\s*=\s*function/.test(s13));
ok("存在 inferCableForNodes()", /window\.inferCableForNodes\s*=\s*function/.test(s13));
ok("推断会优先命中宿主下发的预置清单", /pickPresetByKeyword[\s\S]{0,600}?window\.__CABLE_PRESETS/.test(s13));
ok("connectCableBetween 走推断（不再挂空规格）",
  /window\.inferCableForNodes\(a,\s*b\)/.test(s13) && /const spec = \(opts && opts\.spec\) \|\| infer\.spec/.test(s13));
ok("TNode 被归入三图通用符号", /TNode:\s*1/.test(readJs("5.interactions.js")));

const b1 = readJs("11.shortcuts.js");
const b10 = readJs("10.placement.js");
ok("方向键微调步长取自 graph.getGridSize()", /graph\.getGridSize\(\)/.test(b1));
ok("中断点批量放置不再硬编码 /10 吸附", !/Math\.round\(rawX \/ 10\)/.test(stripComments(b10)));

// ------------------------------------------------------------- 宿主侧（C#）
const VM = R("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
if (!existsSync(VM)) {
  ok("找到 ElectricalDesignViewModel.cs", false, VM);
} else {
  const vm = readFileSync(VM, "utf8");
  ok("宿主 CurrentGridSize 默认值 = 5", /_currentGridSize\s*=\s*5\s*;/.test(vm));
  ok("宿主启动时下发网格/预置/缩放（PushGridSizeQuietAsync）",
    /PushGridSizeQuietAsync/.test(vm) &&
    /window\.setCablePresets/.test(vm) && /window\.syncZoomToHost/.test(vm));
  ok("NavigationCompleted 里调用了启动对齐下发",
    /ExecuteApplyWireRuleAsync\(\);[\s\S]{0,600}?await PushGridSizeQuietAsync\(\);/.test(vm));
  ok("宿主处理 gridSizeChanged 回执且断环",
    /case "gridSizeChanged":/.test(vm) && /_suppressGridPush/.test(vm));
  ok("缩放档位下拉是 ObservableCollection（非档位倍率才能显示）",
    /ObservableCollection<string>\s+ZoomLevelOptions/.test(vm));
  ok("宿主按 settled 决定是否插入非档位倍率",
    /settled && !ZoomLevelOptions\.Contains\(preset\)\)\s*InsertZoomOption\(preset\)/.test(vm));
  ok("宿主有防缩放回环的 _syncingZoomFromWeb 守卫",
    /_syncingZoomFromWeb/.test(vm) && /SelectedZoomOption[\s\S]{0,200}?_syncingZoomFromWeb/.test(vm));
  ok("宿主把 CommonCablePresets 下发给前端",
    /CommonCablePresets/.test(vm) && /window\.setCablePresets\(\{spec\}\)/.test(vm));
}

// ---------------------------------------------------------------- 背景透明化
//   2026-11-14 用户报障：「元件的背景必须透明，否则黑色背景下元件背景是白色，
//   白色背景下元件背景是黑色，尤其是导线标签、灯、电机、接触器的触点圆弧、
//   端子圆圈、图框底部」。
//
//   这一组钉住三件事，缺一件就会复发：
//     ① 白名单 + 递归展开 markup.children（只扫顶层 ⇒ 认不出文字 ⇒ 字会被抹掉）；
//     ② 写 "transparent" 而不是 "none"（后者退出命中测试，图框标题栏点不动）；
//     ③ 三条入口（全图适配 / 新节点 / 载入）与主题无关地都要跑。
{
  const it = stripComments(readJs("5.interactions.js"));
  const br = stripComments(readJs("7.bridge.js"));
  const tb = stripComments(readJs("15.table.js"));

  ok("5.interactions.js 定义背景色族白名单 CANVAS_BG_FILLS",
    /window\.CANVAS_BG_FILLS\s*=/.test(it) && /"#0A0E1A"/.test(it) && /"#131929"/.test(it) && /"#FFFFFF"/.test(it));
  ok("透明化函数 transparentizeCellFills 存在", /window\.transparentizeCellFills\s*=\s*function/.test(it));
  ok("★ markup 的 selector 递归展开 children（只扫顶层会把文字当图形）",
    /function walk\(list\)/.test(it) && /if \(Array\.isArray\(n\.children\)\) walk\(n\.children\)/.test(it));
  ok("★ 文字图元排除在透明化之外（fill 是字色）",
    /function __isTextTag\(tag\)/.test(it) && /if \(__isTextTag\(tag\)\) return;/.test(it));
  ok("★ 拿不到 tagName 时保守跳过（判不准就不改）",
    /if \(!tag\) return;/.test(it));
  ok("★★ 写的是 transparent 而不是 none（none 会让图元退出命中测试）",
    /fill: "transparent"/.test(it) && !/next\[sel\] = Object\.assign\(\{\}, a, \{ fill: "none" \}\)/.test(it));
  ok("透明化同步改写 __themeBaseAttrs 快照（否则下一轮又被映射成白块）",
    /__themeBaseAttrs\[key\] = "transparent"/.test(it));
  ok("半透明深色底衬（rgba）也归零，但只限图框/表格类",
    /function __isTranslucentBgFill/.test(it) && /Frame\|Table\|TitleBlock/.test(it));
  ok("adaptCellColorsToTheme 先透明化、再算主题色",
    /transparentizeCellFills\(cell\)[\s\S]{0,220}?const light = window\.isLightCanvasTheme\(\)/.test(it));
  ok("★ 新节点适配与明暗无关（暗底上的白填充同样是白斑）",
    /function scheduleCellThemeAdapt[\s\S]{0,400}?transparentizeCellFills/.test(it) &&
    !/function scheduleCellThemeAdapt\(cell\) \{\s*\n\s*if \(!window\.isLightCanvasTheme\(\)\) return;/.test(it));
  ok("syncCanvasToneByBackground 调 transparentizeAllFills",
    /window\.transparentizeAllFills\(\);/.test(it));
  ok("★ 批量透明化期间抑制 dirty（不是用户改动，别把图纸标脏）",
    /window\.__suppressDirtyNotify = true;/.test(it) && /window\.__suppressDirtyNotify = prev;/.test(it));
  ok("边（导线标签）有独立的 transparentizeEdgeLabels",
    /window\.transparentizeEdgeLabels\s*=\s*function/.test(it) && /__suppressLabelPosPersist/.test(it));
  ok("★ loadDiagram 无条件做透明化（不只在浅色主题）",
    /window\.transparentizeAllFills\(\)/.test(br));
  ok("图框顶部标尺不再垫半透明深色底衬（rgba(30, 41, 59, 0.4)）",
    !/rgba\(30, 41, 59, 0\.4\)/.test(tb));
}

console.log(out.join("\n"));
console.log("----");
console.log("RESULT  pass=" + pass + "  fail=" + fail);
process.exitCode = fail > 0 ? 1 : 0;
