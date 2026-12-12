using Core.Models;
using FluentAssertions;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace StudioTest;

/// <summary>
/// 页面目录（<see cref="StudioViewCatalog"/>）的回归锁。
///
/// 背景：同一个页面在产品里有三个平行名字 —— 导航名（AiNavigationEvent 发布值）、
/// CurrentView 落地值、中文名。历史上三处各写各的，于是出现两类线上问题：
///   ① agent 说"切到稳定性测试"没反应（映射到了根本不存在的 NodeExporterView）；
///   ② 侧栏切到安全测试/稳定性测试时压根不写 CurrentView，agent 一直被告知旧页面。
/// 这里把"解析 + 落地名 + 侧栏覆盖"都钉住。
/// </summary>
public class StudioViewCatalogTests
{
    [Theory]
    [InlineData("稳定性测试", "MonitorView")]
    [InlineData("stability", "MonitorView")]
    [InlineData("监控", "MonitorView")]
    [InlineData("功能测试", "TestRunView")]
    [InlineData("test", "TestRunView")]
    [InlineData("电气设计", "ElectricalDesignView")]
    [InlineData("原理图", "ElectricalDesignView")]
    [InlineData("思维导图", "MindFlowView")]
    [InlineData("源代码管理", "GitControlView")]
    [InlineData("git", "GitControlView")]
    [InlineData("SOS文档", "SosView")]
    [InlineData("资源管理器", "Explorer")]
    [InlineData("文件历史", "FileHistoryView")]
    [InlineData("history", "FileHistoryView")]
    [InlineData("回退", "FileHistoryView")]
    public void TryResolve_ShouldAcceptChineseAndEnglish(string input, string expectedKey)
    {
        StudioViewCatalog.TryResolve(input, out var view).Should().BeTrue($"「{input}」应能解析");
        view.Key.Should().Be(expectedKey);
    }

    [Fact]
    public void TryResolve_ShouldBeCaseInsensitive_AndTolerateWhitespace()
    {
        StudioViewCatalog.TryResolve("  TESTRUNVIEW  ", out var v).Should().BeTrue();
        v.Key.Should().Be("TestRunView");

        StudioViewCatalog.TryResolve("Git", out var g).Should().BeTrue();
        g.Key.Should().Be("GitControlView");
    }

    /// <summary>用户口语里几乎不会只说"性能测试"，而是"性能测试页 / 性能测试页面"。</summary>
    [Theory]
    [InlineData("稳定性测试页")]
    [InlineData("稳定性测试页面")]
    [InlineData("性能测试页")]
    [InlineData("电气设计页面")]
    public void TryResolve_ShouldStripPageSuffix(string input)
    {
        StudioViewCatalog.TryResolve(input, out var v).Should().BeTrue($"「{input}」应能解析");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("随便写点什么")]
    [InlineData(null)]
    public void TryResolve_ShouldRejectGarbage(string? input)
    {
        StudioViewCatalog.TryResolve(input, out _).Should().BeFalse();
    }

    /// <summary>
    /// 回归锁：老 <c>SwitchView</c> 把 "stability" 映射到 <c>NodeExporterView</c>，
    /// 而该视图在产品里**不存在**（只有 MonitorView），于是 RequestNavigate 静默失败、
    /// CurrentView 却被写成幽灵值，agent 之后一直以为自己站在稳定性页。
    /// </summary>
    [Fact]
    public void Stability_ShouldMapToMonitorView_NotTheGhostNodeExporterView()
    {
        StudioViewCatalog.TryResolve("stability", out var v).Should().BeTrue();
        v.Key.Should().Be("MonitorView");
        v.CurrentView.Should().Be("MonitorView");

        StudioViewCatalog.All.Should().NotContain(x => x.Key == "NodeExporterView",
            "NodeExporterView 不是可导航视图，目录里不该再出现");
    }

