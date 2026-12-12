#!/usr/bin/env node
// ============================================================
// 内置演示项目「电机正反转演示（内置）」—— 结构契约 + 跨源交叉校验 + 导线铁律
//
//   背景（用户需求）：
//     创建第二个 demo 项目：电机正反转，使用最新的元件、属性对话框逻辑，
//     **严格遵守新增的导线铁律**，生成并验证。
//
//   导线铁律（2026-10-17 用户新增，5.interactions.js applyWireIronRules）：
//     ① 两端端口水平/垂直都不对齐 ⇒ 导线自动删除；
//     ② 同轴端口之间必须是直线，任何折点一律清除；
//     ③ 只通过端口自动连接（悬空端删除）；
//     ④ 改变走向只能靠 T 节点 / 拐角 / 条线 / 十字接头 / 连接分线器。
//   本套件第 5 节在 **Node 侧用产物自带的 data.portBase（前端水合出的端口真源）
//   逐条重算**，与浏览器端 __demoCheckIronRules 互为独立验证。
//
//   本套件六段：
//     0. 产物结构    —— 页数 / 类型覆盖 / 结构标识符 / 每页 JsonContent 合法性
//     1. 跨源交叉    —— symbolType 必须真实存在于前端 SYMBOL_DEFS；表单与注册表一致
//     2. C# 侧契约   —— 双模板嵌入资源登记 / IsBuiltIn / 关闭=归档不 Remove
//     3. 正反转专有  —— 换相接线 / 自锁 / 互锁 / 指示 / 母排层次 / 图元覆盖
//     4. ★ 导线铁律  —— 端口同轴 / 无斜线 / 无绕路 / 无裸交叉 / 收口规则
//     5. 关联参考    —— 中断点跨页 ref / 继电器接触器 xref
//
//   ★ 键名说明：.elecproj 由 ProjectWorkspaceService 的 JsonOptions 序列化，
//     保持 PascalCase，这里用大小写不敏感取值器读取。
//
//   用法：node verify-demo-project-reversing.js [path/to/DemoProjectReversing.elecproj]
// ============================================================

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
// ★ 自包含（2026-10-23）：符号真源取 skill 自带 Electrical/js；
//   C# 产品契约（第 3 节）仅在本机有 TestStudio 源码时才校验，否则自动跳过。
const JS = resolve(__dirname, "Electrical/js");
const MOD = process.env.STUDIO_SRC ? resolve(process.env.STUDIO_SRC, "src/ElectricalModule") : resolve(process.cwd(), "src/ElectricalModule");
const DEFAULT_PROJ = resolve(process.cwd(), "out/DemoProjectReversing.elecproj");
const TOL = 0.75;                                        // 与前端 WIRE_IRON_ALIGN_TOL 一致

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

// ══════════════════════════════════════════════════════════════════════════
//  0. 产物
// ══════════════════════════════════════════════════════════════════════════
section("0. 产物");
const projPath = process.argv[2] || DEFAULT_PROJ;
ok("DemoProjectReversing.elecproj 存在", existsSync(projPath), projPath);
if (!existsSync(projPath)) report();

const raw = read(projPath);
const bytes = Buffer.byteLength(raw);
ok("产物体积 > 300KB（15 页真图元的量级）", bytes > 300 * 1024, (bytes / 1024).toFixed(1) + " KB");

let proj = null;
try { proj = JSON.parse(raw.replace(/^\uFEFF/, "")); } catch (e) { ok("JSON 可解析", false, e.message); }
ok("JSON 可解析", !!proj);
if (!proj) report();

// ══════════════════════════════════════════════════════════════════════════
//  1. 结构契约（内置 / 不可删除 / 可修改 / 双模板之一）
// ══════════════════════════════════════════════════════════════════════════
section("1. 结构契约（内置 / 不可删除 / 可修改）");
ok("ProjectName = 电机正反转演示（内置）", g(proj, "ProjectName") === "电机正反转演示（内置）", g(proj, "ProjectName"));
ok("IsBuiltIn = true ——「不可删除」的唯一判据", g(proj, "IsBuiltIn") === true, String(g(proj, "IsBuiltIn")));
ok("IsClosed = false —— 开箱即见", g(proj, "IsClosed") === false, String(g(proj, "IsClosed")));
ok("Id = demoprojectrev0000000000000002（与 DemoProjectService 模板清单一字不差）",
  g(proj, "Id") === "demoprojectrev0000000000000002", g(proj, "Id"));

const pages = g(proj, "Pages");
ok("Pages 反序列化非空", Array.isArray(pages) && pages.length > 0, (pages ? pages.length : 0) + " 页");
ok("页数 = 15", pages.length === 15, String(pages.length));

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
ok("原理图 schematic = 12 页（9 张报表 + 3 张电气图）", (kindCount.schematic || 0) === 12, String(kindCount.schematic || 0));
ok("安装板布局 graphic = 2 页（安装底板 + 前面板）", (kindCount.graphic || 0) === 2, String(kindCount.graphic || 0));
ok("系统图 system = 1 页（电缆连接拓扑）", (kindCount.system || 0) === 1, String(kindCount.system || 0));

// 结构标识符 = / + / &
const hl = [...new Set(pages.map((p) => g(p, "HigherLevel")).filter(Boolean))];
const loc = [...new Set(pages.map((p) => g(p, "Location")).filter(Boolean))];
const doc = [...new Set(pages.map((p) => g(p, "DocType")).filter(Boolean))];
ok("高层代号 (=) = {MC, GP}（电机控制 + 公用电源）",
  hl.length === 2 && hl.includes("MC") && hl.includes("GP"), hl.join(","));
ok("位置代号 (+) = {MCB, GPDB, FIELD}（控制柜 + 总配电箱 + 现场）",
  loc.length === 3 && loc.includes("MCB") && loc.includes("GPDB") && loc.includes("FIELD"), loc.join(","));
ok("文档类型 (&) 用了 9 个", doc.length === 9, doc.join(","));
ok("每页都填了 = / + / &（无空结构标识）",
  pages.every((p) => g(p, "HigherLevel") && g(p, "Location") && g(p, "DocType")),
  pages.filter((p) => !g(p, "HigherLevel") || !g(p, "Location") || !g(p, "DocType")).map((p) => g(p, "Title")).join(","));
ok("页号为全局唯一流水号 1..15",
  pages.map((p) => g(p, "PageIndex")).sort((a, b) => a - b).join(",") === Array.from({ length: 15 }, (_, i) => i + 1).join(","));

