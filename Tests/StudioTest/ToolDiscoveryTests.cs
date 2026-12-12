using Agent.Tools;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工具发现（2026-11-19）：<c>FindTools</c> 查名字 + <c>RequestTools(名字)</c> 加载。
///
/// <para>对标 Anthropic ToolSearch 的"名字索引"：名字约 20 token/个，比塞 schema 便宜得多，
/// 而"模型知道名字就能加载"恰好补上关键词路由猜错类别的那条缝。</para>
/// </summary>
public class ToolDiscoveryTests
{
    /// <summary>假工具池：只关心名字与描述，不关心实现。</summary>
    private static List<AIFunction> FakePool() =>
    [
        AIFunctionFactory.Create((string selector) => "ok", "BrowserScreenshot",
            "给当前页面截图。图片会存到 Screenshots 目录并返回路径。"),
        AIFunctionFactory.Create((string text) => "ok", "BrowserClickText",
            "按文字点击按钮。用户说「点击右上角的新建按钮」时用它。"),
        AIFunctionFactory.Create((string project) => "ok", "SosAddFile",
            "把本地文件上传到 SOS 版本库。"),
    ];

    [Fact]
    public void Finder_ReturnsNameIndex_NotSchemas()
    {
        var finder = AgentFactoryTools.GetToolFinder(FakePool);

        finder.Name.Should().Be("FindTools");
        finder.Description.Should().Contain("RequestTools", "必须告诉模型找到名字之后怎么办");
    }

    [Fact]
    public async Task Finder_MatchesByName_AndKeepsDescriptionsShort()
    {
        var finder = AgentFactoryTools.GetToolFinder(FakePool);

        var result = (await finder.InvokeAsync(new AIFunctionArguments(
            new Dictionary<string, object?> { ["query"] = "点击" })))!.ToString();

        result.Should().Contain("BrowserClickText");
        result.Should().Contain("RequestTools", "结果里要带加载指引");

        // 一句话说明：截断到 60 字符左右，否则"索引"本身就把 token 吃回去了
        foreach (var line in result!.Split('\n').Where(l => l.StartsWith("- ")))
            line.Length.Should().BeLessThan(120, $"索引行太长：{line}");
    }

    [Fact]
    public async Task Finder_EmptyQuery_GivesCategoryOverview()
    {
        var finder = AgentFactoryTools.GetToolFinder(FakePool);

        var result = (await finder.InvokeAsync(new AIFunctionArguments(
            new Dictionary<string, object?> { ["query"] = "" })))!.ToString();

        result.Should().Contain("按类别概览");
        result.Should().Contain("RequestTools");
    }

    [Fact]
    public async Task Finder_NoMatch_SaysSoInsteadOfInventing()
    {
        var finder = AgentFactoryTools.GetToolFinder(FakePool);

        var result = (await finder.InvokeAsync(new AIFunctionArguments(
            new Dictionary<string, object?> { ["query"] = "量子计算" })))!.ToString();

        result.Should().Contain("没有匹配");
        result.Should().Contain("不要手写脚本硬凑");
    }

    [Fact]
    public void SplitRequestedNames_HandlesSeparatorsAndDropsShortNoise()
    {
        var names = AgentFactoryTools.SplitRequestedNames("加载 AwvsQuery, FindTools、BrowserSnapshot");

        names.Should().Contain("AwvsQuery");
        names.Should().Contain("FindTools");
        names.Should().Contain("BrowserSnapshot");

        // 2 字符以内几乎都是中文虚词（加载/请/的），当工具名去比对只会浪费一轮
        AgentFactoryTools.SplitRequestedNames("请 加载 的 了").Should().BeEmpty();
    }

