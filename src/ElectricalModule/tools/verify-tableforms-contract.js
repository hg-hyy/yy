#!/usr/bin/env node
// ============================================================
// 工程项目「表格符号」/ EPLAN 表单 (*.f26) —— 静态契约 + 真实求值验证
//
//   背景（用户需求）：
//     在左侧项目树右键 → 新建页 → 取消「表格名称」下拉里，能直接选用 9 张
//     工程表单（封面 / 材料规格 / 图纸目录 / 结构标识符总览 / 部件汇总表 /
//     电缆总览 / 电缆图表 / 端子排总览 / 端子图表），选中后新页自动落图。
//
//   本套件把"谁是真源、谁只能消费"钉死，防止以后有人又抄一份硬编码清单：
//     · 唯一真源 = 1.graph.js 的 window.ELECTRICAL_TABLE_FORMS
//     · 符号定义 = 15.table.js 的 SYMBOL_DEFS.Table_*（SymbolType 必须同名）
//     · C# 目录表 = ElectricalCatalog.TableForms（三处逐字段一致）
//     · 图框白名单 / 符号库排除表一律由注册表合并，禁止逐条手抄
//
//   ★ 第 2 段不是正则，而是把 15.table.js 放进沙箱**真跑一遍**：
//     逐张断言 A3 尺寸、markup 选择器唯一、跨列表头内部不出现竖线、
//     insertTableForm 真的能建出节点 —— 正则看不出这些。
//
//   用法：node verify-tableforms-contract.js
// ============================================================

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import vm from "node:vm";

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
const count = (hay, needle) => hay.split(needle).length - 1;

// 用户点名的 9 张表单（顺序即下拉顺序）
const EXPECTED = [
  ["Table_Cover", "F26_001", "F26_001.f26", "封面"],
  ["Table_MaterialSpec", "F26_006", "F26_006.f26", "材料规格"],
  ["Table_DrawingDirectory", "F06_001", "F06_001.f26", "图纸目录"],
  ["Table_StructureOverview", "F24_001", "F24_001.f26", "结构标识符总览"],
  ["Table_PartSummary", "F02_001", "F02_001.f26", "部件汇总表"],
  ["Table_CableOverview", "F10_003", "F10_003.f26", "电缆总览"],
  ["Table_CableDiagram", "F09_002", "F09_002.f26", "电缆图表"],
  ["Table_TerminalStripOverview", "F14_001", "F14_001.f26", "端子排总览"],
  ["Table_TerminalDiagram", "F13_001", "F13_001.f26", "端子图表"]
];

// ───────────────────────────────────── 1. 注册表（唯一真源）在 1.graph.js
const g1 = readJs("1.graph.js");
const regSrc = /window\.ELECTRICAL_TABLE_FORMS\s*=\s*(\[[\s\S]*?\n\]);/.exec(g1);
ok("1.graph.js 定义工程表单注册表 window.ELECTRICAL_TABLE_FORMS", !!regSrc);

let REG = [];
if (regSrc) {
  try { REG = vm.runInNewContext("(" + regSrc[1] + ")"); } catch (e) { REG = []; }
}
ok("注册表解析出 9 张表单", REG.length === 9, "n=" + REG.length);
ok("注册表逐字段与需求一致（SymbolType / 编号 / 文件 / 中文名）",
  REG.length === 9 && EXPECTED.every((e, i) =>
    REG[i].symbolType === e[0] && REG[i].id === e[1] && REG[i].file === e[2] && REG[i].name === e[3]));

ok("注册表暴露 __TABLE_FORM_SYMBOL_TYPES 与 __isTableFormSymbolType",
  /window\.__TABLE_FORM_SYMBOL_TYPES\s*=/.test(g1) &&
  /window\.__isTableFormSymbolType\s*=\s*function/.test(g1));
ok("注册表挂载注释写明「三处真源」约束（防手抄）",
  /ELECTRICAL_TABLE_FORMS/.test(g1) && /ElectricalCatalog\.TableForms/.test(g1));

