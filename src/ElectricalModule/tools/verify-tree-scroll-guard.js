#!/usr/bin/env node
// ============================================================
// verify-tree-scroll-guard.js —— 工程树「左移被裁」防护契约（静态）
//
//   背景（2026-10-25 用户三轮报障）：双击图纸 / 折叠项目 → 电气工程树整体左移、
//   左侧被裁、只能调宽度恢复。前两轮修复无效：
//     ① 修错了树（EditorModule/ExplorerPanel，不是电气工程树）；
//     ② 修对了树但诊断细节有误（声称该树设了 HorizontalScrollBarVisibility=Disabled，
//        实际根本没设 = 默认 Auto），且**改完没有重新构建**，用户测的是旧二进制。
//
//   根因（Tests/tools/tree-scroll-repro 实证）：
//     该树未设 ScrollViewer.HorizontalScrollBarVisibility（默认 Auto）⇒ 节点长标题
//     把 content 撑宽（复现台实测 Extent 386.5 > 视口 250）⇒ 选中/折叠/双击图纸时
//     RequestBringIntoView → TreeView 内部 ScrollViewer.MakeVisible 水平滚动
//     （复现台：不拦 offset=60，完全复现用户症状）。
//
//   生产配置 = 双保险（复现台实测两种挂法单独都能拦到 0）：
//     ① TreeView 级 RequestBringIntoView 处理器（TreeView_RequestBringIntoView）
//     ② TreeViewItem 级 EventSetter（ElectricalProjectTreeItemStyle →
//        TreeViewItem_RequestBringIntoView），事件在容器上即被接管，
//        根本冒泡不到内部 ScrollViewer
//
//   复现台跑法（会弹 3 秒窗口，不在 verify-all 里跑）：
//     dotnet run --project Tests/tools/tree-scroll-repro/TreeScrollRepro.csproj
//     期望：基线「选中后=60」复现；A/A2/B/E 四个拦截配置「最终=0」。
//
//   本套件静态断言：XAML 双保险接线 + 代码处理器 + 共享助手 + 复现台在位。
// ============================================================

import { readFileSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = resolve(__dirname, "../..");                    // src/
const MOD = resolve(__dirname, "..");                       // src/ElectricalModule
const REPO = resolve(SRC, "..");                            // 仓库根

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
    if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
    else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const section = (t) => out.push("", "── " + t + " ──────────────────────────────");

const read = (p) => readFileSync(p, "utf8");
const xaml = read(resolve(MOD, "Views/ElectricalDesignView.xaml"));
const cs = read(resolve(MOD, "Views/ElectricalDesignView.xaml.cs")).replace(/\r\n/g, "\n");

// ============================================================
section("1. XAML 双保险接线");

// 1a. 专用样式存在：BasedOn 共享样式 + EventSetter 下沉到 TreeViewItem
ok("电气工程树专用样式 ElectricalProjectTreeItemStyle 存在",
    /<Style x:Key="ElectricalProjectTreeItemStyle" TargetType="TreeViewItem"/.test(xaml));
ok("该样式 BasedOn 共享的 ProductTreeViewItemStyle（不修改共享样式本身）",
    /<Style x:Key="ElectricalProjectTreeItemStyle" TargetType="TreeViewItem"\s+BasedOn="\{StaticResource ProductTreeViewItemStyle\}"/.test(xaml));
ok("样式内挂 RequestBringIntoView EventSetter → TreeViewItem_RequestBringIntoView",
    /<EventSetter Event="RequestBringIntoView" Handler="TreeViewItem_RequestBringIntoView"\s*\/>/.test(xaml));

// 1b. 工程树本体接线
ok("工程树 ItemContainerStyle 用专用样式（不是共享样式）",
    /ItemContainerStyle="\{StaticResource ElectricalProjectTreeItemStyle\}"/.test(xaml));
ok("工程树挂 TreeView 级 RequestBringIntoView 处理器（第 ① 层）",
    /RequestBringIntoView="TreeView_RequestBringIntoView"/.test(xaml));

// 1c. 共享样式没被直接改（防回退：别人往 ProductTreeViewItemStyle 里塞东西会波及报表对话框）
const sharedStyle = read(resolve(SRC, "Shared/Resources/TreeViewStyle.xaml"));
const sharedBlock = sharedStyle.slice(
    sharedStyle.indexOf('x:Key="ProductTreeViewItemStyle"'),
    sharedStyle.indexOf("</Style>", sharedStyle.indexOf('x:Key="ProductTreeViewItemStyle"')));
ok("共享 ProductTreeViewItemStyle 未被塞入 RequestBringIntoView（不波及报表对话框）",
    !/RequestBringIntoView/.test(sharedBlock));

// ============================================================
section("2. 代码处理器（两层 + 共享助手）");

ok("TreeView_RequestBringIntoView 存在且 e.Handled = true",
    /private void TreeView_RequestBringIntoView\(object sender, RequestBringIntoViewEventArgs e\)\s*\n\s*\{\s*\n\s*e\.Handled = true;/.test(cs));
ok("TreeViewItem_RequestBringIntoView 存在且 e.Handled = true",
    /private void TreeViewItem_RequestBringIntoView\(object sender, RequestBringIntoViewEventArgs e\)\s*\n\s*\{\s*\n\s*e\.Handled = true;/.test(cs));
ok("两层共用 ScrollTreeItemVerticallyOnly（只做垂直滚动，水平彻底放弃）",
    // ★ 2026-11-13：助手从 static 改成**实例方法**（要读 _suppressTreeAutoScroll /
    //   VM.IsSyncingTreeSelection 决定"这次要不要补滚"）。规则没变：只允许垂直，禁水平。
    /private void ScrollTreeItemVerticallyOnly\(DependencyObject\? target\)/.test(cs)
    && /ScrollToVerticalOffset\(sv\.VerticalOffset \+ top - 8\)/.test(cs)
    && !/ScrollToHorizontalOffset/.test(cs), "出现 ScrollToHorizontalOffset 即为回退");
ok("两层都调用了共享助手（不是两份各写各的滚动逻辑）",
    (cs.match(/ScrollTreeItemVerticallyOnly\(/g) || []).length >= 3); // 定义 + 两处调用

// ============================================================
section("2b. 「双击打开图纸 ⇒ 树跳动 + 滚动条自己滚」（2026-11-13 用户报障）");

const vmSrc = read(resolve(MOD, "ViewModels/ElectricalDesignViewModel.cs")).replace(/\r\n/g, "\n");

// ① 展开态快照必须 4 层全恢复（旧实现只恢复 项目节点 + 全局文档类型节点）
ok("展开态快照 4 层全恢复（项目 / = 高层 / + 位置 / 结构下 & 文档类型）",
    (vmSrc.match(/IsExpanded = IsExpandedAt\(projPath/g) || []).length >= 4,
    "IsExpandedAt(projPath…) 命中 " + (vmSrc.match(/IsExpanded = IsExpandedAt\(projPath/g) || []).length + " 处");
ok("= 高层 / + 位置 / & 文档类型 节点不再漏设 IsExpanded（旧实现只剩默认 true）",
    /bool IsExpandedAt\(string path\)[\s\S]{0,600}?_projTreeExpandedKeys\.Contains\(path\)\s*\|\|\s*!_projTreeKnownKeys\.Contains\(path\)/.test(vmSrc) &&
    /IsExpanded = IsExpandedAt\(projPath \+ "\/" \+ \(hGrp\.Key \?\? ""\)\)/.test(vmSrc) &&
    /IsExpanded = IsExpandedAt\(projPath \+ "\/" \+ \(hGrp\.Key \?\? ""\) \+ "\/" \+ \(lGrp\.Key \?\? ""\)\)/.test(vmSrc));
ok("快照只记「展开集」不够：另记「已知集」以区分【折叠过】与【快照后新增】",
    /private HashSet<string> _projTreeKnownKeys = new\(\);/.test(vmSrc) &&
    /CollectExpandedKeys\(ProjectTreeNodes, expandedKeys, "", knownKeys\);/.test(vmSrc) &&
    /knownKeys\?\.Add\(path\);/.test(vmSrc),
    "否则新建的页会藏进折叠节点里，用户以为没建成");
ok("快照收集端对 null 分组键做保护（(string?)n.Name ?? \"\"，否则 key 缺段对不上恢复端）",
    /string name = \(string\?\)n\.Name \?\? "";/.test(vmSrc));

// ② 双击打开「已在树上的页」不得重建整棵树
ok("双击打开图纸只在真新增页节点时才重建树（pageAlreadyOnTree 闸门）",
    /bool pageAlreadyOnTree = ownerProj != null;/.test(vmSrc) &&
    /if \(!pageAlreadyOnTree\) RefreshProjectTree\(\);/.test(vmSrc));
ok("ExecuteOpenTreePageAsync 内不再有裸 RefreshProjectTree() 调用",
    (() => {
        const at = vmSrc.indexOf("private async Task ExecuteOpenTreePageAsync(ProjectTreeNode? node)");
        if (at < 0) return false;
        const body = vmSrc.slice(at, at + 2200);
        return !/(^|[^!])\bRefreshProjectTree\(\);/.test(body.replace(/if \(!pageAlreadyOnTree\) RefreshProjectTree\(\);/, ""));
    })());

// ③ 程序化同步期间不许补滚
ok("VM 暴露 IsSyncingTreeSelection（计数器 try/finally，嵌套不会提前复位）",
    /private int _treeSelectionSyncDepth;/.test(vmSrc) &&
    /public bool IsSyncingTreeSelection => _treeSelectionSyncDepth > 0;/.test(vmSrc) &&
    /_treeSelectionSyncDepth\+\+;[\s\S]{0,1200}?finally\s*\{\s*_treeSelectionSyncDepth--;/.test(vmSrc));
ok("View 的补滚助手在程序同步期间直接返回（这是「滚动条自己滚」的直接闸门）",
    /if \(_suppressTreeAutoScroll\) return;/.test(cs) &&
    /DataContext is ElectricalDesignViewModel \{ IsSyncingTreeSelection: true \}\) return;/.test(cs));

// ④ 重建期间保滚动位置
ok("View 旁听 ProjectTreeNodes：Reset 时记偏移并抑制补滚、Add 之后按原偏移恢复",
    /ProjectTreeNodes\.CollectionChanged \+= ProjectTreeNodes_CollectionChanged;/.test(cs) &&
    /NotifyCollectionChangedAction\.Reset/.test(cs) &&
    /_treeOffsetBeforeRebuild = sv\?\.VerticalOffset \?\? double\.NaN;/.test(cs) &&
    /ScrollToVerticalOffset\(offset\)/.test(cs) &&
    /DispatcherPriority\.Background/.test(cs));
ok("空工程兜底：Reset 后没有任何 Add 时解除抑制（否则自动补滚会被永久关掉）",
    /DispatcherPriority\.ApplicationIdle/.test(cs));
ok("项目树 TreeView 有 x:Name（View 才找得到内部 ScrollViewer）",
    /x:Name="ProjectTreeView"/.test(xaml));

// ============================================================
section("3. 复现台在位（Tests/tools/tree-scroll-repro）");

const repro = resolve(REPO, "Tests/tools/tree-scroll-repro");
ok("复现台存在（TreeScrollRepro.csproj + Program.cs）",
    existsSync(resolve(repro, "TreeScrollRepro.csproj")) && existsSync(resolve(repro, "Program.cs")));
if (existsSync(resolve(repro, "Program.cs"))) {
    const rp = read(resolve(repro, "Program.cs"));
    ok("复现台覆盖：不拦基线 + TreeView 级 + TreeViewItem 级 + 双保险 四组对照",
        /A:处理器挂TreeView/.test(rp) && /B:处理器挂TreeViewItem/.test(rp) && /C:不拦截\(基线\)/.test(rp) && /E:双保险/.test(rp));
    ok("复现台覆盖用户两个触发面：选中（双击图纸）+ 折叠项目",
        /IsSelected = true/.test(rp) && /IsExpanded = false/.test(rp));
    ok("复现台判据：基线 offset>0 复现、拦截组全 0 才 exit 0",
        /double\.Parse\(baselineBad\) > 0 && guardedAllZero/.test(rp));
}

// ============================================================
section("4. 汇总");
out.push("", `合计：${pass} PASS / ${fail} FAIL`);
console.log(out.join("\n"));
process.exit(fail === 0 ? 0 : 1);