    [Fact]
    public void All_ShouldNotContainDuplicateKeysOrCurrentViewValues()
    {
        StudioViewCatalog.All.Select(v => v.Key).Should().OnlyHaveUniqueItems();
        StudioViewCatalog.All.Select(v => v.CurrentView).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void DescribeCurrentView_ShouldTranslateInternalValueToChinese()
    {
        StudioViewCatalog.DescribeCurrentView("TestRunView").Should().Contain("功能测试");
        StudioViewCatalog.DescribeCurrentView("ExplorerPanel").Should().Contain("资源管理器");
        StudioViewCatalog.DescribeCurrentView("MonitorView").Should().Contain("稳定性");
    }

    [Fact]
    public void DescribeCurrentView_ShouldFallBackToRawValue_InsteadOfUnknown()
    {
        // 认不出来时也要把原始线索交给模型，别只说"未知"
        StudioViewCatalog.DescribeCurrentView("SomeFutureView").Should().Be("SomeFutureView");
        StudioViewCatalog.DescribeCurrentView(null).Should().Be("未初始化");
    }

    /// <summary>
    /// 侧栏 13 个按钮（Tag 0..12）必须各有对应页面，且不能重复占号。
    /// <para>★ 2026-12-07：加任务中心后是 0..11；2026-12-08 加文件历史后是 0..12。
    /// 这条断言的价值在于"新增页面忘了给 Tag"或"两个图标撞号"会立刻红 ——
    /// 撞号的表现是点一个图标另一个跟着亮。</para>
    /// </summary>
    [Fact]
    public void SidebarTags_ShouldCoverZeroToTwelve_WithoutGapsOrDuplicates()
    {
        var tags = StudioViewCatalog.All.Where(v => v.SidebarTag >= 0)
                                        .Select(v => v.SidebarTag)
                                        .OrderBy(t => t)
                                        .ToArray();

        tags.Should().Equal(Enumerable.Range(0, 13).ToArray());
    }

    [Fact]
    public void MenuText_ShouldListEveryPage()
    {
        var text = StudioViewCatalog.BuildMenuText();
        foreach (var v in StudioViewCatalog.All.Where(x => x.AiNavigable))
            text.Should().Contain(v.Key, $"菜单里要有 {v.Key}，否则模型切不到它");
    }

    /// <summary>
    /// 源码级护栏：目录里出现的每个导航名，<c>OnAiNavigateCommand</c> 都必须有分支。
    ///
    /// 这条比单测更重要 —— 缺分支不会报错，只会**静默落到 else 回首页**，
    /// 而这正是"对话切页面没反应"的来源之一（SOS/电气/思维导图/源代码管理都没分支）。
    /// </summary>
    [Fact]
    public void EveryCatalogKey_ShouldBeHandledByAiNavigation()
    {
        var source = ReadRepoFile(Path.Combine("src", "TestStudio", "ViewModels", "MainWindowViewModel.cs"));

        int start = source.IndexOf("private void OnAiNavigateCommand", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, "找不到 OnAiNavigateCommand，护栏失效必须显式失败");

        int end = source.IndexOf("private void OnSplitterDragCompleted", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);

        var body = source[start..end];

        foreach (var view in StudioViewCatalog.All.Where(v => v.AiNavigable))
        {
            // Explorer 在 OnAiNavigateCommand 里用 "Explorer" 判断
            body.Should().Contain($"\"{view.Key}\"",
                $"页面目录里有 {view.Key}，但 OnAiNavigateCommand 没有对应分支 —— 它会静默回首页");
        }
    }

    /// <summary>从测试输出目录向上找仓库根（认 TestStudio.slnx）。</summary>
    private static string ReadRepoFile(string relativePath)
    {
        // ★ 2026-12-04：统一走 TestRepo.Root()（认环境变量 + CallerFilePath）。
        //   旧实现只向上找 slnx：产物在仓库外跑时找不到，源码级护栏变成假失败。
        var root = TestRepo.Root();
        var full = Path.Combine(root, relativePath);
        File.Exists(full).Should().BeTrue($"文件不存在：{full}");
        return File.ReadAllText(full);
    }
}
