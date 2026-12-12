// 导线手动走线离线验证：抽取 5.interactions.js 里真实的
// "拐点增删 / 清除拐点 / 走线模式切换" 代码块，套上仿真 X6 边模型跑源码原文。
//
// 同时静态断言：鼠标滑过导线不再挂载 X6 的 button-remove（那个"红底白叉"标记）。
//
// 用法： node verify-wire-routing.js [5.interactions.js路径]
const fs = require('fs');
const path = require('path');

const SRC = process.argv[2] ||
  path.resolve(__dirname, '../../TestStudio/wwwroot/Electrical/js/5.interactions.js');
const src = fs.readFileSync(SRC, 'utf8');

// ---------------------------------------------------------------- 静态断言：红叉已彻底移除
let pass = 0, fail = 0;
const failures = [];
function check(name, actual, expected) {
  if (actual === expected) { pass += 1; return; }
  fail += 1;
  failures.push(`  ✗ ${name}\n      期望 ${JSON.stringify(expected)}，实际 ${JSON.stringify(actual)}`);
}

const mountMatches = src.match(/name\s*:\s*["']button-remove["']/g) || [];
check('源码中已无 button-remove 挂载', mountMatches.length, 0);

const mouseenterStillMounts = /edge:mouseenter[\s\S]{0,200}addTools/.test(src);
check('鼠标滑过导线不再挂载任何工具', mouseenterStillMounts, false);

// ---------------------------------------------------------------- 抽取真实代码块
function slice(s, startMark, endMark, label) {
  const i = s.indexOf(startMark);
  const j = s.indexOf(endMark);
  if (i < 0 || j < 0 || j <= i) throw new Error(`无法在 ${label} 中定位代码块: ${startMark}`);
  return s.slice(i, j);
}

const engineCode = slice(
  src,
  'window.WIRE_ROUTING = ',
  '// ------- Alt + 单击板件内部',
  '5.interactions.js',
);

// ---------------------------------------------------------------- 仿真模型
const postToHost = () => { };
const emitted = [];

function makeEdge(id, sourcePoint, targetPoint, data) {
  const edge = {
    id,
    _verts: [],
    _router: { name: 'manhattan' },
    _data: data || {},
    isEdge: () => true,
    isNode: () => false,
    getData: () => edge._data,
    setData: (o) => { edge._data = o; },
    getVertices: () => edge._verts.slice(),
    setVertices: (v) => { edge._verts = v.map(p => ({ x: p.x, y: p.y })); },
    removeVertices: () => { edge._verts = []; },
    getRouter: () => edge._router,
    setRouter: (r) => { edge._router = r; },
    getSourcePoint: () => ({ ...sourcePoint }),
    getTargetPoint: () => ({ ...targetPoint }),
    removeTools: () => { edge._toolsRemoved += 1; },
    addTools: () => { edge._toolsAdded += 1; },
    _toolsAdded: 0,
    _toolsRemoved: 0,
  };
  return edge;
}

const cells = new Map();
const allEdges = [];

// 视口：getClosestPoint 返回投影到最近线段上的点
const view = {
  getClosestPoint(pt) { return { x: pt.x, y: pt.y }; },
};

const graph = {
  zoom: () => 1,
  getEdges: () => allEdges.slice(),
  getNodes: () => [],
  getCellById: (id) => cells.get(id) || null,
  findViewByCell: () => view,
  // 代码块里会注册若干事件；这里只需要记录，不需要真的触发
  on: (evt, fn) => { (handlers[evt] = handlers[evt] || []).push(fn); },
  getPlugin: () => ({ select: () => { }, on: () => { } }),
  clientToLocal: (x, y) => ({ x, y }),
};
const handlers = {};

// ★ 5.interactions.js 的路由复位现在统一走 1.graph.js 的唯一出口
//   window.manhattanWireRouter()（原先 8 处手抄 `{name:"manhattan",args:{step:10,padding:15}}`
//   已收敛，否则"注释图元不参与导线避障"的 excludeNodes 会漏注入）。
//   本套件只抽取 5.interactions.js 跑仿真，所以按**源码原文**把这个出口补进仿 window，
//   而不是在这里再抄一份参数（抄一份就又会漏改）。
const GRAPH_JS = path.resolve(__dirname, '../../TestStudio/wwwroot/Electrical/js/1.graph.js');
const graphJsSrc = fs.readFileSync(GRAPH_JS, 'utf8');
function extractHelper(marker) {
  const i = graphJsSrc.indexOf(marker);
  if (i < 0) throw new Error('无法在 1.graph.js 中定位: ' + marker);
  const end = graphJsSrc.indexOf('\n};', i);
  if (end < 0) throw new Error('无法定位 ' + marker + ' 的函数体结尾');
  const body = graphJsSrc.slice(i, end + 2)
    .replace(/^window\.[A-Za-z0-9_$]+\s*=\s*/, '')
    .replace(/;\s*$/, '');
  return new Function('window', 'return (' + body + ');');
}

const fakeWindow = {};
fakeWindow.EPLAN_MANHATTAN_EXCLUDE_NODES = [];
try {
  fakeWindow.manhattanWireArgs =
    extractHelper('window.manhattanWireArgs = function')(fakeWindow);
  fakeWindow.manhattanWireRouter =
    extractHelper('window.manhattanWireRouter = function')(fakeWindow);
} catch (err) {
  check('能从 1.graph.js 抽出 manhattanWireRouter 唯一出口', String(err.message), '');
}
check('抽出的 manhattanWireRouter 返回 { name: "manhattan", args: { step: 10, padding: 15 } }',
  (() => {
    try {
      const r = fakeWindow.manhattanWireRouter();
      return JSON.stringify([r.name, r.args.step, r.args.padding]);
    } catch (err) { return String(err.message); }
  })(),
  JSON.stringify(["manhattan", 10, 15]));

const runner = new Function('window', 'graph', 'postToHost', 'console', `
  ${engineCode}
  return {
    addEdgeVertexAt: window.addEdgeVertexAt,
    removeEdgeVertexNear: window.removeEdgeVertexNear,
    clearEdgeVertices: window.clearEdgeVertices,
    setWireRoutingMode: window.setWireRoutingMode,
    getWireRoutingMode: window.getWireRoutingMode,
    WIRE_ROUTING: window.WIRE_ROUTING,
  };
`);
const api = runner(fakeWindow, graph, postToHost, console);

function reset() { cells.clear(); allEdges.length = 0; }

// ---------------------------------------------------------------- 1. 插入拐点
reset();
let e1 = makeEdge('w1', { x: 0, y: 0 }, { x: 100, y: 0 });
cells.set('w1', e1); allEdges.push(e1);
check('插入拐点返回 true', api.addEdgeVertexAt(e1, { x: 47, y: 3 }), true);
check('拐点吸附到 10px 栅格', JSON.stringify(e1.getVertices()), JSON.stringify([{ x: 50, y: 0 }]));

// 再插一个，保持路径顺序（x=20 的点应排到 x=50 之前）
check('可插入第二个拐点', api.addEdgeVertexAt(e1, { x: 22, y: 1 }), true);
check('拐点按路径顺序排序', JSON.stringify(e1.getVertices()),
  JSON.stringify([{ x: 20, y: 0 }, { x: 50, y: 0 }]));

// ---------------------------------------------------------------- 2. 调线模式不影响尺寸标注
reset();
const dim = makeEdge('dim1', { x: 0, y: 0 }, { x: 100, y: 0 }, { isDimension: true });
cells.set('dim1', dim); allEdges.push(dim);
check('尺寸标注线拒绝插入拐点', api.addEdgeVertexAt(dim, { x: 50, y: 0 }), false);
check('尺寸标注线拐点数为 0', dim.getVertices().length, 0);
check('尺寸标注线拒绝清除拐点', api.clearEdgeVertices(dim), false);

// ---------------------------------------------------------------- 3. 删除拐点（按屏幕像素换算阈值）
reset();
let e2 = makeEdge('w2', { x: 0, y: 0 }, { x: 200, y: 0 });
cells.set('w2', e2); allEdges.push(e2);
api.addEdgeVertexAt(e2, { x: 100, y: 0 });
check('已有 1 个拐点', e2.getVertices().length, 1);
check('距离太远不删除', api.removeEdgeVertexNear(e2, { x: 160, y: 0 }), false);
check('仍在', e2.getVertices().length, 1);
check('命中附近可删除', api.removeEdgeVertexNear(e2, { x: 102, y: 1 }), true);
check('删除后拐点清空', e2.getVertices().length, 0);

// ---------------------------------------------------------------- 4. 清除拐点
reset();
let e3 = makeEdge('w3', { x: 0, y: 0 }, { x: 300, y: 0 });
cells.set('w3', e3); allEdges.push(e3);
api.addEdgeVertexAt(e3, { x: 50, y: 0 });
api.addEdgeVertexAt(e3, { x: 150, y: 0 });
check('已插入 2 个拐点', e3.getVertices().length, 2);
check('清除拐点返回 true', api.clearEdgeVertices('w3'), true);
check('清除后拐点全无', e3.getVertices().length, 0);

// ---------------------------------------------------------------- 5. 走线模式切换
// ★ Round 12：走线模式锁定为正交（用户需求：导线改变方向强制使用 T 节点 / 拐点，
//   不再有"导线自己弯"的自由折线）。任何入参（normal / free / 乱写）都归一到 manhattan。
reset();
let e4 = makeEdge('w4', { x: 0, y: 0 }, { x: 100, y: 0 });
allEdges.push(e4);
check('默认正交走线', api.getWireRoutingMode(), 'manhattan');
check('请求自由折线被锁定为正交', api.setWireRoutingMode('normal'), 'manhattan');
check('模式仍为正交', api.getWireRoutingMode(), 'manhattan');
check('导线 router 保持 manhattan', e4.getRouter().name, 'manhattan');
check('切回正交', api.setWireRoutingMode('manhattan'), 'manhattan');
check('导线 router 同步为 manhattan', e4.getRouter().name, 'manhattan');
check('router 参数保留 10px 步长', e4.getRouter().args.step, 10);
check('非法入参回退为正交', api.setWireRoutingMode('乱写'), 'manhattan');
check('"free" 同样锁定为正交', api.setWireRoutingMode('free'), 'manhattan');

// ---------------------------------------------------------------- 结果
console.log('导线走线验证结果');
console.log(`  通过 ${pass} / ${pass + fail}`);
if (fail) {
  console.log('\n失败明细:');
  failures.forEach(f => console.log(f));
  process.exit(1);
}
console.log('  全部通过 ✔');
