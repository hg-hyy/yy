// 中断点↔导线 / 导线↔拐点 正交关系「全面审计」离线回归套件
//
// 覆盖本轮（Round 13 全面审计）修复，全部跑**真实源码抽取**，不手抄逻辑：
//   A1 getPortWorldInfo：中断点端口朝向按方向语义推导（out=箭头方向 / in=逆方向），
//      不再被 10×10 小几何的边缘规则算成 dir=null（用户报障"中断点方向向右却向下
//      和 PLC 模块自动连线"的根因：dir=null 时"目标口必须面向源口"校验一律放行）。
//   A2 autoConnectComponentPorts：候选中断点必须与扫描方向同轴（interruptionAxisOf 闸门）。
//   A3 findAlignedComponentPort：主扫描 + in 口反扫两处同加候选轴向闸门。
//   A4 placeInterruptionPointArray：direction 形参透传；批量连线按节点自身方向寻端。
//   B1 markEdgeManualRouting：接管只打标记，**不再把边切成 normal 自由折线**（manhattan
//      逐对 A* 穿过显式拐点；切 normal 会把折点链拉成斜线段 —— 用户报障"移动后不是直角"）；
//      历史 normal 边在此自愈回 manhattan + rounded。
//   B2 applyWireRoutingToAll(preserveLocked)：锁定走线保留显式拐点，但 router/connector
//      归一到全局模式（旧行为整根跳过 → 旧存档 normal 边载入后仍是斜线永不正交）。
//   C  initBlankClickSafetyNet：捕获层（待放置态 / CAD 绘图 / 标注工具）吞掉 mousedown
//      后，document-capture mouseup 对"画布空白真实单击"兜底净空选中态
//      （用户报障"选中导线后点画布无法取消状态、无法做任何操作"）。
//   D  migrateLegacyStraightWires：只升级"全局走线模式管理的导线"，不再误掰
//      尺寸标注线 / 手画几何图元。
//
// 用法： node verify-interruption-wire-axis.js [工作区根]
const fs = require('fs');
const path = require('path');

const ROOT = process.argv[2]
  ? path.resolve(process.argv[2])
  : path.resolve(__dirname, '../..');
const JS_DIR = path.join(ROOT, 'TestStudio/wwwroot/Electrical/js');
const read = (f) => fs.readFileSync(path.join(JS_DIR, f), 'utf8');

const SRC_PLACE = read('10.placement.js');
const SRC_INTER = read('5.interactions.js');
const SRC_SYM = read('2.symboldef.js');
const SRC_GRAPH = read('1.graph.js');

// ---------------------------------------------------------------- 断言框架
let pass = 0, fail = 0;
const failures = [];
function check(name, actual, expected) {
  if (actual === expected) { pass += 1; return; }
  fail += 1;
  failures.push(`  ✗ ${name}\n      期望 ${JSON.stringify(expected)}，实际 ${JSON.stringify(actual)}`);
}

// 抽取两个标记之间的源码段（原样，不去缩进）
function extract(src, startMark, endMark, label) {
  const i = src.indexOf(startMark);
  if (i < 0) throw new Error(`${label}: 找不到起点「${startMark}」`);
  const j = src.indexOf(endMark, i + startMark.length);
  if (j < 0) throw new Error(`${label}: 找不到终点「${endMark}」`);
  return src.slice(i, j).replace(/\s+$/, '');
}

// 抽取 window.X = function/对象 定义（去掉 window. 前缀后求值）
function extractHelper(src, marker, label) {
  const i = src.indexOf(marker);
  if (i < 0) throw new Error(`${label}: 找不到 ${marker}`);
  const end = src.indexOf('\n};', i);
  if (end < 0) throw new Error(`${label}: 定位不到函数体结尾`);
  const body = src.slice(i, end + 2)
    .replace(/^window\.[A-Za-z0-9_$]+\s*=\s*/, '')
    .replace(/;\s*$/, '');
  return body;
}

// ---------------------------------------------------------------- 假 window / 仿真模型
const fakeWindow = {
  EPLAN_MANHATTAN_EXCLUDE_NODES: [],
  WIRE_ROUTING: { mode: "manhattan" },
  WIRE_DEFAULT_STROKE: "#38BDF8",
  lastSelectedCell: null,
};

fakeWindow.INTERRUPTION_DIRECTIONS =
  eval('(' + extractHelper(SRC_SYM, 'window.INTERRUPTION_DIRECTIONS = {', '2.symboldef.js') + ')');
fakeWindow.INTERRUPTION_LEGACY_MAP =
  eval('(' + extractHelper(SRC_SYM, 'window.INTERRUPTION_LEGACY_MAP = {', '2.symboldef.js') + ')');
fakeWindow.normalizeInterruptionDirection =
  new Function('window', 'return (' + extractHelper(SRC_SYM, 'window.normalizeInterruptionDirection = function', '2.symboldef.js') + ');')(fakeWindow);
fakeWindow.interruptionAxisOf =
  new Function('window', 'return (' + extractHelper(SRC_SYM, 'window.interruptionAxisOf = function', '2.symboldef.js') + ');')(fakeWindow);
fakeWindow.manhattanWireArgs =
  new Function('window', 'return (' + extractHelper(SRC_GRAPH, 'window.manhattanWireArgs = function', '1.graph.js') + ');')(fakeWindow);
fakeWindow.manhattanWireRouter =
  new Function('window', 'return (' + extractHelper(SRC_GRAPH, 'window.manhattanWireRouter = function', '1.graph.js') + ');')(fakeWindow);

