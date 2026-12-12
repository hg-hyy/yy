// ---------------------------------------------------------------------------
// verify-wire-label-highlight.js —— 导线标签选中高亮 + 选区大盒 click-through
//                            + safe router 候选预算/deSpacing 验证
//
//  【背景】用户三项诉求（2026-10-17）：
//   ① 导线标签选中加高亮边框；
//   ② 中断点自动连接处"不是直角"（S 弯）；
//   ③ 导线无法选中、拖动后卡死。
//  ② 的连接器层修复由 verify-safe-connector.js 覆盖（22 场景）；
//  本脚本覆盖 ① 的运行时行为（真实源码抽取 + 桩 edge）、③ 的两个修法
//  （多选选区大盒 click-through / safe router 性能护栏）的静态契约。
// ---------------------------------------------------------------------------
const fs = require("fs");
const path = require("path");

const J = (p) => path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js", p);
const CSS = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/css/canvas.css");
const read = (p) => fs.readFileSync(p, "utf8");

let pass = 0, fail = 0;
function check(name, cond, detail) {
    if (cond) { pass++; console.log("PASS  " + name); }
    else { fail++; console.log("FAIL  " + name + (detail ? "  | " + detail : "")); }
}

// 从 header 起，配平其函数体花括号，返回整段源码
function extractFn(source, header) {
    const i = source.indexOf(header);
    if (i < 0) throw new Error("header not found: " + header);
    let depth = 0, started = false;
    for (let j = i; j < source.length; j++) {
        const ch = source[j];
        if (ch === "{") { depth++; started = true; }
        else if (ch === "}") { depth--; if (started && depth === 0) return source.slice(i, j + 1); }
    }
    throw new Error("unbalanced braces at: " + header);
}
// 从 fromHeader 起，到 fnHeader 函数体结束为止（含中间的其他声明）
function extractThroughFn(source, fromHeader, fnHeader) {
    const i = source.indexOf(fromHeader);
    if (i < 0) throw new Error("header not found: " + fromHeader);
    const slice = source.slice(i);
    const fnStart = slice.indexOf(fnHeader);
    if (fnStart < 0) throw new Error("fn header not found: " + fnHeader);
    const fn = extractFn(slice.slice(fnStart), fnHeader);
    return slice.slice(0, fnStart + fn.length);
}

