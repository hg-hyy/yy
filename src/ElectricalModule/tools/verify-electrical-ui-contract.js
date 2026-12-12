#!/usr/bin/env node
// ====
// 电气模块 UI / 交互 —— 静态契约验证
//
//   覆盖本轮三项报障里"浏览器探针之外"（或探针不好覆盖）的部分：
//     ① 导线框选命中：必须按**真实走线路径**判定，不能再用 edge.getBBox() 矩形
//        （X6 原生 Model.getEdgesInArea 就是矩形，而且对导线连"超集"都不是）
//     ② 「插入元件」对话框（HTML 符号库）标题栏必须与 WPF 主窗紫色一致
//     ③ 线号规则（前缀/起始/步长/位数）改完即生效：Ribbon 不再有「应用配置」按钮，
//        改由 WireRule.PropertyChanged 去抖自动下发
//     ④ 拐角（Corner）方向完备性：5 个方向 + leftBottom 几何 + rotateCorner 循环
//     ⑤ R10-R12 页树：端子/结构并入文档图表层级、图标悬浮提示层级类型、文档类型配色
//     ⑥ R9 安装板布置页只能用物理件（Graph_* 图形符号不得画在安装底板上）
//
//   运行时行为由 wiredrag-probe.html（真实 Chrome/Edge）验证；这里把源码级契约钉死，
//   防止以后有人把矩形命中、深灰标题栏、必点按钮再装回来。
//
//   用法：node verify-electrical-ui-contract.js
// ====

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const ROOT = resolve(__dirname, "../..");
const R = (p) => resolve(ROOT, p);

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const count = (hay, needle) => hay.split(needle).length - 1;
const read = (rel) => {
  if (!existsSync(R(rel))) throw new Error("文件不存在: " + rel);
  return readFileSync(R(rel), "utf8");
};

// ───────────────────────────────────────── ① 框选命中：按真实走线路径
const g1 = read("TestStudio/wwwroot/Electrical/js/1.graph.js");
ok("1.graph.js 安装了导线精确命中补丁（installPreciseEdgeRubberband）",
  /function installPreciseEdgeRubberband\(\)/.test(g1));
ok("覆盖 X6 的 Model.getEdgesInArea（框选连线的唯一入口）",
  /model\.getEdgesInArea\s*=\s*function/.test(g1));
ok("沿渲染路径采样（getPointAtLength）而不是包围盒",
  count(g1, "getPointAtLength") >= 1 && /edgeHitsRect/.test(g1));
ok("粗筛用的是\"视图容器 bbox\"（真实几何超集），不是 edge.getBBox()",
  /cb = view\.container\.getBBox\(\)/.test(g1) &&
  !/cb = edge\.getBBox\(\)/.test(g1));
ok("保留了 strict 语义（整条线落在框内才算）",
  /return strict \? allIn : hit;/.test(g1));
ok("暴露 window.__preciseEdgeRubberband 供探针/调试断言",
  /window\.__preciseEdgeRubberband\s*=/.test(g1));

