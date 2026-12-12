// ─────────────────────────────────────────────────────────────────────────────
// ProjectWorkspaceLayoutTests —— 「每项目独立文件夹」持久化模型回归
//
// 用户需求（2026-10-18）：每个项目必须单独文件夹，不能共用一个 workspace；
// 生成一个和项目同名的 json（状态文件：isClosed/isExpanded/lastOpened）。
//
// 磁盘布局（<exe>/ElectricalProjects/）：
//   <项目名>/<项目名>.elecproj   工程数据（唯一权威）
//   <项目名>/<项目名>.json       工程状态
//   _templates/                 内置演示模板缓存（扫描跳过）
//   _closed/<项目名>/           已关闭普通项目归档（扫描跳过）
// 旧版 workspace.json 首次启动自动迁移并备份为 .migrated.bak。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text.Json;
using Core.Models;
using ElectricalModule.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

[Collection("ElectricalPersistence")]
public class ProjectWorkspaceLayoutTests : IDisposable
{
    private static string WsDir => ProjectWorkspaceService.WorkspaceDir;

    public ProjectWorkspaceLayoutTests()
    {
        Reset();
    }

    public void Dispose()
    {
        Reset();
    }

    private static void Reset()
    {
        if (!Directory.Exists(WsDir)) return;
        foreach (var f in Directory.GetFiles(WsDir)) File.Delete(f);
        foreach (var d in Directory.GetDirectories(WsDir)) Directory.Delete(d, recursive: true);
    }

    private static ElectricalProjectModel NewProject(string name, int pages = 2) => new()
    {
        ProjectName = name,
        Pages = { new DiagramTabItem { Title = $"{name}-p1", JsonContent = "{\"cells\":[]}" } }
    };

    // ---------- 布局与命名 ----------

    [Fact]
    public void T01_SaveWorkspace_CreatesPerProjectFolders_WithElecprojAndStateJson()
    {
        var p1 = NewProject("工程甲");
        var p2 = NewProject("工程乙");

        ProjectWorkspaceService.SaveWorkspace(new[] { p1, p2 });

        foreach (var name in new[] { "工程甲", "工程乙" })
        {
            var dir = Path.Combine(WsDir, name);
            Directory.Exists(dir).Should().BeTrue($"应有项目文件夹 {name}");
            File.Exists(Path.Combine(dir, name + ".elecproj")).Should().BeTrue("工程数据文件");
            File.Exists(Path.Combine(dir, name + ".json")).Should().BeTrue("同名状态 json");
        }
        // 根下不应有共享 workspace.json
        File.Exists(Path.Combine(WsDir, "workspace.json")).Should().BeFalse();
        // ProjectFilePath 指向自己的 .elecproj
        p1.ProjectFilePath.Should().Be(Path.Combine(WsDir, "工程甲", "工程甲.elecproj"));
    }

    [Fact]
    public void T02_StateJson_RecordsClosedExpandedLastOpened()
    {
        var p = NewProject("归档工程");
        p.IsClosed = true;
        p.IsExpanded = false;

        ProjectWorkspaceService.SaveProjectFile(p);

        var state = ProjectWorkspaceService.LoadProjectState("归档工程");
        state.Should().NotBeNull();
        state!.IsClosed.Should().BeTrue();
        state.IsExpanded.Should().BeFalse();
        state.LastOpened.Should().NotBeNullOrEmpty();
    }

    // ---------- 加载：扫描 + 状态权威 ----------

    [Fact]
    public void T03_LoadWorkspace_ScansFolders_SkipsUnderscoreDirs()
    {
        var active = NewProject("活跃工程");
        var archived = NewProject("已关闭工程");
        archived.IsClosed = true;
        ProjectWorkspaceService.SaveWorkspace(new[] { active, archived });
        // 干扰项：模板目录 + 归档目录 + 根下散落文件
        Directory.CreateDirectory(ProjectWorkspaceService.TemplateDir);
        File.WriteAllText(Path.Combine(ProjectWorkspaceService.TemplateDir, "DemoProject.template.elecproj"), "{}");
        ProjectWorkspaceService.ArchiveProjectFolder("活跃工程");   // 归档后扫描不应再见

        var loaded = ProjectWorkspaceService.LoadWorkspace();

        loaded.Select(p => p.ProjectName).Should().BeEquivalentTo(new[] { "已关闭工程" });
        loaded[0].IsClosed.Should().BeTrue("关闭态以状态 json 为权威");
    }

