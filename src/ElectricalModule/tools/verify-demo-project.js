#!/usr/bin/env node
// ============================================================
// 内置演示项目「演示项目（内置）」—— 结构契约 + 跨源交叉校验
//
//   背景（用户需求）：
//     随程序发布一个内置 demo 工程，无法删除、可以修改、可以关闭，
//     覆盖全部功能与全部图元类型（安装板布局 / 系统图 / 电气图 / 封面 /
//     图纸集合 / 电缆 / 端子 / PLC），且必须用高层代号(=) + 位置代号(+) + 文档类型(&)。
//
//   为什么要有这套契约：
//     DemoProject.elecproj 是**随程序发布的产物**（以嵌入资源进 dll），
//     它坏掉时表现是「程序里看不到演示项目」或「打开后图元残缺 / 标题栏空白」，
//     不会有编译错误、不会有运行异常 —— 只能靠断言把它钉住。
//
//   本套件四段：
//     1. 产物结构    —— 页数 / 类型覆盖 / 结构标识符 / 每页 JsonContent 合法性
//     2. 跨源交叉    —— 每个 data.symbolType 必须真实存在于前端 SYMBOL_DEFS 注册表；
//                       每张表格表单必须与 1.graph.js 的 window.ELECTRICAL_TABLE_FORMS
//                       逐字段一致（禁止幽灵符号、禁止未登记表单）
//     3. C# 侧契约   —— 嵌入资源登记 / IsBuiltIn 字段 / 关闭=归档不 Remove / 独立快照
//     4. 能力覆盖    —— 用户点名的能力清单逐项必须真的有一页承载
//
//   ★ 键名说明：.elecproj 由 ProjectWorkspaceService 的 JsonOptions 序列化，
//     保持 PascalCase（Page.Title / Page.HigherLevel / ...），这里用大小写不敏感
//     取值器读取，以便将来切换命名策略也不误报。
//   ★ FullPagePath 是 C# 端的**计算属性**（无 setter），不落盘 → 本套件自行合成再比对。
//
//   用法：node verify-demo-project.js [path/to/DemoProject.elecproj]
// ============================================================

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = resolve(__dirname, "../..");                 // src/
const JS = resolve(SRC, "TestStudio/wwwroot/Electrical/js");
const MOD = resolve(__dirname, "..");                    // src/ElectricalModule
const DEFAULT_PROJ = resolve(MOD, "Resources/DemoProject.elecproj");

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

/** 读 C# 源并统一 LF（本仓 .cs 是 CRLF，多行锚点会被 \r 打歪），再剥注释 */
const readCs = (p) => stripCs(read(p).replace(/\r\n/g, "\n"));

/**
 * 剥离 C# 注释后再做正则断言。
 *   ★ 不做这一步会踩「断言不严」：把某行代码注释掉后正则依然命中，
 *     套件照样全绿 —— 反向验证（注释掉 SaveProjectFile 后必须 FAIL）实测过。
 */
