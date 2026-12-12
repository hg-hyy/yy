using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Agent.Providers;
using Agent.Services;

// ─────────────────────────────────────────────────────────────────────────────
// 应用级 AGENTS.md / SOP 的门禁（2026-11-18）
//
// 它防的是四类"看起来有、其实没生效"：
// ① 文件写在仓库里，但没拷进 $(TargetDir)\TestStudio\ ⇒ 运行时读不到（提示词整段消失）；
// ② AGENTS.md 超预算（默认 6000 字）⇒ 被整体丢弃或截断，而现象只是"agent 不听话"；
// ③ SOP 段落没有关键词 ⇒ 永远只能靠语义兜底，命中率低到等于没有；
// ④ 没命中却硬塞一段 ⇒ 模型照着不相干的步骤走（比不注入更糟）。
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string? hint = null)
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));
bool Exists(string rel) => File.Exists(Path.Combine(root, rel));

var agentsPath = Path.Combine(root, "src", "Agent", "Resources", "AGENTS.md");
var sopPath = Path.Combine(root, "src", "Agent", "Resources", "SOP.md");
var agents = File.Exists(agentsPath) ? File.ReadAllText(agentsPath) : "";
var sop = File.Exists(sopPath) ? File.ReadAllText(sopPath) : "";
var csproj = Read("src/Agent/Agent.csproj");
var factory = Read("src/Agent/Services/AgentFactory.cs");
var doc = Read("docs/agent-audit-framework-2026-11-17.md");

Console.WriteLine("── ① 两块文件存在，且都随构建进 <bin>/TestStudio/ ─────────");

Check("A1 应用级 AGENTS.md 存在于资源目录", agents.Length > 0, agentsPath);
Check("A2 应用级 SOP.md 存在于资源目录", sop.Length > 0, sopPath);

Check("A3 构建把两份文件拷进 $(TargetDir)\\TestStudio\\（少拷一次＝提示词静默失效）",
    csproj.Contains("CopyAppInstructionsIntoTestStudioFolder")
    && Regex.IsMatch(csproj, @"Resources\\\\AGENTS\.md|Resources\\AGENTS\.md")
    && Regex.IsMatch(csproj, @"Resources\\\\SOP\.md|Resources\\SOP\.md"),
    "TargetPath 在 CopyToOutputDirectory 上不可靠，必须显式 Copy 到 $(TargetDir)TestStudio");

Check("A3b 产品工程也把两份文件拷进产品输出目录（运行时读的是产品 bin，不是 Agent 的 bin）",
    Read("src/TestStudio/TestStudio.csproj").Contains("CopyAppInstructionsToOutput"),
    "Agent 工程的拷贝只落 Agent/bin；产品运行时读 AppDomain.BaseDirectory/TestStudio");

var productCopies = Directory.Exists(Path.Combine(root, "src", "TestStudio", "bin"))
    ? Directory.GetFiles(Path.Combine(root, "src", "TestStudio", "bin"), "AGENTS.md", SearchOption.AllDirectories)
        .Where(f => f.Contains(Path.Combine("TestStudio", "AGENTS.md")))
        .ToList()
    : new List<string>();

Check("A3c 产品输出目录里确实有 AGENTS.md（拷贝规则不是「写了但没跑」）",
    productCopies.Count > 0,
    productCopies.Count == 0 ? "未找到 src/TestStudio/bin/**/TestStudio/AGENTS.md" : "");

Check("A4 AGENTS.md 在 6000 字预算内（超了会被整份丢弃/截断）",
    agents.Length <= 6000, $"当前 {agents.Length} 字");

Console.WriteLine();
Console.WriteLine("── ② 内容契约：这两份文件必须真的「属于 TestStudio」 ──────");

Check("A5 AGENTS.md 定义身份与应用边界（不是通用编程助手）",
    agents.Contains("测试工程 Agent") && agents.Contains("硬红线"));

Check("A6 AGENTS.md 含「未测不等于通过」（无人值守的核心判据）",
    agents.Contains("未测") && agents.Contains("通过"));

Check("A7 AGENTS.md 写清审批边界（不许绕过审批 / 不许静默降级）",
    agents.Contains("绕过审批") && agents.Contains("静默降级"));

Check("A8 AGENTS.md 定义交付格式（结论/证据/未覆盖/下一步 + 绝对路径）",
    agents.Contains("未覆盖") && agents.Contains("绝对路径"));

Check("A9 SOP 段落数 ≥ 8（覆盖需求→方案→用例→执行→报告+性能/远程/长任务/无人值守）",
    AppSopContextProvider.Parse(sop).Count >= 8,
    $"当前 {AppSopContextProvider.Parse(sop).Count} 段");

var sections = AppSopContextProvider.Parse(sop);
Check("A10 每段都带 keywords（否则只能靠语义兜底，等于没有精确命中）",
    sections.All(s => s.Keywords.Count > 0),
    string.Join(" / ", sections.Where(s => s.Keywords.Count == 0).Select(s => s.Title)));

