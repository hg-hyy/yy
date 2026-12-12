// 端子电位配色离线验证：抽取 8.Terminal.js 里真实的 "电位传播/着色" 代码块
// 与 1.graph.js 里真实的电位颜色表，套上仿真 X6 图模型，直接跑源码原文。
//
// 验证目标（对应用户需求 3 · Round 5 修订）：
//   三相 → L1 黄 / L2 绿 / L3 红 / PE 黄绿虚线
//   单相 → L 红 / N 黑 / PE 黄绿虚线
//   传播只穿过"纯连接件"，真实元件（断路器/接触器）必须阻断电位
//
// 用法： node verify-potential-colors.js [8.Terminal.js路径] [1.graph.js路径]
const fs = require('fs');
const path = require('path');

const JS_DIR = path.resolve(__dirname, '../../TestStudio/wwwroot/Electrical/js');
const TERMINAL_SRC = process.argv[2] || path.join(JS_DIR, '8.Terminal.js');
const GRAPH_SRC = process.argv[3] || path.join(JS_DIR, '1.graph.js');

// ---------------------------------------------------------------- 抽取真实源码
function slice(src, startMark, endMark, label) {
  const s = src.indexOf(startMark);
  const e = src.indexOf(endMark);
  if (s < 0 || e < 0 || e <= s) throw new Error(`无法在 ${label} 中定位代码块: ${startMark}`);
  return src.slice(s, e);
}

const graphSrc = fs.readFileSync(GRAPH_SRC, 'utf8');
const termSrc = fs.readFileSync(TERMINAL_SRC, 'utf8');

const colorTableCode = slice(
  graphSrc,
  'window.WIRE_DEFAULT_STROKE = ',
  '// 电位显示名（用于端子上的小标签）',
  '1.graph.js',
);

const engineCode = slice(
  termSrc,
  '// 允许电位穿过的"纯连接件"类型',
  '// 设置单个端子的电位类型',
  '8.Terminal.js',
);

// ---------------------------------------------------------------- 仿真图模型
const postToHost = () => { };

const nodes = new Map();
const edges = new Map();

function currentNode(id) { return nodes.get(id) || edges.get(id); }

function makeNode(id, symbolType, potential) {
  const cell = {
    id,
    shape: symbolType,
    isNode: () => true,
    isEdge: () => false,
    _attrs: {},
    getData() { return this._data; },
    setData(obj) { this._data = obj; },
    getAttrByPath(n) { return this._attrs[n]; },
    setAttrByPath(n, v) { this._attrs[n] = v; },
  };
  cell._data = { symbolType };
  if (potential) cell._data.potential = potential;
  nodes.set(id, cell);
  return cell;
}

function makeEdge(id, srcId, tgtId) {
  const cell = {
    id,
    isNode: () => false,
    isEdge: () => true,
    _attrs: {},
    // ★ 如实模拟 X6：模型上没有 addClass/removeClass（只在 CellView 上）。
    //   旧 stub 给模型挂了类方法，掩盖过 "edge.removeClass is not a
    //   function" 的真实崩溃 —— 严禁再加回来。
    getData() { return this._data; },
    setData(obj) { this._data = obj; },
    getSource: () => ({ cell: srcId }),
    getTarget: () => ({ cell: tgtId }),
    attr(p, v) { this._attrs[p] = v; },
  };
  cell._data = {};
  edges.set(id, cell);
  return cell;
}

// 视图 stub：setCellViewClass 实际操作的对象（挂在视图容器上）
const viewClasses = new Set();
const viewFor = (cell) => ({
  addClass(c) { viewClasses.add(cell.id + ":" + c); },
  removeClass(c) { viewClasses.delete(cell.id + ":" + c); },
});

const graph = {
  getNodes: () => Array.from(nodes.values()),
  getEdges: () => Array.from(edges.values()),
  getCellById: (id) => currentNode(id),
  findViewByCell: (cell) => (cell && (nodes.get(cell.id) === cell || edges.get(cell.id) === cell) ? viewFor(cell) : null),
};

// ---------------------------------------------------------------- 装配执行环境
const sandbox = {
  window: {}, graph, postToHost, console,
  Math, JSON, String, Object, Array, Map, Set, Number, isNaN, parseInt, parseFloat,
};
// 与 1.graph.js 同语义的助手（仿真环境不整文件加载 1.graph.js）：
// 类挂在视图 stub 上 —— 模型没有 addClass/removeClass。
sandbox.window.setCellViewClass = function (cell, className, on) {
  if (!cell || !className) return;
  const view = graph.findViewByCell(cell);
  if (!view) return;
  if (on) view.addClass(className);
  else view.removeClass(className);
};
const runner = new Function('window', 'graph', 'postToHost', 'console', `
  ${colorTableCode}
  ${engineCode}
  return { applyPotentialColors: window.applyPotentialColors, getPotentialStroke: window.getPotentialStroke,
           normalizePotential: window.normalizePotential, POTENTIAL_COLORS: window.POTENTIAL_COLORS,
           WIRE_DEFAULT_STROKE: window.WIRE_DEFAULT_STROKE };
`);
const api = runner(sandbox.window, graph, postToHost, console);

