// ─────────────────────────────────────────────────────────────────────────────
// verify-tool-routing-coverage —— "内置工具必须归组 + 挂载上限真的生效"看门人
//
// 2026-11-15 报障:测试模式加载太多工具,生成场景用不到却每轮消耗大量 token.
// 排查结论不是"模式划分太粗",而是 ToolRoutingState.Select() 的兜底:
//   "目录不认识的工具一律常挂",而生成链 8 / 步进编排 13 / 安全扫描 7 /
//   资源选择 3 / 文档检索 1 共 32 个内置工具根本没进 ToolRoutingCatalog.Groups.
//   于是它们跟用户问什么无关,每轮无条件全量发 schema(实测每轮 50+ 个工具).
// 同时 _mounted 记账把常挂工具也算进去,28 个 MaxMounted 名额被吃满,
// 按需组工具反复被挤出 allowed ⇒ 模型还要多花一轮 RequestTools 捞回来.
//
// 本套件钉住:① 装配清单 0 漏收录;② 32 个工具落在意图组而非 AlwaysOn;
//   ③ 新组在词库里真有触发词;④ MaxMounted / 记账隔离的代码形状不许回潮;
//   ⑤ P1b 补的 3 个"只由 SecurityToolsRegistry 注册,不在模式默认清单里"的安全工具也归组
//     (P0 差集只看 ChatModeCatalog 会漏),以及委派路由词不许混进工具挂载组.
// ★ 判前一律 CodeOnly():源码注释里写着这些工具名,拿原文判会误判"已收录".
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;
using System.Text.RegularExpressions;

namespace VerifyToolRoutingCoverage;

internal static class Program
{
    private static int _pass, _fail;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS  {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL  {name}{(detail is null ? "" : "  → " + detail)}"); }
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（TestStudio.slnx）");
    }

    private static string Read(string rel) => File.ReadAllText(Path.Combine(Root(), rel));

    /// <summary>逐行去 // 注释(记忆铁律:不要整段正则去块注释,会吞掉后续代码).</summary>
    private static string CodeOnly(string text)
    {
        // ★ 2026-12-12：**单遍扫描**，`//` 优先于 `/* */`。
        //   旧实现每行先剥块注释，于是 `// 见 TestCases/*.json` 里的 `/*` 被当成块注释开始，
        //   这一行被截断、后面整段代码被吞掉 —— 目标字符串明明在，门禁却报 FAIL（假红）。
        //   同一个错误模板曾被 10 套门禁复制，所以这里一次改齐。
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n') i++;   // 行注释：吃到行尾
                    sb.Append('\n');
                    continue;
                }
                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i++;                                                // 跳过收尾的 '/'
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static string Slice(string src, string from, string to)
    {
        int a = src.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return string.Empty;
        int b = src.IndexOf(to, a + from.Length, StringComparison.Ordinal);
        return b < 0 ? src[a..] : src[a..b];
    }

