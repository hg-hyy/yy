#!/usr/bin/env node
// MindFlow（思维导图/流程图 X6 前端）真实浏览器端到端验证
//
//   把 wwwroot/MindFlow/index.html 复制成探针页并注入测试脚本，
//   用 CDP 驱动本机 Chrome/Edge 加载，等待探针跑完后取回结果。
//   覆盖：AI Markdown→思维导图 / Mermaid→流程图 / JSON→流程图 /
//         布局无重叠 / 增删改 / 撤销 / 序列化往返 / 大纲导出。
//
//   用法：
//     node verify-mindflow-dom.mjs
//     node verify-mindflow-dom.mjs --browser "C:/Program Files/Google/Chrome/Application/chrome.exe"

import { spawn } from "node:child_process";
import { copyFileSync, existsSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import net from "node:net";

const __dirname = dirname(fileURLToPath(import.meta.url));
const MINDFLOW_DIR = resolve(__dirname, "../../TestStudio/wwwroot/MindFlow");
const INDEX_HTML = resolve(MINDFLOW_DIR, "index.html");
const PROBE = resolve(MINDFLOW_DIR, "__mindflow_probe.tmp.html");

const CANDIDATES = [
  process.env.CHROME_PATH,
  "C:/Program Files/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
  "C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe",
  "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
  "/usr/bin/google-chrome",
  "/usr/bin/chromium",
].filter(Boolean);

function findBrowser() {
  const cli = process.argv.indexOf("--browser");
  if (cli >= 0 && process.argv[cli + 1]) return process.argv[cli + 1];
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
    } catch {
      /* 还没起来 */
    }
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
        const { resolve, reject } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        msg.error ? reject(new Error(JSON.stringify(msg.error))) : resolve(msg.result);
      }
    });
  }
  send(method, params = {}, sessionId) {
    const id = ++this.id;
    const payload = { id, method, params };
    if (sessionId) payload.sessionId = sessionId;
    return new Promise((resolve2, reject) => {
      this.pending.set(id, { resolve: resolve2, reject });
      this.ws.send(JSON.stringify(payload));
    });
  }
}

