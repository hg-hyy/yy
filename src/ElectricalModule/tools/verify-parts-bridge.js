#!/usr/bin/env node
// ====
// 部件分配表（BOM）C#→JS 桥接 —— **运行时**契约验证
//
//   背景：静态正则检查抓不到一类隐蔽缺陷 —— C# 匿名类型序列化出的 JSON 键名
//   与 JS 端读取的字段名大小写不一致。实证案例：宿主 updateCellParts 的载荷
//   投影保留 C# 属性名（PascalCase "PartNumber"），JS 读 p.partNumber（camelCase）
//   → 全部读成 undefined → 被当"空编号占位行"过滤 → cell.data.parts 写成空数组
//   → 用户看到"新增部件后应用无效，再打开丢失"（2026-10-17 实锤）。
//
//   本工具做两件事：
//     ① 静态：断言宿主调用点匿名类型成员全是 camelCase 且与 JS 字段一一对应；
//     ② 运行时：从 5.interactions.js 抽出**真实的** updateCellParts 函数，
//        配桩 graph/mergeCellData 实跑 9 个场景（大小写载荷 / 数组直传 /
//        占位行过滤 / 空数组清空 / 数值兜底 / 图元不存在 / symbolType 保留）。
//
//   用法：node verify-parts-bridge.js
// ====

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ROOT = resolve(__dirname, "../../..");
const R = (p) => resolve(ROOT, p);

