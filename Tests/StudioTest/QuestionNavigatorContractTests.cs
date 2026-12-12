using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using ChatModule.Views;
using FluentAssertions;
using TestStudio.Views;
using Xunit;

namespace StudioTest;

/// <summary>
/// 提问导航条 + AI 提问弹窗的静态契约看门人（2026-11-14 第二轮调整）。
///
/// 钉住四条线上报障的根因，防回退：
///   ① 问答框抛「Window 必须是树的根目录」——Prism 的 IDialogService 会自己 new
///      DialogWindow 再把注册视图放进 Content，注册视图**必须是 UserControl**；
///   ② 悬浮列表宽 300 且长文本撑开 → 限 200 + 双保险截断；
///   ③ 刻度条占满整列、有实心底色 → 垂直居中 / 最高 300 / 透明；
///   ④ 跳完不知道跳到哪 → 目标气泡短暂高亮（数据项状态，不能挂容器）。
/// </summary>
[Collection("WpfApplication")]
public class QuestionNavigatorContractTests
{
    private static string RepoRoot() => TestRepo.Root();

    private static string AskXaml()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "TestStudio", "Views", "AskUserDialog.xaml"));

    private static string AskCodeBehind()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "TestStudio", "Views", "AskUserDialog.xaml.cs"));

    private static string PanelXaml()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "ChatModule", "Views", "ChatPanel.xaml"));

    private static string PanelCodeBehind()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "ChatModule", "Views", "ChatPanel.xaml.cs"));

    // ── ① Prism 弹窗不能是 Window ────────────────────────────────────────────

    [Fact]
    public void AskUserDialog_IsUserControl_NotWindow()
    {
        var xaml = AskXaml();

        Regex.IsMatch(xaml, @"<Window[\s>]").Should().BeFalse(
            "★ 视图写成 Window，Prism 会把它塞进 DialogWindow.Content → " +
            "InvalidOperationException(\"Window 必须是树的根目录…\")");
        xaml.Should().Contain("<UserControl", "Prism 对话框视图必须是 UserControl");
        xaml.Should().Contain("</UserControl>");
        xaml.Should().Contain("<UserControl.Resources>");
    }

    [Fact]
    public void AskUserDialog_CodeBehindMatchesUserControl()
    {
        var code = AskCodeBehind();

        code.Should().Contain("public partial class AskUserDialog : UserControl");
        Regex.IsMatch(code, @"class AskUserDialog\s*:\s*Window\b").Should().BeFalse();
    }

    [Fact]
    public void AskUserDialog_WindowAppearanceGoesThroughPrismAttachedStyle()
    {
        var xaml = AskXaml();
        var root = xaml[..xaml.IndexOf('>')];   // 根元素开标签，只允许放 UserControl 属性

        xaml.Should().Contain("<prism:Dialog.WindowStyle>",
            "宿主窗口外观只能由 Prism 附加样式设置");
        xaml.Should().Contain("prism:Dialog.WindowStartupLocation=\"CenterScreen\"");

        // ★ 铁律 8：尺寸只写一处。Window 专有属性留在 UserControl 根上会编译不过，
        //   Width/Height 若又在 WindowStyle 里写一遍，150% DPI 下会压扁按钮行。
        root.Should().NotContain("SizeToContent=");
        root.Should().NotContain("ResizeMode=");
        root.Should().NotContain("ShowInTaskbar=");
        root.Should().NotContain("WindowStyle=");
        Regex.IsMatch(xaml, @"<Style\s+TargetType=""Window""[\s\S]*?<Setter\s+Property=""(Width|Height)""")
            .Should().BeFalse("WindowStyle 里不许重复设 Width/Height");
    }

    [Fact]
    public void AskUserDialog_ChoiceCommandDoesNotSearchForWindowAncestor()
    {
        var xaml = AskXaml();

        xaml.Should().Contain("AncestorType=UserControl",
            "选项按钮的 Command 要找 UserControl 的 DataContext；改成 UserControl 后 " +
            "AncestorType=Window 会命中 Prism 的 DialogWindow（其 DataContext 不是本 VM）");
        xaml.Should().NotContain("AncestorType=Window");
    }

    // ── ② 提问列表：宽 200 + 长内容截断 ──────────────────────────────────────

    [Fact]
    public void QuestionList_IsCappedAt200Wide()
    {
        var xaml = PanelXaml();

        xaml.Should().Contain("Width=\"200\"");
        xaml.Should().Contain("MaxWidth=\"200\"");
        xaml.Should().NotContain("MinWidth=\"300\"", "旧列表最小 300，把聊天区挤窄了");
    }

    [Fact]
    public void QuestionList_LongContentIsTruncated()
    {
        var xaml = PanelXaml();

        xaml.Should().Contain("ConverterParameter=48", "列表项只显示短预览");
        xaml.Should().Contain("TextTrimming=\"CharacterEllipsis\"", "超出两行以省略号收尾");
        xaml.Should().Contain("MaxHeight=\"36\"", "列表项高度也要有上限");
        xaml.Should().Contain("HorizontalScrollBarVisibility=\"Disabled\"", "不许横向撑开");
    }

    // ── ③ 刻度条：居中 / 最高 300 / 透明 ─────────────────────────────────────

    [Fact]
    public void Navigator_IsCenteredCappedAndTransparent()
    {
        var xaml = PanelXaml();
        var at = xaml.IndexOf("x:Name=\"QuestionNavigatorBorder\"", StringComparison.Ordinal);
        at.Should().BeGreaterThan(0);

        // 只取刻度条属性段（到 Popup 之前），避免把列表的属性误当成刻度条的
        var popupAt = xaml.IndexOf("x:Name=\"QuestionListPopup\"", at, StringComparison.Ordinal);
        var segment = xaml[at..popupAt];

        segment.Should().Contain("VerticalAlignment=\"Center\"", "刻度条要落在消息区中间");
        segment.Should().Contain("MaxHeight=\"300\"");
        segment.Should().Contain("Background=\"Transparent\"", "背景透明（仍可命中鼠标）");
        segment.Should().NotContain("#16162B", "旧的实心底色已去掉");
        xaml.Should().NotContain("BorderBrush=\"#2E2E4E\"", "连描边一起去掉才叫透明");
    }

    [Fact]
    public void Navigator_ScrollsInternallyWhenAnchorsExceedCap()
    {
        var xaml = PanelXaml();
        var at = xaml.IndexOf("x:Name=\"QuestionNavigatorBorder\"", StringComparison.Ordinal);
        var popupAt = xaml.IndexOf("x:Name=\"QuestionListPopup\"", at, StringComparison.Ordinal);
        var segment = xaml[at..popupAt];

        segment.Should().Contain("<ScrollViewer", "提问多到超 300px 时由内部滚动消化");
        segment.Should().Contain("VerticalScrollBarVisibility=\"Auto\"");
    }

    // ── ④ 跳转高亮 ──────────────────────────────────────────────────────────

    [Fact]
    public void JumpHighlight_LivesOnTheDataItem_AndIsNotPersisted()
    {
        var code = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Core", "Models", "ChatItem.cs"));

        code.Should().Contain("public bool IsJumpHighlighted",
            "状态挂数据项：Recycling 虚拟化会复用容器，挂容器会亮错气泡");
        code.Should().Contain("[Newtonsoft.Json.JsonIgnore]",
            "瞬态不能进会话快照，否则重开后气泡永久高亮（没有 timer 复位）");
    }

    [Fact]
    public void JumpHighlight_HasBubbleTriggerWithoutLayoutJump()
    {
        var xaml = PanelXaml();

        xaml.Should().Contain("x:Name=\"BubbleBorder\"");
        xaml.Should().Contain("Binding=\"{Binding IsJumpHighlighted}\"");
        xaml.Should().Contain("BorderThickness=\"2\"",
            "边框常驻透明 2px，高亮只换色 ⇒ 气泡不会变尺寸抖动");
        xaml.Should().Contain("TargetName=\"BubbleBorder\"");
    }

    [Fact]
    public void JumpHighlight_IsTriggeredOnJumpAndClearedOnDetach()
    {
        var code = PanelCodeBehind();

        code.Should().Contain("HighlightJumpedBubble(item)", "跳转后必须点亮目标气泡");
        code.Should().Contain("DispatcherTimer", "短暂高亮要有定时器");
        code.Should().Contain("TimeSpan.FromMilliseconds(1500)");
        code.Should().Contain("ClearJumpHighlight()", "定时器到点要复位");

        var detach = code.IndexOf("private void Detach()", StringComparison.Ordinal);
        detach.Should().BeGreaterThan(0);
        code[detach..(detach + 500)].Should().Contain("ClearJumpHighlight()",
            "Unloaded/换 VM 时必须停表，DispatcherTimer 会拖住整个视图造成泄漏");
    }

    /// <summary>
    /// ★ 真正的运行时复现台（不是只读源码）：按 Prism 的方式把注册视图塞进
    /// Window.Content 并完成一次布局。视图若仍是 Window，这一步必抛
    /// 「Window 必须是树的根目录。不能将 Window 添加为 Visual 的子目录」。
    /// 离屏 Measure/Arrange，不 Show，不会弹窗干扰测试机。
    /// </summary>
    [Fact]
    public void AskUserDialog_CanBeHostedInWindowContent_AtRuntime()
    {
        double actualWidth = 0;
        RunOnWpfHost(() =>
        {
            var view = new AskUserDialog();
            var host = new Window { Content = view };   // ← 旧实现在这里抛

            view.Measure(new Size(520, 400));
            view.Arrange(new Rect(0, 0, 520, 400));
            view.UpdateLayout();
            actualWidth = view.ActualWidth;

            // 不 Show 也不 Close（未显示窗口 Close 的行为依版本而异）；
            // 这里只要证明「挂进 Content + 布局」不抛。
            _ = host;
        });

        actualWidth.Should().BeGreaterThan(0, "视图必须能完成离屏布局，而不是只编译得过");
    }

    // ── ⑤ 悬浮列表：移开自动收起 + 标题行删除 ──────────────────────────────────

    [Fact]
    public void QuestionList_TitleRowWasRemoved_ButListItselfRemains()
    {
        var xaml = PanelXaml();

        xaml.Should().NotContain("历史提问（点击跳转）", "按需求删掉列表里那行标题");
        xaml.Should().Contain("ItemsControl ItemsSource=\"{Binding UserQuestionItems}\"",
            "只删标题，不能把整个提问列表功能一起删掉");
        xaml.Should().Contain("MouseLeftButtonUp=\"QuestionList_Click\"");
    }

    [Fact]
    public void AutoClose_DoesNotRelyOnPopupIsMouseOver()
    {
        var code = PanelCodeBehind();

        // ★ 根因：Popup 内容在独立 HWND/可视树，Popup.IsMouseOver 鼠标离开后不复位，
        //   旧代码拿它当判据 ⇒ 列表弹出后永远不关。
        // ★ 逐行去注释：源码里的说明文字正是在解释这个「不能用」的旧写法，
        //   拿原文判会自己误伤自己（铁律：静态契约不能整段正则去注释）。
        StripComments(code).Should().NotContain("QuestionListPopup.IsMouseOver");
        code.Should().Contain("QuestionListPopup.Child as FrameworkElement",
            "要判列表根元素的 IsMouseOver");
        code.Should().Contain("Mouse.DirectlyOver", "跨可视树时用祖先链兜底");
        code.Should().Contain("QuestionListGraceTicks = 2", "留缓冲，跨刻度条↔列表的空隙不闪");
    }

    [Fact]
    public void AutoClose_HasWatchTimer_AndWiredToBothHoverTrees()
    {
        var xaml = PanelXaml();
        var code = PanelCodeBehind();

        xaml.Should().Contain("StaysOpen=\"True\"", "打开/关闭完全由代码显式管理");
        xaml.Should().Contain("MouseEnter=\"QuestionList_MouseEnter\"",
            "列表自己也要接管鼠标，不能只挂刻度条");
        xaml.Should().Contain("MouseLeave=\"QuestionList_MouseLeave\"");

        code.Should().Contain("DispatcherPriority.Background", "看门狗跑后台优先级，不抢渲染");
        code.Should().Contain("TimeSpan.FromMilliseconds(120)");
        code.Should().Contain("EnsureQuestionListWatch()");
        code.Should().Contain("private void CloseQuestionList()");
    }

    [Fact]
    public void AutoClose_IsExplicitOnJumpAndUnload()
    {
        var code = PanelCodeBehind();

        foreach (var handler in new[] { "QuestionAnchor_Click", "QuestionList_Click" })
        {
            var at = code.IndexOf("private void " + handler, StringComparison.Ordinal);
            at.Should().BeGreaterThan(0);
            code[at..(at + 220)].Should().Contain("CloseQuestionList()",
                handler + " 必须走显式关闭出口，不能只置 IsOpen=false 把计时器留下");
        }

        var detach = code.IndexOf("private void Detach()", StringComparison.Ordinal);
        detach.Should().BeGreaterThan(0);
        code[detach..(detach + 600)].Should().Contain("CloseQuestionList()",
            "Unloaded/换 VM 要停表，DispatcherTimer 会拖住视图");
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    public void ShouldCloseQuestionList_OnlyWhenAllThreeSourcesAgree(
        bool nav, bool list, bool subtree, bool expected)
        => ChatPanel.ShouldCloseQuestionList(nav, list, subtree).Should().Be(expected);

    /// <summary>
    /// ★ 真机复现台：构造真实 ChatPanel，把 Popup 打开，模拟「鼠标离开」路径，
    /// 断言看门狗在缓冲期后把它关掉并停表。只读源码的断言证明不了 IsOpen 真的变 false。
    /// </summary>
    [Fact]
    public void QuestionList_AutoClosesWhenPointerLeft_AtRuntime()
    {
        bool afterLeave = false, afterFirstTick = false, afterSecondTick = false, timerStopped = false;

        RunOnWpfHost(() =>
        {
            var panel = new ChatPanel();

            // Popup 需要真实的 PresentationSource 才肯保持 IsOpen；挂一个 1×1 的
            // 离屏、不激活、不进任务栏的宿主窗口，测试机上看不见任何窗口。
            var host = new Window
            {
                Content = panel,
                Width = 1,
                Height = 1,
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
            };
            host.Show();

            try
            {
                var popup = (Popup)Field(panel, "QuestionListPopup")!;
                popup.IsOpen = true;
                afterLeave = popup.IsOpen;
                popup.IsOpen.Should().BeTrue("前置事实：Popup 必须是真打开的，否则后面的断言是空过");

                Invoke(panel, "QuestionNavigator_MouseLeave", null, null);
                afterLeave = popup.IsOpen;   // 不能一离开就闪关

                Invoke(panel, "OnQuestionListWatchTick", null, EventArgs.Empty);
                afterFirstTick = popup.IsOpen;

                Invoke(panel, "OnQuestionListWatchTick", null, EventArgs.Empty);
                afterSecondTick = popup.IsOpen;

                var watch = (System.Windows.Threading.DispatcherTimer?)Field(panel, "_questionListWatch");
                timerStopped = watch is null || !watch.IsEnabled;
            }
            finally
            {
                host.Close();
            }
        });

        afterLeave.Should().BeTrue("刻度条 MouseLeave 只启动看门狗，立刻关会让列表闪一下");
        afterFirstTick.Should().BeTrue("第一次采样在缓冲期内，不关");
        afterSecondTick.Should().BeFalse("连续两次指针都在外面 → 必须自动收起");
        timerStopped.Should().BeTrue("收起后必须停表，不留后台轮询");
    }

    // ── ⑥ 悬浮面板：可滚动 + 两侧同步高亮（2026-11-16） ────────────────────────

    /// <summary>
    /// ★ 根因：Win32 的 WM_MOUSEWHEEL 投给**焦点窗口**，Popup 是独立 HWND 且从不拿焦点，
    ///   于是滚轮落回主窗口、被指针下方的聊天 ScrollViewer 吃掉 —— 线上表现就是
    ///   「面板纹丝不动，背后的聊天在动」。所以必须两条路都接，并且置 Handled 掐断。
    /// </summary>
    [Fact]
    public void QuestionList_IsScrollable_AndWheelCannotLeakToTheChat()
    {
        var xaml = PanelXaml();
        var code = PanelCodeBehind();

        xaml.Should().Contain("x:Name=\"QuestionListScroll\"", "面板里要有一个真能被滚的区域");
        xaml.Should().Contain("PreviewMouseWheel=\"QuestionList_PreviewMouseWheel\"",
            "Popup 万一自己拿到滚轮：本树内先接住");
        xaml.Should().Contain("PreviewMouseWheel=\"ChatArea_PreviewMouseWheel\"",
            "Popup 不拿焦点 ⇒ 滚轮走主窗口，必须有这条路兜底");
        xaml.Should().Contain("PanningMode=\"VerticalOnly\"", "触屏/触控板同向");

        code.Should().Contain("ScrollQuestionListBy(e.Delta)");
        code.Should().Contain("e.Handled = true", "不掐掉滚轮就是「面板挡着、聊天在滚」");
        code.Should().Contain("QuestionNavigatorBorder.IsMouseOver",
            "指针压在刻度条上时交给竖条自己的滚动区，不许抢");
    }

    [Theory]
    [InlineData(0.0, -120, 600.0, 288.0, 3, 96.0)]     // 顶格往下滚一格 = 3 行 × 32px
    [InlineData(0.0, 120, 600.0, 288.0, 3, 0.0)]       // 已在顶部再往上 = 不动
    [InlineData(300.0, -120, 600.0, 288.0, 3, 312.0)]  // 靠底再往下 = 夹到可滚上限（600-288）
    [InlineData(100.0, -120, 200.0, 288.0, 3, 0.0)]    // 内容比视口矮：不能滚，也不许跳出顶
    [InlineData(0.0, -120, 600.0, 288.0, 0, 96.0)]     // 系统关掉滚轮也别真卡死（面板是显式悬浮的）
    [InlineData(0.0, -120, 600.0, 288.0, -1, 288.0)]   // 系统设成「一次一页」= 一屏
    public void ComputeQuestionListOffset_NeverLeavesTheScrollableRange(
        double current, int wheelDelta, double extent, double viewport, int lines, double expected)
        => ChatPanel.ComputeQuestionListOffset(current, wheelDelta, extent, viewport, lines)
            .Should().Be(expected);

    /// <summary>
    /// ★ 同步高亮的唯一真源：两侧绑同一批 ChatItem 实例，所以「哪一条亮着」只能有一个答案。
    ///   这里跑真视图：只读源码证明不了「换一条会先熄灭上一条」。
    /// </summary>
    [Fact]
    public void NavigatorHighlight_KeepsExactlyOneItemLit_AndClearsOnClose()
    {
        var a = new Core.Models.ChatItem { Role = "User", Content = "第一条" };
        var b = new Core.Models.ChatItem { Role = "User", Content = "第二条" };

        RunOnWpfHost(() =>
        {
            var panel = new ChatPanel();

            Invoke(panel, "SetNavigatorHighlight", a);
            a.IsNavigatorHighlighted.Should().BeTrue("前置事实：高亮必须真的写进数据项，否则后面的断言是空过");

            Invoke(panel, "SetNavigatorHighlight", b);
            b.IsNavigatorHighlighted.Should().BeTrue();
            a.IsNavigatorHighlighted.Should().BeFalse("同时只亮一条");

            // 迟到的 Leave（指针其实已经挪到 b 身上）不许把 b 也灭掉
            Invoke(panel, "ClearNavigatorHighlight", a);
            b.IsNavigatorHighlighted.Should().BeTrue("认条目而不是认事件顺序");

            Invoke(panel, "CloseQuestionList");
            b.IsNavigatorHighlighted.Should().BeFalse("Popup 关闭不会再发 MouseLeave，必须显式熄灭");
        });
    }

    [Fact]
    public void NavigatorHighlight_UsesPurpleOnTheBar_AndKeepsTheListAsIs()
    {
        var xaml = PanelXaml();

        xaml.Should().Contain("Binding=\"{Binding IsNavigatorHighlighted}\"");
        xaml.Should().Contain("TargetName=\"AnchorTick\"");
        xaml.Should().Contain("Value=\"#A78BFA\"", "刻度条高亮走紫色");

        // 列表行保持现状：同步高亮与它自己的 IsMouseOver 同色，视觉上没有任何变化
        var row = xaml[xaml.IndexOf("x:Name=\"ItemBorder\"", StringComparison.Ordinal)..];
        row = row[..row.IndexOf("</DataTemplate>", StringComparison.Ordinal)];
        row.Should().Contain("Value=\"#2d2d44\"");
        row.Should().NotContain("#A78BFA", "面板内部按需求保持现状，不许跟着变紫");
    }

    private static object? Field(object target, string name)
        => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(target);

    private static void Invoke(object target, string name, params object?[] args)
        => target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(target, args);

    /// <summary>逐行去行注释：静态契约拿原文判会被解释「旧写法不能用」的注释误伤。</summary>
    private static string StripComments(string code)
        => string.Join("\n", code.Split('\n')
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

    // ── 共享 WPF 宿主 ──────────────────────────────────────────────────────────
    // ★ 2026-12-07：不再自建 STA 线程 + Application，统一走 WpfTestApp（进程内唯一宿主）。
    //   旧实现的两个坑：① 与别的 WPF 测试类抢"一个 AppDomain 只能有一个 Application"；
    //   ② 线程结束后 Application.Current 还指着已关停的调度器，取 Resources 即抛。
    private static void RunOnWpfHost(Action action) => WpfTestApp.RunOnUi(action);
}
