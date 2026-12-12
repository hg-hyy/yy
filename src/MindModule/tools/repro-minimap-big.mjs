#!/usr/bin/env node
// 复现：主题多时小地图出现问题（少主题正常）
// 量测：几何正确性 / 点击跳转精度 / 刷新耗时 / 跨模式图元泄漏 / 拖后平移缩放
import { spawn } from "node:child_process";
import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/index.html");
const PROBE = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/__mm_big.tmp.html");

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
    try {
      document.getElementById("btn-mode-mind").click();
      await new Promise(r => setTimeout(r, 400));
      // 大图：根 + 6 分支 x 5 子 x 4 孙 = 156 主题
      const tree = { text: "中心主题", children: [] };
      for (let b = 0; b < 6; b++) {
        const br = { text: "分支 " + b, children: [] };
        for (let c = 0; c < 5; c++) {
          const ch = { text: "子主题 " + b + "-" + c, children: [] };
          for (let g = 0; g < 4; g++) ch.children.push({ text: "孙主题 " + b + "-" + c + "-" + g });
          br.children.push(ch);
        }
        tree.children.push(br);
      }
      window.MF_BUILD_MIND_TREE("大图测试", tree);
      if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
      document.getElementById("btn-minimap").click();
      await new Promise(r => setTimeout(r, 600));
      window.__STEP__ = "ready";
    } catch (err) { window.__ERRORS__.push("boot:" + (err && err.message)); window.__STEP__ = "error"; }
  }, 700);