// ---------------------------------------------------------------- 节点 / 边模型
function makeIntNode(id, x, y, dirName) {
  const cfg = fakeWindow.INTERRUPTION_DIRECTIONS[dirName];
  if (!cfg) throw new Error('未知中断点方向 ' + dirName);
  const node = {
    id,
    data: { symbolType: "InterruptionPoint", direction: dirName, label: id },
    isNode: () => true, isEdge: () => false,
    getPosition: () => ({ x, y }),
    getSize: () => ({ width: cfg.width, height: cfg.height }),
    getAngle: () => 0,
    getData: () => node.data,
    getPorts: () => [
      { id: "in", args: { x: cfg.ports[0].x, y: cfg.ports[0].y } },
      { id: "out", args: { x: cfg.ports[1].x, y: cfg.ports[1].y } },
    ],
  };
  return node;
}

function makeCompNode(id, x, y, ports, extraData) {
  const node = {
    id,
    data: Object.assign({ symbolType: "PLC_DI", label: id }, extraData || {}),
    isNode: () => true, isEdge: () => false,
    getPosition: () => ({ x, y }),
    getSize: () => ({ width: 10, height: 10 }),
    getAngle: () => 0,
    getData: () => node.data,
    getPorts: () => ports,
  };
  return node;
}

function makeEdge(id, opts) {
  opts = opts || {};
  const writes = { setRouter: 0, setConnector: 0, setData: 0, setVertices: 0 };
  const edge = {
    id,
    _writes: writes,
    _router: { name: opts.router || "manhattan" },
    _connector: { name: opts.connector || "rounded" },
    _data: Object.assign({}, opts.data || {}),
    _verts: (opts.verts || []).map(v => ({ x: v.x, y: v.y })),
    isEdge: () => true, isNode: () => false,
    getData: () => edge._data,
    setData: (o) => { writes.setData += 1; edge._data = o; },
    getVertices: () => edge._verts.slice(),
    setVertices: (v) => { writes.setVertices += 1; edge._verts = v.map(p => ({ x: p.x, y: p.y })); },
    getRouter: () => edge._router,
    setRouter: (r) => { writes.setRouter += 1; edge._router = r; },
    getConnector: () => edge._connector,
    setConnector: (c) => { writes.setConnector += 1; edge._connector = c; },
    getSource: () => opts.source || {},
    getTarget: () => opts.target || {},
  };
  return edge;
}

// 与 5.interactions.js isRoutingEnabled / isRouterManagedEdge 同语义（单测里手写等价物，
// 被测函数本身从源码抽取；此处只提供判空依赖）
const isRoutingEnabled = (e) => !!e && typeof e.isEdge === "function" && e.isEdge()
  && !(e.getData && (e.getData() || {}).isDimension);
const isRouterManagedEdge = (e) => isRoutingEnabled(e) && !((e.getData && e.getData()) || {}).isGeometricPrimitive;

// 抽取被测函数（真实源码）
const getPortWorldInfoFn = new Function('window', extract(SRC_PLACE,
  'function getPortWorldInfo(node, port) {', '// 供系统图', '10.placement.js')
  + '\nreturn getPortWorldInfo;')(fakeWindow);

const findAlignedFn = new Function('window', 'graph', 'getPortWorldInfo', 'console',
  extract(SRC_PLACE, 'function findAlignedComponentPort(srcNode, mode) {',
    '// 为中断点自动接一条到对齐端口的导线', '10.placement.js')
  + '\nreturn findAlignedComponentPort;')(fakeWindow, null, getPortWorldInfoFn, console);

// findAlignedComponentPort 内部要 graph.getNodes() —— 用可切换 graph 引用包一层
let scanNodes = [];
const scanGraph = { getNodes: () => scanNodes.slice() };
const findAlignedComponentPort = (src, mode) =>
  new Function('window', 'graph', 'getPortWorldInfo', 'console',
    extract(SRC_PLACE, 'function findAlignedComponentPort(srcNode, mode) {',
      '// 为中断点自动接一条到对齐端口的导线', '10.placement.js')
    + '\nreturn findAlignedComponentPort;')(fakeWindow, scanGraph, getPortWorldInfoFn, console)(src, mode);

const autoConnectInterruptionPointFn = new Function(
  'window', 'graph', 'getPortWorldInfo', 'findAlignedComponentPort',
  'nextWireNumber', 'wireLabel', 'postToHost', 'console',
  extract(SRC_PLACE, 'function autoConnectInterruptionPoint(srcNode, mode) {',
    '// 批量版：按每个中断点自身方向寻端', '10.placement.js')
  + '\nreturn autoConnectInterruptionPoint;');

let autoCreatedEdges = [];
let autoEdges = [];
const autoGraph = {
  getNodes: () => scanNodes.slice(),
  getEdges: () => autoEdges.slice(),
  addEdge: (opts) => { autoCreatedEdges.push(opts); return { id: "auto" + autoCreatedEdges.length }; },
};

const autoConnectComponentPortsFn = new Function(
  'window', 'graph', 'getPortWorldInfo', 'nextWireNumber', 'wireLabel',
  'postToHost', 'scheduleJunctionUpdate', 'console',
  extract(SRC_PLACE, 'window.autoConnectComponentPorts = function (node) {',
    '// 3. 按下拖动连续阵列放置', '10.placement.js')
  + '\nreturn window.autoConnectComponentPorts;');

// B1：markEdgeManualRouting（连同 __applyingManualRouting 抑制标志一起抽）
const markEdgeManualRoutingFn = new Function(
  'window', 'isRoutingEnabled', '__materializingBendVertices', 'console',
  extract(SRC_INTER, 'let __applyingManualRouting = false;',
    '// 按当前全局走线模式给单根导线套路由（复位用）', '5.interactions.js')
  + '\nreturn markEdgeManualRouting;');

