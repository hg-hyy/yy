// verify-subagent —— 多 Agent 协同(工具委派路线)验证
//
// 背景(2026-11-04,docs/multi-agent-design-v1.md):TestStudio 原先只有单 Agent,
//   电气/测试/产物生成只能靠同一个上下文里的那套工具硬扛.现在走"工具委派":
//   主 Agent 用 RunSubAgent 派活,子 Agent 定义 = <key>.md 的 frontmatter + 正文,
//   两棵根与技能库同构(工作区 Templates/AgentTemplates 压住发行库 TestStudio/DefaultAgents).
//
// 本 harness 覆盖 P1(定义层):
//   T1 生效根顺序;T2 铁律"工具集必须显式声明,不给默认";T3 必填项与非法 key;
//   T4 overlay 压制发行库 + ShadowsRelease + `_legacy` 跳过;T5 列表解析;T6 标量与钳制;
//   T7 Find(key/name/别名)与不可委派时的提示;T8 委派目录;T9 改定义自动生效;
//   T10 未知工具名校验;T11 正文/来源根判定;T12 缓存指纹只看 md.
// P2 起在此追加:CreateSubAgent 不 new persistent shell,shell 注入同一实例,委派深度,取消传播.
// P3 追加:T18 停用名单四处生效,T18b 委派广播配对,T19 界面契约静态扫描.
// P5 追加:T20 委派留痕(过程块拼装 + 历史恢复不再一律截 150 字).
// P1b(2026-11-15 子 Agent 覆盖)追加:T17 六个定义,T22 确定性委派路由
//   (复用 MatchGroups,零额外 LLM 调用;停用/未加载/白名单无可用工具三道过滤).

using Agent.Services;
using Agent.Tools;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using System.Text;
using Prism.Events;
using Tools.Services;

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  + {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
    else { fail++; Console.WriteLine($"  ! {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}

string AgentMd(string frontmatter, string body = "职责正文。")
    => $"---\n{frontmatter}\n---\n\n{body}\n";

void WriteAgent(string root, string key, string frontmatter, string body = "职责正文。")
{
    Directory.CreateDirectory(root);
    File.WriteAllText(Path.Combine(root, key + ".md"), AgentMd(frontmatter, body), new UTF8Encoding(false));
}

bool PathsEq(string a, string b)
    => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                     Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                     StringComparison.OrdinalIgnoreCase);

// ── 0. 搭台:数据根钉到临时目录,再建 StorageService(与产品同根同口径) ──
//
// ★ 2026-12-02：StorageService 已改走 DataRoot.Resolve()（默认 %USERPROFILE%\TestStudio），
//   不再看 AppDomain.BaseDirectory。旧写法把 config.json 写进 <bin>\TestStudio 就以为
//   切了根 ⇒ 实际读写的是**用户真实数据根**：夹具 Agent 被写进用户的 workspace，
//   末尾还会 Directory.Delete 掉用户的 Workspaces/subagt，而断言对着空目录成片变红。
//   这里显式钉一个临时数据根（DataRoot.Override 与宿主 --data-root 同义，优先级最高，
//   不改环境变量、不污染子进程）。
string dataRoot = Path.Combine(Path.GetTempPath(), "verify-subagent-data");
if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, true);   // 固定名 + 先清场：不给临时目录攒垃圾
Directory.CreateDirectory(dataRoot);
DataRoot.Override = dataRoot;
string appData = dataRoot;

// 发行库跟 exe 走（InstallRoot），与数据根无关：csproj 在 Build 时把
// src/Agent/Templates/DefaultAgents/*.md 拷到 <exe>\TestStudio\DefaultAgents。
string releaseRoot = Path.Combine(DataRoot.InstallRoot, "DefaultAgents");

// 构建期把 src/Agent/Templates/DefaultAgents/*.md 拷到输出目录 TestStudio/DefaultAgents
// (AgentPaths.ReleaseRoot 只认这里).少拷 = 产品里一个子 Agent 都没有,
// 而现象只是"主 Agent 说没得派",所以这条必须在清场前先看一眼.
bool shippedAgents = Directory.Exists(releaseRoot) && Directory.GetFiles(releaseRoot, "*.md").Length >= 3;
var shippedNames = Directory.Exists(releaseRoot)
    ? Directory.GetFiles(releaseRoot, "*.md").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n).ToList()
    : new List<string>();

const string wsName = "subagt";
string wsPath = Path.Combine(appData, "Workspaces", wsName);
// ★ 2026-11-19：releaseRoot 是**发行库**。删掉它 registry 就只剩 overlay，
//   「定义随构建分发」与 taskType 这类断言必然红 —— 此前每次运行都在自毁证据。
//   改成先备份、清场、立刻还原；workspace 仍然清空（它才是需要干净的那一半）。
string? releaseBackup = null;
if (Directory.Exists(releaseRoot))
{
    releaseBackup = Path.Combine(Path.GetTempPath(), "vs-agents-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(releaseBackup);
    foreach (var f in Directory.GetFiles(releaseRoot, "*.md"))
        File.Copy(f, Path.Combine(releaseBackup, Path.GetFileName(f)), overwrite: true);
}

foreach (var wipe in new[] { releaseRoot, wsPath })
    if (Directory.Exists(wipe)) Directory.Delete(wipe, true);

if (releaseBackup != null)
{
    Directory.CreateDirectory(releaseRoot);
    foreach (var f in Directory.GetFiles(releaseBackup, "*.md"))
        File.Copy(f, Path.Combine(releaseRoot, Path.GetFileName(f)), overwrite: true);
}
Directory.CreateDirectory(appData);
File.WriteAllText(Path.Combine(appData, "config.json"),
    """{"currentWorkspaceName":"subagt","workspaces":{"subagt":{"name":"subagt","description":""}}}""");

IStorageService storage = new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());
string overlay = storage.GetFolder("", "", FolderCategory.AgentTemplates);

Console.WriteLine($"发行库根: {releaseRoot}");
Console.WriteLine($"工作区 overlay 根: {overlay}");
Console.WriteLine();

WriteAgent(releaseRoot, "test-executor",
    "name: 测试执行员\ndescription: 执行测试用例并回报事实：跑步骤、采集失败清单、写黑板。\ntools: [RunTestStep, ReadWorkspace, PostWorkspace]\nshell: none");
WriteAgent(releaseRoot, "artifact-builder",
    "name: 产物工匠\ndescription: 生成测试资源与文件。\ntools:\n  - RunScript\n  - ReadFile\n  - WriteFile\nmodel: inherit\nmaxTurns: 8\ntimeoutMins: 5");
WriteAgent(releaseRoot, "shared-name",
    "name: 内置同名\ndescription: 发行库那份，应被 overlay 压住。\ntools: [ReadWorkspace]");
WriteAgent(overlay, "shared-name",
    "name: 本地同名\ndescription: overlay 那份应生效。\ntools: [ReadWorkspace, PostWorkspace]");

var registry = new AgentRegistry(storage);
registry.Invalidate();

// ── T1 生效根顺序 ──
Console.WriteLine("T1 生效根");
var roots = registry.ResolveRoots();
Check(roots.Count == 2, "两棵根都参与扫描", $"实际 {roots.Count} 棵");
Check(roots.Count > 0 && PathsEq(roots[0], overlay), "第一棵 = 工作区 overlay（优先）");
Check(roots.Count > 1 && PathsEq(roots[1], releaseRoot), "第二棵 = 发行库（只读引用）");
Check(string.Equals(Path.GetFullPath(overlay).TrimEnd('\\'),
    Path.Combine(wsPath, "Templates", "AgentTemplates").Replace('/', '\\'), StringComparison.OrdinalIgnoreCase),
    "AgentTemplates 落在工作区 Templates 下", overlay);

// ── T2 铁律:tools 必须显式声明,缺失即拒绝加载(绝不回退最小集) ──
Console.WriteLine("T2 显式声明铁律");
foreach (var bad in new[] { "no-tools", "empty-tools", "blank-tools" })
    WriteAgent(overlay, bad, "name: 无工具\ndescription: 不该被加载。");
File.WriteAllText(Path.Combine(overlay, "no-tools.md"),
    AgentMd("name: 完全没写 tools\ndescription: 不该被静默授权。"), new UTF8Encoding(false));
