using Agent.Services;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 浏览器协同（2026-11-19）：聊天 Agent 直接操作内置浏览器。
///
/// <para>这里只验**装配契约**（名字、读写分档、开关、审批包装），不真连浏览器：
/// 连 CDP 需要产品开着，属于手动验证；而"写操作没包审批"这类错误，
/// 真跑时也看不出来（用户配置是绕过审批），只能靠静态断言守住。</para>
/// </summary>
public class BrowserCoDriveTests
{
    [Fact]
    public void AsFunctions_ExposesTheWholeSet()
    {
        var tools = new BrowserCoDriveTools(new BrowserCoDriveSession()).AsFunctions().ToList();

        tools.Should().HaveCount(11);
        tools.Select(t => t.Name).Should().BeEquivalentTo(new[]
        {
            // ★ 2026-12-06：BrowserClick 是统一点击入口（自动识别 文字/编号/选择器），
            //   BrowserSelect 是下拉框入口（el-select / 原生 select）。
            //   BrowserClickText / BrowserClickIndex 仍保留，可 RequestTools 加载。
            "BrowserPages", "BrowserSnapshot", "BrowserReadText", "BrowserScreenshot", "BrowserSwitchFrame",
            "BrowserOpen", "BrowserClick", "BrowserClickText", "BrowserClickIndex", "BrowserType",
            "BrowserSelect",
        });
    }

    [Fact]
    public void WriteTools_AreAllActuallyExposed()
    {
        // 判据表与实现必须一一对应：写了名字却没有对应方法（或没进 ExposedNames）
        // 会让"包审批"静默失效 —— 那个工具就变成免审批的写操作。
        var exposed = new BrowserCoDriveTools(new BrowserCoDriveSession())
            .AsFunctions().Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        BrowserCoDriveTools.WriteToolNames.Should().BeSubsetOf(exposed);
        BrowserCoDriveTools.WriteToolNames.Should().HaveCount(6,
            "BrowserOpen / BrowserClick / BrowserClickText / BrowserClickIndex / BrowserType / BrowserSelect 都是写操作");
    }

    [Fact]
    public void ReadTools_AreNotMarkedAsWrites()
    {
        BrowserCoDriveTools.WriteToolNames.Should().NotContain(new[]
        {
            "BrowserPages", "BrowserSnapshot", "BrowserReadText", "BrowserScreenshot", "BrowserSwitchFrame",
        });
    }

    [Fact]
    public void Factory_MountsCoDriveAndWrapsWritesWithApproval()
    {
        // 静态契约：装配处必须①按开关判断②写操作包 ApprovalRequiredAIFunction。
        // 这条是"用户正在看的那个窗口"的唯一保险 —— 少了它，模型可以直接点。
        string root = TestRepo.Root();
        var code = File.ReadAllText(Path.Combine(root, "src", "Agent", "Services", "AgentFactory.cs"));

        code.Should().Contain("BrowserCoDrivePolicy.IsEnabled");
        code.Should().Contain("new BrowserCoDriveTools(");
        code.Should().Contain("BrowserCoDriveTools.WriteToolNames.Contains(fn.Name)");
        code.Should().Contain("new ApprovalRequiredAIFunction(fn)");
    }

    [Fact]
    public void Policy_DefaultsToOn_AndCanBeTurnedOff()
    {
        BrowserCoDrivePolicy.OverrideForTests = null;
        try
        {
            // 没有覆盖时读文件；文件不存在＝默认开（这是"方便"功能，不该因为缺少配置文件就消失）
            if (!File.Exists(BrowserCoDrivePolicy.ConfigPath))
                BrowserCoDrivePolicy.IsEnabled.Should().BeTrue();

            BrowserCoDrivePolicy.OverrideForTests = false;
            BrowserCoDrivePolicy.IsEnabled.Should().BeFalse();

            BrowserCoDrivePolicy.OverrideForTests = true;
            BrowserCoDrivePolicy.IsEnabled.Should().BeTrue();
        }
        finally
        {
            BrowserCoDrivePolicy.OverrideForTests = null;
        }
    }

    [Fact]
    public void Catalog_KnowsEveryCoDriveTool()
    {
        // 路由目录漏收录 ⇒ 这 9 个工具会「不认识 ⇒ 每轮常挂」，把 28 个名额挤掉。
        var known = ToolRoutingCatalog.AllKnownNames();

        foreach (var name in BrowserCoDriveTools.WriteToolNames
                     .Concat(new[] { "BrowserPages", "BrowserSnapshot", "BrowserReadText", "BrowserScreenshot", "BrowserSwitchFrame" }))
        {
            known.Should().Contain(name, $"{name} 必须归到「浏览器协同」组，否则会常挂");
        }
    }
}