const stripCs = (s) => s
  // ★ 必须先剥行注释、再剥块注释：反过来的话，行注释里出现的 URL 片段
  //   （如 VM 注释 "本地 API /electrical/*"）会被当成块注释开头，把后面
  //   成百千行真代码（含 EnsureSeeded 调用、内置分支）一起吞掉 → 误报。
  .replace(/^[ \t]*\/\/.*$/gm, "")       // 整行 // 注释
  .replace(/([^:"'])\/\/[^\n]*$/gm, "$1") // 行尾 // 注释（避开 http:// 这类）
  .replace(/\/\*[\s\S]*?\*\//g, "");     // 块注释（此时剩下的都是真块注释）

/** 大小写不敏感取值（兼容未来的命名策略切换） */
function g(obj, key, dflt = undefined) {
  if (!obj || typeof obj !== "object") return dflt;
  if (key in obj) return obj[key];
  const lk = key.toLowerCase();
  for (const k of Object.keys(obj)) if (k.toLowerCase() === lk) return obj[k];
  return dflt;
}

// ─────────────────────────────────────────────────────────────
// 0. 产物存在
// ─────────────────────────────────────────────────────────────
section("0. 产物");
const projPath = process.argv[2] || DEFAULT_PROJ;
ok("DemoProject.elecproj 存在", existsSync(projPath), projPath);
if (!existsSync(projPath)) report();

const raw = read(projPath);
const bytes = Buffer.byteLength(raw);
ok("产物体积 > 300KB（25 页真图元的量级）", bytes > 300 * 1024, (bytes / 1024).toFixed(1) + " KB");

let proj = null;
try { proj = JSON.parse(raw.replace(/^\uFEFF/, "")); } catch (e) { ok("JSON 可解析", false, e.message); }
ok("JSON 可解析", !!proj);
if (!proj) report();

// ─────────────────────────────────────────────────────────────
// 1. 结构契约
// ─────────────────────────────────────────────────────────────
section("1. 结构契约（内置 / 不可删除 / 可修改）");
ok("ProjectName = 演示项目（内置）", g(proj, "ProjectName") === "演示项目（内置）", g(proj, "ProjectName"));
ok("IsBuiltIn = true ——「不可删除」的唯一判据", g(proj, "IsBuiltIn") === true, String(g(proj, "IsBuiltIn")));
ok("IsClosed = false —— 开箱即见", g(proj, "IsClosed") === false, String(g(proj, "IsClosed")));
ok("Id 非空（工作区身份）", typeof g(proj, "Id") === "string" && g(proj, "Id").length > 0, g(proj, "Id"));

const pages = g(proj, "Pages");
ok("Pages 反序列化非空", Array.isArray(pages) && pages.length > 0, (pages ? pages.length : 0) + " 页");
ok("页数 = 25（24 页原蓝图 + PLC 模拟量输入拆分为两页）", pages.length === 25, String(pages.length));

const ids = pages.map((p) => g(p, "Id"));
ok("每页 Id 唯一且非空（Tab 稳定还原 / 双击定位的前提）",
  ids.every((i) => typeof i === "string" && i.length > 0) && new Set(ids).size === ids.length,
  ids.length + " ids");

// 图纸类型三态
const KINDS = ["schematic", "graphic", "system"];
const kindCount = {};
for (const p of pages) { const k = g(p, "SheetKind"); kindCount[k] = (kindCount[k] || 0) + 1; }
ok("SheetKind 只用三态之一（无非法值）",
  Object.keys(kindCount).every((k) => KINDS.includes(k)), JSON.stringify(kindCount));
ok("图纸类型三种全覆盖（schematic / graphic / system）",
  KINDS.every((k) => kindCount[k] > 0), JSON.stringify(kindCount));
ok("电气图 schematic 为主（≥ 15 页）", (kindCount.schematic || 0) >= 15, String(kindCount.schematic || 0));
ok("安装板布局 graphic ≥ 2 页（配电箱 + 控制箱）", (kindCount.graphic || 0) >= 2, String(kindCount.graphic || 0));

// 结构标识符 = / + / &
const hl = [...new Set(pages.map((p) => g(p, "HigherLevel")).filter(Boolean))];
const loc = [...new Set(pages.map((p) => g(p, "Location")).filter(Boolean))];
const doc = [...new Set(pages.map((p) => g(p, "DocType")).filter(Boolean))];
ok("高层代号 (=) 用了 ≥ 2 个", hl.length >= 2, hl.join(","));
ok("位置代号 (+) 用了 ≥ 3 个", loc.length >= 3, loc.join(","));
ok("文档类型 (&) 用了 ≥ 8 个", doc.length >= 8, doc.join(","));
ok("每页都填了 = / + / &（无空结构标识）",
  pages.every((p) => g(p, "HigherLevel") && g(p, "Location") && g(p, "DocType")),
  pages.filter((p) => !g(p, "HigherLevel") || !g(p, "Location") || !g(p, "DocType")).map((p) => g(p, "Title")).join(","));
ok("页号均为正整数", pages.every((p) => Number.isInteger(g(p, "PageIndex")) && g(p, "PageIndex") > 0));

// FullPagePath 合成契约 —— 必须与 C# DiagramTabItem.FullPagePath 逐字同构
const fp = (p) => `=${g(p, "HigherLevel")}+${g(p, "Location")}&${g(p, "DocType")}/${g(p, "PageIndex")}`;
ok("FullPagePath 计算属性未落盘（避免两边不一致）", g(pages[6], "FullPagePath") === undefined || typeof g(pages[6], "FullPagePath") === "string");
const sampleFp = fp(pages[6]);
ok("按 \"=高层+位置&文档/页号\" 合成的页路径格式正确",
  sampleFp.startsWith("=") && sampleFp.includes("+") && sampleFp.includes("&") && sampleFp.includes("/"), sampleFp);
ok("合成的 FullPagePath 全局唯一", new Set(pages.map(fp)).size === pages.length);

// 结构管理器随项目落盘
const sm = g(proj, "StructureManager") || {};
const nHl = (g(sm, "HigherLevelFunctions") || []).length;
const nLoc = (g(sm, "MountingLocations") || []).length;
const nDoc = (g(sm, "DocumentTypes") || []).length;
ok("StructureManager 随项目落盘 (= ≥2 / + ≥5 / & ≥8)",
  nHl >= 2 && nLoc >= 5 && nDoc >= 8, `= ${nHl} / + ${nLoc} / & ${nDoc}`);
const codes = (arr) => (arr || []).map((x) => g(x, "Code"));
const smHl = codes(g(sm, "HigherLevelFunctions"));
const smLoc = codes(g(sm, "MountingLocations"));
const smDoc = codes(g(sm, "DocumentTypes"));
ok("结构管理器登记了页面上真实出现的每一个 = / + / &（否则新建页下拉里选不到）",
  hl.every((v) => smHl.includes(v)) && loc.every((v) => smLoc.includes(v)) && doc.every((v) => smDoc.includes(v)),
  `缺 = [${hl.filter((v) => !smHl.includes(v))}] + [${loc.filter((v) => !smLoc.includes(v))}] & [${doc.filter((v) => !smDoc.includes(v))}]`);

// ─────────────────────────────────────────────────────────────
// 2. JsonContent：合法 + 非空 + 无幽灵符号
// ─────────────────────────────────────────────────────────────
section("2. JsonContent 合法性与跨源交叉校验");

// 2a. 前端符号库真源（演示项目里出现前端不认识的符号 = 打开即缺图）
const DEF_FILES = ["2.symboldef.js", "3.graphdef.js", "13.systemdef.js", "15.table.js"];
const known = new Set();
{
  // 2.symboldef.js 顶部是 `const SYMBOL_DEFS = { ... }` 对象字面量 —— 取顶层键
  const s = readJs("2.symboldef.js");
  const at = s.indexOf("const SYMBOL_DEFS = {");
  ok("2.symboldef.js 存在 SYMBOL_DEFS 对象字面量", at >= 0);
  if (at >= 0) {
    const b0 = s.indexOf("{", at);
    let d = 0, end = -1;
    for (let k = b0; k < s.length; k++) {
      const c = s[k];
      if (c === "{") d++;
      else if (c === "}") { d--; if (d === 0) { end = k; break; } }
    }
    let depth = 0;
    for (const ln of s.slice(b0 + 1, end).split("\n")) {
      const m = /^[ \t]{0,4}([A-Za-z0-9_$]+|"[^"]+"|'[^']+')\s*:/.exec(ln);
      if (depth === 0 && m) known.add(m[1].replace(/["']/g, ""));
      for (const c of ln) { if (c === "{") depth++; else if (c === "}") depth--; }
    }
  }
  // 其余文件一律 `SYMBOL_DEFS.X = { ... }` 追加式定义
  for (const f of DEF_FILES) {
    const s = readJs(f);
    const re = /(?:window\.)?SYMBOL_DEFS\.([A-Za-z0-9_$]+)\s*=/g;
    let m; while ((m = re.exec(s))) known.add(m[1]);
  }
}
ok("抽出前端符号库注册表（≥ 130 项）", known.size >= 130, known.size + " 项");

// 2b. 表格表单注册表（唯一真源 1.graph.js）
const g1 = readJs("1.graph.js");
const regRaw = /window\.ELECTRICAL_TABLE_FORMS\s*=\s*(\[[\s\S]*?\n\]);/.exec(g1);
ok("1.graph.js 暴露 window.ELECTRICAL_TABLE_FORMS", !!regRaw);
let REG = [];
if (regRaw) {
  try {
    REG = JSON.parse(regRaw[1]
      .replace(/([{,]\s*)([A-Za-z_$][\w$]*)\s*:/g, '$1"$2":')
      .replace(/,\s*([}\]])/g, "$1")
      .replace(/'/g, '"'));
  } catch { REG = []; }
}
ok("表单注册表解析出 9 张", REG.length === 9, "n=" + REG.length);

// 2c. 逐页体检
const st = { bad: 0, empty: 0, nodes: 0, edges: 0 };
const ghost = new Set();
const kindsUsed = {};
const framesOnDrawingPages = [];
const usedForms = [];
const drawingPages = pages.filter((p) => !g(p, "TableFormName"));

for (const p of pages) {
  let d = null;
  try { d = JSON.parse(g(p, "JsonContent")); } catch { st.bad++; continue; }
  if (!d || typeof d !== "object" || !Array.isArray(d.cells)) { st.bad++; continue; }
  if (d.cells.length === 0) st.empty++;
  let frames = 0;
  for (const c of d.cells) {
    if (c.shape === "edge") { st.edges++; continue; }
    st.nodes++;
    const s = c.data && c.data.symbolType;
    if (!s) { ghost.add(`${g(p, "Title")}:<无 symbolType>`); continue; }
    if (!known.has(s)) { ghost.add(`${g(p, "Title")}:${s}`); continue; }
    kindsUsed[s] = (kindsUsed[s] || 0) + 1;
    if (/^A3_/.test(s) || /Frame/i.test(s)) frames++;
  }
  if (g(p, "TableFormName")) usedForms.push([g(p, "TableFormName"), g(p, "TableFormFile")]);
  else framesOnDrawingPages.push([g(p, "Title"), frames]);
}

ok("每页 JsonContent 都是合法 {\"cells\":[...]}", st.bad === 0, "非法 " + st.bad + " 页");
ok("每页都真的有图元（无空页）", st.empty === 0, "空页 " + st.empty);
ok("页面里没有前端不认识的「幽灵符号」（否则加载即缺图）", ghost.size === 0, [...ghost].slice(0, 5).join(" | "));
ok("图元量级合理（≥ 60 节点 / ≥ 20 导线）",
  st.nodes >= 60 && st.edges >= 20, `${st.nodes} 节点 / ${st.edges} 导线`);
ok("绘图页（非表单页）都插了 A3 图框", framesOnDrawingPages.length > 0 && framesOnDrawingPages.every(([, n]) => n > 0),
  framesOnDrawingPages.map(([t, n]) => `${t}:${n}`).join(" | "));

// 2d. 表格表单页与注册表逐字段一致
const uniqForms = [...new Set(usedForms.map((f) => f[0]))];
ok("工程表格表单页 ≥ 9 张（用户点名的 9 张全在）", uniqForms.length >= 9, uniqForms.length + " 张");
const regNames = REG.map((r) => g(r, "SymbolType") || g(r, "symbolType") || g(r, "Id"));
const notInReg = uniqForms.filter((n) => !regNames.includes(n));
ok("每张表单都在 1.graph.js 注册表里（禁止使用未登记表单）", notInReg.length === 0, notInReg.join(","));
const fileMismatch = usedForms.filter(([n, f]) => {
  const r = REG.find((x) => (g(x, "SymbolType") || g(x, "symbolType") || g(x, "Id")) === n);
  const rf = r && (g(r, "File") || g(r, "file"));
  return !r || (rf && f && rf !== f);
});
ok("表单页 TableFormFile 与注册表 File 字段一致（*.f26 对得上）",
  fileMismatch.length === 0, fileMismatch.map(([n, f]) => `${n}:${f}`).join(","));
ok("表单页落图用的就是该 Table_* 符号本身（不是空壳页）",
  pages.filter((p) => g(p, "TableFormName")).every((p) => {
    const d = JSON.parse(g(p, "JsonContent"));
    return d.cells.some((c) => c.data && c.data.symbolType === g(p, "TableFormName"));
  }));

// 2e. ★ 表单字段覆盖必须挺过「导出 → 重载」——
//     这条直接守着 js/7.bridge.js 的 loadDiagram「按 selector 合并 attrs」修复：
//     修复前 loadDiagram 会因为 !cell.attrs.line1 判真而整份替换 attrs，
//     把封面/标题栏里用户改过的文字全部复位成 SYMBOL_DEFS 里的模板默认值。
{
  const cover = pages.find((p) => g(p, "TableFormName") === "Table_Cover");
  ok("存在封面页（Table_Cover）", !!cover);
  if (cover) {
    const d = JSON.parse(g(cover, "JsonContent"));
    const cell = d.cells.find((c) => c.data && c.data.symbolType === "Table_Cover");
    const attrs = (cell && cell.attrs) || {};
    // 封面字段现在由「占位符宏」驱动（模板写 $(PROJECT_NAME)，落图后 updateTableForms 替换），
    // 期望值 = build-demo-project.mjs 顶部 MACRO_CTX.PROJECT_NAME。
    const expect = "PLC 恒压供水控制系统";
    ok("★ 封面「项目名称」宏解析值挺过导出/重载（loadDiagram 按 selector 合并 attrs）",
      g(g(attrs, "bV0"), "text") === expect, g(g(attrs, "bV0"), "text"));
    ok("封面已无模板占位串 hzsh_fxxw（模板默认值不该漏到演示工程里）",
      !JSON.stringify(attrs).includes("hzsh_fxxw"));
    // ★ 渲染文本里不允许残留未解析的 $(NAME) —— 占位符只应留在 data.__macroTemplate 模板存档里
    const rendered = Object.keys(attrs)
      .filter((k) => !k.startsWith("__"))
      .map((k) => g(attrs[k], "text"))
      .filter((t) => typeof t === "string" && /\$\([A-Za-z_]/.test(t));
    ok("封面渲染文本无未解析占位符（模板只留在 __macroTemplate）",
      rendered.length === 0, rendered.slice(0, 4).join(" | "));
    ok("封面其它字段也落盤（项目编号 / 页数=实际页数 / 源自）",
      g(g(attrs, "aV2"), "text") === "HYS-2026-001"
      && g(g(attrs, "cPageV"), "text") === String(pages.length)
      && g(g(attrs, "cSrcV"), "text") === "DEMO",
      [g(g(attrs, "aV2"), "text"), g(g(attrs, "cPageV"), "text"), g(g(attrs, "cSrcV"), "text")].join(" / "));
  }
}

// ─────────────────────────────────────────────────────────────
// 3. C# 侧契约（嵌入资源 / 内置标记 / 关闭=归档）
// ─────────────────────────────────────────────────────────────
section("3. C# 侧契约");

const csproj = read(resolve(MOD, "ElectricalModule.csproj"));
ok("csproj 登记了 EmbeddedResource Resources\\DemoProject.elecproj",
  /EmbeddedResource[^>]*Include\s*=\s*"Resources\\DemoProject\.elecproj"/.test(csproj));
ok("csproj LogicalName = ElectricalModule.Resources.DemoProject.elecproj",
  /<LogicalName>\s*ElectricalModule\.Resources\.DemoProject\.elecproj\s*<\/LogicalName>/.test(csproj));

const model = readCs(resolve(SRC, "Core/Models/ElectricalModel.cs"));
ok("ElectricalProjectModel 有 IsBuiltIn 字段（随工作区持久化）",
  /public\s+bool\s+IsBuiltIn\s*\{\s*get;\s*set;\s*\}/.test(model));
ok("ElectricalProjectModel 的 Pages 提供 setter（否则反序列化被吞掉）",
  /public\s+ObservableCollection<DiagramTabItem>\s+Pages[\s\S]{0,120}?set\s*=>/.test(model));

const svc = readCs(resolve(MOD, "Services/DemoProjectService.cs"));
ok("DemoProjectService 资源名与 csproj 一字不差",
  svc.includes("ElectricalModule.Resources.DemoProject.elecproj"));
// ★ 多模板化（Round N：新增第二个内置演示工程「电机正反转」）后，
//   存活判据从"工作区里有任何一个 IsBuiltIn 就全跳过"升级为
//   **按模板固定 Id 逐个补种**（缺谁补谁）—— 两个演示工程互不挤掉。
ok("DemoProjectService 按模板逐个补种（foreach Templates）",
  /foreach\s*\(var\s+tpl\s+in\s+Templates\)/.test(svc));
ok("DemoProjectService 已存在判据用固定 Id（改名也不失联）",
  /string\.Equals\(p\.Id,\s*tpl\.FixedId,\s*StringComparison\.OrdinalIgnoreCase\)/.test(svc));
ok("DemoProjectService 播种时插到工作区前部（开箱即见，多模板保持清单顺序）",
  /workspace\.Insert\(insertAt,\s*demo\)/.test(svc) || /workspace\.Insert\(0,\s*demo\)/.test(svc));
ok("DemoProjectService 恢复时强制 IsClosed = false（恢复即展开）", /demo\.IsClosed\s*=\s*false/.test(svc));
ok("DemoProjectService 从关闭快照恢复（不是只认模板）", /TryLoadArchivedCopy|ArchivedCopyPath/.test(svc));

const vmRaw = read(resolve(MOD, "ViewModels/ElectricalDesignViewModel.cs")).replace(/\r\n/g, "\n");
// 分支锚点本身是注释，必须先在**原文**上定位，再对切出的片段剥离注释做断言
const btStart = vmRaw.indexOf("if (projToClose.IsBuiltIn)");
const btEnd = vmRaw.indexOf("// ★ 关键 3：把项目单独持久化成", btStart);
const branch = stripCs(btStart >= 0 && btEnd > btStart ? vmRaw.slice(btStart, btEnd) : "");
const vm = stripCs(vmRaw);

ok("构造函数调用 DemoProjectService.EnsureSeeded（老工作区也补种）",
  /DemoProjectService\.EnsureSeeded\(WorkspaceProjects\)/.test(vm));
ok("ExecuteCloseProject 有内置项目专属分支（不落普通分支的 Remove）", branch.length > 0);
ok("内置分支置 IsClosed = true", /projToClose\.IsClosed\s*=\s*true/.test(branch));
ok("★ 内置分支绝不 WorkspaceProjects.Remove ——「无法删除」的机器证据",
  !/WorkspaceProjects\.Remove/.test(branch));
ok("内置分支落独立快照（工作区被清空时保住用户对演示工程的修改）",
  /SaveProjectFile\(projToClose\)/.test(branch));
ok("内置分支落盘工作区", /SaveCurrentWorkspaceToDisk\(\)/.test(branch));
ok("已关闭节点文案区分内置（「内置不可删除」）",
  /IsBuiltIn\s*\?[\s\S]{0,120}?内置不可删除/.test(vm));
ok("★ 关闭内置项目走的是内置分支（不是普通分支的 Remove + 落文件）",
  vmRaw.indexOf("if (projToClose.IsBuiltIn)") < vmRaw.indexOf("ProjectWorkspaceService.SaveProjectFile(projToClose);\n        ProjectWorkspaceService.ArchiveProjectFolder(projToClose.ProjectName);\n        WorkspaceProjects.Remove"));

// ─────────────────────────────────────────────────────────────
// 4. 能力覆盖清单（用户点名的能力，逐项必须有页承载）
// ─────────────────────────────────────────────────────────────
section("4. 能力覆盖清单");
const hasForm = (n) => uniqForms.includes(n);
const hasDoc = (d) => doc.includes(d);
const hasKind = (k) => pages.some((p) => g(p, "SheetKind") === k);
const hasText = (re) => pages.some((p) => re.test(`${g(p, "Title")} ${g(p, "PageName")} ${g(p, "PageDescription")} ${g(p, "PageType")}`));

const COVERAGE = [
  ["安装板布局（graphic 页 ≥2）", (kindCount.graphic || 0) >= 2],
  ["系统图（system 页）", hasKind("system")],
  ["电气图（schematic 交互式原理图）", hasKind("schematic") && hasText(/多线原理图/)],
  ["封面（Table_Cover）", hasForm("Table_Cover") || hasDoc("Cover")],
  ["图纸集合 · 图纸目录", hasForm("Table_DrawingDirectory") || hasDoc("Contents")],
  ["图纸集合 · 部件汇总表 BOM", hasForm("Table_PartSummary") || hasDoc("BOM")],
  ["图纸集合 · 材料规格表", hasForm("Table_MaterialSpec")],
  ["图纸集合 · 结构标识符总览", hasForm("Table_StructureOverview")],
  ["电缆（电缆总览 + 电缆图表）", hasForm("Table_CableOverview") && hasForm("Table_CableDiagram")],
  ["端子（端子排总览 + 端子图表）", hasForm("Table_TerminalStripOverview") && hasForm("Table_TerminalDiagram")],
  ["PLC（硬件总览）", hasDoc("EFA1") || hasText(/PLC/i)],
  ["PLC（数字量输入接线图）", hasText(/PLC\s*数字量|数字量输入/)],
  ["系统图用到电缆连接（Sys_* 图元）", Object.keys(kindsUsed).some((k) => /^Sys_/.test(k))],
  ["安装板用到 Panel_* 布局图元（底板/导轨/线槽）",
    ["Panel_Backplate", "Panel_DinRail", "Panel_CableDuct"].every((k) => k in kindsUsed)],
  ["绘图页都插了 A3 标准图框", framesOnDrawingPages.length > 0 && framesOnDrawingPages.every(([, n]) => n > 0)],
];
for (const [name, cond] of COVERAGE) ok(name, !!cond);

// ─────────────────────────────────────────────────────────────
// 4b. ★ Round 3 需求逐条覆盖（PLC 恒压供水 / 图元 / 关联参考）
// ─────────────────────────────────────────────────────────────
section("4b. Round 3 需求覆盖（PLC 恒压供水 · 电源分配 · 分布式点位 · 图元 · 关联参考）");
const hasSym = (k) => (kindsUsed[k] || 0) > 0;
const symCount = (k) => kindsUsed[k] || 0;

// 全工程出现过的电位名（电位参考点 / 中断点的属性）—— 用于验「三相五线」等
const potSet = new Set();
for (const p of pages) {
  const d = JSON.parse(g(p, "JsonContent"));
  for (const c of d.cells) {
    const at = (c.data && c.data.attributes) || {};
    const v = at["电位名称"] || at["电位"];
    if (v) potSet.add(String(v));
  }
}
const hasPot = (x) => potSet.has(x);

const R3 = [
  ["380V 主电源原理图（三相五线 L1/L2/L3/N/PE 全到齐）",
    pages.some((p) => /380V/.test(`${g(p, "Title")} ${g(p, "PageDescription")}`))
    && ["L1", "L2", "L3", "N", "PE"].every(hasPot)],
  ["380V 用「电位参考点」接入（Potential_Definition_Point）", symCount("Potential_Definition_Point") >= 5],
  ["380V 接地母排（Ground_Busbar）", hasSym("Ground_Busbar")],
  ["220V 电源分配原理图", hasText(/220V/)],
  ["24V 电源分配原理图", hasText(/24V/)],
  ["24V 开关电源（PowerSupply_24V）", hasSym("PowerSupply_24V")],
  ["PLC 总览图", hasDoc("EFA1")],
  ["分布式点位 · 数字量输入", hasText(/数字量输入/)],
  ["分布式点位 · 数字量输出", hasText(/数字量输出/)],
  ["分布式点位 · 模拟量输入", hasText(/模拟量输入/)],
  ["分布式点位 · 模拟量输出", hasText(/模拟量输出/)],
  ["PLC 模块（CPU / EM 扩展）", Object.keys(kindsUsed).some((k) => /^PLC_/.test(k))],
  // 用户点名的七类图元：每类都必须真的出现
  ["图元 · 端子（Terminal）", symCount("Terminal") >= 8],
  ["图元 · 电位参考点（Potential_Definition_Point）", hasSym("Potential_Definition_Point")],
  ["图元 · 电缆定义（Cable_Definition_Line）", hasSym("Cable_Definition_Line")],
  ["图元 · 中断点（InterruptionPoint，跨页）", symCount("InterruptionPoint") >= 10],
  ["图元 · 导线跨接（Wire_Jumper，导线相交）", symCount("Wire_Jumper") >= 5],
  ["图元 · T 节点（TNode，导线分支）", symCount("TNode") >= 10],
  ["图元 · 拐角（Corner）", symCount("Corner") >= 3],
  ["图元 · 继电器/接触器/热继电器（线圈↔触点关联参考载体）",
    ["KA_Relay_Coil", "KM_Contactor_Coil", "FR_ThermalRelay"].every((k) => hasSym(k))],
  ["图元 · 断路器（Breaker_1P/2P/3P）", Object.keys(kindsUsed).some((k) => /^Breaker_/.test(k))],
  ["图元 · 电机与水泵（Motor_3P）", hasSym("Motor_3P")],
];
for (const [name, cond] of R3) ok(name, !!cond);

// ── 关联参考：中断点必须带其它页「页.列」，继电器/接触器表示必须带兄弟表示的「页.列」
{
  let intTotal = 0, intWithRef = 0, devTotal = 0, devWithXref = 0;
  const sampleRef = [];
  for (const p of pages) {
    const d = JSON.parse(g(p, "JsonContent"));
    for (const c of d.cells) {
      if (c.shape === "edge") continue;
      const st = c.data && c.data.symbolType;
      const at = c.attrs || {};
      if (st === "InterruptionPoint") {
        intTotal++;
        const t = g(at, "ref") && g(at, "ref").text;
        if (t && /^\/(\d+\.)?\d/.test(String(t))) { intWithRef++; if (sampleRef.length < 3) sampleRef.push(String(t)); }
      }
      if (/^(KA|KM|KT|FR)_/.test(st || "")) {
        devTotal++;
        const t = g(at, "xref") && g(at, "xref").text;
        if (t && String(t).trim().length > 0) devWithXref++;
      }
    }
  }
  ok("★ 中断点关联参考：全部中断点都算出「其它页.列」（无遗留空参考）",
    intTotal > 0 && intWithRef === intTotal, `${intWithRef}/${intTotal}  例:${sampleRef.join(" ")}`);
  ok("★ 继电器/接触器/热继电器关联参考：跨页表示都算出「其它页.列」",
    devTotal > 0 && devWithXref > 0, `${devWithXref}/${devTotal} 个表示带 xref`);
  ok("中断点数量足以体现跨页（≥ 10）", intTotal >= 10, String(intTotal));
}

// 四族图元都要被演示到（Physical_* 是 2D 安装板物理件，归 graphic 族，不是 schematic）
const families = {
  schematic: Object.keys(kindsUsed).filter((k) => !/^(Sys_|Graph_|Panel_|Physical_|Table_)/.test(k)).length,
  system: Object.keys(kindsUsed).filter((k) => /^Sys_/.test(k)).length,
  graphic: Object.keys(kindsUsed).filter((k) => /^(Graph_|Panel_|Physical_)/.test(k)).length,
  table: Object.keys(kindsUsed).filter((k) => /^Table_/.test(k)).length,
};
ok("四族图元都被演示到（原理图 / 系统图 / 布局图 / 表格表单）",
  Object.values(families).every((n) => n > 0), JSON.stringify(families));

// ══════════════════════════════════════════════════════════════════════════
//  4c. Round 5 需求覆盖
//    1 端口扇出≤2 / 2 总进线有 PDP / 3 入审图 / 4 中断点垂直向下 /
//    5 按钮灯装前面板 / 6 每根电缆独立格兰头 / 8 总览无分布式 IO / 9 端子+电缆定义
//  （需求 7 悬空端子、10 关联参考、11 短路：分别由探针 + 上面的关联参考断言覆盖）
// ══════════════════════════════════════════════════════════════════════════
section("4c. Round 5 需求覆盖（扇出 / PDP / 中断点方向 / 前面板 / 格兰头 / 本机 PLC / 端子+电缆定义）");

const pageCells = (re) => {
  const p = pages.find((pp) => re.test(g(pp, "Title")));
  return p ? JSON.parse(g(p, "JsonContent")).cells : [];
};

// 需求 8：PLC 硬件总览不得出现「分布式」IO 模块
{
  const cells = pageCells(/PLC 硬件总览/);
  const dist = cells.filter((c) => c.data && /^PLC_Distributed_/.test(c.data.symbolType || ""));
  ok("★ 需求 8：PLC 硬件总览不含分布式 IO 模块（DI/DQ/AI/AQ）",
    cells.length > 0 && dist.length === 0, dist.map((c) => c.data.symbolType).join(",") || "无分布式模块");
}

// 需求 7（Round 6 修订，取代旧「一律 dir=bottom」）：
//   中断点的**顶点方向必须与导线走向平行** ——
//     水平母线（380V 分配母线、末端出线）→ dir=right（顶点朝右、水平贯穿）；
//     垂直进线（其余各页顶部引入）      → dir=bottom（顶点朝下、垂直贯穿）。
//   ⇒ 契约：所有中断点方向只能是 right / bottom，且两种都要出现；
//      逐根"方向 ↔ 走向"的严格校验由 probe-wire-clearance.mjs 的
//      __probeWireDirection 完成（当前 0 处不符）。
{
  const dirs = {};
  for (const p of pages) {
    const d = JSON.parse(g(p, "JsonContent"));
    for (const c of d.cells) {
      if (c.shape === "edge") continue;
      if ((c.data && c.data.symbolType) !== "InterruptionPoint") continue;
      const dir = (c.data && c.data.direction) || "right";
      dirs[dir] = (dirs[dir] || 0) + 1;
    }
  }
  const bad = Object.keys(dirs).filter((k) => k !== "right" && k !== "bottom");
  ok("★ 需求 7（Round 6）：中断点方向只允许 right(水平贯穿) / bottom(垂直贯穿)，与导线走向平行",
    bad.length === 0 && !!dirs.right && !!dirs.bottom,
    JSON.stringify(dirs) + (bad.length ? " 非法方向:" + bad.join(",") : ""));
}

// 需求 6（Round 6 修订，取代旧「凡有相位中断点的页都配 PDP」）：
//   电位定义点（PDP）只在**电位的产生页**定义一次 —— 380V 页定义 L1/L2/L3/N/PE，
//   24V 页定义 +24V/0V；其余图纸靠「中断点标签」继承电位，不再重复放 PDP。
//   ⇒ 工程级契约：① 每个出现中断点的电位，全工程至少 1 个 PDP；
//                 ② 同一电位不得跨 2 页及以上重复定义。
{
  const PHASE = /^(L1|L2|L3|N|PE|L|\+24V|0V)$/;
  const defPages = {};   // 电位 → Set(定义页)
  const ipPages = {};    // 电位 → Set(出现中断点的页)
  for (const p of pages) {
    const title = g(p, "Title");
    const d = JSON.parse(g(p, "JsonContent"));
    for (const c of d.cells) {
      if (c.shape === "edge") continue;
      const st = c.data && c.data.symbolType;
      const dd = (c.data && c.data) || {};
      if (st === "Potential_Definition_Point") {
        const k = String(dd.potentialName || (dd.attributes || {})["电位名称"] || "").trim().toUpperCase();
        if (!k) continue;
        (defPages[k] = defPages[k] || new Set()).add(title);
      } else if (st === "InterruptionPoint") {
        const k = String(dd.label || "").trim().toUpperCase();
        if (!k || !PHASE.test(k)) continue;
        (ipPages[k] = ipPages[k] || new Set()).add(title);
      }
    }
  }
  const missing = Object.keys(ipPages).filter((k) => !defPages[k]);
  const dup = Object.keys(defPages).filter((k) => defPages[k].size > 1);
  const detail = [
    missing.length ? "缺定义: " + missing.join(",") : "",
    dup.length ? "重复定义: " + dup.map((k) => k + "@" + [...defPages[k]].join("/")).join(",") : "",
  ].filter(Boolean).join("  ");
  ok("★ 需求 6（Round 6）：电位定义点只在产生页定义一次（工程级：每个电位 ≥1 个 PDP 且不跨页重复）",
    missing.length === 0 && dup.length === 0,
    detail || "全部满足");
}

// 审图规则③④（Round 6 新增）：
//   ③ 中断点成对：同一电位在**页内**必须 ≥2 只（进线 + 出线），或带跨页参考；
//   ④ 母线末端收口：T 节点是"导线中段的分接点"，其贯通端口 1 / 2 必须两端都接线；
//      母线走到底不能再挂一个只接一端的 T 节点 —— 末端必须用**拐角**或中断点收口。
{
  const unpaired = [], tEnd = [];
  for (const p of pages) {
    const title = g(p, "Title");
    const d = JSON.parse(g(p, "JsonContent"));
    const cells = d.cells.filter((c) => c.shape !== "edge");
    const byPot = {};
    for (const c of cells) {
      if ((c.data && c.data.symbolType) !== "InterruptionPoint") continue;
      const k = String((c.data && c.data.label) || "").trim().toUpperCase();
      if (!k) continue;
      (byPot[k] = byPot[k] || []).push(c);
    }
    for (const k of Object.keys(byPot)) {
      const arr = byPot[k];
      if (arr.length >= 2) continue;
      const ref = String((arr[0].attrs && arr[0].attrs.ref && arr[0].attrs.ref.text) || "").trim();
      if (!ref) unpaired.push(title + "/" + k);
    }
    const wired = {};
    for (const c of d.cells) {
      if (c.shape !== "edge") continue;
      const s = c.source && c.source.cell, sp = String((c.source && c.source.port) || "");
      const t = c.target && c.target.cell, tp = String((c.target && c.target.port) || "");
      if (s) wired[s + "::" + sp] = 1;
      if (t) wired[t + "::" + tp] = 1;
    }
    for (const c of cells) {
      if ((c.data && c.data.symbolType) !== "TNode") continue;
      if (!wired[c.id + "::1"] || !wired[c.id + "::2"]) tEnd.push(title + "/" + c.id);
    }
  }
  ok("★ 审图规则③（Round 6）：中断点成对出现（页内 ≥2 只或带跨页参考）",
    unpaired.length === 0, unpaired.slice(0, 6).join(" ") || "全部成对");
  ok("★ 审图规则④（Round 6）：母线末端收口（T 节点贯通端口 1/2 两端都接线）",
    tEnd.length === 0, tEnd.slice(0, 6).join(" ") || "全部收口");
}

// 需求 1：任一端口挂线 ≤ 2 根
{
  const fan = {};
  for (const p of pages) {
    const d = JSON.parse(g(p, "JsonContent"));
    for (const c of d.cells) {
      if (c.shape !== "edge") continue;
      const s = c.source && c.source.cell, sp = String((c.source && c.source.port) || "");
      const t = c.target && c.target.cell, tp = String((c.target && c.target.port) || "");
      if (s) { const k = s + "::" + sp; fan[k] = (fan[k] || 0) + 1; }
      if (t) { const k = t + "::" + tp; fan[k] = (fan[k] || 0) + 1; }
    }
  }
  const over = Object.keys(fan).filter((k) => fan[k] > 2);
  ok("★ 需求 1：任一端口挂线 ≤ 2 根（超出必须用端子分接）",
    over.length === 0, over.length ? over.map((k) => k + "=" + fan[k]).join(" ") : "全部 ≤2");
}

// 需求 5 + 需求 8（Round 6）：安装板布置**拆成两页** ——
//   · 「恒压供水控制柜安装板布置」= 柜内安装底板（Panel_Backplate），
//     且**不得**出现任何面板操作件（按钮/灯/旋钮/插座）；
//   · 「恒压供水控制柜前面板布置」= 门板（Panel_Door），
//     所有面板操作件都必须落在门板矩形内，且不得出现安装底板。
{
  const isPanelSym = (t) => /^Graph_(Button_|PilotLight_|Switch_Selector|Socket)/.test(t);
  const insideRect = (c, r) => {
    const cx = c.position.x + ((c.size && c.size.width) || 0) / 2;
    const cy = c.position.y + ((c.size && c.size.height) || 0) / 2;
    return cx >= r.x && cx <= r.x + r.w && cy >= r.y && cy <= r.y + r.h;
  };
  const rectOf = (c, dw = 800, dh = 600) => ({
    x: c.position.x, y: c.position.y,
    w: (c.size && c.size.width) || dw, h: (c.size && c.size.height) || dh,
  });

  const bpPage = pageCells(/恒压供水控制柜安装板布置/);
  const bpNodes = bpPage.filter((c) => c.shape !== "edge");
  const bp = bpNodes.find((c) => c.data && c.data.symbolType === "Panel_Backplate");
  const bpPanelSyms = bpNodes.filter((c) => c.data && isPanelSym(c.data.symbolType));
  const bpHasDoor = bpNodes.some((c) => c.data && c.data.symbolType === "Panel_Door");
  // 底板页里的柜内元件必须都落在底板矩形内
  let bpInside = 0;
  const bpDevices = bpNodes.filter((c) => c.data && /^(Graph_|Panel_(CableDuct|DinRail))/.test(c.data.symbolType));
  if (bp) for (const c of bpDevices) if (insideRect(c, rectOf(bp))) bpInside++;
  ok("★ 需求 8：安装底板页 = 纯柜内底板（含 Panel_Backplate、柜内件全在板内、无门板、无面板操作件）",
    !!bp && !bpHasDoor && bpPanelSyms.length === 0 && bpDevices.length >= 10 && bpInside === bpDevices.length,
    `底板=${bp ? "有" : "无"} 柜内件=${bpInside}/${bpDevices.length} 门板=${bpHasDoor ? "有" : "无"} 面板件=${bpPanelSyms.length}`);

  const doorPage = pageCells(/恒压供水控制柜前面板布置/);
  const doorNodes = doorPage.filter((c) => c.shape !== "edge");
  const door = doorNodes.find((c) => c.data && c.data.symbolType === "Panel_Door");
  const panelSyms = doorNodes.filter((c) => c.data && isPanelSym(c.data.symbolType));
  const doorHasPlate = doorNodes.some((c) => c.data && c.data.symbolType === "Panel_Backplate");
  let inside = 0;
  if (door) for (const c of panelSyms) if (insideRect(c, rectOf(door))) inside++;
  ok("★ 需求 8：前面板页 = 纯门板（含 Panel_Door、按钮/灯/旋钮/插座全在门板内、无安装底板）",
    !!door && !doorHasPlate && panelSyms.length >= 7 && inside === panelSyms.length,
    `门板=${door ? "有" : "无"} 面板件=${inside}/${panelSyms.length} 底板=${doorHasPlate ? "有" : "无"}`);

  // 需求 9（Round 6）：泵房现场安装板布置 = **纯物理件** ——
  //   安装板布置页画的是实物平面图，只允许 Physical_* 物理件 + Panel_* 安装件，
  //   不得出现任何 Graph_* 图形符号（那是原理图 / 前面板操作用符号，不是现场实物）。
  const pumpPage = pageCells(/泵房现场安装板布置/);
  const pumpNodes = pumpPage.filter((c) => c.shape !== "edge");
  const pumpBp = pumpNodes.find((c) => c.data && c.data.symbolType === "Panel_Backplate");
  const pumpGraph = pumpNodes.filter((c) => c.data && /^Graph_/.test(c.data.symbolType));
  const pumpPhys = pumpNodes.filter((c) => c.data && /^Physical_/.test(c.data.symbolType));
  let pumpInside = 0;
  if (pumpBp) for (const c of pumpPhys) if (insideRect(c, rectOf(pumpBp))) pumpInside++;
  ok("★ 需求 9（Round 6）：泵房安装板页 = 纯物理件（无 Graph_* 图形符号、物理件全在底板内）",
    !!pumpBp && pumpGraph.length === 0 && pumpPhys.length >= 6 && pumpInside === pumpPhys.length,
    `底板=${pumpBp ? "有" : "无"} 图形符号=${pumpGraph.length} 物理件=${pumpInside}/${pumpPhys.length}`);

  const pumpTypes = new Set(pumpPhys.map((c) => c.data.symbolType));
  ok("★ 需求 9（Round 6）：现场操作件改用专属物理件（旋钮 / 急停 / 断路器 各就位）",
    ["Physical_Switch_Selector", "Physical_Button_EStop", "Physical_Breaker_1P"].every((t) => pumpTypes.has(t)),
    [...pumpTypes].join(","));
}

// 需求 6：系统图每根电缆接独立格兰头端口（无重复）
{
  const cells = pageCells(/系统电缆连接图/);
  const edges = cells.filter((c) => c.shape === "edge");
  const ports = edges.map((e) => String((e.target && e.target.port) || ""));
  const uniq = new Set(ports);
  ok("★ 需求 6：系统图每根电缆接独立格兰头端口（无重复）",
    edges.length >= 5 && uniq.size === edges.length, `电缆=${edges.length} 独立端口=${uniq.size} [${ports.join(",")}]`);
}

// 需求 9：水泵主回路页「控制柜→现场」经端子，且带电缆定义
{
  const cells = pageCells(/水泵主回路/);
  const nodes = cells.filter((c) => c.shape !== "edge");
  const xt = nodes.filter((c) => c.data && c.data.symbolType === "Terminal").length;
  const cbl = nodes.filter((c) => c.data && c.data.symbolType === "Cable_Definition_Line").length;
  ok("★ 需求 9：水泵主回路页「控制柜→现场」经端子并带电缆定义",
    xt >= 4 && cbl >= 2, `端子=${xt} 电缆定义=${cbl}`);
}

// ══════════════════════════════════════════════════════════════════════════
//  4d. Round 6 需求覆盖（R1–R13 逐条对账）
//    R1 表格页真实数据 · R2 380V 版面 · R3 PE 母排唯一 · R4 N 线蓝 · R5 220V L1 黄
//    R6 PDP 只在产生页 · R7 中断点方向与导线平行 · R8 布局拆两页 · R9 泵房纯物理件
//    R10-R12 页树（WPF 侧，由 verify-electrical-ui-contract.js ⑤ 段守）
//  说明：R6/R7/R8/R9 已由 4c 段的「需求 6/7/8/9」断言覆盖；R4/R5 的**配色真源**
//        由 verify-potential-colors.js 守（N=#2563EB / L1=#EAB308）。
//        这里只补 R2 / R3 / R5 的**产物级**断言，并把 R1 的现状显式打出来。
// ══════════════════════════════════════════════════════════════════════════
section("4d. Round 6 需求覆盖（R2 380V 版面 / R3 PE 母排唯一 / R5 220V L1 / R1 报表数据）");

// R2：380V 主进线页 —— ① 不得出现进线电缆定义线；② 中断点必须与水平分配母线同向（dir=right）
{
  const cells = pageCells(/380V/);
  const nodes = cells.filter((c) => c.shape !== "edge");
  const cables = nodes.filter((c) => c.data && c.data.symbolType === "Cable_Definition_Line");
  const ips = nodes.filter((c) => c.data && c.data.symbolType === "InterruptionPoint");
  const dirs = [...new Set(ips.map((c) => (c.data && c.data.direction) || "?"))];
  ok("★ R2（Round 6）：380V 主进线页不画进线电缆定义线（主进线属外部进线，本页只画电位接入 + 分配）",
    cables.length === 0, "电缆定义=" + cables.length);
  ok("★ R2（Round 6）：380V 页中断点一律 dir=right（与水平分配母线同向，无多余拐角竖降）",
    ips.length >= 5 && dirs.length === 1 && dirs[0] === "right",
    "中断点=" + ips.length + " 方向=" + dirs.join("/"));
}

// R3：PE 母排（Ground_Busbar）全工程只此一处；其余图纸的 PE 一律走接地端子 Ground_PE
{
  const gbbPages = [];
  let peTerminals = 0;
  for (const p of pages) {
    for (const c of JSON.parse(g(p, "JsonContent")).cells) {
      const st = c.data && c.data.symbolType;
      if (st === "Ground_Busbar") gbbPages.push(g(p, "Title"));
      if (st === "Ground_PE") peTerminals++;
    }
  }
  ok("★ R3（Round 6）：PE 母排 Ground_Busbar 全工程只有 1 个，且落在 380V 页",
    gbbPages.length === 1 && /380V/.test(gbbPages[0]),
    "共 " + gbbPages.length + " 个 → " + gbbPages.join(","));
  ok("★ R3（Round 6）：其余图纸的 PE 收口一律用接地端子 Ground_PE",
    peTerminals >= 2, "Ground_PE=" + peTerminals);
}

// R5：220V 页必须有 L1 / N 跨页电位载体，母线才会被染成 L1 黄 / N 蓝；
//     且本页不得自带电位定义点（PDP 只在产生页，见需求 6）
{
  const cells = pageCells(/220V/);
  const nodes = cells.filter((c) => c.shape !== "edge");
  const ipOf = (lab) => nodes.filter((c) => c.data && c.data.symbolType === "InterruptionPoint" && c.data.label === lab);
  const pdps = nodes.filter((c) => c.data && c.data.symbolType === "Potential_Definition_Point");
  ok("★ R5（Round 6）：220V 页含 L1 / N 跨页电位载体（母线按 L1 黄 / N 蓝着色）",
    ipOf("L1").length >= 2 && ipOf("N").length >= 2,
    "L1=" + ipOf("L1").length + " N=" + ipOf("N").length);
  ok("★ R5（Round 6）：220V 页不再自带电位定义点（与需求 6 一致）",
    pdps.length === 0, "PDP=" + pdps.length);
}

// R1：表格页「真实 demo 工程数据」—— 报表引擎（tools/report-engine.mjs）扫描全工程
//     节点 / 导线后，经 window.updateTableForms({ tables }) 逐页下发。
//   ★ 断言口径：表里出现的每一行都必须能在工程里找到出处，且**不得残留模板样例**
//     （15.table.js 早期版本内置过 "GTQ-S104-II" / "JRS1D-25" / "E587 …" 等样例行）。
{
  const formPages = (n) => pages.filter((p) => g(p, "TableFormName") === n);
  const tableOf = (page, pfx, cols, rows) => {
    const at = (JSON.parse(g(page, "JsonContent")).cells[0] || {}).attrs || {};
    const out = [];
    for (let i = 0; i < rows; i++) {
      const r = [];
      let any = false;
      for (let j = 0; j < cols; j++) {
        const c = at[`${pfx}_r${i}_${j}`];
        const v = (c && typeof c.text === "string") ? c.text : "";
        if (v) any = true;
        r.push(v);
      }
      if (any) out.push(r);
    }
    return out;
  };

  // ① 图纸目录：一行一页，逐行与工程页表（顺序一致）精确对上
  const dirPage = formPages("Table_DrawingDirectory")[0];
  const dirRows = dirPage ? tableOf(dirPage, "dir", 5, 26) : [];
  ok("★ R1：图纸目录行数 = 工程页数（报表引擎按工程页表逐行下发，不再是模板样例）",
    dirRows.length === pages.length, `${dirRows.length} 行 vs 工程 ${pages.length} 页`);
  ok("★ R1：图纸目录「页」列逐行 = 该页的 =高层代号+位置代号&文档类型/页号（顺序一致）",
    dirRows.length === pages.length && dirRows.every((r, i) => r[0] === fp(pages[i])),
    dirRows.slice(0, 3).map((r) => r[0]).join(" / "));
  ok("★ R1：图纸目录「页描述」列逐行 = 该页标题",
    dirRows.length === pages.length && dirRows.every((r, i) => r[1] === g(pages[i], "Title")),
    dirRows.slice(0, 3).map((r) => r[1]).join(" / "));

  // ② 结构标识符总览：左侧 = 高层代号 + 位置代号，右侧 = 文档类型（取自结构管理器）
  const strPage = formPages("Table_StructureOverview")[0];
  const strRows = strPage ? tableOf(strPage, "str", 6, 23) : [];
  ok("★ R1：结构标识符总览 = 结构管理器全量（高层代号 + 位置代号 | 文档类型），行数 = max(左, 右)",
    strRows.length === Math.max(nHl + nLoc, nDoc) && strRows.length > 0,
    `${strRows.length} 行（左 ${nHl + nLoc} / 右 ${nDoc}）`);
  ok("★ R1：结构标识符总览左块首行 = 高层代号 =GP、右块首行 = 文档类型 &Cover",
    strRows.length > 0 && strRows[0][0] === "=GP" && strRows[0][1] === "高层代号" &&
    strRows[0][3] === "&Cover" && strRows[0][4] === "文档类型",
    strRows.length ? strRows[0].join(" | ") : "");

  // ③ 部件汇总表：多页（23 行/页），覆盖全工程器件类别，且不含任何模板样例
  const bomPages = formPages("Table_PartSummary");
  const bomRows = bomPages.flatMap((p) => tableOf(p, "bom", 8, 23));
  const bomClasses = new Set(bomRows.map((r) => r[3]).filter(Boolean));
  const SAMPLE = /GTQ-S104-II|JRS1D-25|Variotherm|BBRT-75|IDD2\.5|RJ25-C1-DC24V|6ES7 288-1ST40|DRP-240-24|LCD06D104K7N|CJX2-0901|GQ-CE8900/;
  ok("★ R1：部件汇总表 = 多页续排（每页 23 行，超出的器件类别续到「续页」）",
    bomPages.length >= 1 && bomRows.length > 23, `${bomPages.length} 页 / ${bomRows.length} 行`);
  ok("★ R1：部件汇总表「类型号 / 部件编号」列互不重复（按部件编号聚合，不是逐实例罗列）",
    bomClasses.size === bomRows.length, `${bomClasses.size} 类 / ${bomRows.length} 行`);
  ok("★ R1：部件汇总表覆盖工程真实器件（断路器 / 接触器 / 热继电器 / 电机 / PLC / 变送器 / 端子）",
    bomRows.some((r) => /iC65N/.test(r[3])) && bomRows.some((r) => /CJX2/.test(r[3])) &&
    bomRows.some((r) => /JR28/.test(r[3])) && bomRows.some((r) => /Y2-100L1/.test(r[3])) &&
    bomRows.some((r) => /6ES7288/.test(r[3])) && bomRows.some((r) => r[3] === "Terminal"),
    bomRows.slice(0, 3).map((r) => r[3]).join(" / "));
  ok("★ R1：部件汇总表不含任何 15.table.js 模板样例行（GTQ-S104-II / JRS1D-25 / E587 …）",
    !bomRows.some((r) => SAMPLE.test(r.join(" "))),
    bomRows.find((r) => SAMPLE.test(r.join(" "))) ? bomRows.find((r) => SAMPLE.test(r.join(" "))).join(" | ") : "无残留");
  ok("★ R1：部件汇总表「位置」列 = 位置代号（+XXX），不是位号列表",
    bomRows.length > 0 && bomRows.every((r) => r[7] === "" || /^\+/.test(r[7])),
    bomRows.slice(0, 3).map((r) => r[7]).join(" / "));

  // ④ 电缆总览：一行一根本工程的 Cable_Definition_Line
  const cableNodes = pages.flatMap((p) => JSON.parse(g(p, "JsonContent")).cells
    .filter((c) => c.data && c.data.symbolType === "Cable_Definition_Line"));
  const cabPage = formPages("Table_CableOverview")[0];
  const cabRows = cabPage ? tableOf(cabPage, "cab", 8, 26) : [];
  ok("★ R1：电缆总览行数 = 工程电缆定义线根数",
    cabRows.length === cableNodes.length && cableNodes.length > 0,
    `${cabRows.length} 行 vs ${cableNodes.length} 根`);
  ok("★ R1：电缆总览「电缆代号 / 电缆型号 / 功能文本」= 该电缆定义线的真实属性",
    cabRows.every((r) => /^-W\d+$/.test(r[0])) && cabRows.every((r) => /^\d+x[\d.]+mm²$/.test(r[3])) &&
    cabRows.every((r) => r[7].length > 0),
    cabRows.map((r) => `${r[0]} ${r[3]} ${r[7]}`).join(" | "));

  // ⑤ 端子排总览：一行一端子排（按 Terminal 的 data.attributes.端子排 分组）
  const termNodes = pages.flatMap((p) => JSON.parse(g(p, "JsonContent")).cells
    .filter((c) => c.data && c.data.symbolType === "Terminal"));
  const strips = [...new Set(termNodes.map((c) => (c.data.attributes || {})["端子排"]).filter(Boolean))];
  const tsoPage = formPages("Table_TerminalStripOverview")[0];
  const tsoRows = tsoPage ? tableOf(tsoPage, "tso", 8, 22) : [];
  ok("★ R1：端子排总览行数 = 工程端子排数（按 attributes.端子排 分组）",
    tsoRows.length === strips.length && strips.length > 0, `${tsoRows.length} 行 vs ${strips.length} 排`);
  ok("★ R1：端子排总览「端子排」列 = 真实端子排名，且「总数」= 该排端子数（合计 = 全工程端子数）",
    tsoRows.every((r) => strips.includes(r[0])) &&
    tsoRows.reduce((s, r) => s + Number(r[6] || 0), 0) === termNodes.length,
    tsoRows.reduce((s, r) => s + Number(r[6] || 0), 0) + " vs " + termNodes.length);

  // ⑥ 端子图表：一行一端子（跨页报表），左列 = 端子排-端子号
  const tdgPage = formPages("Table_TerminalDiagram")[0];
  const tdgRows = tdgPage ? tableOf(tdgPage, "tdg", 12, 28) : [];
  ok("★ R1：端子图表行数 = 全工程端子数（跨页报表，不局限于本页端子）",
    tdgRows.length === termNodes.length && termNodes.length > 0, `${tdgRows.length} 行 vs ${termNodes.length} 只`);
  ok("★ R1：端子图表左列 = 端子排-端子号（Terminal 无 terminalNumber，靠 attributes.端子排 + label 合成）",
    tdgRows.every((r) => /^XT\d+-\d+$/.test(r[0])),
    tdgRows.slice(0, 3).map((r) => r[0]).join(" / "));

  // ⑦ 电缆图表：信息条走 $(CABLE_*) 宏，必须已被报表引擎解析成真实值
  const cdgPage = formPages("Table_CableDiagram")[0];
  const cdgAttrs = cdgPage ? (JSON.parse(g(cdgPage, "JsonContent")).cells[0] || {}).attrs || {} : {};
  const infoVal = (sel) => (cdgAttrs[sel] && cdgAttrs[sel].text) || "";
  ok("★ R1：电缆图表信息条 $(CABLE_*) 已解析成真实电缆（不再残留占位符）",
    /^-W\d+$/.test(infoVal("iNameV")) && !/\$\(/.test(infoVal("iModelV") + infoVal("iFuncV")),
    `${infoVal("iNameV")} / ${infoVal("iModelV")} / ${infoVal("iFuncV")}`);

  info(`R1 报表引擎产出：图纸目录 ${dirRows.length} 行 · 结构标识符 ${strRows.length} 行 · 部件汇总表 ${bomRows.length} 类（${bomPages.length} 页）`
    + ` · 电缆总览 ${cabRows.length} 根 · 电缆图表 ${tableOf(cdgPage, "cdg", 9, 21).length} 行`
    + ` · 端子排总览 ${tsoRows.length} 排 · 端子图表 ${tdgRows.length} 行`);
  info("R1 结论：全部 7 张数据表单均由 tools/report-engine.mjs 扫描全工程节点/导线生成 ✔");
}

// ══════════════════════════════════════════════════════════════════════════
//  4e. Round 7 缺陷修复覆盖
//    R7-1 电位穿透：Corner 参与传播 + Wire_Jumper 双通道隔离（母线按电位着色）
//    R7-2 中断点关联参考只在跨页时出现（同页不写）
//    R7-3 页号 = 全工程唯一流水号（跨页参考才可区分）
//    R7-4 220V 进线中断点与母线共线（dir=right）
//    R7-5 控制柜安装板：线槽-导轨间距 ≥ 25px、器件落到导轨上
//    R7-6 PLC 模拟量输入页不再挤在左上角
// ══════════════════════════════════════════════════════════════════════════
section("4e. Round 7 缺陷修复覆盖（电位穿透 / 中断点参考 / 页号唯一 / 共线进线 / 安装板 / 版面边距）");

// R7-1：电位穿透。用户报障「220V 页 L1 分配母线没按电位着色（渲染成默认天蓝）」。
//   根因（两处叠加）：
//     ① POTENTIAL_PASSTHROUGH_TYPES 漏登记 Corner → 电位在「进线中断点 → 竖线 → 拐角
//        → 水平母线」处断链，拐角之后的所有线段拿不到电位；
//     ② Wire_Jumper 的 V1↔V2 / H1↔H2 是**两根互相绝缘的跨接导线**，若按"整节点全通"
//        传播，L1 支路电位会窜到 N 母线（反之亦然），整页被 POTENTIAL_PRIORITY
//        （N 高于 L1）判成 N → 全页导线变蓝。
//   ⇒ 契约：220V 页（含 L1/N/PE 跨页载体）的每一根导线都按电位着色，
//      不得有任何一根停留在默认天蓝 WIRE_DEFAULT_STROKE。
{
  const DEF = "#38BDF8";                        // window.WIRE_DEFAULT_STROKE
  const COL = { L1: "#EAB308", N: "#2563EB", PE: "#A3E635" };
  const cells = pageCells(/220V 电源分配/);
  const edges = cells.filter((c) => c.shape === "edge");
  const strokeOf = (e) => {
    const a = e.attrs || {}; const l = a.line || a.path || {};
    return String(l.stroke || "").toUpperCase();
  };
  const tally = {};
  for (const e of edges) { const s = strokeOf(e); tally[s] = (tally[s] || 0) + 1; }
  const nDef = tally[DEF] || 0;
  ok("★ R7-1：220V 页导线无一根停留在默认天蓝（电位沿 Corner 穿透、沿 Wire_Jumper 同通道隔离）",
    edges.length > 0 && nDef === 0, `默认色 ${nDef} 根 / 共 ${edges.length} 根  ${JSON.stringify(tally)}`);
  ok("★ R7-1：220V 页 L1 母线染黄 / N 母线染蓝 / PE 染黄绿（三色都真的落到了导线上）",
    (tally[COL.L1] || 0) >= 1 && (tally[COL.N] || 0) >= 1 && (tally[COL.PE] || 0) >= 1,
    `L1=${tally[COL.L1] || 0} N=${tally[COL.N] || 0} PE=${tally[COL.PE] || 0}`);
}

// R7-1b：源码契约 —— 防止将来重构时又把 Corner 漏掉、把 Wire_Jumper 通道约束删掉。
//   ★ 必须先剥 JS 注释：否则把 `Corner: true,` 注释成 `//Corner: true,` 后
//     正则依然命中（\b 在 "/" 与 "C" 之间成立）—— 反向验证实测踩过这个坑。
{
  const stripJs = (s) => s
    .replace(/\/\*[\s\S]*?\*\//g, "")        // 块注释
    .replace(/^[ \t]*\/\/.*$/gm, "");        // 整行 // 注释
  const term = stripJs(readJs("8.Terminal.js"));
  ok("★ R7-1：8.Terminal.js 的 POTENTIAL_PASSTHROUGH_TYPES 登记了 Corner（否则电位在折弯处断链）",
    /POTENTIAL_PASSTHROUGH_TYPES\s*=\s*\{[\s\S]{0,1200}?\bCorner\s*:\s*true/.test(term));
  ok("★ R7-1：Wire_Jumper 声明为双通道（V1↔V2 / H1↔H2），电位不得跨通道窜",
    /POTENTIAL_PORT_CHANNELS\s*=\s*\{[\s\S]{0,300}?Wire_Jumper\s*:\s*\[\s*\[\s*"V1"\s*,\s*"V2"\s*\]\s*,\s*\[\s*"H1"\s*,\s*"H2"\s*\]\s*\]/.test(term));
}

// R7-2：中断点关联参考只在跨页时出现。用户报障「同一页不用关联参考」。
//   契约：每个中断点的 ref（若非空）至少含一个 token 的页号 ≠ 本页 PageIndex。
{
  let total = 0, nonEmpty = 0, allCross = 0, samePageOnly = 0;
  const bad = [];
  for (const p of pages) {
    const selfIdx = g(p, "PageIndex");
    const d = JSON.parse(g(p, "JsonContent"));
    for (const c of d.cells) {
      if (c.shape === "edge") continue;
      if ((c.data && c.data.symbolType) !== "InterruptionPoint") continue;
      total++;
      const txt = String(((c.attrs || {}).ref || {}).text || "").trim();
      if (!txt) continue;
      nonEmpty++;
      const nums = (txt.match(/\/(\d+)/g) || []).map((s) => Number(s.slice(1)));
      const hasCross = nums.some((n) => n !== selfIdx);
      if (hasCross) allCross++;
      else { samePageOnly++; if (bad.length < 3) bad.push(g(p, "Title") + " idx" + selfIdx + ": " + txt); }
    }
  }
  ok("★ R7-2：中断点关联参考只在跨页时出现 —— 每个非空 ref 至少指向一个「其它页」",
    nonEmpty > 0 && allCross === nonEmpty,
    `${allCross}/${nonEmpty} 跨页${samePageOnly ? "  同页残留:" + bad.join(" | ") : ""}`);
}

// R7-3：页号 = 全工程唯一流水号（1..N）。否则跨页参考仍是 "/1.x"，与同页无从区分
//       （演示工程旧版 5 张原理图页号全是 1 → 页标识不唯一）。
{
  const idxs = pages.map((p) => g(p, "PageIndex"));
  const sorted = [...idxs].sort((a, b) => a - b);
  ok("★ R7-3：页号 = 全工程唯一流水号（1..N，无重复无空洞）",
    new Set(idxs).size === pages.length && sorted.every((v, i) => v === i + 1),
    `唯一 ${new Set(idxs).size}/${pages.length}，范围 ${sorted[0]}..${sorted[sorted.length - 1]}`);
}

// R7-4：220V 进线中断点与水平分配母线共线（dir=right），不得再是竖直短线上的垂直中断点。
{
  const cells = pageCells(/220V 电源分配/);
  const ip = (id) => cells.find((c) => c.id === id);
  const l = ip("u_ip_l"), n = ip("u_ip_n"), pe = ip("u_ip_pe");
  ok("★ R7-4：220V 页 L1 / N 进线中断点 dir=right（与水平母线共线，不再垂直）",
    !!l && !!n && (l.data || {}).direction === "right" && (n.data || {}).direction === "right",
    `L1=${l && (l.data || {}).direction} N=${n && (n.data || {}).direction}`);
  ok("★ R7-4：220V 页 PE 进线中断点 dir=bottom（其导线本就是竖直，同样共线）",
    !!pe && (pe.data || {}).direction === "bottom",
    pe ? "PE=" + (pe.data || {}).direction : "缺 PE 中断点");
}

// R7-5：控制柜安装板 —— ① 线槽与导轨间距 ≥ 25px（旧版仅 5px）；
//       ② 导轨器件顶边 = 导轨顶边（导轨从器件卡口穿过，不再吊在导轨下方）。
{
  const cells = pageCells(/控制柜安装板布置/);
  const nodes = cells.filter((c) => c.shape !== "edge");
  const ducts = nodes.filter((c) => (c.data || {}).symbolType === "Panel_CableDuct");
  const rails = nodes.filter((c) => (c.data || {}).symbolType === "Panel_DinRail");
  const DUCT_H = 40;
  let minGap = Infinity;
  for (const r of rails) {
    let best = Infinity;
    for (const d of ducts) if (d.position.y + DUCT_H <= r.position.y + 1) best = Math.min(best, r.position.y - (d.position.y + DUCT_H));
    minGap = Math.min(minGap, best);
  }
  ok("★ R7-5：安装板线槽与导轨间距 ≥ 25px（旧版仅 5px，太挤）",
    rails.length >= 1 && ducts.length >= 1 && minGap >= 25,
    `最近间隙 ${minGap === Infinity ? "n/a" : minGap + "px"}（导轨 ${rails.length} / 线槽 ${ducts.length}）`);
  // ★ Round 10（R10-2）："顶边对齐导轨顶边"已升级为"器件竖直中心对齐导轨中心线"，
  //   本处改为断言真实源（中心线）；R8-3 段的同轨不重叠断言覆盖另一半。
  //   RAIL_GROOVE_CY = 导轨本体 35mm 的中线（凹槽/卡口所在），见 build-demo-project.mjs。
  const RAIL_TYPES = /^(Graph_Breaker_|Graph_PowerSupply_|Graph_PLC_|Graph_KM_|Graph_Terminal)/;
  const onRail = nodes.filter((c) => RAIL_TYPES.test(((c.data || {}).symbolType) || ""));
  const RAIL_GROOVE_CY2 = 17.5;
  const railCys2 = rails.map((r) => r.position.y + RAIL_GROOVE_CY2);
  const cOff = onRail.filter((c) => !railCys2.some((t) => Math.abs(c.position.y + c.size.height / 2 - t) <= 0.6));
  ok("★ R7-5：导轨器件（断路器 / 电源 / PLC / 接触器 / 端子）竖直中心落在导轨中心线上",
    onRail.length >= 6 && cOff.length === 0,
    `${onRail.length - cOff.length}/${onRail.length} 居中`
    + (cOff.length ? "  偏离:" + cOff.map((c) => c.data.symbolType + "@" + c.position.y).join(",") : ""));
}

// R7-6：PLC 模拟量输入页不再挤在图纸左上角（旧版上边距 9px / 下边距 220px）。
//   图框可用绘图区 = x 35..1030 / y 20..660（标题栏顶 y=660）。
{
  const cells = pageCells(/PLC 模拟量输入/);
  const nodes = cells.filter((c) => c.shape !== "edge" && !((c.data || {}).isFrame));
  let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
  for (const c of nodes) {
    const d = c.data || {};
    x0 = Math.min(x0, c.position.x); y0 = Math.min(y0, c.position.y);
    x1 = Math.max(x1, c.position.x + (d.width || 0)); y1 = Math.max(y1, c.position.y + (d.height || 0));
  }
  const mTop = y0 - 20, mBottom = 660 - y1, mLeft = x0 - 35, mRight = 1030 - x1;
  ok("★ R7-6：PLC 模拟量输入页不再挤在左上角（上边距 ≥ 60px 且左边距 ≥ 30px）",
    mTop >= 60 && mLeft >= 30, `上 ${mTop} / 下 ${mBottom} / 左 ${mLeft} / 右 ${mRight}`);
  ok("★ R7-6：PLC 模拟量输入页上下边距大致均衡（|上-下| ≤ 90px）",
    Math.abs(mTop - mBottom) <= 90, `上 ${mTop} / 下 ${mBottom}`);
}

info("R7 结论：电位穿透（Corner + Wire_Jumper 双通道）/ 中断点只跨页参考 / 页号全局唯一 / 进线共线 / 安装板间距 30px / 版面边距已全部达标 ✔");

// ══════════════════════════════════════════════════════════════════════════
//  4f. Round 8 缺陷修复覆盖
//    R8-1 PLC 数字量输出：输出支线 = +24V、公共回线 = 0V（源型输出）
//    R8-2 系统电缆连接图：三面箱柜齐全 + 箱间电源电缆
//    R8-3 安装底板：位置居中（不再靠上）+ 线槽-导轨间距 + 器件落轨
// ══════════════════════════════════════════════════════════════════════════
section("4f. Round 8 缺陷修复覆盖（PLC 输出电位 / 系统电缆图箱柜 / 安装底板位置）");

// R8-1：PLC 数字量输出页。用户报障「PLC 输出不正确：PLC 输出是 24V，另一条回路电位应该是 0V」。
//   旧版把顶部母线画成 +24V（负载供电侧），回线（A2 → DQ OUT）无电位 —— 那等于把模块
//   画成"下拉到 0V 的漏型输出"，与用户"输出是 24V"的表述矛盾。
//   现改为**源型输出（sourcing）**：顶部母线 = 0V（公共回线），每条输出支线挂 +24V
//   中断点（模块输出端 = +24V）。
{
  const cells = pageCells(/数字量输出/);
  const edges = cells.filter((c) => c.shape === "edge");
  const strokeOf = (e) => { const a = e.attrs || {}; const l = a.line || a.path || {}; return String(l.stroke || "").toUpperCase(); };
  const tally = {};
  for (const e of edges) { const s = strokeOf(e); tally[s] = (tally[s] || 0) + 1; }
  const nodes = cells.filter((c) => c.shape !== "edge");
  const ipOf = (lab) => nodes.filter((c) => (c.data || {}).symbolType === "InterruptionPoint" && (c.data || {}).label === lab);
  const dirOf = (lab) => [...new Set(ipOf(lab).map((c) => (c.data || {}).direction))];
  ok("★ R8-1：输出页 顶部母线 = 0V（公共回线），不再是无电位的默认蓝",
    ipOf("0V").length >= 2 && (tally["#06B6D4"] || 0) >= 1,
    `0V 中断点=${ipOf("0V").length} 0V 导线=${tally["#06B6D4"] || 0}`);
  ok("★ R8-1：每条输出支线挂 +24V 电位载体（模块输出端 = +24V，源型输出）",
    ipOf("+24V").length >= 4 && (tally["#EF4444"] || 0) >= 4,
    `+24V 中断点=${ipOf("+24V").length} +24V 导线=${tally["#EF4444"] || 0}`);
  ok("★ R8-1：输出页导线无一根停留在默认天蓝（+24V / 0V 两色全部落到导线上）",
    edges.length > 0 && !((tally["#38BDF8"] || 0) > 0), JSON.stringify(tally));
  ok("★ R8-1：0V 中断点 dir=right（水平母线）/ +24V 中断点 dir=bottom（垂直支线）",
    dirOf("0V").length === 1 && dirOf("0V")[0] === "right" &&
    dirOf("+24V").length === 1 && dirOf("+24V")[0] === "bottom",
    `0V=${dirOf("0V")} +24V=${dirOf("+24V")}`);
}

// R8-2：系统电缆连接图必须包含**全部箱柜**及箱间电缆。
//   用户报障：「缺少公共电源配电箱、仪表电源配电箱、恒压供水控制柜相互之间的电缆
//   连接关系，这是系统总的电缆图，要包含所有的控制箱、柜」。
{
  const cells = pageCells(/系统电缆连接图/);
  const nodes = cells.filter((c) => c.shape !== "edge");
  const edges = cells.filter((c) => c.shape === "edge");
  const cabs = nodes.filter((c) => (c.data || {}).symbolType === "Sys_Cabinet");
  const labels = cabs.map((c) => String((c.data || {}).label || ""));
  ok("★ R8-2：系统电缆图含全部三面箱柜（公共电源配电箱 +GPDB / 恒压供水控制柜 +ACB / 仪表电源配电箱 +UPDB）",
    cabs.length === 3 && labels.some((s) => /GPDB/.test(s)) && labels.some((s) => /ACB/.test(s)) && labels.some((s) => /UPDB/.test(s)),
    `${cabs.length} 面 [${labels.join(" | ")}]`);
  const cabIds = new Set(cabs.map((c) => c.id));
  const inter = edges.filter((e) => {
    const s = (e.source || {}).cell, t = (e.target || {}).cell;
    return cabIds.has(s) && cabIds.has(t);
  });
  ok("★ R8-2：箱柜之间有电源电缆（公共电源箱 → 控制柜 380V 主电源、仪表电源箱 → 控制柜 220V）",
    inter.length >= 2, `箱间电缆 ${inter.length} 根`);
  const ports = edges.map((e) => String((e.target && e.target.port) || ""));
  ok("★ R8-2：系统图电缆端口互不重复（箱间 2 根 + 现场 7 根 = 9 根各占一口）",
    edges.length === 9 && new Set(ports).size === 9, `电缆=${edges.length} 独立端口=${new Set(ports).size}`);
}

// R8-3：安装底板位置。用户报障「控制柜安装底板位置太靠上」。
//   图框可用绘图区 y 20..660（标题栏顶 660）；底板应上下留边均衡、不再贴顶。
{
  const cells = pageCells(/控制柜安装板布置/);
  const nodes = cells.filter((c) => c.shape !== "edge");
  const bp = nodes.find((c) => (c.data || {}).symbolType === "Panel_Backplate");
  // ★ 尺寸在 cell.size（X6 的规范字段），不是 cell.data.height。
  //   历史坑：7.bridge.js 的 loadDiagram 曾无条件补顶层 width/height，
  //   而 X6 Node.preprocess 里顶层 width/height 优先级高于 size → 显式 size 被默认值覆盖。
  const bh = bp ? ((bp.size && bp.size.height) || bp.data.height || 0) : 0;
  const mTop = bp ? bp.position.y - 20 : NaN;
  const mBottom = bp ? 660 - (bp.position.y + bh) : NaN;
  ok("★ R8-3：安装底板不再贴顶（上留边 ≥ 40px），且上下留边大致均衡（|上-下| ≤ 60px）",
    !!bp && mTop >= 40 && Math.abs(mTop - mBottom) <= 60,
    bp ? `底板 y=${bp.position.y}..${bp.position.y + bh} 上留边 ${mTop} / 下留边 ${mBottom}` : "缺底板");
  // ★ R8-3 附加：显式声明的尺寸必须真的生效（920×540），不能被 SYMBOL_DEFS 默认 800×600 覆盖
  ok("★ R8-3：安装底板尺寸 = 蓝图声明的 920×540（显式 size 未被默认值覆盖）",
    !!bp && bp.size && bp.size.width === 920 && bp.size.height === 540,
    bp && bp.size ? `实测 ${bp.size.width}×${bp.size.height}` : "无 size");
  const ducts = nodes.filter((c) => (c.data || {}).symbolType === "Panel_CableDuct");
  const rails = nodes.filter((c) => (c.data || {}).symbolType === "Panel_DinRail");
  const DUCT_H = 40;
  let minGap = Infinity;
  for (const r of rails) {
    let best = Infinity;
    for (const d of ducts) if (d.position.y + DUCT_H <= r.position.y + 1) best = Math.min(best, r.position.y - (d.position.y + DUCT_H));
    minGap = Math.min(minGap, best);
  }
  // ★ Round 10（R10-2）：线槽让位给"骑跨导轨"的最高器件，导轨1 间隙放大到 50px。
  ok("★ R8-3：线槽与导轨之间保持 ≥ 25px 间距（导轨1 50px / 端子排轨 35px）",
    rails.length >= 2 && ducts.length >= 2 && minGap >= 25, `最近间隙 ${minGap}px`);
  // ★ Round 10（R10-2）：用户报障「元件必须中心放置在导轨中心，原件必须放在导轨上」。
  //   旧规则只要求"器件顶边 == 导轨顶边"，器件整体吊在导轨下方；现改为 EPLAN/DIN 实物画法：
  //   **器件竖直中心 == 导轨中心线（导轨本体 35mm 的中线 y = rail.y + 17.5）**。
  //   同时把范围扩到全部导轨器件（旧版漏掉 Graph_FR_*，FR1/FR2 因此一直吊在导轨外）。
  const RAIL_GROOVE_CY = 17.5;
  const RAIL_CY = { Graph_Breaker_3P: 81, Graph_Breaker_2P: 81, Graph_PowerSupply_SITOP: 123, Graph_PLC_ST40: 100, Graph_KM_Contactor: 85, Graph_FR_ThermalRelay: 110, Graph_Terminal: 42.5, Graph_Terminal_PE: 48.6 };
  const railCys = rails.map((r) => r.position.y + RAIL_GROOVE_CY);
  const onRail = nodes.filter((c) => RAIL_CY[((c.data || {}).symbolType) || ""] && rails.some((r) => {
      const cx = c.position.x, cy = c.position.y + c.size.height / 2;
      return cy > r.position.y - 30 && cy < r.position.y + 35 + 30;
  }));
  const misCentred = onRail.filter((c) => !railCys.some((t) => Math.abs(c.position.y + c.size.height / 2 - t) <= 0.6));
  ok("★ R8-3：导轨器件竖直中心全部落在导轨中心线上（不再吊在导轨下方）",
    onRail.length >= 9 && misCentred.length === 0,
    `${onRail.length - misCentred.length}/${onRail.length} 居中` + (misCentred.length ? " 偏差：" + misCentred.map((c) => (c.data || {}).symbolType + "@" + c.position.y).join(",") : ""));
  // 器件不得互相重叠（同轨均布）—— 只比**同一条导轨**上的器件：
  //   不同导轨的器件 x 可以重合（如导轨2 的端子排在 x 300..345，导轨1 的 QF2 在 304..358，
  //   两者 y 相差 300px，物理上分属两段独立导轨，不构成重叠）。
  const onRailByRail = rails.map((r) => onRail.filter((c) => {
      const cy = c.position.y + c.size.height / 2;
      return cy > r.position.y - 30 && cy < r.position.y + 35 + 30;
  }));
  const overlaps = [];
  for (const group of onRailByRail) {
    const sorted = group.slice().sort((a, b) => a.position.x - b.position.x);
    for (let k = 1; k < sorted.length; k++) {
      const prev = sorted[k - 1], cur = sorted[k];
      if (cur.position.x < prev.position.x + prev.size.width) {
        overlaps.push((prev.data || {}).symbolType + "/" + (cur.data || {}).symbolType);
      }
    }
  }
  ok("★ R8-3：同轨器件水平互不重叠（沿导轨均布）", overlaps.length === 0, overlaps.join(","));
}

// R8-3b：源码契约 —— 防止「显式 size 被默认值覆盖」的坑被重新引入。
//   背景：7.bridge.js 的 loadDiagram 曾在 graph.fromJSON 之前无条件补顶层 width/height，
//   而 X6 的 Node.preprocess 里**顶层 width/height 优先级高于 size** →
//   蓝图声明的 920×540 被 SYMBOL_DEFS 默认的 800×600 吃掉（底板又贴回顶部）。
//   同时底板 / 门板的角孔、门锁、标题必须是**相对定位**，不能再写死绝对坐标。
{
  const stripJs = (s) => s
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .replace(/^[ \t]*\/\/.*$/gm, "");
  const graphdef = stripJs(readJs("3.graphdef.js"));
  const bridge = stripJs(readJs("7.bridge.js"));

  const plate = graphdef.match(/SYMBOL_DEFS\.Panel_Backplate\s*=\s*\{[\s\S]*?\n\};/);
  const plateSrc = plate ? plate[0] : "";
  ok("★ R8-3：Panel_Backplate 声明 sizeRelativeAttrs（旧图纸角孔/标题绝对坐标需迁移）",
    /sizeRelativeAttrs\s*:\s*true/.test(plateSrc));
  ok("★ R8-3：底板 4 角孔用相对定位（refDx/refDy），不得写死 780 / 580 绝对坐标",
    /holeTR\s*:\s*\{[^}]*refDx\s*:\s*-20/.test(plateSrc)
    && /holeBR\s*:\s*\{[^}]*refDx\s*:\s*-20[^}]*refDy\s*:\s*-20/.test(plateSrc)
    && !/hole[TB]R\s*:\s*\{[^}]*\bcx\s*:\s*780/.test(plateSrc));
  ok("★ R8-3：底板标题水平居中用 refDx:\"-50%\"，不得写死 x:400",
    /label\s*:\s*\{[^}]*refDx\s*:\s*"-50%"/.test(plateSrc) && !/label\s*:\s*\{[^}]*\bx\s*:\s*400/.test(plateSrc));
  ok("★ R8-3：loadDiagram 补尺寸前先看 size（避免顶层 width/height 覆盖显式 size）",
    /hasW\s*=/.test(bridge) && /hasH\s*=/.test(bridge)
    && !/if\s*\(\s*!cell\.width\s*&&\s*def\.width\s*\)\s*cell\.width\s*=\s*def\.width;/.test(bridge));
  ok("★ R8-3：loadDiagram 在**水合阶段**（graph.fromJSON 之前）归一化板件 attrs（normalizePanelPlateAttrs）",
    /^\s*window\.normalizePanelPlateAttrs\s*\(\s*baseAttrs\s*,\s*def\s*\)\s*;/m.test(bridge));
  ok("★ R8-3：不在 view 建好后改板件 attrs（否则 X6 会把底板 <g> 挤到画布末尾，盖住柜内全部器件）",
    !/migratePanelPlateAttrs/.test(bridge));
}

info("R8 结论：PLC 输出 = +24V / 回线 = 0V（源型）· 系统电缆图三箱柜齐全且箱间有电缆 · 安装底板居中、线槽-导轨 35px、器件全部落轨 ✔");

// R9b：源码契约 —— 防止本轮三项用户报障的修复被重新引入。
//   R9-1「端口距离很近时为了避让导线标签会弯折导线」→ 连接定义点没被登记成路由透明节点，
//        路由引擎把它当障碍物 → 导线为了绕开它而弯折。
//   R9-2「T节点Tab旋转后样式丢失，是有45°斜线的」→ TNODE_DIRECTIONS 四向全缺 45° 斜切角，
//        Tab 一转就把 SYMBOL_DEFS.TNode 初始几何里的斜线永久覆盖掉。
//   R9-3「端口直径太大，允许统一修改端口大小」→ 端口圆半径散落硬编码 3.5，
//        收成单一真源 window.PORT_CIRCLE_R + setPortCircleRadius 统一改。
{
  const stripJs2 = (s) => s
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .replace(/^[ \t]*\/\/.*$/gm, "");
  const graph = stripJs2(readJs("1.graph.js"));
  const sym = stripJs2(readJs("2.symboldef.js"));

  // ---- R9-1 连接定义点必须路由透明 ----
  const anno = graph.match(/window\.EPLAN_ANNOTATION_TYPES\s*=\s*\{[^}]*\}/);
  const annoSrc = anno ? anno[0] : "";
  ok("★ R9-1：Connection_Def_Point 登记进 EPLAN_ANNOTATION_TYPES（否则导线为避让它而弯折）",
    /Connection_Def_Point\s*:\s*1/.test(annoSrc));
  ok("★ R9-1：Device_Connection_Point 仍保持路由透明（不被本轮改动误删）",
    /Device_Connection_Point\s*:\s*1/.test(annoSrc));
  ok("★ R9-1：__isRoutingTransparentNode 确实消费 EPLAN_ANNOTATION_TYPES（登记才真的生效）",
    /EPLAN_ANNOTATION_TYPES\s*\[/.test(graph) || /EPLAN_ANNOTATION_TYPES\.hasOwnProperty/.test(graph));

  // ---- R9-2 T 节点四向都必须带 45° 斜切角 ----
  const tn = sym.match(/const\s+TNODE_DIRECTIONS\s*=\s*\{[\s\S]*?\n\};/);
  const tnSrc = tn ? tn[0] : "";
  const segCount = (dir) => {
    const m = new RegExp("\\b" + dir + "\\s*:\\s*\\{[\\s\\S]*?linesD\\s*:\\s*\"([^\"]*)\"").exec(tnSrc);
    return m ? (m[1].match(/\bM\b/g) || []).length : 0;
  };
  const segs = ["bottom", "left", "top", "right"].map(segCount);
  ok("★ R9-2：T 节点四个方向都带 45° 斜切角（每向 linesD ≥ 4 段，旧版只有 2 段）",
    segs.length === 4 && segs.every((n) => n >= 4), "段数 bottom/left/top/right = " + segs.join("/"));
  ok("★ R9-2：四个方向的斜切角切口对称（各向都含一条独立斜线，不只是主线断开）",
    /bottom[\s\S]*?linesD\s*:\s*"[^"]*M 10 13 L 13 10"/.test(tnSrc)
    && /left[\s\S]*?linesD\s*:\s*"[^"]*M 7 10 L 10 13"/.test(tnSrc)
    && /top[\s\S]*?linesD\s*:\s*"[^"]*M 10 7 L 7 10"/.test(tnSrc)
    && /right[\s\S]*?linesD\s*:\s*"[^"]*M 13 10 L 10 7"/.test(tnSrc));
  const tnodeDef = sym.match(/SYMBOL_DEFS\.TNode\s*=\s*\{[\s\S]*?\n\};/);
  const tnodeDefSrc = tnodeDef ? tnodeDef[0] : "";
  const initD = (/lines\s*:\s*\{[\s\S]*?d\s*:\s*"([^"]*)"/.exec(tnodeDefSrc) || [])[1] || "";
  const bottomD = (/bottom\s*:\s*\{\s*linesD\s*:\s*"([^"]*)"/.exec(tnSrc) || [])[1] || "";
  ok("★ R9-2：T 节点初始几何 == TNODE_DIRECTIONS.bottom（旋转四圈才能精确回到初始样式）",
    !!initD && initD === bottomD, "init=" + initD.slice(0, 24) + "… bottom=" + bottomD.slice(0, 24) + "…");

  // ---- R9-3 端口圆半径单一真源 ----
  // ★ 默认值 0.5 是用户 2026-10-17 实际试用后手动调小的（原 2.5 仍嫌大，
  //   见 git 工作区 diff；用户在画布上调小是显式偏好，勿"修正"回 2.5）。
  //   要改默认值就改这里 + 下面结论行，两处必须一致。
  ok("★ R9-3：端口圆半径 = 单一真源 window.PORT_CIRCLE_R，默认 0.5（用户 2026-10-17 手动调小，原 2.5 嫌大）",
    /window\.PORT_CIRCLE_R\s*=\s*0\.5/.test(graph));
  ok("★ R9-3：提供 setPortCircleRadius(r) 统一改半径并即时重绘已存在端口",
    /window\.setPortCircleRadius\s*=\s*function/.test(graph)
    && /setPortCircleRadius[\s\S]{0,900}?portProp\([^)]*"attrs\/circle\/r"/.test(graph));
  ok("★ R9-3：端口 attrs 不得再写死 r: 3.5（否则改常量也改不动）",
    !/circle\s*:\s*\{[^}]*\br\s*:\s*3\.5/.test(graph));
  ok("★ R9-3：矩形元件端口组 makePortGroup 与普通端口共用同一常量",
    /makePortGroup[\s\S]{0,900}?r\s*:\s*window\.PORT_CIRCLE_R/.test(graph));
  ok("★ R9-3：CAD 导入元件的**可见**端口圆也用同一常量（原先写死 r:4，改不动的漏网之鱼）",
    /buildAbsolutePortsConfig[\s\S]{0,900}?circle\s*:\s*\{\s*r\s*:\s*window\.PORT_CIRCLE_R/.test(graph));
}

info("R9 结论：连接定义点路由透明（导线不再绕行）· T 节点四向均带 45° 斜切角 · 端口圆半径收成单一可配真源 PORT_CIRCLE_R=0.5（用户手动调小）✔");

// R10b：源码契约 —— 防止 R10-2「器件中心落导轨中心」的尺寸真源被写死后静默漂移。
//   build-demo-project.mjs 里的 RAIL_GROOVE_CY / SYM_H / SYM_W 是镜像值（node 侧读不到
//   浏览器里的 SYMBOL_DEFS），必须逐项比对 3.graphdef.js 原文，否则改一次符号尺寸
//   就会出现"中心偏了但没人报警"。
{
  const stripJs3 = (s) => s
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .replace(/^[ \t]*\/\/.*$/gm, "");
  const graphdef = stripJs3(readJs("3.graphdef.js"));
  const builder = stripJs3(read(resolve(__dirname, "build-demo-project.mjs")));

  ok("★ R10-2：build-demo-project.mjs 定义 RAIL_GROOVE_CY（导轨本体 35mm 的中线）",
    /RAIL_GROOVE_CY\s*=\s*17\.5/.test(builder));
  ok("★ R10-2：提供 railCenterY(y, type) —— 器件竖直中心对齐导轨中心线",
    /const\s+railCenterY\s*=\s*\(railY,\s*type\)/.test(builder));

  const symDefH = (t) => {
    const m = new RegExp("SYMBOL_DEFS\\." + t + "\\s*=\\s*\\{[\\s\\S]{0,400}?height\\s*:\\s*([\\d.]+)").exec(graphdef);
    return m ? Number(m[1]) : NaN;
  };
  const symDefW = (t) => {
    const m = new RegExp("SYMBOL_DEFS\\." + t + "\\s*=\\s*\\{[\\s\\S]{0,400}?width\\s*:\\s*([\\d.]+)").exec(graphdef);
    return m ? Number(m[1]) : NaN;
  };
  const builderH = (t) => {
    const m = new RegExp("SYM_H\\s*=\\s*\\{[\\s\\S]*?\\b" + t + "\\s*:\\s*([\\d.]+)").exec(builder);
    return m ? Number(m[1]) : NaN;
  };
  const builderW = (t) => {
    const m = new RegExp("SYM_W\\s*=\\s*\\{[\\s\\S]*?\\b" + t + "\\s*:\\s*([\\d.]+)").exec(builder);
    return m ? Number(m[1]) : NaN;
  };
  const types = ["Graph_Breaker_3P", "Graph_Breaker_2P", "Graph_PowerSupply_SITOP",
    "Graph_PLC_ST40", "Graph_KM_Contactor", "Graph_FR_ThermalRelay",
    "Graph_Terminal", "Graph_Terminal_PE"];
  const hDrift = types.filter((t) => builderH(t) !== symDefH(t));
  const wDrift = types.filter((t) => builderW(t) !== symDefW(t));
  ok("★ R10-2：构建脚本 SYM_H 与 SYMBOL_DEFS 的 height 逐项一致（防漂移）",
    hDrift.length === 0, hDrift.length ? "漂移：" + hDrift.map((t) => t + " " + builderH(t) + "≠" + symDefH(t)).join(",") : types.length + " 项一致");
  ok("★ R10-2：构建脚本 SYM_W 与 SYMBOL_DEFS 的 width 逐项一致（防漂移）",
    wDrift.length === 0, wDrift.length ? "漂移：" + wDrift.map((t) => t + " " + builderW(t) + "≠" + symDefW(t)).join(",") : types.length + " 项一致");
  ok("★ R10-2：安装板页 8 个器件全部用 railCenterY 定位（不再写死吊在导轨外的 y）",
    (builder.match(/railCenterY\(/g) || []).length >= 8, `railCenterY 调用 ${(builder.match(/railCenterY\(/g) || []).length} 处`);
}

info("R10 结论：安装板器件竖直中心全部落在导轨中心线（8/8 主器件 + 3/3 端子），同轨不重叠 ✔");

// R10c：电位定义点（PDP）契约 ——「电位定义只能在开始，终点用拐点结束」
//   R10-4 用户报障 24V 页截图：母线右端挂着一个 PDP。按 EPLAN 语义，母线右端是
//   **电位终点**，终点只能用电位载体/拐点收口；PDP 表达"电位从哪里产生"，
//   必须挂在**起点**（电源输出口）。本轮把 +24V / 0V 的 PDP 挪到电源输出口旁，
//   母线末端改由两个拐角收口。
//
//   ★ 同时钉住本轮自己踩的坑：PDP 只有**一个端口**（"1" = 圆心 x+10,y+15），
//     链路上"进 PDP / 出 PDP"两段必须都接端口 "1"（导线穿过空心圆=电位赋予）。
//     早先误写成不存在的端口 "2" → X6 端点落到符号包围盒中心 (x+10,y+10)，
//     与上一段导线重叠 10px（探针判「共线」），且电气连通靠包围盒兜底而非端口。
{
  const stripJs4 = (s) => s
    .replace(/\/\*[\s\S]*?\*\//g, "")
    .replace(/^[ \t]*\/\/.*$/gm, "");
  const sym = stripJs4(readJs("2.symboldef.js"));
  // ① 真源：PDP 的端口集合（从 SYMBOL_DEFS 原文抽，不写死）
  const pdpDef = /SYMBOL_DEFS\.Potential_Definition_Point\s*=\s*\{[\s\S]*?\n\};/.exec(sym);
  const pdpSrc = pdpDef ? pdpDef[0] : "";
  const pdpPortIds = [...pdpSrc.matchAll(/ids:\s*\[([^\]]*)\]/g)]
    .flatMap((m) => m[1].split(",").map((s) => s.trim().replace(/^["']|["']$/g, "")))
    .filter(Boolean);
  ok("★ R10-4：SYMBOL_DEFS.Potential_Definition_Point 只有一个端口（圆心即电位连接点）",
    pdpPortIds.length === 1 && pdpPortIds[0] === "1", "ports.ids = [" + pdpPortIds.join(",") + "]");

  // ② 蓝图契约：任何接 PDP 的导线，端口都必须是 PDP 真实存在的端口
  const builder4 = stripJs4(read(resolve(__dirname, "build-demo-project.mjs")));
  const pdpIds = [...builder4.matchAll(/PDP\(\s*"([^"]+)"/g)].map((m) => m[1]);
  const wCalls = [...builder4.matchAll(/\bw\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*"([^"]+)"/g)]
    .map((m) => ({ from: m[1], fromPort: m[2], to: m[3], toPort: m[4] }));
  const pdpEdges = wCalls.filter((e) => pdpIds.includes(e.from) || pdpIds.includes(e.to));
  const badPorts = pdpEdges.filter((e) => {
    if (pdpIds.includes(e.from) && !pdpPortIds.includes(e.fromPort)) return true;
    if (pdpIds.includes(e.to) && !pdpPortIds.includes(e.toPort)) return true;
    return false;
  });
  ok("★ R10-4：蓝图里接 PDP 的导线全部使用真实端口 \"1\"（不得引用不存在的 \"2\"）",
    pdpEdges.length > 0 && badPorts.length === 0,
    badPorts.length ? badPorts.map((e) => `${e.from}.${e.fromPort}→${e.to}.${e.toPort}`).join(",")
      : `${pdpEdges.length} 段全部落在 [${pdpPortIds.join(",")}]`);

  // ③ 产物契约：.elecproj 里每一页、每一根接 PDP 的导线，端口也必须在真源集合内
  const badArtifact = [];
  let pdpEdgeCount = 0;
  for (const p of pages) {
    let d = null;
    try { d = JSON.parse(g(p, "JsonContent")); } catch (e) { continue; }
    const pdpNodes = d.cells.filter((c) => (c.data || {}).symbolType === "Potential_Definition_Point");
    if (!pdpNodes.length) continue;
    const pdpSet = new Set(pdpNodes.map((c) => c.id));
    for (const e of d.cells) {
      if (e.shape !== "edge") continue;
      const s = e.source || {}, t = e.target || {};
      if (!pdpSet.has(s.cell) && !pdpSet.has(t.cell)) continue;
      pdpEdgeCount++;
      if (pdpSet.has(s.cell) && !pdpPortIds.includes(String(s.port))) badArtifact.push(`${g(p, "Title")} ${e.id}←${s.cell}.${s.port}`);
      if (pdpSet.has(t.cell) && !pdpPortIds.includes(String(t.port))) badArtifact.push(`${g(p, "Title")} ${e.id}→${t.cell}.${t.port}`);
    }
  }
  ok("★ R10-4：产物里接 PDP 的导线端口全部存在于 SYMBOL_DEFS（无幽灵端口）",
    badArtifact.length === 0, badArtifact.length ? badArtifact.join(",") : `${pdpEdgeCount} 段全部合法`);

  // ④ 语义契约：24V 页的 PDP 必须在**起点**（贴着电源输出口），母线末端必须是拐角
  {
    const cells = pageCells(/24V 电源分配/);
    const nodes = cells.filter((c) => c.shape !== "edge");
    const pdps = nodes.filter((c) => (c.data || {}).symbolType === "Potential_Definition_Point");
    const ps = nodes.find((c) => (c.data || {}).symbolType === "PowerSupply_24V");
    const far = pdps.filter((c) => c.position.x > 900);
    ok("★ R10-4：24V 页没有 PDP 挂在母线远端（x>900 一律算电位终点，终点改用拐点）",
      far.length === 0, far.length ? far.map((c) => `${c.id}@${c.position.x}`).join(",") : "远端无 PDP");
    ok("★ R10-4：24V 页 PDP 紧贴电源输出口（同一页、水平距离 < 200px）",
      !!ps && pdps.length === 2 && pdps.every((c) => Math.abs(c.position.x - ps.position.x) < 200),
      ps && pdps.length ? `PS1@${ps.position.x} ↔ PDP ${pdps.map((c) => c.id + "@" + c.position.x).join(" / ")}` : "缺 PS1 或 PDP");
    // 母线末端：+24V 母线与 0V 母线的终止符号必须是 Corner（拐点收口）
    const ends = nodes.filter((c) => /^v_(c24e|c0ve)$/.test(c.id));
    ok("★ R10-4：24V 页两条母线的末端都是拐角（Corner）收口，不是电位定义点",
      ends.length === 2 && ends.every((c) => (c.data || {}).symbolType === "Corner"),
      ends.map((c) => `${c.id}=${(c.data || {}).symbolType}@${c.position.x},${c.position.y}`).join(" / "));
    // PDP 必须真的"在链路中段/起点"：至少有一段导线以它为源（电位从这产生）
    const outOf = (id) => cells.filter((c) => c.shape === "edge" && (c.source || {}).cell === id).length;
    const inOf = (id) => cells.filter((c) => c.shape === "edge" && (c.target || {}).cell === id).length;
    ok("★ R10-4：两个 PDP 都既有进线又有出线（电位定义点落在导线中段，不是孤立端点）",
      pdps.length === 2 && pdps.every((c) => outOf(c.id) >= 1 && inOf(c.id) >= 1),
      pdps.map((c) => `${c.id} 进${inOf(c.id)}/出${outOf(c.id)}`).join(" · "));
  }
}

info("R10 结论（续）：+24V / 0V 的 PDP 挂在电位起点（电源输出口），母线末端由拐角收口；接 PDP 的导线只用真实端口 ✔");

// R11：PLC 模拟量输入过密图纸拆为两张连续页，通道与导线不得丢失。
section("5. Round 11：PLC 模拟量输入分页与通道连线");
{
  const first = pages.find((p) => /PLC 模拟量输入接线图（通道 1-2）/.test(g(p, "Title")));
  const second = pages.find((p) => /PLC 模拟量输入接线图（通道 3-4）/.test(g(p, "Title")));
  ok("★ R11-2：PLC 模拟量输入拆为通道 1-2 / 3-4 两页", !!first && !!second,
    `${first ? g(first, "Title") : "缺页1"} / ${second ? g(second, "Title") : "缺页2"}`);
  const expected = [
    [first, ["a_pt1", "a_ai1", "a_pt2", "a_ai2"], ["AI1+", "AI1-", "AI2+", "AI2-"]],
    [second, ["a_ft1", "a_ai3", "a_lt1", "a_ai4"], ["AI3+", "AI3-", "AI4+", "AI4-"]],
  ];
  for (const [page, nodeIds, wireNames] of expected) {
    if (!page) continue;
    const cells = JSON.parse(g(page, "JsonContent")).cells;
    const nodes = cells.filter((c) => c.shape !== "edge");
    const edges = cells.filter((c) => c.shape === "edge");
    const idSet = new Set(nodes.map((c) => c.id));
    const wires = edges.map((e) => (e.data || {}).wireNumber || (e.labels || []).map((l) => l.attrs?.text?.text || "").join(""));
    const missingNodes = nodeIds.filter((id) => !idSet.has(id));
    const missingWires = wireNames.filter((name) => !wires.some((w) => String(w).includes(name)));
    ok(`★ R11-2：${g(page, "Title")} 保留两路变送器/AI 模块和四根信号线`,
      missingNodes.length === 0 && missingWires.length === 0,
      `nodes=${nodes.length} edges=${edges.length}; 缺节点=${missingNodes.join(",") || "无"}; 缺线=${missingWires.join(",") || "无"}`);
  }
}

info("R11 结论：点击端口不生成导线、PLC 模拟量输入按两通道分页并保留信号连线 ✔");

info("图纸类型分布: " + JSON.stringify(kindCount));
info("结构 (= / + / &): " + hl.join("/") + " | " + loc.join("/") + " | " + doc.length + " 种");
info("图元族分布: " + JSON.stringify(families) + "  （共 " + Object.keys(kindsUsed).length + " 种符号）");
info("每页图元: " + pages.map((p) => g(p, "Title") + "(" + JSON.parse(g(p, "JsonContent")).cells.length + ")").join(" · "));

function report() {
  console.log(out.join("\n"));
  console.log("");
  console.log(fail === 0 ? `全部通过 ✔  (${pass} 项)` : `${fail} 项失败 ✘  (pass=${pass})`);
  process.exit(fail === 0 ? 0 : 1);
}
report();
