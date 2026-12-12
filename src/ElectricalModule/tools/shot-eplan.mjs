#!/usr/bin/env node
// ====
// EPLAN 级「穿越相交自动捕获」可视化证据截图（真实浏览器）
//
//   一图同框证明四件事：
//     ① 电缆定义线横穿 3 根导线 → 交点自动打线色标 BK / BN / GNYE，
//        并按实测芯数自动把规格改成 3x1.5mm²（无需任何手动操作）
//     ② 电位定义点按电位名自动配色（L1 红 / PE 黄绿 / N 蓝）且圆心锁网格
//     ③ 设备连接点默认 -U1:1（双击可改）
//     ④ 端子排穿越线一划 → 交点处成排生成 XT:1 / XT:2 / XT:3
//   并且见证一条容易被忽略的性质：★ 蓝线压住的导线保持笔直
//     （注释图元已从 manhattan 避障的障碍图中排除；否则导线会被整条推开 220px）
//
//   用法：
//     node shot-eplan.mjs
//     node shot-eplan.mjs --browser "C:/.../chrome.exe"
//     SHOT_W=1600 SHOT_H=1000 node shot-eplan.mjs
// ====

import { spawn } from "node:child_process";
import { copyFileSync, existsSync, unlinkSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const PROBE_SRC = resolve(__dirname, "zzeplan-shot.html");
const PROBE = resolve(ELECTRICAL_DIR, "__eplan_shot.tmp.html");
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
  const W = Number(process.env.SHOT_W || 1500);
  const H = Number(process.env.SHOT_H || 900);
  const profile = resolve(process.env.TEMP || "/tmp", "eplan-shot-" + Date.now());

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

    const deadline = Date.now() + 45000;
    let ready = false;
    while (Date.now() < deadline) {
      await sleep(300);
      if (await ev("!!window.__SHOT_READY__")) { ready = true; break; }
    }
    if (!ready) {
      console.error("截图页未就绪，页面状态：\n" + (await ev("document.title + '\\n' + document.body.innerText.slice(0,600)")));
      process.exitCode = 3;
      return;
    }
    await sleep(600);

    // 出图前把"真的打上标了"用数据再确认一次（截图可能因缩放看不清小字）
    const facts = await ev(`(function(){
      try {
        var out = [];
        out.push("excludeNodes=" + window.EPLAN_MANHATTAN_EXCLUDE_NODES.length +
                 " types=" + window.EPLAN_MANHATTAN_EXCLUDE_NODES.map(function(n){
                   return (n.data&&n.data.symbolType)||n.id; }).join(","));
        graph.getEdges().forEach(function(e){
          var r = e.getRouter() || {};
          var a = r.args || {};
          var v = graph.findViewByCell(e);
          var p = v && v.container ? v.container.querySelector("path") : null;
          var d = p ? (p.getAttribute("d")||"") : "";
          var src = e.getSourcePoint(), tgt = e.getTargetPoint();
          out.push("edge x=" + Math.round((src.x+tgt.x)/2) +
                   " router=" + r.name +
                   " shared=" + (a.excludeNodes === window.EPLAN_MANHATTAN_EXCLUDE_NODES) +
                   " segs=" + ((d.match(/[MLC]/g)||[]).length) +
                   " d=" + d.slice(0, 70));
        });
        graph.getNodes().forEach(function(n){
          var st = n.data && n.data.symbolType;
          if (st === "Cable_Definition_Line") {
            var marks = [];
            for (var i=1;i<=12;i++){
              var t = n.getAttrByPath("colorMark"+i+"/text");
              if (t) marks.push(t + "@" + n.getAttrByPath("colorMark"+i+"/x"));
            }
            out.push("CABLE pos=" + JSON.stringify(n.getPosition()) +
              " geom=" + JSON.stringify(window.cableDefinitionWorldLine(n)));
            out.push("CABLE - " + n.getAttrByPath("tagBmk/text") + " | " +
              n.getAttrByPath("tagSpec/text") + " | " + n.getAttrByPath("tagVoltage/text") +
              " | " + n.getAttrByPath("tagDesc/text") + " | 线色=" + marks.join("/"));
            out.push("CABLE collectWireCrossings=" + JSON.stringify(
              (function(g){ var l = window.cableDefinitionWorldLine(n);
                return window.collectWireCrossings(l.x1, l.y, l.x2, l.y)
                  .map(function(h){ return [h.x, h.y]; }); })(n)));
          }
        });
        return out.join("\\n");
      } catch(e){ return "FACT ERR " + e.message; }
    })()`);
    console.log("数据核对：\n" + facts);

    const r = await cdp.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false }, sessionId);
    const p = resolve(OUT_DIR, "eplan-intersection-capture.png");
    writeFileSync(p, Buffer.from(r.data, "base64"));
    console.log("shot -> " + p);
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
    try { unlinkSync(PROBE); } catch { /* ignore */ }
  }
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
