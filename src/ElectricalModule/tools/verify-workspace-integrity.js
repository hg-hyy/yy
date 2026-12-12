#!/usr/bin/env node
// ============================================================
// verify-workspace-integrity.js —— 电气工作区「工程交叉污染」防护套件
//
//   背景（2026-10-25 用户实测事故）：
//     工程树「电机启保停」项目下混入「PLC 控制电机启保停原理图」且同一页两份；
//     两个项目打开同一份内容、删除互相影响。磁盘实证：内存态页对象被挂进错误工程
//     （RegisterTabToActiveProject 无归属守卫 / 保存合并无守卫），退出时
//     SaveWorkspaceWithCanvasFlushAsync 把脏状态写进磁盘（15:48 时间戳）。
//
//   本套件四段：
//     0. 磁盘体检    —— <bin>/ElectricalProjects 实文件：页 Id 工程内唯一、
//                        跨工程不共享、内置工程不被外来页污染
//     1. 修复工具    —— repair-workspace-contamination.mjs 契约 + dry-run 必须报"干净"
//     2. C# 守卫契约 —— 归属守卫 / 保存合并守卫 / 去重 choke point / 导入加固
//                        / 打开工程入口收敛 / 树单击路径（读源码断言，防回退）
//     3. 汇总        —— 任一段 FAIL 即 exit 1
//
//   用法：node verify-workspace-integrity.js
//   环境：WORKSPACE_DIR 可覆盖磁盘体检目录（默认 <repo>/src/TestStudio/bin/Debug/<tfm>/ElectricalProjects）
// ============================================================