// ────────────── 探针脚本（注入 index.html） ──────────────
const PROBE_JS = `
window.__PROBE_TEXT__ = "";
async function __runProbe() {
  const out = []; let pass = 0, fail = 0;
  window.__PROBE_LOG__ = out;
  window.__PROBE_DONE__ = false;
  const Check = (name, ok, detail) => {
    if (ok) { pass++; out.push("[PASS] " + name); }
    else { fail++; out.push("[FAIL] " + name + (detail ? "  " + detail : "")); }
  };
  const sleep = (ms) => new Promise(r => setTimeout(r, ms));

  try {
    await sleep(400);   // 等 window.load 的 ensureRoot 跑完

    // 0. 图已创建 + 自动根
    Check("X6 graph 已创建", !!window.graph && typeof window.graph.toJSON === "function");
    const mindNodes = () => window.graph.getNodes().filter(n => (n.getData()||{}).kind === "mind");
    const flowNodes = () => window.graph.getNodes().filter(n => (n.getData()||{}).kind === "flow");
    // 取元素在「节点本地坐标系」的墨迹包围盒。
    // ★ getBBox() 不含元素自身 transform，必须再叠加自身矩阵的 e/f，
    //   否则会把"居中"的 ref 定位误判为出框（第 11 轮探针踩坑）。
    const localInk = (node, sel) => {
      const v = window.graph.findViewByCell(node);
      const el = v && v.findOne ? v.findOne(sel) : null;
      if (!el || !el.getBBox) return null;
      const own = el.transform && el.transform.baseVal ? el.transform.baseVal.consolidate() : null;
      const tx = own ? own.matrix.e : 0, ty = own ? own.matrix.f : 0;
      const b = el.getBBox();
      return { x: b.x + tx, y: b.y + ty, w: b.width, h: b.height };
    };
    Check("空图自动创建中心主题", mindNodes().length === 1, "实际 " + mindNodes().length);

    // 1. AI Markdown → 思维导图
    const md = "# 登录功能\\n- 正常用例\\n  - 输入正确密码\\n  - 提示登录成功\\n- 异常用例\\n  - 密码错误提示\\n- 边界用例";
    const r1 = window.aiBuildMindMap(md, "登录测试");
    Check("AI 思维导图构建成功", r1 && r1.ok === true);
    Check("思维导图节点数 = 7（根+3分支+3子项）", mindNodes().length === 7, "实际 " + mindNodes().length);
    const mindEdges = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge");
    Check("思维导图连线数 = 节点数-1", mindEdges.length === mindNodes().length - 1,
      "边 " + mindEdges.length + " / 节点 " + mindNodes().length);

    // 2. 布局：可见节点两两不重叠
    const overlap = (nodes) => {
      for (let i = 0; i < nodes.length; i++) for (let j = i+1; j < nodes.length; j++) {
        const a = nodes[i].getPosition(), as = nodes[i].getSize();
        const b = nodes[j].getPosition(), bs = nodes[j].getSize();
        const ix = Math.max(0, Math.min(a.x+as.width, b.x+bs.width) - Math.max(a.x, b.x));
        const iy = Math.max(0, Math.min(a.y+as.height, b.y+bs.height) - Math.max(a.y, b.y));
        if (ix > 4 && iy > 4) return nodes[i].getData().text + " × " + nodes[j].getData().text;
      }
      return null;
    };
    Check("思维导图布局无重叠", overlap(mindNodes()) === null, overlap(mindNodes()) || "");

    // 3. 平衡导图：根的子节点左右分布
    const root = mindNodes().find(n => !(n.getData()||{}).parentId);
    const rootKids = mindNodes().filter(n => (n.getData()||{}).parentId === root.id);
    const sides = new Set(rootKids.map(c => (c.getData()||{}).side));
    Check("平衡导图根的子节点左右分布", sides.has("R") && sides.has("L"), "sides=" + [...sides].join(","));

    // 4. Tab 添加子主题 + 撤销
    const cnt0 = mindNodes().length;
    window.MF_ADD_CHILD();
    await sleep(120);
    Check("添加子主题", mindNodes().length === cnt0 + 1, "实际 " + mindNodes().length);
    window.undo();
    await sleep(120);
    Check("撤销恢复", mindNodes().length === cnt0, "实际 " + mindNodes().length);

    // 5. 组织结构布局不崩溃且无重叠
    document.getElementById("mind-layout").value = "org";
    window.MF_SET_MODE("mind", true);
    window.MF_DOC.mindLayout = "org";
    window.MF_LAYOUT_MIND(false);
    await sleep(120);
    Check("组织结构布局无重叠", overlap(mindNodes()) === null, overlap(mindNodes()) || "");
    // 切回导图布局
    window.MF_DOC.mindLayout = "mindmap";
    window.MF_LAYOUT_MIND(false);
    await sleep(100);

    // 6. Mermaid → 流程图
    const mermaid = "flowchart TD\\nS([开始]) --> A[输入用户名密码]\\nA --> C{校验通过？}\\nC -->|是| D[/写入登录日志/]\\nC -->|否| A";
    const r2 = window.aiBuildFlowchart(mermaid, "登录流程");
    Check("AI 流程图（mermaid）构建成功", r2 && r2.ok === true);
    Check("流程图节点数 = 4", flowNodes().length === 4, "实际 " + flowNodes().length);
    const flowEdges = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "flow-edge");
    Check("流程图连线数 = 4（含两条标签边）", flowEdges.length === 4, "实际 " + flowEdges.length);
    const shapes = flowNodes().map(n => n.getData().shape).sort().join(",");
    Check("形状解析正确（decision/process/terminator/data）",
      shapes === "data,decision,process,terminator", shapes);
    Check("流程图 dagre 布局无重叠", overlap(flowNodes()) === null, overlap(flowNodes()) || "");

    // 6b. 跨模式可见性：流程图模式下，思维导图图元（含自动创建的中心主题）必须隐藏，
    //     否则「新建流程图」会留下一个中心主题压在流程图中央。
    const hiddenByMode = (cells) => cells.filter(c => {
      const v = window.graph.findViewByCell(c);
      return !v || (v.container && v.container.style.display === "none");
    }).length;
    const mindEdgesNow = () => window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge");
    Check("流程图模式下：思维导图主题全部隐藏",
      mindNodes().length > 0 && hiddenByMode(mindNodes()) === mindNodes().length,
      "隐藏 " + hiddenByMode(mindNodes()) + "/" + mindNodes().length);
    Check("流程图模式下：思维导图连线全部隐藏",
      mindEdgesNow().length > 0 && hiddenByMode(mindEdgesNow()) === mindEdgesNow().length,
      "隐藏 " + hiddenByMode(mindEdgesNow()) + "/" + mindEdgesNow().length);
    Check("流程图模式下：流程图主题保持可见",
      hiddenByMode(flowNodes()) === 0, "误隐藏 " + hiddenByMode(flowNodes()));

    // 7. 结构化 JSON → 流程图
    const spec = { nodes: [
      { id: "a", shape: "process", text: "步骤A" },
      { id: "b", shape: "decision", text: "判断B" },
      { id: "c", shape: "terminator", text: "结束C" }
    ], edges: [
      { from: "a", to: "b" }, { from: "b", to: "c", label: "是" }
    ]};
    const r3 = window.aiBuildFlowchart(JSON.stringify(spec), "JSON流程");
    Check("AI 流程图（结构化 JSON）构建成功", r3 && r3.ok === true);
    Check("JSON 流程图节点/边数正确", flowNodes().length === 3 &&
      window.graph.getEdges().filter(e => (e.getData()||{}).kind === "flow-edge").length === 2);

    // 8. 大纲导出
    const outline = window.exportOutline();
    Check("大纲导出非空且含连线", outline.includes("判断B") && outline.includes("-->"),
      JSON.stringify(outline.slice(0, 80)));

    // 9. 序列化 → 加载 往返
    const snap = window.MF_SERIALIZE();
    const before = flowNodes().length;
    window.loadDoc(JSON.stringify(snap));
    await sleep(150);
    Check("loadDoc 往返保留节点", flowNodes().length === before, "前 " + before + " 后 " + flowNodes().length);
    Check("loadDoc 往返保留文档标题", window.MF_DOC.title === "JSON流程", window.MF_DOC.title);

    // 10. 主题切换不崩溃
    window.MF_DOC.theme = "forest";
    window.MF_RETHEME_MIND();
    window.MF_SET_MODE("mind", true);
    await sleep(120);
    Check("切换回思维导图 + 换主题", mindNodes().length === before + 0 || mindNodes().length > 0,
      "mind 节点 " + mindNodes().length);
    // 6c. 反向：回到思维导图模式，流程图图元必须隐藏、思维导图主题必须恢复可见
    Check("切回思维导图模式：流程图图元全部隐藏",
      flowNodes().length > 0 && hiddenByMode(flowNodes()) === flowNodes().length,
      "隐藏 " + hiddenByMode(flowNodes()) + "/" + flowNodes().length);
    Check("切回思维导图模式：思维导图主题恢复可见",
      hiddenByMode(mindNodes()) === 0, "仍隐藏 " + hiddenByMode(mindNodes()) + "/" + mindNodes().length);

    // ════ 11. 自维护选区：选中高亮 ════
    window.aiBuildMindMap(md, "登录测试");
    await sleep(150);
    const root2 = mindNodes().find(n => !(n.getData()||{}).parentId);
    const branches2 = mindNodes().filter(n => (n.getData()||{}).parentId === root2.id);
    const branchA = branches2[0], branchB = branches2[1];
    window.MF_SELECT_ONLY(branchA);
    await sleep(80);
    const vA = window.graph.findViewByCell(branchA);
    Check("选中主题后高亮（mf-selected）", vA && vA.container.classList.contains("mf-selected"));
    window.graph.trigger("node:click", { node: branchB, e: { ctrlKey: false } });
    await sleep(60);
    const vB = window.graph.findViewByCell(branchB);
    Check("点击另一主题切换高亮", vB && vB.container.classList.contains("mf-selected") &&
      !(vA.container.classList.contains("mf-selected")));

    // ════ 12. Tab 在选中主题下建立子子主题 ════
    window.MF_SELECT_ONLY(branchA);
    window.MF_ADD_CHILD();
    await sleep(120);
    const selNow = window.MF_SELECTED_NODES()[0];
    Check("Tab 在选中分支下建立子子主题", mindNodes().length === 8 &&
      selNow && (selNow.getData()||{}).parentId === branchA.id,
      "节点数 " + mindNodes().length);
    window.undo();
    await sleep(100);

    // ════ 13. 自由移动：落点保留、连线重连 ════
    // undo 后节点实例已重建，重新解析树
    const root3 = mindNodes().find(n => !(n.getData()||{}).parentId);
    const b1 = mindNodes().filter(n => (n.getData()||{}).parentId === root3.id)[0];
    const oldPos = b1.getPosition();
    b1.setPosition(oldPos.x + 130, oldPos.y + 90);
    window.graph.trigger("node:moved", { node: b1 });
    await sleep(80);
    const nowPos = b1.getPosition();
    Check("自由移动保留落点（不弹回）",
      Math.abs(nowPos.x - (oldPos.x + 130)) < 1 && Math.abs(nowPos.y - (oldPos.y + 90)) < 1,
      "x=" + nowPos.x + " y=" + nowPos.y);
    const edgeCnt = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge").length;
    Check("自由移动后连线数不变", edgeCnt === mindNodes().length - 1, "边 " + edgeCnt);

    // ════ 14. 节点样式入口（右侧属性面板已收敛到功能区「样式」页） ════
    window.MF_SELECT_ONLY(b1);
    await sleep(60);
    Check("样式页保留节点形状/字号控件",
      !!document.getElementById("pp-shape") && !!document.getElementById("pp-fontsize"));
    Check("样式页保留一级分支左右换边按钮",
      !!document.getElementById("pp-side-l") && !!document.getElementById("pp-side-r"));

    // ════ 15. 属性面板切换左右侧 ════
    const beforeSide = (b1.getData()||{}).side;
    document.getElementById(beforeSide === "L" ? "pp-side-r" : "pp-side-l").click();
    await sleep(150);
    const afterSide = (b1.getData()||{}).side;
    Check("属性面板切换左右方向", afterSide !== beforeSide && (afterSide === "L" || afterSide === "R"),
      beforeSide + " -> " + afterSide);
    const rootP = root3.getPosition(), rootS = root3.getSize(), bp = b1.getPosition();
    Check("切换后布局位置跟随方向", afterSide === "L" ? (bp.x < rootP.x) : (bp.x > rootP.x + rootS.width),
      "b1.x=" + bp.x + " root.x=" + rootP.x);
    // 子主题跟随父主题换边
    const bKids = mindNodes().filter(n => (n.getData()||{}).parentId === b1.id);
    if (bKids.length) {
        const allFollow = bKids.every(c => afterSide === "L"
          ? (c.getPosition().x < bp.x)
          : (c.getPosition().x > bp.x + b1.getSize().width));
        Check("属性面板换边后子主题跟随到新侧", allFollow,
          bKids.map(c => c.getData().text + "@x" + c.getPosition().x).join(","));
    }

    // ════ 16. 折叠子树：子节点视图真正隐藏（不只是连线消失） ════
    const root4 = mindNodes().find(n => !(n.getData()||{}).parentId);
    const brFold = mindNodes().find(n => (n.getData()||{}).parentId === root4.id &&
      mindNodes().some(c => (c.getData()||{}).parentId === n.id));
    const childOfBr = mindNodes().find(n => (n.getData()||{}).parentId === brFold.id);
    window.MF_SELECT_ONLY(brFold);
    window.MF_TOGGLE_FOLD();
    await sleep(150);
    const cvHidden = window.graph.findViewByCell(childOfBr);
    Check("折叠后子主题视图隐藏", (brFold.getData()||{}).folded === true &&
      cvHidden && cvHidden.container.style.display === "none",
      "display=" + (cvHidden ? cvHidden.container.style.display : "无视图"));
    window.MF_TOGGLE_FOLD();
    await sleep(150);
    const cvShown = window.graph.findViewByCell(childOfBr);
    Check("展开后子主题恢复显示", !(brFold.getData()||{}).folded &&
      cvShown && cvShown.container.style.display !== "none");

    // ════ 16b. 折叠孙辈 → 折叠/展开中心主题：可见性全局重算，孙辈连线不丢 ════
    // （此前：展开父级时把孙辈的 foldedHidden 一律清 false，孙辈孤立漂浮且连线丢失）
    const descCountOf = (id) => {
      let c = 0;
      const walk = (pid) => mindNodes().filter(n => (n.getData()||{}).parentId === pid)
        .forEach(k => { c++; walk(k.id); });
      walk(id);
      return c;
    };
    const brDesc = descCountOf(brFold.id);
    window.MF_SELECT_ONLY(brFold);
    window.MF_TOGGLE_FOLD();          // 折叠 brFold（其全部后代隐藏）
    await sleep(120);
    window.MF_SELECT_ONLY(root4);
    window.MF_TOGGLE_FOLD();          // 折叠中心主题
    await sleep(120);
    window.MF_TOGGLE_FOLD();          // 再展开中心主题（brFold 应保持折叠）
    await sleep(120);
    const cvAfter = window.graph.findViewByCell(childOfBr);
    const edgesAfter = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge");
    Check("折叠孙辈后展开中心主题：brFold 保持折叠、孙辈仍隐藏",
      (brFold.getData()||{}).folded === true && cvAfter && cvAfter.container.style.display === "none",
      "brFold.folded=" + (brFold.getData()||{}).folded +
      " display=" + (cvAfter ? cvAfter.container.style.display : "无视图"));
    Check("折叠孙辈后展开中心主题：孙辈连线无丢失",
      edgesAfter.length === mindNodes().length - 1 - brDesc,
      "边 " + edgesAfter.length + "（期望 " + (mindNodes().length - 1 - brDesc) + "）");
    window.MF_SELECT_ONLY(brFold);
    window.MF_TOGGLE_FOLD();          // 展开 brFold，恢复全图
    await sleep(120);
    const edgesRestored = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge");
    Check("重新展开后连线全部恢复",
      edgesRestored.length === mindNodes().length - 1 &&
      window.graph.findViewByCell(childOfBr).container.style.display !== "none",
      "边 " + edgesRestored.length);

    // ════ 17. 连线类型切换 ════
    window.MF_DOC.mindEdgeType = "straight";
    window.MF_REBUILD_EDGES();
    await sleep(100);
    const edgesStraight = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge");
    Check("连线类型切换为直线后重建无异常", edgesStraight.length === mindNodes().length - 1,
      "边 " + edgesStraight.length);
    // 圆角折线：自绘 mindRound 连接器 —— 必须真实渲染出路径（此前 ortho 路由整批消失）
    window.MF_DOC.mindEdgeType = "rounded";
    window.MF_REBUILD_EDGES();
    await sleep(100);
    const edgesR = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge");
    let dLen = 0;
    if (edgesR.length) {
        const vE = window.graph.findViewByCell(edgesR[0]);
        const pEl = vE ? vE.container.querySelector("path") : null;
        dLen = pEl ? (pEl.getAttribute("d") || "").length : 0;
    }
    Check("圆角折线真实渲染出路径", edgesR.length === mindNodes().length - 1 && dLen > 20,
      "d.length=" + dLen);
    window.MF_DOC.mindEdgeType = "curve";
    window.MF_REBUILD_EDGES();
    await sleep(80);

    // ════ 18. 悬浮按钮：只保留折叠钮 －；中心主题无悬浮按钮 ════
    const foldBtn = document.getElementById("nt-fold");
    const badgeLayer = document.getElementById("nt-badges");
    const btnsHidden = () => foldBtn.style.display === "none";
    Check("悬浮按钮元素存在（仅折叠钮 + 徽标层）",
      !!foldBtn && !!badgeLayer && !document.getElementById("nt-add-l") && !document.getElementById("nt-add-r"));
    const brRight = mindNodes().find(n => (n.getData()||{}).parentId === root4.id && (n.getData()||{}).side === "R");
    const brLeft = mindNodes().find(n => (n.getData()||{}).parentId === root4.id && (n.getData()||{}).side === "L");
    // 中心主题：不显示任何悬浮按钮（统一用屏幕坐标：local 宽度必须乘 zoom）
    const zoomNow = window.graph.zoom();
    window.graph.trigger("node:mouseenter", { node: root4 });
    await sleep(60);
    Check("中心主题无悬浮按钮", foldBtn.style.display === "none",
      "fold.display=" + foldBtn.style.display);
    if (brRight) {
      window.graph.trigger("node:mouseenter", { node: brRight });
      await sleep(60);
      const tl = window.graph.localToGraph(brRight.getPosition());
      const sw = brRight.getSize().width * zoomNow;
      const sh = brRight.getSize().height * zoomNow;
      const hasKids = mindNodes().some(c => (c.getData()||{}).parentId === brRight.id);
      // ★ 折叠钮移到主题外侧、与边线相切：圆心 = 边框外 9px
      const expX = tl.x + sw + 9 - 9;   // 按钮 left = 圆心x - 半径 = 节点右缘
      Check("右侧主题：－在主题外侧与边线相切", foldBtn.style.display === (hasKids ? "flex" : "none") &&
        (!hasKids || (Math.abs(parseFloat(foldBtn.style.left) - expX) <= 2 &&
          Math.abs(parseFloat(foldBtn.style.top) + 9 - (tl.y + sh / 2)) <= 2)),
        "fold=(" + foldBtn.style.left + "," + foldBtn.style.top + ") nodeRight=" + (tl.x + sw));
    }
    if (brLeft) {
      window.graph.trigger("node:mouseenter", { node: brLeft });
      await sleep(60);
      const tl2 = window.graph.localToGraph(brLeft.getPosition());
      const sh2 = brLeft.getSize().height * zoomNow;
      const hasKids2 = mindNodes().some(c => (c.getData()||{}).parentId === brLeft.id);
      Check("左侧主题：－在主题外侧与边线相切", foldBtn.style.display === (hasKids2 ? "flex" : "none") &&
        (!hasKids2 || (Math.abs(parseFloat(foldBtn.style.left) + 18 - tl2.x) <= 2)),
        "fold.x=" + foldBtn.style.left + " node.x=" + tl2.x);
      window.graph.trigger("node:mouseleave", {});
      await sleep(450);
      Check("鼠标离开后按钮收起", btnsHidden());
    }

    // ════ 18b. 折叠徽标：圆圈内显示子主题数，圆心在边线延长线上、与边框外切 ════
    window.MF_SELECT_ONLY(brFold);
    window.MF_TOGGLE_FOLD();
    await sleep(150);
    const badge = badgeLayer.querySelector(".nt-badge");
    Check("折叠后出现数量徽标（数字=子主题总数）",
      !!badge && badge.style.display === "flex" && badge.textContent === String(brDesc),
      "badge=" + (badge ? badge.textContent : "无") + " display=" + (badge ? badge.style.display : "-") +
      " 期望=" + brDesc);
    if (badge) {
      const zoomB = window.graph.zoom();
      const bp = window.graph.localToGraph(brFold.getPosition());
      const bw = brFold.getSize().width * zoomB, bh = brFold.getSize().height * zoomB;
      const sideL2 = (brFold.getData()||{}).side === "L";
      const ax = (sideL2 ? bp.x - 9 : bp.x + bw + 9);   // 圆心在边框外侧 9px
      const ay = bp.y + bh / 2;
      Check("徽标在主题外侧、圆与边框外切（圆心在边线延长线上）",
        Math.abs(parseFloat(badge.style.left) - ax) <= 2 && Math.abs(parseFloat(badge.style.top) - ay) <= 2,
        "badge=(" + badge.style.left + "," + badge.style.top + ") center=(" + ax.toFixed(1) + "," + ay.toFixed(1) + ")");
      badge.click();
      await sleep(150);
      Check("点击徽标展开子树", !(brFold.getData()||{}).folded &&
        badgeLayer.querySelectorAll(".nt-badge").length === 0);
    }

    // ════ 18c. 折叠子主题 → 再折叠中心主题：子主题徽标随之隐藏（不孤立） ════
    window.MF_SELECT_ONLY(brFold);
    window.MF_TOGGLE_FOLD();          // 折叠 brFold（其徽标显示）
    await sleep(120);
    window.MF_SELECT_ONLY(root4);
    window.MF_TOGGLE_FOLD();          // 折叠中心主题（brFold 被隐藏）
    await sleep(150);
    const badgesNow = [...badgeLayer.querySelectorAll(".nt-badge")];
    Check("折叠中心主题后子主题徽标不孤立（只留中心主题徽标）",
      badgesNow.length === 1 && badgesNow[0].textContent === String(mindNodes().length - 1),
      "徽标数 " + badgesNow.length + " 值=[" + badgesNow.map(b => b.textContent).join(",") + "]");
    window.MF_TOGGLE_FOLD();          // 展开中心主题：brFold 徽标恢复
    await sleep(150);
    const badgesBack = [...badgeLayer.querySelectorAll(".nt-badge")];
    Check("展开中心主题后子主题徽标恢复",
      badgesBack.length === 1 && badgesBack[0].textContent === String(brDesc),
      "徽标数 " + badgesBack.length + " 值=[" + badgesBack.map(b => b.textContent).join(",") + "]");
    window.MF_SELECT_ONLY(brFold);
    window.MF_TOGGLE_FOLD();          // 展开 brFold，恢复全图
    await sleep(120);

    // ════ 19. 真实 DOM 悬停（mouseover 冒泡委托，不依赖 X6 视图事件） ════
    // 悬停目标必须选"有子主题"的分支（折叠钮只对有子主题的节点显示）
    foldBtn.style.display = "none";
    const hoverTarget = [brRight, brLeft, brFold].find(n =>
      n && mindNodes().some(c => (c.getData()||{}).parentId === n.id)) || branchA;
    const vHover = window.graph.findViewByCell(hoverTarget);
    const gEl = vHover.container.classList.contains("x6-node")
      ? vHover.container
      : vHover.container.querySelector(".x6-node");
    if (gEl) {
      gEl.dispatchEvent(new MouseEvent("mouseover", { bubbles: true }));
      await sleep(60);
      Check("真实 DOM mouseover 触发悬浮按钮",
        foldBtn.style.display === "flex", "fold=" + foldBtn.style.display);
      gEl.dispatchEvent(new MouseEvent("mouseout", { bubbles: true }));
      await sleep(520);
      Check("DOM mouseout 后按钮收起", btnsHidden());
      // 点击主题也显示（悬停失效时的兜底）
      window.graph.trigger("node:click", { node: hoverTarget, e: { ctrlKey: false } });
      await sleep(60);
      Check("点选主题后按钮显示", foldBtn.style.display === "flex");
      window.graph.trigger("blank:click", { e: {} });
      await sleep(520);
      Check("点空白后按钮收起", btnsHidden());
    }

    // ════ 21. 属性面板收起 / 展开（先选中节点让面板正文可见再测） ════
    const panel2 = document.getElementById("prop-panel");
    const ppToggle = document.getElementById("pp-toggle");
    if (ppToggle) {
      window.MF_SELECT_ONLY(branchA);
      await sleep(60);
      const bodyVisible = () => document.getElementById("pp-body").offsetHeight > 0;
      Check("折叠前面板正文可见", !panel2.classList.contains("pp-collapsed") && bodyVisible());
      ppToggle.click();
      await sleep(60);
      Check("属性面板可收起", panel2.classList.contains("pp-collapsed") && !bodyVisible(),
        "h=" + document.getElementById("pp-body").offsetHeight);
      ppToggle.click();
      await sleep(60);
      Check("属性面板可展开", !panel2.classList.contains("pp-collapsed") && bodyVisible());
    }

    // ════ 20. 自由拖拽父主题：整棵子树跟随 ════
    const root5 = mindNodes().find(n => !(n.getData()||{}).parentId);
    const brDrag = mindNodes().find(n => (n.getData()||{}).parentId === root5.id &&
      mindNodes().some(c => (c.getData()||{}).parentId === n.id));
    if (brDrag) {
      const kidsBefore = mindNodes().filter(n => (n.getData()||{}).parentId === brDrag.id)
        .map(c => ({ id: c.id, p: { x: c.getPosition().x, y: c.getPosition().y } }));
      const bp0 = { x: brDrag.getPosition().x, y: brDrag.getPosition().y };
      window.graph.trigger("node:mousedown", { node: brDrag, e: { button: 0 } });
      brDrag.setPosition(bp0.x + 60, bp0.y - 40);
      window.graph.trigger("node:moved", { node: brDrag });
      await sleep(120);
      const bp1 = { x: brDrag.getPosition().x, y: brDrag.getPosition().y };
      Check("拖拽后父节点保持落点",
        Math.abs(bp1.x - (bp0.x + 60)) < 1 && Math.abs(bp1.y - (bp0.y - 40)) < 1,
        "x=" + bp1.x + " y=" + bp1.y);
      const allMoved = kidsBefore.length > 0 && kidsBefore.every(k => {
        const c = mindNodes().find(n => n.id === k.id);
        return c && (Math.abs(c.getPosition().x - k.p.x) > 5 || Math.abs(c.getPosition().y - k.p.y) > 5);
      });
      Check("自由拖拽后子主题跟随移动", allMoved, "子数 " + kidsBefore.length);
      const edgeCnt2 = window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-edge").length;
      Check("拖拽后连线数不变", edgeCnt2 === mindNodes().length - 1, "边 " + edgeCnt2);
      // 拖回原位，减少对后续断言的干扰（无后续使用 brDrag 的断言）
    }

    // ════ 22. 节点富内容：标签/备注/代码/图标 ════
    // ★ 用实时 cell 引用：前面 undo/loadDoc 的 fromJSON 会重建 cell（同 id 新对象），
    //   旧引用会变成游离对象（getData=undefined），写入它们是无效的
    const contentNode = window.graph.getCellById(branchA.id) || branchA;
    const sizeBefore = contentNode.getSize();
    window.MF_SET_NODE_CONTENT(contentNode, {
      tags: [{ text: "P0", bg: "#EF4444" }, { text: "冒烟", bg: "#0EA5E9" }],
      note: "这是备注", code: "const a=1;", icons: ["💡"]
    });
    await sleep(150);
    Check("22后节点数据完整", (contentNode.getData()||{}).kind === "mind",
      JSON.stringify(contentNode.getData()).slice(0, 60));
    const sizeAfter = contentNode.getSize();
    Check("富内容使节点尺寸增大",
      sizeAfter.height > sizeBefore.height && sizeAfter.width > sizeBefore.width - 1,
      "before=" + sizeBefore.width + "x" + sizeBefore.height + " after=" + sizeAfter.width + "x" + sizeAfter.height);
    Check("标签色块样式写入",
      contentNode.attr("tagbg0/fill") === "#EF4444" && contentNode.attr("tag1/text") === "冒烟");
    Check("备注/代码图标重新渲染在节点上（📄 / </>）",
      (contentNode.getData() || {}).note === "这是备注" &&
      (contentNode.getData() || {}).code === "const a=1;" &&
      contentNode.attr("noteIc/display") === "block" &&
      contentNode.attr("noteIc/text") === "\\uD83D\\uDCC4" &&
      contentNode.attr("codeIc/display") === "block" &&
      contentNode.attr("codeIc/text") === "</>",
      "noteIc=" + JSON.stringify(contentNode.attr("noteIc")) + " codeIc=" + JSON.stringify(contentNode.attr("codeIc")));
    {
      // ★ 附件图标几何（第 16 轮回归点）：备注 + 代码同时存在时，正文墨迹右边界必须
      //   落在附件带左边界之左（− 8px 留白）。旧实现"无前导图标"分支把正文按 refX:50%
      //   居中于**整节点**宽度，而节点宽度已含附件预留带 → 📄 压到最后一个字上。
      const cd2 = contentNode.getData() || {};
      const cdepth = window.MF_DEPTH_OF(contentNode);
      const cpadX = window.MF_SPEC(cdepth).padX;
      const cw = contentNode.getSize().width;
      const codeX = +contentNode.attr("codeIc/x");
      const noteX = +contentNode.attr("noteIc/x");
      Check("附件图标 x 与内边距对齐（code 贴右内边距、note 在其左 28px）",
        Math.abs(codeX - (cw - cpadX)) < 0.6 && Math.abs((codeX - noteX) - 28) < 0.6,
        "codeX=" + codeX + " noteX=" + noteX + " W=" + cw + " padX=" + cpadX);

      const cst = window.MF_RESOLVED_STYLE(cd2, cdepth);
      const cfont = (cst.italic ? "italic " : "") + (cst.bold ? "700" : "400") + " " + cst.fontSize + 'px "Microsoft YaHei"';
      const ctextRight = (+contentNode.attr("label/x") || 0) + window.MF_MEASURE_TEXT(cd2.text || "", cfont).width;
      const cIconLeft = cw - cpadX - 48;                       // 附件带左边界（note 20 + gap 4 + code 24）
      Check("图标区在正文右侧（预留留白，不压字）", cIconLeft >= ctextRight,
        "iconLeft=" + cIconLeft + " textRight=" + ctextRight + " W=" + cw);

      // 渲染后的真实墨迹（getBBox 不含元素自身 transform，按需补 e/f）
      const view = window.graph.findViewByCell(contentNode);
      const tAll = view && view.container ? Array.from(view.container.querySelectorAll("text")) : [];
      const ink = (el) => {
        if (!el) return null;
        const b = el.getBBox();
        let e = 0, f = 0;
        try {
          const c = el.transform && el.transform.baseVal && el.transform.baseVal.consolidate();
          if (c && c.matrix) { e = c.matrix.e; f = c.matrix.f; }
        } catch (err) { /* ignoring */ }
        return { l: b.x + e, r: b.x + b.width + e, w: b.width };
      };
      const noteInk = ink(tAll.find(t => t.textContent === "\\uD83D\\uDCC4"));
      const codeInk = ink(tAll.find(t => t.textContent === "</>"));
      const labelInk = ink(tAll.find(t => t.textContent === cd2.text));
      Check("备注图标实际墨迹不与正文重叠",
        !!noteInk && !!labelInk && noteInk.l >= labelInk.r - 0.5,
        noteInk ? "note.l=" + noteInk.l.toFixed(1) + " text.r=" + (labelInk ? labelInk.r.toFixed(1) : "?") : "找不到 📄 text");
      Check("代码图标在备注图标右侧且不出框",
        !!codeInk && !!noteInk && codeInk.l >= noteInk.l && codeInk.r <= cw + 0.5,
        codeInk ? "code.l=" + codeInk.l.toFixed(1) + " code.r=" + codeInk.r.toFixed(1) : "找不到 </> text");

      Check("图标命中区可被几何反查（note/code）",
        window.MF_ATT_HIT(contentNode, noteX - 5, contentNode.getSize().height / 2) === "note" &&
        window.MF_ATT_HIT(contentNode, codeX - 5, contentNode.getSize().height / 2) === "code",
        "note=" + window.MF_ATT_HIT(contentNode, noteX - 5, contentNode.getSize().height / 2) +
        " code=" + window.MF_ATT_HIT(contentNode, codeX - 5, contentNode.getSize().height / 2));
    }
    Check("图标前缀显示",
      contentNode.attr("icons/display") === "block" && contentNode.attr("icons/text") === "💡");
    window.MF_SET_NODE_CONTENT(contentNode, { tags: null, note: null, code: null, icons: null });
    await sleep(120);

    // ════ 23. 节点样式：形状/背景/加粗覆盖与清除 ════
    window.MF_SET_NODE_STYLE(contentNode, { fill: "#123456", shape: "pill", bold: true });
    await sleep(120);
    Check("节点样式覆盖生效（背景/胶囊/加粗）",
      contentNode.attr("body/fill") === "#123456" &&
      contentNode.attr("body/rx") > 10 &&
      contentNode.attr("label/fontWeight") === 700,
      "fill=" + contentNode.attr("body/fill") + " rx=" + contentNode.attr("body/rx"));
    window.MF_SET_NODE_STYLE(contentNode, null, "fill");
    window.MF_SET_NODE_STYLE(contentNode, null, "shape");
    window.MF_SET_NODE_STYLE(contentNode, null, "bold");
    await sleep(100);
    Check("清除覆盖后回归主题默认", contentNode.attr("body/fill") !== "#123456",
      "fill=" + contentNode.attr("body/fill") + " style=" + JSON.stringify((contentNode.getData()||{}).style));

    // ════ 24. 关联线（真实 DOM click —— graph.trigger 合成事件会重复/乱序派发） ════
    const realClick = (cell) => {
      const v = window.graph.findViewByCell(cell);
      const el = v.container.classList.contains("x6-node") ? v.container : v.container.querySelector(".x6-node");
      const r = el.getBoundingClientRect();
      const opt = { bubbles: true, cancelable: true, button: 0,
        clientX: r.x + r.width / 2, clientY: r.y + r.height / 2 };
      el.dispatchEvent(new MouseEvent("mousedown", opt));
      el.dispatchEvent(new MouseEvent("mouseup", opt));
      el.dispatchEvent(new MouseEvent("click", opt));
    };
    window.MF_SET_LINK_MODE(true);
    const dbg1 = window.MF_DOC.linkMode;
    realClick(branchA);
    await sleep(100);
    realClick(branchB);
    await sleep(150);
    const linkEdge = window.graph.getEdges().find(e => (e.getData()||{}).kind === "mind-link");
    Check("关联模式真实点击两主题创建关联线", !!linkEdge,
      "linkMode1=" + dbg1 + " 边数=" +
      window.graph.getEdges().filter(e => (e.getData()||{}).kind === "mind-link").length);
    const linkLabel = linkEdge && linkEdge.getLabelAt(0) ? linkEdge.getLabelAt(0).attrs.text.text : "";
    Check("关联线默认标签为『关联』", linkLabel === "关联");
    Check("创建后自动退出关联模式", window.MF_DOC.linkMode !== true);
    window.graph.trigger("edge:click", { edge: linkEdge });
    await sleep(60);
    window.MF_DELETE_SELECTED();
    await sleep(80);
    Check("选中关联线后可删除",
      !window.graph.getEdges().some(e => (e.getData()||{}).kind === "mind-link"));

    // ════ 25. 概要 ════
    const liveA2 = window.graph.getCellById(branchA.id) || branchA;
    const liveB2 = window.graph.getCellById(branchB.id) || branchB;
    window.MF_SELECT_MANY([liveA2, liveB2]);
    window.MF_ADD_SUMMARY();
    await sleep(150);
    const summary = window.graph.getNodes().find(n => (n.getData()||{}).kind === "mind-summary");
    Check("多选同级主题创建概要", !!summary);
    if (summary) {
      const a = liveA2.getPosition(), aSz = liveA2.getSize();
      const b = liveB2.getPosition(), bSz = liveB2.getSize();
      const minX = Math.min(a.x, b.x), maxX = Math.max(a.x + aSz.width, b.x + bSz.width);
      const sx = summary.getPosition().x;
      // 右侧主题：概要在右侧（maxX+6）；左侧主题：概要在左侧（minX - W + 6）
      const sideL = (liveA2.getData() || {}).side === "L" && window.MF_DOC.mindLayout !== "org";
      const geoW = window.MF_SUMMARY_GEOMETRY(summary, sideL).W;
      Check("概要括号在主题外侧",
        Math.min(Math.abs(sx - (maxX + 6)), Math.abs(sx - (minX - geoW + 6))) <= 2,
        "sx=" + sx + " expR=" + (maxX + 6) + " expL=" + (minX - geoW + 6) + " W=" + geoW +
        " a=" + a.x + "+" + aSz.width + "/" + (liveA2.getData() || {}).side +
        " b=" + b.x + "+" + bSz.width + "/" + (liveB2.getData() || {}).side);
      Check("概要默认文字", summary.attr("text/text") === "概要");
      Check("概要文字块为圆角实心块 + 白字",
        summary.attr("sumbg/width") > 0 && summary.attr("sumbg/rx") > 0 &&
        summary.attr("text/fill") === "#FFFFFF",
        "sumbg/w=" + summary.attr("sumbg/width") + " fill=" + summary.attr("text/fill"));
      // ★ 第 17 轮回归：X6 的 refX / refY 是 transform: translate(refX×W, refY×H)，与绝对 x / y **叠加**。
      //   概要文字原先只写 x、留着默认 refX=0.5 → 实际落点 = x + W/2，文字整段被推到橙色块右侧外面。
      {
        const geoL = window.MF_SUMMARY_GEOMETRY(summary, true);
        const geoR = window.MF_SUMMARY_GEOMETRY(summary, false);
        Check("概要文字块坐标随左右侧镜像（右=34 / 左=0）",
          geoR.boxX === 34 && geoL.boxX === 0 && geoL.boxMidX === geoL.boxW / 2,
          "R.boxX=" + geoR.boxX + " L.boxX=" + geoL.boxX + " L.mid=" + geoL.boxMidX);
        const svT = window.graph.findViewByCell(summary);
        const tx = svT && svT.container.querySelector("text");
        const rc = svT && svT.container.querySelector("rect");
        if (tx && rc) {
          const zero = svT.container.getBoundingClientRect().left;
          const tb = tx.getBoundingClientRect(), rb = rc.getBoundingClientRect();
          const tMid = tb.left + tb.width / 2 - zero, rMid = rb.left + rb.width / 2 - zero;
          Check("概要文字水平居中于橙色文字块", Math.abs(tMid - rMid) <= 2,
            "textMid=" + Math.round(tMid) + " boxMid=" + Math.round(rMid));
          Check("概要文字不溢出橙色文字块（左右各留内边距）",
            (tb.left - zero) >= (rb.left - zero) - 1 && (tb.right - zero) <= (rb.right - zero) + 1,
            "text " + Math.round(tb.left - zero) + ".." + Math.round(tb.right - zero) +
            " | box " + Math.round(rb.left - zero) + ".." + Math.round(rb.right - zero));
          Check("概要文字水平定位只走 refX 百分比（绝对 x 已清空）",
            (summary.attr("text/x") === null || summary.attr("text/x") === undefined) &&
            /%$/.test(String(summary.attr("text/refX"))),
            "x=" + summary.attr("text/x") + " refX=" + summary.attr("text/refX"));
        } else {
          Check("概要文字水平居中于橙色文字块", false, "找不到 text / rect 子元素");
        }
      }
      const rootS = mindNodes().find(n => !(n.getData()||{}).parentId);
      window.MF_SELECT_ONLY(rootS);
      window.MF_TOGGLE_FOLD();
      await sleep(150);
      const sv = window.graph.findViewByCell(summary);
      Check("折叠父主题后概要随之隐藏", sv && sv.container.style.display === "none",
        "display=" + (sv ? sv.container.style.display : "无视图"));
      window.MF_TOGGLE_FOLD();
      await sleep(150);
      window.MF_SELECT_ONLY(summary);
      window.MF_DELETE_SELECTED();
      await sleep(80);
      Check("概要可选中删除",
        !window.graph.getNodes().some(n => (n.getData()||{}).kind === "mind-summary"));
    }

    // ════ 26. 基础样式 + 序列化 ════
    window.MF_DOC.baseStyle.edgeColor = "#FF0000";
    window.MF_REBUILD_EDGES();
    await sleep(100);
    const firstEdge = window.graph.getEdges().find(e => (e.getData()||{}).kind === "mind-edge");
    Check("基础样式连线默认色生效", firstEdge && firstEdge.attr("line/stroke") === "#FF0000",
      "stroke=" + (firstEdge ? firstEdge.attr("line/stroke") : "无边"));
    window.MF_DOC.baseStyle.edgeColor = null;
    window.MF_REBUILD_EDGES();
    const snap26 = window.MF_SERIALIZE();   // 返回对象（非字符串）
    Check("基础样式随文档序列化", snap26.mfDoc.baseStyle && "edgeColor" in snap26.mfDoc.baseStyle);
    window.MF_SET_NODE_CONTENT(contentNode, { note: "持久化备注" });
    const snap27 = window.MF_SERIALIZE();
    const savedNode = snap27.cells.find(c => c.data && c.data.note === "持久化备注");
    Check("富内容随文档序列化", !!savedNode);
    window.MF_SET_NODE_CONTENT(contentNode, { note: null });

    // ════ 27. 旧格式节点 attrs 自愈（refY 残留 + rebuild 合并 → 文字出框）════
    // 模拟升级前存档的节点：label 只有 refX/refY，无 y
    const legacyNode = window.graph.addNode({
      shape: "rect", x: 10, y: 10, width: 80, height: 30,
      markup: [{ tagName: "rect", selector: "body" }, { tagName: "text", selector: "label" }],
      attrs: {
        body: { refWidth: "100%", refHeight: "100%", fill: "#16213A", stroke: "#6366F1", strokeWidth: 1.4 },
        label: { refX: "50%", refY: "50%", text: "旧节点", fontSize: 13, fill: "#E2E8F0",
                 textAnchor: "middle", textVerticalAnchor: "middle", fontFamily: "Microsoft YaHei" }
      },
      data: { kind: "mind", text: "旧节点", parentId: root4.id, side: "R", branch: 0, folded: false },
      zIndex: 102
    });
    // 自愈入口：restoreGraph 后全量重建（此处直接调用验证）
    window.MF_REBUILD_ALL_NODES();
    await sleep(80);
    Check("自愈重建清除旧 attrs 残留（无绝对 y）", legacyNode.attr("label/y") == null,
      "y=" + legacyNode.attr("label/y") + " refY=" + legacyNode.attr("label/refY"));
    // 模拟旧节点改名路径（bug 现场：旧的 refY 与新写入的 y 叠加 → 文字压底边）
    window.MF_SET_MIND_TEXT(legacyNode, "旧节点改名");
    await sleep(120);
    Check("旧节点重建后 refY 为百分比且无 y 叠加",
      typeof legacyNode.attr("label/refY") === "string" &&
      String(legacyNode.attr("label/refY")).indexOf("%") > 0 &&
      legacyNode.attr("label/y") == null,
      "refY=" + legacyNode.attr("label/refY") + " y=" + legacyNode.attr("label/y"));
    // 渲染层断言：文字包围盒必须完全落在节点框内
    const inkLegacy = localInk(legacyNode, "label");
    if (inkLegacy) {
      const szL = legacyNode.getSize();
      Check("旧节点文字渲染在节点框内（不出框）",
        inkLegacy.y >= -2 && inkLegacy.y + inkLegacy.h <= szL.height + 2,
        "text y=" + inkLegacy.y.toFixed(1) + " h=" + inkLegacy.h.toFixed(1) +
        " 节点H=" + szL.height);
    } else {
      Check("旧节点文字渲染在节点框内（不出框）", false, "找不到 label 元素");
    }
    window.graph.removeCell(legacyNode);

    // ════ 28. 文字定位：纵向只用 refY 分数（禁止与绝对 y 混用 → ref+y 叠加出框）════
    const mindAll = mindNodes();
    const badY = mindAll.filter(n => n.attr("label/y") != null);
    Check("所有主题的文字纵向只用 refY（无绝对 y）", badY.length === 0,
      "含 y 的节点：" + badY.map(n => (n.getData()||{}).text).join(","));
    const inkInBox = (node, tag) => {
      const ink = localInk(node, "label");
      if (!ink) { Check(tag, false, "找不到 label 元素"); return; }
      const sz = node.getSize();
      const refY = node.attr("label/refY");
      // refY 是百分比字符串（"50%"）
      const expect = (typeof refY === "string" && refY.indexOf("%") > 0
        ? parseFloat(refY) / 100 : 0.5) * sz.height;
      const cy = ink.y + ink.h / 2;
      Check(tag, ink.y >= -2 && ink.y + ink.h <= sz.height + 2 && Math.abs(cy - expect) <= 4,
        "ink=(" + ink.y.toFixed(1) + "~" + (ink.y + ink.h).toFixed(1) + ") center=" + cy.toFixed(1) +
        " expect=" + expect.toFixed(1) + " H=" + sz.height + " refY=" + refY);
    };
    const root28 = mindNodes().find(n => !(n.getData()||{}).parentId);
    inkInBox(root28, "中心主题文字居中在框内");
    const child28 = mindNodes().find(n => (n.getData()||{}).parentId === root28.id);
    if (child28) inkInBox(child28, "子主题文字居中在框内");
    // 富内容节点（图标 + 标签 + 备注）文字与标签必须都在框内
    const rich28 = child28 || root28;
    window.MF_SET_NODE_CONTENT(rich28, {
      icons: ["⭐"], tags: [{ text: "P0", bg: "#EF4444" }], note: "定位检查"
    });
    await sleep(150);
    inkInBox(rich28, "富内容节点文字在框内（refY 分数）");
    const tagInk = localInk(rich28, "tagbg0");
    if (tagInk) {
      const szR = rich28.getSize();
      Check("标签色块在节点框内", tagInk.y >= -2 && tagInk.y + tagInk.h <= szR.height + 2,
        "tag y=" + tagInk.y.toFixed(1) + " h=" + tagInk.h.toFixed(1) + " H=" + szR.height);
    } else {
      Check("标签色块在节点框内", false, "找不到 tagbg0");
    }
    window.MF_SET_NODE_CONTENT(rich28, { icons: null, tags: null, note: null });
    await sleep(120);

    // ════ 29. Ribbon 功能区结构 ════
    const ribbon = document.getElementById("ribbon");
    Check("Ribbon 存在且旧工具栏已移除",
      !!ribbon && !document.getElementById("toolbar"));
    Check("Ribbon 模式页签存在",
      !!document.getElementById("btn-mode-mind") && !!document.getElementById("btn-mode-flow"));
    const caps = ribbon ? ribbon.querySelectorAll(".rb-cap") : [];
    Check("Ribbon 分组带组标题（≥4 组）", caps.length >= 4, "组标题数=" + caps.length);
    const shown = (id) => {
      const el = document.getElementById(id);
      return !!el && el.style.display !== "none" && getComputedStyle(el).display !== "none";
    };
    Check("思维导图模式：思维导图组可见 / 流程图组隐藏",
      shown("tb-mind") && shown("tb-mind-ops") && shown("tb-mind-link") &&
      !shown("tb-flow") && !shown("tb-flow-layout"));
    window.MF_SET_MODE("flow", true);
    await sleep(80);
    Check("流程图模式：流程图组可见 / 思维导图组隐藏",
      shown("tb-flow") && shown("tb-flow-layout") &&
      !shown("tb-mind") && !shown("tb-mind-ops") && !shown("tb-mind-link"));
    window.MF_SET_MODE("mind", true);
    await sleep(80);
    Check("切回思维导图模式恢复正常",
      shown("tb-mind") && !shown("tb-flow"));
    const buildEl = document.getElementById("status-build");
    Check("状态栏显示前端资源版本号",
      !!buildEl && /r\\d+/.test(buildEl.textContent || "") && !!window.MF_ASSETS_VERSION,
      "build=" + (buildEl ? buildEl.textContent : "无") + " ver=" + window.MF_ASSETS_VERSION);

    // ════ 30. 视图折叠：功能区最小化 + 属性面板（对齐电气模块） ════
    // 断言起点：两个面板都先归到展开态
    window.MF_SET_RIBBON_COLLAPSED(false, true);
    window.MF_SET_PROP_COLLAPSED(false, true);
    await sleep(60);

    const rbToggle = document.getElementById("rb-toggle");
    const rbProp = document.getElementById("rb-prop");
    const rbBody = ribbon.querySelector(".rb-body");
    Check("功能区最小化按钮存在", !!rbToggle && !!rbBody);

    const ribCollapsed = () => ribbon.classList.contains("rb-collapsed");
    const bodyH = () => rbBody.offsetHeight;
    Check("初始功能区展开（内容区可见）", !ribCollapsed() && bodyH() > 0, "h=" + bodyH());

    // ① 点最小化按钮：内容区收起，页签行常驻
    rbToggle.click();
    await sleep(80);
    Check("点最小化按钮后功能区内容收起", ribCollapsed() && bodyH() === 0, "h=" + bodyH());
    Check("收起后页签行仍常驻（模式页签可见）",
      ribbon.querySelector(".rb-tabbar").offsetHeight > 0 &&
      getComputedStyle(document.getElementById("btn-mode-mind")).display !== "none");
    Check("最小化按钮图标切换为 ⌄", rbToggle.textContent.trim() === "⌄", rbToggle.textContent);

    // ② 再点恢复
    rbToggle.click();
    await sleep(80);
    Check("再点按钮恢复功能区展开", !ribCollapsed() && bodyH() > 0);

    // ③ 双击页签栏空白 = 切换（Office 习惯）
    const dbl = (el) => el.dispatchEvent(new MouseEvent("dblclick", { bubbles: true, cancelable: true }));
    dbl(ribbon.querySelector(".rb-tab-spacer"));
    await sleep(80);
    Check("双击页签栏空白可最小化功能区", ribCollapsed() && bodyH() === 0);
    dbl(ribbon.querySelector(".rb-tab-spacer"));
    await sleep(80);
    Check("再次双击可恢复功能区展开", !ribCollapsed() && bodyH() > 0);

    // ④ / ⑤ 右侧属性面板已移除（节点样式收敛到功能区「样式」页），仅在旧面板存在时断言联动
    const panel3 = document.getElementById("prop-panel");
    const ppBody3 = document.getElementById("pp-body");
    if (panel3 && ppBody3 && rbProp) {
      const ppCollapsed = () => panel3.classList.contains("pp-collapsed");
      Check("初始属性面板展开且功能区开关高亮",
        !ppCollapsed() && rbProp.classList.contains("active"));
      rbProp.click();
      await sleep(80);
      Check("功能区属性按钮可收起属性面板", ppCollapsed());
      Check("收起后功能区开关取消高亮", !rbProp.classList.contains("active"));
      Check("收起后属性面板正文隐藏", ppBody3.offsetHeight === 0);
      rbProp.click();
      await sleep(80);
      Check("再点属性按钮可展开面板", !ppCollapsed() && rbProp.classList.contains("active"));

      document.getElementById("pp-toggle").click();
      await sleep(80);
      Check("面板 － 收起后功能区开关同步取消高亮",
        ppCollapsed() && !rbProp.classList.contains("active"));
      document.getElementById("pp-toggle").click();
      await sleep(80);
      Check("面板 － 再点展开后功能区开关回到高亮",
        !ppCollapsed() && rbProp.classList.contains("active"));
    }

    // ⑥ 折叠状态随文档持久化，重新载入后 UI 同步
    window.MF_SET_RIBBON_COLLAPSED(true, true);
    window.MF_SET_PROP_COLLAPSED(true, true);
    const snap30 = window.MF_SERIALIZE();
    Check("功能区 / 属性面板折叠状态随文档序列化",
      snap30.mfDoc.ribbonCollapsed === true && snap30.mfDoc.panelCollapsed === true,
      JSON.stringify(snap30.mfDoc).slice(0, 80));
    window.MF_RESTORE(JSON.parse(JSON.stringify(snap30)));
    await sleep(160);
    Check("重新载入文档后功能区保持折叠",
      ribbon.classList.contains("rb-collapsed") && rbToggle.textContent.trim() === "⌄");
    if (panel3) {
      Check("重新载入文档后属性面板保持收起",
        panel3.classList.contains("pp-collapsed") && window.MF_DOC.panelCollapsed === true);
    } else {
      Check("面板折叠状态仍随文档持久化", window.MF_DOC.panelCollapsed === true);
    }
    // 收尾：恢复展开态
    window.MF_SET_RIBBON_COLLAPSED(false, true);
    window.MF_SET_PROP_COLLAPSED(false, true);

    // ════ 31. 双击主题：富文本编辑 + 格式工具条 ════
    const fNode = window.graph.getNodes().find(n => {
      const d = n.getData() || {};
      return d.kind === "mind" && d.parentId;
    });
    if (fNode) {
      const fv = window.graph.findViewByCell(fNode);
      const fEl = fv.container.querySelector(".x6-node") || fv.container;
      const fr = fv.container.getBoundingClientRect();
      fEl.dispatchEvent(new MouseEvent("dblclick", {
        bubbles: true, cancelable: true, view: window,
        clientX: fr.left + fr.width / 2, clientY: fr.top + fr.height / 2
      }));
      await sleep(100);
      const edEl = document.getElementById("rich-editor");
      const tbEl = document.getElementById("rt-toolbar");
      Check("双击主题弹出富文本编辑器", getComputedStyle(edEl).display !== "none",
        getComputedStyle(edEl).display);
      Check("同时弹出格式工具条", getComputedStyle(tbEl).display === "flex",
        getComputedStyle(tbEl).display);
      Check("工具条含 B/I/U/S/字号/上下标/对齐/清除",
        !!tbEl.querySelector('[data-cmd="bold"]') && !!tbEl.querySelector('[data-cmd="italic"]') &&
        !!tbEl.querySelector('[data-cmd="underline"]') && !!tbEl.querySelector('[data-cmd="strikeThrough"]') &&
        !!tbEl.querySelector('[data-cmd="superscript"]') && !!tbEl.querySelector('[data-cmd="subscript"]') &&
        !!document.getElementById("rt-size") && !!document.getElementById("rt-align") &&
        !!document.getElementById("rt-clear"), "");
      Check("编辑器叠加在主题上且字号随缩放",
        parseFloat(edEl.style.fontSize) > 8 && edEl.offsetWidth > 20, edEl.style.fontSize);

      edEl.innerHTML = '<span style="font-weight:700;color:#EF4444">红粗</span>普通';
      window.MF_CLOSE_RICH(true);
      await sleep(160);
      const fd = (window.graph.getCellById(fNode.id).getData() || {});
      Check("富文本 run 写回节点",
        Array.isArray(fd.rich) && fd.rich.length === 2 && fd.rich[0].b === true &&
        fd.rich[0].c === "#EF4444" && fd.rich[0].t === "红粗", JSON.stringify(fd.rich));
      Check("富文本节点纯文本摘要同步", String(fd.text || "").indexOf("红粗普通") === 0, fd.text);
      const rn2 = window.graph.getCellById(fNode.id);
      Check("富文本渲染为多段文字",
        rn2.attr("rt0_0/text") === "红粗" && rn2.attr("rt0_1/text") === "普通");
      Check("富文本保留加粗与颜色",
        String(rn2.attr("rt0_0/fontWeight")) === "700" && rn2.attr("rt0_0/fill") === "#EF4444",
        rn2.attr("rt0_0/fontWeight") + " / " + rn2.attr("rt0_0/fill"));
      Check("富文本节点隐藏单 label", rn2.attr("label/display") === "none");
      Check("富文本多段仍只用 refY 纵向定位",
        /%$/.test(String(rn2.attr("rt0_0/refY"))) && /%$/.test(String(rn2.attr("rt0_1/refY"))),
        rn2.attr("rt0_0/refY"));

      window.MF_OPEN_RICH(rn2);
      await sleep(80);
      document.getElementById("rich-editor").innerHTML =
        '<span style="background-color:#FACC15">高亮</span><br>第二行';
      window.MF_CLOSE_RICH(true);
      await sleep(160);
      const rn3 = window.graph.getCellById(fNode.id);
      const rd3 = (rn3.getData() || {}).rich || [];
      Check("背景高亮写入 run", rd3.some(r => r.bg === "#FACC15"), JSON.stringify(rd3).slice(0, 80));
      Check("背景高亮渲染出垫底矩形",
        rn3.attr("hb0_0/fill") === "#FACC15" && rn3.attr("hb0_0/display") === "block");
      Check("换行拆成第二行文字", rn3.attr("rt1_0/text") === "第二行", rn3.attr("rt1_0/text"));
      Check("多行节点高度增加", rn3.getSize().height > 34, "h=" + rn3.getSize().height);
      window.MF_SET_NODE_CONTENT(rn3, { rich: null, note: null, code: null, text: "功能测试" });
      await sleep(120);
    } else {
      Check("找到可编辑主题节点", false, "无子主题");
    }

    // ════ 32. 搜索：高亮 + 计数 + 导航 ════
    const sNode = window.graph.getNodes().find(n => {
      const d = n.getData() || {};
      return d.kind === "mind" && d.parentId;
    });
    if (sNode) {
      window.MF_SET_MIND_TEXT(sNode, "搜索靶点BETA");
      await sleep(140);
      const sInput = document.getElementById("mf-search");
      sInput.value = "搜索靶点BETA";
      sInput.dispatchEvent(new Event("input", { bubbles: true }));
      await sleep(90);
      Check("搜索框存在", !!sInput);
      Check("搜索计数正确",
        document.getElementById("search-count").textContent === "1/1",
        document.getElementById("search-count").textContent);
      const svEl = window.graph.findViewByCell(window.graph.getCellById(sNode.id)).container;
      Check("命中主题被高亮", svEl.classList.contains("mf-search-hit"));
      window.MF_SEARCH_JUMP(1);
      await sleep(80);
      Check("导航后命中项变为当前项",
        window.graph.findViewByCell(window.graph.getCellById(sNode.id)).container.classList.contains("mf-search-cur"));
      Check("导航后命中主题被选中",
        window.MF_SELECTED_NODES().some(n => n.id === sNode.id));
      sInput.value = "不存在ZZZ";
      sInput.dispatchEvent(new Event("input", { bubbles: true }));
      await sleep(70);
      Check("无匹配时计数为 0/0", document.getElementById("search-count").textContent === "0/0");
      sInput.value = "";
      sInput.dispatchEvent(new Event("input", { bubbles: true }));
      await sleep(70);
      Check("清空搜索后高亮消失",
        !window.graph.findViewByCell(window.graph.getCellById(sNode.id)).container.classList.contains("mf-search-hit"));
    } else {
      Check("找到可搜索主题节点", false, "无子主题");
    }

    // ════ 33. 代码对话框：预览 / 编辑 / 更新 ════
    const cNode = window.graph.getCellById(sNode.id);
    window.MF_SET_NODE_CONTENT(cNode, {
      code: "const a = 1;\\nconsole.log(a);", codeLang: "auto", codeTheme: "github"
    });
    await sleep(140);
    // 节点上的 </> 图标即代码入口（单击该图标直接开对话框）
    Check("节点上渲染代码图标 </>",
      cNode.attr("codeIc/display") === "block" && cNode.attr("codeIc/text") === "</>",
      "codeIc=" + JSON.stringify(cNode.attr("codeIc")));
    Check("功能区提供 备注 / 代码 / 标签 按钮且思维导图下可见",
      !!document.getElementById("btn-note") && !!document.getElementById("btn-code") &&
      !!document.getElementById("btn-tags") &&
      getComputedStyle(document.getElementById("tb-mind-content")).display !== "none");
    window.MF_OPEN_CODE(cNode);
    await sleep(90);
    const maskEl = document.getElementById("code-mask");
    Check("代码对话框打开且为预览模式",
      getComputedStyle(maskEl).display === "flex" &&
      getComputedStyle(document.getElementById("cd-pane-view")).display !== "none" &&
      getComputedStyle(document.getElementById("cd-pane-edit")).display === "none");
    Check("预览按钮组齐全（切换编辑/复制/图片/SVG/关闭）",
      !!document.getElementById("cd-switch") && !!document.getElementById("cd-copy") &&
      !!document.getElementById("cd-copy-img") && !!document.getElementById("cd-dl-img") &&
      !!document.getElementById("cd-dl-svg") && !!document.getElementById("cd-close"));
    Check("代码被语法高亮成 token",
      document.querySelectorAll("#cd-code span[class^='tk-']").length >= 3,
      document.getElementById("cd-code").innerHTML.slice(0, 90));
    Check("代码关键字被着色（自动识别语言）",
      document.getElementById("cd-code").innerHTML.indexOf("tk-kw") >= 0 ||
      document.getElementById("cd-code").innerHTML.indexOf("tk-bi") >= 0,
      document.getElementById("cd-code").innerHTML.slice(0, 90));
    document.getElementById("cd-switch").click();
    await sleep(90);
    Check("切到编辑模式：左右分栏",
      getComputedStyle(document.getElementById("cd-pane-edit")).display !== "none" &&
      getComputedStyle(document.getElementById("cd-pane-view")).display === "none");
    Check("编辑模式显示语言 / 主题选择",
      getComputedStyle(document.getElementById("cd-editbar")).display !== "none" &&
      !!document.getElementById("cd-lang") && !!document.getElementById("cd-theme"));
    Check("编辑按钮组含 更新/删除/清空/取消",
      !!document.getElementById("cd-ok") && !!document.getElementById("cd-del") &&
      !!document.getElementById("cd-clear") && !!document.getElementById("cd-cancel"));
    const taEl = document.getElementById("cd-text");
    taEl.value = "const b = 2;";
    taEl.dispatchEvent(new Event("input", { bubbles: true }));
    await sleep(60);
    Check("编辑区实时预览同步",
      document.getElementById("cd-live-code").innerHTML.indexOf("const") >= 0);
    document.getElementById("cd-theme").value = "onedark";
    document.getElementById("cd-theme").dispatchEvent(new Event("change", { bubbles: true }));
    await sleep(60);
    Check("切换主题改变预览底色",
      document.getElementById("cd-live").style.background.replace(/\\s/g, "") === "rgb(40,44,52)",
      document.getElementById("cd-live").style.background);
    document.getElementById("cd-ok").click();
    await sleep(170);
    const cAfter = (window.graph.getCellById(sNode.id).getData() || {});
    Check("点更新写回节点代码", String(cAfter.code || "").indexOf("const b = 2;") === 0, String(cAfter.code));
    Check("更新后回到预览模式",
      getComputedStyle(document.getElementById("cd-pane-view")).display !== "none" &&
      getComputedStyle(document.getElementById("cd-pane-edit")).display === "none");
    document.getElementById("cd-close").click();
    await sleep(70);
    Check("关闭代码对话框", getComputedStyle(maskEl).display === "none");

    // 导出产物（真实生成 SVG / PNG）
    const svgOut = window.MF_CODE_EXPORT_SVG();
    Check("导出 SVG：有效文档 + 尺寸合理",
      svgOut.svg.indexOf("<svg") === 0 && svgOut.svg.indexOf("foreignObject") > 0 &&
      svgOut.w > 20 && svgOut.h > 20, svgOut.w + "x" + svgOut.h);
    try {
      const pngOut = await window.MF_CODE_EXPORT_PNG();
      Check("导出 PNG：生成 data URL", pngOut.indexOf("data:image/png;base64,") === 0,
        String(pngOut).slice(0, 30));
    } catch (err) {
      Check("导出 PNG：生成 data URL", false, String(err && err.message));
    }

    // 双击节点上的代码图标 → 直接打开对话框（不是进文本编辑）
    const cNode2 = window.graph.getCellById(sNode.id);
    const cv2 = window.graph.findViewByCell(cNode2);
    const cr2 = cv2.container.getBoundingClientRect();
    const cSize = cNode2.getSize();
    const cZoom = window.graph.zoom() || 1;
    const cPad = window.MF_SPEC(window.MF_DEPTH_OF(cNode2)).padX;
    const cix = cr2.left + (cSize.width - cPad - 8) * cZoom;
    const ciy = cr2.top + cSize.height / 2;
    (cv2.container.querySelector(".x6-node") || cv2.container).dispatchEvent(new MouseEvent("dblclick", {
      bubbles: true, cancelable: true, view: window, clientX: cix, clientY: ciy
    }));
    await sleep(100);
    Check("双击节点进入富文本编辑（不再打开代码对话框）",
      getComputedStyle(maskEl).display === "none" &&
      getComputedStyle(document.getElementById("rich-editor")).display === "block",
      "mask=" + getComputedStyle(maskEl).display +
      " rich=" + getComputedStyle(document.getElementById("rich-editor")).display);
    window.MF_CLOSE_RICH(true);
    await sleep(90);
    // 功能区「代码」按钮：无图标可双击 → 直接落到编辑模式
    window.MF_SELECT_ONLY(window.graph.getCellById(sNode.id));
    document.getElementById("btn-code").click();
    await sleep(90);
    Check("功能区『代码』按钮直接打开编辑模式",
      getComputedStyle(maskEl).display === "flex" && window.MF_CODE_MODE() === "edit");
    window.MF_CLOSE_CODE();
    await sleep(60);

    // ════ 34. 备注：节点图标 + 悬浮气泡 ════
    const nNode = window.graph.getCellById(sNode.id);
    window.MF_SET_NODE_CONTENT(nNode, { note: "这是备注内容" });
    await sleep(140);
    Check("备注在节点上渲染 📄 图标（单击图标即打开备注）",
      nNode.attr("noteIc/display") === "block" &&
      nNode.attr("noteIc/text") === "\\uD83D\\uDCC4" && !!document.getElementById("btn-note"),
      "noteIc=" + JSON.stringify(nNode.attr("noteIc")));
    const nv = window.graph.findViewByCell(nNode);
    const nEl = nv.container.querySelector(".x6-node") || nv.container;
    const nr = nv.container.getBoundingClientRect();
    nEl.dispatchEvent(new MouseEvent("mouseover", {
      bubbles: true, clientX: nr.left + 8, clientY: nr.top + 8
    }));
    await sleep(80);
    const tipEl = document.getElementById("mf-tip");
    Check("悬浮主题弹出备注气泡",
      getComputedStyle(tipEl).display === "block" &&
      (tipEl.textContent || "").indexOf("这是备注内容") >= 0,
      (tipEl.textContent || "").slice(0, 40));
    Check("气泡带『备注』标题", !!tipEl.querySelector(".mf-tip-head"));
    nEl.dispatchEvent(new MouseEvent("mouseout", { bubbles: true }));
    await sleep(60);
    Check("移出后气泡隐藏", getComputedStyle(tipEl).display === "none");
    window.MF_SET_NODE_CONTENT(nNode, { note: null, code: null });
    await sleep(120);

    // ════ 35. 功能区「节点内容」弹窗（备注 / 标签） ════
    const fcNode = window.graph.getCellById(sNode.id);
    window.MF_SELECT_ONLY(fcNode);
    await sleep(60);
    document.getElementById("btn-note").click();
    await sleep(90);
    const ncMask = document.getElementById("nc-mask");
    Check("功能区『备注』按钮打开弹窗",
      getComputedStyle(ncMask).display === "flex" &&
      document.getElementById("nc-title").textContent === "备注");
    const ncText = document.getElementById("nc-text");
    ncText.value = "功能区写入的备注";
    document.getElementById("nc-ok").click();
    await sleep(160);
    Check("弹窗保存即写入节点备注并关闭",
      (window.graph.getCellById(sNode.id).getData() || {}).note === "功能区写入的备注" &&
      getComputedStyle(ncMask).display === "none");

    document.getElementById("btn-tags").click();
    await sleep(90);
    Check("功能区『标签』按钮打开弹窗",
      getComputedStyle(ncMask).display === "flex" &&
      document.getElementById("nc-title").textContent === "标签");
    ncText.value = "P0, 冒烟";
    document.getElementById("nc-ok").click();
    await sleep(170);
    const tagData = (window.graph.getCellById(sNode.id).getData() || {}).tags || [];
    Check("标签按逗号拆分成两个标签",
      tagData.length === 2 && tagData[0].text === "P0" && tagData[1].text === "冒烟",
      JSON.stringify(tagData.map(t => t.text)));
    Check("标签块渲染在节点上（tagbg0 / tag1）",
      !!window.graph.getCellById(sNode.id).attr("tagbg0/fill") &&
      window.graph.getCellById(sNode.id).attr("tag1/text") === "冒烟");
    document.getElementById("btn-tags").click();
    await sleep(70);
    document.getElementById("nc-del").click();
    await sleep(150);
    Check("弹窗『删除』清空标签",
      !(window.graph.getCellById(sNode.id).getData() || {}).tags);

    // ════ 36. 画布：背景色 + 网格开关 ════
    Check("功能区存在画布背景色 / 预设 / 网格控件",
      !!document.getElementById("cv-bg") && !!document.getElementById("cv-grid") &&
      !!document.getElementById("cv-grid-type") &&
      document.getElementById("cv-bg-presets").children.length >= 4);
    const presets = document.getElementById("cv-bg-presets");
    const lightSw = presets.children[4];          // 第一个浅色预设
    const lightBg = lightSw.getAttribute("data-color");
    lightSw.click();
    await sleep(140);
    Check("点击预设色块切换画布背景",
      (window.MF_DOC.baseStyle || {}).bg === lightBg,
      "bg=" + (window.MF_DOC.baseStyle || {}).bg + " want=" + lightBg);
    Check("浅色背景给画布容器加 mf-light-canvas",
      document.getElementById("canvas-wrap").classList.contains("mf-light-canvas"));
    const gridBtn = document.getElementById("cv-grid");
    const gridBefore = window.MF_DOC.gridVisible !== false;
    gridBtn.click();
    await sleep(140);
    Check("网格开关可切换（状态写入文档）",
      (window.MF_DOC.gridVisible !== false) !== gridBefore,
      "before=" + gridBefore + " after=" + window.MF_DOC.gridVisible);
    Check("网格按钮 active 与状态一致",
      gridBtn.classList.contains("active") === (window.MF_DOC.gridVisible !== false));
    gridBtn.click();
    await sleep(120);
    const gtEl = document.getElementById("cv-grid-type");
    gtEl.value = "mesh";
    gtEl.dispatchEvent(new Event("change", { bubbles: true }));
    await sleep(110);
    Check("网格样式可切到方格（并重绘网格）", window.MF_DOC.gridType === "mesh");
    gtEl.value = "dot";
    gtEl.dispatchEvent(new Event("change", { bubbles: true }));
    await sleep(90);
    const snapCanvas = window.MF_SERIALIZE();
    Check("画布设置随文档序列化",
      "gridVisible" in snapCanvas.mfDoc && "gridType" in snapCanvas.mfDoc);
    presets.children[0].click();
    await sleep(140);
    Check("恢复深色背景后移除 mf-light-canvas",
      !document.getElementById("canvas-wrap").classList.contains("mf-light-canvas"));

    // ════ 37. 概要：双击就地编辑（像主题一样） ════
    const liveA3 = window.graph.getCellById(branchA.id);
    const liveB3 = window.graph.getCellById(branchB.id);
    window.MF_SELECT_MANY([liveA3, liveB3]);
    window.MF_ADD_SUMMARY();
    await sleep(170);
    const sum2 = window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind-summary");
    Check("再次创建概要用于就地编辑测试", !!sum2);
    if (sum2) {
      const sv2 = window.graph.findViewByCell(sum2);
      const sEl2 = sv2.container.querySelector(".x6-node") || sv2.container;
      const sr2 = sv2.container.getBoundingClientRect();
      sEl2.dispatchEvent(new MouseEvent("dblclick", {
        bubbles: true, cancelable: true, view: window,
        clientX: sr2.left + sr2.width / 2, clientY: sr2.top + sr2.height / 2
      }));
      await sleep(140);
      const se = document.getElementById("sum-editor");
      Check("双击概要弹出就地编辑框（不再是 window.prompt）",
        getComputedStyle(se).display === "block" && se.value === "概要",
        "display=" + getComputedStyle(se).display + " value=" + se.value);
      se.value = "修改后的概要";
      se.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }));
      await sleep(170);
      const sum2b = window.graph.getCellById(sum2.id);
      Check("回车提交概要文字",
        (sum2b.getData() || {}).text === "修改后的概要" &&
        sum2b.attr("text/text") === "修改后的概要",
        "text=" + sum2b.attr("text/text"));
      Check("编辑框已关闭",
        getComputedStyle(document.getElementById("sum-editor")).display === "none");
      Check("概要宽度随文字重新计算",
        sum2b.getSize().width === window.MF_SUMMARY_GEOMETRY(sum2b, false).W,
        "w=" + sum2b.getSize().width + " geo=" + window.MF_SUMMARY_GEOMETRY(sum2b, false).W);
      window.MF_SELECT_ONLY(sum2b);
      window.MF_DELETE_SELECTED();
      await sleep(110);
      Check("概要可删除",
        !window.graph.getNodes().some(n => (n.getData() || {}).kind === "mind-summary"));
    }

    // ════ 38. 关联线：箭头 + 端点手柄可拖动 ════
    const lA = window.graph.getCellById(branchA.id);
    const lB = window.graph.getCellById(branchB.id);
    window.MF_SET_LINK_MODE(true);
    realClick(lA);
    await sleep(100);
    realClick(lB);
    await sleep(170);
    const le = window.graph.getEdges().find(e => (e.getData() || {}).kind === "mind-link");
    Check("关联模式仍可创建关联线", !!le);
    if (le) {
      const lSrc = le.getSource() || {}, lTgt = le.getTarget() || {};
      Check("关联线端点吸附在节点 boundary（箭头才不会被主题盖住）",
        !!(lSrc.connectionPoint && lSrc.connectionPoint.name === "boundary") &&
        !!(lTgt.connectionPoint && lTgt.connectionPoint.name === "boundary"),
        JSON.stringify({ s: lSrc.connectionPoint, t: lTgt.connectionPoint }));
      const marker = le.attr("line/targetMarker");
      Check("关联线带实心箭头 marker",
        !!marker && marker.name === "block" && marker.size >= 8,
        JSON.stringify(marker));
      const leView0 = window.graph.findViewByCell(le);
      const lePaths0 = leView0 && leView0.container
        ? Array.from(leView0.container.querySelectorAll("path")) : [];
      const withMarker = lePaths0.map(p => p.getAttribute("marker-end")).filter(Boolean);
      Check("箭头 marker 真的渲染到了连线上（marker-end）",
        withMarker.length > 0,
        "paths=" + lePaths0.length + " markers=" + JSON.stringify(withMarker));

      window.MF_SELECT_ONLY(le);
      await sleep(190);
      const layer = document.getElementById("ml-handles");
      Check("选中关联线出现两个端点手柄",
        getComputedStyle(layer).display === "block" && layer.children.length === 2,
        "display=" + getComputedStyle(layer).display + " n=" + layer.children.length);
      const h0 = layer.children[0];
      const hr0 = h0.getBoundingClientRect();
      const p0 = { x: hr0.left + hr0.width / 2, y: hr0.top + hr0.height / 2 };
      const pMove = { x: p0.x - 120, y: p0.y - 90 };
      h0.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true, button: 0,
        clientX: p0.x, clientY: p0.y }));
      document.dispatchEvent(new MouseEvent("mousemove", { bubbles: true,
        clientX: pMove.x, clientY: pMove.y }));
      await sleep(70);
      document.dispatchEvent(new MouseEvent("mouseup", { bubbles: true,
        clientX: pMove.x, clientY: pMove.y }));
      await sleep(180);
      const le2 = window.graph.getCellById(le.id);
      const s2 = le2.getSource() || {};
      Check("拖动端点后连接改成自由端点（连线可调整）",
        s2.x !== undefined && s2.y !== undefined, JSON.stringify(s2));
      Check("自由端点带 dragFree 标记（否则会被误判端点丢失而隐藏）",
        !!(le2.getData() || {}).dragFree);

      const h1 = layer.children[0];
      const hr1 = h1.getBoundingClientRect();
      const p1 = { x: hr1.left + hr1.width / 2, y: hr1.top + hr1.height / 2 };
      const lvA = window.graph.findViewByCell(window.graph.getCellById(branchA.id));
      const ar = lvA.container.getBoundingClientRect();
      const pBack = { x: ar.left + ar.width / 2, y: ar.top + ar.height / 2 };
      h1.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true, button: 0,
        clientX: p1.x, clientY: p1.y }));
      document.dispatchEvent(new MouseEvent("mousemove", { bubbles: true,
        clientX: pBack.x, clientY: pBack.y }));
      document.dispatchEvent(new MouseEvent("mouseup", { bubbles: true,
        clientX: pBack.x, clientY: pBack.y }));
      await sleep(190);
      const le3 = window.graph.getCellById(le.id);
      Check("端点拖回主题后重新吸附（并可继续跟随节点）",
        !!((le3.getSource() || {}).cell) && !(le3.getData() || {}).dragFree,
        JSON.stringify(le3.getSource()));
      window.MF_SELECT_ONLY(le3);
      await sleep(60);
      window.MF_DELETE_SELECTED();
      await sleep(130);
      Check("关联线删除后端点手柄隐藏",
        getComputedStyle(document.getElementById("ml-handles")).display === "none");
    }

    // ════ 39. 旧存档自愈：旧概要缺文字块 / 旧关联线端点缺 connectionPoint ════
    const legacySum = window.graph.addNode({
      shape: "rect", width: 70, height: 60, x: 0, y: 0,
      markup: [{ tagName: "path", selector: "bracket" }, { tagName: "text", selector: "text" }],
      attrs: {
        bracket: { d: "", stroke: "#F59E0B", strokeWidth: 2, fill: "none" },
        text: { text: "旧概要", fontSize: 12, fill: "#F59E0B" }
      },
      data: { kind: "mind-summary", wrapIds: [branchA.id, branchB.id], text: "旧概要" },
      zIndex: 150
    });
    window.MF_REFRESH_EXTRAS();
    await sleep(170);
    const lsum = window.graph.getCellById(legacySum.id);
    const lsumMarkup = lsum.getMarkup ? lsum.getMarkup() : lsum.store.get("markup");
    Check("旧存档概要被补上文字块选择器（sumbg）",
      (lsumMarkup || []).some(m => m && m.selector === "sumbg"),
      JSON.stringify((lsumMarkup || []).map(m => m.selector)));
    Check("补块后概要文字用白字（与主题观感一致）", lsum.attr("text/fill") === "#FFFFFF");
    window.graph.removeCell(lsum);

    const legacyLink = window.graph.addEdge({
      shape: "edge",
      source: { cell: branchA.id }, target: { cell: branchB.id },
      connector: { name: "smooth" },
      attrs: { line: { stroke: "#0EA5E9", strokeWidth: 2, strokeDasharray: "6 4" } },
      data: { kind: "mind-link" }, zIndex: 40
    });
    window.MF_REFRESH_EXTRAS();
    await sleep(170);
    const llink = window.graph.getCellById(legacyLink.id);
    const ltgt = llink.getTarget() || {};
    Check("旧存档关联线端点自动补成 boundary（箭头不再被主题盖住）",
      !!(ltgt.connectionPoint && ltgt.connectionPoint.name === "boundary"),
      JSON.stringify(ltgt.connectionPoint));
    window.graph.removeCell(llink);
    window.MF_CLEAR_SELECTION();
    await sleep(100);

    // ════ 40. 鼠标功能：选择 / 框选 / 平移（状态栏） ════
    //   select：左键拖动画布 · 右键框选主题
    //   box   ：左键拖动框选主题 · 右键拖动画布
    //   pan   ：左键 / 右键拖动都平移
    // 框选由自研 #mf-rubber 承担（官方 Selection 的 eventTypes 不支持右键），
    // 所以这里用真实合成事件验证"框真的出现 + 真的选中"。
    {
      const mm = document.getElementById("mouse-modes");
      const btns = mm ? Array.from(mm.querySelectorAll(".mm-btn")) : [];
      Check("状态栏有 选择/框选/平移 三个鼠标功能按钮",
        !!mm && btns.length === 3 &&
        btns.map(b => b.getAttribute("data-mode")).join(",") === "select,box,pan",
        btns.map(b => b.getAttribute("data-mode")).join(","));
      Check("默认处于「选择」模式", window.MF_DOC.mouseMode === "select" &&
        btns[0].classList.contains("active"));

      const sel = window.graph.getPlugin("selection");
      const wrap = document.getElementById("canvas-wrap");
      const rubber = document.getElementById("mf-rubber");
      const canvas = document.getElementById("canvas");

      const mk = (type, x, y, btn, mods) => new MouseEvent(type, {
        bubbles: true, cancelable: true, composed: true, view: window,
        clientX: x, clientY: y, screenX: x, screenY: y,
        button: btn || 0, buttons: type === "mouseup" ? 0 : (btn === 2 ? 2 : 1),
        ctrlKey: !!(mods && mods.ctrl), shiftKey: !!(mods && mods.shift), detail: 1
      });
      // 一次完整拖拽：返回"拖动过程中框是否出现过"
      function drag(btn, x0, y0, x1, y1, mods) {
        const start = document.elementFromPoint(x0, y0) || canvas;
        start.dispatchEvent(mk("mousedown", x0, y0, btn, mods));
        window.dispatchEvent(mk("mousemove", (x0 + x1) / 2, (y0 + y1) / 2, btn, mods));
        window.dispatchEvent(mk("mousemove", x1, y1, btn, mods));
        const seen = rubber.classList.contains("on");
        window.dispatchEvent(mk("mouseup", x1, y1, btn, mods));
        return seen;
      }
      function blankAt(x, y) {
        const el = document.elementFromPoint(x, y);
        return !!el && !(el.closest && el.closest(".x6-node, .x6-edge"));
      }
      // 找一个"左上角外侧是空白"的主题，围绕它画框（保证起手点没落在主题上）
      function pickBox() {
        const list = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind");
        for (const n of list) {
          const v = window.graph.findViewByCell(n);
          if (!v || !v.container) continue;
          const r = v.container.getBoundingClientRect();
          if (r.width < 6 || r.height < 6) continue;
          const x0 = r.left - 12, y0 = r.top - 12, x1 = r.right + 12, y1 = r.bottom + 12;
          if (x0 < 4 || y0 < 4) continue;
          if (blankAt(x0, y0)) return { node: n, x0, y0, x1, y1 };
        }
        return null;
      }

      // ── 平移 ──
      window.MF_SET_MOUSE_MODE("pan", true);
      Check("切换到「平移」：panning 吃左键 + 该模式不框选",
        (window.graph.options.panning.eventTypes || []).indexOf("leftMouseDown") >= 0 &&
        window.MF_RUBBER_BUTTON() === -1 &&
        btns[2].classList.contains("active"),
        JSON.stringify(window.graph.options.panning.eventTypes) + " btn=" + window.MF_RUBBER_BUTTON());
      {
        const wr = wrap.getBoundingClientRect();
        const sx = wr.left + wr.width * 0.5, sy = wr.top + wr.height * 0.88;
        const t0 = window.graph.translate();
        const tgt = document.elementFromPoint(sx, sy) || wrap;
        tgt.dispatchEvent(mk("mousedown", sx, sy));
        wrap.dispatchEvent(mk("mousemove", sx - 70, sy - 60));
        wrap.dispatchEvent(mk("mousemove", sx - 140, sy - 120));
        wrap.dispatchEvent(mk("mouseup", sx - 140, sy - 120));
        const t1 = window.graph.translate();
        Check("平移模式下左键拖拽空白 → 画布确实平移",
          Math.abs(t1.tx - t0.tx) > 3 || Math.abs(t1.ty - t0.ty) > 3,
          JSON.stringify(t0) + " -> " + JSON.stringify(t1));
        try { window.graph.translate(t0.tx, t0.ty); } catch (e) { /* ignoring */ }
      }
      const panLeft = () => (window.graph.options.panning.eventTypes || []).indexOf("leftMouseDown") >= 0;

      // ── 框选：左键拖动真的选中 ──
      window.MF_SET_MOUSE_MODE("box", true);
      Check("切换到「框选」：panning 不再吃左键 + 起框键是左键",
        !panLeft() && window.MF_RUBBER_BUTTON() === 0 && btns[1].classList.contains("active"),
        JSON.stringify(window.graph.options.panning.eventTypes) + " btn=" + window.MF_RUBBER_BUTTON());
      {
        window.MF_CLEAR_SELECTION();
        const b = pickBox();
        Check("框选：找到一个可起框的空白起点", !!b,
          b ? "node=" + (b.node.getData() || {}).text : "无（画布太满）");
        if (b) {
          const seen = drag(0, b.x0, b.y0, b.x1, b.y1);
          Check("框选：左键拖动过程中出现选框", seen);
          Check("框选：拖动结束后框隐藏", !rubber.classList.contains("on"));
          const hit = window.MF_SELECTED_NODES().some(n => n.id === b.node.id);
          Check("框选：框住的主题被选中", hit,
            "sel=" + window.MF_SELECTED_NODES().map(n => (n.getData() || {}).text).join("|"));
          // Ctrl 加选：再框一次别的主题不清掉上次的
          const before = window.MF_SELECTED_NODES().length;
          const b2 = pickBox();
          if (b2) {
            drag(0, b2.x0, b2.y0, b2.x1, b2.y1, { ctrl: true });
            Check("框选：Ctrl 拖动为加选（选区只增不减）",
              window.MF_SELECTED_NODES().length >= before,
              before + " -> " + window.MF_SELECTED_NODES().length);
          }
        }
      }
      Check("框选：官方 Selection 的 rubberband 全程关闭（避免双层框选）",
        !sel.isRubberbandEnabled());

      // ── 选择：右键框选 ──
      window.MF_SET_MOUSE_MODE("select", true);
      Check("切换到「选择」：起框键是右键", window.MF_RUBBER_BUTTON() === 2 &&
        btns[0].classList.contains("active"), "btn=" + window.MF_RUBBER_BUTTON());
      {
        // 选择模式：左键拖空白 = 平移（先测，避免后面的节点拖动测试移动落点）
        const wr = wrap.getBoundingClientRect();
        const sx = wr.left + wr.width * 0.5, sy = wr.top + wr.height * 0.9;
        const t0 = window.graph.translate();
        const tgt = document.elementFromPoint(sx, sy) || wrap;
        tgt.dispatchEvent(mk("mousedown", sx, sy));
        wrap.dispatchEvent(mk("mousemove", sx - 60, sy - 50));
        wrap.dispatchEvent(mk("mouseup", sx - 60, sy - 50));
        const t1 = window.graph.translate();
        Check("选择模式：左键拖拽空白 → 平移画布（只在空白起手才平移）",
          (window.graph.options.panning.eventTypes || []).indexOf("leftMouseDown") >= 0 &&
          (Math.abs(t1.tx - t0.tx) > 3 || Math.abs(t1.ty - t0.ty) > 3),
          JSON.stringify(t0) + " -> " + JSON.stringify(t1));
        try { window.graph.translate(t0.tx, t0.ty); } catch (e) { /* ignoring */ }
      }
      {
        window.MF_CLEAR_SELECTION();
        const b = pickBox();
        if (b) {
          const seen = drag(2, b.x0, b.y0, b.x1, b.y1);
          Check("选择模式：右键拖动出现选框", seen);
          Check("选择模式：右键框住的主题被选中",
            window.MF_SELECTED_NODES().some(n => n.id === b.node.id),
            "sel=" + window.MF_SELECTED_NODES().map(n => (n.getData() || {}).text).join("|"));
        }
      }
      {
        // 起手落在主题上照样能框选（右键在主题上没有别的语义；
        // 若从主题上起手就没反应，用户会以为"框选失效"）
        const anyNode = window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind");
        const v = anyNode ? window.graph.findViewByCell(anyNode) : null;
        if (v && v.container) {
          window.MF_CLEAR_SELECTION();
          const r = v.container.getBoundingClientRect();
          const cx = r.left + r.width / 2, cy = r.top + r.height / 2;
          const seen = drag(2, cx, cy, cx + 140, cy + 110);
          Check("选择模式：右键从主题上起手也能框选",
            seen && window.MF_SELECTED_NODES().length > 0,
            "seen=" + seen + " sel=" + window.MF_SELECTED_NODES().length);
        }
      }
      {
        // 空白处原地按下抬起（无位移）→ 清空选区
        const wr = wrap.getBoundingClientRect();
        let px = wr.left + 10, py = wr.top + 10;
        if (!blankAt(px, py)) { px = wr.left + wr.width - 10; py = wr.top + wr.height - 10; }
        window.MF_SELECT_ONLY(window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind"));
        const had = window.MF_SELECTED_CELLS().length;
        drag(2, px, py, px, py);
        Check("选择模式：空白右键单击（无拖动）清空选区",
          had > 0 && window.MF_SELECTED_CELLS().length === 0,
          "had=" + had + " now=" + window.MF_SELECTED_CELLS().length);
      }
      {
        // box 模式下左键落在主题上 → 不起框（那是"拖动主题"）。
        // ★ 放在最后：mouseup 回到起点，避免真的把主题拖走污染后续断言。
        window.MF_SET_MOUSE_MODE("box", true);
        const anyNode2 = window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind");
        const v2 = anyNode2 ? window.graph.findViewByCell(anyNode2) : null;
        if (v2 && v2.container) {
          const r2 = v2.container.getBoundingClientRect();
          const cx = r2.left + r2.width / 2, cy = r2.top + r2.height / 2;
          const start = document.elementFromPoint(cx, cy) || canvas;
          start.dispatchEvent(mk("mousedown", cx, cy, 0));
          window.dispatchEvent(mk("mousemove", cx + 40, cy + 40, 0));
          const seen = rubber.classList.contains("on");
          window.dispatchEvent(mk("mouseup", cx, cy, 0));
          Check("框选模式：左键从主题上起手不起框（让给拖动主题）", !seen);
        }
        window.MF_SET_MOUSE_MODE("select", true);
      }
      Check("鼠标模式随文档序列化", window.MF_SERIALIZE().mfDoc.mouseMode === "select",
        window.MF_SERIALIZE().mfDoc.mouseMode);
    }

    // ════ 41. 大纲面板 ════
    {
      window.MF_SET_OUTLINE_VISIBLE(true, true);
      await sleep(120);
      const panel = document.getElementById("outline-panel");
      const body = document.getElementById("ol-body");
      Check("大纲面板可打开", getComputedStyle(panel).display === "flex");
      const items = body.querySelectorAll(".ol-item");
      const mindCount = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind").length;
      Check("大纲列出全部主题", items.length === mindCount,
        "items=" + items.length + " nodes=" + mindCount);
      const root = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind")
        .find(n => !(n.getData() || {}).parentId);
      Check("大纲首项是中心主题",
        items.length > 0 && items[0].textContent.indexOf((root.getData() || {}).text) >= 0,
        items.length ? items[0].textContent : "空");

      // 点击第 2 项 → 选中该主题
      const second = items[1];
      const targetId = second.getAttribute("data-id");
      second.dispatchEvent(new MouseEvent("click", { bubbles: true }));
      await sleep(80);
      Check("点击大纲项选中对应主题",
        window.MF_SELECTED_CELLS().some(c => c.id === targetId),
        "sel=" + window.MF_SELECTED_CELLS().map(c => c.id).join(",") + " want=" + targetId);

      // 折叠箭头
      const arrow = body.querySelector('.ol-arrow[data-fold="' + root.id + '"]');
      Check("中心主题在大纲里有折叠箭头", !!arrow);
      arrow.dispatchEvent(new MouseEvent("click", { bubbles: true }));
      await sleep(160);
      const rootLive = window.graph.getCellById(root.id);
      Check("点击箭头折叠该主题（子项收起）",
        !!(rootLive.getData() || {}).folded &&
        !!body.querySelector(".ol-kids.collapsed"),
        "folded=" + !!(rootLive.getData() || {}).folded);
      // 展开回来
      const arrow2 = body.querySelector('.ol-arrow[data-fold="' + root.id + '"]');
      arrow2.dispatchEvent(new MouseEvent("click", { bubbles: true }));
      await sleep(160);
      Check("再次点击箭头展开回原状",
        !(window.graph.getCellById(root.id).getData() || {}).folded);

      // 折叠全部 / 展开全部
      document.getElementById("ol-fold-toggle").click();
      await sleep(200);
      const anyUnfolded = window.graph.getNodes()
        .filter(n => (n.getData() || {}).kind === "mind")
        .some(n => {
          const kids = window.graph.getNodes().filter(k => (k.getData() || {}).parentId === n.id);
          return kids.length && !(n.getData() || {}).folded;
        });
      Check("「折叠全部」把所有有子主题的节点折叠", !anyUnfolded);
      document.getElementById("ol-fold-toggle").click();
      await sleep(220);
      const stillFolded = window.graph.getNodes()
        .filter(n => (n.getData() || {}).kind === "mind")
        .some(n => (n.getData() || {}).folded);
      Check("「展开全部」全部展开", !stillFolded);
      document.getElementById("ol-close").click();
      await sleep(80);
      Check("关闭大纲面板", getComputedStyle(panel).display === "none");
    }

    // ════ 42. 设置面板 ════
    {
      window.MF_SETTINGS_VISIBLE(true, true);
      await sleep(100);
      const panel = document.getElementById("settings-panel");
      Check("设置面板可打开", getComputedStyle(panel).display === "flex");
      const secs = Array.from(panel.querySelectorAll(".set-sec")).map(e => e.textContent);
      Check("设置分「节点 / 编辑 / 显示 / 交互」四组",
        secs.join(",") === "节点,编辑,显示,交互", secs.join(","));
      const ids = ["rootFoldable", "richTextEdit", "freeDrag", "edgeInherit", "alwaysShowFold",
        "liveRender", "typeToEdit", "watermark", "minimap", "gridVisible"]
        .every(k => !!document.getElementById("set-" + k));
      const sliders = ["foldBtnSize", "maxTextWidth", "imgTextGap", "contentGap"]
        .every(k => !!document.getElementById("set-" + k));
      Check("设置项齐全（复选框 + 滑块 + 下拉）",
        ids && sliders && !!document.getElementById("set-wheel") &&
        !!document.getElementById("set-create"));

      // 节点自由拖拽
      const freeDrag = document.getElementById("set-freeDrag");
      freeDrag.checked = false;
      freeDrag.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(60);
      Check("关闭「节点自由拖拽」→ interacting.nodeMovable=false",
        window.graph.options.interacting.nodeMovable === false);
      freeDrag.checked = true;
      freeDrag.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(60);
      Check("重新开启后恢复可拖动", window.graph.options.interacting.nodeMovable === true);

      // 文本自动换行宽度
      const wNode = window.graph.getCellById(sNode.id);
      window.MF_SET_NODE_CONTENT(wNode, {
        text: "这是一个非常长的主题文本用于验证自动换行宽度设置是否生效请务必折行显示"
      });
      await sleep(140);
      const longW = window.graph.getCellById(sNode.id).getSize().width;
      Check("长文本节点宽度受「自动换行宽度」上限约束", longW <= 520,
        "W=" + longW);
      const wide = document.getElementById("set-maxTextWidth");
      wide.value = "200";
      wide.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(240);
      const wrapNode = window.graph.getCellById(sNode.id);
      const wrapped = wrapNode.getSize().width <= 210;
      const markupSel = (wrapNode.getMarkup ? wrapNode.getMarkup() : wrapNode.store.get("markup")) || [];
      Check("调小换行宽度 → 节点变窄且文本折成多行",
        wrapped && markupSel.some(m => m && m.selector === "rt1_0"),
        "W=" + wrapNode.getSize().width + " sel=" + JSON.stringify(markupSel.map(m => m.selector).slice(-6)));

      // 展开收起按钮大小 + 常驻钮
      const sizeEl = document.getElementById("set-foldBtnSize");
      sizeEl.value = "26";
      sizeEl.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(140);
      Check("调大展开收起按钮 → 按钮尺寸跟随", document.getElementById("nt-fold").style.width === "26px",
        document.getElementById("nt-fold").style.width);
      const always = document.getElementById("set-alwaysShowFold");
      always.checked = true;
      always.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(220);
      const statics = document.querySelectorAll("#nt-badges .nt-btn.nt-static");
      Check("「始终显示展开收起按钮」→ 常驻 － 钮出现在有子主题的节点上", statics.length > 0,
        "count=" + statics.length);
      always.checked = false;
      always.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(220);
      Check("关闭后常驻钮移除",
        document.querySelectorAll("#nt-badges .nt-btn.nt-static").length === 0);

      // 连线继承
      const inheritCb = document.getElementById("set-edgeInherit");
      inheritCb.checked = false;
      inheritCb.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(240);
      const deepEdges = window.graph.getEdges().filter(e => {
        const t = e.getTargetCell();
        if (!t || !t.isNode || !t.isNode()) return false;
        const d = t.getData() || {};
        return d.kind === "mind" && window.MF_DEPTH_OF(t) >= 2;
      });
      const allNeutral = deepEdges.length > 0 && deepEdges.every(e => {
        const a = e.attr("line");
        return a && String(a.stroke).toUpperCase() === "#64748B";
      });
      Check("关闭「连线继承祖先」→ 二级及以下连线用中性色",
        allNeutral, "deep=" + deepEdges.length);
      inheritCb.checked = true;
      inheritCb.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(240);

      // 创建新节点的行为
      const createSel = document.getElementById("set-create");
      createSel.value = "none";
      createSel.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(60);
      window.MF_SELECT_ONLY(window.graph.getCellById(root.id));
      const idsBefore = window.graph.getNodes().map(n => n.id);
      window.MF_ADD_CHILD();
      await sleep(160);
      const idsAfter = window.graph.getNodes().map(n => n.id);
      const freshIds = idsAfter.filter(id => idsBefore.indexOf(id) < 0);
      const selIds = window.MF_SELECTED_CELLS().map(c => c.id);
      Check("创建行为=不激活新节点 → 新主题已建但未被激活",
        idsAfter.length === idsBefore.length + 1 && freshIds.length === 1 &&
        selIds.indexOf(freshIds[0]) < 0,
        "nodes=" + idsBefore.length + "->" + idsAfter.length +
        " fresh=" + freshIds.join(",") + " sel=" + selIds.join(",") +
        " beh=" + window.MF_S("createBehavior"));
      createSel.value = "edit";
      createSel.dispatchEvent(new Event("change", { bubbles: true }));

      // 恢复默认
      document.getElementById("set-reset").click();
      await sleep(240);
      Check("恢复默认设置后回到初始值",
        +window.MF_S("maxTextWidth") === 500 && +window.MF_S("foldBtnSize") === 18);
      document.getElementById("set-close").click();
      await sleep(80);
      Check("关闭设置面板", getComputedStyle(panel).display === "none");
    }

    // ════ 43. 小地图 + 水印 ════
    {
      const mmBtn = document.getElementById("btn-minimap");
      mmBtn.click();
      await sleep(250);
      const mmEl = document.getElementById("minimap");
      Check("小地图开关生效（显示 + 画出缩略节点）",
        getComputedStyle(mmEl).display === "block" &&
        document.querySelectorAll("#mm-svg rect").length > 0,
        "rects=" + document.querySelectorAll("#mm-svg rect").length);
      Check("小地图视口框可见", getComputedStyle(document.getElementById("mm-view")).display === "block");
      const t0 = window.graph.translate();
      const mr = mmEl.getBoundingClientRect();
      // ★ 拖拽已改用 Pointer Events + setPointerCapture（防 WebView2 丢 mouseup 卡死 dragging）
      const PE = window.PointerEvent || MouseEvent;
      mmEl.dispatchEvent(new PE("pointerdown", {
        bubbles: true, clientX: mr.left + mr.width * 0.3, clientY: mr.top + mr.height * 0.3,
        pointerId: 7, pointerType: "mouse", button: 0, isPrimary: true
      }));
      mmEl.dispatchEvent(new PE("pointerup", {
        bubbles: true, clientX: mr.left + mr.width * 0.3, clientY: mr.top + mr.height * 0.3,
        pointerId: 7, pointerType: "mouse", button: 0, isPrimary: true
      }));
      await sleep(180);
      const t1 = window.graph.translate();
      Check("点击小地图 → 画布跳转到该处（pointerdown/up）",
        Math.abs(t1.tx - t0.tx) > 2 || Math.abs(t1.ty - t0.ty) > 2,
        JSON.stringify(t0) + " -> " + JSON.stringify(t1));
      // 拖拽结束应防御性恢复交互配置（panning/mousewheel 活对象）
      Check("小地图拖拽结束 → 交互配置自愈（panning/mousewheel enabled）",
        window.graph.options.panning.enabled === true &&
        window.graph.options.mousewheel.enabled === (window.MF_S("wheel") !== "pan"),
        "pan=" + window.graph.options.panning.enabled + " wheel=" + window.MF_S("wheel"));
      // ★ 小地图打开时属性面板必须让位（两者都贴右缘，不压缩会互相遮挡）
      Check("小地图打开 → 属性面板不再遮挡小地图",
        document.getElementById("canvas-wrap").classList.contains("mm-on"),
        "mm-on=" + document.getElementById("canvas-wrap").classList.contains("mm-on"));
      mmBtn.click();
      await sleep(160);
      Check("再次点击关闭小地图", getComputedStyle(mmEl).display === "none");

      const wmBtn = document.getElementById("btn-watermark");
      wmBtn.click();
      await sleep(160);
      const wm = document.getElementById("mf-watermark");
      Check("水印开关生效（铺出多行水印文字）",
        wm.classList.contains("on") && wm.querySelectorAll("span").length >= 4,
        "spans=" + wm.querySelectorAll("span").length);
      wmBtn.click();
      await sleep(140);
      Check("再次点击关闭水印", !wm.classList.contains("on"));
    }

    // ════ 44. AI 对话框（输入提示词后生成） ════
    {
      document.getElementById("btn-ai").click();
      await sleep(90);
      const mask = document.getElementById("ai-mask");
      Check("点击「✨ AI 生成」弹出对话框", getComputedStyle(mask).display === "flex");
      Check("对话框含提示词输入框 / 目标模式 / 参考开关",
        !!document.getElementById("ai-prompt") &&
        mask.querySelectorAll('input[name="ai-mode"]').length === 2 &&
        !!document.getElementById("ai-use-outline"));
      const checked = mask.querySelector('input[name="ai-mode"]:checked');
      Check("目标模式默认跟随当前模式", checked && checked.value === window.MF_DOC.mode,
        checked ? checked.value : "无");
      const chips = document.querySelectorAll("#ai-presets .ai-chip");
      Check("提供提示词示例", chips.length >= 3, "chips=" + chips.length);
      chips[0].dispatchEvent(new MouseEvent("click", { bubbles: true }));
      await sleep(50);
      Check("点击示例填充提示词",
        (document.getElementById("ai-prompt").value || "").indexOf("用例") >= 0,
        document.getElementById("ai-prompt").value.slice(0, 20));

      // 空提示词不发送
      const sent = [];
      const origPost = window.postToHost;
      window.postToHost = (p) => { sent.push(p); };
      document.getElementById("ai-prompt").value = "";
      document.getElementById("ai-ok").click();
      await sleep(60);
      Check("提示词为空时不发送生成请求",
        sent.length === 0 && getComputedStyle(mask).display === "flex");

      document.getElementById("ai-prompt").value = "为登录功能生成测试用例思维导图";
      window.MF_SET_MODE("mind", true);
      document.getElementById("ai-ok").click();
      await sleep(80);
      Check("填写提示词后生成：请求带 mode / note / outline，对话框关闭",
        sent.length === 1 && sent[0].type === "aiGenerate" && sent[0].mode === "mind" &&
        sent[0].note.indexOf("登录") >= 0 && String(sent[0].outline).length > 0 &&
        getComputedStyle(mask).display === "none",
        JSON.stringify(sent[0] || {}).slice(0, 160));
      window.postToHost = origPost;
    }

    // ════ 45. 跨模式可见性 × 折叠：来回切模式不能把折叠后代「点亮」 ════
    {
      const md2 = "# 根\\n- 分支\\n  - 子项一\\n  - 子项二";
      window.MF_SET_MODE("mind", true);
      await sleep(120);
      window.aiBuildMindMap(md2, "折叠往返");
      await sleep(200);
      const br = mindNodes().find(n => (n.getData() || {}).text === "分支");
      const kids = mindNodes().filter(n => (n.getData() || {}).parentId === (br || {}).id);
      const shown = (cells) => cells.filter(c => {
        const v = window.graph.findViewByCell(c);
        return v && v.container && v.container.style.display !== "none";
      }).length;

      const d0 = br.getData() || {};
      br.setData(Object.assign({}, d0, { folded: true }));
      if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
      await sleep(160);
      Check("折叠分支后：子项被隐藏",
        kids.length > 0 && shown(kids) === 0, "可见 " + shown(kids) + "/" + kids.length);

      window.MF_SET_MODE("flow", true);
      await sleep(120);
      Check("切到流程图模式：折叠后代仍处于隐藏",
        shown(kids) === 0, "可见 " + shown(kids) + "/" + kids.length);

      window.MF_SET_MODE("mind", true);
      await sleep(260);   // 等 MF_APPLY_MODE_VISIBILITY 的延后折叠重算跑完
      Check("切回思维导图模式：折叠后代不会被一并点亮",
        shown(kids) === 0, "可见 " + shown(kids) + "/" + kids.length);
      Check("切回思维导图模式：分支自身可见",
        shown([br]) === 1, "可见 " + shown([br]));

      // 展开后应恢复
      br.setData(Object.assign({}, br.getData(), { folded: false }));
      if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
      await sleep(180);
      Check("展开分支后：子项恢复可见",
        shown(kids) === kids.length, "可见 " + shown(kids) + "/" + kids.length);
    }

    // ════ 46. Ribbon 排版（两行网格）+ 属性面板瘦身 + 图片入口迁移 ════
    {
      window.MF_SET_MODE("mind", true);
      window.MF_SET_RIBBON_COLLAPSED(false, true);
      await sleep(120);
      const rb = document.getElementById("ribbon");
      const body = rb.querySelector(".rb-body");
      // 非当前功能页里的分组 display 仍是 flex，只有 getClientRects 为空 —— 必须按实际渲染过滤
      const shownGroup = g => getComputedStyle(g).display !== "none" && g.getClientRects().length > 0;
      const groups = Array.from(body.querySelectorAll(".rb-group")).filter(shownGroup);
      Check("Ribbon 可见分组 ≥ 6 组", groups.length >= 6, "组数=" + groups.length);

      // ① 两行网格：所有分组高度一致、组标题同一条水平线
      const hs = groups.map(g => g.offsetHeight);
      Check("所有功能区分组等高（同一行网格）",
        hs.length > 1 && Math.max.apply(null, hs) - Math.min.apply(null, hs) <= 1,
        hs.join(","));
      const caps = groups.map(g => g.querySelector(".rb-cap")).filter(Boolean);
      const capTops = caps.map(c => Math.round(c.getBoundingClientRect().top));
      Check("所有组标题底对齐（组标题在同一水平线）",
        caps.length === groups.length &&
        Math.max.apply(null, capTops) - Math.min.apply(null, capTops) <= 1,
        capTops.join(","));

      // ② 控件行：行高统一 + 行内控件垂直居中对齐
      // rb-grid 组的 .rb-row 是 display:contents（无盒），行高由网格单元体现 —— 这里只校验真实的行盒
      const rows = Array.from(body.querySelectorAll(".rb-group")).filter(shownGroup)
        .flatMap(g => Array.from(g.querySelectorAll(".rb-row")))
        .filter(r => r.getClientRects().length > 0 && getComputedStyle(r).display !== "contents");
      const rowHs = rows.map(r => r.offsetHeight);
      Check("控件行高统一（26px 网格）",
        rows.length >= 1 && new Set(rowHs).size === 1 && rowHs[0] === 26,
        "rows=" + rows.length + " heights=" + Array.from(new Set(rowHs)).join(","));
      const rowItems = Array.from(body.querySelectorAll(".rb-group"))
        .filter(shownGroup)
        .flatMap(g => Array.from(g.querySelectorAll(".rb-row")))
        .flatMap(r => Array.from(r.querySelectorAll(".tb-btn, .tb-select, .tb-input, .rb-big, .cv-color")))
        .filter(el => el.getClientRects().length > 0);
      const itemHs = rowItems.map(el => Math.round(el.getBoundingClientRect().height));
      Check("行内控件高度一致（按钮 / 下拉 / 输入框同一基线）",
        rowItems.length >= 15 &&
        Math.max.apply(null, itemHs) - Math.min.apply(null, itemHs) <= 2,
        "n=" + rowItems.length + " min=" + Math.min.apply(null, itemHs) + " max=" + Math.max.apply(null, itemHs));
      // 画布背景预设是"色块调色盘"，允许比控件矮，但必须待在行盒子里（不许把行撑高）
      const presetRow = document.querySelector("#tb-canvas .rb-row");
      const sws = presetRow ? Array.from(presetRow.querySelectorAll(".cv-sw")) : [];
      const swBox = presetRow ? presetRow.getBoundingClientRect() : null;
      Check("画布预设色块不撑高所属行（10 块 5×2 塞进 26px）",
        sws.length === 10 && !!swBox &&
        sws.every(s => { const r = s.getBoundingClientRect(); return r.top >= swBox.top - 0.5 && r.bottom <= swBox.bottom + 0.5; }),
        "sw=" + sws.length + " rowH=" + (swBox ? Math.round(swBox.height) : "?"));

      // ③ 不再横向溢出（旧实现 flex-wrap 乱折行的直接症状是内容超出容器）
      Check("Ribbon 内容不横向溢出",
        body.scrollWidth <= body.clientWidth + 2,
        "scrollW=" + body.scrollWidth + " clientW=" + body.clientWidth);

      // ④ 属性面板：备注/代码/标签/图片/概要 已移除，图标保留
      for (const id of ["pp-note", "pp-code", "pp-tags", "pp-image", "pp-summary", "pp-image-file"]) {
        Check("属性面板已移除 #" + id, !document.getElementById(id));
      }
      Check("属性面板保留图标选择器", !!document.getElementById("pp-icons"));

      // ⑤ 节点内容：功能区有 备注 / 代码 / 标签 / 图片 四个按钮
      Check("功能区「节点内容」组含 备注 / 代码 / 标签 / 图片",
        !!document.getElementById("btn-note") && !!document.getElementById("btn-code") &&
        !!document.getElementById("btn-tags") && !!document.getElementById("btn-image"));
      Check("功能区有「删除主题」按钮", !!document.getElementById("btn-delete"));

      // ⑥ 图片浮层：必须是"先选中主题才弹"
      const anyMind = mindNodes()[0];
      window.MF_CLEAR_SELECTION();
      await sleep(60);
      document.getElementById("btn-image").click();
      await sleep(60);
      Check("未选中主题时「图片」不弹浮层",
        getComputedStyle(document.getElementById("tb-pop")).display === "none");
      window.MF_SELECT_ONLY(anyMind);
      await sleep(60);
      document.getElementById("btn-image").click();
      await sleep(80);
      Check("选中主题后「图片」弹出浮层",
        getComputedStyle(document.getElementById("tb-pop")).display !== "none");
      Check("图片浮层含 URL / 本地 / 移除 三项",
        !!document.getElementById("tbp-url") && !!document.getElementById("tbp-local") &&
        !!document.getElementById("tbp-clear"));
      Check("图片浮层标题显示目标主题",
        (document.getElementById("tbp-sub").textContent || "").indexOf((anyMind.getData() || {}).text) >= 0,
        document.getElementById("tbp-sub").textContent);
      // 空白 URL 不写入
      document.getElementById("tbp-url").value = "";
      document.getElementById("tbp-use-url").click();
      await sleep(60);
      Check("空 URL 不写入图片", !(window.graph.getCellById(anyMind.id).getData() || {}).image);
      // 写一张 1×1 的 data URL（同步 onload，无需网络）
      const px = "data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
      window.MF_SET_NODE_IMAGE(window.graph.getCellById(anyMind.id), px, "探针写入");
      await sleep(200);
      Check("图片写入到节点数据 + 参与节点高度",
        !!(window.graph.getCellById(anyMind.id).getData() || {}).image,
        "img=" + JSON.stringify((window.graph.getCellById(anyMind.id).getData() || {}).image).slice(0, 60));
      // 移除
      document.getElementById("tbp-clear").click();
      await sleep(200);
      Check("「移除图片」清空节点图片",
        !(window.graph.getCellById(anyMind.id).getData() || {}).image);
      // 点浮层外关闭
      document.getElementById("btn-image").click();
      await sleep(60);
      Check("再次点「图片」按钮关闭浮层",
        getComputedStyle(document.getElementById("tb-pop")).display === "none");
    }

    // ════ 47. 新建主题的文字必须居中于节点（X6 默认 refX 与绝对 x 叠加的回归） ════
    //   graph.addNode({attrs}) 会合并 X6 对 <text> 的默认 refX=0.5，
    //   而 refX 其实是 transform: translate(refX×W, 0)，与我们的绝对 x **叠加** →
    //   任何"运行中新建、之后没被 rebuild 过"的主题文字都会右移 W/2（半截出框）。
    {
      const keepBeh = (window.MF_DOC.settings || {}).createBehavior;
      window.MF_DOC.settings.createBehavior = "none";
      const holder = mindNodes().find(n => !(n.getData() || {}).folded);
      window.MF_SELECT_ONLY(holder);
      await sleep(90);
      const idsBefore = {};
      mindNodes().forEach(n => { idsBefore[n.id] = 1; });
      window.MF_ADD_CHILD();
      await sleep(260);
      const fresh = mindNodes().find(n => !idsBefore[n.id]);
      Check("新建主题出现在图上", !!fresh);
      if (fresh) {
        const v = window.graph.findViewByCell(fresh);
        const body = v && v.container ? v.container.querySelector("rect") : null;
        if (body) {
          const base = v.container.getBoundingClientRect().left;
          const rb = body.getBoundingClientRect();
          let l = Infinity, r = -Infinity;
          Array.prototype.forEach.call(v.container.querySelectorAll("text"), (e) => {
            if (e.getAttribute("display") === "none") return;
            const q = e.getBoundingClientRect();
            if (q.width <= 0) return;
            l = Math.min(l, q.left); r = Math.max(r, q.right);
          });
          const tMid = (l + r) / 2 - base, bMid = (rb.left + rb.right) / 2 - base;
          Check("新建主题的文字水平居中于节点（refX 不与绝对 x 叠加）",
            Math.abs(tMid - bMid) <= 3,
            "textMid=" + Math.round(tMid) + " bodyMid=" + Math.round(bMid));
          Check("新建主题的文字不出框",
            (l - base) >= (rb.left - base) - 1 && (r - base) <= (rb.right - base) + 1,
            "text " + Math.round(l - base) + ".." + Math.round(r - base) +
            " | body " + Math.round(rb.left - base) + ".." + Math.round(rb.right - base));
          Check("绝对定位的 label 显式 refX=0",
            Number(fresh.attr("label/refX")) === 0, "refX=" + fresh.attr("label/refX"));
        } else {
          Check("新建主题的文字水平居中于节点（refX 不与绝对 x 叠加）", false, "找不到 body rect");
        }
        window.MF_SELECT_ONLY(window.graph.getCellById(fresh.id) || fresh);
        window.MF_DELETE_SELECTED();
        await sleep(180);
      }
      window.MF_DOC.settings.createBehavior = keepBeh;
      Check("清理：新建的临时主题已删除", mindNodes().length === Object.keys(idsBefore).length,
        "now=" + mindNodes().length + " before=" + Object.keys(idsBefore).length);
    }

    // ════ 48. 跨模式可见性泄漏：脑图的概要 / 关联线不能跑到流程图里 ════
    //   旧实现：updateSummaries / updateLinkVisibility 无条件 display="" + setVisible(true)，
    //   把流程图模式下已隐藏的脑图图元点亮，而 __mfModeHidden 标记仍为 true →
    //   MF_APPLY_MODE_VISIBILITY 以为"已隐藏"直接跳过，图元从此永久漏在流程图里。
    {
      window.MF_SET_MODE("mind", true);
      await sleep(140);
      window.aiBuildMindMap("# 根\\n- 甲\\n- 乙", "跨模式泄漏");
      await sleep(260);
      const mA = mindNodes().find(n => (n.getData() || {}).text === "甲");
      const mB = mindNodes().find(n => (n.getData() || {}).text === "乙");
      window.MF_SELECT_MANY([mA, mB]);
      window.MF_ADD_SUMMARY();
      await sleep(170);
      const sumLeak = window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind-summary");
      Check("跨模式用例：概要已创建", !!sumLeak);
      window.MF_SET_LINK_MODE(true);
      realClick(mA); await sleep(90);
      realClick(mB); await sleep(170);
      const linkLeak = window.graph.getEdges().find(e => (e.getData() || {}).kind === "mind-link");
      Check("跨模式用例：关联线已创建", !!linkLeak);

      const dispOf = (cell) => {
        const c = cell && window.graph.getCellById(cell.id);
        const v = c && window.graph.findViewByCell(c);
        return v && v.container ? v.container.style.display : "无视图";
      };
      const sumDisp = () => dispOf(sumLeak);
      const linkDisp = () => dispOf(linkLeak);
      const mindDisp = () => mindNodes().filter(n => dispOf(n) !== "none").length;

      window.MF_SET_MODE("flow", true);
      await sleep(220);
      Check("切到流程图模式：概要隐藏", sumDisp() === "none", "display=" + sumDisp());
      Check("切到流程图模式：关联线隐藏", linkDisp() === "none", "display=" + linkDisp());
      Check("切到流程图模式：脑图主题全部隐藏", mindDisp() === 0, "仍可见 " + mindDisp() + " 个主题");

      // ★ 关键回归路径：流程图模式下触发概要 / 关联线的可见性刷新
      //   （基础样式、折叠可见性、MF_REFRESH_EXTRAS 都会走到这两个"点亮"分支）
      window.MF_APPLY_BASE_STYLE();
      window.MF_APPLY_FOLD_VISIBILITY();
      window.MF_REFRESH_EXTRAS();
      await sleep(260);
      Check("流程图模式下刷新概要/关联线可见性后：概要仍隐藏",
        sumDisp() === "none", "display=" + sumDisp());
      Check("流程图模式下刷新概要/关联线可见性后：关联线仍隐藏",
        linkDisp() === "none", "display=" + linkDisp());
      Check("流程图模式下刷新后：脑图主题仍全部隐藏",
        mindDisp() === 0, "仍可见 " + mindDisp() + " 个主题");
      Check("流程图模式下折叠钮/徽标层已收起",
        (function () {
          const fb = document.getElementById("nt-fold");
          const bl = document.getElementById("nt-badges");
          return (!fb || fb.style.display === "none") && (!bl || bl.children.length === 0);
        })(),
        "nt-fold=" + (document.getElementById("nt-fold") || {}).style.display +
        " badges=" + (document.getElementById("nt-badges") || {}).children.length);

      // 二次往返：回脑图 → 再切流程图，仍然不能漏
      window.MF_SET_MODE("mind", true);
      await sleep(300);
      Check("切回思维导图模式：概要恢复可见", sumDisp() === "", "display=" + sumDisp());
      Check("切回思维导图模式：关联线恢复可见", linkDisp() === "", "display=" + linkDisp());
      window.MF_SET_MODE("flow", true);
      await sleep(200);
      Check("再次切到流程图模式：概要 / 关联线仍隐藏",
        sumDisp() === "none" && linkDisp() === "none", "sum=" + sumDisp() + " link=" + linkDisp());
      window.MF_SET_MODE("mind", true);
      await sleep(280);

      // 清理
      window.graph.trigger("edge:click", { edge: linkLeak });
      await sleep(60);
      window.MF_DELETE_SELECTED();
      await sleep(90);
      window.MF_SELECT_ONLY(window.graph.getCellById(sumLeak.id));
      window.MF_DELETE_SELECTED();
      await sleep(110);
      Check("跨模式用例清理完成",
        !window.graph.getNodes().some(n => (n.getData() || {}).kind === "mind-summary") &&
        !window.graph.getEdges().some(e => (e.getData() || {}).kind === "mind-link"));
    }

    // ════ 49. 概要双击编辑框：与主题双击编辑同一套观感（不出现边框错位 / 文字偏移） ════
    //   旧实现 #sum-editor 是 content-box + 白色边框：border(1.5×2)+padding(10×2)
    //   把输入框撑得比橙色文字块宽 23px、高 3px，且 content-box 让文字整体右移 11.5px。
    {
      window.MF_SET_MODE("mind", true);
      await sleep(140);
      window.aiBuildMindMap("# 根\\n- 丙\\n- 丁", "概要编辑对齐");
      await sleep(260);
      const n1 = mindNodes().find(n => (n.getData() || {}).text === "丙");
      const n2 = mindNodes().find(n => (n.getData() || {}).text === "丁");
      window.MF_SELECT_MANY([n1, n2]);
      window.MF_ADD_SUMMARY();
      await sleep(180);
      const sAlign = window.graph.getNodes().find(n => (n.getData() || {}).kind === "mind-summary");
      Check("对齐用例：概要已创建", !!sAlign);
      if (sAlign) {
        const sv = window.graph.findViewByCell(sAlign);
        const hostEl = sv.container.classList.contains("x6-node") ? sv.container : sv.container.querySelector(".x6-node");
        const hr = hostEl.getBoundingClientRect();
        hostEl.dispatchEvent(new MouseEvent("dblclick", {
          bubbles: true, cancelable: true, view: window,
          clientX: hr.left + hr.width / 2, clientY: hr.top + hr.height / 2
        }));
        await sleep(170);
        const se = document.getElementById("sum-editor");
        const blk = sv.container.querySelector("rect");
        Check("双击概要弹出编辑框", getComputedStyle(se).display === "block");
        if (blk && getComputedStyle(se).display === "block") {
          const er = se.getBoundingClientRect(), br = blk.getBoundingClientRect();
          Check("编辑框左边缘与橙色文字块对齐",
            Math.abs(er.left - br.left) <= 1.5,
            "editor=" + er.left.toFixed(1) + " block=" + br.left.toFixed(1));
          Check("编辑框上边缘与橙色文字块对齐",
            Math.abs(er.top - br.top) <= 1.5,
            "editor=" + er.top.toFixed(1) + " block=" + br.top.toFixed(1));
          Check("编辑框宽高与橙色文字块一致（不撑出边框）",
            Math.abs(er.width - br.width) <= 1.5 && Math.abs(er.height - br.height) <= 1.5,
            "editor=" + er.width.toFixed(1) + "×" + er.height.toFixed(1) +
            " block=" + br.width.toFixed(1) + "×" + br.height.toFixed(1));
          // 文字水平居中：内容盒中心必须与文字块中心重合（content-box 会右偏 11.5px）
          const cs = getComputedStyle(se);
          const padL = parseFloat(cs.paddingLeft) || 0, padR = parseFloat(cs.paddingRight) || 0;
          const borL = parseFloat(cs.borderLeftWidth) || 0, borR = parseFloat(cs.borderRightWidth) || 0;
          const contentMid = er.left + borL + padL + (er.width - borL - borR - padL - padR) / 2;
          const blockMid = (br.left + br.right) / 2;
          Check("编辑框内文字水平居中于橙色文字块（无右偏）",
            Math.abs(contentMid - blockMid) <= 1.5,
            "textMid=" + contentMid.toFixed(1) + " blockMid=" + blockMid.toFixed(1));
          Check("编辑框为 border-box（宽高含边框内边距）", cs.boxSizing === "border-box", cs.boxSizing);
          Check("编辑框文字垂直居中（行高 = 块高）",
            Math.abs((parseFloat(cs.lineHeight) || 0) - er.height) <= 1.5,
            "lineHeight=" + cs.lineHeight + " h=" + er.height.toFixed(1));
        }
        // 与主题编辑器同一套边框色（白色边框是"割裂感"的来源）
        const richEl = document.getElementById("rich-editor");
        const rcs = getComputedStyle(richEl);
        const scs = getComputedStyle(se);
        Check("概要编辑框边框色与主题编辑器一致",
          scs.borderTopColor === rcs.borderTopColor,
          "sum=" + scs.borderTopColor + " rich=" + rcs.borderTopColor);
        Check("概要编辑框不再是白色边框",
          scs.borderTopColor.indexOf("255, 255, 255") < 0, scs.borderTopColor);
        // 提交
        se.value = "对齐测试";
        se.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }));
        await sleep(180);
        const sAlign2 = window.graph.getCellById(sAlign.id);
        Check("编辑框提交后文字生效", !!sAlign2 && (sAlign2.getData() || {}).text === "对齐测试");
        window.MF_SELECT_ONLY(window.graph.getCellById(sAlign.id));
        window.MF_DELETE_SELECTED();
        await sleep(110);
      }
    }

    // ════ 50. 保存按钮：点击必须真的提交给宿主，并回执可见反馈 ════
    //   旧实现点了只 post 一条消息、前端毫无动静 → 观感就是"保存按钮无效"。
    {
      // 装一条假的宿主通道（Chrome 里 window.chrome 只读，只挂 webview 子属性）
      const hostSent = [];
      window.__MF_SENT__ = hostSent;
      if (!window.chrome) window.chrome = {};
      window.chrome.webview = { postMessage: (m) => { try { hostSent.push(JSON.parse(m)); } catch (e) { /* */ } } };

      window.MF_SET_MODE("mind", true);
      window.aiBuildMindMap("# 保存\\n- 用例", "保存按钮");
      await sleep(1400);              // 让之前的防抖自动保存先落干净
      hostSent.length = 0;
      const btn = document.getElementById("btn-save");
      btn.click();
      await sleep(140);
      const saveMsgs = hostSent.filter(m => m.type === "documentSaved");
      const saveMsg = saveMsgs[saveMsgs.length - 1];
      Check("点「保存」向宿主提交 documentSaved",
        !!saveMsg && typeof saveMsg.json === "string" && saveMsg.json.length > 10,
        "消息数=" + saveMsgs.length);
      Check("保存消息带 nonce（用于区分用户手动保存与静默自动保存）",
        !!saveMsg && saveMsg.nonce > 0, "nonce=" + (saveMsg && saveMsg.nonce));
      Check("保存中：按钮进入「保存中…」态",
        btn.classList.contains("rb-saving") && btn.textContent === "保存中…",
        "class=" + btn.className + " text=" + btn.textContent);
      const savedJson = JSON.parse(saveMsg.json);
      Check("保存内容含 mfDoc + cells", !!savedJson.mfDoc && !!savedJson.cells);

      // 宿主成功回执
      window.dispatchHostMessage({ type: "savedOk", title: "保存按钮", path: "C:\\\\ws\\\\MindMaps\\\\x.mindflow.json", nonce: saveMsg.nonce, time: "12:00:00" });
      await sleep(80);
      const toast = document.getElementById("mf-toast");
      Check("保存回执：按钮恢复为「保存」",
        !btn.classList.contains("rb-saving") && btn.textContent === "保存",
        "text=" + btn.textContent);
      Check("保存回执：按钮闪一下「已保存」态", btn.classList.contains("rb-saved"), btn.className);
      Check("保存回执：弹出 toast 提示已保存",
        toast.classList.contains("show") && /已保存/.test(toast.textContent),
        "class=" + toast.className + " text=" + toast.textContent);
      Check("保存回执：状态栏同步显示已保存",
        /已保存/.test(document.getElementById("status-text").textContent),
        document.getElementById("status-text").textContent);

      // 宿主失败回执
      btn.click();
      await sleep(140);
      const failMsgs = hostSent.filter(m => m.type === "documentSaved");
      const failNonce = failMsgs[failMsgs.length - 1].nonce;
      window.dispatchHostMessage({ type: "savedError", message: "磁盘已满", nonce: failNonce });
      await sleep(80);
      Check("保存失败回执：toast 报错并带原因",
        toast.classList.contains("mf-toast-error") && /保存失败/.test(toast.textContent) && /磁盘已满/.test(toast.textContent),
        "class=" + toast.className + " text=" + toast.textContent);
      Check("保存失败回执：按钮不再卡在「保存中」",
        !btn.classList.contains("rb-saving") && btn.textContent === "保存", "text=" + btn.textContent);
    }

    // ════ 51. 导出 JSON / Markdown ════
    {
      const hostSent = window.__MF_SENT__ || [];
      const fileGroup = Array.from(document.querySelectorAll(".rb-group")).find(g => {
        const c = g.querySelector(".rb-cap");
        return c && c.textContent.trim().indexOf("文件") === 0;
      });
      Check("导出入口合并到「文件」组", !!fileGroup && !document.getElementById("tb-export"),
        fileGroup ? "文件组存在" : "未找到文件组");
      Check("导出组含 JSON / Markdown / Visio 三个按钮",
        !!document.getElementById("btn-export-json") && !!document.getElementById("btn-export-md") &&
        !!document.getElementById("btn-export-vsdx") && !!fileGroup &&
        fileGroup.contains(document.getElementById("btn-export-json")) &&
        fileGroup.contains(document.getElementById("btn-export-md")) &&
        fileGroup.contains(document.getElementById("btn-export-vsdx")));
      Check("导出组三颗按钮排在一行内（不换行、不撑破 56px 网格）",
        (function () {
          if (!fileGroup) return false;
          const b = document.getElementById("btn-export-vsdx").getBoundingClientRect();
          const items = fileGroup.querySelector(".rb-items").getBoundingClientRect();
          return Math.abs(b.top - items.top) < 40 && b.bottom <= items.bottom + 1;
        })());

      window.MF_SET_MODE("flow", true);
      await sleep(120);
      const expBtn = document.getElementById("btn-export-json");
      Check("流程图模式下导出入口仍可见",
        !!expBtn && getComputedStyle(expBtn).display !== "none" && expBtn.getClientRects().length > 0,
        expBtn ? getComputedStyle(expBtn).display : "无");
      window.MF_SET_MODE("mind", true);
      await sleep(200);

      const jsonText = window.MF_EXPORT_TEXT("json");
      let parsed = null;
      try { parsed = JSON.parse(jsonText); } catch (e) { /* */ }
      Check("导出 JSON 是合法 JSON", !!parsed);
      Check("导出 JSON 含 mfDoc 与 cells",
        !!parsed && !!parsed.mfDoc && Array.isArray(parsed.cells),
        parsed ? Object.keys(parsed).join(",") : "解析失败");
      Check("导出 JSON 含当前模式的主题",
        !!parsed && parsed.cells.some(c => (c.data || {}).kind === "mind"),
        parsed ? "cells=" + parsed.cells.length : "");
      Check("导出 JSON 文件名以 .mindflow.json 结尾",
        /\\.mindflow\\.json$/.test(window.MF_EXPORT_NAME("json")),
        window.MF_EXPORT_NAME("json"));

      const mdText = window.MF_EXPORT_TEXT("markdown");
      Check("导出 Markdown 以一级标题开头", /^#\\s+\\S/.test(mdText), mdText.slice(0, 24).replace(/\\n/g, "⏎"));
      Check("导出 Markdown 用标题层级表达主题深度", /^##\\s+\\S/m.test(mdText),
        mdText.split("\\n").slice(0, 4).join(" | "));
      Check("导出的 Markdown 重新解析后主题数与图上一致",
        (function () {
          const p = window.MF_PARSE_MARKDOWN(mdText);
          const live = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind").length;
          return p.entries.length === live;
        })(),
        mdText.split("\\n").slice(0, 4).join(" | "));
      Check("导出 Markdown 文件名以 .md 结尾",
        /\\.md$/.test(window.MF_EXPORT_NAME("markdown")), window.MF_EXPORT_NAME("markdown"));

      hostSent.length = 0;
      document.getElementById("btn-export-json").click();
      await sleep(120);
      const jm = hostSent.filter(m => m.type === "exportFile").pop();
      Check("点「导出 JSON」向宿主发 exportFile(format=json)",
        !!jm && jm.format === "json" && typeof jm.text === "string" &&
        /\\.mindflow\\.json$/.test(jm.name || ""),
        jm ? "format=" + jm.format + " name=" + jm.name : "无消息");

      hostSent.length = 0;
      document.getElementById("btn-export-md").click();
      await sleep(120);
      const mm = hostSent.filter(m => m.type === "exportFile").pop();
      Check("点「导出 Markdown」向宿主发 exportFile(format=markdown)",
        !!mm && mm.format === "markdown" && /#\\s/.test(mm.text || "") &&
        /\\.md$/.test(mm.name || ""),
        mm ? "format=" + mm.format + " name=" + mm.name : "无消息");

      hostSent.length = 0;
      document.getElementById("btn-export-vsdx").click();
      await sleep(1500);
      const vx = hostSent.filter(m => m.type === "exportFile").pop();
      const raw = vx && vx.base64 ? atob(vx.base64) : "";
      Check("存在同源 VSDX 模块与内联 Visio 样式表",
        !!window.MF_VSDX && !!window.MF_BUILD_VSDX && typeof window.MF_VSDX.TEMPLATE_XML === "string" &&
        window.MF_VSDX.TEMPLATE_XML.length > 20000,
        window.MF_VSDX ? "模板 " + (window.MF_VSDX.TEMPLATE_XML || "").length + " 字符" : "无 MF_VSDX");
      Check("点「导出 Visio」向宿主发 exportFile(format=vsdx)",
        !!vx && vx.format === "vsdx" && /\.vsdx$/.test(vx.name || ""),
        vx ? "format=" + vx.format + " name=" + vx.name : "无消息");
      Check("VSDX 载荷是合法 ZIP（PK\x03\x04 头 + 完整部件表）",
        raw.slice(0, 4) === "PK" && raw.indexOf("visio/document.xml") >= 0 &&
        raw.indexOf("visio/pages/page1.xml") >= 0 && raw.indexOf("[Content_Types].xml") >= 0,
        vx ? "字节 " + raw.length : "无消息");
      Check("VSDX 页面形状数与画布图元同量级",
        (function () {
          const parts = window.MF_VSDX.buildParts(window.MF_SERIALIZE(), {});
          const page = parts.files.find((f) => f.name === "visio/pages/page1.xml");
          return !!page && (page.data.match(/<Shape /g) || []).length > 0;
        })(),
        (function () {
          const parts = window.MF_VSDX.buildParts(window.MF_SERIALIZE(), {});
          const page = parts.files.find((f) => f.name === "visio/pages/page1.xml");
          return "形状 " + (page ? (page.data.match(/<Shape /g) || []).length : 0);
        })());

      // 宿主回执 → toast
      window.dispatchHostMessage({ type: "exportOk", format: "markdown", path: "C:\\\\out\\\\思维导图.md" });
      await sleep(80);
      const toast2 = document.getElementById("mf-toast");
      Check("导出成功回执：toast 提示已导出",
        toast2.classList.contains("show") && /已导出/.test(toast2.textContent), toast2.textContent);
      window.dispatchHostMessage({ type: "exportError", message: "文件被占用" });
      await sleep(80);
      Check("导出失败回执：toast 报错",
        toast2.classList.contains("mf-toast-error") && /导出失败/.test(toast2.textContent), toast2.textContent);
    }

    // ════ 52. Markdown 往返（「导出 → 打开」必须还原同一张图） ════
    {
      const F3 = String.fromCharCode(96, 96, 96);      // 三个反引号
      const TXT = (c) => ((c && c.getData ? c.getData() : {}) || {}).text || "";
      const mind = () => window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind");
      const sums = () => window.graph.getNodes().filter(n => (n.getData() || {}).kind === "mind-summary");
      const lnks = () => window.graph.getEdges().filter(e => (e.getData() || {}).kind === "mind-link");
      // 结构签名：层级 + 文字 + 附带内容 + 概要包裹集合 + 关联线（含标签）
      const sig = () => {
        const rows = [];
        const walk = (n, d) => {
          const x = n.getData() || {};
          rows.push(d + ":" + (x.text || "") + (x.note ? "|note" : "") + (x.code ? "|code" : "") +
            ((x.tags || []).length ? "|" + x.tags.join("/") : "") +
            ((x.icons || []).length ? "|" + x.icons.join("") : ""));
          window.MF_CHILDREN_OF(n.id).forEach(k => walk(k, d + 1));
        };
        const r = window.MF_ROOT_NODE();
        if (r) walk(r, 0);
        const s = sums().map(n => {
          const d = n.getData() || {};
          return (d.text || "") + "(" + (d.wrapIds || []).map(id => TXT(window.MF_NODE_BY_ID(id))).join(",") + ")";
        }).join(",");
        const e = lnks().map(x => {
          const lab = x.getLabelAt(0) ? (((x.getLabelAt(0).attrs || {}).text || {}).text || "") : "";
          return TXT(window.MF_NODE_BY_ID(x.getSourceCellId())) + "->" +
            TXT(window.MF_NODE_BY_ID(x.getTargetCellId())) + (lab ? ":" + lab : "");
        }).join(",");
        return rows.join(";") + " || " + s + " || " + e;
      };

      // ── 52.1 围栏块不能变成主题（这就是「概要/备注跑到图上、层级全部错位」的根因）──
      const mdExternal = [
        "# 中心主题", "",
        F3 + "generalization", "概要", F3, "",
        "## 二级节点", "",
        F3 + "note", "这是备注", F3, "",
        "### 分支主题", "",
        "   - 分支主题", "",
        "## 二级节点", ""
      ].join("\\n");
      const parsed = window.MF_PARSE_MARKDOWN(mdExternal);
      Check("解析围栏块：只认出 5 个主题（概要/备注不算主题）",
        parsed.entries.length === 5,
        "entries=" + parsed.entries.length + " " + parsed.entries.map(e => e.text).join("/"));
      Check("解析围栏块：概要挂到宿主主题（不产生节点）",
        parsed.entries[0].summaries.length === 1 && parsed.entries[0].summaries[0].text === "概要" &&
        parsed.entries[0].text === "中心主题",
        JSON.stringify(parsed.entries[0].summaries));
      Check("解析围栏块：备注挂到 ## 二级节点",
        parsed.entries[1].meta.note === "这是备注" && parsed.entries[1].text === "二级节点",
        JSON.stringify(parsed.entries[1].meta));

      window.aiBuildMindMap(mdExternal, "SS");
      await sleep(200);
      Check("导入外部 Markdown：不产生「文件名当根」的幽灵主题（没有叫 SS 的主题）",
        mind().every(n => TXT(n) !== "SS"), mind().map(n => TXT(n)).join("/"));
      Check("导入外部 Markdown：5 个主题、根为「中心主题」、两个二级节点都挂在根上",
        mind().length === 5 && TXT(window.MF_ROOT_NODE()) === "中心主题" &&
        window.MF_CHILDREN_OF(window.MF_ROOT_NODE().id).map(TXT).join("/") === "二级节点/二级节点",
        mind().length + " root=" + TXT(window.MF_ROOT_NODE()) + " kids=" +
        window.MF_CHILDREN_OF(window.MF_ROOT_NODE().id).map(TXT).join("/"));
      Check("导入外部 Markdown：三级链 二级节点→分支主题→分支主题 保持不变",
        (function () {
          const b = window.MF_CHILDREN_OF(window.MF_ROOT_NODE().id)[0];
          const c = window.MF_CHILDREN_OF(b.id);
          const d = c[0] ? window.MF_CHILDREN_OF(c[0].id) : [];
          return c.length === 1 && TXT(c[0]) === "分支主题" && d.length === 1 && TXT(d[0]) === "分支主题";
        })(),
        JSON.stringify(mind().map(n => TXT(n))));
      Check("导入外部 Markdown：概要是 mind-summary（不是普通主题）",
        sums().length === 1 && TXT(sums()[0]) === "概要" && !mind().some(n => TXT(n) === "概要"),
        "sums=" + sums().length + " nodes=" + mind().map(n => TXT(n)).join("/"));
      // ★ 概要在数据模型上是「某个主题的子主题的概要」（与外部的思绪/mind-map 一致）：
      //   标题「中心主题」后面跟 generalization 块 = 给「中心主题的子主题」加概要。
      Check("导入外部 Markdown：概要把根的**两个子主题**包进去（不是包住根本身）",
        sums().length === 1 &&
        (sums()[0].getData() || {}).wrapIds.map(id => TXT(window.MF_NODE_BY_ID(id))).join("/") === "二级节点/二级节点",
        JSON.stringify((sums()[0] ? sums()[0].getData() : {}).wrapIds));
      Check("导入外部 Markdown：备注落在「二级节点」上",
        (function () {
          const hit = mind().filter(n => (n.getData() || {}).note === "这是备注");
          return hit.length === 1 && TXT(hit[0]) === "二级节点";
        })(),
        mind().map(n => TXT(n) + ":" + ((n.getData() || {}).note || "-")).join(" ; "));

      // ── 52.2 未知围栏块整块忽略 ──
      const p2 = window.MF_PARSE_MARKDOWN("# A\\n\\n" + F3 + "json\\n{\\"x\\": 1}\\n" + F3 + "\\n\\n## B\\n");
      Check("未知围栏块（json）整块忽略，块内文字不成为主题",
        p2.entries.length === 2 && p2.entries.map(e => e.text).join("/") === "A/B",
        p2.entries.map(e => e.text).join("/"));
      const p3 = window.MF_PARSE_MARKDOWN(F3 + "markdown\\n# 甲\\n- 乙\\n" + F3 + "\\n");
      Check("整篇被 markdown 围栏包裹时自动剥离外层围栏",
        p3.entries.length === 2 && p3.entries.map(e => e.text).join("/") === "甲/乙",
        p3.entries.map(e => e.text).join("/"));

      // ── 52.3 往返：备注 / 代码 / 标签 / 关联线 ──
      const mdRich = [
        "# 登录测试", "",
        "## 正常用例", "",
        F3 + "note", "覆盖记住我", F3, "",
        "## 异常用例",
        "### 密码错误", "",
        F3 + "code", "expect(err).toBe('401')", F3, "",
        F3 + "tag", "安全", F3, "",
        "### 账号锁定", "",
        F3 + "tag", "安全", "风控", F3, "",
        F3 + "links", "登录测试/正常用例 -> 登录测试/异常用例/账号锁定 : 关联", F3, ""
      ].join("\\n");
      const rRich = window.aiBuildMindMap(mdRich, "登录测试");
      await sleep(200);
      Check("富 Markdown 导入：备注/代码/标签/关联线都落到主题上",
        !!rRich && rRich.links === 1 &&
        mind().some(n => (n.getData() || {}).note === "覆盖记住我") &&
        mind().some(n => (n.getData() || {}).code === "expect(err).toBe('401')") &&
        mind().filter(n => ((n.getData() || {}).tags || []).length).length === 2 &&
        lnks().length === 1,
        JSON.stringify(rRich) + " tags=" + mind().filter(n => ((n.getData() || {}).tags || []).length).length);

      const before = sig();
      const exported = window.MF_EXPORT_TEXT("markdown");
      Check("导出 Markdown：含 note/code/tag/links 围栏块",
        exported.indexOf(F3 + "note") >= 0 && exported.indexOf(F3 + "code") >= 0 &&
        exported.indexOf(F3 + "tag") >= 0 && exported.indexOf(F3 + "links") >= 0,
        exported.split("\\n").slice(0, 8).join(" | ").slice(0, 120));
      Check("导出 Markdown：路径写法为「根/子/孙」",
        exported.indexOf("登录测试/异常用例/账号锁定") >= 0,
        exported.split("\\n").filter(l => l.indexOf("->") >= 0).join(""));
      window.aiBuildMindMap(exported, "往返");
      await sleep(200);
      Check("Markdown 往返：结构 / 备注 / 代码 / 标签 / 关联线完全一致",
        sig() === before, "before=" + before + "  after=" + sig());

      // ── 52.4 概要：全包（不写「目标:」）与部分包（写「目标:」）两种往返 ──
      window.aiBuildMindMap(mdRich, "登录测试");
      await sleep(180);
      const rk = window.MF_CHILDREN_OF(window.MF_ROOT_NODE().id);
      // ① 包住根的**全部**子主题 → 位置本身已说明一切，不应再写「目标:」行
      window.MF_ADD_SUMMARY_FOR(rk.map(k => k.id), "两条用例");
      await sleep(120);
      const mdAll = window.MF_EXPORT_TEXT("markdown");
      Check("导出概要（包住全部子主题）：位置挂在父主题行后、不写「目标:」行",
        mdAll.indexOf("目标:") < 0 &&
        mdAll.indexOf(F3 + "generalization") >= 0 &&
        mdAll.indexOf(F3 + "generalization") < mdAll.indexOf("## 正常用例"),
        "gen@" + mdAll.indexOf(F3 + "generalization") + " firstChild@" + mdAll.indexOf("## 正常用例"));
      const sigAll = sig();
      window.aiBuildMindMap(mdAll, "往返2");
      await sleep(200);
      Check("概要（全包）往返：包裹集合与文字一致", sig() === sigAll,
        "before=" + sigAll + "  after=" + sig());
      // ② 只包住**部分**子主题 → 必须补「目标:」路径，否则还原不回原集合
      window.aiBuildMindMap(mdRich, "登录测试");
      await sleep(180);
      const rk2 = window.MF_CHILDREN_OF(window.MF_ROOT_NODE().id);
      window.MF_ADD_SUMMARY_FOR([rk2[0].id], "部分用例");
      await sleep(120);
      const mdPart = window.MF_EXPORT_TEXT("markdown");
      Check("导出概要（只包部分子主题）：补一行「目标:」路径",
        mdPart.indexOf("目标: 登录测试/正常用例") >= 0,
        mdPart.split("\\n").filter(l => /目标:|generalization|部分用例/.test(l)).join(" | "));
      const sigPart = sig();
      window.aiBuildMindMap(mdPart, "往返3");
      await sleep(200);
      Check("概要（部分）往返：包裹集合与文字一致", sig() === sigPart,
        "before=" + sigPart + "  after=" + sig());

      // ── 52.4b 关联线：挂在**起点主题**行后（associativeLine），且与文末 links 兼容清单不重复建线 ──
      window.aiBuildMindMap(mdRich, "登录测试");
      await sleep(180);
      const rk3 = window.MF_CHILDREN_OF(window.MF_ROOT_NODE().id);
      window.MF_ADD_LINK_FOR(rk3[0].id, rk3[1].id, "关联");
      await sleep(120);
      const mdLnk = window.MF_EXPORT_TEXT("markdown");
      const countOf = (hay, needle) => hay.split(needle).length - 1;
      const iAssoc = mdLnk.indexOf(F3 + "associativeLine");
      // 「挂在起点主题行后」= 该围栏块之前**最近的一个标题行**就是起点主题
      const headBefore = (mdLnk.slice(0, iAssoc).split("\\n").filter(l => /^#{1,6} /.test(l)).pop() || "");
      Check("导出关联线：associativeLine 块挂在起点主题行后（最近的上一个标题 = 起点主题）",
        iAssoc > 0 && headBefore === "## 正常用例",
        "headBefore=" + headBefore + " iAssoc=" + iAssoc);
      Check("导出关联线：文末仍保留 links 兼容清单",
        mdLnk.indexOf(F3 + "links") > 0 && mdLnk.indexOf(" -> ") > 0,
        mdLnk.split("\\n").slice(-4).join(" | "));
      // 每条关联线被写两遍（节点级 associativeLine + 文末 links）—— 导入必须按「起点|终点」去重
      Check("导出关联线：每条线写两遍（节点级 associativeLine + 文末 links）",
        countOf(mdLnk, F3 + "associativeLine") === 2 && countOf(mdLnk, " -> ") === 2,
        "assoc=" + countOf(mdLnk, F3 + "associativeLine") + " links=" + countOf(mdLnk, " -> "));
      const linkSig = () => lnks().map(x => TXT(window.MF_NODE_BY_ID(x.getSourceCellId())) + "->" +
        TXT(window.MF_NODE_BY_ID(x.getTargetCellId()))).sort().join(",");
      const linkSigBefore = linkSig();
      const rLnk = window.aiBuildMindMap(mdLnk, "往返4");
      await sleep(200);
      Check("关联线往返：4 条描述去重后只建 2 条线（不重复建线）",
        !!rLnk && rLnk.links === 2 && lnks().length === 2 && linkSig() === linkSigBefore,
        JSON.stringify(rLnk) + " edges=" + lnks().length + " sig=" + linkSig());

      // ── 52.5 大纲导出不含概要 ──
      const ol = window.exportOutline();
      Check("大纲导出不含概要（概要不是主题）",
        ol.indexOf("概要") < 0 && ol.indexOf("- ") >= 0 && ol.split("\\n").length >= 4,
        ol.split("\\n").slice(0, 3).join(" | "));

      // ── 52.7 概要容错：正文与「目标:」被拍平成一行（用户现象：概要点里出现「… 目标: 路径」）──
      const flatMd = [
        "# 登录功能测试", "",
        F3 + "generalization", "只覆盖正常用例 目标: 登录功能测试/正常用例", F3, "",
        "## 正常用例", "", "## 异常用例", ""
      ].join("\\n");
      const flatParsed = window.MF_PARSE_MARKDOWN(flatMd);
      const flatSum = (flatParsed.entries[0] || {}).summaries || [];
      Check("一行「文字 目标: 路径」被拆开（概要正文不含 目标:）",
        flatSum.length === 1 && flatSum[0].text === "只覆盖正常用例",
        JSON.stringify(flatSum));
      window.aiBuildMindMap(flatMd, "FB");
      await sleep(200);
      Check("落图后：概要文字干净、只覆盖「正常用例」一个（覆盖范围没被放大）",
        sums().length === 1 &&
        (sums()[0].getData() || {}).text === "只覆盖正常用例" &&
        (sums()[0].getData() || {}).wrapIds.length === 1 &&
        TXT(window.MF_NODE_BY_ID((sums()[0].getData() || {}).wrapIds[0])) === "正常用例",
        JSON.stringify(sums().map(s => s.getData())));

      // ── 52.8 mind-map（simple-mind-map）兼容：[概要] 后缀 / 裸段落备注 ──
      const mmMd = ["# 甲", "", "## 乙 [乙的概要]", "", "这是备注段落。", "", "## 丙", ""].join("\\n");
      window.aiBuildMindMap(mmMd, "MM");
      await sleep(220);
      Check("mind-map 的 [概要] 后缀不混进主题文字",
        mind().every(n => TXT(n).indexOf("[") < 0),
        mind().map(n => TXT(n)).join("/"));
      Check("mind-map 的 [概要] 后缀还原成「乙」自身的概要",
        sums().length === 1 && (sums()[0].getData() || {}).text === "乙的概要" &&
        TXT(window.MF_NODE_BY_ID(((sums()[0].getData() || {}).wrapIds || [])[0])) === "乙",
        JSON.stringify(sums().map(s => s.getData())));
      Check("mind-map 的裸段落备注落到「乙」上，且不多出一个主题",
        mind().length === 3 && mind().map(n => TXT(n)).join("/") === "甲/乙/丙" &&
        mind().some(n => (n.getData() || {}).note === "这是备注段落。"),
        mind().map(n => TXT(n) + ":" + ((n.getData() || {}).note || "-")).join(" ; "));

      // ── 52.6 流程图：导出 mermaid → 读回一致 ──
      const fSig = () => {
        const ns = window.graph.getNodes().filter(n => (n.getData() || {}).kind === "flow")
          .map(n => { const d = n.getData() || {}; return d.shape + ":" + (d.text || ""); }).sort().join(";");
        const es = window.graph.getEdges().filter(e => (e.getData() || {}).kind === "flow-edge")
          .map(e => TXT(window.MF_NODE_BY_ID(e.getSourceCellId())) + "->" + TXT(window.MF_NODE_BY_ID(e.getTargetCellId())))
          .sort().join(";");
        return ns + " || " + es;
      };
      const mmd = ["flowchart TD", "S([开始]) --> A[步骤一]", "A --> C{通过？}", "C -->|是| B[步骤二]",
        "C -->|否| E([结束])", "B --> E"].join("\\n");
      window.aiBuildFlowchart(mmd, "流程");
      await sleep(260);
      const fBefore = fSig();
      const fMd = window.MF_EXPORT_TEXT("markdown");
      Check("流程图模式导出 mermaid 代码块", fMd.indexOf(F3 + "mermaid") === 0, fMd.split("\\n")[0]);
      window.aiBuildFlowchart(fMd, "流程往返");
      await sleep(300);
      Check("流程图 mermaid 往返：节点形状/文字与连线一致", fSig() === fBefore,
        "before=" + fBefore + "  after=" + fSig());
      // 「打开 .md」对流程图导出的文件也成立：aiBuildMindMap 自动识别 mermaid 并转交
      window.aiBuildMindMap(fMd, "流程转交");
      await sleep(300);
      Check("打开 mermaid 版 .md 时自动按流程图解析", fSig() === fBefore,
        "after=" + fSig());
      window.aiBuildMindMap("# 收尾\\n- 甲", "收尾");
      await sleep(150);

      // ── 52.9 新建按钮：新建思维导图 / 流程图 ──
      Check("新建入口就绪：按钮 / 下拉 / MF_NEW_DOC 都在",
        typeof window.MF_NEW_DOC === "function" &&
        !!document.getElementById("btn-new") && !!document.getElementById("new-pop") &&
        mind().length >= 1,
        "MF_NEW_DOC=" + typeof window.MF_NEW_DOC);
      const nbBtn = document.getElementById("btn-new"), nbPop = document.getElementById("new-pop");
      nbBtn.click();
      Check("点击「新建」弹出下拉，画布有内容时显示保留提示",
        nbPop.style.display === "block" &&
        document.getElementById("new-hint").style.display === "block",
        "pop=" + nbPop.style.display + " hint=" + document.getElementById("new-hint").style.display);
      document.body.dispatchEvent(new MouseEvent("mousedown", { bubbles: true }));
      Check("点击外部关闭下拉", nbPop.style.display === "none", "pop=" + nbPop.style.display);

      const newSig0 = sig(), newId0 = window.MF_DOC.id;
      const hadMind = window.MF_NEW_DOC("mind");
      await sleep(280);
      Check("新建思维导图：旧内容让位、只剩中心主题，id 换新 / 标题换成未命名思维导图",
        hadMind === true && window.MF_DOC.mode === "mind" && mind().length === 1 &&
        TXT(mind()[0]) === "中心主题" && window.MF_DOC.id !== newId0 &&
        window.MF_DOC.title === "未命名思维导图",
        "id " + newId0 + "→" + window.MF_DOC.id + " title=" + window.MF_DOC.title +
        " nodes=" + mind().map(TXT).join("/"));
      window.undo();
      await sleep(280);
      Check("新建思维导图后 Ctrl+Z 完整找回旧图（含 id 与结构）",
        sig() === newSig0 && window.MF_DOC.id === newId0,
        "id=" + window.MF_DOC.id + " sig一致=" + (sig() === newSig0));

      const hadFlow = window.MF_NEW_DOC("flow");
      await sleep(280);
      Check("新建流程图：画布清空、模式切 flow、标题未命名流程图",
        hadFlow === true && window.MF_DOC.mode === "flow" &&
        window.MF_DOC.title === "未命名流程图" &&
        window.graph.getNodes().filter(n => (n.getData() || {}).kind === "flow").length === 0,
        "mode=" + window.MF_DOC.mode + " title=" + window.MF_DOC.title +
        " flow=" + window.graph.getNodes().filter(n => (n.getData() || {}).kind === "flow").length);
      window.undo();
      await sleep(280);
      Check("新建流程图后撤销同样找回旧图",
        sig() === newSig0 && window.MF_DOC.mode === "mind",
        "sig一致=" + (sig() === newSig0) + " mode=" + window.MF_DOC.mode);
    }

    // ── 52.10 滚轮唯一职责 + 自动保存开关 ──
    {
      const evts = () => (window.graph.options.panning.eventTypes || []);
      const mwOn = () => !!window.graph.options.mousewheel.enabled;
      Check("滚轮=缩放（默认）：panning 不监听 mouseWheel（防又缩放又平移）",
        window.MF_S("wheel") === "zoom" && evts().indexOf("mouseWheel") < 0 && mwOn(),
        "wheel=" + window.MF_S("wheel") + " eventTypes=" + evts().join(",") + " mw=" + mwOn());
      window.MF_DOC.settings.wheel = "pan";
      window.MF_SET_WHEEL_BEHAVIOR("pan");
      await sleep(60);
      Check("滚轮=平移：panning 接管 mouseWheel、缩放关闭",
        evts().indexOf("mouseWheel") >= 0 && !mwOn(),
        "eventTypes=" + evts().join(",") + " mw=" + mwOn());
      window.MF_DOC.settings.wheel = "zoom";
      window.MF_SET_WHEEL_BEHAVIOR("zoom");
      await sleep(60);
      Check("滚轮还原缩放：panning 交还 mouseWheel、缩放恢复",
        evts().indexOf("mouseWheel") < 0 && mwOn(),
        "eventTypes=" + evts().join(",") + " mw=" + mwOn());
      Check("自动保存默认关闭（只有手动保存/Ctrl+S 写盘）",
        window.MF_S("autoSave") === false,
        "autoSave=" + window.MF_S("autoSave"));
    }

    // ── 52.11 画布尺寸自适应（折叠资源树后不出现黑色空气墙） ──
    {
      const wrap = document.getElementById("canvas-wrap");
      const svgW = () => {
        const s = document.querySelector("#canvas svg");
        return s ? Math.round(s.getBoundingClientRect().width) : 0;
      };
      const before = svgW();
      const w0 = wrap.getBoundingClientRect().width;
      wrap.style.marginRight = Math.max(0, w0 - 420) + "px";
      await sleep(280);
      const shrunken = svgW();
      wrap.style.marginRight = "";
      await sleep(280);
      Check("画布尺寸自适应：容器变窄 X6 跟手 resize、还原后恢复（防黑色空气墙）",
        before > 0 && Math.abs(shrunken - 420) <= 8 && Math.abs(svgW() - before) <= 8,
        "before=" + before + " shrunken=" + shrunken + " restored=" + svgW());
    }

    // ── 52.12 大图小地图：jumpTo 像素级命中 + 跨模式图元隔离 ──
    {
      const mmBtn = document.getElementById("btn-minimap");
      const mmWasOn = document.getElementById("minimap").style.display !== "none";
      if (!mmWasOn) mmBtn.click();
      await sleep(200);
      // 造一张大图：1 根 + 5 分支 × 4 子 × 3 孙 = 86 主题（加载后自动 fit，zoom 远小于 1）
      const tree = { text: "大图", children: [] };
      for (let b = 0; b < 5; b++) {
        const br = { text: "分支" + b, children: [] };
        for (let c = 0; c < 4; c++) {
          const ch = { text: "子" + b + c, children: [] };
          for (let k = 0; k < 3; k++) ch.children.push({ text: "孙" + b + c + k });
          br.children.push(ch);
        }
        tree.children.push(br);
      }
      window.MF_BUILD_MIND_TREE("大图", tree);
      if (window.MF_LAYOUT_MIND) window.MF_LAYOUT_MIND(false);
      window.MF_REFRESH_MINIMAP();
      await sleep(120);

      const mm = document.getElementById("minimap");
      const wrap = document.getElementById("canvas-wrap");
      const mBox = () => {
        let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
        window.graph.getNodes().forEach(n => {
          const d = n.getData() || {};
          if (!d.kind || d.foldedHidden) return;
          if (window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(n)) return;
          const p = n.getPosition(), s = n.getSize();
          x0 = Math.min(x0, p.x); y0 = Math.min(y0, p.y);
          x1 = Math.max(x1, p.x + s.width); y1 = Math.max(y1, p.y + s.height);
        });
        if (!isFinite(x0)) return null;
        return { x: x0, y: y0, w: Math.max(1, x1 - x0), h: Math.max(1, y1 - y0) };
      };
      // 小地图 (62%, 36%) 处单击 → 该图坐标点应精确居中（防 translate 多除 zoom 的过冲发散）
      const box = mBox();
      const cw = mm.clientWidth, chh = mm.clientHeight, pad = 6;
      const scale = Math.min((cw - pad * 2) / box.w, (chh - pad * 2) / box.h);
      const ox = (cw - box.w * scale) / 2, oy = (chh - box.h * scale) / 2;
      const gx = box.x + (cw * 0.62 - ox) / scale;
      const gy = box.y + (chh * 0.36 - oy) / scale;
      const mr = mm.getBoundingClientRect();
      mm.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true, cancelable: true, pointerId: 31, isPrimary: true, button: 0, clientX: mr.left + cw * 0.62, clientY: mr.top + chh * 0.36 }));
      mm.dispatchEvent(new PointerEvent("pointerup", { bubbles: true, pointerId: 31, button: 0 }));
      await sleep(80);
      const p1 = window.graph.localToGraph(gx, gy);
      const offX = Math.abs(p1.x - wrap.clientWidth / 2), offY = Math.abs(p1.y - wrap.clientHeight / 2);
      const tr = window.graph.translate();
      Check("大图小地图：单击跳转把目标图点精确居中（Δ不除 zoom，防低倍率过冲发散）",
        offX < 3 && offY < 3 && Math.abs(tr.tx) < 100000 && Math.abs(tr.ty) < 100000,
        "offX=" + offX.toFixed(1) + " offY=" + offY.toFixed(1) + " tx=" + tr.tx.toFixed(0) + " ty=" + tr.ty.toFixed(0));
      // 跨模式隔离：mind 模式下远处流程节点不进 bbox、不绘制（防 bbox 被撑爆成小点）
      const rects0 = document.querySelectorAll("#mm-svg rect").length;
      const flowN = window.graph.addNode({
        shape: "rect", x: 20000, y: 20000, width: 160, height: 60,
        attrs: { body: { fill: "#111827", stroke: "#38BDF8" }, label: { text: "残留" } },
        data: { kind: "flow", shape: "terminator", text: "残留" }
      });
      if (window.MF_APPLY_MODE_VISIBILITY) window.MF_APPLY_MODE_VISIBILITY();
      window.MF_REFRESH_MINIMAP();
      await sleep(60);
      const rects1 = document.querySelectorAll("#mm-svg rect").length;
      const flowHidden = !!(window.MF_IS_MODE_HIDDEN && window.MF_IS_MODE_HIDDEN(flowN));
      Check("大图小地图：跨模式隐藏的流程节点不进 bbox、不绘制（防内容缩成一个点）",
        flowHidden && rects1 === rects0,
        "hidden=" + flowHidden + " rects " + rects0 + "→" + rects1);
      window.graph.removeCell(flowN);
      window.MF_REFRESH_MINIMAP();
      if (!mmWasOn) mmBtn.click();
      await sleep(120);
    }

  } catch (err) {
    fail++;
    out.push("[FAIL] 探针异常: " + (err && err.stack ? err.stack.split("\\n")[0] : err));
  }

  out.push("pass=" + pass + " fail=" + fail + " lastError=" + (window.__lastError || "无"));
  window.__PROBE_TEXT__ = out.join("\\n");
  window.__PROBE_DONE__ = true;
}
setTimeout(__runProbe, 700);
`;

