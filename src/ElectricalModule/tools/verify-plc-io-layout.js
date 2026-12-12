#!/usr/bin/env node
// ====
// 分布式 PLC IO 版面契约（2026-11-14 用户报障「连接点代号被端口遮挡」）
//
//   用户定版：
//     · 输入点（DI）端口在顶部 ⇒ **连接点代号贴端口下方**（框内第一行）
//     · 输出点（DQ）端口在底部 ⇒ **连接点代号贴端口上方**
//     · 代号只能画一次：端口标签 `port.attrs.text` 是数据真源，但**不参与绘制**
//
//   旧实现的三种文字同时挤在端口上，实测坐标（60×40 符号）：
//     pinText "-X10   6" 中心 (29.92, 10.19) / 端口圆心 (30, 10.48)  ⇒ 圆点咬掉中间的 "10"
//     端口标签 "I0.0"    (39.31,  9.74)                            ⇒ 与 pinText 尾巴拼成 "610.0"
//     addrText "I0.4"    (30.37, 20.19)                            ⇒ 占了用户认为该放代号的位置
//
//   本套件把「代号在哪一行」「只画一次」「老快照归一」三件事钉死。
//   用法：node verify-plc-io-layout.js
// ====

import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ROOT = resolve(__dirname, "../..");
const JS = resolve(ROOT, "TestStudio/wwwroot/Electrical/js");

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
    if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
    else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const read = (n) => readFileSync(resolve(JS, n), "utf8");
