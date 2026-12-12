#!/usr/bin/env node
// 一次性几何诊断：打印指定页所有节点的 bbox + 每条导线的**渲染 path 解析点数**
import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const ELECPROJ = resolve(__dirname, "../../ElectricalModule/Resources/DemoProject.elecproj");
const PAGES = (process.env.PAGES || "380V 主回路与 24V 控制回路|PLC 硬件总览").split("|");
const WAIT = Number(process.env.WAIT || 1200);

const CANDIDATES = [process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe"].filter(Boolean);
const findBrowser = () => { const c = process.argv.indexOf("--browser"); if (c >= 0 && process.argv[c + 1]) return process.argv[c + 1]; const h = CANDIDATES.find((p) => existsSync(p)); if (!h) process.exit(2); return h; };
const freePort = () => new Promise((res, rej) => { const s = net.createServer(); s.unref(); s.on("error", rej); s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); }); });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitHttp(url, t) { const d = Date.now() + t; while (Date.now() < d) { try { const r = await fetch(url); if (r.ok) return await r.json(); } catch { } await sleep(120); } throw new Error("timeout " + url); }
class Cdp {
  constructor(ws) { this.ws = ws; this.id = 0; this.pending = new Map(); ws.addEventListener("message", (ev) => { const m = JSON.parse(ev.data); if (m.id && this.pending.has(m.id)) { const { resolve, reject } = this.pending.get(m.id); this.pending.delete(m.id); m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result); } }); }
  send(method, params = {}, sessionId) { const id = ++this.id; const p = { id, method, params }; if (sessionId) p.sessionId = sessionId; return new Promise((resolve, reject) => { this.pending.set(id, { resolve, reject }); this.ws.send(JSON.stringify(p)); }); }
}

const INJECT = `
window.__geom = function () {
  var nodes = [];
  graph.getNodes().forEach(function (n) {
    var p = n.getPosition(), s = n.getSize();
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    nodes.push({ id: n.id, st: d.symbolType || n.shape || "", x: p.x, y: p.y, w: s.width, h: s.height,
      x1: p.x, y1: p.y, x2: p.x + s.width, y2: p.y + s.height,
      transp: !!(window.__isRoutingTransparentNode && window.__isRoutingTransparentNode(n)) });
  });
  function pathPoints(dAttr) {
    var out = [];
    var cmds = String(dAttr || "").match(/[a-zA-Z][^a-zA-Z]*/g) || [];
    cmds.forEach(function (c) {
      var op = c[0];
      var nums = (c.slice(1).match(/-?\\d*\\.?\\d+(?:e[-+]?\\d+)?/gi) || []).map(Number);
      if (op === "M" || op === "L") { for (var i = 0; i + 1 < nums.length; i += 2) out.push({ x: nums[i], y: nums[i + 1] }); }
      else if (op === "A" && nums.length >= 7) out.push({ x: nums[5], y: nums[6] });
      else if (op === "C" && nums.length >= 6) out.push({ x: nums[4], y: nums[5] });
      else if (op === "Q" && nums.length >= 4) out.push({ x: nums[2], y: nums[3] });
    });
    return out;
  }
  var edges = [];
  graph.getEdges().forEach(function (e) {
    var d = e.getData() || {};
    var view = (graph.findViewByCell && graph.findViewByCell(e)) || null;
    var nPaths = 0, pts = [], raw = "";
    if (view && view.container) {
      var paths = view.container.querySelectorAll("path");
      nPaths = paths.length;
      var vis = paths.length > 1 ? paths[paths.length - 1] : paths[0];
      if (vis) { raw = vis.getAttribute("d") || ""; pts = pathPoints(raw); }
    }
    var r = e.getRouter ? e.getRouter() : null;
    edges.push({ id: e.id, wn: d.wireNumber || "", router: r ? r.name : "", nPaths: nPaths,
      nPts: pts.length, raw: raw.slice(0, 300),
      src: e.getSource(), tgt: e.getTarget(),
      pts: pts.map(function (p) { return Math.round(p.x) + "," + Math.round(p.y); }) });
  });
  return { nodes: nodes, edges: edges };
};
`;

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "wgeom-" + Date.now());
  const child = spawn(browser, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank"], { stdio: "ignore" });
  let ws;
  try {
    const v = await waitHttp(`http://127.0.0.1:${port}/json/version`, 25000);
    ws = new WebSocket(v.webSocketDebuggerUrl);
    await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    const ev = async (x) => (await cdp.send("Runtime.evaluate", { expression: x, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;
    const dl = Date.now() + 60000;
    while (Date.now() < dl) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }
    await ev(INJECT);
    for (const title of PAGES) {
      const page = (proj.Pages || []).find((p) => p.Title === title);
      if (!page) { console.log("找不到页 " + title); continue; }
      await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
      await sleep(WAIT);
      const g = JSON.parse(await ev("JSON.stringify(window.__geom())"));
      console.log("\n================ 页：" + title + " ================");
      console.log("--- 节点 bbox ---");
      for (const n of g.nodes) {
        console.log(`${n.transp ? "·" : "#"} ${String(n.id).padEnd(8)} ${String(n.st).padEnd(24)} x[${n.x1},${n.x2}] y[${n.y1},${n.y2}]`);
      }
      console.log("--- 导线 ---");
      for (const e of g.edges) {
        console.log(`${e.id} [${e.wn}] router=${e.router} paths=${e.nPaths} nPts=${e.nPts} ${e.src.cell}:${e.src.port} -> ${e.tgt.cell}:${e.tgt.port}`);
        console.log(`   pts=${JSON.stringify(e.pts)}`);
      }
    }
  } finally { try { ws && ws.close(); } catch { } try { child.kill(); } catch { }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } } }
}
main().catch((e) => { console.error("失败: " + (e?.stack || e)); process.exit(2); });
