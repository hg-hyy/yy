#!/usr/bin/env node
====
// 导出样例 Markdown（供外部导图工具「打开 .md」人工验证）
//
//   在真实 Chrome 里跑一遍 MindFlow 前端，构造一份覆盖全部围栏块的文档
//   （主题层级 + note/code/tag/icon + 概要 + 关联线），导出 Markdown 落盘。
//
//   用法：node dump-md-sample.mjs [--out <file>] [--browser <exe>]
//   默认输出：tools/samples/mindflow-export-sample.md
====

import { spawn } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const MINDFLOW_DIR = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow");
const INDEX_HTML = resolve(MINDFLOW_DIR, "index.html");
const PROBE = resolve(MINDFLOW_DIR, "__mindflow_dump.tmp.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
].filter(Boolean);

function argVal(flag) {
  const i = process.argv.indexOf(flag);
  return i >= 0 ? process.argv[i + 1] : null;
}

function findBrowser() {
  const cli = argVal("--browser");
  if (cli) return cli;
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
    } catch { /* 还没起来 */ }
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
        const { resolve: r, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        msg.error ? reject(new Error(JSON.stringify(msg.error))) : r(msg.result);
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

// ────────────── 注入脚本（构造文档 → 导出 Markdown） ──────────────
// 注意：整段是模板字符串，内部不得出现裸反引号。
const DUMP_JS = `
window.__DUMP_READY__ = false;
window.__PAGE_UID__ = Math.random().toString(36).slice(2);
const F3 = String.fromCharCode(96, 96, 96);

async function settle(ms) { await new Promise(r => setTimeout(r, ms || 260)); }

window.__DUMP_MD__ = async function () {
  const md = [
    "# 登录功能测试",
    "- 正常用例",
    "  - 输入正确的用户名密码",
    "  - 提示登录成功并跳转首页",
    "- 异常用例",
    "  - 密码错误给出明确提示",
    "  - 连续 5 次失败锁定账号",
    "- 边界用例",
    "  - 空用户名与空密码校验",
  ].join("\\n");
  window.aiBuildMindMap(md, "登录功能测试");
  await settle(360);
  const nodes = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind");
  const pick = (t) => nodes.find(n => (n.getData() || {}).text === t);

  const both = pick("输入正确的用户名密码");
  if (both) both.setData({
    note: "登录成功后应校验跳转地址与用户态，避免开放重定向。",
    code: "expect(page.login()).toBe(true);\\nawait page.waitForURL('/home');"
  });
  const withNote = pick("密码错误给出明确提示");
  if (withNote) withNote.setData({
    note: "密码错误时应提示「用户名或密码错误」，且不区分是用户名还是密码错，避免账号枚举。",
    tags: ["安全", "异常"]
  });
  const withIcon = pick("空用户名与空密码校验");
  if (withIcon) withIcon.setData({ icons: ["⚠️", "📌"] });
  if (window.MF_REBUILD_ALL_NODES) window.MF_REBUILD_ALL_NODES();
  if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
  await settle(320);

  // 概要：包住「登录功能测试」的**全部**子主题 → 应挂在根主题行后且不写「目标:」
  const fresh = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind");
  const root = window.MF_ROOT_NODE();
  const branches = window.MF_CHILDREN_OF(root.id);
  if (branches.length) window.MF_ADD_SUMMARY_FOR(branches.map(b => b.id), "三条用例");
  // 概要：只包住部分（正常用例一个）→ 应补写「目标:」路径
  if (branches.length) window.MF_ADD_SUMMARY_FOR([branches[0].id], "只覆盖正常用例");
  // 关联线：起点 = 「正常用例」分支，终点 = 末级叶子主题（对齐用户 ss.md 的写法）
  const from = pick("正常用例");
  const to = pick("空用户名与空密码校验");
  if (from && to) window.MF_ADD_LINK_FOR(from.id, to.id, "关联");
  await settle(360);

  return window.MF_EXPORT_TEXT("markdown");
};

window.__DUMP_READY__ = true;
`;

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-dump-profile-" + Date.now());
  const outFile = argVal("--out") || resolve(__dirname, "samples/mindflow-export-sample.md");
  const outDir = dirname(outFile);
  if (!existsSync(outDir)) mkdirSync(outDir, { recursive: true });

  if (!existsSync(INDEX_HTML)) {
    console.error("index.html 不存在: " + INDEX_HTML);
    process.exit(2);
  }

  const html = readFileSync(INDEX_HTML, "utf8");
  const probeHtml = html.replace("</body>", "<script>\n" + DUMP_JS + "\n</script>\n</body>");
  writeFileSync(PROBE, probeHtml, "utf8");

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
    await cdp.send("Page.enable", {}, sessionId);

    // 等注入脚本就绪
    const deadline = Date.now() + 30000;
    let ready = false;
    while (Date.now() < deadline && !ready) {
      await sleep(250);
      const r = await cdp.send("Runtime.evaluate",
        { expression: "!!window.__DUMP_READY__", returnByValue: true }, sessionId);
      ready = !!r?.result?.value;
    }
    if (!ready) throw new Error("页面加载超时");

    const ev = await cdp.send("Runtime.evaluate",
      { expression: "window.__DUMP_MD__()", awaitPromise: true, returnByValue: true }, sessionId);
    const md = ev?.result?.value;
    if (typeof md !== "string" || !md.trim()) throw new Error("导出结果为空");

    writeFileSync(outFile, md, "utf8");
    console.log("[dump] 已写出 " + outFile + "（" + md.split("\n").length + " 行）");
    console.log("──────── 导出的 Markdown ────────");
    console.log(md);
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    try { unlinkSync(PROBE); } catch { /* ignore */ }
  }
}

main().catch((e) => {
  console.error("运行失败: " + (e?.stack || e));
  process.exit(2);
});