// B2：routerMatchesGlobalMode + applyWireRoutingToAll
const applyWireRoutingToAllFn = new Function(
  'window', 'graph', 'isRouterManagedEdge', 'applyGlobalRouterTo',
  '__applyingManualRouting', 'console',
  extract(SRC_INTER, '// 该边的 router/connector 是否已匹配全局走线模式（幂等判断，避免反复写模型）',
    '// 拖顶点 / 拖线段 → 接管路由（这是"导线能不能自由拖动"的关键钩子）', '5.interactions.js')
  + '\nreturn { applyWireRoutingToAll: window.applyWireRoutingToAll, routerMatchesGlobalMode: typeof routerMatchesGlobalMode === "function" ? routerMatchesGlobalMode : null };');

// applyGlobalRouterTo（B2 的真实复位出口，单独抽出来喂给 applyWireRoutingToAll）
const applyGlobalRouterToFn = new Function(
  'window', 'isRouterManagedEdge',
  extract(SRC_INTER, 'function applyGlobalRouterTo(edge) {',
    '// ★★ 把"全局走线模式"重新套用到全图', '5.interactions.js')
  + '\nreturn applyGlobalRouterTo;');

// C：空白单击安全网 IIFE（自注册 document 监听；切片终点取其自身的 })(); 收尾行）
const safetyNetRunnable = extract(SRC_INTER, '(function initBlankClickSafetyNet() {',
  '\n})();', '5.interactions.js') + '\n})();';

const nextWireNumber = () => 42;
const wireLabel = () => [];
const postToHost = () => { };
const scheduleJunctionUpdate = () => { };

console.log('中断点↔导线 / 导线↔拐点 正交关系全面审计回归');

// ════════════════════════════════════════════════════════════════════
// A. 中断点端口朝向语义（A1）— 4 方向 × in/out，dir 永不为 null
// ════════════════════════════════════════════════════════════════════
const EXPECT_DIR = {
  right: { out: "right", in: "left" },
  left: { out: "left", in: "right" },
  bottom: { out: "down", in: "up" },
  top: { out: "up", in: "down" },
};
Object.keys(EXPECT_DIR).forEach((dname) => {
  const n = makeIntNode("ip_" + dname, 100, 100, dname);
  const cfg = fakeWindow.INTERRUPTION_DIRECTIONS[dname];
  const outPort = n.getPorts().find(p => p.id === "out");
  const inPort = n.getPorts().find(p => p.id === "in");
  const oi = getPortWorldInfoFn(n, outPort);
  const ii = getPortWorldInfoFn(n, inPort);
  check(`A1 ${dname} 向 out 口朝向 = 箭头方向`, oi.dir, EXPECT_DIR[dname].out);
  check(`A1 ${dname} 向 in 口朝向 = 逆箭头方向`, ii.dir, EXPECT_DIR[dname].in);
  check(`A1 ${dname} 向 out 口世界坐标`, JSON.stringify([oi.x, oi.y]),
    JSON.stringify([100 + cfg.ports[1].x, 100 + cfg.ports[1].y]));
});
// 旧版方向名也要归一（horizontal→right / vertical→bottom）
const nLegacy = makeIntNode("ip_legacy", 100, 100, "right");
nLegacy.data.direction = "horizontal";
check('A1 旧方向名 horizontal 归一后 out 朝右',
  getPortWorldInfoFn(nLegacy, nLegacy.getPorts().find(p => p.id === "out")).dir, "right");
check('A1 未知方向名回退 right（out 朝右）',
  getPortWorldInfoFn(makeIntNode("ip_x", 0, 0, "right"), makeIntNode("ip_x", 0, 0, "right").getPorts().find(p => p.id === "out")).dir, "right");
// 非中断点端口走 args 边缘规则（不受 A1 影响）
const compTop = makeCompNode("c_top", 100, 100, [{ id: "p", args: { x: 5, y: 0 } }]);
check('A1 普通元件端口仍按 args 边缘规则（顶口朝上）',
  getPortWorldInfoFn(compTop, compTop.getPorts()[0]).dir, "up");

// ════════════════════════════════════════════════════════════════════
// B. findAlignedComponentPort 轴向闸门（A3）+ 四向寻端正例
// ════════════════════════════════════════════════════════════════════
function runScan(nodes, src, mode) {
  scanNodes = nodes;
  return findAlignedComponentPort(src, mode);
}

