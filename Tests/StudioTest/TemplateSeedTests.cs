using FluentAssertions;
using System;
using System.IO;
using System.Linq;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 默认模板播种的回归锁（2026-11-04）。
///
/// 背景：产品装好后 <c>&lt;工作区&gt;/Templates/</c> 是空的，用户必须手工把方案/用例/报告模板
/// 拷进去才能在界面上选到 —— 每台机器、每个新工作区都要做一遍；放错类别（单复数目录）
/// 还会静默失效。现在由 <c>StorageService.SeedDefaultTemplates()</c> 从发行库
/// <c>TestStudio/DefaultTemplates/</c> 自动补齐。
///
/// 三条硬约束在这里锁住：
/// ① 只补缺失，绝不覆盖用户改过的模板；
/// ② 支持子目录（模板包内可能分目录放素材）；
/// ③ 技能 / 子 Agent 目录不参与播种（它们是只读发行库，直接生效）。
/// </summary>
public class TemplateSeedTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "ts-template-seed-" + Guid.NewGuid().ToString("N"));

    private string Src => Path.Combine(_root, "DefaultTemplates");
    private string Dst => Path.Combine(_root, "Templates");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { /* 清理失败不影响断言 */ }
    }

    [Fact]
    public void CopiesMissingFiles_ButNeverOverwritesUserEdited()
    {
        Directory.CreateDirectory(Path.Combine(Src, "TestPlanTemplates"));
        File.WriteAllText(Path.Combine(Src, "TestPlanTemplates", "a.pdf"), "发行版");
        File.WriteAllText(Path.Combine(Src, "TestPlanTemplates", "b.pdf"), "发行版");

        Directory.CreateDirectory(Path.Combine(Dst, "TestPlanTemplates"));
        File.WriteAllText(Path.Combine(Dst, "TestPlanTemplates", "a.pdf"), "用户改过的");

        var (copied, skipped) = StorageService.CopyMissingTemplateFiles(
            Src, Dst, ["TestPlanTemplates"]);

        copied.Should().Be(1, "只补缺的那个 b.pdf");
        skipped.Should().Be(1, "a.pdf 已存在");
        File.ReadAllText(Path.Combine(Dst, "TestPlanTemplates", "a.pdf"))
            .Should().Be("用户改过的", "覆盖一次就等于抹掉用户的定制");
        File.ReadAllText(Path.Combine(Dst, "TestPlanTemplates", "b.pdf")).Should().Be("发行版");
    }

    [Fact]
    public void CopiesNestedSubDirectories()
    {
        var nested = Path.Combine(Src, "WordTemplates", "样式");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "plan.docx"), "bin");

        var (copied, _) = StorageService.CopyMissingTemplateFiles(Src, Dst, ["WordTemplates"]);

        copied.Should().Be(1);
        File.Exists(Path.Combine(Dst, "WordTemplates", "样式", "plan.docx"))
            .Should().BeTrue("模板包内的子目录要按相对路径保留");
    }

    [Fact]
    public void MissingSourceFolder_IsNoOp()
    {
        Directory.CreateDirectory(Dst);

        var (copied, skipped) = StorageService.CopyMissingTemplateFiles(Src, Dst, ["TestPlanTemplates"]);

        copied.Should().Be(0);
        skipped.Should().Be(0, "发行库里没有这个类别就什么都不做，不建空目录也不报错");
    }

    [Fact]
    public void SeededFolders_ExcludeSkillsAndAgents()
    {
        // 技能/子 Agent 是「只读发行库 + 工作区可选 overlay」：SkillLibrary.ClassifyOverlay
        // 已经要处理"旧镜像让位"。再把它们播种进工作区，只会多出一份压住内置新版的文件。
        StorageService.SeededTemplateFolders.Should().NotContain("SkillTemplates");
        StorageService.SeededTemplateFolders.Should().NotContain("AgentTemplates");

        // 方案/报告模板已下线（2026-11-04）：章节结构全在 generation.md，
        // 不再播种、不再读文件；复数历史目录名也不该再出现。
        StorageService.SeededTemplateFolders.Should().NotContain("TestPlanTemplates");
        StorageService.SeededTemplateFolders.Should().NotContain("TestReportTemplates");
        StorageService.SeededTemplateFolders.Should().NotContain("TestReportsTemplates");

        // 仍然保留的只有「文件资产」：用例模板（导入用）与 Word 导出套版
        StorageService.SeededTemplateFolders.Should().Contain("TestCaseTemplates");
        StorageService.SeededTemplateFolders.Should().Contain("WordTemplates");
    }
}
