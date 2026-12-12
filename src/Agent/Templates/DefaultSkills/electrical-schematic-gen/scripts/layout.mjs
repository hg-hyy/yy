#!/usr/bin/env node
/**
 * layout.mjs —— 系统电缆连接图布局算法（2026-10-24 用户定版）
 *
 * 解决三件事：
 *   ① 控制箱尺寸/位置：按连接数定尺寸，按层次（level）定 y 带，层内等距；
 *   ② 面积校验：Σ占用 vs A3 可用区，画不下就警告（建议分页/缩尺寸），不硬画；
 *   ③ 元件位置：归属箱下方等距分布，**中心 x 对齐箱体底口 x**（⇒ 电缆竖直同轴，无绕路），
 *      并按铁律 12 判定端口朝向（元件在箱上方 ⇒ rotate:true）。
 *
 * 用法：
 *   import { planSystemLayout } from "./layout.mjs";
 *   const plan = planSystemLayout({ frame, cabinets, devices, edges });
 *   // plan.nodes / plan.rotated / plan.warnings / plan.layers
 *
 * 坐标约定：全部为世界坐标（左上角 x,y），5 的倍数（对齐网格）。
 */

// ── 常量 ────────────────────────────────────────────────────────────────
const GRID = 5;
const snap = (v) => Math.round(Number(v) / GRID) * GRID;
const CAB_DEF = { w: 220, h: 76 };                 // Sys_Cabinet 默认尺寸
const CAB_BOTTOM_PORTS = [30, 60, 90, 130, 160, 190, 205];  // C1..C6,C9 相对 x（snap 后）
const LAYER_GAP = 130;                             // 层间垂直间距
const ROW_GAP = 46;                                // 设备行与箱底的间距
const MIN_GAP = 30;                                // 同层元件最小水平间距

/** 面积校验 + 尺寸优化：连接数 → 尺寸档位（0=标准 1=中 2=大） */
function sizeTier(connCount) {
    if (connCount >= 8) return 2;
    if (connCount >= 4) return 1;
    return 0;
}
const TIER_SCALE = [{ w: 1.0, h: 1.0 }, { w: 1.4, h: 1.15 }, { w: 1.9, h: 1.3 }];

/**
 * @param {object} spec
 * @param {{w:number,h:number,margin?:number}} spec.frame        A3 可用区（世界坐标）
 * @param {Array<{id,type?,label?,cabinetType?,w?,h?,level}>} spec.cabinets
 * @param {Array<{id,type?,label?,w?,h?,under}>} spec.devices     under = 归属箱 id
 * @param {Array<{from,to}>} spec.edges                           拓扑（用于连接数与层校验）
 * @returns {{nodes:Array, rotated:string[], warnings:string[], layers:Array, stats:object}}
 */
