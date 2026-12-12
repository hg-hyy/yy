#!/usr/bin/env node
// 诊断：小地图 jumpTo 每一步的 X6 原语数学（大图 + 低 zoom 场景）
import { spawn } from "node:child_process";
import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/index.html");
const PROBE = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/__mm_diag.tmp.html");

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
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-mmdiag-profile-" + Date.now());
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
    await sleep(300);

    // 逐原语验证 jumpTo 数学
    console.log("【A.原语】", await cdp.ev(`(function () {
      const g = window.graph, wrap = document.getElementById("canvas-wrap");
      const t0 = g.translate(), z = g.zoom();
      const m = g.matrix ? g.matrix() : null;
      // 内容中心点作为目标图坐标
      let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
      g.getNodes().forEach(function (n) { const d = n.getData() || {};
        if (!d.kind || d.foldedHidden) return; const p = n.getPosition(), s = n.getSize();
        x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y);
        x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height); });
      const gx = (x0 + x1) / 2, gy = (y0 + y1) / 2;
      const p = g.localToGraph(gx, gy);
      const predX = t0.tx + gx * z, predY = t0.ty + gy * z;
      return JSON.stringify({
        t0: { tx: +t0.tx.toFixed(1), ty: +t0.ty.toFixed(1) }, z: +z.toFixed(4),
        matrix: m ? { a: +m.a.toFixed(4), d: +m.d.toFixed(4), e: +m.e.toFixed(1), f: +m.f.toFixed(1) } : null,
        target: { gx: Math.round(gx), gy: Math.round(gy) },
        localToGraph: { x: +p.x.toFixed(1), y: +p.y.toFixed(1) },
        predictedLinear: { x: +predX.toFixed(1), y: +predY.toFixed(1) },
        matchLinear: Math.abs(p.x - predX) < 2 && Math.abs(p.y - predY) < 2,
        wrapRect: (function () { const r = wrap.getBoundingClientRect(); return { l: +r.left.toFixed(1), t: +r.top.toFixed(1) }; })(),
        clientRect: (function () {
          const cp = g.localToClient ? g.localToClient(gx, gy) : null;
          return cp ? { x: +cp.x.toFixed(1), y: +cp.y.toFixed(1) } : null;
        })(),
      });
    })()`));

    // 单次 jumpTo 复刻：量 translateBy 实参 vs 预期
    console.log("【B.单次跳转】", await cdp.ev(`(function () {
      const g = window.graph, wrap = document.getElementById("canvas-wrap");
      const mm = document.getElementById("minimap");
      let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
      g.getNodes().forEach(function (n) { const d = n.getData() || {};
        if (!d.kind || d.foldedHidden) return; const p = n.getPosition(), s = n.getSize();
        x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y);
        x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height); });
      const box = { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
      const cw = mm.clientWidth, ch = mm.clientHeight, pad = 6;
      const scale = Math.min((cw - pad * 2) / box.w, (ch - pad * 2) / box.h);
      const ox = (cw - box.w * scale) / 2, oy = (ch - box.h * scale) / 2;
      // 复刻 jumpTo：模拟点击小地图 60%,40% 处
      const gx = box.x + (cw * 0.6 - ox) / scale;
      const gy = box.y + (ch * 0.4 - oy) / scale;
      const z0 = g.zoom();
      const p = g.localToGraph(gx, gy);
      const dx = (wrap.clientWidth / 2 - p.x) / z0;
      const dy = (wrap.clientHeight / 2 - p.y) / z0;
      const t0 = g.translate();
      const captured = [];
      const orig = g.translateBy.bind(g);
      g.translateBy = function (a, b) { captured.push([+a.toFixed(1), +b.toFixed(1)]); return orig(a, b); };
      // 合成 pointerdown 触发真实 jumpTo 处理器
      const r = mm.getBoundingClientRect();
      const ev = new PointerEvent("pointerdown", {
        bubbles: true, cancelable: true, pointerId: 7, isPrimary: true, button: 0,
        clientX: r.left + cw * 0.6, clientY: r.top + ch * 0.4,
      });
      mm.dispatchEvent(ev);
      mm.dispatchEvent(new PointerEvent("pointerup", { bubbles: true, pointerId: 7, button: 0 }));
      g.translateBy = orig;
      const t1 = g.translate();
      const p1 = g.localToGraph(gx, gy);
      return JSON.stringify({
        target: { gx: Math.round(gx), gy: Math.round(gy) },
        z0: +z0.toFixed(4), p0: { x: +p.x.toFixed(1), y: +p.y.toFixed(1) },
        expectedDelta: { dx: +dx.toFixed(1), dy: +dy.toFixed(1) },
        capturedDelta: captured,
        t0: { tx: +t0.tx.toFixed(1), ty: +t0.ty.toFixed(1) },
        t1: { tx: +t1.tx.toFixed(1), ty: +t1.ty.toFixed(1) },
        actualDelta: { dx: +(t1.tx - t0.tx).toFixed(1), dy: +(t1.ty - t0.ty).toFixed(1) },
        afterPoint: { x: +p1.x.toFixed(1), y: +p1.y.toFixed(1) },
        wrapCenter: { x: wrap.clientWidth / 2, y: wrap.clientHeight / 2 },
      });
    })()`));
    console.log("【页面异常】", await cdp.ev("JSON.stringify(window.__ERRORS__)"));
  } finally {
    try { child.kill(); } catch {}
    try { unlinkSync(PROBE); } catch {}
  }
  process.exit(0);
}
main().catch(e => { console.error(e); process.exit(1); });
