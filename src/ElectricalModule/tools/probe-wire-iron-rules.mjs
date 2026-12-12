#!/usr/bin/env node
// ====
// 「导线走线 4 大铁律」运行时强制探针（真实 index.html + 真实 CDP 输入）
//
//   铁律（适用范围：电气原理图 schematic，2026-10-18 范围修正）：
//     1) 移动元件后两端端口在水平/垂直方向都不对齐 → **导线自动删除**
//     2) 导线只允许水平/垂直，不允许调节位置（不得有折点、不得拖动）
//     3) 导线只通过端口自动连接（allowNode / allowEdge 必须为 false）
//     4) 改变走向只能靠 T 节点/拐角/条线/十字接头/连接分线器
//
//   ★ 系统电缆连接图（system）豁免对齐类铁律：电缆两端天然不对齐，
//     必须允许正交弯折（场景 5 专项验证）。
//
//   用法：node probe-wire-iron-rules.mjs
// ====

import { spawn } from "node:child_process";
import { existsSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome", "/usr/bin/chromium",
].filter(Boolean);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const freePort = () => new Promise((res, rej) => {
  const s = net.createServer(); s.unref();
  s.on("error", rej);
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
});

let pass = 0, fail = 0;
const out = [];
const ok = (n, c, extra) => { if (c) { pass++; out.push("PASS  " + n + (extra ? "   [" + extra + "]" : "")); } else { fail++; out.push("FAIL  " + n + (extra ? "   [" + extra + "]" : "")); } };
const info = (t) => out.push("      " + t);

