#!/usr/bin/env node
// 由内置演示工程（DemoProject.elecproj）导出 CAD DWG。
// 链路：DemoProject.elecproj -> headless Chrome 逐页 loadDiagram
//       -> window.exportCadEntities() -> DXF AC1027 -> OpenCADStudio.exe --export -> *.dwg
import { spawn } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const __dirname = fileURLToPath(new URL(".", import.meta.url));
export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function argValue(name, fallback) {
  const idx = process.argv.indexOf("--" + name);
  if (idx >= 0 && idx + 1 < process.argv.length) return process.argv[idx + 1];
  const eq = process.argv.find((a) => a.startsWith("--" + name + "="));
  if (eq) return eq.slice(name.length + 3);
  return fallback;
}

const PROJECT = resolve(argValue("project", resolve(__dirname, "../Resources/DemoProject.elecproj")));
const OUT = resolve(argValue("out", resolve(__dirname, "out/demo.dwg")));
const CAD_EXE = resolve(argValue("cad-exe", process.env.OPENCADSTUDIO_EXE ||
  "D:/TestStudio/src/TestStudio/bin/Debug/net10.0-windows10.0.19041.0/TestStudio/tools/OpenCADStudio.exe"));
const COLS = Math.max(1, Number(argValue("cols", "4")));
const GAP = Math.max(20, Number(argValue("gap", "120")));
const PAGE_FILTER = argValue("pages", "")
  .split(",").map((s) => s.trim()).filter(Boolean).map(Number);

const INDEX_HTML = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/index.html");

function validatePaths() {
  if (!existsSync(INDEX_HTML)) { console.error("找不到前端页面: " + INDEX_HTML); process.exit(2); }
  if (!existsSync(CAD_EXE)) {
    console.error("找不到 OpenCADStudio.exe: " + CAD_EXE);
    console.error("请用 --cad-exe <路径> 或设置 OPENCADSTUDIO_EXE。");
    process.exit(2);
  }
}

const BROWSERS = [
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
];
const BROWSER = BROWSERS.find((p) => existsSync(p));
if (!BROWSER) { console.error("找不到 Chrome / Edge"); process.exit(2); }

export async function waitJson(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try { const r = await fetch(url); if (r.ok) return await r.json(); } catch {}
    await sleep(120);
  }
  throw new Error("等待 " + url + " 超时");
}

export const freePort = () => new Promise((res, rej) => {
  import("node:net").then(({ default: net }) => {
    const s = net.createServer();
    s.listen(0, "127.0.0.1", () => { const p = s.address().port; s.close(() => res(p)); });
    s.on("error", rej);
  });
});

export class Cdp {
  constructor(ws) {
    this.ws = ws; this.id = 0; this.pending = new Map();
    ws.addEventListener("message", (ev) => {
      let msg; try { msg = JSON.parse(ev.data); } catch { return; }
      if (msg.id && this.pending.has(msg.id)) {
        const { res, rej } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        if (msg.error) rej(new Error(msg.error.message)); else res(msg.result);
      }
    });
  }
  send(method, params = {}, sessionId) {
    const id = ++this.id;
    return new Promise((res, rej) => {
      this.pending.set(id, { res, rej });
      this.ws.send(JSON.stringify(sessionId ? { id, method, params, sessionId } : { id, method, params }));
      setTimeout(() => { if (this.pending.has(id)) { this.pending.delete(id); rej(new Error(method + " 超时")); } }, 30000);
    });
  }
}

export function toPoint(p) {
  if (Array.isArray(p)) return [Number(p[0]) || 0, Number(p[1]) || 0];
  return [Number(p?.x) || 0, Number(p?.y) || 0];
}
export function num(v) { const n = Number(v); return Number.isFinite(n) ? n : 0; }
export function shift(p, dx, dy) { const [x, y] = toPoint(p); return [x + dx, y + dy].map((v) => Math.round(v * 1000) / 1000); }

export function entityPoints(e) {
  if (String(e.type).toLowerCase() === "circle") {
    const [x, y] = toPoint(e.center); const r = Math.max(0, num(e.radius));
    return [[x - r, y - r], [x + r, y + r]];
  }
  if (Array.isArray(e.vertices)) return e.vertices.map(toPoint);
  if (e.position) return [toPoint(e.position)];
  return [];
}
export function boundsOf(list) {
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  list.forEach((e) => entityPoints(e).forEach(([x, y]) => {
    minX = Math.min(minX, x); minY = Math.min(minY, y);
    maxX = Math.max(maxX, x); maxY = Math.max(maxY, y);
  }));
  if (!Number.isFinite(minX)) return { minX: 0, minY: 0, maxX: 0, maxY: 0 };
  return { minX, minY, maxX, maxY };
}
export function translate(e, dx, dy) {
  const t = String(e.type || "").toLowerCase();
  const c = { ...e };
  if (t === "lwpolyline") c.vertices = e.vertices.map((p) => shift(p, dx, dy));
  else if (t === "circle") c.center = shift(e.center, dx, dy);
  else if (t === "text") c.position = shift(e.position, dx, dy);
  return c;
}