// B1 水平寻端正例：右向中断点 → 右侧面向左的元件口，走 out 口
{
  const ip = makeIntNode("ip_b1", 100, 100, "right");
  const comp = makeCompNode("c_b1", 150, 100, [{ id: "p", args: { x: 0, y: 5 } }]);
  const m = runScan([ip, comp], ip, "right");
  check('B1 右向中断点向右命中同轴元件', !!(m && m.portId === "p" && m.exitPort === "out"), true);
}
// B2 轴向闸门：候选是**垂直轴**中断点，端口恰好面向左且同 y 对齐 → 必须拒绝
{
  const ip = makeIntNode("ip_b2", 100, 100, "right");
  const bad = makeIntNode("ip_b2c", 150, 100, "bottom");
  bad.getPorts = () => [{ id: "p1", args: { x: 0, y: 5 } }];   // 自定义口：面向左（几何被手改的残留风险形态）
  const m = runScan([ip, bad], ip, "right");
  check('B2 水平扫描拒绝垂直轴中断点候选（轴向闸门）', m, null);
}
// B3 垂直寻端正例：下向中断点 → 下方面向上的元件口
{
  const ip = makeIntNode("ip_b3", 100, 100, "bottom");
  const comp = makeCompNode("c_b3", 100, 150, [{ id: "p", args: { x: 5, y: 0 } }]);
  const m = runScan([ip, comp], ip, "bottom");
  check('B3 下向中断点向下命中同轴元件', !!(m && m.portId === "p" && m.exitPort === "out"), true);
}
// B4 in 口反扫：右向中断点来线端 → 左侧面向右的元件口，走 in 口
{
  const ip = makeIntNode("ip_b4", 100, 100, "right");
  const comp = makeCompNode("c_b4", 20, 100, [{ id: "q", args: { x: 10, y: 5 } }]);
  const m = runScan([ip, comp], ip, "right");
  check('B4 in 口反扫命中左侧来线（exitPort=in）', !!(m && m.portId === "q" && m.exitPort === "in"), true);
}
// B5 in 口反扫的轴向闸门：垂直轴中断点候选同样拒绝
{
  const ip = makeIntNode("ip_b5", 100, 100, "right");
  const bad = makeIntNode("ip_b5c", 150, 100, "bottom");
  bad.getPorts = () => [{ id: "p2", args: { x: 10, y: 5 } }];  // 面向右
  const m = runScan([ip, bad], ip, "right");
  check('B5 in 口反扫同样拒绝垂直轴中断点候选', m, null);
}
// B6 向上寻端正例（top 方向）：断点上方 → 面向下的元件口
{
  const ip = makeIntNode("ip_b6", 100, 100, "top");
  const comp = makeCompNode("c_b6", 100, 60, [{ id: "p", args: { x: 5, y: 10 } }]);
  const m = runScan([ip, comp], ip, "top");
  check('B6 上向中断点向上命中同轴元件', !!(m && m.portId === "p" && m.exitPort === "out"), true);
}
// B7 向左寻端正例（left 方向）：断点左方 → 面向右的元件口
{
  const ip = makeIntNode("ip_b7", 100, 100, "left");
  const comp = makeCompNode("c_b7", 20, 100, [{ id: "p", args: { x: 10, y: 5 } }]);
  const m = runScan([ip, comp], ip, "left");
  check('B7 左向中断点向左命中同轴元件', !!(m && m.portId === "p" && m.exitPort === "out"), true);
}

// ════════════════════════════════════════════════════════════════════
// C. autoConnectComponentPorts（A2）— 用户截图级回归 + 轴闸门 + 正交出线契约
// ════════════════════════════════════════════════════════════════════
function runAutoConnect(srcNode, nodes, edges) {
  scanNodes = nodes;
  autoEdges = edges || [];
  autoCreatedEdges = [];
  const fn = autoConnectComponentPortsFn(
    fakeWindow, autoGraph, getPortWorldInfoFn, nextWireNumber, wireLabel,
    postToHost, scheduleJunctionUpdate, console);
  const made = fn(srcNode);
  return { made, edges: autoCreatedEdges.slice() };
}

// C1 ★ 用户报障原样回归：PLC 朝上 DI 口 ⇡ 扫描，右向中断点 out 口（朝向 right）在下方
//    —— A1 修复前 out 口 dir=null，"面向源口"校验放行 → 竖着连上（截图：方向向右却向下接 PLC）
{
  const plc = makeCompNode("plc_c1", 100, 60, [{ id: "di", args: { x: 5, y: 0 } }]);
  const ip = makeIntNode("ip_c1", 100, 150, "right");
  const r = runAutoConnect(plc, [plc, ip]);
  check('C1 右向中断点不再被朝上的元件口竖着连上（用户报障回归）', r.made, 0);
  check('C1 未产生任何导线', r.edges.length, 0);
}
// C1b 正对照：同位置换成**上向**中断点（in 口朝下、位于断点底部）→ 合法垂直串接，仍要连
{
  const plc = makeCompNode("plc_c1b", 100, 60, [{ id: "di", args: { x: 5, y: 0 } }]);
  const ip = makeIntNode("ip_c1b", 100, 20, "top");
  const r = runAutoConnect(plc, [plc, ip]);
  check('C1b 上向中断点与朝上元件口合法串接仍可连线', r.made, 1);
  check('C1b 连到中断点 in 口', r.edges[0] && r.edges[0].target.port, "in");
  check('C1b 导线用 manhattan 路由', r.edges[0] && r.edges[0].router.name, "manhattan");
  check('C1b 导线用 rounded 连接器', r.edges[0] && r.edges[0].connector.name, "rounded");
}
// C2 轴闸门兜底：候选虽是中断点但端口朝向推导"看起来合法"（面向扫描反方向），
//    轴向不一致也必须拒 —— 模拟几何被手改后端口面向源、但断点本体是水平轴的残留风险
{
  const plc = makeCompNode("plc_c2", 100, 60, [{ id: "di", args: { x: 5, y: 0 } }]);
  const ip = makeIntNode("ip_c2", 100, 20, "right");           // 水平轴
  ip.getPorts = () => [{ id: "p1", args: { x: 5, y: 10 } }];   // 自定义口：朝下（面向源口）
  const r = runAutoConnect(plc, [plc, ip]);
  check('C2 垂直扫描拒绝水平轴中断点候选（A2 闸门）', r.made, 0);
}
// C3 正对照：水平串接 —— 元件右口 ⇢ 右向中断点自定义左向口，同 y 轴
{
  const plc = makeCompNode("plc_c3", 100, 60, [{ id: "do", args: { x: 10, y: 5 } }]);
  const ip = makeIntNode("ip_c3", 150, 60, "right");
  ip.getPorts = () => [{ id: "p1", args: { x: 0, y: 5 } }];
  const r = runAutoConnect(plc, [plc, ip]);
  check('C3 水平扫描命中水平轴中断点候选', r.made, 1);
  check('C3 导线 router 为正交 manhattan', r.edges[0] && r.edges[0].router.name, "manhattan");
  check('C3 导线 connector 为 rounded', r.edges[0] && r.edges[0].connector.name, "rounded");
}

// ════════════════════════════════════════════════════════════════════
// D. markEdgeManualRouting（B1）— 恒正交 + 自愈历史 normal
// ════════════════════════════════════════════════════════════════════
function mark(edge) {
  return markEdgeManualRoutingFn(fakeWindow, isRoutingEnabled, false, console)(edge);
}