const stripComments = (s) => s.replace(/\/\*[\s\S]*?\*\//g, "").replace(/(^|[^:])\/\/[^\n]*/g, "$1");

const symdef = stripComments(read("2.symboldef.js"));
const graphJs = stripComments(read("1.graph.js"));
const plcJs = stripComments(read("9.plc.js"));
const interJs = stripComments(read("5.interactions.js"));
const canvasCss = readFileSync(resolve(ROOT, "TestStudio/wwwroot/Electrical/css/canvas.css"), "utf8");

/** 从 `SYMBOL_DEFS.<type> = {` 截到下一个 `SYMBOL_DEFS.` 定义之前 */
function defBlock(type) {
    const src = symdef;
    const key = "SYMBOL_DEFS." + type + " = {";
    const i = src.indexOf(key);
    if (i < 0) return "";
    const rest = src.slice(i + key.length);
    const nxt = rest.indexOf("\nSYMBOL_DEFS.");
    return nxt < 0 ? rest : rest.slice(0, nxt);
}

/** 取某个 attrs 选择器的 y（符号定义里的静态排版） */
function attrY(block, sel) {
    const m = block.match(new RegExp(sel + ":\\s*\\{[^}]*?\\by:\\s*(-?[\\d.]+)"));
    return m ? Number(m[1]) : null;
}
/** 取端口组的第一个 y（ports: [{ g:"top", ..., ys:[10] }]） */
function portY(block) {
    const m = block.match(/ports:\s*\[[\s\S]*?ys:\s*\[\s*(-?[\d.]+)/);
    return m ? Number(m[1]) : null;
}

const di = defBlock("PLC_Distributed_DI");
const dq = defBlock("PLC_Distributed_DQ");

// ───────────────────── ① 符号定义：代号贴端口内侧 ─────────────────────
ok("DI 符号定义取到了（pinText / ports 都在）",
    di.length > 0 && attrY(di, "pinText") !== null && portY(di) !== null,
    `pinY=${attrY(di, "pinText")} portY=${portY(di)}`);

ok("★ 输入点：连接点代号在端口**下方**（y 大于端口，且至少让开一个字号 3.5）",
    attrY(di, "pinText") !== null && portY(di) !== null && attrY(di, "pinText") >= portY(di) + 3.5,
    `pinY=${attrY(di, "pinText")} portY=${portY(di)}`);

ok("★ 输出点：连接点代号在端口**上方**（y 小于端口，且至少让开一个字号 3.5）",
    attrY(dq, "pinText") !== null && portY(dq) !== null && attrY(dq, "pinText") <= portY(dq) - 3.5,
    `pinY=${attrY(dq, "pinText")} portY=${portY(dq)}`);

ok("代号不再居中压在端口圆心上（旧实现 y 与端口同值 ⇒ 圆点咬掉中间的 \"10\"）",
    attrY(di, "pinText") !== portY(di) && attrY(dq, "pinText") !== portY(dq));

ok("地址（addrText）与代号不在同一行（否则又重叠）",
    Math.abs(attrY(di, "addrText") - attrY(di, "pinText")) >= 3 &&
    Math.abs(attrY(dq, "addrText") - attrY(dq, "pinText")) >= 3,
    `DI=${attrY(di, "addrText")}/${attrY(di, "pinText")} DQ=${attrY(dq, "addrText")}/${attrY(dq, "pinText")}`);

ok("功能文本（funcText）居中并与地址分开（旧实现 DI 在 x=45 偏右）",
    /funcText:\s*\{[^}]*\bx:\s*30\b[^}]*\btextAnchor:\s*"middle"/.test(di) &&
    /funcText:\s*\{[^}]*\bx:\s*30\b[^}]*\btextAnchor:\s*"middle"/.test(dq) &&
    Math.abs(attrY(di, "funcText") - attrY(di, "addrText")) >= 3 &&
    Math.abs(attrY(dq, "funcText") - attrY(dq, "addrText")) >= 3);

ok("代号写法统一为「插头:端子」（-X10:6，不再用空格分列）",
    /pinText:\s*\{[^}]*text:\s*"-X10:6"/.test(di) &&
    /pinText:\s*\{[^}]*text:\s*"-X12:2"/.test(dq));

// ───────────────────── ② 绘制态：代号只画一次 ─────────────────────
ok("★ 端口标签不再绘制（`.x6-port-label` 置 display:none，数据真源保留）",
    /querySelectorAll\("text\.x6-port-label"\)/.test(graphJs) &&
    /el\.style\.display\s*=\s*"none"/.test(graphJs),
    "真源仍在 port.attrs.text：属性弹窗 / 通道寻址照旧读它");

ok("只对分布式 PLC IO 隐藏端口标签（接触器 A1/A2 等常规端子号不受影响）",
    /function normalizeDistributedIoLayout\(cell, view\)[\s\S]{0,400}?\/\^PLC_Distributed_\(DI\|DQ\|AI\|AQ\)\$\/\.test\(type\)/.test(graphJs));

ok("隐藏发生在 view 渲染之后（不是改端口数据，不污染存档）",
    /requestAnimationFrame\(\(\) => normalizeDistributedIoLayout\(cell, view\)\)/.test(graphJs));

// ───────────────────── ③ 老快照归一（铁律 70/79） ─────────────────────
ok("★ 已保存图纸的旧 attrs 会按符号定义归一（否则老实例仍把代号画在端口圆心上）",
    /const DISTRIBUTED_IO_LAYOUT = \{/.test(graphJs) &&
    /PLC_Distributed_DI:\s*\{\s*pin:\s*\[\s*30,\s*16\.5\s*\]/.test(graphJs) &&
    /PLC_Distributed_DQ:\s*\{\s*pin:\s*\[\s*30,\s*23\.5\s*\]/.test(graphJs));

ok("归一只动排版与配色，不碰文字内容（不会把默认文案/默认代号回填给用户实例）",
    /cell\.setAttrByPath\(sel \+ "\/x", xy\[0\]\)/.test(graphJs) &&
    /cell\.setAttrByPath\(sel \+ "\/y", xy\[1\]\)/.test(graphJs) &&
    /cell\.setAttrByPath\(sel \+ "\/fill", want\)/.test(graphJs) &&
    !/setAttrByPath\([^)]*\/text",\s*"(-X10|I0\.|Q0\.|AIW|AQW)/.test(graphJs),
    "配色属符号样式（跟随定义归一）；文字属用户数据（只做写法归一，不做内容回填）");

ok("归一必须幂等（值已正确就不再写，否则每次重绘都触发一次多余重绘）",
    /Number\(a\.x\) === xy\[0\] && Number\(a\.y\) === xy\[1\]\s*\n?\s*&& a\.textAnchor === "middle"/.test(graphJs));

ok("老快照的「-X10   6」写法会归一成「-X10:6」（但已是冒号的不重复写）",
    /const want = m\[1\] \+ ":" \+ m\[2\];/.test(graphJs) &&
    /if \(t !== want\) cell\.setAttrByPath\(sel \+ "\/text", want\)/.test(graphJs) &&
    /S\.pin\.forEach\(normPin\)/.test(graphJs),
    "归一覆盖所有 pinText*；只碰「以 - 开头的两段式」");

// ───────────────────── ④ 写入路径同源 ─────────────────────
ok("自动编号写入带冒号的插头号（-X10:n）",
    /setAttrByPath\("pinText\/text",\s*"-X10:" \+ base\)/.test(plcJs));

ok("通道分配写入「插头:端子号」",
    /setAttrByPath\("pinText\/text",\s*`\$\{channelData\.plugName\}:\$\{channelData\.terminalNo\}`\)/.test(plcJs));

// ★★★ 2026-11-14 用户订正语义：**连接点代号 = 端口标签 = PLC 地址**（Q0.0 / I0.0），
//   通讯用「设备标识符.连接点代号」（A1.I0.0）；`-X10:6` 是**插头号**，只在画布有意义。
//   所以「改连接点代号」只能写端口标签 —— 曾错误地同步进 pinText，把 -X10:6 覆盖成 -I0.0。
ok("★★ 改连接点代号只写端口标签，绝不写 pinText 插头号（语义订正）",
    /cell\.portProp\(p\.id, "attrs\/text\/text", v\)/.test(interJs) &&
    !/setAttrByPath\("pinText\/text",\s*v\)/.test(interJs),
    "pinText 是插头号，与连接点代号无关");

ok("★★ 也不从端口名反写 addrText（那是通道地址的绘制态，由 9.plc.js 通道分配维护）",
    !/setAttrByPath\("addrText\/text",\s*v\)/.test(interJs),
    "端口标签与通道表不能分叉");

ok("★ 符号定义里两者的写法各就各位：pinText=插头号（-X10:n）/ addrText=连接点代号（I0.0）",
    /pinText:\s*\{[^}]*text:\s*"-X10:6"/.test(di) && /addrText:\s*\{[^}]*text:\s*"I0\.0"/.test(di) &&
    /pinText:\s*\{[^}]*text:\s*"-X12:2"/.test(dq) && /addrText:\s*\{[^}]*text:\s*"Q0\.0"/.test(dq));

// ───────────────────── ⑤ 地址按符号定义给的路径写，不硬编码 selector ─────────────────────
ok("通道地址按符号定义的 addrPath(s) 写（DI/DQ→addrText，AI/AQ→aiw1+aiw2 / aqw1+aqw2）",
    /paths\.forEach\(function \(p\) \{ try \{ node\.setAttrByPath\(p, addr\); \}/.test(plcJs) &&
    /ch\.addrPaths \|\| \(ch\.addrPath \? \[ch\.addrPath\] : \[\]\)/.test(plcJs));

// ───────────────────── ⑥ 端口圆半径（用户 2026-11-14 定版 r=2） ─────────────────────
//   全局真源 window.PORT_CIRCLE_R 仍是 0.5（用户 2026-10-17 亲手调小，其它元件不许动）；
//   分布式 PLC IO 按符号级 `portCircleR` 单独放大 ⇒ 三处必须配套，缺一处就会漂。
const ai = defBlock("PLC_Distributed_AI");
const aq = defBlock("PLC_Distributed_AQ");

ok("★ 四个分布式 IO 符号各自声明 portCircleR = 2（DI/DQ/AI/AQ）",
    [["DI", di], ["DQ", dq], ["AI", ai], ["AQ", aq]]
        .every(([, b]) => /portCircleR:\s*2\b/.test(b)),
    "符号定义是半径的唯一真源");

ok("全局真源 window.PORT_CIRCLE_R 仍为 0.5（不许为了这一个符号把全图端口都放大）",
    /window\.PORT_CIRCLE_R\s*=\s*0\.5/.test(graphJs));

ok("★ 新建端口时写的是**端口级** attrs.circle.r（端口级才压得住组配置）",
    /const hasDefPortR = isFinite\(defPortR\) && defPortR > 0;/.test(graphJs) &&
    /if \(hasDefPortR\) attrs\.circle = \{ r: defPortR \};/.test(graphJs));

ok("★ 已保存图纸的旧端口半径在 view:render 后按符号定义归一（否则同图两种圆点）",
    /const wantR = Number\(def && def\.portCircleR\);/.test(graphJs) &&
    /cell\.portProp\(p\.id, "attrs\/circle\/r", wantR\)/.test(graphJs));

ok("半径归一必须幂等（值已对就 return）",
    /if \(cur === wantR\) return;/.test(graphJs));

ok("★ 缩放不再改这些符号的端口半径（连接点代号是固定丝印坐标，圆点跟着缩放就会脱开）",
    /const ownR = Number\(\(\(window\.SYMBOL_DEFS \|\| \{\}\)\[data\.symbolType\] \|\| \{\}\)\.portCircleR\);/.test(interJs) &&
    /if \(isFinite\(ownR\) && ownR > 0\) return;/.test(interJs));

ok("★ 全局 setPortCircleRadius 跳过这些符号（否则「统一改半径」把符号自己定的大小冲掉）",
    /const own = Number\(def && def\.portCircleR\);/.test(graphJs) &&
    /if \(isFinite\(own\) && own > 0\) return;/.test(graphJs));

// ───────────── ⑦ PLC 插头号编辑入口（2026-11-14 用户需求：只有 PLC IO 显示） ─────────────
//   插头号 = pinText 丝印（-X10:6）；连接点代号 = 端口标签 = PLC 地址（I0.0）。两者独立。
//   判定不写死四个类型：**符号定义里声明了 pinText 图元**就算有 —— 以后新增带插头号的符号自动获得入口。
const dlgXaml = stripComments(readFileSync(resolve(ROOT, "ElectricalModule/Views/DevicePropertiesDialog.xaml"), "utf8"));
const dlgVm = stripComments(readFileSync(resolve(ROOT, "ElectricalModule/ViewModels/DevicePropertiesDialogViewModel.cs"), "utf8"));
const mainVm = stripComments(readFileSync(resolve(ROOT, "ElectricalModule/ViewModels/ElectricalDesignViewModel.cs"), "utf8"));
const coreModel = stripComments(readFileSync(resolve(ROOT, "Core/Models/ElectricalModel.cs"), "utf8"));

ok("★ 前端 plcPlugInfo()：按「符号定义里有 pinText」判定，不写死类型",
    /function plcPlugInfo\(cell\)/.test(graphJs) === false && /function plcPlugInfo\(cell\)/.test(interJs) &&
    /m\.selector === "pinText"/.test(interJs),
    "新增带插头号的符号自动获得编辑入口");

ok("★ 前端 setPlcPlugNumber()：只写 pinText，不碰端口标签/addrText",
    /window\.setPlcPlugNumber = function/.test(interJs) &&
    /cell\.setAttrByPath\("pinText\/text", want\)/.test(interJs) &&
    !/setPlcPlugNumber[\s\S]{0,1200}?portProp\(/.test(interJs));

ok("★ 插头号写法归一：X20:8 → -X20:8（与 normalizeDistributedIoLayout 同口径）",
    /function normalizePlugNumber\(v\)/.test(interJs) &&
    /return head \+ ":" \+ m\[2\];/.test(interJs));

ok("★ nodeSelected / getCellDisplayInfo 两条通道都带 isPlcIo + plugNumber",
    (interJs.match(/\.\.\.plcPlugInfo\(cell\)/g) || []).length >= 2,
    "选中/变更 + 放置后拉实况都要有");

ok("★ 弹窗分段只在带插头号的元件上出现（IsDefinitionMode 与 IsPlcIo 双条件）",
    /SectionPlugNumber = "PLC 插头号"/.test(dlgVm) &&
    /if \(!IsDefinitionMode && IsPlcIo\) DisplaySectionItems\.Add\(SectionPlugNumber\)/.test(dlgVm));

ok("★ 弹窗 XAML 有独立 GroupBox 且绑 IsSectionPlugNumber（其他元件整段不渲染）",
    /Header="PLC 插头号"/.test(dlgXaml) &&
    /IsSectionPlugNumber, Converter=\{StaticResource BoolToVisibilityConverter\}/.test(dlgXaml));

ok("★★ 保存只在「改过」时下发（空值不能随手写回，否则一开一关就把插头号清了）",
    /private bool IsPlugNumberEdited/.test(dlgVm) &&
    /if \(IsPlcIo && \(IsPlugNumberEdited \|\| IsPlugNumber2Edited\)\)/.test(dlgVm),
    "两个插头号各自记「是否改过」，改哪个传哪个");

ok("★ 宿主通道 SetPlcPlugNumberFromDialogAsync 调 window.setPlcPlugNumber",
    /public async Task SetPlcPlugNumberFromDialogAsync/.test(mainVm) &&
    /window\.setPlcPlugNumber\(/.test(mainVm));

ok("★ SelectedComponentInfo 有 IsPlcIo / PlugNumber，且两条上报路径都回填",
    /public bool IsPlcIo/.test(coreModel) && /public string PlugNumber/.test(coreModel) &&
    /IsPlcIo = root\.TryGetProperty\("isPlcIo"/.test(mainVm) &&
    /info\.IsPlcIo = r\.TryGetProperty\("isPlcIo"/.test(mainVm));

// ───────────────────── ⑦ 2026-11-14 用户定版版面顺序 ─────────────────────
//   约定原文（用户口述）：
//     输入从上到下 = 端口 → 插头号(-X10:6) → 端口标签/连接点代号（绿色 I0.0）→ 功能文本（粉色）
//     输出从上到下与输入相反
//     模拟量：两个端口、插头号不同、连接点代号相同、功能文本只有一个，方向同数字量
//   ⇒ 这组断言盯的是**顺序与颜色分工**，不盯具体像素：改版面时它会红，改对了再绿。
const segStart = graphJs.indexOf("const DISTRIBUTED_IO_LAYOUT");
const seg = segStart < 0 ? "" : graphJs.slice(segStart, graphJs.indexOf("};", segStart));
const LAY = {};
["DI", "DQ", "AI", "AQ"].forEach(t => {
    const m = seg.match(new RegExp("PLC_Distributed_" + t + ":\\s*\\{([^}]*)\\}"));
    LAY[t] = m ? m[1] : "";
});
const layXY = (t, k) => {
    const m = LAY[t] && LAY[t].match(new RegExp("(?:^|[\\s{])" + k + ":\\s*\\[\\s*([0-9.]+),\\s*([0-9.]+)\\s*\\]"));
    return m ? [Number(m[1]), Number(m[2])] : null;
};
const portYsOf = (b) => {
    const m = b.match(/ys:\s*\[([^\]]+)\]/);
    return m ? m[1].split(",").map(s => Number(s.trim())) : [];
};

ok("★★★ 数字量**输入**从上到下：端口 → 插头号 → 连接点代号 → 功能文本",
    (() => {
        const p = layXY("DI", "pin"), a = layXY("DI", "addr"), f = layXY("DI", "func"), ys = portYsOf(di);
        return !!(p && a && f) && ys.length === 1 && ys[0] < p[1] && p[1] < a[1] && a[1] < f[1];
    })(),
    `port=${portYsOf(di)} pin=${layXY("DI", "pin")} addr=${layXY("DI", "addr")} func=${layXY("DI", "func")}`);

ok("★★★ 数字量**输出**从上到下与输入相反：功能文本 → 连接点代号 → 插头号 → 端口",
    (() => {
        const p = layXY("DQ", "pin"), a = layXY("DQ", "addr"), f = layXY("DQ", "func"), ys = portYsOf(dq);
        return !!(p && a && f) && ys.length === 1 && f[1] < a[1] && a[1] < p[1] && p[1] < ys[0];
    })(),
    `func=${layXY("DQ", "func")} addr=${layXY("DQ", "addr")} pin=${layXY("DQ", "pin")} port=${portYsOf(dq)}`);

ok("★★★ 模拟量**输入**：插头号/连接点代号各占一行两列（x=30/60），功能文本只一个且跨列居中",
    (() => {
        const p1 = layXY("AI", "pin"), p2 = layXY("AI", "pin2");
        const a1 = layXY("AI", "addr"), a2 = layXY("AI", "addr2");
        const f = layXY("AI", "func"), ys = portYsOf(ai);
        return !!(p1 && p2 && a1 && a2 && f)
            && p1[1] === p2[1] && p1[0] !== p2[0]        // 同一行、两列
            && a1[1] === a2[1] && a1[0] !== a2[0]
            && ys.length === 2 && ys[0] < p1[1] && p1[1] < a1[1] && a1[1] < f[1]
            && f[0] === (p1[0] + p2[0]) / 2;             // 功能文本跨两列居中
    })(),
    `pin=${layXY("AI", "pin")}/${layXY("AI", "pin2")} addr=${layXY("AI", "addr")}/${layXY("AI", "addr2")} func=${layXY("AI", "func")}`);

ok("★★★ 模拟量**输出**：方向与输入相反（功能文本 → 连接点代号 → 插头号 → 端口）",
    (() => {
        const p1 = layXY("AQ", "pin"), p2 = layXY("AQ", "pin2");
        const a1 = layXY("AQ", "addr"), a2 = layXY("AQ", "addr2");
        const f = layXY("AQ", "func"), ys = portYsOf(aq);
        return !!(p1 && p2 && a1 && a2 && f)
            && p1[1] === p2[1] && a1[1] === a2[1]
            && f[1] < a1[1] && a1[1] < p1[1] && p1[1] < ys[0]
            && f[0] === (p1[0] + p2[0]) / 2;
    })(),
    `func=${layXY("AQ", "func")} addr=${layXY("AQ", "addr")}/${layXY("AQ", "addr2")} pin=${layXY("AQ", "pin")}/${layXY("AQ", "pin2")} port=${portYsOf(aq)}`);

// 颜色分工：连接点代号绿、功能文本粉、插头号灰 —— 四个符号一致（用户口述里点明了三色）
ok("★★ 三色分工贯穿四个符号：连接点代号绿 / 功能文本粉 / 插头号灰",
    /addrText:\s*\{[^}]*fill:\s*"#10B981"/.test(di) && /addrText:\s*\{[^}]*fill:\s*"#10B981"/.test(dq) &&
    /aiw1:\s*\{[^}]*fill:\s*"#10B981"/.test(ai) && /aqw1:\s*\{[^}]*fill:\s*"#10B981"/.test(aq) &&
    [di, dq, ai, aq].every(b => /funcText:\s*\{[^}]*fill:\s*"#F472B6"/.test(b)) &&
    [di, dq, ai, aq].every(b => /pinText:\s*\{[^}]*fill:\s*"#94A3B8"/.test(b)),
    "绿色=连接点代号（= 端口标签 = PLC 地址）、粉色=功能文本、灰色=插头号");

ok("★ 模拟量符号用单行插头号 selector（pinText / pinText2），旧的两段拼接件（x10a/x10b/pin1/pin2）已移除",
    /selector:\s*"pinText"/.test(ai) && /selector:\s*"pinText2"/.test(ai) &&
    /selector:\s*"pinText"/.test(aq) && /selector:\s*"pinText2"/.test(aq) &&
    !/selector:\s*"x10a"/.test(ai) && !/selector:\s*"x10a"/.test(aq));

ok("★★ 模拟量旧快照迁移：x10a(-X10) + pin1(4) 拼成 pinText(-X10:4)（不迁就整个插头号消失）",
    /\[\s*"x10a",\s*"pin1",\s*S\.pin\[0\]\s*\]/.test(graphJs) &&
    /\[\s*"x10b",\s*"pin2",\s*S\.pin\[1\]\s*\]/.test(graphJs));

ok("★★ 自动编号：端口标签写**地址**（= 连接点代号），不再冒充插头号写成 X10:n",
    /node\.portProp\(p\.id, "attrs\/text\/text", addr\)/.test(plcJs) &&
    !/portProp\(p0\.id, "attrs\/text\/text", "X10:"/.test(plcJs));

ok("★ 模拟量自动编号：两端口连接点代号相同、插头号连续且不同（-X10:4 / -X10:5）",
    /const base = isAnalog \? \(4 \+ \(seq - 1\) \* 2\) : seq;/.test(plcJs) &&
    /setAttrByPath\("pinText2\/text",\s*"-X10:" \+ \(base \+ 1\)\)/.test(plcJs),
    "数字量一个插头号；模拟量每实例占两个连续端子号");

ok("★ 数字量符号不声明 pinText2（只有模拟量才有第二端口）",
    !/selector:\s*"pinText2"/.test(di) && !/selector:\s*"pinText2"/.test(dq));

ok("★ 前端 plcPlugInfo 同时返回两个插头号（pinText2 只在符号定义声明时才读）",
    /plugNumber2:/.test(interJs) && /selector === "pinText2"/.test(interJs) &&
    /window\.setPlcPlugNumber = function \(cellId, value, value2\)/.test(interJs));

ok("★ 弹窗第二个插头号输入框只在模拟量出现（绑 IsPlcIoAnalog）",
    /public bool IsPlcIoAnalog/.test(dlgVm) &&
    /IsPlcIoAnalog, Converter=\{StaticResource BoolToVisibilityConverter\}/.test(dlgXaml));

ok("★ SelectedComponentInfo 有 PlugNumber2，且两条上报路径都回填",
    /public string PlugNumber2/.test(coreModel) &&
    /PlugNumber2 = root\.TryGetProperty\("plugNumber2"/.test(mainVm) &&
    /info\.PlugNumber2 = r\.TryGetProperty\("plugNumber2"/.test(mainVm));

ok("★ 宿主 SetPlcPlugNumberFromDialogAsync 支持第二插头号（null = 前端完全不碰 pinText2）",
    /SetPlcPlugNumberFromDialogAsync\(SelectedComponentInfo info, string\? plugNumber, string\? plugNumber2 = null\)/.test(mainVm) &&
    /plugNumber2 == null \? "undefined"/.test(mainVm));

// ───────────────────── ⑧ 配色归一（三色分工对老图纸也要生效） ─────────────────────
ok("★★ 三色分工也参与归一：旧实例的 fill 跟随符号定义（灰插头号 / 绿代号 / 粉功能文本）",
    /putFill\(sel, "#94A3B8"\)/.test(graphJs) &&
    /putFill\(sel, "#10B981"\)/.test(graphJs) &&
    /putFill\(S\.func, "#F472B6"\)/.test(graphJs),
    "否则同一张图里「新放的粉、老的是灰白」，看着像两种符号");

ok("★ 配色归一走主题基准（写映射色 + 记深色基准），切一次白底再切回来颜色不变",
    /const want = \(light && typeof window\.resolveThemeColor === "function"\)/.test(graphJs) &&
    /cell\.__themeBaseAttrs\[sel \+ "\/fill"\] = base/.test(graphJs));

// ───────────────────── ⑨ 端口标签隐藏必须靠 CSS（JS 逐个设 display 会漏） ─────────────────────
//   实测：AI/AQ 新建时两个端口标签都在 —— 它们挂载晚于 normalize 那次 JS 执行。
//   ⇒ 规则必须写在样式表里，类挂在节点容器上，后挂载的元素自动命中。
ok("★★ 端口标签隐藏写在 CSS 里（类挂容器），不只靠 JS 逐个设 display:none",
    /\.distributed-io-hide-port-label \.x6-port-label/.test(canvasCss) &&
    /view\.container\.classList\.add\("distributed-io-hide-port-label"\)/.test(graphJs),
    "后挂载 / 新建的端口标签只有 CSS 规则能盖住");

console.log(out.join("\n"));
console.log(`\n合计：${pass} PASS / ${fail} FAIL`);
process.exit(fail ? 1 : 0);