File.WriteAllText(Path.Combine(overlay, "empty-tools.md"),
    AgentMd("name: 空列表\ndescription: 不该被静默授权。\ntools: []"), new UTF8Encoding(false));
File.WriteAllText(Path.Combine(overlay, "blank-tools.md"),
    AgentMd("name: 有键无值\ndescription: 不该被静默授权。\ntools:\nmodel: inherit"), new UTF8Encoding(false));
registry.Invalidate();
foreach (var bad in new[] { "no-tools", "empty-tools", "blank-tools" })
    Check(registry.Find(bad) == null, $"{bad}：未加载（没有静默回退）");
Check(registry.LoadIssues.Any(i => i.Contains("no-tools.md") && i.Contains("tools")),
    "拒绝原因点名文件与字段", registry.LoadIssues.FirstOrDefault(i => i.Contains("no-tools.md")) ?? "");
Check(!registry.Agents.Any(a => a.Tools.Count == 0), "生效的定义里没有任何「零工具」Agent");

// ── T3 必填项与非法 key ──
Console.WriteLine("T3 必填项与非法 key");
WriteAgent(overlay, "no-desc", "name: 没描述\ntools: [ReadWorkspace]");
File.WriteAllText(Path.Combine(overlay, "no-frontmatter.md"), "# 直接是正文\n", new UTF8Encoding(false));
File.WriteAllText(Path.Combine(overlay, "Bad_Key.md"),
    AgentMd("name: 非法名\ndescription: 大写不该当 key。\ntools: [ReadWorkspace]"), new UTF8Encoding(false));
registry.Invalidate();
Check(registry.Find("no-desc") == null, "缺 description → 拒绝加载");
Check(registry.Find("no-frontmatter") == null, "无 frontmatter → 拒绝加载");
Check(registry.Find("Bad_Key") == null && !registry.Agents.Any(a => a.Key == "Bad_Key"), "非法 key（大写）→ 拒绝加载");
Check(registry.LoadIssues.Any(i => i.Contains("no-desc.md") && i.Contains("description")), "缺 description 点名字段");
Check(registry.LoadIssues.Any(i => i.Contains("Bad_Key.md")), "非法 key 点名文件");

// ── T4 overlay 压制发行库 ──
Console.WriteLine("T4 overlay 压制发行库");
var shared = registry.Find("shared-name");
Check(shared != null, "同名定义生效一份");
Check(shared?.Origin == AgentOrigin.Overlay, "生效的是 overlay 那份", $"实际 {shared?.Origin}");
Check(shared?.Description.Contains("overlay 那份") == true, "内容取自 overlay 文件");
Check(shared?.ShadowsRelease == true, "标记 ShadowsRelease（删本地副本即可回落内置）");
Check(shared != null && !AgentPaths.IsInReleaseRoot(shared.SourceDir), "生效目录不在发行库（可写）");
var builtin = registry.Find("artifact-builder");
Check(builtin?.Origin == AgentOrigin.Release && AgentPaths.IsInReleaseRoot(builtin?.SourceDir),
    "只在发行库的定义照样生效且判定为只读");
WriteAgent(overlay, "_archive", "name: 内部目录\ndescription: 不该被扫到。\ntools: [ReadWorkspace]");
registry.Invalidate();
Check(registry.Find("_archive") == null, "下划线前缀的定义被跳过");

// ── T5 列表解析 ──
Console.WriteLine("T5 列表解析");
var inline = registry.Find("test-executor");
Check(inline != null && inline.Tools.Count == 3 && inline.Tools[0] == "RunTestStep",
    "行内流式 tools: [a, b, c]", string.Join("|", inline?.Tools ?? Array.Empty<string>()));
var blocky = registry.Find("artifact-builder");
Check(blocky != null && blocky.Tools.SequenceEqual(new[] { "RunScript", "ReadFile", "WriteFile" }, StringComparer.Ordinal),
    "块序列 tools: 换行 + \"  - x\"", string.Join("|", blocky?.Tools ?? Array.Empty<string>()));
WriteAgent(overlay, "list-styles",
    "description: 各种列表写法。\ntools: [ReadWorkspace；PostWorkspace, ReadWorkspace]\naliases: 执行助手, 跑手的\nskills: []",
    body: "正文");
registry.Invalidate();
var styles = registry.Find("list-styles");
Check(styles != null && styles.Tools.Count == 2, "中文分号可分隔且去重", string.Join("|", styles?.Tools ?? Array.Empty<string>()));
Check(styles != null && styles.Aliases.Count == 2 && styles.Aliases[0] == "执行助手", "aliases 行内列表按逗号拆", string.Join("|", styles?.Aliases ?? Array.Empty<string>()));
WriteAgent(overlay, "list-styles2", "description: 逗号串。\ntools: ReadWorkspace, PostWorkspace");
registry.Invalidate();
Check(registry.Find("list-styles2")?.Tools.Count == 2, "无方括号的逗号串也认");

// ── T6 标量与钳制 ──
Console.WriteLine("T6 标量与钳制");
Check(blocky?.Model == "inherit" && blocky.MaxTurns == 8 && blocky.TimeoutMins == 5,
    "model/maxTurns/timeoutMins 读出", $"{blocky?.Model}/{blocky?.MaxTurns}/{blocky?.TimeoutMins}");
Check(blocky.Shell == AgentShellMode.None, "缺省 shell = none（不给 shell 才是常态）");
Check(inline?.Shell == AgentShellMode.None, "显式 shell: none");
WriteAgent(overlay, "shell-persist", "description: 出图要用持久 shell。\ntools: [ReadWorkspace]\nshell: persistent\nmaxTurns: 999\ntimeoutMins: -3");
registry.Invalidate();
var persist = registry.Find("shell-persist");
Check(persist?.Shell == AgentShellMode.Persistent, "shell: persistent");
Check(persist?.MaxTurns == 12, "maxTurns 越界回退默认（不给无限步数）", $"{persist?.MaxTurns}");
Check(persist?.TimeoutMins == 10, "timeoutMins 越界回退默认", $"{persist?.TimeoutMins}");
WriteAgent(overlay, "shell-typo", "description: 拼错了。\ntools: [ReadWorkspace]\nshell: peristent");
registry.Invalidate();
Check(registry.Find("shell-typo")?.Shell == AgentShellMode.None, "未知 shell → 按 none（宁可少给权限）");
Check(registry.LoadIssues.Any(i => i.Contains("shell-typo.md") && i.Contains("shell")), "未知 shell 有警告");
Check(registry.Find("test-executor")?.Name == "测试执行员", "name 缺省取 frontmatter，用于展示");

// ── T7 Find 与不可委派时的提示 ──
Console.WriteLine("T7 Find");
Check(registry.Find("TEST-EXECUTOR") != null, "key 大小写不敏感");
Check(registry.Find("执行助手")?.Key == "list-styles", "别名能命中");
Check(registry.Find("  ") == null && registry.Find(null) == null, "空输入不炸");
Check(registry.DescribeAvailable().Contains("test-executor"), "DescribeAvailable 列出可用 key");

// ── T8 委派目录 ──
Console.WriteLine("T8 委派目录");
var catalog = registry.CatalogForPrompt();
Check(catalog.Contains("test-executor") && catalog.Contains("RunTestStep"),
    "目录里每条都带工具集（避免派一件子 Agent 干不了的活）");
Check(catalog.Contains("shell=none") && catalog.Contains("最多 12 步"),
    "目录里带 shell 与步数上限");
WriteAgent(overlay, "long-desc", "description: " + new string('描', 300) + "\ntools: [ReadWorkspace]");
registry.Invalidate();
Check(registry.Find("long-desc") != null, "超长 description 不拒绝加载");
Check(registry.CatalogForPrompt().Split('\n').Any(l => l.Contains("…")), "进目录时截断（超长只警告不硬塞）");
Check(!registry.CatalogForPrompt().Contains(new string('描', 250)), "截断真的生效");

// ── T9 改定义自动生效(缓存按 md 内容哈希失效) ──
Console.WriteLine("T9 自动刷新");
var beforeTools = registry.Find("test-executor")!.Tools.Count;
File.WriteAllText(Path.Combine(releaseRoot, "test-executor.md"),
    AgentMd("name: 测试执行员\ndescription: 加了一个工具。\ntools: [RunTestStep, ReadWorkspace, PostWorkspace, RequestTools]"),
    new UTF8Encoding(false));