// 结构管理器随项目落盘，且登记了页面上真实出现的每一个 = / + / &
const sm = g(proj, "StructureManager") || {};
const codes = (arr) => (arr || []).map((x) => g(x, "Code"));
const smHl = codes(g(sm, "HigherLevelFunctions"));
const smLoc = codes(g(sm, "MountingLocations"));
const smDoc = codes(g(sm, "DocumentTypes"));
ok("StructureManager 随项目落盘 (= 2 / + 3 / & 9)",
  smHl.length === 2 && smLoc.length === 3 && smDoc.length === 9,
  `= ${smHl.length} / + ${smLoc.length} / & ${smDoc.length}`);
ok("结构管理器登记了页面上真实出现的每一个 = / + / &（否则新建页下拉里选不到）",
  hl.every((v) => smHl.includes(v)) && loc.every((v) => smLoc.includes(v)) && doc.every((v) => smDoc.includes(v)),
  `缺 = [${hl.filter((v) => !smHl.includes(v))}] + [${loc.filter((v) => !smLoc.includes(v))}] & [${doc.filter((v) => !smDoc.includes(v))}]`);

// ══════════════════════════════════════════════════════════════════════════
//  2. JsonContent：合法 + 非空 + 无幽灵符号
// ══════════════════════════════════════════════════════════════════════════
section("2. JsonContent 合法性与跨源交叉校验");

