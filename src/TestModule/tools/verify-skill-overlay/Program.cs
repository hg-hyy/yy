// verify-skill-overlay —— overlay 技能分发验证（发行库只读引用 + 工作区覆盖层 + 版本戳 + 迁移让位）
//
// 背景（2026-11-03）：默认技能原先每次启动整包复制进工作区，而 CopyMissingFiles 从不覆盖已有文件
//   → 产品升级永远传不到老工作区（"发行库改了、技能还是半年前的"），还白占一份空间。
//   现在改成两棵根：{BaseDirectory}/TestStudio/DefaultSkills = 发行库（只读引用，不复制），
//   工作区 Templates/SkillTemplates = overlay（用户自建或本地改过的技能），同名时 overlay 优先。
//
// 本 harness 用真实 StorageService / SkillService / SkillLibrary，在自身 bin 里搭两棵根：
//   T1 生效根顺序；T2 内置技能零拷贝生效；T3 同名 overlay 压住内置并标记 ShadowsBuiltin；
//   T4 `_legacy` 整棵跳过；T5 frontmatter version 解析；T6 只有逐字节等于内置才允许让位；
//   T7 基线戳读写与自身指纹排除；T8 内置升级不动本地（分不清"改过"还是"旧版"就不赌）；
//   T9 SkillService 迁移（让位 / 冻结基线 / 播种 JSON 技能）；
//   T9b 第二次启动不得把冻结过的本地副本判成纯镜像（老实现的静默回滚回归护栏）；
//   T10 GetSkills 两棵根（IsBuiltin / Version）；T11 电气/自控关键词表唯一口径；
//   T12 卸载 overlay 即回落内置。

using Agent.Providers;
using Agent.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using System.Collections.ObjectModel;
using System.Text;
using Prism.Events;
using Tools.Services;

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  + {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
    else { fail++; Console.WriteLine($"  ! {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}

string SkillMd(string name, string version, string desc, string body = "正文")
{
    if (version.Length == 0)
        return $"""
        ---
        name: {name}
        description: {desc}
        ---

        {body}
        """;
    return $"""
        ---
        name: {name}
        description: {desc}
        version: {version}
        ---

        {body}
        """;
}

string MakeSkill(string root, string name, string version, string desc,
    string body = "正文", bool withScript = false, string extraFile = "")
{
    var dir = Path.Combine(root, name);
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "SKILL.md"),
        SkillMd(name, version, desc, body), new UTF8Encoding(false));
    if (withScript)
    {
        var scripts = Path.Combine(dir, "scripts");
        Directory.CreateDirectory(scripts);
        File.WriteAllText(Path.Combine(scripts, "run.mjs"), "console.log('ok');");
    }
    if (extraFile.Length > 0)
        File.WriteAllText(Path.Combine(dir, "notes.md"), extraFile);
    return dir;
}

// ── 0. 搭台：bin/TestStudio 下先写 config.json，再建 StorageService（与产品同根同口径） ──
string appData = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TestStudio");
string releaseRoot = Path.Combine(appData, "DefaultSkills");
const string wsName = "ovl";
string wsPath = Path.Combine(appData, "Workspaces", wsName);
foreach (var wipe in new[] { releaseRoot, wsPath })
    if (Directory.Exists(wipe)) Directory.Delete(wipe, true);
Directory.CreateDirectory(appData);
File.WriteAllText(Path.Combine(appData, "config.json"),
    """{"currentWorkspaceName":"ovl","workspaces":{"ovl":{"name":"ovl","description":""}}}""");

// ★ 2026-12-07：必须显式把数据根钉到本轮夹具目录。
//   2026-11-30 起 DataRoot.Resolve() 默认是 %USERPROFILE%\TestStudio —— 不钉的话
//   夹具的 config.json 写在 bin\TestStudio，StorageService 却去读用户真实数据根：
//   扫描/播种全落在真实工作区里（污染现场），且"JSON 技能播种"因为那里已有 json 直接跳过、断言假红。
Core.Services.DataRoot.Override = appData;

var storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());
string overlay = storage.GetFolder("", "", FolderCategory.SkillTemplates);

