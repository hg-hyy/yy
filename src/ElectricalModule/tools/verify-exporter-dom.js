// 前端导出器离线验证：抽取 7.bridge.js 里真实的 exportCadEntities 函数体，
// 套上带真实 SVG 矩阵运算的仿真 DOM，检查坐标换算、图层归类与过滤规则。
// 这里不是"复制一份逻辑来测"，而是直接跑源码原文。
const fs = require('fs');
const path = require('path');

// 默认指向同仓库的前端脚本，可用第 1 个命令行参数覆盖
const SRC = process.argv[2] ||
  path.resolve(__dirname, '../../TestStudio/wwwroot/Electrical/js/7.bridge.js');
const src = fs.readFileSync(SRC, 'utf8');

const start = src.indexOf('window.CAD_EXPORT_LAYERS');
const end = src.indexOf('window.exportWireList');
if (start < 0 || end < 0 || end <= start) throw new Error('无法定位导出器代码块');
const code = src.slice(start, end);

// ---------------------------------------------------------------- 矩阵
function mat(a, b, c, d, e, f) {
  return {
    a, b, c, d, e, f,
    // this ∘ m ：先应用 m，再应用 this
    multiply(m) {
      return mat(
        this.a * m.a + this.c * m.b,
        this.b * m.a + this.d * m.b,
        this.a * m.c + this.c * m.d,
        this.b * m.c + this.d * m.d,
        this.a * m.e + this.c * m.f + this.e,
        this.b * m.e + this.d * m.f + this.f,
      );
    },
    inverse() {
      const det = this.a * this.d - this.b * this.c;
      return mat(
        this.d / det, -this.b / det,
        -this.c / det, this.a / det,
        (this.c * this.f - this.d * this.e) / det,
        (this.b * this.e - this.a * this.f) / det,
      );
    },
  };
}
const I = () => mat(1, 0, 0, 1, 0, 0);
const T = (x, y) => mat(1, 0, 0, 1, x, y);
const S = (s) => mat(s, 0, 0, s, 0, 0);
const R = (deg) => {
  const r = (deg * Math.PI) / 180;
  return mat(Math.cos(r), Math.sin(r), -Math.sin(r), Math.cos(r), 0, 0);
};

// ---------------------------------------------------------------- 仿真 DOM
function matchesSel(el, sel) {
  const cls = el.getAttribute('class') || '';
  if (sel.startsWith('.')) return cls.split(/\s+/).indexOf(sel.slice(1)) >= 0;
  const m = /^\[class\*="(.+)"\]$/.exec(sel);
  if (m) return cls.indexOf(m[1]) >= 0;
  if (/^[a-z]+$/i.test(sel)) return el.tagName.toLowerCase() === sel.toLowerCase();
  return false;
}

