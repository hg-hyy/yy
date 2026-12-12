#!/usr/bin/env node
// probe-interruption-bug.mjs —— 中断点/T节点 复现诊断（2026-10-28）
// 现象：① 放置 T 节点到导线上出现"大箭头" ② 中断点严重 bug
// 判据：真实 DOM 检查 T 节点 / 中断点的 markup path d、端口、方向几何
import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const PROJ = "C:/Users/Administrator/Desktop/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/ElectricalProjects/PLC控制电机起保停（内置）/PLC控制电机起保停.elecproj";

const CAND = [process.env.CHROME_PATH, "C:/Program Files/Google/Chrome/Application/chrome.exe", "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe"].filter(Boolean);
const browser = CAND.find(p => p && existsSync(p));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const freePort = () => new Promise((res, rej) => { const s = net.createServer(); s.unref(); s.on("error", rej); s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); }); });

class Cdp {
  constructor(ws) { this.ws = ws; this.id = 0; this.p = new Map(); ws.addEventListener("message", ev => { const m = JSON.parse(ev.data); if (m.id && this.p.has(m.id)) { const { r, j } = this.p.get(m.id); this.p.delete(m.id); m.error ? j(new Error(JSON.stringify(m.error))) : r(m.result); } }); }
  send(method, params = {}, sid) { const id = ++this.id; const payload = { id, method, params }; if (sid) payload.sessionId = sid; return new Promise((r, j) => { this.p.set(id, { r, j }); this.ws.send(JSON.stringify(payload)); setTimeout(() => { if (this.p.delete(id)) j(new Error(method + " timeout")); }, 30000); }); }
  async ev(x, sid) { const rr = await this.send("Runtime.evaluate", { expression: x, returnByValue: true, awaitPromise: true }, sid); if (rr.exceptionDetails) throw new Error(rr.exceptionDetails.exception?.description || rr.exceptionDetails.text); return rr.result.value; }
}

let pass = 0, fail = 0;
const ok = (name, cond, extra) => { console.log(`  ${cond ? "✓" : "✗"} ${name}${extra ? "  [" + extra + "]" : ""}`); cond ? pass++ : fail++; };

