// 真 Chrome/Edge + CDP 渲染：file:// 打开 MindFlow index.html → MF_RESTORE → 体检 → 截图 → 序列化。
import { spawn } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, writeFileSync, unlinkSync, rmSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
export const SKILL_DIR = resolve(__dirname, "../..");

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export function findMindFlow() {
  const candidates = [
    process.env.MINDFLOW_DIR,
    ...walkUpForMindFlow(process.cwd()),
    resolve(SKILL_DIR, "runtime/MindFlow"),
  ].filter(Boolean);
  for (const dir of candidates) {
    if (existsSync(resolve(dir, "index.html")) && existsSync(resolve(dir, "js/1.core.js"))) return dir;
  }
  throw new Error("找不到 MindFlow 前端。设置 MINDFLOW_DIR=<.../wwwroot/MindFlow>，或把 MindFlow 目录放到 runtime/MindFlow。");
}

function walkUpForMindFlow(start) {
  const out = [];
  let dir = resolve(start);
  for (let i = 0; i < 8; i++) {
    out.push(resolve(dir, "src/TestStudio/wwwroot/MindFlow"));
    const parent = dirname(dir);
    if (parent === dir) break;
    dir = parent;
  }
  return out;
}

export function findBrowser() {
  const list = [
    process.env.CHROME_PATH,
    process.env.EDGE_PATH,
    "C:/Program Files/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
    "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    "/usr/bin/google-chrome",
    "/usr/bin/google-chrome-stable",
    "/usr/bin/chromium",
    "/usr/bin/chromium-browser",
    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
  ].filter(Boolean);
  const hit = list.find((p) => existsSync(p));
  if (!hit) throw new Error("找不到 Chrome/Edge。安装一个，或用 CHROME_PATH=/path/to/chrome 指定。");
  return hit;
}

function freePort() {
  return new Promise((res, rej) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", rej);
    srv.listen(0, "127.0.0.1", () => {
      const p = srv.address().port;
      srv.close(() => res(p));
    });
  });
}

async function waitHttp(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  let last;
  while (Date.now() < deadline) {
    try {
      const r = await fetch(url);
      if (r.ok) return await r.json();
    } catch (e) { last = e; }
    await sleep(120);
  }
  throw new Error("DevTools 端点等待超时" + (last ? ": " + last.message : ""));
}

