#!/usr/bin/env node
// 直接实验：对同一根边，用不同 args 调用 manhattan，看是否回落 orth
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
  try { r = X6.routerRegistry.get('manhattan')([], args, view); } catch (ex) { err = String(ex && ex.message || ex); }
  var warned = window.__warnStacks.length - before;
  arr.length = 0; for (var i = 0; i < saved.length; i++) arr.push(saved[i]);
  return { warned: warned, err: err, out: (r || []).length,
    pts: (r || []).map(function (p) { return Math.round(p.x) + ',' + Math.round(p.y); }),
    src: e.getSource(), tgt: e.getTarget(),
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
  const profile = resolve(process.env.TEMP || "/tmp", "wdir-" + Date.now());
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
    await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
    await sleep(1500);
    console.log("页：" + PAGE + "  边：" + EDGE);
    console.log("frame =", JSON.stringify(await ev("JSON.stringify(window.__frame())")));
    const nodes = JSON.parse(await ev("JSON.stringify(window.__allNodes())"));
    console.log("nodes =");
    nodes.forEach((n) => console.log(`   ${n.id} ${n.st} x[${n.x1},${n.x2}] y[${n.y1},${n.y2}]`));

    const frameId = JSON.parse(await ev("JSON.stringify(window.__frame())"))?.id;
    const allIds = nodes.map((n) => n.id);
    console.log("\n--- 逐个保留一个障碍物（excludeNodes = ALL 去掉 X）---");
    for (const n of nodes) {
      const keep = allIds.filter((id) => id !== n.id);
      await ev("window.__warnStacks.length=0;");
      const args = { step: 10, padding: 15, excludeNodes: keep };
      const expr = `JSON.stringify((function(){try{return window.__tryRoute(${JSON.stringify(EDGE)}, ${JSON.stringify(args)});}catch(e){return {err:String(e&&e.stack||e)};}})())`;
      const raw = await ev(expr);
      const r = typeof raw === "string" ? JSON.parse(raw) : { err: "eval failed" };
      console.log(`  障碍物=${n.id.padEnd(38)} ${n.st.padEnd(22)} warned=${r.warned} out=${r.out}`);
    }

    const cases = [
      ["baseline (excl=[])", { step: 10, padding: 15 }],
      ["excl=[frame]", { step: 10, padding: 15, excludeNodes: [frameId] }],
      ["excl=ALLminusFrame (10)", { step: 10, padding: 15, excludeNodes: allIds.filter((id) => id !== frameId) }],
      ["excl=ALL (11)", { step: 10, padding: 15, excludeNodes: allIds }],
      ["excl=[frame] again", { step: 10, padding: 15, excludeNodes: [frameId] }],
      ["excl=ALLminusFrame again", { step: 10, padding: 15, excludeNodes: allIds.filter((id) => id !== frameId) }],
    ];
    for (const [label, args] of cases) {
      await ev("window.__warnStacks.length=0;");
      const expr = `JSON.stringify((function(){try{return window.__tryRoute(${JSON.stringify(EDGE)}, ${JSON.stringify(args)});}catch(e){return {err:String(e&&e.stack||e)};}})())`;
      const raw = await ev(expr);
      if (typeof raw !== "string") { console.log(`\n${label}\n   <evaluate failed: ${JSON.stringify(raw)}>`); continue; }
      const r = JSON.parse(raw);
      console.log(`\n${label}\n   warned=${r.warned} out=${r.out} err=${r.err}`);
      console.log(`   sp=${JSON.stringify(r.sp)} tp=${JSON.stringify(r.tp)}`);
      console.log(`   pts=${JSON.stringify(r.pts)}`);
    }
    console.log("\n--- X6 exports ---");
    console.log(await ev("Object.keys(X6).join(',')"));
  } finally { try { ws && ws.close(); } catch { } try { child.kill(); } catch { }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } } }
}
main().catch((e) => { console.error("失败: " + (e?.stack || e)); process.exit(2); });
