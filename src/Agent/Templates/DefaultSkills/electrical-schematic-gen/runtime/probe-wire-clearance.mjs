#!/usr/bin/env node
// ====
// 导线"穿元件"体检（真实浏览器 + 真实路由）
//
//   对每一页的每一条业务导线：
//     · 取它的真实走线折线（getSourcePoint + getVertices + getTargetPoint）
//     · 沿线按 ~3px 采样
//     · 逐点判断是否落在**非透明节点**的包围盒内部（内缩 1.5px，避免把"贴着端口
//       出线"误判成穿越）
//   命中即记为违规，输出 页 / 导线 / 被穿元件。
//
//   用途：
//     · 证明"导线穿过元件"这个报障的存在与消除；
//     · 作为回归门禁 —— 以后改路由/改演示蓝图，跑一次就知道有没有退化。
//
//   用法：
//     node probe-wire-clearance.mjs --browser "C:/.../msedge.exe"
//     IDX_PATH=.../bin/Debug/.../index.html   # 指向旧构建副本可复现修复前状态
//     PROJ_PATH=.../Original.elecproj         # 指定要体检的工程文件
// ====

import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
// ★ 自包含（2026-10-23）：前端渲染页取 skill 自带 Electrical/，不依赖 TestStudio 仓库
const ELECTRICAL_DIR = resolve(__dirname, "Electrical");
const INDEX_HTML = process.env.IDX_PATH ? resolve(process.env.IDX_PATH) : resolve(ELECTRICAL_DIR, "index.html");
const ELECPROJ = process.env.PROJ_PATH ? resolve(process.env.PROJ_PATH) : resolve(process.cwd(), "out/DemoProjectReversing.elecproj");

