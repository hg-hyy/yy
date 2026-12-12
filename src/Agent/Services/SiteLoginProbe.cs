using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.Models;
using Core.Services;

namespace Agent.Services;

/// <summary>
/// 「登录验证」：用产品自带的浏览器真实提交一次登录，回答 <see cref="SiteConnectivityProbe"/>
/// 回答不了的那个问题——**账号口令对不对**。
///
/// <para><b>为什么必须做这一步</b>（2026-11-18 实测）：站点可达、登录页正常、配置全填，
/// 但口令错一个字符，跑批要 9 分钟才在第一轮登录失败处暴露，报告写的是
/// 「未检测到登录表单且页面状态不明」——真正的原因（口令错）一个字都不提。
/// 检测本身只要 10~20 秒。</para>
///
/// <para><b>为什么接 CDP 而不是自己起浏览器</b>：产品交付形态是内嵌 WebView2，
/// 自起一个 Playwright Chromium 既不代表用户看到的东西，也可能在客户机上缺二进制。
/// 接 CDP 还有个额外好处：登录态会留在那个浏览器里，检测完直接跑用例就不用再登一次。</para>
///
/// <para><b>不可用时不报错</b>：功能测试页没打开时 9222 没有监听，这里返回
/// <see cref="SiteProbeStatus.Skip"/> 并说明"打开功能测试页后可重测"，
/// 不能因为"没开浏览器"就判成"站点不通"。</para>
/// </summary>
public static class SiteLoginProbe
{
    /// <summary>产品 WebView2 / moli 的默认 CDP 端口.</summary>
    public const int DefaultCdpPort = 9222;

