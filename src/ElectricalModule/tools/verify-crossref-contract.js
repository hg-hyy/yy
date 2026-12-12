#!/usr/bin/env node
// ============================================================
// 关联参考（Cross-Reference）引擎契约 + 纯算法真值
//
//   用户需求（Round 3）：**中断点、继电器必须要有关联参考**。
//
//   本套件四段：
//     1. 静态契约 —— 16.crossref.js 挂载 / index.html 引入 / 符号库有 xref 文本位 /
//                    C# 侧「更新报表」链路调用了 RefreshCrossReferencesAsync
//     2. 列号真源 —— 引擎的 pathNumber 与 5.interactions.js 的 getEplanPathNumber 同源
//     3. 纯算法真值 —— 中断点跨页参考 / 继电器线圈↔触点参考 的期望值逐条核对
//     4. 边界 —— 单表示设备不产生参考；参考文字格式 "/页.列"
//
//   用法：node verify-crossref-contract.js
// ============================================================

import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import vm from "node:vm";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = resolve(__dirname, "../..");            // src/
const JS = resolve(SRC, "TestStudio/wwwroot/Electrical/js");
const INDEX = resolve(SRC, "TestStudio/wwwroot/Electrical/index.html");
const MOD = resolve(__dirname, "..");
const VM = resolve(MOD, "ViewModels/ElectricalDesignViewModel.cs");
// ★ 2026-11-13 接缝收敛第二期：写回算法已上移到 Services（纯字符串变换，可单测）
const CROSSREF_CS = resolve(MOD, "Services/ElectricalCrossRefService.cs");

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const info = (t) => out.push("      " + t);
const section = (t) => out.push("", "── " + t + " ──────────────────────────────");
const read = (p) => readFileSync(p, "utf8");
const readJs = (n) => read(resolve(JS, n));

// ─────────────────────────────────────────────────────────────
// 1. 静态契约
// ─────────────────────────────────────────────────────────────
section("1. 静态契约（引擎挂载 / 符号位 / C# 链路）");