Console.WriteLine($"发行库根: {releaseRoot}");
Console.WriteLine($"工作区 overlay 根: {overlay}");
Console.WriteLine();

// 发行库（内置）：builtin-only 不建本地副本；mirror-skill / touched-skill 稍后在 overlay 放副本
MakeSkill(releaseRoot, "builtin-only", "1.2.3", "只在发行库里的内置技能");
MakeSkill(releaseRoot, "mirror-skill", "1.0.0", "本地未改过的内置技能", withScript: true);
MakeSkill(releaseRoot, "touched-skill", "2.0.0", "本地被改过的内置技能");
MakeSkill(releaseRoot, "plc-alarm", "1.0.0", "PLC 报警与联锁处理");
MakeSkill(releaseRoot, "override-skill", "3.0.0", "发行库里的同名技能（用户另装了一份，不该被还原）");
File.WriteAllText(Path.Combine(releaseRoot, "dyn-skill.json"),
    """{"id":"dyn-skill","name":"动态技能","description":"JSON 动态技能","implementationType":"PYTHON","isEnabled":true,"implementationScript":"print(1)"}""");

// ── T1 生效根顺序：overlay 在前，用户级（若存在）居中，发行库在后 ──
Console.WriteLine("T1 生效根");
var roots = SkillLibrary.ResolveRoots(storage);
int expectedRoots = 2 + (Directory.Exists(SkillPaths.UserRoot) ? 1 : 0);
Check(roots.Count == expectedRoots, "工作区 + 用户级（存在才有） + 发行库都参与扫描", $"实际 {roots.Count} 棵");
Check(roots.Count >= 2 && string.Equals(Path.GetFullPath(roots[0]), Path.GetFullPath(overlay),
    StringComparison.OrdinalIgnoreCase), "第一棵 = 工作区 overlay（优先）");
Check(roots.Count >= 1 && string.Equals(Path.GetFullPath(roots[^1]), Path.GetFullPath(releaseRoot),
    StringComparison.OrdinalIgnoreCase), "最后一棵 = 发行库（只读引用）");
Check(SkillLibrary.ResolveRoot(storage).Contains("SkillTemplates"), "单根接口仍返回 overlay 层");

// ── T2 内置技能零拷贝生效 ──
Console.WriteLine("T2 内置技能零拷贝");
var scanBuiltinOnly = SkillLibrary.ScanInstalled(storage);
var builtinOnly = scanBuiltinOnly.FirstOrDefault(s => s.Name == "builtin-only");
Check(builtinOnly != null, "发行库技能被扫到（工作区没有副本）");
Check(builtinOnly?.Source == SkillLibrary.Origin.Builtin, "来源标记为 Builtin", $"实际 {builtinOnly?.Source}");
Check(builtinOnly?.Version == "1.2.3", "frontmatter version 读出来", $"实际 [{builtinOnly?.Version}]");
Check(builtinOnly != null && !SkillPaths.IsInReleaseRoot(overlay)
      && SkillPaths.IsInReleaseRoot(builtinOnly.Directory), "目录落在发行库（可据此拒绝写操作）");
Check(!Directory.Exists(Path.Combine(overlay, "builtin-only")), "工作区没有被复制进一份（零拷贝）");
Check(SkillLibrary.HasBuiltinCounterpart("builtin-only"), "HasBuiltinCounterpart 认这台内置技能");
Check(!SkillLibrary.HasBuiltinCounterpart("no-such-skill"), "不存在的技能不认");

// ── T5 无 version 标注也能解析 ──
Console.WriteLine("T5 frontmatter");
Check(SkillLibrary.TryParseFrontmatter(SkillMd("a", "", "描述"), out var n5, out var d5, out var v5)
      && n5 == "a" && d5 == "描述" && v5.Length == 0, "缺省 version = 空串（不当 0.0.0 乱填）");
Check(SkillLibrary.TryParseFrontmatter(SkillMd("a", "1.4.0", "描述"), out _, out _, out var v5b) && v5b == "1.4.0",
      "带 version 正常解析");
Check(!SkillLibrary.TryParseFrontmatter("# 没有 frontmatter", out _, out _, out _), "无 frontmatter 判为无效");
Check(!SkillLibrary.TryParseFrontmatter("---\ndescription: 只有描述\n---\n", out _, out _, out _), "缺 name 判为无效");