export function fmt(n) {
  const v = Math.round(num(n) * 1000000) / 1000000;
  return String(v).includes("e") ? v.toFixed(6) : String(v);
}
export function txt(v) {
  // ★ 不间断空格 \u00A0（EPLAN 数据常见）归一为普通空格：
  //   CAD 内置 txt 字体没有该字形，会渲染成方框
  return String(v ?? "").replace(/[\r\n\t]+/g, " ").replace(/\u00a0/gi, " ").trim();
}

export function buildDxf(entities, bounds) {
  const lines = [];
  const push = (code, value) => lines.push(String(code), txt(value));
  push(0, "SECTION"); push(2, "HEADER");
  push(9, "$ACADVER"); push(1, "AC1027");
  push(9, "$INSUNITS"); push(70, 4);
  push(9, "$EXTMIN"); push(10, fmt(bounds.minX)); push(20, fmt(bounds.minY)); push(30, 0);
  push(9, "$EXTMAX"); push(10, fmt(bounds.maxX)); push(20, fmt(bounds.maxY)); push(30, 0);
  push(0, "ENDSEC");

  const layers = Array.from(new Set(["0", ...entities.map((e) => txt(e.layer)).filter(Boolean)]));
  push(0, "SECTION"); push(2, "TABLES");
  push(0, "TABLE"); push(2, "LTYPE"); push(70, 1);
  push(0, "LTYPE"); push(2, "CONTINUOUS"); push(70, 0); push(3, "Solid line"); push(72, 65); push(73, 0); push(40, 0);
  push(0, "ENDTAB");
  push(0, "TABLE"); push(2, "LAYER"); push(70, layers.length);
  layers.forEach((l) => { push(0, "LAYER"); push(2, l); push(70, 0); push(62, 7); push(6, "CONTINUOUS"); });
  push(0, "ENDTAB");
  push(0, "TABLE"); push(2, "STYLE"); push(70, 1);
  push(0, "STYLE"); push(2, "STANDARD"); push(70, 0); push(40, 0); push(41, 0.75); push(50, 0); push(71, 0); push(42, 0.2); push(3, "txt"); push(4, "");
  push(0, "ENDTAB");
  push(0, "ENDSEC");

  // DXF 类型 → AcDb 子类标记（与 C# ElectricalDxfWriter 保持一致）
  const SUBCLASS = {
    LWPOLYLINE: "AcDbPolyline", CIRCLE: "AcDbCircle", TEXT: "AcDbText",
    LINE: "AcDbLine", ARC: "AcDbArc", POINT: "AcDbPoint",
  };
  // 句柄从 0x100 起顺序分配；$HANDSEED 回填末位+1，避免重存时句柄撞车
  let handle = 0x100;
  const nextHandle = () => (handle++).toString(16).toUpperCase();
  const emitHead = (type, layer, color) => {
    push(0, type); push(5, nextHandle());
    push(100, "AcDbEntity"); push(8, layer); push(62, color);
    push(100, SUBCLASS[type.toUpperCase()] || "AcDbPolyline");
  };

  push(0, "SECTION"); push(2, "ENTITIES");
  let written = 0;
  entities.forEach((e) => {
    const t = txt(e.type).toLowerCase();
    const layer = txt(e.layer) || "0";
    const color = Math.max(1, Math.min(255, Math.round(num(e.color)) || 7));
    if (t === "lwpolyline" && Array.isArray(e.vertices) && e.vertices.length >= 2) {
      emitHead("LWPOLYLINE", layer, color);
      push(90, e.vertices.length); push(70, e.closed ? 1 : 0);
      e.vertices.forEach((p) => { const [x, y] = toPoint(p); push(10, fmt(x)); push(20, fmt(y)); });
      written++;
    } else if (t === "circle" && num(e.radius) > 0) {
      const [x, y] = toPoint(e.center);
      emitHead("CIRCLE", layer, color);
      push(10, fmt(x)); push(20, fmt(y)); push(30, 0); push(40, fmt(e.radius));
      written++;
    } else if (t === "text" && txt(e.value)) {
      const [x, y] = toPoint(e.position);
      emitHead("TEXT", layer, color);
      push(10, fmt(x)); push(20, fmt(y)); push(30, 0);
      push(40, fmt(e.height || 2.5)); push(1, txt(e.value));
      push(50, fmt(e.rotation_deg || 0)); push(7, "STANDARD");
      written++;
    }
  });
  push(0, "ENDSEC");
  // $HANDSEED 属于 HEADER 段：实体写完才知道末位句柄，回填到 $EXTMAX 值组之后
  // （$EXTMAX 值行占 3 对：10/20/30，之后紧跟 "0 ENDSEC"，故 +7 正好插在它前面）
  const seedAt = lines.indexOf("$EXTMAX") + 7;
  lines.splice(seedAt, 0, "9", "$HANDSEED", "5", handle.toString(16).toUpperCase());
  push(0, "EOF");
  if (!written) throw new Error("没有可写入 DXF 的图元。");
  return lines.join("\r\n") + "\r\n";
}