const crossSrc = readJs("16.crossref.js");
ok("16.crossref.js 存在且非空", crossSrc.length > 2000, crossSrc.length + " B");
ok("暴露 window.EPLAN_XREF.buildIndex（纯算法）", /window\.EPLAN_XREF\s*=\s*\{[\s\S]*?buildIndex\s*:/.test(crossSrc));
ok("暴露 window.computeProjectCrossRefs（宿主入口）", /window\.computeProjectCrossRefs\s*=/.test(crossSrc));
ok("暴露 window.applyCrossRefIndex（写活画布）", /window\.applyCrossRefIndex\s*=/.test(crossSrc));
ok("暴露 window.applyProjectCrossRefs（算+写）", /window\.applyProjectCrossRefs\s*=/.test(crossSrc));
ok("暴露 window.collectCurrentPageIndex（宿主逐页收集）", /window\.collectCurrentPageIndex\s*=/.test(crossSrc));
ok("中断点参考写 attrs.ref", /interruption:\s*"ref"/.test(crossSrc));
ok("设备参考写 attrs.xref", /device:\s*"xref"/.test(crossSrc));

const idxHtml = read(INDEX);
ok("index.html 引入了 js/16.crossref.js", /<script\s+src="js\/16\.crossref\.js"><\/script>/.test(idxHtml));
ok("16.crossref.js 排在 15.table.js 之后（可用 SYMBOL_DEFS / 电位表）",
  idxHtml.indexOf("js/15.table.js") < idxHtml.indexOf("js/16.crossref.js"));

// 符号库：继电器 / 接触器 / 时间继电器 / 热继电器 都新增了 xref 文本位
const symSrc = readJs("2.symboldef.js");
const XREF_SYMBOLS = [
  "KA_Relay_Coil", "KA_Contact_NO", "KA_Contact_NC",
  "KM_Contactor_Coil", "KM_Contactor_Main", "KM_Contact_NO", "KM_Contact_NC",
  "KT_Coil_OnDelay", "KT_Coil_OffDelay", "KT_NO_OnDelay", "KT_NO_OffDelay",
  "KT_NC_OnDelay", "KT_NC_OffDelay",
  "FR_ThermalRelay", "FR_Contact_NO", "FR_Contact_NC",
];
const missingXref = XREF_SYMBOLS.filter((name) => {
  // ★ 注意：KM_Contact_NO / KM_Contact_NC 在文件里定义了两次，后者覆盖前者。
  //   这里必须取**最后一次**定义（生效的那份），否则会误报。
  const at = symSrc.lastIndexOf(`SYMBOL_DEFS.${name} = {`);
  if (at < 0) return true;
  const body = symSrc.slice(at, at + 3000);
  // 该符号体内必须同时有 markup 的 xref text 与 attrs 的 xref 定义
  return !/\{ tagName: "text", selector: "xref" \}/.test(body) || !/\bxref:\s*\{/.test(body);
});
ok(`★ ${XREF_SYMBOLS.length} 个继电器/接触器/热继电器符号都新增了 xref 文本位`,
  missingXref.length === 0, missingXref.join(",") || "全部就位");

// C# 侧链路
const vmCs = read(VM).replace(/\r\n/g, "\n");
ok("C# 有 RefreshCrossReferencesAsync", /private\s+async\s+Task<int>\s+RefreshCrossReferencesAsync\s*\(/.test(vmCs));
const crossRefCs = readFileSync(CROSSREF_CS, "utf8").replace(/\r\n/g, "\n");
ok("关联参考写回器在 Services（可单测的纯变换）",
  /public\s+static\s+string\s+ApplyRefsToPageJson\s*\(/.test(crossRefCs),
  "ElectricalCrossRefService.cs");
ok("VM 不再自带写回实现，改调服务",
  /ElectricalCrossRefService\.ApplyRefsToPageJson\(/.test(vmCs) &&
  !/private\s+static\s+string\s+ApplyCrossRefsToPageJson/.test(vmCs));
ok("★「更新报表」链路调用了 RefreshCrossReferencesAsync",
  /ExecuteUpdateReportAsync[\s\S]{0,900}?RefreshCrossReferencesAsync\(\)/.test(vmCs));
ok("C# 调用前端 window.computeProjectCrossRefs",
  /window\.computeProjectCrossRefs\(/.test(vmCs));
ok("C# 调用前端 window.applyCrossRefIndex（当前画布立即生效）",
  /window\.applyCrossRefIndex\(/.test(vmCs));
ok("回写时 interruption → ref / device → xref（规则在服务里）",
  /interruption"[\s\S]{0,120}?"ref"[\s\S]{0,80}?"xref"/.test(crossRefCs));

// ─────────────────────────────────────────────────────────────
// 2. 列号真源
// ─────────────────────────────────────────────────────────────
section("2. 列号真源（与 5.interactions.js 同源）");

const interSrc = readJs("5.interactions.js");
const refImpl = /window\.getEplanPathNumber\s*=\s*function\s*\(xCoord\)\s*\{([\s\S]*?)\n\};/.exec(interSrc);
ok("5.interactions.js 有 getEplanPathNumber", !!refImpl);
const START_X = 35, TOTAL_W = 995, COL_W = 99.5;
const canonPathNumber = (x) => {
  if (x < START_X) return 0;
  if (x > START_X + TOTAL_W) return 9;
  return Math.max(0, Math.min(9, Math.floor((x - START_X) / COL_W)));
};
ok("引擎 pathNumber 兜底实现与真源一致（startX=35 / colW=99.5 / 0~9）",
  /startX\s*=\s*35/.test(crossSrc) && /colW\s*=\s*99\.5/.test(crossSrc) && /Math\.min\(9/.test(crossSrc));

// ─────────────────────────────────────────────────────────────
// 3. 纯算法真值
// ─────────────────────────────────────────────────────────────
section("3. 纯算法真值（中断点 / 继电器）");

// 在沙箱里跑 16.crossref.js（提供 getEplanPathNumber 真源）
function loadEngine() {
  const win = {};
  const sandbox = {
    window: win,
    console,
    JSON,
    Math,
    Object,
    Array,
    String,
    Number,
    Boolean,
    Error,
  };
  win.window = win;
  win.getEplanPathNumber = canonPathNumber;
  win.EPLAN_XREF_DEVICE_TYPES = undefined;
  vm.createContext(sandbox);
  vm.runInContext(crossSrc + "\n;globalThis.__XREF__ = window.EPLAN_XREF;", sandbox, { filename: "16.crossref.js" });
  return { XREF: sandbox.__XREF__, win };
}

let XREF = null;
try { XREF = loadEngine().XREF; } catch (e) { ok("16.crossref.js 可在沙箱中求值", false, e.message); }
ok("16.crossref.js 可在沙箱中求值", !!XREF && typeof XREF.buildIndex === "function");
if (!XREF) { report(); }

// 造一页的最小 cell
const node = (id, symbolType, x, extra) => Object.assign({
  id, shape: "electrical-symbol", position: { x, y: 100 },
  data: Object.assign({ symbolType }, (extra && extra.data) || {}),
  attrs: Object.assign({}, (extra && extra.attrs) || {}),
}, extra && extra.top ? { x, y: 100 } : {});

const pages = [
  {
    id: "p1", pageIndex: 1, cells: [
      // 中断点 L1 @ x=100 → 列 0
      node("i1", "InterruptionPoint", 100, { attrs: { label: { text: "L1" } } }),
      // 中断点 PE @ x=100 → 列 0（只此一处，不该产生参考）
      node("i2", "InterruptionPoint", 100, { attrs: { label: { text: "PE" } } }),
      // KA1 线圈 @ x=400 → 列 3
      node("k1", "KA_Relay_Coil", 400, { data: { label: "KA1" } }),
      // QF9 断路器（不在设备表里 → 不参与设备参考）
      node("q9", "Breaker_1P", 100, { data: { label: "QF9" } }),
    ],
  },
  {
    id: "p2", pageIndex: 5, cells: [
      // 中断点 L1 @ x=200 → 列 1
      node("i3", "InterruptionPoint", 200, { attrs: { label: { text: "L1" } } }),
      // 中断点 N @ x=200 → 列 1（只此一处）
      node("i4", "InterruptionPoint", 200, { attrs: { label: { text: "N" } } }),
      // KM1 线圈（只有线圈、无触点 → 不产生参考）
      node("m1", "KM_Contactor_Coil", 200, { data: { label: "KM1" } }),
    ],
  },
  {
    id: "p3", pageIndex: 7, cells: [
      // KA1 常开触点 @ x=700 → 列 6
      node("k2", "KA_Contact_NO", 700, { data: { label: "KA1" } }),
      // KA1 常闭触点 @ x=700 → 列 6（与上一处同页同列 → 去重）
      node("k3", "KA_Contact_NC", 700, { data: { label: "KA1" } }),
      // KM1 主触点 @ x=100 → 列 0
      node("m2", "KM_Contactor_Main", 100, { data: { label: "KM1" } }),
    ],
  },
];

const index = XREF.buildIndex(pages);

// 3a. 中断点 L1：p1 列0 ↔ p2 列1
ok("中断点 L1 @ p1 → /5.1", index.p1 && index.p1.i1 && index.p1.i1.kind === "interruption" && index.p1.i1.ref === "/5.1",
  index.p1 && index.p1.i1 && index.p1.i1.ref);
ok("中断点 L1 @ p2 → /1.0", index.p2 && index.p2.i3 && index.p2.i3.ref === "/1.0",
  index.p2 && index.p2.i3 && index.p2.i3.ref);

// 3b. 只出现一次的中断点（PE / N）不产生参考
ok("单点中断点 PE 不产生参考", !(index.p1 && index.p1.i2));
ok("单点中断点 N 不产生参考", !(index.p2 && index.p2.i4));

// 3c. 继电器 KA1：p1 线圈（列3）、p3 两处触点（同页同列6）
//     每个表示列出**其它所有表示**：线圈 → /7.6；触点 → 线圈 /1.3 + 兄弟触点 /7.6（去重）
ok("★ KA1 线圈 @ p1 → /7.6（指向触点页）",
  index.p1 && index.p1.k1 && index.p1.k1.kind === "device" && index.p1.k1.ref === "/7.6",
  index.p1 && index.p1.k1 && index.p1.k1.ref);
ok("★ KA1 触点 @ p3 → /1.3 /7.6（线圈页 + 同页兄弟触点，去重后按 页.列 升序）",
  index.p3 && index.p3.k2 && index.p3.k2.ref === "/1.3 /7.6" && index.p3.k3 && index.p3.k3.ref === "/1.3 /7.6",
  [index.p3 && index.p3.k2 && index.p3.k2.ref, index.p3 && index.p3.k3 && index.p3.k3.ref].join(" / "));

// 3d. 接触器 KM1：线圈 p2 列1 ↔ 主触点 p3 列0
ok("★ KM1 线圈 @ p2 → /7.0", index.p2 && index.p2.m1 && index.p2.m1.ref === "/7.0",
  index.p2 && index.p2.m1 && index.p2.m1.ref);
ok("★ KM1 主触点 @ p3 → /5.1", index.p3 && index.p3.m2 && index.p3.m2.ref === "/5.1",
  index.p3 && index.p3.m2 && index.p3.m2.ref);

// 3e. 不在设备表里的元件不参与
ok("断路器 QF9 不参与设备关联参考", !(index.p1 && index.p1.q9));

// 3f. 参考文字格式
const allRefs = [];
Object.keys(index).forEach((pid) => Object.values(index[pid]).forEach((v) => allRefs.push(v.ref)));
ok("所有参考文字都是 \"/页.列\" 形式（可多条空格分隔）",
  allRefs.length > 0 && allRefs.every((r) => r.split(/\s+/).every((t) => /^\/\d+\.[0-9]$/.test(t))),
  allRefs.slice(0, 3).join(" | "));

// 3g. 多页多列排序 + 去重
const pagesMulti = [
  { id: "a", pageIndex: 9, cells: [node("x1", "KA_Relay_Coil", 400, { data: { label: "KA7" } })] },
  { id: "b", pageIndex: 3, cells: [
    node("y1", "KA_Contact_NO", 700, { data: { label: "KA7" } }),
    node("y2", "KA_Contact_NO", 100, { data: { label: "KA7" } }),
  ] },
  { id: "c", pageIndex: 2, cells: [node("z1", "KA_Contact_NC", 200, { data: { label: "KA7" } })] },
];
const idx2 = XREF.buildIndex(pagesMulti);
ok("多页多列：按 页号 → 列号 升序、去重",
  idx2.a && idx2.a.x1 && idx2.a.x1.ref === "/2.1 /3.0 /3.6",
  idx2.a && idx2.a.x1 && idx2.a.x1.ref);

// ─────────────────────────────────────────────────────────────
// 4. 宿主入口 computeProjectCrossRefs
// ─────────────────────────────────────────────────────────────
section("4. 宿主入口 computeProjectCrossRefs");

const { XREF: X2, win: win2 } = loadEngine();
win2.computeProjectCrossRefs = undefined;
// 重新求值以获得 computeProjectCrossRefs（它挂在 window 上）
const win3 = { getEplanPathNumber: canonPathNumber };
const sb3 = { window: win3, console, JSON, Math, Object, Array, String, Number, Boolean, Error };
win3.window = win3;
vm.createContext(sb3);
vm.runInContext(crossSrc, sb3, { filename: "16.crossref.js" });
let parsed = null;
try {
  const raw = win3.computeProjectCrossRefs(JSON.stringify(pages));
  parsed = JSON.parse(raw);
} catch (e) { /* 下面断言会报 */ }
ok("computeProjectCrossRefs 返回 { ok:true, pages, count }",
  !!parsed && parsed.ok === true && typeof parsed.pages === "object" && typeof parsed.count === "number",
  parsed ? "count=" + parsed.count : "(无返回)");
ok("count = 参与参考的图元数（i1/i3/k1/k2/k3/m1/m2 = 7）",
  !!parsed && parsed.count === 7, parsed && String(parsed.count));

// ─────────────────────────────────────────────────────────────
// 5. ★ Round 10（R10-1）：关联参考点击跳转 + 右边缘翻转
// ─────────────────────────────────────────────────────────────
section("5. ★ R10-1 参考点击跳转 / 右边缘翻转");

ok("★ R10-1：暴露 window.EPLAN_XREF_TOKENS（token 形如 /9.0 /-9.0）",
  /window\.EPLAN_XREF_TOKENS\s*=\s*\/\(\\d\{1,2\}\)/.test(crossSrc));
ok("★ R10-1：暴露 window.__parseCrossReferenceTokens（整条参考 → token 数组）",
  /window\.__parseCrossReferenceTokens\s*=\s*function/.test(crossSrc));
ok("★ R10-1：暴露 window.__crossReferenceTokenAt（按字宽区间判点中哪个 token）",
  /window\.__crossReferenceTokenAt\s*=\s*function/.test(crossSrc));
ok("★ R10-1：暴露 window.__installCrossRefClickToJump（cell:click → 宿主消息）",
  /window\.__installCrossRefClickToJump\s*=\s*function/.test(crossSrc));
ok("★ R10-1：跳转消息 type = navigateToCrossReference，带 pageIndex/column/token/label",
  /type\s*:\s*"navigateToCrossReference"[\s\S]{0,320}?pageIndex\s*:\s*tok\.pageIndex/.test(crossSrc)
  && /column\s*:\s*tok\.column/.test(crossSrc) && /token\s*:\s*tok\.token/.test(crossSrc));
ok("★ R10-1：无宿主（探针）时退化成 statusNotice，且不抛错",
  /window\.__lastCrossRefJump\s*=\s*payload/.test(crossSrc)
  && /statusNotice/.test(crossSrc) && /catch\s*\(\s*err\s*\)/.test(crossSrc));
ok("★ R10-1：安装用 typeof 兜住沙箱（Node 里没有 X6 graph，不能 ReferenceError）",
  /typeof graph === "undefined" \|\| !graph/.test(crossSrc));
ok("★ R10-1：安装是幂等的（__xrefClickInstalled 守卫 + loadDiagram 后重装）",
  /window\.__xrefClickInstalled\s*=\s*true/.test(crossSrc)
  && /__xrefInstallerHooked/.test(crossSrc));
ok("★ R10-1：定义 REF_MAX_EDGE = 1024（内框右边界 1030 留 6px 安全距）",
  /REF_MAX_EDGE\s*=\s*1024/.test(crossSrc));
ok("★ R10-1：writeRef 内部走 writeRefAligned（对齐逻辑不再被绕过）",
  /function writeRef\([\s\S]{0,400}?writeRefAligned/.test(crossSrc));
ok("★ R10-1：右侧写不下时翻到符号左侧（textAnchor=end + x=-12）",
  /est > rightRoom/.test(crossSrc)
  && /at\.textAnchor\s*=\s*"end"\s*;/.test(crossSrc)
  && /at\.x\s*=\s*-12/.test(crossSrc));

// 5a. 纯算法真值：token 解析（沙箱里跑，不需要 DOM）
{
  const win5 = {};
  const sb5 = {
    window: win5, console, JSON, Math, Object, Array, String, Number, Boolean, Error,
    getComputedStyle: () => ({ fontSize: "3.5" }),
  };
  win5.window = win5;
  win5.getEplanPathNumber = canonPathNumber;
  vm.createContext(sb5);
  try { vm.runInContext(crossSrc + "\n;globalThis.__w5 = window;", sb5, { filename: "16.crossref.js" }); }
  catch (e) { ok("★ R10-1：16.crossref.js 可再次在沙箱求值（装监听不能炸）", false, e.message); }
  const w5 = sb5.__w5;
  const toks = w5 && w5.__parseCrossReferenceTokens
    ? w5.__parseCrossReferenceTokens("/9.0 /9.2 /9.4 /10.0 /11.1 /13.1")
    : [];
  ok("★ R10-1：__parseCrossReferenceTokens(\"/9.0 /9.2 /9.4 /10.0 /11.1 /13.1\") → 6 个 token",
    toks.length === 6, "实测 " + toks.length + " 个");
  ok("★ R10-1：token 解析出正确的 pageIndex / column（首尾两条逐字段核对）",
    toks.length === 6 && toks[0].pageIndex === 9 && toks[0].column === 0 && toks[0].token === "/9.0"
    && toks[3].pageIndex === 10 && toks[3].column === 0 && toks[5].pageIndex === 13 && toks[5].column === 1,
    JSON.stringify(toks.slice(0, 2)) + " … " + JSON.stringify(toks.slice(-1)));
  ok("★ R10-1：单 token / 空串 / 无 token 都不抛错",
    !!w5 && w5.__parseCrossReferenceTokens("/5.1").length === 1
    && w5.__parseCrossReferenceTokens("").length === 0
    && w5.__parseCrossReferenceTokens("无参考").length === 0
    && w5.__parseCrossReferenceTokens(null).length === 0);
  // 按字宽区间判"点中哪个 token"：3.5px 字号 × 0.55em = 1.925px/字符；
  // "/9.0" 4 字符 = 7.7px，空格 1.925px → 第 2 个 token 的区间是 9.625..17.325
  // ★ tryAt：真值测试里任何一次抛错都要变成"这一条 FAIL"，
  //   不能把整个套件炸掉（否则一条回归会把后面几十条断言一起带走，看不出根因）。
  const tryAt = (text, x) => {
    try { const r = at(fakeEl(text), x); return r ? r.token : "(null)"; }
    catch (e) { return "抛错: " + e.message; }
  };
  const at = w5 && w5.__crossReferenceTokenAt;
  const fakeEl = (text) => ({ textContent: text });
  ok("★ R10-1：__crossReferenceTokenAt 按字宽区间定位（点前段 → /9.0，点后段 → /9.4）",
    !!at && tryAt("/9.0 /9.2 /9.4", 3) === "/9.0"
    && tryAt("/9.0 /9.2 /9.4", 10) === "/9.2"
    && tryAt("/9.0 /9.2 /9.4", 26) === "/9.4",
    at ? [tryAt("/9.0 /9.2 /9.4", 3), tryAt("/9.0 /9.2 /9.4", 10), tryAt("/9.0 /9.2 /9.4", 26)].join(" / ") : "(无函数)");
  ok("★ R10-1：只有 1 个 token 时不做区间计算，直接返回它",
    !!at && tryAt("/5.1", 99) === "/5.1");
  ok("★ R10-1：指针落在最后一个 token 之后仍返回有效 token（末轮 tokens[i+1] 不能读炸）",
    !!at && tryAt("/9.0 /9.2 /9.4", 9999) === "/9.4",
    at ? tryAt("/9.0 /9.2 /9.4", 9999) : "(无函数)");
  ok("★ R10-1：__crossReferenceTokenAt 源码里没有裸 tokens[i + 1]（末轮越界）",
    !/tokens\[i \+ 1\]\.token/.test(crossSrc) || /i \+ 1 >= tokens\.length/.test(crossSrc));
}

// ─────────────────────────────────────────────────────────────
// 6. ★ 需求5：宿主侧跳转落地（navigateToCrossReference → 切页 + 定位高亮）
// ─────────────────────────────────────────────────────────────
section("6. ★ 需求5 关联参考跳转宿主链路（切页 + 定位 + 高亮）");

const hostVm = read(VM);
const inter5 = readJs("5.interactions.js");
ok("★ 宿主 VM 消费 navigateToCrossReference 消息（case 分支在 WebMessage switch 内）",
  /case "navigateToCrossReference":/.test(hostVm));
ok("★ 宿主跳转防重入：身处 WebView2 回调只同步取数，BeginInvoke 切 UI 队列再执行",
  /navigateToCrossReference[\s\S]{0,1400}?JumpToCrossReferenceAsync\(jumpPageIndex/.test(hostVm)
  && /JumpToCrossReferenceAsync\(jumpPageIndex, jumpColumn, jumpToken, jumpLabel\)/.test(hostVm)
  && /DispatcherPriority\.Background/.test(hostVm));
ok("★ 宿主 JumpToCrossReferenceAsync：按 pageIndex 找页 → 挂回 OpenTabs → SwitchToTabSafelyAsync",
  /private async Task JumpToCrossReferenceAsync\(int pageIndex/.test(hostVm)
  && /proj\.Pages\.FirstOrDefault\(p => p\.PageIndex == pageIndex\)/.test(hostVm)
  && /RegisterTabToActiveProject\(page\)/.test(hostVm)
  && /await SwitchToTabSafelyAsync\(page\)/.test(hostVm));
ok("★ 宿主切页后调 window.focusCellByLabel 定位，且有界重试（loadDiagram 异步首帧）",
  /window\.focusCellByLabel\(\{JsonSerializer\.Serialize\(key\)\}\)/.test(hostVm)
  && /for \(var attempt = 0; attempt < 3; attempt\+\+\)/.test(hostVm));
ok("★ 前端暴露 window.focusCellByLabel（按位号选中 + 居中 + 金色闪烁）",
  /window\.focusCellByLabel = function/.test(inter5)
  && /cell-jump-flash/.test(inter5)
  && /graph\.centerCell/.test(inter5));
ok("★ canvas.css 定义 .cell-jump-flash 高亮样式（与红色审计高亮区分）",
  /\.cell-jump-flash\s+(rect|circle|path)/.test(read(resolve(SRC, "TestStudio/wwwroot/Electrical/css/canvas.css"))));
ok("★ 前端暴露 window.updateCellStructure（高层/位置/文档类型合并写回，禁整体 setData）",
  /window\.updateCellStructure = function/.test(inter5)
  && /mergeCellData\(cell, \{ higherLevel: h, location: l, docType: t \}\)/.test(inter5));
ok("★ 前端暴露 window.updateCellFunctionText（功能文本合并写回）",
  /window\.updateCellFunctionText = function/.test(inter5));

// ─────────────────────────────────────────────────────────────
function report() {
  console.log(out.join("\n"));
  console.log("");
  console.log(fail === 0 ? `全部通过 ✔  (${pass} 项)` : `${fail} 项失败 ✘  (pass=${pass})`);
  process.exit(fail === 0 ? 0 : 1);
}
report();
