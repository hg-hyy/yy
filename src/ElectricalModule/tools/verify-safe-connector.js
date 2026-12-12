// ---------------------------------------------------------------------------
// verify-safe-connector.js —— `installSafeRoundedConnector` 运行时验证（真实 bundle）
//
//  【背景】用户报障：中断点自动连到 PLC 输入模块，导线接入处"不是直角，是个 S 弯"。
//    · 根因（bundle 源码实证）：x6 rounded 对相邻 <2×radius(8px) 的两拐点，
//      出/入切点在共享段上相互越过 → 两段圆弧切线连续拼成一条平滑 S 曲线。
//    · 修法：连接器层防融合守卫（切距和 ≥ 段长 → 两拐点都改直角）。
//
//  【方法】require 真实 x6.min.js；从 1.graph.js 抽取真实
//    `__eplanInstallSafeRoundedConnector` 源码，装进真实注册表，
//    与装之前的原版 rounded 逐场景对比。
// ---------------------------------------------------------------------------
const fs = require("fs");
const path = require("path");

const GRAPH_JS = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js/1.graph.js");
const X6_BUNDLE = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/x6.min.js");

const src = fs.readFileSync(GRAPH_JS, "utf8");
const X6 = require(X6_BUNDLE);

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

const INSTALL_SRC = extractAssignment(src, "window.__eplanInstallSafeRoundedConnector = function");

// 保存原版 rounded（装之前）
const BASE = X6.connectorRegistry.get("rounded");
if (typeof BASE !== "function") { console.error("FAIL: bundle 里找不到 rounded"); process.exit(1); }

// 安装工程版（真实源码，真实注册表）
const win = {};
const load = new Function("window", "X6",
    INSTALL_SRC + "\nreturn window.__eplanInstallSafeRoundedConnector;");
const install = load(win, X6);
const okInstall = install();
const SAFE = X6.connectorRegistry.get("rounded");

// ---- 断言工具 ----
let pass = 0, fail = 0;
function check(name, cond, detail) {
    if (cond) { pass++; console.log("PASS  " + name); }
    else { fail++; console.log("FAIL  " + name + (detail ? "  | " + detail : "")); }
}

// 路径字符串 → 数字 token 序列
function tokens(d) {
    return (d.match(/-?\d+(\.\d+)?/g) || []).map(Number);
}
function segCount(d) {
    return { L: (d.match(/L/g) || []).length, C: (d.match(/C/g) || []).length };
}
// 两路径几何是否一致（同段数 + 逐 token 容差）
function sameGeometry(a, b, tol) {
    const ta = tokens(a), tb = tokens(b);
    if (ta.length !== tb.length) return false;
    for (let i = 0; i < ta.length; i++) if (Math.abs(ta[i] - tb[i]) > tol) return false;
    return true;
}
// 折线是否经过给定点（相邻 L 段构成的线段上）
function passesThrough(d, p, tol) {
    const ts = tokens(d);
    for (let i = 0; i + 3 < ts.length; i += 2) {
        const x1 = ts[i], y1 = ts[i + 1], x2 = ts[i + 2], y2 = ts[i + 3];
        // 点 p 到线段 (x1,y1)-(x2,y2) 的距离
        const dx = x2 - x1, dy = y2 - y1;
        const len2 = dx * dx + dy * dy || 1;
        let t = ((p.x - x1) * dx + (p.y - y1) * dy) / len2;
        t = Math.max(0, Math.min(1, t));
        const cx = x1 + t * dx, cy = y1 + t * dy;
        if (Math.hypot(p.x - cx, p.y - cy) <= tol) return true;
    }
    return false;
}

const R = { radius: 4 };
const call = (fn, sp, tp, rp) => fn(sp, tp, rp, R);

console.log("=== install ===");
check("I1 安装返回 true", okInstall === true);
check("I2 注册表已被替换", SAFE !== BASE && typeof SAFE === "function");
check("I3 幂等标记", SAFE.__eplanSafeRounded === true);
check("I4 原版未被污染（BASE 仍可调用）", typeof BASE({ x: 0, y: 0 }, { x: 10, y: 0 }, [], R) === "string");

console.log("\n=== A 保真：无密点场景与原版逐 token 一致 ===");
{
    const sp = { x: 0, y: 0 }, tp = { x: 200, y: 0 };
    const rp = [{ x: 50, y: 0 }, { x: 50, y: 50 }, { x: 150, y: 50 }];
    const a = call(BASE, sp, tp, rp), b = call(SAFE, sp, tp, rp);
    check("A1 稀疏拐点几何一致", sameGeometry(a, b, 0.6), "base=" + a + " safe=" + b);
}
{
    const sp = { x: 0, y: 0 }, tp = { x: 100, y: 0 };
    const rp = [{ x: 50, y: 50 }];
    const a = call(BASE, sp, tp, rp), b = call(SAFE, sp, tp, rp);
    check("A2 单拐点几何一致", sameGeometry(a, b, 0.6), "base=" + a + " safe=" + b);
}
{
    const sp = { x: 0, y: 0 }, tp = { x: 100, y: 0 };
    const a = call(BASE, sp, tp, []), b = call(SAFE, sp, tp, []);
    check("A3 无拐点直线一致", sameGeometry(a, b, 0.01), "base=" + a + " safe=" + b);
}

