using Agent.Tools;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「失败截图」的**活体门禁**：<see cref="FailureScreenshotTests"/> 用假 <see cref="IPage"/>
/// 证明"链路走通了、文件写了"，但假页面毕竟不是真浏览器。这一条拿真 Chromium 截一张，
/// 证明 <c>TryCaptureFailureScreenshotAsync</c> 在**真实 IPage** 上也能落盘。
///
/// <para><b>默认跳过</b>：要起浏览器（慢、且机器上未必装了）。显式开
/// <c>TESTSTUDIO_PLAYWRIGHT_LIVE=1</c>；<c>TESTSTUDIO_CHROMIUM</c> 可指到具体 chrome.exe，
/// 不设就自动扫 <c>%LOCALAPPDATA%\ms-playwright\chromium-*</c>。</para>
/// </summary>
public class FailureScreenshotLiveTests
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task RealBrowser_ProducesRealPng()
    {
        if (Environment.GetEnvironmentVariable("TESTSTUDIO_PLAYWRIGHT_LIVE") != "1")
            Assert.Skip("活体门禁：需要真浏览器。设 TESTSTUDIO_PLAYWRIGHT_LIVE=1"
                        + "（可选 TESTSTUDIO_CHROMIUM 指到 chrome.exe）");

        var exe = ResolveChromium();
        if (exe is null)
            Assert.Skip("没找到 chromium：设 TESTSTUDIO_CHROMIUM 指向 chrome.exe，"
                        + "或用 playwright install chromium 装一个");

        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = exe,
            Headless = true,
        });

        var page = await browser.NewPageAsync();
        await page.SetContentAsync(
            "<html><body style='background:#1b2430'>"
            + "<h1 style='color:#ff8800;font:48px sans-serif'>failure scene</h1></body></html>");

        var tools = new PlaywrightTools(null!);
        tools.SetPage(page);

        var path = await PlaywrightTools.TryCaptureFailureScreenshotAsync(
            "Live_" + Guid.NewGuid().ToString("N")[..8], TestContext.Current.CancellationToken);

        path.Should().NotBeNull("真页面上必须能截到图");
        var bytes = File.ReadAllBytes(path!);
        bytes.Length.Should().BeGreaterThan(1000, "真截图的 PNG 不可能只有几十字节");
        bytes.Take(8).Should().Equal(PngMagic);

        try { File.Delete(path!); } catch { /* 清理失败不影响结论 */ }
    }

    /// <summary>环境变量优先；否则扫已装的 chromium，取版本号最大的那个。</summary>
    private static string? ResolveChromium()
    {
        var configured = Environment.GetEnvironmentVariable("TESTSTUDIO_CHROMIUM");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ms-playwright");
        if (!Directory.Exists(root)) return null;

        return Directory.GetDirectories(root, "chromium-*")
            .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
            .Select(d => Path.Combine(d, "chrome-win64", "chrome.exe"))
            .FirstOrDefault(File.Exists);
    }
}
