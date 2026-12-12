using Core.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.IO;

namespace Shared.Services.Canvas;

/// <summary>
/// <see cref="ICanvasHost"/> 的 WPF + WebView2 实现（全仓唯一一份）。
///
/// ★ 本文件是**接缝的唯一落点**：所有 WebView2 专属知识（环境创建、虚拟主机映射、
///   缓存绕过、打印设置、事件签名）都收在这里。ViewModel / View 一律不得再出现
///   <c>CoreWebView2</c>。
///
/// ★ 迁入本类时一并保留了以下历史坑位（它们各自对应一次线上事故，不要当成冗余注释删掉）：
///   ① 只引导一次 —— Loaded 会随视图重激活反复触发，重复 Navigate 会把刚渲染好的
///      图纸整页撕掉（症状：资源管理器双击打开空白 / 首次双击空白第二次才正常）。
///   ② no-store 资源过滤 —— 只给 index.html 加 ?_ts 只能绕过**文档**缓存，js/css 子资源
///      仍走 WebView2 持久缓存，导致"改了前端重启产品还是旧文件"。
///   ③ 强制 cache-bust —— 同上，重启产品也不清缓存。
///   ④ 虚拟主机映射 —— 必须 EnsureCoreWebView2Async 之后再调用。
/// </summary>
public sealed class WebView2CanvasHost : ICanvasHost, IDisposable
{
    private readonly WebView2 _webView;
    private readonly CanvasHostOptions _options;
    private readonly string _webRoot;

    private CoreWebView2? _core;
    private bool _booted;
    private bool _disposed;