    /// <summary>双引号里的 PascalCase 标识符(工具名).全大写缩写如 MCP 不算.</summary>
    private static HashSet<string> PascalNames(string code)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(code, "\"([A-Z][A-Za-z0-9_]*)\""))
        {
            var name = m.Groups[1].Value;
            if (name.Length >= 3 && name.Any(char.IsLower)) set.Add(name);
        }
        return set;
    }

    private static int Count(string src, string needle)
    {
        int n = 0, at = 0;
        while ((at = src.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { n++; at += needle.Length; }
        return n;
    }

    // 2026-11-15 补收录的 32 个工具(按落组分类;GenerateTestPlan 等原先全在兜底常挂里)
    private static readonly (string Group, string[] Tools)[] Recovered =
    [
        ("RouteGenerate", ["GenerateTestPlan", "GenerateTestCases", "GenerateSmokeTests",
                           "GenerateScenarios", "GenerateTestFlow", "GenerateApiTests",
                           "GenerateScript", "GenerateReport"]),
        ("RouteStepControl", ["ForceStepPass", "SetExecutionMode", "QueryCurrentTestStep",
                              "ProceedToNextStep", "EnableStepByStepMode", "DisableStepByStepMode",
                              "PauseTestExecution", "ResumeTestExecution", "SkipCurrentStep",
                              "RedirectCurrentStep", "InjectTestContext", "AbortTestCase", "StopAllTests"]),
        // ★ 2026-12-06：安全扫描 18 个单动作工具合并为 7 个生命周期入口，
        //   这里跟着换成新名字（数量仍 7，R6 的 32 不变）。
        ("RouteSecurityScan", ["SecConnect", "SecScan", "SecTargets", "SecReport",
                               "SecAnalyze", "SecFalsePositive", "SecThirdParty"]),
        ("RouteResourceSelect", ["ListAvailableResources", "SelectResource", "GetCurrentContextStatus"]),
        ("RouteFileRead", ["SearchDocs"]),
    ];

    private static void Main()
    {
        Console.WriteLine("===== verify-tool-routing-coverage：工具目录覆盖 / 挂载上限 =====");

        const string catalogRel = "src/ChatModule/ViewModels/ChatModeCatalog.cs";
        const string routingRel = "src/Agent/Tools/ToolRoutingCatalog.cs";
        const string lexiconRel = "src/Agent/Tools/IntentLexicon.cs";
        const string stateRel = "src/Agent/Middlewares/ToolRouting.cs";
        const string factoryToolsRel = "src/Agent/Tools/AgentFactoryTools.cs";

        var catalog = CodeOnly(Read(catalogRel));
        var routing = CodeOnly(Read(routingRel));
        var lexicon = CodeOnly(Read(lexiconRel));
        var state = CodeOnly(Read(stateRel));
        var factoryTools = CodeOnly(Read(factoryToolsRel));

        // ── ① 装配清单里的内置工具必须全部归组 ──────────────────────────────
        var assembled = PascalNames(catalog);
        var known = PascalNames(routing);
        var missing = assembled.Where(n => !known.Contains(n)).OrderBy(n => n).ToArray();
        Check("R1  ChatModeCatalog 默认清单 0 漏收录（漏一个就每轮常挂）",
            missing.Length == 0,
            missing.Length == 0 ? null : "未归组：" + string.Join(", ", missing));
        Check("R2  装配清单非空（判据本身不能空过）", assembled.Count >= 40,
            $"当前识别到 {assembled.Count} 个工具名");

        // ★ 锚点必须用代码语句:CodeOnly 会把 /// 文档注释整行删掉,拿"/// <summary>"切必然失真.
        // 只看 Groups 区域,避免 AlwaysOn 里出现同名就算"已归组".
        const string groupsHead = "public static readonly Dictionary<string, string[]> Groups";
        const string keywordsHead = "public static readonly Dictionary<string, string[]> Keywords";
        var alwaysBlock = Slice(routing, "public static readonly string[] AlwaysOn", groupsHead);
        var groupsBlock = Slice(routing, groupsHead, keywordsHead);
        Check("R3  能切出 AlwaysOn / Groups 两段（锚点不许漂移）",
            groupsBlock.Length > 100 && alwaysBlock.Length > 50
            && !groupsBlock.Contains(keywordsHead));

        int notInGroups = 0, inAlwaysOn = 0;
        foreach (var (_, tools) in Recovered)
            foreach (var tool in tools)
            {
                if (!groupsBlock.Contains($"\"{tool}\"", StringComparison.Ordinal)) notInGroups++;
                if (alwaysBlock.Contains($"\"{tool}\"", StringComparison.Ordinal)) inAlwaysOn++;
            }
        Check("R4  32 个补收录工具全部落在某个意图组里",
            notInGroups == 0, $"仍在组外的 {notInGroups} 个");
        Check("R5  32 个工具没有一个被塞进 AlwaysOn（换个地方常挂 = 没省）",
            inAlwaysOn == 0, $"误入常驻的 {inAlwaysOn} 个");
        Check("R6  补收录清单规模本身就是 32（防有人悄悄删名字）",
            Recovered.Sum(x => x.Tools.Length) == 32);

        // ── ② 新组 / 词库 / 组数 ───────────────────────────────────────────
        string[] newGroups = ["RouteGenerate", "RouteStepControl", "RouteSecurityScan", "RouteResourceSelect"];
        Check("R7  词库定义了 4 个新意图常量",
            newGroups.All(g => lexicon.Contains($"public const string {g} = \"")));
        Check("R8  路由目录引用了 4 个新组（不是只在词库里挂着）",
            newGroups.All(g => routing.Contains($"[IntentLexicon.{g}]")));
        Check("R9  每个新组在词库里真有 AND 触发词条目",
            newGroups.All(g =>
            {
                var block = Slice(lexicon, $"Add({g},", ");");
                return block.Contains("G(\"") && block.Length > 30;
            }), "有类别却没词 = 该组永远挂不上");
        // 2026-11-19：+3 = 「浏览器协同」+「商业扫描器」+「SOS文档」
        // 2026-11-20：+1 = 「知识库」（RAG 文档库：入库/建索引/知识型技能）
        // ★ 2026-11-20：改成"≥ 引入版本"，加一组（包部署）不该让门禁变红；
        //   真正要守的是"别把组删掉"（below baseline = 回归）。
        Check("R10 路由目录至少 28 组（20 通用 + 4 专属 + 协同 + 商业扫描器 + SOS文档 + 知识库；现 29 含包部署）",
            Count(routing, "[IntentLexicon.Route") >= 28,
            $"当前 {Count(routing, "[IntentLexicon.Route")} 组");
        Check("R10b 包部署组已进目录（挑包/部署/快照/回滚 四件）",
            routing.Contains("HostPackageList") && routing.Contains("HostDeployFromFtp")
            && routing.Contains("HostListBackups") && routing.Contains("HostRollbackDeploy"));
        Check("R11 触发词仍只在词库定义（目录里不许再写字面量词表）",
            routing.Contains("Groups.Keys.ToDictionary(g => g, g => IntentLexicon.Flat(g)")
            && !routing.Contains("G(\""));
        Check("R12 RequestTools 类别目录与路由目录仍是同一个对象",
            factoryTools.Contains("DynamicToolCatalog = ToolRoutingCatalog.Groups"));

        // ── ③ 上限真的作用于 Select / 记账隔离 ─────────────────────────────
        Check("R13 Select 的历史注入受 MaxMounted 约束（上限不能只清记账表）",
            state.Contains("Take(Math.Max(0, MaxMounted - _activated.Count))"));
        Check("R14 常驻核心与未收录常挂工具不进 _mounted 记账",
            state.Contains("alwaysOn.Contains(name) || !known.Contains(name)"));
        Check("R15 兜底仍在：目录不认识的工具一律常挂，不许因优化丢能力",
            state.Contains("!known.Contains(fn.Name) || allowed.Contains(fn.Name)"));
        Check("R16 前缀缓存不变式仍在：按 _allTools 原序输出、尾部追加",
            state.Contains("foreach (var tool in _allTools)"));

        // ── ④ 挂进总入口 ──────────────────────────────────────────────────
        var all = Read("src/ChatModule/tools/verify-all.sh");
        var core = Slice(all, "CORE=(", ")");
        Check("R17 本套件在 verify-all.sh 的 CORE 默认门禁里",
            core.Contains("verify-tool-routing-coverage"),
            "没进总入口，改完没人看得住");

        // ── ⑤ P1 补丁:P0 的差集判据只比 ChatModeCatalog,漏了"注册了但不在模式默认清单"的内置工具 ──
        // ★ 2026-12-06：原断言盯的是 RunNmapScan/RunNucleiScan/GenerateConsolidatedReport
        //   三个"仅由 SecurityToolsRegistry 注册"的工具；合并后它们不再是模型可见工具，
        //   改为盯**7 个合并入口**——判据的意图不变：漏一个就每轮无条件常挂 schema。
        string[] registryOnly = ["SecConnect", "SecScan", "SecTargets", "SecReport",
                                 "SecAnalyze", "SecFalsePositive", "SecThirdParty"];
        Check("R18 安全扫描 7 个合并入口全部归入安全扫描组",
            registryOnly.All(t => groupsBlock.Contains($"\"{t}\"", StringComparison.Ordinal))
            && registryOnly.All(t => !alwaysBlock.Contains($"\"{t}\"", StringComparison.Ordinal)),
            "漏一个 = 用户勾上后每轮无条件常挂 schema");

        // ── ⑦ 2026-12-06：安全扫描 18 → 7 的**注册**收敛 ──
        //   R4/R18 只保证"7 个入口有归属"；这条保证"旧 18 个真的不再进工具池"。
        //   少了它，改 Groups 而漏改注册块时，模型仍然看到 18 份 schema（合并白做），
        //   而且探针环境（未加载 SecurityModule）根本测不出来。
        string[] secLegacy =
        [
            "GetGvmConnectionStatus", "ConnectGvm", "DisconnectGvm", "StartSecurityScan",
            "StopSecurityScan", "GetScanProgress", "GetScanReport", "GenerateSecurityReport",
            "AnalyzeSecurityReport", "AnalyzeConsolidatedReport", "ManageFalsePositives",
            "TranslateSecurityReport", "GetVulnLedger", "ListGvmTargets", "ListGvmTasks",
            "RunNmapScan", "RunNucleiScan", "GenerateConsolidatedReport",
        ];
        Check("R22 安全扫描只注册 7 个合并入口（18 个单动作工具不再进工具池）",
            registryOnly.All(t => factoryTools.Contains($"security.{t}"))
            && secLegacy.All(t => !factoryTools.Contains($"security.{t}")),
            "旧名还在注册块里 = 模型仍看到 18 份 schema");

        // ── ⑧ 2026-12-06：SOS 22 → 8 的注册收敛 ──
        string[] sosMerged =
        [
            "SosBrowse", "SosSearch", "SosReadFile", "SosHistory",
            "SosCheckout", "SosCheckin", "SosUndoCheckout", "SosModify",
        ];
        string[] sosLegacy =
        [
            "SosGetDatabases", "SosGetProjectTree", "SosGetFileList", "SosSearchFiles",
            "SosSearchContent", "SosBuildTextIndex", "SosGetFile", "SosGetProject",
            "SosGetFileHistory", "SosGetFileInfo", "SosGetProjectHistory", "SosCheckOutFile",
            "SosCheckOutProject", "SosCheckInFile", "SosCheckInProject", "SosUndoCheckOut",
            "SosAddFile", "SosAddFolder", "SosAddLabel", "SosCreateProject",
            "SosDelete", "SosRename",
        ];
        Check("R23 SOS 只注册 8 个合并入口（22 个单动作工具不再进工具池）",
            sosMerged.All(t => factoryTools.Contains($"SosTools.{t}"))
            && sosLegacy.All(t => !factoryTools.Contains($"SosTools.{t}")),
            "旧名还在注册块里 = 模型仍看到 22 份 schema");

        Check("R19 委派路由词有词条，但不进工具挂载组（只决定派给谁，不挂工具）",
            lexicon.Contains("public const string DispatchControl = \"")
            && lexicon.Contains("public const string DispatchDrafting = \"")
            && lexicon.Contains("Add(DispatchControl,") && lexicon.Contains("Add(DispatchDrafting,")
            && !routing.Contains("[IntentLexicon.Dispatch"),
            "委派词塞进 Groups = 凭空多一组空挂载；词丢了 = 该领域永远派不出去");

        // ── ⑥ P2 补丁:独立授权必须贯穿构造期,全局禁用名单必须堵住按需加载后门 ──
        var factoryP2 = Read("src/Agent/Services/AgentFactory.cs");
        Check("R20 P2 构造期判据 = 父可见 ∪ 子定义声明（独立授权不能停在纸面）",
            factoryP2.Contains("SubAgentToolGrant.MayConstruct(toolName, p2ConstructFilter, p2Granted)")
            && factoryP2.Contains("p2Granted.Any(n => n.StartsWith(\"Sos\"")
            && factoryP2.Contains("p2Granted.Any(n => WeComToolNames.Contains(n))"),
            "只改 ToolPool 不改构造期 = 子 Agent 声明的 SOS/技能管理工具根本没被创建出来");
        Check("R21 P2 全局禁用名单同时约束父 tools 与 RequestTools 池（且池不超出「会进请求」的清单）",
            factoryP2.Contains("!p2Disabled.Contains(t.Name)")
            && factoryP2.Contains("var requestPool = tools.Where(t => !p2Disabled.Contains(t.Name)).ToList()")
            && factoryP2.Contains("tools.Add(AgentFactoryTools.GetDynamicTools(() => requestPool")
            && !factoryP2.Contains("GetDynamicTools(() => _alltools"),
            "漏禁用 = 能用 RequestTools 把否决工具捞回来；池用 _alltools = 回执说「已加载」下一轮却不在清单里（2026-11-17 实事故）");

        // ── ★ 2026-11-19：中间件链的单一装配点 ─────────────────────────
        //   四条链曾经各写一遍，靠人肉保持一致；TokenBudget 长期只有 ChatAgent 有，
        //   而生成链（输出最长）恰恰是漏的那个。这几条钉住「只剩一处装配」。
        var factorySrc = Read("src/Agent/Services/AgentFactory.cs");

        var budgetUses = Regex.Matches(factorySrc,
            @"AgentMiddlewares\.TokenBudgetMiddlewareFor\(").Count;
        Check("T13 输出预算联动只有一处装配（BuildClientChain 内）",
            budgetUses == 1, $"实际 {budgetUses} 处；四处各写一遍时漏一条不会报错");

        var chainCalls = Regex.Matches(factorySrc, @"BuildClientChain\(").Count;
        Check("T14 四条 Create* 都走 BuildClientChain（定义 1 + 调用 4）",
            chainCalls >= 5, $"实际 {chainCalls} 处");

        Check("T16 CreateSubAgent 用定义里的槽，而不是写死 Chat",
            factorySrc.Contains("descriptor.TaskType ?? AiTaskType.Chat"),
            "写死 Chat ⇒ 定义里的 model: 只能改名字，端点和 Key 仍跟 Chat");

        var artifactMd = Read("src/Agent/Templates/DefaultAgents/artifact-builder.md");
        Check("T15 生成型 Worker 声明了 taskType=generate（否则用不到生成槽的模型与端点）",
            artifactMd.Contains("taskType: generate"),
            "定义里缺这行 ⇒ CreateSubAgent 落回 Chat 槽，model: 只能改名字、端点和 Key 仍跟 Chat");

        Console.WriteLine($"汇总: {_pass} PASS / {_fail} FAIL");
        Environment.ExitCode = _fail == 0 ? 0 : 1;
    }
}