// ---------------------------------------------------------------- 断言工具
let pass = 0, fail = 0;
const failures = [];
function check(name, actual, expected) {
  if (actual === expected) { pass += 1; return; }
  fail += 1;
  failures.push(`  ✗ ${name}\n      期望 ${JSON.stringify(expected)}，实际 ${JSON.stringify(actual)}`);
}
function reset() { nodes.clear(); edges.clear(); viewClasses.clear(); }
function wireColor(edgeId) { return edges.get(edgeId)._attrs['line/stroke']; }
function wireDash(edgeId) { return edges.get(edgeId)._attrs['line/strokeDasharray']; }

// ---------------------------------------------------------------- 1. 颜色表本身
const C = api.POTENTIAL_COLORS;
check('L1 为黄（中国/EPLAN 惯用序）', C.L1.stroke, '#EAB308');
check('L2 为绿', C.L2.stroke, '#22C55E');
check('L3 为红', C.L3.stroke, '#EF4444');
check('PE 为黄绿', C.PE.stroke, '#A3E635');
check('PE 带虚线样式', C.PE.dash, '6,4');
check('L 为红', C.L.stroke, '#EF4444');
check('N 为蓝（黑色在深色画布上看不见，Round 6 需求 4 改蓝）', C.N.stroke, '#2563EB');
check('N 不再是深色电位（无需再补淡描边类）', C.N.dark, false);
check('未定义电位=默认蓝', C.NONE.stroke, api.WIRE_DEFAULT_STROKE);
check('默认蓝不是黄色（与 L1 区分）', api.WIRE_DEFAULT_STROKE === '#EAB308', false);

// ---------------------------------------------------------------- 2. 标准化
check('normalize 容忍中文"地"', api.normalizePotential('地'), 'PE');
check('normalize 容忍 GND', api.normalizePotential('gnd'), 'PE');
check('normalize 容忍"零线"', api.normalizePotential('零线'), 'N');
check('normalize 容忍"火线"', api.normalizePotential('火线'), 'L');
check('normalize 空值 → NONE', api.normalizePotential(''), 'NONE');

// ---------------------------------------------------------------- 3. 三相：一对一
reset();
makeNode('T1', 'Terminal', 'L1');
makeNode('T2', 'Terminal', 'L1');
makeEdge('w1', 'T1', 'T2');
api.applyPotentialColors(true);
check('三相 L1 → 导线黄', wireColor('w1'), '#EAB308');
check('L1 导线为实线（无虚线样式）', wireDash('w1') || null, null);

reset();
makeNode('A', 'Terminal', 'L2');
makeEdge('w1', 'A', 'A');
api.applyPotentialColors(true);
check('三相 L2 → 导线绿', wireColor('w1'), '#22C55E');

reset();
makeNode('A', 'Terminal', 'L3');
makeEdge('w1', 'A', 'A');
api.applyPotentialColors(true);
check('三相 L3 → 导线红', wireColor('w1'), '#EF4444');

// ---------------------------------------------------------------- 4. 单相
reset();
makeNode('A', 'Terminal', 'L');
makeEdge('w1', 'A', 'A');
api.applyPotentialColors(true);
check('单相 L → 导线红', wireColor('w1'), '#EF4444');

reset();
makeNode('A', 'Terminal', 'N');
makeEdge('w1', 'A', 'A');
api.applyPotentialColors(true);
check('单相 N → 导线蓝', wireColor('w1'), '#2563EB');
check('单相 N → 不再打深色可见性类名（蓝色本身可辨）', viewClasses.has('w1:wire-potential-dark'), false);

reset();
makeNode('A', 'Terminal', 'PE');
makeEdge('w1', 'A', 'A');
api.applyPotentialColors(true);
check('PE → 导线黄绿', wireColor('w1'), '#A3E635');
check('PE → 导线为黄绿**虚线**', wireDash('w1'), '6,4');

// ---------------------------------------------------------------- 5. 穿透纯连接件
reset();
makeNode('A', 'Terminal', 'L1');
makeNode('B', 'Terminal', '');       // 中间端子未定义电位
makeNode('C', 'Terminal', '');
makeEdge('w1', 'A', 'B');
makeEdge('w2', 'B', 'C');
api.applyPotentialColors(true);
check('电位穿透中间端子 w1', wireColor('w1'), '#EAB308');
check('电位穿透中间端子 w2', wireColor('w2'), '#EAB308');