    [Fact]
    public void RequestTools_SupportsNameFirstLoading()
    {
        // 静态契约：名字优先于类别。反过来（先类别）会让"安全扫描"这类类别把同名意图吃掉。
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));

        code.Should().Contain("SplitRequestedNames(description)");
        code.Should().Contain("已按名称加载");
        code.Should().Contain("FindTools");
    }

    [Fact]
    public void FindTools_IsAlwaysOn()
    {
        // 最需要它的那一轮，恰好是路由没命中、模型不知道该要什么的时候 —— 必须常驻。
        ToolRoutingCatalog.AlwaysOn.Should().Contain("FindTools");
    }

    // ── 卸载（DropTools）──────────────────────────────────────────────────

    [Fact]
    public void Deactivate_RemovesFromActivatedAndHistory()
    {
        // 路由状态是卸载的**真源**：只从 Options.Tools 里摘掉不够 ——
        // 下一轮 Route() 会按 _activated/_mounted 把它重新挂回来，等于没卸。
        var state = new Agent.Middlewares.ToolRoutingState();
        state.SetAllTools([AIFunctionFactory.Create((string s) => "ok", "AwvsControl", "AWVS 写操作")]);

        state.Activate(["AwvsControl"]);
        state.MountedNamesFor("你好").Should().Contain("AwvsControl", "RequestTools 加载后应一直可用");

        state.Deactivate(["AwvsControl"]);
        state.MountedNamesFor("你好").Should().NotContain("AwvsControl", "卸载后不该再随行携带");

        // 但"明确提到这一类"仍会挂回来 —— 卸载不是黑名单
        state.MountedNamesFor("用 awvs 扫一下").Should().Contain("AwvsControl");
    }

    [Fact]
    public void Deactivate_IsIdempotentAndToleratesUnknownNames()
    {
        var state = new Agent.Middlewares.ToolRoutingState();

        var act = () =>
        {
            state.Deactivate(["完全不存在的工具", "另一个", ""]);
            state.Deactivate(["完全不存在的工具"]);   // 再来一次：幂等
            state.Deactivate(null!);                  // 空集合也不该炸
        };

        act.Should().NotThrow("卸载一个不存在的名字、或重复卸载，都不该影响正在跑的对话");
    }

    [Fact]
    public void DropTools_IsRegisteredAndWiredToRouter()
    {
        var factory = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

        factory.Should().Contain("AgentFactoryTools.GetToolDropper(() => requestPool, toolRouting.Deactivate)",
            "卸载必须回写路由器状态，否则下一轮又被挂回来");
    }

    [Fact]
    public void DropTools_ProtectsAlwaysOnAndIsItselfAlwaysOn()
    {
        ToolRoutingCatalog.AlwaysOn.Should().Contain("DropTools");

        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "AgentFactoryTools.cs"));

        // 常驻核心是自救通道：卸掉 FindTools/RequestTools/日志，模型再也拿不回来
        code.Should().Contain("ToolRoutingCatalog.AlwaysOn.Contains(name");
        code.Should().Contain("常驻核心不能卸载");
    }

    // ── 「当前有哪些工具」必须读真实挂载集 ──────────────────────────────

    [Fact]
    public void ActiveToolsList_ReadsMountedSet_NotJustTheWhitelist()
    {
        // 旧实现只读"面板勾选清单"，而真实挂载还受意图路由/任务级回收/LRU/白名单外直接 Add 影响。
        // 三者对不上时，模型照清单去调一个本轮没挂的工具，拿回"不存在"这种误导。
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"));

        code.Should().Contain("FunctionInvokingChatClient.CurrentContext?.Options?.Tools");
        code.Should().Contain("本轮实际挂载");
        code.Should().Contain("FindTools", "清单末尾必须指路：还能用什么、怎么加载/卸载");

        // 旧的"存在但未启用"提醒不能丢：模型答"没有这个功能"的事故，多数是设了没勾。
        // ★ 2026-11-29：11-21 把基准从"面板勾选"改成"本轮实际挂载"后，文案也改成
        //   "存在但本轮没挂载"（语义更准）；按新文案断言，不删这条约束。
        code.Should().Contain("DeclaredButNotEnabled");
        code.Should().Contain("存在但本轮没挂载");
    }

    [Fact]
    public void FormattedToolsList_IsGone()
    {
        // 它是"静态声明清单"：只扫 static 方法（漏掉 Playwright/Generation/桥接等实例类），
        // 还把从未注册的方法也列进去 —— 与真实可用集不符，留着比没有更误导。
        File.Exists(Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"))
            .Should().BeTrue();

        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Tools", "BuiltinTools.cs"));
        code.Should().NotContain("GetFormattedToolsList");

        // /tools 命令必须走权威实现
        var panel = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "ChatModule", "ViewModels", "ChatPanelViewModel.cs"));
        panel.Should().Contain("\"/tools\" => BuiltinTools.GetActiveToolsList()");
    }
}
