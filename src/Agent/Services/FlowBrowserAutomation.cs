using Core.Interfaces;
using Agent.Tools;
using Microsoft.Playwright;
using System.Text.RegularExpressions;

namespace Agent.Services;

/// <summary>
/// IFlowAutomation 的 Playwright 实现：优先复用调试端口 9222 的浏览器并新开标签页，
/// 失败时回退到独立启动 Chromium。所有页面动作复用 PlaywrightTools 的 iframe 自愈能力。
/// </summary>
public sealed class FlowBrowserAutomation : IFlowAutomation
{
    private readonly IPerfTestService _perfTestService;
    private readonly SemaphoreSlim _readyGate = new(1, 1);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private IPage? _page;
    private PlaywrightTools? _tools;
    private bool _ownsBrowser;
    private bool _isHeadless;

    private string? _pendingToken;
    private IReadOnlyList<FlowCookie> _pendingCookies = Array.Empty<FlowCookie>();
    private string _pendingBaseUrl = "";
    private bool _authInitScriptInstalled;

    public FlowBrowserAutomation(IPerfTestService perfTestService)
    {
        _perfTestService = perfTestService;
    }

    public bool IsAvailable => true;

    public string CurrentUrl => _page?.Url ?? "";

    public async Task<FlowAutomationResult> EnsureReadyAsync(string browserType, CancellationToken ct)
    {
        if (_page != null && !_page.IsClosed)
            return FlowAutomationResult.Ok("浏览器已就绪");

        await _readyGate.WaitAsync(ct);
        try
        {
            if (_page != null && !_page.IsClosed)
                return FlowAutomationResult.Ok("浏览器已就绪");

            _playwright ??= await Playwright.CreateAsync();

            bool wantHeadless = browserType?.Contains("headless", StringComparison.OrdinalIgnoreCase) == true;

            // 0) 浏览器进程还在（页面被 SUT 关掉/CloseBrowser）→ 直接补一个新标签页，避免重复启动
            if (_browser != null && _browser.IsConnected && _isHeadless == wantHeadless)
            {
                try
                {
                    var existingContext = _browser.Contexts.FirstOrDefault();
                    _page = existingContext != null
                        ? await existingContext.NewPageAsync()
                        : await _browser.NewPageAsync();
                }
                catch
                {
                    _page = null;
                }
            }

            // 1) 优先连接 TestStudio 已开的 WebView2（CDP 9222），只新建标签页，不干扰主界面
            if (!wantHeadless && _page == null)
            {
                try
                {
                    _browser = await _playwright.Chromium.ConnectOverCDPAsync(
                        "http://127.0.0.1:9222",
                        new BrowserTypeConnectOverCDPOptions { Timeout = 4_000 });

                    var context = _browser.Contexts.FirstOrDefault();
                    if (context != null)
                    {
                        _page = await context.NewPageAsync();
                        _ownsBrowser = false;
                    }
                }
                catch
                {
                    _page = null;
                    _browser = null;
                }
            }

            // 2) CDP 不可用（或指定 Headless）时独立启动 Chromium
            if (_page == null)
            {
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = wantHeadless,
                    Args = wantHeadless
                        ? new[] { "--ignore-certificate-errors" }
                        : new[] { "--start-maximized", "--ignore-certificate-errors" }
                });
                var context = await _browser.NewContextAsync(new BrowserNewContextOptions
                {
                    IgnoreHTTPSErrors = true
                });
                _page = await context.NewPageAsync();
                _ownsBrowser = true;
                _isHeadless = wantHeadless;
            }

            _tools = new PlaywrightTools(_perfTestService);
            _tools.SetPage(_page);
            _tools._config.IgnoreHttpsErrors = true;
            _tools._config.ScreenshotOnFailure = false;

            await ApplyPendingAuthAsync(ct);

