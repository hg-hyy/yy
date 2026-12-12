/**
 * 真实浏览器回归：电源链失电传播 + 信号着色遵守通断 + 输出模块按负载点亮
 *
 * 覆盖用户 2026-10-26 四条报障（图纸：PLC控制电机起保停2）
 *   ① QF0 分闸后「24V 电源分配」「电机控制」仍高亮，而 QF1 上口导线却不亮（前后矛盾）
 *   ③ PLC 输出 1 时 DQ 模块一直不高亮
 *   ④ SB1（未按下）下端导线一直高亮
 *
 * 用法：node probe-power-chain.mjs
 */
import { spawn } from "node:child_process";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import net from "node:net";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const BIN = "C:/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0";
/**
 * ★ 2026-10-26：工程目录会被改名（...2 → 无后缀）。按内容选：三页齐全
 * （总电源分配 / 24V电源分配 / 电机控制）且含 QF/FR/KM 者，取最新修改的一个。
 */
const PROJ_ROOT = BIN + "/TestStudio/ElectricalProjects";
function resolveProj() {
  if (process.env.PROJ_PATH) return process.env.PROJ_PATH;
  const hits = [];
  try {
    for (const dir of readdirSync(PROJ_ROOT, { withFileTypes: true })) {
      if (!dir.isDirectory()) continue;
      const full = PROJ_ROOT + "/" + dir.name;
      for (const f of readdirSync(full)) {
        if (!f.endsWith(".elecproj")) continue;
        const p = full + "/" + f;
        let proj; try { proj = JSON.parse(readFileSync(p, "utf8")); } catch { continue; }
        const titles = (proj.Pages || []).map((pg) => String(pg.Title || ""));
        if (!titles.some((t) => t.includes("总电源分配"))) continue;
        if (!titles.some((t) => t.includes("24V"))) continue;
        if (!titles.some((t) => t.includes("电机控制"))) continue;
        hits.push(p);
      }
    }
  } catch { }
  return hits[0] || "";
}
const PROJ = resolveProj();
const INDEX = "file:///C:/TestStudio/src/TestStudio/wwwroot/Electrical/index.html";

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
    const p = { id, method, params };
    if (sessionId) p.sessionId = sessionId;
    return new Promise((resolve, reject) => { this.pending.set(id, { resolve, reject }); this.ws.send(JSON.stringify(p)); });
  }
}
const freePort = () => new Promise((res, rej) => {
  const s = net.createServer(); s.unref(); s.on("error", rej);
  s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
});

let pass = 0, fail = 0;
const ok = (name, cond, detail) => {
  if (cond) { pass++; console.log(`  ✓ ${name}`); }
  else { fail++; console.log(`  ✗ ${name}${detail ? "  → " + detail : ""}`); }
};

if (!existsSync(PROJ)) {
  console.log("（跳过：工程 PLC控制电机起保停2 不存在）");
  console.log(`合计：0 PASS / 0 FAIL`);
  process.exit(0);
}
const proj = JSON.parse(readFileSync(PROJ, "utf8"));
const pageOf = (key) => (proj.Pages || []).find((p) => String(p.Title).includes(key));
const pages = { main: pageOf("总电源分配"), v24: pageOf("24V电源分配"), motor: pageOf("电机控制") };
if (!pages.main || !pages.v24 || !pages.motor) {
  console.log("（跳过：工程缺少 总电源分配 / 24V电源分配 / 电机控制 页）");
  console.log(`合计：0 PASS / 0 FAIL`);
  process.exit(0);
}

const browser = ["C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", "C:/Program Files/Google/Chrome/Application/chrome.exe"].find((p) => existsSync(p));
const port = await freePort();
const child = spawn(browser, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
  "--user-data-dir=C:/Users/hg-hy/AppData/Local/Temp/pwc-" + Date.now(),
  "--remote-debugging-port=" + port, "about:blank"], { stdio: "ignore" });