console.log("\n=== B 根治：密点场景不得出 S 弯（两拐点都必须直角）===");
// 把路径拆成命令序列：[["M",x,y],["L",x,y],["C",x1,y1,x2,y2,x,y],...]
function commands(d) {
    const out = [];
    const re = /([MLC])\s+(-?[\d.]+)\s+(-?[\d.]+)(?:\s+(-?[\d.]+)\s+(-?[\d.]+)\s+(-?[\d.]+)\s+(-?[\d.]+))?/g;
    let m;
    while ((m = re.exec(d))) {
        if (m[1] === "C") out.push(["C", +m[2], +m[3], +m[4], +m[5], +m[6], +m[7]]);
        else out.push([m[1], +m[2], +m[3]]);
    }
    return out;
}
// p1、p2 是否被两条相邻的 L 命令依次直穿（即两点之间没有任何圆弧）
function straightBetween(d, p1, p2) {
    const cs = commands(d);
    for (let i = 0; i + 1 < cs.length; i++) {
        if (cs[i][0] === "L" && Math.abs(cs[i][1] - p1.x) < 0.02 && Math.abs(cs[i][2] - p1.y) < 0.02 &&
            cs[i + 1][0] === "L" && Math.abs(cs[i + 1][1] - p2.x) < 0.02 && Math.abs(cs[i + 1][2] - p2.y) < 0.02) {
            return true;
        }
    }
    return false;
}
{
    // 两拐点相距 8px（= 2×radius）：原版把两段 4px 圆弧在中点相接揉成一条平滑 S
    const sp = { x: 0, y: 0 }, tp = { x: 0, y: 60 };
    const rp = [{ x: 40, y: 0 }, { x: 40, y: 8 }, { x: 0, y: 8 }];
    const a = call(BASE, sp, tp, rp), b = call(SAFE, sp, tp, rp);
    const sa = segCount(a), sb = segCount(b);
    check("B1 原版确实出 3 段圆弧（复现用户所见 S 弯）", sa.C === 3, "base=" + a);
    check("B2 工程版密点对全直角（两拐点间无圆弧）",
        straightBetween(b, rp[0], rp[1]), "safe=" + b);
    check("B3 工程版折线穿过两拐点", passesThrough(b, rp[0], 0.02) && passesThrough(b, rp[1], 0.02), "safe=" + b);
    check("B3b 远端孤立拐点保留圆角（1 段弧）", sb.C === 1, "safe=" + b);
}
{
    // 两拐点相距 4px（< 2×radius）
    const sp = { x: 0, y: 0 }, tp = { x: 0, y: 40 };
    const rp = [{ x: 30, y: 0 }, { x: 30, y: 4 }, { x: 0, y: 4 }];
    const a = call(BASE, sp, tp, rp), b = call(SAFE, sp, tp, rp);
    check("B4 4px 密点：原版 3 弧 / 工程版密点对全直角",
        segCount(a).C === 3 && straightBetween(b, rp[0], rp[1]), "base=" + a + " safe=" + b);
    check("B5 4px 密点：折线穿拐点", passesThrough(b, rp[1], 0.02), "safe=" + b);
}
{
    // 连续密点簇：(20,0)→(20,6) 密（6>=6），(20,6)→(26,6) 不密
    const sp = { x: 0, y: 0 }, tp = { x: 0, y: 20 };
    const rp = [{ x: 20, y: 0 }, { x: 20, y: 6 }, { x: 26, y: 6 }, { x: 26, y: 20 }];
    const b = call(SAFE, sp, tp, rp);
    // 只要求两个"被治成直角"的拐点被直穿；后两个是正常圆角，弧线本就不经过顶点
    check("B6 连续密点簇：密点对直角 + 折线穿两拐点",
        straightBetween(b, rp[0], rp[1]) &&
        passesThrough(b, rp[0], 0.02) && passesThrough(b, rp[1], 0.02), "safe=" + b);
}
{
    // 密点对 + 远端两个孤立拐点：孤立的照旧圆角
    const sp = { x: 0, y: 0 }, tp = { x: 300, y: 0 };
    const rp = [{ x: 40, y: 0 }, { x: 40, y: 8 }, { x: 0, y: 8 }, { x: 0, y: 120 }, { x: 300, y: 120 }];
    const b = call(SAFE, sp, tp, rp);
    check("B7 密点对治掉、远端 3 个拐点保留圆角",
        straightBetween(b, rp[0], rp[1]) && segCount(b).C === 3, "safe=" + b);
}
{
    // 12px 间距（>2r）：与原版完全一致（不误伤正常圆角）
    const sp = { x: 0, y: 0 }, tp = { x: 0, y: 60 };
    const rp = [{ x: 40, y: 0 }, { x: 40, y: 12 }, { x: 0, y: 12 }];
    const a = call(BASE, sp, tp, rp), b = call(SAFE, sp, tp, rp);
    check("B8 12px 间距不误伤（与原版几何一致）", sameGeometry(a, b, 0.6), "base=" + a + " safe=" + b);
}

