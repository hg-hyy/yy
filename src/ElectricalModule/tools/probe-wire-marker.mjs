#!/usr/bin/env node
// ====
// 导线箭头（targetMarker）语义探针
//
//   目的：确定 X6 中"去掉箭头"的正确写法。
//   X6 的 Cell.attr(path, null) 实际会 **删除** 该 key（removeAttrByPath），
//   而 X6 Edge 的默认 attrs 是 { line: { stroke:'#333', strokeWidth:2, targetMarker:'classic' } }，
//   所以"删 key"可能反而让默认箭头回来。
//
//   本探针在真实页面上逐种写法验证渲染结果（看 edge 视图 DOM 里有没有 marker 路径）。
//
//   用法：node probe-wire-marker.mjs --browser "C:/.../msedge.exe"
// ====

import { spawn } from "node:child_process";
import { existsSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
].filter(Boolean);

function findBrowser() {
  const cli = process.argv.indexOf("--browser");
  if (cli >= 0 && process.argv[cli + 1]) return process.argv[cli + 1];
  const hit = CANDIDATES.find((p) => existsSync(p));
  if (!hit) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
  return hit;
}
const freePort = () => new Promise((res, rej) => {
  const s = net.createServer(); s.unref();
  s.on("error", rej);
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
});
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitHttp(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try { const r = await fetch(url); if (r.ok) return await r.json(); } catch { /* pending */ }
    await sleep(120);
  }
  throw new Error("等待 DevTools 端点超时: " + url);
}
class Cdp {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
    ws.addEventListener("message", (ev) => {
      const m = JSON.parse(ev.data);
      if (m.id && this.pending.has(m.id)) {
        const { resolve, reject } = this.pending.get(m.id);
        this.pending.delete(m.id);
        m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result);
      }
    });
  }
  send(method, params = {}, sessionId) {
    const id = ++this.id;
    const payload = { id, method, params };
    if (sessionId) payload.sessionId = sessionId;
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.ws.send(JSON.stringify(payload));
    });
  }
}

