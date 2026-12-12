using Core.Services;
using Microsoft.Playwright;

namespace Agent.Services;

/// <summary>
/// 「人机共操作同一个浏览器」的会话（2026-11-19）。
///
/// <para><b>它解决什么</b>：聊天侧过去**完全没有**浏览器句柄 —— Playwright 工具只在
/// 测试执行期间由 <c>TestRunViewModel</c> 通过 <c>SetPage</c> 绑上去，聊天链里那段代码是注释掉的。
/// 于是"点右上角的新建按钮"这种请求，模型连看都看不到页面。</para>
///
/// <para><b>为什么惰性连接</b>：一次 ConnectOverCDP 要几百毫秒，而且绝大多数对话不碰浏览器。
/// 没人用就不连；连上后闲置 10 分钟自动断开（长连接会把 WebView2 的调试会话一直占着）。</para>
///
/// <para><b>为什么只拿"当前可见页"</b>：内置浏览器是 WebView2，它只渲染当前那一个；
/// 页签里还有一堆 <c>devtools://</c> / <c>extension://</c> 的内部页，挑错页等于对着空气操作。</para>
/// </summary>
public sealed class BrowserCoDriveSession : IDisposable
{
    /// <summary>闲置多久自动断开（每次取用会刷新）。</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

    /// <summary>连接/取页的并发闸门：两次工具调用同时进来只连一次。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;
    private DateTimeOffset _lastUsed = DateTimeOffset.MinValue;

    /// <summary>当前绑定页的地址（没连上为空）。给模型一句"我现在在哪"的锚点。</summary>
    public string CurrentUrl { get; private set; } = "";

    /// <summary>
    /// 取当前可操作的页面。<b>不抛异常</b>：失败返回 (null, 原因)，
    /// 由工具侧原样告诉模型（"浏览器没开"和"连接失败"是两件事）。
    /// </summary>
    public async Task<(IPage? Page, string? Error)> GetPageAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsExpired()) ReleaseCore();

            if (_browser is { IsConnected: true } && _page is { IsClosed: false })
            {
                _lastUsed = DateTimeOffset.Now;
                return (_page, null);
            }

            ReleaseCore();

            try
            {
                // ★★★ 2026-12-06：连之前先让引擎托管确认端点。
                //
                //   过去这里直接 ConnectOverCDP：桌面端依赖"用户已打开功能测试页"，
                //   TUI/无界面场景则**没有人拉起端点**，于是永远连不上（128 上的现象）。
                //   `EnsureReadyAsync` 在 engine=webview2（默认）时什么都不做、直接返回 true，
                //   行为与旧实现逐字一致；只有显式配成 moli 才会去拉起/复用进程。
                var engine = await BrowserEngineManager.EnsureReadyAsync(ct).ConfigureAwait(false);
                if (!engine.Ok)
                {
                    ReleaseCore();
                    return (null, "浏览器引擎未就绪：" + engine.Message);
                }

                _playwright = await Playwright.CreateAsync().ConfigureAwait(false);

                // 5 秒连不上就是"产品没开 / 调试端口没起来"，没必要让用户等默认的 30 秒
                _browser = await _playwright.Chromium
                    .ConnectOverCDPAsync(BrowserEngineManager.Endpoint,
                        new BrowserTypeConnectOverCDPOptions { Timeout = 5_000 })
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ReleaseCore();
                return (null,
                    $"连不上内置浏览器（{BrowserEngineManager.Endpoint}）：{ex.Message}\n"
                    + "请先切到「功能测试」页并把待测系统打开（内置浏览器在这个端口上开 CDP）。");
            }

            _page = PickVisiblePage(_browser);
            if (_page is null)
            {
                ReleaseCore();
                return (null, "内置浏览器里没有可操作的页面：请先打开待测系统，或在「功能测试」页点一下刷新。");
            }

            CurrentUrl = SafeUrl(_page);
            _lastUsed = DateTimeOffset.Now;
            return (_page, null);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>页面被关掉/跳走时丢掉缓存（下次重新挑一页）。</summary>
    public void Invalidate()
    {
        try { _page = null; CurrentUrl = ""; } catch { }
    }

    private static IPage? PickVisiblePage(IBrowser browser)
    {
        var pages = browser.Contexts.SelectMany(c => c.Pages).ToList();

        return pages.FirstOrDefault(p => !IsInternal(p.Url) && !string.IsNullOrWhiteSpace(p.Url))
               ?? pages.FirstOrDefault(p => !IsInternal(p.Url))
               // 全是内部页时退回第一个"还活着"的页：至少能给出可读的原因，而不是一句"没页面"
               ?? pages.FirstOrDefault(p => !p.IsClosed);

        static bool IsInternal(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return true;
            return url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("extension://", StringComparison.OrdinalIgnoreCase)
                || url.Contains("background", StringComparison.OrdinalIgnoreCase)
                || url == "about:blank";
        }
    }

    private static string SafeUrl(IPage page)
    {
        try { return page.Url ?? ""; } catch { return ""; }
    }

    private bool IsExpired()
        => _lastUsed != DateTimeOffset.MinValue
           && DateTimeOffset.Now - _lastUsed > IdleTimeout;

    private void ReleaseCore()
    {
        try { _browser?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        try { _playwright?.Dispose(); } catch { }

        _browser = null;
        _playwright = null;
        _page = null;
        CurrentUrl = "";
    }

    public void Dispose() => ReleaseCore();
}