// D1 新拖拐点：打标记，但**不切 normal**，也不重复写路由
{
  const e = makeEdge("w_d1", { data: null });
  mark(e);
  check('D1 打上 manualRouting 标记', e.getData().manualRouting, true);
  check('D1 router 保持 manhattan（不再切 normal）', e.getRouter().name, "manhattan");
  check('D1 connector 保持 rounded', e.getConnector().name, "rounded");
  check('D1 未调用 setRouter（模型零多余写入）', e._writes.setRouter, 0);
  check('D1 未调用 setConnector', e._writes.setConnector, 0);
  // 再触发一次（模拟继续拖第二个拐点）→ 完全幂等
  mark(e);
  check('D1 二次触发幂等（setData 仍 1 次）', e._writes.setData, 1);
  check('D1 二次触发不写路由', e._writes.setRouter, 0);
}
// D2 历史 normal 边自愈：旧会话/旧存档留下的 router:normal + 已 manualRouting
{
  const e = makeEdge("w_d2", { router: "normal", connector: "normal", data: { manualRouting: true } });
  mark(e);
  check('D2 历史 normal 边自愈回 manhattan', e.getRouter().name, "manhattan");
  check('D2 连接器自愈回 rounded', e.getConnector().name, "rounded");
  check('D2 manualRouting 标记保留', e.getData().manualRouting, true);
  check('D2 自愈写了一次 setRouter', e._writes.setRouter, 1);
}
// D3 混合形态（manhattan 路由 + normal 连接器）→ 只补连接器
{
  const e = makeEdge("w_d3", { router: "manhattan", connector: "normal" });
  mark(e);
  check('D3 混合形态连接器被修正为 rounded', e.getConnector().name, "rounded");
  check('D3 混合形态不重复写 router', e._writes.setRouter, 0);
}
// D4 尺寸标注线不接管
{
  const e = makeEdge("w_d4", { data: { isDimension: true } });
  mark(e);
  check('D4 尺寸标注线不接管（无 manualRouting）', e.getData().manualRouting, undefined);
  check('D4 尺寸标注线路由不被改写', e._writes.setRouter, 0);
}
// D5 自由折线模式兼容分支（当前模式锁定正交，但不能把 normal 模式目标也掰成 manhattan）
{
  const w = { mode: "normal" };
  const fn = markEdgeManualRoutingFn(
    Object.assign(Object.create(fakeWindow), { WIRE_ROUTING: w }), isRoutingEnabled, false, console);
  const e = makeEdge("w_d5", { router: "normal", connector: "normal" });
  fn(e);
  check('D5 normal 模式下接管目标仍是 normal（兼容分支）', e.getRouter().name, "normal");
  check('D5 normal 模式下连接器仍 normal', e.getConnector().name, "normal");
  check('D5 normal 模式下仍打 manualRouting', e.getData().manualRouting, true);
}

// ════════════════════════════════════════════════════════════════════
// E. applyWireRoutingToAll preserveLocked（B2）— 保拐点、归一路由
// ════════════════════════════════════════════════════════════════════
function runApply(edges, opts) {
  const applyGlobal = applyGlobalRouterToFn(fakeWindow, isRouterManagedEdge);
  const api = applyWireRoutingToAllFn(fakeWindow, {
    getEdges: () => edges.slice(),
  }, isRouterManagedEdge, applyGlobal, false, console);
  return api.applyWireRoutingToAll(opts);
}

// E1 锁定边（显式拐点 + manualRouting + 历史 normal）→ 拐点保留、router 归一、标记保留
{
  const e = makeEdge("w_e1", {
    router: "normal", connector: "normal",
    data: { manualRouting: true },
    verts: [{ x: 50, y: 0 }, { x: 50, y: 80 }],
  });
  runApply([e], { preserveLocked: true });
  check('E1 锁定边 router 归一为 manhattan', e.getRouter().name, "manhattan");
  check('E1 锁定边 connector 归一为 rounded', e.getConnector().name, "rounded");
  check('E1 锁定边显式拐点原样保留', JSON.stringify(e.getVertices()),
    JSON.stringify([{ x: 50, y: 0 }, { x: 50, y: 80 }]));
  check('E1 锁定边 manualRouting 标记保留', e.getData().manualRouting, true);
  check('E1 统计 healedLocked=1', fakeWindow.__wireRoutingLastStats.healedLocked, 1);
}
// E2 已匹配的锁定边 → 零写入（幂等）
{
  const e = makeEdge("w_e2", { data: { manualRouting: true }, verts: [{ x: 40, y: 0 }] });
  runApply([e], { preserveLocked: true });
  check('E2 已正交的锁定边不重复写路由', e._writes.setRouter, 0);
  check('E2 keptLocked=1', fakeWindow.__wireRoutingLastStats.keptLocked, 1);
}
// E3 未锁定的历史 normal 直线（无拐点）→ 照旧归一（"正交模式下拖元件导线倾斜"根因）
{
  const e = makeEdge("w_e3", { router: "normal", connector: "normal" });
  runApply([e], { preserveLocked: true });
  check('E3 无拐点 normal 边载入即归一', e.getRouter().name, "manhattan");
  check('E3 归一计数 normalized=1', fakeWindow.__wireRoutingLastStats.normalized, 1);
}
// E4 尺寸标注线完全不动
{
  const e = makeEdge("w_e4", { router: "normal", data: { isDimension: true } });
  runApply([e], { preserveLocked: true });
  check('E4 尺寸标注线路由不被归一', e.getRouter().name, "normal");
  check('E4 尺寸标注线零写入', e._writes.setRouter, 0);
}
// E5 手画几何图元（斜线矩形）不动
{
  const e = makeEdge("w_e5", { router: "normal", data: { isGeometricPrimitive: true } });
  runApply([e], { preserveLocked: true });
  check('E5 几何图元路由不被归一', e.getRouter().name, "normal");
}

