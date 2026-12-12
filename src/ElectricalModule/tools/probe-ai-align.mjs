#!/usr/bin/env node
// ====
// 「AI 语义拓扑 → 落图」端口对齐探针
//
//   AI 只输出 {nodes, edges}（**没有坐标**），落图由 applyAiGeneratedDiagram 用 Dagre 排版。
//   Dagre 只保证层级，不保证端口同轴 ⇒ 会生成 L 形/斜向导线，与"导线 4 大铁律"冲突。
//   本探针验证 3b 步的"端口对齐后处理"是否真的让每条导线两端端口同 x 或同 y。
//
//   ★ 适用范围（2026-10-18 范围修正）：对齐后处理/不对齐丢边**只对电气原理图生效**。
//     拓扑 C 专项验证系统电缆连接图：不对齐的电缆全部生成、拓扑布局不被为对齐而
//     平移扭曲、折角固化为显式拐点（差分口径：与"关铁律"跑同一拓扑的结果对比）。
//
//   用法：node probe-ai-align.mjs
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
  const profile = resolve(process.env.TEMP || "/tmp", "aialign-" + Date.now());
  const child = spawn(CANDIDATES.find((p) => existsSync(p)), [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", `--window-size=${W},${H}`,
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });
  let ws = null, sid = null;
  const pending = new Map();
  let seq = 0;
  const send = (method, params = {}, sessionId) => new Promise((res, rej) => {
    const id = ++seq; pending.set(id, { res, rej });
    ws.send(JSON.stringify({ id, method, params, ...(sessionId ? { sessionId } : {}) }));
  });
  try {
    let ver = null;
    for (let i = 0; i < 100; i++) { try { const r = await fetch(`http://127.0.0.1:${port}/json/version`); if (r.ok) { ver = await r.json(); break; } } catch { } await sleep(150); }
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

    for (let i = 0; i < 100; i++) { await sleep(250); if (await ev("!!(window.graph && window.applyAiGeneratedDiagram && window.WIRE_IRON_RULES !== undefined)")) break; }

    // ── 拓扑 A：4 个断路器串联（端口 1=上、2=下），典型 PLC 输出→线圈走向 ──
    const topoA = {
      nodes: [
        { id: "QF1", type: "Breaker_1P", label: "QF1" },
        { id: "KM1", type: "Breaker_1P", label: "KM1" },
        { id: "KA1", type: "Breaker_1P", label: "KA1" },
        { id: "HL1", type: "Breaker_1P", label: "HL1" },
      ],
      edges: [
        { source: "QF1", target: "KM1", sourcePort: "2", targetPort: "1", wireNumber: "A101" },
        { source: "KM1", target: "KA1", sourcePort: "2", targetPort: "1", wireNumber: "A102" },
        { source: "KA1", target: "HL1", sourcePort: "2", targetPort: "1", wireNumber: "A103" },
      ],
    };
    await ev(`window.applyAiGeneratedDiagram(${JSON.stringify(JSON.stringify(topoA))})`);
    await sleep(900);
    const rA = await ev(`
      (function () {
        var out = { edges: graph.getEdges().length, unaligned: [], verts: 0 };
        graph.getEdges().forEach(function (e) {
          var sp = e.getSourcePoint(), tp = e.getTargetPoint();
          var dx = Math.abs(tp.x - sp.x), dy = Math.abs(tp.y - sp.y);
          out.verts += (e.getVertices() || []).length;
          if (dx > 0.75 && dy > 0.75) out.unaligned.push([Math.round(dx), Math.round(dy)]);
        });
        return out;
      })()`);
    info(`拓扑 A（4 级串联）：成线 ${rA.edges} 条，折点 ${rA.verts}，未对齐 ${JSON.stringify(rA.unaligned)}`);
    ok("★ AI 落图：三条串联导线全部生成", rA.edges === 3, `edges=${rA.edges}`);
    ok("★ AI 落图：每条导线两端端口都同 x 或同 y（端口对齐后处理生效）", rA.unaligned.length === 0, JSON.stringify(rA.unaligned));
    ok("★ AI 落图：导线无折点（铁律 2）", rA.verts === 0, `verts=${rA.verts}`);

    // ── 拓扑 B：PLC 顶部 DI 口 → 断路器（100 宽 / 9 个端口，最容易错位）──
    const topoB = {
      nodes: [
        { id: "PLC1", type: "PLC_Input", label: "PLC1_DI" },
        { id: "KA2", type: "Breaker_1P", label: "KA2" },
      ],
      edges: [
        { source: "PLC1", target: "KA2", sourcePort: "DI3", targetPort: "1", wireNumber: "I0.3" },
      ],
    };
    await ev(`window.applyAiGeneratedDiagram(${JSON.stringify(JSON.stringify(topoB))})`);
    await sleep(900);
    const rB = await ev(`
      (function () {
        var e = graph.getEdges()[0];
        if (!e) return { edges: 0 };
        var sp = e.getSourcePoint(), tp = e.getTargetPoint();
        return { edges: 1, dx: Math.round(Math.abs(tp.x - sp.x)), dy: Math.round(Math.abs(tp.y - sp.y)) };
      })()`);
    info(`拓扑 B（PLC DI3 → 断路器）：${JSON.stringify(rB)}`);
    ok("★ AI 落图：PLC 顶部端口 → 元件也能对齐成线", rB.edges === 1 && (rB.dx <= 0.75 || rB.dy <= 0.75), JSON.stringify(rB));

    // ── 拓扑 C：系统电缆连接图（2026-10-18 范围修正）──
    //   用户报障："系统电缆图中端口无法对齐，导线必须弯折"。系统图的连线是电缆拓扑
    //   （两端是示意图符号、不指定端口），必须：① 不对齐的电缆全部生成（不丢边）；
    //   ② 拓扑布局不被"对齐后处理"平移扭曲；③ 折角固化为显式拐点。
    //   差分口径：同一拓扑在 system 图上跑一遍（铁律开），再在"关铁律"口径下跑一遍
    //   （WIRE_IRON_RULES=false 时对齐后处理/丢边本就不执行）—— 两者节点位置与
    //   边数必须一致，证明系统图口径确实整体豁免了对齐类铁律。
    const topoC = {
      nodes: [
        { id: "UPJB-01", type: "Sys_Cabinet", label: "公用电源接线箱" },
        { id: "GPDB", type: "Sys_Cabinet", label: "公用电源配电箱" },
        { id: "M-AC", type: "Sys_Motor", label: "空调机组 M" },
      ],
      edges: [
        { source: "UPJB-01", target: "GPDB", wireNumber: "W1 5×10mm²" },
        { source: "UPJB-01", target: "M-AC", wireNumber: "W2 3×4mm²" },
      ],
    };
    const snapshot = `
      (function () {
        var out = { nodes: [], edges: graph.getEdges().length, unaligned: 0, verts: 0, len: 0, manh: 0 };
        graph.getNodes().forEach(function (n) {
          var p = n.getPosition();
          out.nodes.push([Math.round(p.x), Math.round(p.y)]);
        });
        out.nodes.sort();
        graph.getEdges().forEach(function (e) {
          var sp = e.getSourcePoint(), tp = e.getTargetPoint();
          var dx = Math.abs(tp.x - sp.x), dy = Math.abs(tp.y - sp.y);
          out.verts += (e.getVertices() || []).length;
          out.manh += dx + dy;
          if (dx > 0.75 && dy > 0.75) out.unaligned += 1;
          var v = graph.findViewByCell(e), L = 0;
          if (v && v.container) v.container.querySelectorAll("path").forEach(function (pth) { try { L = Math.max(L, pth.getTotalLength()); } catch (x) { } });
          out.len += L;
        });
        return out;
      })()`;
    await ev(`window.setSheetKind("system")`);
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(200);
    await ev(`window.applyAiGeneratedDiagram(${JSON.stringify(JSON.stringify(topoC))})`);
    await sleep(1200);
    const rC = await ev(snapshot);
    info(`拓扑 C（系统图 · 铁律开）：节点 ${JSON.stringify(rC.nodes)}，边 ${rC.edges}（不对齐 ${rC.unaligned}），折点 ${rC.verts}，len=${Math.round(rC.len)} manh=${Math.round(rC.manh)}`);

    // 同一拓扑再跑一遍（关铁律口径 = 对齐后处理/丢边都不执行）作差分基准
    await ev(`window.setSheetKind("system")`);
    await ev(`window.WIRE_IRON_RULES = false`);
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(200);
    await ev(`window.applyAiGeneratedDiagram(${JSON.stringify(JSON.stringify(topoC))})`);
    await sleep(1200);
    const rC0 = await ev(snapshot);
    await ev(`window.WIRE_IRON_RULES = true`);
    info(`拓扑 C（系统图 · 铁律关）：节点 ${JSON.stringify(rC0.nodes)}，边 ${rC0.edges}（不对齐 ${rC0.unaligned}），折点 ${rC0.verts}`);

    ok("★ 系统图 AI 落图：不对齐的电缆全部生成（不丢边）",
      rC.edges === 2 && rC.unaligned === 2, `edges=${rC.edges} unaligned=${rC.unaligned}`);
    ok("★ 系统图 AI 落图：拓扑布局不被对齐后处理平移扭曲（与关铁律口径逐点一致）",
      JSON.stringify(rC.nodes) === JSON.stringify(rC0.nodes),
      `ironOn=${JSON.stringify(rC.nodes)} ironOff=${JSON.stringify(rC0.nodes)}`);
    ok("★ 系统图 AI 落图：折角固化为显式拐点（电缆弯折可控）",
      rC.verts >= 2, `verts=${rC.verts}`);
    ok("★ 系统图 AI 落图：电缆走正交折线（无斜线，渲染长度≈曼哈顿距离）",
      rC.len > 0 && Math.abs(rC.len - rC.manh) <= Math.max(4, rC.manh * 0.06),
      `len=${Math.round(rC.len)} manh=${Math.round(rC.manh)}`);
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    for (let k = 0; k < 10; k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
  }
  console.log(out.join("\n"));
  console.log("");
  console.log(fail === 0 ? `全部通过 ✔  (pass=${pass}, fail=${fail})` : `${fail} 项失败 ✘  (pass=${pass})`);
  process.exit(fail === 0 ? 0 : 1);
}

main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
