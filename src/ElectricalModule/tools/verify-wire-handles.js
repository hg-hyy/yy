// ---------------------------------------------------------------------------
// verify-wire-handles.js —— 走线手柄配置 + hardReloadFrontend 运行时/静态验证
//
//  背景：用户报障「导线调节手柄太大」，要求① 把手柄各种配置列出来手动调整
//  ② 不重启应用改完即生效。本轮落地：
//    · 5.interactions.js 新增【走线手柄配置】区（WIRE_VERTEX_TOOL / WIRE_SEGMENT_TOOL），
//      默认值调小（vertex r 4.5→3.5、segment 16×6→12×4），全部可调参数注释列明；
//    · 新增 window.hardReloadFrontend()（URL 挂时间戳，必绕过 WebView2 资源缓存）；
//    · canvas.css 手柄节补配置指引 + 可选命中扩边配方；
//    · 宿主开启画布 DevTools（ElectricalDesignView.xaml.cs AreDevToolsEnabled）。
//
//  本文件验证：
//    A. 运行时：从 5.interactions.js 抽取真实 hardReloadFrontend 源码配 location 桩实跑
//       （URL 带 _ts、两次调用 ts 不同、无 ? 时用 ? 拼接、URL 构造失败时回退字符串拼接）；
//    B. 静态：手柄配置块参数齐全、旧的大尺寸默认值已移除、DevTools 已开、css 配方在位。
// ---------------------------------------------------------------------------
const fs = require("fs");
const path = require("path");

const INTER_JS = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/js/5.interactions.js");
const VIEW_CS = path.resolve(__dirname, "../../ElectricalModule/Views/ElectricalDesignView.xaml.cs");
const CANVAS_CSS = path.resolve(__dirname, "../../TestStudio/wwwroot/Electrical/css/canvas.css");
// ★ 接缝收敛后画布的浏览器级设置迁到 ICanvasHost 实现（原有断言位置随之迁移，规则不变）
const CANVAS_HOST_CS = path.resolve(__dirname, "../../Shared/Services/Canvas/WebView2CanvasHost.cs");

const inter = fs.readFileSync(INTER_JS, "utf8");
const viewCs = fs.readFileSync(VIEW_CS, "utf8");
const canvasHostCs = fs.readFileSync(CANVAS_HOST_CS, "utf8");
const css = fs.readFileSync(CANVAS_CSS, "utf8");

const results = [];
function check(name, fn) {
    try {
        const msg = fn();
        results.push(true);
        console.log("PASS  " + name + (msg ? "  — " + msg : ""));
    } catch (e) {
        results.push(false);
        console.log("FAIL  " + name + "  — " + e.message);
    }
}
function assert(cond, msg) { if (!cond) throw new Error(msg); }

// ── A. 运行时：hardReloadFrontend（真实源码 + location 桩） ──
function extractWindowFn(source, fnName) {
    const header = "window." + fnName + " = function";
    const i = source.indexOf(header);
    if (i < 0) throw new Error("not found: " + fnName);
    let depth = 0, started = false, j = i;
    for (; j < source.length; j++) {
        const ch = source[j];
        if (ch === "{") { depth++; started = true; }
        else if (ch === "}") { depth--; if (started && depth === 0) { j++; break; } }
    }
    let end = j;
    while (end < source.length && /\s/.test(source[end])) end++;
    if (source[end] === ";") end++;
    return source.slice(i, end);
}

const RELOAD_SRC = extractWindowFn(inter, "hardReloadFrontend");

function runReload(locationHref) {
    const win = {};
    const loader = new Function("window", RELOAD_SRC + "\nreturn window.hardReloadFrontend;");
    const fn = loader(win);
    const state = { href: locationHref };
    win.location = {
        get href() { return state.href; },
        set href(v) { state.href = v; },
    };
    fn();
    return state.href;
}

check("A1 hardReloadFrontend：URL 挂上 _ts 时间戳参数（缓存键必变）", () => {
    const out = runReload("https://electrical.studio/index.html");
    assert(/_ts=\d{10,}/.test(out), "URL 未带时间戳: " + out);
    assert(out.startsWith("https://electrical.studio/index.html?"), "基础 URL 被改坏: " + out);
    return out;
});

check("A2 hardReloadFrontend：已有 query 参数时用 & 拼接，不丢原参数", () => {
    const out = runReload("https://electrical.studio/index.html?foo=1&bar=2");
    assert(out.includes("foo=1") && out.includes("bar=2"), "原参数丢失: " + out);
    assert(/_ts=\d{10,}/.test(out), "未带时间戳: " + out);
    return out;
});

check("A3 hardReloadFrontend：连续两次调用时间戳不同（不会命中同一缓存键）", () => {
    const a = runReload("https://electrical.studio/index.html");
    // Date.now 精度到毫秒，连续调用可能同值；用两次真实调用间隔验证函数行为
    const t1 = Date.now();
    const first = runReload("https://electrical.studio/index.html");
    while (Date.now() === t1) { /* 自旋等 1ms，保证两次时间戳必然不同 */ }
    const second = runReload("https://electrical.studio/index.html");
    assert(first !== second, "两次重载 URL 完全相同: " + first);
    return "URL 随调用变化";
});

