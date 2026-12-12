#!/usr/bin/env node
// ====
// 工程表单「占位符宏 + 双击可编辑」端到端取证（真实浏览器）
//
//   1. insertTableForm("Table_Cover") → 检查模板里显示的是 $(…) 占位符
//   2. setTableMacroContext({…}) + updateTableForms() → 检查占位符被替换成真实值
//   3. 在 <text> 上派发 dblclick → 检查文字被改写 + 登记为 __macroOverride
//   4. 再跑一次 updateTableForms() → 检查手工值不被宏覆盖
//   5. 在表格空白格上派发 dblclick → 检查按几何反算出正确单元格并写入
//
//   用法：node probe-tableform-edit.mjs --browser "C:/.../msedge.exe"
// ====

import { spawn } from "node:child_process";
import { existsSync, mkdirSync, writeFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");
const OUT_DIR = resolve(__dirname, "shots");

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

const INJECT = `
window.__probeTableEdit = async function () {
  var out = { steps: [], errors: [] };
  var frame = function () { return new Promise(function (r) { requestAnimationFrame(function () { setTimeout(r, 220); }); }); };
  var txt = function (node, sel) { try { return node.getAttrByPath(sel + "/text"); } catch (e) { return "ERR"; } };
  var isMacro = function (s) { return typeof s === "string" && /\\$\\([A-Za-z_]/.test(s); };

  // ---- 0. 落一张封面表单 ----
  var id = window.insertTableForm("Table_Cover");
  await frame();
  var node = graph.getCellById(id);
  if (!node) { out.errors.push("封面表单未落图"); return out; }

  // ---- 1. 模板态：应显示 $(…) 占位符 ----
  out.steps.push({
    name: "1 模板占位符",
    aV0: txt(node, "aV0"), bV0: txt(node, "bV0"), cPageV: txt(node, "cPageV"),
    aV0_isMacro: isMacro(txt(node, "aV0")), bV0_isMacro: isMacro(txt(node, "bV0"))
  });

  // ---- 2. 注入宏上下文 + 更新 ----
  window.setTableMacroContext({
    PROJECT_NAME: "分析小屋正压控制系统", PROJECT_NO: "FRJ-2026-001",
    PROJECT_DESC: "分析小屋正压控制系统（内置演示工程）",
    PROJECT_TYPE: "电气设计演示", COMPANY: "南京富岛信息工程有限公司",
    MANUFACTURER: "南京富岛信息工程有限公司", AUTHOR: "演示工程师",
    PROJECT_MANAGER: "演示工程师", INSTALL_SITE: "=SYS+ZYB 分析小屋",
    SOURCE_ABBR: "DEMO", DATE_CREATE: "2026/10/12", DATE_EDIT: "2026/10/12",
    PAGE_COUNT: "16"
  });
  var r2 = window.updateTableForms();
  await frame();
  out.steps.push({
    name: "2 宏替换后", changed: r2.changed, nodes: r2.nodes,
    aV0: txt(node, "aV0"), bV0: txt(node, "bV0"), bMakerV: txt(node, "bMakerV"),
    cSrcV: txt(node, "cSrcV"), cPageV: txt(node, "cPageV"),
    stillMacro: isMacro(txt(node, "aV0")) || isMacro(txt(node, "bV0"))
  });

  // ---- 3. 双击 <text> 就地编辑（劫持 prompt） ----
  var target = null;
  var svgTexts = node.findView ? [] : [];
  // 在节点视图里找文字内容 == bV0 当前值的那个 <text>
  var view = (graph.findViewByCell && graph.findViewByCell(node)) || null;
  var wanted = txt(node, "bV0");
  if (view && view.container) {
    var all = view.container.querySelectorAll("text");
    for (var i = 0; i < all.length; i++) {
      if (all[i].textContent === wanted) { target = all[i]; break; }
    }
  }
  if (!target) { out.errors.push("找不到 bV0 的 <text> 元素"); return out; }

  var oldPrompt = window.prompt;
  window.prompt = function () { return "手工改过的项目名"; };
  try {
    var rect = target.getBoundingClientRect();
    target.dispatchEvent(new MouseEvent("dblclick", {
      bubbles: true, cancelable: true,
      clientX: rect.left + 3, clientY: rect.top + rect.height / 2
    }));
    await frame();
  } finally { window.prompt = oldPrompt; }

  var d3 = node.getData() || {};
  out.steps.push({
    name: "3 双击编辑 bV0",
    bV0: txt(node, "bV0"),
    overrideRegistered: !!(d3.__macroOverride && d3.__macroOverride["bV0"])
  });

  // ---- 4. 再更新一次：手工值必须保留 ----
  var r4 = window.updateTableForms({ macros: { PROJECT_NAME: "改了个名字" } });
  await frame();
  out.steps.push({
    name: "4 再更新(改名)",
    changed: r4.changed,
    bV0_manual: txt(node, "bV0"),
    aV0_fromMacro: txt(node, "aV0")
  });

  // ---- 5. 表格空白格：几何反算 + 写入 ----
  graph.clearCells();
  var id2 = window.insertTableForm("Table_PartSummary");
  await frame();
  var node2 = graph.getCellById(id2);
  var def2 = window.SYMBOL_DEFS.Table_PartSummary;
  var geom = (def2 && def2.tableGeom) || [];
  out.steps.push({ name: "5a 部件汇总表几何登记", geomCount: geom.length, pfx: geom[0] && geom[0].pfx, rows: geom[0] && geom[0].rowCount, cols: geom[0] && geom[0].colW.length });
  if (!geom.length) { out.errors.push("Table_PartSummary 没有登记表格几何"); return out; }

  var g0 = geom[0];
  var headTotal = g0.headH * g0.headRows;
  // 取最后一行（模板里是空行）的第 2 列
  var ri = g0.rowCount - 1, cj = 2;
  var lx = g0.x + g0.colW[0] + g0.colW[1] + 10;
  var ly = g0.y + headTotal + ri * g0.rowH + g0.rowH / 2;
  var hit = window.tableCellFromLocalPoint(node2, lx, ly);
  var pos = node2.getPosition();
  var client = graph.localToClient({ x: pos.x + lx, y: pos.y + ly });

  window.prompt = function () { return "手工填的空格"; };
  try {
    var container = (graph.findViewByCell && graph.findViewByCell(node2) || {}).container;
    (container || document).dispatchEvent(new MouseEvent("dblclick", {
      bubbles: true, cancelable: true, clientX: client.x, clientY: client.y
    }));
    await frame();
  } finally { window.prompt = oldPrompt; }

  var expectSel = "bom_r" + ri + "_" + cj;
  out.steps.push({
    name: "5b 空白格双击",
    hitSelector: hit && hit.selector, expectSelector: expectSel,
    written: txt(node2, expectSel),
    overrideRegistered: !!(((node2.getData() || {}).__macroOverride || {})[expectSel])
  });

  return out;
};
`;

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const W = 1500, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "tform-" + Date.now());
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
      if (await ev("!!(window.graph && window.insertTableForm && window.updateTableForms)")) break;
    }

    await ev(INJECT);
    const res = await ev("window.__probeTableEdit().then(function(o){return JSON.stringify(o);})");
    const parsed = JSON.parse(res);
    console.log(JSON.stringify(parsed, null, 2));

    mkdirSync(OUT_DIR, { recursive: true });
    const box = await ev("(function(){var c=document.getElementById('container');var r=c.getBoundingClientRect();return {x:Math.round(r.x),y:Math.round(r.y),width:Math.round(r.width),height:Math.round(r.height)};})()");
    const shot = await cdp.send("Page.captureScreenshot", { format: "png", clip: { x: box.x, y: box.y, width: box.width, height: box.height, scale: 1 } }, sessionId);
    const p = resolve(OUT_DIR, "tableform-edit.png");
    writeFileSync(p, Buffer.from(shot.data, "base64"));
    console.log("shot -> " + p);

    const bad = parsed.errors.length || parsed.steps.some((s) => s.stillMacro === true)
      || parsed.steps.some((s) => s.name.startsWith("3") && s.bV0 !== "手工改过的项目名")
      || parsed.steps.some((s) => s.name.startsWith("5b") && s.written !== "手工填的空格");
    console.log(bad ? "\n结果：存在未通过项 ✘" : "\n结果：全部通过 ✔");
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
  }
}
main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
