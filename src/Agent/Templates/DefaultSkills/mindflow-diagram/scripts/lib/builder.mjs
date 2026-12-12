// MindFlow Diagram Builder —— 把"坐标 + 图元"变成 MindFlow 可加载的 cells。
// 约定：所有 flow 连线都是绝对坐标折线（source/target/vertices），由 3.flowchart.js 的
// flowStraight 原样绘制；因此这里必须在生成阶段就保证每段水平或垂直。

export const C = {
  ink: "#1F2937", sub: "#4B5563", faint: "#6B7280",
  line: "#4472C4", loop: "#7B96C4",
  boxFill: "#FFFFFF", boxStroke: "#8FA9C8",
  barFill: "#E8EFF9", barStroke: "#8FA9C8",
  headFill: "#EFF4FA", headStroke: "#B7C4D6",
  phaseFill: "#EAF0F8", phaseStroke: "#9FB3CC",
  laneLine: "#C9D3E0", divider: "#A6B4C6",
  gateFill: "#FDF2D0", gateStroke: "#C99A3E", gateText: "#7A5A12",
  note: "#5B6472", bg: "#FCFDFE",
  green: "#3C9A6B", greenFill: "#E8F5EE",
  amber: "#C99A3E", amberFill: "#FFF7E6",
  blue: "#4472C4", blueFill: "#EEF4FB",
};

const r1 = (v) => Math.round(v * 10) / 10;
const eq = (a, b) => Math.abs(a - b) < 0.05;
const NORMAL = { l: [-1, 0], r: [1, 0], t: [0, -1], b: [0, 1] };
const OPPOSITE = { l: "r", r: "l", t: "b", b: "t" };

function dedupe(pts) {
  const out = [];
  for (const p of pts) {
    if (!p || !Number.isFinite(p.x) || !Number.isFinite(p.y)) continue;
    const q = out[out.length - 1];
    if (q && eq(q.x, p.x) && eq(q.y, p.y)) continue;
    out.push({ x: r1(p.x), y: r1(p.y) });
  }
  return out;
}

// 手工折线的正交化：合并 ≤3.5px 偏差 → 微调内部折点 → 斜线段插入拐角。
// 起点/终点不移动（它们是端口锚点），因此终段按主方向"垂直入框"。
export function orthoPoints(points) {
  const pts = points.map((p) => Array.isArray(p) ? { x: r1(p[0]), y: r1(p[1]) } : { x: r1(p.x), y: r1(p.y) });
  for (let pass = 0; pass < 3; pass++) {
    for (let i = 1; i < pts.length; i++) {
      const a = pts[i - 1], b = pts[i];
      const dx = b.x - a.x, dy = b.y - a.y;
      if (Math.abs(dx) > 0 && Math.abs(dx) <= 3.5 && Math.abs(dy) > 3.5) {
        const m = r1((a.x + b.x) / 2); a.x = m; b.x = m;
      } else if (Math.abs(dy) > 0 && Math.abs(dy) <= 3.5 && Math.abs(dx) > 3.5) {
        const m = r1((a.y + b.y) / 2); a.y = m; b.y = m;
      }
    }
  }
  for (let pass = 0; pass < 3; pass++) {
    for (let i = 1; i < pts.length - 1; i++) {
      const A = pts[i - 1], V = pts[i], B = pts[i + 1];
      const dAV = !eq(V.x, A.x) && !eq(V.y, A.y);
      const dVB = !eq(B.x, V.x) && !eq(B.y, V.y);
      if (!dAV && !dVB) continue;
      if (dVB && eq(A.x, V.x) && Math.abs(B.y - V.y) <= 80) V.y = B.y;
      else if (dVB && eq(A.y, V.y) && Math.abs(B.x - V.x) <= 80) V.x = B.x;
      else if (dAV && eq(B.x, V.x) && Math.abs(A.y - V.y) <= 80) V.y = A.y;
      else if (dAV && eq(B.y, V.y) && Math.abs(A.x - V.x) <= 80) V.x = A.x;
    }
  }
  const out = [{ x: pts[0].x, y: pts[0].y }];
  let lastHorizontal = null;
  for (let i = 1; i < pts.length; i++) {
    const a = out[out.length - 1], b = pts[i];
    const dx = b.x - a.x, dy = b.y - a.y;
    if (eq(dx, 0) || eq(dy, 0)) {
      if (!(eq(dx, 0) && eq(dy, 0))) out.push({ x: b.x, y: b.y });
      if (!eq(dx, 0)) lastHorizontal = true; else if (!eq(dy, 0)) lastHorizontal = false;
      continue;
    }
    const isLast = i === pts.length - 1;
    let vertFirst;
    if (isLast) vertFirst = Math.abs(dx) > Math.abs(dy);
    else if (lastHorizontal === null) vertFirst = Math.abs(dy) >= Math.abs(dx);
    else vertFirst = !lastHorizontal;
    const corner = vertFirst ? { x: a.x, y: b.y } : { x: b.x, y: a.y };
    if (!(eq(corner.x, a.x) && eq(corner.y, a.y))) out.push(corner);
    out.push({ x: b.x, y: b.y });
    lastHorizontal = vertFirst ? true : false;
  }
  return out;
}