class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
    ws.addEventListener("message", (ev) => {
      const msg = JSON.parse(ev.data);
      if (msg.id && this.pending.has(msg.id)) {
        const { resolve: r, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        msg.error ? reject(new Error(JSON.stringify(msg.error))) : r(msg.result);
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

const HIDE_UI = `
  ["ribbon","statusbar","minimap","outline-panel","mf-watermark","mf-toast","tb-pop","new-pop","search-bar","prop-panel","properties-panel"]
    .forEach(id => { const el = document.getElementById(id); if (el) el.style.display = "none"; });
  document.querySelectorAll(".mf-port,.x6-port-body,.x6-port").forEach(el => { el.style.display = "none"; });
  const wrap = document.getElementById("canvas-wrap");
  if (wrap) wrap.style.cssText = "position:fixed;left:0;top:0;right:0;bottom:0;width:100vw;height:100vh;background:#FCFDFE";
  window.graph.resize(window.innerWidth, window.innerHeight);
`;

const CHECK_FN = `
window.__MF_CHECK__ = function (bounds) {
  const g = window.graph;
  const clipped = [];
  const outside = [];
  g.getNodes().forEach(n => {
    const d = n.getData() || {};
    const pos = n.getPosition(), size = n.getSize();
    if (bounds && (pos.x < -2 || pos.y < -2 || pos.x + size.width > bounds.w + 2 || pos.y + size.height > bounds.h + 2)) {
      if (d.text) outside.push({ id: n.id, text: String(d.text).slice(0, 30), x: pos.x, y: pos.y });
    }
    if (!d.text) return;
    const v = g.findViewByCell(n);
    if (!v || !v.container) return;
    const body = v.container.querySelector("rect, polygon, ellipse");
    const texts = v.container.querySelectorAll("text");
    if (!body) return;
    const b = body.getBoundingClientRect();
    if (b.width < 2 || b.height < 2) return;
    let l = Infinity, r = -Infinity, t = Infinity, bo = -Infinity;
    texts.forEach(el => {
      if (el.getAttribute("display") === "none") return;
      const q = el.getBoundingClientRect();
      if (q.width <= 0) return;
      l = Math.min(l, q.left); r = Math.max(r, q.right);
      t = Math.min(t, q.top); bo = Math.max(bo, q.bottom);
    });
    if (r <= -Infinity) return;
    const over = Math.max(0, b.left - l) + Math.max(0, r - b.right);
    const overV = Math.max(0, b.top - t) + Math.max(0, bo - b.bottom);
    if (over > 3 || overV > 3) clipped.push({ id: n.id, text: String(d.text).replace(/\\n/g, " / ").slice(0, 40), over: Math.round(over), overV: Math.round(overV) });
  });
  const bad = [];
  g.getEdges().forEach(e => {
    if ((e.getData() || {}).kind !== "flow-edge") return;
    const src = e.getSource(), tgt = e.getTarget();
    const pts = [];
    if (src && typeof src.x === "number") pts.push(src);
    (e.getVertices() || []).forEach(v => pts.push(v));
    if (tgt && typeof tgt.x === "number") pts.push(tgt);
    for (let i = 1; i < pts.length; i++) {
      const dx = Math.abs(pts[i].x - pts[i-1].x), dy = Math.abs(pts[i].y - pts[i-1].y);
      if (dx > 0.05 && dy > 0.05) { bad.push(e.id); break; }
    }
  });
  return JSON.stringify({
    nodes: g.getNodes().length,
    edges: g.getEdges().length,
    diagonal: bad.length,
    diagonalIds: bad.slice(0, 15),
    clipped: clipped.length,
    clippedItems: clipped.slice(0, 15),
    outside: outside.length,
    outsideItems: outside.slice(0, 10),
    errs: window.__errs || []
  });
};
window.__MF_FIT__ = function (maxPasses) {
  const g = window.graph;
  const passes = maxPasses || 14;
  let changed = 0;
  for (let p = 0; p < passes; p++) {
    const items = JSON.parse(window.__MF_CHECK__(null));
    if (!items.clipped) break;
    const nodes = items.clippedItems.map(it => g.getCellById(it.id)).filter(Boolean);
    if (!nodes.length) break;
    let moved = false;
    nodes.forEach(n => {
      const fs = +n.attr("label/fontSize") || 12;
      const lh = +n.attr("label/lineHeight") || 0;
      if (fs > 7) {
        n.attr("label/fontSize", Math.round((fs - 0.5) * 10) / 10);
        if (lh > 0 && lh > fs) n.attr("label/lineHeight", Math.round((lh - 0.5) * 10) / 10);
        moved = true; changed++;
      }
    });
    if (!moved) break;
  }
  return JSON.stringify({ changed, check: JSON.parse(window.__MF_CHECK__(null)) });
};
window.__MF_BBOX__ = function () {
  const g = window.graph;
  let x1 = Infinity, y1 = Infinity, x2 = -Infinity, y2 = -Infinity;
  const add = (x, y) => { if (x < x1) x1 = x; if (y < y1) y1 = y; if (x > x2) x2 = x; if (y > y2) y2 = y; };
  g.getNodes().forEach(n => {
    const p = n.getPosition(), s = n.getSize();
    add(p.x, p.y); add(p.x + s.width, p.y + s.height);
  });
  g.getEdges().forEach(e => {
    const push = (q) => { if (q && typeof q.x === "number") add(q.x, q.y); };
    push(e.getSource()); push(e.getTarget());
    (e.getVertices() || []).forEach(push);
  });
  if (!isFinite(x1)) return JSON.stringify({ x: 0, y: 0, width: 800, height: 600 });
  return JSON.stringify({ x: x1, y: y1, width: x2 - x1, height: y2 - y1 });
};
window.__MF_SERIALIZE__ = function () { return JSON.stringify(window.MF_SERIALIZE()); };
window.__MF_SVG__ = function () {
  return new Promise((res, rej) => {
    try {
      // toSVG 挂在 X6 的 Export 插件上，MindFlow 默认没启用，这里临时实例化
      const exp = new window.X6.Export();
      exp.init(window.graph);
      const bb = window.graph.graphToLocal(window.graph.getContentBBox());
      // 显式写死 width/height，Visio 等外部软件才不会把 100% 当成整页
      exp.toSVG((svg) => res(svg), {
        backgroundColor: "#FCFDFE",
        preserveDimensions: { width: bb.width, height: bb.height },
      });
    } catch (e) { rej(e); }
  });
};
`;

function cleanupProfile(profile) {
  const tryRm = (n) => {
    try { rmSync(profile, { recursive: true, force: true }); return true; } catch { return n > 0; }
  };
  if (tryRm(0)) return;
  setTimeout(() => tryRm(1), 800).unref?.();
}

async function evaluate(cdp, sessionId, expression, extra = {}) {
  const r = await cdp.send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true, ...extra }, sessionId);
  if (r && r.exceptionDetails) {
    const ex = r.exceptionDetails.exception;
    throw new Error("页面脚本异常: " + (ex?.description || r.exceptionDetails.text || "unknown"));
  }
  return r?.result?.value;
}

// 只执行、不取值：避免 CDP 把 X6 对象按值序列化（reference chain too long）。
function exec(cdp, sessionId, expression) {
  return evaluate(cdp, sessionId, `(()=>{ ${expression}\n; return 0; })()`);
}

export async function render(spec, opts = {}) {
  if (typeof WebSocket !== "function") throw new Error("需要 Node.js ≥ 22（内置 WebSocket）。当前: " + process.version);
  const mfDir = opts.mindflowDir || findMindFlow();
  const scale = opts.scale || 1.5;
  const pad = opts.padding ?? (spec.mode === "mind" ? 70 : 12);
  const maxSide = opts.maxSide || 6000;
  const outDir = resolve(opts.outDir || ".");
  mkdirSync(outDir, { recursive: true });
  const probe = resolve(mfDir, `__mf_draw_${process.pid}.tmp.html`);
  writeFileSync(probe, readFileSync(resolve(mfDir, "index.html"), "utf8"), "utf8");

  const browser = opts.browser || findBrowser();
  const port = await freePort();
  const profile = resolve(outDir, `.chrome-profile-mf-${process.pid}`);
  mkdirSync(profile, { recursive: true });
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--hide-scrollbars", "--mute-audio",
    "--force-device-scale-factor=" + scale,
    "--window-size=1600,1000",
    "--user-data-dir=" + profile,
    "--remote-debugging-port=" + port,
    "about:blank",
  ], { stdio: "ignore" });

  let ws;
  try {
    const version = await waitHttp(`http://127.0.0.1:${port}/json/version`, 30000);
    ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => {
      ws.addEventListener("open", res, { once: true });
      ws.addEventListener("error", () => rej(new Error("CDP WebSocket 连接失败")), { once: true });
    });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + probe.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    await cdp.send("Network.enable", {}, sessionId);
    await cdp.send("Network.setCacheDisabled", { cacheDisabled: true }, sessionId);
    await cdp.send("Runtime.evaluate", {
      expression: `window.__errs=[];window.addEventListener("error",e=>window.__errs.push(String(e.message)));`,
    }, sessionId);
    await cdp.send("Page.reload", { ignoreCache: true }, sessionId);
    await cdp.send("Runtime.evaluate", {
      expression: `window.__errs=[];window.addEventListener("error",e=>window.__errs.push(String(e.message)));`,
    }, sessionId);

    const deadline = Date.now() + 30000;
    for (;;) {
      const ok = await evaluate(cdp, sessionId, "!!(window.graph && window.MF_DOC && window.MF_RESTORE && window.MF_APPLY_MODE_VISIBILITY)");
      if (ok) break;
      if (Date.now() > deadline) throw new Error("MindFlow 页面未就绪（30s）");
      await sleep(150);
    }

    // 等页面自身的空图初始化（"中心主题" 的 setTimeout(ensureRoot,0)）跑完，避免 restore 后又被补一个根。
    await sleep(300);

    let vw = Math.round(spec.width || 1600);
    let vh = Math.round(spec.height || 900);
    if (spec.mode === "mind") { vw = 2200; vh = 1500; }
    await cdp.send("Emulation.setDeviceMetricsOverride", { width: vw, height: vh, deviceScaleFactor: scale, mobile: false }, sessionId);
    await exec(cdp, sessionId, HIDE_UI);
    await exec(cdp, sessionId, CHECK_FN);

    const payload = { cells: spec.cells, mfDoc: spec.mfDoc };
    await evaluate(cdp, sessionId, `(async()=>{
      window.MF_RESTORE(${JSON.stringify(payload)});
      ${spec.mode === "flow" ? `window.graph.getNodes().filter(n => (n.getData()||{}).kind === "mind").forEach(n => window.graph.removeCell(n));
      window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge").forEach(e => window.graph.removeCell(e));` : ""}
      if (document.fonts && document.fonts.ready) { try { await document.fonts.ready; } catch(e) {} }
      await new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)));
      await new Promise(r=>setTimeout(r, ${opts.settle ?? 450}));
      return true;
    })()`);

    if (spec.autoSize) {
      const bb = JSON.parse(await evaluate(cdp, sessionId, "window.__MF_BBOX__()"));
      vw = Math.max(420, Math.min(maxSide, Math.ceil(bb.width + 2 * pad)));
      vh = Math.max(300, Math.min(maxSide, Math.ceil(bb.height + 2 * pad)));
      await cdp.send("Emulation.setDeviceMetricsOverride", { width: vw, height: vh, deviceScaleFactor: scale, mobile: false }, sessionId);
      await exec(cdp, sessionId, `window.graph.resize(${vw},${vh});`);
    }

    await exec(cdp, sessionId, `try{window.graph.zoomToFit({padding:${pad},maxScale:1});}catch(e){}`);
    await sleep(opts.waitAfterFit ?? 350);

    let check = JSON.parse(await evaluate(cdp, sessionId, `window.__MF_CHECK__(${spec.autoSize ? "null" : `{w:${vw},h:${vh}}`})`));
    let fit = null;
    if (check.clipped && opts.autofit !== false) {
      const before = { count: check.clipped, items: check.clippedItems };
      const r = JSON.parse(await evaluate(cdp, sessionId, "window.__MF_FIT__()"));
      fit = { before, after: { count: r.check.clipped, items: r.check.clippedItems }, changed: r.changed };
      check = r.check;
      if (fit.changed) {
        await exec(cdp, sessionId, `try{window.graph.zoomToFit({padding:${pad},maxScale:1});}catch(e){}`);
        await sleep(200);
        check = JSON.parse(await evaluate(cdp, sessionId, "window.__MF_CHECK__(null)"));
      }
    }

    let png = null;
    if (opts.png !== false) {
      const shot = await cdp.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false }, sessionId);
      png = Buffer.from(shot.data, "base64");
    }
    let svg = null;
    let svgError = null;
    if (opts.svg) {
      try {
        svg = await evaluate(cdp, sessionId, "window.__MF_SVG__()");
      } catch (e) {
        // SVG 导出失败不影响 PNG/JSON 交付，但要把原因带回给调用方
        svgError = e?.message || String(e);
      }
    }
    const docJson = opts.json === false ? null : JSON.parse(await evaluate(cdp, sessionId, "window.__MF_SERIALIZE__()"));

    return {
      ok: check.diagonal === 0 && (check.errs || []).length === 0 && (check.clipped || 0) === 0,
      check, fit, png, svg, svgError, doc: docJson,
      meta: { width: vw, height: vh, scale, mindflowDir: mfDir, padding: pad },
    };
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    try { unlinkSync(probe); } catch { /* ignore */ }
    cleanupProfile(profile);
  }
}