// 工作区 overlay：mirror（与内置逐字节一致）、touched（改过、无基线=老工作区遗留）、mine（用户自建）
MakeSkill(overlay, "mirror-skill", "1.0.0", "本地未改过的内置技能", withScript: true);
MakeSkill(overlay, "touched-skill", "2.0.0", "本地被改过的内置技能", body: "用户在本地补了一段私有约定");
MakeSkill(overlay, "mine-skill", "", "用户自建技能");
// 用户主动装的内置同名技能：内容与新基线逐字节一致，最容易被迁移误判成"纯镜像"而还原
string overrideDir = MakeSkill(overlay, "override-skill", "3.0.0", "发行库里的同名技能（用户另装了一份，不该被还原）");
SkillLibrary.WriteBaseline(overrideDir, new SkillLibrary.SkillBaseline
{
    Name = "override-skill", Version = "9.9.9", Origin = "installed",
    WrittenAt = "2026-11-03 00:00:00", Files = SkillLibrary.FingerprintDir(overrideDir),
});
MakeSkill(overlay, "old-skill", "0.1.0", "让位前的旧副本", extraFile: "x");
Directory.CreateDirectory(Path.Combine(overlay, "_legacy"));
Directory.Move(Path.Combine(overlay, "old-skill"), Path.Combine(overlay, "_legacy", "old-skill"));

// ── T3 同名 overlay 压住内置 ──
Console.WriteLine("T3 overlay 压住同名内置");
var scan = SkillLibrary.ScanInstalled(storage);
var mirrored = scan.FirstOrDefault(s => s.Name == "mirror-skill");
Check(mirrored != null && mirrored.Source == SkillLibrary.Origin.Overlay, "同名时生效的是本地副本");
Check(mirrored?.ShadowsBuiltin == true, "ShadowsBuiltin 标记（提示卸载本地副本可回落）");
Check(mirrored != null && Path.GetFullPath(mirrored.Directory).StartsWith(
    Path.GetFullPath(overlay), StringComparison.OrdinalIgnoreCase), "生效目录在工作区里");
var mine = scan.FirstOrDefault(s => s.Name == "mine-skill");
Check(mine?.Source == SkillLibrary.Origin.Overlay && mine?.ShadowsBuiltin == false,
      "用户自建技能无内置同名，ShadowsBuiltin=false");
Check(scan.Count(s => s.Name == "mirror-skill") == 1, "同名技能只出一条（不重复）", $"实际 {scan.Count(s => s.Name == "mirror-skill")} 条");
Check(mirrored?.HasScripts == true, "scripts/ 目录被识别（Agent 可执行）");

// ── T4 `_legacy` 整棵跳过 ──
Console.WriteLine("T4 内部目录跳过");
Check(!Directory.Exists(Path.Combine(overlay, "old-skill"))
      && File.Exists(Path.Combine(overlay, "_legacy", "old-skill", "SKILL.md")), "旧副本已挪进 _legacy 且文件仍在（可回滚）");
Check(scan.All(s => s.Name != "old-skill"), "_legacy 里的技能不参与生效", $"扫描 {scan.Count} 条");

// ── T6 / T7 / T8 overlay 判定：只有「逐字节等于内置」才允许让位 ──
Console.WriteLine("T6/T7/T8 overlay 判定");
Check(SkillLibrary.ClassifyOverlay(Path.Combine(overlay, "mirror-skill"),
    Path.Combine(releaseRoot, "mirror-skill")) == SkillLibrary.OverlayState.PristineMirror,
    "逐字节一致 = 纯镜像（让位不会丢掉任何用户写的东西）");
Check(SkillLibrary.ClassifyOverlay(Path.Combine(overlay, "touched-skill"),
    Path.Combine(releaseRoot, "touched-skill")) == SkillLibrary.OverlayState.Modified,
    "内容与内置不同且无基线 = 保守判 Modified（绝不误删用户改动）");
Check(SkillLibrary.ClassifyOverlay(Path.Combine(overlay, "mine-skill"), null) == SkillLibrary.OverlayState.Modified,
    "发行库没有同名技能 = 本地是唯一副本，判 Modified 保住");
