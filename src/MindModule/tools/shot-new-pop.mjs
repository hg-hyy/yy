#!/usr/bin/env node
// 截图：「新建」下拉展开态（思维导图 / 流程图两项 + 保留提示）
import { spawn } from "node:child_process";
import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/index.html");
const PROBE = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow/__new_pop.tmp.html");
const OUT = resolve(__dirname, "shots/new_pop.png");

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
}
async function main() {
  const raw = readFileSync(INDEX_HTML, "utf8");
  writeFileSync(PROBE, raw.replace("</body>", `<script>
    window.__STEP__ = "boot";
    setTimeout(async () => {
      // 造一点内容（挂两个子主题），让下拉出现「旧图保留」提示
      document.getElementById("btn-mode-mind").click();
      await new Promise(r => setTimeout(r, 400));
      for (let i = 0; i < 2; i++) { window.MF_ADD_CHILD && window.MF_ADD_CHILD(); await new Promise(r => setTimeout(r, 200)); }
      window.MF_DOC.title = "登录功能测试";
      document.getElementById("status-doc").textContent = window.MF_DOC.title;
      await new Promise(r => setTimeout(r, 500));
      document.getElementById("btn-new").click();
      setTimeout(() => { window.__STEP__ = "ready"; }, 250);
    }, 600);
  </script>
  </body>`), "utf8");

  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-newpop-profile-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", `--remote-debugging-port=${port}`,
    `--user-data-dir=${profile}`, "--window-size=1280,720", "--hide-scrollbars",
    "file:///" + PROBE.replace(/\\/g, "/"),
  ], { stdio: "ignore" });
  try {
    const targets = await waitHttp(`http://127.0.0.1:${port}/json/list`, 20000);
    const page = targets.find(t => t.type === "page");
    const ws = new WebSocket(page.webSocketDebuggerUrl);
    await new Promise(r => ws.addEventListener("open", r));
    const cdp = new Cdp(ws);
    await cdp.send("Page.enable");
    await cdp.send("Runtime.enable");
    // 等就绪
    for (let i = 0; i < 60; i++) {
      const r = await cdp.send("Runtime.evaluate", { expression: "window.__STEP__ || ''", returnByValue: true });
      if (r.result.value === "ready") break;
      await sleep(250);
    }
    await sleep(400);
    const shot = await cdp.send("Page.captureScreenshot", { format: "png" });
    const { writeFileSync: wf } = await import("node:fs");
    wf(OUT, Buffer.from(shot.data, "base64"));
    console.log("[shot] new_pop.png — 新建下拉展开态");
  } finally {
    try { child.kill(); } catch {}
    try { unlinkSync(PROBE); } catch {}
  }
  process.exit(0);
}
main().catch(e => { console.error(e); process.exit(1); });