// 端口 → 端口正交路由（带出线/入线短桩，保证从锚点法线方向进出）。
export function routePoints(a, b, sideA, sideB, stub = 16) {
  const na = NORMAL[sideA], nb = NORMAL[sideB];
  const A1 = { x: a.x + na[0] * stub, y: a.y + na[1] * stub };
  const B1 = { x: b.x + nb[0] * stub, y: b.y + nb[1] * stub };
  const ah = sideA === "l" || sideA === "r";
  const bh = sideB === "l" || sideB === "r";
  const pts = [a, A1];
  if (ah && bh) {
    let x;
    if (na[0] === nb[0]) x = na[0] > 0 ? Math.max(A1.x, B1.x) : Math.min(A1.x, B1.x);
    else x = (A1.x + B1.x) / 2;
    pts.push({ x, y: A1.y }, { x, y: B1.y }, B1);
  } else if (!ah && !bh) {
    let y;
    if (na[1] === nb[1]) y = na[1] > 0 ? Math.max(A1.y, B1.y) : Math.min(A1.y, B1.y);
    else y = (A1.y + B1.y) / 2;
    pts.push({ x: A1.x, y }, { x: B1.x, y }, B1);
  } else if (ah && !bh) {
    pts.push({ x: B1.x, y: A1.y }, B1);
  } else {
    pts.push({ x: A1.x, y: B1.y }, B1);
  }
  pts.push(b);
  return dedupe(pts);
}

function boxOverlapY(a, b) {
  return Math.min(a.y + a.h, b.y + b.h) - Math.max(a.y, b.y) > 0;
}
function boxOverlapX(a, b) {
  return Math.min(a.x + a.w, b.x + b.w) - Math.max(a.x, b.x) > 0;
}

export class Diagram {
  constructor(opts = {}) {
    this.docTitle = opts.title || "MindFlow 图";
    this.mode = opts.mode || "flow";
    this.width = opts.width || 1600;
    this.height = opts.height || 900;
    this.bg = opts.bg || C.bg;
    this.autoSize = opts.autoSize ?? this.mode === "mind";
    this.mindLayout = opts.mindLayout || "mindmap";
    this.mindEdgeType = opts.mindEdgeType || "curve";
    this.cells = [];
    this.boxes = new Map();
    this.ids = new Set();
    this.seq = 0;
    this.warnings = [];
  }

  _autoId(prefix) {
    let id;
    do { id = `${prefix}${++this.seq}`; } while (this.ids.has(id));
    return id;
  }

  _id(prefix, explicit) {
    if (explicit != null) {
      if (this.ids.has(explicit)) throw new Error(`重复的节点/边 id: ${explicit}`);
      this.ids.add(explicit);
      return explicit;
    }
    const id = this._autoId(prefix);
    this.ids.add(id);
    return id;
  }

  _labelAttrs(o) {
    const fs = o.fs ?? 12;
    const left = o.align === "left", right = o.align === "right";
    const top = o.valign === "top", bottom = o.valign === "bottom";
    const attrs = {
      text: o.text ?? "",
      fill: o.color ?? C.ink,
      fontSize: fs,
      fontFamily: "Microsoft YaHei",
      fontWeight: o.bold ? "bold" : "normal",
      fontStyle: o.italic ? "italic" : "normal",
      refX: left ? (o.padX ?? 8) : right ? "100%" : "50%",
      refY: top ? (o.padY ?? 6) : bottom ? "100%" : "50%",
      textAnchor: left ? "start" : right ? "end" : "middle",
      textVerticalAnchor: top ? "top" : bottom ? "bottom" : "middle",
      lineHeight: o.lh ?? Math.round(fs * 1.24),
    };
    if (o.text && o.wrap !== false) {
      attrs.textWrap = { width: -(o.padX ?? 6) * 2, ellipsis: false };
    }
    return attrs;
  }