Check(SkillLibrary.ClassifyOverlay(overrideDir, Path.Combine(releaseRoot, "override-skill"))
    == SkillLibrary.OverlayState.Modified,
    "内容恰好等于内置，但基线 Origin=installed → 仍判 Modified（用户主动装的覆盖不能自动让位）");

// 基线戳本身：能写能读，且不参与自身指纹（否则写完就自证"被改过"）
var fpMine = SkillLibrary.FingerprintDir(Path.Combine(overlay, "mine-skill"));
SkillLibrary.WriteBaseline(Path.Combine(overlay, "mine-skill"), new SkillLibrary.SkillBaseline
{
    Name = "mine-skill", Version = "", Origin = "installed",
    WrittenAt = "2026-11-03 00:00:00", Files = fpMine,
});
Check(SkillLibrary.ReadBaseline(Path.Combine(overlay, "mine-skill"))?.Files.Count == fpMine.Count,
    "基线戳能写能读");
Check(!fpMine.ContainsKey(SkillPaths.BaselineFileName), "基线戳不参与自身指纹");

// 内置升级后本地停留在旧版：分不清"用户改过"还是"只是旧"，一律保留本地
MakeSkill(releaseRoot, "lag-skill", "1.0.0", "内置老版本");
string lagDir = MakeSkill(overlay, "lag-skill", "1.0.0", "内置老版本");
Check(SkillLibrary.ClassifyOverlay(lagDir, Path.Combine(releaseRoot, "lag-skill"))
    == SkillLibrary.OverlayState.PristineMirror, "内置升级前：本地逐字节等于内置");
MakeSkill(releaseRoot, "lag-skill", "2.0.0", "内置新版本", body: "内置 v2 改过的正文");
Check(SkillLibrary.ClassifyOverlay(lagDir, Path.Combine(releaseRoot, "lag-skill"))
    == SkillLibrary.OverlayState.Modified, "内置升到 v2：本地旧副本判 Modified，不被覆盖也不被误删");
File.WriteAllText(Path.Combine(overlay, "touched-skill", "notes.md"), "用户本地新增的笔记");
Check(SkillLibrary.ClassifyOverlay(Path.Combine(overlay, "touched-skill"),
    Path.Combine(releaseRoot, "touched-skill")) == SkillLibrary.OverlayState.Modified,
    "用户改过 → 不动本地");

// ── T10 产品技能列表（StorageService.GetSkills）也吃两棵根 ──
Console.WriteLine("T10 产品技能列表");
var ui = storage.GetSkills();
var uiBuiltin = ui.FirstOrDefault(s => s.Id == "builtin-only");
Check(uiBuiltin != null, "发行库技能出现在产品技能 Tab（不用复制进工作区）");
Check(uiBuiltin?.IsBuiltin == true, "IsBuiltin 标记为只读引用");
Check(uiBuiltin?.Version == "1.2.3", "列表带版本号", $"实际 [{uiBuiltin?.Version}]");
Check(ui.First(s => s.Id == "mirror-skill").FilePath!.Contains("SkillTemplates"),
    "同名时列表指向 overlay 副本（先到先得）");
Check(ui.All(s => s.Id != "old-skill"), "_legacy 不进列表");
Check(ui.Any(s => s.Id == "mine-skill"), "用户自建技能在列");

// ── T11 关键词表唯一口径 ──
Console.WriteLine("T11 电气/自控判定");
Check(SkillPaths.IsControlDomain("plc-alarm", "PLC 报警与联锁处理"), "PLC 类判为自控域");
Check(SkillPaths.IsControlDomain("electrical-schematic-gen", "生成电气原理图"), "electrical 判为自控域");
Check(SkillPaths.IsControlDomain("x", "自控回路整定"), "自控关键词判为自控域");
Check(!SkillPaths.IsControlDomain("mindflow-diagram", "画流程图/泳道图"), "画图技能不属于自控域");
Check(!SkillPaths.IsControlDomain("", ""), "空文本不误判");

// ── T9 SkillService 迁移（构造即跑 EnsureDefaultSkills） ──
Console.WriteLine("T9 启动迁移");
var logs = new CapturedLog();
_ = new SkillService(storage, new NullStudio(), logs);

