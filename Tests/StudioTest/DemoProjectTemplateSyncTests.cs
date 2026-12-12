// ─────────────────────────────────────────────────────────────────────────────
// DemoProjectTemplateSyncTests —— 内置演示「模板指纹 / 自动刷新」判据的单测。
//
// 背景（2026-10-19 用户需求：内置演示项目加入 git 管理、保持最新）：
//   DemoProjectService.EnsureSeeded 的旧逻辑——工作区里已有同 Id 的 IsBuiltIn
//   项目就「什么都不做」——会让**旧副本永久遮蔽新模板**：重跑生成器 + 重新构建后，
//   应用打开的仍是几天前播种的旧演示（实测 10-18 修复Commit 后依然）。
//   修复 = 内容指纹（ComputeContentHash）：
//     · 用户没动过的副本 → 模板更新时自动刷新（旧文件先进 _backup_templateupgrade_*）；
//     · 用户改过的副本 → 原样保留（演示项目"可以修改"的设计目标不变）。
//   本测试把指纹的判据钉住：什么算"没动过"（应用侧易变字段不能误报），
//   什么算"改过"（图纸内容 / 项目名变化必须检出）。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Models;
using ElectricalModule.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

// 与 ElectricalApiTests / ProjectWorkspaceLayoutTests 共用 <exe>/ElectricalProjects 与
// _templates 下的模板文件；不并到同一个 Collection 时，会在别的类 Reset 删目录的同时
// 读/写模板文件，报“Access to the path 'DemoProject.template.elecproj' is denied”假红。
[Collection("ElectricalPersistence")]
public class DemoProjectTemplateSyncTests
{
    /// <summary>造一个最小但字段齐全的电气工程（两页图纸 + 一条项目属性）。</summary>
    private static ElectricalProjectModel MakeProject()
    {
        var p = new ElectricalProjectModel
        {
            Id = "demoproject00000000000000000001",
            ProjectName = "演示项目（内置）",
            IsBuiltIn = true,
        };
        p.Pages.Add(new DiagramTabItem
        {
            Id = "page-cover",
            Title = "项目封面",
            SheetKind = "graphic",
            JsonContent = "{\"cells\":[{\"id\":\"c1\",\"shape\":\"electrical-symbol\",\"position\":{\"x\":10,\"y\":20}}]}",
            HigherLevel = "SYS", Location = "ACB", DocType = "cover", PageIndex = 1,
            FrameName = "A3", Scale = "1:1", GridSize = "5", Industry = "电力",
        });
        p.Pages.Add(new DiagramTabItem
        {
            Id = "page-sch",
            Title = "380V 主电源进线与分配",
            SheetKind = "schematic",
            JsonContent = "{\"cells\":[{\"id\":\"w1\",\"shape\":\"edge\"}]}",
            HigherLevel = "GP", Location = "GPDB", DocType = "schematic", PageIndex = 2,
        });
        p.ProjectProperties.Add(new ProjectPropertyRow { Name = "项目描述", Value = "PLC 恒压供水控制系统" });
        return p;
    }

    [Fact]
    public void ContentHash_IsStable_ForSameContent()
    {
        var a = MakeProject();
        var b = MakeProject();

        DemoProjectService.ComputeContentHash(a).Should().Be(DemoProjectService.ComputeContentHash(b));
        DemoProjectService.ComputeContentHash(a).Should().Be(DemoProjectService.ComputeContentHash(a));
    }

    [Fact]
    public void ContentHash_Ignores_AppOnlyAndVolatileFields()
    {
        var a = MakeProject();
        var b = MakeProject();

        // 应用落盘时附加/易变的字段：物理路径、脏标记、开关状态、元数据时间戳、运行期水合的设备库
        b.ProjectFilePath = @"D:\somewhere\ElectricalProjects\演示项目（内置）.elecproj";
        b.IsClosed = true;
        b.IsExpanded = false;
        b.DeviceDefinitions.Add(new DeviceDefinitionModel { DisplayTag = "-Q1", FullDeviceTag = "=GP+GPDB&PS/-Q1" });
        foreach (var pg in b.Pages)
        {
            pg.IsDirty = true;
            pg.IsSelected = true;
            pg.Metadata.CreateTime = "2026-10-19 10:00:00";
            pg.Metadata.UpdateTime = "2026-10-19 10:00:00";
        }

        // 这些变化都不代表"用户改了演示内容" → 指纹必须不变
        DemoProjectService.ComputeContentHash(b).Should().Be(DemoProjectService.ComputeContentHash(a));
    }

    [Fact]
    public void ContentHash_Changes_WhenUserEditsPageContent()
    {
        var a = MakeProject();
        var b = MakeProject();

        // 用户在画布上加了一个图元 → 检出"改过" → 自动刷新必须让位
        b.Pages[1].JsonContent =
            "{\"cells\":[{\"id\":\"w1\",\"shape\":\"edge\"},{\"id\":\"n2\",\"shape\":\"electrical-symbol\"}]}";

        DemoProjectService.ComputeContentHash(b).Should().NotBe(DemoProjectService.ComputeContentHash(a));
    }

    [Fact]
    public void ContentHash_Changes_WhenUserRenamesProjectOrEditsSheetFields()
    {
        var a = MakeProject();
        var renamed = MakeProject();
        renamed.ProjectName = "我的供水改造";
        var edited = MakeProject();
        edited.Pages[0].Title = "项目封面（改）";

        DemoProjectService.ComputeContentHash(renamed).Should().NotBe(DemoProjectService.ComputeContentHash(a));
        DemoProjectService.ComputeContentHash(edited).Should().NotBe(DemoProjectService.ComputeContentHash(a));
    }

    [Fact]
    public void ContentHash_IsFormattingInsensitive_InsideJsonContent()
    {
        var a = MakeProject();
        var b = MakeProject();

        // 同一份图纸内容、不同缩进/键序 → 仍算"没动过"（规范化后比较）
        b.Pages[0].JsonContent =
            "{ \"cells\": [ { \"shape\": \"electrical-symbol\", \"id\": \"c1\", \"position\": { \"y\": 20, \"x\": 10 } } ] }";

        DemoProjectService.ComputeContentHash(b).Should().Be(DemoProjectService.ComputeContentHash(a));
    }
}
