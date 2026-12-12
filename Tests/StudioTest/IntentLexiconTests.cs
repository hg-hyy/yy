using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Agent.Providers;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「意图触发词单一真源」的看门人（2026-11-14）。
///
/// 背景：关键词门禁先后长成 5 套互相重叠的词表（Provider.TriggerGroups /
/// WorkflowHints.Keywords / ToolSetPolicy._actionKeywords /
/// PromptContextProvider.IsSectionRelevant / ToolRoutingCatalog.Keywords），
/// 同一个「ssh」「生成」「性能」各写一遍，改一处其余漂移，于是出现
/// 「工具挂上了、SOP 却没注入」这类接缝。现在词只在 IntentLexicon 定义一次。
///
/// 这里钉住两件事：① 行为等价（AND/OR 语义、动作词展开、路由覆盖）；
/// ② 防回潮（任何消费方都不许再把触发词写成字面量数组）。
/// </summary>
public class IntentLexiconTests
{
    private const string RoutingCatalog = "src/Agent/Tools/ToolRoutingCatalog.cs";
    private const string Lexicon = "src/Agent/Tools/IntentLexicon.cs";
    private const string WorkflowHints = "src/Agent/Providers/WorkflowHintsProvider.cs";
    private const string PromptContext = "src/Agent/Providers/PromptContextProvider.cs";
    private const string ToolSetPolicyFile = "src/Agent/Providers/ToolSetPolicy.cs";

    private static readonly string[] ProviderFiles =
    [
        "src/Agent/Providers/EngineStatusProvider.cs",
        "src/Agent/Providers/LogContextProvider.cs",
        "src/Agent/Providers/TestGenerationContextProvider.cs",
        "src/Agent/Providers/UserContextProvider.cs",
        "src/Agent/Providers/AutomationPreferencesProvider.cs",
    ];

    /// <summary>逐行去 // 注释（记忆铁律：不能整段正则去块注释，会吞掉后续代码）。</summary>
    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    // ── 数据一致性与行为等价 ──────────────────────────────────────────────

    [Fact]
    public void EveryRoutingGroup_HasTermsInLexicon()
    {
        // 20 通用 + 4 测试专有（2026-11-15）+ 浏览器协同 + 商业扫描器 + SOS文档（2026-11-19）
        // ★ 2026-12-04：+2 = 知识库(RouteKnowledgeBase) + 资源选择(RouteResourceSelect)，
        //   两组均已在 IntentLexicon 注册词条，不是漏配。
        // ★ 2026-12-11：+1 = 代码评审(RouteReview)，零上下文评审的 begin 入口。
        ToolRoutingCatalog.Groups.Count.Should().Be(31);
        IntentLexicon.MissingRoutingIntents(ToolRoutingCatalog.Groups.Keys)
            .Should().BeEmpty("某个工具组没有触发词 ⇒ 该组永远挂不上，是静默功能缺陷");

        foreach (var g in ToolRoutingCatalog.Groups.Keys)
            IntentLexicon.Has(g).Should().BeTrue($"路由组 {g} 必须在词库里有条目");
    }

    [Fact]
    public void KeywordsProperty_IsDerivedFromLexicon_NotASecondSource()
    {
        var code = CodeOnly(RoutingCatalog);
        code.Should().Contain("Groups.Keys.ToDictionary(g => g, g => IntentLexicon.Flat(g)");
        code.Should().NotContain("Dictionary<string, string[]> Keywords = new",
            "Keywords 只能是派生视图，不许再变回硬编码词表");

        foreach (var g in ToolRoutingCatalog.Groups.Keys)
            ToolRoutingCatalog.Keywords[g].Should().Equal(IntentLexicon.Flat(g));
        ToolRoutingCatalog.Keywords.Count.Should().Be(ToolRoutingCatalog.Groups.Count);
    }

    [Fact]
    public void AndGroups_RequireEveryTerm_OrGroups_RequireOnlyOne()
    {
        // 原 TestGenerationContextProvider 的复合组 ["生成","用例"] 必须保持 AND 语义
        IntentLexicon.Matches("帮我生成用例", IntentLexicon.CtxTestGen).Should().BeTrue();
        IntentLexicon.Matches("生成", IntentLexicon.CtxTestGen).Should().BeFalse("光有「生成」不够");
        IntentLexicon.Matches("写个单元测试", IntentLexicon.CtxTestGen).Should().BeTrue();

        // 原 LogContextProvider 是 9 个单词组（OR）
        IntentLexicon.Groups(IntentLexicon.CtxLogs).Length.Should().Be(9);
        IntentLexicon.Matches("这里报错了", IntentLexicon.CtxLogs).Should().BeTrue();
        IntentLexicon.Matches("随便聊聊", IntentLexicon.CtxLogs).Should().BeFalse();
        IntentLexicon.Matches("", IntentLexicon.CtxLogs).Should().BeFalse();
    }

