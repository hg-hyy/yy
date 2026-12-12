#!/usr/bin/env node
// ====
// 「自动吸附随缩放/距离时好时坏」真实流探针
//
//   用户报障：自动吸附有时行有时不行，移动一下元件又行；缩放、距离会影响吸附。
//
//   bundle 实证（snapArrowhead）：
//     const radius = connecting.snap.radius || 50;
//     findViewsInArea({x:x-radius, ...})                 ← x,y 是**局部坐标**
//     view.getBBoxOfElement(el) → distance() in 局部单位
//     if (u < radius && u < best && validateConnection(...)) → 吸附 + magnetAdsorbed 高亮
//   ⇒ snap.radius 是**局部单位**，屏幕容差 = radius × 缩放。
//     我们原本写死 20：缩放到 0.4 时只剩 8 屏幕像素（几乎吸不上），
//     缩放到 3 时变成 60 像素（到处乱吸）。这就是"缩放影响吸附"的机制。
//
//   本探针在多个缩放级别下，把指针放在**离目标端口固定屏幕像素**的位置松手，
//   断言"能不能吸上"在不同缩放下必须一致。
//
//   用法：node probe-snap-zoom.mjs [--browser "...chrome.exe"]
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
  const i = process.argv.indexOf("--browser");
  if (i >= 0 && process.argv[i + 1]) return process.argv[i + 1];
  const hit = CANDIDATES.find((p) => existsSync(p));
  if (!hit) { console.error("找不到 Chrome/Edge"); process.exit(2); }
  return hit;
}
const freePort = () => new Promise((res, rej) => {
  const s = net.createServer(); s.unref();
  s.on("error", rej);
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
});
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function waitHttp(url, timeoutMs) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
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
const ok = (n, c, extra) => { if (c) { pass++; out.push("PASS  " + n + (extra ? "   [" + extra + "]" : "")); } else { fail++; out.push("FAIL  " + n + (extra ? "   [" + extra + "]" : "")); } };
const info = (t) => out.push("      " + t);

async function main() {
  const port = await freePort();
  const W = 1600, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "snapzoom-" + Date.now());
  const child = spawn(findBrowser(), [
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

    const end = Date.now() + 60000;
    while (Date.now() < end) {
      await sleep(300);
      if (await ev("!!(window.graph && window.createComponentAt)")) break;
    }

    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(300);
    const scene = await ev(`
      (function () {
        var c = document.getElementById("container").getBoundingClientRect();
        var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
        var a = window.createComponentAt("Breaker_1P", Math.round(m.x) - 80, Math.round(m.y) - 30);
        var b = window.createComponentAt("Breaker_1P", Math.round(m.x) + 120, Math.round(m.y) - 30);
        if (!a || !b) return null;
        graph.centerContent();
        return { a: a.id, b: b.id };
      })()`);
    if (!scene) { console.error("造元件失败"); process.exit(2); }
    await sleep(800);

    // 端口屏幕坐标（每次缩放后重算）
    const portPx = () => ev(`
      (function () {
        function pc(id, pid) {
          var v = graph.findViewByCell(graph.getCellById(id));
          var g = v && v.container.querySelector('[port="' + pid + '"]');
          if (!g) return null;
          var r = g.getBoundingClientRect();
          return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
        }
        var b = graph.getCellById("${scene.b}");
        var a = graph.getCellById("${scene.a}");
        return { pa: pc(a.id, a.getPorts()[0].id), pb: pc(b.id, b.getPorts()[0].id),
                 zoom: Math.round(graph.zoom() * 1000) / 1000,
                 snap: JSON.stringify(graph.options.connecting.snap) };
      })()`);

    async function press(x, y) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 }, sessionId);
    }
    async function moveTo(x1, y1, x2, y2, steps) {
      for (let i = 1; i <= steps; i++) {
        await cdp.send("Input.dispatchMouseEvent", {
          type: "mouseMoved",
          x: Math.round(x1 + (x2 - x1) * i / steps), y: Math.round(y1 + (y2 - y1) * i / steps),
          button: "left", buttons: 1,
        }, sessionId);
        await sleep(18);
      }
    }
    async function release(x, y) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 }, sessionId);
      await sleep(220);
    }

    // 在 5 个缩放级别各测一次：指针落在"目标端口 + 固定屏幕偏移"处松手
    const OFFSET_PX = 11;   // 屏幕像素偏移：应该仍然吸附成功
    const zooms = [0.5, 0.8, 1, 2, 3];
    const rows = [];
    for (const z of zooms) {
      await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
      await sleep(200);
      const ids = await ev(`
        (function () {
          var c = document.getElementById("container").getBoundingClientRect();
          var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
          var a = window.createComponentAt("Breaker_1P", Math.round(m.x) - 240, Math.round(m.y) - 70);
          var b = window.createComponentAt("Breaker_1P", Math.round(m.x) + 240, Math.round(m.y) - 70);
          return a && b ? { a: a.id, b: b.id } : null;
        })()`);
      if (!ids) continue;
      await sleep(500);
      await ev(`graph.zoomTo(${z}); graph.centerContent(); 1`);
      await sleep(500);
      const p = await ev(`
        (function () {
          function pc(id, pid) {
            var v = graph.findViewByCell(graph.getCellById(id));
            var g = v && v.container.querySelector('[port="' + pid + '"]');
            if (!g) return null;
            var r = g.getBoundingClientRect();
            return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
          }
          var a = graph.getCellById("${ids.a}"), b = graph.getCellById("${ids.b}");
          return { pa: pc(a.id, a.getPorts()[0].id), pb: pc(b.id, b.getPorts()[0].id), zoom: graph.zoom(), snap: JSON.stringify(graph.options.connecting.snap) };
        })()`);
      if (!p || !p.pa || !p.pb) continue;
      await press(p.pa.x, p.pa.y);
      // 拖到"目标端口 + 11px 屏幕偏移"
      await moveTo(p.pa.x, p.pa.y, p.pb.x + OFFSET_PX, p.pb.y + OFFSET_PX, 18);
      await release(p.pb.x + OFFSET_PX, p.pb.y + OFFSET_PX);
      const res = await ev(`
        (function () {
          var es = graph.getEdges();
          var e = es[0];
          if (!e) return { edges: 0 };
          var t = e.getTarget() || {};
          return { edges: es.length, snapped: t.cell === "${ids.b}", tgtCell: t.cell || null, tgtPort: t.port || null };
        })()`);
      rows.push({ zoom: Math.round(p.zoom * 1000) / 1000, snap: p.snap, ...res });
      info(`zoom=${Math.round(p.zoom * 100) / 100}  snap=${p.snap}  → 吸附=${res.snapped ? "是" : "否"}（tgt=${res.tgtCell ? "元件" : "坐标"}）`);
    }

    const okCount = rows.filter((r) => r.snapped).length;
    ok("★ 11px 屏幕偏移下，各缩放级别的吸附结果必须一致（全部吸上）",
      rows.length >= 4 && okCount === rows.length, `${okCount}/${rows.length}`);
    // snap.radius 的屏幕容差应恒定（= radius × zoom）
    const screens = rows.map((r) => {
      try { return Math.round(JSON.parse(r.snap).radius * r.zoom); } catch { return null; }
    });
    info(`各缩放屏幕容差（radius×zoom）：${JSON.stringify(screens)}`);
    const uniform = screens.every((s) => s !== null && Math.abs(s - screens[0]) <= 2);
    ok("★ snap.radius 必须是「屏幕恒定容差」（radius×zoom 不随缩放变化）", uniform, JSON.stringify(screens));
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