Check(registry.Find("test-executor")!.Tools.Count == 4 && registry.Find("test-executor")!.Tools.Count != beforeTools,
    "改发行库定义 → 无需 Invalidate 下一轮就读到新的");
File.WriteAllText(Path.Combine(releaseRoot, "test-executor.md"),
    AgentMd("name: 测试执行员\ndescription: 执行测试用例并回报事实：跑步骤、采集失败清单、写黑板。\ntools: [RunTestStep, ReadWorkspace, PostWorkspace]\nshell: none"),
    new UTF8Encoding(false));
registry.Invalidate();
var txtNote = Path.Combine(releaseRoot, "notes.txt");
File.WriteAllText(txtNote, "随便写点东西，不该让缓存失效");
var fpA = AgentPaths.ComputeContentHash(releaseRoot);
File.WriteAllText(txtNote, "又改了改");
Check(fpA == AgentPaths.ComputeContentHash(releaseRoot), "指纹只看 *.md（非定义文件改动不触发重扫）");
File.Delete(txtNote);

// ── T10 未知工具名校验 ──
Console.WriteLine("T10 工具名对得上真实工具");
var known = new[] { "RunTestStep", "ReadWorkspace", "PostWorkspace", "RunScript" };
Check(AgentRegistry.UnknownTools(registry.Find("test-executor")!, known).Count == 0, "已声明的工具全部命中真实名单");
Check(AgentRegistry.UnknownTools(registry.Find("shell-persist")!, known).Count == 0,
    "只声明了真实存在的工具 → 不误报");
WriteAgent(overlay, "ghost-tool", "description: 工具名拼错。\ntools: [ReadWorkspaceSpace]");
registry.Invalidate();
Check(AgentRegistry.UnknownTools(registry.Find("ghost-tool")!, known).SequenceEqual(new[] { "ReadWorkspaceSpace" }),
    "拼错的工具名被点名（装配时据此报警而非静默丢）");

// ── T11 正文 = instructions ──
Console.WriteLine("T11 正文");
WriteAgent(overlay, "with-body", "description: 有正文。\ntools: [ReadWorkspace]",
    body: "# 职责\n只做两件事：1) 读黑板 2) 写结论。");
registry.Invalidate();
var bodyy = registry.Find("with-body");
Check(bodyy != null && bodyy.Instructions.StartsWith("# 职责") && bodyy.Instructions.Contains("写结论"),
    "frontmatter 之后的正文完整作为 system instructions");
WriteAgent(overlay, "no-body", "description: 没正文。\ntools: [ReadWorkspace]", body: "");
registry.Invalidate();
Check(registry.Find("no-body")?.Instructions.Length == 0, "空正文照常加载但进警告");
Check(registry.LoadIssues.Any(i => i.Contains("no-body.md")), "空正文有警告（委派过去只能瞎跑）");

// ── T12 空态:一个定义都没有时不往主 Agent 上下文塞废话 ──
// 不注入 storage ⇒ overlay 根为 null;再把发行库临时挪开 ⇒ 两棵根都空.
Console.WriteLine("T12 空态");
string stash = releaseRoot + ".__stash";
if (Directory.Exists(stash)) Directory.Delete(stash, true);
Directory.Move(releaseRoot, stash);
try
{
    var bare = new AgentRegistry();
    Check(bare.Agents.Count == 0, "无根无定义 → Agents 为空");
    Check(bare.CatalogForPrompt().Length == 0, "目录为空时返回空串");
    Check(bare.DescribeAvailable().Contains("AgentTemplates"), "给出「定义可以放在哪」的可读提示");
}
finally
{
    Directory.Move(stash, releaseRoot);
}
var reread = new AgentRegistry(storage);
Check(reread.Agents.Count > 0, "发行库归位后重新扫到定义（缓存按内容重建，不受挪动影响）");

// ── T13 构建期分发:发行库确实随输出目录发布 ──
Console.WriteLine("T13 发行库落地");
Check(shippedAgents, "输出目录 TestStudio/DefaultAgents 里有产品自带定义（csproj 路径铁律）",
    $"实到 {shippedNames.Count} 份：{string.Join(",", shippedNames)}");
Check(shippedNames.Contains("test-executor") && shippedNames.Contains("electrical-drafting") && shippedNames.Contains("artifact-builder"),
    "首批三个 Agent 都在发行库里");
foreach (var added in new[] { "security-scanner", "ops-runner", "control-engineer", "requirements-analyst", "architecture-reader" })
    Check(shippedNames.Contains(added), $"P1b/P1c 新增定义 [{added}] 随构建分发",
        "csproj 用通配符拷 DefaultAgents/*.md，少一份 = 该领域永远只靠主 Agent 硬扛");

