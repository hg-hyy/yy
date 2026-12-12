// 探针：加载演示工程封面/目录页，测量每个 <text> 的 fontSize / bbox / x,y / text-anchor，
// 用来确定 CAD 文本导出的「字高」与「基线锚点」正确算法。
import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const __dirname = fileURLToPath(new URL(".", import.meta.url));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const PROJECT = resolve(__dirname, "../Resources/DemoProject.elecproj");
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const PAGE_NO = Number(process.argv.find((a) => a.startsWith("--page="))?.slice(7) || 1);

const BROWSERS = [
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
];
const BROWSER = BROWSERS.find((p) => existsSync(p));
if (!BROWSER) { console.error("no browser"); process.exit(2); }

const freePort = () => new Promise((res, rej) => {
  import("node:net").then(({ default: net }) => {
    const s = net.createServer();
    s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
    s.on("error", rej);
  });
});

class Cdp {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
    ws.addEventListener("message", (ev) => {
      let msg; try { msg = JSON.parse(ev.data); } catch { return; }
      if (msg.id && this.pending.has(msg.id)) {
        const { res, rej } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        if (msg.error) rej(new Error(msg.error.message)); else res(msg.result);
      }
    });
  }
  send(method, params = {}, sessionId) {
    const id = ++this.id;
    return new Promise((res, rej) => {
      this.pending.set(id, { res, rej });
      this.ws.send(JSON.stringify(sessionId ? { id, method, params, sessionId } : { id, method, params }));
      setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); rej(new Error(method + " timeout")); } }, 30000);
    });
  }
}

async function waitJson(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try { const r = await fetch(url); if (r.ok) return await r.json(); } catch {}
    await sleep(120);
  }
  throw new Error("timeout " + url);
}

const project = JSON.parse(readFileSync(PROJECT, "utf8"));
const page = project.Pages[PAGE_NO - 1];
if (!page) { console.error("no page " + PAGE_NO); process.exit(2); }
console.log(`page ${PAGE_NO}: ${page.Title}`);

const port = await freePort();
const profile = resolve(tmpdir(), "textmetrics-" + Date.now());
const child = spawn(BROWSER, [
  "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
  "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
], { stdio: "ignore" });

let ws;
try {
  const version = await waitJson(`http://127.0.0.1:${port}/json/version`, 30000);
  ws = new WebSocket(version.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
  const cdp = new Cdp(ws);
  const { targetId } = await cdp.send("Target.createTarget", { url: pathToFileURL(INDEX_HTML).href });
  const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
  await cdp.send("Runtime.enable", {}, sessionId);
  const ev = async (expression) => {
    const r = await cdp.send("Runtime.evaluate", { expression, returnByValue: true }, sessionId);
    if (r?.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
    return r?.result?.value;
  };

  const deadline = Date.now() + 45000; let ready = false;
  while (Date.now() < deadline) {
    if (await ev("!!(window.graph && window.SYMBOL_DEFS && window.exportCadEntities)")) { ready = true; break; }
    await sleep(200);
  }
  if (!ready) throw new Error("frontend not ready");

  await ev(`window.loadDiagram(${JSON.stringify(page.JsonContent)}); window.zoomToFitAndSync && window.zoomToFitAndSync({padding:40,maxScale:1.2}); true`);
  await sleep(300);

  const report = await ev(`(() => {
    const out = [];
    document.querySelectorAll('#container text').forEach((el) => {
      const cs = getComputedStyle(el);
      let bb = null;
      try { bb = el.getBBox(); } catch (e) {}
      if (!bb) return;
      out.push({
        text: (el.textContent || '').trim().slice(0, 24),
        fontSize: cs.fontSize,
        bboxH: +bb.height.toFixed(2),
        bboxW: +bb.width.toFixed(2),
        x: el.getAttribute('x'),
        y: el.getAttribute('y'),
        anchor: el.getAttribute('text-anchor') || cs.textAnchor || 'start',
        inLabel: !!el.closest('.x6-edge-label'),
        parentTag: el.parentElement ? el.parentElement.tagName.toLowerCase() : '',
        tspans: el.querySelectorAll('tspan').length,
      });
    });
    return out.filter(t => t.text);
  })()`);

  const rows = report.filter(r => !r.inLabel && r.parentTag !== 'fo' && !r.parentTag.includes('div'));
  console.log('total text:', report.length, 'svg-text:', rows.length);
  rows.slice(0, 40).forEach((r) => {
    const fs = parseFloat(r.fontSize) || 0;
    const ratio = fs > 0 ? (r.bboxH / fs).toFixed(3) : '-';
    console.log(
      `fs=${String(r.fontSize).padStart(8)} bboxH=${String(r.bboxH).padStart(7)} ratio=${String(ratio).padStart(6)} x=${String(r.x).padStart(8)} y=${String(r.y).padStart(8)} anchor=${String(r.anchor).padStart(7)} tspans=${r.tspans} :: ${JSON.stringify(r.text)}`
    );
  });
} finally {
  try { ws && ws.close(); } catch {}
  try { child.kill(); } catch {}
  for (let i = 0; i < 10; i++) {
    try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 200); } catch {} }
  }
}
