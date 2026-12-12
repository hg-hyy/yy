import { spawn } from "node:child_process";
import { copyFileSync, existsSync, unlinkSync, writeFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const PROBE_SRC = resolve(__dirname, "snapdim-probe.html");
const PROBE = resolve(ELECTRICAL_DIR, "__snapdim_probe.tmp.html");
const SHOT = resolve(__dirname, "snapdim-shot.png");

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
  if (!hit) { console.error("no browser"); process.exit(2); }
  return hit;
}
function freePort() {
  return new Promise((res, rej) => {
    const srv = net.createServer();
    srv.unref(); srv.on("error", rej);
    srv.listen(0, "127.0.0.1", () => { const p = srv.address().port; srv.close(() => res(p)); });
  });
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitHttp(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try { const r = await fetch(url); if (r.ok) return await r.json(); } catch {}
    await sleep(120);
  }
  throw new Error("timeout " + url);
}
class Cdp {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
    ws.addEventListener("message", (ev) => {
      const msg = JSON.parse(ev.data);
      if (msg.id && this.pending.has(msg.id)) {
        const { resolve, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        msg.error ? reject(new Error(JSON.stringify(msg.error))) : resolve(msg.result);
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

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "snapdim-probe-profile-" + Date.now());
  if (!existsSync(PROBE_SRC)) { console.error("no probe"); process.exit(2); }
  copyFileSync(PROBE_SRC, PROBE);

  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--window-size=1400,1000", "--user-data-dir=" + profile,
    "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });

  let ws;
  try {
    const version = await waitHttp(`http://127.0.0.1:${port}/json/version`, 25000);
    ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + PROBE.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);

    let text = null;
    const deadline = Date.now() + 30000;
    while (Date.now() < deadline) {
      await sleep(400);
      const r = await cdp.send("Runtime.evaluate", { expression: "window.__PROBE_TEXT__ || ''", returnByValue: true }, sessionId);
      text = r?.result?.value;
      if (text) break;
    }
    if (!text) {
      const r = await cdp.send("Runtime.evaluate", { expression: "document.title + '\\n' + Array.from(document.querySelectorAll('pre')).map(p=>p.textContent).join('\\n')", returnByValue: true }, sessionId);
      console.error("no result: " + (r?.result?.value || "(empty)"));
      process.exitCode = 3; return;
    }
    console.log(text);
    // 视觉留档：截取画布区域（确认标注折线不再出现黑色填充）
    try {
      const rect = await cdp.send("Runtime.evaluate", {
        expression: "JSON.stringify(document.getElementById('container').getBoundingClientRect())",
        returnByValue: true,
      }, sessionId);
      const b = JSON.parse(rect?.result?.value || "{}");
      if (b.width > 0) {
        const shot = await cdp.send("Page.captureScreenshot", {
          format: "png",
          clip: { x: b.left, y: b.top, width: b.width, height: b.height, scale: 1 },
        }, sessionId);
        writeFileSync(SHOT, Buffer.from(shot.data, "base64"));
        console.log("shot -> " + SHOT);
      }
    } catch (e) { console.log("shot skipped: " + e.message); }
    const m = /pass=(\d+)\s+fail=(\d+)/.exec(text);
    if (!m || Number(m[2]) > 0) process.exitCode = 1;
  } finally {
    try { ws && ws.close(); } catch {}
    try { child.kill(); } catch {}
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    try { unlinkSync(PROBE); } catch {}
  }
}
main().catch((e) => { console.error("run fail: " + (e?.stack || e)); process.exit(2); });