    [Fact]
    public void Flat_Deduplicates_AndKeepsGroupOrder()
    {
        var flat = IntentLexicon.Flat(IntentLexicon.RouteGeneral);
        flat.Should().OnlyHaveUniqueItems();
        // ★ 2026-12-05：通用执行组收缩（50→33 词）后，"帮我/test"已删。
        //   这里只验证"能取到词"，用保留下来的词做代表。
        flat.Should().Contain("生成").And.Contain("ripgrep");
        IntentLexicon.Flat("不存在的意图").Should().BeEmpty();
    }

    [Fact]
    public void SameWord_IsSharedByAllConsumers_NotDuplicated()
    {
        // 「ssh」以前在 WorkflowHints / IsSectionRelevant / ToolRoutingCatalog 各写一次
        IntentLexicon.Matches("ssh 连一下", IntentLexicon.FlowRemote).Should().BeTrue();
        IntentLexicon.Matches("ssh 连一下", IntentLexicon.SecOps).Should().BeTrue();
        IntentLexicon.Matches("ssh 连一下", IntentLexicon.RouteTerminal).Should().BeTrue();

        IntentLexicon.Matches("生成报告", IntentLexicon.FlowGenerate).Should().BeTrue();
        IntentLexicon.Matches("生成报告", IntentLexicon.SecGenerate).Should().BeTrue();
        IntentLexicon.Matches("生成报告", IntentLexicon.RouteGeneral).Should().BeTrue();

        // 词库规模：5 Provider + 11 工作流 + 9 段落 + 7 动作 + 29 路由 + 4 委派路由词 = 65
        // 委派词只决定「建议派给谁」，不挂工具，所以不进 ToolRoutingCatalog.Groups。
        // （2026-11-16：+2 = 委派.需求分析 / 委派.架构阅读，配 requirements-analyst / architecture-reader）
        // （2026-12-04：+2 = RouteKnowledgeBase / RouteResourceSelect，与上一条 Groups 计数同步）
        // （2026-12-05：+1 = RouteWeCom，收编企业微信四件的隐性常驻；Groups 同步 29 → 30）
        // （2026-12-11：+1 = RouteReview，与上一条 Groups 计数同步）
        IntentLexicon.AllIntents.Count.Should().Be(67);
    }

    [Fact]
    public void SectionRules_AreComplete_AndStillMatchLegacyCases()
    {
        IntentLexicon.SectionRules.Length.Should().Be(9);
        foreach (var (_, intent) in IntentLexicon.SectionRules)
            IntentLexicon.Flat(intent).Should().NotBeEmpty($"段落规则 {intent} 缺词");

        IntentLexicon.Matches("看看远程主机", IntentLexicon.SecOps).Should().BeTrue();
        IntentLexicon.Matches("预约一个任务", IntentLexicon.SecTiming).Should().BeTrue();
        IntentLexicon.Matches("注册技能", IntentLexicon.SecSkill).Should().BeTrue();
    }

    [Fact]
    public void MatchGroups_StillWorks_ForKeywordsAndExplicitToolNames()
    {
        ToolRoutingCatalog.MatchGroups("帮我读文件").Should().Contain(IntentLexicon.RouteGeneral);
        ToolRoutingCatalog.MatchGroups("用 BrowserClick 点一下")
            .Should().Contain(IntentLexicon.RouteBrowser, "模型直接点名工具也要能命中所属组");
        ToolRoutingCatalog.MatchGroups("").Should().BeEmpty();
    }

    /// <summary>
    /// 2026-11-15：补收录的 4 组要用「精准 AND 词」，不能把普通任务也拉进来 ——
    /// 否则「生成一份说明」又会把 8 个生成链工具全挂上，省 token 的优化等于白做。
    /// </summary>
    [Fact]
    public void TestModeOnlyGroups_HaveTerms_AndDoNotFireOnPlainWording()
    {
        string[] four =
        [
            IntentLexicon.RouteGenerate, IntentLexicon.RouteStepControl,
            IntentLexicon.RouteSecurityScan, IntentLexicon.RouteResourceSelect,
        ];
        foreach (var g in four)
        {
            ToolRoutingCatalog.Groups.Should().ContainKey(g);
            IntentLexicon.Flat(g).Should().NotBeEmpty($"{g} 缺触发词 ⇒ 该组永远挂不上");
        }
        IntentLexicon.MissingRoutingIntents(ToolRoutingCatalog.Groups.Keys).Should().BeEmpty();

        var plain = ToolRoutingCatalog.MatchGroups("帮我读一下这个项目的配置文件，然后生成一份说明");
        plain.Should().NotContain(IntentLexicon.RouteGenerate, "普通「生成一份说明」不是测试资产生成");
        plain.Should().NotContain(IntentLexicon.RouteStepControl);
        plain.Should().NotContain(IntentLexicon.RouteSecurityScan);
        plain.Should().NotContain(IntentLexicon.RouteResourceSelect);

        ToolRoutingCatalog.MatchGroups("帮我生成一批测试用例").Should().Contain(IntentLexicon.RouteGenerate);
        ToolRoutingCatalog.MatchGroups("开启步进模式并跳到下一步").Should().Contain(IntentLexicon.RouteStepControl);
        ToolRoutingCatalog.MatchGroups("起扫并看扫描报告").Should().Contain(IntentLexicon.RouteSecurityScan);
        ToolRoutingCatalog.MatchGroups("选择需求文档作为资源").Should().Contain(IntentLexicon.RouteResourceSelect);
    }

