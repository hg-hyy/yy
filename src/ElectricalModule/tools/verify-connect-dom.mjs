#!/usr/bin/env node
// ====
// 换方向重基准化+连接点无缝：真实浏览器端到端验证
//
//   用 CDP 驱动本机 Chrome / Edge 打开 Electrical 画布的探针页
//   （wwwroot/Electrical/_scale_probe.html），等待 X6 完成挂载与渲染后
//   取回探针结果。相比 --dump-dom，这里保留了完整的合成/渲染循环，
//   因此 contentGroup 变换与端口 DOM 都处于真实可测量的状态。
//
//   用法：
//     node verify-scale-dom.mjs
//     node verify-scale-dom.mjs --browser "C:/Program Files/Google/Chrome/Application/chrome.exe"
// ====

import { spawn } from "node:child_process";
import { copyFileSync, existsSync, unlinkSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
// 探针必须落在画布根目录才能按相对路径加载 js/*.js；跑完即删，不污染 wwwroot。
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const PROBE_SRC = resolve(__dirname, "connect-probe.html");
const PROBE = resolve(ELECTRICAL_DIR, "__connect_probe.tmp.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
  "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
].filter(Boolean);

function findBrowser() {
  const cli = process.argv.indexOf("--browser");
  if (cli >= 0 && process.argv[cli + 1]) return process.argv[cli + 1];
  const hit = CANDIDATES.find((p) => existsSync(p));
  if (!hit) {
    console.error("找不到 Chrome/Edge。可用 CHROME_PATH 环境变量或 --browser 指定。");
    process.exit(2);
  }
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

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitHttp(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try {
      const r = await fetch(url);
      if (r.ok) return await r.json();
    } catch {
      /* 还没起来 */
    }
    await sleep(120);
  }
  throw new Error("等待 DevTools 端点超时: " + url);
}

class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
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
  const profile = resolve(process.env.TEMP || "/tmp", "connect-probe-profile-" + Date.now());

  if (!existsSync(PROBE_SRC)) {
    console.error("探针模板不存在: " + PROBE_SRC);
    process.exit(2);
  }
  if (!existsSync(ELECTRICAL_DIR)) {
    console.error("画布目录不存在: " + ELECTRICAL_DIR);
    process.exit(2);
  }
  copyFileSync(PROBE_SRC, PROBE);

  const child = spawn(
    browser,
    [
      "--headless=new",
      "--disable-gpu",
      "--no-first-run",
      "--no-default-browser-check",
      "--disable-extensions",
      "--window-size=1400,1000",
      "--user-data-dir=" + profile,
      "--remote-debugging-port=" + port,
      "about:blank",
    ],
    { stdio: "ignore" },
  );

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

    // 等探针自己跑完（探针 500ms 后执行；这里再多给一点渲染余量）
    let text = null;
    const deadline = Date.now() + 30000;
    while (Date.now() < deadline) {
      await sleep(400);
      const r = await cdp.send(
        "Runtime.evaluate",
        { expression: "window.__PROBE_TEXT__ || ''", returnByValue: true },
        sessionId,
      );
      text = r?.result?.value;
      if (text) break;
    }

    if (!text) {
      const r = await cdp.send(
        "Runtime.evaluate",
        {
          expression:
            "document.title + '\\n' + Array.from(document.querySelectorAll('pre')).map(p=>p.textContent).join('\\n')",
          returnByValue: true,
        },
        sessionId,
      );
      console.error("探针未产出结果。页面状态：\n" + (r?.result?.value || "(空)"));
      process.exitCode = 3;
      return;
    }

    console.log(text);
    const m = /pass=(\d+)\s+fail=(\d+)/.exec(text);
    if (!m || Number(m[2]) > 0) process.exitCode = 1;
  } finally {
    try {
      ws && ws.close();
    } catch {}
    try {
      child.kill();
    } catch {}
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    try {
      unlinkSync(PROBE);
    } catch {}
  }
}

main().catch((e) => {
  console.error("运行失败: " + (e?.stack || e));
  process.exit(2);
});
