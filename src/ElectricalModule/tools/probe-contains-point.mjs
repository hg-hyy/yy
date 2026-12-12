#!/usr/bin/env node
// 深挖：patch X6.Rectangle.prototype.containsPoint，记录 isAccessible 的判定
import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const ELECPROJ = resolve(__dirname, "../../ElectricalModule/Resources/DemoProject.elecproj");
const PAGE = process.env.PAGE || "380V 主回路与 24V 控制回路";
const EDGE = process.env.EDGE || "w1";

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
window.__warnStacks = [];
(function () { var ow = console.warn; console.warn = function () {
  var msg = Array.prototype.map.call(arguments, function (a) { return String(a); }).join(' ');
  if (/manhattan/i.test(msg)) window.__warnStacks.push(msg);
  return ow.apply(console, arguments); }; })();
window.__cpLog = [];
(function () {
  var proto = X6.Rectangle.prototype;
  var orig = proto.containsPoint;
  proto.containsPoint = function (p, tol) {
    var r = orig.call(this, p, tol);
    if (window.__cpOn && window.__cpLog.length < 4000) {
      var pt = X6.Point.create(p, tol);
      window.__cpLog.push({ rx: Math.round(this.x), ry: Math.round(this.y),
        rw: Math.round(this.width), rh: Math.round(this.height),
        px: Math.round(pt.x * 10) / 10, py: Math.round(pt.y * 10) / 10, r: !!r });
    }
    return r;
  };
})();
window.__tryRoute = function (edgeId, args) {
  var e = graph.getEdges().filter(function (x) { return x.id === edgeId; })[0];
  if (!e) return { err: 'no edge ' + edgeId };
  var view = graph.findViewByCell(e);
  if (!view) return { err: 'no view' };
  var arr = window.EPLAN_MANHATTAN_EXCLUDE_NODES;
  var saved = arr.slice(); arr.length = 0;
  var before = window.__warnStacks.length;
  window.__cpLog = []; window.__cpOn = true;
  var r = null, err = null;
  try { r = X6.routerRegistry.get('manhattan')([], args, view); } catch (ex) { err = String(ex && ex.stack || ex); }
  window.__cpOn = false;
  var warned = window.__warnStacks.length - before;
  arr.length = 0; for (var i = 0; i < saved.length; i++) arr.push(saved[i]);
  return { warned: warned, err: err, out: (r || []).length, cpCount: window.__cpLog.length,
    sp: e.getSourcePoint(), tp: e.getTargetPoint() };
};
window.__frame = function () {
  var f = graph.getNodes().filter(function (n) { var d = n.getData() || {}; return d.isFrame === true || /^Sheet_/.test(d.symbolType || ''); })[0];
  return f ? { id: f.id, st: (f.getData() || {}).symbolType } : null;
};
window.__allNodes = function () {
  return graph.getNodes().map(function (n) { var d = n.getData() || {}; var p = n.getPosition(), s = n.getSize();
    return { id: n.id, st: d.symbolType || n.shape, x1: p.x, y1: p.y, x2: p.x + s.width, y2: p.y + s.height }; });
};
`;

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
  const page = (proj.Pages || []).find((p) => p.Title === PAGE);
  if (!page) { console.error("找不到页 " + PAGE); process.exit(2); }
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "wcp-" + Date.now());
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
    while (Date.now() < dl) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram && X6 && X6.Rectangle)")) break; }
    await ev(INJECT);
    await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
    await sleep(1500);
    const frameId = JSON.parse(await ev("JSON.stringify(window.__frame())"))?.id;
    console.log("frame =", frameId);

    for (const [label, args] of [
      ["excl=[frame] (FAIL case)", { step: 10, padding: 15, excludeNodes: [frameId] }],
      ["excl=[] (frame obstacle)", { step: 10, padding: 15 }],
    ]) {
      const expr = `JSON.stringify((function(){try{return window.__tryRoute(${JSON.stringify(EDGE)}, ${JSON.stringify(args)});}catch(e){return {err:String(e&&e.stack||e)};}})())`;
      const r = JSON.parse(await ev(expr));
      console.log(`\n===== ${label} =====  warned=${r.warned} out=${r.out} cpCount=${r.cpCount}`);
      const log = JSON.parse(await ev("JSON.stringify(window.__cpLog.slice(0, 60))"));
      // dedupe by (rect, point)
      const seen = new Set();
      log.forEach((c) => {
        const k = `${c.rx},${c.ry},${c.rw},${c.rh}|${c.px},${c.py}`;
        if (seen.has(k)) return; seen.add(k);
        console.log(`   rect[${c.rx},${c.ry} ${c.rw}x${c.rh}] pt(${c.px},${c.py}) -> ${c.r ? "INSIDE" : "outside"}`);
      });
      const inside = log.filter((c) => c.r).length;
      console.log(`   (${log.length} calls, ${inside} INSIDE)`);
    }
  } finally { try { ws && ws.close(); } catch { } try { child.kill(); } catch { }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } } }
}
main().catch((e) => { console.error("失败: " + (e?.stack || e)); process.exit(2); });