export function verifyDwg(path) {
  if (!existsSync(path)) return null;
  const size = statSync(path).size;
  if (size < 128) return null;
  const magic = readFileSync(path).subarray(0, 6).toString("latin1");
  if (!magic.startsWith("AC10")) return null;
  return magic + " / " + (size / 1024).toFixed(1) + " KB";
}

export async function runCadExport(exe, inputPath, outputPath) {
  return await new Promise((done) => {
    const p = spawn(exe, ["--export", inputPath, outputPath], {
      stdio: ["ignore", "pipe", "pipe"],
      windowsHide: true,
    });
    let stdout = "", stderr = "";
    p.stdout?.on("data", (d) => { stdout += d; });
    p.stderr?.on("data", (d) => { stderr += d; });
    p.on("error", (error) => done({ status: null, stdout, stderr, error }));
    p.on("close", (status) => done({ status, stdout, stderr, error: null }));
  });
}


/**
 * 启动 headless Chrome 并打开前端页面，等指定就绪表达式为真。
 * 返回 { cdp, ev, sessionId, child, close }——调用方必须在 finally 里 close()。
 * @param {string} indexHtml 前端 index.html 绝对路径
 * @param {string} readyExpr 就绪判据（页面内表达式）
 */
export async function openCdpPage(indexHtml, readyExpr) {
  if (!BROWSER) { console.error("找不到 Chrome / Edge"); process.exit(2); }
  const port = await freePort();
  const profile = resolve(tmpdir(), "elec-cdp-" + Date.now());
  const child = spawn(BROWSER, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });
  const close = async () => {
    try { child.kill(); } catch { /* ignore */ }
    for (let i = 0; i < 10; i++) {
      try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 200); } catch { /* ignore */ } }
    }
  };
  try {
    const version = await waitJson(`http://127.0.0.1:${port}/json/version`, 30000);
    const ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => {
      ws.addEventListener("open", res, { once: true });
      ws.addEventListener("error", rej, { once: true });
    });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: pathToFileURL(indexHtml).href });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    const ev = async (expression) => {
      const r = await cdp.send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true }, sessionId);
      if (r?.exceptionDetails) throw new Error(r.exceptionDetails.text + " :: " + r.exceptionDetails.exception?.description);
      return r?.result?.value;
    };
    const deadline = Date.now() + 45000;
    while (Date.now() < deadline) {
      if (await ev(`!!(${readyExpr})`)) return { cdp, ev, sessionId, child, close };
      await sleep(200);
    }
    throw new Error("电气画布前端未就绪（45s 超时）: " + await ev("document.body.innerText.slice(0,300)"));
  } catch (e) {
    await close();
    throw e;
  }
}