            return FlowAutomationResult.Ok($"浏览器已就绪 ({browserType})");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            await ResetAsync();
            return FlowAutomationResult.Fail(
                $"浏览器启动失败: {ex.Message}。请确认 WebView2 调试端口 9222 已开启，或已安装 Playwright Chromium。");
        }
        finally
        {
            _readyGate.Release();
        }
    }

    public async Task<FlowAutomationResult> NavigateAsync(string url, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        var result = await _tools!.NavigateAsync(url, ct);
        if (!result.Contains("[导航成功]"))
            return FlowAutomationResult.Fail(Clean(result));

        // 导航后再注入一次：SetAuth 若发生在 about:blank，localStorage 当时不可写
        await ApplyPendingAuthAsync(ct);
        return FlowAutomationResult.Ok(Clean(result));
    }

    public async Task<FlowAutomationResult> FindElementAsync(string selector, int timeoutMs, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        return await WithFrameRetryAsync(
            () => _tools!.SmartWaitForSelector(selector, "attached", Math.Max(timeoutMs, 1000).ToString(), ct),
            r => r.Contains("[等待元素成功]"),
            $"找到元素: {selector}", ct);
    }

    public async Task<FlowAutomationResult> ClickAsync(string selector, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        return await WithFrameRetryAsync(
            () => _tools!.SmartClick(selector, token: ct),
            r => r.Contains("[点击成功]"),
            $"已点击: {selector}", ct);
    }

    public async Task<FlowAutomationResult> InputAsync(string selector, string value, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        return await WithFrameRetryAsync(
            () => _tools!.SmartType(selector, value, token: ct),
            r => r.Contains("[输入成功]"),
            $"已输入: {value}", ct);
    }

    public async Task<FlowAutomationResult> SelectAsync(string selector, string value, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        var native = await _tools!.SmartSelectOption(selector, value, value, token: ct);
        if (native.Contains("[选择选项成功]"))
            return FlowAutomationResult.Ok(Clean(native));

        // Element UI 等自定义下拉：点击触发器 → 按文本点选项
        var open = await _tools.SmartClick(selector, token: ct);
        if (open.Contains("[点击成功]"))
        {
            var option = await _tools.ClickByText(value, "li", scope: "page", token: ct);
            if (!HasFailure(option))
                return FlowAutomationResult.Ok($"已选择: {value} @ {selector}");

            var option2 = await _tools.SmartClick($".el-select-dropdown__item:has-text(\"{EscapeCss(value)}\")", token: ct);
            if (!HasFailure(option2))
                return FlowAutomationResult.Ok($"已选择: {value} @ {selector}");
        }

        return FlowAutomationResult.Fail(Clean(native));
    }

    public async Task<FlowAutomationResult> UploadAsync(string selector, string filePath, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        var result = await _tools!.SmartSetInputFiles(selector, filePath, ct);
        return result.Contains("[上传文件成功]")
            ? FlowAutomationResult.Ok(Clean(result))
            : FlowAutomationResult.Fail(Clean(result));
    }

    public async Task<FlowAutomationResult> WaitForElementAsync(string selector, int timeoutMs, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        return await WithFrameRetryAsync(
            () => _tools!.SmartWaitForSelector(selector, "visible", Math.Max(timeoutMs, 1000).ToString(), ct),
            r => r.Contains("[等待元素成功]"),
            $"元素已出现: {selector}", ct);
    }

    public async Task<FlowAutomationResult> ScrollAsync(string selector, string direction, int amount, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        if (!string.IsNullOrWhiteSpace(selector))
        {
            var result = await _tools!.SmartScrollIntoView(selector, ct);
            return result.Contains("[滚动成功]")
                ? FlowAutomationResult.Ok(Clean(result))
                : FlowAutomationResult.Fail(Clean(result));
        }

        try
        {
            int delta = direction.Equals("Up", StringComparison.OrdinalIgnoreCase)
                ? -Math.Abs(amount) : Math.Abs(amount);
            await _tools!._page!.Mouse.WheelAsync(0, delta);
            await Task.Delay(200, ct);
            return FlowAutomationResult.Ok($"已页面滚动 {delta}px");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return FlowAutomationResult.Fail($"页面滚动失败: {ex.Message}");
        }
    }

    public async Task<FlowAutomationResult> GetTextAsync(string selector, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        string target = string.IsNullOrWhiteSpace(selector) ? "body" : selector;
        var result = await _tools!.SmartGetText(target, token: ct);

        if (HasFailure(result))
        {
            var retried = await WithFrameRetryAsync(
                () => _tools!.SmartGetText(target, token: ct),
                r => !HasFailure(r),
                "", ct);
            return retried.Success
                ? FlowAutomationResult.Ok($"获取文本成功: {Trim(retried.Value ?? "")}", retried.Value)
                : FlowAutomationResult.Fail(Clean(result));
        }

        return FlowAutomationResult.Ok($"获取文本成功: {Trim(result)}", result.Trim());
    }

    public async Task<FlowAutomationResult> GetAttributeAsync(string selector, string attribute, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        var result = await _tools!.GetAttribute(selector, attribute, token: ct);
        if (HasFailure(result))
            return FlowAutomationResult.Fail(Clean(result));

        int idx = result.LastIndexOf(" = ", StringComparison.Ordinal);
        string? value = idx >= 0 ? result[(idx + 3)..].Trim() : null;
        return FlowAutomationResult.Ok(Clean(result), value);
    }

    public async Task<FlowAutomationResult> ScreenshotAsync(string path, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        string fileName = string.IsNullOrWhiteSpace(path)
            ? $"flow-{DateTime.Now:yyyyMMdd_HHmmss}.png"
            : path;

        // PlaywrightTools 固定写到 BaseDirectory/Screenshots/<filename>，这里提前建好子目录
        try
        {
            string fullPath = Path.Combine(
                Core.Services.DataRoot.AgentScreenshots, fileName);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch { /* 非法路径交给工具报错 */ }

        var result = await _tools!.SmartScreenshot(fileName, ct);
        if (!result.Contains("[截图成功]"))
            return FlowAutomationResult.Fail(Clean(result));

        int idx = result.LastIndexOf(": ", StringComparison.Ordinal);
        string savedPath = idx >= 0 ? result[(idx + 2)..].Trim() : fileName;
        return FlowAutomationResult.Ok(Clean(result), savedPath);
    }

    public async Task<FlowAutomationResult> SwitchFrameAsync(string target, bool byUrl, CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        var result = byUrl
            ? await _tools!.SwitchToFrameByUrl(target, ct)
            : await _tools!.SwitchToIframe(target, token: ct);

        return HasFailure(result) || result.Contains("无效")
            ? FlowAutomationResult.Fail(Clean(result))
            : FlowAutomationResult.Ok(Clean(result));
    }

    public async Task<FlowAutomationResult> SwitchToMainFrameAsync(CancellationToken ct)
    {
        var ready = await EnsureReadyAsync("Chromium", ct);
        if (!ready.Success) return ready;

        var result = await _tools!.SwitchToMainFrame();
        return HasFailure(result)
            ? FlowAutomationResult.Fail(Clean(result))
            : FlowAutomationResult.Ok(Clean(result));
    }

    public async Task<FlowAutomationResult> SetAuthAsync(
        string? token,
        IReadOnlyList<FlowCookie> cookies,
        string baseUrl,
        CancellationToken ct)
    {
        _pendingToken = token;
        _pendingCookies = cookies;
        _pendingBaseUrl = baseUrl;

        if (_page == null || _page.IsClosed || _tools == null)
            return FlowAutomationResult.Ok("鉴权信息已缓存，浏览器就绪后自动注入");

        try
        {
            await ApplyPendingAuthAsync(ct);
            return FlowAutomationResult.Ok("鉴权信息已注入浏览器");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return FlowAutomationResult.Fail($"鉴权信息注入失败: {ex.Message}");
        }
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        try
        {
            if (_page != null && !_page.IsClosed)
                await _page.CloseAsync();
        }
        catch { /* 页面可能已被 SUT 关闭 */ }

        var owns = _ownsBrowser;
        var browser = _browser;
        var playwright = _playwright;

        _page = null;
        _tools = null;
        _browser = null;
        _playwright = null;
        _ownsBrowser = false;
        _isHeadless = false;
        _authInitScriptInstalled = false;

        try
        {
            if (owns && browser != null)
                await browser.CloseAsync();
        }
        catch { }

        try { playwright?.Dispose(); } catch { }

        await Task.CompletedTask;
    }

    private async Task InstallAuthInitScriptAsync()
    {
        if (_authInitScriptInstalled || string.IsNullOrEmpty(_pendingToken))
            return;
        if (_page == null || _page.IsClosed)
            return;

        string tokenJson = System.Text.Json.JsonSerializer.Serialize(_pendingToken);
        string script =
            "(function(){try{var t=" + tokenJson + ";" +
            "var keys=['token','access_token','Authorization','Admin-Token','X-Token'];" +
            "for(var i=0;i<keys.length;i++){var k=keys[i];" +
            "try{localStorage.setItem(k,t)}catch(e){}" +
            "try{sessionStorage.setItem(k,t)}catch(e){}}" +
            "}catch(e){}})();";

        await _page.Context.AddInitScriptAsync(script);
        _authInitScriptInstalled = true;
    }

    private bool CanUsePageStorage()
    {
        if (_page == null || _page.IsClosed) return false;
        if (!Uri.TryCreate(_page.Url, UriKind.Absolute, out var pageUri)) return false;
        if (pageUri.Scheme is not ("http" or "https")) return false;
        if (string.IsNullOrWhiteSpace(_pendingBaseUrl)) return true;
        if (!Uri.TryCreate(_pendingBaseUrl, UriKind.Absolute, out var baseUri)) return true;

        return string.Equals(
            pageUri.GetLeftPart(UriPartial.Authority),
            baseUri.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplyPendingAuthAsync(CancellationToken ct)
    {
        if (_page == null || _page.IsClosed)
            return;

        if (!string.IsNullOrEmpty(_pendingToken))
        {
            try
            {
                await _page.SetExtraHTTPHeadersAsync(new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer {_pendingToken}"
                });

                // 关键：SPA 在文档加载时就读 localStorage，必须在导航前挂 init script，
                // 否则 Login→Navigate 的顺序下 token 注入永远晚一步（页面已跳登录页）。
                await InstallAuthInitScriptAsync();

                if (CanUsePageStorage())
                {
                    await _page.EvaluateAsync(
                        @"t => {
                            const keys = ['token','access_token','Authorization','Admin-Token','X-Token'];
                            for (const k of keys) {
                                try { localStorage.setItem(k, t); } catch {}
                                try { sessionStorage.setItem(k, t); } catch {}
                            }
                        }",
                        _pendingToken);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* about:blank 等场景下存储不可用，交由 init script 在目标页执行 */ }
        }

        if (_pendingCookies.Count == 0)
            return;

        string cookieUrl = !string.IsNullOrWhiteSpace(_pendingBaseUrl)
            ? _pendingBaseUrl
            : _page.Url;

        if (!Uri.TryCreate(cookieUrl, UriKind.Absolute, out var baseUri))
            return;

        var cookies = _pendingCookies
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .Select(c => new Cookie
            {
                Name = c.Name,
                Value = c.Value,
                Url = baseUri.GetLeftPart(UriPartial.Authority) + (string.IsNullOrEmpty(c.Path) ? "/" : c.Path),
                Path = string.IsNullOrEmpty(c.Path) ? "/" : c.Path,
                Secure = c.Secure,
                HttpOnly = c.HttpOnly,
                Expires = c.Expires.HasValue
                    ? new DateTimeOffset(c.Expires.Value.ToUniversalTime()).ToUnixTimeSeconds()
                    : -1
            })
            .ToList();

        if (cookies.Count > 0)
        {
            try { await _page.Context.AddCookiesAsync(cookies); }
            catch (OperationCanceledException) { throw; }
            catch { /* cookie 域不匹配时忽略，HTTP 流程仍可继续 */ }
        }
    }

    private async Task<FlowAutomationResult> WithFrameRetryAsync(
        Func<Task<string>> action,
        Func<string, bool> success,
        string successMessage,
        CancellationToken ct)
    {
        string result;
        try { result = await action(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return FlowAutomationResult.Fail(ex.Message); }

        if (success(result))
            return FlowAutomationResult.Ok(
                string.IsNullOrEmpty(successMessage) ? Clean(result) : successMessage,
                string.IsNullOrEmpty(successMessage) ? result.Trim() : null);

        // 选择器可能位于业务 iframe 内：切到第一个可见 iframe 后重试一次
        if (!_tools!.IsInIframe)
        {
            var switched = await _tools.SwitchToIframe("", token: ct);
            if (!HasFailure(switched))
            {
                try
                {
                    var retried = await action();
                    if (success(retried))
                        return FlowAutomationResult.Ok(
                            string.IsNullOrEmpty(successMessage) ? Clean(retried) : successMessage,
                            string.IsNullOrEmpty(successMessage) ? retried.Trim() : null);
                    result = retried;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { return FlowAutomationResult.Fail(ex.Message); }
            }
        }

        return FlowAutomationResult.Fail(Clean(result));
    }

    private async Task ResetAsync()
    {
        try
        {
            if (_page != null && !_page.IsClosed)
                await _page.CloseAsync();
        }
        catch { }

        try
        {
            if (_ownsBrowser && _browser != null)
                await _browser.CloseAsync();
        }
        catch { }

        try { _playwright?.Dispose(); } catch { }

        _page = null;
        _tools = null;
        _browser = null;
        _playwright = null;
        _ownsBrowser = false;
        _isHeadless = false;
        _authInitScriptInstalled = false;
    }

    private static bool HasFailure(string text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        return text.Contains("[失败]")
               || text.Contains("[作用域错误]")
               || text.Contains("[导航失败]")
               || text.Contains("[点击失败]")
               || text.Contains("[输入失败]")
               || text.Contains("[获取文本失败]")
               || text.Contains("[等待元素失败]")
               || text.Contains("[等待弹窗显示失败]")
               || text.Contains("[选择选项失败]")
               || text.Contains("[截图失败]")
               || text.Contains("[滚动失败]")
               || text.Contains("[文件上传失败]")
               || text.Contains("[文件不存在]")
               || text.Contains("[错误]")
               || text.Contains("[异常]")
               || text.Contains("工具执行异常")
               || text.Contains("未知工具");
    }

    private static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return Regex.Replace(text.Trim(), @"\s+", " ");
    }

    private static string Trim(string text)
        => text.Length <= 120 ? text : text[..120] + "...";

    private static string EscapeCss(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