Check("A11 注入正文里不出现 keywords 元数据",
    sections.All(s => !s.Content.Contains("keywords:")));

Console.WriteLine();
Console.WriteLine("── ③ 真跑匹配：典型请求必须命中正确的段 ───────────────────");

var run = AppSopContextProvider.Select("帮我把登录那批用例跑一遍，看看失败原因", sections);
Check("A12 「跑用例」命中执行段",
    run.Sections.Any(s => s.Title.Contains("执行")),
    string.Join(" / ", run.Sections.Select(s => s.Title)));

var perf = AppSopContextProvider.Select("这次 P95 比上版慢了不少，帮我做个性能回归对比", sections);
Check("A13 「性能/P95」命中性能段",
    perf.Sections.Any(s => s.Title.Contains("性能")),
    string.Join(" / ", perf.Sections.Select(s => s.Title)));

var report = AppSopContextProvider.Select("今天这轮测试写个报告总结一下", sections);
Check("A14 「报告/总结」命中报告段",
    report.Sections.Any(s => s.Title.Contains("报告")),
    string.Join(" / ", report.Sections.Select(s => s.Title)));

var unrelated = AppSopContextProvider.Select("今天天气怎么样", sections);
Check("A15 完全无关的问题不注入任何段落（宁可少注入，也不注入错的）",
    unrelated.Sections.Count == 0);

Console.WriteLine();
Console.WriteLine("── ④ 渲染预算与标注 ──────────────────────────────────────");

var rendered = AppSopContextProvider.Render(run.Sections, fuzzy: false);
Check("A16 渲染带应用级标题，并声明「与工作区 SOP 冲突时以工作区为准」",
    rendered.Contains("应用级 SOP") && rendered.Contains("以工作区为准"));

Check("A17 预算内（不把整份 SOP 一次塞进去）",
    rendered.Length <= AppSopContextProvider.MaxChars + 300, $"当前 {rendered.Length} 字");

// ★ 2026-11-18：执行段必须带「取证五步」。
//   这是模型唯一会照着做的失败取证顺序；被删掉或截断后，模型会退回
//   "看到失败就猜产品缺陷"的老路——实测代价是把引擎差异（图表读不到文本）
//   写成 SUT 缺陷，开出一条假缺陷。
// ★ 用「失败研判」定位：不能用 Contains("执行") —— 那会先命中「测试链路总览：需求→方案→用例→执行→报告」。
var execSection = sections.FirstOrDefault(s => s.Title.Contains("失败研判"));
Check("A17b 执行段带「取证五步」判据（结构→截图→文本→exists→帧）",
    execSection is not null
    && execSection.Content.Contains("detect_page_structure")
    && execSection.Content.Contains("screenshot")
    && execSection.Content.Contains("exists")
    && execSection.Content.Contains("list_frames")
    && execSection.Content.Contains("先结构、后文本"),
    execSection is null ? "未找到执行段" : $"执行段 {execSection.Content.Length} 字");

Check("A18 推测命中必须自报家门（否则模型把推测当权威）",
    AppSopContextProvider.Render(run.Sections, fuzzy: true).Contains("推测"));

// ── ⑤ 回归技能的内容契约（2026-11-19）──────────────────────────────
//   「派给 worker 的约束」那张表是 agent 唯一能看到的委派判据。删掉它的后果不是报错，
//   而是行为悄悄变错：把 55 条 json 派给 test-executor，而它读的是产品用例库（DEF-*），
//   拿回一堆数量对不上的结果，还查不出原因。
var skillPath = Path.Combine(root, "src", "Agent", "Templates", "DefaultSkills", "sut-regression", "SKILL.md");
var skill = File.Exists(skillPath) ? File.ReadAllText(skillPath) : "";

Check("A25 回归技能写明「test-executor 跑的是产品用例库，不是 cases\\*.json」",
    skill.Contains("跑的是产品用例库") && skill.Contains("DEF-"),
    skill.Length == 0
        ? "SKILL.md 缺失：" + skillPath
        : "缺这条 ⇒ agent 会把 55 条 json 派给 worker，拿回 DEF-* 的结果且数量对不上");

Check("A26 委派约束表覆盖四类硬边界（串行 / 干净会话 / 独立授权 / shell 归属）",
    skill.Contains("同 key 串行")
    && skill.Contains("ResetSession")
    && skill.Contains("授权独立于你")
    && skill.Contains("shell"),
    "四类边界缺一条，就会有一条被当成「可以并行/可以带上下文/可以借用我的工具」");

Check("A27 失败判据写明 isError 不可当事实引用（否则父级会拿失败结论继续推理）",
    skill.Contains("isError: true") && skill.Contains("别引用其中的结论"));

