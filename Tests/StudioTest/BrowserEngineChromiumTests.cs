using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 第三种引擎（自带 Chromium）的判据（2026-12-06）。
///
/// <para><b>它要解决什么</b>：WebView2 只有 Windows 有、moli.exe 未必在 TUI 部署里，
/// 于是 Linux 无人值守时 9222 上没有人 ⇒ 所有 <c>ConnectOverCDP</c> 的消费者全部空转。</para>
///
/// <para>这里钉住两件事：① 配置值怎么映射成引擎（尤其"模板写下的 webview2 在 Linux 上要落到
/// Chromium"，否则装好就配错）；② 浏览器目录扫描的优先级（完整版 &gt; headless shell、新版本优先）。</para>
/// </summary>
[Collection("BrowserEngine")]
public class BrowserEngineChromiumTests : IDisposable
{
    private readonly string _dir;
    private readonly string _config;

    public BrowserEngineChromiumTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ts-chromium-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _config = Path.Combine(_dir, "browser-engine.txt");
        BrowserEngineManager.ConfigPathOverride = _config;
    }

    public void Dispose()
    {
        BrowserEngineManager.ConfigPathOverride = null;
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ── ① 配置值 → 引擎类型 ──────────────────────────────────────────────────

    [Theory]
    [InlineData("moli", false, BrowserEngineKind.Moli)]
    [InlineData("moli", true, BrowserEngineKind.Moli)]
    [InlineData("chromium", true, BrowserEngineKind.Chromium)]
    [InlineData("CHROMIUM", false, BrowserEngineKind.Chromium)]
    [InlineData("playwright", true, BrowserEngineKind.Chromium)]
    [InlineData("cdp", false, BrowserEngineKind.Chromium)]
    [InlineData("webview2", true, BrowserEngineKind.WebView2)]
    // ★ 关键：配置模板首次运行写下的就是 engine=webview2，Linux 上它等于"什么都不做"
    [InlineData("webview2", false, BrowserEngineKind.Chromium)]
    [InlineData("", true, BrowserEngineKind.WebView2)]
    [InlineData("", false, BrowserEngineKind.Chromium)]
    [InlineData("auto", false, BrowserEngineKind.Chromium)]
    [InlineData("moli2", false, BrowserEngineKind.Chromium)]
    public void ResolveKind_MapsConfigValueToEngine(
        string configured, bool isWindows, BrowserEngineKind expected)
    {
        BrowserEngineManager.ResolveKind(configured, isWindows).Should().Be(expected);
    }

    [Fact]
    public void ResolveKind_ExplicitMoliWinsOnEveryPlatform()
    {
        // 用户明确写了 moli 就按 moli 走：找不到再明确报错，而不是悄悄换引擎
        BrowserEngineManager.ResolveKind("moli", isWindows: false).Should().Be(BrowserEngineKind.Moli);
    }

    // ── ② 浏览器目录扫描 ─────────────────────────────────────────────────────

    [Fact]
    public void FindChromiumUnder_PrefersFullChromiumOverHeadlessShell()
    {
        var root = NewRoot();
        MakeChromium(root, "chromium-1254", "chrome-linux64/chrome");
        MakeChromium(root, "chromium_headless_shell-1254", "chrome-headless-shell-linux64/chrome-headless-shell");

        var found = BrowserEngineManager.FindChromiumUnder(root);

        found.Should().NotBeNull();
        found!.HeadlessShell.Should().BeFalse("完整 chromium 能力更全，只有它缺失时才该退到 headless shell");
        found.Path.Should().EndWith(Path.Combine("chrome-linux64", "chrome"));
    }

    [Fact]
    public void FindChromiumUnder_FallsBackToHeadlessShell()
    {
        var root = NewRoot();
        MakeChromium(root, "chromium_headless_shell-1254", "chrome-headless-shell-linux64/chrome-headless-shell");

        var found = BrowserEngineManager.FindChromiumUnder(root);

        found.Should().NotBeNull();
        found!.HeadlessShell.Should().BeTrue("headless shell 本身就是无头形态，起进程时不能再传 --headless=new");
    }

    [Fact]
    public void FindChromiumUnder_PicksHighestRevision()
    {
        var root = NewRoot();
        MakeChromium(root, "chromium-999", "chrome-linux64/chrome");
        MakeChromium(root, "chromium-1254", "chrome-linux64/chrome");

        BrowserEngineManager.FindChromiumUnder(root)!.Path
            .Should().Contain("chromium-1254", "按字符串排序会把 999 排到 1254 前面，必须按版本号比");
    }

    [Fact]
    public void FindChromiumUnder_EmptyOrMissingDir_ReturnsNull()
    {
        BrowserEngineManager.FindChromiumUnder(NewRoot()).Should().BeNull();
        BrowserEngineManager.FindChromiumUnder(Path.Combine(_dir, "不存在")).Should().BeNull();
    }

    [Fact]
    public void FindChromiumUnder_WindowsLayout_IsRecognised()
    {
        var root = NewRoot();
        MakeChromium(root, "chromium-1254", "chrome-win/chrome.exe");

        BrowserEngineManager.FindChromiumUnder(root)!.Path.Should().EndWith("chrome.exe");
    }

    // ── headless 开关（2026-12-10）────────────────────────────────────────

    [Theory]
    [InlineData(null, false, true)]       // 空 = 默认无头
    [InlineData("", false, true)]
    [InlineData("on", false, true)]
    [InlineData("auto", false, true)]
    [InlineData("off", false, false)]     // 有头：弹出窗口
    [InlineData("false", false, false)]
    [InlineData("0", false, false)]
    [InlineData("headed", false, false)]
    [InlineData("OFF", false, false)]     // 大小写不敏感
    [InlineData("off", true, true)]       // headless shell 永远无头（传 --headless 会被拒）
    public void ResolveHeadless_MapsConfig(string? cfg, bool headlessShell, bool expected)
    {
        BrowserEngineManager.ResolveHeadless(cfg, headlessShell).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, true)]       // 默认忽略：内网自签名证书必须能进
    [InlineData("", true)]
    [InlineData("on", true)]
    [InlineData("off", false)]     // 公网场景可关
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("OFF", false)]     // 大小写不敏感
    public void ResolveIgnoreCertErrors_MapsConfig(string? cfg, bool expected)
    {
        BrowserEngineManager.ResolveIgnoreCertErrors(cfg).Should().Be(expected);
    }

    [Fact]
    public void FindChromiumUnder_WindowsX64Layout_IsRecognised()
    {
        // ★ 2026-12-10 回归：新版 Playwright 的 chromium 解到 chrome-win64/，
        //   旧实现只找 chrome-win/ ⇒ 本机装了也报"没找到"，engine=chromium 永远起不来。
        var root = NewRoot();
        MakeChromium(root, "chromium-1254", "chrome-win64/chrome.exe");

        var found = BrowserEngineManager.FindChromiumUnder(root);

        found.Should().NotBeNull("新版 Playwright 的 chromium 在 chrome-win64 下");
        found!.Path.Should().EndWith(Path.Combine("chrome-win64", "chrome.exe"));
    }

    [Fact]
    public void ChromiumSearchRoots_ContainsBundledBrowsersDir()
    {
        var app = Path.Combine(_dir, "app");
        var bundled = Path.Combine(app, ".playwright", "browsers");
        Directory.CreateDirectory(bundled);

        BrowserEngineManager.ChromiumSearchRoots(app, envBrowsersPath: null)
            .Should().Contain(bundled, "发布包的浏览器就在 <程序目录>/.playwright/browsers（128 上就是它）");
    }

    [Fact]
    public void ResolveChromiumPath_HonoursConfiguredPath()
    {
        var exe = Path.Combine(_dir, "mychrome.exe");
        File.WriteAllText(exe, "");
        File.WriteAllLines(_config, ["chromiumPath=" + exe]);

        BrowserEngineManager.ResolveChromiumPath()!.Path.Should().Be(exe);
    }

    [Fact]
    public void ResolveChromiumPath_ConfiguredButMissing_DoesNotFallBack()
    {
        File.WriteAllLines(_config, ["chromiumPath=" + Path.Combine(_dir, "nope.exe").Replace('\\', '/')]);

        BrowserEngineManager.ResolveChromiumPath()
            .Should().BeNull("用户明确指了路径，静默换一个才是坑");
    }

    // ── 夹具 ────────────────────────────────────────────────────────────────

    private string NewRoot()
    {
        var root = Path.Combine(_dir, "browsers-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>造一个 `<root>/<dir>/<relative>` 的空文件，模拟 Playwright 的浏览器布局。</summary>
    private static void MakeChromium(string root, string dir, string relative)
    {
        var path = Path.Combine(root, dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
    }
}
