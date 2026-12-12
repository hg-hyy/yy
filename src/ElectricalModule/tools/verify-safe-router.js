// ---------------------------------------------------------------------------
// verify-safe-router.js —— `__eplanSafeRouter` 运行时桥接验证（真实 x6 bundle）
//
//  【背景】用户实锤：`1.graph.js:266 Uncaught TypeError: node.getPosition is not a function`
//    · 根因：x6 的 Cell 基类**没有** getPosition/getSize（几何方法只在 Node 上，
//      实测 bundle：`Cell.prototype.getPosition === undefined`，Edge 同样没有）。
//    · 触发链：某条边的 source/target 指向**另一条 Edge**（导线连导线，画布上完全合法，
//      Graph 配置里就开着 magnetAvailable 高亮）→ `getSourceCellId()` 返回该 Edge 的 id →
//      `__eplanNodeById` 返回 Edge 实例（truthy，过 `!node` 检查）→ `node.getPosition()` 炸。
//
//  【方法】不 mock 任何业务逻辑：
//    · require 真实 `wwwroot/Electrical/x6.min.js`，用真实 Model/Node/Edge 构图；
//    · 从 `1.graph.js` **抽取真实源码**的 `__eplanSafeRouter` / `__eplanNodeById` /
//      `__isRoutingTransparentNode` 三段 eval 到桩 window 上跑端到端。
// ---------------------------------------------------------------------------
const fs = require("fs");
const path = require("path");

const GRAPH_JS = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js/1.graph.js");
const X6_BUNDLE = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/x6.min.js");

const src = fs.readFileSync(GRAPH_JS, "utf8");
const X6 = require(X6_BUNDLE);

// ── 从 1.graph.js 抽取真实函数源码（括号配平，含末尾分号） ──
function extractAssignment(source, header) {
    const i = source.indexOf(header);
    if (i < 0) throw new Error("header not found: " + header);
    let depth = 0, started = false;
    let j = i;
    for (; j < source.length; j++) {
        const ch = source[j];
        if (ch === "{") { depth++; started = true; }
        else if (ch === "}") { depth--; if (started && depth === 0) { j++; break; } }
    }
    if (depth !== 0) throw new Error("unbalanced braces at: " + header);
    let end = j;
    while (end < source.length && /\s/.test(source[end])) end++;
    if (source[end] === ";") end++;
    return source.slice(i, end);
}

const ROUTER_SRC = extractAssignment(src, "window.__eplanSafeRouter = function");
const BYID_SRC = extractAssignment(src, "window.__eplanNodeById = function");
const TRANSPARENT_SRC = extractAssignment(src, "window.__isRoutingTransparentNode = function");

// 桩 window：只挂被测函数 + router 内部 fallback 用的 graph
const win = {};
const load = new Function("window", "X6",
    ROUTER_SRC + "\n" + BYID_SRC + "\n" + TRANSPARENT_SRC + "\n" +
    "return { router: window.__eplanSafeRouter, byId: window.__eplanNodeById, transparent: window.__isRoutingTransparentNode };");
const { router, byId, transparent } = load(win, X6);

// ── 构图辅助：真实 x6 Model ──
function newGraphStub(model) {
    return {
        model,
        getCellById: (id) => model.getCell(id),
        getNodes: () => model.getNodes(),
    };
}

function orthOK(pts) {
    for (let i = 0; i + 1 < pts.length; i++) {
        const a = pts[i], b = pts[i + 1];
        if (a.x !== b.x && a.y !== b.y) return false;
    }
    return true;
}

// 与 1.graph.js segHits 同口径的碰撞判定（仅测试断言用）
function segHits(x1, y1, x2, y2, r) {
    if (y1 === y2) {
        if (y1 <= r.y1 || y1 >= r.y2) return false;
        return Math.max(x1, x2) > r.x1 && Math.min(x1, x2) < r.x2;
    }
    if (x1 === x2) {
        if (x1 <= r.x1 || x1 >= r.x2) return false;
        return Math.max(y1, y2) > r.y1 && Math.min(y1, y2) < r.y2;
    }
    return false;
}
function routeHitsRect(pts, r) {
    for (let i = 0; i + 1 < pts.length; i++) {
        if (segHits(pts[i].x, pts[i].y, pts[i + 1].x, pts[i + 1].y, r)) return true;
    }
    return false;
}