class El {
  constructor(tag, attrs = {}, opts = {}) {
    this.tagName = tag.toUpperCase();
    this._attrs = Object.assign({}, attrs);
    this.children = [];
    this.parentNode = null;
    this.ctm = opts.ctm || null;
    this.bbox = opts.bbox || null;
    this.textContent = opts.text !== undefined ? opts.text : '';
    // 折线路径：用于 path 元素的 getTotalLength / getPointAtLength
    this._poly = opts.poly || null;
    this.style = Object.assign({
      display: 'block', visibility: 'visible', opacity: '1',
      stroke: 'rgb(0,0,0)', strokeWidth: '1', strokeOpacity: '1',
      fill: 'none', fillOpacity: '1',
    }, opts.style || {});
  }
  getAttribute(n) { return n in this._attrs ? this._attrs[n] : null; }
  setAttribute(n, v) { this._attrs[n] = String(v); }
  hasAttribute(n) { return n in this._attrs; }
  removeAttribute(n) { delete this._attrs[n]; }
  appendChild(c) { c.parentNode = this; this.children.push(c); return c; }
  getScreenCTM() { return this.ctm; }
  getBBox() { return this.bbox ? Object.assign({}, this.bbox) : null; }
  getTotalLength() {
    if (!this._poly) return 0;
    let len = 0;
    for (let i = 1; i < this._poly.length; i += 1) {
      len += Math.hypot(this._poly[i][0] - this._poly[i - 1][0], this._poly[i][1] - this._poly[i - 1][1]);
    }
    return len;
  }
  getPointAtLength(d) {
    if (!this._poly) return { x: 0, y: 0 };
    let acc = 0;
    for (let i = 1; i < this._poly.length; i += 1) {
      const seg = Math.hypot(this._poly[i][0] - this._poly[i - 1][0], this._poly[i][1] - this._poly[i - 1][1]);
      if (acc + seg >= d || i === this._poly.length - 1) {
        const t = seg === 0 ? 0 : Math.min(1, (d - acc) / seg);
        return {
          x: this._poly[i - 1][0] + (this._poly[i][0] - this._poly[i - 1][0]) * t,
          y: this._poly[i - 1][1] + (this._poly[i][1] - this._poly[i - 1][1]) * t,
        };
      }
      acc += seg;
    }
    return { x: this._poly[0][0], y: this._poly[0][1] };
  }
  closest(sel) {
    let n = this;
    while (n) {
      if (matchesSel(n, sel)) return n;
      n = n.parentNode;
    }
    return null;
  }
  contains(el) {
    let n = el;
    while (n) { if (n === this) return true; n = n.parentNode; }
    return false;
  }
  querySelectorAll(sel) {
    const parts = sel.split(',').map((s) => s.trim());
    const simple = parts.every((t) => /^[a-z]+$/i.test(t));
    const out = [];
    const walk = (n) => {
      n.children.forEach((c) => {
        if (simple ? parts.some((t) => t.toLowerCase() === c.tagName.toLowerCase()) : matchesSel(c, sel)) {
          out.push(c);
        }
        walk(c);
      });
    };
    walk(this);
    return out;
  }
  querySelector(sel) {
    const all = this.querySelectorAll(sel);
    return all.length ? all[0] : null;
  }
}

// 便捷：建节点并沿父链累计 CTM（stageCTM ∘ local...）
function chain(parentEl, parentCtm, localMatrix, tag, attrs, opts) {
  const el = new El(tag, attrs, Object.assign({}, opts, { ctm: parentCtm.multiply(localMatrix) }));
  parentEl.appendChild(el);
  return el;
}

// ---------------------------------------------------------------- 场景搭建
// stage 上带 zoom=2 / pan(100,50)，用来确认导出坐标与当前缩放无关
const ZOOM = S(2).multiply(T(100, 50));

const svg = new El('svg', { class: 'x6-graph-svg' });
const stage = chain(svg, ZOOM, I(), 'g', { class: 'x6-graph-svg-stage' }, {});

const NODES = [];
const EDGES = [];
const views = new Map();

function addNodeView(id, worldT, data) {
  const container = chain(stage, ZOOM, worldT, 'g', { class: 'x6-node', 'data-cell-id': id }, {});
  const group = chain(container, ZOOM.multiply(worldT), I(), 'g', { 'data-selector': 'contentGroup' }, {});
  const node = { id, isNode: () => true, getData: () => data };
  node.data = data;
  views.set(id, { container, group });
  NODES.push(node);
  return group;
}

// --- 元件 A：普通元件，含矩形 + 中文文字 ---
const gA = addNodeView('A', T(200, 300), { symbolType: 'Graph_Breaker_3P' });
chain(gA, ZOOM.multiply(T(200, 300)), I(), 'rect',
  { x: '10', y: '20', width: '30', height: '40' },
  { style: { stroke: 'rgb(239,68,68)', fill: 'none' } });
// 自洽场景：字号 12px、Chrome 实测 bbox 高度 ≈ 13.41（含升部/降部）；
// 局部基线 (5,13) → 经节点平移 T(200,300) → 模型 (205,313)；
// bbox 顶 = 基线-升部(10.89) ≈ 2.11，底 = 基线+降部(2.52) ≈ 15.52，左缘带 0.2 侧承距
chain(gA, ZOOM.multiply(T(200, 300)), I(), 'text',
  { x: '5', y: '13' },
  { text: 'KM1', bbox: { x: 5.2, y: 2.11, width: 20, height: 13.41 },
    style: { fill: 'rgb(226,232,240)', fontSize: '12px' } });

// 端口：body 应被过滤，label 应保留
const port = chain(gA, ZOOM.multiply(T(200, 300)), I(), 'g', { class: 'x6-port x6-port-body' }, {});
chain(port, ZOOM.multiply(T(200, 300)), T(10, 60), 'circle', { cx: '0', cy: '0', r: '5' },
  { style: { stroke: 'rgb(148,163,184)', fill: 'transparent' } });
