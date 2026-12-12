#!/usr/bin/env node
// ====
// AI 生成入口（applyAiGeneratedDiagram）端到端渲染验证
//
//   把一份 {nodes,edges} 语义 JSON 注入探针页，用 CDP 驱动本机 Chrome 打开，
//   真实跑一遍 Dagre 排版 + X6 渲染，再取回断言结果。
//
//   用法：
//     node verify-aigen-dom.mjs [json文件]
//     node verify-aigen-dom.mjs --browser "C:/.../chrome.exe" samples/xxx.json
//   默认 json = samples/分析小屋系统电缆连接图.json
// ====

import { spawn } from "node:child_process";
import { copyFileSync, existsSync, readFileSync, unlinkSync, writeFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
// 探针必须落在画布根目录才能按相对路径加载 js/*.js；跑完即删，不污染 wwwroot。
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const TEMPLATE = resolve(__dirname, "aigen-probe.html");
const PROBE = resolve(ELECTRICAL_DIR, "__aigen_probe.tmp.html");
const DEFAULT_JSON = resolve(__dirname, "samples/分析小屋系统电缆连接图.json");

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

function jsonArg() {
  const pos = process.argv.slice(2).filter((a) => !a.startsWith("--"));
  const idx = process.argv.indexOf("--browser");
  const filtered = pos.filter((a, i) => !(idx >= 0 && i === idx)); // 防御：误传的浏览器路径不会进这里
  return filtered[0] || DEFAULT_JSON;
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
  const jsonPath = jsonArg();
  if (!existsSync(TEMPLATE)) {
    console.error("探针模板不存在: " + TEMPLATE);
    process.exit(2);
  }
  if (!existsSync(jsonPath)) {
    console.error("JSON 不存在: " + jsonPath);
    process.exit(2);
  }
  if (!existsSync(ELECTRICAL_DIR)) {
    console.error("画布目录不存在: " + ELECTRICAL_DIR);
    process.exit(2);
  }

  const jsonText = readFileSync(jsonPath, "utf8");
  JSON.parse(jsonText); // 提前抓 JSON 语法错误
  const html = readFileSync(TEMPLATE, "utf8").replace('"__AI_GEN_JSON_PAYLOAD__"', JSON.stringify(jsonText));
  writeFileSync(PROBE, html, "utf8");

  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "aigen-probe-profile-" + Date.now());

  const child = spawn(
    browser,
    [
      "--headless=new",
      "--disable-gpu",
      "--no-first-run",
      "--no-default-browser-check",
      "--disable-extensions",
      "--window-size=1600,1000",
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

    console.log("校验文件: " + jsonPath);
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