// ───────────────────────────────────────── ② 插入对话框标题栏 = WPF 紫
const css = read("TestStudio/wwwroot/Electrical/css/canvas.css");
ok("canvas.css 里 .sl-header（插入对话框标题栏）用 WPF 紫 #77348b",
  /#symbol-lib-dialog \.sl-header\s*\{[^}]*background:\s*#77348b;/i.test(css));
ok("canvas.css 的 .sl-header 不再是深灰蓝 #111827",
  !/#symbol-lib-dialog \.sl-header\s*\{[^}]*background:\s*#111827;/i.test(css));

// 8 个电气弹窗全紫：5 个自绘标题栏 + 3 个系统标题栏（DWM 染色）
const dialogs = [
  ["AiAuditConfigDialog", "self"],
  ["AiCreateComponentDialog", "self"],
  ["AiGenerateDialog", "self"],
  ["ManualComponentDialog", "self"],
  ["ComponentPropertiesDialog", "self"],
  ["IoListConfirmDialog", "native"],
  ["PlcAssignmentDialog", "native"],
  ["TerminalStripDialog", "native"],
];
for (const [name, kind] of dialogs) {
  const xaml = read("ElectricalModule/Views/" + name + ".xaml");
  if (kind === "self") {
    ok("自绘标题栏弹窗 " + name + " 用 #77348b", /#77348b/i.test(xaml));
  } else {
    ok("系统标题栏弹窗 " + name + " 挂 PurpleCaption",
      /WindowCaptionBehavior\.PurpleCaption="True"/.test(xaml));
    ok("系统标题栏弹窗 " + name + " 声明 helpers 命名空间",
      /xmlns:helpers="clr-namespace:Shared\.Helpers;assembly=Shared"/.test(xaml));
  }
}
const capBehavior = read("Shared/Helpers/WindowCaptionBehavior.cs");
ok("WindowCaptionBehavior 用 DWM 35/36 染标题栏（COLORREF 0x00BBGGRR）",
  /DWMWA_CAPTION_COLOR|35/.test(capBehavior) && /0x00BBGGRR|BBGGRR/i.test(capBehavior));
ok("WindowCaptionBehavior 颜色源是资源 titleBar.background",
  /titleBar\.background/.test(capBehavior));

// ───────────────────────────────────────── ③ 线号规则：改完即生效
const ribbon = read("ElectricalModule/Views/ElectricalDesignView.xaml");
// 去掉 XAML 注释后再数，避免"注释里提到过应用配置"被误判
const ribbonCode = ribbon.replace(/<!--[\s\S]*?-->/g, "");
ok("Ribbon（整个视图）里已删除「应用配置」按钮",
  count(ribbonCode, "应用配置") === 0, "count=" + count(ribbonCode, "应用配置"));
ok("线号规则四个字段仍是双向实时绑定（PropertyChanged）",
  count(ribbon, "WireRule.Prefix, UpdateSourceTrigger=PropertyChanged") === 1 &&
  count(ribbon, "WireRule.StartNumber, UpdateSourceTrigger=PropertyChanged") === 1 &&
  count(ribbon, "WireRule.Step, UpdateSourceTrigger=PropertyChanged") === 1 &&
  count(ribbon, "WireRule.Digits, UpdateSourceTrigger=PropertyChanged") === 1);

const vm = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
ok("ViewModel 订阅 WireRule.PropertyChanged 自动下发",
  /WireRule\.PropertyChanged\s*\+=/.test(vm) &&
  /InitializeWireRuleLiveUpdate\(\)\s*;/.test(vm));
ok("自动下发走去抖计时器（不是每敲一键都发脚本）",
  /_wireRulePushTimer/.test(vm) && /DispatcherTimer/.test(vm));
ok("ExecuteApplyWireRuleAsync 支持 silent（自动触发不刷日志）",
  /ExecuteApplyWireRuleAsync\(bool silent = false\)/.test(vm) &&
  /if \(!silent\) LogService\.Instance\.AddLog/.test(vm));
ok("前/后缀预设按钮仍能用（ApplyWireRuleCommand 未删）",
  /ApplyWireRuleCommand\s*=\s*new DelegateCommand/.test(vm));

// 结构自检：这几处 C# 片段必须真的落在各自文件里，避免被"删按钮顺手删了 VM"
ok("线号规则仍会随图纸初始化下发一次（NavigationCompleted 里调用）",
  /await ExecuteApplyWireRuleAsync\(\);/.test(vm));

// ───────────────────────────────────────── ④ 拐角（Corner）方向完备性
//   EPLAN 拐角本质是"把导线折 90°"。正交平面上可用的 L 形组合共 6 种，
//   其中 {上,下} / {左,右} 是直线不是折角 → 真正需要 5 个方向：
//     topLeft{上,右} · topRight{上,左} · bottomRight{左,上} · bottomLeft{右,下}
//     · leftBottom{左,下}  ← Round 6 新增，补上"导线自左来、末端折向下"
//   最后这个正是「母线末端必须用拐角收口」的标准画法（母线向右走到底、下面挂分支），
//   此前只能借 bottomLeft（1 号端口在右边缘）绕过，来线会与折臂重叠 10px 且多出一截"过头"尾巴。
//   这里把方向表钉死，防止以后有人"精简"回去。
const sym = read("TestStudio/wwwroot/Electrical/js/2.symboldef.js");
const inter = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
const cornerBlock = sym.slice(
  sym.indexOf("const CORNER_DIRECTIONS = {"),
  sym.indexOf("window.CORNER_DIRECTIONS = CORNER_DIRECTIONS;")
);
const CORNER_DIRS = ["topLeft", "topRight", "bottomRight", "bottomLeft", "leftBottom"];
{
  const missing = CORNER_DIRS.filter((k) => !new RegExp("\\b" + k + ":\\s*\\{").test(cornerBlock));
  ok("CORNER_DIRECTIONS 含 5 个方向（Round 6 补齐 leftBottom）",
    missing.length === 0, missing.length ? "缺: " + missing.join(",") : "5/5");
  ok("leftBottom = 「左→下」折角：折线 M 0 10 L 10 10 L 10 20，端口 1 在左边缘 / 端口 2 在下边",
    /leftBottom:\s*\{[\s\S]*?d:\s*"M 0 10 L 10 10 L 10 20"[\s\S]*?id:\s*"1",\s*x:\s*0,\s*y:\s*10[\s\S]*?id:\s*"2",\s*x:\s*10,\s*y:\s*20/.test(cornerBlock));
  ok("rotateCorner 的 Tab 循环把 leftBottom 也纳入（5 向循环）",
    /dirs\s*=\s*\[\s*"topLeft",\s*"topRight",\s*"bottomRight",\s*"bottomLeft",\s*"leftBottom"\s*\]/.test(inter));
}

// ───────────────────────────────────────── ⑤ R10-R12 页树：文档图表层级 / 悬浮提示 / 文档类型配色
//   R10 端子（端子排总览 / 端子图表）与结构（结构标识符总览）是「文档图表」，
//       描述全工程对象清单，应与电缆物料清单同层挂在工程根节点下，不再按 = / + 物理结构分组。
//   R11 高层代号 / 位置代号 / 文档类型节点必须能用鼠标悬浮气泡看出"这是哪一层"，
//       而不是让用户对着 ≡ ▣ & 猜。
//   R12 文档类型图标原来所有类型共用同一枚 emoji「📑」—— 彩色 emoji 字形会吞掉
//       TextBlock.Foreground，导致 IconColor 完全失效，页树里所有文档类型都渲染成同一枚
//       红色书签，与原理图无从区分。改为**每种文档类型一个专属文本字形 + 专属颜色**。
const model = read("Core/Models/ElectricalModel.cs");

const gdtStart = vm.indexOf("GlobalDocumentTypes = new");
const gdtBlock = vm.slice(gdtStart, vm.indexOf("};", gdtStart));
{
  const need = ["Cover", "Contents", "BOM", "Cables", "Terminals", "Structure"];
  const missing = need.filter((k) => !new RegExp('"' + k + '"').test(gdtBlock));
  ok("R10 GlobalDocumentTypes 含 封面/目录/物料清单/电缆/端子/结构 六类",
    missing.length === 0, missing.length ? "缺: " + missing.join(",") : "6/6");
  ok("R10 端子 (Terminals) 已并入全局文档图表层级（与电缆物料清单同层）",
    /"Terminals"/.test(gdtBlock));
  ok("R10 结构 (Structure) 已并入全局文档图表层级（与电缆物料清单同层）",
    /"Structure"/.test(gdtBlock));
  ok("R10 globalPages 统一由 GlobalDocumentTypes 筛选",
    /globalPages\s*=\s*proj\.Pages\.Where\(t\s*=>\s*GlobalDocumentTypes\.Contains\(/.test(vm));
  ok("R10 旧的写死四类筛选（Cover/Contents/BOM/Cables）已删除",
    !/t\.DocType == "Cover" \|\| t\.DocType == "Contents"/.test(vm));
}

ok("R11 ProjectTreeNode 新增 ToolTipText 字段",
  /public string ToolTipText \{ get; set; \}/.test(model));
ok("R11 BuildNodeToolTip 覆盖 高层代号 (=) / 位置代号 (+) / 文档类型 (&) 三种层级",
  /"HigherLevel" => \$"高层代号/.test(vm) &&
  /"Location" => \$"位置代号/.test(vm) &&
  /"DocType" => \$"文档类型/.test(vm));
ok("R11 页树节点图标 TextBlock 绑定 ToolTip={Binding ToolTipText}",
  /Foreground="\{Binding IconColor\}"[\s\S]{0,200}?ToolTip="\{Binding ToolTipText\}"/.test(ribbon));
ok("R11 节点 Border 也带 ToolTip（整行可悬浮）",
  /Cursor="Hand"[\s\S]{0,160}?ToolTip="\{Binding ToolTipText\}"/.test(ribbon));

const dtvStart = vm.indexOf("private static (string Glyph, string Color) DocumentTypeVisual");
const dtvBlock = vm.slice(dtvStart, vm.indexOf("BuildNodeToolTip", dtvStart));
{
  const colors = [...dtvBlock.matchAll(/return \("[^"]+",\s*"(#[0-9A-Fa-f]{6})"\)/g)].map((m) => m[1].toUpperCase());
  const uniq = new Set(colors);
  ok("R12 每种文档类型一个专属字形（映射 ≥10 条）",
    colors.length >= 10, "mappings=" + colors.length);
  ok("R12 文档类型颜色不再全部相同（\"全红\"已消除）",
    uniq.size >= 8, "distinct=" + uniq.size);
  ok("R12 原理图 (EFS1) 保持红色标识",
    /case "EFS1":\s*return \("[^"]+",\s*"#F87171"\)/.test(dtvBlock));
  ok("R12 除原理图外没有第二个文档类型再用原理图红 #F87171",
    count(dtvBlock, "#F87171") === 1, "count=" + count(dtvBlock, "#F87171"));
  ok("R12 文档类型节点改用 DocumentTypeVisual 取字形与颜色",
    count(vm, "DocumentTypeVisual(") >= 3 &&
    /IconGlyph = docVisual\.Glyph/.test(vm) &&
    /IconGlyph = dVisual\.Glyph/.test(vm));
  ok("R12 旧的统一 emoji 📑 已不再用于文档类型节点",
    count(vm, 'IconGlyph = "📑"') === 0, "count=" + count(vm, 'IconGlyph = "📑"'));
}

// ───────────────────────────────────────── ⑥ R9：安装板布置页只能用「物理件」
//   安装板布置页画的是**实物平面图**：Graph_* 是原理图 / 前面板操作用的图形符号，
//   画到安装底板上语义就错了（图形符号 ≠ 现场实物）。为此补齐三个现场物理件符号，
//   并把泵房页上的 Graph_Switch_Selector / Graph_Button_EStop / Graph_Breaker_1P 换掉。
const graphdef = read("TestStudio/wwwroot/Electrical/js/3.graphdef.js");
const shortcuts = read("TestStudio/wwwroot/Electrical/js/11.shortcuts.js");
const catalog = read("ElectricalModule/Services/ElectricalCatalog.cs");
const builder = read("ElectricalModule/tools/build-demo-project.mjs");
const vdp = read("ElectricalModule/tools/verify-demo-project.js");

const PHYS = [
  ["Physical_Switch_Selector", 48, 48],
  ["Physical_Button_EStop", 48, 48],
  ["Physical_Breaker_1P", 44, 66],
];
for (const [id, w, h] of PHYS) {
  const start = graphdef.indexOf("SYMBOL_DEFS." + id + " = {");
  const body = start < 0 ? "" : graphdef.slice(start, graphdef.indexOf("\n};", start));
  ok("R9 3.graphdef.js 定义现场物理件 " + id, start >= 0);
  ok("R9 " + id + " 尺寸 " + w + "×" + h + " 且无电气端口（安装板物理件）",
    new RegExp("width:\\s*" + w + "\\b").test(body) &&
    new RegExp("height:\\s*" + h + "\\b").test(body) &&
    /ports:\s*\[\]/.test(body) &&
    /selector:\s*"label"/.test(body));
  ok("R9 符号库名称表收录 " + id + "（安装类）",
    new RegExp(id + ":\\s*\\{\\s*name:[^}]*安装类").test(shortcuts));
  ok("R9 WPF 元件目录收录 " + id,
    new RegExp('Id = "' + id + '"').test(catalog));
}

ok("R9 泵房安装板页不再使用任何 Graph_* 图形符号",
  !/n\("p(sw1|bt1|gm1|gm2)",\s*"Graph_/.test(builder));
ok("R9 泵房安装板页改用三个现场物理件（旋钮 / 急停 / 断路器）",
  /n\("psw1",\s*"Physical_Switch_Selector"/.test(builder) &&
  /n\("pbt1",\s*"Physical_Button_EStop"/.test(builder) &&
  /n\("pgm1",\s*"Physical_Breaker_1P"/.test(builder) &&
  /n\("pgm2",\s*"Physical_Breaker_1P"/.test(builder));
ok("R9 verify-demo-project.js 有「泵房页 = 纯物理件」契约",
  /需求 9（Round 6）：泵房安装板页 = 纯物理件/.test(vdp));
ok("R9 verify-demo-project.js 把 Physical_* 归入 graphic 族（不再误算进 schematic）",
  vdp.includes("Panel_|Physical_|Table_") && vdp.includes("Graph_|Panel_|Physical_"));

// ───────────────────────────────────────── ⑦ Ribbon DWG 导出：先选项目/图纸
const cadVm = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
const cadMethod = cadVm.slice(
  cadVm.indexOf("private async Task ExecuteExportCadDwgAsync()"),
  cadVm.indexOf("ExecuteScriptAsync 的返回值本身是一段 JSON")
);
ok("Ribbon DWG 导出不再因没有当前页而静默返回",
  !/ExecuteExportCadDwgAsync\(\)\s*\{\s*if \(_webView\?\.CoreWebView2 == null \|\| CurrentTab == null\) return;/.test(cadMethod));
ok("Ribbon DWG 导出先弹出 SelectCadPageDialog（Prism 非模态 Show，禁模态 ShowDialog）",
  /_dialogService\.Show\("SelectCadPageDialog"/.test(cadMethod) && !/new SelectCadPageDialog\(/.test(cadMethod));
ok("Ribbon DWG 导出会把选中的图纸页激活后再导出",
  /ContinueExportCadDwgAsync\(/.test(cadMethod) && /await ActivateDiagramTabForCadAsync\(page\)/.test(cadMethod));
ok("ActivateDiagramTabForCadAsync 会挂回未打开图纸并切换",
  /private async Task<bool> ActivateDiagramTabForCadAsync\(/.test(cadVm) &&
  /RegisterTabToActiveProject\(tab\)/.test(cadVm) &&
  /SwitchToTabSafelyAsync\(tab\)/.test(cadVm));
const cadPickerXaml = read("ElectricalModule/Views/SelectCadPageDialog.xaml");
ok("SelectCadPageDialog 同时提供项目下拉与图纸页列表（MVVM 绑定，无 x:Name 代码后遗症）",
  /ItemsSource="{Binding Projects}"/.test(cadPickerXaml) && /ItemsSource="{Binding Pages}"/.test(cadPickerXaml));
ok("SelectCadPageDialog 是纯 MVVM 标杆（AutoWireViewModel + 无 Click 事件）",
  /prism:ViewModelLocator.AutoWireViewModel="True"/.test(cadPickerXaml) && !/Click="/.test(cadPickerXaml));
ok("Ribbon DWG 提示文案已说明先选项目和图纸页",
  /ExportCadDwgCommand/.test(ribbon) &&
  /先选择项目和图纸页/.test(ribbon));

// ───────────────────────────────────────── ⑧ 图框文本双击就地编辑
//   根因回顾：双击分支长期只认 "Sheet_A3_Landscape" / "Sheet_Project_Cover" /
//   "Sheet_Directory_Page"，而 SYMBOL_DEFS 与落库数据用的是 "A3_Landscape" /
//   "Project_Cover" / "Directory_Page" —— 名字对不上，三个分支全是死代码，
//   双击标题栏文字毫无反应。下面把命名归一化契约钉死。
const interAll = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
const dblStart = interAll.indexOf('graph.on("node:dblclick"');
const dblBlock = interAll.slice(dblStart, interAll.indexOf('if (window.__isTableFormSymbolType', dblStart));
ok("标题栏双击分支用 __isTitleFrameSymbolType 判类型（不写死旧命名）",
  /__isTitleFrameSymbolType\(node\.data\?\.symbolType\)/.test(dblBlock) &&
  !/symbolType === "Sheet_A3_Landscape"/.test(dblBlock));
ok("封面/目录双击分支用 __isCoverSheetSymbolType / __isDirectorySheetSymbolType",
  /__isCoverSheetSymbolType\(node\.data\?\.symbolType\)/.test(dblBlock) &&
  /__isDirectorySheetSymbolType\(node\.data\?\.symbolType\)/.test(dblBlock));
ok("__isTitleFrameSymbolType 同时接受新旧两种命名（A3_Landscape / Sheet_A3_Landscape）",
  /\^\(Sheet_\)\?A\[0-9\]\+_Landscape\$\/\.test/.test(interAll));
ok("封面/目录命名归一化同时接受 Project_Cover / Sheet_Project_Cover 等",
  /t === "Project_Cover" \|\| t === "Sheet_Project_Cover"/.test(interAll) &&
  /t === "Directory_Page" \|\| t === "Sheet_Directory_Page"/.test(interAll));
ok("selector 反查支持同名文本就近匹配（__matchSelectorByText）",
  /window\.__matchSelectorByText = function/.test(interAll) &&
  dblBlock.includes("window.__matchSelectorByText(node, textElement)"));
ok("updateSheetTitleBlock 用 __findTitleBlockFrameNode 找图框（不再只认 A3_Landscape）",
  /window\.__findTitleBlockFrameNode = function/.test(interAll) &&
  /__findTitleBlockFrameNode\(\)/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
ok("zoomToFitGraph 不再写死 Sheet_A3_Landscape（按 isFrame/注册表判定整页）",
  !/symbolType === "Sheet_A3_Landscape"/.test(interAll));

// ───────────────────────────────────────── ⑨ 按项目批量导出 DWG
const batchVm = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
// ★ 2026-11-13 命令面收敛：整页属性回写改为「一份 patch → 前端 applyCellPatch 按序执行」，
//   下面若干断言的"规则"没变，只是执行体搬到了前端（本体仍在 VM 的 BuildDevicePropertiesPatch 装配）。
const patchJs = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
// ★ 2026-11-13 业务逻辑上移：设备台账抽取（准入/继承/复合设备展开）已搬到 Services，规则不变。
const ledgerCs = read("ElectricalModule/Services/ElectricalDeviceLedger.cs");
// ★ 2026-11-13 第三期「先拆状态再搬逻辑」：设备导航树构建（层级聚合/去重/筛选/复合设备展开）
//   已从 VM 搬到 Services，VM 只留守卫与集合挂载。下面若干设备树断言的**规则一条没改**，
//   只是判据源从 VM 改成构建器 —— 位置变了，规则仍在。
const treeCs = read("ElectricalModule/Services/ElectricalDeviceTreeBuilder.cs");
ok("批量导出选择项进入 VM 分支（整个项目所有图纸页）",
  /GetValue<bool>\("IsBatch"\)/.test(batchVm) &&
  /ContinueExportCadDwgAsync\(pickedPage, pickedProject, batch\)/.test(batchVm) &&
  /await ExecuteExportProjectCadDwgAsync\(project\)/.test(batchVm));
const batchMethod = batchVm.slice(
  batchVm.indexOf("private async Task ExecuteExportProjectCadDwgAsync("),
  batchVm.indexOf("private static string SanitizeFileName(")
);
ok("批量导出方法已实现（不是空壳）",
  /ElectricalCadPageMerger\.Merge\(/.test(batchMethod) &&
  /service\.ExportAsync\(/.test(batchMethod));
ok("批量导出逐页激活提几何（每页都过一次 exportCadEntities）",
  /ActivateDiagramTabForCadAsync\(page, silent: true\)/.test(batchMethod) &&
  /window\.exportCadEntities\(\);/.test(batchMethod));
ok("批量导出失败页不中断（累计到汇总里）",
  /failures\.Add\(/.test(batchMethod) && /failNote/.test(batchMethod));
ok("批量导出完成后还原用户原先在看的图纸与活跃项目",
  /var originalTab = CurrentTab;/.test(batchMethod) &&
  /var originalProject = ActiveProject;/.test(batchMethod) &&
  /SwitchToTabSafelyAsync\(originalTab\)/.test(batchMethod) &&
  /ActiveProject = originalProject;/.test(batchMethod));
ok("ActivateDiagramTabForCadAsync 支持 silent（批量不逐页弹窗）",
  /ActivateDiagramTabForCadAsync\(DiagramTabItem\? tab, bool silent = false\)/.test(batchVm));
const merger = read("ElectricalModule/Services/ElectricalCadPageMerger.cs");
ok("合并器把多页几何网格排布并加页眉标注",
  /public static MergeResult Merge\(/.test(merger) &&
  /baseY \+ b\.Height \+ headerHeight \* 0\.9/.test(merger));
ok("合并器平移覆盖全部图元类型（折线/圆/文本/线/点）",
  /string\.Equals\(type, "Circle"/.test(merger) &&
  /string\.Equals\(type, "Text"/.test(merger) &&
  /string\.Equals\(type, "Line"/.test(merger) &&
  /src\["vertices"\] is JsonArray verts/.test(merger));
ok("合并器 Circle/Text/LwPolyline 都做平移",
  /dst\["center"\] = Pt\(/.test(merger) && /dst\["position"\] = Pt\(/.test(merger) &&
  /dstVerts\[i\] = Pt\(/.test(merger));
ok("批量导出对话框标题说明是整项目导出",
  /批量导出项目「\{project\.ProjectName\}」的全部/.test(batchMethod));

// ───────────────────────────────────────── ⑩ 需求2/3：放置弹窗改 DevicePropertiesDialog + 右侧面板并入 Tab
ok("放置元件弹窗通道指向 DevicePropertiesDialog（Prism 非模态，带 PlacementMode/SelectedComponent/Host）",
  /_dialogService\.Show\("DevicePropertiesDialog", parameters, (async )?r =>/.test(batchVm) &&
  /"PlacementMode", true/.test(batchVm) &&
  /"SelectedComponent", canvasInfo/.test(batchVm) &&
  /"Host", this/.test(batchVm));
ok("放置弹窗确定后走统一回写通道 ApplyDevicePropertiesFromDialogAsync（禁裸 cell.setData 整体替换）",
  /(_ =|await )ApplyDevicePropertiesFromDialogAsync\(canvasInfo\);/.test(batchVm) &&
  /internal async Task ApplyDevicePropertiesFromDialogAsync\(SelectedComponentInfo info\)/.test(batchVm) &&
  /await ApplyCellPatchAsync\(info\.Id, BuildDevicePropertiesPatch\(info\)\)/.test(batchVm) &&
  /\["structure"\]\s*=/.test(batchVm) && /\["functionText"\]\s*=/.test(batchVm) &&
  /call\("updateCellStructure"/.test(patchJs) && /call\("updateCellFunctionText"/.test(patchJs));
const devXaml = read("ElectricalModule/Views/DevicePropertiesDialog.xaml");
const devVm = read("ElectricalModule/ViewModels/DevicePropertiesDialogViewModel.cs");
// ★ 2026-10-27 用户定版：删除「元件(画布)」Tab，属性键值表并入**第一个 Tab**（元件名称下方）
ok("DevicePropertiesDialog 已删除「元件(画布)」Tab，属性表并入第一个 Tab",
  !/Header="元件\(画布\)"/.test(devXaml) &&
  !/IsCanvasTabSelected/.test(devXaml) &&
  /ItemsSource="\{Binding CanvasComponent\.Attributes\}"/.test(devXaml) &&
  /Command="\{Binding AddCanvasAttributeCommand\}"/.test(devXaml) &&
  /Command="\{Binding DataContext\.RemoveCanvasAttributeCommand/.test(devXaml));
ok("放置/双击**共用同一个窗口**：统一入口 ShowDevicePropertiesCoreAsync（同参数/同回写通道）",
  /private Task ShowDevicePropertiesCoreAsync\(SelectedComponentInfo canvasInfo, string symbolName, bool placementMode\)/.test(batchVm) &&
  /await ShowDevicePropertiesCoreAsync\(canvasInfo, displayName, placementMode: true\);/.test(batchVm) &&
  /await ShowDevicePropertiesCoreAsync\(canvasInfo, canvasInfo\.SymbolName \?\? "", placementMode: false\);/.test(batchVm) &&
  /_dialogService\.Show\("DevicePropertiesDialog", parameters, (async )?r =>/.test(batchVm));
ok("4 个 Tab 在放置场景全部保留（每个 Tab 的功能都可用）",
  count(devXaml, "Visibility=\"{Binding IsPlacementMode, Converter={StaticResource InverseBoolToVisConverter}}\"") === 0 &&
  /<TabItem Header="\{Binding ComponentTabHeader\}">/.test(devXaml) &&
  /Header="显示"/.test(devXaml) &&
  /Header="符号数据\/功能数据"/.test(devXaml) &&
  /Header="部件"/.test(devXaml) &&
  count(devXaml, "<TabItem") === 5);   // 4 个静态 Tab + 控制箱（条件显示）
// ★ 2026-10-27 用户定版：结构标识符统一走「完整设备标识符」右侧的 ...（不再单列高层/位置输入行）
ok("结构标识符编辑入口 = 完整设备标识符右侧 ...（EditFullDeviceTagCommand → FullDeviceTagDialog）",
  /Command="\{Binding EditFullDeviceTagCommand\}"/.test(devXaml) &&
  /Text="\{Binding FullDeviceTag, Mode=OneWay\}"/.test(devXaml) &&
  !/Text="\{Binding CanvasComponent\.HigherLevelFunction/.test(devXaml) &&
  !/Text="\{Binding CanvasComponent\.MountingLocation/.test(devXaml));
ok("位置/高层代号选择器嵌套走 Prism Show(SelectStructureIdentifierDialog)（非模态）",
  /_dialogService\.Show\("SelectStructureIdentifierDialog", p, r =>/.test(devVm) &&
  /IdentifierPickerType\.HigherLevel/.test(devVm) &&
  /IdentifierPickerType\.Location/.test(devVm) &&
  /ResolveStructureManager\(\)/.test(devVm));
ok("画布 Tab 属性键值表支持增删行 + 端子专属编辑区 + 保存到画布",
  /Command="\{Binding AddCanvasAttributeCommand\}"/.test(devXaml) &&
  /Command="\{Binding DataContext\.RemoveCanvasAttributeCommand/.test(devXaml) &&
  /IsTerminalCanvas/.test(devXaml) &&
  /Command="\{Binding SaveCanvasPropsCommand\}"/.test(devXaml) &&
  /(_ =|await )_host\.ApplyDevicePropertiesFromDialogAsync\(CanvasComponent\);/.test(devVm));
ok("放置场景「不再自动弹窗」勾选项回传（SuppressNext）",
  /IsChecked="\{Binding SuppressNext, Mode=TwoWay\}"/.test(devXaml) &&
  /IsPlacementMode/.test(devXaml));

// ───────────────────────────────────────── ⑬ 「显示」Tab 用真实图形属性（需求2）
ok("「显示」Tab 绑定真实图形属性（位号/规格 的 X·Y·字号·颜色 + 旋转角度）",
  /Text="\{Binding CanvasComponent\.LabelX/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.LabelY/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.LabelFontSize/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.LabelColorHex/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.SpecX/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.SpecFontSize/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.SpecColorHex/.test(devXaml) &&
  /Text="\{Binding CanvasComponent\.RotationAngle/.test(devXaml));
ok("「显示」Tab 已无硬编码假值（1.80 mm / -6.00 mm / 0.00° 等）",
  !/1\.80 mm/.test(devXaml) && !/-6\.00 mm/.test(devXaml) && !/-3\.84 mm/.test(devXaml));
// ★ 2026-10-23 用户要求按钮去重：「应用到画布」删除，统一走底部「应用(A)」= ApplyCommand
//   + ApplyCanvasSideEffects（线宽/线颜色/XY/尺寸/格兰头与确定同一条下发通道）；重置移到顶部。
ok("「显示」Tab 提供 重置 / 左右旋转 命令，应用走底部 ApplyCommand + ApplyCanvasSideEffects",
  /Command="\{Binding ResetDisplayCommand\}"/.test(devXaml) &&
  /Command="\{Binding RotateLeftCommand\}"/.test(devXaml) &&
  /Command="\{Binding RotateRightCommand\}"/.test(devXaml) &&
  /Command="\{Binding ApplyCommand\}"/.test(devXaml) &&
  /ApplyCanvasSideEffects/.test(read("ElectricalModule/ViewModels/DevicePropertiesDialogViewModel.cs")));
ok("铁律⑦：placeCableMarker 原理图拦截（Cable_Marker 仅限 system，原理图用 Cable_Definition_Line）",
  /placeCableMarker = function[\s\S]{0,400}CURRENT_SHEET_KIND !== "system"/.test(read("TestStudio/wwwroot/Electrical/js/5.interactions.js")));
ok("铁律⑦：蓝图铁律检查含图纸类型↔电缆符号双向断言",
  /铁律⑦/.test(read("Agent/Templates/DefaultSkills/electrical-schematic-gen/runtime/blueprint.mjs")));
ok("前端提供真实图形回写函数（updateCellDisplayProps / setCellRotation）",
  /window\.updateCellDisplayProps = function/.test(read("TestStudio/wwwroot/Electrical/js/5.interactions.js")) &&
  /window\.setCellRotation = function/.test(read("TestStudio/wwwroot/Electrical/js/5.interactions.js")));
ok("宿主统一回写通道包含显示排版与角度（displayProps + rotation）",
  /\["displayProps"\]\s*=/.test(batchVm) && /\["rotation"\]\s*=/.test(batchVm) &&
  /if \(info\.HasDisplayInfo\)/.test(batchVm) &&
  /call\("updateCellDisplayProps"/.test(patchJs) && /call\("setCellRotation"/.test(patchJs));

// ───────────────────────────────────────── ⑭ 「部件」Tab：订货号 + 部件汇总表（需求3）
ok("「部件」Tab 表格含「订货号」列且可增删行",
  /Header="订货号"/.test(devXaml) &&
  /Command="\{Binding AddPartCommand\}"/.test(devXaml) &&
  /Command="\{Binding RemovePartCommand\}"/.test(devXaml) &&
  /SelectedItem="\{Binding SelectedPart, Mode=TwoWay\}"/.test(devXaml));
ok("「生成部件汇总表」按钮绑定 GeneratePartsSummaryCommand（导出本表 CSV）",
  /Command="\{Binding GeneratePartsSummaryCommand\}"/.test(devXaml) &&
  /private void OnGeneratePartsSummary\(\)/.test(devVm) &&
  /序号,部件编号,订货号,数量/.test(devVm) &&
  /new UTF8Encoding\(true\)/.test(devVm));
ok("部件行模型含订货号/部件变量/项目单位数量（ComponentPartRow）",
  /public string OrderNumber \{ get => _orderNumber/.test(read("Core/Models/ElectricalModel.cs")) &&
  /public string PartVariable \{ get => _partVariable/.test(read("Core/Models/ElectricalModel.cs")) &&
  /public int UnitQty \{ get => _unitQty/.test(read("Core/Models/ElectricalModel.cs")));
ok("对话框内不再用阻塞式 MessageBox（改用内联 StatusMessage，避免模态消息循环阻断 WebView2）",
  !/MessageBox\.Show/.test(devVm) && /public string StatusMessage/.test(devVm));

// ───────────────────────────────────────── ⑯ 部件数据落盘（BOM persistence，2026-10-17）
//   链路：对话框 Model.Parts → SaveModel 同步进 SelectedComponentInfo.Parts →
//   宿主 updateCellParts 覆盖式写 cell.data.parts → graph.toJSON() 序列化进图纸 JSON →
//   存盘 / 重开图纸 → getCellDisplayInfo 回读 → TryFill 回填 → 开窗回显。闭环才叫落盘。
const interactions = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
const coreModel = read("Core/Models/ElectricalModel.cs");
ok("前端提供 updateCellParts 落盘通道（写 cell.data.parts，走 mergeCellData 合并写）",
  /window\.updateCellParts = function \(cellId, partsJson\)/.test(interactions) &&
  /window\.mergeCellData\(cell, \{ parts: parts \}\)/.test(interactions));
ok("getCellDisplayInfo 回读 parts（开窗回显已存部件；字段缺失 = 空数组）",
  /parts: Array\.isArray\(data\.parts\) \? data\.parts : \[\]/.test(interactions));
ok("宿主统一回写通道含部件表（覆盖式写 cell.data.parts，随图纸 JSON 存档）",
  /\["parts"\]\s*=/.test(batchVm) && /call\("updateCellParts"/.test(patchJs));
ok("parts 载荷跨边界前被序列化（只给数组字面量 → JS JSON.parse 抛错 → 误抹空部件）",
  /call\("updateCellParts", \[cellId, JSON\.stringify\(p\.parts\)\]\)/.test(patchJs));
// ★ 2026-10-17 实锤坑：匿名类型成员若投影成 PascalCase（"PartNumber"），JS 读 p.partNumber
//   全得 undefined → 被当空编号占位行过滤 → cell.data.parts 写空数组 = "应用无效+再打开丢失"。
//   成员必须小写开头（与 updateCellDisplayProps 的 x/y/fontSize/color 同款约定）。
//   跨边界字段名另有运行时验证：tools/verify-parts-bridge.js（抽真实 JS 函数配桩实跑）。
ok("宿主 updateCellParts 载荷匿名类型成员全部 camelCase（PascalCase 会被 JS 过滤成空数组）",
  /partNumber = p\.PartNumber/.test(batchVm) &&
  /orderNumber = p\.OrderNumber/.test(batchVm) &&
  /count = p\.Count/.test(batchVm) &&
  /partVariable = p\.PartVariable/.test(batchVm) &&
  /unitQty = p\.UnitQty/.test(batchVm) &&
  /manufacturer = p\.Manufacturer/.test(batchVm) &&
  /supplier = p\.Supplier/.test(batchVm));
ok("JS updateCellParts 字段读取兼容 camelCase/PascalCase 双形态（防静默清空回归）",
  /const pick = \(o, \.\.\.keys\)/.test(interactions) &&
  /pick\(p, "partNumber", "PartNumber"\)/.test(interactions));
ok("前端 updateCellParts 兼容字符串/数组两种入参（容错防抹空）",
  /if \(Array\.isArray\(partsJson\)\) list = partsJson;/.test(interactions));
ok("TryFillDisplayInfoFromCanvasAsync 把 parts 回填进 SelectedComponentInfo（开窗即回显）",
  /"parts", out var pe/.test(batchVm));
ok("对话框 SaveModel 把 Model.Parts 同步进画布实例（应用 / 确定两条路都覆盖）",
  /CanvasComponent\.Parts\.Clear\(\);/.test(devVm) &&
  /foreach \(var p in Model\.Parts\)/.test(devVm));
ok("SelectedComponentInfo / DeviceDefinitionModel 均带 Parts 集合（画布 + 设备库双落点）",
  /public ObservableCollection<ComponentPartRow> Parts \{ get; \} = new\(\);/.test(coreModel) &&
  /public List<ComponentPartRow> Parts \{ get => _parts; set => SetProperty/.test(coreModel));
ok("建档链路把对话框部件带入设备库条目（entry.Parts.Add，随 .elecproj 持久化）",
  /entry\.Parts\.Add\(new ComponentPartRow/.test(batchVm));
ok("设备库 DeviceDefinitions 带 setter（STJ 不反序列化只读集合，get-only 重启即被吞空）",
  /private ObservableCollection<DeviceDefinitionModel> _deviceDefinitions = new\(\);/.test(coreModel) &&
  /public ObservableCollection<DeviceDefinitionModel> DeviceDefinitions/.test(coreModel) &&
  !/DeviceDefinitions \{ get; \} = new\(\);/.test(coreModel));
ok("「部件」Tab 不再预置演示行 LC1N2501M5N（空表 = 未分配部件，防假数据落盘）",
  !/Model\.Parts\.Add\(new ComponentPartRow \{ PartNumber = "LC1N2501M5N"/.test(devVm));

// ───────────────────────────────────────── ⑱ DataGrid 暗黑单元格样式（失焦选中行不泛白，2026-10-17）
//   根因：WPF 默认 DataGridRow 模板失焦时把选中行刷成 SystemColors.InactiveSelectionHighlightBrush
//   （浅色主题 Windows = #F0F0F0 白），且由行模板 VSM 驱动、样式触发器压不住（像素级实测）。
//   解法：单元格 IsSelected 触发器给不透明暗蓝 #172554，铺满整行盖住行模板的白。
const controlStyles = read("Shared/Resources/ControlStyles.xaml");
ok("共享 DialogDataGridCellStyle 存在（IsSelected → 不透明暗蓝 #172554，盖住行模板系统白）",
  /x:Key="DialogDataGridCellStyle" TargetType="DataGridCell"/.test(controlStyles) &&
  /<Trigger Property="IsSelected" Value="True">/.test(controlStyles) &&
  /Value="#172554"/.test(controlStyles));
ok("DevicePropertiesDialog 全部 DataGrid 引用 DialogDataGridCellStyle（部件/BOM、功能数据、属性表）",
  count(devXaml, 'CellStyle="{StaticResource DialogDataGridCellStyle}"') >= 2);
ok("其余电气对话框 DataGrid 统一引用 DialogDataGridCellStyle（同一缺陷不逐窗复报）",
  ["DesignateConnectionsDialog", "FilterConfigDialog", "IoListConfirmDialog", "PageClassificationDialog",
   "PagePropertiesDialog", "PlcAssignmentDialog", "StructureIdentifierDialog", "TerminalStripDialog"]
    .every((n) => count(read("ElectricalModule/Views/" + n + ".xaml"), 'CellStyle="{StaticResource DialogDataGridCellStyle}"') >= 1) &&
  count(read("ElectricalModule/Views/ProjectPropertiesDialog.xaml"), 'CellStyle="{StaticResource DialogDataGridCellStyle}"') === 4);

// ───────────────────────────────────────── ⑮ GroupBox 边框美化（需求4）
ok("新增对话框 GroupBox 卡片样式 DialogGroupBoxStyle（圆角卡片 + 亮色小标题；★ 已移除左侧强调竖条）",
  /x:Key="DialogGroupBoxStyle"/.test(read("Shared/Resources/ControlStyles.xaml")) &&
  /CornerRadius="6"/.test(read("Shared/Resources/ControlStyles.xaml")) &&
  !/<Rectangle Grid.Column="0" Fill="#38BDF8"/.test(read("Shared/Resources/ControlStyles.xaml")) &&
  !/<ColumnDefinition Width="3"/.test(read("Shared/Resources/ControlStyles.xaml")));
ok("六个含 GroupBox 的电气对话框统一套用 DialogGroupBoxStyle",
  count(read("ElectricalModule/Views/DevicePropertiesDialog.xaml"), "BasedOn=\"{StaticResource DialogGroupBoxStyle}\"") === 1 &&
  count(read("ElectricalModule/Views/FunctionDefinitionDialog.xaml"), "BasedOn=\"{StaticResource DialogGroupBoxStyle}\"") === 1 &&
  count(read("ElectricalModule/Views/ConnectionNumberingConfigDialog.xaml"), "BasedOn=\"{StaticResource DialogGroupBoxStyle}\"") === 1 &&
  count(read("ElectricalModule/Views/IoListConfirmDialog.xaml"), "BasedOn=\"{StaticResource DialogGroupBoxStyle}\"") === 1 &&
  count(read("ElectricalModule/Views/ReportBlockStartPageDialog.xaml"), "BasedOn=\"{StaticResource DialogGroupBoxStyle}\"") === 1 &&
  count(read("ElectricalModule/Views/DesignateConnectionsDialog.xaml"), "BasedOn=\"{StaticResource DialogGroupBoxStyle}\"") === 1);

// ───────────────────────────────────────── ⑪ 需求4：功能定义建档（端子排/母线/普通设备）
ok("设备树新建链路：功能定义 → DevicePropertiesDialog(DefinitionMode) → 建档入设备库",
  /_dialogService\.Show\("FunctionDefinitionDialog", fnParams, r1 =>/.test(batchVm) &&
  /"DefinitionMode", true/.test(batchVm) &&
  /proj\.DeviceDefinitions\.Add\(entry\)/.test(batchVm) &&
  /SaveCurrentWorkspaceToDisk\(\);/.test(batchVm) &&
  /RefreshProjectTree\(\);/.test(batchVm));
ok("建档四类分明（端子排/电缆/母线/其他元件 按功能定义名判定）",
  /isTerminalStrip = string\.Equals\(func\.Name, "TerminalStripDef"/.test(batchVm) &&
  /isBusbar = string\.Equals\(func\.Name, "BusbarDef"/.test(batchVm) &&
  /isCable = string\.Equals\(func\.Name, "CableDef"/.test(batchVm) &&
  /IsTerminalStrip = isTerminalStrip/.test(batchVm) &&
  /IsBusbar = isBusbar/.test(batchVm) &&
  /IsCable = isCable/.test(batchVm));
ok("新建「...」入口唯一（四类定义在功能定义对话框里选，不堆右键菜单；树空白处 + 节点两处挂同一命令）",
  count(read("ElectricalModule/Views/ElectricalDesignView.xaml"), "Path=Data.CreateDeviceFromNavCommand}") === 2 &&
  !/Path=Data\.CreateTerminalStripCommand\}/.test(read("ElectricalModule/Views/ElectricalDesignView.xaml")) &&
  !/Path=Data\.CreateCableCommand\}/.test(read("ElectricalModule/Views/ElectricalDesignView.xaml")) &&
  !/Path=Data\.CreateBusbarCommand\}/.test(read("ElectricalModule/Views/ElectricalDesignView.xaml")) &&
  !/Path=Data\.CreateDeviceDefinitionCommand\}/.test(read("ElectricalModule/Views/ElectricalDesignView.xaml")));
ok("功能定义对话框支持 PresetName 预置并缓存目录树（选中项引用稳定）",
  /parameters\.GetValue<string>\("PresetName"\)/.test(read("ElectricalModule/ViewModels/FunctionDefinitionDialogViewModel.cs")) &&
  /_nodes \?\?= FunctionDefinitionCatalog\.GetFullTree\(\)/.test(read("ElectricalModule/ViewModels/FunctionDefinitionDialogViewModel.cs")) &&
  /FindLeaf\(Nodes, preset!\)/.test(read("ElectricalModule/ViewModels/FunctionDefinitionDialogViewModel.cs")));
const projModel = read("Core/Models/ElectricalModel.cs");
ok("工程模型持有设备库集合（随 .elecproj 持久化；★ 必须带 setter，STJ 不反序列化只读集合）",
  /public ObservableCollection<DeviceDefinitionModel> DeviceDefinitions/.test(projModel) &&
  /private ObservableCollection<DeviceDefinitionModel> _deviceDefinitions = new\(\);/.test(projModel) &&
  !/DeviceDefinitions \{ get; \} = new\(\);/.test(projModel) &&
  /public class DeviceDefinitionModel : BindableBase/.test(projModel) &&
  /public string KindBadge => IsTerminalStrip \? "端子排"/.test(projModel));
const mainXaml = read("ElectricalModule/Views/ElectricalDesignView.xaml");
ok("左侧「设备」导航新增工程设备库列表（绑定 DeviceDefinitions，显示类型徽标）",
  /ItemsSource="\{Binding DeviceDefinitions\}"/.test(mainXaml) &&
  /Text="\{Binding KindBadge\}"/.test(mainXaml) &&
  /Text="\{Binding DisplayTag\}"/.test(mainXaml));
ok("主 VM 暴露 DeviceDefinitions（随 ActiveProject 切换重算）",
  /public ObservableCollection<DeviceDefinitionModel> DeviceDefinitions =>/.test(batchVm) &&
  /ActiveProject\?\.DeviceDefinitions \?\? _emptyDeviceDefinitions/.test(batchVm));

// ───────────────────────────────────────── ⑫ 需求5：关联参考跳转（宿主链路）
ok("宿主消费 navigateToCrossReference 且脱离 WebView2 回调再执行（BeginInvoke 切 UI 队列）",
  /case "navigateToCrossReference":/.test(batchVm) &&
  /jumpDispatcher\.BeginInvoke\(/.test(batchVm) &&
  /JumpToCrossReferenceAsync\(jumpPageIndex, jumpColumn, jumpToken, jumpLabel\)/.test(batchVm));
ok("跳转实现：按 pageIndex 找页 → 挂回 Tab → 切页 → focusCellByLabel 定位（有界重试）",
  /private async Task JumpToCrossReferenceAsync\(int pageIndex/.test(batchVm) &&
  /RegisterTabToActiveProject\(page\)/.test(batchVm) &&
  /await SwitchToTabSafelyAsync\(page\)/.test(batchVm) &&
  /window\.focusCellByLabel\(/.test(batchVm));
const crossJs = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
const crossCss = read("TestStudio/wwwroot/Electrical/css/canvas.css");
ok("前端基建：focusCellByLabel（按位号选中+居中+金色闪烁）+ .cell-jump-flash 样式",
  /window\.focusCellByLabel = function/.test(crossJs) &&
  /\.cell-jump-flash rect/.test(crossCss) &&
  /stroke: #facc15/.test(crossCss));
ok("结构/功能文本落 cell.data 走 mergeCellData（禁整体 setData 抹掉 symbolType/attributes）",
  /window\.updateCellStructure = function/.test(crossJs) &&
  /window\.mergeCellData\(cell, \{ higherLevel: h, location: l, docType: t \}\)/.test(crossJs) &&
  /window\.updateCellFunctionText = function/.test(crossJs));

// ★ 2026-10-27 用户要求「=高层 +位置 &文档类型 -位号 严格关联」：
//   完整标识符必须带 & 段（旧实现拼 =2+CAB1-QF0，缺文档类型）。
// ★★ 用户 2026-10-27 定版：「完整设备标识符」= =高层代号 +位置代号 -设备标识符，
//   **不含 & 文档类型段**（& 是页/文档级的第三层结构，只在项目树里做 +位置 的子层）。
//   上一版按 IEC 四段硬塞 & ⇒ 被判定"完整设备标识符错误"。
ok("完整设备标识符三段（=高层代号 +位置代号 -位号，不含 &）",
  /const full = \(h \? "=" \+ h : ""\) \+ \(l \? "\+" \+ l : ""\) \+ tagPart;/.test(crossJs) &&
  !/\$"&\{DocType\}"/.test(read("Core/Models/ElectricalModel.cs")) &&
  /return \$"\{h\}\{l\}\{d\}";/.test(read("Core/Models/ElectricalModel.cs")) &&
  /\["structure"\] = new[\s\S]{0,160}?higher = info\.HigherLevelFunction/.test(batchVm));

// ★★ 2026-10-27 用户报障：结构标识符「改名后保存无效」。
//   根因：结构库只是"代号→描述"的字典，页与图元各存自己的 =/+/&；
//   只改字典不级联引用 ⇒ 图上还是旧代号，下次 SyncStructureIdentifiersFromCanvas 又把旧代号加回库。
// ★ 2026-10-27：Prism 对话框参数回传有丢包路径 ⇒ 再走一条"共享 List 接收器"通道
ok("结构标识符改名清单走共享接收器（RenameSink，双保险）",
  /"RenameSink", renameSink/.test(batchVm) &&
  /_sink\.AddRange\(ops\)/.test(read("ElectricalModule/ViewModels/StructureIdentifierDialogViewModel.cs")) &&
  /renameSink\.Count > 0 \? renameSink : null/.test(batchVm));

ok("结构标识符改名级联（对话框产出 Renames → 宿主写回 页/图元/设备库/当前画布）",
  /window\.__renameStructureCode = function/.test(crossJs) &&
  /__rebuildFullTagText = function/.test(crossJs) &&
  /"Renames", ops/.test(read("ElectricalModule/ViewModels/StructureIdentifierDialogViewModel.cs")) &&
  /GetValue<List<StructureRename>>\("Renames"\)/.test(batchVm) &&
  /await ApplyStructureRenamesAsync\(ops\)/.test(batchVm) &&
  /pg\.JsonContent = rx\.Replace/.test(batchVm) &&
  /window\.__renameStructureCode\(/.test(batchVm));

// ★ 选择器里的空括号：XAML 不得再用 StringFormat '({0})'（描述为空会渲染成 "()"）
// ★★ 2026-10-27 用户报障「页7不高亮 / N/PE 不流动 / 拐点等出现端口圆圈」
{
  const br2 = read("TestStudio/wwwroot/Electrical/js/7.bridge.js");
  const css2 = read("TestStudio/wwwroot/Electrical/css/canvas.css");

  // ① 总闸派生：没有显式 closed=false 就算合闸；无开关的页不被卡住
  ok("总闸派生默认合闸（closed!==false）+ 无开关不阻断",
    /if \(\(\(\(n\.getData && n\.getData\(\)\) \|\| \{\}\)\.closed\) !== false\) anyClosed = true;/.test(br2) &&
    /window\.__manual\.qf = \(total === 0\) \? true : anyClosed;/.test(br2));

  // ② 图纸打开复位开关（运行态不跨会话，否则带着上次的分闸位置 ⇒ 整页不亮）
  ok("loadDiagram 后就位复位开关为合闸（data.closed=false 不跨会话）",
    /if \(d\.closed === false\) \{ try \{ window\.mergeCellData\(n, \{ closed: true \}\); \}/.test(br2) &&
    /window\.__refreshSwitchRoles\(\)/.test(br2));

  // ③ N/PE/0V 回流干线：不作电源种子，但做受限 BFS 参与流动着色（不穿透控制元件）
  ok("N/PE/0V 回流干线参与通电着色（受限 BFS，不穿透控制元件）",
    /const retSeeds = \(graph\.getNodes\(\) \|\| \[\]\)\.filter/.test(br2) &&
    /if \(other && !isControlEl\(other\) && !seen2\.has\(other\.id\)\) q2\.push\(other\);/.test(br2));

  // ⑱ 2026-10-28 用户定版：**控制回路看元件通断（开关/断路器/接触器/继电器触点）；
  //    负载回路看 PLC 输出**。PLC 输出模块 = 受控电源点（通道=1 才通），
  //    且 N/0V/PE 是电流终点（不导通），否则无向 BFS 会从回流侧把负载点亮。
  ok("控制回路按元件通断、负载回路按 PLC 输出（DQ 受控 / 回流端不导通）",
    /if \(\/PLC_Distributed_DI\|PLC_Input\|PLC_CPU\/i\.test\(t\)\) return false;/.test(br2) &&
    /if \(\/PLC_Distributed_DQ\|PLC_Output\/i\.test\(t\)\) \{/.test(br2) &&
    /const bit = window\.__channelBitOf\(cell\);/.test(br2) &&
    /isReturn|__potentialLabelOf\(cell\)/.test(br2));

  // ⑰ 2026-10-28 用户设计定版：PLC 是一个设备（设备标识符 A1），分布式 IO 是其组成部分，
  //    通道统一写「A1.<通道地址>」⇒ 解析必须支持"剥设备标识符、按通道地址唯一匹配"。
  ok("通道寻址支持「设备标识符.通道地址」（__lookupChannel 剥前缀 + 前缀匹配）",
    /window\.__lookupChannel = function/.test(br2) &&
    /const cand = parts\.slice\(1\)\.join\("\."\);/.test(br2) &&
    /cand\.slice\(-\(k\.length \+ 1\)\) === "\." \+ k/.test(br2));

  // ⑯ 2026-10-28 用户定版（纠正上一版）：**输入(DI) 看 UI 电路是否导通；输出(DQ) 才看 PLC 位**。
  //    两者都按 PLC 位会让输入侧与图纸回路表现不一致（用户明确判错）。
  ok("输出(DQ)亮度以 PLC 位为准；输入(DI)按 UI 回路是否导通",
    /const reportedKeys = new Set\(\);/.test(br2) &&
    /const hasBit = chanMatch\(reportedKeys\);/.test(br2) &&
    /if \(hasBit && \/Output\|_DQ\/i\.test\(mt\)\) \{/.test(br2) &&
    /setCellViewClass\(mod, "cell-live-energized", bitOn\)/.test(br2));

  // ⑬ 2026-10-28 用户定版：**信号映射只映射 PLC IO 通道**，格式「设备标识符.连接点代号」
  //    （PLC1.Q0.0 / PLC1.I0.2）；左侧=UI 通道地址，右侧=PLC 实际地址。不再用"元件 ID + 端口"。
  ok("信号映射按通道寻址（__channelIndex 支持 位号.通道 / 纯通道；解析含端口文字）",
    /window\.__channelIndex = function/.test(br2) &&
    /const k2 = tag \+ "\." \+ tx;/.test(br2) &&
    /txKey && txKey === termKey/.test(br2));

  // ⑭ 输出通道=1 ⇒ 从模块正向送电；输入通道=1 ⇒ 反向走到电位/中断点（电位也可以是中断点）
  ok("通道送电（paintChannelPath：负载为终点、电位/中断点点亮即停、断点不闭合）",
    /const paintChannelPath = function \(mod\)/.test(br2) &&
    /const isPot = \/Potential_\(Definition\|Connection\)_Point\|Busbar\|InterruptionPoint\|InterconnectionPoint\/i\.test\(t\);/.test(br2) &&
    /if \(!isLoad && !isPot && !window\.__isConducting\(other\)\) return;/.test(br2));

  // ⑮ 面板列已改（不再有「元件 ID」/「端口」两列）
  {
    const plcXaml = read("ElectricalModule/Views/PlcCommDialog.xaml");
    ok("信号映射面板列 = 通道（设备标识符.连接点代号） + PLC 地址",
      !/Header="元件 ID"/.test(plcXaml) && !/Header="端口"/.test(plcXaml) &&
      /Header="通道（设备标识符\.连接点代号）"/.test(plcXaml));
  }

  // ⑩ 2026-10-28 用户定版（电流传播元规则）：按「设备标识符.连接点代号」在部件内部导流；
  //    多极元件（三相断路器/电机）1↔2 / 3↔4 / 5↔6，端子排等"整件等电位"必须全互连。
  ok("端口级电流传播（__portPairOf 只对多极元件配对，端子排/母线全互连）",
    /window\.__portPairOf = function/.test(br2) &&
    /const vertical = cnt\.top === cnt\.bottom && cnt\.top >= 2;/.test(br2) &&
    /if \(!vertical && !horizontal\) return null;/.test(br2) &&
    /const allow = \(!inPort \|\| !pairPort\) \? true/.test(br2) &&
    /inPortOf\.set\(String\(other\.id\)/.test(br2));

  // ⑪ 2026-10-28：PLC 模块的亮灭**只由通道位/下游负载决定**，收尾闸门不得撤色
  //    （旧闸门把模块当"下游节点"复核 ⇒ 整页模块全灭、相邻导线被清 = 用户「页9 错乱」）
  ok("收尾闸门跳过 PLC 模块（模块亮灭只由通道位决定）",
    /if \(\/PLC_Distributed\|PLC_Input\|PLC_Output\|PLC_CPU\/i\.test\(t0\)\) return;/.test(br2));

  // ⑫ 2026-10-28：DI 通道亮 = 该输入回路有电流 ⇒ 不只按钮，接触器/热继辅助触点也算
  ok("DI 判据含接触器/热继辅助触点（KM1 反馈输入）",
    /Button_\|Switch_\|Contact\|FR_Contact\|FR_Thermal\|ThermalRelay\/i\.test\(t2\)\) \{ btns\.push/.test(br2) &&
    /return window\.__isConducting\(c\);/.test(br2));

  // ⑧ 2026-10-28：热继右键必须有「动作 / 复位」（铁律 66）。
  //   ★ 同日修正：状态改为**按元件登记**（`__manual.frTripped[cellId]=true`），
  //     旧布尔写法与 runtime-state 的对象形态混用，`!!{}` 恒 true ⇒ 触点永不闭合。
  //   ★ 2026-11-03：主极与 95/96 是不同 cell，所以除 cellId 还要登记"位号"键（tag:FR1）。
  {
    const rm = read("TestStudio/wwwroot/Electrical/js/12.rightmenu.js");
    ok("热继右键「动作/复位」（FR 系列，按元件写 __manual.frTripped 并重绘）",
      /热继已动作/.test(rm)
      && /window\.__frTrippedOf \? window\.__frTrippedOf\(node\)/.test(rm)
      && /const key = String\(node\.id\);/.test(rm)
      && /m\[key\] = true;/.test(rm) && /delete m\[key\];/.test(rm)
      && /m\["tag:" \+ tag\] = true;/.test(rm));
  }

  // ★ 2026-10-28：`frTripped` 两种形态归一（布尔 / 对象），且触点撤色闸门存在
  ok("frTripped 归一（__frTrippedAny/__frTrippedOf）+ 触点随线圈撤色闸门（__syncContactsToCoils）",
    /window\.__frTrippedAny = function/.test(br2)
    && /window\.__frTrippedOf = function/.test(br2)
    && /window\.__syncContactsToCoils = function/.test(br2)
    && /if \(!tg2 \|\| tagLit\[tg2\]\) return;/.test(br2));

  // ⑨ 2026-10-28：门控必须以**画布实时开关状态**为准（图纸 JSON 的 closed 是旧值）
  ok("跨页门控以画布实时开关状态为准（_uiSwitchStates 覆盖 JSON）",
    /_uiSwitchStates\[sgId\] = sgClosed/.test(batchVm) &&
    /foreach \(var kvS in _uiSwitchStates\) closedOf\[kvS\.Key\] = kvS\.Value;/.test(batchVm) &&
    /if \(!closedOf\.TryGetValue\(kv\.Key, out var isClosed\) \|\| isClosed\) continue;/.test(batchVm));

  // ⑥ 2026-10-28：电源链分组必须**跨 2~3 跳**（电源→导线→拐点→中断点），1 跳永远成不了组
  ok("电源链分组改 3 跳受限 BFS（前后端同口径，不穿控制元件）",
    /for \(let hop = 0; hop < 3 && frontier\.length; hop \+= 1\)/.test(br2) &&
    /__isControlForGroup/.test(br2) &&
    /for \(int hopS = 0; hopS < 3 && frontierS\.Count > 0; hopS\+\+\)/.test(batchVm));

  // ⑦ 2026-10-28：开关运行态按页合并（整文件覆盖会把别的页的分闸状态抹掉）
  ok("开关运行态按页合并写盘（switchIds + MergeRuntimeStateByPage → 服务里的合并算法）",
    /switchIds/.test(br2) &&
    /MergeRuntimeStateByPage/.test(batchVm) &&
    /ElectricalRuntimeStateStore\.Merge\(/.test(batchVm) &&
    /sw\.Remove\(id\)/.test(read("ElectricalModule/Services/ElectricalRuntimeStateStore.cs")));

  // ⑤ 切运行模式 / 打开图纸后必须**自动重绘**一次（否则无 PLC I/O 的页永远不亮）
  ok("运行模式切换与图纸加载后自动重绘（不再等用户点开关）",
    /if \(window\.__runMode\) \{\s*\n\s*try \{ if \(window\.__liveAllowed\(\)\) window\.applyManualState\(\); \}/.test(br2) &&
    /if \(window\.__runMode && \(!window\.__liveAllowed \|\| window\.__liveAllowed\(\)\)\) \{\s*\n\s*window\.applyManualState\(\);/.test(br2));

  // ④ 拐点/电位点/母线：端口圆点永久透明（电位色只染符号本身）
  ok("拐点/电位点/母线定义的端口圆点透明（no-port-dot）",
    /const NO_DOT = \/\^\(Corner\|TNode\|/.test(br2) &&
    /classList\.toggle\("no-port-dot"/.test(br2) &&
    /\.x6-cell\.no-port-dot \.x6-port-body circle,/.test(css2));
}

ok("结构标识符选择器：描述为空不渲染空括号（DescriptionDisplay）",
  /Text="\{Binding DescriptionDisplay\}"/.test(read("ElectricalModule/Views/SelectStructureIdentifierDialog.xaml")) &&
  !/StringFormat='\(\{0\}\)'/.test(read("ElectricalModule/Views/SelectStructureIdentifierDialog.xaml")) &&
  /DescriptionDisplay =>/.test(read("Core/Models/ElectricalModel.cs")));

// ───────────────────────────────────────── ⑯ 只读 DP 选择桥修复 + 放置中断点弹窗
const treeSelCs = read("ElectricalModule/Infrastructure/TreeViewSelection.cs");
ok("TreeViewSelection 不再给只读的 TreeView.SelectedItem 赋值（原 InvalidOperationException 根因）",
  !/tv\.SetValue\(TreeView\.SelectedItemProperty/.test(treeSelCs) &&
  !/SelectedItemProperty,\s*e\.NewValue\);\s*\n\s*tv\.SelectedItemChanged \+=/.test(treeSelCs));
ok("VM → View 同步改走容器 IsSelected（折叠分支逐级展开 + Loaded 优先级延迟补同步）",
  /item\.IsSelected = true;/.test(treeSelCs) &&
  /item\.UpdateLayout\(\);/.test(treeSelCs) &&
  /_pending\[tv\] = target;/.test(treeSelCs) &&
  /ScheduleRetry\(tv, attempt \+ 1\)/.test(treeSelCs) &&
  /DispatcherPriority\.Loaded/.test(treeSelCs));
const placeInterJs = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
const skipDialogBlock = (placeInterJs.match(/const skipDialog =[\s\S]*?;/) || [""])[0];
ok("放置任意可放置图元都弹属性对话框（T节点/端子/中断点/电缆定义线/电位定义点/设备连接点 全部移出排除名单）",
  skipDialogBlock.length > 0 &&
  !/InterruptionPoint|Terminal|TNode|Cable_Definition_Line|Potential_Definition_Point|Device_Connection_Point/
    .test(skipDialogBlock) &&
  /st === "Cable_Marker"/.test(skipDialogBlock) &&
  /type: "componentPlaced"/.test(placeInterJs));
ok("属性对话框第一个 Tab 标题 = 元件名称（绑定 ComponentTabHeader，不再写死「线圈」）",
  /<TabItem Header="\{Binding ComponentTabHeader\}">/.test(devXaml) &&
  !/<TabItem Header="线圈">/.test(devXaml) &&
  /public string ComponentTabHeader/.test(devVm) &&
  /RaisePropertyChanged\(nameof\(ComponentTabHeader\)\);/.test(devVm));
ok("放置场景开窗前先取画布真实显示参数（getCellDisplayInfo → HasDisplayInfo，防旋转角被归零）",
  /await TryFillDisplayInfoFromCanvasAsync\(canvasInfo\);/.test(batchVm) &&
  /JSON\.stringify\(window\.getCellDisplayInfo\(/.test(batchVm) &&
  /info\.HasDisplayInfo = true;/.test(batchVm) &&
  /info\.RotationAngle = r\.TryGetProperty\("rotation"/.test(batchVm) &&
  /window\.getCellDisplayInfo = function/.test(placeInterJs));

// ─────────────── ⑰ 设备导航器（EPLAN 设备树 / IEC 81346）───────────────
const designXaml = read("ElectricalModule/Views/ElectricalDesignView.xaml");
const designCs = read("ElectricalModule/Views/ElectricalDesignView.xaml.cs");
const graphJs = read("TestStudio/wwwroot/Electrical/js/1.graph.js");

// 1. 「切换不了」的根因：XAML 绑定了 VM 上并不存在的 ActiveNavTab（绑定静默失败 → 点页签写不进 VM）
ok("二级导航页签有真实 VM 属性支撑（ActiveNavTab 存在，否则 IsChecked 绑定静默失败＝切换不了）",
  /public int ActiveNavTab/.test(batchVm) &&
  /if \(!SetProperty\(ref _activeNavTab, value\)\) return;/.test(batchVm) &&
  /if \(value == 1\) _ = RebuildDeviceTreeFromCanvasAsync\(\);/.test(batchVm));

ok("页 / 设备 两个页签同组且双向绑定（GroupName=EplanNavMode + Mode=TwoWay）",
  (designXaml.match(/GroupName="EplanNavMode"/g) || []).length === 2 &&
  /ConverterParameter=0, Mode=TwoWay\}/.test(designXaml) &&
  /ConverterParameter=1, Mode=TwoWay\}/.test(designXaml));

// 2. 设备树内容：项目 → = 高层代号 → + 位置代号 → - 设备
ok("设备树按 IEC 81346 聚合：项目根 + 无结构标识符区(按位置聚合) + = 高层代号 → + 位置代号 → - 设备",
  /NodeType = "Project"/.test(treeCs) &&
  /NodeType = "HigherLevel"/.test(treeCs) &&
  /DisplayText = string\.IsNullOrEmpty\(hDesc\) \? \$\"≡ \{hGrp\.Key\}\"/.test(treeCs) &&
  /isUnassigned \? "无结构标识符"/.test(treeCs) &&
  /BuildLocationNode\(/.test(treeCs) &&
  /NodeType = "Device"/.test(treeCs));

ok("设备树并入「工程设备库」未放置实体（已定义即上树，未放置用灰色 □ 图标区分）",
  /foreach \(var def in project\.DeviceDefinitions\)/.test(treeCs) &&
  /IsPlaced: false/.test(treeCs) &&
  /IconGlyph = dev\.IsPlaced \? "■" : "□"/.test(treeCs));

// 实测数据驱动的三条硬约束（否则设备树必被几何图元淹没 / 全掉进「无结构标识符」）
ok("设备准入剔除几何·标注·表格·安装板图元（Corner/TNode/中断点/TextNote + A3_/Table_/Panel_ 前缀）",
  /public static bool IsRealDeviceSymbol/.test(ledgerCs) &&
  /NonDeviceSymbolTypes/.test(ledgerCs) &&
  /"Corner", "TNode", "Wire_Jumper"/.test(ledgerCs) &&
  /"TextNote", "InterruptionPoint", "Potential_Definition_Point"/.test(ledgerCs) &&
  /"A0_", "A1_", "A2_", "A3_", "A4_", "Table_", "Panel_", "Frame"/.test(ledgerCs) &&
  /if \(!IsRealDeviceSymbol\(symbolType, label\)\) continue;/.test(ledgerCs));

ok("结构代号缺省时继承图纸（实测 315/315 图元 data.higherLevel 为空，结构全在页上，不继承就全掉进「无结构标识符」）",
  /if \(string\.IsNullOrWhiteSpace\(hLevel\)\) hLevel = page\.HigherLevel \?\? "";/.test(ledgerCs) &&
  /if \(string\.IsNullOrWhiteSpace\(loc\)\) loc = page\.Location \?\? "";/.test(ledgerCs));

ok("同一设备的多重表示去重（按 结构+位号，原理图表示优先于 Graph_ 2D 布局表示）",
  /var byKey = new Dictionary<string, DeviceEntry>\(StringComparer\.OrdinalIgnoreCase\)/.test(treeCs) &&
  /if \(oldIsGraph && !eIsGraph\) byKey\[key\] = e;/.test(treeCs) &&
  /public static string FormatDeviceTag/.test(treeCs));

ok("设备树有真实生效的筛选器（DeviceFilterIndex 双向绑定 ComboBox.SelectedIndex，不再是「未激活」）",
  /SelectedIndex="\{Binding DeviceFilterIndex, Mode=TwoWay/.test(designXaml) &&
  !/- 未激活 -/.test(designXaml) &&
  /entries = filterIndex switch/.test(treeCs));

// 3. 刷新链路：RefreshProjectTree 末尾联动 + 切页签/手动刷新前先软刷画布
ok("设备树重建走「先软刷当前画布再重建」，且页树刷新时惰性联动",
  /private async Task RebuildDeviceTreeFromCanvasAsync\(\)/.test(batchVm) &&
  /await FlushActiveCanvasSoftAsync\(\);/.test(batchVm) &&
  /private async Task FlushActiveCanvasSoftAsync\(\)/.test(batchVm) &&
  /RefreshDeviceTree\(\);\s*\n    \}/.test(batchVm) &&
  /if \(!force && ActiveNavTab != 1\) return;/.test(batchVm));

// 4. 双击设备 → 画布聚焦高亮（Border 无 MouseDoubleClick → 判定挂 TreeView + 反查 DataContext）
ok("双击设备节点直接定位（TreeView.MouseDoubleClick + 反查 DeviceTreeNode + 执行 LocateDeviceCommand）",
  /MouseDoubleClick="DeviceNavigatorTree_MouseDoubleClick"/.test(designXaml) &&
  /private void DeviceNavigatorTree_MouseDoubleClick/.test(designCs) &&
  /FindDataContext<DeviceTreeNode>/.test(designCs) &&
  /vm\.LocateDeviceCommand\.Execute\(node\)/.test(designCs) &&
  // 旧的「单击即定位」触发器必须已删除（用户要求的是双击）；
  // 注意：右键菜单里的「🎯 定位到图纸」是显式菜单项，不算单击触发器
  !/EventName="MouseLeftButtonUp"[\s\S]{0,300}LocateDeviceCommand/.test(designXaml));

ok("设备页签提供手动刷新按钮（RefreshDeviceTreeCommand）",
  /Command="\{Binding RefreshDeviceTreeCommand\}"/.test(designXaml) &&
  /RefreshDeviceTreeCommand = new DelegateCommand\(\(\) => _ = RebuildDeviceTreeFromCanvasAsync\(\)\);/.test(batchVm));

ok("定位链路完整：找页 → 不在 Tab 栏则挂回 → 切页 → 有界重试 focusCellByIdOrLabel",
  /RegisterTabToActiveProject\(page\)/.test(batchVm) &&
  /await SwitchToTabSafelyAsync\(page\);/.test(batchVm) &&
  /window\.focusCellByIdOrLabel\(/.test(batchVm));

ok("前端提供 focusCellByIdOrLabel（id 精确命中 → 位号兜底 + 居中 + 金色闪烁 + 复用 click 上报口径）",
  /window\.focusCellByIdOrLabel = function \(cellId, label\)/.test(placeInterJs) &&
  /window\.emitCellSelection = function \(cell\)/.test(placeInterJs) &&
  /graph\.on\("cell:click", \(\{ cell \}\) => \{/.test(placeInterJs) &&
  /graph\.getCellById\(key\)/.test(placeInterJs));

// ─────────────── ⑱ 设备树右键：任意节点新建 + 删除设备（图纸同步删除）───────────────
//  ① 用户报障：「右键新建位置错误，应该是在设备树的任意节点上，而不是设备这个按钮本身」
//     → 「新建」必须从「设备」页签 RadioButton 的 ContextMenu 挪到 ItemTemplate 的 Border 上，
//       并把被点中的 DeviceTreeNode 通过 CommandParameter 传给 VM（据此继承 = 高层 + 位置）。
//  ② 需求：右键删除设备，图纸上同步删除。
const navDeviceBtnBlock = (() => {
  const i = designXaml.indexOf('Content="设备"');
  if (i < 0) return "";
  const j = designXaml.indexOf("</UniformGrid>", i);
  return designXaml.slice(i, j < 0 ? i + 600 : j);
})();
const deviceTreeXaml = (() => {
  const i = designXaml.indexOf('x:Name="DeviceNavigatorTree"');
  if (i < 0) return "";
  const j = designXaml.indexOf("</TreeView>", i);
  return designXaml.slice(i, j < 0 ? designXaml.length : j);
})();
const nodeMenuBlock = (() => {
  const i = deviceTreeXaml.indexOf("<Border.ContextMenu>");
  if (i < 0) return "";
  const j = deviceTreeXaml.indexOf("</Border.ContextMenu>", i);
  return deviceTreeXaml.slice(i, j < 0 ? deviceTreeXaml.length : j);
})();

ok("设备树「新建」挂在树节点模板上（不再挂在「设备」页签按钮的 ContextMenu 上）",
  navDeviceBtnBlock.length > 0 && !/ContextMenu/.test(navDeviceBtnBlock) &&
  nodeMenuBlock.length > 0 &&
  /Path=Data\.CreateDeviceFromNavCommand}/.test(nodeMenuBlock) &&
  /CommandParameter="\{Binding\}"/.test(nodeMenuBlock));

ok("树空白处右键同样可新建（TreeView.ContextMenu，等价于在工程根下建无结构标识符设备）",
  /<TreeView\.ContextMenu>/.test(deviceTreeXaml) &&
  count(deviceTreeXaml, "Path=Data.CreateDeviceFromNavCommand}") === 2);

ok("节点右键菜单提供「删除设备」（仅设备节点可见：CanDelete + BoolToVisibilityConverter）",
  /Path=Data\.DeleteDeviceFromTreeCommand}/.test(nodeMenuBlock) &&
  /CommandParameter="\{Binding\}"/.test(nodeMenuBlock) &&
  /Visibility="\{Binding CanDelete, Converter=\{StaticResource BoolToVisibilityConverter\}\}"/.test(nodeMenuBlock));

ok("DeviceTreeNode 扩结构上下文与删除能力（HLevel / Location / CanDelete）",
  /public bool CanDelete => NodeType == "Device";/.test(projModel) &&
  /public string HLevel \{ get; set; \} = "";/.test(projModel) &&
  /public string Location \{ get; set; \} = "";/.test(projModel) &&
  /HLevel = hGrp\.Key,/.test(treeCs) &&
  /HLevel = hLevelCode \?\? "",/.test(treeCs) &&
  /HLevel = dev\.HLevel \?\? "",/.test(treeCs));

ok("新建设备继承右键节点的结构标识符（= 高层 + 位置，写死的 =2+4 已移除）",
  /public DelegateCommand<DeviceTreeNode> CreateDeviceFromNavCommand \{ get; \}/.test(batchVm) &&
  /new DelegateCommand<DeviceTreeNode>\(node => ExecuteCreateDeviceFromNav\(node\)\)/.test(batchVm) &&
  /var hLevel = \(node\?\.HLevel \?\? ""\)\.Trim\(\);/.test(batchVm) &&
  /var location = \(node\?\.Location \?\? ""\)\.Trim\(\);/.test(batchVm) &&
  /private static string BuildStructureTag/.test(batchVm) &&
  /BuildStructureTag\(hLevel, location\) \+ nextTag/.test(batchVm) &&
  /HigherLevel = hLevel,/.test(batchVm) &&
  !/FullDeviceTag = \$"=2\+4\{nextTag\}"/.test(batchVm));

ok("删除设备链路：扫全部图纸收落点 → 逐页切过去 deleteCellById → 落回 Tab → 清设备库 → 回原图重建",
  /public DelegateCommand<DeviceTreeNode> DeleteDeviceFromTreeCommand \{ get; \}/.test(batchVm) &&
  /new DelegateCommand<DeviceTreeNode>\(node => _ = ExecuteDeleteDeviceFromTreeAsync\(node\)\)/.test(batchVm) &&
  /private async Task ExecuteDeleteDeviceFromTreeAsync\(DeviceTreeNode\? node\)/.test(batchVm) &&
  /targets\.Add\(\(page, e\.CellId\)\)/.test(batchVm) &&
  /if \(await DeleteCellByIdAsync\(t\.CellId\)\) deleted\+\+;/.test(batchVm) &&
  /await FlushActiveCanvasToTabAsync\(\);/.test(batchVm) &&
  /proj\.DeviceDefinitions\.RemoveAt\(i\)/.test(batchVm) &&
  /RefreshDeviceTree\(force: true\);/.test(batchVm) &&
  /private async Task<bool> DeleteCellByIdAsync\(string\? cellId\)/.test(batchVm) &&
  /window\.deleteCellById\(/.test(batchVm));

ok("结构节点（项目/= 高层/+ 位置）不提供删除，防一次性误删整片设备",
  /if \(node\.NodeType != "Device"\)/.test(batchVm) &&
  /是结构节点，请展开后对具体设备右键删除/.test(batchVm));

ok("前端 deleteCellById：id 精确删除 + 顺带清掉挂在它上面的导线（不留悬空断线）+ 清选中 + 通知宿主",
  /window\.deleteCellById = function \(cellId\)/.test(placeInterJs) &&
  /graph\.getConnectedEdges\(hit\)\.forEach\(\(edge\) => toRemove\.add\(edge\)\)/.test(placeInterJs) &&
  /graph\.removeCells\(Array\.from\(toRemove\)\)/.test(placeInterJs) &&
  /postToHost\(\{ type: "nodeSelected", id: null \}\)/.test(placeInterJs) &&
  /scheduleJunctionUpdate\(\)/.test(placeInterJs));


// ══════════════════════════════════════════════════════════════════════
// ⑲ 符号变量（EPLAN Variant A~H） · 复合设备展开（端子排/母线/电缆） · 设备树原厂视觉
// ══════════════════════════════════════════════════════════════════════

ok("前端定义 8 种标准符号变量矩阵（变量 A ~ H，各含 label/ref 排版与对齐）",
  /window\.SYMBOL_VARIANTS_MAP = \{/.test(graphJs) &&
  ["变量 A","变量 B","变量 C","变量 D","变量 E","变量 F","变量 G","变量 H"]
    .every(v => graphJs.includes('"' + v + '":')) &&
  /label: \{ x: \d+, y: -?\d+, anchor: "\w+" \}/.test(graphJs) &&
  /ref: \{ x: \d+, y: -?\d+, anchor: "\w+" \}/.test(graphJs));

ok("applySymbolVariant 只重排文字排版、绝不动图元方向（不含 rotate / 角度写入）",
  /window\.applySymbolVariant = function \(cellId, variantName = "变量 A"\)/.test(graphJs) &&
  /cell\.setAttrByPath\("label\/x"/.test(graphJs) &&
  /cell\.setAttrByPath\("ref\/x"/.test(graphJs) &&
  !/\.rotate\(/.test(graphJs.slice(graphJs.indexOf("window.applySymbolVariant = function"), graphJs.indexOf("window.getCellVariant = function"))));

ok("applySymbolVariant 以「变量 A」为基准做**相对位移**（不同尺寸符号不会跳位；选 A 时位移恒为 0）",
  /const BASE = window\.SYMBOL_VARIANTS_MAP\["变量 A"\];/.test(graphJs) &&
  /base\.label\.x \+ \(layout\.label\.x - BASE\.label\.x\)/.test(graphJs) &&
  /base\.label\.y \+ \(layout\.label\.y - BASE\.label\.y\)/.test(graphJs));

ok("applySymbolVariant 同时写 attrs 与 data.textLayouts（否则「显示」Tab 自定义排版下改变量没反应）",
  /cell\.setAttrByPath\("label\/x", labelPos\.x\)/.test(graphJs) &&
  /const tl = data\.textLayouts;/.test(graphJs) &&
  /merge\(\{ textLayouts: Object\.assign\(\{\}, tl, patch\) \}\)/.test(graphJs));

ok("applySymbolVariant 用合并写回（禁整体 setData，否则抹掉 symbolType / attributes）",
  (() => {
    const seg = graphJs.slice(graphJs.indexOf("window.applySymbolVariant = function"),
                              graphJs.indexOf("window.getCellVariant = function"));
    return /if \(typeof window\.mergeCellData === "function"\) window\.mergeCellData\(cell, patch\);/.test(seg) &&
           !/cell\.setData\(\s*data\s*\)/.test(seg);
  })());

ok("前端提供 getCellVariant（从未设置过返回空串 = 原厂默认排版）",
  /window\.getCellVariant = function \(cellId\)/.test(graphJs) &&
  /\(cell\.getData\(\) \|\| \{\}\)\.currentVariant \|\| ""/.test(graphJs));

ok("DeviceFullPropertyModel 提供 Variant + 8 项 VariantOptions（下拉数据源）",
  /public string Variant/.test(model) &&
  /public IReadOnlyList<string> VariantOptions/.test(model) &&
  /"变量 A", "变量 B", "变量 C", "变量 D",/.test(model) &&
  /"变量 E", "变量 F", "变量 G", "变量 H"/.test(model));

ok("属性对话框「符号数据」Tab 的变量下拉双向绑 Model.Variant / Model.VariantOptions",
  /ItemsSource="\{Binding Model\.VariantOptions\}"/.test(devXaml) &&
  /SelectedItem="\{Binding Model\.Variant, Mode=TwoWay\}"/.test(devXaml) &&
  /Text="变量: \(V\)"/.test(devXaml));

ok("换变量即实时预览（Model.PropertyChanged → Host.PreviewSymbolVariantAsync，无需点确定）",
  /Model\.PropertyChanged \+= OnModelPropertyChanged;/.test(devVm) &&
  /e\.PropertyName != nameof\(DeviceFullPropertyModel\.Variant\)/.test(devVm) &&
  /_host\.PreviewSymbolVariantAsync\(CanvasComponent\.Id, Model\.Variant\)/.test(devVm) &&
  /_suppressVariantPreview/.test(devVm));

ok("主 VM 提供 PreviewSymbolVariantAsync（只发排版、不落盘，可随选随调）",
  /internal async Task PreviewSymbolVariantAsync\(string\? cellId, string\? variantName\)/.test(batchVm) &&
  /window\.applySymbolVariant\(/.test(batchVm));

ok("回写通道下发 applySymbolVariant，且「从未设置过」时跳过（不拿变量 A 偏移平白挪位）",
  /if \(!string\.IsNullOrWhiteSpace\(info\.SymbolVariant\)\)/.test(batchVm) &&
  /\["symbolVariant"\] = info\.SymbolVariant/.test(batchVm) &&
  /call\("applySymbolVariant"/.test(patchJs));

ok("开窗回显符号变量：getCellDisplayInfo 带 variant → TryFillDisplayInfoFromCanvasAsync 回填",
  /variant: data\.currentVariant \|\| "",/.test(placeInterJs) &&
  /r\.TryGetProperty\("variant", out var vr\)/.test(batchVm) &&
  /info\.SymbolVariant = v!;/.test(batchVm));

ok("复合设备分类：Terminal/Graph_Terminal=端子排、*Busbar*=母线、Cable_Definition_Line=电缆",
  /public static string ClassifyComposite\(string\? symbolType\)/.test(ledgerCs) &&
  /st\.Equals\("Terminal", StringComparison\.OrdinalIgnoreCase\)/.test(ledgerCs) &&
  /st\.Equals\("Graph_Terminal", StringComparison\.OrdinalIgnoreCase\)/.test(ledgerCs) &&
  /st\.Contains\("Busbar", StringComparison\.OrdinalIgnoreCase\)/.test(ledgerCs) &&
  /st\.Equals\("Cable_Definition_Line", StringComparison\.OrdinalIgnoreCase\)/.test(ledgerCs));

ok("端子排按 attrs.stripTag 归并（data.label 只是端子序号，不再是「-1 / -2」这种怪位号）",
  /var strip = AttrText\(attrs, "stripTag"\)/.test(ledgerCs) &&
  /if \(string\.IsNullOrWhiteSpace\(strip\)\) strip = label;/.test(ledgerCs) &&
  /Category = "TerminalStrip",/.test(ledgerCs) &&
  /NodeKind: "TerminalPin"\)\)/.test(ledgerCs));

ok("母线按 bolt* 数出分接连接点（真实数据 PE 母排 bolt0..bolt6 → 7 个连接点）",
  /private static int CountIndexedAttrs\(JsonElement attrs, string prefix\)/.test(ledgerCs) &&
  /var bolts = CountIndexedAttrs\(attrs, "bolt"\)/.test(ledgerCs) &&
  /SubText: "\(母线连接点\)"/.test(ledgerCs) &&
  /NodeKind: "BusbarPin"\)\)/.test(ledgerCs));

ok("电缆按 cableCoreCount / colorMark* 列芯线（GNYE 按 IEC 惯例标 PE）",
  /CollectIndexedAttrTexts\(attrs, "colorMark"\)/.test(ledgerCs) &&
  /ccc\.GetInt32\(\)/.test(ledgerCs) &&
  /coreName\.Equals\("GNYE", StringComparison\.OrdinalIgnoreCase\)/.test(ledgerCs) &&
  /NodeKind: "CableCore"\)\)/.test(ledgerCs));

ok("BuildComplexDeviceSubTree 完全数据驱动（写死的 1..4 / 1..15 / 硬编码芯线已彻底移除）",
  /private static void BuildComplexDeviceSubTree\(DeviceTreeNode parentDeviceNode, DeviceEntry dev\)/.test(treeCs) &&
  /foreach \(var sub in dev\.SubItems\)/.test(treeCs) &&
  //★ 这几条是「禁止」类断言：不只是构建器里不许有，VM 里也不许残留 —— 故对两边合并后判定
  !/for \(int i = 1; i <= 4; i\+\+\)/.test(treeCs + batchVm) &&
  !/for \(int i = 1; i <= 15; i\+\+\)/.test(treeCs + batchVm) &&
  !/var conductors = new\[\] \{ \("BK N"/.test(treeCs + batchVm) &&
  !/parentDeviceNode\.Parent\?\.Parent\?\.Name/.test(treeCs + batchVm));

ok("复合设备在结构+位号去重时**合并子项**（端子分散在多页也不会丢）",
  /if \(e\.Category != "General"/.test(treeCs) &&
  /SubItems = existing\.SubItems\s*\n\s*\.Concat\(e\.SubItems\)/.test(treeCs) &&
  /\.GroupBy\(x => x\.Tag, StringComparer\.OrdinalIgnoreCase\)/.test(treeCs));

ok("设备树构建时对复合设备调用深度展开（并走 AddChild 绑定 Parent）",
  /BuildComplexDeviceSubTree\(devNode, dev\);/.test(treeCs) &&
  /node\.AddChild\(devNode\);/.test(treeCs) &&
  /public void AddChild\(DeviceTreeNode child\)/.test(model));

ok("双击定位放宽到复合子项（端子 / 母线连接点 / 电缆芯线各带自己的落点）",
  /public bool CanLocate => !string\.IsNullOrWhiteSpace\(TargetPageId\) && !string\.IsNullOrWhiteSpace\(TargetCellId\);/.test(model) &&
  /node == null \|\| !node\.CanLocate/.test(designCs) &&
  /if \(!node\.CanLocate\)/.test(batchVm) &&
  /TargetPageId = sub\.PageId,/.test(treeCs) &&
  /TargetCellId = sub\.CellId,/.test(treeCs));

ok("DeviceTreeNode 扩 EPLAN 原厂视觉徽章（分类 / 状态图标 / 跨页引用 / 购物车），且默认不显噪声",
  /public string DeviceCategory \{ get; set; \} = "General";/.test(model) &&
  /public string StatusIconGlyph \{ get; set; \} = "";/.test(model) &&
  /public string CrossRefPath \{ get; set; \} = "";/.test(model) &&
  /public bool HasPartAssigned \{ get; set; \}/.test(model) &&
  /public bool HasStatusIcon => !string\.IsNullOrWhiteSpace\(StatusIconGlyph\);/.test(model) &&
  /public bool HasCrossRef => !string\.IsNullOrWhiteSpace\(CrossRefPath\);/.test(model));

ok("设备树条目模板 100% 呈现：🛒 购物车 + 状态图标 + 名称/说明 + 等宽亮蓝跨页引用（各自按可见性显隐）",
  /Text="🛒 "/.test(designXaml) &&
  /Text="\{Binding StatusIconGlyph\}"/.test(designXaml) &&
  /Foreground="\{Binding StatusIconColor\}"/.test(designXaml) &&
  /Text="\{Binding CrossRefPath, Mode=OneWay\}"/.test(designXaml) &&
  /FontFamily="Consolas, Arial"/.test(designXaml) &&
  /Visibility="\{Binding ShowCart, Converter=\{StaticResource BoolToVisibilityConverter\}/.test(designXaml) &&
  /Visibility="\{Binding HasStatusIcon, Converter=\{StaticResource BoolToVisibilityConverter\}/.test(designXaml) &&
  /Visibility="\{Binding HasCrossRef, Converter=\{StaticResource BoolToVisibilityConverter\}/.test(designXaml));

ok("设备树节点模板不再残留「单击即定位」触发器（用户要的是双击，且 Border 无 MouseDoubleClick）",
  (() => {
    // ★ 只能在设备导航树这一段里判定：页树等其它区域本来就有 MouseLeftButtonUp 触发器
    const seg = designXaml.slice(designXaml.indexOf('x:Name="DeviceNavigatorTree"'),
                                 designXaml.indexOf("工程设备库"));
    return seg.length > 1000 &&
           /MouseDoubleClick="DeviceNavigatorTree_MouseDoubleClick"/.test(seg) &&
           !/EventName="MouseLeftButtonUp"/.test(seg);
  })());

ok("双击打开属性窗同样先拉一次画布实况（显示参数与符号变量下拉回显真实值）",
  /await TryFillDisplayInfoFromCanvasAsync\(canvasInfo\);/.test(batchVm) &&
  /await TryFillDisplayInfoFromCanvasAsync\(canvasInfo\);\s*\n\s*await ShowDevicePropertiesCoreAsync/.test(batchVm));

// ══════════════════════════════════════════════════════════════════════
// ⑳ 属性对话框「显示 / 符号数据」Tab 去假数据（2026-10-17，用户实锤两连击）
//    「符号与数据 tab，除了变量，其他全是假数据，关联真实数据」
//    「显示 tab，全是假数据，点击无效，关联真实数据」
//    旧版：符号数据 Tab 六个字段全是硬编码假值（IEC_symbol / 20 / K /
//    「机电驱动装置,常规继电器线圈」/「电气工程: 线圈」/ 2 / IsChecked=True），
//    图例是"任何元件都画线圈+1/2 引脚"；显示 Tab 左侧列表点了没反应、
//    「属性排列方案」下拉选了不生效。现全部改绑真实数据 / 真实交互。
// ══════════════════════════════════════════════════════════════════════

// ── 模型层：假默认值清零（Prism 绑定求值瞬间显示空而非假） ──
ok("DeviceFullPropertyModel 符号字段假默认值全部清零（改由宿主按实况填充）",
  /public string SymbolLibrary \{ get; set; \} = "";/.test(model) &&
  /public string SymbolNumber \{ get; set; \} = "";/.test(model) &&
  /public string SymbolDesc \{ get; set; \} = "";/.test(model) &&
  /public string FunctionCategory \{ get; set; \} = "";/.test(model) &&
  /public int ConnectionCount \{ get; set; \}/.test(model) &&
  !/SymbolLibrary \{ get; set; \} = "IEC_symbol"/.test(model) &&
  !/SymbolNumber \{ get; set; \} = "20 \/ K"/.test(model) &&
  !/SymbolDesc \{ get; set; \} = "机电驱动装置/.test(model) &&
  !/FunctionCategory \{ get; set; \} = "电气工程: 线圈"/.test(model) &&
  !/ConnectionPoints \{ get; set; \} = "A1¶A2"/.test(model));

ok("SymbolPortGroupRow 行模型存在（真实连接点图示数据源，替硬编码线圈图例）",
  /public class SymbolPortGroupRow : BindableBase/.test(model) &&
  /public string GroupLabel/.test(model) &&
  /public string PortNames/.test(model));

// ── 前端：getCellDisplayInfo 回读真实连接点 ──
const gdiSeg = placeInterJs.slice(placeInterJs.indexOf("window.getCellDisplayInfo = function"),
                                  placeInterJs.indexOf("window.setCellRotation = function"));
ok("getCellDisplayInfo 回读真实连接点（ports，按「成对的上、下」排序输出）",
  gdiSeg.length > 500 &&
  /const portsList = \[\];/.test(gdiSeg) &&
  /window\.__sortPortsForDisplay\(_rawPorts\)/.test(gdiSeg) &&
  /\.forEach\(p => \{/.test(gdiSeg) &&
  /ports: portsList,/.test(gdiSeg));

// ★ 2026-10-27 用户定版：连接点代号的排序 = 先列（x 升序）后行（y 升序），
//   三相器件即 1¶2¶3¶4¶5¶6（同一列的上下两个成一对）。
ok("连接点代号排序「成对的上、下」（先 x 后 y，不是按 top/bottom 分块）",
  /window\.__sortPortsForDisplay = function/.test(placeInterJs) &&
  /if \(pa\.x !== pb\.x\) return pa\.x - pb\.x;/.test(placeInterJs) &&
  /return pa\.y - pb\.y;/.test(placeInterJs));

// ★ 2026-10-27：「端口旁边的才是连接点代号」——它是端口标签 port.attrs.text.text，
//   不是属性表条目；端口 id 是导线挂接点，允许改标签但绝不能改 id。
ok("连接点代号 = 端口标签（updateCellPortNames 只改 attrs/text/text，不改 id）",
  /window\.updateCellPortNames = function/.test(placeInterJs) &&
  /cell\.portProp\(p\.id, "attrs\/text\/text", v\)/.test(placeInterJs) &&
  /window\.updateCellPortNames\(cellId, connVal\)/.test(placeInterJs));

// ★ 2026-10-27 用户报障「端口显示 json 字符串」：宿主按既有约定**双序列化**下发，
//   JS 侧必须先 JSON.parse 再按 id 匹配；解析失败时宁可不动，也不能把 JSON 碎片写到端口上。
ok("updateCellPortNames 兼容宿主的双序列化 JSON 字符串（端口不显示 JSON 残片）",
  /const s = payload\.trim\(\);/.test(placeInterJs) &&
  /s\.charAt\(0\) === "\[" \|\| s\.charAt\(0\) === "\{"/.test(placeInterJs) &&
  /JSON\.parse\(s\)/.test(placeInterJs) &&
  /v\.charAt\(0\) === "\{" \|\| v\.charAt\(0\) === "\["/.test(placeInterJs));

ok("连接点代号不再混进「描述」文字（formatSpecSummary 排除该键）",
  /const SKIP_KEYS = new Set\(\["型号", "MODEL", "连接点代号"/.test(graphJs));

// ── XAML：符号数据 Tab 六字段 + 连接点图示 ──
ok("「符号数据/功能数据」Tab 六字段全绑真实数据（符号库/编号名称/描述/类别/连接点数/主功能）",
  /Text="\{Binding Model\.SymbolLibrary\}"/.test(devXaml) &&
  /Text="\{Binding Model\.SymbolNumber\}"/.test(devXaml) &&
  /Text="\{Binding Model\.SymbolDesc\}"/.test(devXaml) &&
  /Text="\{Binding Model\.FunctionCategory\}"/.test(devXaml) &&
  /Text="\{Binding Model\.ConnectionCount\}"/.test(devXaml) &&
  /IsChecked="\{Binding IsMainFunction, Mode=TwoWay\}"/.test(devXaml));

ok("「符号数据」Tab 硬编码假值彻底清除（IEC_symbol / 20 / K / 机电驱动装置… / 电气工程: 线圈 / IsChecked=True / 假线圈图例）",
  !/Text="IEC_symbol"/.test(devXaml) &&
  !/Text="20 \/ K"/.test(devXaml) &&
  !/Text="机电驱动装置,常规继电器线圈"/.test(devXaml) &&
  !/Text="电气工程: 线圈"/.test(devXaml) &&
  !/IsChecked="True"/.test(devXaml) &&
  !/<Canvas Width="120" Height="90">/.test(devXaml));

ok("假线圈图例换成真实连接点图示（SymbolPortGroups + 分组标签 + 空态分场景提示）",
  /ItemsSource="\{Binding SymbolPortGroups\}"/.test(devXaml) &&
  /Text="\{Binding GroupLabel\}"/.test(devXaml) &&
  /Text="\{Binding PortNames\}"/.test(devXaml) &&
  /Text="\{Binding SymbolPortHint\}"/.test(devXaml) &&
  /Visibility="\{Binding HasSymbolPorts, Converter=\{StaticResource InverseBoolToVisConverter\}\}"/.test(devXaml));

// ── XAML：显示 Tab 分段导航 ──
ok("「显示」Tab 左侧属性排列 = 分段导航（ItemsSource + SelectedItem 双向绑，点击切换编辑器）",
  /ItemsSource="\{Binding DisplaySectionItems\}"/.test(devXaml) &&
  /SelectedItem="\{Binding ActiveDisplaySection, Mode=TwoWay\}"/.test(devXaml) &&
  !/SelectedIndex="0"/.test(devXaml));

ok("「显示」Tab 假「属性排列方案」下拉删除（选了不生效的摆设）",
  !/DisplayArrangements/.test(devXaml) &&
  !/SelectedDisplayArrangement/.test(devXaml));

ok("「显示」Tab 六个分段按可见性切换（IsSection* 各绑 BoolToVisibilityConverter）",
  ["IsSectionIdentifier", "IsSectionLabel", "IsSectionSpec", "IsSectionRotation", "IsSectionTechText", "IsSectionLocation"]
    .every(s => devXaml.includes('Visibility="{Binding ' + s + ', Converter={StaticResource BoolToVisibilityConverter}}"')));

ok("「显示」Tab 新增三个真实分段：设备标识符(只读实况) / 技术参数功能文本 / 装配地点位置代号",
  devXaml.includes('Header="设备标识符 (显示)"') &&
  devXaml.includes('Header="技术参数 / 功能文本"') &&
  devXaml.includes('Header="装配地点 / 位置代号"') &&
  /Text="\{Binding TechParam, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged\}"/.test(devXaml) &&
  /Text="\{Binding FunctionText, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged\}"/.test(devXaml) &&
  /Text="\{Binding MountingLocation, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged\}"/.test(devXaml));

// ── 对话框 VM：导航 / 装配地点 / 连接点图示 / 应用链路 ──
ok("对话框 VM：ActiveDisplaySection 分段导航 + 场景过滤（建档场景剔除画布图形三段）+ 选中态补推",
  /public const string SectionLabel = "位号排版 \(Label\)";/.test(devVm) &&
  /public ObservableCollection<string> DisplaySectionItems \{ get; \} = new\(\);/.test(devVm) &&
  /public string ActiveDisplaySection/.test(devVm) &&
  /private void RebuildDisplaySections\(\)/.test(devVm) &&
  /if \(!IsDefinitionMode\)/.test(devVm) &&
  /RaisePropertyChanged\(nameof\(ActiveDisplaySection\)\);/.test(devVm));

// ★ 2026-10-27 用户实锤「改了不生效」：SaveModel 不得用 VM 快照反写结构位置代号，
//   否则结构标识符对话框刚设的值会被覆盖回旧值。"装配地点(描述性)"改落属性表。
ok("对话框 VM：结构位置代号不被 SaveModel 反写覆盖（装配地点落属性表）",
  /public string MountingLocation/.test(devVm) &&
  !/CanvasComponent\.MountingLocation = MountingLocation\?\.Trim\(\)/.test(devVm) &&
  /UpsertCanvasAttribute\("装配地点", MountingLocation\)/.test(devVm) &&
  /MountingLocation = CanvasComponent\.MountingLocation;/.test(devVm));

ok("对话框 VM：SymbolPortGroups 真实连接点图示（按端口组重建 + 空态分场景提示）",
  /public ObservableCollection<SymbolPortGroupRow> SymbolPortGroups \{ get; \} = new\(\);/.test(devVm) &&
  /private void RebuildSymbolPorts\(\)/.test(devVm) &&
  /public bool HasSymbolPorts => SymbolPortGroups\.Count > 0;/.test(devVm) &&
  devVm.includes("（建档场景未选符号，无连接点图示）") &&
  devVm.includes("（该符号无连接点数据）"));

ok("「显示」Tab「应用到画布」先 SaveModel 再回写（技术参数/功能文本/装配地点改了立即生效）",
  /SaveModel\(\);\s*\n\s*OnSaveCanvasProps\(\);/.test(devVm));

// ── 宿主：开窗按画布实况填充 ──
ok("宿主开窗按画布实况填充符号字段（种类→符号库 / Id+名→编号 / 功能文本→描述 / 图纸类型:分类→类别 / 端口数→连接点数）",
  /devModel\.SymbolLibrary = symKind switch/.test(batchVm) &&
  /ElectricalCatalog\.KindGraphic => "IEC_graphic"/.test(batchVm) &&
  /ElectricalCatalog\.KindSystem => "IEC_system"/.test(batchVm) &&
  /ElectricalCatalog\.KindSchematic => "IEC_symbol"/.test(batchVm) &&
  /devModel\.SymbolNumber = string\.IsNullOrWhiteSpace\(symType\)/.test(batchVm) &&
  /symType \+ " \/ " \+ symName/.test(batchVm) &&
  /devModel\.SymbolDesc = !string\.IsNullOrWhiteSpace\(canvasInfo\.FunctionText\)/.test(batchVm) &&
  /devModel\.FunctionCategory = string\.IsNullOrWhiteSpace\(symKind\)/.test(batchVm) &&
  /ElectricalCatalog\.KindDisplayName\(symKind\) \+ ": " \+ symCategory/.test(batchVm) &&
  /devModel\.ConnectionCount = canvasInfo\.Ports\.Count;/.test(batchVm));

ok("连接点代号取真实端口名（唯一真源 = 端口标签，不再读属性表）",
  !/var customConnPoints = canvasInfo\.Attributes/.test(batchVm) &&
  /string\.Join\("¶", canvasInfo\.Ports\.Select\(p => p\.Name\)/.test(batchVm));

ok("主功能按属性表真实设置回填（没设置过才默认勾选）",
  /var mainFuncAttr = canvasInfo\.Attributes/.test(batchVm) &&
  /if \(mainFuncAttr != null && bool\.TryParse\(mainFuncAttr, out var mainFuncValue\)\)/.test(batchVm));

ok("放置/双击临时实例补 Category（模板分类 = 「类别」字段推导源）",
  /Category = placedTemplate\?\.Category \?\? "",/.test(batchVm) &&
  /Category = string\.IsNullOrWhiteSpace\(symbolType\)/.test(batchVm));

ok("建档路径按功能定义填真实数据（描述 / 连接点数 / A1..An 连接点代号，0 连接点→空）",
  /SymbolDesc = func\.Description,/.test(batchVm) &&
  /ConnectionCount = func\.ConnectionPointCount,/.test(batchVm) &&
  /string\.Join\("¶", Enumerable\.Range\(1, func\.ConnectionPointCount\)\.Select\(i => "A" \+ i\)\)/.test(batchVm));

ok("TryFillDisplayInfoFromCanvasAsync 回填真实端口（放置场景也有连接点数据）",
  /info\.Ports\.Clear\(\);/.test(batchVm) &&
  /if \(r\.TryGetProperty\("ports", out var portsEl\) && portsEl\.ValueKind == JsonValueKind\.Array\)/.test(batchVm) &&
  /new PortItemModel/.test(batchVm));

// ══════════════════════════════════════════════════════════════════════
// ㉑ __eplanSafeRouter edge-to-edge 防御（2026-10-17，用户实锤 Uncaught TypeError）
//    「1.graph.js:266 Uncaught TypeError: node.getPosition is not a function」
//    根因：x6 的 Cell 基类没有 getPosition/getSize（几何方法只在 Node 上，Edge 同样没有，
//    真实 bundle 实证）→ 边的 source/target 指向另一条 Edge（导线连导线，画布合法交互）
//    → __eplanNodeById 返回 Edge（truthy，过 !node 检查）→ 直接调 getPosition 炸。
//    运行时复现与回归见 tools/verify-safe-router.js（真实 x6 bundle + 抽取真实 router 源码）。
// ══════════════════════════════════════════════════════════════════════

// ★ 2026-10-17：escape 已重写为 nodeBox（端口进出拐点改沿线段主轴，修回勾），
//   Edge 防御语义由 nodeBox 继承（无几何方法 → 返回 null → A/B 退化为端口点）。
const nodeBoxSeg = graphJs.slice(graphJs.indexOf("const nodeBox = function (nodeId)"),
                                 graphJs.indexOf("const samePt = function"));
ok("nodeBox 对非 Node（Edge / 无几何方法对象）做类型防御，不再抛 node.getPosition is not a function",
  /const node = window\.__eplanNodeById\(g, nodeId\);/.test(nodeBoxSeg) &&
  /typeof node\.getPosition !== "function"/.test(nodeBoxSeg) &&
  /typeof node\.getSize !== "function"/.test(nodeBoxSeg) &&
  /return null;/.test(nodeBoxSeg));

ok("防御语义注释在位（说明 Edge 无本体几何、端口点即出体点、Edge 不在避障表）",
  /edge-to-edge/.test(nodeBoxSeg) &&
  /Cell 基类\*{0,2}没有\*{0,2}/.test(nodeBoxSeg) &&
  /getPosition\/getSize/.test(nodeBoxSeg));

// ══════════════════════════════════════════════════════════════════════
// ㉒ 走线手柄配置集中化 + 热更新（2026-10-17，用户报障「手柄太大」）
//    「导线调节手柄太大了 / 1、将各种配置列出我手动调整 2、如何不重启应用，修改后即可生效测试」
//    落地：5.interactions.js【走线手柄配置】区列全参数 + 默认调小（r 4.5→3.5、16×6→12×4）；
//    window.hardReloadFrontend() 挂时间戳重导航必过 WebView2 缓存；宿主开 DevTools。
//    运行时验证见 tools/verify-wire-handles.js（真实源码抽取 + location 桩 9 场景）。
// ══════════════════════════════════════════════════════════════════════

ok("【走线手柄配置】区在 5.interactions.js（参数集中，用户可手动调）",
  /【走线手柄配置】/.test(placeInterJs) &&
  /const WIRE_VERTEX_TOOL = \{/.test(placeInterJs) &&
  /const WIRE_SEGMENT_TOOL = \{/.test(placeInterJs));

ok("手柄默认值已调小（vertex r=0.5 / segment 4×1 rx0.2，旧 4.5 / 16×6 清零）",
  /r: 0\.5, fill: "#0A0E1A", stroke: "#38BDF8"/.test(placeInterJs) &&
  /width: 4, height: 1, x: -2, y: -0\.5, rx: 0\.2, ry: 0\.2/.test(placeInterJs) &&
  !/r: 4\.5/.test(placeInterJs) && !/width: 16, height: 6/.test(placeInterJs));
// ★ r=0.5 / 4×1 / snapRadius 5 是用户 2026-10-17 在 Round「手柄太大」后**再次手动调小**的
//   显式偏好（同 PORT_CIRCLE_R=0.5 先例，git diff 实证：4.5→0.5 / 16×6→4×1 / 12,10→5），
//   **勿修正回** 3.5 / 12×4 那版默认值；嫌手柄难点的配方在 canvas.css 注释里（命中扩边）。

ok("hardReloadFrontend 存在（URL 挂 _ts，绕过 WebView2 资源缓存，重载后图纸自动恢复）",
  /window\.hardReloadFrontend = function/.test(placeInterJs) &&
  /searchParams\.set\("_ts"/.test(placeInterJs) &&
  /_ts=" \+ Date\.now\(\)/.test(placeInterJs));

// ★ 接缝收敛后（ICanvasHost），画布的浏览器级设置统一落在 WebView2CanvasHost；
//   规则不变（F12 + Disable cache 工作流必须保留），只是断言位置随之迁移。
ok("画布 DevTools 已开启（WebView2CanvasHost，F12 + Disable cache 工作流）",
  // ★ 2026-11-13 宿主参数化后：赋值走选项，选项默认必须为 true（MindFlow 与电气共用同一份实现）。
  /AreDevToolsEnabled = _options\.EnableDevTools;/.test(read("Shared/Services/Canvas/WebView2CanvasHost.cs")) &&
  /public bool EnableDevTools \{ get; init; \} = true;/.test(read("Shared/Services/Canvas/WebView2CanvasHost.cs")));

// ── ★ 2026-10-25 双击优先（用户报障：双击导线插 T 节点却掉出两个大箭头）──
//   根因：待放置态下两次点击各落一个中断点（大箭头），T 节点插入被吞。
{
  const inter = read("TestStudio/wwwroot/Electrical/js/5.interactions.js");
  const place = read("TestStudio/wwwroot/Electrical/js/10.placement.js");
  ok("双击优先守卫存在（记录待放置态落下的图元 + 撤销本手势放置）",
    /initDoubleClickPriorityGuard/.test(inter)
    && /window\.__cancelPlacementsOfThisGesture = function/.test(inter)
    && /const byTool = !!window\._pendingComponentType;/.test(inter));
  ok("edge:dblclick 插 T 节点前先撤销本手势误放的元件",
    /__cancelPlacementsOfThisGesture\(p\.x, p\.y\)[\s\S]{0,200}?breakWireWithTNode\(edge, p\.x, p\.y\)/.test(inter));
  ok("单击放置忽略双击第二击（e.detail >= 2）",
    /container\.addEventListener\("click", e => \{\s*\n\s*if \(!window\._pendingComponentType\) return;\s*\n[\s\S]{0,220}?if \(\(e\.detail \|\| 1\) >= 2\) return;/.test(inter));
  ok("拖动阵列放置忽略双击第二击（e.detail >= 2）",
    /container\.addEventListener\("mousedown", e => \{\s*\n\s*const t = pendingType\(\);\s*\n\s*if \(!t \|\| e\.button !== 0\) return;\s*\n[\s\S]{0,220}?if \(\(e\.detail \|\| 1\) >= 2\) return;/.test(place));
}

// ── ★ 2026-10-25 启保停电路通断 + PLC 双向同步（用户三条报障）──
{
  const bridge = read("TestStudio/wwwroot/Electrical/js/7.bridge.js");
  ok("物理通断传播三件套在位（__isConducting / __propagatePower / __paintPowerPath）",
    /window\.__isConducting = function/.test(bridge)
    && /window\.__propagatePower = function/.test(bridge)
    && /window\.__paintPowerPath = function/.test(bridge));
  ok("qf 合闸后主回路带电不再依赖 kmOn（applyManualState 里先画物理电源路径）",
    /__paintPowerPath\(pwPre\);/.test(bridge));
  ok("负载（电机/线圈/灯）不参与电源侧着色（防 PE 反灌把停机画成带电）",
    /if \(\/Motor\|KM_Contactor_Coil\|KA_Relay_Coil\|Relay_Coil\|Lamp\|Light\|HL_\/i\.test\(tt\)\) \{/.test(bridge)
    && /reachedLoads\.add\(cell\.id\);/.test(bridge));
  ok("applyPlcSignals 每轮都重画物理电源路径（面板 200ms 重绘不擦黑主回路）",
    /window\.__plcRunning = anyCoil;[\s\S]{0,1600}?window\.__paintPowerPath\(\);/.test(bridge));
  // ★ 2026-10-28：写回必须**按通道地址寻址**（铁律 106 落地）——旧断言钉的是 id=cellId
  ok("UI → PLC 写回通道（__writeSignalToPlc → 通道地址 → plcSignalWrite）",
    /window\.__writeSignalToPlc = function/.test(bridge)
    && /window\.__channelOfCell \? window\.__channelOfCell\(cellId\)/.test(bridge)
    && /postToHost\(\{ type: "plcSignalWrite", id: target, cellId: String\(cellId\), active: val \}\)/.test(bridge));
  ok("按钮按下/松开、断路器合/分闸都回写 PLC（点动语义）",
    /window\.__writeSignalToPlc\(cellId, !!pressed\);/.test(bridge)
    && /window\.__writeSignalToPlc\(cellId, !!closed\);/.test(bridge));
  const vm2 = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
  ok("宿主侧 plcSignalWrite 处理 → ForceWriteSignalAsync（含未连接留痕）",
    /case "plcSignalWrite":/.test(vm2)
    && /await _plcService\.ForceWriteSignalAsync\(id, active\);/.test(vm2)
    && /PLC 写位跳过：未连接/.test(vm2));
}

// ── ★ 2026-10-25 二轮：常闭按钮写位取反 + 全量快照下发（PLC→UI 初始值）──
{
  const bridge = read("TestStudio/wwwroot/Electrical/js/7.bridge.js");
  ok("常闭按钮/急停写位取反（未按下=1、按下=0，符合常闭接线）",
    /if \(\/Button_NC\|Button_EStop\/i\.test\(t\)\) val = !val;/.test(bridge));
  ok("PLC 线圈位只记录、不覆盖前端自保持（连按不断电）",
    /window\.__plcRunning = anyCoil;/.test(bridge)
    && !/window\.__manual\.kmOn = anyCoil/.test(bridge));
  const svc2 = read("ElectricalModule/Services/PlcCommunicationService.cs");
  ok("PLC 服务暴露 OnConnectionChanged（连接/断开各触发一次）",
    /public event Action\? OnConnectionChanged;/.test(svc2)
    && (svc2.match(/OnConnectionChanged\?\.Invoke\(\)/g) || []).length >= 2);
  ok("PLC 位驱动按钮按下态（NO:1=按下 / NC:0=按下）+ manual.sb1/sb2 同步",
    /const pressed = isNc \? !hit\.active : !!hit\.active;/.test(bridge)
    && /window\.__paintButton\(nn, pressed\);/.test(bridge));
  // ── ★ 2026-10-27 Ctrl+S 保存链路（旧实现走"另存为 .json"，工程页永远存不进去）──
  {
    const vmSave = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
    const viewXaml = read("ElectricalModule/Views/ElectricalDesignView.xaml");
    ok("保存按归属分派：工程内的页 → 回写 Pages 并落盘 .elecproj",
      vmSave.includes("ActiveProject.Pages.Contains(CurrentTab)")
      && vmSave.includes("await SaveWorkspaceWithCanvasFlushAsync();"));
    ok("独立图纸仍可另存为 .elec.json（ExecuteSaveTabFileAsync 保留）",
      vmSave.includes("private async Task ExecuteSaveTabFileAsync()"));
    ok("Ctrl+S 兜底：焦点不在 WebView2 时由 KeyBinding 触发 SaveCommand",
      viewXaml.includes('Modifiers="Ctrl"') && viewXaml.includes('Command="{Binding SaveCommand}"'));
  }

  // ★ 2026-10-28：改为**通道容错解析**（精确 → 剥设备标识符 → 按通道唯一后缀匹配）
  ok("未映射元件的写位提前跳过（不再把 LastError 顶成常驻错误）",
    /if \(!_plcService\.TryResolveMapping\(id, out var resolved, out var mp\) \|\| mp == null\)/.test(read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs"))
    && /public bool TryResolveMapping\(/.test(read("ElectricalModule/Services/PlcCommunicationService.cs")));

// ── ★ 2026-10-25 三轮：开关状态导出 / PLC 权威 / 映射持久化 ──
{
  const bridge = read("TestStudio/wwwroot/Electrical/js/7.bridge.js");
  const vm4 = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
  const svc3 = read("ElectricalModule/Services/PlcCommunicationService.cs");
  const model = read("Core/Models/ElectricalModel.cs");
  ok("画布导出开关实际状态（NO 按下=1 / NC 未按下=1 / 断路器合闸=1 / 输出类=null）",
    /window\.__getSwitchStates = function/.test(bridge)
    && /if \(\/Button_NO\/i\.test\(t\)\) out\[key\] = window\.__btnPressed\(c\);/.test(bridge)
    && /out\[key\] = !window\.__btnPressed\(c\);/.test(bridge)
    && /else out\[key\] = null;/.test(bridge)
    // ★ 2026-10-28：宿主传的是**通道地址**（A1.I0.0），必须先按通道解析出元件
    && /window\.__switchForChannel \? window\.__switchForChannel\(key\)/.test(bridge));
  // ★ 2026-10-28（用户报障「反馈输入依然是 0」）：输入镜像 —— 接触器/热继触点驱动的
  //   输入通道，按触点是否闭合把现场值写给 PLC（按钮类照旧按操作状态）。
  ok("输入通道镜像（__syncChannelInputs：操作元件 + 触点，去重后下发 plcSignalWrite）",
    /window\.__syncChannelInputs = function/.test(bridge)
    && /window\.__contactForChannel \? window\.__contactForChannel\(sig\)/.test(bridge)
    && /if \(window\.__inputMirror\[sig\] === val\) return;/.test(bridge)
    && /try \{ window\.__syncChannelInputs\(\); \}/.test(bridge));
  // ★ 2026-10-28 数字孪生定版：不接真实 IO，画布就是现场 ⇒ 触点通道也必须镜像（默认开）
  ok("数字孪生：触点驱动的输入通道默认镜像（__mirrorContacts = true，画布即现场）",
    /window\.__mirrorContacts = true;/.test(bridge)
    && /if \(val === null && window\.__mirrorContacts\) \{/.test(bridge));
  ok("图纸加载复位手动态（按钮默认松开，不跨页残留）",
    /window\.__manual\.sb1 = false;/.test(bridge) && /window\.__manual\.sb2 = false;/.test(bridge));
  ok("启保停三行模型：启动置位 / 停止复位 / 总闸断开复位（与 PLC 在线无关）",
    /if \(!m\.qf\) m\.kmOn = false;/.test(bridge)
    && /if \(m\.sb1\) m\.kmOn = true;/.test(bridge)
    && /if \(m\.sb2\) m\.kmOn = false;/.test(bridge)
    && /if \(pressed && window\.__manual\.qf\) window\.__manual\.kmOn = true;/.test(bridge));
  ok("宿主连接/切页时下发 __plcLive + 按画布开关状态对齐输入位",
    /private async Task PushPlcLiveFlagAsync\(\)/.test(vm4)
    && /private async Task SyncInputsFromCanvasAsync\(\)/.test(vm4)
    && /window\.__getSwitchStates/.test(vm4));
  ok("影子信号状态：每批合并后按**全量**重绘（增量批不得误清自保持）",
    /window\.__plcSignalState = window\.__plcSignalState \|\| \{\};/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js"))
    && /let effectiveList = list;/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js"))
    && /effectiveList = Object\.keys\(window\.__plcSignalState\)\.map/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
  ok("高亮规则：只有电流流过元件才高亮（不导通元件不再点亮）",
    /if \(!window\.__isConducting\(cell\)\) continue;\s*\n\s*\n?\s*liveNodes\.add\(cell\.id\);/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
  ok("元件命中矩形：__ensureHitBox + 加载后全图补一遍（否则只有 0.5px 描边可点）",
    /window\.__ensureHitBox = function/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js"))
    && /graph\.getNodes\(\) \|\| \[\]\)\.forEach\(function \(n\) \{\s*\n\s*if \(typeof window\.__ensureHitBox === "function"\) window\.__ensureHitBox\(n\);/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
  ok("CSS：命中框不进通电样式（否则每个元件多一圈绿框）+ 取消浮动/呼吸/上下跳动画",
    /rect:not\(\[data-selector="hitBox"\]\):not\(\[data-hit="1"\]\)/.test(read("TestStudio/wwwroot/Electrical/css/canvas.css"))
    && /\[data-hit="1"\] \{\s*\n\s*fill: transparent !important;/.test(read("TestStudio/wwwroot/Electrical/css/canvas.css"))
    && !/animation: plc-energized-pulse/.test(read("TestStudio/wwwroot/Electrical/css/canvas.css"))
    && !/animation: plc-btn-press/.test(read("TestStudio/wwwroot/Electrical/css/canvas.css")));
  // ★ 2026-10-26 用户定版语义④：**按钮着色（通路时带绿光）**——按钮不再特判跳过，
  //   走通用导电路径（__isConducting 判通断，导通即 cell-live-energized + 传播）。
  ok("按钮通路时着色（语义④：__propagatePower 不再对 Button 特判跳过）",
    !/if \(\/\^Button_\|Button_EStop\|\^SB_\/i\.test\(tt\)\) continue;/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js"))
    && /语义④/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
  ok("运行/编辑模式：画布 setRunMode + 未连接/编辑模式都不点灯",
    /window\.setRunMode = function/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js"))
    && /window\.__liveAllowed = function/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js"))
    && /if \(!window\.__liveAllowed\(\)\) return \{ applied: 0, reason:/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
  const svc4 = read("ElectricalModule/Services/PlcCommunicationService.cs");
  ok("服务：RunMode 只在运行模式可连（切编辑模式自动断开）",
    /public bool RunMode \{ get; private set; \}/.test(svc4) && /if \(!on\) \{ try \{ Disconnect\(\); \} catch \{ \} \}/.test(svc4));
  const dlg = read("ElectricalModule/Views/PlcCommDialog.xaml");
  ok("面板：连接参数顶部有工作模式开关 + 连接按钮仅运行模式可用 + 仿真页已移除",
    /Text="工作模式"/.test(dlg) && /IsChecked="\{Binding IsRunMode, Mode=TwoWay\}"/.test(dlg)
    && /IsEnabled="\{Binding CanConnect\}"/.test(dlg) && !/x:Name="NavSim"/.test(dlg));
  // ── ★ 2026-11-04 协议标准化定版：面板一切协议知识都来自描述子，
  //    加一个协议 = 一个 provider 类 + 注册一次，宿主代码/UI 一行不改。──
  {
    const svcP = read("ElectricalModule/Services/PlcCommunicationService.cs");
    const vmP = read("ElectricalModule/ViewModels/PlcCommDialogViewModel.cs");
    const vmD = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
    const s7p = read("ProtocolKit/Providers/SiemensS7Provider.cs");
    const mbp = read("ProtocolKit/Providers/ModbusTcpProvider.cs");
    ok("PLC 服务零协议硬编码（S7.Net / NModbus / PlcProtocolType 全部退场，读写走注册表）",
      !/S7\.Net|NModbus|PlcProtocolType/.test(svcP)
      && /using ProtocolKit;/.test(svcP)
      && /ProtocolRegistry\.ExecuteAsync\(/.test(svcP)
      && /ProtocolRegistry\.ExecuteBatchAsync\(/.test(svcP));
    ok("面板连接表单由描述子 schema 生成（协议下拉 + 动态字段，无 rack/slot/IP 硬编码）",
      /ItemsSource="\{Binding Protocols\}"/.test(dlg)
      && /SelectedValue="\{Binding ProtocolKey, Mode=TwoWay\}"/.test(dlg)
      && /ItemsSource="\{Binding ConnectionFields\}"/.test(dlg)
      && !/[Rr]ack|[Ss]lot|机架|[Ii]p[Aa]ddress/.test(dlg)
      && /public ObservableCollection<PlcConnectionField> ConnectionFields/.test(vmP)
      && /ProtocolRegistry\.FindDescriptor\(ProtocolKey\)/.test(vmP));
    ok("从画布导入按当前协议顺排地址（模板声明在 provider，宿主不写 DB1.DBX 字面量）",
      /_plcService\.SuggestAddress\(/.test(vmD) && !/"DB1\.DBX" \+/.test(vmD)
      && /public string SuggestAddress\(int index\)/.test(svcP)
      && /AddressTemplate = "DB1\.DBX\{0\}\.0"/.test(s7p)
      && /AddressTemplate = "COIL\{0\}"/.test(mbp));
    ok("地址写法/冲突检查/只读拒绝都问描述子（IsPointAddress + NormalizeAddress 实例化）",
      /Descriptor\?\.ResolvePoint\(address\) != null/.test(svcP)
      && /_service\.IsPointAddress\(/.test(vmP) && /_service\.NormalizeAddress\(/.test(vmP)
      && !/PlcCommunicationService\.NormalizeAddress\(/.test(vmP));
    ok(".plc 回填走 ApplySavedConnection（老工程散装字段由 LegacyValue 兼容）",
      /_plcService\.ApplySavedConnection\(cfg\);/.test(vmD)
      && /public void ApplySavedConnection\(PlcConnectionConfig\? saved\)/.test(svcP)
      && /public static string\? LegacyValue\(/.test(svcP)
      && /Parameters = new Dictionary<string, string>\(_plcService\.LastConnection\.Parameters\)/.test(vmD));
  }
  {
    const br = read("TestStudio/wwwroot/Electrical/js/7.bridge.js");
    const css = read("TestStudio/wwwroot/Electrical/css/canvas.css");
    const menu2 = read("TestStudio/wwwroot/Electrical/js/12.rightmenu.js");
    ok("按钮状态逐元件记录（同型按钮互不影响）+ sb1/sb2 由逐元件派生",
      /window\.__manual = \{ qf: false, sb1: false, sb2: false, kmOn: false, pressed: \{\}, position: \{\}[^}]*\};/.test(br)
      && /window\.__refreshButtonRoles = function/.test(br));
    ok("热继辅助触点通断独立于接触器（未动作即通，动作才断）",
      /FR_Contact\|FR_Thermal\|ThermalRelay/i.test(br)
      && /if \(\/FR_Contact_NO\/i\.test\(t\)\) return tripped;/.test(br));
    ok("按钮触点几何按型号修正（NO: moving/x2，NC/EStop: blade）",
      /cell\.setAttrByPath\("moving\/x2", pressed \? 30 : 17\)/.test(br)
      && /cell\.setAttrByPath\("blade\/x2", pressed \? 33 : 27\)/.test(br));
    ok("统一按钮逻辑：点动按下即自动弹回（260ms，带连按去抖）",
      /if \(kind === "momentary" && pressed && !window\.__btnEcho\)/.test(br) && /\}, 260\);/.test(br));
    ok("旋转按钮三档：自动/手动/停止", /window\.setSelectorPosition = function/.test(br) && /\["自动", "手动", "停止"\]/.test(br));
    ok("命中框 data-hit 不进通电样式 + 文字不发光",
      /"data-hit": "1"/.test(br) && /\[data-hit="1"\]/.test(css) && /\.cell-live-energized > g > text,/.test(css));
    ok("断开/未连接不上电（__liveAllowed：运行模式且有 PLC 或纯手动图）",
      /window\.__liveAllowed = function/.test(br) && /window\.clearLiveStates = function/.test(br));
    ok("右键菜单：点动只有「按下」、自锁/急停「按下+松开」、旋转「自动/手动/停止」",
      /按下（点动，自动弹回）/.test(menu2) && /按下（保持）/.test(menu2) && /⟳ / .test(menu2) || /"⟳ " \+ p/.test(menu2));
  }
  ok("面板：虚拟时间缩放已并入连接参数分区（无独立仿真分区）",
    dlg.indexOf("虚拟时间缩放") < dlg.indexOf("分区 1：信号映射")
    && !/分区 1：仿真设置/.test(dlg));
  ok("按钮右键菜单带当前状态 ✅ 指示（与断路器同款）",
    /const pressedNow = window\.__btnPressed \? window\.__btnPressed\(node\) : false;/.test(read("TestStudio/wwwroot/Electrical/js/12.rightmenu.js"))
    && /text: \(pressedNow \? "✅ " : ""\) \+ "⏺ 按下/.test(read("TestStudio/wwwroot/Electrical/js/12.rightmenu.js")));
  ok("启保停铁律：停止优先、按下即断（同时清掉影子里的线圈位）",
    /window\.__manual\.kmOn = false;\s*\n\s*if \(window\.__plcSignalState\)/.test(read("TestStudio/wwwroot/Electrical/js/7.bridge.js")));
  // ── ★ 2026-10-26 四条报障（新图纸「PLC控制电机起保停2」）──
  {
    const br = read("TestStudio/wwwroot/Electrical/js/7.bridge.js");
    const vm5 = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
    // ★ 2026-10-28 语义细化：非负载必须导通才继续；负载（线圈/电机/灯）是**电流终点**，
    //   不要求它"导通"，但到了就停（不再往外送）。
    ok("信号着色（paintFrom）遵守电流流过判据（非负载须导通；负载为终点即止）",
      /if \(!isLoadCell && !window\.__isConducting\(cell\)\) return;/.test(br) &&
      /paintNode\(cell\);\s*\n\s*if \(isLoadCell\) return;/.test(br));
    ok("输出模块（DQ）按**下游负载**点亮（≤4 跳，穿过 FR 触点/端子）",
      /let ql = \[mod\];/.test(br) && /hopL\+\+ < 4/.test(br) && /loads\.some\(function \(c\) \{/.test(br));
    ok("位号兜底解析优先命中线圈/负载（映射 km1 不应落到主触点）",
      /const scoreOf = function \(n, exact\)/.test(br) && /s \+= 4;/.test(br));
    ok("电源链闭合：供电装置任一路电位失效 ⇒ 同组电位全失效（跨页失电传播）",
      /window\.__learnSupplyGroups = function/.test(br)
      && /window\.__applySupplyGroups = function/.test(br)
      && /gatedPots\.add\(u\); changed = true;/.test(br));
    ok("传播结果带 sources / dead，电源侧\"恒亮\"服从失电语义",
      /sources: seedCount, dead: gatedPots/.test(br)
      && /if \(lb && dead\.has\(lb\)\) return;/.test(br)
      && /if \(\/\^Busbar_Connection_Point\$\/i\.test\(t\)\) return;/.test(br));
    ok("整页无可用电源 ⇒ 运行态复位（总闸分闸后线圈/电机不亮）",
      /if \(pwPre\.sources === 0\) \{ m\.kmOn = false; window\.__plcRunning = false; \}/.test(br));
    ok("断路器进/出线按图纸语义判定（PDP 侧=进线，含端子奇偶回退）+ 记录 feedPots/outPots",
    /const feedGroup = \(function \(\) \{/.test(br)
    && /const byPdp = \["odd", "even"\]\.find/.test(br)
    && /feedPots: feedPots,/.test(br));
  ok("进线侧电位定义点分闸后仍带电（只断下游）",
    /return \/Potential_\(Definition\|Connection\)_Point\|Busbar\/i\.test\(t\) && feedLivePots\.has\(lb\);/.test(br));
  ok("无可用电源时 PLC 信号也不点亮画布（轮询不会把失电页点亮）",
    /if \(pwSig\.sources === 0\) \{/.test(br) && /reason: "无可用电源"/.test(br));
  ok("宿主下发已定义电位名（判进/出线的依据）",
    /window\.__applySupplyGroups\(\{payload\}, \{payloadPots\}\)/.test(vm5) || /__applySupplyGroups\(\{payload\}, \{payloadPots\}\)/.test(vm5));
  ok("宿主：打开工程/切页时下发全部页面的电源链分组（PushSupplyGroupsAsync）",
      /private async Task PushSupplyGroupsAsync\(\)/.test(vm5)
      && /window\.__applySupplyGroups && window\.__applySupplyGroups/.test(vm5));
  }
  ok("PLC 映射随工程落盘（PlcMappings 在工程模型 + 切工程整表替换 + 改动即保存）",
    /public List<PlcMappingEntry> PlcMappings/.test(model)
    && /public void ReplaceMappings/.test(svc3)
    && /private void PersistPlcMappingsToActiveProject\(\)/.test(vm4)
    && /LoadPlcMappingsFromProject\(value\);/.test(vm4));
}
  const vm3 = read("ElectricalModule/ViewModels/ElectricalDesignViewModel.cs");
  ok("画布 VM：全量快照下发（PushPlcSnapshotAsync）+ 连接/切页触发",
    /private async Task PushPlcSnapshotAsync\(\)/.test(vm3)
    && /_plcService\.OnConnectionChanged \+= OnPlcConnectionChanged;/.test(vm3)
    && /await PushPlcSnapshotAsync\(\);/.test(vm3));
}


// ───────────────────────────────────────── ⑦ 电气审查（2026-10-31 新功能）
{
  const rc = read('TestStudio/wwwroot/Electrical/js/17.rulecheck.js');
  const idx = read('TestStudio/wwwroot/Electrical/index.html');
  const view = read('ElectricalModule/Views/ElectricalDesignView.xaml');
  const elec = read('ElectricalModule/Electrical.cs');
  const rulesCs = read('ElectricalModule/ViewModels/ElectricalAuditRules.cs');
  ok('规则引擎脚本存在且暴露目录/入口（ELECTRICAL_RULE_CATALOG / __electricalRuleCheckPage）',
    /window\.ELECTRICAL_RULE_CATALOG\s*=/.test(rc) && /window\.__electricalRuleCheckPage\s*=/.test(rc));
  ok('index.html 引入 17.rulecheck.js', /js\/17\.rulecheck\.js/.test(idx));
  ok('Ribbon 电气页签含「电气审查」按钮（绑定 OpenElectricalAuditCommand）',
    /Text="电气审查"/.test(view) && /OpenElectricalAuditCommand/.test(view));
  ok('对话框已注册（ElectricalAuditDialog）',
    /RegisterDialog<Views\.ElectricalAuditDialog, ViewModels\.ElectricalAuditDialogViewModel>/.test(elec));
  // ★ 规则 id 集合：C# 目录 ↔ JS 引擎 一字不差（防漂移）
  const csIds = [...rulesCs.matchAll(/AuditRule\("([^"]+)"/g)].map(m => m[1]).sort();
  const jsIds = [...rc.matchAll(/\{\s*id:\s*"([^"]+)"/g)].map(m => m[1]).sort();
  ok('审查规则 id 集合：C# AuditRules ↔ JS 17.rulecheck 一字不差（' + csIds.length + ' 条）',
    csIds.length > 0 && csIds.join(',') === jsIds.join(','), csIds.join(','));
}

// ══════════════════════════════════════════════════════════════════════
// POS  nodeSelected 载荷「坐标必带」（2026-11-14 用户报障：弹窗坐标全是 0,0）
//
//   现象：属性对话框里 X/Y 显示 0,0，点「确定」元件被搬回原点。
//   根因：notifyWpfNodeUpdated() 手搓了一份**精简版**载荷，没有 posX/posY ⇒
//         宿主 SelectedComponentInfo.PositionX 记成 0 ⇒ 无条件 setComponentPosition。
//         拖动/缩放/改属性都会走它，所以是常态触发。
//   修法：所有带 id 的 nodeSelected 发送点统一走 canvasGeomOf(cell)（位置/线样式唯一口径）；
//         宿主再加兜底「用户没改坐标就不下发」。
// ══════════════════════════════════════════════════════════════════════
ok("★ POS-1 canvasGeomOf(cell) 是位置/线样式的唯一口径（posX/posY/width/height/lineWidth/lineColor）",
  /function canvasGeomOf\(cell\)/.test(placeInterJs) &&
  /posX:\s*Math\.round/.test(placeInterJs) && /posY:\s*Math\.round/.test(placeInterJs) &&
  /lineWidth:/.test(placeInterJs) && /lineColor:/.test(placeInterJs) &&
  /window\.canvasGeomOf\s*=\s*canvasGeomOf/.test(placeInterJs));

const posXDefs = (placeInterJs.match(/\bposX:/g) || []).length;
const posYDefs = (placeInterJs.match(/\bposY:/g) || []).length;
ok("★ POS-2 posX/posY 只允许在 canvasGeomOf 里定义一次（任何手搓都会让某条载荷漏坐标）",
  posXDefs === 1 && posYDefs === 1, `posX: ${posXDefs} 处 / posY: ${posYDefs} 处`);

const geomSpreads = (placeInterJs.match(/\.\.\.canvasGeomOf\(/g) || []).length;
ok("★ POS-2b 所有 nodeSelected 发送点都展开 canvasGeomOf（选中 / 变更通知 / 两处文本编辑）",
  geomSpreads >= 4, `展开 ${geomSpreads} 处`);

ok("★ POS-3 notifyWpfNodeUpdated 不再手搓 width/height（改走 canvasGeomOf）",
  /function notifyWpfNodeUpdated\(cell\)[\s\S]{0,900}?\.\.\.canvasGeomOf\(cell\)/.test(placeInterJs) &&
  !/function notifyWpfNodeUpdated\(cell\)[\s\S]{0,400}?const size = cell\.getSize\(\)/.test(placeInterJs));

const dlgVmCs = read("ElectricalModule/ViewModels/DevicePropertiesDialogViewModel.cs");
ok("★ POS-4 宿主兜底：坐标没被用户改过就不下发 setComponentPosition",
  /bool IsPositionEdited/.test(dlgVmCs) &&
  /edited \? PositionX : null/.test(dlgVmCs) && /edited \? PositionY : null/.test(dlgVmCs));

console.log(out.join("\n"));
console.log("──────────────────────────────────────────────────────");
console.log("pass=" + pass + " fail=" + fail);
process.exit(fail === 0 ? 0 : 1);