const gA_texts = gA.children.filter((c) => c.tagName === 'TEXT');
chain(gA, ZOOM.multiply(T(200, 300)), T(10, -4), 'text', { x: '0', y: '0' },
  { text: '1', bbox: { x: 0, y: 0, width: 4, height: 6 }, style: { fill: 'rgb(148,163,184)' } })
  .setAttribute('class', 'x6-port-label');

// 选择框 / 缩放手柄：必须被过滤（类名 x6-widget-transform）
const widget = chain(gA, ZOOM.multiply(T(200, 300)), I(), 'g', { class: 'x6-widget-transform' }, {});
chain(widget, ZOOM.multiply(T(200, 300)), T(-2, -2), 'rect',
  { x: '0', y: '0', width: '44', height: '54' },
  { style: { stroke: 'rgb(0,128,255)', fill: 'none' } });

// --- 元件 B：图框（isFrame → OCS_FRAME 层）---
const gB = addNodeView('B', T(0, 0), { isFrame: true, symbolType: 'Frame_A3' });
chain(gB, ZOOM.multiply(T(0, 0)), I(), 'rect', { x: '0', y: '0', width: '100', height: '60' },
  { style: { stroke: 'rgb(255,255,255)' } });
// 图框里的标题文字：text-anchor=middle，基线 (50,40)，bbox 左缘带侧承距（44 而非 42）
chain(gB, ZOOM.multiply(T(0, 0)), I(), 'text',
  { x: '50', y: '40', 'text-anchor': 'middle' },
  { text: 'SEC', bbox: { x: 44, y: 30, width: 16, height: 11 },
    style: { fill: 'rgb(255,255,255)', fontSize: '10px' } });

// --- 元件 C：2D 安装板底板（背景层）+ 无 x/y 属性的兜底文字 ---
const gC = addNodeView('C', T(400, 0), { symbolType: 'Panel_Backplate' });
chain(gC, ZOOM.multiply(T(400, 0)), I(), 'rect', { x: '0', y: '0', width: '50', height: '30' },
  { style: { stroke: 'rgb(100,100,100)' } });
chain(gC, ZOOM.multiply(T(400, 0)), I(), 'text', {},
  { text: 'FB', bbox: { x: 10, y: 10, width: 8, height: 9 },
    style: { fill: 'rgb(100,100,100)', fontSize: '8px' } });

// --- 元件 D：不可见元素（opacity:0）应被跳过 ---
const gD = addNodeView('D', T(0, 400), { symbolType: 'Graph_Fuse_1P' });
chain(gD, ZOOM.multiply(T(0, 400)), I(), 'rect', { x: '0', y: '0', width: '10', height: '10' },
  { style: { stroke: 'rgb(1,2,3)', opacity: '0' } });

// --- 导线：折线 + 线号标签（底色框跳过、文字保留）---
function addEdgeView(id, worldT, data) {
  const container = chain(stage, ZOOM, worldT, 'g', { class: 'x6-edge', 'data-cell-id': id }, {});
  const edge = { id, isNode: () => false, getData: () => data };
  edge.data = data;
  views.set(id, { container });
  EDGES.push(edge);
  return container;
}
const eView = addEdgeView('E1', T(0, 0), { wireNumber: 7 });
chain(eView, ZOOM.multiply(T(0, 0)), I(), 'path', { d: 'M 10 100 L 200 100' },
  { poly: [[10, 100], [200, 100]], style: { stroke: 'rgb(239,68,68)', fill: 'none' } });
const elab = chain(eView, ZOOM.multiply(T(0, 0)), T(105, 92), 'g', { class: 'x6-edge-label' }, {});
chain(elab, ZOOM.multiply(T(0, 0)).multiply(T(105, 92)), I(), 'rect',
  { x: '0', y: '0', width: '14', height: '9' }, { style: { fill: 'rgb(30,41,59)' } });
chain(elab, ZOOM.multiply(T(0, 0)).multiply(T(105, 92)), I(), 'text', { x: '1', y: '8' },
  { text: '7', bbox: { x: 1, y: 8, width: 12, height: 8 }, style: { fill: 'rgb(56,189,248)' } });