// ───────────────────── 2. 15.table.js 沙箱真跑：逐张符号定义体检
const sandbox = {
  console: { log() { }, warn() { }, error() { }, info() { } },
};
sandbox.window = sandbox;
sandbox.SYMBOL_DEFS = {};
sandbox.ELECTRICAL_TABLE_FORMS = REG;
sandbox.__isTableFormSymbolType = (t) => EXPECTED.some((e) => e[0] === String(t || ""));

// graph / 缩放桩：供 insertTableForm 走通真实建节点路径
const addedNodes = [];
let zoomFitCalls = 0;
sandbox.graph = {
  getNodes() { return []; },
  removeCells() { },
  addNode(cfg) {
    addedNodes.push(cfg);
    return { id: "node-" + addedNodes.length, toBack() { }, prop() { } };
  },
};
sandbox.zoomToFitAndSync = function () { zoomFitCalls++; };

let evalErr = "";
try {
  vm.runInNewContext(readJs("15.table.js"), sandbox, { filename: "15.table.js" });
} catch (e) {
  evalErr = e && e.message ? e.message : String(e);
}
ok("15.table.js 能在沙箱中完整求值（无 ReferenceError / SyntaxError）", evalErr === "", evalErr);

const SD = sandbox.SYMBOL_DEFS || {};

for (const [type, id, file, name] of EXPECTED) {
  const def = SD[type];
  if (!def) { ok(`SYMBOL_DEFS.${type} 已定义`, false); continue; }

  const sel = (def.markup || []).map((m) => m && m.selector);
  const dup = sel.filter((s, i) => sel.indexOf(s) !== i);
  const badShape = (def.markup || []).filter((m) => !m || !m.tagName || !m.selector);

  const attrs = typeof def.attrs === "function" ? def.attrs(def.color) : def.attrs;
  const missAttr = sel.filter((s) => !attrs || !(s in attrs));

  ok(`SYMBOL_DEFS.${type}：A3 横向 1050×740 / 无端口`,
    def.width === 1050 && def.height === 740 && Array.isArray(def.ports) && def.ports.length === 0,
    `${def.width}×${def.height} ports=${(def.ports || []).length}`);
  ok(`SYMBOL_DEFS.${type}：markup 选择器唯一且形状合法`,
    sel.length > 0 && dup.length === 0 && badShape.length === 0,
    `selectors=${sel.length} dup=${dup.length} bad=${badShape.length}`);
  ok(`SYMBOL_DEFS.${type}：attrs() 覆盖全部 markup 选择器`,
    missAttr.length === 0, "missing=" + missAttr.slice(0, 4).join(","));
  ok(`SYMBOL_DEFS.${type}：attrs() 可重复调用（每次现算，不共享同一份对象）`,
    typeof def.attrs === "function" && def.attrs(def.color) !== def.attrs(def.color));
  ok(`SYMBOL_DEFS.${type}：defaultAttributes 登记 表单名称/编号/文件`,
    !!def.defaultAttributes &&
    def.defaultAttributes["表单文件"] === file &&
    def.defaultAttributes["表单编号"] === id &&
    def.defaultAttributes["表单名称"] === name);
}

// 每张表单都要有"图纸底"：外内框 + 表单编号 + 通栏分隔线
for (const [type] of EXPECTED) {
  const def = SD[type];
  if (!def) continue;
  const sel = new Set((def.markup || []).map((m) => m && m.selector));
  ok(`SYMBOL_DEFS.${type}：含外框/内框/表单编号`,
    ["outTop", "outBottom", "outLeft", "outRight",
      "inTop", "inBottom", "inLeft", "inRight", "formCode"].every((s) => sel.has(s)));
}

// ★ 跨列表头：端子排总览第 0 行「端子」跨 5 列，该行内不得出现被合并列的分隔竖线
{
  const def = SD.Table_TerminalStripOverview;
  const at = def && typeof def.attrs === "function" ? def.attrs(def.color) : {};
  const hv0 = Object.keys(at).filter((k) => /^tso_hv0_\d+$/.test(k));
  const hv1 = Object.keys(at).filter((k) => /^tso_hv1_\d+$/.test(k));
  const leafV = Object.keys(at).filter((k) => /^tso_v\d+$/.test(k));
  ok("端子排总览：跨列表头内部不画竖线（第 0 行 3 条 / 第 1 行 7 条）",
    hv0.length === 3 && hv1.length === 7, `hv0=${hv0.length} hv1=${hv1.length}`);
  ok("端子排总览：表体叶子列竖线 7 条（8 列 → 7 个分隔）", leafV.length === 7, "leafV=" + leafV.length);
}