console.log("\n=== C 边界：不崩、路径合法 ===");
function validPath(d, sp, tp) {
    if (typeof d !== "string" || !/^M /.test(d)) return false;
    const ts = tokens(d);
    return ts.length >= 4 && Math.abs(ts[0] - sp.x) < 0.01 && Math.abs(ts[1] - sp.y) < 0.01 &&
        Math.abs(ts[ts.length - 2] - tp.x) < 0.01 && Math.abs(ts[ts.length - 1] - tp.y) < 0.01;
}
{
    const sp = { x: 0, y: 0 }, tp = { x: 50, y: 50 };
    const rp = [{ x: 0, y: 0 }, { x: 50, y: 50 }];   // 重复点
    let d = null, err = null;
    try { d = call(SAFE, sp, tp, rp); } catch (e) { err = e; }
    check("C1 重复点不崩且路径合法", !err && validPath(d, sp, tp), err ? String(err) : d);
}
{
    const sp = { x: 0, y: 0 }, tp = { x: 50, y: 50 };
    const rp = [{ x: 50, y: 50 }, { x: 50, y: 50 }]; // 终点重复
    let d = null, err = null;
    try { d = call(SAFE, sp, tp, rp); } catch (e) { err = e; }
    check("C2 终点重复不崩", !err && validPath(d, sp, tp), err ? String(err) : d);
}
{
    // 斜线段（自由几何）：不崩、端点正确
    const sp = { x: 0, y: 0 }, tp = { x: 60, y: 60 };
    const rp = [{ x: 20, y: 5 }, { x: 40, y: 30 }];
    let d = null, err = null;
    try { d = call(SAFE, sp, tp, rp); } catch (e) { err = e; }
    check("C3 斜线段不崩且端点正确", !err && validPath(d, sp, tp), err ? String(err) : d);
}
{
    // 零长段
    const sp = { x: 0, y: 0 }, tp = { x: 0, y: 0 };
    const rp = [{ x: 0, y: 0 }];
    let d = null, err = null;
    try { d = call(SAFE, sp, tp, rp); } catch (e) { err = e; }
    check("C4 零长几何不崩", !err && typeof d === "string", err ? String(err) : d);
}
{
    // radius 缺省（默认 10）
    const d = SAFE({ x: 0, y: 0 }, { x: 100, y: 0 }, [{ x: 50, y: 50 }], {});
    check("C5 radius 缺省走默认 10", validPath(d, { x: 0, y: 0 }, { x: 100, y: 0 }), d);
}

console.log("\n=== D 回归：与 bundle 原版在稀疏场景零差异（随机对拍）===");
{
    let seed = 42;
    const rnd = () => { seed = (seed * 1103515245 + 12345) % 2147483648; return seed / 2147483648; };
    let diff = 0, total = 0;
    for (let k = 0; k < 200; k++) {
        // 生成轴对齐折线，段长 ≥ 30（保证无密点）
        let x = Math.floor(rnd() * 50), y = Math.floor(rnd() * 50);
        const pts = [];
        const segs = 2 + Math.floor(rnd() * 3);
        let horiz = rnd() < 0.5;
        for (let s = 0; s < segs; s++) {
            const len = 30 + Math.floor(rnd() * 80);
            if (horiz) x += (rnd() < 0.5 ? -1 : 1) * len; else y += (rnd() < 0.5 ? -1 : 1) * len;
            pts.push({ x, y });
            horiz = !horiz;
        }
        const sp = { x: 0, y: 0 };
        const tp = pts[pts.length - 1];
        const rp = pts.slice(0, -1);
        // 只保留与 sp 不同的中间点
        const clean = rp.filter(p => p.x !== sp.x || p.y !== sp.y);
        let a, b;
        try { a = call(BASE, sp, tp, clean); b = call(SAFE, sp, tp, clean); } catch (e) { diff++; continue; }
        total++;
        if (!sameGeometry(a, b, 0.6)) diff++;
    }
    check("D1 200 条随机稀疏折线几何零差异", total > 100 && diff === 0, "diff=" + diff + "/" + total);
}

console.log("\n===== " + pass + " PASS / " + fail + " FAIL =====");
process.exit(fail ? 1 : 0);
