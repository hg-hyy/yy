#!/usr/bin/env node
// ====
// 「点击端口就生成导线」交互回归探针（真实浏览器 + 真实 CDP 输入事件）
//
//   背景（Round 11 用户报障）：单击画布上的端口磁点就会生成一条导线。
//     根因：X6 默认 magnetThreshold:0 —— mousedown 落在端口磁点上就立刻
//     startConnectting()；再叠加 connecting.allowBlank:true（裸 true），
//     松手时目标还是空白于是那条边被保留 → 画布上留下导线。
//     修法：graph.options.magnetThreshold = 4（必须拖动 >4px 才认一次连线），
//     connecting.allowBlank 收成"只有中断点允许悬空收线"。
//
//   本探针用**真实 CDP 输入事件**（不是页面内 dispatchEvent 合成事件）驱动，
//   逐手势验证：
//     ① 单击端口（按下+松开，零位移）→ 不得新增导线
//     ② 端口上 ≤3px 抖动     → 不得新增导线（防手抖）
//     ③ 从端口拖到另一端口    → 必须生成 1 条导线（功能不能被改坏）
//     ④ 从普通端口拖到空白    → 不得留下悬空导线（allowBlank 收窄）
//     ⑤ 从中断点拖到空白      → 必须留下 1 条悬空导线（产品特性，中断点跨页）
//
//   用法：node probe-port-click.mjs [--browser "C:/.../chrome.exe"]
// ====

