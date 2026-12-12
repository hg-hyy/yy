#!/usr/bin/env node
// ====
// 画布接缝契约（ICanvasHost）—— 静态源码验证
//
//   目的：把"ViewModel / View 不许再认识 WebView2"这条约束钉死，
//   否则下一次改 bug 时随手一句 _webView.CoreWebView2.ExecuteScriptAsync(...)
//   就会把接缝重新捅穿，收敛工作当轮白做。
//
//   断言分三组：
//     A. 契约本身：ICanvasHost 必须暴露哪些成员（少一个就换不了宿主）
//     B. 唯一实现：WebView2 专属 API 只允许出现在 WebView2CanvasHost
//     C. 消费方纪律：VM / View 里 CoreWebView2 与 ExecuteScriptAsync 直连必须归零
//
//   用法：node verify-seam-contract.js
// ====

import { readFileSync, existsSync, readdirSync, statSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve, join } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ROOT = resolve(__dirname, "../..");
const R = (p) => resolve(ROOT, p);

const VM_REL = "ElectricalModule/ViewModels/ElectricalDesignViewModel.cs";
const VIEW_REL = "ElectricalModule/Views/ElectricalDesignView.xaml.cs";
// ★ 接缝契约与唯一实现住在 Shared（2026-11-13 下沉）：电气与 MindFlow 共用同一份，
//   否则第二个模块抄一遍就又长出两条接缝。
const IFACE_REL = "Shared/Services/Canvas/ICanvasHost.cs";
const HOST_REL = "Shared/Services/Canvas/WebView2CanvasHost.cs";

// —— MindFlow 工作台（第二个消费方）——
const MIND_VM_REL = "MindModule/ViewModels/MindFlowViewModel.cs";
const MIND_VIEW_REL = "MindModule/Views/MindFlowView.xaml.cs";

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};

const read = (rel) => readFileSync(R(rel), "utf8");
// ★ 只做"逐行去注释"，绝不能整段正则去块注释：
//   VM 里有多段注入用的 JS 字符串（内含 /* ... */），用 /\/\*[\s\S]*?\*\// 会从
//   半截 JS 注释一路吃到下一个 */，本次实测吞掉 119KB（119k/488k）—— 断言会静默失真。
//   逐行规则：整行注释丢弃；行尾注释按"空白 + //"剥离（`https://` 因冒号前置不受影响）。
const codeOnly = (s) =>
  s.split(/\r?\n/).map((ln) => {
    const t = ln.trim();
    if (t.startsWith("//") || t.startsWith("/*") || t.startsWith("*") || t.startsWith("*/")) return "";
    return ln.replace(/(^|\s)\/\/.*$/, "$1");
  }).join("\n");
const count = (s, re) => (s.match(re) || []).length;

