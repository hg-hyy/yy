import { readFileSync } from "node:fs";
import { openCdpPage } from "./export-demo-dwg.mjs";
const INDEX = "D:/TestStudio/src/TestStudio/wwwroot/Electrical/index.html";
const proj = JSON.parse(readFileSync("../Resources/DemoProject.elecproj", "utf8"));
const page = await openCdpPage(INDEX, "window.graph && window.SYMBOL_DEFS && window.exportDiagramSync");
const { ev, close } = page;
const DUMP = `(function(){
  const rows = [];
  const lab = id => { const n = graph.getCellById(id); if(!n) return "?"; const a = n.getAttrs ? n.getAttrs() : n.attrs; return (a&&a.label&&a.label.text) || n.data?.label || n.data?.symbolType || n.id; };
  const type = id => { const n = graph.getCellById(id); return n ? (n.data?.symbolType||"?") : "?"; };
  graph.getEdges().forEach(e => {
    const s = e.getSource(), t = e.getTarget();
    rows.push({ fc: s.cell, fp: s.port||"in", fl: lab(s.cell), ft: type(s.cell),
                tc: t.cell, tp: t.port||"in", tl: lab(t.cell), tt: type(t.cell),
                w: e.data?.wireNumber||"" });
  });
  return JSON.stringify(rows);
})()`;
try {
  for (const idx of [14, 15]) {
    const pg = proj.Pages.find(p => p.PageIndex === idx);
    const jc = JSON.parse(pg.JsonContent);
    await ev(`window.loadDiagram(${JSON.stringify({ cells: jc.cells })}); true`);
    await ev(`new Promise(r=>setTimeout(r,400))`);
    const rows = JSON.parse(await ev(DUMP));
    console.log(`===== page ${idx} ${pg.Title} : ${rows.length} edges =====`);
    for (const r of rows) console.log(`${r.ft.padEnd(22)} ${String(r.fl).slice(0,14).padEnd(15)}:${String(r.fp).padEnd(5)} -> ${r.tt.padEnd(22)} ${String(r.tl).slice(0,14).padEnd(15)}:${String(r.tp).padEnd(5)} W=${r.w}`);
  }
} finally { await close(); }