Check(!Directory.Exists(Path.Combine(overlay, "mirror-skill")),
    "纯镜像本地副本让位发行库（工作区不再占一份）");
var legacy = Directory.Exists(Path.Combine(overlay, "_legacy"))
    ? Directory.GetDirectories(Path.Combine(overlay, "_legacy"))
        .FirstOrDefault(d => Path.GetFileName(d).StartsWith("mirror-skill-"))
    : null;
Check(legacy != null, "旧副本挪进 _legacy/<name>-<时间戳> 而不是删除", legacy ?? "");
Check(legacy != null && File.Exists(Path.Combine(legacy, "SKILL.md"))
    && File.Exists(Path.Combine(legacy, "scripts", "run.mjs")), "整包搬走（含 scripts/）");
Check(Directory.Exists(Path.Combine(overlay, "touched-skill")), "用户改过的本地副本继续生效（没被动）");
Check(File.Exists(Path.Combine(overlay, "touched-skill", SkillPaths.BaselineFileName)),
    "当场冻结基线戳（记下内置版本号，供后续升级提示）");
Check(logs.Lines.Any(l => l.Contains("旧镜像让位发行库")), "迁移日志说明让位去向");
Check(logs.Lines.Any(l => l.Contains("冻结基线")), "迁移日志说明本地生效并冻结基线");
Check(File.Exists(Path.Combine(overlay, "dyn-skill.json")), "JSON 动态技能仍按老规则播种");
Check(Directory.Exists(Path.Combine(overlay, "override-skill")),
    "用户主动装的同名技能不会被迁移还原（基线 Origin=installed 保护）");

var scanAfter = SkillLibrary.ScanInstalled(storage);
var mirrorAfter = scanAfter.FirstOrDefault(s => s.Name == "mirror-skill");
Check(mirrorAfter?.Source == SkillLibrary.Origin.Builtin && mirrorAfter?.Version == "1.0.0",
    "让位后直接吃发行库（零拷贝、零手工同步）", $"版本 [{mirrorAfter?.Version}]");
Check(mirrorAfter?.ShadowsBuiltin == false, "生效方变成内置后不再标记压住");
Check(scanAfter.All(s => !s.Name.StartsWith("old-skill")), "让位后的 _legacy 仍不参与生效");
var ovAfter = scanAfter.FirstOrDefault(s => s.Name == "override-skill");
Check(ovAfter?.Source == SkillLibrary.Origin.Overlay && ovAfter?.ShadowsBuiltin == true,
    "装上去的那份继续压住内置版本", $"来源 {ovAfter?.Source} / 压住 {ovAfter?.ShadowsBuiltin}");

// ── T9b 第二次启动：冻结过基线的本地副本绝不能被判成"纯镜像"而还原（回归护栏） ──
Console.WriteLine("T9b 第二次启动");
var lagBefore = File.ReadAllText(Path.Combine(overlay, "lag-skill", "SKILL.md"));
MakeSkill(releaseRoot, "lag-skill", "3.0.0", "内置又升了一版", body: "内置 v3 改过的正文");
var logs2 = new CapturedLog();
_ = new SkillService(storage, new NullStudio(), logs2);
Check(Directory.Exists(Path.Combine(overlay, "touched-skill"))
      && File.Exists(Path.Combine(overlay, "touched-skill", "notes.md")),
    "第二次启动仍不还原用户改过的副本（老实现会在这里静默回滚）");
Check(Directory.Exists(Path.Combine(overlay, "lag-skill"))
      && File.ReadAllText(Path.Combine(overlay, "lag-skill", "SKILL.md")) == lagBefore,
    "内置再升级也不动本地内容");
Check(logs2.Lines.Any(l => l.Contains("内置已发布新版本")), "只提醒「内置出新版了」，不自动覆盖");
Check(SkillLibrary.ReadBaseline(Path.Combine(overlay, "lag-skill"))?.Version == "3.0.0",
    "基线记下最新内置版本号（提示用），本地文件没动",
    $"实际 [{SkillLibrary.ReadBaseline(Path.Combine(overlay, "lag-skill"))?.Version}]");