import { spawn } from "node:child_process";
import { existsSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ELECTRICAL_DIR = resolve(__dirname, "../../TestStudio/wwwroot/Electrical");
const INDEX_HTML = resolve(ELECTRICAL_DIR, "index.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome", "/usr/bin/chromium",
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

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const info = (t) => out.push("      " + t);

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const W = 1600, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "portclick-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", `--window-size=${W},${H}`,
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
    const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    await cdp.send("Emulation.setDeviceMetricsOverride", { width: W, height: H, deviceScaleFactor: 1, mobile: false }, sessionId);

    const ev = async (expr) => (await cdp.send("Runtime.evaluate",
      { expression: expr, returnByValue: true, awaitPromise: true }, sessionId))?.result?.value;

    const deadline = Date.now() + 60000;
    while (Date.now() < deadline) {
      await sleep(300);
      if (await ev("!!(window.graph && window.createComponentAt)")) break;
    }

    // ── 造两个可连线的电气元件 + 一个中断点（产品自己的创建入口）──
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(200);
    const made = await ev(`
      (function () {
        // 放在当前视口中心附近，避免端口落在画布外（拖过去点不到）
        var c = document.getElementById("container");
        var r = c.getBoundingClientRect();
        var sc = graph.clientToLocal({ x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) });
        var a = window.createComponentAt("Breaker_1P", Math.round(sc.x) - 260, Math.round(sc.y) - 40);
        var b = window.createComponentAt("Breaker_1P", Math.round(sc.x) + 210, Math.round(sc.y) - 40);
        var ip = window.createComponentAt("InterruptionPoint", Math.round(sc.x) - 40, Math.round(sc.y) + 150);
        if (!a || !b || !ip) return null;
        function ppt(node, pid) {
          var p = node.getPort(pid); var pos = node.position();
          var c2 = graph.localToClient({ x: pos.x + p.args.x, y: pos.y + p.args.y });
          return { x: Math.round(c2.x), y: Math.round(c2.y) };
        }
        return {
          a: a.id, b: b.id, ip: ip.id,
          pa: ppt(a, "1"), pb: ppt(b, "1"), pip: ppt(ip, "out"),
          blank: { x: Math.round(ppt(b, "1").x + 150), y: Math.round(ppt(b, "1").y - 150) }
        };
      })()`);
    if (!made) { console.error("造元件失败（探针中止）"); process.exit(2); }
    info(`元件就位：QF-A@${JSON.stringify(made.pa)}  QF-B@${JSON.stringify(made.pb)}  IP@${JSON.stringify(made.pip)}`);
    // 端口必须真的在视口内，否则后面的真实手势点不到
    for (const [k, p] of Object.entries({ pa: made.pa, pb: made.pb, pip: made.pip, blank: made.blank })) {
      if (p.x < 5 || p.x > W - 5 || p.y < 5 || p.y > H - 5) {
        console.error(`端口 ${k} 落在视口外（${JSON.stringify(p)}），探针中止`);
        process.exit(2);
      }
    }
    // ★ X6 的视图是**异步渲染**的（graph.options.async=true）：addNode 之后要等一帧
    //   端口圆（magnet="true"）才会进 DOM。没等就发手势，会全部点在空气上 ——
    //   曾因这个把"拖拽连不上"误判成产品缺陷。
    let magnets = 0;
    for (let i = 0; i < 40; i++) {
      await sleep(150);
      magnets = await ev(`(function () {
        var n = 0;
        graph.getNodes().forEach(function (c) {
          var v = graph.findViewByCell(c);
          if (v && v.container) n += v.container.querySelectorAll('[magnet="true"]').length;
        });
        return n;
      })()`);
      if (magnets >= 5) break;
    }
    info(`端口磁点已渲染：${magnets} 个（异步渲染已落定）`);
    if (magnets < 5) { console.error("端口磁点始终未渲染，探针中止"); process.exit(2); }

    const edges = () => ev("graph.getEdges().length");
    const movedCount = () => ev("(window.__probeMagnetMoves || 0)");
    const isMagnetAt = (p) => ev(`(function () {
      var el = document.elementFromPoint(${p.x}, ${p.y});
      return !!(el && el.getAttribute && el.getAttribute("magnet") === "true");
    })()`);

    // 真实 CDP 手势
    //   ★ CDP 的 Input.dispatchMouseEvent 有两个容易漏的字段：
    //     · button  = "哪一个按键发生了变化"（按下/松开时用）
    //     · buttons = "当前按下的按键位掩码"（移动时必须带，否则浏览器认为没按键，
    //                 X6 的拖拽分支根本不触发）
    async function clickAt(x, y) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 }, sessionId);
      await sleep(30);
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 }, sessionId);
      await sleep(60);
    }
    async function jitterAt(x, y, dx) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 }, sessionId);
      for (let i = 1; i <= 3; i++) {
        await cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x: x + i, y: y + i, button: "left", buttons: 1 }, sessionId);
        await sleep(20);
      }
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: x + dx, y: y + dx, button: "left", buttons: 0, clickCount: 1 }, sessionId);
      await sleep(80);
    }
    async function dragTo(x1, y1, x2, y2, steps) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x: x1, y: y1, button: "left", buttons: 1, clickCount: 1 }, sessionId);
      for (let i = 1; i <= steps; i++) {
        await cdp.send("Input.dispatchMouseEvent", {
          type: "mouseMoved",
          x: Math.round(x1 + (x2 - x1) * i / steps), y: Math.round(y1 + (y2 - y1) * i / steps),
          button: "left", buttons: 1,
        }, sessionId);
        await sleep(25);
      }
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x: x2, y: y2, button: "left", buttons: 0, clickCount: 1 }, sessionId);
      await sleep(200);
    }

    // ① 单击端口（零位移）
    {
      const before = await edges();
      await clickAt(made.pa.x, made.pa.y);
      const after = await edges();
      info(`① 单击端口：${before} → ${after} 条导线`);
      ok("★ ① 单击端口（按下即松开、零位移）不得生成导线", after === before, `${before} → ${after}`);
      const stillMagnet = await isMagnetAt(made.pa);
      ok("★ ① 单击选中元件后，端口磁点仍可命中（Transform 手柄不得遮挡）",
        stillMagnet === true, String(stillMagnet));
    }

    // ② 端口上 3px 抖动
    {
      const before = await edges();
      await jitterAt(made.pb.x, made.pb.y, 3);
      const after = await edges();
      info(`② 端口上 ≤3px 抖动：${before} → ${after} 条导线`);
      ok("★ ② 端口上 ≤3px 抖动不得生成导线（防手抖）", after === before, `${before} → ${after}`);
      const stillMagnet = await isMagnetAt(made.pb);
      ok("★ ② 点击选中目标元件后，目标端口仍可命中",
        stillMagnet === true, String(stillMagnet));
    }

    // ③ 真拖拽：端口 → 另一端口（功能不能被改坏）
    {
      const before = await edges();
      await dragTo(made.pa.x, made.pa.y, made.pb.x, made.pb.y, 14);
      const after = await edges();
      const linked = await ev(`
        (function () {
          var es = graph.getEdges();
          return es.some(function (e) {
            var s = e.getSource() || {}, t = e.getTarget() || {};
            return (s.cell === "${made.a}" && t.cell === "${made.b}") || (s.cell === "${made.b}" && t.cell === "${made.a}");
          });
        })()`);
      info(`③ 端口→端口拖拽：${before} → ${after} 条导线`);
      ok("★ ③ 从端口拖拽到另一端口仍生成 1 条导线（连线功能未被改坏）",
        after === before + 1 && linked === true, `${before} → ${after}`);
    }

    // ④ 从普通端口拖到空白处：不得留下悬空导线
    {
      const before = await edges();
      await dragTo(made.pb.x, made.pb.y, made.blank.x, made.blank.y, 14);
      const after = await edges();
      info(`④ 普通端口→空白：${before} → ${after} 条导线`);
      ok("★ ④ 从普通端口拖到空白处不得留下悬空导线（allowBlank 已收窄）",
        after === before, `${before} → ${after}`);
    }

    // ⑤ 从中断点拖到空白处：**不允许悬空导线**（2026-10-18 用户铁律）
    {
      const before = await edges();
      await dragTo(made.pip.x, made.pip.y, made.blank.x, made.blank.y, 14);
      const after = await edges();
      const dangling = await ev(`
        (function () {
          var es = graph.getEdges();
          return es.filter(function (e) {
            var s = e.getSource() || {}, t = e.getTarget() || {};
            return !s.cell || !t.cell;
          }).length;
        })()`);
      info(`⑤ 中断点→空白：${before} → ${after} 条导线（悬空 ${dangling} 条）`);
      ok("★ ⑤ 从中断点拖到空白**不得**留下悬空导线（任何导线都不许悬空）",
        after === before && dangling === 0, `${before} → ${after}，悬空=${dangling}`);
    }

    // ⑥ 端口阈值真源
    {
      const mt = await ev("graph.options.magnetThreshold");
      const ab = await ev("typeof graph.options.connecting.allowBlank");
      info(`⑥ graph.options.magnetThreshold = ${JSON.stringify(mt)}，connecting.allowBlank 类型 = ${ab}`);
      ok("★ ⑥ magnetThreshold 已设为 >0 的拖动阈值（不是默认 0）",
        Number(mt) > 0, String(mt));
      ok("★ ⑥ connecting.allowBlank 是函数（按源符号类型判定，不再是无条件 true）",
        ab === "function", ab);
    }
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    for (let k = 0; k < 10; k++) {
      try { rmSync(profile, { recursive: true, force: true }); break; }
      catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } }
    }
  }

  console.log(out.join("\n"));
  console.log("");
  console.log(fail === 0 ? `全部通过 ✔  (pass=${pass}, fail=${fail})` : `${fail} 项失败 ✘  (pass=${pass})`);
  process.exit(fail === 0 ? 0 : 1);
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
