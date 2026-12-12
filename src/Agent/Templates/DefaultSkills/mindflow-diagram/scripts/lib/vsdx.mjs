// 原生 VSDX 生成的 Node 壳：真正实现住在前端 js/14.vsdx.js。
// 产品「导出 Visio」按钮和技能 CLI 走同一份代码 —— Visio 打开弹「修复」这类坑
// 全在包结构细节里，两份实现迟早分叉，所以这里只负责把核心读进宿主 realm、
// 补上 Node 才有的东西（deflateRawSync、模板文件），不改一个字节逻辑。
import { readFileSync } from "node:fs";
import { deflateRawSync } from "node:zlib";
import { resolve } from "node:path";
import { findMindFlow } from "./render.mjs";

let cache = null;

function coreApi(dir) {
  if (cache && cache.dir === dir) return cache.api;
  const src = readFileSync(resolve(dir, "js/14.vsdx.js"), "utf8");
  // 用 new Function 而不是 vm：核心里的 Uint8Array / TextEncoder 必须和壳同 realm，
  // 否则 Buffer.from(bytes) 与 concatBytes 的跨 realm 判断会各自为政。
  const factory = new Function(
    "window", "globalThis", "TextEncoder", "Uint8Array", "Uint32Array", "ArrayBuffer", "document", "fetch",
    src + "\n;return window.MF_VSDX;"
  );
  const win = {};
  const api = factory(
    win, {}, TextEncoder, Uint8Array, Uint32Array, ArrayBuffer,
    { baseURI: "file:///" },
    () => Promise.reject(new Error("Node 侧模板由壳直接读取"))
  );
  if (!api) throw new Error("js/14.vsdx.js 未导出 window.MF_VSDX");
  cache = { dir, api };
  return api;
}

/**
 * @param doc  .mindflow.json 解析结果（cells 扁平坐标即可，核心会兼容 X6 的 position/size）
 * @param opts { title?, templateXml?, mindflowDir? }
 * @returns {{ buffer: Buffer, stats: { shapeCount:number, pageW:number, pageH:number } }}
 */
export function buildVsdx(doc, opts = {}) {
  const dir = opts.mindflowDir || findMindFlow();
  const api = coreApi(dir);
  // 模板内联在前端模块里（file:// 下取不到旁路文件），这里只是取出来透传
  const templateXml = opts.templateXml ?? api.TEMPLATE_XML;
  const { bytes, stats } = api.build(doc, {
    title: opts.title,
    templateXml,
    deflate: (raw) => deflateRawSync(raw, { level: 6 }),
  });
  return { buffer: Buffer.from(bytes.buffer, bytes.byteOffset, bytes.byteLength), stats };
}
