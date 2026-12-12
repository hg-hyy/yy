using System.IO;
using System.Text;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace StudioTest;

/// <summary>
/// <c>mcp add</c> 命令行（2026-12-07，对齐 <c>claude mcp add</c>）。
///
/// <para>这套测试盯的是"命令行装的和界面装的必须是同一份东西"：落盘必须是
/// <see cref="SkillModel"/>(ImplementationType=MCP) 的 JSON，路径必须在
/// <c>GetSkills</c> 扫得到的根里，且 <c>mcp_state.json</c> 被置为「应启动」——
/// 少了状态这一笔，重启后服务器不会起来，用户看到的是"装了没反应"。</para>
/// </summary>
[Collection("AppDataRoot")]
public class McpCliTests
{
    private static string NewRoot(string tag)
        => Path.Combine(Path.GetTempPath(), $"ts-mcpcli-{tag}-{Guid.NewGuid().ToString("N")[..8]}");

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = McpCli.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private static SkillModel? LoadUserSkill(string name)
    {
        var file = Path.Combine(SkillPaths.UserRoot, name + ".json");
        if (!File.Exists(file)) return null;
        return JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(file));
    }

    [Fact]
    public void Add_Stdio_WritesSkillModel_AndMarksState()
    {
        var original = DataRoot.Override;
        var root = NewRoot("stdio");
        try
        {
            DataRoot.Override = root;

            var (code, output, error) = Run("add", "pixelwise", "--", "npx", "-y", "pixelwise", "mcp");

            code.Should().Be(0, error);
            output.Should().Contain("pixelwise");

            var skill = LoadUserSkill("pixelwise");
            skill.Should().NotBeNull("默认 scope=user 应写进 <数据根>\\skills");
            skill!.ImplementationType.Should().Be("MCP");
            skill.Name.Should().Be("pixelwise");
            skill.IsEnabled.Should().BeTrue();
            skill.McpServer!.Transport.Should().Be("stdio");
            skill.McpServer.Command.Should().Be("npx");
            skill.McpServer.Args.Should().Equal("-y", "pixelwise", "mcp");

            var state = File.ReadAllText(Path.Combine(root, "mcp_state.json"));
            JsonConvert.DeserializeObject<Dictionary<string, bool>>(state)!
                .Should().ContainKey("pixelwise").WhoseValue.Should().BeTrue(
                    "★ 不写这条 = 重启后按默认 false 跳过启动，表现为「装了没反应」");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Add_Sse_StoresUrlAndHeaders()
    {
        var original = DataRoot.Override;
        var root = NewRoot("sse");
        try
        {
            DataRoot.Override = root;

            var (code, _, error) = Run("add", "web-search",
                "--transport", "sse", "--url", "http://127.0.0.1:8080/sse",
                "-H", "Authorization: Bearer abc");

            code.Should().Be(0, error);
            var skill = LoadUserSkill("web-search")!;
            skill.McpServer!.Transport.Should().Be("sse");
            skill.McpServer.Url.Should().Be("http://127.0.0.1:8080/sse");
            skill.McpServer.Headers.Should().ContainKey("Authorization");
            skill.McpServer.Headers!["Authorization"].Should().Be("Bearer abc");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Add_Env_IsStored()
    {
        var original = DataRoot.Override;
        var root = NewRoot("env");
        try
        {
            DataRoot.Override = root;

            var (code, _, error) = Run("add", "fs", "-e", "ROOT=D:\\data", "--", "npx", "-y", "server-fs");
            code.Should().Be(0, error);

            var skill = LoadUserSkill("fs")!;
            skill.McpServer!.Env!["ROOT"].Should().Be("D:\\data");
            skill.McpServer.Args.Should().Equal("-y", "server-fs");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Add_ProjectScope_WritesIntoWorkspaceSkillTemplates()
    {
        var original = DataRoot.Override;
        var root = NewRoot("project");
        try
        {
            DataRoot.Override = root;
            Directory.CreateDirectory(Path.Combine(root, "Workspaces", "ws1"));
            File.WriteAllText(Path.Combine(root, "config.json"),
                """{"currentWorkspaceName":"ws1","workspaces":{"ws1":{"name":"ws1","description":""}}}""");

            var (code, _, error) = Run("add", "proj-tool", "--scope", "project", "--", "npx", "-y", "foo");
            code.Should().Be(0, error);

            var expected = Path.Combine(root, "Workspaces", "ws1", "Templates", "SkillTemplates", "proj-tool.json");
            File.Exists(expected).Should().BeTrue("project scope = 工作区 Templates\\SkillTemplates");
            LoadUserSkill("proj-tool").Should().BeNull("project scope 不应写进个人级目录");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Add_ProjectScope_WithoutWorkspace_Fails_WithActionableMessage()
    {
        var original = DataRoot.Override;
        var root = NewRoot("nows");
        try
        {
            DataRoot.Override = root;

            var (code, _, error) = Run("add", "x", "--scope", "project", "--", "npx", "-y", "foo");
            code.Should().Be(1);
            error.Should().Contain("工作区", "必须说清「先打开工作区 / 用 --workspace」，而不是一句 NotSupported");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void AddJson_ImportsStandardConfig()
    {
        var original = DataRoot.Override;
        var root = NewRoot("json");
        try
        {
            DataRoot.Override = root;

            var json = """{"command":"npx","args":["-y","pixelwise","mcp"],"env":{"TOKEN":"t1"}}""";
            var (code, _, error) = Run("add-json", "pixelwise", json);
            code.Should().Be(0, error);

            var skill = LoadUserSkill("pixelwise")!;
            skill.McpServer!.Args.Should().Equal("-y", "pixelwise", "mcp");
            skill.McpServer.Env!["TOKEN"].Should().Be("t1");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Add_RequiresNameAndCommand()
    {
        var original = DataRoot.Override;
        var root = NewRoot("usage");
        try
        {
            DataRoot.Override = root;
            Run("add").Code.Should().Be(2);
            Run("add", "only-name").Code.Should().Be(2, "stdio 服务器没有命令等于装了也起不来");
            Run("add", "--transport", "sse", "no-url").Code.Should().Be(2);
            Run("add", "./bad/name").Code.Should().Be(2, "名字带路径分隔符必须拒绝（防目录穿越）");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Remove_DeletesFileAndStateEntry()
    {
        var original = DataRoot.Override;
        var root = NewRoot("remove");
        try
        {
            DataRoot.Override = root;
            Run("add", "temp-tool", "--", "npx", "-y", "x").Code.Should().Be(0);

            var (code, output, error) = Run("remove", "temp-tool");
            code.Should().Be(0, error);
            output.Should().Contain("temp-tool");
            LoadUserSkill("temp-tool").Should().BeNull();

            var stateFile = Path.Combine(root, "mcp_state.json");
            if (File.Exists(stateFile))
                JsonConvert.DeserializeObject<Dictionary<string, bool>>(File.ReadAllText(stateFile))!
                    .Should().NotContainKey("temp-tool");

            Run("remove", "temp-tool").Code.Should().Be(1, "删不存在的东西要报错，不能假装成功");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void List_ShowsInstalledServers()
    {
        var original = DataRoot.Override;
        var root = NewRoot("list");
        try
        {
            DataRoot.Override = root;
            Run("add", "pixelwise", "--", "npx", "-y", "pixelwise", "mcp").Code.Should().Be(0);

            var (code, output, _) = Run("list");
            code.Should().Be(0);
            output.Should().Contain("pixelwise");
            output.Should().Contain("user");
            output.Should().Contain("npx -y pixelwise mcp");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void AddedSkill_IsVisibleInGetSkills()
    {
        var original = DataRoot.Override;
        var root = NewRoot("visible");
        try
        {
            DataRoot.Override = root;
            Run("add", "pixelwise", "--", "npx", "-y", "pixelwise", "mcp").Code.Should().Be(0);

            var storage = new Tools.Services.StorageService(
                new Lazy<Core.Interfaces.IDocumentService>(() => null!),
                new Prism.Events.EventAggregator());

            storage.GetSkills().Should().Contain(s => s.Id == "pixelwise",
                "命令行装完必须立刻出现在产品技能列表里（否则 AiManager 看不到、也改不了）");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void Help_ListsCoreUsage()
    {
        var (code, output, _) = Run("--help");
        code.Should().Be(0);
        output.Should().Contain("mcp add");
        output.Should().Contain("--transport");
        output.Should().Contain("--scope");
    }
}
