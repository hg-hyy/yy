// 离线抽取 SYMBOL_DEFS（2/3/13 三个定义文件），打印尺寸 / 端口 / 默认属性。
// 用法： node dump-symbols.mjs            # 全部符号，紧凑一行
//        node dump-symbols.mjs Terminal   # 只看指定符号（可多个）
import { readFileSync } from "node:fs";
import { resolve, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import vm from "node:vm";

const __dirname = dirname(fileURLToPath(import.meta.url));
const JS = resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js");

const files = ["2.symboldef.js", "3.graphdef.js", "13.systemdef.js"];
const src = files.map((f) => readFileSync(resolve(JS, f), "utf8")).join("\n;\n");

const docStub = new Proxy(
  {
    addEventListener() {},
    removeEventListener() {},
    createElement: () => ({ style: {}, getContext: () => null }),
    body: {},
    documentElement: {},
  },
  {
    get(t, k) {
      if (k in t) return t[k];
      return function () { return undefined; };
    },
  }
);
const win = new Proxy(
  {
    addEventListener() {},
    removeEventListener() {},
    dispatchEvent() {},
    document: docStub,
    setTimeout,
    clearTimeout,
    setInterval,
    clearInterval,
    console,
    Math,
    JSON,
    requestAnimationFrame() {},
  },
  {
    get(t, k) {
      if (k in t) return t[k];
      // 任意未定义的 window.X 一律当函数用（返回 undefined），避免顶层 IIFE 炸掉
      return function () { return undefined; };
    },
  }
);
win.window = win;

const graphStub = {
  getNodes: () => [],
  getEdges: () => [],
  getCellById: () => null,
  getCells: () => [],
  on() {},
  off() {},
  model: { getCells: () => [] },
};
const sandbox = {
  window: win,
  document: docStub,
  graph: graphStub,
  X6: {},
  console,
  setTimeout,
  clearTimeout,
  setInterval,
  clearInterval,
  requestAnimationFrame() {},
  Math,
  JSON,
  Number,
  String,
  Object,
  Array,
  Date,
  Boolean,
  RegExp,
  Map,
  Set,
  Error,
  parseFloat,
  parseInt,
  isNaN,
};
vm.createContext(sandbox);

const code = src + "\n;globalThis.__DEFS__ = (typeof SYMBOL_DEFS!=='undefined')?SYMBOL_DEFS:(window.SYMBOL_DEFS||{});";
try {
  vm.runInContext(code, sandbox, { filename: "symboldefs.js" });
} catch (e) {
  console.error("求值失败:", e.message);
  process.exit(2);
}
const DEFS = sandbox.__DEFS__ || {};
const filter = process.argv.slice(2);
const names = Object.keys(DEFS).filter((k) => (filter.length ? filter.includes(k) : true)).sort();

console.log(`共 ${Object.keys(DEFS).length} 个符号；列出 ${names.length} 个\n`);
for (const name of names) {
  const d = DEFS[name] || {};
  const ports = (d.ports || []).map((p) => `${p.g}:${(p.ids || []).join("/")}${p.xs ? "@" + p.xs.join(",") : ""}${p.ys ? "," + p.ys.join(",") : ""}`).join(" | ");
  const da = d.defaultAttributes ? Object.keys(d.defaultAttributes).map((k) => `${k}=${d.defaultAttributes[k]}`).join(" ") : "";
  console.log(`${name}  ${d.width}×${d.height}`);
  console.log(`   ports: ${ports || "(无)"}`);
  if (da) console.log(`   attrs: ${da}`);
  if (d.plcConfig) console.log(`   plc: ${JSON.stringify(d.plcConfig.channels || [])}`);
}