async function main() {
  const proj = JSON.parse(readFileSync(PROJ, "utf8"));
  const page = proj.Pages.find(p => p.Title === "电机控制") || proj.Pages[8];
  console.log("工程=PLC控制电机起保停（内置） 页=" + page.Title);

  const port = await freePort();
  const child = spawn(browser, ["--headless=new", "--disable-gpu", "--no-sandbox", "--allow-file-access-from-files", "--window-size=1600,1000", "--user-data-dir=" + (process.env.TEMP || "/tmp") + "/ipbug-" + Date.now(), "--remote-debugging-port=" + port, "about:blank"], { stdio: "ignore" });
  try {
    await sleep(900);
    const list = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
    const ws = new WebSocket(list.find(t => t.type === "page").webSocketDebuggerUrl);
    await new Promise(r => ws.addEventListener("open", r, { once: true }));
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX.replace(/\\/g, "/") + "?_ts=" + Date.now() });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    const ev = (x) => cdp.ev(x, sessionId);

    for (let i = 0; i < 200; i++) { await sleep(200); if (await ev("!!(window.graph && window.createComponentAt)")) break; }
    await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
    await sleep(1200);

    // A. 现有中断点几何体检（方向 vs 图形 d 是否同源）
    console.log("\nA. 现有中断点几何体检");
    const ipReport = await ev(`(() => {
      const out = [];
      graph.getNodes().forEach(n => {
        const d = n.getData() || {};
        if (d.symbolType !== "InterruptionPoint") return;
        const dir = window.normalizeInterruptionDirection(d.direction);
        const cfg = window.INTERRUPTION_DIRECTIONS[dir];
        const arrowD = n.getAttrByPath ? n.getAttrByPath("arrow/d") : null;
        const stemD = n.getAttrByPath ? n.getAttrByPath("stem/d") : null;
        out.push({ id: n.id, label: d.label, dir, arrowD, expectArrow: cfg && cfg.arrowD, arrowOk: arrowD === (cfg && cfg.arrowD), stemOk: stemD === (cfg && cfg.stemD) });
      });
      return out;
    })()`);
    ipReport.forEach(r => ok(`中断点 ${r.label}(${r.dir}) 几何同源`, r.arrowOk && r.stemOk, `arrow=${r.arrowD} expect=${r.expectArrow}`));

    // B. 找一条水平导线，在其上放 T 节点，看是否出现异常
    console.log("\nB. 导线上放 T 节点（breakWireWithTNode）");
    const tResult = await ev(`(() => {
      // 找一条有中点的水平导线
      const edges = graph.getEdges().filter(e => e.getData && !(e.getData()||{}).isDimension);
      let target = null;
      for (const e of edges) {
        const sp = e.getSourcePoint(), tp = e.getTargetPoint();
        if (sp && tp && Math.abs(sp.y - tp.y) < 1 && Math.abs(sp.x - tp.x) > 20) { target = e; break; }
      }
      if (!target) return { err: "no horizontal edge" };
      const sp = target.getSourcePoint(), tp = target.getTargetPoint();
      const mx = (sp.x + tp.x) / 2, my = (sp.y + tp.y) / 2;
      const before = graph.getEdges().length;
      const dot = window.breakWireWithTNode(target, mx, my);
      const after = graph.getEdges().length;
      // 检查新 T 节点 markup 有没有箭头
      let tnodeMarkup = null, tnodeArrows = 0;
      if (dot) {
        const view = graph.findViewByCell(dot);
        if (view && view.container) {
          const paths = view.container.querySelectorAll("path");
          const ds = Array.from(paths).map(p => p.getAttribute("d"));
          tnodeMarkup = ds;
          // 检查是否有三角形箭头（M x y L ... Z 且点数=4 且面积小）
        }
      }
      return { before, after, dotId: dot && dot.id, dotType: dot && dot.data && dot.data.symbolType, tnodeMarkup };
    })()`);
    console.log("  T节点打断:", JSON.stringify(tResult));
    ok("T 节点打断后导线数 +1（原1线→2线）", tResult.before + 1 === tResult.after, `${tResult.before}→${tResult.after}`);
    ok("打断产物是 TNode 类型", tResult.dotType === "TNode", tResult.dotType);
    if (tResult.tnodeMarkup) {
      // 检查是否混入中断点箭头（三角形 Z 闭合 + 极小尺寸）
      const triCount = tResult.tnodeMarkup.filter(d => d && d.trim().endsWith("Z") && d.split(/[ML\s]+/).length <= 6).length;
      ok("T 节点 markup 无三角箭头", triCount === 0, `三角路径数=${triCount}`);
      console.log("  T节点 paths:", JSON.stringify(tResult.tnodeMarkup));
    }

    // C. 中断点 Tab 旋转 4 方向几何
    console.log("\nC. 中断点 Tab 旋转");
    const rotReport = await ev(`(() => {
      const ip = graph.getNodes().find(n => (n.getData()||{}).symbolType === "InterruptionPoint");
      if (!ip) return { err: "no IP" };
      const seq = [];
      for (let i = 0; i < 4; i++) {
        window.rotateInterruptionPoint(ip);
        const d = ip.getData() || {};
        const dir = window.normalizeInterruptionDirection(d.direction);
        const cfg = window.INTERRUPTION_DIRECTIONS[dir];
        const arrowD = ip.getAttrByPath("arrow/d");
        seq.push({ dir, arrowOk: arrowD === cfg.arrowD, arrowD });
      }
      return seq;
    })()`);
    if (rotReport.err) { console.log("  ", rotReport.err); } else {
      rotReport.forEach((r, i) => ok(`旋转${i} ${r.dir} 箭头几何正确`, r.arrowOk, r.arrowD));
    }

    console.log(`\n合计：${pass} PASS / ${fail} FAIL`);
    ws.close();
  } finally { child.kill(); }
}
main().catch(e => { console.error("探针异常:", e.message); process.exit(1); });