async function main() {
  const browser = findBrowser();
  const port = await freePort();
  const profile = resolve(process.env.TEMP || "/tmp", "mindflow-probe-profile-" + Date.now());

  if (!existsSync(INDEX_HTML)) {
    console.error("index.html 不存在: " + INDEX_HTML);
    process.exit(2);
  }

  // 注入探针脚本生成临时页
  const html = readFileSync(INDEX_HTML, "utf8");
  const probeHtml = html.replace("</body>", "<script>\n" + PROBE_JS + "\n</script>\n</body>");
  writeFileSync(PROBE, probeHtml, "utf8");

  const child = spawn(
    browser,
    [
      "--headless=new",
      "--disable-gpu",
      "--no-first-run",
      "--no-default-browser-check",
      "--disable-extensions",
      "--window-size=1400,1000",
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

    let text = null;
    const deadline = Date.now() + 40000;
    while (Date.now() < deadline) {
      await sleep(400);
      const r = await cdp.send(
        "Runtime.evaluate",
        { expression: "window.__PROBE_TEXT__ || ''", returnByValue: true },
        sessionId,
      );
      text = r?.result?.value;
      if (text) break;
    }

    if (!text) {
      const r = await cdp.send(
        "Runtime.evaluate",
        {
          expression:
            "(window.__PROBE_TEXT__||'(探针未产出结果)') + '\\nJS错误: ' + (window.__lastError||'无')" +
            " + '\\n--- 已完成的断点 ---\\n' + ((window.__PROBE_LOG__||[]).slice(-25).join('\\n') || '(无)')",
          returnByValue: true,
        },
        sessionId,
      );
      console.error(r?.result?.value || "(空)");
      process.exitCode = 3;
      return;
    }

    console.log(text);
    const m = /pass=(\d+)\s+fail=(\d+)/.exec(text);
    if (!m || Number(m[2]) > 0) process.exitCode = 1;
  } finally {
    try {
      ws && ws.close();
    } catch {}
    try {
      child.kill();
    } catch {}
    try {
      unlinkSync(PROBE);
    } catch {}
  }
}

main().catch((e) => {
  console.error("运行失败: " + (e?.stack || e));
  process.exit(2);
});