  _pushNode(cell, box) {
    this.cells.push(cell);
    if (cell.id) this.boxes.set(cell.id, box);
    return cell.id;
  }

  node(o) {
    const id = this._id(o.prefix || "n", o.id);
    const attrs = {
      body: {
        fill: o.fill ?? "none",
        stroke: o.stroke ?? "none",
        strokeWidth: o.sw ?? 0,
      },
      label: this._labelAttrs(o),
    };
    if (o.rx) { attrs.body.rx = o.rx; attrs.body.ry = o.rx; }
    if (o.dash) attrs.body.strokeDasharray = o.dash === true ? "6 4" : o.dash;
    if (o.nodeAttrs) attrs.body = Object.assign(attrs.body, o.nodeAttrs);
    const cell = {
      id,
      shape: o.shape || "rect",
      x: r1(o.x), y: r1(o.y), width: r1(o.w), height: r1(o.h),
      zIndex: o.z ?? 10,
      attrs,
      data: Object.assign({ kind: "flow", text: o.text ?? "" }, o.data || {}),
    };
    if (o.markup) cell.markup = o.markup;
    return this._pushNode(cell, { id, x: o.x, y: o.y, w: o.w, h: o.h, kind: o.kind || "node" });
  }

  label(x, y, w, h, text, o = {}) {
    return this.node({ ...o, x, y, w, h, text, fill: "none", stroke: "none", sw: 0, z: o.z ?? 30 });
  }

  // 活动盒：白底 + 顶部编号条 + 标题。id 约定 a001 / a001_num / a001_t，编辑器按该约定整组拖动。
  act(num, title, x, y, w, o = {}) {
    const h = o.h ?? 46;
    const id = o.id ?? `a${num}${o.suffix || ""}`;
    this.node({ x, y, w, h, id, fill: o.fill ?? C.boxFill, stroke: o.stroke ?? C.boxStroke, sw: o.sw ?? 1, z: o.z ?? 10, kind: "activity" });
    this.node({
      x, y, w, h: 15, id: `${id}_num`, fill: "#FFFFFF", stroke: C.boxStroke, sw: 0.8, z: 11,
      text: num, fs: o.numFs ?? 8.5, color: "#334155", wrap: false, lh: 11, padX: 2,
    });
    this.label(x + 2, y + 15, w - 4, h - 17, title, {
      id: `${id}_t`, fs: o.fs ?? 10.5, lh: o.lh ?? ((o.fs ?? 10.5) + 2.5), color: o.color ?? C.ink, z: 12,
    });
    return id;
  }

  // 横向长条：淡蓝底 + 居中标题 + 右上编号。id 约定 b021 / b021_t / b021_num。
  bar(num, title, x, y, w, o = {}) {
    const h = o.h ?? 36;
    const id = o.id ?? `b${num}${o.suffix || ""}`;
    this.node({ x, y, w, h, id, fill: o.fill ?? C.barFill, stroke: o.stroke ?? C.barStroke, sw: 1, z: o.z ?? 9, kind: "activity" });
    this.label(x + 6, y, w - 12, h, title, {
      id: `${id}_t`, fs: o.fs ?? 11, lh: o.lh ?? ((o.fs ?? 11) + 2), z: 12, color: o.color ?? C.ink,
    });
    this.label(x + w - 70, y - 13, 64, 12, num, {
      id: `${id}_num`, fs: o.numFs ?? 9, align: "right", color: "#334155", wrap: false, z: 12,
    });
    return id;
  }

  // 竖向长条（跨泳道）：竖排标题在底部、编号在顶部。
  vbar(num, title, x, y, w, h, o = {}) {
    const id = o.id ?? `v${num}${o.suffix || ""}`;
    this.node({ x, y, w, h, id, fill: o.fill ?? C.barFill, stroke: o.stroke ?? C.barStroke, sw: 1, z: o.z ?? 4, kind: "activity" });
    this.label(x, y + 6, w, 14, num, { id: `${id}_num`, fs: o.numFs ?? 9, wrap: false, z: 12 });
    this.label(x, y + h - (o.titleH ?? 170) - 8, w, o.titleH ?? 170, title.split("").join("\n"), {
      id: `${id}_t`, fs: o.fs ?? 13, lh: o.lh ?? ((o.fs ?? 13) + 1), bold: true, wrap: false, z: 12,
    });
    return id;
  }

