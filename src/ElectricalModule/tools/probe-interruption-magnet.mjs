#!/usr/bin/env node
// ====
// 「中断点端口磁吸 / 红色吸附高亮」真实流回归探针
//
//   背景（用户 2026-10-17 报障）：
//     · 从中断点拖线时，目标端口不出现红色吸附高亮圈（其他元件拖线有）
//     · 中断点端口手动连元件吸不上
//     · 连上后导线末端出现"回勾/小卷"
//
//   本探针**加载真实 index.html**（不是复刻页面），用真实 CDP 输入事件
//   （Input.dispatchMouseEvent）驱动，在"按住不放"的中间态读取 X6 高亮 DOM，
//   从而把"没高亮"归因到具体环节：
//     · validateConnection 返回 false  → 目标被判非法（轴向约束/自连/无磁点）
//     · validateConnection 返回 true 但仍无高亮 DOM → 高亮器/几何问题
//     · 连上后 path 出现 180° 折返 → 路由器回勾
//
//   用法：node probe-interruption-magnet.mjs [--browser "...chrome.exe"] [--keep]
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
  const profile = resolve(process.env.TEMP || "/tmp", "intmag-" + Date.now());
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

    const end = Date.now() + 60000;
    while (Date.now() < end) {
      await sleep(300);
      if (await ev("!!(window.graph && window.createComponentAt && window.interruptionAxisOf)")) break;
    }
    if (!(await ev("!!(window.graph && window.createComponentAt)"))) {
      console.error("页面未就绪"); process.exit(2);
    }

    // ★ 本套件验证的是"磁点高亮 / 轴向约束 / 存盘重开几何 / 导线形状"这些机制，
    //   而 2026-10-18 起的导线铁律会禁止"端口不对齐的连接"（本套件的场景正是斜向连接）。
    //   因此这里显式关闭铁律闸门，只测本套件自己的契约；铁律本身由 probe-wire-iron-rules 覆盖。
    await ev("window.WIRE_IRON_RULES = false; window.applyWireIronRules = function(){return {removed:0,straightened:0};}; 1");

    // ── 场景：断路器 A（左） · 右向中断点 IP（中） · 断路器 B（右） · PLC 输入模块（右下）──
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(300);
    const basic = await ev(`
      (function () {
        var c = document.getElementById("container").getBoundingClientRect();
        var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
        var a = window.createComponentAt("Breaker_1P", Math.round(m.x) - 470, Math.round(m.y) - 160);
        var ip = window.createComponentAt("InterruptionPoint", Math.round(m.x) - 170, Math.round(m.y) - 150);
        var b = window.createComponentAt("Breaker_1P", Math.round(m.x) + 130, Math.round(m.y) - 165);
        var plc = window.createComponentAt("PLC_Input", Math.round(m.x) + 130, Math.round(m.y) + 60);
        if (!a || !ip || !b || !plc) return null;
        return {
          a: a.id, ip: ip.id, b: b.id, plc: plc.id,
          aPorts: a.getPorts().map(function (p) { return p.id; }),
          bPorts: b.getPorts().map(function (p) { return p.id; }),
          ipDir: (ip.getData() || {}).direction,
        };
      })()`);
    if (!basic) { console.error("造元件失败"); process.exit(2); }
    info(`场景：A=${basic.a} IP=${basic.ip}(dir=${basic.ipDir}) B=${basic.b} PLC=${basic.plc}  A端口=${JSON.stringify(basic.aPorts)} B端口=${JSON.stringify(basic.bPorts)}`);

    // ★ 端口元素是异步渲染的（graph.options.async），必须在渲染落定后再算坐标，
    //   否则 querySelector('[port="..."]') 全是 null —— 曾把"端口不存在"误判成产品缺陷。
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
      if (magnets >= 8) break;
    }
    info(`端口磁点已渲染：${magnets} 个`);
    if (magnets < 8) { console.error("磁点未渲染，中止"); process.exit(2); }

    const coords = await ev(`
      (function () {
        function pc(id, pid) {
          var node = graph.getCellById(id);
          var v = graph.findViewByCell(node);
          var g = v && v.container.querySelector('[port="' + pid + '"]');
          if (!g) return null;
          var r = g.getBoundingClientRect();
          return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
        }
        return {
          pa: pc("${basic.a}", "${basic.aPorts[basic.aPorts.length - 1]}"),
          pb: pc("${basic.b}", "${basic.bPorts[0]}"),
          pipIn: pc("${basic.ip}", "in"), pipOut: pc("${basic.ip}", "out"),
          pdi0: pc("${basic.plc}", "DI0"),
        };
      })()`);
    const scene = Object.assign({}, basic, coords || {});
    info(`端口坐标：ipIn=${JSON.stringify(scene.pipIn)} ipOut=${JSON.stringify(scene.pipOut)} a=${JSON.stringify(scene.pa)} b=${JSON.stringify(scene.pb)} DI0=${JSON.stringify(scene.pdi0)}`);
    for (const [k, p] of Object.entries({ pipIn: scene.pipIn, pipOut: scene.pipOut, pa: scene.pa, pb: scene.pb, pdi0: scene.pdi0 })) {
      if (!p || p.x < 5 || p.x > W - 5 || p.y < 5 || p.y > H - 5) {
        console.error(`端口 ${k} 不可用或落在视口外: ${JSON.stringify(p)}`); process.exit(2);
      }
    }

    // 埋点：记录每一次 validateConnection 的入参与结论（只读包装，不改行为）
    await ev(`
      (function () {
        window.__vcLog = [];
        var orig = graph.options.connecting.validateConnection;
        if (!orig || orig.__probeWrapped) return;
        var wrapped = function (args) {
          var r = orig.call(this, args);
          try {
            var s = args.sourceCell, t = args.targetCell;
            var sm = args.sourceMagnet, tm = args.targetMagnet;
            var tag = function (el) {
              if (!el) return "null";
              if (el.getAttribute && el.tagName && String(el.tagName).toLowerCase() !== "g") return el.tagName;
              return (el.getAttribute && el.getAttribute("port")) ? ("port:" + el.getAttribute("port")) : (el.className && el.className.baseVal) || el.tagName;
            };
            window.__vcLog.push({
              s: s ? ((s.getData && (s.getData() || {}).symbolType) || s.id) : "null",
              sMagnet: tag(sm), t: t ? ((t.getData && (t.getData() || {}).symbolType) || t.id) : "null",
              tMagnet: tag(tm), ok: r,
            });
          } catch (e) { /* ignore */ }
          return r;
        };
        wrapped.__probeWrapped = true;
        graph.options.connecting.validateConnection = wrapped;
      })()`);

    const edges = () => ev("graph.getEdges().length");
    // 高亮 DOM 快照：按节点统计 highlight 元素（stroke 高亮器会克隆出一个红色副本）
    const highlights = () => ev(`
      (function () {
        return graph.getNodes().map(function (n) {
          var v = graph.findViewByCell(n);
          var els = [];
          if (v && v.container) {
            v.container.querySelectorAll("*").forEach(function (el) {
              var cls = (el.getAttribute && el.getAttribute("class")) || "";
              var st = (el.getAttribute && el.getAttribute("stroke")) || "";
              var hl = el.getAttribute && el.getAttribute("data-highlight");
              if (/highlight/i.test(cls) || st === "red" || hl) {
                els.push(String(el.tagName) + "." + cls + (st ? "|stroke=" + st : "") +
                  (el.getAttribute("r") ? "|r=" + el.getAttribute("r") : ""));
              }
            });
          }
          return { id: n.id, type: (n.getData() || {}).symbolType, n: els.length, els: els.slice(0, 6) };
        });
      })()`);
    // 连线中间态：临时边（source 已定、target 还是坐标）
    const linking = () => ev(`
      (function () {
        var es = graph.getEdges();
        return es.map(function (e) {
          var s = e.getSource() || {}, t = e.getTarget() || {};
          return { s: s.cell ? "cell" : "point", t: t.cell ? "cell" : "point", tgt: t };
        });
      })()`);
    const vcTail = (n = 10) => ev(`JSON.stringify((window.__vcLog||[]).slice(-${n}))`);
    const clearLog = () => ev("window.__vcLog = []; 1");

    async function press(x, y) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 }, sessionId);
      await sleep(40);
    }
    async function moveTo(x1, y1, x2, y2, steps) {
      for (let i = 1; i <= steps; i++) {
        await cdp.send("Input.dispatchMouseEvent", {
          type: "mouseMoved",
          x: Math.round(x1 + (x2 - x1) * i / steps), y: Math.round(y1 + (y2 - y1) * i / steps),
          button: "left", buttons: 1,
        }, sessionId);
        await sleep(25);
      }
    }
    async function release(x, y) {
      await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 }, sessionId);
      await sleep(250);
    }
    // 逐个节点判断是否存在"指向该节点端口"的高亮
    const hlFor = (snap, id) => (snap || []).find((s) => s.id === id) || { n: 0, els: [] };

    // ── ① 控制组：普通元件端口 → 普通元件端口（用户说"其他的可以"）──
    {
      await clearLog();
      await press(scene.pa.x, scene.pa.y);
      await moveTo(scene.pa.x, scene.pa.y, scene.pb.x, scene.pb.y, 16);
      const hl = await highlights();
      const lk = await linking();
      await release(scene.pb.x, scene.pb.y);
      info(`① 控制组 A→B：拖拽中临时边=${JSON.stringify(lk)}，B 高亮=${hlFor(hl, scene.b).n}`);
      ok("★ 控制组：普通端口间拖拽时目标元件出现可用磁点高亮（基线）", hlFor(hl, scene.b).n > 0, `B.n=${hlFor(hl, scene.b).n}`);
      ok("★ 控制组：拖拽中确实进入连线态（存在临时边）", lk && lk.length > 0, JSON.stringify(lk));
      info(`① validateConnection 尾段：${await vcTail(6)}`);
    }

    // ── ② 报障组：中断点 out → 断路器 B 端口 ──
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      await clearLog();
      const before = await edges();
      await press(scene.pipOut.x, scene.pipOut.y);
      await moveTo(scene.pipOut.x, scene.pipOut.y, scene.pb.x, scene.pb.y, 18);
      const hl = await highlights();
      const lk = await linking();
      const vc = await vcTail(8);
      await release(scene.pb.x, scene.pb.y);
      const after = await edges();
      info(`② IP.out→B：拖拽中临时边=${JSON.stringify(lk)}，B 高亮=${hlFor(hl, scene.b).n}，${before}→${after} 条导线`);
      info(`② validateConnection 尾段：${vc}`);
      info(`② 高亮明细：${JSON.stringify(hl.filter(x => x.n > 0))}`);
      ok("★ ② 从中断点 out 拖线时进入连线态（存在临时边）", lk && lk.length > 0, JSON.stringify(lk));
      ok("★ ② 从中断点 out 拖线时目标元件出现红色吸附高亮", hlFor(hl, scene.b).n > 0, `B.n=${hlFor(hl, scene.b).n}`);
      ok("★ ② 从中断点 out 拖到端口必须成线", after === before + 1, `${before}→${after}`);
    }

    // ── ③ 反向：断路器 A 端口 → 中断点 in ──
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      await clearLog();
      const before = await edges();
      await press(scene.pa.x, scene.pa.y);
      await moveTo(scene.pa.x, scene.pa.y, scene.pipIn.x, scene.pipIn.y, 18);
      const hl = await highlights();
      const vc = await vcTail(8);
      await release(scene.pipIn.x, scene.pipIn.y);
      const after = await edges();
      info(`③ A→IP.in：拖拽中 IP 高亮=${hlFor(hl, scene.ip).n}，${before}→${after} 条导线`);
      info(`③ validateConnection 尾段：${vc}`);
      info(`③ 高亮明细：${JSON.stringify(hl.filter(x => x.n > 0))}`);
      ok("★ ③ 拖到中断点 in 端口时中断点自身出现红色吸附高亮", hlFor(hl, scene.ip).n > 0, `IP.n=${hlFor(hl, scene.ip).n}`);
      ok("★ ③ 拖到中断点 in 端口必须成线", after === before + 1, `${before}→${after}`);
    }

    // ── ④ 中断点 out → PLC 顶部 DI0（L 形，检查回勾）──
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      await clearLog();
      const before = await edges();
      await press(scene.pipOut.x, scene.pipOut.y);
      await moveTo(scene.pipOut.x, scene.pipOut.y, scene.pdi0.x, scene.pdi0.y, 20);
      const hl = await highlights();
      await release(scene.pdi0.x, scene.pdi0.y);
      const after = await edges();
      const hook = await ev(`
        (function () {
          var res = [];
          graph.getEdges().forEach(function (e) {
            var v = graph.findViewByCell(e);
            if (!v || !v.container) return;
            var best = null, bl = -1;
            v.container.querySelectorAll("path").forEach(function (p) {
              var L = 0; try { L = p.getTotalLength(); } catch (err) { L = 0; }
              if (L > bl) { bl = L; best = p; }
            });
            if (!best || bl <= 0) return;
            var step = 1.5, pts = [];
            for (var d = 0; d <= bl; d += step) { var q = best.getPointAtLength(d); pts.push({ x: q.x, y: q.y }); }
            var turns = 0, reversals = [];
            for (var i = 1; i + 1 < pts.length; i++) {
              var ax = pts[i].x - pts[i - 1].x, ay = pts[i].y - pts[i - 1].y;
              var bx = pts[i + 1].x - pts[i].x, by = pts[i + 1].y - pts[i].y;
              var la = Math.hypot(ax, ay), lb = Math.hypot(bx, by);
              if (la < 0.2 || lb < 0.2) continue;
              var dot = (ax * bx + ay * by) / (la * lb);
              if (dot < -0.7) { turns++; if (reversals.length < 4) reversals.push({ at: Math.round(pts[i].x) + "," + Math.round(pts[i].y), dot: Math.round(dot * 100) / 100 }); }
            }
            res.push({ id: e.id, len: Math.round(bl), reversals: turns, sample: reversals });
          });
          return res;
        })()`);
      info(`④ IP.out→PLC.DI0：拖拽中 PLC 高亮=${hlFor(hl, scene.plc).n}，${before}→${after} 条导线`);
      info(`④ 导线几何（180°折返统计）：${JSON.stringify(hook)}`);
      ok("★ ④ 从中断点 out 拖到 PLC 顶部端口必须成线", after === before + 1, `${before}→${after}`);
      ok("★ ④ 导线不得出现 180° 回勾（路径折返）",
        Array.isArray(hook) && hook.every((h) => h.reversals === 0), JSON.stringify(hook && hook.map((h) => h.reversals)));
    }

    // ── ⑤ 中断点端口命中面积 / DOM 结构 ──
    {
      const geo = await ev(`
        (function () {
          function dump(cellId, pid) {
            var v = graph.findViewByCell(graph.getCellById(cellId));
            var g = v && v.container.querySelector('[port="' + pid + '"]');
            if (!g) return null;
            var r = g.getBoundingClientRect();
            return {
              port: pid, tag: g.tagName, cls: g.getAttribute("class"),
              rAttr: g.getAttribute("r"), d: g.getAttribute("d"),
              magnet: g.getAttribute("magnet"), style: g.getAttribute("style"),
              box: [Math.round(r.width * 10) / 10, Math.round(r.height * 10) / 10],
              html: g.outerHTML.slice(0, 200),
            };
          }
          return {
            ipIn: dump("${scene.ip}", "in"),
            ipOut: dump("${scene.ip}", "out"),
            devPort: dump("${scene.a}", "${basic.aPorts[basic.aPorts.length - 1]}"),
            plcDi0: dump("${scene.plc}", "DI0"),
          };
        })()`);
      info(`⑤ 端口 DOM：${JSON.stringify(geo)}`);
      const boxOk = (p) => p && p.box && Math.min(p.box[0], p.box[1]) >= 9;
      ok("★ ⑤ 中断点端口命中区 ≥ 9px（不得随 PORT_CIRCLE_R 塌缩成 1px）",
        boxOk(geo && geo.ipIn) && boxOk(geo && geo.ipOut), JSON.stringify(geo && [geo.ipIn && geo.ipIn.box, geo.ipOut && geo.ipOut.box]));
      ok("★ ⑤ 中断点端口必须在 DOM 上带 magnet 属性（否则高亮/磁吸都无从谈起）",
        !!(geo && geo.ipIn && geo.ipIn.magnet === "true" && geo.ipOut && geo.ipOut.magnet === "true"),
        JSON.stringify(geo && [geo.ipIn && geo.ipIn.magnet, geo.ipOut && geo.ipOut.magnet]));
    }

    // ── ⑥ 端口已被导线占用后，再从同一端口拉新线（用户真实图常见状态）──
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      await clearLog();
      await press(scene.pipOut.x, scene.pipOut.y);
      await moveTo(scene.pipOut.x, scene.pipOut.y, scene.pb.x, scene.pb.y, 18);
      await release(scene.pb.x, scene.pb.y);
      const first = await edges();
      // 再从同一个 out 口拉向 PLC 的 DI0
      await press(scene.pipOut.x, scene.pipOut.y);
      await moveTo(scene.pipOut.x, scene.pipOut.y, scene.pdi0.x, scene.pdi0.y, 18);
      const hl = await highlights();
      const lk = await linking();
      await release(scene.pdi0.x, scene.pdi0.y);
      const second = await edges();
      info(`⑥ 已接线后同口再拉：首条=${first}，拖拽中临时边=${JSON.stringify(lk)}，PLC 高亮=${hlFor(hl, scene.plc).n}，共 ${second} 条`);
      info(`⑥ 高亮明细：${JSON.stringify(hl.filter(x => x.n > 0))}`);
      ok("★ ⑥ 中断点端口已有导线时，仍能从同口拉出第二条线并高亮目标",
        second === first + 1 && hlFor(hl, scene.plc).n > 0, `edges=${first}→${second}, PLC.n=${hlFor(hl, scene.plc).n}`);
    }

    // ── ⑦ 旋转到"向下"后，沿箭头方向（向下）拉线到下方端口 ──
    let below = null;
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          while ((ip.getData() || {}).direction !== "bottom") window.rotateInterruptionPoint(ip);
          return (ip.getData() || {}).direction;
        })()`);
      await sleep(300);
      const pts = await ev(`
        (function () {
          function pc(id, pid) {
            var v = graph.findViewByCell(graph.getCellById(id));
            var g = v && v.container.querySelector('[port="' + pid + '"]');
            if (!g) return null;
            var r = g.getBoundingClientRect();
            return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
          }
          var ip = graph.getCellById("${scene.ip}");
          var p = ip.getPosition(), s = ip.getSize();
          return { out: pc("${scene.ip}", "out"), center: { x: Math.round(p.x + s.width / 2), y: Math.round(p.y + s.height / 2) } };
        })()`);
      info(`⑦ 旋转后（向下）out 端口 = ${JSON.stringify(pts && pts.out)}，节点中心 = ${JSON.stringify(pts && pts.center)}`);
      // 在逆点正下方放一个断路器（同 X 轴）
      below = await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          var p = ip.getPosition(), s = ip.getSize();
          var n = window.createComponentAt("Breaker_1P", Math.round(p.x + s.width / 2) - 15, Math.round(p.y) + 160);
          return n ? n.id : null;
        })()`);
      await sleep(600);
      const belowPort = await ev(`
        (function () {
          var v = graph.findViewByCell(graph.getCellById("${below}"));
          var g = v && v.container.querySelector('[port="1"]');
          if (!g) return null;
          var r = g.getBoundingClientRect();
          return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
        })()`);
      const before = await edges();
      await clearLog();
      await press(pts.out.x, pts.out.y);
      await moveTo(pts.out.x, pts.out.y, belowPort.x, belowPort.y, 18);
      const hl = await highlights();
      await release(belowPort.x, belowPort.y);
      const after = await edges();
      info(`⑦ 向下拖拽：目标 ${below} 高亮=${hlFor(hl, below).n}，${before}→${after} 条导线`);
      info(`⑦ validateConnection 尾段：${await vcTail(5)}`);
      ok("★ ⑦ 中断点旋转为向下后，向下拉线可高亮并成线",
        after === before + 1 && hlFor(hl, below).n > 0, `${before}→${after}, n=${hlFor(hl, below).n}`);
    }
    // ── ⑧ 存盘 → 重开（真实工作流）：垂直中断点的方向/几何/端口必须一致 ──
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      // 造一个"向下"的中断点（Tab 旋转到 bottom），然后存盘 + 重开
      const vinfo = await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          while ((ip.getData() || {}).direction !== "bottom") window.rotateInterruptionPoint(ip);
          var def = window.INTERRUPTION_DIRECTIONS.bottom;
          var j = JSON.stringify(graph.toJSON());
          // 记录存盘前的样子
          return { json: j, before: { arrow: ip.getAttrByPath("arrow/d"), stem: ip.getAttrByPath("stem/d"),
                   dir: (ip.getData() || {}).direction, expectArrow: def.arrowD, expectStem: def.stemD } };
        })()`);
      info(`⑧ 存盘前：direction=${vinfo.before.dir}，arrow 与方向表一致=${vinfo.before.arrow === vinfo.before.expectArrow}`);
      await ev(`window.loadDiagram(${JSON.stringify(vinfo.json)})`);
      await sleep(700);
      // 等端口渲染
      for (let i = 0; i < 30; i++) {
        const ready = await ev(`(function () {
          var ip = graph.getCellById("${scene.ip}");
          if (!ip) return false;
          var v = graph.findViewByCell(ip);
          return !!(v && v.container.querySelector('[port="out"]'));
        })()`);
        if (ready) break;
        await sleep(150);
      }
      // ★ 四个方向都要过一遍「存盘 → 重开」：v3 迁移把 arrow/stem 写死成朝右，
      //   受影响的正是 bottom/left/top 三种（right 恰好等于写死值，所以只有它看不出问题）
      for (const want of ["right", "bottom", "left", "top"]) {
        const cur = await ev(`(graph.getCellById("${scene.ip}").getData() || {}).direction`);
        if (cur !== want) {
          await ev(`
            (function () {
              var ip = graph.getCellById("${scene.ip}");
              while ((ip.getData() || {}).direction !== ${JSON.stringify(want)}) window.rotateInterruptionPoint(ip);
              return 1;
            })()`);
          await sleep(250);
          const j = await ev("JSON.stringify(graph.toJSON())");
          await ev(`window.loadDiagram(${JSON.stringify("__J__")})`.replace('"__J__"', JSON.stringify(j)));
          await sleep(500);
          for (let i = 0; i < 30; i++) {
            const ready = await ev(`(function () {
              var ip = graph.getCellById("${scene.ip}");
              var v = ip && graph.findViewByCell(ip);
              return !!(v && v.container.querySelector('[port="out"]'));
            })()`);
            if (ready) break;
            await sleep(150);
          }
        }
        const after = await ev(`
          (function () {
            var ip = graph.getCellById("${scene.ip}");
            if (!ip) return { missing: true };
            var d = ip.getData() || {};
            var cfg = window.INTERRUPTION_DIRECTIONS[d.direction] || {};
            var ports = ip.getPorts().map(function (p) { return { id: p.id, group: p.group, x: p.args && p.args.x, y: p.args && p.args.y }; });
            var expect = (cfg.ports || []).map(function (p) { return { id: p.id, x: p.x, y: p.y }; });
            return {
              dir: d.direction, ipVer: d._ipVer, axis: window.interruptionAxisOf(ip),
              arrow: ip.getAttrByPath("arrow/d"), stem: ip.getAttrByPath("stem/d"),
              labelX: ip.getAttrByPath("label/x"),
              expectArrow: cfg.arrowD, expectStem: cfg.stemD, expectLabelX: cfg.label && cfg.label.x,
              ports: ports, expectPorts: expect,
            };
          })()`);
        const portMatch = JSON.stringify((after.ports || []).map((p) => [p.id, p.x, p.y]))
          === JSON.stringify((after.expectPorts || []).map((p) => [p.id, p.x, p.y]));
        info(`⑧[${want}] 重开后：direction=${after.dir} axis=${after.axis} ipVer=${after.ipVer} arrow一致=${after.arrow === after.expectArrow} label一致=${after.labelX === after.expectLabelX} ports一致=${portMatch}`);
        ok(`★ ⑧[${want}] 重开图纸后箭头/贯穿线几何必须与 data.direction 一致`,
          after.arrow === after.expectArrow && after.stem === after.expectStem,
          `dir=${after.dir} arrowMatch=${after.arrow === after.expectArrow} stemMatch=${after.stem === after.expectStem}`);
        ok(`★ ⑧[${want}] 重开图纸后电位名位置与该方向一致`, after.labelX === after.expectLabelX,
          `${after.labelX} vs ${after.expectLabelX}`);
        ok(`★ ⑧[${want}] 重开图纸后端口坐标与该方向一致`, portMatch, JSON.stringify(after.ports));
      }

      // 回到"向下"，从 out 口沿箭头方向（向下）拉线，验证高亮与成线
      await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          while ((ip.getData() || {}).direction !== "bottom") window.rotateInterruptionPoint(ip);
          return 1;
        })()`);
      await sleep(300);
      const pts = await ev(`
        (function () {
          function pc(id, pid) {
            var v = graph.findViewByCell(graph.getCellById(id));
            var g = v && v.container.querySelector('[port="' + pid + '"]');
            if (!g) return null;
            var r = g.getBoundingClientRect();
            return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
          }
          var b = graph.getCellById("${below}");
          return { out: pc("${scene.ip}", "out"), belowPort: b ? pc("${below}", "1") : null };
        })()`);
      if (pts && pts.out && pts.belowPort) {
        const before = await edges();
        await clearLog();
        await press(pts.out.x, pts.out.y);
        await moveTo(pts.out.x, pts.out.y, pts.belowPort.x, pts.belowPort.y, 18);
        const hl = await highlights();
        await release(pts.belowPort.x, pts.belowPort.y);
        const afterN = await edges();
        info(`⑧ 重开后向下拉线：out=${JSON.stringify(pts.out)} → 目标 ${below}，高亮=${hlFor(hl, below).n}，${before}→${afterN} 条`);
        ok("★ ⑧ 重开图纸后，从向下中断点沿箭头方向拉线可高亮并成线",
          afterN === before + 1 && hlFor(hl, below).n > 0, `${before}→${afterN}, n=${hlFor(hl, below).n}`);
      } else {
        info(`⑧ 重开后端口坐标不可用：${JSON.stringify(pts)}`);
      }
    }

    // ── ⑨ 已被 v3 迁移写坏的历史图纸（_ipVer=3 + 朝右几何 + direction=bottom）必须自愈 ──
    {
      const bad = await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          if (!ip) return "no-ip";
          ip.setAttrByPath("arrow/d", window.INTERRUPTION_DIRECTIONS.right.arrowD);
          ip.setAttrByPath("stem/d", window.INTERRUPTION_DIRECTIONS.right.stemD);
          window.mergeCellData(ip, { direction: "bottom", _ipVer: 3 });
          return JSON.stringify({
            arrow: ip.getAttrByPath("arrow/d"),
            dir: (ip.getData() || {}).direction,
            ver: (ip.getData() || {})._ipVer,
          });
        })()`);
      info(`⑨ 构造坏数据（v3 写死朝右 + direction=bottom）：${bad}`);
      const j = await ev("JSON.stringify(graph.toJSON())");
      await ev(`window.loadDiagram(${JSON.stringify("__J__")})`.replace('"__J__"', JSON.stringify(j)));
      await sleep(600);
      const healed = await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          if (!ip) return { missing: true };
          var d = ip.getData() || {};
          var cfg = window.INTERRUPTION_DIRECTIONS[d.direction] || {};
          return {
            dir: d.direction, ver: d._ipVer, arrow: ip.getAttrByPath("arrow/d"), stem: ip.getAttrByPath("stem/d"),
            expectArrow: cfg.arrowD, expectStem: cfg.stemD,
            ports: ip.getPorts().map(function (p) { return [p.id, p.args && p.args.x, p.args && p.args.y]; }),
            expectPorts: (cfg.ports || []).map(function (p) { return [p.id, p.x, p.y]; }),
          };
        })()`);
      info(`⑨ 重开后自愈结果：direction=${healed.dir} ipVer=${healed.ver} arrow一致=${healed.arrow === healed.expectArrow} ports=${JSON.stringify(healed.ports)}`);
      ok("★ ⑨ 历史上被 v3 迁移写坏的中断点，重开图纸后必须自愈为正确方向几何",
        healed.arrow === healed.expectArrow && healed.stem === healed.expectStem,
        `dir=${healed.dir} arrowMatch=${healed.arrow === healed.expectArrow}`);
      ok("★ ⑨ 自愈后端口坐标仍与该方向一致",
        JSON.stringify(healed.ports) === JSON.stringify(healed.expectPorts), JSON.stringify(healed.ports));
    }

    // ── ⑪ 「接到中断点哪一侧」的形状审计：in(尾) / out(尖) 各自的折线形态 ──
    //    用户在截图里报的"上端一小段 Z 形折"就是"从下方接到了朝下中断点的 in(尾)"：
    //    尾部在顶端、朝上，导线却从下面来 → 只能先到端口所在 y，再横切进端口。
    {
      const info11 = await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          if (!ip) return null;
          while ((ip.getData() || {}).direction !== "bottom") window.rotateInterruptionPoint(ip);
          var p = ip.getPosition(), sz = ip.getSize();
          // 正下方 180px 处放一个断路器（与 IP 同 x）
          var dev = window.createComponentAt("Breaker_1P", Math.round(p.x + sz.width / 2) - 5, Math.round(p.y + sz.height + 190));
          return { dev: dev ? dev.id : null };
        })()`);
      const pts = await ev(`
        (function () {
          function pc(id, pid) {
            var v = graph.findViewByCell(graph.getCellById(id));
            var g = v && v.container.querySelector('[port="' + pid + '"]');
            if (!g) return null;
            var r = g.getBoundingClientRect();
            return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
          }
          var dev = graph.getCellById("${info11 && info11.dev}");
          return { inP: pc("${scene.ip}", "in"), outP: pc("${scene.ip}", "out"),
                   devP: dev ? pc(dev.id, dev.getPorts()[0].id) : null };
        })()`);
      info(`⑪ 场景：${JSON.stringify({ dev: info11 && info11.dev, inP: pts && pts.inP, outP: pts && pts.outP, devP: pts && pts.devP })}`);
      if (pts && pts.inP && pts.outP && pts.devP) {
        for (const [name, target] of [["in(尾)", pts.inP], ["out(尖)", pts.outP]]) {
          await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
          await press(pts.devP.x, pts.devP.y);
          await moveTo(pts.devP.x, pts.devP.y, target.x, target.y, 18);
          await release(target.x, target.y);
          const shape = await ev(`
            (function () {
              var e = graph.getEdges()[0];
              if (!e) return null;
              var poly = [];
              try {
                var sp = e.getSourcePoint(), tp = e.getTargetPoint();
                poly.push({ x: Math.round(sp.x), y: Math.round(sp.y) });
                (e.getVertices() || []).forEach(function (v) { poly.push({ x: Math.round(v.x), y: Math.round(v.y) }); });
                poly.push({ x: Math.round(tp.x), y: Math.round(tp.y) });
              } catch (err) { return null; }
              var segs = [];
              for (var i = 1; i < poly.length; i++) {
                segs.push((poly[i].x === poly[i - 1].x ? "V" : "H") + Math.abs(poly[i].x - poly[i - 1].x) + "/" + Math.abs(poly[i].y - poly[i - 1].y));
              }
              var t = e.getTarget() || {};
              return { toPort: t.port, verts: poly.length - 2, segs: segs, minSeg: Math.min.apply(null, segs.map(function (s) {
                var mm = s.slice(1).split("/").map(Number); return Math.max(mm[0], mm[1]);
              })) };
            })()`);
          info(`⑪ 接到 ${name}：${JSON.stringify(shape)}`);
          if (name === "out(尖)") {
            // ⑪ 判据改为"沿端口外法线进线"：朝下中断点的 out 口朝下，最后一段必须是 V。
            //   （2026-10-17 自研路由接管后 escape 会沿法线多走 PORT_STUB=18px，
            //     折点数因此从 ≤1 变成 ≤4，但走向仍然正确、无回勾。）
            const lastSeg = shape && shape.segs && shape.segs[shape.segs.length - 1];
            ok("★ ⑪ 接到朝下中断点的尖(out)：最后一段必须沿端口法线（V）且折点 ≤4",
              !!shape && shape.verts <= 4 && !!lastSeg && lastSeg[0] === "V", JSON.stringify(shape && shape.segs));
          } else {
            // ★ 端口不同轴必然产生一小段横移（正交约束决定），这里只要求它不碎成
            //   1~2px 的毛刺（那种才是 rounded r=4 揉出来的"小卷"）。
            ok("★ ⑪ 接到朝下中断点的尾(in) 每段 ≥ 4px（允许正交横移，不得出现毛刺碎折）",
              !!shape && shape.minSeg >= 4, JSON.stringify(shape && shape.segs));
          }
        }
      }
    }

    // ── ⑩ 导线形状审计：不得出现 180° 回勾 / 过短线段（rounded r=4 会把密拐点揉成小卷）──
    {
      await ev("graph.getEdges().forEach(function(e){ e.remove(); }); 1");
      // 归一为水平（右向）中断点，这样"向右拖线"才是合法轴向
      await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          while ((ip.getData() || {}).direction !== "right") window.rotateInterruptionPoint(ip);
          return 1;
        })()`);
      await sleep(300);
      const targets = await ev(`
        (function () {
          var ip = graph.getCellById("${scene.ip}");
          var p = ip.getPosition(), s = ip.getSize();
          var cx = p.x + s.width / 2, cy = p.y + s.height / 2;
          var mk = [];
          [[240, 130], [320, 0], [240, -140]].forEach(function (d) {
            var n = window.createComponentAt("Breaker_1P", Math.round(cx) + d[0], Math.round(cy) + d[1]);
            if (n) mk.push(n.id);
          });
          return mk;
        })()`);
      await sleep(600);
      let made = 0;
      for (const tid of targets || []) {
        const pp = await ev(`
          (function () {
            function pc(id, pid) {
              var v = graph.findViewByCell(graph.getCellById(id));
              var g = v && v.container.querySelector('[port="' + pid + '"]');
              if (!g) return null;
              var r = g.getBoundingClientRect();
              return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
            }
            var ipv = graph.findViewByCell(graph.getCellById("${scene.ip}"));
            var ipg = ipv && ipv.container.querySelector('[port="out"]');
            if (!ipg) return null;
            var a = ipg.getBoundingClientRect();
            var n = graph.getCellById("${tid}");
            return { out: { x: Math.round(a.x + a.width / 2), y: Math.round(a.y + a.height / 2) }, p: pc("${tid}", n.getPorts()[0].id) };
          })()`);
        if (!pp || !pp.p) continue;
        const before = await edges();
        await press(pp.out.x, pp.out.y);
        await moveTo(pp.out.x, pp.out.y, pp.p.x, pp.p.y, 18);
        await release(pp.p.x, pp.p.y);
        const after = await edges();
        if (after > before) made += 1;
      }
      // 悬空收线（中断点特性）：拖到空白
      {
        const blank = await ev(`
          (function () {
            var ipv = graph.findViewByCell(graph.getCellById("${scene.ip}"));
            var ipg = ipv && ipv.container.querySelector('[port="out"]');
            var a = ipg.getBoundingClientRect();
            var o = { x: Math.round(a.x + a.width / 2), y: Math.round(a.y + a.height / 2) };
            return { out: o, blank: { x: o.x + 170, y: o.y - 230 } };
          })()`);
        if (blank) {
          await press(blank.out.x, blank.out.y);
          await moveTo(blank.out.x, blank.out.y, blank.blank.x, blank.blank.y, 16);
          await release(blank.blank.x, blank.blank.y);
        }
      }
      info(`⑩ 本组真实拖拽成线 ${made} 条（另加 1 条悬空收线）`);
      ok("★ ⑩ 水平中断点向右三连拖拽都必须成线", made === (targets || []).length, `${made}/${(targets || []).length}`);
      const audit = await ev(`
        (function () {
          var res = [];
          graph.getEdges().forEach(function (e) {
            var v = graph.findViewByCell(e);
            if (!v || !v.container) return;
            var best = null, bl = -1;
            v.container.querySelectorAll("path").forEach(function (p) {
              var L = 0; try { L = p.getTotalLength(); } catch (err) { L = 0; }
              if (L > bl) { bl = L; best = p; }
            });
            if (!best || bl <= 0) return;
            var pts = [], minSeg = 1e9, reversals = 0, step = 1;
            for (var d = 0; d <= bl; d += step) { var q = best.getPointAtLength(d); pts.push({ x: q.x, y: q.y }); }
            for (var i = 1; i + 1 < pts.length; i++) {
              var ax = pts[i].x - pts[i - 1].x, ay = pts[i].y - pts[i - 1].y;
              var bx = pts[i + 1].x - pts[i].x, by = pts[i + 1].y - pts[i].y;
              var la = Math.hypot(ax, ay), lb = Math.hypot(bx, by);
              if (la < 1e-6 || lb < 1e-6) continue;
              if ((ax * bx + ay * by) / (la * lb) < -0.7) reversals++;
            }
            // 折线拐点间的最短距离（用顶点 + 端点算，判断是否密到会被圆角揉成小卷）
            var poly = [];
            try {
              var sp = e.getSourcePoint(), tp = e.getTargetPoint();
              poly.push({ x: sp.x, y: sp.y });
              (e.getVertices() || []).forEach(function (vv) { poly.push({ x: vv.x, y: vv.y }); });
              poly.push({ x: tp.x, y: tp.y });
              for (var k = 1; k < poly.length; k++) {
                var d2 = Math.hypot(poly[k].x - poly[k - 1].x, poly[k].y - poly[k - 1].y);
                if (d2 > 0.01 && d2 < minSeg) minSeg = d2;
              }
            } catch (err) { minSeg = -1; }
            var t = e.getTarget() || {};
            res.push({ id: e.id.slice(0, 6), len: Math.round(bl), reversals: reversals,
                       minSeg: Math.round(minSeg * 10) / 10, verts: poly.length - 2, toCell: !!t.cell });
          });
          return res;
        })()`);
      info(`⑩ 导线形状审计：${JSON.stringify(audit)}`);
      ok("★ ⑩ 所有导线不得出现 180° 回勾",
        Array.isArray(audit) && audit.every((a) => a.reversals === 0), JSON.stringify(audit && audit.map((a) => a.reversals)));
      ok("★ ⑩ 折线最短段必须 ≥ 8px（否则 rounded r=4 会把两个拐点揉成可见小卷）",
        Array.isArray(audit) && audit.every((a) => a.minSeg < 0 || a.minSeg >= 8), JSON.stringify(audit && audit.map((a) => a.minSeg)));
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