check("A4 hardReloadFrontend：URL 构造异常时回退字符串拼接（仍带时间戳）", () => {
    const win = {};
    const loader = new Function("window", RELOAD_SRC + "\nreturn window.hardReloadFrontend;");
    const fn = loader(win);
    const state = { href: "https://electrical.studio/index.html?x=1" };
    win.location = {
        get href() { return state.href; },
        set href(v) { state.href = v; },
    };
    const RealURL = global.URL;
    global.URL = function () { throw new Error("boom"); };
    try { fn(); } finally { global.URL = RealURL; }
    assert(/_ts=\d{10,}/.test(state.href), "回退路径未带时间戳: " + state.href);
    assert(state.href.includes("x=1"), "回退路径丢了原参数: " + state.href);
    return state.href;
});

// ── B. 静态：配置块 / 默认值 / DevTools / css ──
check("B1 【走线手柄配置】区存在且参数齐全（r/fill/stroke/stroke-width/snapRadius/width/height/rx/ry）", () => {
    assert(/【走线手柄配置】/.test(inter), "缺配置区标题注释");
    assert(/const WIRE_VERTEX_TOOL = \{/.test(inter) && /const WIRE_SEGMENT_TOOL = \{/.test(inter), "缺工具 const");
    assert(/name: "vertices"/.test(inter) && /name: "segments"/.test(inter), "缺工具名");
    // ★ snapRadius 5 / r 0.5 / 4×1 / rx0.2 是用户 2026-10-17 再次手动调小的显式偏好
    //   （git diff：12,10→5；4.5→0.5；16×6 rx3→4×1 rx0.2），勿修正回 12/10 / 3.5 / 12×4。
    assert((inter.match(/snapRadius: 5/g) || []).length === 2, "两个工具都应有 snapRadius: 5");
    assert(/r: 0\.5/.test(inter), "vertex r 应为用户调小后的 0.5");
    assert(/width: 4, height: 1/.test(inter), "segment 应为用户调小后的 4×1");
    assert(/x: -2, y: -0\.5/.test(inter), "segment 中心偏移应随尺寸为 -2/-0.5");
    assert(/rx: 0\.2, ry: 0\.2/.test(inter), "segment 圆角应为 0.2");
});

check("B2 旧的大尺寸默认值已全部移除（r:4.5 / 16×6 / rx3 / -8,-3）", () => {
    assert(!/r: 4\.5/.test(inter), "vertex r:4.5 残留");
    assert(!/width: 16, height: 6/.test(inter), "segment 16×6 残留");
    assert(!/x: -8, y: -3/.test(inter), "segment -8/-3 残留");
    assert(!/rx: 3, ry: 3/.test(inter), "segment rx3 残留");
    return "旧默认值清零";
});

check("B3 配置注释写明热生效路径（改 bin 下 wwwroot / Ctrl+Shift+R / hardReloadFrontend）", () => {
    assert(/bin\\Debug\\net10\.0-windows10\.0\.19041\.0\\wwwroot\\Electrical\\js\\5\.interactions\.js/.test(inter), "未说明改哪份文件");
    assert(/Ctrl\+Shift\+R/.test(inter), "未提硬刷新快捷键");
    assert(/hardReloadFrontend/.test(inter), "未提 hardReloadFrontend");
    return "三条热生效路径均在注释中";
});

check("B4 canvas.css 手柄节有配置指引 + 可选命中扩边配方", () => {
    // css 可以提及配置区名字（指引），但不该重复定义 X6 工具参数（JS 才是真源）
    assert(!/attrs\s*:/.test(css), "css 里出现了 attrs 定义（参数应在 JS）");
    assert(!/snapRadius/.test(css), "css 里出现了 snapRadius（参数应在 JS）");
    assert(/WIRE_VERTEX_TOOL \/ WIRE_SEGMENT_TOOL/.test(css), "css 未指向 JS 配置区");
    assert(/stroke: transparent; stroke-width: 8; pointer-events: all;/.test(css), "缺命中扩边配方");
    return "配方以注释形式提供，默认不启用";
});

check("B5 宿主已开启画布 DevTools（WebView2CanvasHost，参数化后默认 true）", () => {
    // ★ 2026-11-13：宿主与 MindFlow 共用后，DevTools 由 CanvasHostOptions.EnableDevTools 控制，
    //   断言从"硬编码 = true"改为"赋值走选项 + 选项默认 true"，规则（F12 可用）不变。
    assert(/AreDevToolsEnabled = _options\.EnableDevTools;/.test(canvasHostCs), "WebView2CanvasHost 未按选项开 DevTools");
    assert(/public bool EnableDevTools \{ get; init; \} = true;/.test(canvasHostCs), "EnableDevTools 默认值必须为 true");
    return "F12 可用";
});

// ── 汇总 ──
const pass = results.filter(Boolean).length;
const fail = results.length - pass;
console.log("\npass=" + pass + " fail=" + fail + " (共 " + results.length + " 项)");
if (fail > 0) process.exitCode = 1;