  ioBox(title, x, y, w, h, o = {}) {
    const id = o.id ?? this._autoId("io");
    this.node({ x, y, w, h, id, fill: o.fill ?? C.boxFill, stroke: o.stroke ?? C.boxStroke, sw: 1, z: 10, kind: "activity" });
    // 表头用 _num 后缀，编辑器 flowGroupOf 才会把它并入活动整组拖动
    this.node({
      x, y, w, h: 15, id: `${id}_num`, fill: "#FFFFFF", stroke: C.boxStroke, sw: 0.8, z: 11,
      text: o.headerText ?? "输入", fs: 8.5, align: "left", padX: 8, color: "#334155", wrap: false, lh: 11,
    });
    this.label(x + 2, y + 15, w - 4, h - 17, title, { id: `${id}_t`, fs: o.fs ?? 11, lh: o.lh ?? 13, z: 12 });
    return id;
  }

  // 活动上/旁的小胶囊。挂到活动时必须用 tag_<id> / rv_<id>，否则编辑器不会整组拖动。
  pill(text, x, y, o = {}) {
    const w = o.w ?? text.length * 10 + 16;
    const h = o.h ?? 18;
    return this.node({
      x, y, w, h, id: o.id, fill: o.fill ?? "#FFFFFF", stroke: o.stroke ?? C.boxStroke, sw: o.sw ?? 1,
      rx: o.rx ?? h / 2, z: o.z ?? 13, text, fs: o.fs ?? 9.5,
      bold: o.bold ?? true, color: o.color ?? "#20344C", wrap: false, lh: 12,
    });
  }

  gateTag(actId, text, y, o = {}) {
    const b = this.boxes.get(actId);
    if (!b) throw new Error(`gateTag: 未知活动 ${actId}`);
    return this.pill(text, b.x + b.w / 2 - 28, y, {
      id: `tag_${actId}`, w: 56, h: 20, rx: 3,
      fill: o.fill ?? C.gateFill, stroke: o.stroke ?? C.gateStroke,
      color: o.color ?? C.gateText, fs: 9.5,
    });
  }

  reviewTag(actId) {
    const b = this.boxes.get(actId);
    if (!b) throw new Error(`reviewTag: 未知活动 ${actId}`);
    return this.pill("评审", b.x + b.w / 2 - 18, b.y - 19, {
      id: `rv_${actId}`, w: 36, h: 15, rx: 7,
      fill: "#FFFFFF", stroke: "#9AA6B5", sw: 0.8, color: "#4B5563", fs: 8, bold: false,
    });
  }

  title(text, o = {}) {
    return this.label(o.x ?? 24, o.y ?? 14, o.w ?? 900, o.h ?? 40, text, {
      fs: o.fs ?? 26, bold: true, align: "left", lh: 34, z: 41, color: o.color ?? C.ink,
    });
  }

  frame(x, y, w, h, o = {}) {
    return this.node({ x, y, w, h, fill: "none", stroke: o.stroke ?? "#2B3A4A", sw: o.sw ?? 1.2, z: o.z ?? 40 });
  }

  note(text, x, y, w, o = {}) {
    return this.label(x, y, w, o.h ?? 20, text, {
      fs: o.fs ?? 11.5, align: "left", color: o.color ?? C.note, wrap: false, lh: 14, z: 30,
    });
  }