import { readFileSync, existsSync, readdirSync, statSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { execFileSync } from "node:child_process";

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = resolve(__dirname, "../..");                    // src/
const MOD = resolve(__dirname, "..");                       // src/ElectricalModule
const TFM = "net10.0-windows10.0.19041.0";
const DEFAULT_WS = resolve(SRC, `TestStudio/bin/Debug/${TFM}/TestStudio/ElectricalProjects`);
const WS = process.env.WORKSPACE_DIR ? resolve(process.env.WORKSPACE_DIR) : DEFAULT_WS;

let pass = 0, fail = 0;
const out = [];
const ok = (name, cond, extra) => {
  if (cond) { pass++; out.push("PASS  " + name + (extra ? "   [" + extra + "]" : "")); }
  else { fail++; out.push("FAIL  " + name + (extra ? "   [" + extra + "]" : "")); }
};
const info = (t) => out.push("      " + t);
const section = (t) => out.push("", "── " + t + " ──────────────────────────────");

const read = (p) => readFileSync(p, "utf8");
const readCs = (p) => read(p).replace(/\r\n/g, "\n")
  .replace(/^[ \t]*\/\/.*$/gm, "")
  .replace(/\/\*[\s\S]*?\*\//g, "");

// ============================================================
section("0. 磁盘工作区体检（真实 .elecproj）");

const loadProject = (file) => {
  try { return JSON.parse(read(file)); } catch { return null; }
};

if (!existsSync(WS)) {
  ok("磁盘工作区目录存在（可跳过时记 PASS）", true, `目录不存在，跳过实文件体检：${WS}`);
} else {
  const projDirs = readdirSync(WS, { withFileTypes: true })
    .filter((d) => d.isDirectory() && !d.name.startsWith("_"))
    .map((d) => d.name);
  ok("工作区里有工程文件夹", projDirs.length > 0, projDirs.join(" / "));

  const idOwner = new Map();       // 页 Id → 工程名
  let dupInProj = 0, sharedAcross = 0, foreignInBuiltIn = 0, broken = 0;
  const details = [];

  // 内置工程 → 模板（外来页判定的基准）
  const templateOf = (name) => {
    const tplName = name === "演示项目（内置）" ? "DemoProject.template.elecproj"
      : name === "电机正反转演示（内置）" ? "DemoProjectReversing.template.elecproj" : null;
    return tplName ? resolve(WS, "_templates", tplName) : null;
  };

  for (const dir of projDirs) {
    const file = resolve(WS, dir, dir + ".elecproj");
    // ★ 2026-10-28 修复：兜底找到的文件名要拼回完整路径（原代码把裸文件名传给 read，
    //   相对 cwd 读不到 ⇒ 所有"文件夹名≠文件名"的工程都误报"解析失败"）。
    const foundName = readdirSync(resolve(WS, dir)).find((x) => x.endsWith(".elecproj"));
    const alt = existsSync(file) ? file : (foundName ? resolve(WS, dir, foundName) : null);
    if (!alt) { broken++; details.push(`${dir}: 无 .elecproj`); continue; }
    const proj = loadProject(alt);
    if (!proj || !Array.isArray(proj.Pages)) { broken++; details.push(`${dir}: 解析失败`); continue; }

    const ids = proj.Pages.map((p) => p.Id);
    const dup = ids.filter((v, i) => ids.indexOf(v) !== i);
    if (dup.length) { dupInProj += dup.length; details.push(`${dir}: 工程内重复页 Id ${[...new Set(dup)].join(",")}`); }

    for (const id of ids) {
      if (idOwner.has(id) && idOwner.get(id) !== dir) {
        sharedAcross++;
        details.push(`页 Id ${id} 同时属于 ${idOwner.get(id)} 与 ${dir}`);
      } else idOwner.set(id, dir);
    }

    // 内置工程：不允许出现模板里没有的外来页（污染的典型形态）
    const tpl = templateOf(dir);
    if (tpl && existsSync(tpl)) {
      const tplIds = new Set((loadProject(tpl).Pages || []).map((p) => p.Id));
      const foreign = ids.filter((x) => !tplIds.has(x));
      if (foreign.length) {
        foreignInBuiltIn += foreign.length;
        details.push(`${dir}: 混入模板外的页 ${foreign.join(",")}`);
      } else {
        info(`${dir}: ${proj.Pages.length} 页，与模板一致（无外来页）`);
      }
    } else {
      info(`${dir}: ${proj.Pages.length} 页 [${ids.slice(0, 4).join(", ")}${ids.length > 4 ? " …" : ""}]`);
    }
  }

  ok("所有工程文件可解析且含 Pages", broken === 0, broken ? details.join("；") : `${projDirs.length} 个工程`);
  ok("工程内无重复页 Id（同一页不会出现两份）", dupInProj === 0, dupInProj ? details.join("；") : "");
  ok("跨工程无共享页 Id（一个页只属于一个工程）", sharedAcross === 0, sharedAcross ? details.join("；") : "");
  ok("内置演示工程无外来页（不被用户图纸污染）", foreignInBuiltIn === 0, foreignInBuiltIn ? details.join("；") : "");
}

// ============================================================
section("1. 修复工具契约（repair-workspace-contamination.mjs）");

const REPAIR = resolve(__dirname, "repair-workspace-contamination.mjs");
ok("修复工具存在", existsSync(REAIR_SHIM()));
function REAIR_SHIM() { return REPAIR; }
if (existsSync(REPAIR)) {
  const rp = read(REPAIR);
  ok("默认 dry-run（不加 --apply 不写文件）", /--apply/.test(rp) && /dry-run/.test(rp));
  ok("--apply 前自动备份整个工作区", /fs\.cpSync\(root,\s*backup/.test(rp));
  ok("去重保留规则：内容长/格数多优先，不盲信 updateTime", /cells: cellCount/.test(rp) && /live: p\.FilePath \? 0 : 1/.test(rp));
  if (existsSync(WS)) {
    // 对真实工作区跑 dry-run：必须报"无需修复"（磁盘干净）
    let dryOut = "";
    try {
      dryOut = execFileSync(process.execPath, [REPAIR, "--root", WS], { encoding: "utf8", timeout: 120000 });
    } catch (e) { dryOut = String(e.stdout || e.message); }
    ok("修复工具 dry-run 报告磁盘干净（无重复/无需裁剪）",
      /未发现需要修复的工程/.test(dryOut), dryOut.split("\n").filter((l) => /修复|✂|去重|裁剪/.test(l)).slice(0, 3).join("；"));
  }
}

// ============================================================
section("2. C# 守卫契约（读源码断言，防回退）");

const vm = readCs(resolve(MOD, "ViewModels/ElectricalDesignViewModel.cs"));
const svc = readCs(resolve(MOD, "Services/ProjectWorkspaceService.cs"));

// 2a. RegisterTabToActiveProject 归属守卫
const regBody = vm.slice(vm.indexOf("private void RegisterTabToActiveProject"));
const regFn = regBody.slice(0, regBody.indexOf("\n    }"));
ok("RegisterTabToActiveProject 有归属守卫（他工程的页改切活跃项目，绝不挂载）",
  /WorkspaceProjects\.FirstOrDefault\(p => p\.Pages\.Contains\(tab\)\)/.test(regFn)
  && /ActiveProject = owner/.test(regFn)
  && /防跨工程污染/.test(regFn), regFn.length + " 字符");

// 2b. SyncOpenTabsIntoActiveProject 守卫 + 三个保存入口都走它
ok("SyncOpenTabsIntoActiveProject 存在且带归属守卫",
  /private void SyncOpenTabsIntoActiveProject\(\)/.test(vm)
  && /跳过他工程页/.test(vm));
const bareMerge = (vm.match(/foreach \(var tab in OpenTabs\)\s*\n\s*\{\s*\n\s*if \(!ActiveProject\.Pages\.Contains\(tab\)\)/g) || []).length;
ok("保存/关闭路径不再有裸合并循环（统一走 SyncOpenTabsIntoActiveProject）", bareMerge === 0, `残留 ${bareMerge} 处`);
ok("SaveCurrentWorkspaceToDisk 调用 SyncOpenTabsIntoActiveProject",
  /public void SaveCurrentWorkspaceToDisk\(\)[\s\S]{0,600}?SyncOpenTabsIntoActiveProject\(\)/.test(vm));
ok("SaveWorkspaceWithCanvasFlushAsync 调用 SyncOpenTabsIntoActiveProject",
  /public async Task SaveWorkspaceWithCanvasFlushAsync\(\)[\s\S]{0,900}?SyncOpenTabsIntoActiveProject\(\)/.test(vm));
ok("ExecuteCloseProject 合并走 SyncOpenTabsIntoActiveProject",
  /ExecuteCloseProject[\s\S]{0,2200}?SyncOpenTabsIntoActiveProject\(\)/.test(vm));

// 2c. ProjectWorkspaceService 去重 choke point
ok("DeduplicatePages 存在且公开（保存前/加载后/导入前共用）",
  /public static int DeduplicatePages\(ElectricalProjectModel project\)/.test(svc));
ok("SaveProjectFolder（唯一写盘点）保存前去重",
  /SaveProjectFolder[\s\S]{0,500}?DeduplicatePages\(project\)/.test(svc));
ok("LoadWorkspace 加载即自愈（去重 + 日志）",
  /DeduplicatePages\(project\)[\s\S]{0,400}?加载自愈/.test(svc));

// 2d. 导入加固
ok("ImportProjectJsonAsync 载入后页 Id 去重",
  /DeduplicatePages\(loadedProject\)/.test(vm) && /导入去重/.test(vm));
ok("ImportProjectJsonAsync 同名多实例告警（不静默）",
  /工程重名/.test(vm) && /sameNamed\.Count > 1/.test(vm));
ok("模式 C（工作区数组）导入也逐工程去重",
  /foreach \(var p in projects\)\s*\n\s*\{[\s\S]{0,200}?DeduplicatePages\(p\)/.test(vm));

// 2e. 打开工程入口收敛（原实现大小写敏感 + 不查重）
const openBody = vm.slice(vm.indexOf("private async Task ExecuteOpenProjectFileAsync"));
const openFn = openBody.slice(0, openBody.indexOf("\n    }"));
ok("「打开项目文件」对话框收敛到 ImportProjectJsonAsync（继承查重/去重/落盘）",
  /await ImportProjectJsonAsync\(rawJson, projName, filePath\)/.test(openFn));
ok("该入口不再自己 WorkspaceProjects.Add（消除同名双实例）",
  !/WorkspaceProjects\.Add\(project\)/.test(openFn));

// 2f. 树单击页节点路径也切活跃项目
//    ⚠ 断言只认代码不认注释：readCs 会剥掉整行 // 注释，别用注释文案做锚点。
ok("工程树单击页节点先切活跃项目到归属工程（与双击路径一致）",
  /var ownerProj = WorkspaceProjects\.FirstOrDefault\(p => p\.Pages\.Contains\(node\.TargetPage\)\);\s*\n\s*if \(ownerProj != null && ActiveProject != ownerProj\)\s*\n\s*\{\s*\n\s*ActiveProject = ownerProj;/.test(vm));

// ============================================================
section("3. 图纸跨工程剪贴板契约（复制/剪切/粘贴图纸）");

const clipSvc = resolve(MOD, "Services/PageClipboardService.cs");
ok("PageClipboardService 存在（纯函数服务：深拷贝 + 归属解析）", existsSync(clipSvc));
if (existsSync(clipSvc)) {
    const svc2 = readCs(clipSvc);
    ok("CloneForPaste = JsonSerializer 往返深拷贝 + 新 Guid + 清瞬态标志",
        /JsonSerializer\.Serialize\(source\)/.test(svc2)
        && /clone\.Id = Guid\.NewGuid\(\)\.ToString\("N"\)/.test(svc2)
        && /clone\.IsDirty = false/.test(svc2));
    ok("ResolveOwnerProject 沿 Parent 链找工程根（跨工程粘贴的目标解析）",
        /for \(var cur = node\.Parent; cur != null; cur = cur\.Parent\)/.test(svc2)
        && /cur\.NodeType != "Project"/.test(svc2));
    ok("页码/标题规则：冲突才让位、同工程同名才加后缀",
        /public static int ResolvePageIndex/.test(svc2) && /public static bool HasSameTitle/.test(svc2));
}
ok("VM 剪贴板是 PageClipboardItem（深拷贝+来源工程），不再是活 DiagramTabItem 引用",
    /private PageClipboardItem\? _pageClipboard = null;/.test(vm)
    && !/private DiagramTabItem\? _copiedPageTab/.test(vm));
ok("粘贴目标 = 节点归属工程（ResolveOwnerProject），不再是 ActiveProject 一把梭",
    /var targetProject = PageClipboardService\.ResolveOwnerProject\(node, WorkspaceProjects\) \?\? ActiveProject;/.test(vm));
ok("粘贴后立即落盘（原实现只刷树不保存，重启即丢）",
    /ExecutePastePageAsync[\s\S]{0,2600}?SaveCurrentWorkspaceToDisk\(\);/.test(vm));
ok("粘贴路径不再走 RegisterTabToActiveProject（旧实现据此挂错工程）",
    !/ExecutePastePageAsync[\s\S]{0,2600}?RegisterTabToActiveProject/.test(vm));
ok("剪贴板状态通知三件套（HasPageClipboard / PageClipboardHeader / NotifyPageClipboardChanged）",
    /public bool HasPageClipboard => _pageClipboard != null;/.test(vm)
    && /public string PageClipboardHeader =>/.test(vm)
    && /private void NotifyPageClipboardChanged\(\)/.test(vm));
const viewXaml = read(resolve(MOD, "Views/ElectricalDesignView.xaml"));
ok("XAML：粘贴项 Header 带来源工程、Visibility 绑 HasPageClipboard",
    /Header="\{Binding Source=\{StaticResource VMProxy\}, Path=Data\.PageClipboardHeader\}"/.test(viewXaml)
    && /Path=Data\.HasPageClipboard, Converter=\{StaticResource BoolToVisibilityConverter\}/.test(viewXaml));
ok("XAML：复制/剪切只对页节点开放（分组节点没有 TargetPage）",
    /Path=Data\.CopyPageCommand[\s\S]{0,900}?ConverterParameter=Page/.test(viewXaml)
    && /Path=Data\.CutPageCommand[\s\S]{0,900}?ConverterParameter=Page/.test(viewXaml));

// ============================================================
section("4. 汇总");
out.push("", `合计：${pass} PASS / ${fail} FAIL`);
console.log(out.join("\n"));
process.exit(fail === 0 ? 0 : 1);