export function planSystemLayout(spec) {
    const frame = Object.assign({ margin: 40 }, spec.frame || {});
    const warnings = [];
    const cabinets = (spec.cabinets || []).map((c) => Object.assign({}, c));
    const devices = (spec.devices || []).map((d) => Object.assign({}, d));
    const edges = spec.edges || [];

    if (!cabinets.length) return { nodes: [], rotated: [], warnings: ["没有控制箱，无法布局"], layers: [], stats: {} };

    // ── ① 连接数（每个箱的直接边数）────────────────────────────────
    const conn = {};
    edges.forEach((e) => {
        if (!e || !e.from || !e.to) return;
        conn[e.from] = (conn[e.from] || 0) + 1;
        conn[e.to] = (conn[e.to] || 0) + 1;
    });

    // ── ② 尺寸优化（连接数 → 档位；用户显式给的 w/h 不覆盖）────────
    cabinets.forEach((c) => {
        const tier = sizeTier(conn[c.id] || 0);
        const sc = TIER_SCALE[tier];
        if (!c.w) c.w = snap(CAB_DEF.w * sc.w);
        if (!c.h) c.h = snap(CAB_DEF.h * sc.h);
        c._tier = tier;
        c._ports = c._tier === 2 ? 9 : (c._tier === 1 ? 7 : 5);   // 底口数量上限
        if ((conn[c.id] || 0) > c._ports) {
            warnings.push(`箱 ${c.id}（${c.label || c.id}）连接数 ${conn[c.id]} 超过底口数 ${c._ports}，将启用多侧口/格兰头`);
        }
    });

    // ── ③ 分层（level 升序；未给 level 的按连接数插入）──────────────
    cabinets.forEach((c) => { if (c.level === undefined) c.level = 0; });
    const layers = [...new Set(cabinets.map((c) => c.level))].sort((a, b) => a - b);
    const byLayer = layers.map((lv) => ({
        level: lv,
        items: cabinets.filter((c) => c.level === lv),
    }));

    // ── ④ 面积校验（占用 = Σ箱面积×1.5 + Σ设备面积×1.5 + 层带×层数）──
    const usable = (frame.w - frame.margin * 2) * (frame.h - frame.margin * 2);
    const cabArea = cabinets.reduce((s, c) => s + c.w * c.h * 1.5, 0);
    const devArea = devices.reduce((s, d) => s + (d.w || 40) * (d.h || 40) * 1.5, 0);
    const layerArea = (layers.length * LAYER_GAP + devices.length * ROW_GAP) * (frame.w - frame.margin * 2);
    const total = cabArea + devArea + layerArea;
    const fill = total / usable;
    if (fill > 1) {
        warnings.push(`面积不足：估算占用 ${Math.round(total)} vs 可用 ${Math.round(usable)}（${(fill * 100).toFixed(0)}%）——建议分页或缩小箱体`);
    }

    // ── ⑤ 箱体位置：层 y 带 + 层内等距（保持 MIN_GAP）──────────────
    const top0 = frame.margin + 20;
    const nodes = [];
    byLayer.forEach((layer, li) => {
        const y = top0 + li * (CAB_DEF.h * 1.3 + LAYER_GAP);
        const items = layer.items;
        const availW = frame.w - frame.margin * 2;
        const totalW = items.reduce((s, c) => s + c.w, 0);
        const gap = items.length > 1 ? Math.max(MIN_GAP, snap((availW - totalW) / (items.length - 1) - 10)) : 0;
        let x = frame.margin + Math.max(0, snap((availW - (totalW + gap * (items.length - 1))) / 2));
        items.forEach((c) => {
            c.x = snap(x); c.y = snap(y);
            nodes.push(Object.assign({}, c, { role: "cabinet" }));
            x += c.w + gap;
        });
    });

    // ── ⑥ 设备位置：归属箱下方，中心 x 对齐箱底口（同轴 ⇒ 无绕路）──
    const cabById = {};
    cabinets.forEach((c) => { cabById[c.id] = c; });
    const devByUnder = {};
    devices.forEach((d) => {
        const key = d.under || (edges.find((e) => e.to === d.id || e.from === d.id) || {}).from || Object.keys(cabById)[0];
        (devByUnder[key] = devByUnder[key] || []).push(d);
    });
    Object.keys(devByUnder).forEach((cid) => {
        const cab = cabById[cid];
        if (!cab) { warnings.push(`设备归属箱 ${cid} 不存在`); return; }
        const list = devByUnder[cid];
        // 该箱底口可用 x（绝对）
        const portXs = CAB_BOTTOM_PORTS.slice(0, Math.min(cab._ports, CAB_BOTTOM_PORTS.length)).map((p) => cab.x + p);
        const rowY = cab.y + cab.h + ROW_GAP;
        if (rowY + 70 > frame.h - frame.margin) {
            warnings.push(`设备行越过图框底边（${rowY + 70} > ${frame.h - frame.margin}）——建议上移箱层或分页`);
        }
        // 设备数 ≤ 口数：一对一挂口；超出：口后等距延伸
        list.forEach((d, i) => {
            const w = d.w || 40, h = d.h || 40;
            let cx;
            if (i < portXs.length) cx = portXs[i];
            else cx = portXs[portXs.length - 1] + MIN_GAP * (i - portXs.length + 1);
            d.x = snap(cx - w / 2); d.y = snap(rowY);
            d._alignPort = portXs[Math.min(i, portXs.length - 1)];
            nodes.push(Object.assign({}, d, { role: "device", _cab: cid }));
        });
    });

    // ── ⑦ 端口朝向（铁律 12）：设备→箱方向 vs 端口法线 ────────────
    const rotated = [];
    nodes.filter((n) => n.role === "device").forEach((d) => {
        const cab = cabById[d._cab];
        if (!cab) return;
        const dcx = d.x + (d.w || 40) / 2, dcy = d.y + (d.h || 40) / 2;
        const ccx = cab.x + cab.w / 2, ccy = cab.y + cab.h / 2;
        const dx = ccx - dcx, dy = ccy - dcy;               // 元件 → 箱
        // 端口法线默认朝上 (0,-1)；dot = (0,-1)·(dx,dy) = -dy
        //   dot > 0（箱在元件上方）⇒ 顶口已朝向箱，不旋转；
        //   dot < 0（箱在元件下方）⇒ 需旋转 180° 让端口朝下。
        const dot = -dy;
        if (dot < 0) { d.rotate = true; rotated.push(d.id); }
        else d.rotate = false;
        d._dirToCab = { dx, dy };
    });

    // ── ⑧ 越界终检 ────────────────────────────────────────────────
    nodes.forEach((n) => {
        const r = n.x + (n.w || 40), b = n.y + (n.h || 40);
        if (n.x < frame.margin || r > frame.w - frame.margin || n.y < frame.margin || b > frame.h - frame.margin) {
            warnings.push(`元件 ${n.id} 越界（x:${n.x}..${r} y:${n.y}..${b}，可用 ${frame.margin}..${frame.w - frame.margin}×${frame.h - frame.margin}）`);
        }
    });

    return {
        nodes,
        rotated,
        warnings,
        layers: byLayer.map((l) => ({ level: l.level, ids: l.items.map((c) => c.id) })),
        stats: { cabinets: cabinets.length, devices: devices.length, fill: +(fill * 100).toFixed(1), usable, total: Math.round(total) },
    };
}

export default { planSystemLayout };
