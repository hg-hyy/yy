using System.IO;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 多显示器 / DPI 回归看门人（2026-11-14）。
///
/// 实测背景（本机主屏 2560×1600@150%、副屏 1920×1080@100%）：
/// 1) 进程是 System DPI Aware 时，无边框窗口在副屏最大化 → 窗口 3200×1640 而工作区 2880×1620，
///    **右侧溢出 320px**（用户报障的「拖到副屏右侧被截断」）。
/// 2) 改成 PerMonitorV2 后仍有残留：没有 WM_GETMINMAXINFO 钩子的窗口比工作区大 14px
///    （右侧/下侧各切 7px）——「应用启动后」先显示的正是这种窗口。
/// 修法：manifest 声明 PerMonitorV2 + 所有无边框窗口挂 <c>BorderlessWindowFix</c>。
/// 实测结果：主屏 2560×1528、副屏 1920×1080，客户区与工作区逐像素相等（0 溢出）。
///
/// 这条链上五处「少一个就复发」，本测试逐条钉死。
/// </summary>
public class MultiMonitorDpiTests
{
    private static string RepoRoot() => TestRepo.Root();

    private static string ManifestPath()
        => Path.Combine(RepoRoot(), "src", "TestStudio", "app.manifest");

    private static string FixPath()
        => Path.Combine(RepoRoot(), "src", "Shared", "Services", "BorderlessWindowFix.cs");

    private static string MainWindowCode()
        => Path.Combine(RepoRoot(), "src", "TestStudio", "Views", "MainWindow.xaml.cs");

    private static string StartupCode()
        => Path.Combine(RepoRoot(), "src", "TestStudio", "Views", "Startup.xaml.cs");

    /// <summary>
    /// 只留代码行，**逐行**丢掉整行注释。
    ///
    /// ★ 为什么不用正则整段去块注释：本仓踩过——文件里注入的 JS 字符串含 <c>/*</c>，
    /// 一路吃到下个 <c>*/</c> 会把中间几万字符真代码吞掉，断言静默失真。
    /// 这里「不许出现 SystemParameters.WorkArea」的判据，恰恰会被解释旧写法的注释误伤。
    /// </summary>
    private static string CodeOnly(string path)
    {
        var lines = File.ReadAllLines(path);
        var kept = lines
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .Where(l => !l.TrimStart().StartsWith("*", StringComparison.Ordinal));
        return string.Join('\n', kept);
    }

    [Fact]
    public void Manifest_DeclaresPerMonitorV2()
    {
        File.Exists(ManifestPath()).Should().BeTrue("exe 必须嵌入 app.manifest，否则进程退回 System DPI Aware");

        var xml = File.ReadAllText(ManifestPath());
        xml.Should().Contain("PerMonitorV2", "没有 PerMonitorV2 就是「副屏右侧被截断」的根因");
        xml.Should().Contain("true/pm", "Windows 8.1 及更早只认 dpiAware，必须保留降级值");
        xml.Should().Contain("compatibility", "必须声明 supportedOS，否则部分 DPI API 走旧行为");
    }

    [Fact]
    public void Project_FeedsManifestToCompiler()
    {
        var csproj = Path.Combine(RepoRoot(), "src", "TestStudio", "TestStudio.csproj");
        File.ReadAllText(csproj).Should().Contain("<ApplicationManifest>app.manifest</ApplicationManifest>");
    }

    [Fact]
    public void FixComponent_ClampsToMonitorWorkArea_AndScalesMinSize()
    {
        File.Exists(FixPath()).Should().BeTrue("无边框窗口的最大化修正必须集中在一个可复用组件里");
        var code = CodeOnly(FixPath());

        // 最大化尺寸 = 所在显示器工作区（不是主屏、不是整屏）
        code.Should().Contain("ptMaxSize", "必须按工作区下发最大化尺寸");
        code.Should().Contain("rcWork", "取工作区（排除任务栏）");
        code.Should().Contain("MonitorFromWindow", "必须问「窗口在哪块屏」");

        // MINMAXINFO 是物理像素，MinWidth/MinHeight 是 DIP
        code.Should().Contain("GetDpiForWindow");
        code.Should().MatchRegex(@"ptMinTrackSize\.x\s*=\s*\(int\)\s*Math\.Round\([^;]*MinWidth",
            "MinWidth 必须乘 DPI 缩放后再写入 MINMAXINFO");
        Regex.IsMatch(code, @"ptMinTrackSize\.x\s*=\s*\(int\)window\.MinWidth")
            .Should().BeFalse("那是 DPI 未换算的旧写法");

        // 幂等：重复 Attach 不能叠挂钩子
        code.Should().Contain("ConditionalWeakTable", "同一窗口重复 Attach 会重复挂钩");
    }

    [Fact]
    public void BothBorderlessWindows_AttachTheFix()
    {
        // ★ 启动窗口就是「应用启动后」用户先看到、会拖到副屏的那个；漏挂它等于没修
        CodeOnly(StartupCode()).Should().Contain("BorderlessWindowFix.Attach(this)",
            "启动窗口也是无边框 + WindowChrome，必须挂同样的修正");
        CodeOnly(MainWindowCode()).Should().Contain("BorderlessWindowFix.Attach(this)",
            "主窗口必须挂同样的修正");
    }

    [Fact]
    public void MainWindow_NoPrimaryOnlyMetrics_NoNegativeCoordClamp()
    {
        var code = CodeOnly(MainWindowCode());

        // SystemParameters.WorkArea = 主屏工作区；在副屏上按它改尺寸是本末倒置
        Regex.IsMatch(code, @"SystemParameters\.WorkArea")
            .Should().BeFalse("窗口尺寸必须按「窗口所在显示器」的工作区算");

        // 副屏在主屏左/上时负坐标是正常的，归零等于把窗口拽回主屏
        Regex.IsMatch(code, @"this\.(Left|Top)\s*=\s*0\s*;")
            .Should().BeFalse("把 Left/Top 归零会把窗口拽回主屏，副屏在左侧时拖不过去");

        // 不允许再私自 AddHook 一份钩子（会和共用组件抢同一条消息）
        code.Should().NotContain("AddHook(WndProc)", "最大化修正应走 BorderlessWindowFix，不要各自再写一份");
    }

    [Fact]
    public void DpiChanged_ResyncsFloatingToolbar()
    {
        var code = CodeOnly(MainWindowCode());

        // 浮动工具条是独立顶层窗口，跨屏后 DPI 变了必须重排，否则会歪
        code.Should().Contain("DpiChanged", "跨屏后要重排浮动工具条");
        code.Should().Contain("_toolbarPositionInitialized = false");
    }
}
