// ─────────────────────────────────────────────────────────────────────────────
// GenerationPanelSearchTests —— 生成面板"文档搜索 + 按时间排序"的契约
//
// 面板里的左列表有两套数据：AllItems（全量）与 Items（过滤+排序后的显示集）。
// 容易静默出错的三处都在这里钉死：
//   ① 搜索只作用于文档类分组 —— 若把"生成模式"过滤空，用户选不到模式，生成会静默失败；
//   ② 移到右侧的项必须同时从 AllItems 移除，否则改搜索词时它会"回到左边"；
//   ③ 按时间排序用 LastModifiedDate，缺失时回落 ImportOrCreatedDate（导入文档常常只有后者）。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Moq;
using Prism.Dialogs;
using TestModule.ViewModels;
using Xunit;

namespace StudioTest;

public class GenerationPanelSearchTests
{
    private static (GenerationPanelViewModel Vm, Mock<IStorageService> Storage) CreateVm(GenerationMode mode)
    {
        var storage = new Mock<IStorageService>();

        storage.Setup(s => s.GetPRDocuments()).Returns(new List<PRDocument>
        {
            new() { Name = "登录模块需求.md", LastModifiedDate = new DateTime(2026, 10, 1, 9, 0, 0) },
            new() { Name = "采集配置需求.md", LastModifiedDate = new DateTime(2026, 10, 20, 15, 30, 0) },
            new() { Name = "报警模块需求.md", LastModifiedDate = new DateTime(2026, 10, 10, 12, 0, 0) },
        });
        storage.Setup(s => s.GetDSDocuments()).Returns(new List<DSDocument>());
        storage.Setup(s => s.GetTestPlanTemplates()).Returns(new List<TestPlanTemplate>());
        storage.Setup(s => s.GetScenarios()).Returns(new List<ScenarioModel>());

        var vm = new GenerationPanelViewModel(
            Mock.Of<IStudioInterface>(),
            Mock.Of<IGenerateService>(),
            storage.Object,
            Mock.Of<IBackgroundTaskService>());

        vm.OnDialogOpened(new DialogParameters { { "mode", mode } });

        return (vm, storage);
    }

    private static SelectionGroup Group(GenerationPanelViewModel vm, string title)
        => vm.LeftGroups.Single(g => g.Title == title);

    [Fact]
    public void Search_FiltersDocumentsByName_CaseInsensitive()
    {
        var (vm, _) = CreateVm(GenerationMode.TestPlan);
        var group = Group(vm, "需求文档");
        group.Items.Should().HaveCount(3);

        vm.SearchText = "采集";

        group.Items.Should().HaveCount(1);
        group.Items[0].Name.Should().Contain("采集");
        group.AllItems.Should().HaveCount(3, "过滤不删源数据，清空搜索要能全部回来");
        group.CountText.Should().Be("1/3", "标题右侧显示命中/总数");

        vm.SearchText = string.Empty;
        group.Items.Should().HaveCount(3);
    }

    [Fact]
    public void Search_NoMatch_MarksGroupEmpty()
    {
        var (vm, _) = CreateVm(GenerationMode.TestPlan);
        var group = Group(vm, "需求文档");

        vm.SearchText = "根本不存在的文档";

        group.Items.Should().BeEmpty();
        group.HasVisibleItems.Should().BeFalse("界面据此显示「无匹配文档」");
        vm.HasSearchText.Should().BeTrue();
    }

    [Fact]
    public void Search_DoesNotFilterOptionGroups()
    {
        // TestFlow 模式里有"生成模式"选项组（自然语言/Gherkin）—— 不能被搜索词过滤掉，
        // 否则用户选不到模式，GenerateTestFlow 会拿到 null Mode 走默认分支甚至报错。
        var (vm, _) = CreateVm(GenerationMode.TestFlow);
        var modeGroup = Group(vm, "生成模式");
        modeGroup.IsSearchable.Should().BeFalse();
        modeGroup.Items.Should().HaveCount(2);

        vm.SearchText = "完全不相干的关键字";

        modeGroup.Items.Should().HaveCount(2, "选项组不参与搜索过滤");
        Group(vm, "需求文档").Items.Should().BeEmpty();
    }