  // 流程图节点：terminator / process / decision / data / circle / note
  shape(kind, text, x, y, o = {}) {
    const spec = {
      terminator: { w: 150, h: 46, fill: C.greenFill, stroke: C.green, rx: 23 },
      process: { w: 170, h: 56, fill: C.boxFill, stroke: C.boxStroke, rx: 6 },
      decision: { w: 190, h: 100, fill: C.amberFill, stroke: C.amber, rx: 0, poly: true },
      data: { w: 170, h: 56, fill: C.blueFill, stroke: "#7EA1C9", rx: 0, poly: true },
      circle: { w: 70, h: 70, fill: "#EAF8F5", stroke: "#35A38F", rx: 0, ellipse: true },
      note: { w: 160, h: 60, fill: "#FFFDF3", stroke: "#D6C48A", rx: 4, dash: true },
    }[kind] || { w: 170, h: 56, fill: C.boxFill, stroke: C.boxStroke, rx: 6 };
    const w = o.w ?? spec.w, h = o.h ?? spec.h;
    const id = o.id ?? this._autoId("s");
    if (this.ids.has(id)) throw new Error(`重复的节点 id: ${id}`);
    this.ids.add(id);
    const body = {
      fill: o.fill ?? spec.fill, stroke: o.stroke ?? spec.stroke, strokeWidth: o.sw ?? 1.4,
    };
    if (spec.poly) body.points = kind === "data"
      ? `${r1(w * 0.14)},0 ${w},0 ${r1(w * 0.86)},${h} 0,${h}`
      : `0,${r1(h / 2)} ${r1(w / 2)},0 ${w},${r1(h / 2)} ${r1(w / 2)},${h}`;
    else if (spec.ellipse) Object.assign(body, { refCx: "50%", refCy: "50%", refRx: "50%", refRy: "50%" });
    else { body.rx = spec.rx; body.ry = spec.rx; body.refWidth = "100%"; body.refHeight = "100%"; }
    if (spec.dash) body.strokeDasharray = "6 3";
    if (o.dash) body.strokeDasharray = o.dash === true ? "6 4" : o.dash;
    const tag = spec.poly ? "polygon" : spec.ellipse ? "ellipse" : "rect";
    const cell = {
      id, shape: "rect",
      x: r1(x), y: r1(y), width: r1(w), height: r1(h),
      zIndex: o.z ?? 10,
      markup: [{ tagName: tag, selector: "body" }, { tagName: "text", selector: "label" }],
      attrs: { body, label: this._labelAttrs({ ...o, text, fs: o.fs ?? 13, bold: o.bold ?? false }) },
      data: { kind: "flow", text, shape: kind },
    };
    return this._pushNode(cell, { id, x, y, w, h, kind: "shape" });
  }

  anchor(ref, side, frac = 0.5) {
    if (Array.isArray(ref)) return { x: ref[0], y: ref[1] };
    const id = typeof ref === "string" ? ref : ref.id;
    const b = this.boxes.get(id);
    if (!b) throw new Error(`anchor: 未知节点 ${id}`);
    const s = side || (typeof ref === "object" && ref.side) || "r";
    const f = (typeof ref === "object" && ref.frac != null) ? ref.frac : frac;
    if (s === "l") return { x: b.x, y: b.y + b.h * f };
    if (s === "r") return { x: b.x + b.w, y: b.y + b.h * f };
    if (s === "t") return { x: b.x + b.w * f, y: b.y };
    return { x: b.x + b.w * f, y: b.y + b.h };
  }

  _resolve(ref, fallbackSide) {
    if (Array.isArray(ref)) return { p: { x: ref[0], y: ref[1] }, side: fallbackSide || null, box: null };
    if (ref && typeof ref.x === "number" && typeof ref.y === "number" && !ref.id) {
      return { p: { x: ref.x, y: ref.y }, side: fallbackSide || null, box: null };
    }
    const id = typeof ref === "string" ? ref : ref.id;
    const b = this.boxes.get(id);
    if (!b) throw new Error(`未知节点 ${id}`);
    const side = (typeof ref === "object" && ref.side) || fallbackSide || null;
    const frac = (typeof ref === "object" && ref.frac != null) ? ref.frac : 0.5;
    return { p: side ? this.anchor(id, side, frac) : null, side, frac, box: b, id };
  }