var giant = new PromptSection
{
    Title = "巨段",
    Content = "### 巨段\n" + new string('甲', AppSopContextProvider.MaxChars * 2),
    Keywords = ["巨"],
};
var truncated = AppSopContextProvider.Render([giant], fuzzy: false);
Check("A19 单段超预算时截断并明确标注（绝不静默给半段）",
    truncated.Contains("已截断") && truncated.Length <= AppSopContextProvider.MaxChars + 300);

Console.WriteLine();
Console.WriteLine("── ⑤ 接线：Provider 必须挂上，且位置在链尾 ────────────────");

Check("A20 AgentFactory 注册了 AppSopContextProvider",
    factory.Contains("new AppSopContextProvider()"));

Check("A20b 只在测试模式挂载（这份 SOP 全是测试链路，挂到自控/聊天会诱导调不存在的工具）",
    Regex.IsMatch(factory, @"if \(chatMode == ChatMode\.Test\)[\s\S]{0,120}new AppSopContextProvider\(\)"));

Check("A21 它排在 AGENTS.md 之前（两者都在链尾，不拖累前面的稳定前缀）",
    factory.IndexOf("AppSopContextProvider", StringComparison.Ordinal)
    < factory.IndexOf("ProjectInstructionsContextProvider", StringComparison.Ordinal));

Check("A22 它排在工作区 SOP 段落之后（同属「每问变」的一类，不插到链中间）",
    factory.IndexOf("SopSectionContextProvider", StringComparison.Ordinal)
    < factory.IndexOf("AppSopContextProvider", StringComparison.Ordinal));

Check("A23 文件缺失时安静退化成零注入（不能把发消息打断）",
    new AppSopContextProvider(Path.Combine(Path.GetTempPath(), "no-such-sop-" + Guid.NewGuid().ToString("N") + ".md"))
        .LoadSectionsForTests().Count == 0);

Check("A24 审计文档记录了这一层（应用级 vs 工作区级）", doc.Contains("应用级 SOP"));

// ── 发布链路（2026-12-02）：资产"构建时有" ≠ "发布时有" ──────────────────
var publish = Exists("src/TestStudio/publish-app.ps1") ? Read("src/TestStudio/publish-app.ps1") : "";
var appCsproj = Read("src/TestStudio/TestStudio.csproj");

Check("A28 一键发布脚本存在，且发布后逐项校验运行时资产",
    publish.Contains("PublishSingleFile=true")
    && publish.Contains("IncludeNativeLibrariesForSelfExtract=true")
    && publish.Contains("TestStudio\\AGENTS.md")
    && publish.Contains("DefaultTemplates")
    && publish.Contains("DefaultCase")
    && publish.Contains("wwwroot")
    && publish.Contains("node.exe")
    && publish.Contains("throw '发布包不完整'"),
    "缺资产不会报错、只会静默降级（技能空/模板空/界面白屏），所以发布脚本必须把'缺了就失败'写进去");

Check("A29 资产从**构建输出**补齐（publish 收集链路带不全）",
    publish.Contains(@"bin\$Configuration\$tfm\$Runtime")
    && publish.Contains("TestStudio\\AGENTS.md")  // 用"目录里真有 AGENTS.md"来认路径，不靠猜
    && publish.Contains("Copy-Asset"),
    "实测：publish 输出里没有 AGENTS.md/SOP.md/DefaultTemplates/DefaultCase/wwwroot，" +
    "且 .playwright 只有 14M（缺 node 二进制，完整 110M）—— 只信 publish 就会发出一个'看着完整'的半包");

Check("A30 模板源在 Agent/Templates，且空模板库会构建失败",
    appCsproj.Contains(@"..\Agent\Templates\DefaultTemplates\**\*.*")
    && appCsproj.Contains(@"<Error Condition=""'@(_DefaultTplSrc)' == ''"""),
    "源路径写回 src/TestStudio（同类资产散落）或删掉 Error 守卫（空模板库静默成功）都会让这条红线失守");

// ── 编译临时文件不许落到系统临时目录（2026-12-02）──────────────────────
var buildEntry = Exists("build.ps1") ? Read("build.ps1") : "";
var verifyAll = Read("src/ChatModule/tools/verify-all.sh");

Check("A31 构建与门禁都把临时文件限制在仓库内",
    buildEntry.Contains("$env:TEMP = $tempRoot")
    && buildEntry.Contains("build-server shutdown")
    && verifyAll.Contains(".build-tmp-verify")
    && verifyAll.Contains("cygpath -w")
    && Read(".gitignore").Contains(".build-tmp"),
    "MSBuild 往 TEMP 写临时目录，构建被强杀时会残留（实测清出 8 个 MSBuildTemp + 126 个 ts-* 夹具）；" +
    "★ bash 里必须用 cygpath -w 转 Windows 路径 —— dotnet 不认 /c/Users/...，认不出就静默回落系统临时目录");

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
return fail == 0 ? 0 : 1;