    /// <summary>
    /// 同一 (地址, 用户名) 登录失败后的冷却时间。
    ///
    /// <para><b>为什么必须有</b>（2026-11-18 亲身踩到）：这套 SUT 对失败登录是静默拒绝，
    /// 但**连续失败会触发服务端风控** —— 实测错口令 3 次后，正确口令也再进不去，
    /// 而且页面不弹任何提示（连滑块都在某次交互后就不再现了）。
    /// 检测按钮点起来很轻松，用户连点三五次就足以把账号拖进风控，
    /// 然后他会以为"产品检测坏了"或者"口令错了"，两者都不对。</para>
    /// </summary>
    public static TimeSpan FailureCooldown { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>按 (地址|用户名) 记最近一次登录失败时间.用并发字典:检测可能被连点.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> RecentFailures = new();

    /// <summary>测试/脚本可显式清空冷却记录（产品里不需要）.</summary>
    public static void ResetCooldown() => RecentFailures.Clear();

    /// <summary>登录后判定"已登录"的默认 URL 路径片段（站点配置给了就用站点的）.</summary>
    private static readonly string[] DefaultLoggedInPaths =
        { "/index", "/scwg", "/home", "/dashboard", "/main", "/Todo" };

    /// <summary>登录后 body 里必然出现的文字（中文 + 英文，覆盖两种语言渲染）.</summary>
    private static readonly string[] LoggedInKeywords =
        { "超级管理员", "系统概览", "设备信息", "个人中心", "登出", "退出", "Logout", "Sign out" };

    /// <summary>登录失败提示——命中即判定口令错，比"超时"精确得多.</summary>
    private static readonly string[] LoginErrorKeywords =
        { "用户名或密码错误", "账号不存在", "密码错误", "用户名或密码不正确", "Invalid username or password", "Login failed" };

    /// <summary>CDP 是否在监听（只看端口上的 HTTP 接口，不建立 Playwright 连接）.</summary>
    public static async Task<bool> IsCdpAvailableAsync(int cdpPort, CancellationToken ct = default)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,                       // 本机系统代理会拦内网/本地端口
                ConnectTimeout = TimeSpan.FromSeconds(2),
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            using var resp = await http.GetAsync($"http://127.0.0.1:{cdpPort}/json/version", ct)
                                      .ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 真实登录一次.返回一步结论（Pass/Warn/Fail/Skip），不抛异常.
    /// </summary>
    /// <param name="cdpPort">产品浏览器 CDP 端口.</param>
    /// <param name="url">登录页地址.</param>
    /// <param name="userName">登录名.</param>
    /// <param name="password">口令.</param>
    /// <param name="log">进度回调（UI 上显示"正在提交登录…"这类）.</param>
    public static async Task<SiteProbeStep> TryAsync(
        int cdpPort, string url, string userName, string password,
        Action<string>? log = null, CancellationToken ct = default, TimeSpan? cooldown = null)
    {
        const string name = "登录验证";

        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
        {
            return new SiteProbeStep(name, SiteProbeStatus.Skip, "未填写账号或口令，跳过登录验证");
        }

        // ★ 冷却：刚失败过就不再提交。连续提交会把账号推进风控（实测 3 次就进），
        //   而风控之后**正确口令也登不进去**，用户会误以为"产品检测坏了"或"口令错了"。
        var key = (url ?? "").Trim() + "|" + (userName ?? "").Trim();
        var cd = cooldown ?? FailureCooldown;
        if (cd > TimeSpan.Zero
            && RecentFailures.TryGetValue(key, out var lastFail)
            && DateTime.UtcNow - lastFail < cd)
        {
            var wait = cd - (DateTime.UtcNow - lastFail);
            return new SiteProbeStep(name, SiteProbeStatus.Skip,
                $"距上次登录失败不到 {cd.TotalMinutes:F0} 分钟（再等 {wait.TotalMinutes:F0} 分钟）。"
                + "为避免连续失败触发站点风控，本次不重复提交 —— 该站点一旦进风控，正确口令也登不进去");
        }

        if (!await IsCdpAvailableAsync(cdpPort, ct).ConfigureAwait(false))
        {
            return new SiteProbeStep(name, SiteProbeStatus.Skip,
                $"浏览器未启动（CDP {cdpPort} 无监听）。打开「功能测试」页后再点一次，可验证账号口令");
        }

        Microsoft.Playwright.IPlaywright? pw = null;
        string stage = "接入浏览器";
        try
        {
            log?.Invoke("正在接入产品浏览器…");
            pw = await Microsoft.Playwright.Playwright.CreateAsync().ConfigureAwait(false);
            var browser = await pw.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{cdpPort}")
                                     .ConfigureAwait(false);

            var page = browser.Contexts.SelectMany(c => c.Pages)
                             .FirstOrDefault(p => !p.Url.StartsWith("extension://", StringComparison.Ordinal))
                        ?? await browser.Contexts[0].NewPageAsync().ConfigureAwait(false);

            var profile = SiteProfile.Current ?? new SiteProfile();

            stage = "打开登录页";
            log?.Invoke($"正在打开 {url} …");
            await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions
            {
                WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded,
                Timeout = 25_000,
            }).ConfigureAwait(false);

            // 语言不对时，连登录表单都找不到（实测：moli 上渲染英文 placeholder）
            stage = "语言对齐";
            await AlignLanguageAsync(page, profile, url, ct).ConfigureAwait(false);

            // ★★ 必须预热布局：无头引擎（moli）按需建布局树，不截图就
            //   getBoundingClientRect 全 0 ⇒ Playwright 判"不可见" ⇒ Fill 一直重试到 30s 超时，
            //   报出来是「Timeout 30000ms exceeded」，看着像站点慢，其实是几何没算。
            //   innerText 同理为空（实测同一页预热前 0 字、预热后 49 字）。
            stage = "预热布局";
            await WarmLayoutAsync(page).ConfigureAwait(false);

            // ① 已经是登录态：不用再登，直接算通过（并说明，避免用户以为"没验口令"）
            if (IsLoggedIn(page.Url, await SafeBodyTextAsync(page).ConfigureAwait(false), profile))
            {
                return new SiteProbeStep(name, SiteProbeStatus.Pass,
                    "当前浏览器已是登录态（未重复提交口令）。若要验证口令本身，请先在功能测试页退出登录");
            }

            // ② 风控滑块：**连续提交失败会触发，触发了就一定登不进去**
            //    实测该 SUT 在 3 次错口令后弹出 verifybox 滑块，此后即使口令正确也一直停在登录页。
            //    此时若继续提交，只会把失败次数越堆越高（可能锁账号），所以必须先停手。
            stage = "检查风控滑块";
            if (await HasRiskSliderAsync(page).ConfigureAwait(false))
            {
                return new SiteProbeStep(name, SiteProbeStatus.Warn,
                    "站点已弹出滑块验证（连续登录失败会触发风控），自动检测无法完成。"
                    + "请在「功能测试」页手动登录一次（或等几分钟风控解除）后再重测。"
                    + "**在此状态下不要反复点检测**——每次提交都会继续累积失败次数");
            }

            // ③ 找表单
            stage = "查找登录表单";
            log?.Invoke("正在填写登录表单…");
            var userBox = page.Locator(profile.UserSelector).First;
            if (await userBox.CountAsync().ConfigureAwait(false) == 0)
            {
                return new SiteProbeStep(name, SiteProbeStatus.Warn,
                    $"没找到登录名输入框（选择器：{profile.UserSelector}）。"
                    + "站点可能不是登录页，或表单选择器与该系统不匹配——到「待测站点适配」里改");
            }

            stage = "填写登录名";
            await userBox.FillAsync(userName, new Microsoft.Playwright.LocatorFillOptions { Timeout = 10_000 })
                         .ConfigureAwait(false);

            var pwdBox = page.Locator(profile.PasswordSelector).First;
            if (await pwdBox.CountAsync().ConfigureAwait(false) == 0)
            {
                return new SiteProbeStep(name, SiteProbeStatus.Warn,
                    $"没找到密码输入框（选择器：{profile.PasswordSelector}）");
            }
            stage = "填写密码";
            await pwdBox.FillAsync(password, new Microsoft.Playwright.LocatorFillOptions { Timeout = 10_000 })
                        .ConfigureAwait(false);

            // ③ 提交
            var btn = page.Locator(profile.LoginButtonSelector).First;
            if (await btn.CountAsync().ConfigureAwait(false) == 0)
            {
                return new SiteProbeStep(name, SiteProbeStatus.Warn,
                    $"没找到登录按钮（选择器：{profile.LoginButtonSelector}）");
            }

            stage = "提交登录";
            log?.Invoke("正在提交登录…");
            await btn.ClickAsync(new Microsoft.Playwright.LocatorClickOptions { Timeout = 10_000 })
                     .ConfigureAwait(false);

            // ④ 判定：**先等一个明确信号**，不要只 sleep 固定时长
            stage = "等待登录结果";
            var verdict = await WaitForLoginOutcomeAsync(page, profile, ct).ConfigureAwait(false);
            if (verdict.Status == SiteProbeStatus.Fail)
                RecentFailures[key] = DateTime.UtcNow;   // 判定失败才记冷却
            log?.Invoke("登录验证完成");
            return verdict;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 带上阶段：只说「Timeout 30000ms exceeded」对排障几乎无用，
            // 用户/agent 都得猜是网络慢还是选择器错
            return new SiteProbeStep(name, SiteProbeStatus.Warn,
                $"登录验证在「{stage}」这步没跑完（{FirstLine(ex)}）。这不代表站点不通，只代表这次没验成");
        }
        finally
        {
            // ★ 只释放 Playwright 连接，**绝不 close 浏览器**：
            //   那是产品正在用的实例，关掉等于把用户的 WebView2 页面也关了。
            //   Dispose 会断开 CDP 连接（浏览器与登录态都保留，跑用例时不用再登一次）。
            try { pw?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 页面上有没有"风控滑块/图形验证"。
    /// <para>实测该 SUT 用的是 <c>.verifybox</c> + <c>.verify-bar-area</c>（滑块拼图），
    /// 连续登录失败后出现，且出现后即使口令正确也登不进去。检测到就停手，
    /// 让人去人工完成——自动化绕过验证码既不可靠也不该做。</para>
    ///
    /// <para><b>为什么在页面里直接算几何而不是用 Playwright 的 IsVisible</b>：
    /// 实测同一时刻 <c>getBoundingClientRect</c> 是 360×284、computedStyle 全 visible，
    /// 但 Playwright 的 <c>IsVisibleAsync</c> 在这套引擎上给了 false，
    /// 结果是"滑块明明糊在脸上却判不出来"，继续提交把失败次数越堆越高。
    /// 判据用 DOM 自己的几何（宽高 + display/visibility/opacity），不依赖引擎实现。</para>
    /// </summary>
    private static async Task<bool> HasRiskSliderAsync(Microsoft.Playwright.IPage page)
    {
        try
        {
            // 返回值用字符串而不是 bool：不同引擎对 Runtime.evaluate 的布尔回传形状不一致，
            // 一旦解析失败会被 catch 吞成 false —— 那就是"滑块糊在脸上却判不出来"。
            var flag = await page.EvaluateAsync<string>(@"() => {
                const sel = '.verifybox, .verify-bar-area, [class*=verify-img-panel], [class*=captcha]';
                const hit = [...document.querySelectorAll(sel)].some(el => {
                    const r = el.getBoundingClientRect();
                    const cs = getComputedStyle(el);
                    return r.width > 50 && r.height > 20
                        && cs.display !== 'none'
                        && cs.visibility !== 'hidden'
                        && cs.opacity !== '0';
                });
                return hit ? '1' : '0';
            }").ConfigureAwait(false);
            return flag == "1";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>轮询等待"进了首页"或"出现错误提示"，最多 15 秒.</summary>
    private static async Task<SiteProbeStep> WaitForLoginOutcomeAsync(
        Microsoft.Playwright.IPage page, SiteProfile profile, CancellationToken ct)
    {
        const string name = "登录验证";
        var deadline = DateTime.UtcNow.AddSeconds(15);

        while (DateTime.UtcNow < deadline)
        {
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            await Task.Delay(700, ct).ConfigureAwait(false);

            var body = await SafeBodyTextAsync(page).ConfigureAwait(false);

            if (IsLoggedIn(page.Url, body, profile))
            {
                return new SiteProbeStep(name, SiteProbeStatus.Pass,
                    $"登录成功，已进入 {ShortUrl(page.Url)}");
            }

            var err = LoginErrorKeywords.FirstOrDefault(k =>
                body.Contains(k, StringComparison.OrdinalIgnoreCase));
            if (err is not null)
            {
                return new SiteProbeStep(name, SiteProbeStatus.Fail,
                    $"站点明确报错「{err}」—— 账号或口令不对（这是最省时间的一条判据，别再去查选择器）");
            }

            // 提交后弹出滑块 ⇒ 风控，不是口令错的确定证据（正确的口令也会被拦住）
            if (await HasRiskSliderAsync(page).ConfigureAwait(false))
            {
                return new SiteProbeStep(name, SiteProbeStatus.Warn,
                    "提交后站点弹出滑块验证（连续失败触发风控）。请在「功能测试」页手动完成滑块与登录后再重测");
            }
        }

        // 到点还没进首页：**看表单还在不在**再决定是 Fail 还是 Warn。
        // 实测该 SUT 对错口令是**静默拒绝**（不跳转、不弹提示，页面正文只剩页脚），
        // 所以"没进首页 + 表单仍在"就是确定的失败；只有"表单消失但没进首页"
        // 才是状态不明（可能在跳转、可能要安全确认）。
        bool formStillThere;
        try
        {
            formStillThere = await page.Locator(profile.UserSelector).First.CountAsync().ConfigureAwait(false) > 0;
        }
        catch
        {
            formStillThere = false;
        }

        if (formStillThere)
        {
            return new SiteProbeStep(name, SiteProbeStatus.Fail,
                "提交后 15 秒仍停在登录页、表单还在 ⇒ 账号或口令不对，**也可能被风控临时限制**"
                + "（该站点对失败登录是静默拒绝：不跳转、不提示，所以两者从页面上区分不出来）。"
                + "若确认账号口令没错：先用浏览器手动登录一次确认，再重测；"
                + "连续点检测只会让风控更严");
        }

        var tail = await SafeBodyTextAsync(page).ConfigureAwait(false);
        return new SiteProbeStep(name, SiteProbeStatus.Warn,
            $"表单已消失但 15 秒内没进首页（当前 {ShortUrl(page.Url)}，正文 {tail.Length} 字）。"
            + "可能是登录较慢/需验证码，或「已登录判据」不覆盖该系统");
    }

    /// <summary>已登录判定：URL 路径片段 或 body 关键词，任一命中.</summary>
    public static bool IsLoggedIn(string? pageUrl, string? bodyText, SiteProfile? profile)
    {
        var paths = profile?.LoggedInPathSegments is { Count: > 0 } custom
            ? custom.ToArray()
            : DefaultLoggedInPaths;

        var u = pageUrl ?? "";
        if (paths.Any(p => !string.IsNullOrWhiteSpace(p)
                           && u.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var body = bodyText ?? "";
        return LoggedInKeywords.Any(k => body.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 语言对齐：**必须发生在找表单之前**。只改 <c>navigator.language</c> 往往无效，
    /// 站点会把首次探测到的语言缓存进 localStorage，两个源头都要写。
    /// </summary>
    private static async Task AlignLanguageAsync(
        Microsoft.Playwright.IPage page, SiteProfile profile, string url, CancellationToken ct)
    {
        var lang = profile.Language;
        if (string.IsNullOrWhiteSpace(lang) || lang.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var key = string.IsNullOrWhiteSpace(profile.LanguageStorageKey)
                ? "lang" : profile.LanguageStorageKey;
            var current = await page.EvaluateAsync<string?>(
                $"() => window.localStorage.getItem({System.Text.Json.JsonSerializer.Serialize(key)})")
                .ConfigureAwait(false);
            if (string.Equals(current, lang, StringComparison.OrdinalIgnoreCase)) return;

            await page.EvaluateAsync(
                $"() => window.localStorage.setItem({System.Text.Json.JsonSerializer.Serialize(key)},"
                + $" {System.Text.Json.JsonSerializer.Serialize(lang)})").ConfigureAwait(false);

            await page.ReloadAsync(new Microsoft.Playwright.PageReloadOptions
            {
                WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded,
                Timeout = 20_000,
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 语言对齐失败不阻断：最多是表单找不到，由"没找到登录名输入框"如实报出来
        }
    }

    /// <summary>
    /// 强制建一次布局树。**无头引擎（moli）是 OnDemand 布局**：不截图就不算几何，
    /// 于是 <c>getBoundingClientRect</c> 全 0 ⇒ Playwright 判"不可见" ⇒
    /// <c>Fill</c> 一直重试到 30 秒超时，报出来是「Timeout 30000ms exceeded」，
    /// 看着像站点慢，其实是几何没算。<c>innerText</c> 同样为空
    /// （实测同一页预热前 0 字、预热后 49 字）。截图是唯一能逼它建布局的手段。
    /// </summary>
    private static async Task WarmLayoutAsync(Microsoft.Playwright.IPage page)
    {
        try
        {
            await page.ScreenshotAsync(new Microsoft.Playwright.PageScreenshotOptions
            {
                Timeout = 15_000,
            }).ConfigureAwait(false);
        }
        catch
        {
            // 截不到图不阻断：真读不到就由后面的"没找到登录名输入框"如实报出来
        }
    }

    private static async Task<string> SafeBodyTextAsync(Microsoft.Playwright.IPage page)
    {
        var text = await ReadInnerTextAsync(page).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(text)) return text;

        // 空 ⇒ 多半是布局还没算（OnDemand）。补一次预热再读，别把"引擎没算几何"
        // 当成"页面没有内容"，否则登录成功也会被判成"没进首页"。
        await WarmLayoutAsync(page).ConfigureAwait(false);
        return await ReadInnerTextAsync(page).ConfigureAwait(false);
    }

    private static async Task<string> ReadInnerTextAsync(Microsoft.Playwright.IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string>(
                "() => (document.body && document.body.innerText) || ''").ConfigureAwait(false) ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string ShortUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "(空)";
        try
        {
            var u = new Uri(url);
            return u.GetLeftPart(UriPartial.Path);
        }
        catch
        {
            return url!;
        }
    }

    private static string FirstLine(Exception ex)
    {
        var msg = ex.GetBaseException().Message ?? ex.GetType().Name;
        var nl = msg.IndexOfAny(new[] { '\r', '\n' });
        return nl > 0 ? msg[..nl] : msg;
    }
}