try {
  await sleep(1000);
  const list = await (await fetch("http://127.0.0.1:" + port + "/json/list")).json();
  const t = list.find((x) => x.type === "page");
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.addEventListener("open", res, { once: true }); ws.addEventListener("error", rej, { once: true }); });
  const cdp = new Cdp(ws);
  const { targetId } = await cdp.send("Target.createTarget", { url: INDEX });
  const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
  await cdp.send("Runtime.enable", {}, sessionId);
  const ev = async (expr) => {
    const r = await cdp.send("Runtime.evaluate", { expression: expr, returnByValue: true, awaitPromise: true }, sessionId);
    if (r?.exceptionDetails) console.error("[异常]", (r.exceptionDetails.exception?.description || "").slice(0, 240));
    return r?.result?.value;
  };
  for (let i = 0; i < 200; i++) { await sleep(300); if (await ev("!!(window.graph && window.loadDiagram)")) break; }

  const load = async (pg) => {
    await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
    await sleep(900);
    // 模拟宿主切页后的动作：恢复模式/在线标志 + 触发一次重绘
    await ev("window.setRunMode(true); window.__plcLive = true; window.applyManualState(); true");
    await sleep(300);
  };
  const liveCount = () => ev(`(() => {
    const g = window.graph;
    const lit = (c) => { const v = g.findViewByCell(c); return !!(v && v.container && String(v.container.getAttribute("class")||"").includes("cell-live-energized")); };
    const wl = (e) => { const v = g.findViewByCell(e); return !!(v && v.container && String(v.container.getAttribute("class")||"").includes("wire-live")); };
    return {
      nodes: (g.getNodes()||[]).filter(lit).length,
      edges: (g.getEdges()||[]).filter(wl).length,
    };
  })()`);
  const wireLive = (num) => ev(`(() => {
    const g = window.graph;
    const e = (g.getEdges()||[]).find(x => (x.getData()||{}).wireNumber === ${JSON.stringify(num)});
    if (!e) return null;
    const v = g.findViewByCell(e);
    return !!(v && v.container && String(v.container.getAttribute("class")||"").includes("wire-live"));
  })()`);
  const nodeLive = (id) => ev(`(() => {
    const g = window.graph;
    const n = g.getCellById(${JSON.stringify(id)});
    if (!n) return null;
    const v = g.findViewByCell(n);
    return !!(v && v.container && String(v.container.getAttribute("class")||"").includes("cell-live-energized"));
  })()`);

  // 宿主开机下发的电源链分组（与 C# PushSupplyGroupsAsync 的产出一致）
  const groups = [["L1", "N", "+24V", "0V"]];
  const definedPots = ["L1", "L2", "L3", "+24V", "0V"];
  const pushGroups = (gp, pots) => ev(`window.__applySupplyGroups(${JSON.stringify(gp)}, ${JSON.stringify(pots)}); true`);

  console.log("A. QF0 分闸 ⇒ 全站失电（用户报障①）");
  await load(pages.main);
  await pushGroups(groups, definedPots);
  await ev("window.setRunMode(true); window.__plcLive = true; true");
  await ev('window.setSwitchClosed("qf0", false); true');
  await sleep(350);
  // ★ 用户定版（2026-10-26 21:40）：QF0 底部(PDP L1/L2/L3 侧) = 进线，上部(→U7/U8/U9) = 输出
  //   分闸后：进线侧保持高亮，**上部（输出）取消高亮**，QF0 本身不亮
  // ★ 2026-10-27：图纸改版后旧位号（A109/A101/pdpL1）已不存在 ⇒ 断言改成**按数据找**，
  //   否则永远 null（假红）。判据：L1 电位的导线里至少有一根仍 wire-live；L1 电位图元仍亮。
  const inlet = await ev(`(() => {
    const g = window.graph;
    const wl = (e) => { const v = g.findViewByCell(e); return !!(v && v.container && /wire-live/.test(String(v.container.getAttribute("class")||""))); };
    const l1 = (g.getEdges()||[]).filter(e => String((e.getData()||{}).potential||"").toUpperCase() === "L1");
    const l1n = (g.getNodes()||[]).find(n => /^Potential_(Definition|Connection)_Point$/.test(String((n.getData()||{}).symbolType||""))
                                          && String((n.getData()||{}).label||"").toUpperCase() === "L1");
    const nv = l1n ? g.findViewByCell(l1n) : null;
    return { wires: l1.length, live: l1.filter(wl).length,
             potNode: !!l1n, potLive: !!(nv && nv.container && /cell-live-energized/.test(String(nv.container.getAttribute("class")||""))) };
  })()`);
  ok("QF0 分闸：进线侧（电位连接点 → QF0）L1 导线仍带电",
      inlet.wires > 0 && inlet.live > 0, JSON.stringify(inlet));
  ok("QF0 分闸：进线侧电位图元 L1 仍高亮", inlet.potNode && inlet.potLive, JSON.stringify(inlet));
  ok("QF0 分闸：**上部输出侧**导线（A101）取消高亮", (await wireLive("A101")) === false, `A101=${await wireLive("A101")}`);
  ok("QF0 分闸：QF0 自身不高亮", (await nodeLive("qf0")) === false, `qf0=${await nodeLive("qf0")}`);
  await load(pages.v24);
  await ev("window.setRunMode(true); window.__plcLive = true; true");
  await sleep(350);
  let c = await liveCount();
  console.log(`   24V 电源分配：点亮元件 ${c.nodes} / 带电导线 ${c.edges}`);
  ok("QF0 分闸后「24V 电源分配」不再高亮", c.nodes === 0 && c.edges === 0, `nodes=${c.nodes} edges=${c.edges}`);

  await load(pages.motor);
  await ev("window.setRunMode(true); window.__plcLive = true; true");
  await sleep(350);
  c = await liveCount();
  const cLoads = await ev(`(() => {
    const g = window.graph;
    const bad = [];
    g.getNodes().forEach(n => {
      const v = g.findViewByCell(n);
      if (!(v && v.container && /cell-live-energized/.test(String(v.container.getAttribute("class")||"")))) return;
      const t = String((n.getData()||{}).symbolType||"");
      if (/Motor|Coil|Lamp|Light|HL_/i.test(t)) bad.push(t);
    });
    return bad;
  })()`);
  console.log(`   电机控制：点亮元件 ${c.nodes} / 带电导线 ${c.edges} / 点亮的负载 ${JSON.stringify(cLoads)}`);
  ok("QF0 分闸后「电机控制」无电流（无导线带电、无负载点亮）",
      c.edges === 0 && (cLoads || []).length === 0, `edges=${c.edges} loads=${JSON.stringify(cLoads)}`);

  console.log("B. QF0 合闸 ⇒ 恢复送电（跨页一致）");
  await load(pages.main);
  await pushGroups(groups, definedPots);
  await ev("window.setRunMode(true); window.__plcLive = true; window.setSwitchClosed('qf0', true); true");
  await sleep(300);
  await load(pages.v24);
  await ev("window.setRunMode(true); window.__plcLive = true; true");
  await sleep(350);
  c = await liveCount();
  console.log(`   24V 电源分配：点亮元件 ${c.nodes} / 带电导线 ${c.edges}`);
  ok("QF0 合闸后「24V 电源分配」恢复带电", c.nodes > 0 && c.edges > 0, `nodes=${c.nodes} edges=${c.edges}`);

  console.log("C. 电机控制页：信号着色遵守通断（用户报障④）＋ 输出模块跟随负载（用户报障③）");
  await load(pages.motor);
  await pushGroups(groups, definedPots);
  await ev("window.setRunMode(true); window.__plcLive = true; window.setSwitchClosed('qf1', true); true");
  await sleep(400);
  await ev(`window.applyPlcSignals([{id:"sb2",active:true},{id:"km1",active:true},{id:"sb1",active:false}]); true`);
  await sleep(450);
  ok("SB1 未按下时，其下端到 DI 的导线（A113）不亮", (await wireLive("A113")) === false, `A113=${await wireLive("A113")}`);
  ok("SB2（常闭未按下）到 DI2 的导线（A114）亮", (await wireLive("A114")) === true);
  ok("PLC 输出 1（线圈得电）时 DQ 模块点亮", (await nodeLive("dq1")) === true, `dq1=${await nodeLive("dq1")}`);
  ok("DI2 输入模块点亮（SB2 常闭位=1）", (await nodeLive("di2")) === true);
  ok("DI1 输入模块不亮（SB1 未按下）", (await nodeLive("di1")) === false);

  await ev('window.pressButton("sb1", true); true');
  await sleep(200);
  ok("按下 SB1 ⇒ 其下端导线（A113）导通点亮", (await wireLive("A113")) === true);
  ok("按下 SB1 ⇒ DI1 输入模块点亮", (await nodeLive("di1")) === true);
  ok("按下 SB1 ⇒ 线圈得电、DQ 保持点亮", (await nodeLive("km1c")) === true && (await nodeLive("dq1")) === true);
  // ★ 用户报障（2026-10-26 21:52）：热继电器的辅助触点没有高亮
  ok("热继常闭辅助触点 FR1(frnc) 随电流流过而高亮", (await nodeLive("frnc")) === true, `frnc=${await nodeLive("frnc")}`);
  ok("输出支路导线 dq1→FR1→线圈（A109/A115）带电",
    (await wireLive("A109")) === true && (await wireLive("A115")) === true,
    `A109=${await wireLive("A109")} A115=${await wireLive("A115")}`);

  await sleep(400);
  await ev(`window.applyPlcSignals([{id:"sb1",active:false}]); true`);
  await sleep(350);
  ok("松开 SB1（点动结束）⇒ 下端导线恢复不亮", (await wireLive("A113")) === false);
  ok("松开 SB1 ⇒ 自保持仍在（线圈/输出模块保持点亮）", (await nodeLive("km1c")) === true && (await nodeLive("dq1")) === true);

  await ev('window.pressButton("sb2", true); true');
  await sleep(350);
  ok("按 SB2（停止）⇒ 停机：线圈与输出模块熄灭", (await nodeLive("km1c")) === false && (await nodeLive("dq1")) === false,
    `coil=${await nodeLive("km1c")} dq=${await nodeLive("dq1")}`);

  console.log("D. QF0 分闸后，PLC 仍在推位（km1=1 / sb2=1）⇒ 画布不得被点亮（用户报障②）");
  await load(pages.main);
  await pushGroups(groups, definedPots);
  await ev("window.setRunMode(true); window.__plcLive = true; window.setSwitchClosed('qf0', false); true");
  await sleep(300);
  await load(pages.motor);
  await ev("window.setRunMode(true); window.__plcLive = true; true");
  await sleep(300);
  for (let k = 0; k < 3; k++) {
    await ev(`window.applyPlcSignals([{id:"sb2",active:true},{id:"km1",active:true},{id:"sb1",active:false}]); true`);
    await sleep(250);
  }
  c = await liveCount();
  console.log(`   无电 + PLC 推位：点亮元件 ${c.nodes} / 带电导线 ${c.edges}`);
  ok("无电源时 PLC 说 1 也不点亮画布（线圈/DQ/导线全灭）", c.nodes === 0 && c.edges === 0, `nodes=${c.nodes} edges=${c.edges}`);
  ok("无电源时 DQ 输出模块不亮", (await nodeLive("dq1")) === false);
  ok("无电源时 KM1 线圈不亮", (await nodeLive("km1c")) === false);

  console.log("");
  console.log(`合计：${pass} PASS / ${fail} FAIL`);
} finally {
  child.kill();
}
process.exit(fail === 0 ? 0 : 1);
