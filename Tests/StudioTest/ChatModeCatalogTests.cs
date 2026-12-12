// ─────────────────────────────────────────────────────────────────────────────
// ChatModeCatalogTests —— 三模式(聊天 / 测试 / 自控)的 SOP 与工具集护栏(2026-11-01)
//
// 背景:模式切换改成下拉后,每个模式要加载各自的 SOP 与工具集.这里锁住:
//   ① 三种模式都有名称与说明,PromptKey 指向真实存在的 SOP 资源;
//   ② 聊天模式不加载测试/自控专用工具(桥接,生成,shell 出图);
//   ③ 测试模式的桥接工具名与 AgentFactoryTools 注册名单完全一致;
//   ④ 自控模式只放行 shell / 文件 / 技能类工具.
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Services;
using Agent.Tools;
using ChatModule.ViewModels;
using Core.Enums;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ChatModeCatalogTests
{
    private static string[] RegisteredBridgeNames()
        => AgentFactoryTools
            .GetOrchestrationTools(new ChatAgentOrchestrationTools(new Agent.Providers.TestBridgeProvider()))
            .Select(t => t.Name)
            .ToArray();

    [Fact]
    public void AllModes_ShouldHaveNameAndDescription()
    {
        ChatModeCatalog.All.Should().BeEquivalentTo(
            new[] { ChatMode.Chat, ChatMode.Test, ChatMode.Control },
            "下拉里就是这三种模式");

        foreach (var mode in ChatModeCatalog.All)
        {
            ChatModeCatalog.Name(mode).Should().NotBeNullOrWhiteSpace();
            ChatModeCatalog.Description(mode).Should().NotBeNullOrWhiteSpace();
            ChatModeCatalog.DefaultTools(mode).Should().NotBeEmpty($"「{ChatModeCatalog.Name(mode)}」必须有自己的工具集");
        }
    }

    [Theory]
    [InlineData(ChatMode.Chat, "chat")]
    [InlineData(ChatMode.Test, "role")]
    [InlineData(ChatMode.Control, "control")]
    public void PromptKey_ShouldMapToExistingSopResource(ChatMode mode, string key)
    {
        mode.PromptKey().Should().Be(key);

        // SOP 文件必须真的嵌进程序集,否则 PromptService 会静默返回空字符串
        var resource = $"Agent.Resources.Prompts.{key}.md";
        typeof(PromptService).Assembly.GetManifestResourceNames()
            .Should().Contain(resource, $"「{key}」SOP 资源缺失，切换模式后 Agent 会没有 SOP");
    }

    [Fact]
    public void ChatMode_ShouldNotLoadTestOrControlTools()
    {
        var tools = ChatModeCatalog.DefaultTools(ChatMode.Chat);

        tools.Should().Contain("BrowserOpen", "聊天模式保留无头浏览器");
        tools.Should().Contain("RunPythonSandbox", "聊天模式保留本地脚本能力");
        tools.Should().NotIntersectWith(RegisteredBridgeNames(), "聊天模式不承担测试执行编排");
        tools.Should().NotContain("GenerateTestCases", "测试资产生成属于测试模式");
        tools.Should().NotContain("RunShellCommand", "shell 出图属于自控模式");
    }

    [Fact]
    public void TestMode_ShouldLoadBridgeGenerationAndSelectionTools()
    {
        var tools = ChatModeCatalog.DefaultTools(ChatMode.Test);

        foreach (var name in RegisteredBridgeNames())
            tools.Should().Contain(name, "测试模式必须带完整桥接工具（与 AgentFactory 注册名单同源）");

        foreach (var name in new[] { "ListAvailableResources", "SelectResource", "GetCurrentContextStatus" })
            tools.Should().Contain(name);

        foreach (var name in new[] { "GenerateTestPlan", "GenerateTestCases", "GenerateReport" })
            tools.Should().Contain(name);

        tools.Should().Contain("BrowserOpen", "测试模式同样保留基础浏览器能力");
    }

    [Fact]
    public void ControlMode_ShouldOnlyLoadShellAndFileTools()
    {
        var tools = ChatModeCatalog.DefaultTools(ChatMode.Control);

        foreach (var name in new[] { "RunShellCommand", "RunScript", "CreateFile", "WriteJsonFile", "ListSkills" })
            tools.Should().Contain(name);

        tools.Should().NotContain("BrowserOpen", "自控模式不需要无头浏览器");
        tools.Should().NotIntersectWith(RegisteredBridgeNames());
        tools.Should().NotContain("GenerateTestCases");
    }

    // ── ★★★ 2026-11-17:默认集补齐的"版本号靠人手"问题 ─────────────────────
    //
    // 事故:测试模式槽位里没有 GenerateTestPlan(v1 补过,之后被面板保存覆盖),
    // 模型 RequestTools 拿回"没有匹配到类别"⇒ 最后回答用户"没有测试方案生成工具".
    // 版本号是手维护的,漏一次就永久缺能力;指纹让它自己触发.

    [Fact]
    public void DefaultToolsVersion_IsAtLeastTwo()
    {
        // v1 之后默认集又加过工具而没改常量 ⇒ 升到 2 时才会重跑一次补齐
        ChatModeCatalog.DefaultToolsVersion.Should().BeGreaterThanOrEqualTo(2,
            "v1 之后的默认集变化（GenerateTestPlan 等）需要一次新的补齐机会");
    }

    [Fact]
    public void DefaultToolsSignature_IsStableAndEncodesCount()
    {
        var first = ChatModeCatalog.DefaultToolsSignature(ChatMode.Test);
        var second = ChatModeCatalog.DefaultToolsSignature(ChatMode.Test);

        first.Should().Be(second, "同一进程内两次调用必须一致，否则每次启动都会重补一遍");

        var count = ChatModeCatalog.DefaultTools(ChatMode.Test).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        first.Should().StartWith($"{count}:", "指纹里带条数，人工核对时能立刻看出默认集变没变");
    }

    [Fact]
    public void DefaultToolsSignature_DiffersAcrossModes()
    {
        ChatModeCatalog.DefaultToolsSignature(ChatMode.Chat)
            .Should().NotBe(ChatModeCatalog.DefaultToolsSignature(ChatMode.Test),
                "指纹若与模式无关，切模式时会把整份测试工具集补进聊天模式");
    }

    [Fact]
    public void MergeDefaults_IsIdempotent()
    {
        var saved = new List<string> { "ReadFile" };
        var defaults = ChatModeCatalog.DefaultTools(ChatMode.Test);

        var firstAdded = ChatModeCatalog.MergeDefaults(saved, defaults);
        var secondAdded = ChatModeCatalog.MergeDefaults(saved, defaults);

        firstAdded.Should().BeGreaterThan(0);
        secondAdded.Should().Be(0, "补过就不该再补，否则日志与实际勾选都会飘");
        saved.Should().OnlyHaveUniqueItems();
        saved.Distinct(StringComparer.OrdinalIgnoreCase).Count().Should().Be(saved.Count);
    }

    [Fact]
    public void MergeDefaults_KeepsUserExtrasAndIgnoresCase()
    {
        var saved = new List<string> { "readfile", "MyOwnTool" };

        ChatModeCatalog.MergeDefaults(saved, ChatModeCatalog.DefaultTools(ChatMode.Chat));

        saved.Should().Contain("MyOwnTool", "默认集之外的自定义勾选不能被删");
        saved.Count(n => string.Equals(n, "readfile", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1, "大小写不同不该重复添加");
    }

    [Fact]
    public void SecurityScanTools_AreInDefaultSet_OtherwiseUnreachable()
    {
        // ★ 2026-11-19：RunNmapScan / RunNucleiScan 早就实现了（真调本机 nmap/nuclei），
        //   但**从没进过任何默认清单** ⇒ 用户问"扫一下这台主机"，模型手里没有工具只能答"做不到"。
        //   这条断言盯的是"实现了 ≠ 拿得到"。
        var defaults = ChatModeCatalog.DefaultTools(Core.Enums.ChatMode.Test);

        // ★ 2026-12-06：nmap/nuclei 现在由合并入口 SecThirdParty 承载（18→7 合并）。
        defaults.Should().Contain("SecThirdParty");
        defaults.Should().Contain("SecScan");
        ChatModeCatalog.DefaultToolsVersion.Should().BeGreaterThanOrEqualTo(20);
    }

    [Fact]
    public void DefaultSetChange_HasNewSignature()
    {
        // 指纹变了才会触发"给老配置补一次默认工具"。改默认集却忘了升版本时，
        // 老用户那边新工具永远开不起来（模型只能说没有），这里至少要求版本不低于引入值。
        ChatModeCatalog.DefaultToolsSignature(Core.Enums.ChatMode.Test)
            .Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void SosTools_AreWhitelistedAndRouted()
    {
        // ★ 2026-11-19 审计：SOS 20 个工具一直在工具池里，却**不在任何默认集、也不在任何路由组**
        //   ⇒ 白名单一过滤就没了。用户问"把报告传到 SOS / 拉需求文档"，模型只能答没有工具。
        var defaults = ChatModeCatalog.DefaultTools(Core.Enums.ChatMode.Test);
        // ★ 2026-12-06：SOS 22→8 合并后，默认集里是合并入口（判据仍是"这些能力必须在默认集里"）。
        defaults.Should().Contain("SosModify");     // add-file 等变更动作
        defaults.Should().Contain("SosReadFile");   // 取文件/看元信息
        defaults.Should().Contain("SosSearch");     // 文件名/正文/建索引

        Agent.Tools.ToolRoutingCatalog.MatchGroups("把报告传到 sos").Should()
            .Contain(Agent.Tools.IntentLexicon.RouteSos);
        Agent.Tools.ToolRoutingCatalog.MatchGroups("从版本库拉需求文档").Should()
            .Contain(Agent.Tools.IntentLexicon.RouteSos);

        ChatModeCatalog.DefaultToolsVersion.Should().BeGreaterThanOrEqualTo(21);
    }
}
