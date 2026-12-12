#!/usr/bin/env node
====
// MindFlow 场景截图（视觉验证用，不参与断言）
//
//   与 verify-mindflow-dom.mjs 同一套 CDP 驱动，但把「断言」换成
//   「摆好场景 → Page.captureScreenshot → 落盘 PNG」。
//
//   用法：
//     node shot-mindflow.mjs                 # 全部场景
//     node shot-mindflow.mjs --browser "…"
//     node shot-mindflow.mjs --out some/dir  # 指定输出目录
====

import { spawn } from "node:child_process";
import { copyFileSync, existsSync, mkdirSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const MINDFLOW_DIR = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow");
const INDEX_HTML = resolve(MINDFLOW_DIR, "index.html");
const PROBE = resolve(MINDFLOW_DIR, "__mindflow_shot.tmp.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
].filter(Boolean);

function argVal(flag) {
  const i = process.argv.indexOf(flag);
  return i >= 0 ? process.argv[i + 1] : null;
}

function findBrowser() {
  const cli = argVal("--browser");
  if (cli) return cli;
  const hit = CANDIDATES.find((p) => existsSync(p));
  if (!hit) {
    console.error("找不到 Chrome/Edge。可用 CHROME_PATH 环境变量或 --browser 指定。");
    process.exit(2);
  }
  return hit;
}

function freePort() {
  return new Promise((res, rej) => {
    const srv = net.createServer();
    srv.unref();
    srv.on("error", rej);
    srv.listen(0, "127.0.0.1", () => {
      const p = srv.address().port;
      srv.close(() => res(p));
    });
  });
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitHttp(url, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try {
      const r = await fetch(url);
      if (r.ok) return await r.json();
    } catch { /* 还没起来 */ }
    await sleep(120);
  }
  throw new Error("等待 DevTools 端点超时: " + url);
}

class Cdp {
  constructor(ws) {
    this.ws = ws;
    this.id = 0;
    this.pending = new Map();
    ws.addEventListener("message", (ev) => {
      const msg = JSON.parse(ev.data);
      if (msg.id && this.pending.has(msg.id)) {
        const { resolve: r, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        msg.error ? reject(new Error(JSON.stringify(msg.error))) : r(msg.result);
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

// ────────────── 场景脚本（注入 index.html） ──────────────
const SCENE_JS = `
window.__SCENE_READY__ = false;
window.__SCENE_RESULT__ = "";
window.__PAGE_UID__ = Math.random().toString(36).slice(2);

async function settle(ms) { await new Promise(r => setTimeout(r, ms || 260)); }

async function buildMind() {
  const md = [
    "# 登录功能测试",
    "- 正常用例",
    "  - 输入正确的用户名密码",
    "  - 提示登录成功并跳转首页",
    "- 异常用例",
    "  - 密码错误给出明确提示",
    "  - 连续 5 次失败锁定账号",
    "- 边界用例",
    "  - 空用户名与空密码校验",
  ].join("\\n");
  window.aiBuildMindMap(md, "登录功能测试");
  await settle(320);
  const nodes = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind");
  // ★ 关键用例：**同一个节点同时挂备注 + 代码**（用户报"备注会遮挡文字"的场景）
  const both = nodes.find(n => (n.getData() || {}).text === "输入正确的用户名密码");
  const withNote = nodes.find(n => (n.getData() || {}).text === "密码错误给出明确提示");
  if (both) {
    // MindFlow 的 cell.setData 默认深合并（与 Electrical 的整体替换不同），此处只补字段
    both.setData({
      note: "登录成功后应校验跳转地址与用户态，避免开放重定向。",
      code: "expect(page.login()).toBe(true);\\nawait page.waitForURL('/home');"
    });
  }
  if (withNote) {
    withNote.setData({ note: "密码错误时应提示「用户名或密码错误」，且不区分是用户名还是密码错，避免账号枚举。" });
  }
  window.MF_REBUILD_ALL_NODES && window.MF_REBUILD_ALL_NODES();
  window.MF_LAYOUT_MIND && window.MF_LAYOUT_MIND(false);
  await settle(320);
  return nodes;
}

// 框选场景的准备：把视图缩放到可见范围，再给出一个"起手点为空白"的拖拽矩形（CSS 像素）
window.__RUBBER_PREP__ = function () {
  const g = window.graph;
  try { g.zoomToFit({ padding: 80, maxScale: 1 }); } catch (e) { /* ignore */ }
  const wrap = document.getElementById("canvas-wrap").getBoundingClientRect();
  const list = g.getNodes().filter(n => (n.getData() || {}).kind === "mind");
  let box = null;
  list.forEach(n => {
    const v = g.findViewByCell(n);
    if (!v || !v.container) return;
    const r = v.container.getBoundingClientRect();
    if (r.width < 4) return;
    box = box ? {
      l: Math.min(box.l, r.left), t: Math.min(box.t, r.top),
      r: Math.max(box.r, r.right), b: Math.max(box.b, r.bottom)
    } : { l: r.left, t: r.top, r: r.right, b: r.bottom };
  });
  if (!box) return null;
  // 从"左上外侧"起手 → 扫到"右下外侧"，保证起手点不在任何主题上
  const x0 = Math.max(wrap.left + 4, box.l - 14);
  const y0 = Math.max(wrap.top + 4, box.t - 14);
  const x1 = Math.min(wrap.right - 4, box.r + 14);
  const y1 = Math.min(wrap.bottom - 4, box.b + 14);
  const el = document.elementFromPoint(x0, y0);
  if (el && el.closest && el.closest(".x6-node, .x6-edge")) return null;
  if (x1 - x0 < 40 || y1 - y0 < 40) return null;
  window.MF_SET_MOUSE_MODE("select", true);
  window.MF_CLEAR_SELECTION();
  return { x0: Math.round(x0), y0: Math.round(y0), x1: Math.round(x1), y1: Math.round(y1) };
};

async function scene_mind() {
  const nodes = await buildMind();
  const target = nodes.find(n => (n.getData() || {}).text === "异常用例");
  if (target) window.MF_SELECT_ONLY(target);
  await settle(300);
  return "思维导图 + 属性面板";
}

async function scene_ribbon() {
  await buildMind();
  window.MF_SET_RIBBON_COLLAPSED(false, true);
  window.MF_CLEAR_SELECTION();
  await settle(320);
  return "功能区排版（两行网格）";
}

async function scene_icons() {
  const nodes = await buildMind();
  // 固定放大到 1.7× 再居中到「备注 + 代码同时在」的节点，让图标与文字的关系清晰可辨
  const target = nodes.find(n => (n.getData() || {}).text === "输入正确的用户名密码") || nodes[0];
  try {
    const z = window.graph.zoom() || 1;
    if (window.graph.zoom) window.graph.zoom(1.7 / z);
  } catch (e) { /* ignore */ }
  try {
    const p = target.getPosition(), s = target.getSize();
    if (window.graph.centerPoint) window.graph.centerPoint(p.x + s.width / 2, p.y + s.height / 2);
    else if (window.graph.centerCell) window.graph.centerCell(target);
  } catch (e) { /* ignore */ }
  await settle(420);
  return "同一节点同时挂「备注 📄 + 代码 </>」（不压字）";
}

async function scene_outline() {
  await buildMind();
  if (window.MF_SET_OUTLINE_VISIBLE) window.MF_SET_OUTLINE_VISIBLE(true);
  else document.getElementById("btn-outline").click();
  await settle(360);
  return "大纲面板";
}

async function scene_settings() {
  await buildMind();
  document.getElementById("btn-settings").click();
  await settle(360);
  return "设置面板";
}

async function scene_minimap_water() {
  await buildMind();
  document.getElementById("btn-minimap").click();
  document.getElementById("btn-watermark").click();
  await settle(400);
  return "小地图 + 水印";
}

async function scene_ai() {
  await buildMind();
  document.getElementById("btn-ai").click();
  await settle(300);
  const p = document.getElementById("ai-prompt");
  if (p) { p.value = "为电商结算流程生成一条完整的测试路径，包含优惠券、库存不足与支付超时三条异常分支"; }
  const chip = document.querySelector("#ai-presets .ai-chip");
  if (chip) chip.click();
  await settle(260);
  return "AI 生成对话框";
}

// 复现用户截图：中心主题 + 左 1 / 右 2 个子主题 + 包裹右侧两个的概要
async function scene_summary() {
  if (window.MF_DOC.settings) window.MF_DOC.settings.createBehavior = "none";
  if (window.MF_APPLY_SETTINGS) window.MF_APPLY_SETTINGS(true);
  const kindOf = (n) => (n.getData() || {}).kind || "";
  const root = window.graph.getNodes().find(n => kindOf(n) === "mind" && !(n.getData() || {}).parentId);
  window.MF_SELECT_ONLY(root);
  await settle(90);
  window.MF_ADD_CHILD("R"); await settle(160);
  window.MF_ADD_CHILD("R"); await settle(160);
  window.MF_ADD_CHILD("L"); await settle(260);
  const kids = window.graph.getNodes().filter(n => kindOf(n) === "mind" && (n.getData() || {}).parentId === root.id);
  const right = kids.filter(n => (n.getData() || {}).side === "R");
  window.MF_SELECT_MANY(right);
  await settle(90);
  window.MF_ADD_SUMMARY();
  await settle(320);
  const sum = window.graph.getNodes().find(n => kindOf(n) === "mind-summary");
  if (sum) {
    sum.setData(Object.assign({}, sum.getData() || {}, { text: "这是概要测试" }), { overwrite: true });
    if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
  }
  await settle(320);
  window.MF_CLEAR_SELECTION();
  try { window.graph.zoomToFit({ padding: 70, maxScale: 1.15 }); } catch (e) { /* ignore */ }
  await settle(360);

  // ── 几何报告（屏幕 CSS 像素）──
  const rOf = (n) => {
    const v = window.graph.findViewByCell(n);
    return v && v.container ? v.container.getBoundingClientRect() : null;
  };
  const kidsRight = right.map(n => { const r = rOf(n); return r ? Math.round(r.right) : null; });
  const nodeMaxRight = Math.max.apply(null, kidsRight.filter(x => x != null));
  const sv = sum ? window.graph.findViewByCell(sum) : null;
  let bkt = null, bg = null, txt = null;
  if (sv && sv.container) {
    const p = sv.container.querySelector("path");
    const rc = sv.container.querySelector("rect");
    const tx = sv.container.querySelector("text");
    if (p) { const b = p.getBoundingClientRect(); bkt = { l: Math.round(b.left), r: Math.round(b.right), t: Math.round(b.top), b: Math.round(b.bottom) }; }
    if (rc) { const b = rc.getBoundingClientRect(); bg = { l: Math.round(b.left), r: Math.round(b.right), t: Math.round(b.top), b: Math.round(b.bottom) }; }
    if (tx) { const b = tx.getBoundingClientRect(); txt = { l: Math.round(b.left), r: Math.round(b.right), t: Math.round(b.top), b: Math.round(b.bottom) }; }
  }
  const sr = sum ? rOf(sum) : null;
  // ── 逐个主题：文字包围盒 vs 节点外框（偏差应为 0，即文字居中不出框）──
  const info = window.graph.getNodes().filter(n => kindOf(n) === "mind").map(n => {
    const d = n.getData() || {};
    const v = window.graph.findViewByCell(n);
    if (!v || !v.container) return (d.text || "?") + "[无视图]";
    const base = v.container.getBoundingClientRect().left;
    const body = v.container.querySelector("rect");
    let l = Infinity, r2 = -Infinity;
    Array.prototype.forEach.call(v.container.querySelectorAll("text"), (e) => {
      if (e.getAttribute("display") === "none") return;
      const q = e.getBoundingClientRect();
      if (q.width <= 0) return;
      l = Math.min(l, q.left); r2 = Math.max(r2, q.right);
    });
    if (!body || r2 <= -Infinity) return (d.text || "?") + "[无几何]";
    const rb = body.getBoundingClientRect();
    const off = Math.round(((l + r2) / 2 - base) - ((rb.left + rb.right) / 2 - base));
    const over = (r2 > rb.right + 1) || (l < rb.left - 1);
    return (d.text || "?") + "[居中偏差=" + off + (over ? " 出框!" : " 正常") + "]";
  }).join(" ");
  return "概要场景 | 节点→括号间距=" + (bkt ? bkt.l - nodeMaxRight : "-") +
    " | 括号→文字块=" + (bkt && bg ? bg.l - bkt.r : "-") +
    " || " + info;
}

// 左侧概要（镜像分支）：验证文字块与镜像括号不互相压
async function scene_summary_left() {
  if (window.MF_DOC.settings) window.MF_DOC.settings.createBehavior = "none";
  if (window.MF_APPLY_SETTINGS) window.MF_APPLY_SETTINGS(true);
  const kindOf = (n) => (n.getData() || {}).kind || "";
  const root = window.graph.getNodes().find(n => kindOf(n) === "mind" && !(n.getData() || {}).parentId);
  window.MF_SELECT_ONLY(root);
  await settle(90);
  window.MF_ADD_CHILD("L"); await settle(180);
  window.MF_ADD_CHILD("L"); await settle(260);
  const kids = window.graph.getNodes().filter(n => kindOf(n) === "mind" && (n.getData() || {}).parentId === root.id);
  const left = kids.filter(n => (n.getData() || {}).side === "L");
  window.MF_SELECT_MANY(left);
  await settle(90);
  window.MF_ADD_SUMMARY();
  await settle(320);
  const sum = window.graph.getNodes().find(n => kindOf(n) === "mind-summary");
  if (sum) {
    sum.setData(Object.assign({}, sum.getData() || {}, { text: "左侧概要测试" }), { overwrite: true });
    if (window.MF_REFRESH_EXTRAS) window.MF_REFRESH_EXTRAS();
  }
  await settle(320);
  window.MF_CLEAR_SELECTION();
  try { window.graph.zoomToFit({ padding: 70, maxScale: 1.15 }); } catch (e) { /* ignore */ }
  await settle(360);
  const sv = sum ? window.graph.findViewByCell(sum) : null;
  const dump = [];
  if (sv && sv.container) {
    const base = sv.container.getBoundingClientRect().left;
    Array.prototype.forEach.call(sv.container.querySelectorAll("path,rect,text"), (el) => {
      const b = el.getBoundingClientRect();
      dump.push(el.tagName + " w=" + Math.round(b.width) + " @" + Math.round(b.left - base) +
        ".." + Math.round(b.right - base) + " anchor=" + el.getAttribute("text-anchor") +
        " refX=" + el.getAttribute("refX"));
    });
  }
  return "左侧概要 | size=" + (sum ? JSON.stringify(sum.getSize()) : "-") +
    " geo=" + (sum ? JSON.stringify(window.MF_SUMMARY_GEOMETRY(sum, true)) : "-") +
    " || " + dump.join(" ; ");
}

async function scene_flow() {
  const mermaid = [
    "flowchart TD",
    "S([开始]) --> A[进入结算页]",
    "A --> C{优惠券可用？}",
    "C -->|是| D[抵扣金额]",
    "C -->|否| E[提示不可用]",
    "D --> F{库存充足？}",
    "E --> F",
    "F -->|是| G[创建支付单]",
    "F -->|否| H[提示库存不足]",
  ].join("\\n");
  window.aiBuildFlowchart(mermaid, "结算流程");
  await settle(500);
  return "流程图模式";
}

// 双击概要 → 就地编辑框（视觉验证：编辑框与橙色文字块严丝合缝、边框与主题一致）
async function scene_summary_edit() {
  await scene_summary();
  const sum = window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind-summary");
  if (!sum) return "概要编辑：没有概要";
  const sv = window.graph.findViewByCell(sum);
  const el = sv.container.classList.contains("x6-node") ? sv.container : sv.container.querySelector(".x6-node");
  const r = el.getBoundingClientRect();
  el.dispatchEvent(new MouseEvent("dblclick", {
    bubbles: true, cancelable: true, view: window,
    clientX: r.left + r.width / 2, clientY: r.top + r.height / 2
  }));
  await new Promise(r2 => setTimeout(r2, 320));
  const se = document.getElementById("sum-editor");
  const blk = sv.container.querySelector("rect");
  const er = se.getBoundingClientRect(), br = blk.getBoundingClientRect();
  const diff = "Δleft=" + (er.left - br.left).toFixed(1) + " Δtop=" + (er.top - br.top).toFixed(1) +
    " Δw=" + (er.width - br.width).toFixed(1) + " Δh=" + (er.height - br.height).toFixed(1);
  return "双击概要就地编辑 | 编辑框 " + Math.round(er.width) + "×" + Math.round(er.height) +
    " vs 文字块 " + Math.round(br.width) + "×" + Math.round(br.height) + " | " + diff +
    " | border=" + getComputedStyle(se).borderTopColor;
}

// 跨模式泄漏：脑图（含概要 + 关联线）切到流程图后，脑图图元必须全部消失
async function scene_leak_flow() {
  const kindOf = (n) => (n.getData() || {}).kind || "";
  if (window.MF_DOC.settings) window.MF_DOC.settings.createBehavior = "none";
  if (window.MF_APPLY_SETTINGS) window.MF_APPLY_SETTINGS(true);
  const root = window.graph.getNodes().find(n => kindOf(n) === "mind" && !(n.getData() || {}).parentId);
  window.MF_SELECT_ONLY(root);
  await settle(90);
  window.MF_ADD_CHILD("R"); await settle(160);
  window.MF_ADD_CHILD("R"); await settle(260);
  const kids = window.graph.getNodes().filter(n => kindOf(n) === "mind" && (n.getData() || {}).parentId === root.id);
  window.MF_SELECT_MANY(kids);
  await settle(80);
  window.MF_ADD_SUMMARY();
  await settle(260);
  // 关联线：起点 → 终点
  const realClick = (cell) => {
    const v = window.graph.findViewByCell(cell);
    const el = v.container.classList.contains("x6-node") ? v.container : v.container.querySelector(".x6-node");
    const r = el.getBoundingClientRect();
    const opt = { bubbles: true, cancelable: true, button: 0, clientX: r.x + r.width / 2, clientY: r.y + r.height / 2 };
    el.dispatchEvent(new MouseEvent("mousedown", opt));
    el.dispatchEvent(new MouseEvent("mouseup", opt));
    el.dispatchEvent(new MouseEvent("click", opt));
  };
  window.MF_SET_LINK_MODE(true);
  if (kids[0]) realClick(kids[0]);
  await settle(140);
  if (kids[1]) realClick(kids[1]);
  await settle(260);
  window.MF_CLEAR_SELECTION();
  // 再加一个流程图，验证"脑图不跑到流程图里、流程图自身正常"
  const mermaid = ["flowchart TD", "S([开始]) --> A[步骤一]", "A --> B[步骤二]", "B --> E([结束])"].join("\\n");
  window.aiBuildFlowchart(mermaid, "流程图");
  await settle(520);
  try { window.graph.zoomToFit({ padding: 70, maxScale: 1.1 }); } catch (e) { /* ignore */ }
  await settle(320);
  const visibleMind = window.graph.getNodes().concat(window.graph.getEdges()).filter(c => {
    const k = kindOf(c);
    if (!(k === "mind" || k === "mind-edge" || k === "mind-link" || k === "mind-summary")) return false;
    const v = window.graph.findViewByCell(c);
    return v && v.container && v.container.style.display !== "none";
  }).length;
  const visibleFlow = window.graph.getNodes().concat(window.graph.getEdges()).filter(c => {
    const k = kindOf(c);
    if (!(k === "flow" || k === "flow-edge")) return false;
    const v = window.graph.findViewByCell(c);
    return v && v.container && v.container.style.display !== "none";
  }).length;
  return "流程图模式（含概要 + 关联线 + 流程图）| 可见脑图图元=" + visibleMind + "（应为 0）| 可见流程元素=" + visibleFlow;
}

// 导出组：功能区新增「导出 JSON / Markdown」
async function scene_export() {
  const nodes = await buildMind();
  // 再补上 标签 / 图标 / 概要 / 关联线 —— 让导出的 Markdown 覆盖全部围栏块
  const n1 = nodes.find(n => (n.getData() || {}).text === "密码错误给出明确提示");
  if (n1) window.MF_SET_NODE_CONTENT(n1, { tags: ["安全", "异常"] });
  const n2 = nodes.find(n => (n.getData() || {}).text === "空用户名与空密码校验");
  if (n2) window.MF_SET_NODE_CONTENT(n2, { icons: ["⚠️", "📌"] });
  await settle(160);
  const branches = nodes.filter(n => ((n.getData() || {}).parentId || "") &&
    (n.getData() || {}).parentId === (window.MF_ROOT_NODE() || {}).id);
  if (branches.length >= 2) window.MF_ADD_SUMMARY_FOR(branches.map(b => b.id), "三条用例");
  if (nodes.length >= 2) window.MF_ADD_LINK_FOR(nodes[0].id, nodes[nodes.length - 1].id, "关联");
  window.MF_SET_RIBBON_COLLAPSED(false, true);
  window.MF_CLEAR_SELECTION();
  await settle(360);
  const md = window.MF_EXPORT_TEXT("markdown");
  const json = window.MF_EXPORT_TEXT("json");
  return "功能区「导出」组 | markdown " + md.split("\\n").length + " 行 / json " + json.length + " 字符" +
    "\\n──────── 导出的 Markdown ────────\\n" + md;
}

// ── Markdown 导入（「打开 .md」那条路）：结构 + 概要 + 关联线 都必须还原 ──
const F3 = String.fromCharCode(96, 96, 96);      // 三个反引号（避免写进模板串）
function mfDump(label) {
  const g = window.graph;
  const txtOf = (c) => ((c && c.getData ? c.getData() : {}) || {}).text || "?";
  const nodes = g.getNodes().filter(n => (n.getData() || {}).kind === "mind");
  const rows = nodes.map(n => {
    const d = n.getData() || {};
    const p = d.parentId ? txtOf(g.getCellById(d.parentId)) : "∅";
    return (d.text || "空") + "←" + p;
  });
  const sums = g.getNodes().filter(n => (n.getData() || {}).kind === "mind-summary")
    .map(s => {
      const d = s.getData() || {};
      return (d.text || "概要") + "=[" + (d.wrapIds || []).map(id => txtOf(g.getCellById(id))).join("+") + "]";
    });
  const links = g.getEdges().filter(e => (e.getData() || {}).kind === "mind-link")
    .map(e => txtOf(g.getCellById(e.getSourceCellId())) + "→" + txtOf(g.getCellById(e.getTargetCellId())));
  const notes = nodes.filter(n => (n.getData() || {}).note)
    .map(n => (n.getData() || {}).text + ":" + (n.getData() || {}).note);
  return label + " | 主题=" + nodes.length + " | " + rows.join(" ; ") +
    " | 概要=" + (sums.join(",") || "无") + " | 关联线=" + (links.join(",") || "无") +
    " | 备注=" + (notes.join(",") || "无");
}

async function scene_import_md() {
  const md = [
    "# 中心主题",
    "",
    F3 + "generalization",
    "概要",
    F3,
    "",
    "## 二级节点",
    "",
    F3 + "note",
    "这是备注",
    F3,
    "",
    "### 分支主题",
    "",
    "   - 分支主题",
    "",
    "## 二级节点",
    "",
  ].join("\\n");
  const parsed = window.MF_PARSE_MARKDOWN ? window.MF_PARSE_MARKDOWN(md) : null;
  const before = mfDump("现状");
  // 与宿主「打开 .md」完全一致的入口：title = 文件名
  window.dispatchHostMessage({ type: "aiMindMapMarkdown", markdown: md, title: "SS" });
  await settle(600);
  try { window.graph.zoomToFit({ padding: 90, maxScale: 1 }); } catch (e) { /* ignore */ }
  await settle(360);
  const shape = parsed
    ? "解析层: 节点=" + parsed.entries.length +
      " 概要=" + parsed.entries.reduce((a, e) => a + (e.summaries || []).length, 0) +
      " 关联=" + parsed.links.length
    : "解析层: 无 MF_PARSE_MARKDOWN";
  // 再导出一遍：既是「往返」的可视记录，也便于人工核对 Markdown 是否好读
  const again = window.MF_EXPORT_TEXT("markdown");
  return shape + " || " + before + " || " + mfDump("导入后") +
    "\\n──────── 重新导出的 Markdown ────────\\n" + again;
}

window.__SCENE__ = async function (name) {
  const map = { mind: scene_mind, ribbon: scene_ribbon, icons: scene_icons, outline: scene_outline,
    settings: scene_settings, minimap_water: scene_minimap_water, ai: scene_ai, flow: scene_flow,
    summary: scene_summary, summary_left: scene_summary_left,
    summary_edit: scene_summary_edit, leak_flow: scene_leak_flow, export: scene_export,
    import_md: scene_import_md };
  try {
    const fn = map[name];
    if (!fn) return "未知场景 " + name;
    return await fn();
  } catch (err) {
    return "场景异常: " + (err && err.message ? err.message : err);
  }
};
window.__SCENE_READY__ = true;
`;

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-shot-profile-" + Date.now());
  const outDir = argVal("--out") || resolve(__dirname, "shots");
  if (!existsSync(outDir)) mkdirSync(outDir, { recursive: true });

  if (!existsSync(INDEX_HTML)) {
    console.error("index.html 不存在: " + INDEX_HTML);
    process.exit(2);
  }

  const html = readFileSync(INDEX_HTML, "utf8");
  const shotHtml = html.replace("</body>", "<script>\n" + SCENE_JS + "\n</script>\n</body>");
  writeFileSync(PROBE, shotHtml, "utf8");

  const child = spawn(
    browser,
    [
      "--headless=new",
      "--disable-gpu",
      "--no-first-run",
      "--no-default-browser-check",
      "--disable-extensions",
      "--force-device-scale-factor=2",
      "--window-size=1600,1000",
      "--user-data-dir=" + profile,
      "--remote-debugging-port=" + port,
      "about:blank",
    ],
    { stdio: "ignore" },
  );

  let ws;
  try {
    const version = await waitHttp(`http://127.0.0.1:${port}/json/version`, 25000);
    ws = new WebSocket(version.webSocketDebuggerUrl);
    await new Promise((res, rej) => {
      ws.addEventListener("open", res, { once: true });
      ws.addEventListener("error", rej, { once: true });
    });
    const cdp = new Cdp(ws);

    const { targetId } = await cdp.send("Target.createTarget", {
      url: "file:///" + PROBE.replace(/\\/g, "/"),
    });
    const { sessionId } = await cdp.send("Target.attachToTarget", { targetId, flatten: true });
    await cdp.send("Runtime.enable", {}, sessionId);
    await cdp.send("Page.enable", {}, sessionId);

    const pageUrl = "file:///" + PROBE.replace(/\\/g, "/");
    // 等某个页面实例的场景脚本就绪（uid 用于区分「重载后的新实例」）
    const waitReady = async (prevUid) => {
      const deadline = Date.now() + 30000;
      while (Date.now() < deadline) {
        await sleep(250);
        const r = await cdp.send("Runtime.evaluate", {
          expression: "JSON.stringify({r:!!window.__SCENE_READY__,u:window.__PAGE_UID__||''})",
          returnByValue: true,
        }, sessionId);
        try {
          const s = JSON.parse(r?.result?.value || "{}");
          if (s.r && (!prevUid || s.u !== prevUid)) return s.u;
        } catch { /* 上下文还没建立 */ }
      }
      return "";
    };

    const only = argVal("--only");
    const scenes = only ? only.split(",").map(s => s.trim()).filter(Boolean) : ["summary", "summary_left", "summary_edit", "leak_flow", "export", "ribbon", "mind", "icons", "outline", "settings", "minimap_water", "ai", "flow", "rubber", "import_md"];
    await waitReady("");
    let uid = "";
    for (const name of scenes) {
      // 每个场景都从干净页面开始，避免上一个场景残留的面板遮挡画面
      const cur = await cdp.send("Runtime.evaluate",
        { expression: "window.__PAGE_UID__ || ''", returnByValue: true }, sessionId);
      uid = cur?.result?.value || "";
      await cdp.send("Page.navigate", { url: pageUrl }, sessionId);
      uid = await waitReady(uid);
      if (!uid) { console.error(`[shot] ${name} — 页面重载超时`); continue; }

      // ── 框选场景：必须用 CDP 的**可信**输入事件拖拽，合成的 MouseEvent 画不出选框视觉 ──
      if (name === "rubber") {
        await cdp.send("Runtime.evaluate",
          { expression: `window.__SCENE__("icons")`, awaitPromise: true, returnByValue: true }, sessionId);
        await sleep(400);
        const prep = await cdp.send("Runtime.evaluate",
          { expression: "JSON.stringify(window.__RUBBER_PREP__())", returnByValue: true }, sessionId);
        let g = null;
        try { g = JSON.parse(prep?.result?.value || "null"); } catch { /* ignore */ }
        if (!g) { console.error("[shot] rubber — 没找到可起手的空白区域"); continue; }
        const mv = (type, x, y, buttons) => cdp.send("Input.dispatchMouseEvent",
          { type: type, x: x, y: y, button: "right", buttons: buttons, clickCount: 1 }, sessionId);
        await mv("mousePressed", g.x0, g.y0, 2);
        await mv("mouseMoved", Math.round((g.x0 + g.x1) / 2), Math.round((g.y0 + g.y1) / 2), 2);
        await mv("mouseMoved", g.x1, g.y1, 2);
        await sleep(260);
        const s1 = await cdp.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false }, sessionId);
        writeFileSync(resolve(outDir, "rubber.png"), Buffer.from(s1.data, "base64"));
        await mv("mouseReleased", g.x1, g.y1, 0);
        await sleep(340);
        const s2 = await cdp.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false }, sessionId);
        writeFileSync(resolve(outDir, "rubber_sel.png"), Buffer.from(s2.data, "base64"));
        const cnt = await cdp.send("Runtime.evaluate",
          { expression: "window.MF_SELECTED_NODES().length", returnByValue: true }, sessionId);
        console.log("[shot] rubber.png / rubber_sel.png  —  选择模式右键框选（选中 " +
          (cnt?.result?.value ?? "?") + " 个主题；" + g.x0 + "," + g.y0 + " → " + g.x1 + "," + g.y1 + "）");
        continue;
      }

      const ev = await cdp.send("Runtime.evaluate",
        { expression: `window.__SCENE__(${JSON.stringify(name)})`, awaitPromise: true, returnByValue: true },
        sessionId);
      const desc = ev?.result?.value || "";
      await sleep(500);
      const shot = await cdp.send("Page.captureScreenshot", { format: "png", captureBeyondViewport: false }, sessionId);
      const file = resolve(outDir, name + ".png");
      writeFileSync(file, Buffer.from(shot.data, "base64"));
      console.log(`[shot] ${name}.png  —  ${desc}`);
    }
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    try { unlinkSync(PROBE); } catch { /* ignore */ }
  }
}

main().catch((e) => {
  console.error("运行失败: " + (e?.stack || e));
  process.exit(2);
});