    [Fact]
    public void ActionKeywords_ExpandedFromLexicon_EqualsLegacyTableExactly()
    {
        var field = typeof(ToolSetPolicy).GetField("_actionKeywords",
            BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull();
        var items = (Array)field!.GetValue(null)!;

        string Item(object x, string name) =>
            (string)x.GetType().GetField(name)!.GetValue(x)!;

        var pairs = items.Cast<object>()
            .Select(x => (Keyword: Item(x, "Item1"), Tool: Item(x, "Item2")))
            .ToArray();

        // 改造前 ToolSetPolicy._actionKeywords 的 14 项，顺序也保持一致
        (string, string)[] legacy =
        [
            ("导出", "ExportFile"), ("下载", "ExportFile"),
            ("上传", "SmartSetInputFiles"), ("文件", "SmartSetInputFiles"),
            ("勾选", "Check"), ("复选框", "Check"), ("单选框", "Check"),
            ("断言", "SmartAssert"), ("验证", "AssertTextAsync"),
            ("悬停", "SmartHover"),
            ("协议", "ProtocolCall"), ("寄存器", "ProtocolCall"),
            ("线圈", "ProtocolCall"), ("PLC", "ProtocolCall"),
        ];
        pairs.Select(p => (p.Keyword, p.Tool)).Should().Equal(legacy);
    }

    // ── 防回潮：消费方不许再写触发词字面量 ────────────────────────────────

    [Fact]
    public void WorkflowHints_Keywords_AllComeFromLexicon()
    {
        var code = CodeOnly(WorkflowHints);

        // ★ 2026-11-17：原来这里钉的是「正好 11 条」，每加一条 SOP 都要改数字——
        //   而真正要防的是「触发词不再来自词库」。改成逐行判性质，数字不再重要。
        var keywordLines = code.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("Keywords:", StringComparison.Ordinal))
            .ToList();

        keywordLines.Should().NotBeEmpty("SOP 表不该为空");
        keywordLines.Should().OnlyContain(l => l.Contains("IntentLexicon.Flat("),
            "每条 SOP 的触发词都必须引用词库，不许写字面量");
        code.Should().NotContain("Keywords: [", "不许再把词写成字面量数组");
        code.Should().Contain("using Agent.Tools;");
    }

    [Fact]
    public void Providers_TriggerGroups_AllComeFromLexicon()
    {
        foreach (var file in ProviderFiles)
        {
            var code = CodeOnly(file);
            code.Should().Contain("TriggerGroups => IntentLexicon.Groups(IntentLexicon.", $"{file} 必须引用词库");
            code.Should().NotContain("TriggerGroups =>\n    [", $"{file} 不许再写字面量词组");
            code.Should().Contain("using Agent.Tools;", $"{file} 缺 using");
        }
    }

    [Fact]
    public void PromptContext_SectionRules_AreTableDriven()
    {
        var code = CodeOnly(PromptContext);
        code.Should().Contain("IntentLexicon.SectionRules");
        code.Should().Contain("IntentLexicon.Matches(userText, intent)");
        code.Should().NotContain("userText.Contains(\"",
            "9 条硬编码 if 里的字面量词不许回来");
    }

    [Fact]
    public void ToolSetPolicy_KeepsOnlyToolMapping_NotWords()
    {
        var code = CodeOnly(ToolSetPolicyFile);
        code.Should().Contain("_actionToolRules");
        code.Should().Contain("IntentLexicon.Flat(r.Intent)");
        code.Should().NotContain("(\"导出\", \"ExportFile\")", "动作词不许再硬编码在策略里");
    }

    [Fact]
    public void Lexicon_IsTheOnlyFileDefiningTriggerTerms()
    {
        var lexicon = File.ReadAllText(Path.Combine(TestRepo.Root(), Lexicon), Encoding.UTF8);
        (lexicon.Split(new[] { "G(\"" }, StringSplitOptions.None).Length - 1)
            .Should().BeGreaterThan(200, "词都集中在词库里");

        // 消费方文件里不应再出现 G("...") 这种词定义
        foreach (var file in ProviderFiles.Concat(new[]
                 {
                     RoutingCatalog, WorkflowHints, PromptContext, ToolSetPolicyFile
                 }))
        {
            var code = CodeOnly(file);
            code.Should().NotContain("G(\"", $"{file} 又长出了一套词定义");
        }
    }
}
