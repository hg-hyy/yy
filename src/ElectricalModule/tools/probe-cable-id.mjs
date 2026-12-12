#!/usr/bin/env node
// ====
// 「系统电缆图电缆标识」端到端探针（真实 index.html + 真实 CDP）
//
//   背景（2026-10-18 用户报障）：系统电缆图只有线号码（"W26"），没有电缆标识；
//   双击电缆 → 电缆定义编辑器能补上 "W26: 2*2*1.5mm² (电磁阀/报警信号)"，
//   但蓝图 / AI 生成的系统图不走这条交互路径 ⇒ 标识缺失。
//
//   本探针验证三条链路：
//     A) loadDiagram 水合：边带 cableSpec/cableUsage（无标签）→ 自动画出完整标识；
//     B) 水合不覆盖：标签已是一致标识时原样保留（含拖动位置）；
//     C) AI 落图：系统页 wireNumber "W1 5×10mm²" → 拆线号+规格挂标识（含 spec/usage 字段优先）。
//
//   用法：node probe-cable-id.mjs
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
  const profile = resolve(process.env.TEMP || "/tmp", "cableid-" + Date.now());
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

    for (let i = 0; i < 100; i++) { await sleep(250); if (await ev("!!(window.graph && window.loadDiagram && window.setEdgeCableSpec)")) break; }

    // 造两个同轴端口元件（原理图直连），边带电缆标识数据但**不给标签**
    const scene = await ev(`(function(){
      window.loadDiagram(JSON.stringify({ cells: [] }));
      var a = window.createComponentAt("Breaker_1P", 300, 300);
      var b = window.createComponentAt("Breaker_1P", 500, 300);
      if (!a || !b) return null;
      var pa = a.getPort("1"), pb = b.getPort("1");
      var ia = window.getPortWorldInfo(a, pa), ib = window.getPortWorldInfo(b, pb);
      b.setPosition(b.getPosition().x, b.getPosition().y + (ia.y - ib.y));
      return { a: a.id, b: b.id };
    })()`);
    if (!scene) { console.error("造元件失败"); process.exit(2); }
    await sleep(400);

    // ── A) 水合：data 带 cableSpec/cableUsage、无标签 → 加载后应画出完整标识 ──
    await ev(`(function(){
      var a = graph.getCellById("${scene.a}"), b = graph.getCellById("${scene.b}");
      var pa = a.getPort("1"), pb = b.getPort("1");
      var ia = window.getPortWorldInfo(a, pa), ib = window.getPortWorldInfo(b, pb);
      window.loadDiagram(JSON.stringify({ cells: [{
        shape: "edge", id: "wc1",
        source: { cell: "${scene.a}", port: "1" },
        target: { cell: "${scene.b}", port: "1" },
        data: { wireNumber: "W26", cableSpec: "2*2*1.5mm² (电磁阀/报警信号)",
                cableUsage: "电磁阀/报警信号", isIndustrialCable: true }
      }] }));
      return 1;
    })()`);
    await sleep(500);
    const rA = await ev(`(function(){
      var e = graph.getCellById("wc1");
      if (!e) return { found: false };
      var lbs = e.getLabels() || [];
      var t = (lbs[0] && lbs[0].attrs && lbs[0].attrs.label) ? String(lbs[0].attrs.label.text || "") : "";
      var d = e.getData() || {};
      return { found: true, text: t, pos: lbs[0] ? lbs[0].position : null,
               spec: d.cableSpec || "", usage: d.cableUsage || "" };
    })()`);
    info(`A 水合结果：${JSON.stringify(rA)}`);
    ok("★ A：边带 cableSpec/cableUsage 无水合标签时，loadDiagram 自动画出完整电缆标识",
      rA.found && rA.text === "W26: 2*2*1.5mm² (电磁阀/报警信号)", rA.text);

    // ── B) 不覆盖：标签已一致 + 用户拖过的位置 → 原样保留 ──
    await ev(`(function(){
      var e = graph.getCellById("wc1");
      var lbs = e.getLabels() || [];
      if (!lbs.length) return 0;
      lbs[0].position = { distance: 0.3, offset: { x: 42, y: -42 } };
      e.setLabels(lbs);
      return 1;
    })()`);
    await sleep(200);
    await ev(`window.loadDiagram(JSON.stringify({ cells: graph.toJSON().cells }))`);
    await sleep(500);
    const rB = await ev(`(function(){
      var e = graph.getCellById("wc1");
      if (!e) return { found: false };
      var lbs = e.getLabels() || [];
      var t = (lbs[0] && lbs[0].attrs && lbs[0].attrs.label) ? String(lbs[0].attrs.label.text || "") : "";
      var p = lbs[0] ? lbs[0].position : null;
      return { found: true, text: t, offset: p ? p.offset : null };
    })()`);
    info(`B 重载结果：${JSON.stringify(rB)}`);
    ok("★ B：标签已是一致标识时重载不重绘（文本不变）",
      rB.found && rB.text === "W26: 2*2*1.5mm² (电磁阀/报警信号)", rB.text);
    ok("★ B：用户拖过的标签位置不被水合重置",
      rB.offset && rB.offset.x === 42 && rB.offset.y === -42, JSON.stringify(rB.offset));

    // ── C) AI 落图：系统页 wireNumber "W1 5×10mm²" → 拆线号+规格挂标识 ──
    await ev(`window.setSheetKind("system")`);
    await ev(`window.loadDiagram(JSON.stringify({ cells: [] }))`);
    await sleep(200);
    const topoC = {
      nodes: [
        { id: "UPJB-01", type: "Sys_Cabinet", label: "公用电源接线箱" },
        { id: "GPDB", type: "Sys_Cabinet", label: "公用电源配电箱" },
        { id: "M-AC", type: "Sys_Motor", label: "空调机组 M" },
      ],
      edges: [
        { source: "UPJB-01", target: "GPDB", wireNumber: "W1 5×10mm²" },
        { source: "UPJB-01", target: "M-AC", wireNumber: "W2 3×4mm²",
          spec: "3*4mm² (空调动力)", usage: "空调动力" },
      ],
    };
    await ev(`window.applyAiGeneratedDiagram(${JSON.stringify(JSON.stringify(topoC))})`);
    await sleep(1200);
    const rC = await ev(`(function(){
      var res = [];
      graph.getEdges().forEach(function (e) {
        var lbs = e.getLabels() || [];
        var t = (lbs[0] && lbs[0].attrs && lbs[0].attrs.label) ? String(lbs[0].attrs.label.text || "") : "";
        res.push(t);
      });
      return res;
    })()`);
    info(`C AI 落图标签：${JSON.stringify(rC)}`);
    ok("★ C：AI 系统图 wireNumber 自动拆成「线号: 规格」标识（W1: 5×10mm²）",
      rC.length === 2 && rC[0] === "W1: 5×10mm²", JSON.stringify(rC[0]));
    ok("★ C：AI 输出 spec/usage 时挂完整标识（W2: 3*4mm² (空调动力)）",
      rC.length === 2 && rC[1] === "W2: 3*4mm² (空调动力)", JSON.stringify(rC[1]));

    // 收尾：切回原理图，避免影响同会话后续断言
    await ev(`window.setSheetKind("schematic")`);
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