// ── 场景 ──
const results = [];
function check(name, fn) {
    try {
        const msg = fn();
        results.push({ name, ok: true, msg: msg || "" });
        console.log("PASS  " + name + (msg ? "  — " + msg : ""));
    } catch (e) {
        results.push({ name, ok: false, msg: e.message });
        console.log("FAIL  " + name + "  — " + e.message);
    }
}
function assert(cond, msg) { if (!cond) throw new Error(msg); }

// S1：source 指向另一条 Edge（导线连导线）—— 用户报障的原场景
check("S1 source=Edge：不抛 TypeError，返回首=src/尾=tgt 的正交折线", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 100, y: 100, width: 100, height: 50, shape: "rect", ports: [{ id: "p1", group: "top" }] });
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect", ports: [{ id: "p2", group: "top" }] });
    model.addEdge({ id: "e1", source: { cell: "n1", port: "p1" }, target: { cell: "n2", port: "p2" } });
    model.addEdge({ id: "e2", source: { cell: "e1" }, target: { cell: "n2", port: "p2" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e2 = model.getCell("e2");
    const out = router([{ x: 0, y: 0 }, { x: 1, y: 1 }], {}, { cell: e2, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    const s = e2.getSourcePoint(), t = e2.getTargetPoint();
    assert(out[0].x === s.x && out[0].y === s.y, "首点不是 source 点");
    assert(out[out.length - 1].x === t.x && out[out.length - 1].y === t.y, "尾点不是 target 点");
    assert(orthOK(out), "折线非正交");
    return "折线 " + out.length + " 点";
});

// S2：target 指向另一条 Edge
check("S2 target=Edge：不抛 TypeError，折线合法", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 100, y: 100, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" } });
    model.addEdge({ id: "e3", source: { cell: "n1" }, target: { cell: "e1" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e3 = model.getCell("e3");
    const out = router([{ x: 0, y: 0 }, { x: 1, y: 1 }], {}, { cell: e3, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    assert(orthOK(out), "折线非正交");
    return "折线 " + out.length + " 点";
});

// S3：两端都是 Edge
check("S3 两端=Edge：不抛 TypeError，折线合法", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 100, y: 100, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" } });
    model.addEdge({ id: "e4", source: { cell: "n1" }, target: { cell: "n2" } });
    model.addEdge({ id: "e5", source: { cell: "e1" }, target: { cell: "e4" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e5 = model.getCell("e5");
    const out = router([{ x: 0, y: 0 }, { x: 1, y: 1 }], {}, { cell: e5, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    assert(orthOK(out), "折线非正交");
    return "折线 " + out.length + " 点";
});

// S4：回归 —— 正常 node→node，避障仍工作（0 碰撞 + 正交 + 端点是端口出体点）
check("S4 回归：node→node 避障折线 0 碰撞且正交", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 0, y: 0, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "obs", x: 150, y: 120, width: 100, height: 50, shape: "rect" });   // 障碍在中间
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    const out = router([{ x: 0, y: 0 }, { x: 1, y: 1 }], {}, { cell: e1, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    assert(orthOK(out), "折线非正交");
    const s = e1.getSourcePoint(), t = e1.getTargetPoint();
    assert(out[0].x === s.x && out[0].y === s.y, "首点不是 source 点");
    assert(out[out.length - 1].x === t.x && out[out.length - 1].y === t.y, "尾点不是 target 点");
    // 障碍外扩 CLR=6：(144,114)-(256,176)
    assert(!routeHitsRect(out, { x1: 144, y1: 114, x2: 256, y2: 176 }), "折线穿过了障碍元件");
    return "折线 " + out.length + " 点，0 碰撞";
});

// S5：source 指向已不存在的 cell id（ghost）—— 既有 null 兜底不崩
check("S5 ghost cell：null 兜底不崩，折线合法", () => {
    const model = new X6.Model();
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e9", source: { cell: "ghost" }, target: { cell: "n2" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e9 = model.getCell("e9");
    assert(byId(g, "ghost") === null, "__eplanNodeById 对不存在 id 应返回 null");
    const out = router([{ x: 3, y: 4 }, { x: 5, y: 6 }], {}, { cell: e9, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    assert(orthOK(out), "折线非正交");
    return "ghost 走 null 兜底";
});

// S6：绝对坐标 source（无 source cell）—— getSourceCellId() 为 undefined
check("S6 绝对坐标 source：不崩，首点即该坐标", () => {
    const model = new X6.Model();
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e5", source: { x: 10, y: 10 }, target: { cell: "n2" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e5 = model.getCell("e5");
    assert(e5.getSourceCellId() === undefined, "绝对坐标 source 的 cellId 应为 undefined");
    const out = router([{ x: 0, y: 0 }, { x: 1, y: 1 }], {}, { cell: e5, graph: g });
    assert(out[0].x === 10 && out[0].y === 10, "首点应是绝对坐标 (10,10)");
    assert(orthOK(out), "折线非正交");
    return "无 source cell 走 undefined 兜底";
});

// S7：getSourcePoint 抛错 —— 既有 try/catch 兜底原样返回
check("S7 getSourcePoint 抛错：原样返回 points", () => {
    const model = new X6.Model();
    const g = newGraphStub(model);
    win.graph = g;
    const stubEdge = {
        getSourcePoint() { throw new Error("boom"); },
        getTargetPoint() { return { x: 5, y: 6 }; },
        getSourceCellId() { return "whatever"; },
        getTargetCellId() { return "n2"; },
    };
    const pts = [{ x: 1, y: 2 }, { x: 3, y: 4 }];
    const out = router(pts, {}, { cell: stubEdge, graph: g });
    assert(out === pts, "抛错时应原样返回入参 points");
    return "try/catch 兜底生效";
});

// S8：路由透明节点 —— 不当障碍，直线候选保持可用
//     （junction-dot 的 shape 分支需 bundle 内 registerNode，桩环境不可用；
//      这里用 isFrame 数据标记分支覆盖同一"路由透明"语义，判定路径同为 __isRoutingTransparentNode。
//       场景用两端绝对坐标，避开"端口在元件中心 → 出体点必穿本体"的固有绕行）
check("S8 路由透明节点(isFrame)：折线可直接穿过（不绕行）", () => {
    const model = new X6.Model();
    model.addNode({ id: "frame", shape: "rect", x: 200, y: 56, width: 8, height: 8, data: { isFrame: true } });
    model.addEdge({ id: "e1", source: { x: 50, y: 60 }, target: { x: 450, y: 60 } });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    assert(transparent(model.getCell("frame")) === true, "isFrame 节点应判定为路由透明");
    // 空顶点数组（无边声明拐点时的真实签名）—— 链路即 A→B 单段
    const out = router([], {}, { cell: e1, graph: g });
    // 两端绝对坐标 → A/B 即端口点；直线候选 simplify 后应为 2 点。
    // 若 frame 被当障碍（外扩后 (194,50)-(214,70) 正压 y=60 直线）→ 必然绕行成 >2 点。
    assert(out.length === 2, "透明节点被当成障碍物了（绕行），折线 " + out.length + " 点");
    assert(out[0].x === 50 && out[0].y === 60 && out[1].x === 450 && out[1].y === 60, "折线应是 (50,60)-(450,60) 直线");
    return "2 点直线穿过透明节点";
});

// ---------------------------------------------------------------------------
// T 组：显式顶点（edge.getVertices()）必须出现在渲染折线上
//   用户报障三连：拖导线本体不动 / 拖动点手柄漂在导线外 / 拖元件导线扭曲
//   —— 根因统一为 fallback 路由器忽略 points（顶点）。本组锁死修复。
// ---------------------------------------------------------------------------
// T1：单顶点 —— 折线必须经过该点
check("T1 单顶点：折线经过顶点", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 0, y: 0, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 500, y: 400, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" }, vertices: [{ x: 300, y: 100 }] });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    const out = router([{ x: 300, y: 100 }], {}, { cell: e1, graph: g });
    assert(orthOK(out), "折线非正交");
    const hit = out.some(p => p.x === 300 && p.y === 100);
    assert(hit, "折线未经过顶点 (300,100)：" + JSON.stringify(out));
    return "折线 " + out.length + " 点，经过顶点";
});

// T2：两顶点 —— 按序经过
check("T2 两顶点：折线按序经过 V1→V2", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 0, y: 0, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 600, y: 400, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" }, vertices: [{ x: 200, y: 80 }, { x: 400, y: 320 }] });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    const out = router([{ x: 200, y: 80 }, { x: 400, y: 320 }], {}, { cell: e1, graph: g });
    assert(orthOK(out), "折线非正交");
    const i1 = out.findIndex(p => p.x === 200 && p.y === 80);
    const i2 = out.findIndex(p => p.x === 400 && p.y === 320);
    assert(i1 >= 0 && i2 >= 0 && i1 < i2, "折线未按序经过两顶点：" + JSON.stringify(out));
    return "折线 " + out.length + " 点，V1@" + i1 + " V2@" + i2;
});

// T3：顶点与端点/出体点重合 —— 去重不炸
check("T3 顶点与端点重合：去重后仍是合法折线", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 0, y: 0, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 500, y: 400, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" }, vertices: [{ x: 0, y: 0 }, { x: 500, y: 400 }] });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    const out = router([{ x: 0, y: 0 }, { x: 500, y: 400 }], {}, { cell: e1, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    assert(orthOK(out), "折线非正交");
    return "折线 " + out.length + " 点";
});

// T4：顶点落在障碍里 —— 段内退化 L，顶点仍必须在路径上（顶点优先级最高）
check("T4 顶点在障碍内：顶点仍在路径上（宁可贴障不丢拐点）", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 0, y: 0, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 600, y: 400, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "obs", x: 280, y: 180, width: 60, height: 60, shape: "rect" });   // 顶点 (300,200) 埋进障碍
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" }, vertices: [{ x: 300, y: 200 }] });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    const out = router([{ x: 300, y: 200 }], {}, { cell: e1, graph: g });
    assert(orthOK(out), "折线非正交");
    const hit = out.some(p => p.x === 300 && p.y === 200);
    assert(hit, "顶点落在障碍内时被丢弃：" + JSON.stringify(out));
    return "折线 " + out.length + " 点，顶点保留";
});

// T5：无顶点（空数组）—— 与旧版"忽略 points"行为一致（端点直连/避障）
check("T5 空顶点：端点直连行为不变", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 0, y: 0, width: 100, height: 50, shape: "rect" });
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect" });
    model.addEdge({ id: "e1", source: { cell: "n1" }, target: { cell: "n2" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e1 = model.getCell("e1");
    const out = router([], {}, { cell: e1, graph: g });
    assert(Array.isArray(out) && out.length >= 2, "返回的不是有效折线");
    assert(orthOK(out), "折线非正交");
    return "折线 " + out.length + " 点";
});

// S9：Edge 端出体点 = 端口点本身（无本体几何可让）
check("S9 Edge 端 A 点即 source 端口点（不出体）", () => {
    const model = new X6.Model();
    model.addNode({ id: "n1", x: 100, y: 100, width: 100, height: 50, shape: "rect", ports: [{ id: "p1", group: "top" }] });
    model.addNode({ id: "n2", x: 400, y: 300, width: 100, height: 50, shape: "rect", ports: [{ id: "p2", group: "top" }] });
    model.addEdge({ id: "e1", source: { cell: "n1", port: "p1" }, target: { cell: "n2", port: "p2" } });
    model.addEdge({ id: "e2", source: { cell: "e1" }, target: { cell: "n2", port: "p2" } });
    const g = newGraphStub(model);
    win.graph = g;
    const e2 = model.getCell("e2");
    const s = e2.getSourcePoint();
    const out = router([{ x: 0, y: 0 }, { x: 1, y: 1 }], {}, { cell: e2, graph: g });
    assert(out[0].x === s.x && out[0].y === s.y, "首点应仍是 source 点");
    assert(!(out.length >= 2 && out[1].x === s.x && out[1].y === s.y), "第二点不应重复 source 点（A 未出体）");
    return "src=(" + s.x + "," + s.y + ") 直接作为折线起点";
});

// ── 汇总 ──
const pass = results.filter((r) => r.ok).length;
const fail = results.length - pass;
console.log("\npass=" + pass + " fail=" + fail + " (共 " + results.length + " 项)");
if (fail > 0) {
    console.log("FAILED: " + results.filter((r) => !r.ok).map((r) => r.name).join(" | "));
    process.exitCode = 1;
}
