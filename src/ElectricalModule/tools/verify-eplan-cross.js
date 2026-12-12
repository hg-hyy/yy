#!/usr/bin/env node
// ====
// EPLAN 级「穿越相交自动捕获」—— 静态契约 + 求交数学真值测试
//
//   覆盖三类新图元（id 全部挂在 SYMBOL_DEFS 上）：
//     ① Cable_Definition_Line     电缆定义线：横向蓝线穿过导线 → 自动求交、
//                                 在交点打线色标（BK/BN/GNYE…）、按芯数自动改规格
//     ② Potential_Definition_Point 电位定义点：按电位名自动配色（PE 绿 / L 红 / N 蓝）
//     ③ Device_Connection_Point   设备连接点：双击改 -U1:1
//   以及 ④ 端子排穿越线：划线 → 交点处自动成排生成 XT:1 / XT:2 …
//
//   ★ 本套件不只看"函数在不在"，还**真的把求交函数抽出来跑**：
//     线段求交是这套功能的数学地基，写错一个符号就会"永远不相交"或"到处乱插端子"，
//     而浏览器探针只能覆盖到少数几条线。这里用世界坐标真值把它钉死。
//
//   用法：node verify-eplan-cross.js
// ====

import { readFileSync, existsSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ROOT = resolve(__dirname, "../..");
const R = (p) => resolve(ROOT, p);

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const count = (hay, needle) => hay.split(needle).length - 1;
const read = (rel) => {
  if (!existsSync(R(rel))) throw new Error("文件不存在: " + rel);
  return readFileSync(R(rel), "utf8");
};

const DEFS = read("TestStudio/wwwroot/Electrical/js/2.symboldef.js");
const SYS = read("TestStudio/wwwroot/Electrical/js/13.systemdef.js");
const INTER = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
const PLACE = read("TestStudio/wwwroot/Electrical/js/10.placement.js");
const GRAPHJS = read("TestStudio/wwwroot/Electrical/js/1.graph.js");
const CATALOG = read("ElectricalModule/Services/ElectricalCatalog.cs");
const VM = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
const VIEW = read("ElectricalModule/Views/ElectricalDesignView.xaml");
// 真实浏览器探针页（多处断言要用：既要它的存在，也要它"确实断言到了什么"）
const PROBE = read("ElectricalModule/tools/eplan-probe.html");
const JS_DIR = resolve(ROOT, "TestStudio/wwwroot/Electrical/js");
const JS_FILES = readdirSync(JS_DIR).filter((f) => f.endsWith(".js"));
// 注释里会引用违规写法做说明（"曾经手抄在 8 处"）→ 契约判定前先剥掉整行注释，
// 否则断言测的是注释文案而不是代码。
const stripLineComments = (s) => s.split("\n").filter((l) => !/^\s*\/\//.test(l)).join("\n");
const JS_CODE = Object.fromEntries(JS_FILES.map((f) =>
  [f, stripLineComments(read("TestStudio/wwwroot/Electrical/js/" + f))]));

// ═════════════════════════════════════════════════════════════════
// A. ★ 求交数学真值测试（把源文件里的函数抽出来真的跑）
// ═════════════════════════════════════════════════════════════════
function extractFunction(src, marker) {
  const i = src.indexOf(marker);
  if (i < 0) return null;
  const end = src.indexOf("\n};", i);
  if (end < 0) return null;
  // 去掉 "window.xxx = " 前缀与结尾分号，再包成表达式求值
  const body = src.slice(i, end + 2)
    .replace(/^window\.[A-Za-z0-9_$]+\s*=\s*/, "")
    .replace(/;\s*$/, "");
  try {
    // eslint-disable-next-line no-new-func
    return new Function("return (" + body + ");")();
  } catch (err) {
    return null;
  }
}

const intersect = extractFunction(SYS, "window.getLineSegmentsIntersection = function");
ok("13.systemdef.js 暴露 window.getLineSegmentsIntersection（可从源文件抽取执行）",
  typeof intersect === "function");

if (typeof intersect === "function") {
  const near = (a, b, eps = 1e-6) => Math.abs(a - b) < eps;
  const eq = (p, x, y) => !!p && near(p.x, x) && near(p.y, y);

  // 1) 典型场景：横向电缆线 y=100（x 0→200）压住竖直导线 x=50（y 0→200）
  ok("求交：水平线 × 竖直线 → 交点精确为 (50,100)",
    eq(intersect(0, 100, 200, 100, 50, 0, 50, 200), 50, 100),
    JSON.stringify(intersect(0, 100, 200, 100, 50, 0, 50, 200)));

  // 2) 参数顺序无关（交换 AB / CD 必须得到同一个点）
  ok("求交：交换两条线段的参数顺序结果一致（对称性）",
    eq(intersect(50, 0, 50, 200, 0, 100, 200, 100), 50, 100));

  // 3) 竖直线在蓝线右侧之外 → 不相交
  ok("求交：导线的 x 超出蓝线范围（x=300 vs 线 0→200）→ 不相交",
    intersect(0, 100, 200, 100, 300, 0, 300, 200) === null);

  // 4) 导线"够长"但没跨到 y=100 → 不相交
  ok("求交：导线只到 y=80（没够到 y=100）→ 不相交",
    intersect(0, 100, 200, 100, 50, 0, 50, 80) === null);

  // 5) 平行（两条水平线）→ 不相交，且不能因除零产生 NaN
  ok("求交：平行线判定为不相交（除零保护，绝不返回 NaN 点）",
    intersect(0, 100, 200, 100, 0, 140, 200, 140) === null);

  // 6) 完全共线重叠 → 工程上不算"穿过"
  ok("求交：共线重叠不算相交（避免一条线被重复计一芯）",
    intersect(0, 100, 200, 100, 50, 100, 300, 100) === null);

  // 7) 斜线相交：y=x 与 y=100-x 交于 (50,50)
  ok("求交：斜线 × 斜线 → (50,50)",
    eq(intersect(0, 0, 100, 100, 0, 100, 100, 0), 50, 50));

  // 8) 端点相接（s=0 / t=1 边界）算相交 —— EPLAN 里导线端点正好被压住也要算一芯
  ok("求交：端点相接（s=0 / t=1）算相交",
    eq(intersect(0, 100, 200, 100, 0, 100, 0, 200), 0, 100));

  // 9) ★ 绝不取整：交点在 47.5 时不能被 Math.round 成 48
  ok("求交：交点坐标不被取整（47.5 必须还是 47.5，不是 48）",
    eq(intersect(0, 47.5, 200, 47.5, 30, 0, 30, 200), 30, 47.5));
}

ok("求交函数体内没有 Math.round（网格真源只能是 window.getGridStep）",
  !/getLineSegmentsIntersection[\s\S]{0,600}?Math\.round/.test(SYS));

// ═════════════════════════════════════════════════════════════════
// B. 三个图元的符号定义
// ═════════════════════════════════════════════════════════════════
ok("2.symboldef.js 定义了电缆定义线几何常量 window.CABLE_DEF_LINE_GEOM",
  /window\.CABLE_DEF_LINE_GEOM\s*=\s*\{/.test(DEFS));
ok("电缆定义线几何常量含 lineY / lineX1 / lineX2 / markSlotCount（求交引擎读同一份）",
  /lineY:/.test(DEFS) && /lineX1:/.test(DEFS) && /lineX2:/.test(DEFS) && /markSlotCount:/.test(DEFS));

ok("SYMBOL_DEFS.Cable_Definition_Line 已定义",
  /SYMBOL_DEFS\.Cable_Definition_Line\s*=\s*\{/.test(DEFS));
ok("电缆定义线有 4 个铭牌文字槽位 tagBmk/tagSpec/tagVoltage/tagDesc",
  ["tagBmk", "tagSpec", "tagVoltage", "tagDesc"].every((s) => DEFS.includes('selector: "' + s + '"')));
ok("电缆定义线有 colorMark 槽位（最多 12 芯）",
  DEFS.includes('"colorMark" + i') && /markSlotCount:\s*12/.test(DEFS));
ok("电缆定义线有**加宽命中带** cableHit（可见线只有 2px，手抓不住）",
  /selector: "cableHit"/.test(DEFS) && /strokeWidth: 10/.test(DEFS));
ok("电缆定义线的命中区用 transparent（不是 none）+ pointerEvents:all —— 双保险",
  /fill: "transparent", stroke: "none", pointerEvents: "all"/.test(DEFS) &&
  /stroke: "transparent", strokeWidth: 10, fill: "none", pointerEvents: "all"/.test(DEFS));
ok("电缆定义线不声明端子（它是标注图元，不参与电气连接）",
  /SYMBOL_DEFS\.Cable_Definition_Line\s*=\s*\{[\s\S]*?ports: \[\],/.test(DEFS));
ok("电缆定义线默认属性含 显示设备标识符/规格型号/额定电压/功能文本（EPLAN 电缆属性键）",
  ["显示设备标识符", "规格型号", "额定电压", "功能文本"].every((k) => DEFS.includes('"' + k + '"')));

ok("SYMBOL_DEFS.Potential_Definition_Point 已定义",
  /SYMBOL_DEFS\.Potential_Definition_Point\s*=\s*\{/.test(DEFS));
ok("电位定义点 = 竖直引线 + 空心圆 + 电位名 + 电压/截面 两行文字",
  /selector: "stem"/.test(DEFS) && /selector: "ring"/.test(DEFS) &&
  /selector: "potName"/.test(DEFS) && /selector: "voltageSpec"/.test(DEFS));
ok("电位定义点圆心 (10,15) 是 5 的倍数 —— 节点吸附后圆心必落网格点",
  /ring:\s*\{[^}]*cx:\s*10,\s*cy:\s*15/.test(DEFS));
ok("电位定义点隐藏端子号（不产生\"一片悬空端子\"）",
  /SYMBOL_DEFS\.Potential_Definition_Point\s*=\s*\{[\s\S]*?hidePortLabels:\s*true/.test(DEFS));

ok("SYMBOL_DEFS.Device_Connection_Point 已定义",
  /SYMBOL_DEFS\.Device_Connection_Point\s*=\s*\{/.test(DEFS));
ok("设备连接点 = 引线 + 空心圆 + 下方居中 connTag",
  /selector: "leadLine"/.test(DEFS) && /selector: "pinCircle"/.test(DEFS) && /selector: "connTag"/.test(DEFS));
ok("设备连接点默认标号是 -U1:1 且用等宽字体居中",
  /text: "-U1:1"/.test(DEFS) && /textAnchor: "middle"/.test(DEFS));
ok("设备连接点引线顶端 (10,0) 是接线点，落在网格点上",
  /leadLine:\s*\{[^}]*x1:\s*10,\s*y1:\s*0/.test(DEFS));

// ═════════════════════════════════════════════════════════════════
// C. 引擎：求交、打标、配色、划线生成端子
// ═════════════════════════════════════════════════════════════════
ok("引擎用**渲染路径**取折线（edgeWorldPolyline + getPointAtLength）",
  /window\.edgeWorldPolyline\s*=\s*function/.test(SYS) &&
  /getPointAtLength\(\(len \* i\) \/ n\)/.test(SYS));
ok("★ 折线提取以 getVertices() 仅作退路，主路径是 <path> 渲染几何",
  /退路：声明式折线/.test(SYS) &&
  SYS.indexOf("getPointAtLength") < SYS.indexOf("edge.getVertices ? edge.getVertices()"));
ok("可穿越导线排除 尺寸标注 / 手绘几何图元 / 端子跳线 / 预览线",
  /isDimension \|\| d\.isGeometricPrimitive \|\| d\.isTerminalJumper/.test(SYS) &&
  /isTerminalCrossingPreview/.test(SYS));
ok("交点按 0.5 单位去重（同一条导线会被采样命中多次）",
  /Math\.abs\(h\.x - inter\.x\) < 0\.5/.test(SYS));
ok("交点从左到右排序（线色按 IEC 顺序分配的关键）",
  /hits\.sort\(\(a, b\) => \(a\.x - b\.x\)/.test(SYS));
ok("线色序列按 IEC 60446 / GB-T 6995：BK/BN/GNYE…",
  /window\.CABLE_CORE_COLORS\s*=\s*\["BK", "BN", "GNYE"/.test(SYS));
ok("自动改规格时保留原有截面（3x1.5mm² → 只改芯数）",
  /window\.cableSectionPart\s*=\s*function/.test(SYS) && /hits\.length \+ "x" \+ window\.cableSectionPart\(cur\)/.test(SYS));
ok("★ 打标用整块合并的 setAttrs（不是带 \"/\" 的路径键，那会写出不存在的 attr）",
  /const merged = \(sel, extra\) => Object\.assign\(\{\}, cur\[sel\] \|\| \{\}, extra\)/.test(SYS) &&
  !/patch\["colorMark" \+ \(idx \+ 1\) \+ "\/x"\]/.test(SYS));
ok("清掉多余旧线色标（从穿 4 根挪到穿 2 根时必须抹掉后两个）",
  /patch\[sel\] = merged\(sel, hit \? \{[\s\S]{0,400}?\{ text: "" \}\)/.test(SYS));
// ★ Round 5 需求 2 起：电位配色不再由 potentialThemeColor 自持硬编码色，
//   而是统一查 1.graph.js 的 POTENTIAL_COLORS（交流 L1 黄/L2 绿/L3 红/N 黑/PE 黄绿虚线）
//   与 POTENTIAL_DC_COLORS（直流 +24V 红 / 0V 青）——避免"导线配色表"与"图元配色"两套真源打架。
ok("★ 电位配色：统一查 POTENTIAL_COLORS / POTENTIAL_DC_COLORS 真源（L1 黄/L2 绿/L3 红/N 黑/PE 黄绿虚线/+24V 红/0V 青）",
  /window\.potentialThemeColor\s*=\s*function/.test(SYS) &&
  /window\.POTENTIAL_COLORS/.test(SYS) &&
  /window\.POTENTIAL_DC_COLORS/.test(SYS));
ok("updatePotentialPoint 回写 data（电位名/电压/截面/线色）+ 同步图面几何与文字",
  /window\.updatePotentialPoint\s*=\s*function/.test(SYS) &&
  /data\.potentialName = pName/.test(SYS) && /"potName\/fill": theme/.test(SYS) === false &&
  /cell\.setAttrByPath\("potName\/fill", theme\)/.test(SYS));
ok("createTerminalsByCrossingLine：每个交点落一个端子，编号 1..N",
  /window\.createTerminalsByCrossingLine\s*=\s*function/.test(SYS) &&
  /const number = String\(idx \+ 1\)/.test(SYS) && /const label = strip \+ ":" \+ number/.test(SYS));
ok("★ 端子在交点处**不**做网格吸附（端子必须正好骑在这根导线上）",
  /x: h\.x - def\.width \/ 2/.test(SYS) && /y: h\.y - def\.height \/ 2/.test(SYS));
ok("端子 data 带 strip / number / label / attributes（与 8.Terminal.js 的约定一致）",
  /strip: strip,/.test(SYS) && /number: number,/.test(SYS) && /label: label,/.test(SYS));
ok("划线生成端子后重算汇合点（scheduleJunctionUpdate）",
  /if \(typeof scheduleJunctionUpdate === "function"\) scheduleJunctionUpdate\(\)/.test(SYS));
ok("端子排代号默认为 XT，且可由调用方覆盖（会话选项 _crossingLineOpts.strip）",
  /strip: \(o\.strip && String\(o\.strip\)\.trim\(\)\) \|\| "XT"/.test(JS_CODE["13.systemdef.js"]) &&
  /window\.startCrossingLine\("terminal", \{ strip: stripName \}\)/.test(JS_CODE["13.systemdef.js"]));

// ═════════════════════════════════════════════════════════════════
// D2. ★★ 划线端子必须**真的把导线打断**并用端子串接
//     （参考"双击导线插入 T 节点"的实现 —— 两者共用同一份打算法）
//
//   老实现只把端子"浮"在导线上：原导线照样直通，两端根本没进端子 ⇒ 网表里
//   这个端子是**孤立**的，等电位关系全丢。修法 = 断开成两段 + 两段各接一个端口。
// ═════════════════════════════════════════════════════════════════
ok("★ 通用打断算法收敛成唯一出口 window.splitWireAtPoint（T 节点 / 端子共用一份）",
  /window\.splitWireAtPoint = function \(edge, x, y, node, portMin, portMax, opts\)/.test(INTER));
ok("★ breakWireWithTNode 改为调用 splitWireAtPoint（不再各自抄一份拆分逻辑）",
  /window\.breakWireWithTNode = function \([\s\S]{0,1500}?window\.splitWireAtPoint\(edge, snappedX, snappedY, dot, "1", "2"\)/
    .test(JS_CODE["5.interactions.js"]));
ok("打断算法带存活校验（已打断的旧边不许再打断一次，否则凭空多出节点）",
  /if \(typeof graph\.getCellById !== "function" \|\| graph\.getCellById\(edge\.id\) !== edge\) return null;/
    .test(JS_CODE["5.interactions.js"]));
ok("★ 端口极性按几何分配（小侧→portMin / 大侧→portMax。老实现写死 source→端口1，反接会互相穿越）",
  /const firstPort = \{ cell: node\.id, port: srcIsFirst \? pMin : pMax \}/.test(JS_CODE["5.interactions.js"]) &&
  /const secondPort = \{ cell: node\.id, port: srcIsFirst \? pMax : pMin \}/.test(JS_CODE["5.interactions.js"]));
ok("★ 划线端子落端子后调用 splitWireAtPoint 打断导线（这一步少了就是\"端子浮在导线上\"）",
  /window\.splitWireAtPoint\(h\.edge, h\.x, h\.y, node, "1", "2", \{ snap: false \}\)/
    .test(JS_CODE["13.systemdef.js"]));
ok("★ 打断点精确落在交点（snap:false）—— 端子圆心在交点，两段端点也必须在那，否则错开半格",
  /snap: false \}\)/.test(JS_CODE["13.systemdef.js"]) &&
  /const doSnap = !\(opts && opts\.snap === false\)/.test(JS_CODE["5.interactions.js"]));
ok("★ 端子朝向自动跟随导线走向（水平导线上必须转成 horizontal，否则两段拐着弯接过来）",
  /wireAxisAtPoint\(h\.edge, h\.x, h\.y\)/.test(JS_CODE["13.systemdef.js"]) &&
  /window\.rotateTerminal\(node\)/.test(JS_CODE["13.systemdef.js"]));
ok("端子落图前先把**全部**交点走向算完（落一个端子会改 manhattan 障碍图，后算的会被带偏）",
  /const plan = hits\.map\(function \(h\)/.test(JS_CODE["13.systemdef.js"]) &&
  /axis = window\.wireAxisAtPoint\(h\.edge, h\.x, h\.y\)/.test(JS_CODE["13.systemdef.js"]));
ok("made 回传 broken / edgeBefore / edgeAfter（探针才能断言\"真的断了\"）",
  /broken: !!\(split && split\.before && split\.after\)/.test(JS_CODE["13.systemdef.js"]));
ok("导线走向按\"离该点最近的线段\"判定，并用真实渲染路径校正（manhattan 绕行段不在 getVertices 里）",
  /window\.wireAxisAtPoint = function/.test(INTER) &&
  /window\.edgeWorldPolyline\(edge\)/.test(JS_CODE["5.interactions.js"]));

// ═════════════════════════════════════════════════════════════════
// D3. ★★ 电缆定义线：与划线端子**同一个手势** —— 划一条线，
//     交点打线色标、**直线不消失**、左端给出电缆定义铭牌
// ═════════════════════════════════════════════════════════════════
ok("★ 电缆定义线由\"划一条线\"生成：window.createCableDefinitionByLine(x1,y1,x2,y2)",
  /window\.createCableDefinitionByLine = function \(x1, y1, x2, y2\)/.test(SYS));
ok("★ 手势与划线端子**共用同一套会话**（CROSSING_LINE_MODE: terminal | cable）",
  /window\.CROSSING_LINE_MODE = null;/.test(SYS) &&
  /window\.startCrossingLine = function \(mode, opts\)/.test(SYS) &&
  /return window\.startCrossingLine\("cable", \{\}\)/.test(JS_CODE["13.systemdef.js"]));
ok("★ 蓝线世界几何 = **拖出来的那一段**（pos.x = left - lineX1，宽 = 拖出长度 + lineX1）",
  /const width = Math\.max\(G\.lineX1 \+ step, \(right - left\) \+ G\.lineX1\)/.test(SYS) &&
  /x: left - G\.lineX1,/.test(SYS) && /y: y - G\.lineY,/.test(SYS));
ok("★ 本体蓝线 / 命中带跟着画出长度走（几何常量只管\"默认 420\"）",
  /const stretch = \{ refX: 0, refY: 0, x2: width \}/.test(SYS) &&
  /Object\.assign\(attrs\.cableLine, stretch\)/.test(SYS) &&
  /Object\.assign\(attrs\.cableHit, stretch\)/.test(SYS));
ok("★ cableDefinitionWorldLine 优先读本体 cableLine.x2（画线出来的线长不是常量 420，否则求交永远错）",
  /Number\(a\.cableLine\.x2\)/.test(JS_CODE["13.systemdef.js"]));
ok("★ 松开后直线**不消失**：预览线被换成真正的电缆定义线图元，并随即退出划线模式",
  /window\.createCableDefinitionByLine\(sess\.x1, sess\.y1, sess\.x2, sess\.y2\);\s*\n\s*window\.cancelCrossingLine\(/
    .test(JS_CODE["13.systemdef.js"]));
ok("★ 电缆定义线预览锁水平（y2 不跟鼠标动 → 所见即所得，免得斜着拖出一条水平线）",
  /sess\.y2 = isCable \? sess\.y1 : window\.snapToGridStep\(p\.y\)/.test(JS_CODE["13.systemdef.js"]));
ok("划线（黄虚线）与电缆定义线（蓝实线）预览样式区分开",
  /stroke: isCable \? "#2563EB" : "#FACC15"/.test(JS_CODE["13.systemdef.js"]) &&
  /strokeDasharray: isCable \? null : "6,4"/.test(JS_CODE["13.systemdef.js"]));
ok("电缆定义线落图后立刻求交 + 延后一帧补算（注释图元刚进图，导线绕行要等一帧才撤）",
  /window\.updateCableIntersections\(node\);\s*\n\s*setTimeout\(function \(\) \{/.test(JS_CODE["13.systemdef.js"]));
ok("C# 侧有 CreateCableDefinitionLineCommand（ViewModel 命令 + 构造绑定）",
  /public DelegateCommand CreateCableDefinitionLineCommand \{ get; \}/.test(VM) &&
  /CreateCableDefinitionLineCommand = new DelegateCommand/.test(VM));
ok("Ribbon「电缆」组里有「电缆定义线」按钮并绑定该命令",
  /Command="\{Binding CreateCableDefinitionLineCommand\}"/.test(VIEW) &&
  /Text="电缆定义线"/.test(VIEW));

// —— 探针纪律：探针必须断言到"真的断了 / 真的保住线"，而不是只看返回了个数组
ok("★ 探针断言\"划线端子真的把导线断开\"（broken / 段数 / 端口极性）",
  /⑤-6a ★ 每个交点都被标记为「已打断导线」/.test(PROBE) &&
  /⑤-6c ★ 6 段导线\*\*全部\*\*接在端子端口上/.test(PROBE) &&
  /⑤-6d ★ 端口极性正确/.test(PROBE));
ok("★ 探针断言\"电缆定义线由划线生成、且直线不消失\"（⑦ 段）",
  /⑦-3 ★ 松开后直线\*\*不消失\*\*/.test(PROBE) &&
  /⑦-4 ★ 蓝线世界几何 = \*\*拖出来的那一段\*\*/.test(PROBE));

ok("交互式划线模式：startTerminalCrossingLine / cancelTerminalCrossingLine 成对存在",
  /window\.startTerminalCrossingLine\s*=\s*function/.test(SYS) &&
  /window\.cancelTerminalCrossingLine\s*=\s*function/.test(SYS));
ok("划线手感与既有绘图工具一致：捕获阶段接管 mousedown + 锁定橡皮筋",
  /container\.addEventListener\("mousedown",[\s\S]{0,600}?\}, true\)/.test(SYS) &&
  /selection\.disableRubberband\(\)/.test(SYS) && /selection\.enableRubberband\(\)/.test(SYS));
ok("预览线是临时边（isTerminalCrossingPreview），松手即删",
  /isTerminalCrossingPreview: true/.test(SYS) && /graph\.removeCell\(sess\.cell\)/.test(SYS));
ok("划线不足一个网格步长按误点处理（不生成端子），步长读 window.getGridStep()",
  /dx < window\.getGridStep\(\) && dy < window\.getGridStep\(\)/.test(SYS));
ok("★ 新代码里没有硬编码的 10 倍数吸附（网格真源只能是 getGridStep）",
  !/Math\.round\([^)]*\/\s*10\)\s*\*\s*10/.test(SYS));

ok("事件钩子：node:added / node:moved / node:change:size 都能重算电缆定义线",
  /graph\.on\("node:added"/.test(SYS) && /graph\.on\("node:moved"/.test(SYS) &&
  /graph\.on\("node:change:size"/.test(SYS));
ok("★ 拖拽**过程中**就实时打标（node:change:position；少这条只有松手才更新，且程序化改坐标收不到）",
  /graph\.on\("node:change:position"/.test(SYS) &&
  /node:change:position[\s\S]{0,260}?window\.updateCableIntersections\(node\)/.test(SYS));
ok("节点新增后延后一帧再求交（node:added 早于视图/metadata 落定）",
  /setTimeout\(\(\) => \{[\s\S]{0,160}?window\.updateCableIntersections\(node\);/.test(SYS));
ok("导线网络一变（加线/删线/连接/拖拐点）就防抖重算",
  /"edge:change:vertices"/.test(SYS) && /window\.scheduleCableDefinitionRefresh\(\)\)\)/.test(SYS));
ok("防抖入口先判\"图上有没有电缆定义线\"（大图上不白跑全图遍历）",
  /if \(!window\.hasCableDefinitionLines\(\)\) return;/.test(SYS));

// ═════════════════════════════════════════════════════════════════
// D. 双击编辑分流 + 放置链路
// ═════════════════════════════════════════════════════════════════
ok("5.interactions.js 把双击转发给 window.handleEplanSymbolDblClick",
  /window\.handleEplanSymbolDblClick\(node, e\)/.test(INTER));
ok("★ 该转发分支必须排在\"任意图元 label 单行编辑\"兜底分支**之前**",
  INTER.indexOf("handleEplanSymbolDblClick") < INTER.indexOf("分支 3：绘制的几何图形"));
ok("三个图元的双击语义各自成立：电缆定义线改铭牌 / 电位点改电位名 / DCP 改 -U1:1",
  /CABLE_TAG_FIELDS/.test(SYS) && /修改电位名称/.test(SYS) && /设备连接点代号/.test(SYS));
ok("DCP 双击后把 \"-A2:X1\" 拆成设备标识符 + 连接点代号",
  /d\.bmk = bmk/.test(SYS) && /d\.pin = pin/.test(SYS));
ok("★ 电缆定义线双击 = 发 openCableDefProperties 让宿主弹属性对话框（不再 prompt 逐字段改）",
  /type: "openCableDefProperties"/.test(SYS));

// —— 本轮反馈 1/2：电缆定义线收窄 + 属性对话框回写同步 ——
ok("★ 电缆定义线节点框收窄到 240×46（选中框不再围出一大片空白）",
  /nodeWidth: 240,/.test(DEFS) && /nodeHeight: 46,/.test(DEFS) && /textZoneWidth: 100,/.test(DEFS));
ok("C# 目录同步收窄（Width = 240, Height = 46，两处）",
  (CATALOG.match(/Id = "Cable_Definition_Line"[^\n]*Width = 240, Height = 46/g) || []).length === 2);
ok("★ 属性对话框回写后 syncCableDefNameplate 同步铭牌四段文字并重算求交",
  /window\.syncCableDefNameplate = function/.test(SYS) &&
  /syncCableDefNameplate\(cell, attrs\)/.test(INTER));
ok("属性对话框消息链路：前端 openCableDefProperties ↔ C# case + ignoreSuppress",
  /case "openCableDefProperties":/.test(VM) && /ignoreSuppress: true/.test(VM) &&
  /HandleComponentPlacedAsync\(JsonElement root, bool ignoreSuppress = false\)/.test(VM));

// —— 本轮反馈 3/4/5：标签双击改文本 / 悬浮提示 / 空白点击清理 ——
ok("★★ 双击导线标签 = 修改标签文本（editEdgeLabelAtPoint），绝不插 T 节点",
  /window\.editEdgeLabelAtPoint = function/.test(INTER) &&
  /window\.editEdgeLabelAtPoint\(edge, labelEl\)/.test(INTER));
ok("★ 标签兜底通道里不再有 breakWireWithTNode（T 节点只允许来自导线本体的 edge:dblclick）",
  (() => {
    const i = INTER.indexOf("function bindEdgeLabelDblClickFallthrough");
    const seg = INTER.slice(i, INTER.indexOf("})();", i));
    return !seg.includes("breakWireWithTNode");
  })());
ok("编辑标签走统一回写 updateEdgeWireNumber（保留拖动过的标签位置）",
  /window\.updateEdgeWireNumber\(edge\.id, val\)/.test(INTER));
ok("★ 点空白 mousedown 即清走线手柄 + 选区框（修\"移动导线后标识不消失/选不中元件\"）",
  /graph\.on\("blank:mousedown"[\s\S]{0,400}detachAllWireRoutingTools\(\)[\s\S]{0,400}sel\.clean\(\)/.test(INTER));
ok("★ 元件悬浮提示：node:mouseenter 显示符号名称（清单名 > 位号 > symbolType）",
  /initSymbolHoverTip/.test(INTER) && /graph\.on\("node:mouseenter"/.test(INTER) &&
  /SYMBOL_LIBRARY_STATE[\s\S]{0,120}symbolMeta/.test(INTER));
ok("★ 悬浮事件解构必须用 cell（X6 getEventArgs 返回 {e,view,cell}，无 node 字段）",
  /graph\.on\("node:mouseenter",\s*\(\{\s*e\s*,\s*cell\s*\}\)/.test(INTER) &&
  !/graph\.on\("node:mouseenter",\s*\(\{\s*e\s*,\s*node\s*\}\)/.test(INTER));
ok("★ 悬浮取符号名逻辑已暴露 window.getSymbolHoverName（探针可直测）",
  /window\.getSymbolHoverName\s*=\s*displayNameOf/.test(INTER) &&
  /if \(!node \|\| typeof node\.getData !== "function"\) return ""/.test(INTER));
ok("三个图元三图通用（__COMMON_SYMBOL_TYPES，含 Potential_Connection_Point）",
  /Cable_Definition_Line: 1, Potential_Definition_Point: 1, (Potential_Connection_Point: 1, )?Device_Connection_Point: 1,/.test(INTER));
ok("这三个图元放下后同样弹属性对话框（2026-10-17 用户要求：可放置图元一律弹窗）",
  !/st === "Cable_Definition_Line" \|\| st === "Potential_Definition_Point"/.test(INTER) &&
  /const skipDialog = !placed \|\| st === "Cable_Marker"/.test(INTER));
ok("位号前缀已登记（-W / -U / -POT）",
  /Cable_Definition_Line: "-W"/.test(INTER) && /Device_Connection_Point: "-U"/.test(INTER) &&
  /Potential_Definition_Point: "-POT"/.test(INTER));
ok("★ 这三个图元禁止放置时自动连线（否则放个电缆定义线会凭空拉出导线）",
  /\^\(Cable_Definition_Line\|Potential_Definition_Point\|Potential_Connection_Point\|Device_Connection_Point\)\$/.test(PLACE));

// ═════════════════════════════════════════════════════════════════
// E. C# 目录 + Ribbon
// ═════════════════════════════════════════════════════════════════
ok("C# 通用符号白名单与前端一致（_commonTypes 加三个 Id，含 Potential_Connection_Point）",
  /"Cable_Definition_Line", "Potential_Definition_Point", "Potential_Connection_Point", "Device_Connection_Point",/.test(CATALOG));
ok("电气图目录登记了三个 Id（Id 必须与前端 SYMBOL_DEFS 一一对应）",
  count(CATALOG, 'Id = "Cable_Definition_Line"') >= 1 &&
  count(CATALOG, 'Id = "Potential_Definition_Point"') >= 1 &&
  count(CATALOG, 'Id = "Device_Connection_Point"') >= 1);
ok("系统图目录也登记了三个 Id（电缆定义线要横跨系统图的动力回路）",
  count(CATALOG, 'Id = "Cable_Definition_Line"') >= 2 &&
  count(CATALOG, 'Id = "Potential_Definition_Point"') >= 2 &&
  count(CATALOG, 'Id = "Device_Connection_Point"') >= 2);
ok("ViewModel 有 CreateTerminalsByLineCommand 命令",
  /public DelegateCommand CreateTerminalsByLineCommand \{ get; \}/.test(VM) &&
  /CreateTerminalsByLineCommand = new DelegateCommand/.test(VM));
ok("命令下发 window.startTerminalCrossingLine()",
  /window\.startTerminalCrossingLine\(\);/.test(VM));
ok("Ribbon 端子组里有「划线端子」按钮并绑定该命令",
  /Command="\{Binding CreateTerminalsByLineCommand\}"/.test(VIEW) && /Text="划线端子"/.test(VIEW));

// ═════════════════════════════════════════════════════════════════
// F. ★★ 注释图元"不参与导线 manhattan 避障"（本轮修复的核心机制）
//
//   现象：把电缆定义线放到三根导线上，导线被整条推开绕行 220px，交点全丢。
//   真因：x6.min.js 的障碍图 `Ig.build()` 把**图中全部节点**当障碍物
//         （只跳过 excludeShapes / excludeTerminals / excludeNodes / 源目标祖先）。
//
//    踩过的坑（这条必须被钉住）：一开始把 `excludeNodes: 排除表` 写进每条边的 args，
//     想靠"数组按引用共享"生效 —— **完全无效**。
//     X6 建 cell 时把 metadata 深拷贝进 store，args 已是副本；实测
//     `edge.getRouter().args.excludeNodes === window.EPLAN_MANHATTAN_EXCLUDE_NODES`
//     恒为 false、数组长度永远停在建边那一刻（0），导线照样绕行。
//     真正可靠的注入点只有一个：`EdgeView.findRoutePoints()` 里的
//        const r = hp.get(n.name); i = to(r, this, t, n.args || {}, this);
//     —— args 是**调用时**才传进去的，所以把注册表里那个函数包一层、调用时现算
//        `Object.assign({}, args, { excludeNodes: 当前排除表 })`，就绕开了深拷贝。
// ═════════════════════════════════════════════════════════════════
ok("1.graph.js 暴露了唯一出口 window.manhattanWireArgs / window.manhattanWireRouter",
  /window\.manhattanWireArgs = function/.test(GRAPHJS) &&
  /window\.manhattanWireRouter = function/.test(GRAPHJS));
ok("★ 全仓只有 1 处 `step: 10, padding: 15` 字面量（8 处手抄已收敛，防止再散开）",
  JS_FILES.every((f) => count(JS_CODE[f], "step: 10, padding: 15") === (f === "1.graph.js" ? 1 : 0)),
  JS_FILES.map((f) => f + ":" + count(JS_CODE[f], "step: 10, padding: 15"))
    .filter((s) => !s.endsWith(":0")).join(","));
ok("★ 不再有任何边手写 `{ name: \"manhattan\", args: { step: … } }`",
  JS_FILES.every((f) => !/\{\s*name:\s*"manhattan",\s*args:\s*\{\s*step:/.test(JS_CODE[f])));
ok("EPLAN_ANNOTATION_TYPES 声明了三个注释图元",
  /Cable_Definition_Line: 1/.test(GRAPHJS) && /Potential_Definition_Point: 1/.test(GRAPHJS) &&
  /Device_Connection_Point: 1/.test(GRAPHJS));
ok("排除表 window.EPLAN_MANHATTAN_EXCLUDE_NODES 已声明",
  /window\.EPLAN_MANHATTAN_EXCLUDE_NODES = \[\];/.test(GRAPHJS));

// —— 静态：必须在 manhattan 注册表函数上做注入，且带幂等标记 + 安装成功留痕
ok("★ 通过包装 manhattan 注册表函数注入 excludeNodes（唯一能绕开 X6 深拷贝的方式）",
  /X6\.routerRegistry/.test(GRAPHJS) &&
  /registry\.get\("manhattan"\)/.test(GRAPHJS) &&
  /X6\.Graph\.registerRouter\("manhattan", wrapped, true\)/.test(GRAPHJS));
ok("★ 注入发生在调用时：`Object.assign({}, args || {}, { excludeNodes: exclude, … })`",
  /Object\.assign\(\{\},\s*args\s*\|\|\s*\{\},\s*\{[\s\S]{0,300}?excludeNodes:\s*exclude/.test(GRAPHJS));
ok("★ 回落路由器也一并注入（manhattan 失败时由 __eplanSafeRouter 接管避障，不再静默回落 orth）",
  /fallbackRouter:\s*window\.__eplanSafeRouter/.test(GRAPHJS));
ok("包装是幂等的（重复安装不会套娃）",
  /__eplanObstacleWrapper/.test(GRAPHJS));
ok("★ 安装结果留有回执 window.__EPLAN_OBSTACLE_ROUTER_INSTALLED（X6 升级后不会静默退化）",
  /window\.__EPLAN_OBSTACLE_ROUTER_INSTALLED = true;/.test(GRAPHJS) &&
  /installEplanObstacleExclusionRouter\(\);/.test(GRAPHJS));
ok("★ 没有再把 excludeNodes 写进边的 args（那会被深拷贝拷断，是已被证伪的写法）",
  !/excludeNodes: window\.EPLAN_MANHATTAN_EXCLUDE_NODES[,\s}]/.test(GRAPHJS));

// —— 真值测试：抽出包装器，验证它"调用时现算"且注入的正是当前排除表
{
  const exclude = [{ id: "cable" }];
  const seen = [];
  const stub = {
    EPLAN_MANHATTAN_EXCLUDE_NODES: exclude,
    __EPLAN_OBSTACLE_ROUTER_INSTALLED: false,
    // 生产实现里包装器**调用时现算**排除表 → 桩必须提供这个入口，
    // 否则 wrapped() 抛异常会被同一个 catch 吞掉，把 installed 误判成 false。
    __eplanRoutingExcludeNodes: () => exclude,
    // ★ 2026-10-17：生产包装器现在会先走"自研路由直接接管"分支（__eplanSafeRouter）。
    //   本用例验证的是"排除表注入 + base 调用"，桩里没有 __eplanSafeRouter，
    //   因此显式关掉接管分支，保持用例语义不变。
    __EPLAN_ROUTER_PRIMARY: false,
  };
  const baseFn = function (points, args, view) { seen.push({ args: args, view: view }); return points; };
  stub.X6 = {
    routerRegistry: { get: (n) => (n === "manhattan" ? baseFn : null) },
    Graph: { registerRouter: (name, fn, ow) => { stub._installed = { name, fn, ow }; } },
  };
  const fnInstall = extractFunction(GRAPHJS, "window.installEplanObstacleExclusionRouter = function");
  let installed = false, callOk = false;
  if (fnInstall) {
    try {
      const built = (new Function("window", "X6", "return (" + fnInstall.toString() + ");"))(stub, stub.X6);
      installed = built();
      // 安装后 registry 已被替换 → 直接从留痕里取包装器来跑一次
      const wrapped = stub._installed && stub._installed.fn;
      if (typeof wrapped === "function") {
        // 用注册表里"当时捕获的 base"——包装器闭包里的 base 就是 baseFn
        wrapped([{ x: 1 }, { x: 2 }], { step: 10, padding: 15 }, { fake: "view" });
        callOk = seen.length === 1 &&
          seen[0].args.excludeNodes === exclude &&
          seen[0].args.step === 10 &&
          seen[0].view && seen[0].view.fake === "view";
      }
    } catch (err) { installed = false; }
  }
  ok("★ 安装函数真的会把 manhattan 换成包装版（overwrite=true）",
    installed === true && !!stub._installed && stub._installed.name === "manhattan" &&
    stub._installed.ow === true);
  ok("★ 包装版在**调用时**注入当前排除表（不是建边时那份被深拷贝的副本）",
    callOk, callOk ? "args.excludeNodes 与排除表同一引用" : "包装器未按预期注入");
}

// —— 真值测试：refreshEplanObstacleExclusions 只收「路由透明图元」
//    （重构后判据统一收敛到 __isRoutingTransparentNode：注释图元 + 纯连接几何）
{
  const arr = [];
  const stub = {
    EPLAN_MANHATTAN_EXCLUDE_NODES: arr,
    EPLAN_ANNOTATION_TYPES: { Cable_Definition_Line: 1, Potential_Definition_Point: 1, Device_Connection_Point: 1 },
    WIRE_GEOMETRY_TYPES: { Corner: 1, TNode: 1, TNode_Directional: 1, Wire_Jumper: 1, Cable_Marker: 1 },
    graph: {
      getNodes: () => [
        { id: "cable", data: { symbolType: "Cable_Definition_Line" } },
        { id: "motor", data: { symbolType: "Motor3Phase" } },
        { id: "dcp", data: { symbolType: "Device_Connection_Point" } },
        { id: "corner", data: { symbolType: "Corner" } },
      ],
    },
  };
  // 与生产实现同一套判据给桩（生产里是 window.__isRoutingTransparentNode 单一真源）
  stub.__isRoutingTransparentNode = (n) => {
    const st = ((n.getData ? n.getData() : n.data) || {}).symbolType;
    return !!(stub.EPLAN_ANNOTATION_TYPES[st] || stub.WIRE_GEOMETRY_TYPES[st]);
  };
  const fnRef = extractFunction(GRAPHJS, "window.refreshEplanObstacleExclusions = function");
  let res = null;
  if (fnRef) {
    try {
      const built = (new Function("window", "return (" + fnRef.toString() + ");"))(stub);
      arr.push({ id: "stale" });            // 预置脏数据，验证会被清掉
      res = built();
    } catch (err) { res = null; }
  }
  ok("★ refreshEplanObstacleExclusions() 只挑出路由透明图元（注释图元 + 纯连接几何），且清掉过期项",
    !!res && res.map((n) => n.id).join(",") === "cable,dcp,corner",
    res ? res.map((n) => n.id).join(",") : "helper 抽取失败");
  ok("★ 是**原地重建**（返回值就是全局那个数组本体）", !!res && res === arr);
  ok("refreshEplanObstacleExclusions 用 `arr.length = 0` 而不是重新赋值数组",
    /arr\.length = 0;/.test(GRAPHJS));
}

ok("node:added / node:removed 都会把注释图元同步进排除表",
  /\["node:added", "node:removed"\]\.forEach/.test(SYS) &&
  /window\.refreshEplanObstacleExclusions\(\)/.test(SYS));
ok("★ fromJSON（加载图纸 / 恢复会话缓存 / 撤销重做）后也补一次排除表",
  /refreshEplanObstacleExclusions/.test(
    GRAPHJS.slice(GRAPHJS.indexOf("graph.fromJSON = function"),
      GRAPHJS.indexOf("graph.fromJSON = function") + 1400)));

// ═════════════════════════════════════════════════════════════════
// G. ★★ 探针不许"绕过生产路由"—— 这是本轮真 bug 得以漏网的根源
//
//   eplan-probe.html 原先用 `router:{name:"normal"}` 造导线。normal 路由直线到底、
//   根本不查障碍图，于是"注释图元把导线整条推开"这个头号缺陷在探针里**完全隐形**：
//   排除机制坏掉时探针仍然全绿。探针必须走生产同款 manhattan，
//   否则它测的不是产品的走线行为。
// ═════════════════════════════════════════════════════════════════
{
  const PROBE_RAW = PROBE;
  const probeCode = stripLineComments(PROBE);
  ok("★ eplan-probe.html 造导线用的是生产同款 window.manhattanWireRouter()",
    /router:\s*window\.manhattanWireRouter\(\)/.test(probeCode));
  ok("★ 探针里没有任何 `router:{name:\"normal\"}` 的近路（会让避障缺陷隐形）",
    !/router:\s*\{\s*name:\s*["']normal["']\s*\}/.test(probeCode),
    "命中：" + (probeCode.match(/router:\s*\{\s*name:\s*["']normal["']\s*\}/g) || []).length + " 处");
}

// ═════════════════════════════════════════════════════════════════
// H. 线号标签：字号 3.5 / 移除外边框 / 可删除（本轮需求）
// ═════════════════════════════════════════════════════════════════
{
  const JUN = JS_CODE["6.junctions.js"];
  const RGT = JS_CODE["12.rightmenu.js"];
  // 线号标签：去掉 body 边框（stroke: "none" + strokeWidth: 0），字号 3.5
  ok("线号标签字号 = 3.5（不再是 8）",
    /fontSize:\s*3\.5/.test(JUN) && !/fontSize:\s*8\b/.test(JUN));
  ok("线号标签 body 已移除边框（stroke: \"none\" + strokeWidth: 0）",
    /stroke:\s*"none"[\s\S]{0,80}strokeWidth:\s*0/.test(JUN) ||
    (/body:\s*\{/.test(JUN) && /stroke:\s*"none"/.test(JUN)));
  ok("线号标签可删除：window.removeWireLabel 清 wireNumber + 置空标签",
    /window\.removeWireLabel\s*=\s*function/.test(JUN) &&
    /delete data\.wireNumber/.test(JUN) && /edge\.setLabels\(\[\]\)/.test(JUN));
  ok("导线右键菜单提供「删除线号标签」入口",
    /删除线号标签/.test(RGT) && /window\.removeWireLabel\(edge\)/.test(RGT));
}

console.log(out.join("\n"));
console.log("──────────────────────────────────────────────────────");
console.log("pass=" + pass + " fail=" + fail);
process.exit(fail === 0 ? 0 : 1);