// 在页面里跑的探针：逐种写法建一条导线，等渲染完成后检查真实 SVG DOM
const INJECT = `
window.__probeWireMarker = async function () {
  var out = { tests: [], edgeDefault: null, containerSize: null };
  var frame = function () { return new Promise(function (r) { requestAnimationFrame(function () { setTimeout(r, 250); }); }); };
  try {
    out.edgeDefault = JSON.stringify((window.X6.Shape.Edge.defaults && window.X6.Shape.Edge.defaults.attrs) || null);
  } catch (e) { out.edgeDefault = "ERR " + e.message; }
  try {
    var c = document.getElementById("container");
    out.containerSize = c ? (c.clientWidth + "x" + c.clientHeight) : "no #container";
  } catch (e) { out.containerSize = "ERR"; }

  function build(nodes, edges) {
    var cells = [];
    nodes.forEach(function (d) {
      var def = window.SYMBOL_DEFS[d.type] || {};
      cells.push({
        shape: "electrical-symbol", id: d.id,
        position: { x: d.x, y: d.y },
        size: { width: def.width || 60, height: def.height || 60 },
        zIndex: 100, data: { symbolType: d.type, label: d.label || d.id }
      });
    });
    edges.forEach(function (e) { cells.push(e); });
    window.loadDiagram(JSON.stringify({ cells: cells }));
  }

  // 全图 SVG 里 marker 元素 / marker-end 的总数（最可靠）
  function svgStats() {
    var svg = document.querySelector(".x6-graph-svg") || document.querySelector("svg");
    if (!svg) return { err: "no svg" };
    var markerEls = svg.querySelectorAll("marker").length;
    var withMarkerEnd = svg.querySelectorAll("[marker-end]").length;
    var withMarkerStart = svg.querySelectorAll("[marker-start]").length;
    return { markerEls: markerEls, markerEnd: withMarkerEnd, markerStart: withMarkerStart };
  }

  function inspect(id) {
    var cell = graph.getCellById(id);
    if (!cell) return { err: "no cell " + id };
    var view = null;
    try { view = (graph.findViewByCell && graph.findViewByCell(cell)) || (graph.renderer && graph.renderer.findViewByCell && graph.renderer.findViewByCell(cell)); } catch (e) { }
    if (!view || !view.container) return { err: "no view container " + id, attrsLine: safeLine(cell) };
    var el = view.container;
    var paths = el.querySelectorAll("path");
    var markerEnd = [];
    paths.forEach(function (p) { var m = p.getAttribute("marker-end"); if (m) markerEnd.push(m); });
    var g = el.querySelector("g");
    return {
      pathCount: paths.length,
      markerEnd: markerEnd,
      markerChildCount: el.querySelectorAll("marker").length,
      html: el.outerHTML.slice(0, 400),
      attrsLine: safeLine(cell)
    };
  }
  function safeLine(cell) { try { return JSON.stringify(cell.getAttrs().line || {}); } catch (e) { return "ERR"; } }

  function bare(id) {
    return { shape: "edge", id: id, source: { cell: "n1", port: "1" }, target: { cell: "n2", port: "1" }, zIndex: 10, data: { wireNumber: id } };
  }
  var nodes = [
    { id: "n1", type: "QF", x: 200, y: 300, label: "QF1" },
    { id: "n2", type: "QF", x: 700, y: 300, label: "QF2" }
  ];

  // T1: 裸 JSON 导线（演示项目现状）—— 期待：有箭头
  build(nodes, [bare("e1")]);
  await frame();
  out.tests.push({ name: "T1 bare JSON (demo现状)", svg: svgStats(), r: inspect("e1") });

  // T2: 构造时给 targetMarker:null（createEdge 写法，不走 loadDiagram 归一）
  graph.clearCells();
  var n1 = graph.addNode({ shape: "electrical-symbol", id: "n1", x: 200, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF1" } });
  var n2 = graph.addNode({ shape: "electrical-symbol", id: "n2", x: 700, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF2" } });
  graph.addEdge({ shape: "edge", id: "e2", source: { cell: "n1", port: "1" }, target: { cell: "n2", port: "1" }, attrs: { line: { stroke: "#38BDF8", strokeWidth: 0.5, targetMarker: null, sourceMarker: null } } });
  await frame();
  out.tests.push({ name: "T2 ctor attrs targetMarker:null", svg: svgStats(), r: inspect("e2") });

  // T3: 裸 + attr('line/targetMarker', null)  ← 我当前 normalizeWireStyle 的写法
  graph.clearCells();
  graph.addNode({ shape: "electrical-symbol", id: "n1", x: 200, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF1" } });
  graph.addNode({ shape: "electrical-symbol", id: "n2", x: 700, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF2" } });
  graph.addEdge({ shape: "edge", id: "e3", source: { cell: "n1", port: "1" }, target: { cell: "n2", port: "1" } });
  (function () { var c = graph.getCellById("e3"); c.attr("line/targetMarker", null); c.attr("line/sourceMarker", null); })();
  await frame();
  out.tests.push({ name: "T3 bare + attr(path,null)", svg: svgStats(), r: inspect("e3") });

  // T4: 裸 + setAttrByPath('line/targetMarker', null)
  graph.clearCells();
  graph.addNode({ shape: "electrical-symbol", id: "n1", x: 200, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF1" } });
  graph.addNode({ shape: "electrical-symbol", id: "n2", x: 700, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF2" } });
  graph.addEdge({ shape: "edge", id: "e4", source: { cell: "n1", port: "1" }, target: { cell: "n2", port: "1" } });
  (function () { var c = graph.getCellById("e4"); c.setAttrByPath("line/targetMarker", null); c.setAttrByPath("line/sourceMarker", null); })();
  await frame();
  out.tests.push({ name: "T4 bare + setAttrByPath(path,null)", svg: svgStats(), r: inspect("e4") });

  // T5: 改 shape 默认（X6.Shape.Edge.config）后建裸导线
  (function () {
    try {
      window.X6.Shape.Edge.config({ attrs: { line: { targetMarker: null, sourceMarker: null } } });
      out.afterConfig = JSON.stringify(window.X6.Shape.Edge.defaults.attrs);
    } catch (e) { out.afterConfig = "ERR " + e.message; }
  })();
  graph.clearCells();
  graph.addNode({ shape: "electrical-symbol", id: "n1", x: 200, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF1" } });
  graph.addNode({ shape: "electrical-symbol", id: "n2", x: 700, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF2" } });
  graph.addEdge({ shape: "edge", id: "e5", source: { cell: "n1", port: "1" }, target: { cell: "n2", port: "1" } });
  await frame();
  out.tests.push({ name: "T5 after Edge.config(targetMarker:null) bare", svg: svgStats(), r: inspect("e5") });

  // T6: 显式箭头（模拟尺寸标注）在 T5 之后是否还能显示
  graph.clearCells();
  graph.addNode({ shape: "electrical-symbol", id: "n1", x: 200, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF1" } });
  graph.addNode({ shape: "electrical-symbol", id: "n2", x: 700, y: 300, width: 60, height: 60, data: { symbolType: "QF", label: "QF2" } });
  graph.addEdge({ shape: "edge", id: "e6", source: { cell: "n1", port: "1" }, target: { cell: "n2", port: "1" }, attrs: { line: { stroke: "#EF4444", strokeWidth: 0.5, targetMarker: { name: "block", width: 10, height: 10 } } } });
  await frame();
  out.tests.push({ name: "T6 explicit block marker survives config", svg: svgStats(), r: inspect("e6") });

  // ── T7/T8：经 loadDiagram（含 normalizeWireStyle）后，特殊导线的 marker 必须保留 ──
  // T7: 尺寸标注线（isDimension:true + block 双箭头）
  build(nodes, [Object.assign(bare("e7"), {
    attrs: { line: { stroke: "#f838bd", strokeWidth: 0.5, sourceMarker: { name: "block", width: 6, height: 4, offset: -3 }, targetMarker: { name: "block", width: 6, height: 4, offset: -3 } } },
    data: { isDimension: true, measuredDistance: 500 }
  })]);
  await frame();
  out.tests.push({ name: "T7 dimension line keeps arrows (via loadDiagram)", svg: svgStats(), r: inspect("e7") });

  // T8: 端子跳线（isTerminalJumper:true + 紫色圆形 marker）
  build(nodes, [Object.assign(bare("e8"), {
    attrs: { line: { stroke: "#A855F7", strokeWidth: 0.5, strokeDasharray: "4,2", sourceMarker: { name: "circle", r: 3, fill: "#A855F7" }, targetMarker: { name: "circle", r: 3, fill: "#A855F7" } } },
    data: { isTerminalJumper: true }
  })]);
  await frame();
  out.tests.push({ name: "T8 terminal jumper keeps circle markers (via loadDiagram)", svg: svgStats(), r: inspect("e8") });

  return out;
};
`;

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "wireprobe-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--window-size=1280,900",
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });

  let ws;
  try {
    const version = await waitHttp(`http://127.0.0.1:${port}/json/version`, 25000);
    ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => {
      ws.addEventListener("open", res, { once: true });
      ws.addEventListener("error", rej, { once: true });
    });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);

    const ev = async (expr) => (await cdp.send("Runtime.evaluate",
      { expression: expr, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;

    const deadline = Date.now() + 60000;
    let ready = false;
    while (Date.now() < deadline) {
      await sleep(300);
      if (await ev("!!(window.graph && window.SYMBOL_DEFS && window.loadDiagram)")) { ready = true; break; }
    }
    if (!ready) { console.error("前端未就绪"); process.exitCode = 3; return; }

    await ev(INJECT);
    const res = await ev("window.__probeWireMarker().then(function(o){return JSON.stringify(o);})");
    console.log(JSON.stringify(JSON.parse(res), null, 2));
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
  }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