// ── T14 shell 铁律(静态):CreateSubAgent 里绝不 new LocalShellExecutor ──
// 运行时没法在不建真 Agent 的情况下断言"没起进程",所以扫源码:
// 全文件只允许出现一次 new LocalShellExecutor,且那一次必须在 CreateChatAgent 里.
Console.WriteLine("T14 shell 铁律（静态扫描）");
string? repoRoot = FindRepoRoot(AppContext.BaseDirectory);
string factoryPath = repoRoot == null ? "" : Path.Combine(repoRoot, "src", "Agent", "Services", "AgentFactory.cs");
Check(File.Exists(factoryPath), "找到 AgentFactory.cs 源码", factoryPath);
if (File.Exists(factoryPath))
{
    var srcText = File.ReadAllText(factoryPath);
    // 注释里也会写"绝不 new LocalShellExecutor"(铁律就是靠注释传达的),
    // 数之前先剥掉注释行,否则断言把自己骗了.
    var codeText = string.Join("\n", srcText.Split('\n')
        .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
    int newCount = 0;
    for (int idx = 0; (idx = codeText.IndexOf("new LocalShellExecutor", idx, StringComparison.Ordinal)) >= 0;
         idx += "new LocalShellExecutor".Length)
        newCount++;
    Check(newCount == 1, $"全工厂只 new 一次持久 shell（实际 {newCount} 次）");

    int begin = srcText.IndexOf("public IAgentService CreateSubAgent", StringComparison.Ordinal);
    int stop = begin < 0 ? -1 : srcText.IndexOf("return new AgentService(subAgent", begin, StringComparison.Ordinal);
    Check(begin > 0 && stop > begin, "定位到 CreateSubAgent 方法体");
    if (begin > 0 && stop > begin)
    {
        var body = srcText.Substring(begin, stop - begin);
        Check(!body.Contains("new LocalShellExecutor", StringComparison.Ordinal),
            "CreateSubAgent 里没有 new LocalShellExecutor（铁律 2）");
        Check(body.Contains("host.PersistentShell", StringComparison.Ordinal), "持久 shell 只从 host 注入处取");
        Check(body.Contains("descriptor.Shell == AgentShellMode.Persistent", StringComparison.Ordinal),
            "只有声明 persistent 的定义才拿得到 shell");
        Check(!body.Contains("disposables:", StringComparison.Ordinal),
            "子 AgentService 不接管 disposables（共享 shell 的释放归父）");
    }
}

// ── T15 host 实例复用与缓存键 ──
Console.WriteLine("T15 实例复用");
var stub = new StubAgentService();
int created = 0;
var baseHost = new SubAgentHost
{
    Depth = 0,
    PersistentShell = null,
    Workspace = new SharedWorkspace(),
    Factory = (d, h) => { created++; return stub; },
    Registry = registry,
};
var te = registry.Find("test-executor")!;
var firstAgent = baseHost.Resolve(te);
var secondAgent = baseHost.Resolve(te);
Check(created == 1 && ReferenceEquals(firstAgent, secondAgent) && baseHost.CreatedCount == 1,
    "同一定义只建一个实例（每次重建都要把整套工具 schema 重送一遍）");
var teRenamed = new AgentDescriptor
{
    Key = te.Key,
    Name = te.Name,
    Description = te.Description,
    Tools = te.Tools.Append("GlobalSearch").ToList(),
    Shell = te.Shell,
    MaxTurns = te.MaxTurns,
    Instructions = te.Instructions,
};
baseHost.Resolve(teRenamed);
Check(created == 2 && baseHost.CreatedCount == 2,
    "定义改了（多一个工具）→ 缓存键变 → 重建，不会拿旧实例凑合");
Check(SubAgentHost.CacheKey(te) != SubAgentHost.CacheKey(teRenamed), "CacheKey 对工具集敏感");
var shellVariant = new AgentDescriptor
{
    Key = te.Key, Name = te.Name, Description = te.Description, Tools = te.Tools,
    Shell = AgentShellMode.Persistent, MaxTurns = te.MaxTurns, Instructions = te.Instructions,
};
Check(SubAgentHost.CacheKey(shellVariant) != SubAgentHost.CacheKey(te), "CacheKey 对 shell 归属敏感");

// ── T16 委派:自包含,失败,深度,取消 ──
Console.WriteLine("T16 委派闸口");
var toolsAt0 = new SubAgentTools(registry, baseHost);
stub.Answer = "跑完了：12 条通过 / 1 条失败";
var ranText = await toolsAt0.RunSubAgent("test-executor", "跑登录用例集", "先看 execution/plan");
Check(ranText.StartsWith("（test-executor ·"), "返回值带头署名 + 用时（会话导出至少留得住痕迹）");
Check(ranText.Contains("跑完了"), "子 Agent 的回复原样交回主 Agent");
Check(stub.LastPrompt.Contains("【背景/约束】") && stub.LastPrompt.Contains("先看 execution/plan")
      && stub.LastPrompt.Contains("【任务】") && stub.LastPrompt.Contains("跑登录用例集"),
    "子 Agent 看不到主对话，所以任务 + 背景必须自包含地拼进去");
Check(stub.LastPrompt.Contains("PostWorkspace"), "任务里要求把事实写回黑板（不靠主 Agent 复述）");
Check(stub.ApprovalUsed == ToolApprovalMode.Default, "默认走审批链（委派不等于绕过审批）");

var unknownText = await toolsAt0.RunSubAgent("no-such-agent", "随便");
Check(unknownText.Contains("找不到子 Agent") && unknownText.Contains("test-executor"),
    "派错 key：明确失败 + 列出可用的，绝不拿别的 Agent 顶");
Check((await toolsAt0.RunSubAgent("test-executor", "  ")).Contains("task 为空"), "空任务不委派");

int callsBefore = stub.CallCount;
var deepHost = new SubAgentHost { Depth = SubAgentHost.MaxDelegationDepth, Factory = (d, h) => stub, Registry = registry };
var refusedText = await new SubAgentTools(registry, deepHost).RunSubAgent("test-executor", "再往下派一层");
Check(refusedText.Contains("委派深度已达上限") && stub.CallCount == callsBefore,
    "深度到顶 → 拒绝且一次调用都不发生（不是「派出去再失败」）");

var cts = new CancellationTokenSource();
await cts.CancelAsync();
bool threw = false;
try { await toolsAt0.RunSubAgent("test-executor", "长任务", null, cts.Token); }
catch (OperationCanceledException) { threw = true; }
Check(threw && stub.CancellationObserved, "用户点停止 → 取消一路传到子 Agent，并原样抛出（不伪装成任务失败）");

// ── 异步委派(2026-11-04):派完立刻返回任务号,进度/结果靠 CheckSubAgent ──
var startText = toolsAt0.StartSubAgent("test-executor", "异步跑一遍登录用例集");
var asyncIdMatch = System.Text.RegularExpressions.Regex.Match(startText, @"\[([0-9a-f]{8})\]");
Check(startText.Contains("已异步派出") && asyncIdMatch.Success && startText.Contains("CheckSubAgent"),
    "异步委派立刻返回任务号，并告诉主 Agent 用 CheckSubAgent 取进度/结果");

if (asyncIdMatch.Success)
{
    var asyncId = asyncIdMatch.Groups[1].Value;
    var lastCheck = "";
    for (var i = 0; i < 100; i++)
    {
        lastCheck = toolsAt0.CheckSubAgent(asyncId);
        if (lastCheck.Contains("已完成") || lastCheck.Contains("失败") || lastCheck.Contains("超时")) break;
        await Task.Delay(20);
    }

    Check(lastCheck.Contains("已完成") && lastCheck.Contains("跑完了"),
        "CheckSubAgent 能取到异步任务的最终结论（不是只有元信息）");

    Check(toolsAt0.CheckSubAgent().Contains(asyncId),
        "不传 taskId 时列出最近任务（主 Agent 忘了任务号还能找回来）");

    Check(toolsAt0.CancelSubAgent(asyncId).Contains("已经结束"),
        "对已结束的任务取消 → 明确说明无需取消，不假装取消成功");

    Check(toolsAt0.CheckSubAgent("deadbeef").Contains("找不到任务"),
        "查不存在的任务号 → 明确失败并指路（不许返回空串让模型瞎猜）");
}

var listing = new SubAgentTools(registry, deepHost).ListSubAgents();
Check(listing.Contains("test-executor") && listing.Contains("委派深度"),
    "ListSubAgents 连深度现状一起报，主 Agent 才知道还能不能派");
Check(toolsAt0.ListSubAgents().Contains("可用工具=["), "目录里带工具集（别派一件对方干不了的活）");

// ── T17 产品自带定义本身合法 ──
Console.WriteLine("T17 首批三个定义");
if (repoRoot != null)
{
    var shippedDir = Path.Combine(repoRoot, "src", "Agent", "Templates", "DefaultAgents");
    var shippedFiles = Directory.GetFiles(shippedDir, "*.md").Select(Path.GetFileName!).ToList();
    foreach (var md in shippedFiles)
        File.Copy(Path.Combine(shippedDir, md), Path.Combine(overlay, md), true);
    var product = new AgentRegistry(storage);
    string[] shippedKeys =
    [
        "test-executor", "artifact-builder", "electrical-drafting",
        "security-scanner", "ops-runner", "control-engineer",
        "requirements-analyst", "architecture-reader",
    ];
    Check(shippedKeys.All(k => product.Find(k) != null), "八份定义都能加载（tools/description 齐全）",
        string.Join(",", shippedKeys.Where(k => product.Find(k) == null)));

    var drafting = product.Find("electrical-drafting");
    Check(drafting?.Shell == AgentShellMode.Persistent, "electrical-drafting 才持有共享持久 shell");
    Check(drafting != null && drafting.Skills.Contains("mindflow-diagram") && drafting.Skills.Contains("electrical-schematic-gen"),
        "出图 Agent 点名了要加载的技能（不点名 = 不加载，避免整本技能目录白进上下文）");

    var exec = product.Find("test-executor");
    var shellish = new[] { "run_shell", "RunShellCommand", "RunScript", "RunPythonSandbox" };
    Check(exec != null && !exec.Tools.Any(t => shellish.Contains(t, StringComparer.OrdinalIgnoreCase)),
        "test-executor 一个 shell 都没有（执行走编排，不绕过去自己跑命令）",
        string.Join(",", exec?.Tools ?? Array.Empty<string>()));

    foreach (var key in shippedKeys)
    {
        var a = product.Find(key);
        Check(a != null && a.Tools.Contains("ReadWorkspace") && a.Tools.Contains("PostWorkspace"),
            $"{key} 接了黑板（读写两侧都要有）");
        Check(a != null && a.Description.Length <= AgentRegistry.MaxDescriptionChars,
            $"{key} 的 description 在 {AgentRegistry.MaxDescriptionChars} 字内");
    }

    // ★ P1b:新增三份不得偷拿共享持久 shell(铁律 2),也不许声明不存在的工具名
    //   (拼错了要到委派失败才发现,目录还会对外展示一个假能力).
    var knownToolNames = ToolRoutingCatalog.AllKnownNames();
    foreach (var key in new[] { "security-scanner", "ops-runner", "control-engineer" })
    {
        var a = product.Find(key);
        Check(a != null && a.Shell == AgentShellMode.None,
            $"{key} 不新建/不持有持久 shell（一次性命令靠 tools 显式声明）");
        var bogus = a?.Tools
            .Where(t => !knownToolNames.Contains(t) && !AgentRegistry.SpecialTools.Contains(t))
            .ToList() ?? new List<string>();
        Check(bogus.Count == 0, $"{key} 声明的工具名全部真实存在", string.Join(", ", bogus));
    }
    // 只数产品自带这六份:overlay 里还有 T2/T3/T6 故意造的诱饵定义,
    // 拿整个 registry 计数会把 harness 自己的测试用例算进来(这是判据口径,不是产品问题).
    Check(product.Find("electrical-drafting")?.Shell == AgentShellMode.Persistent
          && shippedKeys.Count(k => product.Find(k)?.Shell == AgentShellMode.Persistent) == 1,
        "六个产品定义里只有电气绘图员持有共享持久 shell");
    // 只查产品自己那份,且只数真拒绝:overlay 里还留着 T2/T3 故意写坏的诱饵(它们的拒绝是功劳),
    // 而"已由 Overlay 版本生效"是压制提示,不是加载失败.
    var shippedIssues = product.LoadIssues
        .Where(i => i.Contains("已拒绝加载")
                    && shippedFiles.Any(f => i.Contains(f, StringComparison.OrdinalIgnoreCase)))
        .ToList();
    Check(shippedIssues.Count == 0, "产品定义没有一条被拒", string.Join(" | ", shippedIssues));
}

// ── T18 P3 闸口:工具面板里的"停用名单"真的拦得住 ──
// 取消勾选 = 该 key 进配置的 SubAgentsDisabled.这一份名单必须同时管住四处:
// 目录(模型看不见才不会去试),硬派(key 留在历史对话里,凭记忆也能拦),
// ListSubAgents(模型查详情时看到的要与界面一致),广播(不许闪一行假的"正在处理").
Console.WriteLine("T18 停用名单");
registry.Invalidate();
var deniedKeys = new[] { "test-executor" };
var deniedHost = new SubAgentHost { Depth = 0, Factory = (d, h) => stub, Registry = registry, DeniedKeys = deniedKeys };
var deniedTools = new SubAgentTools(registry, deniedHost);
callsBefore = stub.CallCount;
var offText = await deniedTools.RunSubAgent("test-executor", "把被停用的活派出去");
Check(offText.Contains("已被停用") && stub.CallCount == callsBefore,
    "勾掉的 Agent：拒绝且一次调用都不发生（不是「派出去再失败」）");
Check(offText.Contains("test-executor"), "拒绝理由点名是谁，主 Agent 才不会换个 key 接着试");
Check(!deniedHost.IsDenied("artifact-builder"), "名单只影响点名的那个，别的照旧可派");

var upperHost = new SubAgentHost { Depth = 0, Factory = (d, h) => stub, Registry = registry, DeniedKeys = new[] { "TEST-EXECUTOR" } };
Check((await new SubAgentTools(registry, upperHost).RunSubAgent("test-executor", "历史里的旧写法")).Contains("已被停用"),
    "名单大小写不敏感（模型给的 key 拼写不稳）");

var childHost = deniedHost.ForChild(registry.Find("test-executor")!);
Check(childHost.Depth == 1 && childHost.IsDenied("test-executor"),
    "停用名单随层级透传：子 Agent 再往下派也守同一份勾选");

// 只数目录区那几行:ListSubAgents 末尾还会附"定义加载提示",
// 里面的同名压制提示也写成 "- test-executor.md:…",整串匹配会把它误认成一条目录项.
Func<string, string, bool> catalogHas = (cat, key)
    => cat.Split("定义加载提示")[0].Split('\n')
         .Any(l => l.TrimStart().StartsWith("- " + key, StringComparison.Ordinal));
Check(catalogHas(registry.CatalogForPrompt(), "test-executor")
      && !catalogHas(registry.CatalogForPrompt(deniedKeys), "test-executor"),
    "目录按名单过滤：写了「不许派」还列出来，模型一定会去试再拿失败结果瞎编");
Check(catalogHas(registry.CatalogForPrompt(deniedKeys), "artifact-builder"), "过滤只去掉点名的，其余仍在目录里");
var offListing = deniedTools.ListSubAgents();
Check(catalogHas(offListing, "artifact-builder") && !catalogHas(offListing, "test-executor"),
    "ListSubAgents 用同一份名单：模型查到的与界面勾选的一致");

// ── T18b 委派状态广播:一次委派开始/结束各一次,拦下的不广播 ──
Console.WriteLine("T18b 委派广播");
var eaLive = new EventAggregator();
var seen = new List<string>();
eaLive.GetEvent<SubAgentActivityEvent>().Subscribe(s => seen.Add(s));
var liveHost = new SubAgentHost { Depth = 0, Factory = (d, h) => stub, Registry = registry, Emitter = eaLive };
stub.Answer = "跑完了";
await new SubAgentTools(registry, liveHost).RunSubAgent("test-executor", "把登录用例跑一遍并回报失败清单");
Check(seen.Count == 2, "一次委派正好两条广播（界面按配对计数，嵌套委派才不会提前清掉外层那行）",
    $"实际 {seen.Count} 条");
Check(seen.Count > 0 && seen[0].Contains("正在处理")
      && seen[0].Contains(registry.Find("test-executor")!.Name) && seen[0].Contains("登录用例"),
    "开始那条写清「谁在干什么」——没有它，几分钟的委派在界面上就是卡死");
Check(seen.Count == 2 && seen[1].Length == 0, "结束用空串收行（与审批等待行同一套配对约定）");
var offLiveHost = new SubAgentHost { Depth = 0, Factory = (d, h) => stub, Registry = registry, Emitter = eaLive, DeniedKeys = deniedKeys };
await new SubAgentTools(registry, offLiveHost).RunSubAgent("test-executor", "被停用的活");
Check(seen.Count == 2, "拦在广播之前：停用的 Agent 不会让界面闪一下「正在处理」");

// ── T19 P3 UI 契约(静态扫描):WPF 在这里起不来,只能扫源码 ──
Console.WriteLine("T19 委派 UI 契约");
Func<string, string> ReadSrc = rel => repoRoot == null
    ? ""
    : File.ReadAllText(Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar)));

