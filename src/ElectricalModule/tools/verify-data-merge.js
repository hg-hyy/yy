// "数据写回"回归验证。
//
// 背景：X6 的 cell.setData(obj) 是**整体替换**而不是合并。
// 历史缺陷：cell.setData({ direction: nextDir }) / cell.setData({ label: x })
// 会把 symbolType / attributes / strip / number / potential / baseWidth 一次性抹掉，
// 表现为：按 Tab 旋转端子后端子"失去身份"、电位配色失效、位号改一次元件就废掉。
//
// 本脚本做两件事：
//   1) 静态断言：这些"只改几个字段"的地方已经不再使用整体替换写法；
//   2) 功能验证：直接跑 window.mergeCellData 源码，确认合并语义正确。
//
// 用法： node verify-data-merge.js [js目录]
const fs = require('fs');
const path = require('path');

const JS_DIR = process.argv[2] ||
  path.resolve(__dirname, '../../TestStudio/wwwroot/Electrical/js');

let pass = 0, fail = 0;
const failures = [];
function check(name, actual, expected) {
  if (actual === expected) { pass += 1; return; }
  fail += 1;
  failures.push(`  ✗ ${name}\n      期望 ${JSON.stringify(expected)}，实际 ${JSON.stringify(actual)}`);
}

function read(f) { return fs.readFileSync(path.join(JS_DIR, f), 'utf8'); }

// ---------------------------------------------------------------- 1. 静态断言
const files = ['1.graph.js', '2.symboldef.js', '5.interactions.js', '6.junctions.js', '7.bridge.js', '8.Terminal.js', '9.plc.js'];

// 逐个文件扫描"整体替换"写法：setData({ ... }) 里既没有展开原 data、也不是单个已合并变量
const offenders = [];
files.forEach(f => {
  const src = read(f);
  const re = /\.setData\(\s*\{([^}]*)\}\s*\)/g;
  let m;
  while ((m = re.exec(src)) !== null) {
    const body = m[1];
    // 允许：展开了原数据（...getData() / ...curData / ...data ...）
    if (/\.\.\./.test(body)) continue;
    // 允许：注释行
    const lineStart = src.lastIndexOf('\n', m.index) + 1;
    const line = src.slice(lineStart, src.indexOf('\n', m.index));
    if (/^\s*(\/\/|\*)/.test(line)) continue;
    offenders.push(`${f}: ${m[0].replace(/\s+/g, ' ')}`);
  }
});

check('已无"整体替换"式 setData({...}) 写回', offenders.length, 0);
if (offenders.length) offenders.forEach(o => failures.push(`      · ${o}`));

// 关键调用点必须走 mergeCellData
const int5 = read('5.interactions.js');
check('旋转中断点使用 mergeCellData', /mergeCellData\(cell, \{ direction: nextDir \}\)/.test(int5), true);
check('修改位号使用 mergeCellData', /mergeCellData\(cell, \{ label: newLabel \}\)/.test(int5), true);
check('修改中断点参考使用 mergeCellData', /mergeCellData\(cell, \{ ref: newRef \}\)/.test(int5), true);
check('修改元件属性使用 mergeCellData', /mergeCellData\(cell, \{ attributes: attrs \}\)/.test(int5), true);

const symdef = read('2.symboldef.js');
check('指示灯旋转使用 mergeCellData', /mergeCellData\(cell, \{ direction: nextDir \}\)/.test(symdef), true);
check('继电器线圈旋转使用 mergeCellData', /mergeCellData\(cell, \{ direction: nextDir \}\)/.test(symdef), true);
check('触点旋转使用 mergeCellData', /mergeCellData\(cell, \{ direction: nextDir \}\)/.test(symdef), true);