let pass = 0, fail = 0;
const ok = (name, cond, extra) => {
  if (cond) { pass++; console.log("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; console.log("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const read = (rel) => {
  if (!existsSync(R(rel))) throw new Error("文件不存在: " + rel);
  return readFileSync(R(rel), "utf8");
};

// ───────────────────── ① 静态：宿主补丁字段名契约 ─────────────────────
// ★ 2026-11-13 命令面收敛（第二期）：属性「应用」由 10 条 window.* 命令串行 await
//   改成 1 条 window.applyCellPatch，部件表因此不再由宿主自己拼 JS 字符串字面量，
//   而是作为 patch 的一个字段交给前端。**规则一条没变，只是判据源跟着搬家**：
//     · 匿名类型成员必须 camelCase（JS 端读 p.partNumber，PascalCase 读成 undefined
//       → 被当空编号占位行过滤 → 写进 cell.data.parts 的是空数组）；
//     · 部件数组必须以**文本**交给 updateCellParts（对象直塞会让前端 JSON.parse 抛错
//       → catch 成空数组 → 同样把已存部件抹掉）。
//   ★ 教训：这个套件当轮没进 verify-all.sh，命令面收敛后它静默变红没人看见 ——
//     已补进总入口，往后改载荷形状必须同步改这里。
const batchVm = read("src/ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
const interactions = read("src/TestStudio/wwwroot/Electrical/js/5.interactions.js");

// 部件表补丁的匿名类型成员（必须 camelCase，与 JS 读取字段一致）
const fields = ["partNumber", "orderNumber", "count", "partVariable", "unitQty", "manufacturer", "supplier"];
const partsIdx = batchVm.indexOf('["parts"] = info.Parts.Select');
const partsScope = partsIdx >= 0 ? batchVm.slice(partsIdx, partsIdx + 900) : "";
ok("宿主部件表载荷匿名类型成员全部为 camelCase（PascalCase 会被 JS 过滤成空数组）",
  fields.every((f) => new RegExp(f + " = p\\.").test(partsScope)),
  partsScope ? undefined : "未找到部件表装配点 BuildDevicePropertiesPatch");
ok("部件数组以 JSON 文本交给 updateCellParts（对象直塞会被前端 JSON.parse 抛错 → parts 清空）",
  /window\.applyCellPatch\(/.test(batchVm) &&
  /JsonSerializer\.Serialize\(patch\)\}\);/.test(batchVm) &&
  interactions.includes('call("updateCellParts", [cellId, JSON.stringify(p.parts)])'));
ok("JS updateCellParts 字段名与宿主载荷一一对应（pick 双形态兼容）",
  fields.every((f) => interactions.includes('"' + f + '"')) &&
  /const pick = \(o, \.\.\.keys\)/.test(interactions));

// ───────────────────── ② 运行时：抽真实函数配桩实跑 ─────────────────────
const fnStart = interactions.indexOf("window.updateCellParts = function");
if (fnStart < 0) { console.error("FAIL  5.interactions.js 找不到 updateCellParts"); process.exit(1); }
const fnEnd = interactions.indexOf("\n};", fnStart) + 3;
const fnText = interactions.slice(fnStart, fnEnd);

// 桩 cell：stable 引用 + X6 语义的 getData/setData
const makeCell = (data) => ({ __d: data, getData() { return this.__d; }, setData(d) { this.__d = d; } });
let current = null;
globalThis.graph = { getCellById: () => current };
// 桩 mergeCellData：与 1.graph.js 真实实现同语义（引用不等即整块 setData）
globalThis.window = {
  mergeCellData: (cell, patch) => {
    const data = cell.getData() || {};
    for (const k of Object.keys(patch)) if (data[k] !== patch[k]) data[k] = patch[k];
    cell.setData(data);
    return data;
  }
};
eval(fnText);
const updateCellParts = globalThis.window.updateCellParts;

const camelRow = { partNumber: "LC1D2510M5N", orderNumber: "LC1D2510", count: 2, partVariable: "1", unitQty: 1, manufacturer: "施耐德", supplier: "施耐德" };
const pascalRow = { PartNumber: "LC1D2510M5N", OrderNumber: "LC1D2510", Count: 2, PartVariable: "1", UnitQty: 1, Manufacturer: "施耐德", Supplier: "施耐德" };

// 场景1：宿主 camelCase 载荷（修复后口径）——落盘且字段值正确
current = makeCell({ symbolType: "Contactor", label: "-KM1" });
const r1 = updateCellParts("c1", JSON.stringify([camelRow]));
ok("运行时·camelCase 载荷正确落盘（count/字段值）",
  r1.ok && r1.count === 1 &&
  current.getData().parts[0].partNumber === "LC1D2510M5N" &&
  current.getData().parts[0].count === 2 &&
  current.getData().parts[0].manufacturer === "施耐德");
ok("运行时·mergeCellData 合并写不抹 symbolType",
  current.getData().symbolType === "Contactor" && current.getData().label === "-KM1");

// 场景2：PascalCase 载荷（历史 bug 口径）——JS 加固后必须容错而非静默清空
current = makeCell({ symbolType: "Contactor" });
const r2 = updateCellParts("c1", JSON.stringify([pascalRow]));
ok("运行时·PascalCase 载荷容错（防静默清空回归）",
  r2.ok && r2.count === 1 && current.getData().parts[0].partNumber === "LC1D2510M5N");

// 场景3：数组字面量直传（只序列化一次的历史口径）
current = makeCell({ symbolType: "Contactor" });
const r3 = updateCellParts("c1", [camelRow]);
ok("运行时·数组字面量直传承容", r3.ok && current.getData().parts.length === 1);

// 场景4：空编号 / 纯空格占位行过滤
current = makeCell({});
const r4 = updateCellParts("c1", JSON.stringify([{ partNumber: "" }, { partNumber: "   " }, { partNumber: "Q1" }]));
ok("运行时·空编号占位行被过滤", r4.count === 1 && current.getData().parts[0].partNumber === "Q1");

// 场景5：空数组 = 用户删完所有行（覆盖式语义）
current = makeCell({ parts: [{ partNumber: "X1", orderNumber: "", count: 1, partVariable: "1", unitQty: 1, manufacturer: "", supplier: "" }] });
const r5 = updateCellParts("c1", "[]");
ok("运行时·空数组清空 parts", r5.ok && current.getData().parts.length === 0);

// 场景6：数值兜底（count=0 / unitQty=-3 → 1；partVariable 空 → "1"）
current = makeCell({});
updateCellParts("c1", JSON.stringify([{ partNumber: "Q1", count: 0, partVariable: "", unitQty: -3 }]));
ok("运行时·非法数值回落默认值",
  current.getData().parts[0].count === 1 &&
  current.getData().parts[0].unitQty === 1 &&
  current.getData().parts[0].partVariable === "1");

// 场景7：坏 JSON 不炸（catch 成空数组，且不抹掉已有 parts 之外的数据）
current = makeCell({ symbolType: "Contactor" });
const r7 = updateCellParts("c1", "{不是合法JSON");
ok("运行时·坏 JSON 容错（清空 parts 但保留其他字段）",
  r7.ok && current.getData().parts.length === 0 && current.getData().symbolType === "Contactor");

// 场景8：图元不存在
current = null;
const r8 = updateCellParts("nope", "[]");
ok("运行时·图元不存在返回 ok:false", r8.ok === false);

console.log("──────────────────────────────────────────────────────");
console.log(`pass=${pass} fail=${fail}`);
process.exit(fail === 0 ? 0 : 1);
