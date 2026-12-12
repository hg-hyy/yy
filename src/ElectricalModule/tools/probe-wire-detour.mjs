#!/usr/bin/env node
// ====
// 「导线绕大圈 / 阶梯折」归因探针（真实工程页 + 真实 bundle）
//
//   用户报障：XT 端子到 PLC1 端口，本该一竖一横，实际绕了半个图（右 → 下 → 左）。
//
//   对每条"绕路"的导线输出三个关键量，用来区分两类根因：
//     A) 显式拐点残留（verts > 0）：`__eplanSafeRouter` 必须把顶点当必经航点
//        （修"拖导线不走直角"的代价），一旦顶点是旧路由固化的废弃拐点，
//        每段各自绕 → 阶梯 / 大回环，且用户拖不掉（模型里就长这样）。
//     B) 幽灵障碍（verts = 0 但 blockers 非空）：某个不该参与避障的元件
//        （背景板件 / 图框 / 注释图元 / 结构标识符框）挡在直连 L 上。
//
//   用法：node probe-wire-detour.mjs [--page 正则] [--proj 工程路径]
// ====

import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");
const ELECPROJ = process.env.PROJ_PATH
  ? resolve(process.env.PROJ_PATH)
  : resolve(__dirname, "../../ElectricalModule/Resources/DemoProject.elecproj");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome", "/usr/bin/chromium",
].filter(Boolean);
function findBrowser() {
  const i = process.argv.indexOf("--browser");
  if (i >= 0 && process.argv[i + 1]) return process.argv[i + 1];
  const hit = CANDIDATES.find((p) => existsSync(p));
  if (!hit) { console.error("找不到 Chrome/Edge"); process.exit(2); }
  return hit;
}
const freePort = () => new Promise((res, rej) => {
  const s = net.createServer(); s.unref();
  s.on("error", rej);
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
});
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitHttp(url, timeoutMs) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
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

const INJECT = String.raw`
window.__detourReport = function (limit) {
  var g = window.graph;
  var CLR = 6;
  var out = [];
  var segHit = function (x1, y1, x2, y2, b) {
    if (y1 === y2) {
      if (y1 <= b.y1 || y1 >= b.y2) return false;
      return Math.max(x1, x2) > b.x1 && Math.min(x1, x2) < b.x2;
    }
    if (x1 === x2) {
      if (x1 <= b.x1 || x1 >= b.x2) return false;
      return Math.max(y1, y2) > b.y1 && Math.min(y1, y2) < b.y2;
    }
    return false;
  };
  g.getEdges().forEach(function (e) {
    var sp, tp;
    try { sp = e.getSourcePoint(); tp = e.getTargetPoint(); } catch (err) { return; }
    if (!sp || !tp) return;
    var v = g.findViewByCell(e);
    var len = 0;
    if (v && v.container) {
      var best = null, bl = -1;
      v.container.querySelectorAll("path").forEach(function (p) {
        var L = 0; try { L = p.getTotalLength(); } catch (err) { L = 0; }
        if (L > bl) { bl = L; best = p; }
      });
      len = bl > 0 ? bl : 0;
    }
    var manh = Math.abs(tp.x - sp.x) + Math.abs(tp.y - sp.y);
    if (!len) len = manh;
    if (manh < 1) return;
    var ratio = len / manh;
    if (ratio < 1.45) return;
    var verts = (e.getVertices ? e.getVertices() : []) || [];
    var blockers = [];
    g.getNodes().forEach(function (n) {
      if (n.id === e.getSourceCellId() || n.id === e.getTargetCellId()) return;
      var p = n.getPosition(), s = n.getSize();
      if (!p || !s || !s.width || !s.height) return;
      var b = { x1: p.x - CLR, y1: p.y - CLR, x2: p.x + s.width + CLR, y2: p.y + s.height + CLR };
      var hitH = segHit(sp.x, sp.y, tp.x, sp.y, b) || segHit(tp.x, sp.y, tp.x, tp.y, b);
      var hitV = segHit(sp.x, sp.y, sp.x, tp.y, b) || segHit(sp.x, tp.y, tp.x, tp.y, b);
      if (!(hitH && hitV)) return;
      var d = (n.getData ? n.getData() : {}) || {};
      blockers.push({
        id: String(n.id).slice(0, 8),
        st: d.symbolType || n.shape || "?",
        frame: d.isFrame === true,
        w: Math.round(s.width), h: Math.round(s.height),
        x: Math.round(p.x), y: Math.round(p.y),
        transparent: !!(window.__isRoutingTransparentNode && window.__isRoutingTransparentNode(n)),
      });
    });
    blockers.sort(function (a, b) { return (b.w * b.h) - (a.w * a.h); });
    out.push({
      id: String(e.id).slice(0, 8),
      src: { x: Math.round(sp.x), y: Math.round(sp.y) },
      tgt: { x: Math.round(tp.x), y: Math.round(tp.y) },
      verts: verts.length,
      vertList: verts.slice(0, 8).map(function (p) { return Math.round(p.x) + "," + Math.round(p.y); }),
      len: Math.round(len), manh: Math.round(manh), ratio: Math.round(ratio * 100) / 100,
      blockers: blockers.slice(0, 6),
    });
  });
  out.sort(function (a, b) { return b.ratio - a.ratio; });
  return out.slice(0, limit || 8);
};
`;

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
  const pageFilter = (() => {
    const i = process.argv.indexOf("--page");
    return i >= 0 && process.argv[i + 1] ? new RegExp(process.argv[i + 1]) : null;
  })();

  const port = await freePort();
  const W = 1600, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "detour-" + Date.now());
  const child = spawn(findBrowser(), [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", `--window-size=${W},${H}`,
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
    await cdp.send("Emulation.setDeviceMetricsOverride", { width: W, height: H, deviceScaleFactor: 1, mobile: false }, sessionId);
    const ev = async (expr) => (await cdp.send("Runtime.evaluate",
      { expression: expr, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;

    const end = Date.now() + 60000;
    while (Date.now() < end) {
      await sleep(300);
      if (await ev("!!(window.graph && window.loadDiagram && window.__isRoutingTransparentNode)")) break;
    }
    await ev(INJECT);

    console.log(`工程：${proj.ProjectName || "?"}   页数：${(proj.Pages || []).length}`);
    for (const pg of (proj.Pages || [])) {
      const title = String(pg.Title || "?");
      if (pageFilter && !pageFilter.test(title)) continue;
      await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
      await sleep(1300);
      const reps = await ev("window.__detourReport(4)");
      if (!reps || !reps.length) { console.log(`  ✓ ${title}：无绕路导线`); continue; }
      console.log(`  ✗ ${title}：绕路 ${reps.length} 条（Top）`);
      reps.forEach((r) => {
        console.log(`     edge ${r.id} ratio=${r.ratio} len=${r.len} manh=${r.manh} verts=${r.verts}${r.vertList.length ? " [" + r.vertList.join(" ") + "]" : ""}`);
        console.log(`       src=${JSON.stringify(r.src)} tgt=${JSON.stringify(r.tgt)}`);
        if (!r.blockers.length) console.log("       blockers: (无元件挡直连 L → 纯拐点/路由问题)");
        r.blockers.forEach((b) => console.log(`       blocker ${b.st} ${b.w}x${b.h} @${b.x},${b.y} frame=${b.frame} transparent=${b.transparent}`));
      });
    }
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    for (let k = 0; k < 10; k++) {
      try { rmSync(profile, { recursive: true, force: true }); break; }
      catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } }
    }
  }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