reset();
makeNode('A', 'Terminal', 'PE');
makeNode('J', 'TNode', '');
makeNode('C', 'Terminal', '');
makeEdge('w1', 'A', 'J');
makeEdge('w2', 'J', 'C');
api.applyPotentialColors(true);
check('电位穿透 T 型汇合节点', wireColor('w2'), '#A3E635');

// ---------------------------------------------------------------- 6. 真实元件必须阻断
reset();
makeNode('A', 'Terminal', 'L1');
makeNode('QF1', 'CircuitBreaker', '');   // 断路器：两端不同电位
makeNode('B', 'Terminal', 'N');
makeEdge('w1', 'A', 'QF1');
makeEdge('w2', 'QF1', 'B');
api.applyPotentialColors(true);
check('断路器进线侧 = L1 黄', wireColor('w1'), '#EAB308');
check('断路器出线侧 = N 蓝（未被 L1 污染）', wireColor('w2'), '#2563EB');

reset();
makeNode('A', 'Terminal', 'L1');
makeNode('KM1', 'Contactor', '');
makeNode('B', 'Terminal', '');
makeEdge('w1', 'A', 'KM1');
makeEdge('w2', 'KM1', 'B');
api.applyPotentialColors(true);
check('接触器阻断：下游导线回落默认色', wireColor('w2'), api.WIRE_DEFAULT_STROKE);

// ---------------------------------------------------------------- 7. 冲突仲裁（PE 优先）
reset();
makeNode('A', 'Terminal', 'PE');
makeNode('B', 'Terminal', 'L1');
makeEdge('w1', 'A', 'B');
api.applyPotentialColors(true);
check('PE / L1 冲突 → PE 优先（黄绿）', wireColor('w1'), '#A3E635');

reset();
makeNode('A', 'Terminal', 'N');
makeNode('B', 'Terminal', 'L');
makeEdge('w1', 'A', 'B');
api.applyPotentialColors(true);
check('N / L 冲突 → N 优先（蓝）', wireColor('w1'), '#2563EB');

// ---------------------------------------------------------------- 8. 清除电位必须回落默认色
reset();
makeNode('A', 'Terminal', 'L1');
makeEdge('w1', 'A', 'A');
api.applyPotentialColors(true);
check('清空前 = 黄', wireColor('w1'), '#EAB308');
nodes.get('A')._data.potential = '';
api.applyPotentialColors(true);
check('清空电位后回落默认蓝', wireColor('w1'), api.WIRE_DEFAULT_STROKE);
check('清空后不再残留 potential 字段', 'potential' in edges.get('w1')._data, false);

// ---------------------------------------------------------------- 9. 标注线 / 跳线不参与着色
reset();
makeNode('A', 'Terminal', 'L1');
makeEdge('dim1', 'A', 'A');
edges.get('dim1')._data.isDimension = true;
makeEdge('jmp1', 'A', 'A');
edges.get('jmp1')._data.isTerminalJumper = true;
api.applyPotentialColors(true);
check('尺寸标注线不染色', wireColor('dim1'), undefined);
check('端子跳线桥不染色', wireColor('jmp1'), undefined);

// ---------------------------------------------------------------- 10. 端子本体按电位着色 + 可还原
reset();
makeNode('A', 'Terminal', 'L2');
makeNode('B', 'Terminal', '');
makeEdge('w1', 'A', 'B');
api.applyPotentialColors(true);
check('端子本体的 body 描边按电位着色', nodes.get('A')._attrs['body/stroke'], '#22C55E');
nodes.get('A')._data.potential = '';
api.applyPotentialColors(true);
check('清除电位后端子描边还原为 undefined（原始色）', nodes.get('A')._attrs['body/stroke'], undefined);

// ---------------------------------------------------------------- 11. 无电位时全图保持默认
reset();
makeNode('A', 'Component', '');
makeNode('B', 'Component', '');
makeEdge('w1', 'A', 'B');
const colored = api.applyPotentialColors(true);
check('无电位时着色导线数 = 0', colored, 0);
check('无电位时导线保持默认蓝', wireColor('w1'), api.WIRE_DEFAULT_STROKE);

// ---------------------------------------------------------------- 结果
console.log('电位配色验证结果');
console.log(`  通过 ${pass} / ${pass + fail}`);
if (fail) {
  console.log('\n失败明细:');
  failures.forEach(f => console.log(f));
  process.exit(1);
}
console.log('  全部通过 ✔');