// ── A 组：applyWireLabelHighlight 运行时（真实源码 + 真实 createWireLabelConfig） ──
console.log("\n=== A 导线标签选中高亮（运行时）===");
{
    const j6 = read(J("6.junctions.js"));
    const cfgSrc = extractFn(j6, "function createWireLabelConfig(");
    const hlSrc = extractThroughFn(j6, "const WIRE_LABEL_HL =", "window.applyWireLabelHighlight = function");

    const win = {};
    const load = new Function("window", cfgSrc + "\n" + hlSrc + "\nreturn { cfg: createWireLabelConfig, apply: window.applyWireLabelHighlight };");
    const mod = load(win);

    function makeEdge(labels, themeSnap) {
        const calls = { setLabels: 0 };
        const edge = {
            id: "e-test",
            _labels: labels,
            isEdge: () => true,
            getLabels() { return this._labels; },
            setLabels(next) { calls.setLabels++; this._labels = JSON.parse(JSON.stringify(next)); return this; },
        };
        if (themeSnap) edge.__themeBaseLabelColors = themeSnap;
        return { edge, calls };
    }

    // 用真实 createWireLabelConfig 造真实标签配置（offset 模式 = 默认 wireLabel）
    const realLabels = mod.cfg("W1", "offset", 0.5, false, null);

    // A1 选中 → 金色描边，position / 文字 / fill 全保留
    {
        const { edge, calls } = makeEdge(realLabels);
        const r = mod.apply(edge, true);
        const lb = edge.getLabels()[0];
        check("A1 选中即加金色高亮描边",
            r === true && lb.attrs.body.stroke === "#FACC15" && lb.attrs.body.strokeWidth === 0.6,
            JSON.stringify(lb.attrs.body));
        check("A2 高亮不动 position / 文字 / 底色",
            lb.position && lb.position.distance === 0.5 &&
            lb.attrs.label.text === "W1" && lb.attrs.body.fill === "transparent",
            JSON.stringify(lb));
        check("A3 高亮只写一次（setLabels 1 次）", calls.setLabels === 1, "calls=" + calls.setLabels);
    }

    // A4 幂等：重复选中不再写模型（防 edge:change:labels 递归）
    {
        const { edge, calls } = makeEdge(realLabels);
        mod.apply(edge, true);
        mod.apply(edge, true);
        mod.apply(edge, true);
        check("A4 重复选中幂等（setLabels 仍 1 次）", calls.setLabels === 1, "calls=" + calls.setLabels);
    }

    // A5 取消选中 → 恢复 none/0
    {
        const { edge, calls } = makeEdge(realLabels);
        mod.apply(edge, true);
        mod.apply(edge, false);
        const lb = edge.getLabels()[0];
        check("A5 取消选中恢复无描边",
            lb.attrs.body.stroke === "none" && lb.attrs.body.strokeWidth === 0,
            JSON.stringify(lb.attrs.body));
        check("A6 取消选中也是幂等", (mod.apply(edge, false), calls.setLabels === 2), "calls=" + calls.setLabels);
    }

    // A7 用户手动拖动过的 position（customPos）不被高亮抹掉
    {
        const custom = { distance: 0.8, offset: { x: 16, y: 0 } };
        const labels = mod.cfg("W2", "offset", 0.5, false, custom);
        const { edge } = makeEdge(labels);
        mod.apply(edge, true);
        mod.apply(edge, false);
        const lb = edge.getLabels()[0];
        check("A7 高亮切换保留用户拖动过的 position",
            lb.position.distance === 0.8 && lb.position.offset.x === 16, JSON.stringify(lb.position));
    }

    // A8 主题基准快照防污染：高亮应用时把 body/stroke 基准钉回 "none"
    {
        const snap = [{ "body/fill": "transparent", "body/stroke": "#FACC15" }];   // 模拟被高亮污染过的快照
        const { edge } = makeEdge(realLabels, snap);
        mod.apply(edge, true);
        check("A8 高亮同步修正主题快照的 body/stroke 基准",
            edge.__themeBaseLabelColors[0]["body/stroke"] === "none",
            JSON.stringify(edge.__themeBaseLabelColors));
    }

    // A9 空标签 / 非边 → 安全返回
    {
        const { edge, calls } = makeEdge([]);
        check("A9a 空标签返回 false 且不写模型",
            mod.apply(edge, true) === false && calls.setLabels === 0);
        const notEdge = { isEdge: () => false, getLabels: () => realLabels, setLabels() { throw new Error("should not be called"); } };
        check("A9b 非 edge 安全返回", mod.apply(notEdge, true) === false);
    }

    // A10 center 压线模式的标签同样能高亮（fill 保持 #0A0E1A 深底）
    {
        const labels = mod.cfg("W3", "center", 0.5, false, null);
        const { edge } = makeEdge(labels);
        mod.apply(edge, true);
        const lb = edge.getLabels()[0];
        check("A10 压线模式标签可高亮且底色保留",
            lb.attrs.body.stroke === "#FACC15" && lb.attrs.body.fill === "#0A0E1A",
            JSON.stringify(lb.attrs.body));
    }
}

