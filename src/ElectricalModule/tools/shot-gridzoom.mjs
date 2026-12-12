#!/usr/bin/env node
// ====
// 请求 C 五项修复「可视化证据」截图（真实浏览器）
//
//   一图同框证明五件事：
//     ① 网格步长默认 5，画出来的格子与拖动吸附距离是同一个数
//     ② 启动/适配窗口后画布把真实倍率回执给宿主（工具栏不再停在 100%）
//     ③ 电缆定义无可见边框，但可选中、可按 Tab 循环 4 个朝向
//     ④ 系统图双击电缆能插入 T 节点并打断原导线
//     ⑤ 自动连接套用 CommonCablePresets 并按连接元件推断芯数
//
//   用法：
//     node shot-gridzoom.mjs
//     node shot-gridzoom.mjs --browser "C:/.../msedge.exe"
//     SHOT_W=1700 SHOT_H=1000 node shot-gridzoom.mjs      # 自定义视口
// ====

import { spawn } from "node:child_process";
import { copyFileSync, existsSync, unlinkSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const PROBE_SRC = resolve(__dirname, "zzgridzoom-shot.html");
const PROBE = resolve(ELECTRICAL_DIR, "__gridzoom_shot.tmp.html");
const OUT_DIR = resolve(__dirname, "shots");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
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

async function main() {
  if (!existsSync(PROBE_SRC)) { console.error("截图页不存在: " + PROBE_SRC); process.exit(2); }
  if (!existsSync(ELECTRICAL_DIR)) { console.error("画布目录不存在: " + ELECTRICAL_DIR); process.exit(2); }
  mkdirSync(OUT_DIR, { recursive: true });
  copyFileSync(PROBE_SRC, PROBE);

  const browser = findBrowser();
  const port = await freePort();
  const W = Number(process.env.SHOT_W || 1700);
  const H = Number(process.env.SHOT_H || 1000);
  const profile = resolve(process.env.TEMP || "/tmp", "gridzoom-shot-" + Date.now());

  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", `--window-size=${W},${H}`,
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
    const { targetId } = await cdp.send("Target.createTarget", {
      url: "file:///" + PROBE.replace(/\\/g, "/"),
    });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    await cdp.send("Emulation.setDeviceMetricsOverride",
      { width: W, height: H, deviceScaleFactor: 2, mobile: false }, sessionId);

    const ev = async (expr) => (await cdp.send("Runtime.evaluate",
      { expression: expr, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;

    const deadline = Date.now() + 60000;
    let ready = false;
    while (Date.now() < deadline) {
      await sleep(300);
      if (await ev("!!window.__SHOT_READY__")) { ready = true; break; }
    }
    if (!ready) {
      console.error("截图页未就绪，页面状态：\n" + (await ev("document.body.innerText.slice(0,1200)")));
      process.exitCode = 3;
      return;
    }
    await sleep(700);

    const r = await cdp.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false }, sessionId);
    const p = resolve(OUT_DIR, "gridzoom-fixed.png");
    writeFileSync(p, Buffer.from(r.data, "base64"));
    console.log("shot -> " + p);

    const panel = await ev("document.getElementById('panel').innerText");
    if (panel) console.log("\n--- 面板读数 ---\n" + panel);
    console.log("画布最终倍率 = " + (await ev("window.__shotZoom")) + "%");
    console.log("画布 " + (await ev("window.__shotDebug")));
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    try { unlinkSync(PROBE); } catch { /* ignore */ }
  }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