var vmText = ReadSrc("src/ChatModule/ViewModels/ChatPanelViewModel.cs");
Check(vmText.Contains("IsSubAgentEnabled = _storageService.ToolModel.IsSubAgentEnabled"),
    "面板打开时读回总闸（否则重启后显示的是代码默认值，不是用户选的）");
Check(vmText.Contains("_storageService.ToolModel.IsSubAgentEnabled = IsSubAgentEnabled")
      && vmText.Contains("ToolModel.SubAgentsDisabled"),
    "选择写回 ToolModel，且记的是停用名单（新定义默认就能派，不用回来补勾）");
Check(vmText.Contains("RefreshSubAgentOptions()") && vmText.Contains("SubAgentOption.From"),
    "清单每次打开面板重扫定义（md 是磁盘文件，用户随时会加）");
Check(vmText.Contains("_agentBuiltWithSubAgent != SubAgentSelectionSignature()"),
    "勾选变了算「Agent 与工具不同步」：不改这条，关面板重建会按旧名单装配");
Check(vmText.Contains("SubAgentActivityEvent>().Subscribe") && vmText.Contains("ResetSubAgentActivity()"),
    "广播有人接，且发送结束兜底清行（子 Agent 抛异常时 finally 之外的路径也要收）");
Check(vmText.Contains("_subAgentRegistry"), "AgentRegistry 注入面板（界面与提示词读同一份定义）");

var xamlText = ReadSrc("src/ChatModule/Views/ChatPanel.xaml");
Check(xamlText.Contains("{Binding IsSubAgentEnabled}"), "总闸开关绑上了");
Check(xamlText.Contains("可委派子 Agent") && xamlText.Contains("{Binding SubAgentOptions}")
      && xamlText.Contains("{Binding IsEnabled}"),
    "子 Agent 清单成行展示且每行可停用（只显示名字 = 用户没法拒绝某个 Agent）");

var factoryText2 = ReadSrc("src/Agent/Services/AgentFactory.cs");
Check(factoryText2.Contains("if (_storage.ToolModel.IsSubAgentEnabled)"), "装配处先看总闸：关了就完全不挂委派工具");
Check(factoryText2.Contains("var denied = _storage.ToolModel.SubAgentsDisabled")
      && factoryText2.Contains("CatalogForPrompt(denied, availableNames)") && factoryText2.Contains("DeniedKeys = denied"),
    "名单三处都到位：读配置、过滤目录、交给 host");

