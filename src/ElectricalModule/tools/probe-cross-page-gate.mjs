// 回归：跨页失电（QF0 在别页分闸）+ 断路器分闸复位运行态
import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import net from "node:net";

import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { listProjects } from "./probe-project.mjs";
const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
// 本探针绑定了"总电源分配页 + qf0"的演示布局；工程被改名/重画后直接 SKIP，
// 避免 ENOENT / 空指针假红（真正的语义回归在 probe-supply-group-24v / probe-power-chain）。
const proj = listProjects().map((x) => x.proj).find((p) =>
  (p.Pages || []).some((pg) => String(pg.Title).includes("总电源分配") && String(pg.JsonContent || "").includes('"id":"qf0"')));
if (!proj) { console.log("SKIP：当前工作区没有「总电源分配 + qf0」的布局，跳过跨页门控探针"); process.exit(0); }
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const pageOf = (kw) => (proj.Pages || []).find((p) => String(p.Title).includes(kw));

class Cdp {
  constructor(ws) { this.ws = ws; this.id = 0; this.p = new Map();
    ws.addEventListener("message", (ev) => { const m = JSON.parse(ev.data);
      if (m.id && this.p.has(m.id)) { const { resolve, reject } = this.p.get(m.id); this.p.delete(m.id);
        m.error ? reject(new Error(JSON.stringify(m.error))) : resolve(m.result); } }); }
  send(method, params = {}, sessionId) { const id = ++this.id; const o = { id, method, params };
    if (sessionId) o.sessionId = sessionId;
    return new Promise((resolve, reject) => { this.p.set(id, { resolve, reject }); this.ws.send(JSON.stringify(o)); }); }
}
const freePort = () => new Promise((res, rej) => { const s = net.createServer(); s.unref(); s.on("error", rej);
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); }); });

let pass = 0, fail = 0;
const ok = (c, m, d) => { if (c) { pass++; console.log(`  ✓ ${m}`); } else { fail++; console.log(`  ✗ ${m}${d ? "  —— " + d : ""}`); } };

const browser = ["C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", "C:/Program Files/Google/Chrome/Application/chrome.exe"].find((p) => existsSync(p));
const port = await freePort();
const child = spawn(browser, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
  "--user-data-dir=C:/Users/hg-hy/AppData/Local/Temp/gate-" + Date.now(), "--remote-debugging-port=" + port, "about:blank"], { stdio: "ignore" });

try {
  await sleep(900);
  const list = await (await fetch("http://127.0.0.1:" + port + "/json/list")).json();
  const ws = new WebSocket(list.find((x) => x.type === "page").webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
  const cdp = new Cdp(ws);
  const { targetId } = await cdp.send("Target.createTarget", { url: "file:///" + INDEX.replace(/\\/g, "/") });
  const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
  await cdp.send("Runtime.enable", {}, sessionId);
  const ev = async (e) => { const r = await cdp.send("Runtime.evaluate", { expression: e, returnByValue: true, awaitPromise: true }, sessionId);
    if (r?.exceptionDetails) console.error("[异常]", (r.exceptionDetails.exception?.description || "").slice(0, 200));
    return r?.result?.value; };
  for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }

  const load = async (pg) => {
    await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
    await sleep(900);
    await ev("window.setRunMode(true); window.__plcLive = true; true");
    await sleep(250);
  };
  const liveCount = () => ev(`(() => { const g = window.graph;
      const has = (c, k) => { const v = g.findViewByCell(c); return !!(v && v.container && String(v.container.getAttribute("class")||"").includes(k)); };
      return { nodes: g.getNodes().filter(n => has(n, "cell-live-energized")).length,
               edges: g.getEdges().filter(e => has(e, "wire-live")).length }; })()`);
  const nodeLit = (id) => ev(`(() => { const c = graph.getCellById(${JSON.stringify(id)}); if(!c) return null;
      const v = graph.findViewByCell(c); return !!(v && v.container && String(v.container.getAttribute("class")||"").includes("cell-live-energized")); })()`);

  console.log("【A】QF0 分闸 ⇒ 下游页必须全灭");
  await load(pageOf("总电源分配"));
  await ev("window.setSwitchClosed('qf0', false); true");
  await sleep(400);
  const gated = await ev("JSON.stringify((window.__switchGates && Object.values(window.__switchGates)[0] || {}).potentials || [])");
  console.log("   分闸学到门控电位:", gated);
  const gl = JSON.parse(gated || "[]");
  ok(gl.length > 0, "分闸时能收集到下游电位名", gated);

  // 模拟宿主下发（DLL 部署后由宿主自动做，这里直接调）
  await ev(`window.__applyGatedPots(${JSON.stringify(gl)}); true`);
  await sleep(200);

  await load(pageOf("24V电源分配"));
  let c = await liveCount();
  console.log(`   第8页 24V电源分配：元件 ${c.nodes} / 导线 ${c.edges}`);
  ok(c.nodes === 0 && c.edges === 0, "第 8 页不因看不到 QF0 而误判有电", JSON.stringify(c));

  await load(pageOf("电机控制"));
  c = await liveCount();
  console.log(`   第9页 电机控制：元件 ${c.nodes} / 导线 ${c.edges}`);
  ok(c.nodes === 0 && c.edges === 0, "第 9 页同样全灭", JSON.stringify(c));

  console.log("\n【B】QF0 合闸 + QF1 分闸 ⇒ 主回路灭、反馈触点那段灭、停止按钮段仍亮（电气上正确）");
  await load(pageOf("总电源分配"));
  await ev("window.setSwitchClosed('qf0', true); true");
  await ev("window.__applyGatedPots([]); true");
  await sleep(300);
  await load(pageOf("电机控制"));
  await ev("window.setSwitchClosed('qf1', true); true");
  await sleep(300);
  await ev(`window.applyPlcSignals([{id:"sb2",active:true},{id:"km1",active:true}]); true`);
  await sleep(350);
  c = await liveCount();
  console.log(`   QF1 合闸 + 运行：元件 ${c.nodes} / 导线 ${c.edges}`);
  ok(c.nodes > 0, "合闸后主回路点亮");

  await ev("window.setSwitchClosed('qf1', false); true");
  await sleep(450);
  const km = await ev("window.__manual.kmOn");
  const fb = await nodeLit("d7faf981-9356-4eb5-b865-67b50c1234ab");
  const di2 = await nodeLit("di2");
  const coil = await nodeLit("km1c");
  console.log(`   QF1 分闸：kmOn=${km} 线圈=${coil} 反馈触点=${fb} DI2=${di2}`);
  ok(km === false, "断路器分闸 ⇒ 运行态复位（kmOn=false）", `kmOn=${km}`);
  ok(coil === false, "线圈熄灭");
  ok(fb === false, "KM1 反馈触点那段随之熄灭");
  ok(di2 === true, "停止按钮→DI2 仍亮（+24V 独立于 QF1，电气正确）");

  console.log(""); console.log(`合计：${pass} PASS / ${fail} FAIL`);
} finally { child.kill(); }