    /// <summary>
    /// </summary>
    /// <param name="webView">已放入可视树的 WebView2 控件。</param>
    /// <param name="options">虚拟主机名、前端子目录等；缺省 = 电气画布。</param>
    public WebView2CanvasHost(WebView2 webView, CanvasHostOptions? options = null)
    {
        _webView = webView ?? throw new ArgumentNullException(nameof(webView));
        _options = options ?? new CanvasHostOptions();

        // ★ 兼容两种部署：整包运行（bin 下有 wwwroot）与单模块 bin（需回落到模块目录）。
        var candidates = new[]
        {
            _options.WebRoot,
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot", _options.WebSubDirectory),
            Path.Combine(AppContext.BaseDirectory, "wwwroot", _options.WebSubDirectory),
        };
        _webRoot = candidates
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p!))
            .FirstOrDefault(Directory.Exists) ?? Path.GetFullPath(candidates[1]!);
    }

    /// <inheritdoc />
    /// <remarks>只读字段，不触碰 DispatcherObject —— AI 桥 / 本地 API 会从后台线程轮询。</remarks>
    public bool IsReady => _core != null;

    /// <inheritdoc />
    public bool IsBooted => _booted;

    /// <inheritdoc />
    public event EventHandler<string>? MessageReceived;

    /// <inheritdoc />
    public event EventHandler<bool>? NavigationCompleted;

    /// <inheritdoc />
    public async Task<bool> InitializeAsync()
    {
        if (_disposed) return false;

        if (_core == null)
        {
            try
            {
                await _webView.EnsureCoreWebView2Async(await WebView2EnvironmentProvider.GetDefaultAsync());
            }
            catch (Exception ex)
            {
                // 运行时不匹配 / 用户数据目录被占用等：返回 false 让调用方提示，
                // 而不是把异常抛进视图的 async void（那会直接崩进程）。
                LogService.Instance.AddLog(nameof(WebView2CanvasHost), $"WebView2 环境创建失败: {ex.Message}", "error");
                return false;
            }
            _core = _webView.CoreWebView2;
            if (_core == null) return false;

            // ★ 开启 DevTools（与 Monaco / Html / Setting 等模块一致）：
            //   前端调走线手柄等视觉参数时需要"改 wwwroot → F12 → 看效果"的快速迭代。
            _core.Settings.AreDevToolsEnabled = _options.EnableDevTools;

            // ★ MindFlow 关闭 F5 / Ctrl+R：整页 reload 会把正在编辑的文档状态
            //   （撤销栈、未保存改动、面板状态）连同画布一起撕掉。电气画布保持默认，
            //   由前端 keydown 拦截（关掉会连带影响画布内 F5 / Ctrl+F）。
            if (_options.DisableBrowserAcceleratorKeys)
                _core.Settings.AreBrowserAcceleratorKeysEnabled = false;

            _core.WebMessageReceived += OnCoreWebMessageReceived;
            _core.NavigationCompleted += OnCoreNavigationCompleted;

            MapVirtualHost(_core);
            if (_options.BypassSubResourceCache) InstallNoStoreResourceFilter(_core);
        }

        if (_booted) return true;
        _booted = true;

        // ★ 每次引导强制 cache-bust：WebView2 对虚拟主机的 JS 有持久缓存，
        //   重启产品也不清 ⇒ 前端修复永远不生效。
        _core.Navigate($"https://{_options.VirtualHost}/{_options.EntryPath}?_ts={DateTime.UtcNow.Ticks}");
        return true;
    }

    /// <inheritdoc />
    public async Task<string> ExecuteScriptAsync(string script)
    {
        var core = _core;
        if (core == null || _disposed)
        {
            LogService.Instance.AddLog(nameof(WebView2CanvasHost), "画布未就绪，已跳过脚本执行", "debug");
            return "null";
        }
        return await core.ExecuteScriptAsync(script);
    }

    /// <inheritdoc />
    public async Task<string?> TryExecuteScriptAsync(string script)
    {
        var core = _core;
        if (core == null || _disposed) return null;
        return await core.ExecuteScriptAsync(script);
    }

    /// <inheritdoc />
    public void Focus()
    {
        try { _webView.Focus(); } catch { /* 视图未加载时忽略 */ }
    }

    /// <inheritdoc />
    public async Task<bool> PrintToPdfAsync(string filePath, CanvasPrintOptions options)
    {
        var core = _core;
        if (core == null || _disposed) return false;

        var settings = core.Environment.CreatePrintSettings();
        settings.Orientation = options.Landscape
            ? CoreWebView2PrintOrientation.Landscape
            : CoreWebView2PrintOrientation.Portrait;
        // ★ 横向模式下 PageWidth 必须大于 PageHeight，否则会被按纵向裁掉。
        settings.PageWidth = options.PageWidthInches;
        settings.PageHeight = options.PageHeightInches;
        settings.MarginTop = options.MarginTop;
        settings.MarginBottom = options.MarginBottom;
        settings.MarginLeft = options.MarginLeft;
        settings.MarginRight = options.MarginRight;
        settings.ShouldPrintBackgrounds = options.PrintBackgrounds;
        settings.ShouldPrintHeaderAndFooter = options.PrintHeaderAndFooter;

        return await core.PrintToPdfAsync(filePath, settings);
    }

    private void OnCoreWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? json = null;
        try { json = e.TryGetWebMessageAsString(); }
        catch (Exception ex)
        {
            LogService.Instance.AddLog(nameof(WebView2CanvasHost), $"读取画布消息失败: {ex.Message}", "error");
            return;
        }
        if (string.IsNullOrEmpty(json)) return;
        MessageReceived?.Invoke(this, json);
    }

    private void OnCoreNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        => NavigationCompleted?.Invoke(this, e.IsSuccess);

    /// <summary>把前端目录挂到 <c>https://{VirtualHost}</c> —— 必须是 ES 模块/CORS 友好的源。</summary>
    private void MapVirtualHost(CoreWebView2 core)
    {
        try
        {
            core.SetVirtualHostNameToFolderMapping(
                _options.VirtualHost, _webRoot, CoreWebView2HostResourceAccessKind.Allow);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog(nameof(WebView2CanvasHost), $"虚拟主机映射失败: {ex.Message}", "error");
        }
    }

    /// <summary>
    /// 接管虚拟主机下的全部子资源：直接从磁盘读、以 no-store 返回，
    /// 保证每次启动都加载最新前端。异常时 return，回落到虚拟主机映射，行为不劣化。
    /// </summary>
    private void InstallNoStoreResourceFilter(CoreWebView2 core)
    {
        try
        {
            core.AddWebResourceRequestedFilter(
                $"https://{_options.VirtualHost}/*", CoreWebView2WebResourceContext.All);

            core.WebResourceRequested += (_, e) =>
            {
                try
                {
                    var uri = new Uri(e.Request.Uri);
                    var rel = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))
                        .Replace('/', Path.DirectorySeparatorChar);
                    if (string.IsNullOrWhiteSpace(rel)) return;

                    var full = Path.GetFullPath(Path.Combine(_webRoot, rel));
                    // ★ 目录穿越防护：拼出来的路径必须仍在 _webRoot 之下。
                    if (!full.StartsWith(_webRoot, StringComparison.OrdinalIgnoreCase)) return;
                    if (!File.Exists(full)) return;

                    var stream = new MemoryStream(File.ReadAllBytes(full));
                    e.Response = core.Environment.CreateWebResourceResponse(
                        stream, 200, "OK",
                        "Content-Type: " + MimeOf(full) +
                        "\r\nCache-Control: no-store, no-cache, must-revalidate\r\nPragma: no-cache");
                }
                catch { /* 回落虚拟主机映射 */ }
            };
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog(nameof(WebView2CanvasHost), $"no-store 过滤安装失败: {ex.Message}", "warn");
        }
    }

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".js" => "application/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        _ => "application/octet-stream",
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var core = _core;
        if (core != null)
        {
            try { core.WebMessageReceived -= OnCoreWebMessageReceived; } catch { }
            try { core.NavigationCompleted -= OnCoreNavigationCompleted; } catch { }
        }
        _core = null;
        _booted = false;
    }
}

/// <summary>
/// 宿主装配参数。默认值 = 电气原理图画布（历史行为，改默认等于改线上，别乱动）。
/// </summary>
public sealed class CanvasHostOptions
{
    /// <summary>虚拟主机名（必须是 <c>https://</c> 下的合法域名，例如 electrical.studio）。</summary>
    public string VirtualHost { get; init; } = "electrical.studio";

    /// <summary><c>{BaseDirectory}/wwwroot/</c> 下的子目录名，例如 Electrical / MindFlow。</summary>
    public string WebSubDirectory { get; init; } = "Electrical";

    /// <summary>显式指定前端根目录（优先于 WebSubDirectory；测试与特殊部署用）。</summary>
    public string? WebRoot { get; init; }

    /// <summary>入口页。</summary>
    public string EntryPath { get; init; } = "index.html";

    /// <summary>开启 F12 DevTools（前端调参需要）。</summary>
    public bool EnableDevTools { get; init; } = true;

    /// <summary>
    /// 禁用浏览器加速键（F5 / Ctrl+R / Backspace 后退）。
    /// ★ 仅当"整页 reload 会破坏文档状态"时打开（MindFlow 打开）；
    ///   电气画布保持默认，否则会连带禁掉画布内的 F5 / Ctrl+F。
    /// </summary>
    public bool DisableBrowserAcceleratorKeys { get; init; }

    /// <summary>给 js/css 子资源装 no-store 过滤（防"改了前端重启还是旧文件"）。</summary>
    public bool BypassSubResourceCache { get; init; } = true;
}
