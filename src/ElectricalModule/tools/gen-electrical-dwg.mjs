#!/usr/bin/env node
// ============================================================
// 通用电气图生成 → DWG 导出引擎（AI 测试全流程用）
//
//   输入：一份 spec JSON（AI 按 cadprompt.md 的规范从自然语言需求产出）
//   输出：.elecproj（可再导入应用）+ DXF + DWG
//
//   链路：spec → headless Chrome 逐页 buildPageFromSpec（符号尺寸/端口由
//         SYMBOL_DEFS 真源补齐）→ 报表引擎回填表格页 → 关联参考 → 审计
//         → .elecproj → 逐页 loadDiagram + exportCadEntities → DXF AC1027
//         → OpenCADStudio.exe --export → .dwg（魔术字节校验）
//
// 用法：
//   node gen-electrical-dwg.mjs --spec spec.json --out out.dwg
//   node gen-electrical-dwg.mjs --spec spec.json --out out.dwg \
//        --elecproj keep.elecproj --cad-exe <OpenCADStudio.exe>
//   node gen-electrical-dwg.mjs --spec spec.json --diag      # 只体检不导出
//
// spec 格式（最小可用）：
//   {
//     "projectName": "我的工程", "projectNo": "XXX-2026-001",
//     "pages": [
//       { "id": "p1", "title": "380V 主电源", "pageIndex": 1,
//         "sheetKind": "schematic", "frame": "A3_Landscape",
//         "nodes": [ { "id": "g1", "type": "Breaker_3P", "x": 200, "y": 120,
//                      "label": "QF1", "attributes": { "规格型号": "..." } } ],
//         "edges": [ { "from": "g1", "fromPort": "1", "to": "g2", "toPort": "3",
//                      "wireNumber": "L1", "vertices": null, "potential": "L1" } ] }
//     ]
//   }
//   完整规范见 cadprompt.md / references/cad.md。
// ============================================================
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import {
    INJECT_BUILDER, INJECT_AUDIT, INJECT_ALIASES,
    toPageSpec, applyCrossRefsToPageJson,
    TABLE_FORM_FILES, defaultStructureManager,
} from "./page-builder-inject.js";
import { buildReport } from "./report-engine.mjs";
import {
    openCdpPage, buildDxf, runCadExport, verifyDwg,
    entityPoints, boundsOf, translate, txt,
} from "./export-demo-dwg.mjs";

const __dirname = dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = resolve(__dirname, "../../..");
const pickRepo = (rel) => { const p = resolve(__dirname, rel); return existsSync(p) ? p : resolve(REPO_ROOT, rel); };
const INDEX_HTML = pickRepo("src/TestStudio/wwwroot/Electrical/index.html");

function argValue(name, fallback) {
  const idx = process.argv.indexOf("--" + name);
  if (idx >= 0 && idx + 1 < process.argv.length) return process.argv[idx + 1];
  const eq = process.argv.find((a) => a.startsWith("--" + name + "="));
  if (eq) return eq.slice(name.length + 3);
  return fallback;
}
const SPEC = resolve(argValue("spec", ""));
const OUT = resolve(argValue("out", ""));
const ELECPROJ = argValue("elecproj", "");          // 留空 = 不落盘（--out.dwg 同目录同名）
const CAD_EXE = argValue("cad-exe", process.env.OPENCADSTUDIO_EXE ||
  "D:/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/tools/OpenCADStudio.exe");
const COLS = Math.max(1, Number(argValue("cols", "4")));
const GAP = Math.max(20, Number(argValue("gap", "120")));
const DIAG = process.argv.includes("--diag");
const PAGE_FILTER = argValue("pages", "").split(",").map((s) => s.trim()).filter(Boolean).map(Number);

if (!SPEC || !existsSync(SPEC)) { console.error("请用 --spec <spec.json> 指定输入（且文件必须存在）"); process.exit(2); }
if (!DIAG && !OUT) { console.error("请用 --out <x.dwg|x.dxf> 指定输出，或加 --diag 只体检"); process.exit(2); }