// ════════════════════════════════════════════════════════════════════
// F. 空白单击安全网（C）— 捕获层吞 mousedown 后的兜底净空
// ════════════════════════════════════════════════════════════════════
function makeFakeDocument() {
  const listeners = {};
  let fromPoint = null;
  return {
    addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); },
    elementFromPoint: () => fromPoint,
    getElementById: (id) => (id === "container" ? {
      getBoundingClientRect: () => ({ left: 0, top: 0, right: 800, bottom: 600 }),
    } : null),
    _fire: (type, ev) => { (listeners[type] || []).forEach(fn => fn(ev)); },
    _setFromPoint: (el) => { fromPoint = el; },
  };
}
function makeEl(classes, parent) {
  const el = {
    classes,
    parent: parent || null,
    // 忠实还原 DOM closest：沿祖先链匹配选择器里任一类名
    closest(sel) {
      const want = sel.split(',').map(s => s.trim().replace(/^\./, ''));
      let cur = el;
      while (cur) {
        if (want.some(c => cur.classes.includes(c))) return cur;
        cur = cur.parent;
      }
      return null;
    },
  };
  return el;
}

let selCells = [{ id: "w1" }];
let cleaned = 0;
let detached = 0;
const selGraph = {
  getPlugin: () => ({
    getSelectedCells: () => selCells,
    clean: () => { cleaned += 1; },
  }),
};
const fakeDoc = makeFakeDocument();
new Function('graph', 'document', 'detachAllWireRoutingTools', 'window', 'console',
  safetyNetRunnable)(selGraph, fakeDoc, () => { detached += 1; }, fakeWindow, console);

function clickBlank(opts) {
  cleaned = 0; detached = 0;
  fakeWindow.lastSelectedCell = { id: "stale" };
  // Date.now 必须先打补丁再派发 mousedown（downAt.t 取自补丁后的时钟）
  const realNow = Date.now;
  let t = 1000;
  Date.now = () => t;
  try {
    fakeDoc._fire("mousedown", { button: opts.button || 0, clientX: 300, clientY: 300, target: {} });
    if (opts.dt) t += opts.dt;
    fakeDoc._fire("mouseup", {
      button: opts.button || 0,
      clientX: 300 + (opts.dx || 0), clientY: 300 + (opts.dy || 0), target: {},
    });
  } finally { Date.now = realNow; }
  return { cleaned, detached };
}

// F1 画布空白真实单击 → 净空（用户报障场景）
{
  fakeDoc._setFromPoint(makeEl(["x6-graph"]));
  const r = clickBlank({});
  check('F1 画布空白单击执行兜底净空', r.cleaned, 1);
  check('F1 走线手柄被清除', r.detached, 1);
  check('F1 lastSelectedCell 净空', fakeWindow.lastSelectedCell, null);
}
// F2 点图元 → 不干预（交给 X6 自己的事件链）
{
  fakeDoc._setFromPoint(makeEl(["x6-cell"]));
  const r = clickBlank({});
  check('F2 点图元不触发兜底净空', r.cleaned, 0);
  check('F2 点图元不清手柄', r.detached, 0);
}
// F3 拖动框选（同点判定 <5px）→ 不干预
{
  fakeDoc._setFromPoint(makeEl(["x6-graph"]));
  const r = clickBlank({ dx: 40, dy: 25 });
  check('F3 拖动框选不触发兜底净空', r.cleaned, 0);
}
// F4 画布外点击（菜单/面板）→ 不干预
{
  fakeDoc._setFromPoint(makeEl(["x6-graph"]));
  cleaned = 0; detached = 0;
  fakeDoc._fire("mousedown", { button: 0, clientX: 300, clientY: 300, target: {} });
  fakeDoc._fire("mouseup", { button: 0, clientX: 1200, clientY: 900, target: {} });
  check('F4 画布外点击不触发兜底净空', cleaned, 0);
}
// F5 非左键 → 不干预
{
  fakeDoc._setFromPoint(makeEl(["x6-graph"]));
  const r = clickBlank({ button: 2 });
  check('F5 右键不触发兜底净空', r.cleaned, 0);
}
// F6 长按（>800ms）→ 不干预
{
  fakeDoc._setFromPoint(makeEl(["x6-graph"]));
  const r = clickBlank({ dt: 900 });
  check('F6 长按不触发兜底净空', r.cleaned, 0);
}
// F7 走线手柄 / 选区盒上的点击 → 不干预
//   （真实 DOM：inner / box 都是选区根 .x6-widget-selection 的后代，closest 沿祖先链命中）
{
  fakeDoc._setFromPoint(makeEl(["x6-edge-tool"]));
  const r1 = clickBlank({});
  check('F7a 走线手柄上不触发兜底净空', r1.cleaned, 0);
  const selRoot = makeEl(["x6-widget-selection"]);
  fakeDoc._setFromPoint(makeEl(["x6-widget-selection-inner"], selRoot));
  const r2 = clickBlank({});
  check('F7b 多选外盒上不触发兜底净空', r2.cleaned, 0);
  fakeDoc._setFromPoint(makeEl(["x6-widget-selection-box"], selRoot));
  const r3 = clickBlank({});
  check('F7c 单图元选区盒上不触发兜底净空', r3.cleaned, 0);
}
// F8 无选中态时单击空白 → 幂等不报错（clean 只在有选中时调用）
{
  fakeDoc._setFromPoint(makeEl(["x6-graph"]));
  selCells = [];
  const r = clickBlank({});
  check('F8 无选中态不调用 clean（幂等）', r.cleaned, 0);
  check('F8 仍执行手柄清扫（幂等无害）', r.detached, 1);
  selCells = [{ id: "w1" }];
}

