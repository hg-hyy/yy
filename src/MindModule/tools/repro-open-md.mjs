#!/usr/bin/env node
====
// 复现/诊断：「打开 .md」之后图上的概要与关联线到底是什么
//
//   用法：node repro-open-md.mjs [<file.md>] [--browser <exe>]
//   默认读取 tools/samples/mindflow-export-sample.md
//
//   输出（每个概要 / 关联线一行）：
//     概要 text=... wrapIds=[a+b+c]
//     关联 line from → to : label
====

import { spawn } from "node:child_process";
import { existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const MINDFLOW_DIR = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow");
const INDEX_HTML = resolve(MINDFLOW_DIR, "index.html");
const PROBE = resolve(MINDFLOW_DIR, "__repro_open.tmp.html");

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
  if (!hit) { console.error("找不到 Chrome/Edge。"); process.exit(2); }
  return hit;
}
function freePort() {
  return new Promise((res, rej) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", rej);
    srv.listen(0, "127.0.0.1", () => { const p = srv.address().port; srv.close(() => res(p)); });
  });
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitHttp(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try { const r = await fetch(url); if (r.ok) return await r.json(); } catch { /* not yet */ }
    await sleep(120);
  }
  throw new Error("等待 DevTools 端点超时: " + url);
}
class Cdp {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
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

// 注入：把 markdown 文本塞进全局，供 CDP 调用
const INJECT_JS = `
window.__READY__ = false;
window.__MD__ = "";
window.__PARSED__ = null;

async function settle(ms) { await new Promise(r => setTimeout(r, ms || 300)); }

window.__OPEN__ = async function () {
  const md = window.__MD__;
  window.__PARSED__ = window.MF_PARSE_MARKDOWN ? window.MF_PARSE_MARKDOWN(md) : null;
  // 与宿主「打开 .md」完全一致的入口
  window.dispatchHostMessage({ type: "aiMindMapMarkdown", markdown: md, title: "repro" });
  await settle(700);
  const g = window.graph;
  const txtOf = (c) => ((c && c.getData ? c.getData() : {}) || {}).text || "?";
  const out = { summaries: [], links: [], nodes: [], parsedSummaries: [], parsedLinks: [] };
  g.getNodes().filter(n => (n.getData() || {}).kind === "mind-summary").forEach(s => {
    const d = s.getData() || {};
    out.summaries.push({
      text: d.text || "",
      wrap: (d.wrapIds || []).map(id => txtOf(g.getCellById(id))).join("+"),
      wrapCount: (d.wrapIds || []).length
    });
  });
  g.getEdges().filter(e => (e.getData() || {}).kind === "mind-link").forEach(e => {
    const l = e.getLabelAt(0);
    out.links.push({
      from: txtOf(g.getCellById(e.getSourceCellId())),
      to: txtOf(g.getCellById(e.getTargetCellId())),
      label: l ? (((l.attrs || {}).text || {}).text || "") : ""
    });
  });
  g.getNodes().filter(n => (n.getData() || {}).kind === "mind").forEach(n => {
    const d = n.getData() || {};
    out.nodes.push({
      text: d.text || "",
      note: d.note || "",
      code: d.code ? 1 : 0,
      tags: (d.tags || []).join("/"),
      icons: (d.icons || []).join("")
    });
  });
  const P = window.__PARSED__ || { entries: [], links: [] };
  out.parsedSummaries = P.entries.reduce((a, e) => a + (e.summaries || []).length, 0);
  out.parsedLinks = (P.links || []).length;
  out.parsedEntries = P.entries.length;
  return JSON.stringify(out);
};
window.__READY__ = true;
`;

async function main() {
  const mdFile = process.argv.slice(2).find(a => !a.startsWith("--") && !a.endsWith(".exe"))
    || resolve(__dirname, "samples/mindflow-export-sample.md");
  if (!existsSync(mdFile)) { console.error("找不到文件: " + mdFile); process.exit(2); }
  const md = readFileSync(mdFile, "utf8");
  console.log("═══ 被测文件: " + mdFile + " ═══");

  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-repro-profile-" + Date.now());

  const html = readFileSync(INDEX_HTML, "utf8");
  writeFileSync(PROBE, html.replace("</body>", "<script>\n" + INJECT_JS + "\n</script>\n</body>"), "utf8");

  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--window-size=1600,1000",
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

    const deadline = Date.now() + 30000;
    let ready = false;
    while (Date.now() < deadline && !ready) {
      await sleep(250);
      const r = await cdp.send("Runtime.evaluate", { expression: "!!window.__READY__", returnByValue: true }, sessionId);
      ready = !!r?.result?.value;
    }
    if (!ready) throw new Error("页面加载超时");

    await cdp.send("Runtime.evaluate",
      { expression: "window.__MD__ = " + JSON.stringify(md) + "; 1", returnByValue: true }, sessionId);
    const ev = await cdp.send("Runtime.evaluate",
      { expression: "window.__OPEN__()", awaitPromise: true, returnByValue: true }, sessionId);
    const res = JSON.parse(ev?.result?.value || "{}");

    console.log("\n── 解析层（MF_PARSE_MARKDOWN）──");
    console.log("  主题 " + res.parsedEntries + " 个 / 概要 " + res.parsedSummaries + " 个 / 关联线 " + res.parsedLinks + " 条");
    console.log("\n── 落图后 · 概要 ──");
    if (!res.summaries.length) console.log("  (无)");
    res.summaries.forEach((s, i) =>
      console.log("  [" + (i + 1) + "] text=" + JSON.stringify(s.text) +
        "  包裹 " + s.wrapCount + " 个: " + s.wrap));
    console.log("\n── 落图后 · 关联线 ──");
    if (!res.links.length) console.log("  (无)");
    res.links.forEach((l, i) => console.log("  [" + (i + 1) + "] " + l.from + " → " + l.to + (l.label ? " : " + l.label : "")));
    console.log("\n── 落图后 · 主题 ──");
    res.nodes.forEach(n => console.log("  · " + n.text +
      (n.note ? "  [note]" : "") + (n.code ? "  [code]" : "") +
      (n.tags ? "  [tag:" + n.tags + "]" : "") + (n.icons ? "  [icon:" + n.icons + "]" : "")));
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    try { unlinkSync(PROBE); } catch { /* ignore */ }
  }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