const spec = JSON.parse(readFileSync(SPEC, "utf8"));
const projectName = spec.projectName || "未命名工程";
const author = spec.author || "AI 生成";
const created = spec.created || new Date().toISOString().slice(0, 19).replace("T", " ");
const pages = (spec.pages || []).map((p, i) => ({
  ...p,
  id: p.id || ("p" + (i + 1)),
  pageIndex: p.pageIndex || i + 1,
  sheetKind: p.sheetKind || "schematic",
}))
  .filter((p) => PAGE_FILTER.length === 0 || PAGE_FILTER.includes(p.pageIndex));
if (!pages.length) { console.error("spec 中没有页面"); process.exit(2); }

const ctx = {
  author, company: spec.company || "", created,
  projectNo: spec.projectNo || "", pageCount: pages.length,
  macros: Object.assign({ PROJECT_NO: spec.projectNo || "" }, spec.macros || {}),
};

/** 报表引擎：扫描全工程 → 表格页行数据（与 build-demo-project.mjs 同构） */
async function computeReportTables(ev, built) {
  const fbRaw = await ev(`JSON.stringify(window.__symbolNameFallback || {})`);
  const fb = JSON.parse(fbRaw || "{}");
  const symbolNames = {};
  Object.keys(fb).forEach((k) => { symbolNames[k] = (fb[k] && fb[k].name) || k; });
  const reportPages = built.map(({ p, res }) => {
    let cells = [];
    try { cells = JSON.parse(res.json).cells || []; } catch { /* 坏页按空处理 */ }
    return {
      id: p.id, title: p.title,
      higher: p.higher || "GP", location: p.location || "GPDB",
      docType: p.docType || "EFS1", pageIndex: p.pageIndex,
      pageDesc: p.pageDesc || "", form: p.tableForm || "",
      cells,
    };
  });
  return buildReport(reportPages, { macros: ctx.macros, structureManager: defaultStructureManager(), symbolNames });
}