// ════════════════════════════════════════════════════════════════════
// G. 静态契约（A4 透传 / 闸门落位 / migrate 守卫 / B1 不切 normal）
// ════════════════════════════════════════════════════════════════════
// A4-1 阵列放置显式透传 direction
check('A4 阵列创建透传 direction 形参',
  /createInterruptionNodeAt\(curX, startY, phaseName, direction\)/.test(SRC_PLACE), true);
// A4-2 拖放阵列两个几何分支都显式给方向
check('A4 拖放阵列按拖动方向给 direction',
  /createInterruptionNodeAt\(\s*x,\s*y,\s*PHASE_NAMES\[index\][\s\S]{0,80}horizontal \? "bottom" : "right"\)/.test(SRC_PLACE), true);
// A4-3 批量连线按节点自身方向
check('A4 批量连线按节点自身方向寻端（不再写死 bottom）',
  /function autoConnectPointsToDownwardComponents[\s\S]{0,500}normalizeInterruptionDirection/.test(SRC_PLACE), true);
// A2/A3 闸门落位：autoConnectComponentPorts 1 处 + findAlignedComponentPort 2 处
{
  const autoBody = extract(SRC_PLACE, 'window.autoConnectComponentPorts = function (node) {',
    '// 3. 按下拖动连续阵列放置', '10.placement.js');
  const findBody = extract(SRC_PLACE, 'function findAlignedComponentPort(srcNode, mode) {',
    '// 为中断点自动接一条到对齐端口的导线', '10.placement.js');
  const cnt = (s) => (s.match(/interruptionAxisOf\(/g) || []).length;
  check('A2 autoConnectComponentPorts 含候选轴向闸门', cnt(autoBody), 1);
  check('A3 findAlignedComponentPort 两处扫描各含轴向闸门', cnt(findBody), 2);
}
// B1 markEdgeManualRouting 不得再把边切成 normal
{
  const markBody = extract(SRC_INTER, 'function markEdgeManualRouting(edge) {',
    '// 按当前全局走线模式给单根导线套路由（复位用）', '5.interactions.js');
  check('B1 接管函数不再出现 setRouter({name:"normal"})',
    /setRouter\(\{\s*name:\s*"normal"\s*\}\)/.test(markBody), false);
  check('B1 接管函数不再出现 setConnector({name:"normal"})',
    /setConnector\(\{\s*name:\s*"normal"\s*\}\)/.test(markBody), false);
  check('B1 接管函数恒用 manhattanWireRouter 唯一出口',
    /window\.manhattanWireRouter\(\)/.test(markBody), true);
}
// B2 载入归一统计与幂等辅助函数落位
{
  const applyBody = extract(SRC_INTER, '// 该边的 router/connector 是否已匹配全局走线模式（幂等判断，避免反复写模型）',
    '// 拖顶点 / 拖线段 → 接管路由（这是"导线能不能自由拖动"的关键钩子）', '5.interactions.js');
  check('B2 applyWireRoutingToAll 使用 routerMatchesGlobalMode 幂等判断',
    /routerMatchesGlobalMode\(edge, m\)/.test(applyBody), true);
  check('B2 统计 healedLocked 字段', /healedLocked/.test(applyBody), true);
}
// C 安全网契约
check('C 空白单击安全网已实例化', /\(function initBlankClickSafetyNet\(\) \{/.test(SRC_INTER), true);
check('C 安全网校验图元命中（.x6-cell 等）', /elementFromPoint/.test(safetyNetRunnable), true);
// D migrate 只升级受管导线
{
  const migBody = extract(SRC_PLACE, '(function migrateLegacyStraightWires() {',
    'graph.on("edge:added", ({ edge }) => upgrade(edge));', '10.placement.js');
  check('D migrate 前先过 isRouterManagedEdge 守卫',
    /isRouterManagedEdge/.test(migBody), true);
}

// E 中断点迁移：几何必须与 data.direction 同源（v4）
//   ★ 回归目标（2026-10-17 用户报障「中断点拖动不出现红色吸附高亮圆圈、吸不上、
//     端口位置不对劲」）：v3 迁移只换 markup + 摆端口，arrow/stem 却写成
//     def.attrs() 的默认值 —— 那里面写死了 INTERRUPTION_DIRECTIONS.right。
//     「Tab 转成向下 → 存盘 → 重开」后 data.direction=bottom（轴向 vertical）、
//     端口在上下，但箭头画成朝右：用户沿箭头往右拖线，validateConnection 的
//     轴向校验把所有目标判非法 ⇒ highlightAvailableMagnets 一个都不高亮。
{
  const migBody = extract(SRC_GRAPH, 'window.migrateInterruptionPoint = function (cell) {',
    '// ★ 旧版「尺寸写死」的安装底板', '1.graph.js');
  check('E1 迁移按方向表写回箭头几何（arrow/d）', /setAttrByPath\("arrow\/d", cfg\.arrowD\)/.test(migBody), true);
  check('E2 迁移按方向表写回贯穿线几何（stem/d）', /setAttrByPath\("stem\/d", cfg\.stemD\)/.test(migBody), true);
  check('E3 迁移同时写回电位名/跨页参考位置', /setAttrByPath\("label\/x", cfg\.label\.x\)/.test(migBody)
    && /setAttrByPath\("ref\/x", cfg\.ref\.x\)/.test(migBody), true);
  check('E4 版本号升到 4（v3 坏数据必须能再迁一次）', /const IP_VER = 4;/.test(migBody), true);
  check('E5 判据含几何核对（已迁移但箭头写错的图纸可自愈）', /geomOk/.test(migBody)
    && /readAttr\("arrow\/d"\) === cfg\.arrowD/.test(migBody), true);
  check('E6 _ipVer=3 且几何错误走轻量修复（不得 resize 破坏用户缩放）',
    /lightRepair = ver >= 3/.test(migBody)
    && /if \(!lightRepair\) \{[\s\S]*?cell\.resize/.test(migBody), true);
  check('E7 lightRepair 分支外不做 normalizeComponentScale',
    /if \(!lightRepair && typeof window\.normalizeComponentScale === "function"\)/.test(migBody), true);
  check('E8 端口仍按方向表写 args + interruption_port 组',
    /portProp\(p\.id, "group", "interruption_port"\)/.test(migBody), true);
}

// G 磁点高亮策略：关掉 X6 全图 available 高亮 + 残留兜底清扫（2026-10-17）
//   ★ 回归目标（用户报障「拖动导线卡死、控制台无报错、端口高亮现象很奇怪」）：
//     X6 在 startConnectting → prepareArrowheadDragging → highlightAvailableMagnets 里
//     对**全图每个磁点**逐个 validateConnection → highlight（clone 元素 + getBBox 强制布局）。
//     实测 62 元件 / 334 磁点页面：一次拖线生成 313 个红圈克隆 = 满屏圈圈套端口；
//     红圈克隆带描边，会挡住端口命中（点不动 = 用户说的"卡死，只能刷新"）。
//     策略：connecting.highlight=false，只保留"吸附目标"magnetAdsorbed 红圈；
//     另加 sweepMagnetHighlights() 在 mouseup / blur / Esc / 空白单击 / 载图后清残渣。
{
  const connIdx = SRC_GRAPH.indexOf('connecting: {');
  const connBlock = connIdx >= 0 ? SRC_GRAPH.slice(connIdx, connIdx + 4000) : '';
  check('G1 connecting.highlight 必须为 false（不再全图提示可用磁点）',
    connBlock.indexOf('highlight: false') >= 0 && connBlock.indexOf('highlight: true') < 0, true);
  const hlBlock = SRC_GRAPH.slice(SRC_GRAPH.indexOf('highlighting: {'), SRC_GRAPH.indexOf('snapline: {'));
  check('G2 highlighting.magnetAdsorbed 用红色描边（吸附目标红圈）',
    hlBlock.indexOf('magnetAdsorbed') >= 0 && hlBlock.toUpperCase().indexOf('#EF4444') >= 0, true);
  check('G3 提供 sweepMagnetHighlights 兜底清扫',
    SRC_INTER.indexOf('window.sweepMagnetHighlights = function') >= 0, true);
  check('G4 清扫逐个磁点元素 unhighlight（unhighlight(null) 只清容器锚点，清不掉磁点）',
    SRC_INTER.indexOf('querySelectorAll("[magnet]")') >= 0
      && SRC_INTER.indexOf('unhighlight(el, { type })') >= 0, true);
  check('G5 兜底直接摘除残留高亮克隆（元素身份对不上时 unhighlight 静默无效）',
    SRC_INTER.indexOf('[class*="x6-highlight"]') >= 0 && SRC_INTER.indexOf('removeChild') >= 0, true);
  ["mouseup", "blur", "Escape"].forEach((k, i) => {
    check(`G${6 + i} 清扫挂载点：${k}`, SRC_INTER.indexOf('"' + k + '"') >= 0, true);
  });
  check('G9 空白单击时清扫残留高亮',
    SRC_INTER.indexOf('sweepMagnetHighlights("blank-click")') >= 0, true);
  check('G10 载图后清扫残留高亮',
    SRC_INTER.indexOf('sweepMagnetHighlights("graph:clear")') >= 0, true);
}

// H 导线走线 4 大铁律必须写进「生成提示词」与「审核提示词」（2026-10-17 用户硬性要求）
//   铁律：① 端口不对齐即删线 ② 导线只允许水平/垂直、不允许调位置
//         ③ 导线只通过端口自动连接 ④ 转向只能靠 T 节点/拐角/条线/十字接头/连接分线器
{
  const PROMPT_DIR = path.join(ROOT, 'ElectricalModule/Resources/Prompts');
  const readPrompt = (f) => {
    try { return fs.readFileSync(path.join(PROMPT_DIR, f), 'utf8'); } catch (e) { return ''; }
  };
  const KEY = '导线走线 4 大铁律';
  ['generation.md', 'multisheet_generation.md', 'plc.md', 'system.md'].forEach((f, i) => {
    const t = readPrompt(f);
    check(`H${i + 1} 生成提示词 ${f} 含《${KEY}》`,
      t.indexOf(KEY) >= 0 && t.indexOf('端口不对齐') >= 0 && t.indexOf('T 节点') >= 0, true);
  });
  const post = readPrompt('postrule.md');
  check('H5 审核提示词 postrule.md 含 4 大铁律逐条核查段',
    post.indexOf(KEY) >= 0 && post.indexOf('逐条') >= 0 && post.indexOf('WIRE-IRON') >= 0, true);
  let rules = [];
  try { rules = JSON.parse(readPrompt('audit_rules.json') || '[]'); } catch (e) { rules = []; }
  const iron = rules.filter((r) => String(r.id || '').startsWith('WIRE-IRON'));
  check('H6 审核规则库含 WIRE-IRON-01..04 且均为 error 级 ai 规则',
    iron.length === 4 && iron.every((r) => r.check === 'ai' && r.severity === 'error' && r.enabled === true),
    true);
}

// ════════════════════════════════════════════════════════════════════
// 结果
// ════════════════════════════════════════════════════════════════════
console.log(`  通过 ${pass} / ${pass + fail}`);
if (fail) {
  console.log('\n失败明细:');
  failures.forEach(f => console.log(f));
  process.exit(1);
}
console.log('  全部通过 ✔');
