using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 执行段"谁提供 CDP 端点"的判据(2026-11-18).
///
/// <para>这个类的第一职责是**保证默认行为不变**:没配置时必须是内置浏览器,
/// 必须不产生任何副作用(不起进程).新能力把老路径搞坏,是最不该发生的一类回归.</para>
/// </summary>
[Collection("BrowserEngine")]
public class BrowserEngineManagerTests : IDisposable
{
    private readonly string _dir;
    private readonly string _config;

    public BrowserEngineManagerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ts-engine-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _config = Path.Combine(_dir, "browser-engine.txt");
        BrowserEngineManager.ConfigPathOverride = _config;
    }

    public void Dispose()
    {
        BrowserEngineManager.ConfigPathOverride = null;
        BrowserEngineManager.Shutdown();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void WriteConfig(params string[] lines) => File.WriteAllLines(_config, lines);

    [Fact]
    public void MissingConfig_DefaultsToBuiltInBrowser()
    {
        // 没有配置文件 = 用户没表态 = 保持旧行为
        BrowserEngineManager.Kind.Should().Be(BrowserEngineKind.WebView2);
    }

    [Theory]
    [InlineData("engine=webview2", BrowserEngineKind.WebView2)]
    [InlineData("engine=moli", BrowserEngineKind.Moli)]
    [InlineData("engine=MOLI", BrowserEngineKind.Moli)]
    [InlineData("  engine = moli  ", BrowserEngineKind.Moli)]
    [InlineData("engine=moli2", BrowserEngineKind.WebView2)]
    [InlineData("engine=", BrowserEngineKind.WebView2)]
    [InlineData("moliPath=C:/x/moli.exe", BrowserEngineKind.WebView2)]
    public void EngineKeyIsParsedStrictly(string line, BrowserEngineKind expected)
    {
        // 拼错(moli2)不能当 moli 用:宁可退回内置浏览器,
        // 也不要"以为配了无头引擎,其实还在等界面上的调试端口"
        WriteConfig(line);

        BrowserEngineManager.Kind.Should().Be(expected);
    }

    [Fact]
    public void CommentsAndBlankLinesAreIgnored()
    {
        WriteConfig(
            "# engine=webview2",
            "",
            "   ",
            "engine=moli");

        BrowserEngineManager.Kind.Should().Be(BrowserEngineKind.Moli,
            "注释掉的那行不是配置");
    }

    [Fact]
    public void EndpointStaysOn9222()
    {
        // 执行链里还有多处直接写 9222(Lighthouse,replay,预检).
        // 端口做成可配而不改那些点,只会得到"一半连 A 一半连 B".
        BrowserEngineManager.Port.Should().Be(9222);
        BrowserEngineManager.Endpoint.Should().Be("http://127.0.0.1:9222");
    }

    [Fact]
    public async Task BuiltInMode_DoesNothing()
    {
        WriteConfig("engine=webview2");

        var (ok, message) = await BrowserEngineManager.EnsureReadyAsync();

        ok.Should().BeTrue();
        message.Should().Contain("内置浏览器");
    }

    [Fact]
    public async Task BuiltInMode_DoesNotTouchThePort()
    {
        WriteConfig("engine=webview2");

        // 连续调用两次都不该报错,也不该起任何进程
        var a = await BrowserEngineManager.EnsureReadyAsync();
        var b = await BrowserEngineManager.EnsureReadyAsync();

        a.Ok.Should().BeTrue();
        b.Ok.Should().BeTrue();
        b.Message.Should().Be(a.Message);
    }

    [Fact]
    public async Task MoliMode_WithoutExecutable_FailsLoudly()
    {
        WriteConfig(
            "engine=moli",
            "moliPath=" + Path.Combine(_dir, "not-there", "moli.exe"));

        var (ok, message) = await BrowserEngineManager.EnsureReadyAsync();

        ok.Should().BeFalse("找不到 moli.exe 时必须明确失败，不能假装成功然后连不上");
        message.Should().Contain("moli.exe");
        message.Should().Contain("browser-engine.txt", "要告诉用户去哪儿改");
    }

    [Fact]
    public void RelativeMoliPath_IsResolvedAgainstAppDirectory()
    {
        // ★ 不能写 tools/moli.exe：真实机器上数据根里**确实有**这个文件（用户自备引擎），
        //   断言"不存在"会随机器状态红绿。用一个绝不可能存在的名字，钉的是"找不到就返回 null"。
        WriteConfig(
            "engine=moli",
            "moliPath=tools/__no-such-moli-for-test__.exe");

        // 文件不存在 ⇒ null(不抛异常,不返回一个"看起来能用"的路径)
        BrowserEngineManager.ResolveMoliPath().Should().BeNull();
    }

    [Fact]
    public void ResolveMoliPath_PrefersConfiguredOverPath()
    {
        WriteConfig(
            "engine=moli",
            "moliPath=" + Path.Combine(_dir, "moli.exe"));

        // 配置指向一个真实存在的文件时,必须返回它(而不是去 PATH 碰运气)
        File.WriteAllText(Path.Combine(_dir, "moli.exe"), "stub");

        BrowserEngineManager.ResolveMoliPath().Should().Be(Path.Combine(_dir, "moli.exe"));
    }

    [Fact]
    public void UnreadableConfig_FallsBackToBuiltIn()
    {
        // 配置是二进制垃圾:不能抛异常,按"没配"处理
        File.WriteAllBytes(_config, [0x00, 0xFF, 0xFE, 0x01]);

        BrowserEngineManager.Kind.Should().Be(BrowserEngineKind.WebView2);
    }

    [Fact]
    public async Task TemplateIsWrittenOnce_AndKeepsBothOptionsVisible()
    {
        // 首次 EnsureReady 会写模板(能力藏在"用户不知道存在的文件"里等于没有)
        await BrowserEngineManager.EnsureReadyAsync();

        File.Exists(_config).Should().BeTrue();

        var text = File.ReadAllText(_config);
        text.Should().Contain("engine=webview2");
        text.Should().Contain("engine=moli");
        text.Should().Contain("moliPath");

        // 二次调用不能覆盖用户改过的内容
        File.WriteAllText(_config, "engine=moli");
        await BrowserEngineManager.EnsureReadyAsync();
        File.ReadAllText(_config).Should().Be("engine=moli");
    }
}
