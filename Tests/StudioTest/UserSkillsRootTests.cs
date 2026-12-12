using System.IO;
using System.Text;
using Agent.Providers;
using Core.Helpers;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Newtonsoft.Json;
using Prism.Events;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 用户级技能根 <c>&lt;数据根&gt;\skills</c>（2026-12-07）。
///
/// <para>三棵根：工作区 overlay（项目）→ 用户级（个人）→ 发行库（内置）。盯四件事：</para>
/// <list type="number">
/// <item>用户级根真的被 <c>GetSkills</c> / <c>SkillLibrary.ResolveRoots</c> 扫到（不选工作区也算）；</item>
/// <item>同名时工作区压住用户级、用户级压住内置；</item>
/// <item>发行库仍只认"技能包目录"，顶层散放的 json/md 不被当成内置技能；</item>
/// <item>数据根迁移白名单认 <c>skills</c>（否则升级后个人技能凭空消失）。</item>
/// </list>
/// </summary>
[Collection("AppDataRoot")]
public class UserSkillsRootTests
{
    private static string NewRoot(string tag)
        => Path.Combine(Path.GetTempPath(), $"ts-userskills-{tag}-{Guid.NewGuid().ToString("N")[..8]}");

    private static void SkillMd(string dir, string name, string desc = "描述")
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"),
            $"---\nname: {name}\ndescription: {desc}\n---\n\n正文\n", new UTF8Encoding(false));
    }

    private static StorageService NewStorage(string root)
    {
        Directory.CreateDirectory(root);
        var config = Path.Combine(root, "config.json");
        if (!File.Exists(config)) File.WriteAllText(config, "{}");
        return new StorageService(new Lazy<IDocumentService>(() => null!), new EventAggregator());
    }

    [Fact]
    public void UserRoot_IsUnderDataRoot_AndNamedSkills()
    {
        var original = DataRoot.Override;
        var root = NewRoot("path");
        try
        {
            DataRoot.Override = root;
            SkillPaths.UserRoot.Should().Be(Path.Combine(Path.GetFullPath(root), "skills"),
                "默认落点必须是 %USERPROFILE%\\TestStudio\\skills（跟数据根，不另算一份）");
            SkillPaths.UserFolderName.Should().Be("skills");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void ResolveRoots_IncludesUserRoot_BetweenWorkspaceAndRelease()
    {
        var original = DataRoot.Override;
        var root = NewRoot("roots");
        try
        {
            DataRoot.Override = root;
            var storage = NewStorage(root);

            SkillMd(Path.Combine(SkillPaths.UserRoot, "personal"), "personal");

            var roots = SkillLibrary.ResolveRoots(storage);
            roots.Should().Contain(SkillPaths.UserRoot);
            roots[^1].Should().Be(
                Path.GetFullPath(SkillPaths.ReleaseRoot).TrimEnd(Path.DirectorySeparatorChar),
                "用户级必须排在内置之前（同名时压住内置）");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void GetSkills_SeesUserRoot_EvenWithoutWorkspace()
    {
        var original = DataRoot.Override;
        var root = NewRoot("getskills");
        try
        {
            DataRoot.Override = root;
            var storage = NewStorage(root);
            storage.CurrentWorkspace.Should().BeNull("夹具故意不建工作区");

            // 一个包目录 + 一个顶层 MCP json（`mcp add --scope user` 写的就是这个形态）
            SkillMd(Path.Combine(SkillPaths.UserRoot, "personal-skill"), "personal-skill");
            File.WriteAllText(Path.Combine(SkillPaths.UserRoot, "mcp-tool.json"),
                JsonConvert.SerializeObject(new SkillModel
                {
                    Id = "mcp-tool",
                    Name = "mcp-tool",
                    ImplementationType = "MCP",
                    McpServer = new McpServerConfig { Transport = "stdio", Command = "npx", Args = new[] { "-y", "x" } },
                }), new UTF8Encoding(false));

            var skills = storage.GetSkills();
            skills.Should().Contain(s => s.Id == "personal-skill");
            skills.Should().Contain(s => s.Id == "mcp-tool");
            skills.First(s => s.Id == "mcp-tool").McpServer!.Command.Should().Be("npx");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void WorkspaceOverlay_StillWinsOverUserRoot()
    {
        var original = DataRoot.Override;
        var root = NewRoot("priority");
        try
        {
            DataRoot.Override = root;
            Directory.CreateDirectory(Path.Combine(root, "Workspaces", "ws1"));
            File.WriteAllText(Path.Combine(root, "config.json"),
                """{"currentWorkspaceName":"ws1","workspaces":{"ws1":{"name":"ws1","description":""}}}""");

            var storage = NewStorage(root);
            var overlay = storage.GetFolder("", "", Core.Enums.FolderCategory.SkillTemplates);

            SkillMd(Path.Combine(SkillPaths.UserRoot, "dup"), "dup", "个人那份");
            SkillMd(Path.Combine(overlay, "dup"), "dup", "工作区那份");

            var skills = storage.GetSkills();
            skills.Count(s => s.Id == "dup").Should().Be(1, "同名只出一条");
            skills.First(s => s.Id == "dup").Description.Should().Be("工作区那份",
                "工作区（项目）压住个人级");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void DataRootWhitelist_KnowsSkillsDirectory()
    {
        DataRootMigration.KnownUserDataEntries
            .Should().Contain("skills", "漏进白名单 = 升级后个人技能凭空消失，且不报错");
    }

    [Fact]
    public void DeleteSkill_RemovesEffectiveCopy_ThenFallsBack()
    {
        var original = DataRoot.Override;
        var root = NewRoot("delete");
        try
        {
            DataRoot.Override = root;
            Directory.CreateDirectory(Path.Combine(root, "Workspaces", "ws1"));
            File.WriteAllText(Path.Combine(root, "config.json"),
                """{"currentWorkspaceName":"ws1","workspaces":{"ws1":{"name":"ws1","description":""}}}""");

            var storage = NewStorage(root);
            var overlay = storage.GetFolder("", "", Core.Enums.FolderCategory.SkillTemplates);
            Directory.CreateDirectory(SkillPaths.UserRoot);

            // 用 JSON 形态（DeleteSkill/GetSkill 管的就是顶层 json；目录型技能包是安装/卸载另一条路）
            void JsonSkill(string dir, string desc)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "dup.json"),
                    JsonConvert.SerializeObject(new SkillModel
                    { Id = "dup", Name = "dup", Description = desc, ImplementationType = "MARKDOWN", Content = desc }));
            }
            JsonSkill(SkillPaths.UserRoot, "个人那份");
            JsonSkill(overlay, "工作区那份");

            storage.DeleteSkill("dup");
            File.Exists(Path.Combine(overlay, "dup.json")).Should().BeFalse("先删生效的工作区那份");
            File.Exists(Path.Combine(SkillPaths.UserRoot, "dup.json")).Should().BeTrue(
                "个人那份不能被连带删掉（只改这个工作区的设置）");

            storage.GetSkills().First(s => s.Id == "dup").Description.Should().Be("个人那份",
                "删掉工作区副本后自动回落到个人级");

            storage.DeleteSkill("dup");
            File.Exists(Path.Combine(SkillPaths.UserRoot, "dup.json")).Should().BeFalse(
                "个人那份是唯一副本时，删除要真的删掉（否则点了没反应）");
        }
        finally { DataRoot.Override = original; }
    }

    [Fact]
    public void SaveSkill_KeepsPersonalSkillInUserRoot()
    {
        var original = DataRoot.Override;
        var root = NewRoot("save");
        try
        {
            DataRoot.Override = root;
            Directory.CreateDirectory(Path.Combine(root, "Workspaces", "ws1"));
            File.WriteAllText(Path.Combine(root, "config.json"),
                """{"currentWorkspaceName":"ws1","workspaces":{"ws1":{"name":"ws1","description":""}}}""");

            var storage = NewStorage(root);
            Directory.CreateDirectory(SkillPaths.UserRoot);
            var personal = Path.Combine(SkillPaths.UserRoot, "pixelwise.json");
            File.WriteAllText(personal,
                JsonConvert.SerializeObject(new SkillModel
                {
                    Id = "pixelwise",
                    Name = "pixelwise",
                    ImplementationType = "MCP",
                    FilePath = personal,
                    McpServer = new McpServerConfig { Transport = "stdio", Command = "npx" },
                }));

            var skill = storage.GetSkills().First(s => s.Id == "pixelwise");
            skill.Description = "改过的描述";
            storage.SaveSkill(skill);

            JsonConvert.DeserializeObject<SkillModel>(File.ReadAllText(personal))!
                .Description.Should().Be("改过的描述", "改个人技能必须写回个人根");

            var wsCopy = Path.Combine(storage.GetFolder("", "", Core.Enums.FolderCategory.SkillTemplates),
                "pixelwise.json");
            File.Exists(wsCopy).Should().BeFalse(
                "不能在改个人技能时静默落一份工作区副本（换工作区会发现改动没了）");
        }
        finally { DataRoot.Override = original; }
    }
}