Check(SkillLibrary.ReadBaseline(overrideDir)?.Version == "9.9.9",
    "installed 基线记的是用户那份包的版本，不被内置版本号覆写");

// ── T12 卸载 overlay 即回落内置 ──
Console.WriteLine("T12 卸载回落");
Directory.Delete(Path.Combine(overlay, "touched-skill"), true);
var fellBack = SkillLibrary.ScanInstalled(storage).FirstOrDefault(s => s.Name == "touched-skill");
Check(fellBack?.Source == SkillLibrary.Origin.Builtin, "删掉本地副本立刻回落到内置版本");
Check(fellBack?.Version == "2.0.0", "回落版本 = 发行库版本", $"实际 [{fellBack?.Version}]");

Console.WriteLine();
Console.WriteLine($"pass={pass} fail={fail}");
return fail == 0 ? 0 : 1;

/// <summary>只用来满足 SkillService 构造；技能迁移不碰 UI 状态。</summary>
internal sealed class NullStudio : IStudioInterface
{
    public SelectionContext Selection { get; set; } = new();
    public string CurrentView { get; set; } = "";
    public bool Isrunning { get; set; }
    public bool IsGenerateMindmap { get; set; }
    public string PendingOpenFile { get; set; } = "";
    public PendingEditorOpenStore PendingEditorOpen { get; } = new();
    public ObservableCollection<TestCaseItem> TestCaseItems { get; set; } = new();
    public List<TestBug> BugInfoList { get; set; } = new();
    public List<string> EnabledTools { get; set; } = new();
    public List<TestCaseItem> SyncTestCaseItems(TestCase? testCase) => new();
    public ProductModel? CurrentProductModel { get; }
    public VersionModel? CurrentVersionModel { get; }
    public WorkspaceModel? CurrentWorkspaceModel { get; set; }
    public void SetActiveProduct(ProductModel? product, VersionModel? version) { }
    public PRDocument? CurrentSelectedPRDocument { get; set; }
    public TestPlanTemplate? CurrentSelectedTestPlanTemplate { get; set; }
    public TestCaseTemplate? CurrentSelectedTestCaseTemplate { get; set; }
    public TestReportTemplate? CurrentSelectedTestReportTemplate { get; set; }
    public TestCase? CurrentSelectedTestCase { get; set; }
    public TestCase? CurrentSelectedRunnedTestCase { get; set; }
    public TestPlan? CurrentSelectedTestPlan { get; set; }
    public DSDocument? CurrentSelectedDSDocument { get; set; }
    public ScriptLanguageOption? CurrentSelectedLanguage { get; set; }
    public ScenarioMode? CurrentMode { get; set; }
    public string? CurrentAddon { get; set; }
    public UserConfig? CurrentUser { get; set; }
    public string? CurrentPRDocumentContent { get; set; }
    public string? CurrentDSDocumentContent { get; set; }
    public string? CurrentTestPlanContent { get; set; }
    public string? CurrentTestCaseContent { get; set; }
    public string? CurrentTestReportContent { get; set; }
    public string? CurrentGherkinContent { get; set; }
    public void Reset() { }
}

/// <summary>把 AddLog 收进内存，用来断言迁移给用户留了什么话。</summary>
internal sealed class CapturedLog : ILogService
{
    public List<string> Lines { get; } = new();
    public ObservableCollection<LogModel> Logs { get; } = new();
    public ObservableCollection<LogModel> Issues { get; } = new();
    public bool IsDevelopmentMode => false;
    public int ErrorCount => Lines.Count(l => l.Contains("|error|"));
    public int WarningCount => Lines.Count(l => l.Contains("|warn|"));
    public int InfoCount => Lines.Count(l => l.Contains("|info|"));

    public void AddLog(string step, string message, string type = "info",
        LogSource source = LogSource.System, string memberName = "",
        string sourceFilePath = "", int sourceLineNumber = 0)
        => Lines.Add($"{step}|{type}|{message}");

    public LogModel AddProgressLog(string step, string message)
    {
        var m = new LogModel { StepName = step };
        m.Message = message;
        Logs.Add(m);
        return m;
    }

    public void Clear() => Lines.Clear();
    public void SaveLogsToFile(IEnumerable<LogModel> logsToSave, string filePath) { }
}