// ---------------------------------------------------------------- 运行真实代码
const graph = {
  view: { stage },
  getNodes: () => NODES,
  getEdges: () => EDGES,
  findViewByCell: (c) => views.get(c.id) || null,
  getPlugin: () => ({ getSelectedCells: () => [] }),
  cleanSelection: () => { },
  select: () => { },
};
const isBackgroundSymbol = (cell) => {
  const t = (cell.getData() || {}).symbolType;
  return t === 'Panel_Backplate' || t === 'Panel_DinRail' || t === 'Panel_CableDuct';
};
const documentStub = { querySelector: (sel) => (sel.indexOf('svg') >= 0 ? svg : null) };
const getComputedStyle = (el) => el.style;
// 真实代码里用的是 window.getComputedStyle（浏览器里由全局对象提供）
const windowStub = { getComputedStyle };

const factory = new Function(
  'window', 'document', 'graph', 'getComputedStyle', 'isBackgroundSymbol', 'console',
  code + '\nreturn window.exportCadEntities;'
);
const exportCadEntities = factory(windowStub, documentStub, graph, getComputedStyle, isBackgroundSymbol, console);

const rawJson = exportCadEntities();
if (process.argv[3]) require('fs').writeFileSync(process.argv[3], rawJson);
const result = JSON.parse(rawJson);

// ---------------------------------------------------------------- 断言
// 推导：模型包围盒 minX=0(图框) minY=0(图框) maxX=450(底板) maxY=360(元件A矩形)
//      conv(x,y) = (x - minX + 20, maxY - y + 20) = (x + 20, 380 - y)
const EPS = 0.011;
const eq = (a, b) => Math.abs(a - b) < EPS;
const pEq = (got, want) => Array.isArray(got) && eq(got[0], want[0]) && eq(got[1], want[1]);

let pass = 0, fail = 0;
function check(name, cond, detail) {
  if (cond) { pass++; console.log('  PASS  ' + name); }
  else { fail++; console.log('  FAIL  ' + name + (detail !== undefined ? '  -> ' + detail : '')); }
}

console.log('=== 导出结果 ===');
console.log('实体数:', result.entities.length, ' 块:', (result.blocks || []).length, ' 跳过:', result.skipped);

// ★★ 元件在 DWG 里必须是**块**（BLOCK + INSERT）：块内几何是相对基点的坐标。
//    下面所有"几何精确性"断言仍然成立，只是要先把块内容**换算回世界坐标**再比 ——
//    规则没变，变的是落点（顶层 entities → blocks[i].entities + base）。
const unwrapBlock = (block) => {
  const bx = Number(block.base && block.base[0]) || 0;
  const by = Number(block.base && block.base[1]) || 0;
  return (block.entities || []).map((e) => {
    if (Array.isArray(e.vertices)) {
      return Object.assign({}, e, { vertices: e.vertices.map((p) => [p[0] + bx, p[1] + by]) });
    }
    if (Array.isArray(e.center)) return Object.assign({}, e, { center: [e.center[0] + bx, e.center[1] + by] });
    if (Array.isArray(e.position)) return Object.assign({}, e, { position: [e.position[0] + bx, e.position[1] + by] });
    return e;
  });
};
const blockEntities = (result.blocks || []).flatMap(unwrapBlock);
const worldEntities = result.entities.concat(blockEntities);
const byLayer = {};
worldEntities.forEach((e) => { byLayer[e.layer] = (byLayer[e.layer] || 0) + 1; });
console.log('按图层（含块内）:', JSON.stringify(byLayer));
worldEntities.forEach((e) => {
  const g = e.vertices ? e.vertices.length + '点' : (e.center ? 'center' : 'pos') +
    JSON.stringify(e.center || e.position);
  console.log('   ' + String(e.type).padEnd(11) + String(e.layer).padEnd(15) + 'color=' +
    String(e.color).padEnd(4) + (e.value !== undefined ? 'txt=' + JSON.stringify(e.value) : g));
});
console.log();

const polys = worldEntities.filter((e) => e.type === 'LwPolyline');
const texts = worldEntities.filter((e) => e.type === 'Text');
const on = (l) => polys.filter((p) => p.layer === l);