// ─────────────────────────── A. 契约成员 ───────────────────────────
if (!existsSync(R(IFACE_REL))) {
  ok("ICanvasHost 抽象存在", false, IFACE_REL);
} else {
  const f = codeOnly(read(IFACE_REL));
  ok("ICanvasHost 抽象存在", true);
  ok("契约声明 interface ICanvasHost", /interface\s+ICanvasHost/.test(f));
  ok("契约有就绪判断 bool IsReady", /bool\s+IsReady\s*\{\s*get;\s*\}/.test(f));
  ok("契约有引导状态 bool IsBooted", /bool\s+IsBooted\s*\{\s*get;\s*\}/.test(f));
  ok("契约有幂等引导 Task<bool> InitializeAsync()", /Task<bool>\s+InitializeAsync\s*\(\s*\)/.test(f));
  ok("契约有脚本执行 Task<string> ExecuteScriptAsync(string)", /Task<string>\s+ExecuteScriptAsync\s*\(\s*string/.test(f));
  ok("契约有可空脚本执行 TryExecuteScriptAsync", /Task<string\?>\s+TryExecuteScriptAsync/.test(f));
  ok("契约有焦点转移 void Focus()", /void\s+Focus\s*\(\s*\)/.test(f));
  ok("契约有 PDF 打印 Task<bool> PrintToPdfAsync(string, CanvasPrintOptions)",
    /Task<bool>\s+PrintToPdfAsync\s*\(\s*string[^)]*CanvasPrintOptions/.test(f));
  ok("契约有上行消息事件 EventHandler<string>",
    /event\s+EventHandler<string>\?\s+MessageReceived/.test(f));
  ok("契约有导航完成事件 EventHandler<bool>",
    /event\s+EventHandler<bool>\?\s+NavigationCompleted/.test(f));
  ok("打印参数已去 WebView2 化（CanvasPrintOptions 有 Landscape / PageWidthInches / PrintBackgrounds）",
    /class\s+CanvasPrintOptions/.test(f) &&
    /bool\s+Landscape/.test(f) && /PageWidthInches/.test(f) && /PrintBackgrounds/.test(f));
}

// ─────────────────────────── B. 唯一实现 ───────────────────────────
if (!existsSync(R(HOST_REL))) {
  ok("WebView2CanvasHost 实现存在", false, HOST_REL);
} else {
  const h = codeOnly(read(HOST_REL));
  ok("WebView2CanvasHost 实现存在", true);
  ok("宿主声明实现 ICanvasHost", /class\s+WebView2CanvasHost\s*:\s*ICanvasHost/.test(h));
  for (const [name, re] of [
    ["IsReady", /bool\s+IsReady\s*=>/],
    ["IsBooted", /bool\s+IsBooted\s*=>/],
    ["InitializeAsync", /Task<bool>\s+InitializeAsync\s*\(/],
    ["ExecuteScriptAsync", /Task<string>\s+ExecuteScriptAsync\s*\(/],
    ["TryExecuteScriptAsync", /Task<string\?>\s+TryExecuteScriptAsync\s*\(/],
    ["Focus", /void\s+Focus\s*\(/],
    ["PrintToPdfAsync", /Task<bool>\s+PrintToPdfAsync\s*\(/],
    ["MessageReceived", /event\s+EventHandler<string>\?\s+MessageReceived/],
    ["NavigationCompleted", /event\s+EventHandler<bool>\?\s+NavigationCompleted/],
  ]) {
    ok("宿主实现成员 " + name, re.test(h));
  }
  ok("WebView2 环境创建只在宿主里", /EnsureCoreWebView2Async/.test(h));
  ok("虚拟主机映射只在宿主里", /SetVirtualHostNameToFolderMapping/.test(h));
  ok("no-store 子资源过滤只在宿主里", /AddWebResourceRequestedFilter/.test(h) && /no-store/.test(h));
  ok("强制 cache-bust 导航只在宿主里", /\?_ts=/.test(h));
  ok("宿主参数化（VirtualHost / WebSubDirectory / EntryPath）—— 两个画布共用一份实现",
    /class\s+CanvasHostOptions/.test(h) && /VirtualHost/.test(h) && /WebSubDirectory/.test(h));
  ok("宿主不反向依赖任何模块的 ViewModels（只在 Shared 里）",
    !/ElectricalModule\.|MindModule\./.test(h) && !/using\s+.*\.ViewModels/.test(h));
}

// ─────────────────────────── C. 消费方纪律 ───────────────────────────
const vmRaw = read(VM_REL);
const vm = codeOnly(vmRaw);
const viewRaw = read(VIEW_REL);
const view = codeOnly(viewRaw);

ok("VM 不再 using Microsoft.Web.WebView2", !/using\s+Microsoft\.Web\.WebView2/.test(vm));
ok("VM 无 CoreWebView2 代码引用", count(vm, /CoreWebView2/g) === 0,
  "命中 " + count(vm, /CoreWebView2/g) + " 处");
ok("VM 无 WebView2 控件类型引用", count(vm, /\bWebView2\b/g) === 0,
  "命中 " + count(vm, /\bWebView2\b/g) + " 处");
ok("VM 持有 ICanvasHost 字段（不再持有 WebView2 控件）",
  /private\s+ICanvasHost\?\s+_canvas\s*;/.test(vm));
ok("VM 提供 SetCanvasHost(ICanvasHost) 挂载点",
  /public\s+void\s+SetCanvasHost\s*\(\s*ICanvasHost\s+\w+\s*\)/.test(vm));
ok("VM 的 IsCanvasReady 只读宿主普通字段（可跨线程）",
  /public\s+bool\s+IsCanvasReady\s*=>\s*_canvas\?\.IsReady\s*==\s*true/.test(vm));
ok("VM 的脚本执行收敛为单一漏斗 RunScriptAsync",
  /private\s+Task<string>\s+RunScriptAsync\s*\(\s*string\s+script\s*\)/.test(vm) &&
  count(vm, /RunScriptAsync\(/g) > 100,
  "调用点 " + count(vm, /RunScriptAsync\(/g) + " 处");
ok("VM 里 ExecuteScriptAsync 直连只剩漏斗内部 1 处",
  count(vm, /\.ExecuteScriptAsync\s*\(/g) === 1,
  "命中 " + count(vm, /\.ExecuteScriptAsync\s*\(/g) + " 处");
ok("VM 的消息处理器接收原始 JSON 字符串（不再接 WebView2 事件参数）",
  /OnCanvasMessageReceived\s*\(\s*object\?\s+sender\s*,\s*string\s+json\s*\)/.test(vm));
ok("VM 的 PDF 打印走 CanvasPrintOptions",
  /new\s+CanvasPrintOptions/.test(vm) && /PrintToPdfAsync\s*\(/.test(vm));
ok("VM 打印参数不再出现 CoreWebView2PrintSettings",
  !/CoreWebView2PrintSettings/.test(vm));

ok("View 无 CoreWebView2 代码引用", count(view, /CoreWebView2/g) === 0,
  "命中 " + count(view, /CoreWebView2/g) + " 处");
ok("View 不再自己引导 WebView2（EnsureCoreWebView2Async 已下沉）",
  !/EnsureCoreWebView2Async/.test(view));
ok("View 不再自己映射虚拟主机 / 装资源过滤",
  !/SetVirtualHostNameToFolderMapping/.test(view) && !/AddWebResourceRequestedFilter/.test(view));
ok("View 仍保留「先挂宿主、后引导」的顺序",
  /vm\.SetCanvasHost\(_canvasHost\)[\s\S]{0,400}?InitializeAsync\(\)/.test(view));
ok("View 的快捷键改走宿主",
  /_canvasHost\.ExecuteScriptAsync\(/.test(view) && /_canvasHost\.IsReady/.test(view));

// ─────────── E. 命令面收敛（applyCellPatch / canvasBatch，第二期） ───────────
const JS_INTERACTIONS_REL = "TestStudio/wwwroot/Electrical/js/5.interactions.js";
const jsRaw = read(JS_INTERACTIONS_REL);
const js = codeOnly(jsRaw);

ok("前端有单入口单元格补丁 window.applyCellPatch", /window\.applyCellPatch\s*=\s*function/.test(js));
ok("applyCellPatch 靠调用既有 setter 组合，未复制逻辑",
  count(js, /call\("updateCell[A-Za-z]*"/g) + count(js, /call\("setCell[A-Za-z]*"/g) +
  count(js, /call\("applySymbolVariant"/g) + count(js, /call\("updateSingleTerminalProps"/g) >= 9,
  "组合调用 " + (count(js, /call\("updateCell[A-Za-z]*"/g) + count(js, /call\("setCell[A-Za-z]*"/g) +
    count(js, /call\("applySymbolVariant"/g) + count(js, /call\("updateSingleTerminalProps"/g)) + " 处");
ok("前端有通用批量通道 window.canvasBatch", /window\.canvasBatch\s*=\s*function/.test(js));
ok("canvasBatch 逐条 try/catch（一条失败不拖垮整批）",
  /list\.forEach/.test(js) && /catch\s*\(\s*e\s*\)\s*\{\s*failed\.push/.test(js));

// 属性回写方法必须只剩一次往返（防止有人"顺手"又拆回 10 条）
const methodBody = (src, name) => {
  const at = src.indexOf(name);
  if (at < 0) return "";
  const open = src.indexOf("{", at);
  if (open < 0) return "";
  let depth = 0;
  for (let i = open; i < src.length; i++) {
    if (src[i] === "{") depth++;
    else if (src[i] === "}") { depth--; if (depth === 0) return src.slice(open, i + 1); }
  }
  return "";
};
const applyBody = methodBody(vm, "ApplyDevicePropertiesFromDialogAsync(SelectedComponentInfo info)");
// 「一次往返」= 方法体里脚本直发 + patch 通道调用合计只有 1 处。
const roundTrips = count(applyBody, /RunScriptAsync\(/g) + count(applyBody, /ApplyCellPatchAsync\(/g);
ok("属性回写只是一次往返（10 条命令 → 1 条）",
  roundTrips === 1 && /applyCellPatch/i.test(applyBody),
  "往返 " + roundTrips + " 处");
ok("属性回写的字段装配集中在 BuildDevicePropertiesPatch",
  /BuildDevicePropertiesPatch\s*\(\s*SelectedComponentInfo/.test(vm) &&
  /\["label"\]\s*=/.test(vm) && /\["structure"\]\s*=/.test(vm) && /\["parts"\]\s*=/.test(vm));
ok("批量通道已入宿主（RunBatchAsync + 回执解析）",
  /private\s+async\s+Task<bool>\s+RunBatchAsync\s*\(\s*CanvasBatch/.test(vm) &&
  /ParseBatchReceipt/.test(vm));
ok("CanvasBatch 只装命令（脚本拼成 window.canvasBatch）",
  existsSync(R("ElectricalModule/Services/CanvasBatch.cs")) &&
  /window\.canvasBatch\(/.test(read("ElectricalModule/Services/CanvasBatch.cs")));

// ───────────── F. 业务逻辑上移（第三期：先拆状态，再搬逻辑） ─────────────
// ★ 纪律：搬家的判据不是"行数减少"，而是"服务层不得反向依赖 UI 状态"。
//   只要 Services/ 里出现 WebView2 / WPF / VM 集合字段，这次搬家就等于把坑挪了个位置：
//   方法虽然出去了，状态耦合仍然在，下一个想复用它的人还是得先造一个真 VM。
const treeBuilder = read("ElectricalModule/Services/ElectricalDeviceTreeBuilder.cs");
const macroBuilder = read("ElectricalModule/Services/TableMacroContextBuilder.cs");

ok("设备导航树构建器是纯函数（吃 工程+筛选+取名函数，返回树）",
  /public\s+static\s+DeviceTreeNode\s+BuildProjectTree\s*\(\s*ElectricalProjectModel/.test(treeBuilder) &&
  /int\s+filterIndex/.test(treeBuilder) && /Func<string,\s*string>\?\s*symbolTypeToName/.test(treeBuilder));
ok("设备树构建器不认识 UI（无 WebView2 / 无 WPF / 不碰 VM 字段与集合）",
  // ★ 只看代码本体：文件头注释正是在解释"原本依赖 ActiveNavTab / DeviceTreeNodes"，
  //   拿原文判会误伤（注释里提到某个名字 ≠ 代码依赖它）。
  !/WebView2/.test(codeOnly(treeBuilder)) && !/System\.Windows/.test(codeOnly(treeBuilder)) &&
  !/DeviceTreeNodes/.test(codeOnly(treeBuilder)) && !/\bActiveProject\b/.test(codeOnly(treeBuilder)) &&
  !/\bActiveNavTab\b/.test(codeOnly(treeBuilder)),
  "搬走的是纯数据变换");
ok("VM 不再内联建树（BuildLocationNode / BuildComplexDeviceSubTree 整体搬走，只留守卫与挂载）",
  !/BuildLocationNode\s*\(/.test(vm) &&
  !/BuildComplexDeviceSubTree\s*\(/.test(vm) &&
  /DeviceTreeNodes\.Add\(\s*ElectricalDeviceTreeBuilder\.BuildProjectTree\s*\(/.test(vm));
ok("表单宏上下文构建器把 UI 状态变成参数（工程 / 当前图纸 / 工程名）",
  /public\s+static\s+Dictionary<string,\s*string>\s+Build\s*\(\s*ElectricalProjectModel\?/.test(macroBuilder) &&
  /DiagramTabItem\?\s*currentPage/.test(macroBuilder) && /string\s+projectName/.test(macroBuilder));
ok("VM 的表单宏只剩转发（BuildTableMacroContext 是薄壳）",
  /TableMacroContextBuilder\.Build\(\s*ActiveProject,\s*_currentTab,/.test(vm) &&
  !/Put\("PROJECT_NAME"/.test(vm));

// ─────────────────────── D. 第二个消费方：MindFlow 工作台 ───────────────────────
const mindVm = codeOnly(read(MIND_VM_REL));
const mindView = codeOnly(read(MIND_VIEW_REL));

ok("MindFlow VM 不再 using Microsoft.Web.WebView2", !/using\s+Microsoft\.Web\.WebView2/.test(mindVm));
ok("MindFlow VM 无 CoreWebView2 代码引用", count(mindVm, /CoreWebView2/g) === 0,
  "命中 " + count(mindVm, /CoreWebView2/g) + " 处");
ok("MindFlow VM 持有 ICanvasHost 字段", /private\s+ICanvasHost\?\s+_canvas\s*;/.test(mindVm));
ok("MindFlow VM 提供 SetCanvasHost(ICanvasHost) 挂载点",
  /public\s+void\s+SetCanvasHost\s*\(\s*ICanvasHost\s+\w+\s*\)/.test(mindVm));
ok("MindFlow VM 的 IsCanvasReady 只读宿主普通字段（本地 API 从 HTTP 线程读）",
  /public\s+bool\s+IsCanvasReady\s*=>\s*_webReady\s*&&\s*_canvas\?\.IsReady\s*==\s*true/.test(mindVm));
ok("MindFlow VM 的消息处理器接收原始 JSON 字符串",
  /OnCanvasMessageReceived\s*\(\s*object\?\s+sender\s*,\s*string\s+raw\s*\)/.test(mindVm));
ok("MindFlow VM 的下发走宿主（不再直连控件）",
  /canvas\.ExecuteScriptAsync\(/.test(mindVm) && count(mindVm, /\.ExecuteScriptAsync\s*\(/g) === 1,
  "ExecuteScriptAsync 命中 " + count(mindVm, /\.ExecuteScriptAsync\s*\(/g) + " 处");

ok("MindFlow View 无 CoreWebView2 代码引用", count(mindView, /CoreWebView2/g) === 0,
  "命中 " + count(mindView, /CoreWebView2/g) + " 处");
ok("MindFlow View 不再自己引导 / 映射虚拟主机",
  !/EnsureCoreWebView2Async/.test(mindView) && !/SetVirtualHostNameToFolderMapping/.test(mindView) &&
  !/CoreWebView2HostResourceAccessKind/.test(mindView));
ok("MindFlow View 是组合根（new 宿主 → SetCanvasHost → InitializeAsync）",
  /new\s+WebView2CanvasHost\s*\(/.test(mindView) &&
  /vm\.SetCanvasHost\(_canvasHost\)[\s\S]{0,300}?InitializeAsync\(\)/.test(mindView));
ok("MindFlow 的差异仍以宿主选项表达（禁用浏览器加速键，防整页 reload 撕文档）",
  /DisableBrowserAcceleratorKeys\s*=\s*true/.test(mindView));
ok("MindFlow 前端目录与虚拟主机名正确（wwwroot/MindFlow ↔ mindflow.studio）",
  /WebSubDirectory\s*=\s*"MindFlow"/.test(mindView) && /VirtualHost\s*=\s*"mindflow\.studio"/.test(mindView));

// 全模块扫描：SetWebView 必须绝迹（两个消费方都算）
const walk = (dir) => {
  const hits = [];
  for (const name of readdirSync(dir)) {
    const p = join(dir, name);
    const st = statSync(p);
    if (st.isDirectory()) {
      if (name === "obj" || name === "bin" || name === "tools") continue;
      hits.push(...walk(p));
    } else if (name.endsWith(".cs")) {
      hits.push(p);
    }
  }
  return hits;
};
let offenders = [];
for (const mod of ["ElectricalModule", "MindModule"]) {
  const modDir = R(mod);
  if (!existsSync(modDir)) continue;
  offenders.push(...walk(modDir)
    .filter((p) => !p.endsWith("ElectricalDesignView.xaml.cs"))
    .filter((p) => /SetWebView\s*\(/.test(codeOnly(readFileSync(p, "utf8"))))
    .map((p) => p.slice(R("").length + 1).replace(/\\/g, "/")));
}
ok("ElectricalModule + MindModule 都不再有 SetWebView( 旧挂载点", offenders.length === 0, offenders.join(", "));

console.log(out.join("\n"));
console.log("----");
console.log("RESULT  pass=" + pass + "  fail=" + fail);
process.exitCode = fail > 0 ? 1 : 0;