  _autoSides(a, b) {
    if (a === b) return ["r", "t"];
    const gapR = b.x - (a.x + a.w), gapL = a.x - (b.x + b.w);
    const gapB = b.y - (a.y + a.h), gapT = a.y - (b.y + b.h);
    const hGap = Math.max(gapR, gapL, 0);
    const vGap = Math.max(gapB, gapT, 0);
    const oy = boxOverlapY(a, b), ox = boxOverlapX(a, b);
    if (hGap > 0 && (oy || hGap >= vGap)) return gapR > 0 ? ["r", "l"] : ["l", "r"];
    if (vGap > 0) return gapB > 0 ? ["b", "t"] : ["t", "b"];
    const acx = a.x + a.w / 2, bcx = b.x + b.w / 2;
    const acy = a.y + a.h / 2, bcy = b.y + b.h / 2;
    if (!ox && !oy) return (bcx >= acx) ? ["r", "l"] : ["l", "r"];
    if (ox && !oy) return bcy > acy ? ["b", "t"] : ["t", "b"];
    if (!ox && oy) return bcx > acx ? ["r", "l"] : ["l", "r"];
    // 两框重叠：按中心位移的主轴
    return Math.abs(bcx - acx) >= Math.abs(bcy - acy)
      ? (bcx >= acx ? ["r", "l"] : ["l", "r"])
      : (bcy >= acy ? ["b", "t"] : ["t", "b"]);
  }

  // 直连：自动选端口 + 正交路由。via 存在时按手工折线处理（orthoPoints 兜底）。
  link(from, to, o = {}) {
    const A = this._resolve(from, o.fromSide);
    const B = this._resolve(to, o.toSide);
    if (o.fromFrac != null && A.box) A.frac = o.fromFrac;
    if (o.toFrac != null && B.box) B.frac = o.toFrac;
    let sa = A.side, sb = B.side;
    if (A.box && B.box) {
      const auto = this._autoSides(A.box, B.box);
      if (!sa && !sb) { sa = auto[0]; sb = auto[1]; }
      else if (sa && !sb) sb = OPPOSITE[sa] || auto[1];
      else if (!sa && sb) sa = OPPOSITE[sb] || auto[0];
    } else {
      if (!sa) sa = sb ? (OPPOSITE[sb] || "r") : "r";
      if (!sb) sb = OPPOSITE[sa] || "l";
    }
    const pa = A.box ? this.anchor(A.id, sa, A.frac) : A.p;
    const pb = B.box ? this.anchor(B.id, sb, B.frac) : B.p;
    if ((o.via && o.via.length) || (!A.box && !B.box)) {
      return this.edge([pa, ...(o.via || []), pb], o);
    }
    return this.edge(routePoints(pa, pb, sa, sb, o.stub ?? 16), o);
  }

  // 自环：从右侧出、绕上方回到顶边。
  loop(id, o = {}) {
    const b = this.boxes.get(id);
    if (!b) throw new Error(`loop: 未知节点 ${id}`);
    const out = o.out ?? 30;
    const p1 = this.anchor(id, o.fromSide ?? "r", o.frac ?? 0.32);
    const p2 = this.anchor(id, o.toSide ?? "t", o.frac ?? 0.68);
    const r = b.x + b.w + out;
    const t = b.y - out;
    return this.edge([p1, [r, p1.y], [r, t], [p2.x, t], p2], o);
  }

  edge(points, o = {}) {
    const pts = orthoPoints(points);
    if (pts.length < 2) throw new Error("edge 需要至少两个点");
    const s = pts[0], t = pts[pts.length - 1];
    const line = {
      stroke: o.color ?? C.line,
      strokeWidth: o.width ?? 1.1,
      targetMarker: o.arrow === false ? null : { name: "block", size: 6 },
      sourceMarker: o.sourceArrow ? { name: "block", size: 6 } : null,
    };
    if (o.dash) line.strokeDasharray = o.dash === true ? "5 4" : o.dash;
    const id = this._id("e", o.id);
    this.cells.push({
      id,
      shape: "edge",
      source: { x: s.x, y: s.y },
      target: { x: t.x, y: t.y },
      vertices: pts.slice(1, -1),
      connector: { name: o.connector || "flowStraight" },
      zIndex: o.z ?? 5,
      attrs: { line },
      data: { kind: "flow-edge", text: o.text || "" },
    });
    return id;
  }

  chain(refs, o = {}) {
    const out = [];
    for (let i = 0; i < refs.length - 1; i++) out.push(this.link(refs[i], refs[i + 1], o));
    return out;
  }