// ★ 2026-11-04:子 Agent 的工具池是从父白名单收窄的——定义里写了 ≠ 派得动.
//   目录必须逐条标出"本次不可用",否则主 Agent 会把一件对方做不了的活派出去,
//   子 Agent 只能 CreateFile 手写一份 json 冒充方案(实测事故).
Check(ReadSrc("src/Agent/Services/AgentRegistry.cs").Contains("本次不可用")
      && factoryText2.Contains("availableNames"),
    "委派目录标出「本次不可用」的工具（定义里写了 ≠ 派得动）");
Check(factoryText2.Contains("approvalOwner: descriptor.Name"), "子 AgentService 建出来就带署名");

var svcText = ReadSrc("src/Agent/Services/AgentService.cs");
Check(svcText.Contains("子 Agent「{_approvalOwner}」"), "审批弹窗署名到具体子 Agent（谁在求批准必须看得懂）");
Check(svcText.Contains("OwnerTag"), "日志与「等待审批」行同一份前缀");
Check(svcText.Contains("→ {key}"), "时间线把 RunSubAgent 显示成「派给了谁」，恢复历史后才读得懂");

var toolsText = ReadSrc("src/Agent/Tools/SubAgentTools.cs");
Check(toolsText.IndexOf("已被停用", StringComparison.Ordinal) >= 0
      && toolsText.IndexOf("已被停用", StringComparison.Ordinal) < toolsText.IndexOf("PublishActivity(", StringComparison.Ordinal),
    "源码顺序也是「先拦再广播」（运行时那条断言的根据）");
Check(ReadSrc("src/Core/Events/AppEvents.cs").Contains("class SubAgentActivityEvent : PubSubEvent<string>"),
    "广播事件类型在 Core（Agent 与 ChatModule 都能引用，不产生反向依赖）");

// ── T20 P5 留痕:委派过程要能跟着父会话导出,重开还在 ──
// 子 Agent 挂内存历史,不落库,所以"它干了哪几步"只有塞进 RunSubAgent 的返回值才留得住;
// 而历史恢复原本对工具结果一律截 150 字,正好把最该留的过程抹干净——两侧都得测.
Console.WriteLine("T20 委派留痕");
var traceBlock = DelegationTrace.Build(
    new[] { "GetAvailableTestCases", "RunSelectedTestCases", "RunSubAgent → artifact-builder" }, 3, 1);
Check(traceBlock.Contains(DelegationTrace.Marker) && traceBlock.Contains("RunSelectedTestCases")
      && traceBlock.Contains("RunSubAgent → artifact-builder") && traceBlock.Contains("审批 3 次（拒绝 1 次）"),
    "过程块逐步列出工具，嵌套委派照样写成「派给了谁」");
Check(DelegationTrace.Build(Array.Empty<string>(), 0, 0).Length == 0,
    "没动静就不塞块（一次空委派不该往主 Agent 上下文里加个空标题）");
var manySteps = DelegationTrace.Build(Enumerable.Range(1, 20).Select(i => $"Tool{i}").ToList(), 0, 0);
Check(manySteps.Contains("Tool12") && !manySteps.Contains("Tool13") && manySteps.Contains("只列前 12 步"),
    $"块里最多 {DelegationTrace.MaxSteps} 步（结果要回灌上下文，不能整条链搬上来）");

var delegationResult = $"（test-executor · 用时 12.0s）\n{new string('答', 400)}\n\n{traceBlock}";
var restored = DelegationTrace.RenderForHistory(delegationResult);
Check(restored.Contains("RunSelectedTestCases") && restored.Contains("审批 3 次（拒绝 1 次）"),
    "重开会话后过程块整块留得住");
Check(restored.Contains("正文共") && restored.Length < delegationResult.Length,
    "该省的正文照省、该留的步骤照留（截断按内容重要性走，不是从头数 150 字）");
var plainResult = new string('通', 400);
Check(DelegationTrace.RenderForHistory(plainResult).Contains("已截断")
      && DelegationTrace.RenderForHistory(plainResult).Length < plainResult.Length,
    "普通工具结果照旧截断（没被委派这条例外带跑）");
Check(DelegationTrace.RenderForHistory("短结果") == "短结果", "短结果原样返回，不多打省略标记");

Check(svcText.Contains("_callTrace.Clear()") && svcText.Contains("RecordCallTrace(DisplayToolName(fc))"),
    "轨迹按「这次调用」清零、循环里逐条收集（子 Agent 实例是复用的，不清零会串味）；"
    + "收集点必须挂在流式分支上 —— 旧实现只在非流式按 AgentResponse.Messages 收集，"
    + "循环合一后那条路没了，会静默变成空过程块");
Check(svcText.Contains("DelegationTrace.RenderForHistory(string.Join"),
    "历史恢复走的是同一份渲染（拼装与还原不会各写一套格式）");
Check(toolsText.Split("TraceTail()").Length - 1 >= 3,
    "成功、没回复、超时、失败四条出口都带上过程块（失败前跑到第几步最值钱）");

// ── T21 委派失败怎么处置:如实回主 Agent + 连败就让它闭嘴汇报用户 ──
// 不自动重试是定版决定(委派有副作用,原样重跑等于二次破坏);但模型拿到失败结果的默认动作
// 就是再派一次,而一次委派动辄几分钟超时,所以必须有连败提示这道软闸.
Console.WriteLine("T21 失败处置");
var failHost = new SubAgentHost { Depth = 0, Factory = (d, h) => stub, Registry = registry };
var failTools = new SubAgentTools(registry, failHost);
stub.ThrowOnNext = new InvalidOperationException("铺到第 3 页时渲染进程崩了");
var f1 = await failTools.RunSubAgent("test-executor", "出一张原理图");
Check(f1.Contains("委派失败") && f1.Contains("铺到第 3 页时渲染进程崩了"),
    "失败原样交回主 Agent（不伪装成成功，也不只留一句「失败了」）");
Check(f1.Contains("副作用") && !f1.Contains("连续失败"),
    "第一次失败还给「要不要重派」的判断空间");
stub.ThrowOnNext = new InvalidOperationException("又崩了");
var f2 = await failTools.RunSubAgent("test-executor", "再出一张");
Check(f2.Contains("连续失败 2 次") && f2.Contains("不要再自动重派") && f2.Contains("转述给用户"),
    "连败到阈值就要求停下来汇报用户，而不是无限重派烧超时");
stub.Answer = "这次跑通了";
Check((await failTools.RunSubAgent("test-executor", "换个方式")).Contains("这次跑通了"), "成功照常返回");
stub.ThrowOnNext = new InvalidOperationException("崩");
var f3 = await failTools.RunSubAgent("test-executor", "再试");
Check(f3.Contains("委派失败") && !f3.Contains("连续失败"),
    "成功清零计数：偶发失败不该被历史连败记成永久黑名单（硬拒绝就会犯这个错）");
var stopCts = new CancellationTokenSource();
await stopCts.CancelAsync();
try { await failTools.RunSubAgent("test-executor", "长任务", null, stopCts.Token); }
catch (OperationCanceledException) { /* 用户点停止,照旧上抛 */ }
stub.ThrowOnNext = new InvalidOperationException("崩");
var f4 = await failTools.RunSubAgent("test-executor", "再看计数");
Check(f4.Contains("连续失败 2 次") && !f4.Contains("连续失败 3 次"),
    "用户点停止不计入连败（那是用户意图，不是任务失败）");
Check((await failTools.RunSubAgent("no-such-agent", "派错")).Contains("找不到子 Agent")
      && (await failTools.RunSubAgent("test-executor", "  ")).Contains("task 为空"),
    "拒绝类（派错 key / 空任务）不算失败，不进连败计数");

// ── T22 P1b 确定性委派路由(2026-11-15):复用 MatchGroups,零额外 LLM 调用 ──
Console.WriteLine("T22 确定性委派路由");
var policySrc = ReadSrc("src/Agent/Tools/SubAgentRoutePolicy.cs");
var providerSrc = ReadSrc("src/Agent/Providers/SubAgentRoutingHintProvider.cs");
Check(policySrc.Length > 0 && providerSrc.Length > 0, "策略与 provider 两个文件都在");

Check(SubAgentRoutePolicy.AllAgentKeys.Length == 8
      && SubAgentRoutePolicy.AllAgentKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 8,
    "八个产品自带定义都在路由表里，且 key 不重复");
Check(SubAgentRoutePolicy.KeysWithoutAnyProbe().Count == 0,
    "每个定义至少有一条确定性命中路径（漏接 = 只出现在全量目录里）",
    string.Join(", ", SubAgentRoutePolicy.KeysWithoutAnyProbe()));