// ★ 落图入口：insertTableForm 必须真的建出 isFrame 节点，并能按别名解析
ok("15.table.js 暴露 getTableFormInfo / insertTableForm",
  typeof sandbox.getTableFormInfo === "function" && typeof sandbox.insertTableForm === "function");

if (typeof sandbox.insertTableForm === "function") {
  const byType = sandbox.insertTableForm("Table_CableOverview");
  const byId = sandbox.insertTableForm("F14_001");
  const byFile = sandbox.insertTableForm("f26_001.f26");     // 大小写不敏感
  const byName = sandbox.insertTableForm("端子图表");
  const byBad = sandbox.insertTableForm("F99_999");
  ok("insertTableForm 支持 SymbolType / 编号 / 文件名 / 中文名 四种查法",
    !!byType && !!byId && !!byFile && !!byName && byBad === null,
    `type=${byType} id=${byId} file=${byFile} name=${byName} bad=${byBad}`);
  ok("insertTableForm 建出的节点是 electrical-symbol + isFrame + 正确尺寸",
    addedNodes.length >= 4 && addedNodes.every((n) =>
      n.shape === "electrical-symbol" && n.data && n.data.isFrame === true &&
      n.width === 1050 && n.height === 740 &&
      Array.isArray(n.markup) && n.markup.length > 0 && Array.isArray(n.ports)));
  ok("insertTableForm 落图后请求了「适应窗口」回执",
    zoomFitCalls >= 4, "zoomToFit 调用=" + zoomFitCalls);
}

// ───────────────── 3. 消费端（图框白名单 / 符号库排除表）必须由注册表合并
const g5 = readJs("5.interactions.js");
ok("5.interactions.js 的 __FRAME_SYMBOL_TYPES 由注册表合并（不是逐条手抄）",
  /__FRAME_SYMBOL_TYPES\s*=\s*\{[\s\S]{0,400}?\}[\s\S]{0,400}?ELECTRICAL_TABLE_FORMS[\s\S]{0,200}?forEach/.test(g5));
ok("表格表单因此自动成为三图通用符号（__COMMON_SYMBOL_TYPES 继承帧类型）",
  /__COMMON_SYMBOL_TYPES\s*=\s*Object\.assign\(\{[\s\S]*?\},\s*window\.__FRAME_SYMBOL_TYPES\)/.test(g5));

const g11 = readJs("11.shortcuts.js");
ok("11.shortcuts.js 的符号库 SKIP 表由注册表合并（表格表单不进左侧符号库）",
  /const SKIP = \{[^}]*\}[\s\S]{0,300}?ELECTRICAL_TABLE_FORMS[\s\S]{0,200}?SKIP\[f\.symbolType\]\s*=\s*1/.test(g11));

// ─────────────────────────────────────────────── 4. C# 目录表（第三处真源）
const catalog = readAny("ElectricalModule/Services/ElectricalCatalog.cs");
ok("C# 定义 TableFormInfo 与 TableForms 总表",
  /public sealed class TableFormInfo/.test(catalog) && /public static readonly IReadOnlyList<TableFormInfo> TableForms/.test(catalog));

for (const [type, id, file, name] of EXPECTED) {
  ok(`C# TableForms 登记 ${id} / ${name}`,
    new RegExp(`SymbolType = "${type}"[\\s\\S]{0,120}?Id = "${id}"[\\s\\S]{0,120}?Name = "${name}"[\\s\\S]{0,80}?FileName = "${file}"`).test(catalog));
}
ok("C# 9 张表单全部并入通用符号白名单 _commonTypes",
  EXPECTED.every(([type]) => new RegExp(`"${type}"`).test(catalog)));
ok("C# 提供反查口 FindTableForm（编号/文件名/中文名/SymbolType）",
  /public static TableFormInfo\? FindTableForm\(string\? key\)/.test(catalog));
