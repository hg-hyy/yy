#!/usr/bin/env node
// 端口标签探针：截图 + 诊断（真实浏览器）
// 用法: node shot-portlabel.mjs [--shots] [--diag]
import { spawn } from "node:child_process";
import { copyFileSync, existsSync, unlinkSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const PROBE_SRC = resolve(__dirname, "portlabel-probe.html");
const PROBE = resolve(ELECTRICAL_DIR, "__portlabel_probe.tmp.html");
const OUT_DIR = resolve(__dirname, "shots");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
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

const DIAG = `(function(){
  try {
    var n = graph.getNodes()[0];
    var out = { angle: n.getAngle ? n.getAngle() : null, ports: [] };
    (n.getPorts()||[]).forEach(function(p){
      out.ports.push({ id: p.id, group: p.group, lp: p.label && p.label.position ? JSON.stringify(p.label.position) : null });
    });
    return JSON.stringify(out);
  } catch (e) { return 'ERR ' + e.message; }
})()`;

async function main() {
  const doShots = process.argv.indexOf("--shots") >= 0 || process.argv.indexOf("--diag") < 0;
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "portlabel-shot-" + Date.now());
  if (!existsSync(ELECTRICAL_DIR)) { console.error("画布目录不存在"); process.exit(2); }
  mkdirSync(OUT_DIR, { recursive: true });
  copyFileSync(PROBE_SRC, PROBE);

  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--window-size=1280,900",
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
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + PROBE.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);

    const ev = async (expr) => (await cdp.send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;

    let text = null;
    const deadline = Date.now() + 40000;
    while (Date.now() < deadline) {
      await sleep(300);
      text = await ev("window.__PROBE_TEXT__ || ''");
      if (text) break;
    }
    console.log("=== PROBE ===\n" + text);
    if (/fail=[1-9]/.test(text || "")) process.exitCode = 1;

    if (process.argv.indexOf("--diag") >= 0) {
      for (const st of ["vertical", "rot90", "rot180"]) {
        await ev(`__mfSetState(${JSON.stringify(st)})`);
        await sleep(260);
        console.log("DIAG " + st + " -> " + (await ev(DIAG)));
      }
    }

    const zoom = Number(process.env.SHOT_ZOOM || 3);
    await ev(`graph.zoomTo(${zoom}); true`);
    await sleep(300);

    if (doShots) {
      // SHOT_STATES=rect,rect90 可只截指定状态（名字即状态名）
      const states = process.env.SHOT_STATES
        ? process.env.SHOT_STATES.split(",").map((s) => s.trim()).filter(Boolean)
        : ["vertical", "rot90", "rot180", "module", "hidden"];
      const prefix = process.env.SHOT_STATES ? "v2-" : "v2-";
      const DUMP = `(function(){
        try {
          var n = graph.getNodes()[0]; if (!n) return 'no node';
          var v = graph.findViewByCell(n); if (!v) return 'no view';
          var txts = v.container.querySelectorAll('.x6-port text');
          var out = ['angle=' + n.getAngle() + ' labelEls=' + txts.length + ' zoom=' + graph.zoom() + ' ports=' + (n.getPorts()||[]).length];
          for (var i = 0; i < Math.min(txts.length, 6); i++) {
            var t = txts[i], r = t.getBoundingClientRect(), cs = getComputedStyle(t);
            out.push('  ' + i + ' "' + t.textContent + '" rect=' + Math.round(r.left) + ',' + Math.round(r.top) + ' ' + Math.round(r.width) + 'x' + Math.round(r.height)
              + ' vis=' + cs.visibility + ' disp=' + cs.display + ' op=' + cs.opacity + ' fill=' + cs.fill + ' tf=' + t.getAttribute('transform'));
          }
          var el = txts[0], chain = [];
          while (el && el !== document.body) { chain.push(el.tagName + '.' + (el.getAttribute('class') || '')); el = el.parentNode; }
          out.push('  chain=' + chain.join(' < '));
          return out.join('\\n');
        } catch (e) { return 'ERR ' + e.message; }
      })()`;
      for (const st of states) {
        const name = prefix + st;
        await ev(`__mfSetState(${JSON.stringify(st)})`);
        await sleep(520);
        if (process.argv.indexOf("--dump") >= 0) console.log("DUMP " + st + " ->\n" + (await ev(DUMP)));
        const r = await cdp.send("Page.captureScreenshot", { format: "png" }, sessionId);
        const p = resolve(OUT_DIR, name + ".png");
        writeFileSync(p, Buffer.from(r.data, "base64"));
        console.log("shot -> " + p);
      }
    }
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    try { unlinkSync(PROBE); } catch { /* ignore */ }
  }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
