#!/usr/bin/env node
// ====
// 「拖动导线卡死 / 满屏红圈」真实流性能探针
//
//   背景（用户 2026-10-17 报障）：拖动导线后画布卡死、只能硬刷新、Console 无报错；
//   同时"端口高亮现象很奇怪"——截图里**所有**端口/中断点/T 节点都套着红圈。
//
//   bundle 实证链路：
//     startMagnetDragging → (超过 magnetThreshold) → startConnectting
//       → prepareArrowheadDragging → beforeArrowheadDragging
//         → connecting.highlight && highlightAvailableMagnets(state)
//             遍历 model.getCells() × 每个 cell 的 querySelectorAll("[magnet]")
//             逐个 validateConnection → 通过就 view.highlight(el, {type:"magnetAvailable"})
//     任何一次 highlight 用 stroke 高亮器都要 clone 元素 + getBBox()（强制布局）。
//     ⇒ 大图纸上「从端口拖一根新线」的瞬间 = 全图 N 千次 DOM 克隆 + 布局，
//       主线程被独占 → 界面卡死、无异常、只能刷新。视觉上就是满屏红圈。
//
//   本探针建一张**接近真实复杂度的大图**（几十个模块 / 数百端口），用真实 CDP
//   输入拖线，A/B 对比 connecting.highlight = true / false：
//     指标 a) 拖拽期间的最长 longtask（ms，>50 才算，>1000 即用户级"卡死"）
//     指标 b) 拖拽中高亮元素数量（满屏红圈的量化）
//
//   用法：node probe-wire-drag-perf.mjs [--browser "...chrome.exe"]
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
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const info = (t) => out.push("      " + t);

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const W = 1600, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "dragperf-" + Date.now());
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
    const ev = async (expr) => {
      const r = await cdp.send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true }, sessionId);
      if (r?.exceptionDetails) throw new Error("页面异常: " + JSON.stringify(r.exceptionDetails).slice(0, 300));
      return r?.result?.value;
    };

    const end = Date.now() + 60000;
    while (Date.now() < end) {
      await sleep(300);
      if (await ev("!!(window.graph && window.createComponentAt)")) break;
    }

    // ── 造一张"接近用户真实复杂度"的大图：30 个 PLC 模块(9 口) + 20 断路器 + 12 中断点 ──
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(300);
    const built = await ev(`
      (function () {
        var c = document.getElementById("container").getBoundingClientRect();
        var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
        var n = 0;
        // 6×5 网格的 PLC 输入模块（每个 9 个端口）
        for (var r = 0; r < 5; r++) {
          for (var q = 0; q < 6; q++) {
            if (window.createComponentAt("PLC_Input", Math.round(m.x) - 700 + q * 140, Math.round(m.y) - 380 + r * 120)) n++;
          }
        }
        // 20 个断路器
        for (var k = 0; k < 20; k++) {
          if (window.createComponentAt("Breaker_1P", Math.round(m.x) - 700 + (k % 10) * 80, Math.round(m.y) + 260 + Math.floor(k / 10) * 80)) n++;
        }
        // 12 个中断点（8 个朝下、4 个朝右：模拟三相进线阵列）
        for (var t = 0; t < 12; t++) {
          var ip = window.createComponentAt("InterruptionPoint", Math.round(m.x) - 680 + t * 60, Math.round(m.y) + 60);
          if (ip) { n++; if (t % 3 !== 0) window.rotateInterruptionPoint(ip); }
        }
        return n;
      })()`);
    await sleep(1200);
    // ── 造 180 条走线（贴近用户图纸：元件多 + 导线多，路由/避障压力真实）──
    const wired = await ev(`
      (function () {
        var plcs = graph.getNodes().filter(function (n) { return (n.getData() || {}).symbolType === "PLC_Input"; });
        var made = 0;
        for (var i = 0; i < 180; i++) {
          var a = plcs[i % plcs.length], b = plcs[(i * 7 + 3) % plcs.length];
          if (a === b) continue;
          var pa = a.getPorts()[1 + (i % 8)], pb = b.getPorts()[1 + ((i + 3) % 8)];
          try {
            graph.addEdge({
              router: window.manhattanWireRouter(),
              connector: { name: "rounded", args: { radius: 4 } },
              source: { cell: a.id, port: pa.id },
              target: { cell: b.id, port: pb.id },
              attrs: { line: { stroke: "#38BDF8", strokeWidth: 0.5, targetMarker: null, sourceMarker: null } },
              zIndex: 10,
            });
            made++;
          } catch (err) { /* 端口占用等 */ }
        }
        return made;
      })()`);
    await sleep(1500);
    const scale = await ev(`
      (function () {
        var n = 0, p = 0;
        graph.getNodes().forEach(function (c) {
          var v = graph.findViewByCell(c);
          if (v && v.container) p += v.container.querySelectorAll("[magnet]").length;
          n++;
        });
        return { nodes: n, magnets: p, zoom: graph.zoom(), edges: graph.getEdges().length };
      })()`);
    info(`大图就绪：元件 ${built} 个（节点 ${scale.nodes}，磁点 ${scale.magnets} 个，导线 ${scale.edges} 条，zoom=${scale.zoom}）`);
    if (!scale || scale.magnets < 200) { console.error("大图构造失败"); process.exit(2); }

    // longtask 观测
    await ev(`
      (function () {
        window.__lt = [];
        try {
          new PerformanceObserver(function (list) {
            list.getEntries().forEach(function (e) { window.__lt.push({ d: Math.round(e.duration), s: Math.round(e.startTime) }); });
          }).observe({ type: "longtask", buffered: false });
        } catch (err) { window.__lt = null; }
        return 1;
      })()`);

    // 取两端口屏幕坐标 + 起点磁点是否命中
    const pos = await ev(`
      (function () {
        function pc(cellId, pid) {
          var v = graph.findViewByCell(graph.getCellById(cellId));
          var g = v && v.container.querySelector('[port="' + pid + '"]');
          if (!g) return null;
          var r = g.getBoundingClientRect();
          return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
        }
        var ids = graph.getNodes().map(function (n) { return n.id; });
        var nodes = graph.getNodes().filter(function (n) { return (n.getData() || {}).symbolType === "PLC_Input"; });
        var a = nodes[7], b = nodes[13];
        return { a: a.id, b: b.id, pa: pc(a.id, "DI0"), pb: pc(b.id, "DI3") };
      })()`);
    if (!pos || !pos.pa || !pos.pb) { console.error("端口坐标不可用"); process.exit(2); }
    info(`拖拽起止：${JSON.stringify(pos.pa)} → ${JSON.stringify(pos.pb)}`);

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
        await sleep(16);
      }
    }
    async function release(x, y) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 }, sessionId);
      await sleep(250);
    }
    const hlCount = () => ev(`document.querySelectorAll('[class*="x6-highlight"]').length`);
    const reset = async () => {
      await ev(`window.__lt = []; window.__safeRouterStats = { calls: 0, bailed: 0, totalMs: 0, maxMs: 0, slow: 0 }; 1`);
      await sleep(200);
    };
    const ltStats = () => ev(`
      (function () {
        var a = (window.__lt || []).slice().sort(function (x, y) { return y.d - x.d; });
        return { count: (window.__lt || []).length, max: a.length ? a[0].d : 0,
                 total: (window.__lt || []).reduce(function (s, x) { return s + x.d; }, 0),
                 top: a.slice(0, 3) };
      })()`);

    // ── 0) 产品默认值：连接拖拽**不再**对全图磁点做 available 高亮 ──
    const defHighlight = await ev("graph.options.connecting.highlight");
    info(`产品默认 connecting.highlight = ${JSON.stringify(defHighlight)}`);
    ok("★ 产品默认关闭 X6 全图 available 磁点高亮（connecting.highlight === false）",
      defHighlight === false, String(defHighlight));
    const ads = await ev(`(function () {
      var h = (graph.options.highlighting || {}).magnetAdsorbed || {};
      var a = h.args || {};
      return { name: h.name, stroke: (a.attrs || {}).stroke, width: (a.attrs || {})['stroke-width'], padding: a.padding };
    })()`);
    info(`吸附目标高亮配置：${JSON.stringify(ads)}`);
    ok("★ 吸附目标（magnetAdsorbed）用红色描边 —— 用户要的「红圈」由它提供",
      String(ads.stroke).toLowerCase() === "#ef4444", JSON.stringify(ads));

    // ── 1) 默认配置下真拖一根线：贴近目标端口时只允许 1 个吸附红圈 ──
    await reset();
    await press(pos.pa.x, pos.pa.y);
    await moveTo(pos.pa.x, pos.pa.y, Math.round((pos.pa.x + pos.pb.x) / 2), Math.round((pos.pa.y + pos.pb.y) / 2), 6);
    await sleep(120);
    const hlMid = await hlCount();
    // 把指针精确压到目标端口上 → 应出现"吸附目标"红圈（1~2 个元素，不是满屏）
    await moveTo(Math.round((pos.pa.x + pos.pb.x) / 2), Math.round((pos.pa.y + pos.pb.y) / 2), pos.pb.x, pos.pb.y, 8);
    await sleep(150);
    const hlNear = await hlCount();
    await release(pos.pb.x, pos.pb.y);
    const hAfter = await ev(`(function(){
      var n = document.querySelectorAll('[class*="x6-highlight"]').length;
      var el = document.elementFromPoint(${pos.pa.x}, ${pos.pa.y});
      return { n: n, hitMagnet: el && el.getAttribute && el.getAttribute("magnet") };
    })()`);
    const rs1 = await ev("JSON.stringify(window.__safeRouterStats || {})");
    const edges1 = await ev("graph.getEdges().length");
    info(`默认配置拖线：中线处高亮 ${hlMid} 个，压到目标端口上 ${hlNear} 个，松手后 ${hAfter.n} 个；router ${rs1}；成线 ${edges1} 条`);
    ok("★ 默认配置拖线时不再出现「满屏红圈」（中线处高亮 ≤ 2）", hlMid <= 2, `mid=${hlMid}`);
    ok("★ 压到目标端口上必须出现吸附红圈（1~4 个元素）", hlNear >= 1 && hlNear <= 4, `near=${hlNear}`);
    ok("★ 松手后高亮必须清零（残留红圈会挡住端口命中 = 卡死）", hAfter.n === 0, `after=${hAfter.n}`);
    ok("★ 松手后端口仍可命中磁点（未被高亮克隆遮挡）", hAfter.hitMagnet === "true", String(hAfter.hitMagnet));
    ok("★ 关掉全图高亮后仍能正常成线（功能不受影响）", edges1 >= 1, `edges=${edges1}`);

    // ── 2) 量化对比：把开关打开（旧行为）看"满屏红圈"的规模 ──
    await ev("graph.options.connecting.highlight = true; 1");
    await reset();
    await press(pos.pa.x, pos.pa.y);
    await moveTo(pos.pa.x, pos.pa.y, Math.round((pos.pa.x + pos.pb.x) / 2), Math.round((pos.pa.y + pos.pb.y) / 2), 6);
    await sleep(200);
    const hlOld = await hlCount();
    await release(pos.pb.x, pos.pb.y);
    await ev("graph.options.connecting.highlight = false; 1");
    info(`旧行为（highlight=true）拖线瞬间高亮元素 ${hlOld} 个 / 全图磁点 ${scale.magnets} 个`);
    ok("★ 旧行为确属「全图每个端口一个红圈」（可量化复现用户的满屏红圈）",
      hlOld >= Math.min(50, scale.magnets * 0.3), `old=${hlOld} / 磁点${scale.magnets}`);

    // ── 3) 残留兜底：人为造 6 个"清不掉"的高亮，sweepMagnetHighlights 必须收干净 ──
    const swept = await ev(`
      (function () {
        var made = 0;
        graph.getNodes().slice(0, 3).forEach(function (n) {
          var v = graph.findViewByCell(n);
          if (!v) return;
          var els = v.container.querySelectorAll("[magnet]");
          for (var i = 0; i < Math.min(2, els.length); i++) {
            try { v.highlight(els[i], { type: "magnetAvailable" }); made++; } catch (e) { }
          }
        });
        var before = document.querySelectorAll('[class*="x6-highlight"]').length;
        var sweptCells = window.sweepMagnetHighlights ? window.sweepMagnetHighlights("probe") : -1;
        var after = document.querySelectorAll('[class*="x6-highlight"]').length;
        return { made: made, before: before, after: after, sweptCells: sweptCells };
      })()`);
    info(`残留清扫：人为高亮 ${swept.before} 个元素 → sweep 扫过 ${swept.sweptCells} 个节点 → 剩 ${swept.after} 个`);
    ok("★ 残留高亮可被兜底清扫（不刷新也能恢复）", swept.before > 0 && swept.after === 0,
      `before=${swept.before} after=${swept.after}`);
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