`;

async function main() {
  const raw = readFileSync(INDEX_HTML, "utf8");
  writeFileSync(PROBE, raw.replace("</body>", "<script>" + BOOT + "</script></body>"), "utf8");

  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-mmbig-profile-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", `--remote-debugging-port=${port}`,
    `--user-data-dir=${profile}`, "--window-size=1280,900", "--hide-scrollbars",
    "file:///" + PROBE.replace(/\\/g, "/"),
  ], { stdio: "ignore" });
  try {
    const targets = await waitHttp(`http://127.0.0.1:${port}/json/list`, 20000);
    const page = targets.find(t => t.type === "page");
    const ws = new WebSocket(page.webSocketDebuggerUrl);
    await new Promise(r => ws.addEventListener("open", r));
    const cdp = new Cdp(ws);
    await cdp.send("Runtime.enable");
    for (let i = 0; i < 80; i++) {
      const s = await cdp.ev("window.__STEP__ || ''");
      if (s === "ready" || s === "error") break;
      await sleep(250);
    }
    await sleep(400);
    console.log("【启动】", await cdp.ev("window.__STEP__"), "异常:", await cdp.ev("JSON.stringify(window.__ERRORS__)"));

    // ── 1. 小地图几何快照 ──
    console.log("【1.几何】", await cdp.ev(`(function () {
      const g = window.graph;
      const mm = document.getElementById("minimap");
      const view = document.getElementById("mm-view");
      const wrap = document.getElementById("canvas-wrap");
      let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity, cnt = 0, hiddenCnt = 0;
      g.getNodes().forEach(function (n) {
        const d = n.getData() || {};
        if (!d.kind || d.foldedHidden) return;
        if (window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(n)) { hiddenCnt++; }
        cnt++;
        const p = n.getPosition(), s = n.getSize();
        x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y);
        x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height);
      });
      const box = { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
      const cw = mm.clientWidth, ch = mm.clientHeight, pad = 6;
      const scale = Math.min((cw - pad * 2) / box.w, (ch - pad * 2) / box.h);
      const origin = g.localToGraph(0, 0), zoom = g.zoom() || 1;
      const vx = -origin.x / zoom, vy = -origin.y / zoom;
      const vw = wrap.clientWidth / zoom, vh = wrap.clientHeight / zoom;
      const rects = Array.prototype.map.call(document.querySelectorAll("#mm-svg rect"), function (r) { return 1; }).length;
      return JSON.stringify({
        nodes: cnt, modeHidden: hiddenCnt, box: { x: Math.round(box.x), y: Math.round(box.y), w: Math.round(box.w), h: Math.round(box.h) },
        scale: +scale.toFixed(4), zoom: +zoom.toFixed(2),
        view: { l: view.style.left, t: view.style.top, w: view.style.width, h: view.style.height },
        viewVisible: view.style.display, svgRects: rects,
        mmRect: (function () { const r = mm.getBoundingClientRect(); return { left: r.left, top: r.top }; })(),
        wrapSize: { w: wrap.clientWidth, h: wrap.clientHeight },
      });
    })()`));

    // ── 2. 点击跳转精度：点小地图 (70%, 30%)，期望该图坐标点居中 ──
    const jump = JSON.parse(await cdp.ev(`(function () {
      const g = window.graph;
      const mm = document.getElementById("minimap");
      const wrap = document.getElementById("canvas-wrap");
      let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
      g.getNodes().forEach(function (n) {
        const d = n.getData() || {};
        if (!d.kind || d.foldedHidden) return;
        const p = n.getPosition(), s = n.getSize();
        x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y);
        x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height);
      });
      const box = { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
      const cw = mm.clientWidth, ch = mm.clientHeight, pad = 6;
      const scale = Math.min((cw - pad * 2) / box.w, (ch - pad * 2) / box.h);
      const ox = (cw - box.w * scale) / 2, oy = (ch - box.h * scale) / 2;
      const fx = 0.7, fy = 0.3;
      const gx = box.x + (cw * fx - ox) / scale;
      const gy = box.y + (ch * fy - oy) / scale;
      const r = mm.getBoundingClientRect();
      return JSON.stringify({ x: Math.round(r.left + cw * fx), y: Math.round(r.top + ch * fy), gx: gx, gy: gy });
    })()`));
    await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x: jump.x, y: jump.y, button: "left", buttons: 1, clickCount: 1 });
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: jump.x, y: jump.y, button: "left", buttons: 0, clickCount: 1 });
    await sleep(300);
    console.log("【2.点击跳转】期望图点居中", await cdp.ev(`(function () {
      const g = window.graph, wrap = document.getElementById("canvas-wrap");
      const p = g.localToGraph(${jump.gx.toFixed(1)}, ${jump.gy.toFixed(1)});
      const dx = p.x - wrap.clientWidth / 2, dy = p.y - wrap.clientHeight / 2;
      return JSON.stringify({ offX: +dx.toFixed(1), offY: +dy.toFixed(1), ok: Math.abs(dx) < 3 && Math.abs(dy) < 3 });
    })()`));

    // ── 3. 刷新耗时（大图性能）──
    console.log("【3.刷新耗时】", await cdp.ev(`(function () {
      const t0 = performance.now();
      for (let i = 0; i < 5; i++) window.MF_REFRESH_MINIMAP();
      const t1 = performance.now();
      return JSON.stringify({ perCallMs: +((t1 - t0) / 5).toFixed(2) });
    })()`));

    // ── 4. 跨模式泄漏：加一个远处流程节点，mind 模式小地图是否被撑爆 ──
    console.log("【4.模式泄漏】", await cdp.ev(`(function () {
      const g = window.graph;
      const before = (function () {
        let x1 = -Infinity, y1 = -Infinity;
        g.getNodes().forEach(function (n) { const d = n.getData() || {};
          if (!d.kind || d.foldedHidden) return; const p = n.getPosition(), s = n.getSize();
          x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height); });
        return { w: x1, h: y1 };
      })();
      const flowN = g.addNode({
        shape: "rect", x: 12000, y: 12000, width: 160, height: 60,
        attrs: { body: { fill: "#111827", stroke: "#38BDF8" }, label: { text: "流程残留" } },
        data: { kind: "flow", shape: "terminator", text: "流程残留" },
      });
      if (window.MF_APPLY_MODE_VISIBILITY) window.MF_APPLY_MODE_VISIBILITY();   // 真实路径会给它打 __mfModeHidden
      window.MF_REFRESH_MINIMAP();
      const rectCount = document.querySelectorAll("#mm-svg rect").length;
      const flowHidden = !!(window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(flowN));
      g.removeCell(flowN);
      window.MF_REFRESH_MINIMAP();
      return JSON.stringify({
        flowMarkedHidden: flowHidden,
        mindModeRects: rectCount,
        mindOnlyRects: 157,
        leak: !flowHidden || rectCount !== 157,
        note: "流程节点必须被打上 __mfModeHidden 且不出现在小地图矩形里"
      });
    })()`));

    // ── 5. 小地图拖动 → 主画布平移/缩放仍可用（大图下回归第 28 轮）──
    const mmR = JSON.parse(await cdp.ev(`(function () {
      const r = document.getElementById("minimap").getBoundingClientRect();
      return JSON.stringify({ left: r.left, top: r.top, w: r.width, h: r.height });
    })()`));
    const wrap0 = JSON.parse(await cdp.ev(`(function () {
      const r = document.getElementById("canvas-wrap").getBoundingClientRect();
      const t = window.graph.translate();
      return JSON.stringify({ left: r.left, top: r.top, w: r.width, h: r.height, tx: t.tx, ty: t.ty, z: window.graph.zoom() });
    })()`));
    const mx = mmR.left + mmR.w / 2, my = mmR.top + mmR.h / 2;
    await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x: mx, y: my, button: "left", buttons: 1, clickCount: 1 });
    await sleep(50);
    for (const [x, y] of [[mx - 20, my + 12], [mx - 40, my + 24], [mx - 60, my + 36]]) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, button: "left", buttons: 1 }); await sleep(40);
    }
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: mx - 60, y: my + 36, button: "left", buttons: 0, clickCount: 1 });
    await sleep(250);
    console.log("【5.拖动】", await cdp.ev(`(function () {
      const t = window.graph.translate();
      return JSON.stringify({ tx: +t.tx.toFixed(1), ty: +t.ty.toFixed(1), z: +window.graph.zoom().toFixed(2) });
    })()`));
    // 拖后平移
    const b0 = await cdp.ev(`JSON.stringify(window.graph.translate())`);
    const px = wrap0.left + 30, py = wrap0.top + 30;
    await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x: px, y: py, button: "left", buttons: 1, clickCount: 1 });
    await sleep(40);
    for (const [x, y] of [[px + 30, py + 20], [px + 60, py + 40]]) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, button: "left", buttons: 1 }); await sleep(40);
    }
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: px + 60, y: py + 40, button: "left", buttons: 0, clickCount: 1 });
    await sleep(200);
    const b1 = await cdp.ev(`JSON.stringify(window.graph.translate())`);
    console.log("【5b.拖后平移】", b0, "→", b1, b0 !== b1 ? "✓" : "✗");
    // 拖后缩放
    const z0 = await cdp.ev(`String(window.graph.zoom())`);
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseWheel", x: wrap0.left + wrap0.w / 2, y: wrap0.top + wrap0.h / 2, deltaX: 0, deltaY: -240, button: "none" });
    await sleep(200);
    const z1 = await cdp.ev(`String(window.graph.zoom())`);
    console.log("【5c.拖后缩放】", z0, "→", z1, z0 !== z1 ? "✓" : "✗");
    console.log("【页面异常】", await cdp.ev("JSON.stringify(window.__ERRORS__)"));
  } finally {
    try { child.kill(); } catch {}
    try { unlinkSync(PROBE); } catch {}
  }
  process.exit(0);
}
main().catch(e => { console.error(e); process.exit(1); });