ok("下拉显示格式为「中文名 (F26_001.f26)」",
  /public override string ToString\(\) => \$"\{Name\} \(\{FileName\}\)";/.test(catalog));

// ───────────────────────────────── 5. 宿主侧：新建页对话框 + 落图 + 持久化
//   ★ MVVM 化后交互逻辑在 PagePropertiesDialogViewModel（View 零逻辑）
const dlg = readAny("ElectricalModule/ViewModels/PagePropertiesDialogViewModel.cs");
ok("「表格名称」下拉由 ElectricalCatalog.TableForms 填充",
  /ElectricalCatalog\.TableForms[\s\S]{0,600}?Name = "表格名称"/.test(dlg));
ok("旧的 F27_001_A.f27 占位清单已删除（不再硬编码假表单）",
  !/F27_001_A\.f27/.test(dlg));
ok("VM 通过 DialogParameters 回传 SelectedTableForm / SelectedTableFormFile 供调用方落图",
  /\{ "SelectedTableForm", _selectedTableForm \}/.test(dlg) &&
  /\{ "SelectedTableFormFile", _selectedTableFormFile \}/.test(dlg));
ok("确定命令会固化下拉选择并写回页模型 TableFormName/TableFormFile",
  /CaptureSelectedTableForm\(\)/.test(dlg) &&
  /p\.TableFormName = _selectedTableForm;/.test(dlg) &&
  /p\.TableFormFile = _selectedTableFormFile;/.test(dlg));
ok("浏览命令的过滤器已改为 *.f26",
  /EPLAN 表格 \/ 表单文件 \(\*\.f26\)/.test(dlg));

const model = readAny("Core/Models/ElectricalModel.cs");
ok("DiagramTabItem 增加 TableFormName / TableFormFile（随工程持久化）",
  /public string TableFormName \{ get => _tableFormName; set => SetProperty\(ref _tableFormName, value\); \}/.test(model) &&
  /public string TableFormFile \{ get => _tableFormFile; set => SetProperty\(ref _tableFormFile, value\); \}/.test(model));
ok("页属性聚合引擎输出 TableFormNameDisplay（单值 / <<...>>）",
  /TableFormNameDisplay/.test(model) &&
  /result\.TableFormNameDisplay = distinctTable\.Count == 1 \? distinctTable\[0\] : "<<\.\.\.>>";/.test(model));