console.log('=== 几何精确性 ===');
const sym = on('OCS_SYMBOLS')[0];
check('元件矩形 4 点', !!sym && sym.vertices.length === 4);
check('元件矩形坐标精确（模型 210..240 / 320..360，Y 翻转后平移）',
  !!sym && pEq(sym.vertices[0], [230, 60]) && pEq(sym.vertices[1], [260, 60]) &&
  pEq(sym.vertices[2], [260, 20]) && pEq(sym.vertices[3], [230, 20]),
  sym ? JSON.stringify(sym.vertices) : 'none');
check('元件矩形尺寸未受 graph zoom=2 影响（宽 30 / 高 40）',
  !!sym && eq(Math.abs(sym.vertices[1][0] - sym.vertices[0][0]), 30) &&
  eq(Math.abs(sym.vertices[2][1] - sym.vertices[1][1]), 40));

const fr = on('OCS_FRAME')[0];
check('图框坐标精确',
  !!fr && pEq(fr.vertices[0], [20, 380]) && pEq(fr.vertices[1], [120, 380]) &&
  pEq(fr.vertices[2], [120, 320]) && pEq(fr.vertices[3], [20, 320]),
  fr ? JSON.stringify(fr.vertices) : 'none');

const bp = on('OCS_BACKPLATE')[0];
check('2D 底板坐标精确',
  !!bp && pEq(bp.vertices[0], [420, 380]) && pEq(bp.vertices[2], [470, 350]),
  bp ? JSON.stringify(bp.vertices) : 'none');

const wire = on('OCS_WIRES')[0];
check('导线被导出（path 采样成功）', !!wire);
check('导线采样点数 >= 8', !!wire && wire.vertices.length >= 8,
  wire ? String(wire.vertices.length) : 'none');
check('导线首点为折线起点精确值',
  !!wire && pEq(wire.vertices[0], [30, 280]),
  wire ? JSON.stringify(wire.vertices[0]) : 'none');
check('导线末点为折线终点精确值',
  !!wire && pEq(wire.vertices[wire.vertices.length - 1], [220, 280]),
  wire ? JSON.stringify(wire.vertices[wire.vertices.length - 1]) : 'none');
check('导线全部采样点落在 y=280（水平线）',
  !!wire && wire.vertices.every((v) => eq(v[1], 280)));
check('导线折线为开放（closed=false）', !!wire && wire.closed === false);

console.log();
console.log('=== 文字 ===');
const km1 = texts.find((t) => t.value === 'KM1');
check('KM1 文字被导出并归入 OCS_TEXT', !!km1 && km1.layer === 'OCS_TEXT');
check('KM1 锚点为文字基线左端（模型 (205,313) → CAD (225,67)；bbox 底边会算出 y=63.59）',
  !!km1 && pEq(km1.position, [225, 67]), km1 ? JSON.stringify(km1.position) : 'none');
check('KM1 字高 = 字号 12px，而不是含升部/降部的 bbox 高度 13.41',
  !!km1 && eq(km1.height, 12), km1 ? String(km1.height) : 'none');
check('KM1 旋转角为 0', !!km1 && eq(km1.rotation_deg, 0));

const sec = texts.find((t) => t.value === 'SEC');
check('图框文字 SEC 保留在 OCS_FRAME 层（设计如此，标题栏文字不并入 OCS_TEXT）',
  !!sec && sec.layer === 'OCS_FRAME');
check('SEC 为 middle 锚点：基线左端 = x - bbox.width/2（模型 (42,40) → CAD (62,340)）',
  !!sec && pEq(sec.position, [62, 340]), sec ? JSON.stringify(sec.position) : 'none');
check('SEC 字高 = 字号 10px（而非 bbox 高度 11）', !!sec && eq(sec.height, 10),
  sec ? String(sec.height) : 'none');

const fb = texts.find((t) => t.value === 'FB');
check('无 x/y 属性的文字走 bbox 兜底：基线 = bbox 底边 - 20% 降部（模型 (410,17.4) → CAD (430,362.6)）',
  !!fb && pEq(fb.position, [430, 362.6]), fb ? JSON.stringify(fb.position) : 'none');
check('FB 兜底字高仍取字号 8px', !!fb && eq(fb.height, 8), fb ? String(fb.height) : 'none');

check('端口标签文字「1」被保留（端口组未被整体过滤）', texts.some((t) => t.value === '1'));
check('线号文字「7」被保留', texts.some((t) => t.value === '7'));