    [Fact]
    public void SortByTime_OrdersDescendingThenAscending()
    {
        var (vm, _) = CreateVm(GenerationMode.TestPlan);
        var group = Group(vm, "需求文档");

        // 默认（未开启）保持资源原始顺序
        group.Items.Select(i => i.Name).Should().ContainInOrder(
            "登录模块需求.md", "采集配置需求.md", "报警模块需求.md");

        vm.SortByTime = true;
        vm.SortDescending = true;
        group.Items.Select(i => i.Name).Should().ContainInOrder(
            "采集配置需求.md", "报警模块需求.md", "登录模块需求.md");

        vm.ToggleSortDirectionCommand.Execute();
        vm.SortDescending.Should().BeFalse();
        vm.SortDirectionText.Should().Be("旧→新");
        group.Items.Select(i => i.Name).Should().ContainInOrder(
            "登录模块需求.md", "报警模块需求.md", "采集配置需求.md");
    }

    [Fact]
    public void SortTime_FallsBackToImportOrCreatedDate()
    {
        // 导入文档通常只有 ImportOrCreatedDate（字符串），LastModifiedDate 是 default
        var storage = new Mock<IStorageService>();
        storage.Setup(s => s.GetPRDocuments()).Returns(new List<PRDocument>
        {
            new() { Name = "旧的.md", ImportOrCreatedDate = "2026-09-01 08:00:00" },
            new() { Name = "新的.md", ImportOrCreatedDate = "2026-10-21 08:00:00" },
        });
        storage.Setup(s => s.GetDSDocuments()).Returns(new List<DSDocument>());
        storage.Setup(s => s.GetTestPlanTemplates()).Returns(new List<TestPlanTemplate>());

        var vm = new GenerationPanelViewModel(
            Mock.Of<IStudioInterface>(), Mock.Of<IGenerateService>(), storage.Object, Mock.Of<IBackgroundTaskService>());

        vm.OnDialogOpened(new DialogParameters { { "mode", GenerationMode.TestPlan } });

        var group = Group(vm, "需求文档");
        group.Items.All(i => i.TimeText.Length > 0).Should().BeTrue("应显示 MM-dd HH:mm 时间");

        vm.SortByTime = true;
        vm.SortDescending = true;

        group.Items[0].Name.Should().Be("新的.md");
    }

    [Fact]
    public void MoveToRight_RemovesFromAllItems_SoSearchWontResurrectIt()
    {
        var (vm, _) = CreateVm(GenerationMode.TestPlan);
        var group = Group(vm, "需求文档");

        var target = group.Items.First(i => i.Name.Contains("采集"));
        target.IsSelected = true;
        vm.MoveRightCommand.Execute();

        vm.SelectedItems.Should().Contain(target);
        group.AllItems.Should().NotContain(target, "已选到右侧的项不能再留在左侧源集合");

        // 改搜索词重建列表后依然不该出现
        vm.SearchText = "采集";
        group.Items.Should().BeEmpty();

        // 退回左侧后应回到 AllItems
        target.IsSelected = true;
        vm.MoveLeftCommand.Execute();
        group.AllItems.Should().Contain(target);
        vm.SearchText = string.Empty;
        group.Items.Should().Contain(target);
    }

    [Fact]
    public void ClearSearchCommand_ResetsKeyword()
    {
        var (vm, _) = CreateVm(GenerationMode.TestPlan);

        vm.ClearSearchCommand.CanExecute().Should().BeFalse("没有关键字时不可用");
        vm.SearchText = "登录";
        vm.ClearSearchCommand.CanExecute().Should().BeTrue();

        vm.ClearSearchCommand.Execute();

        vm.SearchText.Should().BeEmpty();
        vm.HasSearchText.Should().BeFalse();
        Group(vm, "需求文档").Items.Should().HaveCount(3);
    }
}