Check(SubAgentRoutePolicy.Recommend("起扫并看扫描报告").Contains(SubAgentRoutePolicy.SecurityScanner)
      && SubAgentRoutePolicy.Recommend("ssh 连一下远程主机").Contains(SubAgentRoutePolicy.OpsRunner)
      && SubAgentRoutePolicy.Recommend("写一段 PLC 梯形图，配一份 IO 表").Contains(SubAgentRoutePolicy.ControlEngineer)
      && SubAgentRoutePolicy.Recommend("画一张电气原理图").Contains(SubAgentRoutePolicy.ElectricalDrafting)
      && SubAgentRoutePolicy.Recommend("分析这份 PRD 的需求，梳理测试点").Contains(SubAgentRoutePolicy.RequirementsAnalyst)
      && SubAgentRoutePolicy.Recommend("读一下系统架构与设计方案，理清模块和接口").Contains(SubAgentRoutePolicy.ArchitectureReader),
    "安全 / 运维 / 自控 / 出图 / 需求分析 / 架构阅读都派得准");
Check(SubAgentRoutePolicy.Recommend("生成一批测试用例").Contains(SubAgentRoutePolicy.ArtifactBuilder)
      && SubAgentRoutePolicy.Recommend("执行用例：登录用例集").Contains(SubAgentRoutePolicy.TestExecutor),
    "原有生成 / 测试两个领域没被新增定义挤掉");
Check(SubAgentRoutePolicy.Recommend("帮我读一下配置文件，然后生成一份说明").Count == 0,
    "普通问答零推荐 ⇒ 本轮不注入任何提示（零 token）");
var same = SubAgentRoutePolicy.Recommend("生成一批测试用例并起扫");
var sameIdx = same.Select(k => Array.IndexOf(SubAgentRoutePolicy.AllAgentKeys, k)).ToArray();
Check(same.SequenceEqual(SubAgentRoutePolicy.Recommend("生成一批测试用例并起扫"))
      && sameIdx.All(i => i >= 0)
      && sameIdx.SequenceEqual(sameIdx.OrderBy(i => i)),
    "同一句话的推荐逐字稳定且按固定顺序（顺序抖动会打散前缀缓存）");
var hintText = SubAgentRoutePolicy.BuildHint([SubAgentRoutePolicy.SecurityScanner]);
Check(hintText.StartsWith(SubAgentRoutePolicy.HintMarker) && hintText.Contains("ListSubAgents")
      && hintText.Contains("别硬派"), "提示带标记、要求复核「本次不可用」、且不强制派活");
Check(SubAgentRoutePolicy.BuildHint(Array.Empty<string>()).Length == 0, "空推荐给空 Instructions");
Check(SubAgentRoutePolicy.HasUsableTools(
        new AgentDescriptor { Key = "x", Tools = ["StartSecurityScan", "ReadWorkspace"] },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "StartSecurityScan" })
      && !SubAgentRoutePolicy.HasUsableTools(
        new AgentDescriptor { Key = "x", Tools = ["StartSecurityScan"] },
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TodoRead" }),
    "父白名单里一个可用工具都没有时不推荐该定义（聊天模式派安全扫描 = 必然空跑）");

Check(policySrc.Contains("ToolRoutingCatalog.MatchGroups") && policySrc.Contains("IntentLexicon.Matches"),
    "派发判据只来自现成确定性词表，不让主 Agent 再花一次 LLM 判断派谁");
Check(!policySrc.Contains("IChatClient") && !policySrc.Contains("GetResponseAsync")
      && !policySrc.Contains("SendAsync"), "策略里没有任何 LLM 调用（纯函数）");
Check(providerSrc.Contains("_denied.Contains") && providerSrc.Contains("_registry.Agents")
      && providerSrc.Contains("HasUsableTools"),
    "三道过滤齐：停用 / 定义没加载 / 白名单里无可用工具");
Check(providerSrc.Contains("new AIContext { Instructions = hint }")
      && providerSrc.Contains("class SubAgentRoutingHintProvider : AIContextProvider"),
    "provider 走标准的按轮 Instructions 注入，不改 Tools、不碰授权模型");
var factoryP1 = ReadSrc("src/Agent/Services/AgentFactory.cs");
Check(factoryP1.Contains("new SubAgentRoutingHintProvider(") && factoryP1.Contains("if (subCatalog.Length > 0)"),
    "只在委派工具真的挂上时注册 provider（不重演「劝派活却没工具」）");
Check(ReadSrc("src/Agent/Services/AgentRegistry.cs").Contains("public static readonly HashSet<string> SpecialTools")
      && factoryP1.Contains("hintAvailable"),
    "目录判「本次不可用」与路由判「能不能派」读同一份 SpecialTools/白名单");

// ══ T23 P2(2026-11-15):授权模型 —— 定义即授权,UI 勾选退为父可见范围 ══
// v1:子 Agent 能力 = 父 UI 白名单 ∩ 定义声明 ⇒ 聊天模式派安全扫描必然空跑.
// P2:frontmatter tools 是独立授权真源;DisabledTools 全局否决,停用 key,
//     strict 逃生开关三道闸统一由 SubAgentToolGrant 判定(构造/装配/实例三处同源).
Console.WriteLine("T23 P2 独立授权与三道否决闸");
var grantSrc = ReadSrc("src/Agent/Tools/SubAgentToolGrant.cs");
var factoryP2 = ReadSrc("src/Agent/Services/AgentFactory.cs");
var hostP2 = ReadSrc("src/Agent/Services/SubAgentHost.cs");
var configP2 = ReadSrc("src/Core/Models/ConfigModel.cs");
var gapP2 = ReadSrc("src/Agent/Services/ToolGapPolicy.cs");
var designP2 = ReadSrc("docs/multi-agent-design-v1.md");
Check(grantSrc.Length > 0, "授权单一真源文件在（构造/装配/实例不许各写一份白名单逻辑）");

var dScan = new AgentDescriptor { Key = "security-scanner", Tools = ["StartSecurityScan", "GetScanReport"] };
var dOps = new AgentDescriptor { Key = "ops-runner", Tools = ["SendTerminalCommand", "StartSecurityScan"] };
var granted = SubAgentToolGrant.BuildGrantedNames([dScan, dOps], null, null);
Check(granted.Count == 3 && granted.Contains("startsecurityscan") && granted.Contains("SendTerminalCommand"),
    "定义声明并集去重、大小写不敏感（P2 的授权真源）");
Check(SubAgentToolGrant.BuildGrantedNames([dScan, dOps], ["ops-runner"], null).Count == 2,
    "被停用的 key，其 tools 声明不进授权并集（key 级停用仍然有效）");
Check(!SubAgentToolGrant.BuildGrantedNames([dScan], null, ["StartSecurityScan"]).Contains("StartSecurityScan"),
    "DisabledTools 全局否决优先于定义声明（工具级硬闸）");

var blockedSet = SubAgentToolGrant.NormalizeDisabled(["RunShellCommand"]);
Check(blockedSet.Contains("runshellcommand") && SubAgentToolGrant.NormalizeDisabled(null).Count == 0,
    "禁用名单归一化：大小写不敏感、null → 空集");
var parentChat = new List<string> { "ReadFile", "AskUser" };   // 聊天模式:没勾任何领域工具
Check(SubAgentToolGrant.IsPoolAllowed("StartSecurityScan", granted, parentChat, blockedSet, false),
    "★ P2 核心：父白名单没勾，但定义显式声明 ⇒ 子 Agent 照常拿得到");
Check(!SubAgentToolGrant.IsPoolAllowed("StartSecurityScan", granted, parentChat, blockedSet, true),
    "strict 逃生开关：回到 v1「能力 ⊆ 父白名单」");
Check(SubAgentToolGrant.IsPoolAllowed("ReadFile", SubAgentToolGrant.BuildGrantedNames(
        [new AgentDescriptor { Key = "x", Tools = ["ReadFile"] }], null, null), parentChat, blockedSet, true),
    "strict 模式下父白名单确实勾了的仍可用");
Check(!SubAgentToolGrant.IsPoolAllowed("GenerateTestPlan", granted, null, blockedSet, false),
    "没被任何定义声明的工具不进池（不许「不认识就常挂」）");
