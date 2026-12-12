using Agent.Tools;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 商业扫描器（AWVS / AppScan）的接线契约（2026-11-19）。
///
/// <para><b>两轮教训都写在这里</b>：</para>
/// <list type="number">
/// <item>第一轮：<c>SecurityScanTools</c> 里 AWVS 18 个方法、AppScan 5 个，全是真实现，
/// 但**一个都没注册** —— 用户问"扫一下这个网站"时模型手里没有工具（实现了但拿不到）。</item>
/// <item>第二轮：按方法逐个挂成 12 个工具后，**schema 约 2k token**，用户直接反馈
/// "安全扫描工具占用 token 太多"。现在收成 4 个调度器（读 2 免审批 / 写 2 审批），
/// 并**单独成组**：泛泛说"扫一下漏洞"不会把它们拖出来。</item>
/// </list>
/// </summary>
public class SecurityToolWiringTests
{
    private static string Factory => File.ReadAllText(
        Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

    [Theory]
    [InlineData("AwvsQuery")]
    [InlineData("AwvsControl")]
    [InlineData("AppScanQuery")]
    [InlineData("AppScanControl")]
    public void AgentFactory_RegistersScannerEntry(string tool)
    {
        Factory.Should().Contain($"scanners.{tool}", $"{tool} 必须在装配处注册，否则模型拿不到");
    }

    [Fact]
    public void NoPerMethodExplosion()
    {
        // 反向判据：不许再出现"每个方法一个工具"。12 个工具 ≈ 2k token，这就是被反馈的问题。
        Factory.Should().NotContain("securityTools.GetAwvsConnectionStatus");
        Factory.Should().NotContain("securityTools.StartAwvsScan");
        Factory.Should().NotContain("securityTools.StartAppScan");
    }

    [Fact]
    public void WriteEntries_AreApproved_QueryEntriesAreNot()
    {
        Factory.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(scanners.AwvsControl))");
        Factory.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(scanners.AppScanControl))");

        // 读的两个必须免审批（否则查一次进度弹一次窗，用户会把审批整体关掉）
        Factory.Should().Contain("tools.Add(AIFunctionFactory.Create(scanners.AwvsQuery))");
        Factory.Should().Contain("tools.Add(AIFunctionFactory.Create(scanners.AppScanQuery))");
    }

    [Fact]
    public void Scanners_HaveTheirOwnIntentGroup()
    {
        // 关键：产品名单独成组。放回「安全扫描」组里，用户随口"扫一下漏洞"就会带上它们。
        var known = ToolRoutingCatalog.AllKnownNames();
        foreach (var name in new[] { "AwvsQuery", "AwvsControl", "AppScanQuery", "AppScanControl" })
            known.Should().Contain(name);

        ToolRoutingCatalog.MatchGroups("用 awvs 扫一下这个站点").Should()
            .Contain(IntentLexicon.RouteBusinessScanner);

        // 泛泛的"扫一下这台主机的漏洞"只命中安全扫描组，不该把商业扫描器一起挂上
        ToolRoutingCatalog.MatchGroups("扫一下这台主机的漏洞").Should()
            .NotContain(IntentLexicon.RouteBusinessScanner);
    }

    [Fact]
    public void WriteEntries_AreRegisteredForRetryGuard()
    {
        var cache = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Middlewares", "ReadOnlyCallCache.cs"));

        cache.Should().Contain("\"AwvsControl\"");
        cache.Should().Contain("\"AppScanControl\"");
    }

    [Fact]
    public void Dispatchers_CoverDocumentedActions()
    {
        // action 分派是这套设计的核心：漏一个分支，那个动作就从"少了 12 个工具"变成"静默不可用"。
        var code = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Tools", "Services", "BusinessScannerTools.cs"));

        foreach (var action in new[] { "status", "list", "progress", "report", "connect", "start", "stop", "policies" })
            code.Should().Contain($"case \"{action}\"", $"{action} 必须有分派分支");
    }

    [Fact]
    public void WriteToolNames_MatchDispatcherNames()
    {
        BusinessScannerTools.WriteToolNames.Should().BeEquivalentTo(new[] { "AwvsControl", "AppScanControl" });
    }

    [Fact]
    public void ScannerTools_AreEphemeral_NotCarriedEveryTurn()
    {
        // 用户实测反馈："安全扫描工具占用 token 太多，不能每轮都挂"。
        // 单调挂载会把"问过一次的工具"一直背着 —— 扫描器属于"问一次跑一次"，
        // 必须用完即弃：本轮挂，下一轮不再自动带。
        ToolRoutingCatalog.EphemeralNames.Should().Contain(new[]
        {
            "AwvsQuery", "AwvsControl", "AppScanQuery", "AppScanControl",
        });

        var routing = File.ReadAllText(
            Path.Combine(TestRepo.Root(), "src", "Agent", "Middlewares", "ToolRouting.cs"));
        routing.Should().Contain("ToolRoutingCatalog.EphemeralNames.Contains(name)");
    }

    [Fact]
    public void EphemeralGroups_AreRealGroups()
    {
        // 组名写错 = 静默失效（EphemeralNames 为空，扫描器又变成每轮都挂）。
        foreach (var g in ToolRoutingCatalog.EphemeralGroups)
        {
            ToolRoutingCatalog.Groups.Should().ContainKey(g);
            ToolRoutingCatalog.Keywords.Should().ContainKey(g);
        }
    }
}