async function main() {
  const page = await openCdpPage(INDEX_HTML, "window.graph && window.SYMBOL_DEFS && window.exportDiagramSync");
  const { ev, close } = page;
  try {
    await ev(INJECT_BUILDER);
    await ev(INJECT_AUDIT);
    await ev(INJECT_ALIASES);

    // ── 体检：符号白名单 ────────────────────────────────────────────
    const usedTypes = pages.flatMap((p) => (p.nodes || []).map((x) => x.type));
    const diag = await ev(`(function(){
      var r = { unknownSymbols: [], defs: 0, forms: [] };
      r.defs = Object.keys(window.SYMBOL_DEFS).length;
      r.forms = (window.ELECTRICAL_TABLE_FORMS||[]).map(function(f){return f.symbolType;});
      return r;
    })()`);
    const unknown = await ev(`JSON.stringify(${JSON.stringify(usedTypes)}.filter(function(t){ return t && !window.SYMBOL_DEFS[t]; }).filter(function(v,i,a){return a.indexOf(v)===i;}))`);
    const unknownList = JSON.parse(unknown || "[]");
    console.log(`── 体检 ──\n符号库 ${diag.defs} 项；表单: ${(diag.forms || []).join(", ") || "无"}`);
    console.log("未定义符号:", unknownList.length ? unknownList.join(", ") : "无 ✔");
    if (unknownList.length) { console.error("✗ spec 里有符号库未定义的类型，请先在 cadprompt.md 的符号表中选择"); process.exit(3); }

    // ── 第一遍：逐页真渲染 ─────────────────────────────────────────
    const built = [];
    for (const p of pages) {
      const res = await ev(`window.buildPageFromSpec(${JSON.stringify(toPageSpec(p, ctx))})`);
      built.push({ p, res });
      if (!res || !res.ok) console.error(`✗ ${p.title} —— ${(res && res.errors || []).join("; ")}`);
    }

    // ── 报表引擎：只回填声明了 tableForm 的页 ──────────────────────
    const tablePages = built.filter((b) => b.p.tableForm);
    if (tablePages.length) {
      try {
        const report = await computeReportTables(ev, built.filter((b) => b.res && b.res.ok));
        for (const b of tablePages) {
          const r = report.perPage[b.p.id];
          if (!r) continue;
          b.p.__reportTables = r.tables || null;
          b.p.__reportMacros = r.macros || null;
          if (r.formAttrs) b.p.formAttrs = Object.assign({}, b.p.formAttrs, r.formAttrs);
          b.res = await ev(`window.buildPageFromSpec(${JSON.stringify(toPageSpec(b.p, ctx))})`);
          if (!b.res || !b.res.ok) console.error(`✗ 报表回填失败 ${b.p.title} —— ${(b.res && b.errors || []).join("; ")}`);
        }
        console.log(`── 报表引擎：回填 ${tablePages.length} 个表格页 ✔`);
      } catch (e) { console.error("报表引擎失败（不影响图纸页）: " + (e && e.message || e)); }
    }

    // ── 审计：越界 / 压标题栏 / 孤儿边 ─────────────────────────────
    console.log("── 逐页审计 ──");
    let bad = 0;
    for (const { p, res } of built) {
      if (!res || !res.ok) { bad++; continue; }
      const audit = await ev(`window.auditPageJson(${JSON.stringify(res.json)})`);
      const errs = (res.errors || []).concat(audit.errors || []);
      if (errs.length) bad++;
      const cells = JSON.parse(res.json).cells.length;
      console.log(`${errs.length ? "✗" : "✓"} ${String(p.title).padEnd(24, " ")} cells=${String(cells).padStart(3)} `
        + `越界:${audit.outside} 压标题栏:${audit.titleBlockHit} 孤儿边:${audit.dangling} ${errs.slice(0, 3).join("; ")}`);
    }

    // ── 关联参考 ───────────────────────────────────────────────────
    const okPages = built.filter((b) => b.res && b.res.ok).map((b) => ({
      id: b.p.id, pageIndex: b.p.pageIndex, json: b.res.json, p: b.p,
    }));
    if (okPages.length) {
      const xrPayload = JSON.stringify(okPages.map((p) => ({ id: p.id, pageIndex: p.pageIndex, json: p.json })));
      const xrefRaw = await ev(`window.computeProjectCrossRefs(${JSON.stringify(xrPayload)})`);
      let xref = null;
      try { xref = JSON.parse(xrefRaw); } catch { /* ignore */ }
      if (xref && xref.ok) console.log(`── 关联参考：${xref.count} 处 ✔`);
      else console.error("关联参考计算失败（不影响几何导出）");
      for (const p of okPages) {
        const refs = (xref && xref.pages && xref.pages[p.id]) || {};
        p.json = applyCrossRefsToPageJson(p.json, refs);
      }
    }

    if (bad) { console.error(`\n✗ ${bad} 页存在结构问题，请修正 spec 后重跑`); process.exit(4); }

    // ── 落 .elecproj ──────────────────────────────────────────────
    const outPages = okPages.map((p) => ({
      Id: p.id, Title: p.p.title, FilePath: null, PageName: p.p.title,
      SheetKind: p.p.sheetKind, JsonContent: p.json,
      Metadata: {
        title: p.p.title, author, company: ctx.company, createTime: created, updateTime: created,
        description: p.p.pageDesc || "", sheetKind: p.p.sheetKind,
      },
      IsDirty: false, IsSelected: false,
      HigherLevel: p.p.higher || "GP", Location: p.p.location || "GPDB",
      DocType: p.p.docType || "EFS1", PageIndex: p.p.pageIndex,
      PageType: p.p.pageType || "多线原理图 (交互式)", PageDescription: p.p.pageDesc || "原理图",
      FrameName: p.p.tableForm ? "无图框" : "A3_Landscape",
      Scale: "1:1", GridSize: "4.00 mm", Industry: "电气工程",
      TableFormName: p.p.tableForm || "",
      TableFormFile: p.p.tableForm ? (TABLE_FORM_FILES[p.p.tableForm] || "") : "",
    }));
    const elecproj = {
      Id: "genproject00000000000000000001",
      ProjectName: projectName, ProjectFilePath: null,
      Pages: outPages,
      StructureManager: defaultStructureManager(),
      ProjectProperties: [], IsExpanded: true, IsClosed: false, IsBuiltIn: false,
    };
    let elecprojPath = ELECPROJ ? resolve(ELECPROJ) : null;
    if (!elecprojPath && OUT) elecprojPath = resolve(OUT.replace(/\.[^.]+$/, "")) + ".elecproj";
    if (elecprojPath) {
      mkdirSync(dirname(elecprojPath), { recursive: true });
      writeFileSync(elecprojPath, JSON.stringify(elecproj, null, 2), "utf8");
      console.log(`\n.elecproj → ${elecprojPath}（${outPages.length} 页）`);
    }
    if (DIAG) { console.log(`--diag：${bad ? bad + " 页异常" : "全部通过"}（未导出 DWG）`); return; }

    // ── DWG 导出（与 export-demo-dwg.mjs 同一链路）─────────────────
    if (!existsSync(CAD_EXE)) { console.error("找不到 OpenCADStudio.exe: " + CAD_EXE); process.exit(2); }
    const prepared = [];
    for (const p of okPages) {
      await ev(`window.loadDiagram(${JSON.stringify(p.json)}); window.zoomToFitAndSync && window.zoomToFitAndSync({padding:40,maxScale:1.2}); true`);
      await new Promise((r) => setTimeout(r, 180));
      const geo = JSON.parse((await ev(`window.exportCadEntities()`)) || "{}");
      if (geo.error) throw new Error(`${p.p.title}: ${geo.error}`);
      if (!geo.entities || !geo.entities.length) throw new Error(`${p.p.title} 没有可导出图元`);
      const b = boundsOf(geo.entities);
      prepared.push({ page: p.p, entities: geo.entities, bounds: b });
      console.log(`✓ ${String(p.p.pageIndex).padStart(2, " ")} ${p.p.title}  图元 ${geo.entities.length}  尺寸 ${(b.maxX - b.minX).toFixed(0)}x${(b.maxY - b.minY).toFixed(0)}`);
    }
    const widths = prepared.map((x) => x.bounds.maxX - x.bounds.minX);
    const heights = prepared.map((x) => x.bounds.maxY - x.bounds.minY);
    const cellW = Math.max(...widths), cellH = Math.max(...heights);
    let laid = [];
    prepared.forEach((x, i) => {
      const col = i % COLS, row = Math.floor(i / COLS);
      const baseX = col * (cellW + GAP), baseY = row * (cellH + GAP);
      const dx = baseX - x.bounds.minX, dy = baseY - x.bounds.minY;
      const list = x.entities.map((e) => translate(e, dx, dy));
      list.push({
        type: "Text", layer: "OCS_TEXT", color: 7,
        value: `Sheet ${x.page.pageIndex}/${prepared.length}  ${x.page.title}`,
        position: [baseX, baseY - 34], height: 18, rotation_deg: 0,
      });
      laid.push(...list);
    });
    const b0 = boundsOf(laid);
    const gx = 100 - b0.minX, gy = 100 - b0.minY;
    const entities = laid.map((e) => translate(e, gx, gy));
    const bounds = boundsOf(entities);

    mkdirSync(dirname(OUT), { recursive: true });
    const dxfPath = resolve(dirname(OUT), txt(projectName).replace(/[\\/:*?"<>|]/g, "_") + ".dxf");
    writeFileSync(dxfPath, buildDxf(entities, bounds), "utf8");
    console.log(`DXF 已生成: ${dxfPath}  图元 ${entities.length}`);

    if (OUT.toLowerCase().endsWith(".dxf")) {
      writeFileSync(OUT, readFileSync(dxfPath, "utf8"), "utf8");
      console.log(`DXF 目标: ${OUT}`);
      return;
    }
    const r = await runCadExport(CAD_EXE, dxfPath, OUT);
    const out = ((r.stdout || "") + "\n" + (r.stderr || "")).split(/\r?\n/)
      .filter((l) => l.trim() && !/^\[gpu\]/i.test(l)).join("\n");
    if (r.error) console.error("CAD 进程调用异常: " + String(r.error));
    if (out) console.log(out);
    const verified = verifyDwg(OUT);
    if (!verified) throw new Error("OpenCADStudio 未产出合法 DWG（退出码 " + r.status + "）");
    console.log(`DWG 已生成: ${OUT}  ${verified}`);
  } finally {
    await close();
  }
}

main().catch((e) => { console.error("生成失败: " + (e?.stack || e)); process.exit(1); });