Check(!SubAgentToolGrant.IsPoolAllowed("RunShellCommand", SubAgentToolGrant.BuildGrantedNames(
        [new AgentDescriptor { Key = "x", Tools = ["RunShellCommand"] }], null, null), null, blockedSet, false),
    "全局禁用在装配期再挡一次（多层 fail-closed）");
Check(SubAgentToolGrant.MayConstruct("StartSecurityScan", parentChat, granted)
      && !SubAgentToolGrant.MayConstruct("SosSomething", parentChat, granted),
    "构造期判据 = 父可见 ∪ 子声明；定义声明的工具不许被父白名单裁掉");
Check(SubAgentToolGrant.MayConstruct("Anything", null, granted),
    "filterTools 为空列表的全量回退仍成立（旧的启动竞态防御不许被 P2 弄丢）");
Check(SubAgentToolGrant.FilterPoolNames(
        ["ReadFile", "StartSecurityScan", "GenerateTestPlan"], granted, parentChat, blockedSet, false)
      .SequenceEqual(new[] { "StartSecurityScan" }),
    "FilterPoolNames 保持传入顺序且只留授权项（目录 / 路由 / 日志共用同一份结果）");

Check(factoryP2.Contains("SubAgentToolGrant.MayConstruct(toolName, p2ConstructFilter, p2Granted)")
      && factoryP2.Contains("p2Granted.Any(n => n.StartsWith(\"Sos\"")
      && factoryP2.Contains("p2Granted.Any(n => WeComToolNames.Contains(n))"),
    "构造期三处（MaySend / SOS / 企业微信）都按「父可见 ∪ 子声明」判定");
Check(factoryP2.Contains("ToolPool = subPool")
      && !factoryP2.Contains("_alltools.Where(t => effectiveFilter.Contains(t.Name))"),
    "ToolPool 不再是父白名单的子集（P2 的那一行不能回来）");
Check(factoryP2.Contains("SubAgentToolGrant.IsPoolAllowed(")
      && factoryP2.Contains("CatalogForPrompt(denied, availableNames)")
      && factoryP2.Contains("availableNames = subPool.Select("),
    "目录「本次不可用」按子 Agent 自己的池算，不再拿父白名单代替");
Check(factoryP2.Contains("hintAvailable =")
      && factoryP2.Contains("availableNames.ToHashSet(StringComparer.OrdinalIgnoreCase)"),
    "确定性派发判据与目录同源（否则聊天模式又会被误判成「派不动」）");
Check(factoryP2.Contains("!p2Disabled.Contains(t.Name)")
      && factoryP2.Contains("var requestPool = tools.Where(t => !p2Disabled.Contains(t.Name)).ToList()")
      && !factoryP2.Contains("requestPool = _alltools"),
    "父 Agent 与 RequestTools 池都剔除全局禁用名单；且池取自「会进请求」的 tools 而不是 _alltools"
    + "（后者会把面板没勾选的工具也报成已加载，模型调用时得到 Requested function not found）");
Check(factoryP2.Contains("!host.IsToolDisabled(fn.Name)")
      && factoryP2.Contains("var poolNames = tools.Select(t => t.Name)"),
    "实例层第二道否决 + 缺工具提示按实际装配结果算（缓存/孙层不越权）");
Check(hostP2.Contains("public IReadOnlySet<string> DisabledTools")
      && hostP2.Contains("DisabledTools = DisabledTools,")
      && hostP2.Contains("IsToolDisabled(string toolName)"),
    "全局禁用名单带进 host 并随 ForChild 向下透传");
Check(configP2.Contains("public List<string> DisabledTools")
      && configP2.Contains("public bool SubAgentStrictWhitelist"),
    "两项配置都持久化在 ToolModel（瞬态面板重建不能把授权语义弄丢）");
Check(gapP2.Contains("P2 授权分层") && gapP2.Contains("多路澄清合并"),
    "主 Agent 纪律同步：面板没勾 ≠ 产品没有；多路澄清只问一次");
Check(factoryP2.Contains("需要澄清：<缺什么>") && factoryP2.Contains("主 Agent 会把多个子 Agent 的澄清项合并"),
    "铁律 4 保持：子 Agent 不反问，改用结构化澄清回报由主 Agent 合并");
Check(designP2.Contains("## 9. P2") && designP2.Contains("定义即授权")
      && designP2.Contains("SubAgentStrictWhitelist") && designP2.Contains("AgentApprovalChannel")
      && !designP2.Contains("不改 ToolPool 授权语义"),
    "设计文档已回写 P2 边界，不再把「授权语义未改」写成现状");
var toolsP2 = ReadSrc("src/Agent/Tools/SubAgentTools.cs");
Check(toolsP2.Contains("ConcurrentDictionary<string, int> _consecutiveFailures")
      && toolsP2.Contains("AddOrUpdate(key, 1")
      && hostP2.Contains("_persistLock"),
    "Task.Run 后的并发加固：连败计数原子化、任务落盘串行化（否则线程池里随机抛异常）");

Console.WriteLine();
Console.WriteLine($"verify-subagent：通过 {pass} / 失败 {fail}");
return fail == 0 ? 0 : 1;

static string? FindRepoRoot(string start)
{
    for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
    return null;
}

/// <summary>
/// 只为验证委派管道而存在:不碰模型,把"子 Agent 收到了什么提示,取消有没有传进来,
/// 被调了几次"如实报给断言.真建 Agent 需要模型配置与网络,回归不该依赖那些.
/// </summary>
file sealed class StubAgentService : Core.Interfaces.IAgentService
{
    public string Answer = "ok";
    public string LastPrompt = "";
    public int CallCount;
    public bool CancellationObserved;
    public ToolApprovalMode ApprovalUsed = ToolApprovalMode.Default;

    // 2026-11-22：IAgentService 新增的用量属性（Web 端按会话统计 token 用）。门禁 stub 也要实现。
    public long LastPromptTokens { get; set; }
    public long LastCompletionTokens { get; set; }

    /// <summary>非空则本次调用抛它(一次性的,用来演委派失败).</summary>
    public Exception? ThrowOnNext;

    public Task<string> SendAsync(string text, CancellationToken ct = default,
        ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default, IReadOnlyList<string>? imagePaths = null,
        Action<AgentRunOutcome>? onCompleted = null,
        IReadOnlyList<Microsoft.Extensions.AI.AIContent>? contents = null)
    {
        CallCount++;
        LastPrompt = text;
        ApprovalUsed = toolApprovalMode;
        try { ct.ThrowIfCancellationRequested(); }
        catch (OperationCanceledException) { CancellationObserved = true; throw; }
        if (ThrowOnNext != null)
        {
            var boom = ThrowOnNext;
            ThrowOnNext = null;
            throw boom;
        }
        return Task.FromResult(Answer);
    }

    public Task SendStreamingAsync(string text, Action<string> onChunk,
        ToolApprovalMode toolApprovalMode = ToolApprovalMode.Default, CancellationToken ct = default,
        Action<string>? onReasoning = null, IReadOnlyList<string>? imagePaths = null,
        Action<AgentRunOutcome>? onCompleted = null,
        Action<AgentToolCallTrace>? onToolCall = null,
        IReadOnlyList<Microsoft.Extensions.AI.AIContent>? contents = null)
    {
        onChunk(Answer);
        onCompleted?.Invoke(AgentRunOutcome.Completed());
        return Task.CompletedTask;
    }

    public bool Steer(string text) => false;

    public void ResetSession() { }
    public Task<string> ExportSessionAsync() => Task.FromResult("{}");
    public Task ImportSessionAsync(string json) => Task.CompletedTask;
    public Task<List<ChatItem>> LoadHistoryAsync(string sessionDbKey) => Task.FromResult(new List<ChatItem>());
    public string? CurrentSessionDbKey => null;
    public Task DeleteHistoryAsync(string sessionDbKey, CancellationToken ct = default) => Task.CompletedTask;

    // 2026-11-29 接口新增（时间旅行/Esc 分叉）；门禁桩不关心这两条，返回 0 即可。
    public Task<int> TruncateHistoryAfterAsync(DateTimeOffset boundary, CancellationToken ct = default)
        => Task.FromResult(0);
    public Task<int> CloneHistoryToAsync(string targetDbKey, CancellationToken ct = default)
        => Task.FromResult(0);
}