async function main() {
  validatePaths();
  if (!existsSync(PROJECT)) { console.error("找不到演示工程: " + PROJECT); process.exit(2); }
  const project = JSON.parse(readFileSync(PROJECT, "utf8"));
  const pages = project.Pages.map((p, i) => ({ ...p, no: i + 1 }))
    .filter((p) => PAGE_FILTER.length === 0 || PAGE_FILTER.includes(p.no));
  if (!pages.length) { console.error("没有匹配页面"); process.exit(2); }

  const port = await freePort();
  const profile = resolve(tmpdir(), "demo-dwg-" + Date.now());
  const child = spawn(BROWSER, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", "--window-size=1600,1000",
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });

  let ws;
  try {
    const version = await waitJson(`http://127.0.0.1:${port}/json/version`, 30000);
    ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => {
      ws.addEventListener("open", res, { once: true });
      ws.addEventListener("error", rej, { once: true });
    });
    const cdp = new Cdp(ws);
    const { targetId } = await cdp.send("Target.createTarget", { url: pathToFileURL(INDEX_HTML).href });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);
    const ev = async (expression) => {
      const r = await cdp.send("Runtime.evaluate", { expression, returnByValue: true }, sessionId);
      if (r?.exceptionDetails) throw new Error(r.exceptionDetails.text + " :: " + r.exceptionDetails.exception?.description);
      return r?.result?.value;
    };

    const deadline = Date.now() + 45000; let ready = false;
    while (Date.now() < deadline) {
      if (await ev("!!(window.graph && window.SYMBOL_DEFS && window.exportCadEntities)")) { ready = true; break; }
      await sleep(200);
    }
    if (!ready) throw new Error("电气画布前端未就绪");

    const prepared = [];
    for (const p of pages) {
      await ev(`window.loadDiagram(${JSON.stringify(p.JsonContent)}); window.zoomToFitAndSync && window.zoomToFitAndSync({padding:40,maxScale:1.2}); true`);
      await sleep(180);
      const raw = await ev(`window.exportCadEntities()`);
      const geo = JSON.parse(raw || "{}");
      if (geo.error) throw new Error(`${p.no} ${p.Title}: ${geo.error}`);
      if (!geo.entities || !geo.entities.length) throw new Error(`${p.no} ${p.Title} 没有可导出图元`);
      const b = boundsOf(geo.entities);
      prepared.push({ page: p, entities: geo.entities, bounds: b });
      console.log(`✓ ${String(p.no).padStart(2, " ")} ${p.Title}  图元 ${geo.entities.length}  尺寸 ${(b.maxX - b.minX).toFixed(0)}x${(b.maxY - b.minY).toFixed(0)}`);
    }

    const widths = prepared.map((x) => x.bounds.maxX - x.bounds.minX);
    const heights = prepared.map((x) => x.bounds.maxY - x.bounds.minY);
    const cellW = Math.max(...widths), cellH = Math.max(...heights);
    let laid = [];

    prepared.forEach((x, i) => {
      const col = i % COLS, row = Math.floor(i / COLS);
      const baseX = col * (cellW + GAP), baseY = row * (cellH + GAP);
      const dx = baseX - x.bounds.minX, dy = baseY - x.bounds.minY;
      const list = x.entities.map((e) => translate(e, dx, dy));
      list.push({
        type: "Text", layer: "OCS_TEXT", color: 7,
        value: `DemoSheet ${x.page.no}/${pages.length}  ${x.page.Title}`,
        position: [baseX, baseY - 34], height: 18, rotation_deg: 0,
      });
      laid.push(...list);
    });

    const b = boundsOf(laid);
    const gx = 100 - b.minX, gy = 100 - b.minY;
    const entities = laid.map((e) => translate(e, gx, gy));
    const bounds = boundsOf(entities);

    mkdirSync(resolve(OUT, ".."), { recursive: true });
    const dxfPath = resolve(OUT, "..", "demo.dxf");
    const dxf = buildDxf(entities, bounds);
    writeFileSync(dxfPath, dxf, "utf8");
    console.log(`DXF 已生成: ${dxfPath}  图元 ${entities.length}`);

    if (OUT.toLowerCase().endsWith(".dxf")) {
      writeFileSync(OUT, dxf, "utf8");
      console.log(`DXF 目标: ${OUT}`);
      return;
    }

    const r = await runCadExport(CAD_EXE, dxfPath, OUT);
    const out = ((r.stdout || "") + "\n" + (r.stderr || "")).split(/\r?\n/)
      .filter((l) => l.trim() && !/^\[gpu\]/i.test(l)).join("\n");
    if (r.error) console.error("CAD 进程调用异常: " + String(r.error));
    if (out) console.log(out);
    const verified = verifyDwg(OUT);
    if (!verified) throw new Error("OpenCADStudio 未产出合法 DWG（退出码 " + r.status + "）");
    console.log(`DWG 已生成: ${OUT}  ${verified}`);
  } finally {
    try { ws && ws.close(); } catch {}
    try { child.kill(); } catch {}
    for (let i = 0; i < 10; i++) {
      try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 200); } catch {} }
    }
  }
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((e) => { console.error("导出失败: " + (e?.stack || e)); process.exit(1); });
}