const vmSrc = readAny("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
ok("ViewModel 新建页后自动把表单落到画布（window.insertTableForm）",
  /window\.insertTableForm\(/.test(vmSrc) &&
  /ApplyTableFormToActiveTabAsync\(newTab\)/.test(vmSrc));
ok("落图前把对话框选定值带到新页",
  /newTab\.TableFormName = r\.Parameters\.GetValue<string>\("SelectedTableForm"\)/.test(vmSrc) &&
  /newTab\.TableFormFile = r\.Parameters\.GetValue<string>\("SelectedTableFormFile"\)/.test(vmSrc));
ok("非当前页不会被误落图（只在 ReferenceEquals(pages[0], CurrentTab) 时重落）",
  /ReferenceEquals\(pagesUnderNode\[0\], CurrentTab\)/.test(vmSrc));

// ───────────────────────────── 7. R1 报表表单：模板只留空网格，行数 = 报表引擎容量声明
//   ★ 契约目的：报表表单的**数据行只能来自报表引擎**（tools/report-engine.mjs）。
//     一旦有人把样例行重新写回模板，"表里出现工程里没有的东西"就会悄悄回归 —— 这里守住。
const R1_FORMS = [
  ["Table_DrawingDirectory", "dir"],
  ["Table_StructureOverview", "str"],
  ["Table_PartSummary", "bom"],
  ["Table_CableOverview", "cab"],
  ["Table_CableDiagram", "cdg"],
  ["Table_TerminalStripOverview", "tso"],
  ["Table_TerminalDiagram", "tdg"],
];
const SAMPLE_RE = /GTQ-S104-II|JRS1D-25|Variotherm|BBRT-75|IDD2\.5|RJ25-C1-DC24V|6ES7 288-1ST40|DRP-240-24|LCD06D104K7N|CJX2-0901|GQ-CE8900|JPB3_01-X1|BEPA1|ACB-W10/;
for (const [type, pfx] of R1_FORMS) {
  const def = SD[type];
  if (!def) { ok(`SYMBOL_DEFS.${type} 已定义（R1 报表表单）`, false); continue; }
  const at = typeof def.attrs === "function" ? def.attrs(def.color) : {};
  const cells = Object.keys(at).filter((k) => new RegExp("^" + pfx + "_r\\d+_\\d+$").test(k));
  const texts = cells.map((k) => (at[k] && at[k].text) || "");
  ok(`★ R1 SYMBOL_DEFS.${type}：数据行全为空网格（数据只能由报表引擎下发，模板不得内置样例）`,
    cells.length > 0 && texts.every((t) => t === ""),
    `格子 ${cells.length} / 非空 ${texts.filter((t) => t).length}`);
  ok(`★ R1 SYMBOL_DEFS.${type}：模板不含任何历史样例行`,
    !texts.some((t) => SAMPLE_RE.test(t)),
    texts.find((t) => SAMPLE_RE.test(t)) || "无残留");
}

// 行数必须与 report-engine.mjs 的 ROW_CAP 声明一致（纸面容量真源，防两边漂移）
{
  const eng = readAny("ElectricalModule/tools/report-engine.mjs");
  const capSrc = /export const ROW_CAP = \{([\s\S]*?)\};/.exec(eng);
  ok("★ R1 report-engine.mjs 导出 ROW_CAP（每张表单的 A3 纸面行数上限）", !!capSrc);
  const caps = {};
  if (capSrc) {
    for (const m of capSrc[1].matchAll(/(F\d+_\d+):\s*(\d+)/g)) caps[m[1]] = Number(m[2]);
  }
  const byForm = {
    Table_DrawingDirectory: "F06_001", Table_StructureOverview: "F24_001",
    Table_PartSummary: "F02_001", Table_CableOverview: "F10_003",
    Table_CableDiagram: "F09_002", Table_TerminalStripOverview: "F14_001",
    Table_TerminalDiagram: "F13_001",
  };
  const mism = [];
  for (const [type, pfx] of R1_FORMS) {
    const def = SD[type];
    if (!def) continue;
    const at = typeof def.attrs === "function" ? def.attrs(def.color) : {};
    const rows = new Set(Object.keys(at).filter((k) => new RegExp("^" + pfx + "_r(\\d+)_0$").test(k)).map((k) => k.split("_r")[1].split("_")[0]));
    const cap = caps[byForm[type]];
    if (cap !== undefined && rows.size !== cap) mism.push(`${type}: 模板 ${rows.size} 行 vs ROW_CAP ${cap}`);
  }
  ok("★ R1 模板行数 = report-engine.mjs 的 ROW_CAP（超出会被 applyTableRows 静默丢弃）",
    mism.length === 0, mism.join(" | ") || "全部一致");

  // 电缆图表信息条：必须走 $(CABLE_*) 宏（逐页注入），不得硬编码某根电缆
  const cdg = SD.Table_CableDiagram;
  const cdgAt = cdg && typeof cdg.attrs === "function" ? cdg.attrs(cdg.color) : {};
  const infoVals = ["iNameV", "iModelV", "iFuncV", "iCoreV", "iSecV", "iLenV"].map((s) => (cdgAt[s] && cdgAt[s].text) || "");
  ok("★ R1 Table_CableDiagram：信息条 6 个值槽走 $(CABLE_*) 占位符宏（不再硬编码 +ACB-W10）",
    infoVals.every((v) => /^\$\(CABLE_[A-Z]+\)$/.test(v)),
    infoVals.join(" / "));
  ok("★ R1 15.table.js 登记 CABLE_* 宏标签（供宏说明 / 属性面板显示）",
    /CABLE_NAME:\s*"电缆名称"/.test(readJs("15.table.js")) &&
    /CABLE_SECTION:\s*"截面积"/.test(readJs("15.table.js")));
}

// ───────────────────────────────────────────────────────────── 输出
console.log(out.join("\n"));
console.log("──────────────────────────────────────────────────────");
console.log("pass=" + pass + " fail=" + fail);
process.exit(fail === 0 ? 0 : 1);
