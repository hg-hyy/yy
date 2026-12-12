#!/usr/bin/env node
// 诊断：X6 manhattan A* 是否静默回落 orth（X6 在 A* 无解时 log warn 并回落 orth）
import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const ELECPROJ = resolve(__dirname, "../../ElectricalModule/Resources/DemoProject.elecproj");
const PAGES = (process.env.PAGES || "380V 主回路与 24V 控制回路|PLC 硬件总览").split("|");
const WAIT = Number(process.env.WAIT || 1500);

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
  constructor(ws) { this.ws = ws; this.id = 0; this.pending = new Map(); this.onEvent = null; ws.addEventListener("message", (ev) => { const m = JSON.parse(ev.data); if (m.id && this.pending.has(m.id)) { const { resolve, reject } = this.pending.get(m.id); this.pending.delete(m.id); m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result); } else if (m.method && this.onEvent) this.onEvent(m); }); }
  send(method, params = {}, sessionId) { const id = ++this.id; const p = { id, method, params }; if (sessionId) p.sessionId = sessionId; return new Promise((resolve, reject) => { this.pending.set(id, { resolve, reject }); this.ws.send(JSON.stringify(p)); }); }
}

const INJECT = `
window.__warnStacks = [];
(function () {
  var ow = console.warn;
  console.warn = function () {
    var msg = Array.prototype.map.call(arguments, function (a) { return String(a); }).join(' ');
    if (/manhattan/i.test(msg)) {
      window.__warnStacks.push({ msg: msg, stack: (new Error()).stack });
    }
    return ow.apply(console, arguments);
  };
})();
window.__routeStats = { manhattan: 0, orth: 0, lastArgs: null, calls: [] };
(function () {
  var reg = X6.routerRegistry;
  if (!reg) return;
  var m = reg.get('manhattan'), o = reg.get('orth');
  X6.Graph.registerRouter('manhattan', function (p, a, v) {
    var st = window.__routeStats;
    st.manhattan++;
    st.lastArgs = JSON.parse(JSON.stringify(a || {}));
    var exclAtCall = (window.EPLAN_MANHATTAN_EXCLUDE_NODES || []).length;
    var before = st.orth;
    var r = m.call(this, p, a, v);
    st.calls.push({
      exclAtCall: exclAtCall,
      nodeCount: (v && v.graph) ? v.graph.getNodes().length : -1,
      fellBack: st.orth > before,
      pts: JSON.parse(JSON.stringify(p || [])),
      nOut: (r || []).length,
      stack: (new Error()).stack.split('\\n').slice(1, 5).join(' | ')
    });
    return r;
  }, true);
  X6.Graph.registerRouter('orth', function (p, a, v) { window.__routeStats.orth++; return o.call(this, p, a, v); }, true);
})();
window.__exclInfo = function () {
  return {
    installed: window.__EPLAN_OBSTACLE_ROUTER_INSTALLED,
    sameRegistry: (X6.routerRegistry.get('manhattan') === (window.graph && window.graph.options && null)) ? 'n/a' : typeof X6.routerRegistry.get('manhattan'),
    wrapped: !!(X6.routerRegistry.get('manhattan') && X6.routerRegistry.get('manhattan').__eplanObstacleWrapper),
    excl: (window.EPLAN_MANHATTAN_EXCLUDE_NODES || []).map(function (n) {
      return (n && (n.id || n)) + ":" + ((n && n.getData && (n.getData() || {}).symbolType) || "");
    }),
    nodes: graph.getNodes().map(function (n) { var d = n.getData() || {}; return n.id + ":" + (d.symbolType || n.shape); })
  };
};
`;

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "wfb-" + Date.now());
  const child = spawn(browser, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank"], { stdio: "ignore" });
  let ws;
  const logs = [];
  try {
    const v = await waitHttp(`http://127.0.0.1:${port}/json/version`, 25000);
    ws = new WebSocket(v.webSocketDebuggerUrl);
    await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    cdp.onEvent = (m) => {
      if (m.method === "Runtime.consoleAPICalled" && m.sessionId === sessionId) {
        const t = (m.params.args || []).map((a) => a.value ?? a.description ?? "").join(" ");
        if (/manhattan|orth|router/i.test(t)) logs.push(m.params.type + ": " + t);
      }
    };
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    const ev = async (x) => (await cdp.send("Runtime.evaluate", { expression: x, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;
    const dl = Date.now() + 60000;
    while (Date.now() < dl) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram && X6 && X6.routerRegistry)")) break; }
    await ev(INJECT);
    const excl = JSON.parse(await ev("JSON.stringify(window.__exclInfo())"));
    console.log("obstacle router installed =", excl.installed);
    console.log("excludeNodes =", JSON.stringify(excl.excl));
    console.log("all nodes =", JSON.stringify(excl.nodes));
    for (const title of PAGES) {
      const page = (proj.Pages || []).find((p) => p.Title === title);
      if (!page) continue;
      await ev("window.__routeStats.manhattan=0; window.__routeStats.orth=0; window.__routeStats.calls=[]; window.__warnStacks=[];");
      await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)})`);
      await sleep(WAIT);
      const st = JSON.parse(await ev("JSON.stringify(window.__routeStats)"));
      const info = JSON.parse(await ev("JSON.stringify(window.__exclInfo())"));
      console.log("\n===== " + title + " =====");
      console.log("manhattan calls =", st.manhattan, " orth calls =", st.orth);
      console.log("AFTER-load excludeNodes =", JSON.stringify(info.excl));
      console.log("AFTER-load node count =", info.nodes.length);
      console.log("lastArgs =", JSON.stringify(st.lastArgs));
      const fb = st.calls.filter((c) => c.fellBack);
      console.log("fallbacks =", fb.length, "/", st.calls.length);
      st.calls.slice(0, 3).forEach((c) => {
        console.log(`   ${c.fellBack ? "✗FALLBACK" : " ok      "} exclAtCall=${String(c.exclAtCall).padStart(2)} nodes=${String(c.nodeCount).padStart(2)} out=${c.nOut}`);
      });
      const ws = JSON.parse(await ev("JSON.stringify(window.__warnStacks)"));
      console.log("warn stacks =", ws.length);
      if (ws[0]) console.log("   stack[0] = " + ws[0].stack.replace(/\n/g, "\n      "));
    }
    if (logs.length) { console.log("\n--- console ---"); logs.slice(0, 20).forEach((l) => console.log(l)); }
  } finally { try { ws && ws.close(); } catch { } try { child.kill(); } catch { }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } } }
}
main().catch((e) => { console.error("失败: " + (e?.stack || e)); process.exit(2); });