  // 泳道 + 阶段表头。x 是表体左边界，表头列宽 headerW 在左侧。
  swimlane(o = {}) {
    const x = o.x ?? 120, y = o.y ?? 100;
    let w = o.w ?? 1400;
    const headerW = o.headerW ?? 100;
    const phaseH = o.phaseH ?? 44;
    const lanes = o.lanes || [];
    const phases = o.phases || [];
    if (!lanes.length) throw new Error("swimlane: lanes 不能为空");
    const totalLaneH = lanes.reduce((a, l) => a + l.h, 0);
    const top = y + phaseH;
    const bottom = top + totalLaneH;

    this.node({ x, y: top, w, h: totalLaneH, fill: o.bodyFill ?? "#FFFFFF", stroke: "none", z: 0 });
    this.node({ x: x - headerW, y, w: headerW, h: phaseH, fill: o.phaseFill ?? C.phaseFill, stroke: o.phaseStroke ?? C.phaseStroke, sw: 1, z: 2 });

    let cx = x;
    const phaseMap = [];
    phases.forEach((p) => {
      const pw = p.w ?? 400;
      this.node({
        x: cx, y, w: pw, h: phaseH, fill: o.phaseFill ?? C.phaseFill, stroke: o.phaseStroke ?? C.phaseStroke,
        sw: 1, z: 2, text: p.title, fs: p.fs ?? 16, bold: true, color: "#1E3A5F", wrap: false, lh: 20,
      });
      phaseMap.push({ title: p.title, x: cx, w: pw });
      cx += pw;
    });
    if (phases.length) w = Math.max(w, cx - x);

    let ly = top;
    const laneMap = new Map();
    lanes.forEach((l, i) => {
      this.node({ x: x - headerW, y: ly, w: headerW, h: l.h, fill: o.headFill ?? C.headFill, stroke: o.headStroke ?? C.headStroke, sw: 1, z: 1 });
      const cjk = /[\u4e00-\u9fa5]/.test(l.name);
      const vertical = o.verticalHeaders !== false && cjk && headerW <= 120 && l.name.length > 4;
      this.label(x - headerW + 6, ly + 3, headerW - 12, l.h - 6, vertical ? l.name.split("").join("\n") : l.name, {
        fs: l.fs ?? (vertical ? 13 : 15), lh: (l.fs ?? 13) + 1.5, bold: true,
        color: "#20344C", wrap: false, z: 3,
      });
      laneMap.set(l.name, { name: l.name, y: ly, h: l.h, cy: ly + l.h / 2 });
      if (i) this.edge([[x - headerW, ly], [x + w, ly]], { color: o.laneLine ?? C.laneLine, width: 0.9, arrow: false, z: 2 });
      ly += l.h;
    });
    phases.slice(1).forEach((p, i) => {
      const px = phaseMap[i + 1].x;
      this.edge([[px, y], [px, bottom]], { color: o.divider ?? C.divider, width: 1.2, arrow: false, z: 2 });
    });
    this.edge([[x, y], [x, bottom]], { color: o.divider ?? C.divider, width: 1.2, arrow: false, z: 2 });

    const lane = (name) => {
      const l = laneMap.get(name);
      if (!l) throw new Error(`swimlane: 未知泳道 ${name}`);
      return l;
    };
    const phase = (i) => {
      if (typeof i === "number") {
        if (!phaseMap[i]) throw new Error(`swimlane: 阶段序号越界 ${i}`);
        return phaseMap[i];
      }
      const p = phaseMap.find((q) => q.title === i);
      if (!p) throw new Error(`swimlane: 未知阶段 ${i}`);
      return p;
    };

    return {
      x, y, w, top, bottom, headerW, phaseH, laneH: totalLaneH,
      lane, phase, phases: phaseMap, lanes: laneMap,
      act: (num, title, laneName, ax, aw, opts = {}) => {
        const l = lane(laneName);
        const h = opts.h ?? 46;
        return this.act(num, title, ax, l.cy - h / 2, aw, opts);
      },
      bar: (num, title, laneName, ax, aw, opts = {}) => {
        const l = lane(laneName);
        const h = opts.h ?? 36;
        return this.bar(num, title, ax, l.cy - h / 2, aw, opts);
      },
      vbar: (num, title, vx, vw, opts = {}) => {
        return this.vbar(num, title, vx, top + (opts.offset ?? 0), vw, bottom - top - (opts.gap ?? 0), opts);
      },
    };
  }

