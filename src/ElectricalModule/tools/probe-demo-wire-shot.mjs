#!/usr/bin/env node
// ====
// 演示项目导线观感取证：把 DemoProject.elecproj 里带导线的那一页真实渲染出来，
// 截图 + 统计 SVG 里的 marker / 线宽，确认"有没有箭头 / 线宽是多少"。
//
//   用法：node probe-demo-wire-shot.mjs --browser "C:/.../msedge.exe"
//   产物：tools/shots/demo-wire-check.png
// ====

import { spawn } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = process.env.IDX_PATH ? resolve(process.env.IDX_PATH) : resolve(ELECTRICAL_DIR, "index.html");
const ELECPROJ = process.env.PROJ_PATH ? resolve(process.env.PROJ_PATH) : resolve(__dirname, "../../ElectricalModule/Resources/DemoProject.elecproj");
const OUT_DIR = resolve(__dirname, "shots");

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

const PAGE_TITLE = process.env.PAGE || "380V 主回路与 24V 控制回路";

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
  const page = (proj.Pages || []).find((p) => p.Title === PAGE_TITLE) || (proj.Pages || []).find((p) => {
    try { return JSON.parse(p.JsonContent).cells.some((c) => c.shape === "edge"); } catch { return false; }
  });
  if (!page) { console.error("找不到带导线的页面"); process.exit(2); }
  console.log("页面：" + page.Title);

  const browser = findBrowser();
  const port = await freePort();
  const W = 1500, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "demowire-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", `--window-size=${W},${H}`,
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
    await cdp.send("Emulation.setDeviceMetricsOverride", { width: W, height: H, deviceScaleFactor: 2, mobile: false }, sessionId);

    const ev = async (expr) => (await cdp.send("Runtime.evaluate",
      { expression: expr, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;

    const deadline = Date.now() + 60000;
    while (Date.now() < deadline) {
      await sleep(300);
      if (await ev("!!(window.graph && window.loadDiagram)")) break;
    }

    const probeStats = `(function(){
      var svg = document.querySelector(".x6-graph-svg");
      if (!svg) return {err:"no svg"};
      var edges = svg.querySelectorAll("g[data-shape='edge'], g[data-shape='dimension-edge']");
      var widths = {}, markerEnd = 0, markerStart = 0, markerEls = svg.querySelectorAll("marker").length;
      var samples = [];
      edges.forEach(function(g){
        var ps = g.querySelectorAll("path");
        var p = ps[ps.length-1];
        if (!p) return;
        var w = p.getAttribute("stroke-width");
        widths[w] = (widths[w]||0)+1;
        if (p.getAttribute("marker-end")) { markerEnd++; if (samples.length<3) samples.push({id:g.getAttribute("data-cell-id"), end:p.getAttribute("marker-end")}); }
        if (p.getAttribute("marker-start")) markerStart++;
      });
      return { edgeCount: edges.length, strokeWidthHistogram: widths, markerEndPaths: markerEnd, markerStartPaths: markerStart, markerEls: markerEls, samples: samples };
    })()`;

    console.log("\n=== 逐页体检（全部 16 页）===");
    const pages = proj.Pages || [];
    let bad = [];
    for (const pg of pages) {
      let json; try { json = pg.JsonContent; } catch { continue; }
      await ev(`window.loadDiagram(${JSON.stringify(json)})`);
      await sleep(600);
      const st = await ev(probeStats);
      const ok = st.edgeCount === 0 || (st.markerEndPaths === 0 && st.markerStartPaths === 0 && st.markerEls === 0);
      console.log(`${ok ? "OK " : "!! "} ${pg.Title.padEnd(24)} edges=${st.edgeCount} widths=${JSON.stringify(st.strokeWidthHistogram)} markerEnd=${st.markerEndPaths} markerEls=${st.markerEls}`);
      if (!ok) bad.push({ title: pg.Title, st });
    }
    console.log(bad.length ? "\n带箭头的页面: " + JSON.stringify(bad, null, 2) : "\n全部页面：0 箭头 ✔");

    // 截当前（最后一页）无关，重载目标页截图
    await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
    await sleep(1000);
    mkdirSync(OUT_DIR, { recursive: true });
    const box = await ev("(function(){var c=document.getElementById('container');var r=c.getBoundingClientRect();return {x:Math.round(r.x),y:Math.round(r.y),width:Math.round(r.width),height:Math.round(r.height)};})()");
    const shot = await cdp.send("Page.captureScreenshot", { format: "png", clip: { x: box.x, y: box.y, width: box.width, height: box.height, scale: 1 } }, sessionId);
    const p = resolve(OUT_DIR, "demo-wire-check.png");
    writeFileSync(p, Buffer.from(shot.data, "base64"));
    console.log("shot -> " + p);
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
  }
}
main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
