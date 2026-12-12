using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「不可逆」不吃 Auto 模式（2026-11-19）。
///
/// <para>Auto（绕过审批）的本意是"别再问我"，不是"什么都可以做"。
/// 但 AllToolsAutoApprovalRule 是**全量**放行，表达不了"除了删除/签入/点删除"，
/// 于是删一个 SOS 版本和读个文件享受同等待遇。这里把那条边界钉成断言。</para>
/// </summary>
public class IrreversibleToolsTests
{
    // ★★★ 2026-12-07（G3）：用例改成**现名**。
    //   SOS 在 2026-12-06 做了 22→8 合并，`SosDelete`/`SosRename`/`SosCheckInFile` 已不是工具名
    //   （只是 `SosModify(action:…)` 内部调的私有方法），`DeleteTestCase` 等更是早已没有对应工具。
    //   旧断言让这份名单看起来"还在生效"，实际一条都匹配不到 —— 这正是 G3 漏掉的那一半。
    //   现在由 `ToolRegistryConsistencyTests` 强制"表里的名字必须真实存在"。
    [Theory]
    [InlineData("SosCheckin", null)]
    [InlineData("SosUndoCheckout", null)]
    [InlineData("SosModify", """{"action":"delete"}""")]
    [InlineData("SosModify", """{"action":"rename"}""")]
    public void KnownDestructiveTools_AreIrreversible(string tool, string? args)
    {
        ToolAccessPolicy.IsIrreversible(tool, args).Should().BeTrue();
    }

    [Theory]
    [InlineData("SosModify", """{"action":"delete"}""", true)]   // 删版本（合并后的入口）
    [InlineData("SosModify", """{"action":"add-label"}""", false)] // 同一工具的打标签不该被拦
    [InlineData("BrowserClickText", """{"text":"删除"}""", true)]
    [InlineData("BrowserClickText", """{"text":"导出报表"}""", true)]
    [InlineData("BrowserClickText", """{"text":"签入"}""", true)]
    [InlineData("BrowserClickText", """{"text":"查询"}""", false)]      // 普通查询不该被拦
    [InlineData("BrowserClickText", """{"text":"新建"}""", false)]
    [InlineData("BrowserSnapshot", """{"contains":"删除"}""", false)]   // 只是"看"，不看内容
    [InlineData("ReadFile", """{"path":"a.txt"}""", false)]
    public void IsIrreversible_IsNarrowButFailsClosed(string tool, string? args, bool expected)
    {
        ToolAccessPolicy.IsIrreversible(tool, args).Should().Be(expected);
    }

    [Fact]
    public void Factory_ReplacesAllToolsRuleWithIrreversibleAwareOne()
    {
        // 静态契约：Auto 分支必须挂自定义规则；否则"删版本"会被静默放行。
        // （旧判据查 AllToolsAutoApprovalRule 字面量 —— 它已不再用于聊天链。）
        var code = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

        code.Should().Contain("IrreversibleAwareAutoApproval");
        code.Should().Contain("ToolAccessPolicy.IsIrreversible");

        int autoBranch = code.IndexOf("? [IrreversibleAwareAutoApproval]", StringComparison.Ordinal);
        autoBranch.Should().BeGreaterThan(-1, "Auto 分支必须换成带「不可逆除外」的规则");
    }

    [Fact]
    public void HostTools_AreAddedAfterWhitelistWithApproval()
    {
        // 新主机/监控工具写的是凭据与监控清单：必须①绕过白名单（否则永远拿不到）
        // ②包审批。两条都不是编译期能发现的错。
        var code = File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"));

        code.Should().Contain("RemoteHostTools.RemoteHostAdd");
        code.Should().Contain("RemoteHostTools.MonitorAddTarget");
        code.Should().Contain("new ApprovalRequiredAIFunction(AIFunctionFactory.Create(Agent.Tools.RemoteHostTools.RemoteHostAdd))");
    }

    [Fact]
    public void HostTools_AreInRoutingCatalog()
    {
        // 目录不认识 ⇒ 每轮常挂（两个大 schema 挤 28 个名额）
        var known = ToolRoutingCatalog.AllKnownNames();
        known.Should().Contain("RemoteHostAdd");
        known.Should().Contain("MonitorAddTarget");
    }
}