console.log();
console.log('=== 过滤规则 ===');
check('端口连接点 x6-port-body 未被导出（无 Circle，含块内）',
  worldEntities.filter((e) => e.type === 'Circle').length === 0);
check('选择框/缩放手柄（x6-widget-transform）未被导出',
  !polys.some((p) => p.layer === 'OCS_SYMBOLS' && p.vertices.length === 4 &&
    eq(Math.abs(p.vertices[1][0] - p.vertices[0][0]), 44)));
check('线号底色矩形未被导出（OCS_WIRES 只有导线一条折线）',
  on('OCS_WIRES').length === 1);
check('opacity:0 的元件 D 未被导出',
  !polys.some((p) => p.layer === 'OCS_SYMBOLS' && p.vertices.length === 4 &&
    eq(Math.abs(p.vertices[1][0] - p.vertices[0][0]), 10)));
check('skipped 计数 > 0', result.skipped > 0, String(result.skipped));

console.log();
console.log('=== ACI 颜色映射 ===');
check('白色图框 → ACI 7（不得被误判成品红 6）', !!fr && fr.color === 7, fr ? String(fr.color) : 'none');
check('红色元件 → ACI 1', !!sym && sym.color === 1, sym ? String(sym.color) : 'none');
check('导线红 → ACI 1', !!wire && wire.color === 1, wire ? String(wire.color) : 'none');
check('近黑底板 → 非品红', !!bp && bp.color !== 6, bp ? String(bp.color) : 'none');
check('文字颜色已映射', texts.every((t) => Number.isInteger(t.color) && t.color > 0));
check('线号文字跟随导线图层 OCS_WIRES（设计如此）',
  texts.some((t) => t.value === '7' && t.layer === 'OCS_WIRES'));

console.log();
console.log('=== 块契约（元件在 DWG 里必须是块）===');
const blocks = result.blocks || [];
const inserts = result.entities.filter((e) => e.type === 'Insert');
check('元件产出了块定义', blocks.length > 0, String(blocks.length));
check('块定义数 == 块引用数',
  blocks.length === inserts.length, `${blocks.length} vs ${inserts.length}`);
check('每个 INSERT 都指向存在的块',
  inserts.every((i) => blocks.some((b) => b.name === i.name)),
  inserts.map((i) => i.name).join(','));
check('块名唯一',
  new Set(blocks.map((b) => b.name)).size === blocks.length);
check('没有空块', blocks.every((b) => (b.entities || []).length > 0),
  blocks.filter((b) => !(b.entities || []).length).map((b) => b.name).join(','));
check('块引用的插入点 == 块基点',
  inserts.every((i) => {
    const b = blocks.find((x) => x.name === i.name);
    return !!b && pEq(i.position, b.base);
  }));
check('块引用是单位变换（旋转/缩放已烘进块内坐标）',
  inserts.every((i) => eq(i.scale_x, 1) && eq(i.scale_y, 1) && eq(i.rotation_deg, 0)));
check('块内坐标是相对坐标（不是世界坐标直接塞进去）',
  blocks.length > 0 && blocks[0].entities.some((e) => {
    const pts = e.vertices || (e.center ? [e.center] : (e.position ? [e.position] : []));
    return pts.some((p) => Math.abs(p[0]) < 60 && Math.abs(p[1]) < 60);
  }));
check('顶层不再残留元件图元（元件只在块里，不会画两遍）',
  !result.entities.some((e) => e.type === 'LwPolyline' && e.layer === 'OCS_SYMBOLS'),
  JSON.stringify(result.entities.filter((e) => e.layer === 'OCS_SYMBOLS').map((e) => e.type)));

console.log();
console.log('=== 通用约束 ===');
const allPts = [];
worldEntities.forEach((e) => {
  const pts = e.vertices || (e.center ? [e.center] : (e.position ? [e.position] : []));
  pts.forEach((p) => { if (Array.isArray(p)) allPts.push(p); });
});
check('所有坐标已平移到正象限（展开块后）',
  allPts.every((p) => p[0] >= -EPS && p[1] >= -EPS),
  JSON.stringify(allPts.filter((p) => p[0] < -EPS || p[1] < -EPS).slice(0, 4)));
check('bounds 已回传', !!result.bounds, JSON.stringify(result.bounds));

console.log();
console.log('结果: ' + pass + ' 通过 / ' + fail + ' 失败');
process.exit(fail === 0 ? 0 : 1);
