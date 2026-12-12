#!/usr/bin/env node
// 复现：小地图拖动后，主画布无法平移 / 缩放
// 输入走 CDP Input.dispatchMouseEvent（真实浏览器输入管线：命中测试 + 捕获语义）
import { spawn } from "node:child_process";
import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/index.html");
const PROBE = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/__mm_repro.tmp.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
].filter(Boolean);
function findBrowser() { const h = CANDIDATES.find(p => existsSync(p)); if (!h) { console.error("no browser"); process.exit(2); } return h; }
function freePort() {
  return new Promise((res, rej) => {
    const srv = net.createServer(); srv.unref();
    srv.on("error", rej); srv.listen(0, "127.0.0.1", () => { const p = srv.address().port; srv.close(() => res(p)); });
  });
}
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
async function waitHttp(url, timeoutMs) {
  const dl = Date.now() + timeoutMs;
  while (Date.now() < dl) { try { const r = await fetch(url); if (r.ok) return await r.json(); } catch {} await sleep(120); }
  throw new Error("devtools timeout");
}
class Cdp {
  constructor(ws) { this.ws = ws; this.id = 0; this.pending = new Map();
    ws.addEventListener("message", ev => { const m = JSON.parse(ev.data);
      if (m.id && this.pending.has(m.id)) { const { resolve: r, reject } = this.pending.get(m.id); this.pending.delete(m.id);
        m.error ? reject(new Error(JSON.stringify(m.error))) : r(m.result); } }); }
  send(method, params = {}) { const id = ++this.id;
    return new Promise((r, j) => { this.pending.set(id, { resolve: r, reject: j }); this.ws.send(JSON.stringify({ id, method, params })); }); }
  async ev(expression) {
    const r = await this.send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
    if (r.exceptionDetails) return { __err: (r.exceptionDetails.exception || {}).description || JSON.stringify(r.exceptionDetails) };
    return r.result.value;
  }
}

const BOOT = `
  window.__ERRORS__ = [];
  window.addEventListener("error", e => window.__ERRORS__.push(String(e.message || e.error)));
  window.__STEP__ = "boot";
  setTimeout(async () => {
    document.getElementById("btn-mode-mind").click();
    await new Promise(r => setTimeout(r, 400));
    for (let i = 0; i < 3; i++) { window.MF_ADD_CHILD && window.MF_ADD_CHILD(); await new Promise(r => setTimeout(r, 160)); }
    if (typeof window.setSetting === "function") window.setSetting("minimap", true);
    else document.getElementById("btn-minimap").click();
    await new Promise(r => setTimeout(r, 500));
    window.__STEP__ = "ready";
  }, 600);
`;

const INSTALL = `(function () {
  const graph = window.graph;
  const wrap = document.getElementById("canvas-wrap");
  const mmEl = document.getElementById("minimap");
  const counters = { tb: 0 };
  const _tb = graph.translateBy.bind(graph);
  graph.translateBy = (dx, dy) => { counters.tb++; return _tb(dx, dy); };
  let blankDown = 0;
  graph.on("blank:mousedown", () => blankDown++);
  const rect = (el) => { const r = el.getBoundingClientRect(); return { left: r.left, top: r.top, width: r.width, height: r.height }; };
  window.__M__ = {
    counters, blank: () => blankDown,
    snap: () => { const t = graph.translate(); return { tx: +t.tx.toFixed(1), ty: +t.ty.toFixed(1), z: +graph.zoom().toFixed(3) }; },
    wrap: rect(wrap), mm: rect(mmEl), errs: window.__ERRORS__,
  };
  return "installed";
})()`;

