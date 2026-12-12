using Agent.Tools;
using Core.Models;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace StudioTest;

/// <summary>
/// `/skills` 与 `/mcp` 的输出（2026-11-19 重写）。
///
/// <para>这类"清单"最容易出的问题不是崩溃，而是**把"未知"说成"没有"**：
/// 服务没启用时渲染成"已停止"，服务器停着时渲染成"包含 0 个工具"——
/// 用户据此去排查"为什么服务器没起来"，而真实原因是功能压根没启用。
/// 这些断言盯的就是陈述与事实一致。</para>
/// </summary>
public class ToolListFormattingTests
{
    private static SkillModel Skill(string name, string impl, bool enabled = true, string toolName = "")
        => new()
        {
            Id = name,
            Name = name,
            ImplementationType = impl,
            Description = $"{name} 的说明",
            IsEnabled = enabled,
            ToolDefinition = string.IsNullOrEmpty(toolName)
                ? null
                : JObject.Parse("{\"function\":{\"name\":\"" + toolName + "\",\"description\":\"d\"}}"),
        };

    private static SkillModel McpServer(string name, string command = "npx", string url = "", bool enabled = true)
        => new()
        {
            Id = name,
            Name = name,
            ImplementationType = "MCP",
            IsEnabled = enabled,
            McpServer = new McpServerConfig
            {
                Transport = string.IsNullOrEmpty(url) ? "stdio" : "sse",
                Command = command,
                Args = ["-y", "server"],
                Url = url,
            },
        };

    // ── /skills ──────────────────────────────────────────────────────────

    [Fact]
    public void Skills_MarksKnowledgeVsExecutable()
    {
        var text = BuiltinTools.FormatSkillsList(
        [
            Skill("画图", "SCRIPT", toolName: "DrawDiagram"),
            Skill("编码规范", "MARKDOWN"),          // 知识型：只注入提示
            Skill("停用的", "SCRIPT", enabled: false),
        ], hasWorkspace: true);

        text.Should().Contain("知识型");
        text.Should().Contain("工具：DrawDiagram");
        text.Should().Contain("已禁用");
        text.Should().NotContain("[MCP]", "MCP 服务器属于 /mcp 的范畴，不混进技能清单");
    }

    [Fact]
    public void Skills_WarnsWhenNoWorkspace()
    {
        var text = BuiltinTools.FormatSkillsList([Skill("a", "SCRIPT")], hasWorkspace: false);
        text.Should().Contain("没有选中工作区", "没工作区时技能不会加载，别让用户拿'已启用'去追工具");
    }

    [Fact]
    public void Skills_EmptyIsStatedPlainly()
    {
        BuiltinTools.FormatSkillsList([], true).Should().Contain("未配置任何动态技能");
        BuiltinTools.FormatSkillsList(null, true).Should().Contain("未配置任何动态技能");
    }

    // ── /mcp ────────────────────────────────────────────────────────────

    [Fact]
    public void Mcp_ServiceNotReady_IsNotReportedAsStopped()
    {
        // 关键：服务没启用 ≠ 服务器已停止。旧实现两者都渲染成 "○ 已停止"。
        var text = BuiltinTools.FormatMcpList(
            [McpServer("github")], serviceReady: false, isRunning: null, toolCount: null);

        text.Should().Contain("MCP 服务未就绪");
        text.Should().Contain("状态未知");
        text.Should().NotContain("○ 已停止");
    }

    [Fact]
    public void Mcp_StoppedServer_SaysToolCountUnknown()
    {
        var text = BuiltinTools.FormatMcpList(
            [McpServer("github")], serviceReady: true, isRunning: _ => false, toolCount: _ => 0);

        text.Should().Contain("未启动，工具数未知");
        text.Should().NotContain("0 个工具", "0 是'未知'被说成了'没有'");
    }

    [Fact]
    public void Mcp_RunningServer_ShowsCountAndEndpoint()
    {
        var text = BuiltinTools.FormatMcpList(
            [McpServer("github", command: "npx")], serviceReady: true, isRunning: _ => true, toolCount: _ => 7);

        text.Should().Contain("运行中");
        text.Should().Contain("7 个工具");
        text.Should().Contain("stdio");
        text.Should().Contain("npx");
    }

    [Fact]
    public void Mcp_SseServer_ShowsUrl()
    {
        var text = BuiltinTools.FormatMcpList(
            [McpServer("remote", url: "http://192.168.1.9:5005/sse")],
            serviceReady: true, isRunning: _ => true, toolCount: _ => 3);

        text.Should().Contain("sse");
        text.Should().Contain("http://192.168.1.9:5005/sse", "远端服务器要显示地址，不是空的命令");
    }

    [Fact]
    public void Mcp_DisabledServer_IsMarked()
    {
        var text = BuiltinTools.FormatMcpList(
            [McpServer("old", enabled: false)], serviceReady: true, isRunning: _ => false, toolCount: _ => 0);

        text.Should().Contain("未启用");
    }

    [Fact]
    public void Mcp_EmptyIsStatedPlainly()
    {
        BuiltinTools.FormatMcpList([], true, null, null).Should().Contain("未配置任何 MCP 服务器");
    }
}