async function main() {
  const port = await freePort();
  const W = 1600, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "iron-" + Date.now());
  const child = spawn(CANDIDATES.find((p) => existsSync(p)), [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", `--window-size=${W},${H}`,
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });

  let ws;
  let sid = null;
  const pending = new Map();
  let seq = 0;
  const send = (method, params = {}, sessionId) => new Promise((res, rej) => {
    const id = ++seq;
    pending.set(id, { res, rej });
    ws.send(JSON.stringify({ id, method, params, ...(sessionId ? { sessionId } : {}) }));
  });
  try {
    let ver = null;
    for (let i = 0; i < 100; i++) {
      try { const r = await fetch(`http://127.0.0.1:${port}/json/version`); if (r.ok) { ver = await r.json(); break; } } catch { }
      await sleep(150);
    }
    ws = new WebSocket(ver.webSocketDebuggerUrl);
    await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
    ws.addEventListener("message", (ev) => {
      const m = JSON.parse(ev.data);
      if (m.id && pending.has(m.id)) { const p = pending.get(m.id); pending.delete(m.id); m.error ? p.rej(new Error(JSON.stringify(m.error))) : p.res(m.result); }
    });
    const { targetId } = await send("Target.createTarget", { url: "file:///" + INDEX_HTML.replace(/\\/g, "/") });
    sid = (await send("Target.attachToTarget", { targetId, flatten: true })).sessionId;
    await send("Runtime.enable", {}, sid);
    await send("Page.enable", {}, sid);
    await send("Emulation.setDeviceMetricsOverride", { width: W, height: H, deviceScaleFactor: 1, mobile: false }, sid);
    const ev = async (e) => (await send("Runtime.evaluate", { expression: e, returnByValue: true, awaitPromise: true }, sid))?.result?.value;

    for (let i = 0; i < 100; i++) { await sleep(250); if (await ev("!!(window.graph && window.createComponentAt && window.applyWireIronRules)")) break; }

    // ── 0) 配置必须符合铁律 ──
    const cfg = await ev(`(function(){
      var o = graph.options;
      return { iron: window.WIRE_IRON_RULES, edgeMovable: o.interacting.edgeMovable,
               arrowheadMovable: o.interacting.arrowheadMovable,
               allowNode: o.connecting.allowNode, allowEdge: o.connecting.allowEdge };
    })()`);
    info(`配置：${JSON.stringify(cfg)}`);
    ok("★ 铁律开关默认开启（window.WIRE_IRON_RULES）", cfg.iron === true, String(cfg.iron));
    ok("★ 铁律2：导线本体不可拖动（edgeMovable=false）", cfg.edgeMovable === false, String(cfg.edgeMovable));
    ok("★ 铁律2：导线端点不可拖动（arrowheadMovable=false）", cfg.arrowheadMovable === false, String(cfg.arrowheadMovable));
    ok("★ 铁律3：不允许连到元件体外框（allowNode=false）", cfg.allowNode === false, String(cfg.allowNode));
    ok("★ 铁律3：不允许连到导线中段（allowEdge=false）", cfg.allowEdge === false, String(cfg.allowEdge));

    // ── 场景：两个断路器，端口同 y（水平对齐）──
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(300);
    const scene = await ev(`
      (function () {
        var c = document.getElementById("container").getBoundingClientRect();
        var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
        var a = window.createComponentAt("Breaker_1P", Math.round(m.x) - 260, Math.round(m.y) - 120);
        var b = window.createComponentAt("Breaker_1P", Math.round(m.x) + 260, Math.round(m.y) - 120);
        if (!a || !b) return null;
        // 强制让两个"1 号口"同 y：按端口世界坐标对齐
        var pa = a.getPort("1"), pb = b.getPort("1");
        var ia = window.getPortWorldInfo(a, pa), ib = window.getPortWorldInfo(b, pb);
        b.setPosition(b.getPosition().x, b.getPosition().y + (ia.y - ib.y));
        return { a: a.id, b: b.id };
      })()`);
    if (!scene) { console.error("造元件失败"); process.exit(2); }
    await sleep(700);
    const pts = () => ev(`
      (function () {
        function pc(id, pid) {
          var cell = graph.getCellById(id);
          var v = graph.findViewByCell(cell);
          var g = v && v.container.querySelector('[port="' + pid + '"]');
          if (!g) return null;
          var r = g.getBoundingClientRect();
          return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
        }
        return { pa: pc("${scene.a}", "1"), pb: pc("${scene.b}", "1") };
      })()`);
    let p = await pts();

    async function press(x, y) { await send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 }, sid); }
    async function moveTo(x1, y1, x2, y2, steps) {
      for (let i = 1; i <= steps; i++) {
        await send("Input.dispatchMouseEvent", { type: "mouseMoved", x: Math.round(x1 + (x2 - x1) * i / steps), y: Math.round(y1 + (y2 - y1) * i / steps), button: "left", buttons: 1 }, sid);
        await sleep(18);
      }
    }
    async function release(x, y) { await send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 }, sid); await sleep(350); }

    // ── 1) 端口对齐 → 连成线，且必须是直线（0 折点）──
    await press(p.pa.x, p.pa.y);
    await moveTo(p.pa.x, p.pa.y, p.pb.x, p.pb.y, 18);
    await release(p.pb.x, p.pb.y);
    const e1 = await ev(`
      (function () {
        var es = graph.getEdges();
        if (!es.length) return { n: 0 };
        var e = es[0], sp = e.getSourcePoint(), tp = e.getTargetPoint();
        var v = graph.findViewByCell(e), L = 0;
        v.container.querySelectorAll("path").forEach(function (pth) { try { L = Math.max(L, pth.getTotalLength()); } catch (x) { } });
        return { n: es.length, verts: (e.getVertices() || []).length,
                 manh: Math.abs(tp.x - sp.x) + Math.abs(tp.y - sp.y), len: Math.round(L),
                 aligned: Math.abs(tp.x - sp.x) < 0.75 || Math.abs(tp.y - sp.y) < 0.75 };
      })()`);
    info(`对齐端口连线：${JSON.stringify(e1)}`);
    ok("★ 铁律3：端口对齐可正常成线", e1.n === 1, `edges=${e1.n}`);
    ok("★ 铁律2：导线是直线（0 折点，渲染长度≈曼哈顿距离）",
      e1.verts === 0 && Math.abs(e1.len - e1.manh) <= 2, `verts=${e1.verts} len=${e1.len} manh=${e1.manh}`);

    // ── 2) 拖动元件本体到"两个方向都不对齐"→ 导线必须自动删除 ──
    const before = await ev("graph.getEdges().length");
    await ev(`
      (function () {
        var b = graph.getCellById("${scene.b}");
        var p = b.getPosition();
        b.setPosition(Math.round(p.x + 70), Math.round(p.y + 70));   // dx、dy 同时变化
        return 1;
      })()`);
    await sleep(700);
    const after = await ev("graph.getEdges().length");
    const diag = await ev(`
      (function () {
        return graph.getEdges().map(function (e) {
          var sp = e.getSourcePoint(), tp = e.getTargetPoint();
          return { dx: Math.round(Math.abs(tp.x - sp.x)), dy: Math.round(Math.abs(tp.y - sp.y)), verts: (e.getVertices() || []).length };
        });
      })()`);
    info(`移动元件后：${before} → ${after} 条导线，剩余=${JSON.stringify(diag)}`);
    ok("★ 铁律1：端口两个方向都不对齐时，导线必须自动删除", before === 1 && after === 0, `${before}→${after}`);
    ok("★ 铁律1：不允许残留斜线/折线导线", Array.isArray(diag) && diag.every((d) => d.dx <= 0.75 || d.dy <= 0.75), JSON.stringify(diag));

    // ── 2b) 铁律3/1：端口不对齐时**不允许连接**（拖过去也不成线）──
    {
      const pp = await pts();
      await press(pp.pa.x, pp.pa.y);
      await moveTo(pp.pa.x, pp.pa.y, pp.pb.x, pp.pb.y, 16);
      await release(pp.pb.x, pp.pb.y);
      const n = await ev("graph.getEdges().length");
      info(`端口不对齐时拖动连接：成线 ${n} 条（必须为 0）`);
      ok("★ 铁律3：端口不对齐时不允许成线（从源头禁止斜线/绕行导线）", n === 0, `edges=${n}`);
    }

    // ── 3) 重新对齐 → 还能正常连（功能没被改坏）──
    await ev(`
      (function () {
        var b = graph.getCellById("${scene.b}");
        var p = b.getPosition();
        b.setPosition(Math.round(p.x - 70), Math.round(p.y - 70));
        return 1;
      })()`);
    await sleep(500);
    p = await pts();
    await press(p.pa.x, p.pa.y);
    await moveTo(p.pa.x, p.pa.y, p.pb.x, p.pb.y, 18);
    await release(p.pb.x, p.pb.y);
    const again = await ev("graph.getEdges().length");
    ok("★ 对齐后可以重新成线（铁律没有把连线功能改坏）", again === 1, `edges=${again}`);

    // ── 4) 铁律2：拖动导线本体不得移动它 / 不得新增折点 ──
    const mid = await ev(`
      (function () {
        var e = graph.getEdges()[0];
        if (!e) return null;
        var v = graph.findViewByCell(e);
        var best = null, bl = -1;
        v.container.querySelectorAll("path").forEach(function (pth) { var L = 0; try { L = pth.getTotalLength(); } catch (x) { } if (L > bl) { bl = L; best = pth; } });
        if (!best || bl <= 0) return null;
        var pt = best.getPointAtLength(bl / 2);
        var m = e.getView ? null : null;
        var ctm = best.getScreenCTM();
        var sp = e.getSourcePoint(), tp = e.getTargetPoint();
        return { x: Math.round(pt.x * ctm.a + pt.y * ctm.c + ctm.e), y: Math.round(pt.x * ctm.b + pt.y * ctm.d + ctm.f),
                 src: [Math.round(sp.x), Math.round(sp.y)], tgt: [Math.round(tp.x), Math.round(tp.y)] };
      })()`);
    if (mid) {
      await press(mid.x, mid.y);
      await moveTo(mid.x, mid.y, mid.x + 80, mid.y + 60, 12);
      await release(mid.x + 80, mid.y + 60);
      const moved = await ev(`
        (function () {
          var e = graph.getEdges()[0];
          if (!e) return { gone: true };
          var sp = e.getSourcePoint(), tp = e.getTargetPoint();
          return { src: [Math.round(sp.x), Math.round(sp.y)], tgt: [Math.round(tp.x), Math.round(tp.y)],
                   verts: (e.getVertices() || []).length };
        })()`);
      info(`拖动导线本体后：${JSON.stringify(moved)}（拖前 src=${JSON.stringify(mid.src)} tgt=${JSON.stringify(mid.tgt)}）`);
      ok("★ 铁律2：拖动导线本体不得改变它的位置/不得产生折点",
        moved.gone !== true && moved.verts === 0 &&
        JSON.stringify(moved.src) === JSON.stringify(mid.src) && JSON.stringify(moved.tgt) === JSON.stringify(mid.tgt),
        JSON.stringify(moved));
    }

    // ── 5) 系统电缆连接图：端口不对齐也必须能连成"弯折电缆"（2026-10-18 范围修正）──
    //    用户报障原话："系统电缆图中端口无法对齐，导线必须弯折"。
    //    铁律①/②只约束电气原理图；系统图（CURRENT_SHEET_KIND === "system"）的
    //    电缆天然不对齐，必须允许正交弯折（manhattan + 固化拐点）：连得上、
    //    移动设备不删线、拐点不清除、手柄可调走向；切回原理图铁律立即恢复。
    {
      await ev(`window.setSheetKind("system")`);
      await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
      await sleep(300);
      const sys = await ev(`
        (function () {
          var c = document.getElementById("container").getBoundingClientRect();
          var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
          var a = window.createComponentAt("Sys_Cabinet", Math.round(m.x) - 300, Math.round(m.y) - 150);
          var b = window.createComponentAt("Sys_Cabinet", Math.round(m.x) + 60, Math.round(m.y) + 60);
          if (!a || !b) return null;
          return { a: a.id, b: b.id };
        })()`);
      if (!sys) { console.error("造系统符号失败"); process.exit(2); }
      await sleep(600);
      // 左柜右口 C8 → 右柜左口 C7（刻意两个方向都不对齐）
      const spts = () => ev(`
        (function () {
          function pc(id, pid) {
            var cell = graph.getCellById(id);
            var v = graph.findViewByCell(cell);
            var g = v && v.container.querySelector('[port="' + pid + '"]');
            if (!g) return null;
            var r = g.getBoundingClientRect();
            return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
          }
          return { pa: pc("${sys.a}", "C8"), pb: pc("${sys.b}", "C7") };
        })()`);
      const sp0 = await spts();
      if (!sp0.pa || !sp0.pb) { console.error("取不到系统符号电缆口"); process.exit(2); }
      info(`系统图电缆口：C8=${JSON.stringify(sp0.pa)} C7=${JSON.stringify(sp0.pb)}（刻意不对齐）`);

      // 5a) 不对齐也能连成线（连接闸门在系统图豁免）
      await press(sp0.pa.x, sp0.pa.y);
      await moveTo(sp0.pa.x, sp0.pa.y, sp0.pb.x, sp0.pb.y, 20);
      await release(sp0.pb.x, sp0.pb.y);
      const s1 = await ev(`
        (function () {
          var es = graph.getEdges();
          if (!es.length) return { n: 0 };
          var e = es[es.length - 1], sp = e.getSourcePoint(), tp = e.getTargetPoint();
          var v = graph.findViewByCell(e), L = 0;
          v.container.querySelectorAll("path").forEach(function (pth) { try { L = Math.max(L, pth.getTotalLength()); } catch (x) { } });
          var manh = Math.abs(tp.x - sp.x) + Math.abs(tp.y - sp.y);
          return { n: es.length, verts: (e.getVertices() || []).length,
                   dx: Math.round(Math.abs(tp.x - sp.x)), dy: Math.round(Math.abs(tp.y - sp.y)),
                   manh: Math.round(manh), len: Math.round(L) };
        })()`);
      info(`系统图不对齐连线：${JSON.stringify(s1)}`);
      ok("★ 系统图：端口不对齐也允许连接（电缆必须能弯折）", s1.n === 1, `edges=${s1.n}`);
      ok("★ 系统图：电缆走正交折线（渲染长度≈曼哈顿距离，无斜线）",
        s1.n === 1 && s1.dx > 0.75 && s1.dy > 0.75 && Math.abs(s1.len - s1.manh) <= 2,
        `dx=${s1.dx} dy=${s1.dy} len=${s1.len} manh=${s1.manh}`);
      ok("★ 系统图：折角已固化为显式拐点（可见可拖）", s1.n === 1 && s1.verts >= 1, `verts=${s1.verts}`);

      // 5b) 移动设备 → 电缆不删、折角不清（铁律①/②在系统图豁免）
      const s2before = await ev("graph.getEdges().length");
      await ev(`
        (function () {
          var b = graph.getCellById("${sys.b}");
          var p = b.getPosition();
          b.setPosition(Math.round(p.x + 70), Math.round(p.y + 70));   // dx、dy 同时变化
          return 1;
        })()`);
      await sleep(800);
      const s2 = await ev(`
        (function () {
          var es = graph.getEdges();
          if (!es.length) return { n: 0 };
          var e = es[es.length - 1], sp = e.getSourcePoint(), tp = e.getTargetPoint();
          var v = graph.findViewByCell(e), L = 0;
          v.container.querySelectorAll("path").forEach(function (pth) { try { L = Math.max(L, pth.getTotalLength()); } catch (x) { } });
          var manh = Math.abs(tp.x - sp.x) + Math.abs(tp.y - sp.y);
          return { n: es.length, verts: (e.getVertices() || []).length, manh: Math.round(manh), len: Math.round(L),
                   dx: Math.round(Math.abs(tp.x - sp.x)), dy: Math.round(Math.abs(tp.y - sp.y)) };
        })()`);
      info(`系统图移动设备后：${s2before} → ${s2.n} 条导线，剩余=${JSON.stringify(s2)}`);
      ok("★ 系统图：端口不对齐的电缆，移动设备后不被删除（铁律①豁免）",
        s2before === 1 && s2.n === 1, `${s2before}→${s2.n}`);
      ok("★ 系统图：电缆折角保留且仍正交（铁律②豁免）",
        s2.n === 1 && s2.verts >= 1 && Math.abs(s2.len - s2.manh) <= 2,
        `verts=${s2.verts} len=${s2.len} manh=${s2.manh}`);

      // 5c) 选中电缆 → 拐点/线段手柄可挂（弯折走向可调）
      //   注意：X6 的 cell.getTools() 返回 {name, items} 归一化对象（无工具时为 undefined），
      //   不是数组 —— 手柄数要数 items（本工程 addTools([VERTEX, SEGMENT]) 应为 2）。
      const tools = await ev(`
        (function () {
          var e = graph.getEdges()[0];
          if (!e) return -1;
          var sel = graph.getPlugin("selection");
          if (sel && typeof sel.select === "function") sel.select(e);
          if (typeof e.getTools !== "function") return -1;
          var t = e.getTools();
          if (!t) return 0;
          return Array.isArray(t.items) ? t.items.length : 1;
        })()`);
      info(`系统图选中电缆后挂载的手柄数：${tools}`);
      ok("★ 系统图：选中电缆出现拐点/线段手柄（弯折走向可调）", tools >= 2, `tools=${tools}`);

      // 5d) 切回原理图 → 对齐铁律立即恢复（范围判据是动态的，没有写死）
      await ev(`window.setSheetKind("schematic")`);
      await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
      await sleep(300);
      const back = await ev(`
        (function () {
          var c = document.getElementById("container").getBoundingClientRect();
          var m = graph.clientToLocal({ x: Math.round(c.left + c.width / 2), y: Math.round(c.top + c.height / 2) });
          var a = window.createComponentAt("Breaker_1P", Math.round(m.x) - 260, Math.round(m.y) - 120);
          var b = window.createComponentAt("Breaker_1P", Math.round(m.x) + 260, Math.round(m.y) + 60);
          if (!a || !b) return null;
          return { a: a.id, b: b.id };
        })()`);
      if (back) {
        await sleep(600);
        const bp = await ev(`
          (function () {
            function pc(id, pid) {
              var cell = graph.getCellById(id);
              var v = graph.findViewByCell(cell);
              var g = v && v.container.querySelector('[port="' + pid + '"]');
              if (!g) return null;
              var r = g.getBoundingClientRect();
              return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
            }
            return { pa: pc("${back.a}", "1"), pb: pc("${back.b}", "1") };
          })()`);
        if (bp.pa && bp.pb) {
          await press(bp.pa.x, bp.pa.y);
          await moveTo(bp.pa.x, bp.pa.y, bp.pb.x, bp.pb.y, 16);
          await release(bp.pb.x, bp.pb.y);
          const bn = await ev("graph.getEdges().length");
          info(`切回原理图后端口不对齐拖动连接：成线 ${bn} 条（必须为 0）`);
          ok("★ 切回原理图：端口不对齐仍不允许连接（铁律恢复生效）", bn === 0, `edges=${bn}`);
        }
      }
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