async function main() {
  const raw = readFileSync(INDEX_HTML, "utf8");
  writeFileSync(PROBE, raw.replace("</body>", "<script>" + BOOT + "</script></body>"), "utf8");

  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-mmrepro-profile-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", `--remote-debugging-port=${port}`,
    `--user-data-dir=${profile}`, "--window-size=1280,720", "--hide-scrollbars",
    "file:///" + PROBE.replace(/\\/g, "/"),
  ], { stdio: "ignore" });
  const moved = (a, b) => a.tx !== b.tx || a.ty !== b.ty;
  try {
    const targets = await waitHttp(`http://127.0.0.1:${port}/json/list`, 20000);
    const page = targets.find(t => t.type === "page");
    const ws = new WebSocket(page.webSocketDebuggerUrl);
    await new Promise(r => ws.addEventListener("open", r));
    const cdp = new Cdp(ws);
    await cdp.send("Runtime.enable");
    for (let i = 0; i < 60; i++) {
      if ((await cdp.ev("window.__STEP__ || ''")) === "ready") break;
      await sleep(250);
    }
    await sleep(400);
    if ((await cdp.ev(INSTALL)) !== "installed") { console.log("安装量测失败"); process.exit(1); }

    // 命中测试：CDP 输入会走真实 hit-testing，先确认小地图中心点命中的元素
    console.log("【命中测试】", await cdp.ev(`(function () {
      const mm = document.getElementById("minimap");
      const r = mm.getBoundingClientRect();
      const cx = r.left + r.width / 2, cy = r.top + r.height / 2;
      const hit = document.elementFromPoint(cx, cy);
      const chain = [];
      let el = hit;
      while (el && chain.length < 6) { chain.push(el.id || String(el.className).slice(0, 30) || el.tagName); el = el.parentElement; }
      const sb = document.getElementById("status-bar");
      const sbRect = sb ? sb.getBoundingClientRect() : null;
      return JSON.stringify({ cx: Math.round(cx), cy: Math.round(cy), hit: hit ? (hit.id || hit.tagName) : null, chain,
        statusTop: sbRect ? Math.round(sbRect.top) : null, mmBottom: Math.round(r.bottom) });
    })()`));

    const snap = () => cdp.ev("window.__M__.snap()");
    const stat = () => cdp.ev("JSON.stringify({tb:window.__M__.counters.tb, blank:window.__M__.blank(), errs:window.__M__.errs.length})");

    // 真实输入：按下 → 连续移动 → 释放
    const drag = async (x0, y0, points) => {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x: x0, y: y0, button: "left", buttons: 1, clickCount: 1 });
      await sleep(60);
      for (const [x, y] of points) { await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, button: "left", buttons: 1 }); await sleep(40); }
      const last = points[points.length - 1];
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: last[0], y: last[1], button: "left", buttons: 0, clickCount: 1 });
      await sleep(180);
    };
    const wheel = async (x, y, dy) => {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseWheel", x, y, deltaX: 0, deltaY: dy, button: "none" });
      await sleep(180);
    };

    // ── 基线平移：画布左上角空白区（避免命中节点）──
    const w0 = JSON.parse(await cdp.ev("JSON.stringify(window.__M__.wrap)"));
    const px = w0.left + 26, py = w0.top + 26;
    const b0 = await snap();
    await drag(px, py, [[px + 25, py + 15], [px + 50, py + 30], [px + 75, py + 45], [px + 100, py + 60]]);
    const b1 = await snap();
    console.log("【基线平移】", JSON.stringify(b0), "→", JSON.stringify(b1), moved(b0, b1) ? "✓" : "✗ 失效", await stat());

    // ── 用户真实流：选中一个节点（属性面板展开）→ 再去拖小地图 ──
    const click = async (x, y) => {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 });
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 });
      await sleep(250);
    };
    // 找一个可见节点的屏幕坐标（根主题）
    const nodePt = JSON.parse(await cdp.ev(`(function () {
      const n = window.graph.getNodes().find(n => (n.getData() || {}).depth === 0);
      if (!n) return null;
      const b = n.getBBox();
      const p0 = window.graph.localToGraph(b.x + b.width / 2, b.y + b.height / 2);
      const r = document.getElementById("canvas-wrap").getBoundingClientRect();
      return JSON.stringify({ x: Math.round(r.left + p0.x), y: Math.round(r.top + p0.y) });
    })()`));
    if (nodePt) {
      await click(nodePt.x, nodePt.y);
      console.log("【选中根主题】点击", JSON.stringify(nodePt),
        "面板展开=", await cdp.ev(`!document.getElementById("prop-panel").classList.contains("pp-collapsed")`));
    }
    // 用户要用小地图，得先收起属性面板（面板常开时盖住小地图）
    await cdp.ev(`window.MF_SET_PROP_COLLAPSED(true); "pp-collapsed"`);
    await sleep(150);
    console.log("【收起面板】命中复查:", await cdp.ev(`(function () {
      const mm = document.getElementById("minimap");
      const r = mm.getBoundingClientRect();
      const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
      return JSON.stringify({ hit: hit ? (hit.id || hit.tagName + "." + String(hit.className).slice(0, 20)) : null });
    })()`));

    // ── 收起面板（用户要看小地图）──
    await cdp.ev(`window.MF_SET_PROP_COLLAPSED(true); "pp-collapsed"`);
    await sleep(150);

    // ── 面板收起 + 小地图打开：中心命中必须落在 minimap 内（遮挡修复验证）──
    console.log("【收起面板后命中】", await cdp.ev(`(function () {
      const mm = document.getElementById("minimap");
      const r = mm.getBoundingClientRect();
      const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
      const inMM = !!hit && !!hit.closest && !!hit.closest("#minimap");
      return JSON.stringify({ hit: hit ? (hit.id || hit.tagName) : null, inMM });
    })()`));

    // ── 重新展开面板：小地图打开时面板应自动让位（max-height 压缩）──
    await cdp.ev(`window.MF_SET_PROP_COLLAPSED(false); "pp-open"`);
    await sleep(150);
    console.log("【面板展开+小地图开】中心命中", await cdp.ev(`(function () {
      const mm = document.getElementById("minimap");
      const r = mm.getBoundingClientRect();
      const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
      const inMM = !!hit && !!hit.closest && !!hit.closest("#minimap");
      const pp = document.getElementById("prop-panel").getBoundingClientRect();
      return JSON.stringify({ inMM, panelBottom: Math.round(pp.bottom), mmTop: Math.round(r.top) });
    })()`));
    await cdp.ev(`window.MF_SET_PROP_COLLAPSED(true); "pp-collapsed"`);
    await sleep(120);

    // ── 小地图拖动（pointer 输入管线）──
    const MM = JSON.parse(await cdp.ev("JSON.stringify(window.__M__.mm)"));
    const mx = MM.left + MM.width / 2, my = MM.top + MM.height / 2;
    await drag(mx, my, [[mx - 18, my - 10], [mx - 36, my - 20], [mx - 54, my - 30], [mx - 72, my - 40]]);
    const m1 = await snap();
    console.log("【小地图拖动】→", JSON.stringify(m1), await stat());

    // ── 拖到窗口外释放（WebView2 丢 mouseup 的复现场景）：按下 → 拖出右缘 → 在窗外释放 ──
    const outX = 1279 + 30;   // 窗口宽 1280，右缘外
    await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x: mx, y: my, button: "left", buttons: 1, clickCount: 1 });
    await sleep(60);
    for (const [x, y] of [[mx + 60, my - 20], [outX - 20, my - 60], [outX + 40, my - 120]]) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, button: "left", buttons: 1 }).catch(() => {});
      await sleep(40);
    }
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: outX + 40, y: my - 120, button: "left", buttons: 0, clickCount: 1 }).catch(() => {});
    await sleep(250);
    // 释放后再动鼠标（窗内），视图不应再被拉走
    const s0 = await snap();
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x: w0.left + 100, y: w0.top + 100, button: "none", buttons: 0 });
    await sleep(220);
    const s1 = await snap();
    console.log("【拖出窗外释放】释放后光标移动拉扯视图:", moved(s0, s1) ? "✗ dragging 卡死" : "无 ✓");

    // ── 拖后再平移 ──
    const a0 = await snap();
    await drag(px, py, [[px + 25, py + 15], [px + 50, py + 30], [px + 75, py + 45], [px + 100, py + 60]]);
    const a1 = await snap();
    console.log("【拖后再平移】", JSON.stringify(a0), "→", JSON.stringify(a1), moved(a0, a1) ? "✓" : "✗ 失效", await stat());

    // ── 拖后滚轮缩放 ──
    const z0 = await snap();
    await wheel(w0.left + w0.width / 2, w0.top + w0.height / 2, -240);
    const z1 = await snap();
    console.log("【拖后缩放】", JSON.stringify(z0), "→", JSON.stringify(z1), z0.z !== z1.z ? "✓" : "✗ 失效", await stat());

    // ── dragging 残留：释放后光标再动，视图不应再动 ──
    const r0 = await snap();
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x: w0.left + 60, y: w0.top + 60, button: "none", buttons: 0 });
    await sleep(200);
    const r1 = await snap();
    console.log("【dragging 残留】", moved(r0, r1) ? "✗ 有残留" : "无 ✓");

    // ── 再缩放一次 + 异常 ──
    await wheel(w0.left + w0.width / 2, w0.top + w0.height / 2, 240);
    const z2 = await snap();
    console.log("【再缩放】", z1.z, "→", z2.z, z1.z !== z2.z ? "✓" : "✗ 失效");
    console.log("【页面异常】", await cdp.ev("JSON.stringify(window.__ERRORS__)"));
  } finally {
    try { child.kill(); } catch {}
    try { unlinkSync(PROBE); } catch {}
  }
  process.exit(0);
}
main().catch(e => { console.error(e); process.exit(1); });