    [Fact]
    public void T04_LoadWorkspace_StateOverridesModelFields()
    {
        var p = NewProject("状态优先");
        p.IsClosed = false;
        ProjectWorkspaceService.SaveProjectFile(p);

        // 手工把状态文件改成已关闭（模拟用户在别处改的状态）
        File.WriteAllText(ProjectWorkspaceService.ProjectStatePath("状态优先"),
            JsonSerializer.Serialize(new { isClosed = true, isExpanded = false, lastOpened = "2026-10-18 13:00:00" }));

        var loaded = ProjectWorkspaceService.LoadWorkspace();
        loaded.Should().ContainSingle();
        loaded[0].IsClosed.Should().BeTrue("状态文件是 UI 易变字段的权威来源");
        loaded[0].IsExpanded.Should().BeFalse();
    }

    // ---------- 旧版迁移 ----------

    [Fact]
    public void T05_LegacyWorkspaceJson_MigratedToFolders_AndBackedUp()
    {
        Directory.CreateDirectory(WsDir);
        var legacy = JsonSerializer.Serialize(new[]
        {
            new { ProjectName = "旧工程甲", Pages = new[] { new { Title = "p1", JsonContent = "{\"cells\":[]}" } } },
            new { ProjectName = "旧工程乙", Pages = new[] { new { Title = "p1", JsonContent = "{\"cells\":[]}" } } },
        });
        File.WriteAllText(Path.Combine(WsDir, "workspace.json"), legacy);

        var loaded = ProjectWorkspaceService.LoadWorkspace();

        loaded.Select(p => p.ProjectName).Should().BeEquivalentTo(new[] { "旧工程甲", "旧工程乙" });
        File.Exists(Path.Combine(WsDir, "旧工程甲", "旧工程甲.elecproj")).Should().BeTrue();
        File.Exists(Path.Combine(WsDir, "旧工程乙", "旧工程乙.json")).Should().BeTrue();
        // 原文件备份为 .migrated.bak，根下不再有 workspace.json
        File.Exists(Path.Combine(WsDir, "workspace.json")).Should().BeFalse();
        File.Exists(Path.Combine(WsDir, "workspace.json.migrated.bak")).Should().BeTrue();
    }

    // ---------- 归档 / 改名 ----------

    [Fact]
    public void T06_ArchiveProjectFolder_MovesToClosed_AndSaveClearsStaleArchive()
    {
        var p = NewProject("要关闭的工程");
        ProjectWorkspaceService.SaveProjectFile(p);

        ProjectWorkspaceService.ArchiveProjectFolder("要关闭的工程").Should().BeTrue();
        Directory.Exists(Path.Combine(WsDir, "要关闭的工程")).Should().BeFalse();
        Directory.Exists(Path.Combine(ProjectWorkspaceService.ClosedDir, "要关闭的工程")).Should().BeTrue();
        ProjectWorkspaceService.LoadWorkspace().Should().BeEmpty("_closed 不参与扫描");

        // 重新激活同名项目（再次导入）→ 旧归档应被清掉，不能同时又活跃又归档
        ProjectWorkspaceService.SaveProjectFile(NewProject("要关闭的工程"));
        Directory.Exists(Path.Combine(ProjectWorkspaceService.ClosedDir, "要关闭的工程")).Should().BeFalse();
        ProjectWorkspaceService.LoadWorkspace().Should().ContainSingle();
    }

    [Fact]
    public void T07_RenameProjectFolder_MovesFolderAndRenamesInnerFiles()
    {
        var p = NewProject("旧名字");
        ProjectWorkspaceService.SaveProjectFile(p);

        // 真实流程（VM 侧 ExecuteOpenProjectProperties）：先改模型名 → 迁文件夹 → 立即落盘刷新内容
        p.ProjectName = "新名字";
        ProjectWorkspaceService.RenameProjectFolder("旧名字", "新名字").Should().BeTrue();
        ProjectWorkspaceService.SaveProjectFile(p);

        Directory.Exists(Path.Combine(WsDir, "旧名字")).Should().BeFalse();
        Directory.Exists(Path.Combine(WsDir, "新名字")).Should().BeTrue();
        File.Exists(Path.Combine(WsDir, "新名字", "新名字.elecproj")).Should().BeTrue();
        File.Exists(Path.Combine(WsDir, "新名字", "新名字.json")).Should().BeTrue();
        File.Exists(Path.Combine(WsDir, "新名字", "旧名字.elecproj")).Should().BeFalse();

        var loaded = ProjectWorkspaceService.LoadWorkspace();
        loaded.Should().ContainSingle();
        loaded[0].ProjectName.Should().Be("新名字");
    }

    // ---------- 模板目录隔离 ----------

    [Fact]
    public void T08_TemplateDir_IsUnderscorePrefixed()
    {
        // LoadWorkspace 跳过下划线开头目录 —— 模板缓存必须在那里
        Path.GetFileName(ProjectWorkspaceService.TemplateDir).Should().Be("_templates");
        Path.GetFileName(ProjectWorkspaceService.ClosedDir).Should().Be("_closed");
    }
}