const DEF_FILES = ["2.symboldef.js", "3.graphdef.js", "13.systemdef.js", "15.table.js"];
const known = new Set();
{
  const s = readJs("2.symboldef.js");
  const at = s.indexOf("const SYMBOL_DEFS = {");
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
ok("图元量级合理（≥ 100 节点 / ≥ 100 导线）",
  st.nodes >= 100 && st.edges >= 100, `${st.nodes} 节点 / ${st.edges} 导线`);
ok("绘图页（非表单页）都插了 A3 图框",
  framesOnDrawingPages.length > 0 && framesOnDrawingPages.every(([, n]) => n > 0),
  framesOnDrawingPages.map(([t, n]) => `${t}:${n}`).join(" | "));

// 2d. 表格表单页与注册表逐字段一致
const uniqForms = [...new Set(usedForms.map((f) => f[0]))];
ok("工程表格表单页 = 9 张（封面/目录/BOM/材料/电缆总览/电缆图表/端子总览/端子图表/结构）",
  uniqForms.length === 9, uniqForms.length + " 张: " + uniqForms.join(","));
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

// 2e. 封面宏必须真的解析过（项目名 / 编号 / 页数 / 源自）
{
  const cover = pages.find((p) => g(p, "TableFormName") === "Table_Cover");
  ok("存在封面页（Table_Cover）", !!cover);
  if (cover) {
    const d = JSON.parse(g(cover, "JsonContent"));
    const cell = d.cells.find((c) => c.data && c.data.symbolType === "Table_Cover");
    const attrs = (cell && cell.attrs) || {};
    ok("★ 封面「项目名称」= 电机正反转演示（内置）",
      g(g(attrs, "bV0"), "text") === "电机正反转演示（内置）", g(g(attrs, "bV0"), "text"));
    ok("封面「项目编号」= MC-2026-002", g(g(attrs, "aV2"), "text") === "MC-2026-002", g(g(attrs, "aV2"), "text"));
    ok("封面「页数」= 实际页数 15", g(g(attrs, "cPageV"), "text") === String(pages.length), g(g(attrs, "cPageV"), "text"));
    ok("封面「源自(缩写)」= DEMO", g(g(attrs, "cSrcV"), "text") === "DEMO", g(g(attrs, "cSrcV"), "text"));
    ok("封面「安装地点」= =MC+MCB 电机控制柜",
      g(g(attrs, "bV3"), "text") === "=MC+MCB 电机控制柜", g(g(attrs, "bV3"), "text"));
    const rendered = Object.keys(attrs)
      .filter((k) => !k.startsWith("__"))
      .map((k) => g(attrs[k], "text"))
      .filter((t) => typeof t === "string" && /\$\([A-Za-z_]/.test(t));
    ok("封面渲染文本无未解析占位符", rendered.length === 0, rendered.slice(0, 4).join(" | "));
  }
}

// ══════════════════════════════════════════════════════════════════════════
//  3. C# 侧契约（双模板播种）
// ══════════════════════════════════════════════════════════════════════════
section("3. C# 侧契约（双模板播种）");

const CS_SRC = resolve(MOD, "ElectricalModule.csproj");
if (!existsSync(CS_SRC)) {
  info("SKIP：本机无 TestStudio C# 源码（" + CS_SRC + "）——产品契约部分跳过；");
  info("      产物契约（第 0/1/2/4/5/6 节）不受影响。要校产品契约：设 STUDIO_SRC=<TestStudio仓库根目录>。");
} else {

const csproj = read(resolve(MOD, "ElectricalModule.csproj"));
ok("csproj 登记了 EmbeddedResource Resources\\DemoProjectReversing.elecproj",
  /EmbeddedResource[^>]*Include\s*=\s*"Resources\\DemoProjectReversing\.elecproj"/.test(csproj));
ok("csproj LogicalName = ElectricalModule.Resources.DemoProjectReversing.elecproj",
  /<LogicalName>\s*ElectricalModule\.Resources\.DemoProjectReversing\.elecproj\s*<\/LogicalName>/.test(csproj));
ok("csproj 里第一个演示工程的登记也还在（双模板并存）",
  /<LogicalName>\s*ElectricalModule\.Resources\.DemoProject\.elecproj\s*<\/LogicalName>/.test(csproj));

const svc = readCs(resolve(MOD, "Services/DemoProjectService.cs"));
ok("DemoProjectService 资源名（正反转）与 csproj 一字不差",
  svc.includes("ElectricalModule.Resources.DemoProjectReversing.elecproj"));
ok("DemoProjectService 资源名（恒压供水）也还在",
  svc.includes("ElectricalModule.Resources.DemoProject.elecproj"));
ok("DemoProjectService 有模板清单（Templates）且含两个条目",
  /private\s+static\s+readonly\s+DemoTemplate\[\]\s+Templates/.test(svc)
  && (svc.match(/new DemoTemplate/g) || []).length === 2,
  "new DemoTemplate × " + (svc.match(/new DemoTemplate/g) || []).length);
ok("两个模板的固定 Id 与产物/清单一致（demoproject…0001 / demoprojectrev…0002）",
  svc.includes("demoproject00000000000000000001") && svc.includes("demoprojectrev0000000000000002"));
ok("播种按模板逐个补种（缺谁补谁，不是有一个就全跳过）",
  /foreach\s*\(var\s+tpl\s+in\s+Templates\)/.test(svc));
ok("已存在判据用固定 Id（改名也不失联）",
  /string\.Equals\(p\.Id,\s*tpl\.FixedId,\s*StringComparison\.OrdinalIgnoreCase\)/.test(svc));
ok("关闭快照恢复按模板 Id 匹配（两个演示工程不会互相抓错）",
  /TryLoadArchivedCopy\(tpl\)/.test(svc) && /string\.Equals\(m\.Id,\s*tpl\.FixedId/.test(svc));
ok("播种时插到工作区前部（开箱即见，多模板保持清单顺序）",
  /workspace\.Insert\(insertAt,\s*demo\)/.test(svc) || /workspace\.Insert\(0,\s*demo\)/.test(svc));
ok("恢复时强制 IsClosed = false（恢复即展开）", /demo\.IsClosed\s*=\s*false/.test(svc));
ok("模板落盘缓存目录 ElectricalProjects 存在", /ElectricalProjects/.test(svc));

const vmRaw = read(resolve(MOD, "ViewModels/ElectricalDesignViewModel.cs")).replace(/\r\n/g, "\n");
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

} // end C# 源码存在性守卫

// ══════════════════════════════════════════════════════════════════════════
//  4. 正反转专有覆盖
// ══════════════════════════════════════════════════════════════════════════
section("4. 正反转专有覆盖（换相 / 自锁 / 互锁 / 指示 / 母排层次）");

const hasSym = (k) => (kindsUsed[k] || 0) > 0;
const symCount = (k) => kindsUsed[k] || 0;
const pageById = (id) => pages.find((p) => g(p, "Id") === id);
const cellsOf = (id) => { const p = pageById(id); return p ? JSON.parse(g(p, "JsonContent")).cells : []; };

/**
 * 电气网络并查集（与 probe-wire-clearance.mjs 的 __probeNetIntegrity 同构）：
 *   · 导线把两端端口并起来；
 *   · 纯连接件内部互通（TNode / Corner / Terminal / InterruptionPoint 全端口）；
 *   · Wire_Jumper 只有同通道互通（V1↔V2、H1↔H2，跨接 = 相交不相连）。
 * 返回 { sameNet(a,ap,b,bp), portWorld(id,port), byId }。
 */
function buildNet(nodes, edges) {
  const byId = {};
  for (const c of nodes) byId[c.id] = c;
  const parent = {};
  const key = (id, port) => `${id}::${port}`;
  const find = (x) => { while (parent[x] && parent[x] !== x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; };
  const union = (a, b) => { const ra = find(a), rb = find(b); if (ra && rb && ra !== rb) parent[ra] = rb; };
  for (const c of nodes) for (const pid of Object.keys((c.data && c.data.portBase) || {})) parent[key(c.id, pid)] = key(c.id, pid);
  for (const e of edges) {
    if (e.source && e.source.cell && e.target && e.target.cell) {
      union(key(e.source.cell, e.source.port), key(e.target.cell, e.target.port));
    }
  }
  const PASSTHRU = new Set(["TNode", "Corner", "Wire_Jumper", "Terminal", "InterruptionPoint"]);
  for (const c of nodes) {
    const st = c.data && c.data.symbolType;
    const pb = (c.data && c.data.portBase) || {};
    const pids = Object.keys(pb);
    if (st === "Wire_Jumper") {
      if (pb.V1 && pb.V2) union(key(c.id, "V1"), key(c.id, "V2"));
      if (pb.H1 && pb.H2) union(key(c.id, "H1"), key(c.id, "H2"));
    } else if (PASSTHRU.has(st)) {
      for (let i = 1; i < pids.length; i++) union(key(c.id, pids[0]), key(c.id, pids[i]));
    }
  }
  return {
    byId,
    sameNet: (a, ap, b, bp) => {
      const ka = key(a, ap), kb = key(b, bp);
      return !!parent[ka] && !!parent[kb] && find(ka) === find(kb);
    },
    portWorld: (id, port) => {
      const c = byId[id]; if (!c) return null;
      const pb = c.data && c.data.portBase;
      if (!pb || !pb[port]) return null;
      return { x: c.position.x + pb[port].x, y: c.position.y + pb[port].y };
    },
  };
}

const R = [
  ["主回路 · 两台接触器主触点（KM_Contactor_Main × 2）", symCount("KM_Contactor_Main") === 2],
  ["主回路 · 两只接触器线圈（KM_Contactor_Coil × 2）", symCount("KM_Contactor_Coil") === 2],
  ["主回路 · 热继电器（FR_ThermalRelay）", hasSym("FR_ThermalRelay")],
  ["主回路 · 热继电器常闭辅助触点（FR_Contact_NC 95-96）", hasSym("FR_Contact_NC")],
  ["主回路 · 三相电机（Motor_3P）", hasSym("Motor_3P")],
  ["主回路 · 端子排 XT1（3 只）+ XT2（2 只）", symCount("Terminal") === 5],
  ["控制回路 · 启动按钮 SB1/SB2（Button_NO × 2）", symCount("Button_NO") === 2],
  ["控制回路 · 停止按钮 SB3（Button_NC）", symCount("Button_NC") === 1],
  ["控制回路 · 自锁常开触点（KM_Aux_LADN02 × 4：两路自锁 + 两路指示）", symCount("KM_Aux_LADN02") === 4],
  ["控制回路 · 互锁常闭触点（KM_Aux_LADN11 × 2）", symCount("KM_Aux_LADN11") === 2],
  ["控制回路 · 指示灯 HL1 绿 / HL2 黄", hasSym("PilotLight_Green") && hasSym("PilotLight_Yellow")],
  ["图元 · 导线跨接（Wire_Jumper × 7：主回路 6 + 控制回路 N 线下绕 1）", symCount("Wire_Jumper") === 7],
  ["图元 · T 节点（TNode × 19：母排分接 + 接合 + N 母线）", symCount("TNode") === 19],
  ["图元 · 拐角（Corner × 19：母排收口 + 相线转向 + PE 下绕）", symCount("Corner") === 19],
  ["图元 · 中断点（InterruptionPoint × 15：三相 6 + 控制 2 + 主回路 7）", symCount("InterruptionPoint") === 15],
  ["图元 · 电位参考点（Potential_Definition_Point × 5：L1/L2/L3/N/PE）", symCount("Potential_Definition_Point") === 5],
  ["图元 · 电缆定义（Cable_Definition_Line × 2：-W0 进线 + -W1 电机电缆）", symCount("Cable_Definition_Line") === 2],
  ["图元 · 接地母排（Ground_Busbar × 2：电源页 + 主回路页）", symCount("Ground_Busbar") === 2],
  ["图元 · 断路器三族（Breaker_3P 主开关 / Breaker_2P 控制 / Breaker_1P N）",
    symCount("Breaker_3P") === 1 && symCount("Breaker_2P") === 1 && symCount("Breaker_1P") === 1],
  ["图元 · 系统图箱柜（Sys_Cabinet × 2：总配电箱 + 电机控制柜）", symCount("Sys_Cabinet") === 2],
  ["图元 · 安装板布局族（Panel_Backplate/Door/DinRail/CableDuct + Graph_*）",
    ["Panel_Backplate", "Panel_Door", "Panel_DinRail", "Panel_CableDuct", "Graph_KM_Contactor", "Graph_FR_ThermalRelay", "Graph_Terminal"]
      .every((k) => hasSym(k))],
  ["三张电气图都是「多线原理图 (交互式)」",
    ["rev-power", "rev-main", "rev-ctrl"].every((id) => g(pageById(id), "PageType") === "多线原理图 (交互式)")],
];
for (const [name, cond] of R) ok(name, !!cond);

// ── 4b. 换相接线拓扑（用「同网」断言，而不是靠"看起来像"）──────────────────
//   电气网络 = 导线 + 纯连接件（TNode/Corner/Wire_Jumper 按通道/Terminal/IP）并查集，
//   与 probe-wire-clearance.mjs 的 __probeNetIntegrity 同构 —— 不遍历方向、不会反向爆炸。
{
  const cells = cellsOf("rev-main");
  const nodes = cells.filter((c) => c.shape !== "edge");
  const byId = {};
  for (const c of nodes) byId[c.id] = c;
  const net = buildNet(nodes, cells.filter((c) => c.shape === "edge"));
  const ipLabel = (id) => (byId[id] && byId[id].data.label) || "";
  const sameNet = net.sameNet;
  const R2 = [
    ["★ KM2 进线交叉：L3 相进线中断点与 KM2.L1 同网（换相的核心）",
      ipLabel("m_ip_b1") === "L3" && sameNet("m_ip_b1", "out", "m_km2", "L1")],
    ["★ KM2 进线交叉：L1 相进线中断点与 KM2.L3 同网",
      ipLabel("m_ip_b3") === "L1" && sameNet("m_ip_b3", "out", "m_km2", "L3")],
    ["KM1 直通：L1→KM1.L1 / L3→KM1.L3（正转通道不换相）",
      sameNet("m_ip_a1", "out", "m_km1", "L1") && sameNet("m_ip_a3", "out", "m_km1", "L3")],
    ["★ KM2 输出落到对相母排：T1 → W 母排（tW_2）",
      sameNet("m_km2", "T1", "m_tW_2", "1") || sameNet("m_km2", "T1", "m_tW_2", "2") || sameNet("m_km2", "T1", "m_tW_2", "3")],
    ["★ KM2 输出落到对相母排：T3 → U 母排（tU_2）",
      sameNet("m_km2", "T3", "m_tU_2", "1") || sameNet("m_km2", "T3", "m_tU_2", "2") || sameNet("m_km2", "T3", "m_tU_2", "3")],
    ["KM1 输出直通：T1 → U 母排（tU_1）/ T3 → W 母排（tW_1）",
      (sameNet("m_km1", "T1", "m_tU_1", "1") || sameNet("m_km1", "T1", "m_tU_1", "2") || sameNet("m_km1", "T1", "m_tU_1", "3"))
      && (sameNet("m_km1", "T3", "m_tW_1", "1") || sameNet("m_km1", "T3", "m_tW_1", "2") || sameNet("m_km1", "T3", "m_tW_1", "3"))],
    ["中相 V 不换相：KM1.T2 与 KM2.T2 同落 V 母排（tV_1 / tV_2）",
      (sameNet("m_km1", "T2", "m_tV_1", "1") || sameNet("m_km1", "T2", "m_tV_1", "2") || sameNet("m_km1", "T2", "m_tV_1", "3"))
      && (sameNet("m_km2", "T2", "m_tV_2", "1") || sameNet("m_km2", "T2", "m_tV_2", "2") || sameNet("m_km2", "T2", "m_tV_2", "3"))],
    ["FR → XT1 端子排 → 电机（热保护在端子之前）",
      sameNet("m_fr1", "T1", "m_xt1", "1") && sameNet("m_xt1", "2", "m_m1", "U")],
    ["★ 换相不短路：KM1.T1（U 网）与 KM2.T1（W 网）不同网",
      !sameNet("m_km1", "T1", "m_km2", "T1")],
  ];
  for (const [name, cond] of R2) ok(name, !!cond);
  // 母排末端收口：三条母排的末端元素都是 Corner
  const ends = ["m_c_v1", "m_c_u1", "m_c_w1"];
  ok("三条母排末端都由拐角收口（规则④：末端不能用只接一端的 T 节点）",
    ends.every((id) => byId[id] && byId[id].data.symbolType === "Corner"));
  // 母排层次：V=315 / U=365 / W=405 三条水平线
  const busY = { V: 315, U: 365, W: 405 };
  const busOk = Object.entries(busY).every(([, y]) =>
    cells.filter((c) => c.shape === "edge").some((e) => {
      const sp = net.portWorld(e.source.cell, e.source.port), tp = net.portWorld(e.target.cell, e.target.port);
      return sp && tp && Math.abs(sp.y - y) < 0.75 && Math.abs(tp.y - y) < 0.75 && Math.abs(sp.x - tp.x) > 5;
    }));
  ok("三条电机侧母排按 V=315 / U=365 / W=405 分层（互不相交）", busOk);
}

// ── 4c. 控制回路拓扑（自锁 / 互锁 / 停止 / 指示）────────────────────────
{
  const cells = cellsOf("rev-ctrl");
  const nodes = cells.filter((c) => c.shape !== "edge");
  const net = buildNet(nodes, cells.filter((c) => c.shape === "edge"));
  const sameNet = net.sameNet;
  const R3 = [
    // 自锁：SB1 与 KM1 常开并联 —— 两条支路汇合到同一个 tJ
    ["★ 正转自锁：SB1.14 与 KM1 常开 52 同网（汇合到 tJ，并联自保持）",
      sameNet("c_sb1", "14", "c_km1a", "52") && sameNet("c_sb1", "14", "c_tJ", "3")],
    ["★ 反转自锁：SB2.14 与 KM2 常开 52 同网（汇合到 tJ2）",
      sameNet("c_sb2", "14", "c_km2a", "52") && sameNet("c_sb2", "14", "c_tJ2", "3")],
    // 互锁：KM1 线圈支路上串 KM2 常闭；KM2 线圈支路上串 KM1 常闭
    ["★ 互锁：KM1 线圈 A1 与 KM2 常闭 54 同网（反转接触器常闭串在正转支路）",
      sameNet("c_km1c", "A1", "c_km2nc", "54")],
    ["★ 互锁：KM2 线圈 A1 与 KM1 常闭 54 同网",
      sameNet("c_km2c", "A1", "c_km1nc", "54")],
    // 停止与热保护串在 L 侧：QF2.2 → SB3 → FR1 常闭 → 控制+ 母线
    ["停止 + 热保护串在控制电源 L 侧（QF2.2 → SB3 → FR1.95 → 控制+ 母线）",
      sameNet("c_qf2", "2", "c_sb3", "11") && sameNet("c_sb3", "12", "c_fr1c", "95")
      && sameNet("c_fr1c", "96", "c_tA0", "1")],
    // 指示灯支路：KM 第二常开 → 灯 → N
    ["正转指示：HL1 与 KM1 第二常开 52 同网",
      sameNet("c_hl1", "X1", "c_km1a2", "52")],
    ["反转指示：HL2 与 KM2 第二常开 52 同网",
      sameNet("c_hl2", "X1", "c_km2a2", "52")],
    // N 回线：QF2.4 下绕 → N 母线 → 各线圈 A2 / 灯 X2
    ["N 回线：QF2.4 → 跨接下绕 → N 母线 → KM1 线圈 A2",
      sameNet("c_qf2", "4", "c_km1c", "A2") && sameNet("c_qf2", "4", "c_tN", "1")],
    ["N 回线：HL1.X2 也回 N 母线", sameNet("c_hl1", "X2", "c_tN", "1")],
    // 控制电源来自 380V 页的 L1/N 中断点（标签一致即可跨页配对）
    ["控制电源由跨页中断点引入（L1 / N，标签与 380V 页出线一致）",
      (() => { const c = net.byId; return c["c_ip_l"] && c["c_ip_n"]
        && c["c_ip_l"].data.label === "L1" && c["c_ip_n"].data.label === "N"; })()],
    // 互锁不短路：正转线圈网与反转线圈网不同网（中间被对方常闭触点隔开）
    ["★ 互锁有效：正转线圈（KM1.A1）与反转线圈（KM2.A1）不同网",
      !sameNet("c_km1c", "A1", "c_km2c", "A1")],
  ];
  for (const [name, cond] of R3) ok(name, !!cond);
}

// ══════════════════════════════════════════════════════════════════════════
//  5. ★★ 导线铁律合规（Node 侧用 data.portBase 逐条重算）
// ══════════════════════════════════════════════════════════════════════════
section("5. 导线铁律合规（端口同轴 / 无斜线 / 无绕路 / 无裸交叉 / 收口）");

// 5a. 端口真源：优先用产物自带的 data.portBase（前端 loadDiagram 水合结果），
//     并与 2.symboldef.js 的方向表做抽样交叉核对（防水合漂移）。
function parseDirTable(js, tableVar) {
  const marker = "window." + tableVar + " = {";
  let at = js.indexOf(marker);
  if (at < 0) { at = js.indexOf("const " + tableVar + " = {"); }
  if (at < 0) return null;
  const b0 = js.indexOf("{", at);
  let d = 0, end = -1;
  for (let k = b0; k < js.length; k++) { if (js[k] === "{") d++; else if (js[k] === "}") { d--; if (!d) { end = k; break; } } }
  if (end < 0) return null;
  const body = js.slice(b0 + 1, end);
  const re = /^ {4}([A-Za-z_]\w*):\s*\{/gm;
  const blocks = [];
  let m;
  while ((m = re.exec(body))) blocks.push([m[1], m.index + m[0].length]);
  const table = {};
  for (let i = 0; i < blocks.length; i++) {
    const [dir, s] = blocks[i];
    const e = i + 1 < blocks.length ? blocks[i + 1][1] : body.length;
    const chunk = body.slice(s, e);
    const pa = chunk.indexOf("ports:");
    if (pa < 0) continue;
    const lb = chunk.indexOf("[", pa), rb = chunk.indexOf("]", lb);
    if (lb < 0 || rb < 0) continue;
    const arr = chunk.slice(lb + 1, rb);
    const ports = {};
    const er = /\{\s*id:\s*["']([^"']+)["'][\s\S]*?\}/g;
    let em;
    while ((em = er.exec(arr))) {
      const ent = em[0];
      const xm = /(?:^|[,{\s])x:\s*([\d.]+)/.exec(ent);
      const ym = /(?:^|[,{\s])y:\s*([\d.]+)/.exec(ent);
      if (xm && ym) ports[em[1]] = { x: +xm[1], y: +ym[1] };
    }
    if (Object.keys(ports).length) table[dir] = ports;
  }
  return table;
}
const js2 = readJs("2.symboldef.js");
const DIR_TABLES = {
  InterruptionPoint: parseDirTable(js2, "INTERRUPTION_DIRECTIONS"),
  TNode: parseDirTable(js2, "TNODE_DIRECTIONS"),
  Corner: parseDirTable(js2, "CORNER_DIRECTIONS"),
  Terminal: parseDirTable(js2, "TERMINAL_DIRECTIONS"),
};
ok("方向表全部从 2.symboldef.js 解析出来（IP/TNode/Corner/Terminal 四张）",
  Object.values(DIR_TABLES).every((t) => t && Object.keys(t).length >= 2),
  Object.entries(DIR_TABLES).map(([k, v]) => `${k}:${v ? Object.keys(v).length : 0}`).join(" "));

// 端口世界坐标（产物 portBase 优先）
function portWorld(cell, portId) {
  const pb = cell.data && cell.data.portBase;
  if (pb && pb[portId]) return { x: cell.position.x + pb[portId].x, y: cell.position.y + pb[portId].y };
  const dt = DIR_TABLES[cell.data && cell.data.symbolType];
  const dir = (cell.data && cell.data.direction) || undefined;
  if (dt && dir && dt[dir] && dt[dir][portId]) {
    return { x: cell.position.x + dt[dir][portId].x, y: cell.position.y + dt[dir][portId].y };
  }
  return null;
}

// 抽样交叉核对：产物的 portBase 必须与源码方向表一致（方向敏感符号）
{
  let checked = 0, mismatch = 0;
  for (const p of pages) {
    let d = null;
    try { d = JSON.parse(g(p, "JsonContent")); } catch { continue; }
    for (const c of d.cells) {
      if (c.shape === "edge") continue;
      const st = c.data && c.data.symbolType;
      const dt = DIR_TABLES[st];
      if (!dt) continue;
      const dir = c.data.direction;
      if (!dir || !dt[dir]) continue;
      const pb = c.data.portBase || {};
      for (const [pid, want] of Object.entries(dt[dir])) {
        const got = pb[pid];
        checked++;
        if (!got || Math.abs(got.x - want.x) > 0.01 || Math.abs(got.y - want.y) > 0.01) mismatch++;
      }
    }
  }
  ok("★ 产物 portBase 与源码方向表逐点一致（水合没漂移）",
    checked > 20 && mismatch === 0, `核对 ${checked} 点，偏差 ${mismatch}`);
}

// 5b. 逐页逐边断言
const EXPECT_EDGES = { "rev-power": 17, "rev-main": 46, "rev-ctrl": 44, "rev-topo": 2 };
const iron = {
  edges: 0, notAligned: [], slanted: [], offAxis: [], detour: [],
  dangling: [], fanout: [], tnOpen: [], cornerOpen: [], termOpen: [],
  overlap: [], bareCross: [], ipDir: [], ipUnpaired: [], noCableId: [],
};
for (const p of pages) {
  let d = null;
  try { d = JSON.parse(g(p, "JsonContent")); } catch { continue; }
  const nodes = d.cells.filter((c) => c.shape !== "edge");
  const edges = d.cells.filter((c) => c.shape === "edge");
  const byId = {};
  for (const c of nodes) byId[c.id] = c;
  const title = g(p, "Title");
  // ★ 系统电缆连接图（2026-10-18 范围修正）：电缆两端天然不对齐、必须正交弯折，
  //   铁律①（不对齐即删）/ 顶点偏离主轴 只约束电气原理图；系统页仍审计
  //   悬空 / 斜线 / 绕路 / 共线重叠 / 裸交叉。
  const systemSheet = (g(p, "SheetKind") || "schematic") === "system";

  // 边数契约
  if (EXPECT_EDGES[g(p, "Id")] !== undefined && edges.length !== EXPECT_EDGES[g(p, "Id")]) {
    iron.dangling.push(`${title}: 边数 ${edges.length} ≠ 预期 ${EXPECT_EDGES[g(p, "Id")]}`);
  }

  // 端口占用（扇出 / TNode 收口 / 端子悬空）
  const wired = {};
  for (const e of edges) {
    for (const t of [e.source, e.target]) {
      if (!t || !t.cell) { iron.dangling.push(`${title}/${e.id} 悬空端`); continue; }
      const k = `${t.cell}::${t.port}`;
      wired[k] = (wired[k] || 0) + 1;
      if (!byId[t.cell]) iron.dangling.push(`${title}/${e.id} → 已删除节点 ${t.cell}`);
    }
  }
  for (const [k, n] of Object.entries(wired)) {
    if (n > 2) iron.fanout.push(`${title} ${k} 挂 ${n} 根`);
  }
  for (const c of nodes) {
    const st = c.data && c.data.symbolType;
    const pb = c.data && c.data.portBase;
    if (!pb) continue;
    const portIds = Object.keys(pb);
    if (st === "TNode" && portIds.includes("1") && portIds.includes("2")) {
      if (!wired[`${c.id}::1`] || !wired[`${c.id}::2`]) {
        iron.tnOpen.push(`${title} ${c.id} 贯通口 1=${!!wired[`${c.id}::1`]} / 2=${!!wired[`${c.id}::2`]}`);
      }
    }
    if (st === "Terminal") {
      const miss = portIds.filter((pid) => !wired[`${c.id}::${pid}`]);
      if (miss.length) iron.termOpen.push(`${title} ${c.id}(${c.data.label}) 口 ${miss.join(",")} 空`);
    }
    if (st === "Corner") {
      if (!portIds.some((pid) => wired[`${c.id}::${pid}`])) iron.cornerOpen.push(`${title} ${c.id} 两口全空`);
    }
  }

  // 中断点：方向 ↔ 走向；成对
  const ipByPot = {};
  for (const c of nodes) {
    if (!c.data || c.data.symbolType !== "InterruptionPoint") continue;
    const key = String(c.data.label || "").trim().toUpperCase();
    if (!key) continue;
    (ipByPot[key] = ipByPot[key] || []).push(c);
  }
  for (const [pot, list] of Object.entries(ipByPot)) {
    const anyRef = list.some((c) => c.attrs && c.attrs.ref && String(c.attrs.ref.text || "").trim());
    if (list.length < 2 && !anyRef) iron.ipUnpaired.push(`${title} 电位 ${pot} 只有 ${list.length} 只且无跨页参考`);
  }
  for (const e of edges) {
    for (const [term, other] of [[e.source, e.target], [e.target, e.source]]) {
      if (!term || !term.cell) continue;
      const nc = byId[term.cell];
      if (!nc || !nc.data || nc.data.symbolType !== "InterruptionPoint") continue;
      const oc = byId[other.cell];
      if (!oc) continue;
      const a = portWorld(nc, term.port), b = portWorld(oc, other.port);
      if (!a || !b) continue;
      const dir = nc.data.direction;
      const want = (dir === "bottom" || dir === "top") ? "V" : (dir === "right" || dir === "left") ? "H" : null;
      if (!want) continue;
      const got = Math.abs(a.x - b.x) < 0.5 ? "V" : (Math.abs(a.y - b.y) < 0.5 ? "H" : "?");
      if (got !== want) iron.ipDir.push(`${title} ${nc.id}(dir=${dir}) 应 ${want} 实为 ${got}`);
    }
  }

  // ★ 铁律核心：每条边两端端口同轴 + 路径正交共线 + 无绕路
  //   （系统电缆连接图豁免"同轴"要求：电缆天然不对齐、允许正交弯折）
  const segs = [];
  for (const e of edges) {
    iron.edges++;
    const s = e.source, t = e.target;
    if (!s || !t || !s.cell || !t.cell) continue;
    const sc = byId[s.cell], tc = byId[t.cell];
    if (!sc || !tc) continue;
    const sp = portWorld(sc, s.port), tp = portWorld(tc, t.port);
    if (!sp || !tp) { iron.dangling.push(`${title}/${e.id} 端口算不出（${s.cell}:${s.port}→${t.cell}:${t.port}）`); continue; }
    const dx = Math.abs(sp.x - tp.x), dy = Math.abs(sp.y - tp.y);
    const tag = `${title}/${e.id}[${(e.data && e.data.wireNumber) || ""}]`;
    // ★ 铁律5（2026-10-18）：系统电缆连接图每根电缆必须挂完整电缆标识
    //   （标签形如 "W1: 5*2.5mm² (电机动力)" —— 线号 + 规格 + 用途）。
    //   只有线号码（"W26"）= 标识缺失，即用户报障"系统电缆图没有电缆标识"。
    if (systemSheet) {
      const lb = (e.labels && e.labels[0] && e.labels[0].attrs && e.labels[0].attrs.label)
        ? String(e.labels[0].attrs.label.text || "") : "";
      if (lb.indexOf(":") < 0 || !/(mm²|mm2|\*)/.test(lb)) {
        iron.noCableId.push(`${tag} 电缆标识缺失（标签="${lb || "(空)"}"，应形如 W1: 5*2.5mm² (用途)）`);
      }
    }
    if (dx > TOL && dy > TOL) {
      // 系统图的电缆天然不对齐（合法，继续查正交/绕路）；原理图不对齐即违规
      if (!systemSheet) {
        iron.notAligned.push(`${tag} dx=${dx.toFixed(2)} dy=${dy.toFixed(2)}（铁律①：会被自动删除）`);
        continue;
      }
    }
    const pts = [sp].concat((e.vertices || []).map((v) => ({ x: v.x, y: v.y }))).concat([tp]);
    const sameX = dx <= TOL, sameY = dy <= TOL;
    let len = 0, bad = false;
    for (let i = 1; i < pts.length; i++) {
      const a = pts[i - 1], b = pts[i];
      if (Math.abs(a.x - b.x) > TOL && Math.abs(a.y - b.y) > TOL) {
        iron.slanted.push(`${tag} 斜线段 (${Math.round(a.x)},${Math.round(a.y)})→(${Math.round(b.x)},${Math.round(b.y)})（铁律②）`);
        bad = true; break;
      }
      len += Math.abs(b.x - a.x) + Math.abs(b.y - a.y);
      if (sameX && Math.abs(b.x - sp.x) > TOL) {
        iron.offAxis.push(`${tag} 顶点偏离主轴 x=${Math.round(b.x)}≠${Math.round(sp.x)}（铁律②）`);
        bad = true; break;
      }
      if (sameY && Math.abs(b.y - sp.y) > TOL) {
        iron.offAxis.push(`${tag} 顶点偏离主轴 y=${Math.round(b.y)}≠${Math.round(sp.y)}（铁律②）`);
        bad = true; break;
      }
      segs.push({ edge: e.id, a, b, h: Math.abs(a.y - b.y) < TOL });
    }
    if (bad) continue;
    const manh = Math.abs(tp.x - sp.x) + Math.abs(tp.y - sp.y);
    if (len > manh + TOL) iron.detour.push(`${tag} 绕路 len=${len.toFixed(1)} > manh=${manh.toFixed(1)}`);
  }

  // 共线重叠 + 裸交叉（H/V 在彼此内部相交 ⇒ 必须落在某个 Wire_Jumper 盒内）
  const jumpers = nodes.filter((c) => c.data && c.data.symbolType === "Wire_Jumper")
    .map((c) => ({ x1: c.position.x, y1: c.position.y, x2: c.position.x + c.size.width, y2: c.position.y + c.size.height }));
  const inJumper = (x, y) => jumpers.some((j) => x >= j.x1 - 1 && x <= j.x2 + 1 && y >= j.y1 - 1 && y <= j.y2 + 1);
  for (let i = 0; i < segs.length; i++) {
    for (let j = i + 1; j < segs.length; j++) {
      const A = segs[i], B = segs[j];
      if (A.edge === B.edge) continue;
      if (A.h && B.h && Math.abs(A.a.y - B.a.y) < 0.5) {
        const lo = Math.max(Math.min(A.a.x, A.b.x), Math.min(B.a.x, B.b.x));
        const hi = Math.min(Math.max(A.a.x, A.b.x), Math.max(B.a.x, B.b.x));
        if (hi - lo > 1) iron.overlap.push(`${title} ${A.edge}↔${B.edge} 共线 y=${Math.round(A.a.y)} 区间[${Math.round(lo)},${Math.round(hi)}]`);
      }
      if (!A.h && !B.h && Math.abs(A.a.x - B.a.x) < 0.5) {
        const lo = Math.max(Math.min(A.a.y, A.b.y), Math.min(B.a.y, B.b.y));
        const hi = Math.min(Math.max(A.a.y, A.b.y), Math.max(B.a.y, B.b.y));
        if (hi - lo > 1) iron.overlap.push(`${title} ${A.edge}↔${B.edge} 共线 x=${Math.round(A.a.x)} 区间[${Math.round(lo)},${Math.round(hi)}]`);
      }
      const H = A.h ? A : B, V = A.h ? B : A;
      if (H.h === V.h) continue;
      const hy = H.a.y, hx1 = Math.min(H.a.x, H.b.x), hx2 = Math.max(H.a.x, H.b.x);
      const vx = V.a.x, vy1 = Math.min(V.a.y, V.b.y), vy2 = Math.max(V.a.y, V.b.y);
      if (vx > hx1 + 1 && vx < hx2 - 1 && hy > vy1 + 1 && hy < vy2 - 1 && !inJumper(vx, hy)) {
        iron.bareCross.push(`${title} ${H.edge}↔${V.edge} 裸交叉 @(${Math.round(vx)},${Math.round(hy)})（应挂导线跨接）`);
      }
    }
  }
}

ok("边数符合蓝图（rev-power 17 / rev-main 46 / rev-ctrl 44 / rev-topo 2）",
  iron.dangling.filter((s) => s.includes("边数")).length === 0,
  iron.dangling.filter((s) => s.includes("边数")).join(" | "));
ok(`逐边断言共检查 ${iron.edges} 条导线（= 全工程连线数）`, iron.edges === 109, String(iron.edges));
ok("★ 铁律①：两端端口全部同轴（水平或垂直至少一个方向对齐，≤0.75）",
  iron.notAligned.length === 0, iron.notAligned.slice(0, 4).join(" | "));
ok("★ 铁律②：无斜线段（逐段正交）", iron.slanted.length === 0, iron.slanted.slice(0, 4).join(" | "));
ok("★ 铁律②：所有顶点落在端口主轴上（同轴 ⇒ 直线，无折点）",
  iron.offAxis.length === 0, iron.offAxis.slice(0, 4).join(" | "));
ok("★ 铁律②：无绕路（渲染路径长度 = 曼哈顿距离）",
  iron.detour.length === 0, iron.detour.slice(0, 4).join(" | "));
ok("★ 铁律③：无悬空端（每端都落在真实端口上）",
  iron.dangling.filter((s) => !s.includes("边数")).length === 0,
  iron.dangling.filter((s) => !s.includes("边数")).slice(0, 4).join(" | "));
ok("审图规则①：端口扇出 ≤ 2（无三线共口）", iron.fanout.length === 0, iron.fanout.slice(0, 4).join(" | "));
ok("审图规则④：T 节点贯通口 1/2 两端都接线（母排没有以 T 节点悬空收尾）",
  iron.tnOpen.length === 0, iron.tnOpen.slice(0, 4).join(" | "));
ok("审图规则④：拐角至少一口接线（无孤儿拐角）", iron.cornerOpen.length === 0, iron.cornerOpen.slice(0, 4).join(" | "));
ok("网表完整性：端子两口都接线（无单端悬空端子）",
  iron.termOpen.length === 0, iron.termOpen.slice(0, 6).join(" | "));
ok("导线共线重叠 = 0（没有两根线画在同一条直线上）", iron.overlap.length === 0, iron.overlap.slice(0, 4).join(" | "));
ok("★ 铁律④：无裸交叉 —— H/V 内部相交全部挂在导线跨接上（改变走向只靠跨接/T节点/拐角）",
  iron.bareCross.length === 0, iron.bareCross.slice(0, 4).join(" | "));
ok("★ 铁律5：系统页每根电缆都挂完整电缆标识（W…: 规格 (用途)，非裸线号码）",
  iron.noCableId.length === 0, iron.noCableId.slice(0, 4).join(" | "));
ok("中断点方向与导线走向一致（bottom↔垂直 / right↔水平）",
  iron.ipDir.length === 0, iron.ipDir.slice(0, 4).join(" | "));
ok("中断点成对出现（页内 ≥2 同电位，或带跨页参考）",
  iron.ipUnpaired.length === 0, iron.ipUnpaired.slice(0, 4).join(" | "));

// 5c. 母排层次与跨接布置（正反转主回路的几何核心）
{
  const cells = cellsOf("rev-main");
  const nodes = cells.filter((c) => c.shape !== "edge");
  const edges = cells.filter((c) => c.shape === "edge");
  const byId = {};
  for (const c of nodes) byId[c.id] = c;
  const world = (id, port) => {
    const c = byId[id]; if (!c) return null;
    const pb = c.data && c.data.portBase;
    if (!pb || !pb[port]) return null;
    return { x: c.position.x + pb[port].x, y: c.position.y + pb[port].y };
  };
  // 每个跨接的 H 通道必须落在某条母排高度上、V 通道必须被某根 KM 输出竖线穿过
  const jumperUse = [];
  for (const c of nodes) {
    if (!c.data || c.data.symbolType !== "Wire_Jumper") continue;
    const h1 = world(c.id, "H1"), h2 = world(c.id, "H2"), v1 = world(c.id, "V1"), v2 = world(c.id, "V2");
    if (!h1 || !h2 || !v1 || !v2) { jumperUse.push(`${c.id} 端口缺失`); continue; }
    const busLevels = [315, 365, 405];
    const onBus = busLevels.some((y) => Math.abs(h1.y - y) < 0.75 && Math.abs(h2.y - y) < 0.75);
    const vertical = Math.abs(v1.x - v2.x) < 0.75;
    // H 通道左右两端必须各有一段母排导线接着（不是悬空跨接）
    const touched = edges.filter((e) => {
      const s = e.source, t = e.target;
      return [s, t].some((tt) => tt && tt.cell === c.id);
    }).length;
    if (!onBus) jumperUse.push(`${c.id} H 通道不在母排高度上 (y=${h1.y})`);
    if (!vertical) jumperUse.push(`${c.id} V 通道不垂直`);
    if (touched < 4) jumperUse.push(`${c.id} 只接了 ${touched} 根导线（H1/H2/V1/V2 应各一根）`);
  }
  ok("6 个导线跨接全部骑在母排高度上、四口各接一根导线（相交不相连）",
    jumperUse.length === 0, jumperUse.slice(0, 4).join(" | "));
  // 跨接之间互不重叠（二维包围盒，至少留 1px 间隙）
  const jb = nodes.filter((c) => c.data && c.data.symbolType === "Wire_Jumper")
    .map((c) => ({ id: c.id, x1: c.position.x, y1: c.position.y, x2: c.position.x + c.size.width, y2: c.position.y + c.size.height }));
  let jOverlap = [];
  for (let i = 0; i < jb.length; i++) {
    for (let j = i + 1; j < jb.length; j++) {
      const a = jb[i], b = jb[j];
      if (a.x1 < b.x2 && b.x1 < a.x2 && a.y1 < b.y2 && b.y1 < a.y2) jOverlap.push(`${a.id}↔${b.id}`);
    }
  }
  ok("同页跨接盒互不重叠（二维包围盒）", jOverlap.length === 0, jOverlap.join(" | "));
}

// ══════════════════════════════════════════════════════════════════════════
//  6. 关联参考（中断点跨页 ref / 继电器接触器 xref）
// ══════════════════════════════════════════════════════════════════════════
section("6. 关联参考");
{
  let intTotal = 0, intWithRef = 0, devTotal = 0, devWithXref = 0;
  const sampleRef = [];
  const potRefs = {};
  for (const p of pages) {
    let d = null;
    try { d = JSON.parse(g(p, "JsonContent")); } catch { continue; }
    for (const c of d.cells) {
      if (c.shape === "edge") continue;
      const st = c.data && c.data.symbolType;
      const at = c.attrs || {};
      if (st === "InterruptionPoint") {
        intTotal++;
        const t = g(at, "ref") && g(at, "ref").text;
        const key = String((c.data && c.data.label) || "").toUpperCase();
        if (t && /^\/(\d+\.)?\d/.test(String(t))) {
          intWithRef++;
          if (sampleRef.length < 4) sampleRef.push(`${c.id}:${t}`);
          (potRefs[key] = potRefs[key] || []).push(String(t));
        }
      }
      if (/^(KA|KM|KT|FR)_/.test(st || "")) {
        devTotal++;
        const t = g(at, "xref") && g(at, "xref").text;
        if (t && String(t).trim().length > 0) devWithXref++;
      }
    }
  }
  ok("★ 中断点关联参考：全部 15 只中断点都算出跨页「页.列」",
    intTotal === 15 && intWithRef === intTotal, `${intWithRef}/${intTotal}  例:${sampleRef.join(" ")}`);
  ok("★ 继电器/接触器/热继电器关联参考：跨页表示都算出「页.列」",
    devTotal > 0 && devWithXref === devTotal, `${devWithXref}/${devTotal} 个表示带 xref`);
  // 三相跨页指向：380V 页的 L1/L2/L3 出线必须指向主回路页（第 8 页）
  const powerRefs = {};
  for (const p of pages) {
    if (g(p, "Id") !== "rev-power") continue;
    const d = JSON.parse(g(p, "JsonContent"));
    for (const c of d.cells) {
      if (c.shape === "edge" || !c.data || c.data.symbolType !== "InterruptionPoint") continue;
      const t = c.attrs && c.attrs.ref && c.attrs.ref.text;
      if (t) powerRefs[String(c.data.label).toUpperCase()] = String(t);
    }
  }
  ok("380V 页 L1/L2/L3 出线中断点的参考指向主回路页（/8.x）",
    ["L1", "L2", "L3"].every((k) => (powerRefs[k] || "").includes("/8.")),
    JSON.stringify(powerRefs));
  ok("380V 页控制火线 L1 的参考同时指向主回路与控制回路（/8.x + /9.x）",
    (powerRefs["L1"] || "").includes("/9."), powerRefs["L1"]);
  ok("380V 页 N / PE 出线参考分别指向控制回路 / 主回路",
    (powerRefs["N"] || "").includes("/9.") && (powerRefs["PE"] || "").includes("/8."),
    `N:${powerRefs["N"]} PE:${powerRefs["PE"]}`);
}

report();

function report() {
  const failed = out.filter((l) => l.startsWith("FAIL"));
  console.log(out.join("\n"));
  console.log(`\n══════ 合计：${pass} PASS / ${fail} FAIL ══════`);
  if (fail) { failed.slice(0, 30).forEach((l) => console.log(l)); process.exit(1); }
}