// TextNote 分支不得再用整体替换（注释里提到旧写法是允许的，先剥掉注释再断言）
function stripComments(src) {
  return src
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/^\s*\/\/.*$/gm, '')
    .replace(/([^:'"\\])\/\/.*$/gm, '$1');
}
check('文本节点编辑不再整体替换 data', /node\.setData\(\{\s*label:/.test(stripComments(int5)), false);
check('尺寸标注编辑不再整体替换 data', /edge\.setData\(\{\s*customText:/.test(stripComments(int5)), false);

// 端子排配置回写必须保留缺失的电位
const t8 = read('8.Terminal.js');
check('端子排回写对缺失电位做保留处理', /rawPot === undefined \|\| rawPot === null/.test(t8), true);

// ---------------------------------------------------------------- 2. 功能验证（跑源码原文）
const g1 = read('1.graph.js');
const s = g1.indexOf('window.mergeCellData = function');
const e = g1.indexOf('// 背景层元件自增序号');
if (s < 0 || e < 0 || e <= s) throw new Error('无法定位 mergeCellData 代码块');
const code = g1.slice(s, e);

const runner = new Function('window', 'console', `${code}
  return window.mergeCellData;`);
const mergeCellData = runner({}, console);

function makeCell(initial) {
  const cell = {
    _data: { ...initial },
    _writes: 0,
    getData() { return this._data; },
    setData(o) { this._data = o; this._writes += 1; },
  };
  return cell;
}

// 场景 A：只改一个字段，其余字段必须原样保留
let cell = makeCell({ symbolType: 'Terminal', strip: 'XT1', number: '3', potential: 'L1', attributes: { a: 1 } });
mergeCellData(cell, { direction: 'horizontal' });
check('合并后 symbolType 保留', cell._data.symbolType, 'Terminal');
check('合并后 strip 保留', cell._data.strip, 'XT1');
check('合并后 number 保留', cell._data.number, '3');
check('合并后 potential 保留', cell._data.potential, 'L1');
check('合并后 attributes 保留', JSON.stringify(cell._data.attributes), JSON.stringify({ a: 1 }));
check('新字段写入', cell._data.direction, 'horizontal');
check('确实触发了一次写回', cell._writes, 1);

// 场景 B：值没变化时不产生多余写回（避免无谓的重绘 / 存盘）
cell = makeCell({ label: 'FR1', symbolType: 'Component' });
mergeCellData(cell, { label: 'FR1' });
check('值未变化时不写回', cell._writes, 0);
mergeCellData(cell, { label: 'FR2' });
check('值变化时写回一次', cell._writes, 1);
check('位号已更新', cell._data.label, 'FR2');
check('symbolType 依旧保留', cell._data.symbolType, 'Component');

// 场景 C：多字段合并
cell = makeCell({ symbolType: 'Terminal', potential: 'PE' });
mergeCellData(cell, { potential: 'N', number: '9' });
check('多字段合并 potential', cell._data.potential, 'N');
check('多字段合并 number', cell._data.number, '9');
check('多字段合并保留 symbolType', cell._data.symbolType, 'Terminal');

// 场景 D：对象字段（attributes）按引用比较，能正常写入
cell = makeCell({ symbolType: 'Component', attributes: {} });
const next = { 额定电流: '16A' };
mergeCellData(cell, { attributes: next });
check('对象字段已覆盖', cell._data.attributes, next);
check('对象字段覆盖后 symbolType 仍在', cell._data.symbolType, 'Component');

// 场景 E：容错
check('传入 null cell 返回 null', mergeCellData(null, { a: 1 }), null);
check('传入无 getData 的对象返回 null', mergeCellData({}, { a: 1 }), null);
check('patch 为 undefined 不抛错', typeof mergeCellData(makeCell({}), undefined), 'object');

// ---------------------------------------------------------------- 结果
console.log('数据写回(mergeCellData)验证结果');
console.log(`  通过 ${pass} / ${pass + fail}`);
if (fail) {
  console.log('\n失败明细:');
  failures.forEach(f => console.log(f));
  process.exit(1);
}
console.log('  全部通过 ✔');