const CANDIDATES = [
  process.env.EDGE_PATH,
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
window.__probeWireClearance = function () {
  var out = { edges: 0, nodes: 0, transparent: 0, violations: [], selfPen: [], routed: { manhattan: 0, other: 0 } };
  var all = graph.getNodes();
  out.nodes = all.length;
  var solid = [];
  all.forEach(function (n) {
    if (window.__isRoutingTransparentNode && window.__isRoutingTransparentNode(n)) { out.transparent++; return; }
    var p = n.getPosition(), s = n.getSize();
    solid.push({
      id: n.id,
      st: (n.getData ? (n.getData() || {}) : (n.data || {})).symbolType || n.shape || "",
      x1: p.x, y1: p.y, x2: p.x + s.width, y2: p.y + s.height
    });
  });
  var INSET = 1.5;

  // ★ 必须解析**渲染出来的** SVG path，不能用 getSourcePoint/getVertices/getTargetPoint：
  //   manhattan 的走线是渲染时算出来的，**不写回 cell.vertices**，
  //   用模型点会把"两点直线"当成真实走线，体检结果完全失真。
  function pathPoints(dAttr) {
    var out = [];
    var cmds = String(dAttr || "").match(/[a-zA-Z][^a-zA-Z]*/g) || [];
    cmds.forEach(function (c) {
      var op = c[0];
      var nums = (c.slice(1).match(/-?\\d*\\.?\\d+(?:e[-+]?\\d+)?/gi) || []).map(Number);
      if (op === "M" || op === "L") {
        for (var i = 0; i + 1 < nums.length; i += 2) out.push({ x: nums[i], y: nums[i + 1] });
      } else if (op === "A" && nums.length >= 7) {
        out.push({ x: nums[5], y: nums[6] });          // 弧的终点
      } else if (op === "C" && nums.length >= 6) {
        out.push({ x: nums[4], y: nums[5] });
      } else if (op === "Q" && nums.length >= 4) {
        out.push({ x: nums[2], y: nums[3] });
      }
    });
    return out;
  }

  graph.getEdges().forEach(function (e) {
    var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
    if (d.isDimension || d.isTerminalJumper) return;

    var pts = [];
    var how = "model";
    try {
      var view = (graph.findViewByCell && graph.findViewByCell(e)) || null;
      if (view && view.container) {
        var paths = view.container.querySelectorAll("path");
        // 第 0 条是 transparent 的加宽命中带；取最后一条 = 真实可视导线
        var visible = paths.length > 1 ? paths[paths.length - 1] : paths[0];
        if (visible) { pts = pathPoints(visible.getAttribute("d")); how = "dom(" + paths.length + ")"; }
      }
      if (pts.length < 2) {
        var sp = e.getSourcePoint(); if (sp) pts.push({ x: sp.x, y: sp.y });
        (e.getVertices ? (e.getVertices() || []) : []).forEach(function (v) { pts.push({ x: v.x, y: v.y }); });
        var tp = e.getTargetPoint(); if (tp) pts.push({ x: tp.x, y: tp.y });
        how = how + "->model";
      }
    } catch (err) { return; }
    if (pts.length < 2) return;
    out.edges++;
    var rn = (e.getRouter && e.getRouter() ? e.getRouter().name : "") || "";
    if (rn === "manhattan") out.routed.manhattan++; else out.routed.other++;

    var src = e.getSource() || {}, tgt = e.getTarget() || {};
    var skip = {}; if (src.cell) skip[src.cell] = 1; if (tgt.cell) skip[tgt.cell] = 1;

    var hits = {};
    var selfHits = {};
    // 端头 20px 是"接线端子 → 出体点"的必然短段（端子本来就画在元件轮廓内），
    // 只检查离两端 20px 以外的部分，避免把正常出线误判成"自穿透"。
    var cum = [0];
    for (var ci = 0; ci + 1 < pts.length; ci++) {
      cum.push(cum[ci] + Math.hypot(pts[ci + 1].x - pts[ci].x, pts[ci + 1].y - pts[ci].y));
    }
    var totalLen = cum[cum.length - 1];
    for (var i = 0; i + 1 < pts.length; i++) {
      var a = pts[i], b = pts[i + 1];
      var dx = b.x - a.x, dy = b.y - a.y;
      var len = Math.sqrt(dx * dx + dy * dy);
      var steps = Math.max(2, Math.ceil(len / 3));
      for (var k = 0; k <= steps; k++) {
        var t = k / steps;
        var along = cum[i] + len * t;
        if (along < 20 || along > totalLen - 20) continue;   // 跳过端头短段
        var x = a.x + dx * t, y = a.y + dy * t;
        for (var j = 0; j < solid.length; j++) {
          var bx = solid[j];
          if (skip[bx.id]) {
            if (x > bx.x1 + 6 && x < bx.x2 - 6 && y > bx.y1 + 6 && y < bx.y2 - 6) {
              selfHits[bx.id + " (" + bx.st + ")"] = (selfHits[bx.id + " (" + bx.st + ")"] || 0) + 1;
            }
            continue;
          }
          if (x > bx.x1 + INSET && x < bx.x2 - INSET && y > bx.y1 + INSET && y < bx.y2 - INSET) {
            hits[bx.id + " (" + bx.st + ")"] = 1;
          }
        }
      }
    }
    var selfKeys = Object.keys(selfHits);
    if (selfKeys.length) {
      out.selfPen.push({
        edge: e.id, wireNumber: d.wireNumber || "", router: rn, into: selfKeys.map(function (k) { return k + " ×" + selfHits[k]; }),
        pts: pts.map(function (p) { return Math.round(p.x) + "," + Math.round(p.y); })
      });
    }
    var keys = Object.keys(hits);
    if (keys.length) {
      out.violations.push({
        edge: e.id, wireNumber: d.wireNumber || "", router: rn, through: keys, how: how, nPts: pts.length,
        src: src.cell || null, tgt: tgt.cell || null,
        srcPort: src.port || null, tgtPort: tgt.port || null,
        pts: pts.map(function (p) { return Math.round(p.x) + "," + Math.round(p.y); })
      });
    }
  });
  return out;
};

// ── 导线「共线重叠 / 交叉」体检 ────────────────────────────────────────────────
//   · 共线重叠（用户报障的"导线共线"）：两段**同走向且落在同一条直线上**、
//     区间还有交叠 → 视觉上是同一根线被画了两遍，必须消除。
//   · 交叉：一横一竖在**内部**相交（端点相接不算）→ EPLAN 规范要求用「导线跨接」。
//   同样只取渲染出来的 SVG path（manhattan 的折线不写回模型）。
window.__probeWireTopology = function () {
  var EPS = 0.5;      // 共线判定容差（px）
  var MINOV = 1.0;    // 重叠长度阈值：≤1px 视为"端点相接"，不算共线
  var out = { edges: 0, overlap: [], cross: [], wires: [] };

  function pathPoints(dAttr) {
    var pts = [];
    var cmds = String(dAttr || "").match(/[a-zA-Z][^a-zA-Z]*/g) || [];
    cmds.forEach(function (c) {
      var op = c[0];
      var nums = (c.slice(1).match(/-?\\d*\\.?\\d+(?:e[-+]?\\d+)?/gi) || []).map(Number);
      if (op === "M" || op === "L") {
        for (var i = 0; i + 1 < nums.length; i += 2) pts.push({ x: nums[i], y: nums[i + 1] });
      } else if (op === "A" && nums.length >= 7) pts.push({ x: nums[5], y: nums[6] });
      else if (op === "C" && nums.length >= 6) pts.push({ x: nums[4], y: nums[5] });
      else if (op === "Q" && nums.length >= 4) pts.push({ x: nums[2], y: nums[3] });
    });
    return pts;
  }

  graph.getEdges().forEach(function (e) {
    var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
    if (d.isDimension || d.isTerminalJumper || d.isGeometricPrimitive) return;
    var pts = [];
    try {
      var view = (graph.findViewByCell && graph.findViewByCell(e)) || null;
      if (view && view.container) {
        var paths = view.container.querySelectorAll("path");
        var visible = paths.length > 1 ? paths[paths.length - 1] : paths[0];
        if (visible) pts = pathPoints(visible.getAttribute("d"));
      }
      if (pts.length < 2) {
        var sp = e.getSourcePoint(); if (sp) pts.push({ x: sp.x, y: sp.y });
        (e.getVertices ? (e.getVertices() || []) : []).forEach(function (v) { pts.push({ x: v.x, y: v.y }); });
        var tp = e.getTargetPoint(); if (tp) pts.push({ x: tp.x, y: tp.y });
      }
    } catch (err) { return; }
    if (pts.length < 2) return;
    out.wires.push({ id: e.id, wire: d.wireNumber || "", pts: pts });
  });
  out.edges = out.wires.length;

  function segsOf(pts) {
    var s = [];
    for (var i = 0; i + 1 < pts.length; i++) s.push([pts[i], pts[i + 1]]);
    return s;
  }
  var all = out.wires.map(function (w) { return { id: w.id, wire: w.wire, segs: segsOf(w.pts) }; });

  for (var i = 0; i < all.length; i++) {
    for (var j = i + 1; j < all.length; j++) {
      var A = all[i], B = all[j];
      for (var a = 0; a < A.segs.length; a++) {
        for (var b = 0; b < B.segs.length; b++) {
          var p = A.segs[a][0], q = A.segs[a][1], r = B.segs[b][0], s = B.segs[b][1];
          var aH = Math.abs(p.y - q.y) < EPS, bH = Math.abs(r.y - s.y) < EPS;
          var aV = Math.abs(p.x - q.x) < EPS, bV = Math.abs(r.x - s.x) < EPS;
          // —— 共线重叠 ——
          if (aH && bH && Math.abs(p.y - r.y) < EPS) {
            var lo = Math.max(Math.min(p.x, q.x), Math.min(r.x, s.x));
            var hi = Math.min(Math.max(p.x, q.x), Math.max(r.x, s.x));
            if (hi - lo > MINOV) out.overlap.push({
              a: A.id + (A.wire ? "[" + A.wire + "]" : ""), b: B.id + (B.wire ? "[" + B.wire + "]" : ""),
              axis: "H", at: Math.round(p.y), from: Math.round(lo), to: Math.round(hi),
            });
          }
          if (aV && bV && Math.abs(p.x - r.x) < EPS) {
            var lo2 = Math.max(Math.min(p.y, q.y), Math.min(r.y, s.y));
            var hi2 = Math.min(Math.max(p.y, q.y), Math.max(r.y, s.y));
            if (hi2 - lo2 > MINOV) out.overlap.push({
              a: A.id + (A.wire ? "[" + A.wire + "]" : ""), b: B.id + (B.wire ? "[" + B.wire + "]" : ""),
              axis: "V", at: Math.round(p.x), from: Math.round(lo2), to: Math.round(hi2),
            });
          }
          // —— 交叉（一横一竖，交点在两段的**内部**）——
          function crossOf(h, v) {
            var hy = h[0].y, hx1 = Math.min(h[0].x, h[1].x), hx2 = Math.max(h[0].x, h[1].x);
            var vx = v[0].x, vy1 = Math.min(v[0].y, v[1].y), vy2 = Math.max(v[0].y, v[1].y);
            if (vx > hx1 + MINOV && vx < hx2 - MINOV && hy > vy1 + MINOV && hy < vy2 - MINOV) {
              out.cross.push({
                a: A.id + (A.wire ? "[" + A.wire + "]" : ""), b: B.id + (B.wire ? "[" + B.wire + "]" : ""),
                at: Math.round(vx) + "," + Math.round(hy),
              });
            }
          }
          if (aH && bV) crossOf(A.segs[a], B.segs[b]);
          if (aV && bH) crossOf(B.segs[b], A.segs[a]);
        }
      }
    }
  }
  return out;
};

// ── 中断点 / 端子「方向 ↔ 导线走向」一致性体检 ──────────────────────────────
//   规则（用户 Round 4 补充要求）：中断点、端子的方向必须和导线走向一致。
//     · 中断点 dir=right/left → 导线必须**水平**进出；dir=top/bottom → 必须**垂直**进出；
//     · 端子 vertical → 导线必须**垂直**穿过；horizontal → 必须**水平**穿过。
//   判据：取该端**贴着端口的那一段**的走向（同 x → 垂直 V；同 y → 水平 H）。
window.__probeWireDirection = function () {
  var out = { checked: 0, bad: [] };
  var DEF = { InterruptionPoint: "right", Terminal: "vertical" };
  var AXIS = {
    InterruptionPoint: { right: "H", left: "H", top: "V", bottom: "V" },
    Terminal: { vertical: "V", horizontal: "H" },
  };
  function poly(e) {
    var pts = [];
    try {
      var view = (graph.findViewByCell && graph.findViewByCell(e)) || null;
      if (view && view.container) {
        var paths = view.container.querySelectorAll("path");
        var vis = paths.length > 1 ? paths[paths.length - 1] : paths[0];
        if (vis) {
          var cmds = String(vis.getAttribute("d") || "").match(/[a-zA-Z][^a-zA-Z]*/g) || [];
          cmds.forEach(function (c) {
            var op = c[0];
            var nums = (c.slice(1).match(/-?\\d*\\.?\\d+(?:e[-+]?\\d+)?/gi) || []).map(Number);
            if (op === "M" || op === "L") { for (var i = 0; i + 1 < nums.length; i += 2) pts.push({ x: nums[i], y: nums[i + 1] }); }
            else if (op === "A" && nums.length >= 7) pts.push({ x: nums[5], y: nums[6] });
            else if (op === "C" && nums.length >= 6) pts.push({ x: nums[4], y: nums[5] });
            else if (op === "Q" && nums.length >= 4) pts.push({ x: nums[2], y: nums[3] });
          });
        }
      }
      if (pts.length < 2) {
        var sp = e.getSourcePoint(); if (sp) pts.push({ x: sp.x, y: sp.y });
        (e.getVertices ? (e.getVertices() || []) : []).forEach(function (v) { pts.push({ x: v.x, y: v.y }); });
        var tp = e.getTargetPoint(); if (tp) pts.push({ x: tp.x, y: tp.y });
      }
    } catch (err) { return null; }
    // ★ 去掉相邻重复点：x6 的 rounded 连接器常以「C ...同一点 L 同一点」收尾，
    //   端点处会解析出两个完全相同的点 → 方向判据 (dx,dy 都为 0) 误判成 "V"。
    //   实测 380V 页因此虚报 6 处「方向不符 …应为 H 实为 V」（导线本身是完全水平的）。
    var uniqPts = [];
    pts.forEach(function (pt) {
      var prev = uniqPts[uniqPts.length - 1];
      if (prev && Math.abs(prev.x - pt.x) < 0.5 && Math.abs(prev.y - pt.y) < 0.5) return;
      uniqPts.push(pt);
    });
    return uniqPts.length >= 2 ? uniqPts : null;
  }
  graph.getEdges().forEach(function (e) {
    var pts = poly(e); if (!pts) return;
    var ends = [
      { term: e.getSource && e.getSource(), a: pts[0], b: pts[1] },
      { term: e.getTarget && e.getTarget(), a: pts[pts.length - 1], b: pts[pts.length - 2] },
    ];
    ends.forEach(function (en) {
      var cellId = en.term && en.term.cell; if (!cellId) return;
      var node = graph.getCellById(cellId); if (!node) return;
      var d = (node.getData && node.getData()) || node.data || {};
      var st = d.symbolType; if (!AXIS[st]) return;
      var dir = d.direction || DEF[st];
      var want = AXIS[st][dir]; if (!want) return;
      var got = Math.abs(en.a.x - en.b.x) < 0.5 ? "V" : (Math.abs(en.a.y - en.b.y) < 0.5 ? "H" : "?");
      out.checked++;
      if (got !== want) out.bad.push({
        node: cellId, st: st, dir: dir, want: want, got: got, port: en.term.port, edge: e.id,
      });
    });
  });
  return out;
};

// ── 审图规则 ①：一个端口最多接 2 根导线（超出必须用端子分接）────────────────
//   端口 = (cellId, portId)。同一端口挂 3 根及以上导线 → 现场无法接线，必须
//   在端口外串一个端子（或改用 T 节点母线）把扇出降到 ≤2。
window.__probePortFanout = function (limit) {
  var LIMIT = typeof limit === "number" ? limit : 2;
  var out = { limit: LIMIT, ports: 0, bad: [] };
  var count = {};
  graph.getEdges().forEach(function (e) {
    var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
    if (d.isDimension || d.isTerminalJumper || d.isGeometricPrimitive) return;
    ["getSource", "getTarget"].forEach(function (fn) {
      var t = (e[fn] && e[fn]()) || {};
      if (!t.cell) return;
      var k = t.cell + "::" + (t.port === undefined || t.port === null ? "" : t.port);
      count[k] = (count[k] || 0) + 1;
    });
  });
  Object.keys(count).forEach(function (k) {
    out.ports++;
    if (count[k] <= LIMIT) return;
    var parts = k.split("::");
    var cell = graph.getCellById ? graph.getCellById(parts[0]) : null;
    var d = (cell && cell.getData ? (cell.getData() || {}) : {}) || {};
    out.bad.push({
      cell: parts[0], port: parts[1], wires: count[k],
      symbolType: d.symbolType || "", label: d.label || "",
    });
  });
  return out;
};

// ── 审图规则 ②：总进线必须用电位定义点；不同相位不同颜色 ────────────────────
//   · 页面出现「跨页电源进线」（相位 / 直流电位的中断点）却没有任何
//     Potential_Definition_Point → 违规（"总进线没有电位定义点"）；
//   · 每个电位定义点的图元描边色必须等于规范色
//     （交流 POTENTIAL_COLORS / 直流 POTENTIAL_DC_COLORS）；
//   · 每根已定义电位的导线，其 line/stroke 必须等于规范色，
//     且 PE 必须带虚线（line/strokeDasharray）。
window.__probePotentialRules = function () {
  var out = { pdp: [], pdpBad: [], pdpDup: [], wireBad: [], supplyMissing: [], phaseIp: 0, wires: 0 };
  var PC = window.POTENTIAL_COLORS || {};
  var DC = window.POTENTIAL_DC_COLORS || {};
  var norm = window.normalizePotential || function (x) { return String(x || "").toUpperCase(); };
  // 统一电位色查询（交流表 → 直流补充表）
  function specOf(key) {
    if (!key || key === "NONE") return null;
    return PC[key] || DC[key] || null;
  }

  var hasPdp = false;
  graph.getNodes().forEach(function (n) {
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    if (d.symbolType !== "Potential_Definition_Point") return;
    hasPdp = true;
    var raw = String(d.potentialName || (d.attributes || {})["电位名称"] || "").trim();
    var name = norm(raw);
    var spec = specOf(name);
    var ring = n.getAttrByPath ? n.getAttrByPath("ring/stroke") : null;
    out.pdp.push({ id: n.id, name: name || raw });
    if (!spec) { out.pdpBad.push({ id: n.id, name: raw || "(空)", got: ring, want: "(未知电位名)" }); return; }
    if (String(ring || "").toUpperCase() !== String(spec.stroke).toUpperCase()) {
      out.pdpBad.push({ id: n.id, name: name, got: ring, want: spec.stroke });
    }
  });

  // ★ Round 6 需求 6：电位定义点（PDP）只在**电位的产生页**定义一次；
  //   延续页（用中断点承载同一电位的页）不允许再放 PDP。
  //   工程级上下文由 Node 侧注入：
  //     window.__probePdpCtx = { pot: { "+24V": { pdp: ["24V 电源分配"], ip: ["..."] }, ... } }
  var ctx = window.__probePdpCtx || null;
  var supplyIps = [];
  graph.getNodes().forEach(function (n) {
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    if (d.symbolType !== "InterruptionPoint") return;
    // 中断点的电位名写在 label（跨页电位：L1/L2/L3/N/PE/L/+24V/0V …）
    var key = norm(d.label || "");
    if (!specOf(key)) return;
    supplyIps.push(n.id);
    // 本页出现该电位的中断点，但**全工程**都没有它的电位定义点 → 电位从未被定义
    if (ctx && ctx.pot && !(ctx.pot[key] && (ctx.pot[key].pdp || []).length)) {
      out.supplyMissing.push(n.id + "(" + key + ")");
    }
  });
  out.phaseIp = supplyIps.length;

  // 重复定义：同一个电位在**多个页**上都放了 PDP（应只在产生页放一次）
  graph.getNodes().forEach(function (n) {
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    if (d.symbolType !== "Potential_Definition_Point") return;
    var key = norm(d.potentialName || (d.attributes || {})["电位名称"] || "");
    if (!key || !ctx || !ctx.pot || !ctx.pot[key]) return;
    var owners = ctx.pot[key].pdp || [];
    if (owners.length > 1) out.pdpDup.push({ id: n.id, pot: key, pages: owners.join(" / ") });
  });

  graph.getEdges().forEach(function (e) {
    var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
    if (d.isDimension || d.isTerminalJumper) return;
    var key = norm(d.potential);
    if (!key || key === "NONE") return;
    var spec = specOf(key); if (!spec) return;
    out.wires++;
    var got = e.attr ? e.attr("line/stroke") : null;
    if (String(got || "").toUpperCase() !== String(spec.stroke).toUpperCase()) {
      out.wireBad.push({ edge: e.id, wire: d.wireNumber || "", pot: key, got: got, want: spec.stroke });
      return;
    }
    if (key === "PE") {
      var dash = e.attr ? e.attr("line/strokeDasharray") : null;
      if (!dash) out.wireBad.push({ edge: e.id, wire: d.wireNumber || "", pot: "PE", got: "实线", want: "黄绿虚线 " + spec.dash });
    }
  });
  return out;
};

// ── 审图规则 ③④：中断点成对出现 / 母线末端必须由中断点或拐角收口 ──────────────
//   ③ 中断点成对（用户 Round 6）：同一电位的**页内**中断点必须 ≥2 只（进线 + 出线），
//      或者该中断点带跨页参考（ref 非空 = 与另一页的同电位中断点配对）。
//      单独一只、又没有配对参考的中断点 → "中断点必须成对出现"。
//   ④ 末端收口（用户 Round 6）：「如果最后没有中断点，但是下面有分支，必须使用拐角结束」。
//      T 节点是"导线中段的分接点"，它的贯通端口 1 / 2 必须**两端都接线**；
//      只接一端（或只有分支口 3 接线）= 母线以 T 节点悬空收尾 → 必须改用中断点或拐角。
window.__probeInterruptionRules = function () {
  var out = { ips: 0, unpaired: [], tEnd: [] };
  try {
    var ipByPot = {}, ipRef = {}, tIds = [];
    graph.getNodes().forEach(function (n) {
      var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
      if (d.symbolType === "InterruptionPoint") {
        var key = String(d.label || "").trim().toUpperCase();
        if (!key) return;
        out.ips++;
        (ipByPot[key] = ipByPot[key] || []).push(n.id);
        var ref = "";
        try { ref = String((n.getAttrByPath && n.getAttrByPath("ref/text")) || d.ref || "").trim(); } catch (e) { ref = ""; }
        ipRef[n.id] = ref;
      }
      if (d.symbolType === "TNode") tIds.push(n.id);
    });
    Object.keys(ipByPot).forEach(function (key) {
      var ids = ipByPot[key];
      if (ids.length >= 2) return;                  // 页内成对（进 + 出）
      if (ipRef[ids[0]]) return;                    // 跨页有配对参考
      out.unpaired.push({ pot: key, ids: ids.join(","), ref: ipRef[ids[0]] || "" });
    });

    var wired = {};
    graph.getEdges().forEach(function (e) {
      var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
      if (d.isDimension || d.isTerminalJumper || d.isGeometricPrimitive) return;
      [(e.getSource && e.getSource()) || {}, (e.getTarget && e.getTarget()) || {}].forEach(function (t) {
        if (!t.cell) return;
        wired[t.cell + "::" + (t.port === undefined || t.port === null ? "" : t.port)] = 1;
      });
    });
    tIds.forEach(function (id) {
      var ids = [];
      try { ids = ((graph.getCellById(id).getPorts && graph.getCellById(id).getPorts()) || []).map(function (p) { return String(p.id); }); } catch (e) { ids = []; }
      if (ids.indexOf("1") < 0 || ids.indexOf("2") < 0) return;   // 非标准 T 节点（旋转态另计）
      var a = wired[id + "::1"], b = wired[id + "::2"], c3 = wired[id + "::3"];
      // ★ 母线终止于分支节点是合法画法（EPLAN 常见）：T 节点只要「贯通口至少接一个 + 分支口有负载」
      //   就不算悬空（2026-10-18 用户反馈：母排末端不要再叠一个只有单口接线的收口拐角，
      //   直接用终结分支节点更干净）。真正悬空的 T（1/2 都空，或只有 3 口空着）仍然报。
      var throughOk = (a || b) && (c3 || (a && b));
      if (!throughOk) out.tEnd.push({ id: id, p1: !!a, p2: !!b, p3: !!c3 });
    });
  } catch (err) { out.error = String(err && err.stack || err); }
  return out;
};

// ── 网表完整性：短路 / 悬空端子 / 同网异电位 ────────────────────────────────
//   把「导线 + 纯连接件」并成电气网络（union-find over cell::port），然后：
//     ① 短路：某个真实元件（继电器线圈 / 灯 / 接触器 / 断路器 …）的**两个端口落在
//        同一个网络里** → 元件被导线旁路（用户在图上看到的"短路"）；
//     ② 悬空端子：Terminal 的两个端口只有一个接了导线 → 端子单端悬空；
//     ③ 同网异电位：一个网络里出现两种以上不同电位 → 电位冲突（也是短路的一种）。
//   Wire_Jumper 是"相交不相连"符号：只有 H1-H2、V1-V2 各自互通，两组之间**不**互通。
window.__probeNetIntegrity = function () {
  var out = { nets: 0, shorts: [], dangling: [], potConflict: [] };
  try {
  var PT = window.POTENTIAL_PASSTHROUGH_TYPES || {};

  // ★ 电位归一化：AC 相位用配色表；DC 电位（+24V / 0V）也必须能识别，
  //   否则"+24V 与 0V 被接成同一个网"这种真短路会被漏掉。
  function potKey(raw) {
    var s = String(raw === undefined || raw === null ? "" : raw).trim().toUpperCase().replace(/\s+/g, "");
    if (!s) return "";
    if (window.POTENTIAL_COLORS && window.POTENTIAL_COLORS[s]) return s;
    if (s === "+24V" || s === "24V+" || s === "+24" || s === "24V" || s === "P24" || s === "L+") return "+24V";
    if (s === "0V" || s === "M" || s === "24V-" || s === "-24V" || s === "0" || s === "0VDC") return "0V";
    if (s === "地" || s === "接地" || s === "GND" || s === "E" || s === "PE") return "PE";
    if (s === "零" || s === "零线" || s === "中性线") return "N";
    if (s === "火" || s === "火线" || s === "相") return "L";
    return s;
  }
  var parent = {};
  function find(x) {
    if (parent[x] === undefined) parent[x] = x;
    while (parent[x] !== x) { parent[x] = parent[parent[x]]; x = parent[x]; }
    return x;
  }
  function union(a, b) { a = find(a); b = find(b); if (a !== b) parent[a] = b; }
  function k(cell, port) { return cell + "::" + (port === undefined || port === null ? "" : port); }

  // 1) 导线把两端端口并起来
  graph.getEdges().forEach(function (e) {
    var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
    if (d.isDimension || d.isTerminalJumper || d.isGeometricPrimitive) return;
    var s = (e.getSource && e.getSource()) || {}, t = (e.getTarget && e.getTarget()) || {};
    if (!s.cell || !t.cell) return;
    union(k(s.cell, s.port), k(t.cell, t.port));
  });

  // 2) 纯连接件内部端口互通
  var nodePorts = {};
  graph.getNodes().forEach(function (n) {
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    var st = d.symbolType || n.shape || "";
    var ports = [];
    try { ports = (n.getPorts ? n.getPorts() : []) || []; } catch (err) { ports = []; }
    var ids = ports.map(function (p) { return p.id; });
    nodePorts[n.id] = ids;
    if (st === "Wire_Jumper") {
      var pick = function (prefix) { return ids.filter(function (i) { return String(i).indexOf(prefix) === 0; }); };
      var h = pick("H"), v = pick("V");
      if (h.length > 1) union(k(n.id, h[0]), k(n.id, h[1]));
      if (v.length > 1) union(k(n.id, v[0]), k(n.id, v[1]));
      return;
    }
    if (!PT[st]) return;
    for (var i = 1; i < ids.length; i++) union(k(n.id, ids[0]), k(n.id, ids[i]));
  });

  // 3) 每个端口实际挂了哪些导线
  var wired = {};   // cell::port -> n
  graph.getEdges().forEach(function (e) {
    var d = (e.getData ? (e.getData() || {}) : (e.data || {}));
    if (d.isDimension || d.isTerminalJumper || d.isGeometricPrimitive) return;
    var s = (e.getSource && e.getSource()) || {}, t = (e.getTarget && e.getTarget()) || {};
    if (s.cell) wired[k(s.cell, s.port)] = (wired[k(s.cell, s.port)] || 0) + 1;
    if (t.cell) wired[k(t.cell, t.port)] = (wired[k(t.cell, t.port)] || 0) + 1;
  });

  // 4) 网络 → 电位集合（★ 电位要挂到该元件的**真实端口**上，不能用 "id::" 造一个孤立点）
  var netPot = {};
  var netMembers = {};
  graph.getNodes().forEach(function (n) {
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    var raw = d.potential || d.potentialName || (d.attributes || {})["电位名称"] || "";
    // 中断点的电位写在 label 上（"+24V"/"0V"/"L1"…）
    if (!raw && d.symbolType === "InterruptionPoint") raw = d.label || "";
    var key = potKey(raw);
    if (!key) return;
    var ids = nodePorts[n.id] || [];
    var anchor = ids.length ? k(n.id, ids[0]) : k(n.id, "");
    var root = find(anchor);
    netPot[root] = netPot[root] || {};
    netPot[root][key] = 1;
    (netMembers[root] = netMembers[root] || []).push(n.id + "(" + key + ")");
  });
  var reported = {};
  Object.keys(netPot).forEach(function (r) {
    var keys = Object.keys(netPot[r]);
    if (keys.length > 1 && !reported[r]) {
      reported[r] = 1;
      out.potConflict.push({ pot: keys.join(" / "), members: netMembers[r].join(", ") });
    }
  });

  // 5) 元件端口短路 + 端子悬空
  graph.getNodes().forEach(function (n) {
    var d = (n.getData ? (n.getData() || {}) : (n.data || {}));
    var st = d.symbolType || n.shape || "";
    if (st === "junction-dot" || d.isFrame || d.isTableForm || d.isGeometricPrimitive) return;
    var ids = nodePorts[n.id] || [];
    if (!ids.length) return;
    var withWire = ids.filter(function (i) { return wired[k(n.id, i)]; });
    if (st === "Terminal") {
      if (withWire.length === 1) out.dangling.push({ id: n.id, label: d.label || "", port: withWire[0] });
      return;
    }
    if (PT[st]) return;                     // 纯连接件不判短路
    // ★ 电源/控制器类元件豁免：PLC 的 1M( DI 公共端) 与 N(电源负极) 同接 0V、L 与 1L/2L 同接 +24V
    //   都是标准接法（端口本身就分属不同电源域，符号内部并不短接）。按"任意两端口同网"判定
    //   会把正确图纸判成短路（2026-10-18 实测误伤）→ 跳过短路判定；同网异电位检查仍然生效。
    if (/^(PLC_|PowerSupply_)/.test(st)) return;
    // 真实元件：两个及以上端口落在同一网络 = 被旁路短路
    if (withWire.length < 2) return;
    var groups = {};
    withWire.forEach(function (i) { (groups[find(k(n.id, i))] = groups[find(k(n.id, i))] || []).push(i); });
    Object.keys(groups).forEach(function (r) {
      if (groups[r].length >= 2) {
        out.shorts.push({ id: n.id, symbolType: st, label: d.label || "", ports: groups[r].join("+") });
      }
    });
  });

  out.nets = Object.keys(parent).length ? Object.keys(parent).reduce(function (acc, x) { var r = find(x); if (acc.indexOf(r) < 0) acc.push(r); return acc; }, []).length : 0;
  return out;
  } catch (err) { out.error = String(err && err.stack || err); return out; }
};
`;

async function main() {
  const proj = JSON.parse(readFileSync(ELECPROJ, "utf8"));

  // ★ 工程级电位索引（供页面内探针判定「电位定义点只在产生页出现一次」）：
  //   pot[POT] = { pdp: [定义页标题…], ip: [出现该电位中断点的页标题…] }
  const potIndex = {};
  const potKeyOf = (raw) => {
    let s = String(raw === undefined || raw === null ? "" : raw).trim().toUpperCase().replace(/\s+/g, "");
    if (!s) return "";
    if (s === "+24V" || s === "24V+" || s === "+24" || s === "24V" || s === "P24" || s === "L+") return "+24V";
    if (s === "0V" || s === "M" || s === "24V-" || s === "-24V" || s === "0" || s === "0VDC") return "0V";
    if (s === "地" || s === "接地" || s === "GND" || s === "E" || s === "PE") return "PE";
    if (s === "零" || s === "零线" || s === "中性线") return "N";
    if (s === "火" || s === "火线" || s === "相") return "L1";
    return s;
  };
  for (const pg of (proj.Pages || [])) {
    let doc; try { doc = JSON.parse(pg.JsonContent || "{}"); } catch { continue; }
    const title = String(pg.Title || "?");
    for (const c of (doc.cells || [])) {
      if (c.shape === "edge") continue;
      const d = c.data || {};
      const st = d.symbolType;
      if (st === "Potential_Definition_Point") {
        const key = potKeyOf(d.potentialName || (d.attributes || {})["电位名称"]);
        if (!key) continue;
        const e = (potIndex[key] = potIndex[key] || { pdp: [], ip: [] });
        if (!e.pdp.includes(title)) e.pdp.push(title);
      } else if (st === "InterruptionPoint") {
        const key = potKeyOf(d.label);
        if (!key) continue;
        const e = (potIndex[key] = potIndex[key] || { pdp: [], ip: [] });
        if (!e.ip.includes(title)) e.ip.push(title);
      }
    }
  }

  const browser = findBrowser();
  const port = await freePort();
  const W = 1600, H = 1000;
  const profile = resolve(process.env.TEMP || "/tmp", "wclear-" + Date.now());
  const child = spawn(browser, [
    "--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
    "--disable-extensions", "--allow-file-access-from-files", `--window-size=${W},${H}`,
    "--user-data-dir=" + profile, "--remote-debugging-port=" + port, "about:blank",
  ], { stdio: "ignore" });

  let ws;
  let totalViol = 0, totalEdges = 0, totalSelf = 0, totalOverlap = 0, totalCross = 0, totalDirBad = 0;
  let totalFanout = 0, totalPdpBad = 0, totalWireColorBad = 0;
  let totalShort = 0, totalDangling = 0, totalPotConflict = 0;
  let totalPdpDup = 0, totalUnpaired = 0, totalTEnd = 0;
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
    let ready = false;
    while (Date.now() < deadline) {
      await sleep(300);
      if (await ev("!!(window.graph && window.loadDiagram && window.__isRoutingTransparentNode)")) { ready = true; break; }
    }
    if (!ready) {
      console.error("✗ 前端页面 60 秒未就绪：" + INDEX_HTML);
      console.error("  确认 skill 的 runtime/Electrical/ 完整（含 index.html 与 js/）；或以 IDX_PATH 指定页面。");
      process.exit(2);
    }
    await ev(INJECT);
    await ev("window.__probePdpCtx = " + JSON.stringify({ pot: potIndex }));

    console.log(`体检工程：${proj.ProjectName || "?"}   前端：${INDEX_HTML.includes("bin") ? "【旧构建副本】" : "【源码】"}`);
    console.log("");
    for (const pg of (proj.Pages || [])) {
      // ONLY_PAGE=正则 → 只体检标题匹配的页（逐页调走线时的快速回路）
      if (process.env.ONLY_PAGE && !new RegExp(process.env.ONLY_PAGE).test(String(pg.Title))) continue;
      await ev(`window.loadDiagram(${JSON.stringify(pg.JsonContent)})`);
      // ★ 必须等渲染/路由落定：manhattan 的折线是渲染期算的，太早读 DOM 会读到
      //   尚未重算的初始直线（曾因此把"已绕开"的导线误报为穿元件）。
      await sleep(1200);
      const st = await ev("window.__probeWireClearance()");
      totalEdges += st.edges;
      totalViol += st.violations.length;
      totalSelf += st.selfPen.length;
      const tp = await ev("window.__probeWireTopology()");
      const dr = await ev("window.__probeWireDirection()");
      const pf = await ev("window.__probePortFanout(2)");
      const pr = await ev("window.__probePotentialRules()");
      const ir = await ev("window.__probeInterruptionRules()");
      const ni = await ev("window.__probeNetIntegrity()");
      if (ni && ni.error) { console.log('      !! 网表探针异常: ' + ni.error); }
      if (ir && ir.error) { console.log('      !! 中断点探针异常: ' + ir.error); }
      totalOverlap += tp.overlap.length;
      totalCross += tp.cross.length;
      totalDirBad += dr.bad.length;
      totalFanout += pf.bad.length;
      totalPdpBad += pr.pdpBad.length + pr.supplyMissing.length;
      totalWireColorBad += pr.wireBad.length;
      totalPdpDup += pr.pdpDup.length;
      totalUnpaired += ir.unpaired.length;
      totalTEnd += ir.tEnd.length;
      totalShort += ni.shorts.length;
      totalDangling += ni.dangling.length;
      totalPotConflict += ni.potConflict.length;
      const pageBad = st.violations.length || st.selfPen.length || tp.overlap.length || dr.bad.length ||
        pf.bad.length || pr.pdpBad.length || pr.supplyMissing.length || pr.wireBad.length ||
        pr.pdpDup.length || ir.unpaired.length || ir.tEnd.length ||
        ni.shorts.length || ni.dangling.length || ni.potConflict.length;
      const flag = pageBad ? "✗" : "✓";
      console.log(`${flag} ${String(pg.Title).padEnd(26, " ")} 导线 ${String(st.edges).padStart(2)}  ` +
        `障碍物 ${String(st.nodes - st.transparent).padStart(3)}  透明 ${String(st.transparent).padStart(2)}  ` +
        `路由 ${JSON.stringify(st.routed)}  穿元件 ${st.violations.length}  自穿透 ${st.selfPen.length}  ` +
        `共线 ${tp.overlap.length}  方向 ✗${dr.bad.length}  扇出 ✗${pf.bad.length}  ` +
        `电位 ✗${pr.pdpBad.length + pr.wireBad.length}  短路 ✗${ni.shorts.length + ni.potConflict.length}  ` +
        `悬空端子 ✗${ni.dangling.length}  成对 ✗${ir.unpaired.length}  末端 ✗${ir.tEnd.length}  ` +
        `交叉 ${tp.cross.length}(允许)`);
      st.violations.slice(0, 6).forEach((v) => {
        console.log("        how=" + v.how + " nPts=" + v.nPts + " pts=" + JSON.stringify(v.pts) + " src=" + v.src + ":" + v.srcPort + " tgt=" + v.tgt + ":" + v.tgtPort);
        console.log(`      · ${v.edge}${v.wireNumber ? " [" + v.wireNumber + "]" : ""} 穿过 ${v.through.join(", ")}`);
      });
      if (st.violations.length > 6) console.log(`      · … 其余 ${st.violations.length - 6} 条`);
      (st.selfPen || []).slice(0, 6).forEach((v) => {
        console.log(`      ○ ${v.edge}${v.wireNumber ? " [" + v.wireNumber + "]" : ""} 钻进 ${v.into.join(", ")}  pts=${JSON.stringify(v.pts)}`);
      });
      tp.overlap.slice(0, 8).forEach((v) => {
        console.log(`      ⊗ 共线(${v.axis}) 位置=${v.at} 区间=[${v.from},${v.to}]  ${v.a} ↔ ${v.b}`);
      });
      if (tp.overlap.length > 8) console.log(`      ⊗ … 其余 ${tp.overlap.length - 8} 处共线`);
      tp.cross.slice(0, 8).forEach((v) => {
        console.log(`      ⚠ 交叉 @${v.at}  ${v.a} ↔ ${v.b}`);
      });
      if (tp.cross.length > 8) console.log(`      ⚠ … 其余 ${tp.cross.length - 8} 处交叉`);
      dr.bad.slice(0, 8).forEach((v) => {
        console.log(`      ⇄ 方向不符 ${v.node}(${v.st} dir=${v.dir} 端口 ${v.port}) 应为 ${v.want} 实为 ${v.got}  [${v.edge}]`);
      });
      if (dr.bad.length > 8) console.log(`      ⇄ … 其余 ${dr.bad.length - 8} 处方向不符`);
      pf.bad.slice(0, 8).forEach((v) => {
        console.log(`      ⑃ 端口扇出 ${v.cell}(${v.symbolType} ${v.label || ""}) 端口 ${v.port} 挂了 ${v.wires} 根导线（>${pf.limit}，必须串端子分接）`);
      });
      if (pf.bad.length > 8) console.log(`      ⑃ … 其余 ${pf.bad.length - 8} 处端口扇出超标`);
      pr.supplyMissing.forEach((v) => {
        console.log(`      ⚡ 总进线缺电位定义点：本页有相位中断点 [${v}]，却没有任何 Potential_Definition_Point`);
      });
      pr.pdpDup.forEach((v) => {
        console.log(`      ⚡ 电位定义点重复：${v.pot} 在多个页都有 PDP（${v.pages}）—— 只应在产生页定义一次`);
      });
      ir.unpaired.forEach((v) => {
        console.log(`      ⇅ 中断点未成对：电位 ${v.pot} 本页只有 1 只中断点（${v.ids}）且无跨页参考 —— 必须成对出现`);
      });
      ir.tEnd.forEach((v) => {
        console.log(`      ⌐ 母线末端未收口：T 节点 ${v.id} 贯通端口 1=${v.p1 ? "已接" : "空"} / 2=${v.p2 ? "已接" : "空"} —— 应改用中断点或拐角结束`);
      });
      pr.pdpBad.slice(0, 8).forEach((v) => {
        console.log(`      ⚡ 电位定义点配色不符 ${v.id} 电位=${v.name} 实为 ${v.got}，应为 ${v.want}`);
      });
      if (pr.pdpBad.length > 8) console.log(`      ⚡ … 其余 ${pr.pdpBad.length - 8} 处电位定义点配色不符`);
      pr.wireBad.slice(0, 8).forEach((v) => {
        console.log(`      ⚡ 导线配色不符 ${v.edge}${v.wire ? " [" + v.wire + "]" : ""} 电位=${v.pot} 实为 ${v.got}，应为 ${v.want}`);
      });
      if (pr.wireBad.length > 8) console.log(`      ⚡ … 其余 ${pr.wireBad.length - 8} 处导线配色不符`);
      ni.shorts.slice(0, 8).forEach((v) => {
        console.log(`      ⛔ 短路 ${v.id}(${v.symbolType} ${v.label || ""}) 端口 ${v.ports} 落在同一网络 —— 元件被导线旁路`);
      });
      if (ni.shorts.length > 8) console.log(`      ⛔ … 其余 ${ni.shorts.length - 8} 处短路`);
      ni.potConflict.slice(0, 8).forEach((v) => {
        console.log(`      ⛔ 同网异电位：一个网络里同时存在 ${v.pot}`);
      });
      if (ni.potConflict.length > 8) console.log(`      ⛔ … 其余 ${ni.potConflict.length - 8} 处电位冲突`);
      ni.dangling.slice(0, 8).forEach((v) => {
        console.log(`      ⊥ 悬空端子 ${v.id}（${v.label || ""}）只有端口 ${v.port} 接了导线，另一端空着`);
      });
      if (ni.dangling.length > 8) console.log(`      ⊥ … 其余 ${ni.dangling.length - 8} 处悬空端子`);
      // DUMP_PAGE=正则 → 只导出标题匹配的页的导线折线；DUMP_WIRES=1 → 默认导出四张 I/O 页
      const dumpRe = process.env.DUMP_PAGE
        ? new RegExp(process.env.DUMP_PAGE)
        : (process.env.DUMP_WIRES ? /数字量输入|模拟量输入|模拟量输出|数字量输出/ : null);
      if (dumpRe && dumpRe.test(String(pg.Title))) {
        tp.wires.forEach((w) => {
          console.log(`      › ${w.id}${w.wire ? "[" + w.wire + "]" : ""} ` +
            w.pts.map((p) => Math.round(p.x) + "," + Math.round(p.y)).join(" → "));
        });
      }
    }
    console.log("");
    console.log(`合计：导线 ${totalEdges} 条，穿元件 ${totalViol} 处，自穿透 ${totalSelf} 处，导线共线 ${totalOverlap} 处，方向不符 ${totalDirBad} 处；` +
      `端口扇出超标 ${totalFanout} 处，电位定义点/总进线 ${totalPdpBad} 处，电位重复定义 ${totalPdpDup} 处，导线配色 ${totalWireColorBad} 处；` +
      `短路 ${totalShort} 处，同网异电位 ${totalPotConflict} 处，悬空端子 ${totalDangling} 处；` +
      `中断点未成对 ${totalUnpaired} 处，母线末端未收口 ${totalTEnd} 处；` +
      `交叉 ${totalCross} 处（允许：不同电位交叉=不连接，EPLAN 常规画法）`);
    const okAll = !totalViol && !totalSelf && !totalOverlap && !totalDirBad &&
      !totalFanout && !totalPdpBad && !totalWireColorBad && !totalPdpDup &&
      !totalUnpaired && !totalTEnd &&
      !totalShort && !totalDangling && !totalPotConflict;
    console.log(okAll
      ? "结果：无穿元件 / 无共线 / 方向一致 / 端口扇出≤2 / 总进线有电位定义点且相位配色正确 / PDP 只在产生页定义一次 / 中断点成对 / 母线末端收口 / 无短路 / 无悬空端子 ✔"
      : "结果：存在导线缺陷 ✘");
    if (!okAll) process.exitCode = 1;
  } finally {
    try { ws && ws.close(); } catch { /* ignore */ }
    try { child.kill(); } catch { /* ignore */ }
    // ★ 回收 Chrome 临时 profile（每次约 57MB，不删会把系统盘塞满）
    for (let _k = 0; _k < 10; _k++) { try { rmSync(profile, { recursive: true, force: true }); break; } catch { try { Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 250); } catch { } } }
  }
}
main().catch((e) => { console.error("运行失败: " + (e?.stack || e)); process.exit(2); });
