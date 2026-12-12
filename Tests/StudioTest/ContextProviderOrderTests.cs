// ─────────────────────────────────────────────────────────────────────────────
// ContextProviderOrderTests —— 上下文提供者的注册顺序（2026-11-15）
//
// 背景：框架按**注册顺序**依次调用 AIContextProvider 并拼接 Instructions，
// 而提示词缓存是**前缀**匹配。所以顺序就是成本：
//   稳定块（SOP/技能/计划模式）在前 → 易变块（RAG 检索、引擎状态、日志、选中日志）在后。
// 一旦有人把 RAG 挪回中间，前面所有稳定段都会跟着它一起失效，而现象只是"账单变贵"。
//
// 这是静态源码断言：不跑模型，只钉住顺序。
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Text;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ContextProviderOrderTests
{
    private static string ProvidersBlock()
    {
        var raw = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"), Encoding.UTF8)
            .Replace("\r\n", "\n");

        const string marker = "var contextProviders = new List<AIContextProvider>";
        var start = raw.IndexOf(marker, System.StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, "找不到 contextProviders 装配块——若已重命名，本测试也要同步改");

        var end = raw.IndexOf("\n        };", start, System.StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        return raw[start..end];
    }

    private static int IndexOf(string block, string token)
    {
        var idx = block.IndexOf(token, System.StringComparison.Ordinal);
        idx.Should().BeGreaterThan(-1, $"装配块里应当出现 {token}");
        return idx;
    }

    [Fact]
    public void StablePromptComesBeforeEveryVolatileProvider()
    {
        var block = ProvidersBlock();

        // ★ 2026-11-15（K1）：PromptContextProvider 被拆成两半，链首这里只剩**稳定段**，
        //   由局部变量 promptProvider 引用（易变段见 SopSectionContextProvider，由
        //   VolatileSopSections_AreInTheTail 钉住）。
        //   规则没变（SOP 稳定段必须最先出现），变的是装配形式 ⇒ 改指向，不删断言。
        var prompt = IndexOf(block, "promptProvider,");
        var skills = IndexOf(block, "new SkillLibraryContextProvider");
        var knowledge = IndexOf(block, "knowledgeProvider");
        var engine = IndexOf(block, "new EngineStatusProvider");
        var logs = IndexOf(block, "new LogContextProvider");
        var selectedLog = IndexOf(block, "_selectedLogProvider");

        prompt.Should().BeLessThan(skills, "SOP 是最稳、最长的一段，必须最先出现");
        skills.Should().BeLessThan(knowledge, "技能清单比 RAG 检索稳定得多");
        knowledge.Should().BeLessThan(engine, "RAG 每问都变，不能排在每步才变的引擎状态之前");
        engine.Should().BeLessThan(logs);
        logs.Should().BeLessThan(selectedLog, "选中日志变化最频繁，压在最后");
    }

    [Fact]
    public void VolatileSopSections_AreInTheTail()
    {
        // ★ 2026-11-15（K1）：这条断言防的是「修了缓存失效又被人挪回去」。
        //   Instructions 按注册顺序拼接、缓存按前缀匹配 —— 按用户问题筛的 SOP 段落
        //   只要不在链尾，前面十几个 Provider 攒的稳定前缀每问都会作废（现象只是账单变贵）。
        var block = ProvidersBlock();

        var tailStart = IndexOf(block, "// ── ④");
        var sop = IndexOf(block, "new SopSectionContextProvider");
        var workflow = IndexOf(block, "new WorkflowHintsProvider");

        sop.Should().BeGreaterThan(tailStart, "按问题筛的 SOP 段落每问都变，必须在尾部区段");
        workflow.Should().BeGreaterThan(tailStart,
            "工作流提示按「用户问题 + 本轮已挂载工具」双重过滤，同样每问都变");
    }

    [Fact]
    public void PerTurnProviders_AreInTheTailSection()
    {
        var block = ProvidersBlock();

        // 「每步/每问都变」的一组必须整体位于块的后半段：前半段留给稳定块。
        var tailStart = IndexOf(block, "// ── ④");
        var knowledge = IndexOf(block, "knowledgeProvider");
        var workingMemory = IndexOf(block, "new WorkingMemoryContextProvider");

        knowledge.Should().BeGreaterThan(tailStart, "RAG 属于每问都变，必须在尾部区段");
        workingMemory.Should().BeLessThan(tailStart, "工作记忆每轮变一次，属于会话级，应排在尾部区段之前");

        // ★ 2026-11-29（稳定前缀保 cache）：子 Agent 目录必须留在 Provider 链上，
        //   且排在会话级之后、每问段之前——它是"配置级"（改开关/定义才变）。
        //   绝不能回到 identityPrompt（ChatOptions.Instructions 起点）——那样它一变
        //   就作废身份 + 纪律的整段稳定前缀（缓存按前缀逐字匹配）。
        var subCatalog = IndexOf(block, "new SubAgentCatalogProvider");
        subCatalog.Should().BeGreaterThan(workingMemory,
            "子 Agent 目录是配置级，排在会话级工作记忆之后");
        subCatalog.Should().BeLessThan(tailStart,
            "子 Agent 目录不是每问变的内容，不能混进 ④ 尾部区段");
    }

    [Fact]
    public void SubAgentCatalog_IsNotInIdentityPrompt()
    {
        // ★ 2026-11-29：把目录拼回 identityPrompt 是这次修复要根治的回归——
        //   它随开关/定义变化，放在 Instructions 起点会让整段身份前缀作废。
        var raw = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"), Encoding.UTF8)
            .Replace("\r\n", "\n");

        var identityStart = raw.IndexOf("string identityPrompt = chatMode switch", System.StringComparison.Ordinal);
        // 范围到 promptProvider 构造为止：之后是 Provider 装配块（子目录在那里注册是合法的）。
        var promptProviderStart = raw.IndexOf("var promptProvider = new PromptContextProvider(", System.StringComparison.Ordinal);
        identityStart.Should().BeGreaterThan(-1);
        promptProviderStart.Should().BeGreaterThan(identityStart);

        var identityBlock = raw[identityStart..promptProviderStart];
        identityBlock.Should().NotContain("subCatalog",
            "子 Agent 目录不能出现在 identityPrompt 装配段——必须走 SubAgentCatalogProvider");
    }

    [Fact]
    public void WorkspaceInstructionsAreRegisteredAbsolutelyLast()
    {
        // ★ 2026-11-15：AGENTS.md 是"一改就整段失效"的内容，必须挂在链尾。
        //   这个断言防的不是顺序美学：它一旦被提前，用户改一次 AGENTS.md
        //   就会把前面 SOP / 技能清单的整段前缀缓存一起作废（只是账单变贵，不报错）。
        var raw = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"), Encoding.UTF8)
            .Replace("\r\n", "\n");

        var mine = raw.IndexOf("contextProviders.Add(new ProjectInstructionsContextProvider",
            System.StringComparison.Ordinal);
        mine.Should().BeGreaterThan(-1, "工作区指令提供者应当被注册；若已改名，本测试同步改");

        var lastOther = raw.LastIndexOf("contextProviders.Add(", mine - 1, System.StringComparison.Ordinal);
        lastOther.Should().BeLessThan(mine, "在它之后不许再追加任何 provider，否则它就不再是链尾");
    }
}
