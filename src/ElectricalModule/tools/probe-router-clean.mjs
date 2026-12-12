#!/usr/bin/env node
// 干净实验：每个用例前重新 loadDiagram（排除 X6 网格缓存干扰）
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
window.__tryRoute = function (edgeId, args) {
  var e = graph.getEdges().filter(function (x) { return x.id === edgeId; })[0];
  if (!e) return { err: 'no edge ' + edgeId };
  var view = graph.findViewByCell(e);
  if (!view) return { err: 'no view' };
  var arr = window.EPLAN_MANHATTAN_EXCLUDE_NODES;
  var saved = arr.slice(); arr.length = 0;
  var before = window.__warnStacks.length;
  var r = null, err = null;
  try { r = X6.routerRegistry.get('manhattan')([], args, view); } catch (ex) { err = String(ex && ex.stack || ex); }
  var warned = window.__warnStacks.length - before;
  arr.length = 0; for (var i = 0; i < saved.length; i++) arr.push(saved[i]);
  return { warned: warned, err: err, out: (r || []).length, sp: e.getSourcePoint(), tp: e.getTargetPoint() };
};
window.__frame = function () {
  var f = graph.getNodes().filter(function (n) { var d = n.getData() || {}; return d.isFrame === true || /^Sheet_/.test(d.symbolType || ''); })[0];
  return f ? { id: f.id } : null;
};
window.__allIds = function () { return graph.getNodes().map(function (n) { return n.id; }); };
`;

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
  const page = (proj.Pages || []).find((p) => p.Title === PAGE);
  if (!page) { console.error("找不到页 " + PAGE); process.exit(2); }
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "wclean-" + Date.now());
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

    const reload = async () => {
      await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
      await sleep(1200);
    };
    await reload();
    const frameId = JSON.parse(await ev("JSON.stringify(window.__frame())"))?.id;
    const allIds = JSON.parse(await ev("JSON.stringify(window.__allIds())"));
    console.log("页：" + PAGE + " 边：" + EDGE + " frame=" + frameId + " nodes=" + allIds.length);

    const et = JSON.parse(await ev(`JSON.stringify((function(){var e=graph.getEdges().filter(function(x){return x.id===${JSON.stringify(EDGE)};})[0];return {s:e.getSource().cell,t:e.getTarget().cell};})())`));
    console.log(`边 ${EDGE}: source=${et.s} target=${et.t}`);
    const cases = [
      ["excl=[frame]  (当前行为)", { step: 10, padding: 15, excludeNodes: [frameId] }],
      [`excl=[frame,${et.s},${et.t}]  ★ 含源/目标`, { step: 10, padding: 15, excludeNodes: [frameId, et.s, et.t] }],
      [`excl=[frame,${et.s}]`, { step: 10, padding: 15, excludeNodes: [frameId, et.s] }],
      [`excl=[frame,${et.t}]`, { step: 10, padding: 15, excludeNodes: [frameId, et.t] }],
    ];
    for (const [label, args] of cases) {
      await reload();
      await ev("window.__warnStacks.length=0;");
      const expr = `JSON.stringify((function(){try{return window.__tryRoute(${JSON.stringify(EDGE)}, ${JSON.stringify(args)});}catch(e){return {err:String(e&&e.stack||e)};}})())`;
      const r = JSON.parse(await ev(expr));
      console.log(`\n${label}\n   warned=${r.warned} out=${r.out} err=${r.err} sp=${JSON.stringify(r.sp)} tp=${JSON.stringify(r.tp)}`);
    }
  } finally { try { ws && ws.close(); } catch { } try { child.kill(); } catch { }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } } }
}
main().catch((e) => { console.error("失败: " + (e?.stack || e)); process.exit(2); });