// ── B 组：标签高亮的接线契约（静态） ──
console.log("\n=== B 标签高亮接线契约（静态）===");
{
    const j6 = read(J("6.junctions.js"));
    const j5 = read(J("5.interactions.js"));

    check("B1 6.junctions.js 定义 applyWireLabelHighlight（window 挂载）",
        /window\.applyWireLabelHighlight = function/.test(j6));
    check("B2 6.junctions.js 登记表 + edge:change:labels 兜底重放",
        /const wireLabelHighlighted = new Set\(\);/.test(j6) &&
        /graph\.on\("edge:change:labels"[\s\S]{0,220}applyWireLabelHighlight\(edge, wireLabelHighlighted\.has\(edge\)\)/.test(j6));
    check("B3 6.junctions.js 提供 sweepWireLabelHighlight 兜底清扫",
        /window\.sweepWireLabelHighlight = function/.test(j6));
    check("B4 5.interactions.js edge:selected/unselected 挂高亮",
        /onSelectionEvent\("edge:selected", \(\{ edge \}\) => \{[\s\S]{0,200}applyWireLabelHighlight\(edge, true\)/.test(j5) &&
        /onSelectionEvent\("edge:unselected", \(\{ edge \}\) => \{[\s\S]{0,200}applyWireLabelHighlight\(edge, false\)/.test(j5));
    check("B5 blank:click / blank:mousedown / graph:clear 三处兜底清扫",
        (j5.match(/sweepWireLabelHighlight\(\)/g) || []).length >= 3);
    check("B6 高亮色与线号文字同色系（#FACC15）",
        /WIRE_LABEL_HL = \{ stroke: "#FACC15", strokeWidth: 0\.6 \}/.test(j6));
}

// ── C 组：多选选区大盒 click-through（静态契约） ──
console.log("\n=== C 选区大盒 click-through（静态）===");
{
    const css = read(CSS);
    check("C1 .x6-widget-selection-inner 设为 pointer-events:none（!important 压内联 auto）",
        /\.x6-widget-selection-inner \{\s*pointer-events: none !important;\s*\}/.test(css));
    const boxDisabled = /\.x6-widget-selection-box \{\s*pointer-events: none/.test(css);
    check("C2 单图元选区盒保持可交互（整组拖动靠它，不能一起关）", !boxDisabled);
    check("C3 注释记录根因（多选 inner 拦截导线点击）",
        /选区大盒/.test(css) && /pointer-events:auto/.test(css));
}

// ── D 组：safe router 性能护栏（deSpacing + 候选预算，静态契约） ──
//   注：2026-10-17 逐段化重构后，候选预算从"全程 2+障碍×2 轴（>40 障碍时
//   nearBy 截 16 条）"改为"每段恒定 L×2 + ≤SEG_AXIS_CANDS 切轴"——
//   复杂度不再随障碍数增长，nearBy/OBS_BUDGET 机制随之退役；obs 仍全量
//   参与碰撞（xs/ys 全集构建保留，段内只按通道近邻选取子集）。
console.log("\n=== D safe router 性能护栏（静态）===");
{
    const j1 = read(J("1.graph.js"));
    check("D1 deSpacing 密点合并在位（MIN_SEG=8=2×radius）",
        /const MIN_SEG = 8;/.test(j1) && /const deSpacing = function/.test(j1));
    check("D2 逐段候选预算在位（SEG_AXIS_CANDS + segAxes 近邻采样）",
        /const SEG_AXIS_CANDS = \d+;/.test(j1) && /const segAxes = function/.test(j1) &&
        /\.slice\(0, SEG_AXIS_CANDS\)/.test(j1) && /const segRoute = function/.test(j1));
    check("D3 障碍全量保留（xs/ys 全集构建，segRoute 只取子集不清 obs）",
        /const xs = uniq\(/.test(j1) && /const ys = uniq\(/.test(j1) &&
        /obs\.forEach/.test(j1) === false && /obs\.push/.test(j1));
    check("D4 显式顶点是必经航点（verts 过滤 src/tgt 重合点后进 chain，逐段穿过）",
        /const verts = \(points \|\| \[\]\)\.filter/.test(j1) &&
        /!samePt\(p, src\) && !samePt\(p, tgt\)/.test(j1) &&
        /const chain = \[A\]/.test(j1) && /(verts|vertList)\.forEach/.test(j1) &&
        /pushU\(wps\[i \+ 1\]\)/.test(j1));
    check("D5 目标侧拐点沿接近主轴入体（横向来线 B={tgt.x,prevPt.y} / 纵向 B={prevPt.x,tgt.y}，零回勾）",
        /B = \{ x: tgt\.x, y: prevPt\.y \}/.test(j1) &&
        /B = \{ x: prevPt\.x, y: tgt\.y \}/.test(j1) &&
        /samePt = function/.test(j1));
}

console.log("\n════════════════════════════════════");
console.log("结果: " + pass + " PASS / " + fail + " FAIL");
process.exit(fail ? 1 : 0);