  legend(x, y, items, o = {}) {
    const rowH = o.rowH ?? 22;
    items.forEach((it, i) => {
      const yy = y + i * rowH;
      if (it.kind === "line") {
        this.edge([[x, yy + 8], [x + 26, yy + 8]], { color: it.color || C.line, width: it.width || 1.1, dash: it.dash, arrow: false, z: 30 });
      } else {
        this.node({ x, y: yy + 1, w: 26, h: 14, fill: it.fill ?? C.boxFill, stroke: it.stroke ?? C.boxStroke, sw: 1, rx: it.rx ?? 0, dash: it.dash, z: 30 });
      }
      this.label(x + 34, yy, o.labelW ?? 160, 18, it.label, { fs: 11, align: "left", color: C.sub, wrap: false, lh: 14 });
    });
  }

  // 思维导图：root + branches（children 递归）。布局交给 MF_LAYOUT_MIND，位置会被覆盖。
  mindmap(tree, opts = {}) {
    this.mode = "mind";
    this.autoSize = opts.autoSize ?? true;
    const rootText = typeof tree === "string" ? tree : tree.root;
    const branches = (typeof tree === "object" && tree.branches) || [];
    const rootId = opts.rootId || "mind-root";
    this._mindCell(rootId, rootText, null, "R", 0);
    const walk = (list, parentId, depth, side, branchBase) => {
      (list || []).forEach((node, i) => {
        const text = typeof node === "string" ? node : node.text;
        const id = (typeof node === "object" && node.id) || `${parentId}-${i + 1}`;
        const side2 = depth === 0 ? (node.side || (i % 2 === 0 ? "R" : "L")) : side;
        const branch = (typeof node === "object" && node.branch != null) ? node.branch : (depth === 0 ? i : branchBase);
        this._mindCell(id, text, parentId, side2, branch);
        if (typeof node === "object" && node.children) walk(node.children, id, depth + 1, side2, branch);
      });
    };
    walk(branches, rootId, 0, "R", 0);
    return this;
  }

  _mindCell(id, text, parentId, side, branch) {
    if (this.ids.has(id)) throw new Error(`重复的主题 id: ${id}`);
    this.ids.add(id);
    const cell = {
      id, shape: "rect", x: 0, y: 0, width: 120, height: 36, zIndex: 100,
      attrs: { body: { fill: "none", stroke: "none" }, label: { text } },
      data: { kind: "mind", text: String(text ?? ""), parentId: parentId || null, side, branch, folded: false },
    };
    this.cells.push(cell);
    this.boxes.set(id, { id, x: 0, y: 0, w: 120, h: 36, kind: "mind" });
  }

  mfDoc() {
    return {
      id: `mf-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 6)}`,
      title: this.docTitle,
      mode: this.mode,
      mindLayout: this.mindLayout,
      mindEdgeType: this.mindEdgeType,
      theme: "ocean",
      panelCollapsed: true,
      ribbonCollapsed: true,
      gridVisible: false,
      gridType: "dot",
      mouseMode: "select",
      outlineVisible: false,
      flowManualLayout: true,
      flowEdgeStyle: "straight",
      flowSnap: false,
      settings: {},
      baseStyle: { bg: this.bg, summaryColor: C.gateStroke, summaryWidth: 2, linkColor: C.line, linkWidth: 1.2 },
      arch: null,
    };
  }

  // 静态体检：重复 id、斜线段、悬空引用。
  validate() {
    const errors = [];
    const idSet = new Set();
    for (const c of this.cells) {
      if (idSet.has(c.id)) errors.push(`重复 id: ${c.id}`);
      idSet.add(c.id);
    }
    for (const c of this.cells) {
      if (c.shape !== "edge") continue;
      const pts = [c.source, ...(c.vertices || []), c.target];
      for (let i = 1; i < pts.length; i++) {
        const dx = Math.abs(pts[i].x - pts[i - 1].x);
        const dy = Math.abs(pts[i].y - pts[i - 1].y);
        if (dx > 0.05 && dy > 0.05) { errors.push(`斜线段: ${c.id} 第${i}段`); break; }
      }
      if (!pts.every((p) => Number.isFinite(p.x) && Number.isFinite(p.y))) errors.push(`非法坐标: ${c.id}`);
    }
    return errors;
  }

  spec() {
    const errors = this.validate();
    if (errors.length) {
      const e = new Error(`图数据校验失败:\n  ${errors.join("\n  ")}`);
      e.details = errors;
      throw e;
    }
    return {
      title: this.docTitle,
      width: this.width,
      height: this.height,
      autoSize: this.autoSize,
      cells: this.cells,
      mfDoc: this.mfDoc(),
    };
  }
}

export { OPPOSITE, NORMAL };
