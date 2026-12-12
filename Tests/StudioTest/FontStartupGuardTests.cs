using System.IO;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 启动期字体自检的看门人（2026-11-14）。
///
/// 报障：<c>startupWindow.ShowDialog()</c> 抛 <c>UnauthorizedAccessException 0x80070005</c>，
/// 栈底是 <c>DirectWriteForwarder → FontFamily.GetFirstMatchingFont</c> ——
/// 进程读不到字体集合（profile ACL 损坏 / FontCache 被禁 / 精简系统）。
/// WPF 没有字体就画不出文字，兜不住；但**必须**做到两件事，否则用户只会看到
/// 「程序莫名消失」或「双击没反应」：
///   ① 在创建任何窗口之前就判定，给一句人话 + 排查清单 + 落盘证据；
///   ② ShowDialog 自身再兜一层（自检通过后仍可能因环境抖动在排版阶段失败）。
/// 顺带钉住 manifest 的 trustInfo：自定义 manifest 会顶掉 SDK 默认的那份，
/// 默认里的 requestedExecutionLevel 不补就没语义了。
/// </summary>
public class FontStartupGuardTests
{
    private static string RepoRoot() => TestRepo.Root();

    private static string AppCode()
        => File.ReadAllText(Path.Combine(RepoRoot(), "src", "TestStudio", "App.xaml.cs"));

    [Fact]
    public void Probe_RunsBeforeBaseOnStartup()
    {
        var code = AppCode();

        var probeAt = code.IndexOf("FontEnvironmentProbe.Probe()", StringComparison.Ordinal);
        var baseAt = code.IndexOf("base.OnStartup(e)", StringComparison.Ordinal);

        probeAt.Should().BeGreaterThan(0, "启动必须做字体自检");
        probeAt.Should().BeLessThan(baseAt,
            "★ 自检必须在 base.OnStartup 之前：Prism 的 base 会 CreateShell()，那一步就会排版文本并抛异常");
    }

    [Fact]
    public void Probe_FailureShowsMessageAndExits()
    {
        var code = AppCode();

        // 失败时必须：落盘 + 给用户可读提示 + 明确退出（而不是继续跑一个没有文字的空壳）
        code.Should().Contain("FontEnvironmentProbe.WriteToLog", "证据要落盘，用户只发一个文件就能定位");
        code.Should().Contain("TestStudio 启动失败", "必须给出人话标题，不能只抛 MS.Internal 的栈");
        code.Should().Contain("Shutdown(1)", "字体不可用时应用无法工作，必须明确退出码");
    }

    [Fact]
    public void ShowDialog_IsGuardedByTryCatch()
    {
        var code = AppCode();

        // 自检与真正排版之间仍有空隙：ShowDialog 自身必须兜住
        code.Should().Contain("startupWindow.ShowDialog() == true");
        code.Should().Contain("WriteCrashLog(\"Startup.ShowDialog\"",
            "ShowDialog 失败必须留证据（旧实现被 DispatcherUnhandledException 吞掉，表现为「双击没反应」）");
    }

    [Fact]
    public void Probe_ComponentChecksTheRightThings()
    {
        var path = Path.Combine(RepoRoot(), "src", "Shared", "Services", "FontEnvironmentProbe.cs");
        File.Exists(path).Should().BeTrue();

        var code = File.ReadAllText(path);
        code.Should().Contain("SpecialFolder.Fonts", "要真读系统字体目录，不能只看存在");
        code.Should().Contain("TryGetGlyphTypeface", "要复现 WPF 那条取字形的路径");
        code.Should().Contain("LocalApplicationData", "用户字体目录（font cache 落点）必须检查");
    }

    [Fact]
    public void Manifest_KeepsExecutionLevel()
    {
        var xml = File.ReadAllText(Path.Combine(RepoRoot(), "src", "TestStudio", "app.manifest"));

        // 自定义 manifest 覆盖默认那份后，requestedExecutionLevel 必须自己补
        xml.Should().Contain("trustInfo", "缺 trustInfo 会让系统按安装程序启发式对待本程序");
        xml.Should().Contain("requestedExecutionLevel");
        xml.Should().Contain("asInvoker", "本产品以当前用户权限运行，不申请提升");
        xml.Should().Contain("PerMonitorV2", "DPI 声明不能被这次改动挤掉");
    }
}
