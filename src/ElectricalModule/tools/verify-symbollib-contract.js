#!/usr/bin/env node
// ====
// 符号库「JSON 驱动」全链路 —— 静态契约验证
//
//   背景（用户提问）：
//     initSymbolLibraryDialog、PANEL_DEVICE_MAP 用的是硬编码，
//     后期如何通过导入 JSON 添加元件并自动更新元件库？
//
//   浏览器探针（symbollib-probe.html）验证运行时行为；这里补"源码级契约"，
//   把"谁是真源、谁只能兜底、宿主必须下发什么"钉死，避免以后有人
//   图省事又往 JS 里塞一份硬编码映射表：
//     · 清单的唯一入口 / 唯一查表函数必须存在且只有一处定义
//     · 前端消费端（symbolKindOf / 2D 映射 / 页签 / 分类排序）必须优先读清单
//     · 内置硬编码表只允许出现在"兜底"位置
//     · 宿主必须把 kind 与 applySymbolManifest 下发交给前端
//     · C# 侧 ResolveKindOfType 必须先看清单声明，再回落到 Id 前缀规则
//
//   用法：node verify-symbollib-contract.js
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
const count = (hay, needle) => hay.split(needle).length - 1;

// ───────────────────────────────────────── 1. 共享状态（唯一真源的载体）
const g1 = readJs("1.graph.js");
ok("1.graph.js 建立 SYMBOL_LIBRARY_STATE 共享状态", /window\.SYMBOL_LIBRARY_STATE\s*=\s*\{/.test(g1));
for (const key of ["kindTabs", "categoryOrder", "kindOverrides", "symbolMeta", "panelDeviceMap", "cablePresets"]) {
  ok("共享状态含字段 " + key, new RegExp("\\b" + key + "\\s*:").test(g1));
}
ok("1.graph.js 定义 applySymbolManifest（唯一的清单入口）",
  count(g1, "window.applySymbolManifest = function") === 1);
ok("1.graph.js 定义 getPanelDeviceMapping（唯一的 2D 映射查表口）",
  count(g1, "window.getPanelDeviceMapping = function") === 1);

// applySymbolManifest 必须整份替换（不是增量合并），避免旧清单残留脏数据
ok("applySymbolManifest 整份替换 kindOverrides", /st\.kindOverrides\s*=\s*kinds\s*;/.test(g1));
ok("applySymbolManifest 整份替换 panelDeviceMap", /st\.panelDeviceMap\s*=\s*pdm\s*;/.test(g1));
ok("applySymbolManifest 会热重绘已打开的符号库对话框",
  /__refreshSymbolLibraryDialog\(\)/.test(g1));

// ───────────────────────────── 2. 消费端必须"清单优先、内置兜底"
const g5 = readJs("5.interactions.js");
ok("__symbolKindOf 先查清单 kindOverrides",
  /window\.__symbolKindOf\s*=\s*function[\s\S]{0,400}?st\.kindOverrides/.test(g5));
ok("__symbolKindOf 保留了 Id 前缀兜底规则",
  /window\.__symbolKindOf\s*=\s*function[\s\S]{0,900}?indexOf\("Sys_"\)/.test(g5));
ok("__symbolKindOf 对非法 kind 归一为 schematic（与 C# NormalizeKind 一致）",
  /declared === "graphic" \|\| declared === "system"/.test(g5));
ok("2D 布局生成走 getPanelDeviceMapping 而非直接读硬编码表",
  /getPanelDeviceMapping\(symbolType\)/.test(g5));
ok("内置 PANEL_DEVICE_MAP 已暴露到 window 以便兜底",
  /window\.PANEL_DEVICE_MAP\s*=\s*PANEL_DEVICE_MAP\s*;/.test(g5));

const g11 = readJs("11.shortcuts.js");
ok("symbolEntries 读取清单符号元数据（manifestMeta）",
  /function manifestMeta\(/.test(g11) && /manifestMeta\(t\)/.test(g11));
ok("页签优先取清单 kindTabs", /st\.kindTabs\.length\) return st\.kindTabs;/.test(g11));
ok("分类排序优先取清单 categoryOrder", /st\.categoryOrder\.length\) return st\.categoryOrder;/.test(g11));
ok("render() 不再直接引用硬编码 KIND_TABS",
  !/KIND_TABS\.forEach/.test(g11) && !/\(KIND_TABS\.filter/.test(g11));
ok("render() 不再直接引用硬编码 CATEGORY_ORDER",
  !/CATEGORY_ORDER\.filter/.test(g11) && !/CATEGORY_ORDER\.indexOf/.test(g11));
ok("内置 KIND_TABS / CATEGORY_ORDER 仍保留为兜底默认值",
  /const KIND_TABS\s*=\s*\[/.test(g11) && /const CATEGORY_ORDER\s*=\s*\[/.test(g11));
ok("符号库对话框注册了热重绘钩子 __refreshSymbolLibraryDialog",
  /window\.__refreshSymbolLibraryDialog\s*=\s*function/.test(g11));
ok("syncCatalogSymbols 也同步 kind（不只是名称/分类）",
  /CATALOG_OVERRIDES\[id\]\s*=\s*\{\s*name:[^}]*kind:/.test(g11));

// ───────────────────────────────── 3. 宿主侧（C#）必须下发 / 落盘这两样
const catalog = readAny("ElectricalModule/Services/ElectricalCatalog.cs");
ok("C# 定义符号库清单文件 library.manifest.json",
  /Components", "library\.manifest\.json"/.test(catalog));
ok("C# 首次运行会生成默认清单（EnsureManifestSeeded）",
  /public static void EnsureManifestSeeded\(\)/.test(catalog));
ok("C# 提供清单合并导入（MergeManifest）", /public static int MergeManifest\(string json\)/.test(catalog));
ok("C# ResolveKindOfType 先看清单声明再回落到 Id 前缀",
  /DeclaredKindOf\(t\)[\s\S]{0,200}?StartsWith\("Sys_"/.test(catalog));
ok("C# IsAllowedOnSheet 与前端强限定判定同源（都走 ResolveKindOfType）",
  /ResolveKindOfType\(typeId\) == NormalizeKind\(sheetKind\)/.test(catalog));
ok("C# GetCatalogByKind 并入自定义元件（导入的元件要出现在工具箱）",
  /foreach \(var t in Load\(\)\)[\s\S]{0,220}?ResolveKindOfType\(t\.Id\) != k/.test(catalog));
ok("C# 元件 JSON 解析支持数组批量",
  /text\.StartsWith\('\['\)/.test(catalog));
ok("C# 2D 默认映射表也在清单里（不再只在前端 JS）",
  /private static Dictionary<string, SymbolPanelMapping> DefaultPanelDeviceMap\(\)/.test(catalog));
ok("C# 清单提供电缆预置访问口（GetManifestCablePresets）",
  /GetManifestCablePresets/.test(catalog));

const vm = readAny("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
ok("ViewModel 导入元件时把 kind / panel* 并入清单（UpsertManifestForTemplate）",
  /private static void UpsertManifestForTemplate\(ComponentTemplate template\)/.test(vm) &&
  /UpsertManifestForTemplate\(t\)/.test(vm));
ok("ViewModel 电缆预置以清单为真源（代码清单仅兜底）",
  /BuildCommonCablePresets\(\)/.test(vm) && /ElectricalCatalog\.GetManifestCablePresets\(\)/.test(vm));
ok("ViewModel 下发清单到前端 applySymbolManifest",
  /window\.applySymbolManifest\(/.test(vm));
ok("ViewModel 在页面导航完成后下发清单",
  /await SendSymbolManifestToWebViewAsync\(\);/.test(vm));
ok("ViewModel 的目录同步带上了 kind",
  /kind\s*=\s*kind|new \{ id = t\.Id, name = t\.Name, category = t\.Category, kind \}/.test(vm));
ok("ViewModel 提供「导入符号库清单」命令",
  /ImportSymbolManifestCommand/.test(vm) && /ExecuteImportSymbolManifestAsync/.test(vm));

const view = readAny("ElectricalModule/Views/ElectricalDesignView.xaml");
ok("Ribbon 上有「导入符号库清单」按钮",
  /ImportSymbolManifestCommand/.test(view));

// ───────────────────────────── 4. 导入用的 JSON 契约字段必须被认
const model = readAny("Core/Models/ElectricalModel.cs");
ok("ComponentTemplate 带 Kind 字段（元件可声明所属符号库）",
  /public string Kind \{ get; set; \}/.test(model));
ok("ComponentTemplate 带 PanelDevice / PanelRail / PanelIsDevice / PanelStrip",
  /public string PanelDevice \{ get; set; \}/.test(model) &&
  /public int PanelRail \{ get; set; \}/.test(model) &&
  /public bool PanelIsDevice \{ get; set; \}/.test(model) &&
  /public bool PanelStrip \{ get; set; \}/.test(model));
ok("导入 DTO 支持 id / kind / svgMarkup / panelDevice 等字段",
  /record ImportedComponentDto\([\s\S]*?string\? Id = null[\s\S]*?string\? Kind = null[\s\S]*?string\? PanelDevice = null/.test(model));
ok("SymbolLibraryManifest 模型存在",
  /public class SymbolLibraryManifest/.test(model));

// ───────────────────────────── 5. 示例清单文件（可直接导入的模板）
const sampleRel = "ElectricalModule/tools/samples/symbol-library.sample.json";
ok("提供可导入的示例清单文件", existsSync(R(sampleRel)), sampleRel);
if (existsSync(R(sampleRel))) {
  let sample = null;
  try { sample = JSON.parse(readAny(sampleRel)); } catch (e) { /* 下面统一报 */ }
  ok("示例清单是合法 JSON", !!sample);
  if (sample) {
    ok("示例清单含 kindTabs / categoryOrder / symbols / panelDeviceMap / cablePresets",
      Array.isArray(sample.kindTabs) && Array.isArray(sample.categoryOrder) &&
      Array.isArray(sample.symbols) && !!sample.panelDeviceMap && Array.isArray(sample.cablePresets));
    ok("示例清单的 kind 取值合法（schematic/graphic/system）",
      sample.symbols.every((s) => !s.kind || ["schematic", "graphic", "system"].includes(s.kind)));
  }
}

const compSampleRel = "ElectricalModule/tools/samples/component-batch.sample.json";
ok("提供可批量导入的元件示例文件", existsSync(R(compSampleRel)), compSampleRel);
if (existsSync(R(compSampleRel))) {
  let arr = null;
  try { arr = JSON.parse(readAny(compSampleRel)); } catch (e) { /* 下面统一报 */ }
  ok("批量元件示例是数组且每条都有 name/ports",
    Array.isArray(arr) && arr.length > 0 &&
    arr.every((c) => c && c.name && Array.isArray(c.ports) && c.ports.length > 0));
}

console.log(out.join("\n"));
console.log("──────────────────────────────────────────────────────");
console.log("pass=" + pass + " fail=" + fail);
process.exit(fail === 0 ? 0 : 1);
