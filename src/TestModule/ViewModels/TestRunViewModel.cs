using Agent.Middlewares;
using Agent.Providers;
using Agent.Tools;
using Agent.Workflow;
using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Playwright;
using Newtonsoft.Json;
using Shared.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using TestModule.Execution;
using Tools.Services;
using Core.Reporting;

namespace TestModule.ViewModels;

#region 登录

public interface ILoginService
{
    /// <summary>
    /// 确保当前会话已登录.
    /// 已登录返回 true,未登录则自动执行登录流程.
    /// </summary>
    Task<bool> EnsureLoginAsync(
        IPage page,
        TestProvider context,
        string loginUrl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Session 失效后自动重新登录.
    /// </summary>
    Task<bool> ReLoginAsync(
        IPage page,
        TestProvider context,
        PlaywrightTools tools,
        string loginUrl,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 根据 URL 判断是否处于登录状态.
    /// </summary>
    bool IsLoggedInByUrl(string url);

    void ApplyLoginState(TestProvider testProvider, string reason);
}

public class LoginService : ILoginService
{
    // ── 登录后页面包含的路径片段(单一定义)
    private readonly string[] LoggedInPathSegments =
        { "/index", "/scwg", "/home", "/dashboard", "/main","/Todo" };

    // ── 登录后页面 body 中必然出现的文字(单一定义)
    private readonly string[] LoggedInBodyKeywords =
        { "超级管理员", "系统概览", "设备信息", "个人中心" ,"登出","退出","Logout"};

    private readonly string[] LoginErrorKeywords =
        { "用户名或密码错误", "账号不存在", "密码错误" };

    public async Task<bool> EnsureLoginAsync(
           IPage page,
           TestProvider testProvider,
           string loginUrl,
           CancellationToken token)
    {
        // ★ 2026-10-29:换被测系统时必须先确认"当前页面是不是目标站点".
        //   旧实现只按 URL 路径段判断登录态(/scwg,/index …),于是浏览器里残留着
        //   上一台机器的登录态时,会被判成"已登录"→ 直接跳过登录 → **整轮测试跑在上一台系统上**,
        //   而且日志里还写着"登录状态: ✅已登录",毫无异常迹象(实测:测管控平台却一直在测网关).
        if (!string.IsNullOrWhiteSpace(loginUrl) && !IsSameSite(page.Url, loginUrl))
        {
            LogService.Instance.AddLog("LoginService",
                $"当前页面站点({SafeHost(page.Url)}) 与目标({SafeHost(loginUrl)})不一致，先跳转到目标站点", "info");

            try
            {
                await page.GotoAsync(loginUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30_000
                });
            }
            catch (Exception ex)
            {
                // ★ 目标站点不可达(断网/设备离线/地址错)= **环境问题**:
                //   必须立即判失败.旧实现只是记个 warning 就继续,
                //   结果后面每条用例都慢速失败(每步 30s 超时),最后还报"登录状态: 已登录",
                //   非常误导(实测:网关 192.168.18.149 离线时,整轮 52 条用例各耗 20~40s).
                LogService.Instance.AddLog("LoginService",
                    $"目标站点不可达（{ex.Message}）——判定为环境问题，终止本轮执行", "error");
                ApplyLoginState(testProvider, "环境问题：目标站点不可达");
                return false;
            }
        }

        // ★ 2026-11-18：**语言对齐必须发生在任何「是否已登录」判断之前**。
        //   理由：站点语言不对时，连"已登录"的判据（body 里的中文关键词）都可能读不到，
        //   于是明明登录着却被判成没登录，接着去找一个英文的登录表单——
        //   最终报"未检测到登录表单且页面状态不明"，把真正的原因（语言）完全掩盖。
        await EnsureSiteLanguageAsync(page, token);

        // 1. 先用 URL 快速判断
        if (IsLoggedInByUrl(page.Url))
        {
            ApplyLoginState(testProvider, "URL检测：已登录，跳过登录步骤");
            return true;
        }

        // 2. URL 不确定时读 DOM 补充判断(SPA 不换 URL 的场景)
        if (await IsLoggedInByDomAsync(page))
        {
            ApplyLoginState(testProvider, "DOM检测：已登录，跳过登录步骤");
            return true;
        }

        // 3. 需要登录:导航到登录页并执行表单
        return await PerformLoginAsync(page, testProvider, loginUrl, token);
    }


    public async Task<bool> ReLoginAsync(
        IPage page,
        TestProvider testProvider,
        PlaywrightTools tools,
        string loginUrl,
        CancellationToken token)
    {
        LogService.Instance.AddLog("LoginService",
            $"Session 失效，尝试自动重登，当前 URL: {page.Url}", "warning");

        bool ok = await PerformLoginAsync(page, testProvider, loginUrl, token);

        if (ok)
            LogService.Instance.AddLog("LoginService", $"重登成功，当前 URL: {page.Url}", "success");
        else
            LogService.Instance.AddLog("LoginService", $"重登失败，当前 URL: {page.Url}", "error");

        return ok;
    }

    public bool IsLoggedInByUrl_old(string url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        return LoggedInPathSegments.Any(s =>
                   url.Contains(s, StringComparison.OrdinalIgnoreCase))
               && !url.Contains("/login", StringComparison.OrdinalIgnoreCase);
    }


    /// <summary>两个 URL 是否属于同一站点(scheme + host + port).</summary>
    private static bool IsSameSite(string? currentUrl, string? targetUrl)
    {
        if (string.IsNullOrWhiteSpace(currentUrl) || string.IsNullOrWhiteSpace(targetUrl)) return false;
        try
        {
            var a = new Uri(currentUrl);
            var b = new Uri(targetUrl);
            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
                   && a.Port == b.Port;
        }
        catch { return false; }
    }

    private static string SafeHost(string? url)
    {
        try { return url is null ? "(空)" : new Uri(url).Host; }
        catch { return url ?? "(空)"; }
    }

    /// <summary>
    /// 把站点界面语言对齐到 <see cref="Core.Models.SiteProfile.Language"/>（2026-11-18）。
    ///
    /// <para><b>要解决的真实故障</b>：同一个 SUT 在不同引擎上语言不同——moli 的
    /// <c>navigator.language</c> 是 <c>en-US</c>，真 Chromium 是 <c>zh-CN</c>。
    /// 按语言做 i18n 的页面会整体换语言（实测登录页「请输入登录名」→「Please enter your username」），
    /// 按文案写的选择器/断言全线失效，而报告只会说"未检测到登录表单且页面状态不明"。</para>
    ///
    /// <para><b>为什么改两个地方</b>（实测，只改一个不管用）：</para>
    /// <list type="number">
    /// <item>CDP <c>Network.setUserAgentOverride(acceptLanguage)</c> ⇒ 改 <c>navigator.language</c>：
    /// 对"每次加载都按 navigator.language 判断"的站点有效。</item>
    /// <item><c>localStorage[LanguageStorageKey]</c> ⇒ 改**站点已缓存的语言**：
    /// radp 壳就是读这个键（实测只改第 1 项时，navigator.language 已是 zh-CN，页面仍是英文；
    /// 写入 <c>lang=zh-CN</c> 后立即变中文）。</item>
    /// </list>
    ///
    /// <para><b>为什么不无条件 reload</b>：只有"值真的变了"才重载。语言本来就对时零开销，
    /// 也不会把已登录的主界面白刷一遍。</para>
    /// </summary>
    private static async Task EnsureSiteLanguageAsync(IPage page, CancellationToken token)
    {
        var profile = Core.Models.SiteProfile.Current;
        var lang = profile.Language;
        if (string.IsNullOrWhiteSpace(lang) ||
            lang.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return;   // 未配置 = 不干预，保持引擎/系统默认（旧行为完全不变）

        try
        {
            await TrySetAcceptLanguageAsync(page, lang);

            bool changed;
            try
            {
                changed = await page.EvaluateAsync<bool>(@"([lang, key]) => {
                    try {
                        if (localStorage.getItem(key) === lang) return false;
                        localStorage.setItem(key, lang);
                        return true;
                    } catch (e) { return false; }   // 隐私模式/沙箱禁用 storage
                }", new object[] { lang, profile.LanguageStorageKey });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return;   // 页面还在导航中：拿不到 storage 就交给下一次调用
            }

            if (!changed) return;

            LogService.Instance.AddLog("LoginService",
                $"站点语言已对齐为 {lang}（{profile.LanguageStorageKey}），重新加载页面", "info");

            try
            {
                await page.ReloadAsync(new PageReloadOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 20_000
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogService.Instance.AddLog("LoginService",
                    $"语言对齐后重载失败（忽略，按当前页面继续）：{ex.Message}", "warning");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 语言对齐是**尽力而为**：做不到也不该让整轮测试起不来
            LogService.Instance.AddLog("LoginService",
                $"语言对齐失败（忽略）：{ex.Message}", "warning");
        }
    }

    /// <summary>页面 → 长期持有的 CDP 会话（<c>Network.setUserAgentOverride</c> 的作用域是**连接级**，
    /// detach 就失效，所以不能用完即弃）。键是 page，page 回收时条目自动消失。
    ///
    /// <para><b>作用域说明（容易误判，实测踩过）</b>：覆盖只活在"发起它的这个 CDP 连接"里——
    /// 跑批进程退出后，另一个客户端再连上来看 <c>navigator.language</c> 又是原值，这是正常的，
    /// **不代表功能没生效**。跑批期间（同一连接内）它一直是生效的，导航刷新也不丢。
    /// 真正跨进程持久的是 <c>localStorage</c> 那一半。</para></summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IPage, ICDPSession> _cdpSessions = new();

    /// <summary>用 CDP 改 <c>navigator.language</c>（等价 Playwright 的 context locale）。
    /// 非 Chromium 系或协议不支持时静默跳过——真正决定性的是
    /// <see cref="EnsureSiteLanguageAsync"/> 的第二项（localStorage）。</summary>
    private static async Task TrySetAcceptLanguageAsync(IPage page, string lang)
    {
        try
        {
            var ua = await page.EvaluateAsync<string>("navigator.userAgent");

            if (!_cdpSessions.TryGetValue(page, out var session))
            {
                session = await page.Context.NewCDPSessionAsync(page);
                _cdpSessions.Add(page, session);
                await session.SendAsync("Network.enable");
            }

            // ★ 2026-11-18 实测：**必须保留会话**。原来这里用完就 DetachAsync，
            //   结果覆盖随会话一起消失——导航一刷新 navigator.language 又是 en-US，
            //   日志却已经写过"语言已对齐"，比不做更误导。
            await session.SendAsync("Network.setUserAgentOverride",
                new Dictionary<string, object>
                {
                    ["userAgent"] = ua,
                    ["acceptLanguage"] = lang
                });
        }
        catch { /* 非 Chromium / CDP 不可用：忽略 */ }
    }

    public bool IsLoggedInByUrl(string url)
    {
        // 1. 排除空字符串,null 以及 Playwright 初始化的空白页
        if (string.IsNullOrEmpty(url) ||
            url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var uri = new Uri(url);
            string path = uri.AbsolutePath.ToLower();

            // 3. 判断是否处于登录页路径
            bool isAtLoginPath = path.Contains("/login");

            // 2'. ★ 2026-12-09：**站点配置优先**。
            //   `SiteProfile.LoggedInPathSegments` 这个字段早就存在（SiteLoginProbe /
            //   PerformanceViewModel 都在用），唯独这条登录判定没用它 —— 于是接一个新系统
            //   （实测 192.168.18.136 / V3.0.260612 登录后落在 `/index/appframe`）
            //   必须改代码，而日志只说"表单登录超时或凭据错误"，看着像口令错了。
            var configured = Core.Models.SiteProfile.Current.LoggedInPathSegments;
            if (configured is { Count: > 0 })
            {
                return !isAtLoginPath
                       && configured.Any(s => path.Contains(s, StringComparison.OrdinalIgnoreCase));
            }

            // 3'. 内置白名单（没有站点配置时的兜底）
            // ★ `/index` 必须在内：radp 壳登录后统一跳 `/index/appframe`；
            //   旧实现 `IsLoggedInByUrl_old` 里有它，重写这条时漏了。
            var successPaths = new[]
            {
                "/", "/home", "/home/index", "/scwg", "/todo", "/todo/index", "/manage/profile", "/index",
            };

            // 4. 组合逻辑:
            // a. 如果路径在白名单内,且不是登录页 -> 成功
            if (successPaths.Contains(path) && !isAtLoginPath)
                return true;

            // b. 降级逻辑:如果不在白名单,但包含已知的业务模块关键词,且不是登录页 -> 成功
            // 这样可以处理像 /Todo/Details/5 这样的动态 URL
            var bizSegments = new[] { "/todo", "/manage", "/scwg", "/home", "/index" };
            bool containsBizSegment = bizSegments.Any(s => path.StartsWith(s));

            return containsBizSegment && !isAtLoginPath;
        }
        catch
        {
            // 如果 URL 格式非法,统一视为未登录
            return false;
        }
    }

    /// <summary>
    /// 触发一次布局重建（"结构优先"引擎的几何是按需算的）。
    ///
    /// <para>为什么用截图：它是这些引擎里唯一稳定触发 layout 的公开操作；返回的字节直接丢弃。
    /// 失败一律吞掉——预热只是让后面的等待能看到几何，成功与否都不该改变执行结果。</para>
    ///
    /// <para>代价：实测 ~100ms/次（moli 1.1.26，1440×900）。只在"页面刚变化"的地方调，
    /// 不要每步都调。</para>
    /// </summary>
    private static async Task WarmLayoutAsync(IPage page)
    {
        try { await page.ScreenshotAsync(new PageScreenshotOptions { Timeout = 15_000 }); }
        catch { /* 预热失败不影响主流程 */ }
    }

    private async Task<bool> PerformLoginAsync(
        IPage page, TestProvider testProvider,
        string loginUrl, CancellationToken token)
    {
        try
        {
            await page.GotoAsync(loginUrl,
                new() { WaitUntil = WaitUntilState.DOMContentLoaded });

            // ★ 2026-11-18：探测与填写必须**同源**。旧实现探测写死中文 placeholder、
            //   填写却走 SiteProfile ⇒ 接一个英文 placeholder 的系统时，探测永远失败，
            //   日志只会说"未检测到登录表单且页面状态不明"（实测：192.168.18.136 就是这样）。
            var profile = Core.Models.SiteProfile.Current;

            // 登录框出现前先等一下——如有 Session 残留会直接跳走
            bool hasForm = false;
            try
            {
                // ★ 2026-11-18：**先等 DOM，再等可见**。两段式的理由是"结构优先"的无头引擎
                //   （moli 等）：它们的布局树按需构建，新渲染出来的元素在**被请求几何之前**
                //   getBoundingClientRect 全是 0 ⇒ Playwright 判定"不可见"。
                //   直接 WaitForSelector(Visible) 会一直等到超时，日志只说"未检测到登录表单"，
                //   而元素其实早就在 DOM 里了（实测踩过）。
                await page.WaitForSelectorAsync(
                    profile.UserSelector,
                    new() { State = WaitForSelectorState.Attached, Timeout = 25_000 });

                // 再触发一次布局重建，之后"可见"才是有意义的判据
                await WarmLayoutAsync(page);

                await page.WaitForSelectorAsync(
                    profile.UserSelector,
                    new() { State = WaitForSelectorState.Visible, Timeout = 8_000 });

                hasForm = true;
            }
            catch { }

            // 导航后再次检查,可能 Session 仍有效已自动跳转
            if (!hasForm)
            {
                if (IsLoggedInByUrl(page.Url) || await IsLoggedInByDomAsync(page))
                {
                    ApplyLoginState(testProvider, "Session 有效，自动跳转，无需重新登录");
                    return true;
                }
                LogService.Instance.AddLog("LoginService", "未检测到登录表单且页面状态不明", "error");
                return false;
            }

            // 填写表单(选择器走**站点配置**,接新系统不用改代码)
            await page.FillAsync(profile.UserSelector, testProvider.UserName.Trim());
            await page.FillAsync(profile.PasswordSelector, testProvider.Password.Trim());
            await page.ClickAsync(profile.LoginButtonSelector);

            // 等待登录结果(轮询,替代原 WaitForLoginSuccessAsync)
            bool success = await PollLoginResultAsync(page, token);

            if (success)
                ApplyLoginState(testProvider, "表单登录成功");
            else
                LogService.Instance.AddLog("LoginService", "表单登录超时或凭据错误", "error");

            return success;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 异常后再检查一次真实状态,防止"成功但抛异常"的误判
            if (IsLoggedInByUrl(page.Url))
            {
                ApplyLoginState(testProvider, $"登录过程异常但实际已跳转，视为成功: {ex.Message}");
                return true;
            }
            bool unreachable = ex.Message.Contains("ERR_CONNECTION")
                               || ex.Message.Contains("ERR_NAME_NOT_RESOLVED")
                               || ex.Message.Contains("ERR_TIMED_OUT")
                               || ex.Message.Contains("ERR_INTERNET_DISCONNECTED");
            LogService.Instance.AddLog("LoginService",
                unreachable
                    ? $"目标站点不可达（{ex.Message}）——环境问题，终止本轮执行"
                    : $"登录异常: {ex.Message}",
                "error");
            if (unreachable) ApplyLoginState(testProvider, "环境问题：目标站点不可达");
            return false;
        }
    }

    private async Task<bool> PollLoginResultAsync(
           IPage page, CancellationToken token,
           int timeoutMs = 20000, int intervalMs = 500)
    {
        int elapsed = 0;
        while (elapsed < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(intervalMs, token);
            elapsed += intervalMs;

            // 在 while 循环中添加
            if (elapsed % 1000 == 0)
            {
                LogService.Instance.AddLog("LoginService",
                    $"[检查中] 当前URL: {page.Url}", "info");
            }

            if (IsLoggedInByUrl(page.Url)) return true;

            try
            {
                string body = await page.InnerTextAsync("body");

                if (LoggedInBodyKeywords.Any(k => body.Contains(k)))
                    return true;

                if (LoginErrorKeywords.Any(k => body.Contains(k)))
                {
                    LogService.Instance.AddLog("LoginService", "凭据错误，停止等待", "error");
                    return false;
                }
            }
            catch { }

            if (elapsed % 5000 == 0)
                LogService.Instance.AddLog("LoginService",
                    $"等待登录中... {elapsed / 1000}s/{timeoutMs / 1000}s", "info");
        }
        return false;
    }

    public async Task<bool> IsLoggedInByDomAsync(IPage page)
    {
        try
        {
            string body = await page.InnerTextAsync("body");
            return LoggedInBodyKeywords.Any(k => body.Contains(k));
        }
        catch { return false; }
    }

    public void ApplyLoginState(TestProvider testProvider, string reason)
    {
        testProvider.MarkLoginCompleted();   // 上一轮重构后 testContextProvider 已有此方法
    }
}

#endregion

public class TestRunViewModel : BindableBase, INavigationAware
{
    private TestBridgeProvider? _testBridge;

    private CancellationTokenSource _cts;
    private bool _isCancelRequested;

    private IPage? page;

    /// <summary>
    /// 距离上一次页面回收跑了几条用例（2026-12-09，治引擎 OOM）。
    ///
    /// <para><b>为什么需要</b>：实测 moli 1.1.31 连续跑 55 条时，SPA 的 ECharts canvas
    /// 会把 V8 堆涨到 1.4GB 然后崩（日志：<c>Mark-Compact ... allocation failure</c> +
    /// <c>CrashForExceptionInNonABICompliantCodeRange</c>）。崩了之后 <c>page</c> 引用失效，
    /// **后面每一条**都报 <c>Target page, context or browser has been closed</c> ——
    /// 8 条用例被记成"失败"，实际是引擎死了，报告完全误导。</para>
    ///
    /// <para>处置：每跑 N 条把页面导航到 about:blank，把 SPA 的堆整个放掉；
    /// 下一条用例的 <c>quick_navigate</c> 会重新进壳（登录态在 context 里，不用重登）。</para>
    /// </summary>
    private int _casesSincePageRecycle;

    /// <summary>每多少条用例回收一次页面（见 <see cref="_casesSincePageRecycle"/>）。</summary>
    private const int PageRecycleEvery = 8;

    private PlaywrightTools _playwrightTools;

    private string _currentRunId;

    /// <summary>
    /// ★ 2026-12-02（C3 业务侧）：本轮用例执行的任务账 id。null = 没记账（建账失败也照跑）。
    /// <para>放字段而不是局部变量：结账发生在 <c>RunQueueAsync</c> 的 catch/finally，
    /// 而阶段埋点在 <c>ExecuteTestCase</c> 里 —— 两处都要拿到同一个号。</para>
    /// </summary>
    private string? _runTaskId;

    /// <summary>本轮开始时刻（用于报告/摘要里的"耗时"）。</summary>
    private DateTimeOffset _runStartedAt;

    private readonly List<SubscriptionToken> _subscriptions = new();

    public ObservableCollection<TestCase> TestCases { get; } = new();

    public ObservableCollection<TestCaseItem> TestCaseItemQueue { get; } = new();

    public DelegateCommand SelectAllCommand { get; set; }
    public DelegateCommand DeselectAllCommand { get; set; }
    public DelegateCommand RunAllCommand { get; set; }
    public DelegateCommand RunPickCommand { get; set; }

    /// <summary>连续运行全部用例集：一次登录，按文件顺序把用例跑完（2026-11-19）。</summary>
    public DelegateCommand SuiteRunCommand { get; set; }
    public DelegateCommand RunCodeGenCommand { get; set; }
    public DelegateCommand StopCommand { get; set; }
    public DelegateCommand<object> AskAiCommand { get; set; }

    /// <summary>导出标准测试报告(JUnit XML + HTML 摘要)——CI 可直接消费.</summary>
    public DelegateCommand ExportReportCommand { get; set; }

    /// <summary>本轮实际执行的用例数(断点续跑/分片时可能小于队列总数).</summary>
    public int LastRunExecutedCount { get; private set; }

    // ── ★ 断点续跑 / 分片(2026-10-29)──────────────────────────────────
    /// <summary>运行范围选项.</summary>
    public IReadOnlyList<string> RunScopeOptions { get; } = new[]
    {
        "全部",
        "仅上次失败（断点续跑）",
        "按功能模块（分片）",
        "按优先级（分片）",
        "按标签（分片）",
    };

    private string _runScope = "全部";
    /// <summary>本轮运行范围:全部 / 仅上次失败 / 按功能模块.</summary>
    public string RunScope
    {
        get => _runScope;
        set
        {
            if (SetProperty(ref _runScope, value))
                OnRunScopeChanged();
        }
    }

    private string _moduleFilter = "";
    /// <summary>分片:只跑该功能模块(配合 RunScope="按功能模块").</summary>
    public string ModuleFilter
    {
        get => _moduleFilter;
        set => SetProperty(ref _moduleFilter, value);
    }

    /// <summary>可用模块列表(来自上一轮运行快照 + 当前用例集).</summary>
    public ObservableCollection<string> AvailableModules { get; } = new();

    // ── ★ A6:分片粒度扩展(优先级 / 标签)──────────────────────────────
    private string _priorityFilter = "";
    /// <summary>分片:只跑该优先级(P0/P1/P2…).</summary>
    public string PriorityFilter
    {
        get => _priorityFilter;
        set => SetProperty(ref _priorityFilter, value);
    }

    private string _tagFilter = "";
    /// <summary>分片:只跑带该标签的用例.</summary>
    public string TagFilter
    {
        get => _tagFilter;
        set => SetProperty(ref _tagFilter, value);
    }

    /// <summary>可用优先级(按 P0→P9 排序).</summary>
    public ObservableCollection<string> AvailablePriorities { get; } = new();

    /// <summary>可用标签.</summary>
    public ObservableCollection<string> AvailableTags { get; } = new();

    private string _resumeHint = "";
    /// <summary>断点续跑提示(上一轮失败了多少条).</summary>
    public string ResumeHint
    {
        get => _resumeHint;
        set => SetProperty(ref _resumeHint, value);
    }

    private void OnRunScopeChanged()
    {
        try
        {
            var dir = _storageService.WorkspaceRoot ?? Path.GetTempPath();
            var snap = Core.Reporting.RunResumeStore.Load(dir);

            AvailableModules.Clear();
            AvailablePriorities.Clear();
            AvailableTags.Clear();

            // ★ A6:可选分组值优先取"当前用例集"(最准),没有再用上一轮快照
            foreach (var m in TestCaseItemQueue.Select(ModuleOf).Where(x => x.Length > 0).Distinct())
                AvailableModules.Add(m);
            foreach (var pr in TestCaseItemQueue.Select(PriorityOf).Where(x => x.Length > 0).Distinct().OrderBy(x => x))
                AvailablePriorities.Add(pr);
            foreach (var tg in TestCaseItemQueue.SelectMany(TagsOf).Distinct().OrderBy(x => x))
                AvailableTags.Add(tg);

            if (snap != null)
            {
                foreach (var m in snap.Modules)
                    if (!AvailableModules.Contains(m)) AvailableModules.Add(m);
                foreach (var pr in snap.Priorities)
                    if (!AvailablePriorities.Contains(pr)) AvailablePriorities.Add(pr);
                foreach (var tg in snap.Tags)
                    if (!AvailableTags.Contains(tg)) AvailableTags.Add(tg);
                int failed = snap.FailedIds.Count();
                ResumeHint = failed > 0
                    ? $"上一轮（{snap.FinishedAt:yyyy-MM-dd HH:mm}）失败/跳过 {failed} 条，可选「仅上次失败」断点续跑"
                    : $"上一轮（{snap.FinishedAt:yyyy-MM-dd HH:mm}）全部通过";
            }
            else
            {
                ResumeHint = "暂无上一轮运行记录（断点续跑需要先跑一轮）";
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"读取上一轮运行快照失败: {ex.Message}", "warning");
        }
    }

    /// <summary>按运行范围(全部 / 仅上次失败 / 按模块)过滤用例集合.</summary>
    private List<TestCaseItem> ApplyRunScope(List<TestCaseItem> items)
    {
        try
        {
            if (RunScope == "全部" || items.Count == 0) return items;

            var dir = _storageService.WorkspaceRoot ?? Path.GetTempPath();
            var snap = Core.Reporting.RunResumeStore.Load(dir);

            if (RunScope.StartsWith("仅上次失败"))
            {
                if (snap == null)
                {
                    LogService.Instance.AddLog("TestRunView", "无上一轮记录，改为跑全部用例", "warning");
                    return items;
                }
                var failed = new HashSet<string>(snap.FailedIds);
                var filtered = items.Where(i => failed.Contains(i.Id)).ToList();
                LogService.Instance.AddLog("TestRunView",
                    $"断点续跑：{items.Count} 条 → {filtered.Count} 条（上一轮失败/跳过）", "info");
                return filtered.Count > 0 ? filtered : items;
            }

            if (RunScope.StartsWith("按功能模块"))
            {
                if (string.IsNullOrWhiteSpace(ModuleFilter))
                {
                    LogService.Instance.AddLog("TestRunView", "未指定模块，改为跑全部用例", "warning");
                    return items;
                }
                var filtered = items.Where(i => ModuleOf(i) == ModuleFilter).ToList();
                LogService.Instance.AddLog("TestRunView",
                    $"分片执行：模块「{ModuleFilter}」{items.Count} 条 → {filtered.Count} 条", "info");
                return filtered.Count > 0 ? filtered : items;
            }

            // ★ A6:按优先级分片(冒烟只跑 P0,最常见)
            if (RunScope.StartsWith("按优先级"))
            {
                if (string.IsNullOrWhiteSpace(PriorityFilter))
                {
                    LogService.Instance.AddLog("TestRunView", "未指定优先级，改为跑全部用例", "warning");
                    return items;
                }
                var filtered = items
                    .Where(i => string.Equals(PriorityOf(i), PriorityFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                LogService.Instance.AddLog("TestRunView",
                    $"分片执行：优先级「{PriorityFilter}」{items.Count} 条 → {filtered.Count} 条", "info");
                return filtered.Count > 0 ? filtered : items;
            }

            // ★ A6:按标签分片
            if (RunScope.StartsWith("按标签"))
            {
                if (string.IsNullOrWhiteSpace(TagFilter))
                {
                    LogService.Instance.AddLog("TestRunView", "未指定标签，改为跑全部用例", "warning");
                    return items;
                }
                var filtered = items.Where(i => TagsOf(i).Contains(TagFilter, StringComparer.OrdinalIgnoreCase)).ToList();
                LogService.Instance.AddLog("TestRunView",
                    $"分片执行：标签「{TagFilter}」{items.Count} 条 → {filtered.Count} 条", "info");
                return filtered.Count > 0 ? filtered : items;
            }

            return items;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"应用运行范围失败（按全部执行）: {ex.Message}", "warning");
            return items;
        }
    }

    /// <summary>取用例的功能模块(RawData 里的"功能模块").</summary>
    private static string ModuleOf(TestCaseItem item)
    {
        if (item.RawData.TryGetValue("功能模块", out var v) && v?.ToString() is string s && s.Length > 0)
            return s.Trim();
        return item.RawData.TryGetValue("模块", out var v2) ? (v2?.ToString() ?? "").Trim() : "";
    }

    /// <summary>★ A6:取用例优先级(RawData 里的"用例级别 / 优先级").</summary>
    public static string PriorityOf(TestCaseItem item)
    {
        foreach (var key in new[] { "用例级别", "优先级", "Priority" })
        {
            if (item.RawData.TryGetValue(key, out var v) && v?.ToString() is string s && s.Trim().Length > 0)
                return s.Trim().ToUpperInvariant();
        }
        return "";
    }

    /// <summary>★ A6:取用例标签(RawData 里的"标签 / 用例标签",逗号/顿号分隔).</summary>
    public static List<string> TagsOf(TestCaseItem item)
    {
        foreach (var key in new[] { "标签", "用例标签", "Tags" })
        {
            if (item.RawData.TryGetValue(key, out var v) && v?.ToString() is string s && s.Trim().Length > 0)
            {
                return s.Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim())
                        .Where(x => x.Length > 0)
                        .ToList();
            }
        }
        return new List<string>();
    }

    /// <summary>报告导出目录(留空则按产品/版本落到工作区报告目录;无工作空间落临时目录).</summary>
    public string ReportExportDirectory { get; set; } = "";


    #region ctor

    private IStudioInterface _appContext;

    private readonly IEventAggregator _ea;

    private IStorageService _storageService;

    private readonly IAgentFactory _agentFactory;

    private IAgentService _agent;

    /// <summary>AI 自愈上一轮回复(清洗后),用于多轮之间传递实际反馈</summary>
    private string _lastAiReply = "";

    private IPromptService _promptService;

    private ILoginService _loginService;

    private IPerfTestService _perfTestService;


    public TestRunViewModel(
        IStudioInterface studioInterface,
        IAgentFactory agentFactory,
        IEventAggregator eventAggregator,
        IStorageService localStorageService,
        TestBridgeProvider testBridgeProvider,
        IPromptService promptService,
        IPerfTestService perfTestService,
        ILoginService loginService
        )
    {
        _agentFactory = agentFactory;

        _appContext = studioInterface;

        _ea = eventAggregator;

        _storageService = localStorageService;

        _testBridge = testBridgeProvider;

        _promptService = promptService;

        _loginService = loginService;

        _perfTestService = perfTestService;

        SelectAllCommand = new DelegateCommand(OnSelectAll);

        DeselectAllCommand = new DelegateCommand(OnDeselectAll);

        RunAllCommand = new DelegateCommand(OnRunAll);


        RunPickCommand = new DelegateCommand(OnRunPick);

        SuiteRunCommand = new DelegateCommand(OnRunSuite);

        ReleaseStepCommand = new DelegateCommand(OnReleaseStep);
        SkipStepCommand = new DelegateCommand(OnSkipStep);
        AbortCaseCommand = new DelegateCommand(OnAbortCase);

        StopCommand = new DelegateCommand(OnStop);

        RunCodeGenCommand = new DelegateCommand(OnCodeGen);

        ExportReportCommand = new DelegateCommand(OnExportReport);

        AskAiCommand = new DelegateCommand<object>(OnAskAi);

        _subscriptions.Add(
         _ea.GetEvent<RunPickEvent>().Subscribe(OnRunPick));

        _ea.GetEvent<RunAllEvent>().Subscribe(OnRunAll);

        _subscriptions.Add(
            _ea.GetEvent<StopEvent>().Subscribe(OnStop));

        _subscriptions.Add(
            _ea.GetEvent<ImportCodegenStepsEvent>()
               .Subscribe(OnImportCodegenSteps, ThreadOption.UIThread));

        _ea.GetEvent<UserConfigChangedEvent>().Subscribe(LoadUserConfigData);

        // ★ 2026-10-29 修复"删了用例左侧还列着":
        //   本页的 TestCases 只在 OnNavigatedTo 时拉一次,别处生成/删除/保存用例后
        //   这里仍是旧快照 —— 用户在资源管理器或用例管理页删完,切回"功能测试"
        //   看到的还是被删掉的用例,会以为是没删干净.
        //   订阅刷新事件后按 Id 保选中重载;跑批中不重载(否则队列/结果会被清空).
        //   keepSubscriberReferenceAlive=true:本 VM 常驻 ExplorerRegion,防被 GC 剪枝.
        _ea.GetEvent<RefreshExplorerEvent>()
           .Subscribe(_ => ReloadTestCasesKeepingSelection(), ThreadOption.UIThread, true);

        // 用例管理页保存后不会发 RefreshExplorerEvent(只有删除才发),
        // 这里补上保存事件,否则改完用例切回"功能测试"拿到的还是旧内容.
        // 自己保存时置位 _suppressSavedReload:否则刚写盘就被当成"外部改动"重载,
        // 用磁盘上的新实例替换当前实例 → 队列勾选和执行结果全被清掉.
        _ea.GetEvent<TestCaseSavedEvent>()
           .Subscribe(_ =>
           {
               if (_suppressSavedReload) return;
               ReloadTestCasesKeepingSelection();
           }, ThreadOption.UIThread, true);

        InitBridge();

        // ★ 2026-11-22（协同执行）：把本实例登记成桌面端的执行器，
        //   网页/宿主的「跑用例」会通过命名管道转到这里（见 Services.ExecutionPipeServer）。
        TestModule.Execution.TestRunHost.Attach(this);

        // ★ 2026-12-05（打开文件协同）：独立宿主没有 UI，OpenResource 的事件发不出去。
        //   宿主把 open 请求走管道转到这里，由本 VM 在 UI 线程发布打开事件，
        //   复用 ExplorerPanelViewModel 已有的订阅逻辑（含 PendingOpenFile / 导航）。
        TestModule.Execution.TestRunHost.RegisterOpenFile(path =>
            _ea.GetEvent<RequestOpenFileEvent>().Publish(path));

        // ✅ 订阅:AI 选择并运行测试
        _ea.GetEvent<AiRunTestRequestEvent>().Subscribe(caseNames =>
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (caseNames is { Count: > 0 })
                {
                    // 1. 根据名称查找并选中指定的 TestCase(支持多个)
                    var targets = TestCases
                        .Where(c => caseNames.Any(n => c.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
                        .ToList();

                    if (targets.Count == 0)
                    {
                        LogService.Instance.AddLog("TestRunView",
                            $"AI 指名要跑的用例集没找到：{string.Join("、", caseNames)}"
                            + $"（现有：{string.Join("、", TestCases.Select(c => c.Name))}）", "error");
                        return;
                    }

                    // ★ 2026-11-19：点名多个文件时合并成一个队列连续跑（一次登录），
                    //   旧实现 FirstOrDefault 只跑第一份还当成功。
                    if (targets.Count > 1)
                    {
                        var suiteItems = BuildSuiteQueue(targets);
                        _cts = new CancellationTokenSource();
                        _ = RunQueueAsync(suiteItems, $"AI 选跑 {targets.Count} 个用例集");
                        return;
                    }

                    SelectedTestCase = targets[0];
                    // 2. 全选该用例集下的所有项(或者你可以让 AI 选具体的项)
                    OnSelectAll();
                }

                // 3. 触发执行逻辑
                if (RunPickCommand.CanExecute())
                    OnRunPick();
            });
        }, ThreadOption.UIThread);

    }

    #endregion

    #region 属性绑定

    private bool _isRunning = false;
    public bool IsRunning
    {
        get { return _isRunning; }
        set
        {
            if (SetProperty(ref _isRunning, value))
            {
                _appContext.Isrunning = value;

                _ea.GetEvent<IsRunningEvent>().Publish(value);

                // ✅ 核心同步:让 AI 感知状态变化
                if (_testBridge != null)
                {
                    _testBridge.IsExecutionRunning = value;

                    // 主动向聊天面板发送一条系统消息(可选)
                    _testBridge.ReportStatus(value ? "🚀 自动化测试引擎已启动" : "🏁 自动化测试引擎已停止");

                    // ★★★ 2026-11-15:把"跑完了没 / 结果如何"推给 AI 桥接.
                    //   放在这里而不是两个 OnRunXxx 里:入口有两处(全跑/选跑),
                    //   IsRunning 是所有路径的**唯一收口**,漏一处就会有一条路径没有结果.
                    if (value) _testBridge.BeginRun(TestCaseItemQueue.Count);
                    else
                    {
                        _testBridge.CompleteRun(BuildRunSummary());

                        // ★ 显式要求只对**本轮**有效:不清的话,用户下一次手动点单条
                        //   会莫名进"没人管"的模式,失败也不给介入机会.
                        _forceUnattended = false;
                    }
                }
            }
        }
    }

    private bool _isStepByStepMode;
    public bool IsStepByStepMode
    {
        get => _isStepByStepMode;
        set
        {
            if (!SetProperty(ref _isStepByStepMode, value)) return;

            // UI 拨动开关 → 同步到 Bridge
            if (_testBridge != null && _testBridge.StepByStepMode != value)
                _testBridge.StepByStepMode = value;

            // 如果测试正在运行且切到步进模式,只**通告**，不下发 Pause：
            // ★ 2026-11-19：旧实现这里发 IssuePauseAsync。步进模式下 Pause 命令没人消费
            //   （WaitForClearanceAsync 等的是步进门闩，不走命令队列），它会一直堆在队列里；
            //   等用户再切回"自动"模式时 ConsumeCommandsAsync 读到这条 Pause，就真的暂停了 ——
            //   表现是"切回连续模式后测试不动了"。步进门本身就在每步前停，不需要额外 Pause。
            if (value && IsRunning)
            {
                _testBridge?.ReportStatus("[步进确认] 已切到步进模式：当前步骤跑完后，下一步执行前会等你放行。"
                                          + "（回复「放行」或让我调用 ProceedToNextStep）");
            }
        }
    }

    private TestCase _selectedTestCase;
    public TestCase SelectedTestCase

    {
        get { return _selectedTestCase; }
        set
        {
            if (SetProperty(ref _selectedTestCase, value) && value != null)
            {
                _appContext.CurrentSelectedTestCase = value;

                // ★ 2026-10-29:这里原来直接 `.Count`,而 `testCaseItemList: null` 是能
                //   落到盘上的(序列化设置 Replace)→ 选中即 NRE → UI 线程未处理异常 → 整个程序崩.
                LogService.Instance.AddLog("TestRunView",
                    $"当前用例: {value.Name} --- 用例数量 {value.TestCaseItemList?.Count ?? 0}", "info");

                UpdateTestQueue(value);
            }
        }
    }

    // --- 关联属性 ---
    private string _currentProductName;
    public string CurrentProductName { get => _currentProductName; set => SetProperty(ref _currentProductName, value); }

    private ProductModel _productModel;
    public ProductModel productModel { get => _productModel; set => SetProperty(ref _productModel, value); }

    private int _runCount = 0; public int RunCount { get => _runCount; set => SetProperty(ref _runCount, value); }

    private string _uRL;
    public string Url
    {
        get { return _uRL; }
        set => SetProperty(ref _uRL, value);
    }

    private string _userName;
    public string UserName

    {
        get { return _userName; }
        set => SetProperty(ref _userName, value);
    }

    private string _passWord;
    public string PassWord

    {
        get { return _passWord; }
        set => SetProperty(ref _passWord, value);
    }

    private bool _isRunAllButtonEnable = true;
    public bool IsRunAllButtonEnable

    {
        get { return _isRunAllButtonEnable; }
        set => SetProperty(ref _isRunAllButtonEnable, value);
    }

    private bool _isRunPickButtonEnable = true;
    public bool IsRunPickButtonEnable

    {
        get { return _isRunPickButtonEnable; }
        set => SetProperty(ref _isRunPickButtonEnable, value);
    }

    /// <summary>「连续运行全部用例集」按钮使能（与选跑同步：跑批期间一起变灰）。</summary>
    private bool _isSuiteRunButtonEnable = true;
    public bool IsSuiteRunButtonEnable
    {
        get { return _isSuiteRunButtonEnable; }
        set => SetProperty(ref _isSuiteRunButtonEnable, value);
    }

    // ── 步进等待条（2026-11-19）────────────────────────────────────────────
    //
    // ★ 为什么要有界面按钮：步进放行过去**只能**靠聊天 Agent 调工具。
    //   实测日志里那条链路是断的（本轮挂载的 19 个工具里没有 ProceedToNextStep，
    //   用户说"继续"之后引擎继续停着，换一种说法再发一次才生效）。
    //   让"放行"依赖模型选中正确的工具，本身就是不可靠的设计 —— 界面按钮不依赖模型、不花钱、不超时。
    private bool _isWaitingStep;
    public bool IsWaitingStep
    {
        get => _isWaitingStep;
        private set
        {
            if (SetProperty(ref _isWaitingStep, value))
                RaisePropertyChanged(nameof(WaitingStepText));
        }
    }

    /// <summary>等待条上的文字：第几步 + 动作（拿不到就只说"等待放行"）。</summary>
    public string WaitingStepText
    {
        get
        {
            var snap = _testBridge?.CurrentStepSnapshot;
            return snap is null
                ? "等待放行：下一步"
                : $"等待放行：第 {snap.StepNumber} 步 {snap.StepAction}";
        }
    }

    /// <summary>
    /// 当前门闩是"失败决策"还是"步进放行"（2026-11-19）。
    /// 两者按钮语义不同：步进是"还没执行，放行它"；失败是"已经失败了，重试一次"。
    /// 文案混用会让人以为"放行"等于"判通过"。
    /// </summary>
    private bool _isFailureGate;
    public bool IsFailureGate
    {
        get => _isFailureGate;
        private set
        {
            if (SetProperty(ref _isFailureGate, value))
                RaisePropertyChanged(nameof(ReleaseButtonText));
        }
    }

    /// <summary>放行按钮的文案：步进="放行"，失败="重试（我已处理）"。</summary>
    public string ReleaseButtonText => IsFailureGate ? "重试（我已处理）" : "放行 (F8)";

    public DelegateCommand ReleaseStepCommand { get; set; }
    public DelegateCommand SkipStepCommand { get; set; }
    public DelegateCommand AbortCaseCommand { get; set; }

    /// <summary>界面「放行」：与聊天里的 ProceedToNextStep 走同一个门闩（同一个 TCS）。</summary>
    private async void OnReleaseStep()
    {
        if (_testBridge is null) return;

        await _testBridge.ProceedToNextStep();
        LogService.Instance.AddLog("TestRunView", "界面放行：继续执行当前步骤", "notice");
    }

    private async void OnSkipStep()
    {
        if (_testBridge is null) return;

        await _testBridge.IssueSkipStepAsync("界面跳过");
        LogService.Instance.AddLog("TestRunView", "界面跳过：本步骤记为跳过（不计通过）", "warning");
    }

    private async void OnAbortCase()
    {
        if (_testBridge is null) return;

        await _testBridge.SendCommandAsync(new BridgeCommand
        {
            Type = BridgeCommandType.AbortCase,
            Payload = "界面中止当前用例"
        });
        LogService.Instance.AddLog("TestRunView", "界面中止：当前用例判失败", "warning");
    }

    private bool _isStopButtonEnable = false;
    public bool IsStopButtonEnable

    {
        get { return _isStopButtonEnable; }
        set => SetProperty(ref _isStopButtonEnable, value);
    }

    private string _stopButtonText = "STOP";
    public string StopButtonText

    {
        get { return _stopButtonText; }
        set => SetProperty(ref _stopButtonText, value);
    }

    #endregion

    /// <summary>本页自己保存用例时为 true:避免刚写盘就按"外部改动"重载,把执行队列冲掉.</summary>
    private bool _suppressSavedReload;

    #region 命令实现

    private void LoadAllData()
    {
        try
        {
            LoadAllDataCore();
        }
        catch (Exception ex)
        {
            // ★ 2026-10-29:打开"功能测试"就崩/卡的头号来源就是这里 ——
            //   它在 UI 线程上同步读盘并建队列,任何一个坏用例文件都能把异常抛出去,
            //   而全局 DispatcherUnhandledException 只清理托盘,不设 Handled ⇒ 直接带走整个进程.
            //   兜住它:坏一条用例不该让整个产品起不来.
            LogService.Instance.AddLog("TestRunView",
                $"加载用例集失败（已隔离，页面继续可用）：{ex.GetType().Name}: {ex.Message}", "error");
        }
    }

    private void LoadAllDataCore()
    {
        // 1. 获取当前产品信息
        if (_storageService.CurrentWorkspace == null)
        {
            return;
        }
        var config = _storageService.CurrentWorkspace?.ProductModels;

        if (!config.Any())
        {
            return;
        }

        CurrentProductName = _storageService.CurrentActiveProductName;

        var productModel = config.Values?
            .FirstOrDefault(p => p.ProductName == CurrentProductName);

        RunCount = productModel?.RunCount ?? 0;

        // 加载用户配置
        LoadUserConfigData();

        // 加载用例集
        var allResults = _storageService.GetTestCases();

        // 必须清空,重新添加
        TestCases.Clear();

        if (allResults != null)
        {
            foreach (var item in allResults)
            {
                TestCases.Add(item);
            }
        }
        if (TestCases.Any())
        {
            // 优先恢复"用例管理/资源树"那边选中的用例:直接写 TestCases[0] 会把用户
            // 刚在别处选好的用例换掉,右侧"测试管理"面板也跟着跳回第一条.
            var keepId = _appContext.CurrentSelectedTestCase?.Id;
            var target = string.IsNullOrEmpty(keepId)
                ? null
                : TestCases.FirstOrDefault(t => t.Id == keepId);
            target ??= TestCases[0];

            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                SelectedTestCase = target;
            }));
        }
        LogService.Instance.AddLog("TestRunView", $"测试用例加载完成，共 {TestCases.Count} 个用例");
    }

    /// <summary>
    /// 用例库在别处发生变化(生成 / 删除 / 保存)后重新拉取用例集,并**保留当前选中项**.
    ///
    /// 与 <see cref="LoadAllData"/> 的差别:
    ///   · 不把 SelectedTestCase 冲回 `TestCases[0]` —— 否则用户正选着的用例被换掉,队列勾选全丢;
    ///   · 内容没变直接跳过(生成/保存会频繁发刷新事件,不能每次都重建 UI);
    ///   · 正在跑批时不重载(清空 TestCases 会让队列/结果与正在跑的用例对不上).
    /// </summary>
    private void ReloadTestCasesKeepingSelection()
    {
        try
        {
            ReloadTestCasesKeepingSelectionCore();
        }
        catch (Exception ex)
        {
            // 事件订阅者抛异常会顺着 Publish 冒到发布方;发布方在 UI 线程时 = 进程崩溃.
            LogService.Instance.AddLog("TestRunView",
                $"用例集同步失败（已隔离）：{ex.GetType().Name}: {ex.Message}", "error");
        }
    }

    private void ReloadTestCasesKeepingSelectionCore()
    {
        if (_storageService.CurrentWorkspace == null) return;

        if (IsRunning)
        {
            LogService.Instance.AddLog("TestRunView",
                "用例库有变更，但当前正在执行，跳过列表重载（结束后重新进入本页即刷新）", "notice");
            return;
        }

        var fresh = _storageService.GetTestCases();
        if (fresh == null) return;

        // 内容没变就不动.只比 Id 集合会漏掉"同一用例被追加步骤/改参数"(Id 不变,内容变了),
        // 所以 Id + 修改时间一起比.
        bool same = fresh.Count == TestCases.Count
                    && fresh.All(f => TestCases.Any(t => t.Id == f.Id && t.LastModifiedDate == f.LastModifiedDate));
        if (same) return;

        string? keepId = SelectedTestCase?.Id;

        // 复用的关键:磁盘上"没变过"(同 Id + 同修改时间)的用例保留**内存实例**.
        //   否则每次刷新都会把用户在本页改了但还没保存的步骤悄悄冲掉.
        var byId = TestCases.Where(t => !string.IsNullOrEmpty(t.Id))
                            .GroupBy(t => t.Id)
                            .ToDictionary(g => g.Key, g => g.First());

        TestCases.Clear();
        foreach (var tc in fresh)
        {
            if (byId.TryGetValue(tc.Id, out var old) && old.LastModifiedDate == tc.LastModifiedDate)
                TestCases.Add(old);
            else
                TestCases.Add(tc);
        }

        var keep = string.IsNullOrEmpty(keepId) ? null : TestCases.FirstOrDefault(t => t.Id == keepId);

        if (keep != null)
        {
            SelectedTestCase = keep;          // 新实例,SetProperty 会触发 UpdateTestQueue
        }
        else if (TestCases.Any())
        {
            SelectedTestCase = TestCases[0];
        }
        else
        {
            // 当前用例集被删光了:SelectedTestCase 的 setter 对 null 不做后续处理,
            // 必须手动清队列和 AppContext,否则它们还挂着已删除的用例项.
            SelectedTestCase = null;
            TestCaseItemQueue.Clear();
            _appContext.TestCaseItems.Clear();
            _appContext.CurrentSelectedTestCase = null;
        }

        LogService.Instance.AddLog("TestRunView",
            $"用例集已同步：{TestCases.Count} 个（当前：{SelectedTestCase?.Name ?? "无"}）", "notice");
    }

    private void InitBridge()
    {
        // Bridge(或聊天 Agent)改变模式 → 同步回 UI 开关
        _testBridge.OnModeChanged += stepByStep =>
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                // 避免循环触发 setter
                SetProperty(ref _isStepByStepMode, stepByStep,
                    nameof(IsStepByStepMode));
            });
        };

        // 桥接收到 AbortAll → 统一走 OnStop 停止入口
        _testBridge.OnAbortRequested += () =>
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (!IsRunning) return;

                LogService.Instance.AddLog("TestRunView",
                    "聊天指令触发停止", "warning");

                _isCancelRequested = true;
                _cts?.Cancel();               // ← 这才能真正中断 await 链
                StopButtonText = "Stopping...";
                IsStopButtonEnable = false;
            });
        };

        // 步进门开合 → 界面「放行/跳过/中止」条的显隐（2026-11-19）
        _testBridge.OnHumanGateChanged += kind =>
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                IsFailureGate = kind == TestBridgeProvider.HumanGateKind.FailureDecision;
                IsWaitingStep = kind != TestBridgeProvider.HumanGateKind.None;
                RaisePropertyChanged(nameof(WaitingStepText));
                RaisePropertyChanged(nameof(ReleaseButtonText));
            });
        };
    }

    // ── 更新测试队列
    //
    // ★ 2026-10-29 单一真源:不再调用 InitializeStepsFromData().
    //   TestCaseSteps 就是步骤本身,不存在"从元数据/文本重建"这一步 ——
    //   旧的 rebuild 会把用户在编辑页的改动覆盖掉,也会把旧用例"猜"成可执行的样子.
    private void UpdateTestQueue(TestCase testCase)
    {
        TestCaseItemQueue.Clear();

        if (testCase == null)
        {
            _appContext.SyncTestCaseItems(null);
            return;
        }

        // ★ 盘上可能出现 `testCaseItemList: null`(序列化 Replace 会把默认空列表覆盖成 null),
        //   下面的 foreach 直接遍历会 NRE —— 在 UI 线程上就是整程序崩溃.这里先归一再继续.
        if (testCase.TestCaseItemList == null)
        {
            LogService.Instance.AddLog("TestRunView",
                $"「{testCase.Name}」的用例项为 null（文件损坏或旧格式），已按空集合处理", "warning");
            testCase.TestCaseItemList = new List<TestCaseItem>();
        }
        // 按执行策略裁决"这一步失败后要不要烧 token"(默认全部关闭)
        int forced = ExecutionPolicy.Normalize(testCase);

        // 执行前结构闸门:不可执行的用例在这里就被点名,不会等到运行时才失败
        var issues = testCase.ValidateStructure();
        if (issues.Count > 0)
        {
            LogService.Instance.AddLog("TestRunView",
                $"[结构闸门] 「{testCase.Name}」有 {issues.Count} 项不可执行：{issues[0]}"
                + (issues.Count > 1 ? $"（其余 {issues.Count - 1} 项见用例详情）" : ""), "warning");
        }
        if (forced > 0)
        {
            LogService.Instance.AddLog("TestRunView",
                $"[执行策略] 已强制关闭 {forced} 个步骤的 AI 自愈（{ExecutionPolicy.Describe()}）", "notice");
        }

        // ★ 数据驱动:带参数组的用例按组展开成多条实例(无参数组则原样).
        //   执行队列与 AppContext 集合必须是同一批实例,否则执行状态传不到右侧面板.
        foreach (var instance in _appContext.SyncTestCaseItems(testCase))
        {
            TestCaseItemQueue.Add(instance);

            // ★★ 2026-11-18 执行前闸门：展开后还留着 {{占位符}} = 参数表缺键。
            //   这种情况执行下去，assert 会把 "{{期望文案}}" 当作要匹配的文本，
            //   于是每条都失败，而失败信息看着像「SUT 页面缺内容」（NAV-01 实测）。
            //   在这里点名，比让用户从一堆断言失败里反推快得多。
            var leftover = Core.Models.TestCaseItem.LeftoverPlaceholders(instance);
            if (leftover.Count > 0)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"「{instance.Name}」有 {leftover.Count} 个未替换的占位符："
                    + string.Join("、", leftover.Select(x => "{{" + x + "}}"))
                    + "。参数表缺这些键（或该用例的数据驱动参数组丢失），"
                    + "执行时断言会去找这段字面量，必然失败。", "error");
            }
        }
    }

    // ── 导入录制步骤
    private void OnImportCodegenSteps(List<ToolCallStep> toolCallSteps)
    {
        var jsonOpts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var targets = TestCaseItemQueue.Where(x => x.IsSelected).ToList();

        // ★ 2026-10-30:**禁止**"没勾选就写给全部用例".
        //   旧实现在没有勾选时 fallback 到 `TestCaseItemQueue.ToList()`,
        //   把同一份录制步骤静默追加给队列里**每一条**用例 —— 用户实测的
        //   "3 条用例(数据查询/历史查询/非法输入校验)步骤一模一样"就是这么来的:
        //   三条用例全被写成了同一段数据查询操作,跑起来的结论毫无意义,
        //   而且界面上没有任何提示.
        if (targets.Count == 0)
        {
            if (TestCaseItemQueue.Count == 1)
            {
                targets = TestCaseItemQueue.ToList();   // 单条队列,等价于明确目标
            }
            else
            {
                LogService.Instance.AddLog("TestRunView",
                    $"未勾选任何用例：本次录制 {toolCallSteps.Count} 个步骤**未写入**。"
                    + $"请先在左侧勾选要追加到的用例（当前队列 {TestCaseItemQueue.Count} 条），再点导入。",
                    "error");
                return;
            }
        }

        int strippedTotal = 0, cleanedTotal = 0;

        foreach (var itemVm in targets)
        {
            // 从 TestCaseItemList 找到对应项
            var item = SelectedTestCase?.TestCaseItemList
                .FirstOrDefault(x => x.Id == itemVm.Id);
            if (item == null) continue;

            // 清除旧录制步骤
            var toRemove = item.TestCaseSteps.Where(s => s.IsFromCodegen).ToList();
            foreach (var s in toRemove) item.TestCaseSteps.Remove(s);

            int baseNum = item.TestCaseSteps.Count;

            foreach (var s in toolCallSteps)
            {
                item.TestCaseSteps.Add(new TestCaseStep
                {
                    StepNumber = ++baseNum,
                    StepAction = string.IsNullOrEmpty(s.Comment) ? s.ToolName : s.Comment,
                    ExpectedResult = s.ToExpectedResult(),
                    ToolName = s.ToolName,
                    ToolArgs = s.Args?.Any() == true
                        ? JsonConvert.SerializeObject(s.Args) : "{}",
                    // ★ 2026-10-29:帧归属随步骤落盘(录制链三个落库点必须一致,
                    //   漏这一个就会出现"同一批录制产物有的步骤能跨帧,有的不能")
                    Frame = string.IsNullOrWhiteSpace(s.Frame) ? null : s.Frame,
                    IsFromCodegen = true,
                    Source = StepSource.Codegen,
                    ExecutionMode = StepExecutionMode.Auto,
                    // ★ 录制步骤是确定性真源(工具名 + 参数都在),失败就如实红,
                    //   不再默认允许 AI 自愈 —— 与 GenerateService 两处落库保持一致(铁律 41)
                    AllowAiFallback = false,
                    ParentItem = item          // ← 新增
                });
            }

            // ★ 2026-10-30:这是录制链**第四个**落库点,此前漏了净化 ——
            //   登录块(点眼睛图标/输密码/点"登录")因此被留在用例里,
            //   每轮执行都要重跑一遍登录(用户痛点:"登录这一关浪费很多时间").
            //   登录由框架负责(跑批前 EnsureLoginAsync 统一登录),落库即剥离.
            strippedTotal += TestCase.StripLoginBlock(item);
            cleanedTotal += TestCase.CleanCodegenSteps(item);

            // 重新编号
            for (int i = 0; i < item.TestCaseSteps.Count; i++)
                item.TestCaseSteps[i].StepNumber = i + 1;
        }

        // 同步到文件
        SelectedTestCase?.SyncStepsToTestCaseList();

        SaveAllToLocal();

        LogService.Instance.AddLog("TestRunView",
            $"导入 {toolCallSteps.Count} 个录制步骤 → {targets.Count} 条用例"
            + (strippedTotal > 0 ? $"；剥离登录块 {strippedTotal} 步（登录由框架负责）" : "")
            + (cleanedTotal > 0 ? $"；清洗噪声步骤 {cleanedTotal} 步" : ""),
            "success");

        // 录制只记录"做了什么",不记录"结果应该是什么".没有 assert 步骤时
        // 执行通过只能证明操作能跑完 —— 必须把这层含义说破,否则用户会以为"绿了=结果正确".
        int assertCount = targets
            .SelectMany(t => SelectedTestCase?.TestCaseItemList.FirstOrDefault(x => x.Id == t.Id)?.TestCaseSteps
                ?? Enumerable.Empty<TestCaseStep>())
            .Count(s => string.Equals(s.ToolName, "assert", StringComparison.OrdinalIgnoreCase));
        if (assertCount == 0)
        {
            LogService.Instance.AddLog("TestRunView",
                "本次导入的用例没有任何 assert 断言步骤：执行通过只代表「操作能完成」，不代表「结果正确」。"
                + "请在用例里给关键步骤补 assert（type=text/equals/count/visible …），再重跑验证。",
                "warning");
        }
    }

    private void OnAskAi(Object param)
    {
        string prompt = "";

        if (param is TestCaseStep testCaseStep)
        {
            // 如果传的是整个用例对象
            prompt = $"用例名称: {testCaseStep.StepNumber}\n" +
                     $"执行步骤: {string.Join(" -> ", testCaseStep.EditableStepAction)}";
        }
        else if (param is string text)
        {
            prompt = text;
        }

        if (!string.IsNullOrEmpty(prompt))
        {
            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
            _ea.GetEvent<AskAiEvent>().Publish(prompt);
        }
    }

    private void LoadUserConfigData()
    {
        var usermodel = _storageService.ConfigModel.UserConfig;

        Url = usermodel.Url;

        UserName = usermodel.Username;

        PassWord = usermodel.Password;

        LogService.Instance.AddLog("TestRunView", $"用户数据已更新", "alert");
    }

    private void OnSelectAll()
    {
        foreach (var item in TestCaseItemQueue)
        {
            item.IsSelected = true;
        }
    }

    private void OnDeselectAll()
    {
        foreach (var item in TestCaseItemQueue)
        {
            item.IsSelected = false;
        }
    }

    private async void OnRunAll()
    {

        RunCount += 1;

        productModel = _appContext.CurrentProductModel;

        productModel.RunCount = RunCount;

        _storageService.SaveAppConfig();

        _ea.GetEvent<OpenLogPanelEvent>().Publish();

        // 1. 防止重复触发
        if (IsRunning) return;

        // 2. 基础校验:检查 URL
        if (string.IsNullOrEmpty(Url) || Url.Equals("https://www.baidu.com") || Url.Equals("about:blank"))
        {
            var confirm = MessageBox.Show("当前 URL 可能是默认值或为空，是否继续执行？", "提示",
                                        MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm == MessageBoxResult.No) return;
        }

        // 3. 基础校验:检查队列是否有数据
        if (TestCaseItemQueue == null || TestCaseItemQueue.Count == 0)
        {
            LogService.Instance.AddLog("TestRunView", "执行失败: 当前测试队列为空", "warning");

            return;
        }
        _cts = new CancellationTokenSource();   // ← 统一在此创建

        // ★ 2026-11-19：全跑也走统一收口（报告 / 失败摘要 / 完成事件），
        //   否则"全跑"这条路径又与"选跑"不一致——那正是"有时候没报告"的来源。
        await RunQueueAsync(TestCaseItemQueue.ToList(), "全部用例");
    }

    private async void OnRunPick()
    {
        if (IsRunning) return;

        RunCount += 1;

        productModel = _appContext.CurrentProductModel;

        productModel.RunCount = RunCount;

        _storageService.SaveAppConfig();

        _ea.GetEvent<OpenLogPanelEvent>().Publish();

        _storageService.LogActivity(action: "执行了", target: $"测试用例", user: "admin", status: "Success");

        _cts = new CancellationTokenSource(); // 创建新的控制令牌

        // 获取勾选的用例
        var selectedTests = TestCaseItemQueue.Where(x => x.IsSelected).ToList();

        if (selectedTests.Count == 0)
        {
            LogService.Instance.AddLog("TestRunView", "没有选中的测试用例", "warning");

            return;
        }

        await RunQueueAsync(selectedTests, "选跑");
    }

    /// <summary>
    /// **连续运行全部用例集**（2026-11-19）。
    ///
    /// <para><b>它解决的问题</b>：一个产品通常拆成若干个用例文件（本次实测 5 个）。
    /// 过去只能"点开一个文件 → 全选 → Run → 等它跑完 → 点开下一个"，中间没人看着就断了；
    /// 而且每个文件各自一次登录/菜单扫描，人是被这一步一步绑住的。</para>
    ///
    /// <para><b>为什么不是"每文件跑一遍 ExecuteTestCase"</b>：那样每条用例集之间会重新登录、
    /// 重新连浏览器、重新扫菜单（各 5~15 秒），而且每轮把 IsRunning 拨一次，
    /// 聊天侧会看到"跑完了"五次、agent 的等待也会在第一个文件结束后就返回。
    /// 这里把 **所有文件的所有用例拼成一个队列、一次登录跑完**，收尾时再按文件分组落库。</para>
    /// </summary>
    private async void OnRunSuite()
    {
        if (IsRunning) return;

        var cases = TestCases
            .Where(c => c?.TestCaseItemList is { Count: > 0 })
            .ToList();

        if (cases.Count == 0)
        {
            LogService.Instance.AddLog("TestRunView", "没有可运行的用例集（所有用例文件都是空的）", "warning");
            return;
        }

        if (cases.Count == 1)
        {
            // 只有一个文件时"连续运行"没有意义，直接走选跑（避免两套路径行为不一致）
            SelectedTestCase = cases[0];
            OnSelectAll();
            OnRunPick();
            return;
        }

        RunCount += 1;
        productModel = _appContext.CurrentProductModel;
        productModel.RunCount = RunCount;
        _storageService.SaveAppConfig();

        _ea.GetEvent<OpenLogPanelEvent>().Publish();
        _storageService.LogActivity(action: "执行了", target: "全部用例集", user: "admin", status: "Success");

        // 把 5 个文件的用例拼成一个队列（队列是"本轮真的在跑什么"的唯一展示面）
        var items = BuildSuiteQueue(cases);
        if (items.Count == 0)
        {
            LogService.Instance.AddLog("TestRunView", "全部用例集里没有可执行的用例项", "warning");
            return;
        }

        LogService.Instance.AddLog("TestRunView",
            $"连续运行：{cases.Count} 个用例文件 ｜ {items.Count} 条用例 ｜ "
            + string.Join("、", cases.Select(c => $"「{c.Name}」")), "notice");

        _cts = new CancellationTokenSource();
        await RunQueueAsync(items, "连续运行全部用例集");
    }

    /// <summary>
    /// 把多个用例文件的用例拼进同一个队列，并全选。
    /// <para>插入的仍然是**原对象引用**：执行结果、截图、缺陷单都写回用例文件里的那些实例，
    /// 收尾按"引用属于哪个文件"分组落库（见 <c>SaveExecutionByOwner</c>）。</para>
    /// </summary>
    private List<TestCaseItem> BuildSuiteQueue(IReadOnlyList<TestCase> cases)
    {
        var items = new List<TestCaseItem>();

        TestCaseItemQueue.Clear();
        foreach (var c in cases)
        {
            foreach (var it in c.TestCaseItemList)
            {
                if (it is null) continue;
                it.IsSelected = true;
                TestCaseItemQueue.Add(it);
                items.Add(it);
            }
        }

        // 队列可能是多个文件的合集，但 IStudioInterface 只保存"当前选中用例"的引用；
        // 传 SelectedTestCase 即可（它在连续运行时是本次的主用例文件）。
        _appContext.SyncTestCaseItems(SelectedTestCase);
        return items;
    }

    /// <summary>
    /// 一轮执行的**统一收口**（两个入口 + 连续运行共用）。
    /// <para>收口放在这里而不是各自的 OnRunXxx 里：报告、失败摘要、完成事件三件事
    /// 漏在任一条路径上，用户看到的就是"有时候有报告、有时候没有"。</para>
    /// </summary>
    private async Task RunQueueAsync(IReadOnlyList<TestCaseItem> items, string entryName)
    {
        // 防御：三条入口都应先建好 _cts；万一将来有第四条忘了建，
        // 这里补一个比抛 NRE 好（NRE 会被外层 catch 吞成一句"执行发生错误"）。
        _cts ??= new CancellationTokenSource();

        // 记开始时刻：报告/摘要的"耗时"用它算（BuildRunSummary 不再写 default）
        _runStartedAt = DateTimeOffset.Now;

        // ★ 2026-11-21 多用户仲裁：跑用例是**独占**资源（一套引擎、一份选中项、一份报告归属）。
        //   占不到就让位并说明是谁在跑 —— 硬着头皮跑只会两个人互相打断。
        if (!Core.Services.ResourceArbiter.Default.TryAcquire("test-exec", out var execLease, note: entryName))
        {
            var holder = Core.Services.ResourceArbiter.Default.WhoHolds("test-exec");
            LogService.Instance.AddLog("TestRunView",
                holder is null ? "拒绝启动：跑用例正被占用" : $"拒绝启动：{holder.Describe()}", "warning");
            return;
        }

        try
        {
            IsRunning = true;

            // ★ 2026-12-02（C3 业务侧）：一次执行 = 一条任务账。
            //   放在抢到 lease 之后：没抢到 = 根本没开始跑，建一条 Cancelled 只会污染账。
            _runTaskId = TestRunLedger.Start(
                $"用例执行 · {entryName}（{items.Count} 条）",
                Core.Models.AgentPlanMode.CurrentSessionId);

            _isCancelRequested = false;
            IsRunAllButtonEnable = false;
            IsRunPickButtonEnable = false;
            IsSuiteRunButtonEnable = false;
            IsStopButtonEnable = true;

            // 仅执行选中的集合
            await ExecuteTestCase(items, _cts.Token);

            SelectedTestCase?.SummaryResultsToItems();

            // ★ 断点续跑快照:把本轮每条用例的结果落盘,下一轮可只跑失败/跳过的那批
            SaveRunSnapshot();

            // ★ 用例汇总(含跳过单列,不计通过)
            LogRunSummary();

            // ★ 2026-12-02：落库（ExecuteTestCase 的 finally 里）+ 汇总 + 快照，都算"落库与汇总"阶段
            TestRunLedger.Done(_runTaskId, TestRunLedger.PhasePersist, [$"快照 {items.Count} 条"]);

            LogService.Instance.AddLog("TestRunView", "----------测试用例执行完成---------", "alert");
        }
        catch (OperationCanceledException)
        {
            // 捕获到停止信号
            TestRunLedger.Cancel(_runTaskId, "用户停止执行用例");
            LogService.Instance.AddLog("TestRunView", "用户停止执行用例");
        }
        catch (Exception ex)
        {
            // 这里的 catch 是防止程序崩溃的最后一道防线
            TestRunLedger.Finish(_runTaskId, ok: false, reason: ex.Message);
            LogService.Instance.AddLog("TestRunView", $"执行发生错误: {ex.Message}", "error");
        }
        finally
        {
            // ★ 2026-11-19：报告 + 失败摘要放在 finally，**取消也要出**。
            //   中止的那一轮同样有已跑完的用例，正是"跑了一半"最需要报告的时候。
            TestRunLedger.Begin(_runTaskId, TestRunLedger.PhaseReport);
            try
            {
                FinishRunArtifacts(items, entryName);
                TestRunLedger.Done(_runTaskId, TestRunLedger.PhaseReport, [$"报告与摘要：{entryName}"]);
            }
            catch (Exception ex)
            {
                TestRunLedger.Fail(_runTaskId, TestRunLedger.PhaseReport, "report-failed", ex.Message);
                LogService.Instance.AddLog("TestRunView", $"收尾（报告/摘要）失败: {ex.Message}", "warning");
            }

            // ★ 2026-12-02：整轮结账。**任务 Succeeded 只表示"这一轮跑完了"**，
            //   不代表用例全过（失败条数在报告/摘要里）；已结过账（取消/异常）的不会被覆盖。
            TestRunLedger.Finish(_runTaskId, ok: true);
            _runTaskId = null;

            Application.Current.Dispatcher.Invoke(() =>
            {
                IsRunning = false;
                IsRunAllButtonEnable = true;
                IsRunPickButtonEnable = true;
                IsSuiteRunButtonEnable = true;
                IsStopButtonEnable = false;
                StopButtonText = "STOP";
                _cts?.Dispose();
                _cts = null;
                _ea.GetEvent<LoadingOverlayEvent>().Publish(false);
                _ea.GetEvent<TestExecutionFinishedEvent>().Publish();
            });

            // 释放"跑用例"这块资源（异常/取消路径同样走到这里）
            execLease?.Dispose();
        }
    }

    // OnStop 只发出取消信号,不修改 IsRunning
    private void OnStop()
    {
        if (!IsRunning) return;

        _isCancelRequested = true;

        // 用 Invoke(同步)替代 BeginInvoke(异步),
        //    且必须在 _cts.Cancel() 之前执行,
        //    否则取消回调会在 Cancel() 内部同步触发,
        //    把 finally 里的 "STOP" 续体先于本次调用压入 Dispatcher 队列.
        Application.Current.Dispatcher.Invoke(() =>
        {
            StopButtonText = "Stopping...";
            IsStopButtonEnable = false;
        });

        // 发出取消信号(此时 "Stopping..." 已经设置完毕)
        _cts?.Cancel();

        if (_testBridge != null)
            _testBridge.IsExecutionRunning = false;

        LogService.Instance.AddLog("TestRunView", "停止指令已发送，等待当前步骤完成", "warning");
    }

    #endregion

    #region 协同执行（Web 下发）

    /// <summary>
    /// 协同执行入口（2026-11-22）：独立宿主没有执行器，把"跑用例"转到这里。
    ///
    /// <para><b>调用约定</b>：必须在 UI 线程上调用（<c>RunQueueAsync</c> 内部有
    /// <c>Application.Current.Dispatcher.Invoke</c>，从管道线程直接进会死锁）。
    /// 由 <c>Services.ExecutionPipeServer</c> 负责调度。</para>
    ///
    /// <para><b>为什么复用 OnRunPick 那套</b>：勾选、队列、仲裁、收口（报告 / 失败摘要 /
    /// 完成事件）全在 <c>RunQueueAsync</c> 里，绕过它就会造出"网页跑的那一轮没有报告"。</para>
    /// </summary>
    /// <returns>Started=false 时 Message 说明为什么没跑起来（没匹配 / 已在跑 / 队列空）。</returns>
    public async Task<(bool Started, string Message, Core.Models.TestRunSummary? Summary)> RunByNamesAsync(
        string[]? names, bool unattended)
    {
        if (IsRunning)
            return (false, "桌面端已有一轮用例在执行，等它跑完再发起（不要重复启动）。", null);

        var wanted = (names ?? Array.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n) && n.Trim() != "*")
            .Select(n => n.Trim())
            .ToArray();

        var targets = wanted.Length == 0
            ? TestCases.Where(c => c?.TestCaseItemList is { Count: > 0 }).ToList()
            : TestCases.Where(c => c?.Name is { } cn
                                   && wanted.Any(w => cn.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();

        if (targets.Count == 0)
        {
            var existing = string.Join("、", TestCases.Select(c => c.Name).Take(8));
            return (false,
                $"没有匹配的用例集（要找：{string.Join("、", wanted)}；当前产品/版本下有：{existing}）", null);
        }

        List<TestCaseItem> items;
        if (targets.Count == 1)
        {
            SelectedTestCase = targets[0];
            OnSelectAll();
            items = TestCaseItemQueue.Where(x => x.IsSelected).ToList();
        }
        else
        {
            // 多个用例集合并成一次执行：否则每个文件各登录一次，网页那边要等 N 倍时间
            items = BuildSuiteQueue(targets);
        }

        if (items.Count == 0)
            return (false, "匹配到的用例集里没有可执行的用例项。", null);

        _cts = new CancellationTokenSource();

        // ★ 无人值守语义同步给桥接：不同步的话失败时可能停在"等人工放行"上 ——
        //   网页那头没人能放行，就是永久停住（这类"静默挂死"排查过很多次）。
        _testBridge?.SetRunMode(unattended, stepByStep: false);

        // 租约不在这里取：RunQueueAsync 内部已经按 "test-exec" 独占获取并释放，
        // 外面再取一次会让深度计数对不上（同 owner 可重入，但释放次数会错）。

        LogService.Instance.AddLog("TestRunView",
            $"[协同执行] 桌面端开始执行：{targets.Count} 个用例集 / {items.Count} 条，无人值守={unattended}", "notice");

        await RunQueueAsync(items, "Web 协同执行");
        return (true, "执行完成", BuildRunSummary(items));
    }

    /// <summary>运行中的进度快照（协同执行的 status 查询用）。</summary>
    public Core.Models.TestRunSummary BuildRunningSnapshot(IEnumerable<TestCaseItem>? items = null)
    {
        var all = (items ?? TestCaseItemQueue).ToList();
        var completed = all.Count(i => i.Status is TestCaseStatus.Passed or TestCaseStatus.Failed or TestCaseStatus.Skipped);
        return Core.Models.TestRunSummary.RunningSnapshot(_runStartedAt, all.Count, completed);
    }

    /// <summary>
    /// 远程停止（协同执行用）：由管道服务调用。
    /// <para>内部仍是 UI 线程执行 —— <c>OnStop</c> 里有同步 <c>Dispatcher.Invoke</c>，
    /// 从管道线程直接调会阻塞在"等 UI 线程"上。</para>
    /// </summary>
    public void RequestStopForRemote()
    {
        var app = Application.Current;
        if (app?.Dispatcher is null) return;

        if (app.Dispatcher.CheckAccess()) OnStop();
        else app.Dispatcher.BeginInvoke(new Action(OnStop));
    }

    /// <summary>上一次收口的摘要（没有跑过时返回运行快照）。</summary>
    public Core.Models.TestRunSummary CurrentRunSummary(IEnumerable<TestCaseItem>? items = null)
        => IsRunning ? BuildRunningSnapshot(items) : BuildRunSummary(items);

    #endregion

    #region 测试执行

    #region login

    private static bool IsAnyLoginRelatedStep(string? action)
    {
        if (string.IsNullOrEmpty(action)) return false;
        string a = action.ToLower();

        return a.Contains("登录") || a.Contains("login") ||
               a.Contains("用户名") || a.Contains("密码") || a.Contains("password");
    }

    private static void EnforceLoginCompletedState(TestProvider testProvider)
    {
        testProvider.IsLoggedIn = true;
        testProvider.LoginTime = DateTime.Now;

        // 基础 key(已有)
        testProvider.MarkCompleted("login");
        testProvider.MarkCompleted("input_username");
        testProvider.MarkCompleted("input_password");
        testProvider.MarkCompleted("click_login");

        // ✅ 新增:覆盖"等待/验证"类 key
        testProvider.MarkCompleted("wait_login_success");
        testProvider.MarkCompleted("verify_login_success");
        testProvider.MarkCompleted("assert_login");
        testProvider.MarkCompleted("wait_for_selector_login");
    }

    private bool IsNavigationStep(string action) =>
        action.Contains("导航") || action.Contains("打开") || action.Contains("访问");

    // ── 步骤成功后更新会话状态 
    private void UpdateSessionStateAfterStep(
        TestProvider testProvider, TestCaseStep step, string resultMessage)
    {
        string action = step.EditableStepAction?.ToLower() ?? "";

        // 登录成功
        if (TestCase.IsLoginSubmitStep(step) ||
            (resultMessage.Contains("登录") && resultMessage.Contains("成功")))
        {
            testProvider.IsLoggedIn = true;
            testProvider.LoginTime = DateTime.Now;
            testProvider.MarkCompleted("login");
            testProvider.MarkCompleted("input_username");
            testProvider.MarkCompleted("input_password");
            testProvider.MarkCompleted("click_login");

        }

        // 导航成功:更新当前 URL
        if (IsNavigationStep(step.EditableStepAction))
            testProvider.CurrentUrl = page.Url;

        // 菜单切换:更新当前菜单状态
        UpdateMenuState(testProvider, step.EditableStepAction);
    }

    #endregion

    #region ① 用例执行入口

    // 测试用例执行入口
    private async Task ExecuteTestCase(IEnumerable<TestCaseItem> testCaseItems, CancellationToken token)
    {
        _currentRunId = Guid.NewGuid().ToString();   // 在执行最开始就定好这次"执行记录"的 Id

        // ★ 2026-12-02（C3）：阶段 1 = 准备执行环境（引擎 / 浏览器 / 登录 / 菜单扫描）
        TestRunLedger.Begin(_runTaskId, TestRunLedger.PhasePrepare);

        // 是否真的进过"逐条执行"循环：早退（引擎没起来 / 登录失败）时不能把这一步记成完成
        bool enteredCaseLoop = false;

        // 1. 创建进度日志
        var progressLog = LogService.Instance.AddProgressLog("TestRunView", "正在准备测试资源...");

        // 2. 模拟更新进度
        await Task.Run(async () =>
        {
            for (int i = 0; i <= 100; i += 10)
            {
                await Task.Delay(100);
                progressLog.ProgressValue = i;
            }
            progressLog.Message = " ✅ 准备完成";
            progressLog.ShowProgress = false;
        });

        var items = ApplyRunScope(testCaseItems.ToList()); // ← 只枚举一次,并按运行范围(断点续跑/分片)过滤
        LastRunExecutedCount = items.Count;   // 本轮实际执行的用例数(队列可能更大)
        //清空状态
        foreach (var testCaseItem in items)
        {
            testCaseItem.Status = TestCaseStatus.NotRun;

            testCaseItem.ErrorMessage = string.Empty;

            foreach (var step in testCaseItem.TestCaseSteps)
            {
                step.ActualResult = string.Empty;
                step.Status = TestStepStatus.NotRun;
            }
        }

        await Task.Delay(100);

        try
        {
            IsRunning = true;

            _ea.GetEvent<LoadingOverlayEvent>().Publish(true);

            await Task.Delay(100);

            _ea.GetEvent<LoadingOverlayEvent>().Publish(false);

            LogService.Instance.AddLog("TestRunView", $"正在统计用例数量，共 {items.Count()} 项用例", "notice");

            // ★★★ 2026-11-18（L3 执行段）：**端点由谁提供**由 BrowserEngineManager 决定。
            //   默认（无配置）仍是内置浏览器，行为与旧实现等价；
            //   配成 engine=moli 时这里负责把 `moli serve` 拉起来 —— 这是"没有界面的进程里也能跑"的前提。
            var engine = await Core.Services.BrowserEngineManager.EnsureReadyAsync(token);
            if (!engine.Ok)
            {
                // ★ 2026-12-02：一条用例都没跑成 ⇒ 这轮算失败（不是"跑完了"）
                TestRunLedger.Fail(_runTaskId, TestRunLedger.PhasePrepare, "engine-not-ready", engine.Message);
                TestRunLedger.Finish(_runTaskId, ok: false, reason: $"执行引擎未就绪：{engine.Message}");
                LogService.Instance.AddLog("TestRunView", $"执行引擎未就绪：{engine.Message}", "error");
                return;
            }
            LogService.Instance.AddLog("TestRunView", $"执行引擎：{engine.Message}", "info");

            using var playwright = await Playwright.CreateAsync();

            IBrowser? browser = null;

            int connectRetry = 0;

            while (connectRetry < 3)
            {
                try
                {
                    browser = await playwright.Chromium.ConnectOverCDPAsync(
                        Core.Services.BrowserEngineManager.Endpoint);
                    break;
                }
                catch
                {
                    LogService.Instance.AddLog("TestRunView", $"正在等待浏览器调试端口准备就绪 ({++connectRetry}/5)...", "info");

                    await Task.Delay(500, token);
                }
            }

            if (browser == null)
            {
                LogService.Instance.AddLog("TestRunView", "无法连接到 Playwright，调试端口未响应。", "error");

                return;
            }

            // 找到 UI 渲染页
            page = browser.Contexts.SelectMany(c => c.Pages)
                          .FirstOrDefault(p => !p.Url.StartsWith("extension://") && !p.Url.Contains("background"));

            if (page == null) page = await browser.Contexts[0].NewPageAsync();

            // UI 同步测试
            await page.EvaluateAsync("document.body.style.border = '2px solid #4F46E5'");

            _ea.GetEvent<LoadingOverlayEvent>().Publish(false);

            // --- 新增:登录成功后,框架主动触发一次探测 ---
            LogService.Instance.AddLog("TestRunView", "正在扫描系统菜单", "alert");

            // 1. 创建工具类实例
            _playwrightTools = new PlaywrightTools(_perfTestService);

            _playwrightTools.SetPage(page);

            // ★★★ 2026-11-18：**待测站点配置不完整时直接说清楚**，不要让用例去撞。
        //   内置默认用例（DefaultCase）不含登录步骤 —— 登录由框架统一完成（见 EnsureLoginAsync），
        //   而它需要 Url / UserName / Password 三样都来自「用户配置」。
        //   旧行为：Url 为空时登录被跳过，接着每条用例第一步 quick_navigate 都失败在
        //   「找不到菜单」上，报告写满"导航失败"，根因（没配地址/没填口令）一个字都不提。
        //   判据与「用户配置」保存时的校验**同一个函数**（Core/Services/SiteConfigValidator），
        //   否则会出现"弹窗说没问题、执行时又拦一次"。
        if (!SiteConfigValidator.IsRunnable(Url, UserName, PassWord))
        {
            var issues = SiteConfigValidator.Validate(Url, UserName, PassWord);
            LogService.Instance.AddLog("TestRunView",
                "待测站点配置不完整，未执行："
                + Environment.NewLine + SiteConfigValidator.Describe(issues)
                + Environment.NewLine
                + "请到「用户配置」补齐后再执行（内置默认用例不含登录步骤，登录由框架统一完成）。"
                + "地址/账号/密码缺任一，整批用例都会在第一步失败。", "error");
            return;
        }

        var testProvider = new TestProvider
            {
                CurrentUrl = Url?.Trim() ?? "",
                UserName = UserName?.Trim() ?? "",
                Password = PassWord?.Trim() ?? "",
                Bridge = _testBridge,
                ToolHandler = _playwrightTools
            };

            // ★ 跨轮固化:加载该站点上次沉淀的 AI 自愈修复路径(按站点隔离,不串系统)
            try
            {
                var siteKey = Core.Reporting.RepairCacheStore.SiteKeyOf(Url);
                var persisted = Core.Reporting.RepairCacheStore.Load(
                    _storageService.WorkspaceRoot ?? Path.GetTempPath(), siteKey);
                int added = Core.Reporting.RepairCacheStore.MergeInto(testProvider.RepairCache, persisted);
                if (added > 0)
                    LogService.Instance.AddLog("TestRunView",
                        $"已加载跨轮固化路径 {added} 条（站点 {siteKey}）", "info");
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("TestRunView", $"加载跨轮固化缓存失败（忽略）: {ex.Message}", "warning");
            }

            // 2. 在登录前发起菜单探测任务(不要 await),这会挂载监听器,但不会阻塞后续代码执行
            var architectureTask = _playwrightTools.GetMenuItemAsync(_testBridge, token);
            // ★★★ 2026-11-18：**必须观察这个任务的异常**。
            //   它是有意 fire-and-forget 的（与登录并行，不阻塞），后面只用一个 120s 超时去等结果。
            //   超时或取消之后它仍在跑，最终会在已释放的连接上抛
            //   TargetClosedException / TimeoutException —— 而**没有人观察它**，
            //   于是触发进程级 UnobservedTaskException（实测单个会话刷了 644 次），
            //   堆栈全部指向 Frame.WaitForSelectorAsync(iframe[name='radpFrameNNN'])。
            //   这里挂一个只读 Exception 的延续：不改变业务语义，只是把异常"标记为已观察"。
            _ = architectureTask.ContinueWith(
                t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);

            bool loggedIn = await _loginService.EnsureLoginAsync(page, testProvider, Url, token);

            if (!loggedIn)
            {
                TestRunLedger.Fail(_runTaskId, TestRunLedger.PhasePrepare, "login-failed", "登录失败，终止测试");
                TestRunLedger.Finish(_runTaskId, ok: false, reason: "登录失败，终止测试");
                LogService.Instance.AddLog("TestRunView", "登录失败，终止测试", "error");
                return;
            }

            // 4. 【关键修复】:登录成功后,等待探测任务完成
            LogService.Instance.AddLog("TestRunView", "正在解析扫描到的系统菜单", "alert");

            try
            {
                // 等待探测结果,由于监听器在登录前就挂载了,现在能直接拿到结果
                // ★ 预算必须 ≥ 菜单扫描自身的等待窗口(60s)+ 登录耗时,否则会先超时,菜单表空
                _ = await architectureTask.WaitAsync(TimeSpan.FromSeconds(120), token);

                var menus = testProvider.Bridge?.NavigationMenu ?? new();

                if (menus.Count==0)
                {
                    LogService.Instance.AddLog("TestRunView", "警告：扫描完成但菜单列表为空", "warning");
                }

                foreach (var menuItemInfo in menus)
                {
                    LogService.Instance.AddLog("TestRunView",
                        $"[菜单项] {menuItemInfo.MenuName} -> 地址: {menuItemInfo.IframeUrl}", "alert");
                }
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("TestRunView", $"架构自动扫描超时或失败: {ex.Message}", "warning");
                // 如果 API 没截获到,此时探测逻辑内部应该有 DOM 降级处理
            }


            LogService.Instance.AddLog("TestRunView", $"----------开始执行测试用例---------", "alert");

            // ★ 2026-12-02（C3）：环境就绪，阶段 1 完成
            TestRunLedger.Done(_runTaskId, TestRunLedger.PhasePrepare, [$"本轮 {items.Count} 条用例"]);

            // ★★★ 2026-11-18(L2 第 3 项):**判据收到 TestExecPolicy 一处**.
            //   旧判据是 `items.Count > 1` —— 单条执行一律进交互模式,于是"夜里只回归一条用例"
            //   这种最常见的任务,恰好是唯一会等人的那种:没人点,它就停在那里.
            //   现在:AI 可显式要求(导航参数 Unattended=1),或配置 single 让单条也判红继续;
            //   配置 off 时优先于一切(本地调试就该看到失败停下).
            // ★★★ 2026-11-19：**步进模式必须进判定**。
            //   实测日志：用户开着步进跑 14 条 → 判成"跑批默认无人值守" → 每步都要人放行，
            //   但失败立刻判红继续（"人明明在看着，却被当成没人在场"）。
            var (unattended, unattendedReason) = TestExecPolicy.Decide(_forceUnattended, items.Count, IsStepByStepMode);
            _unattendedBatch = unattended;

            // ★ 桥接侧同步一份：步进门据此判断"这次到底该不该等人"。
            //   两条判据各算一次必然分叉（一个说有人、一个说没人 ⇒ 永久停住）。
            _testBridge?.SetRunMode(unattended, IsStepByStepMode);
            LogService.Instance.AddLog("TestRunView",
                $"本轮共 {items.Count} 条用例 → {(_unattendedBatch ? "无人值守模式（失败直接判红并继续）" : "交互模式（失败可人工介入）")}"
                + $"｜{unattendedReason}｜{ExecutionPolicy.Describe()}", "info");

            // ★ A4:执行前核对"用例绑定的取证基线"是不是当前生效的那一版.
            //   基线的意义是"断言依据的是当时实机长什么样";系统改版后仍拿旧基线跑,
            //   差异就分不清是产品退化还是断言过期,所以必须先把这件事喊出来.
            WarnStaleEvidenceBaseline(items);

            // 遍历执行用例
            TestRunLedger.Begin(_runTaskId, TestRunLedger.PhaseCases);
            enteredCaseLoop = true;
            foreach (var testCaseItem in items)
            {
                // ★ 人工介入熔断计数是"每次运行"级别复用的(旧实现不清零):
                //   一旦前 3 个步骤需要人工,后续**所有**用例的失败步骤都会被强制熔断,
                //   真实原因被"熔断: 人工介入已达上限(3)"覆盖,整份报告失去诊断价值.
                //   熔断的语义应当是"当前用例最多介入 3 次",因此每个用例开头清零.
                testProvider.ManualCount = 0;
                testProvider.SelfHealCount = 0;   // ★ 自愈预算同样是"每用例"级别

                // 每次进入新用例前先检查是否已取消

                // 1. 检查 CancellationToken (用户手动点击 STOP 按钮)
                if (token.IsCancellationRequested) break;

                // 2. 检查 Bridge 状态 (聊天 Agent 下发的全局停止指令)
                // 我们通过查询 Bridge 的最后一条指令来判断
                if (_testBridge?.LastCommand?.Type == BridgeCommandType.AbortAll)
                {
                    LogService.Instance.AddLog("TestRunView", "检测到全局停止指令，正在跳过剩余所有用例", "warning");
                    break;
                }

                // 1. 记录开始前的状态
                var startTime = DateTime.Now;

                var stopWatch = Stopwatch.StartNew();

                int logStartIndex = LogService.Instance.Logs.Count; // 记录日志起始位置

                LogService.Instance.AddLog("TestRunView", $"[用例开始]：{testCaseItem.DisplayName}", "info");

                // ── 跨用例框架复位:防止上一个用例残留的 iframe 上下文污染本用例 ──
                await ResetFrameContextAsync(testProvider, token);

                try
                {
                    // 执行到哪条就展开哪条,其余用例收起(批量执行时只有当前这条可见)
                    foreach (var other in items)
                        if (!ReferenceEquals(other, testCaseItem)) other.IsExpanded = false;
                    testCaseItem.IsExpanded = true;

                    testCaseItem.Status = TestCaseStatus.Running;

                    // ★ 2026-11-19：让聊天侧知道"正在跑哪一条"。
                    //   过去桥上只有"运行中"和条数，模型说不出用户看到的名字。
                    _testBridge?.SetCurrentItem(testCaseItem.DisplayName ?? testCaseItem.Name);

                    _ea.GetEvent<TestItemStatusChangedEvent>().Publish(testCaseItem);


                    var result = await ExecuteTestCaseItem(testCaseItem, page, testProvider, token);

                    if (_testBridge?.LastCommand?.Type == BridgeCommandType.AbortAll) break;

                    stopWatch.Stop();

                    var duration = stopWatch.Elapsed;

                    if (result.IsSuccess)
                    {
                        // ★ 用例里有被跳过的步骤 → 不能算"通过"(假绿的最后一环)
                        bool hasSkipped = testCaseItem.TestCaseSteps.Any(s => s.Status == TestStepStatus.Skipped);
                        testCaseItem.Status = hasSkipped ? TestCaseStatus.Skipped : TestCaseStatus.Passed;

                        testCaseItem.RawData["状态"] = hasSkipped ? "Skipped" : "Passed";

                        LogService.Instance.AddLog("TestRunView",
                            hasSkipped
                                ? $"[用例部分跳过]： {testCaseItem.DisplayName}（含被跳过步骤，需人工复核）,耗时:{duration.TotalSeconds:F2}s"
                                : $"[用例通过]： {testCaseItem.DisplayName},耗时:{duration.TotalSeconds:F2}s",
                            hasSkipped ? "warning" : "success");
                    }
                    else
                    {
                        bool isAiError = result.Message.Contains("[AI_ERROR]");

                        if (isAiError)
                        {
                            testCaseItem.Status = TestCaseStatus.Failed;

                            testCaseItem.RawData["状态"] = "Blocked";

                            LogService.Instance.AddLog("TestRunView", $"[用例阻塞]：AI 反馈: {result.Message}", "warning");
                        }
                        else
                        {
                            testCaseItem.Status = TestCaseStatus.Failed;

                            testCaseItem.RawData["状态"] = "Failed";

                            testCaseItem.ErrorMessage = result.Message;

                            LogService.Instance.AddLog("TestRunView", $"[用例失败]：{result.Message}", "error");

                            string screenshot = await CaptureScreenshot(page, testCaseItem.Id);

                            testCaseItem.ScreenshotPath = screenshot;      // ← 新增

                            await TestCaseOnStepFailed(testCaseItem, result.Message, screenshot, _currentRunId);

                            testCaseItem.ActualResult = $"执行在步骤 {testCaseItem.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Blocked)?.StepNumber} 中断。";
                            testCaseItem.ErrorMessage = result.Message; // 错误原因

                            // 根据错误类型,生成初步的修复方法(或者从 AI 返回值中获取)
                            testCaseItem.RepairSuggestion = GenerateRepairHint(result.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    testCaseItem.Status = TestCaseStatus.Failed;

                    LogService.Instance.AddLog("TestRunView", $"执行过程发生异常: {ex.Message}", "error");
                }
                finally
                {
                    // 【关键点2】:无论成功,失败还是被取消,finally 都会执行
                    stopWatch.Stop();

                    // 执行结束自动收起:结果状态在标题栏图标上,步骤明细按需点开
                    testCaseItem.IsExpanded = false;

                    // 记录耗时
                    testCaseItem.RawData["执行时间"] = startTime.ToString("yyMMdd_HH:mm:ss");
                    testCaseItem.RawData["执行耗时"] = $"{stopWatch.Elapsed.TotalSeconds:F2}s";

                    // 执行日志保存(确保中止前的日志也被写入文件)
                    SaveTestCaseLog(testCaseItem, logStartIndex);

                    _ea.GetEvent<TestItemStatusChangedEvent>().Publish(testCaseItem);

                    // ★ 2026-11-18:把"已完成 X/总数"推给桥接.
                    //   "仍在运行"如果只有总数,模型分不清"卡住了"还是"刚开始",只能反复查或重发.
                    try
                    {
                        _testBridge?.UpdateProgress(TestCaseItemQueue.Count(i =>
                            i.Status is TestCaseStatus.Passed or TestCaseStatus.Failed or TestCaseStatus.Skipped));
                    }
                    catch { /* 进度只是提示,不能影响执行 */ }

                    // ★ 2026-12-02（C3）：任务账的进度心跳（覆盖式，回答"断在第几条"）。
                    //   节流：每 5 条或最后一条写一次 —— 每条都写 = 每条一次 CAS 全量重写账文件。
                    try
                    {
                        int done = TestCaseItemQueue.Count(i =>
                            i.Status is TestCaseStatus.Passed or TestCaseStatus.Failed or TestCaseStatus.Skipped);

                        if (done % 5 == 0 || done >= items.Count)
                        {
                            TestRunLedger.Progress(_runTaskId, TestRunLedger.PhaseCases,
                                $"已跑 {done}/{items.Count}，最后：{testCaseItem.DisplayName}");
                        }
                    }
                    catch { /* 记账只是旁路证据,不能影响执行 */ }
                }
            }
        }
        catch (OperationCanceledException)
        {

            LogService.Instance.AddLog("TestRunView", "用户点击了停止，任务已停止。", "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"执行引擎崩溃: {ex.Message}", "error");
        }
        finally
        {
            IsRunning = false;

            // ★ 2026-11-18：本轮结束就收掉**我们自己拉起的**执行引擎。
            //   理由是测试语义：下一轮应当从干净会话开始（登录态、缓存、localStorage 不跨轮残留）；
            //   复用别人的实例时 Shutdown 不会杀（那是用户手动开的）。
            Core.Services.BrowserEngineManager.Shutdown();

            // 用例跑完就收掉工业协议链路(protocol_call 建的 Modbus/S7 连接),
            // 否则陈旧连接会占住从站,咬到下一个用例.
            _playwrightTools?.CloseProtocolSessions();

            _ea.GetEvent<LoadingOverlayEvent>().Publish(false);

            var allContextCases = _appContext?.TestCaseItems.ToList();


            if (SelectedTestCase != null)
            {
                SelectedTestCase.SummaryResultsToItems();
            }

            // ★ 2026-11-19：连续运行时 items 来自**多个用例文件**，
            //   过去一律按 SelectedTestCase 落库 —— 另外 4 个文件的结果会被写到第一个文件名下
            //   （用户在报告里看到的"某文件 30 条全过"其实是别人的成绩）。
            // ★ 2026-12-02（C3）：逐条执行阶段收尾（被停止的记「跳过」而不是「完成」），落库开始
            if (enteredCaseLoop)
            {
                if (_isCancelRequested || _testBridge?.LastCommand?.Type == BridgeCommandType.AbortAll)
                    TestRunLedger.Skip(_runTaskId, TestRunLedger.PhaseCases, "执行被停止，剩余用例未跑");
                else
                    TestRunLedger.Done(_runTaskId, TestRunLedger.PhaseCases);

                TestRunLedger.Begin(_runTaskId, TestRunLedger.PhasePersist);
            }

            SaveExecutionByOwner(items, _currentRunId);
        }
    }

    /// <summary>
    /// 这条用例项属于哪个用例文件（引用相等）。连续运行时队列里是多份文件的合集，
    /// 缺陷单归属、结果落库都靠它，不能一律当成 SelectedTestCase。
    /// </summary>
    private TestCase? OwnerOf(TestCaseItem item)
    {
        if (item is null) return SelectedTestCase;
        if (SelectedTestCase?.TestCaseItemList?.Contains(item) == true) return SelectedTestCase;

        return TestCases.FirstOrDefault(c => c.TestCaseItemList?.Contains(item) == true) ?? SelectedTestCase;
    }

    /// <summary>
    /// 按"用例项属于哪个用例文件"分组落库。
    /// <para>归属用**引用相等**判定：队列里放的就是各文件的原始实例（见 BuildSuiteQueue），
    /// 不靠名称/Id 反查 —— 那样重名会串。</para>
    /// </summary>
    private void SaveExecutionByOwner(IReadOnlyList<TestCaseItem> items, string runId)
    {
        try
        {
            var groups = new Dictionary<TestCase, List<TestCaseItem>>();

            foreach (var item in items)
            {
                var owner = OwnerOf(item);
                if (owner is null) continue;

                if (!groups.TryGetValue(owner, out var list))
                    groups[owner] = list = new List<TestCaseItem>();
                list.Add(item);
            }

            if (groups.Count == 0) return;

            foreach (var (owner, ownerItems) in groups)
            {
                try
                {
                    owner.SummaryResultsToItems();
                    _storageService.SaveTaseCaseExecution(owner, ownerItems, runId);
                }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("TestRunView",
                        $"保存「{owner.Name}」执行结果失败（其余照常）: {ex.Message}", "warning");
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"保存执行结果失败: {ex.Message}", "warning");
        }
    }

    private string GenerateRepairHint(string error)
    {
        if (error.Contains("Timeout"))
            return "建议：目标元素加载超时。请检查网络延迟，或在步骤中增加 'wait_for_selector'。";
        if (error.Contains("not found") || error.Contains("selector"))
            return "建议：元素定位器失效。请重新录制该步骤，或检查页面 DOM 结构是否发生变更。";
        if (error.Contains("login"))
            return "建议：登录状态已过期。系统已尝试自动重登，请检查账号密码配置。";

        return "建议：点击下方 '询问 AI' 获取详细修复代码。";
    }

    // ── 步骤预检:在 ExecuteTestCaseItem 里,每步执行前先过会话状态机 ──
    private async Task<(bool IsSuccess, string Message)> ExecuteTestCaseItem(
        TestCaseItem item, IPage page, TestProvider testProvider, CancellationToken token)
    {
        testProvider.TestCase = item;
        testProvider.CurrentUrl = page.Url;
        testProvider.TypeHint = _storageService.InferStepTypeHint(
                                    item.TestCaseSteps[0].EditableStepAction);


        LogService.Instance.AddLog("TestRunView",
               $"[{item.DisplayName}] 共 {item.TestCaseSteps.Count} 步 | 登录状态: {(testProvider.IsLoggedIn ? "✅已登录" : "❌未登录")}", "info");

        // ★ 登录由框架负责(用例执行前 EnsureLoginAsync 已统一登录):
        //   已登录时,用例开头的"登录块"(导航登录页/输账号密码/点登录/等待验证登录,
        //   允许块内夹带通用等待)整体跳过——杜绝"框架已登录,执行步骤又导航到
        //   登录页重新登录".未登录则不跳过,由步骤自身/健康检查重登兜底.
        //   判定用 Core.TestCase.CalcLoginBlockEnd(与生成链剥离同一真源).
        int loginBlockEnd = testProvider.IsLoggedIn ? TestCase.CalcLoginBlockEnd(item) : 0;

        foreach (var step in item.TestCaseSteps)
        {
            token.ThrowIfCancellationRequested();

            item.CurrentStepNumber = step.StepNumber;   // ← 新增

            // ✅ ② Bridge AbortAll 检查(聊天停止)—— 新增
            if (_testBridge?.LastCommand?.Type == BridgeCommandType.AbortAll)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[聊天停止] 已在步骤 {step.StepNumber} 处中止", "warning");
                return (false, $"[聊天指令] 步骤 {step.StepNumber} 处收到中止命令");
            }

            step.Status = TestStepStatus.Running;
            step.IsRunning = true;

            try
            {
                // 每步执行前,更新 AI 上下文的"当前步骤"
                testProvider.CurrentStep = step;
                testProvider.StepFailReason = null;   // 清空上次失败原因


                LogService.Instance.AddLog("TestRunView",
                    $"[步骤 {step.StepNumber}/{item.TestCaseSteps.Count}] {step.EditableStepAction}", "notrun");


                // ✅ 同步指挥核心:等待聊天 Agent 放行(步进模式下阻塞,普通模式下直通)
                var decision = await _testBridge.WaitForClearanceAsync(step, token);

                // ★ 2026-11-19：**全局中止必须在这里也生效**。
                //   旧判据只看 ShouldAbort（中止本条），而 StopAllTests / 界面"停止"下发的
                //   AbortAll 在步进门里被映射成 ShouldAbortAll —— 没人看这个字段，
                //   于是"我点了全部停止，它还是把这一步跑完了"。
                if (decision.ShouldAbortAll)
                    return (false, $"全局中止: {decision.AbortReason}");

                if (decision.ShouldAbort)
                    return (false, $"聊天指令中止: {decision.AbortReason}");

                if (decision.ShouldSkip)
                {
                    MarkStepSkipped(step, $"[聊天指令] {decision.SkipReason}");
                    testProvider.RecordStep(step, true, decision.SkipReason, "chat-directed");

                    _testBridge.ReportStatus($"✅ 步骤 {step.StepNumber} 已按指令跳过");
                    continue;
                }

                if (decision.ShouldRedirect)
                {
                    testProvider.StepFailReason =
                        $"[聊天指令重定向] {decision.RedirectPayload}";
                    _testBridge.ReportStatus(
                        $"↪ 步骤 {step.StepNumber} 已重定向: {decision.RedirectPayload}");
                }

                /*
                                // ── 状态机跳过 ──────────────────────────────────────────
                                var skipResult = TrySkipBySessionState(testProvider, step);
                                if (skipResult.ShouldSkip)
                                {
                                    MarkStepSkipped(step, $"[状态机] {skipResult.Reason}");
                                    testProvider.RecordStep(step, true, skipResult.Reason, "skipped");
                                    continue;
                                }

                                // ── 健康检查 ────────────────────────────────────────────
                                var health = await HealthCheckAndRecoverAsync(testProvider, token);
                                if (!health.IsHealthy)
                                {
                                    bool go = await HumanBridgeAsync(testProvider, step, $"健康检查失败: {health.Issue}", token);
                                    if (!go) return (false, $"健康检查失败且人工放弃: {health.Issue}");
                                }
                                if (health.AutoRecovered)
                                    _loginService.ApplyLoginState(testProvider, "已登录");

                                // ── 上下文同步 ──────────────────────────────────────────
                                await SyncContextAsync(testProvider, step, token);

                                // ── 步骤就绪门(★ 2026-10-30)──────────────────────────
                                //   用户实测:"网络卡的时候步骤太快,页面还没渲染".
                                //   假红的典型来源就是"上一步刚点完,下一步已经在找元素"——
                                //   Playwright 的元素自动等待只管"元素存在且可交互",
                                //   管不了"数据还在回来,iframe 内页面正在重建".
                                //   这里等 DOM 静默(自适应:快网几乎零开销,慢网自动多等),
                                //   而不是把某个固定 sleep 调大(那永远是按快网猜的数字).
                                //   自己带等待语义的步骤(导航/切帧/显式等待)不过门,避免白等.
                                bool needsReadyGate = step.ToolName is not (
                                    "navigate" or "switch_to_iframe" or "switch_to_main_frame" or
                                    "wait_for_load_state" or "wait_for_selector" or
                                    "wait_for_timeout" or "wait_for_modal");
                                int readyWaited = needsReadyGate
                                    ? await _playwrightTools.AwaitPageReadyAsync(token: token)
                                    : 0;
                                if (readyWaited >= 500)
                                    LogService.Instance.AddLog("TestRunView",
                                        $"[就绪门] 步骤 {step.StepNumber} 前等待渲染稳定 {readyWaited}ms", "info");

                                // ── 幂等预检 ────────────────────────────────────────────
                                bool alreadyDone = await IdempotencyPreCheckAsync(testProvider, step, token);
                                if (alreadyDone)
                                {
                                    MarkStepSkipped(step, "幂等预检通过,已跳过");
                                    testProvider.RecordStep(step, true, "幂等预检通过", "skipped");
                                    continue;
                                }

                                // ── 核心执行(传入 testProvider)────────────────────────
                                var result = await CoreExecuteWithRepairAsync(
                                    testProvider, step, item, token);

                                // ── 记录结果到 AI 全知历史 ──────────────────────────────
                                testProvider.RecordStep(
                                    step,
                                    passed: result.IsSuccess,
                                    actualResult: result.Message,
                                    executedBy: result.ExecutedBy,   // "codegen" | "ai"
                                    stepFailReason: result.IsSuccess ? null : result.Message);

                                if (result.IsSuccess)
                                {

                                    if (result.ExecutedBy == "ai" && IsAnyLoginRelatedStep(step.EditableStepAction))
                                    {
                                        EnforceLoginCompletedState(testProvider);
                                        LogService.Instance.AddLog("TestRunView",
                                            "AI 确认登录成功,后续所有登录相关步骤将自动跳过", "success");
                                    }
                                }

                                // ── 人工中继 ────────────────────────────────────────────
                                if (!result.IsSuccess)
                                {
                                    if (testProvider.ManualCount >= testProvider.MaxManualCount)
                                    {
                                        MarkStepBlocked(step, result.Message);
                                        return (false, $"熔断: 人工介入 {testProvider.ManualCount} 次");
                                    }

                                    bool continueExec = await HumanBridgeAsync(testProvider, step, result.Message, token);
                                    if (!continueExec)
                                    {
                                        MarkStepSkipped(step, "人工选择跳过");
                                        testProvider.RecordStep(step, false, "人工跳过", "skipped");
                                        continue;
                                    }

                                    await SyncContextAsync(testProvider, step, token);
                                    MarkStepPassed(step, "人工介入完成");
                                    testProvider.RecordStep(step, true, "人工介入完成", "human");
                                    _loginService.ApplyLoginState(testProvider, "人工介入登录完成");
                                    continue;
                                }


                                await PostVerifyAndCheckpointAsync(testProvider, step, token);
                                AdvanceTrialQueue(testProvider, step);
                                MarkStepPassed(step, result.Message);

                                _testBridge.ReportStatus(result.IsSuccess
                                ? $"✅ 步骤 {step.StepNumber} 完成: {Truncate(result.Message, 60)}"
                                : $"❌ 步骤 {step.StepNumber} 失败: {Truncate(result.Message, 60)}");*/


                // ── 登录块跳过:框架已登录,用例前缀的登录步骤不重复执行 ──
                if (loginBlockEnd > 0 && step.StepNumber <= loginBlockEnd)
                {
                    const string blockReason = "已登录，跳过登录块（登录由框架负责）";
                    LogService.Instance.AddLog("TestRunView",
                        $"[登录块跳过] 步骤 {step.StepNumber}: {step.EditableStepAction}", "info");
                    step.ExecutedBy = "skipped";
                    MarkStepSkipped(step, $"[状态机] {blockReason}");
                    testProvider.RecordStep(step, true, blockReason, "skipped");
                    _testBridge.ReportStatus($"⏭ 步骤 {step.StepNumber} 已跳过: {blockReason}");
                    continue;
                }

                // ── 状态机跳过:会话过期重登等中间态下出现的登录类步骤 ──
                var skipResult = TrySkipBySessionState(testProvider, step);
                if (skipResult.ShouldSkip)
                {
                    step.ExecutedBy = "skipped";
                    MarkStepSkipped(step, $"[状态机] {skipResult.Reason}");
                    testProvider.RecordStep(step, true, skipResult.Reason, "skipped");
                    _testBridge.ReportStatus($"⏭ 步骤 {step.StepNumber} 已跳过: {skipResult.Reason}");
                    continue;
                }

                // ── 健康检查:验证码/意外弹窗/登录页检测;
                //    会话失效由框架自动重登(后续只判断登录状态,不再清会话逼脚本重登)──
                var health = await HealthCheckAndRecoverAsync(testProvider, token);
                if (!health.IsHealthy)
                {
                    bool go = await HumanBridgeAsync(testProvider, step, $"健康检查失败: {health.Issue}", token);
                    if (!go) return (false, $"健康检查失败且人工放弃: {health.Issue}");
                }
                if (health.AutoRecovered)
                    _loginService.ApplyLoginState(testProvider, "已登录");

                var result = await RunStepWorkflowAsync(testProvider, step, item, token);
                
                step.ExecutedBy = result.ExecutedBy;   // ← 新增,驱动 UI 徽章
                
                testProvider.RecordStep(step, result.IsSuccess, result.Message, result.ExecutedBy,
                    result.IsSuccess ? null : result.Message);

                // ★ 跳过是"没验成",必须落成独立状态(Skipped),不能记成通过(假绿的根源之一).
                if (result.IsSkipped)
                {
                    MarkStepSkipped(step, result.Message);
                    _testBridge.ReportStatus($"⏭ 步骤 {step.StepNumber} 已跳过: {Truncate(result.Message, 60)}");
                    continue;
                }

                if (result.IsSuccess)
                {

                    await PostVerifyAndCheckpointAsync(testProvider, step, token);
                    AdvanceTrialQueue(testProvider, step);
                    MarkStepPassed(step, result.Message);
                }
                else
                {
                    MarkStepBlocked(step, result.Message, ClassifyFailure(result.Message));
                    return (false, result.Message);
                }

                _testBridge.ReportStatus(result.IsSuccess
                    ? $"✅ 步骤 {step.StepNumber} 完成: {Truncate(result.Message, 60)}"
                    : $"❌ 步骤 {step.StepNumber} 失败: {Truncate(result.Message, 60)}");

            }
            catch (OperationCanceledException)
            {
                // 重置状态后向上抛
                step.IsRunning = false;
                step.Status = TestStepStatus.NotRun;
                throw;
            }
            catch (Exception ex)
            {
                step.IsRunning = false;                      // ← 确保重置
                step.Status = TestStepStatus.Blocked;
                step.ActualResult = ex.Message;
                LogService.Instance.AddLog("TestRunView",
                    $"步骤 {step.StepNumber} 异常: {ex.Message}", "error");
                return (false, ex.Message);
            }
            finally
            {
                // 不论成功失败,确保 IsRunning 为 false
                step.IsRunning = false;
            }
        }

        await FinalizeAsync(testProvider, item, token);

        return (true, "成功");
    }

    private record SkipDecision(bool ShouldSkip, string Reason);

    private SkipDecision TrySkipBySessionState(TestProvider testProvider, TestCaseStep step)
    {
        if (testProvider.IsLoggedIn)
        {
            // 登录四类精确判定(Core 单一真源,与生成链剥离共用):
            // 过宽会把"点击登录管理菜单"误判为登录步静默跳过,过窄则漏判退化成重新登录
            if (TestCase.IsLoginCredentialStep(step))
                return new(true, "已登录，跳过输入账号/密码");

            if (TestCase.IsLoginSubmitStep(step))
                return new(true, "已登录，跳过点击登录");

            if (TestCase.IsLoginNavigateStep(step))
                return new(true, "已登录，跳过导航到登录页");

            if (TestCase.IsLoginVerifyStep(step))
                return new(true, "已登录，跳过等待/验证登录成功");
        }

        // 导航步骤:当前URL已是目标页面
        if (IsNavigationStep(step.EditableStepAction))
        {
            // 只有步骤文案里写了明确 URL 才做"已经在目标页"的短路判断;
            // 旧实现直接 new Uri(targetUrl),遇到 {{url}} 这种占位符会抛 UriFormatException.
            string? actionUrl = ExtractUrlFromAction(step.EditableStepAction);
            if (!string.IsNullOrEmpty(actionUrl))
            {
                string targetUrl = ResolveRuntimeUrl(actionUrl);
                if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri) &&
                    testProvider.CurrentUrl.Contains(
                        targetUri.PathAndQuery.Split('?')[0],
                        StringComparison.OrdinalIgnoreCase))
                {
                    return new(true, $"当前已在目标页面，跳过导航: {targetUrl}");
                }
            }
        }

        // 自定义已完成动作
        string actionKey = NormalizeActionKey(step.EditableStepAction);
        if (!string.IsNullOrEmpty(actionKey) && testProvider.IsCompleted(actionKey))
            return new(true, $"该操作在本用例中已完成: {actionKey}");

        return new(false, "");
    }

    private void UpdateMenuState(TestProvider testProvider, string? action)
    {
        if (string.IsNullOrEmpty(action)) return;

        var topMenus = new[] { "系统概览","数据查询","采集配置","发布配置",
                           "报警管理","日志管理","设备管理","系统管理",
                           "个人中心","配置中心","超级管理员" };

        foreach (var menu in topMenus)
        {
            if (action.Contains(menu))
            {
                testProvider.CurrentMenu = menu;
                return;
            }
        }
    }

    private static string NormalizeActionKey(string? action)
    {
        if (string.IsNullOrEmpty(action)) return "";
        // 简化:取前20字符作为去重key(可根据需要扩展)
        return action.Trim().ToLower()[..Math.Min(action.Length, 20)];
    }

    #endregion

    #region ② 健康检查

    private async Task<HealthCheckResult> HealthCheckAndRecoverAsync(
    TestProvider testProvider, CancellationToken token)
    {
        try
        {
            // 检查 1:验证码
            string bodyText = "";
            try { bodyText = await page.InnerTextAsync("body"); } catch { }

            if (bodyText.Contains("安全验证") || bodyText.Contains("验证码"))
            {
                LogService.Instance.AddLog("TestRunView", "检测到验证码，等待处理...", "warning");
                int waited = 0;
                while (waited < 60)
                {
                    await Task.Delay(2000, token);
                    waited += 2;
                    bodyText = await page.InnerTextAsync("body");
                    if (!bodyText.Contains("安全验证") && !bodyText.Contains("验证码"))
                        return new HealthCheckResult { AutoRecovered = true };
                }
                return new HealthCheckResult { IsHealthy = false, Issue = "验证码未在60秒内处理" };
            }

            // 检查 2:意外弹窗(非业务弹窗)
            var unexpectedDialog = await page.EvaluateAsync<string>("""
            (() => {
                // 检查错误提示弹窗（非 el-dialog 业务弹窗）
                const errBox = document.querySelector('.el-message-box__wrapper:not([style*="display: none"])');
                if (errBox) {
                    const msg = errBox.querySelector('.el-message-box__message');
                    return msg?.textContent?.trim() || '未知弹窗';
                }
                return '';
            })()
            """);

            if (!string.IsNullOrEmpty(unexpectedDialog))
            {
                LogService.Instance.AddLog("TestRunView",
                    $"检测到意外弹窗: {unexpectedDialog}，尝试关闭", "warning");

                // 尝试自动关闭
                await testProvider.ToolHandler.ExecuteToolAsync("click_by_text",
                    JsonConvert.SerializeObject(new { text = "确定" }), token);
                await Task.Delay(500, token);
                return new HealthCheckResult { AutoRecovered = true };
            }

            bool isLoginPage = await page.EvaluateAsync<bool>("""
            () => document.querySelector('input[type=password]') !== null
                  && (document.querySelector('[class*="login"]') !== null
                      || document.title.toLowerCase().includes('login'))
            """);

            if (isLoginPage)
            {
                // ✅ 先查会话状态,如果框架已知是登录状态就不触发重登
                if (testProvider.IsLoggedIn)
                {
                    LogService.Instance.AddLog("TestRunView",
                        "健康检查：页面显示登录页，但会话状态为已登录，可能是页面闪烁，等待500ms后重试", "warning");

                    await Task.Delay(500, token);

                    // 再次检查
                    string urlAfterWait = page.Url;
                    if (_loginService.IsLoggedInByUrl(urlAfterWait))
                        return new HealthCheckResult { IsHealthy = true, AutoRecovered = true };
                }

                LogService.Instance.AddLog("TestRunView",
                    "Session 失效，检测到登录页，尝试自动重登", "warning");

                bool relogged = await _loginService.ReLoginAsync(page, testProvider, testProvider.ToolHandler, Url, token);

                return new HealthCheckResult
                {
                    IsHealthy = relogged,
                    AutoRecovered = relogged,
                    Issue = relogged ? "" : "自动重登失败"
                };
            }

            return new HealthCheckResult { IsHealthy = true };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 评估本身失败(如页面正在导航)不阻断执行——真实问题由步骤自身的
            // 执行/重试/自愈链暴露,避免瞬时抖动误触人工介入
            LogService.Instance.AddLog("TestRunView", $"健康检查跳过: {ex.Message}", "warning");
            return new HealthCheckResult { IsHealthy = true };
        }
    }

    #endregion

    #region ③ 上下文同步

    private async Task SyncContextAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        // ★ 2026-10-29 层 1(录制链治本):步骤自带帧归属 → 按声明切,**不再猜**.
        //   录制解析(PlaywrightCodegenService.ParseGeneratedCode / MergeFrameContext)会给每个
        //   步骤写死 Frame:菜单/外层壳 = "main",功能页 = iframe 选择器.
        //   因此这里不需要再看"步骤文案里有没有菜单名"这类启发式 —— 那套东西在
        //   "菜单在 iframe 外,功能在 iframe 内"的结构下必错(用户实测点"历史查询"失败).
        if (!string.IsNullOrWhiteSpace(step.Frame))
        {
            // 切换步骤自己就是在切帧,别再按 Frame 切一次(否则每步切两遍)
            if (step.ToolName is "switch_to_iframe" or "switch_to_main_frame") return;

            await ApplyDeclaredFrameAsync(testProvider, step, token);
            return;
        }

        // 如果不是导航/菜单操作,且当前不在 iframe 里
        if (!IsMenuStep(step.EditableStepAction) && !testProvider.IsInIframe)
        {
            // 尝试自动切入 iframe 0
            await testProvider.ToolHandler.ExecuteToolAsync("switch_to_iframe", "{\"index\":0}", token);
            testProvider.IsInIframe = true;
        }

        // ✅ Fix #3: 录制步骤已显式控制 iframe,跳过自动管理
        if (step.ToolName is "switch_to_iframe" or "switch_to_main_frame")
        {
            LogService.Instance.AddLog("TestRunView",
                $"[iframe跳过自动同步] 步骤 {step.StepNumber}: {step.ToolName}", "info");
            return;
        }
        try
        {
            // 还原变量(从上一个 Checkpoint)
            if (testProvider.LastCheckpoint?.Variables.Any() == true)
                foreach (var kv in testProvider.LastCheckpoint.Variables)
                    testProvider.Variables.TryAdd(kv.Key, kv.Value);

            // ✅ 只有非录制步骤(无 ToolName)才自动管理 iframe
            bool isCodegenStep = !string.IsNullOrWhiteSpace(step.ToolName);
            if (isCodegenStep)
            {
                // 录制步骤:信任步骤本身的 iframe 指令,不自动切换
                return;
            }

            // 确认 iframe 状态(根据步骤类型推断)
            bool stepNeedsIframe = !IsMenuStep(step.EditableStepAction);

            if (stepNeedsIframe && !testProvider.IsInIframe)
            {
                // 尝试切换到 iframe
                var result = await testProvider.ToolHandler.ExecuteToolAsync(
                    "switch_to_iframe",
                    JsonConvert.SerializeObject(new { index = "0" }), token);

                if (result.StartsWith("✓"))
                    testProvider.IsInIframe = true;
            }
            else if (!stepNeedsIframe && testProvider.IsInIframe)
            {
                await testProvider.ToolHandler.ExecuteToolAsync(
                    "switch_to_main_frame", "{}", token);
                testProvider.IsInIframe = false;
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView",
                $"上下文同步警告: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 按步骤声明的 <see cref="TestCaseStep.Frame"/> 切帧(幂等).
    ///
    ///   "main" → switch_to_main_frame
    ///   其它    → switch_to_iframe(selector=…),支持 <c>url=</c> / <c>name=</c> / CSS
    ///
    /// 切失败**不判红**,只记 warning:SUT 每次菜单导航都会重建 iframe,录制时的
    /// <c>#sframe611</c> 到回放时早换了编号(已归一化为 <c>iframe[name^='radpFrame']</c> 之类),
    /// 真找不到就交给工具级兜底(ClickByText 的主框架/菜单语义兜底,Type 的跨帧 placeholder 兜底).
    /// 判红只会把"选择器漂移"变成"用例挂了",掩盖真问题.
    /// </summary>
    private async Task ApplyDeclaredFrameAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        string desired = step.Frame!.Trim();

        bool wantMain = desired.Equals(TestCaseStep.FrameMain, StringComparison.OrdinalIgnoreCase);
        bool nowMain = !(testProvider.IsInIframe || (testProvider.ToolHandler?.IsInIframe ?? false));

        try
        {
            if (wantMain)
            {
                if (nowMain) return;                       // 已在主框架:幂等跳过
                string r = await testProvider.ToolHandler.ExecuteToolAsync(
                    "switch_to_main_frame", "{}", token);
                testProvider.IsInIframe = false;
                LogService.Instance.AddLog("TestRunView",
                    $"[帧归属] 步骤 {step.StepNumber} 声明在主框架 → {r}", "info");
                return;
            }

            // 目标 iframe:泛化 "iframe" 且已在帧内就别重复切
            if (!nowMain && desired.Equals("iframe", StringComparison.OrdinalIgnoreCase)) return;

            string args = JsonConvert.SerializeObject(new { selector = desired, index = 0 });
            string res = await testProvider.ToolHandler.ExecuteToolAsync(
                "switch_to_iframe", args, token);

            bool ok = !res.Contains("失败") && !res.Contains("未找到");
            if (ok) testProvider.IsInIframe = true;

            LogService.Instance.AddLog("TestRunView",
                $"[帧归属] 步骤 {step.StepNumber} → iframe[{desired}]："
                + (ok ? "已切入" : "切不到（交工具级兜底）") + $" {res}",
                ok ? "info" : "warning");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView",
                $"[帧归属] 步骤 {step.StepNumber} 切帧异常（已忽略，交兜底）：{ex.Message}", "warning");
        }
    }

    private bool IsMenuStep(string action)
    {
        var topMenus = new[]
        {
        "系统概览","数据查询","采集配置","发布配置",
        "报警管理","日志管理","设备管理","系统管理",
        "个人中心","配置中心","超级管理员"
    };
        return topMenus.Any(m => action.Contains(m));
    }

    #endregion

    #region ④ 幂等预检

    private async Task<bool> IdempotencyPreCheckAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        // 仅对断言步骤做幂等检查(避免重复执行已验证的状态)
        if (step.ToolName != "assert") return false;

        try
        {
            // 用断言工具检查目标状态是否已满足
            string checkResult = await testProvider.ToolHandler.ExecuteToolAsync(
                "assert", step.ToolArgs, token);

            return checkResult.StartsWith("✓");
        }
        catch { return false; }
    }

    #endregion

    #region ⑤⑥ 核心执行 + AI 自愈

    // 从 ToolArgs JSON 中提取 URL
    private static string? ExtractUrlFromToolArgs(string? toolArgs)
    {
        if (string.IsNullOrWhiteSpace(toolArgs)) return null;
        try
        {
            var dict = JsonConvert.DeserializeObject<Dictionary<string, string>>(toolArgs);
            if (dict != null)
            {
                // 大小写不敏感:生成侧写 "URL" / "Url" 时不能再退回默认地址
                foreach (var kv in dict)
                {
                    if (string.Equals(kv.Key, "url", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(kv.Value))
                        return kv.Value;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 把生成时保留的 {{url}} 占位符替换成顶部配置的被测系统地址.
    /// 生成提示词(generation.md)要求步骤 JSON 保留 {{url}},这样换环境不用改用例;
    /// 但执行侧旧实现把这个字面量直接交给 Playwright —— GotoAsync("{{url}}") 必然抛错,
    /// 重试 3 次后报"导航失败: {{url}}",而顶部地址明明是配好的,用户完全无从判断.
    /// </summary>
    private string ResolveRuntimeUrl(string? rawUrl)
    {
        string siteUrl = (Url ?? "").Trim().TrimEnd('/');

        if (string.IsNullOrWhiteSpace(rawUrl)) return siteUrl;

        string resolved = rawUrl
            .Replace("{{url}}", siteUrl, StringComparison.OrdinalIgnoreCase)
            .Replace("{{baseurl}}", siteUrl, StringComparison.OrdinalIgnoreCase)
            .Replace("{{base_url}}", siteUrl, StringComparison.OrdinalIgnoreCase)
            .Trim();

        // 步骤里只写了相对路径(/login)→ 补上站点根
        if (resolved.StartsWith('/') && siteUrl.Length > 0)
            resolved = siteUrl + resolved;

        return resolved;
    }

    private async Task<StepResult> RunNavigationAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        // ✅ Fix #2: 优先从 ToolArgs 读取,再从 StepAction 提取,最后用默认 URL
        string targetUrl = ResolveRuntimeUrl(
            ExtractUrlFromToolArgs(step.ToolArgs)
            ?? ExtractUrlFromAction(step.EditableStepAction)
            ?? Url);

        // 地址不可用就别再重试 3 次,再把 {{url}} 这种原始占位符抛给用户:
        // 这是配置/用例问题,不是网络抖动,重试只会白等 7 秒.
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out _))
        {
            string why = string.IsNullOrWhiteSpace(targetUrl)
                ? "导航地址为空"
                : $"导航地址无效「{targetUrl}」";
            LogService.Instance.AddLog("TestRunView",
                $"[框架导航] 步骤{step.StepNumber} {why}：请检查顶部「被测系统地址」是否为完整 URL", "error");
            return StepResult.Fail($"{why}（请检查顶部被测系统地址或步骤中的 URL）");
        }

        LogService.Instance.AddLog("TestRunView",
            $"[框架导航] 步骤{step.StepNumber}「{Truncate(step.EditableStepAction, 30)}」→ {targetUrl}", "info");

        // 指数退避重试
        for (int attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested(); // ✅ 每次重试前检查
            try
            {
                await page.GotoAsync(targetUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30_000     // ✅ 缩短超时,避免长时间阻塞
                });

                try
                {
                    await page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                    new() { Timeout = 20000 });
                }
                catch { }

                testProvider.SharedHistory.Add(new
                {
                    role = "user",
                    content = $"[框架导航] {step.EditableStepAction} → {targetUrl}"
                });
                testProvider.SharedHistory.Add(new
                {
                    role = "assistant",
                    content = "[FINISH]"
                });

                return StepResult.Ok($"导航至 {targetUrl}");
            }
            catch (Exception ex)
            {
                int delay = (int)Math.Pow(2, attempt) * 1000;
                LogService.Instance.AddLog("TestRunView",
                    $"导航重试 {attempt + 1}/3，等待 {delay}ms: {ex.Message}", "warning");
                await Task.Delay(delay, token);
            }
        }

        return StepResult.Fail($"导航失败（重试3次）: {targetUrl}");
    }

    // ── 缓冲断言(异步数据加载场景) ──
    private async Task<StepResult> RunBufferedAssertAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        // ✅ 前置:如果是登录验证类断言,且当前已登录,直接通过
        if (testProvider.IsLoggedIn && TestCase.IsLoginVerifyStep(step))
        {
            LogService.Instance.AddLog("TestRunView",
                $"[断言短路] 步骤{step.StepNumber} 已确认登录，跳过登录成功验证", "info");
            return StepResult.Ok("已登录，断言直接通过", "skipped");
        }


        string lastFailure = "";
        // ★ A3:重试期间页面可能被外部改动(定时刷新/自动跳转/其它进程操作)——
        //   盲重试拿到的"通过"是不可信的.这里用"页面指纹"记录每次尝试时的页面形态.
        string firstFingerprint = await PageFingerprintAsync(testProvider, token);
        int navigationsDuringRetry = 0;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                // ★ A3:重试前先刷新页面上下文(iframe 可能已被替换,URL 可能已变),
                //   再比一次指纹,页面跳转过就在失败原因里明确写出来.
                RefreshPageContext(testProvider);

                // ★ 2026-10-30:慢网断言最容易假红——页面还在渲染就取 body,
                //   读到的自然是旧内容.退避只负责别压垮后端,"渲染好没好"问页面.
                await _playwrightTools.AwaitPageReadyAsync(quietMs: 800, token: token);

                var fp = await PageFingerprintAsync(testProvider, token);
                if (!string.Equals(UrlPart(fp), UrlPart(firstFingerprint), StringComparison.OrdinalIgnoreCase))
                {
                    navigationsDuringRetry++;
                    LogService.Instance.AddLog("TestRunView",
                        $"[断言重试] 步骤{step.StepNumber} 重试期间页面发生跳转"
                        + $"（{UrlPart(firstFingerprint)} → {UrlPart(fp)}），已刷新上下文后重试", "warning");
                }
                else if (!string.Equals(fp, firstFingerprint, StringComparison.Ordinal))
                {
                    LogService.Instance.AddLog("TestRunView",
                        $"[断言重试] 步骤{step.StepNumber} 重试期间页面内容发生变化（指纹变化），继续重试但结果需复核", "info");
                }
            }

            string result;

            if (!string.IsNullOrEmpty(step.ToolName))
            {
                result = await testProvider.ToolHandler.ExecuteToolAsync(step.ToolName, step.ToolArgs, token);
            }
            else
            {
                // ★ 无录制指令的断言步骤:**必须真的校验预期内容**.
                //   旧实现只是取 body 再看"返回文案里有没有成功标记" ——
                //   等价于"页面里没有'失败'二字就算通过",根本不比对预期内容(假绿).
                var body = await testProvider.ToolHandler.ExecuteToolAsync("get_text",
                    JsonConvert.SerializeObject(new { selector = "body" }), token);

                // 旧录制数据里的"步骤执行成功"是占位文案,不能当预期去比对(也绝不能算通过)
                string expect = TestCase.HasMeaningfulExpectation(step.ExpectedResult)
                    ? ExtractExpectation(step.ExpectedResult)
                    : "";
                if (string.IsNullOrEmpty(expect))
                {
                    // ★ 2026-10-29(A2):没有预期内容 = 这条断言**根本无法判定**.
                    //   旧实现退回"页面可读就算过"的最弱判定 → 又一种假绿(页面空着也能过).
                    //   现在直接标红并说明是**用例缺陷**:补"预期输出"才能判,重试没有意义.
                    string msg = $"[缺预期内容]: 步骤{step.StepNumber}「{step.EditableStepAction}」未声明预期输出，"
                               + "无法判定成败 —— 请在用例里补「预期输出」（例：页面包含『C.D.TAG1』）";
                    LogService.Instance.AddLog("TestRunView", msg, "error");
                    return StepResult.Fail(msg);
                }

                bool hit = body.Contains(expect, StringComparison.OrdinalIgnoreCase);
                result = hit
                    ? $"[断言成功]: 页面包含预期内容 '{expect}'"
                    : $"[断言失败]: 期望页面包含 '{expect}'，实际未包含（页面文本前 200 字：{Truncate(body, 200)}）";
            }

            // ★★★ 2026-11-19：成功判定改走结构化判据。
            //   旧实现是 `result.StartsWith("✓") || IsFinishSignal(result)` —— 而 SmartAssert
            //   实际返回 "…[断言成功]: …"，靠的是 IsFinishSignal 里"括号含『成功』二字"那条规则。
            //   也就是说把标签改成"[断言通过]"，所有断言会判失败，症状是"整批突然全红"，
            //   看起来像被测系统崩了。现在先问 AssertVerdict（只认固定标签），
            //   认不出来（不是断言结果）才回退到原有的 ✓/FINISH 判定。
            bool passed = Core.Models.AssertVerdict.Of(result)
                          ?? (result.StartsWith("✓") || IsFinishSignal(result));

            if (passed) return StepResult.Ok(result);

            // ★ 留住最后一次失败详情(哪个选择器,期望什么,实际是什么)——
            //   旧实现只回一句"缓冲重试3次后仍未通过",报告里看不到真实原因,无法定位.
            lastFailure = result;
            LogService.Instance.AddLog("TestRunView",
                $"断言缓冲重试 {attempt + 1}/3: {Truncate(result, 120)}", "warning");

            await Task.Delay(1500 * (attempt + 1), token);
        }

        // ★ A3:页面在重试期间跳转过,就把这件事写进失败原因(结果不可信要能看出来)
        string noise = navigationsDuringRetry > 0
            ? $"（注意：重试期间页面跳转 {navigationsDuringRetry} 次，结果可能受页面变化影响）"
            : "";
        return StepResult.Fail($"断言失败（缓冲重试3次后仍未通过）{noise}: {lastFailure}");
    }

    /// <summary>
    /// 页面指纹:`<URL>|<正文长度>|<正文前 400 字哈希>`.
    /// ★ A3 用:重试前比对,判断"页面被谁动过",避免拿被改过的页面当真结果.
    /// 读取失败不抛(页面正忙/帧重建中很常见),返回 URL-only 的降级指纹.
    /// </summary>
    private static async Task<string> PageFingerprintAsync(TestProvider testProvider, CancellationToken token)
    {
        string url = testProvider.CurrentUrl ?? "";
        try
        {
            string body = await testProvider.ToolHandler.ExecuteToolAsync("get_text",
                JsonConvert.SerializeObject(new { selector = "body" }), token);

            string head = body.Length > 400 ? body[..400] : body;
            int h = 17;
            foreach (char c in head) h = unchecked(h * 31 + c);
            return $"{url}|{body.Length}|{h}";
        }
        catch
        {
            return $"{url}||0";
        }
    }

    private static string UrlPart(string fingerprint)
        => fingerprint.Split('|')[0];


    // ── 录制步骤单次执行 ──
    private async Task<StepResult> ExecuteCodegenStepAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested(); // ✅ 执行前检查

            string args = string.IsNullOrWhiteSpace(step.ToolArgs) ? "{}" : step.ToolArgs;

            LogService.Instance.AddLog("TestRunView",
                $"[录制] {step.ToolName}({args})", "step");

            string result = await testProvider.ToolHandler.ExecuteToolAsync(step.ToolName, args, token);
            bool ok = IsFinishSignal(result) || result.StartsWith("✓")
                      || (IsReadOnlyTool(step.ToolName) && !LooksLikeFailure(result));

            if (ok)
            {
                testProvider.SharedHistory.Add(new
                {
                    role = "user",
                    content = $"[框架] 步骤 {step.StepNumber}: {step.EditableStepAction}"
                });
                testProvider.SharedHistory.Add(new
                {
                    role = "assistant",
                    content = $"[FINISH] [{step.ToolName}]: {result}"
                });
                step.Source = StepSource.Codegen;
                return StepResult.Ok(result);
            }

            return StepResult.Fail(result);
        }
        catch (OperationCanceledException) { throw; }   // ✅ 不吞
        catch (Exception ex)
        {
            return StepResult.Fail($"执行异常: {ex.Message}");
        }
    }


    // ── 解析 Agent 回复的结论
    private enum VerdictKind { Finish, Blocked, ApiError, Thinking, InProgress }

    private record AgentVerdict(VerdictKind Kind, string Reason = "");

    private AgentVerdict ParseAgentVerdict(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new(VerdictKind.Thinking);

        if (IsFinishSignal(text))
            return new(VerdictKind.Finish);

        if (text.Contains("[BLOCKED]"))
        {
            string reason = text.Split("[BLOCKED]:").LastOrDefault()?.Trim()
                            ?? text.Replace("[BLOCKED]", "").Trim();
            return new(VerdictKind.Blocked, reason);
        }

        if (text.StartsWith("[API_ERROR]") || text.StartsWith("[AI_ERROR]"))
            return new(VerdictKind.ApiError, text);

        // 纯思考链(<think> 存在但清洗后为空)
        // 此处 text 已经过 FilterThinkingProcess,若为空说明只有思考链
        if (string.IsNullOrWhiteSpace(text))
            return new(VerdictKind.Thinking);

        return new(VerdictKind.InProgress);
    }


    private async Task<StepResult> CoreExecuteWithRepairAsync(
    TestProvider testProvider,
    TestCaseStep step,
    TestCaseItem item,
    CancellationToken token)
    {
        // ✅ Fix #4: 同时检查 ToolName 和 StepAction 文本
        // ★ 2026-10-29:只有**没有录制指令**的步骤(AI 步骤)才允许用文案启发式分流.
        //   旧实现对任何步骤都看文案,于是"读取访问控制页正文"这种描述里带"访问"两个字的
        //   录制步骤会被劫持成"页面导航",把用例带到配置 URL(登录页)上,原步骤根本没执行 ——
        //   现象是断言莫名其妙失败,报告里的实际结果是"导航至 …/login".
        //   带 ToolName 的步骤意图已经由工具名唯一确定,不该再被文案改写.
        bool hasRecordedTool = !string.IsNullOrWhiteSpace(step.ToolName);

        bool isNavigate = step.ToolName == "navigate"
                          || (!hasRecordedTool && IsNavigationStep(step.EditableStepAction));
        if (isNavigate)
            return await RunNavigationAsync(testProvider, step, token);

        // ★ 无录制指令,动作是"验证/断言"的步骤 → 本地确定性断言(有预期内容)或
        //   **明确标红"缺预期内容"**(没有预期内容).绝不再退回"交回 AI 自己看着办":
        //   AI 觉得像就说过,等于按文案猜结果(A2 的假绿来源).
        //   注意排除"验证码"这类把"验证"当名词用的动作,否则输入框步骤会被误判成断言.
        bool isAssert = step.ToolName == "assert"
                        || (!hasRecordedTool
                            && !step.EditableStepAction.Contains("验证码")
                            && (step.EditableStepAction.Contains("验证") || step.EditableStepAction.Contains("断言")));
        if (isAssert)
            return await RunBufferedAssertAsync(testProvider, step, token);

        // ✅ Fix #5: 工具类步骤直接执行,跳过 AI 修复流程
        if (IsDirectUtilityTool(step.ToolName))
            return await ExecuteDirectToolAsync(testProvider, step, token);

        return await RunActionWithRepairAsync(testProvider, step, item, token);
    }

    //不需要 AI 兜底的纯工具步骤
    private static bool IsDirectUtilityTool(string? toolName) =>
        toolName is "switch_to_iframe"
                 or "switch_to_main_frame"
                 or "wait_for_modal"
                 or "wait_for_load_state"
                 or "wait_for_selector"
                 or "wait_for_timeout"
                 or "screenshot"
                 or "get_text"
                 or "hover"
                 or "evaluate"
                 or "scroll_into_view"
                 or "select_option";

    //直接执行工具步骤(不走 AI 修复
    private async Task<StepResult> ExecuteDirectToolAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        try
        {
            string args = string.IsNullOrWhiteSpace(step.ToolArgs) ? "{}" : step.ToolArgs;

            LogService.Instance.AddLog("TestRunView",
                $"[直接工具] {step.ToolName}({args})", "step");

            string result = await testProvider.ToolHandler.ExecuteToolAsync(step.ToolName, args, token);

            // ✅ 同步 iframe 追踪状态
            if (step.ToolName == "switch_to_iframe") testProvider.IsInIframe = true;
            if (step.ToolName == "switch_to_main_frame") testProvider.IsInIframe = false;

            bool ok = result.StartsWith("✓") || IsFinishSignal(result)
                      || (IsReadOnlyTool(step.ToolName) && !LooksLikeFailure(result));

            if (ok)
            {
                // 写入共享历史供 AI 感知
                testProvider.SharedHistory.Add(new { role = "user", content = $"[框架] {step.EditableStepAction}" });
                testProvider.SharedHistory.Add(new { role = "assistant", content = $"[FINISH] {result}" });
            }

            return ok
                ? StepResult.Ok(result, "codegen")
                : StepResult.Fail(result, "codegen");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return StepResult.Fail($"直接工具执行异常: {ex.Message}", "codegen");
        }
    }

    private async Task<StepResult> RunActionWithRepairAsync(
        TestProvider testProvider,
        TestCaseStep step,
        TestCaseItem item,
        CancellationToken token)
    {
        bool isCodegenStep = !string.IsNullOrWhiteSpace(step.ToolName)
                             && step.ExecutionMode != StepExecutionMode.AiOnly;

        if (isCodegenStep)
        {
            // ★ A5:记住原始工具名(缓存键),并跟踪"这次是否用了固化路径"
            string cacheKey = step.ToolName;
            bool usedCachedRepair = false;

            // 修复缓存命中
            if (testProvider.RepairCache.TryGetValue(step.ToolName, out var cached) && cached.IsConfirmed)
            {
                step.ToolName = cached.RepairedToolName;
                step.ToolArgs = cached.RepairedToolArgs;
                usedCachedRepair = true;
            }

            string? codegenFailReason = null;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                // 第 2,3 次尝试前刷新页面上下文,避免拿着过期 URL/框架状态盲重试
                if (attempt > 0)
                {
                    RefreshPageContext(testProvider);

                    // ★ 2026-10-30:慢网重试前先**等页面真的稳定**.
                    //   固定退避(800/1600/3200)是按快网猜的数字:网络卡的时候
                    //   页面还在渲染/iframe 还在重建,到点重试照样找不到元素.
                    //   退避只负责"别把后端压垮","页面好了没"得让页面自己回答.
                    //   这里静默窗口给到 800ms(比常规门更耐心):能走到重试,
                    //   说明上一次确实没赶上,这一次要多给请求往返的余地.
                    int retryWaited = await _playwrightTools.AwaitPageReadyAsync(quietMs: 800, token: token);
                    if (retryWaited >= 500)
                        LogService.Instance.AddLog("TestRunView",
                            $"[就绪门] 步骤 {step.StepNumber} 第 {attempt + 1} 次尝试前等待渲染稳定 {retryWaited}ms",
                            "info");

                    testProvider.SharedHistory.Add(new
                    {
                        role = "user",
                        content = $"[框架] 第 {attempt + 1} 次尝试前刷新页面状态：" +
                                  $"URL={testProvider.CurrentUrl}，" +
                                  $"iframe={(testProvider.IsInIframe ? "是" : "否")}，" +
                                  $"上次错误={codegenFailReason}"
                    });
                }

                var r = await ExecuteCodegenStepAsync(testProvider, step, token);
                if (r.IsSuccess)
                {
                    if (usedCachedRepair)
                        Core.Reporting.RepairCacheStore.NoteSuccess(testProvider.RepairCache, cacheKey);
                    return r;
                }

                if (r.Message.Contains("断言失败")) return r;

                codegenFailReason = r.Message;
                int delay = (int)Math.Pow(2, attempt) * 800;
                await Task.Delay(delay, token);
            }

            // ★ A5:重放固化路径失败 → 计一次失败;连续失败到阈值就作废并告警
            //   (站点改版后旧路径永远失效,继续重放只是白跑并掩盖真实原因)
            if (usedCachedRepair && Core.Reporting.RepairCacheStore.NoteFailure(testProvider.RepairCache, cacheKey))
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[固化路径作废] 「{cacheKey}」连续失败 {Core.Reporting.RepairCacheStore.MaxConsecutiveFailures} 次，"
                    + "已从固化缓存移除（页面可能已改版，下次由 AI 重新学习）", "warning");
            }

            // AI 自愈已移入工作流图(AiRepairExecutor 执行器 + 自愈环),
            // 此处只如实报失败,由 ReviewGate 决定路由到 AI 自愈还是人工端口.
            return StepResult.Fail($"录制步骤失败: {codegenFailReason}");
        }

        // 无录制指令的步骤:这是**用例缺陷**(生成闸门本该拦掉),不是执行问题.
        // ★ 2026-10-29:不再默认"交给 AI 现场猜"——
        //   ExecutionPolicy.AllowAiOnlySteps 默认关闭,此时如实标红并说明怎么修;
        //   只有显式开启(且步骤标注允许)才路由到 AiRepairExecutor.
        if (Core.Models.ExecutionPolicy.CanRunAiOnly(step))
            return StepResult.Fail("无录制指令（AiOnly 步骤），交由 AI 自愈执行");

        string why = $"步骤{step.StepNumber}「{Truncate(step.EditableStepAction, 40)}」没有工具指令（ToolName 为空），"
                   + "属于用例缺陷，无法确定性执行 —— 请重新生成该用例（生成时会产出结构化 steps）";
        LogService.Instance.AddLog("TestRunView", why, "error");
        return StepResult.Fail(why);
    }

    /// <summary>
    /// ★ 2026-11-09 页面收尾:AI 自愈结束后一律回主页面.
    /// 背景:SwitchToPage 改的是共享的 _playwrightTools._page.自愈切到 window.open 出来的
    /// 弹窗/预览页后若不切回,后续步骤(执行器只认主页面)会全部作用在弹窗上,报错莫名其妙.
    /// 为什么每步都切回,而不是只在用例结束切回:多步骤弹窗流程目前引擎本来就不支持
    /// (执行器全程不切页),回主页面不改变既有行为,只堵状态泄漏.
    /// 收尾刻意不接 CancellationToken:STOP 之后更需要切回去,不能因为同一个令牌跳过.
    /// 异常只记日志——收尾失败绝不能改写步骤结果.
    /// </summary>
    private async Task RestoreMainPageAfterRepairAsync()
    {
        var tools = _playwrightTools;
        if (tools == null || tools.IsOnMainPage) return;

        try
        {
            string result = await tools.SwitchToPage(0);
            LogService.Instance.AddLog("TestRunView",
                $"[页面收尾] 自愈结束，切回主页面：{result}", "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView",
                $"[页面收尾] 切回主页面失败（不影响步骤结果）：{ex.Message}", "warning");
        }
    }

    private async Task<StepResult> RunAiRepairAsync(
        TestProvider testProvider,
        TestCaseStep step,
        TestCaseItem item,
        CancellationToken token)
    {
        // testContextProvider 已包含:完整用例,执行历史,当前步骤,失败原因,会话状态
        // ★ 2026-10-16 token 优化:口令不再进提示词——execution.md 已无 {{user}}/{{pass}}
        //   占位符,登录步骤确需凭证时由 TestProvider 按步骤内容动态下发(见其脱敏逻辑).
        //   这里仍保留 Replace 做占位符清扫(防用户工作区模板带回旧占位符),但替换为掩码.
        string testPrompt = _promptService.GetPrompt("execution")
        .Replace("{{url}}", Url)
        .Replace("{{user}}", "******")
        .Replace("{{pass}}", "******");

        _agent = _agentFactory.CreateTestAgent("TestAgent", testPrompt, _playwrightTools, testProvider);

        LogService.Instance.AddLog("TestRunView",
            $"[AI自愈] 步骤 {step.StepNumber}/{item.TestCaseSteps.Count}: {step.EditableStepAction}", "ai");

        const int MaxRounds = 3;

        for (int round = 1; round <= MaxRounds; round++)
        {
            token.ThrowIfCancellationRequested();

            // 每轮自愈前刷新页面上下文(URL / 框架状态 / 失败原因),
            // 避免多轮之间拿着过期上下文反复给出相同的错误定位策略
            RefreshPageContext(testProvider);

            // 首轮:直接发起;后续轮:带上一轮的实际反馈推进
            string prompt = round == 1
                ? "请根据上下文执行当前测试步骤。"
                : $"请继续执行。上一轮你的回复是：「{Truncate(_lastAiReply, 500)}」。" +
                  "如未真正完成，请更换定位策略后重试；完成回复 [FINISH]，无法完成回复 [BLOCKED]: <原因>。";

            string response;
            try
            {
                response = await _agent.SendAsync(prompt, token, ToolApprovalMode.Default);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return StepResult.Fail($"[AI_ERROR] {ex.Message}", "ai");
            }

            _lastAiReply = FilterThinkingProcess(response);

            string cleaned = _lastAiReply;
            LogService.Instance.AddLog("TestRunView",
                $"[AI反馈 第【{round}】轮] {Truncate(cleaned, 300)}", "ai");

            var verdict = ParseAgentVerdict(cleaned);
            switch (verdict.Kind)
            {
                case VerdictKind.Finish:
                    // 固化由工作流 AiRepairExecutor 完成(捕获 AI 真实调用的动作工具),
                    // 此处不再写 "[ai-repaired]"/"{}" 占位符——占位符一旦被确认命中
                    // 会把步骤改成不可执行的工具名,固化即损坏.
                    return StepResult.Ok(Truncate(cleaned, 300), "ai");

                case VerdictKind.Blocked:
                    return StepResult.Fail(verdict.Reason, "ai");

                case VerdictKind.ApiError:
                    return StepResult.Fail($"[API_ERROR] {verdict.Reason}", "ai");

                case VerdictKind.Thinking:
                case VerdictKind.InProgress:
                default:
                    continue;
            }
        }

        return StepResult.Fail($"步骤 {step.StepNumber} 超过最大自愈轮数 ({MaxRounds})", "ai");
    }

    // ── 截断长字符串
    private static string Truncate(string? text, int maxLen)
    {
        if (string.IsNullOrEmpty(text)) return "(空)";
        return text.Length <= maxLen ? text : text[..maxLen] + "...";
    }

    private string FilterThinkingProcess(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return Regex.Replace(input, @"<think>[\s\S]*?</think>", "",
            RegexOptions.IgnoreCase).Trim();
    }

    #endregion

    #region ⑦ 人工中继

    /// <summary>
    /// 健康检查失败（验证码/意外弹窗/被踢回登录页）时的人工中继。
    ///
    /// <para><b>2026-11-19</b>：载体从"模态遮罩 ManualView"换成**同一个门闩**——
    /// 它只在功能测试页可见，而人在聊天面板时看不到；300 秒倒计时归零还会算成"跳过"。
    /// 现在走 <c>RequestHumanDecisionAsync</c>：界面按钮 / 聊天 / Agent 三个入口都能决定，
    /// 超时统一判失败并留痕。</para>
    /// </summary>
    private async Task<bool> HumanBridgeAsync(
        TestProvider testProvider, TestCaseStep step,
        string reason, CancellationToken token)
    {
        // 无人值守：没人会来处理，等 300 秒只是把整批拖死
        if (_unattendedBatch)
        {
            LogService.Instance.AddLog("TestRunView",
                $"[无人值守] 健康检查失败 → 直接判失败并继续下一条｜原因：{reason}", "warning");
            return false;
        }

        testProvider.ManualCount++;

        LogService.Instance.AddLog("TestRunView",
            $"人工介入 ({testProvider.ManualCount}/{testProvider.MaxManualCount}): {reason}", "human");

        // 门闩超时/取消都由桥接统一收口：这里只关心"还要不要继续这一步"
        var (action, note) = await _testBridge.RequestHumanDecisionAsync(step, reason, token);

        bool continueExec = action is HumanReviewAction.Retry or HumanReviewAction.ForcePass;

        if (!continueExec)
        {
            LogService.Instance.AddLog("TestRunView",
                $"人工选择跳过步骤 {step.StepNumber}（{action}）{note}", "human");
            return false;
        }

        LogService.Instance.AddLog("TestRunView",
            $"人工介入完成（{action}），重新同步页面状态", "human");

        // 人工可能切动了 iframe,先回写框架状态再同步 DOM
        SyncFrameStateFromTools(testProvider);

        try
        {
            string newDom = await ExtractDomAsync(page);
            string newTitle = await page.TitleAsync();
            string newUrl = page.Url;

            testProvider.SharedHistory.Add(new
            {
                role = "user",
                content = $"[人工介入完成] 页面: 【{newTitle}】| {newUrl}\n" +
                          $"元素:\n{newDom}\n\n" +
                          $"请验证步骤 {step.StepNumber} 是否完成，完成回复 [FINISH]。"
            });
        }
        catch (Exception ex)
        {
            // 页面在人工介入期间可能被关掉/跳走：读不到 DOM 不该让人工的处理白费
            LogService.Instance.AddLog("TestRunView",
                $"人工介入后读取页面失败（按已处理继续）: {ex.Message}", "warning");
        }

        return true;
    }

    private async Task<StepResult> RunStepWorkflowAsync(
    TestProvider testProvider, TestCaseStep step, TestCaseItem item, CancellationToken token)
    {
        // 真正的工作流(非桥):ScriptRunner 直接执行录制语句 → ReviewGate 熔断门
        //   → AiRepair 自愈环 / HumanReviewPort 人工环,全部由图驱动.
        // 执行委托只做"直接执行"(无 AI);AI 自愈作为图内执行器注入.
        var workflow = TestScriptWorkflow.Build(
            RunSingleStepCoreAsync,
            async (provider, st, it, ct) =>
            {
                AgentMiddlewares.BeginRepairCapture();
                try { return await RunAiRepairAsync(provider, st, it, ct); }
                finally
                {
                    AgentMiddlewares.EndRepairCapture();
                    // ★ 2026-11-09 页面收尾:自愈可能用 SwitchToPage 切到 window.open 出来的
                    //   弹窗/预览页,不切回就会污染后续步骤(执行器只认主页面).放在这个
                    //   finally 里是因为它是自愈的唯一必经点:成功/失败/取消/异常都要过.
                    await RestoreMainPageAfterRepairAsync();
                }
            },
            LogService.Instance);

        await using StreamingRun run = await InProcessExecution.RunStreamingAsync(
            workflow, new StepJob(item, step, testProvider), cancellationToken: token);

        // ★ 2026-10-16 修复"点击停止无效,AI 一直调工具烧 token"——三处一起才闭环:
        //   ① RunStreamingAsync 的 ct:框架据以取消运行(各版本对执行器的传播语义不稳,
        //      实测 1.15.0 单靠它观察流会结束但执行器循环不一定断);
        //   ② token.Register(CancelRunAsync):STOP 即取消整个 run,执行器 HandleAsync 的
        //      ct 必断——AI 自愈循环/codegen 重试循环的真正断点(原来三处都没有,
        //      _cts.Cancel() 到不了图内任何执行器);
        //   ③ WatchStreamAsync 的 ct:取消时观察流立即结束(否则要等 run 自然终结).
        using var runCancelReg = token.Register(
            static r => _ = ((StreamingRun)r!).CancelRunAsync(), run);

        try
        {
            await run.TrySendMessageAsync(new TurnToken(emitEvents: true));

            await foreach (WorkflowEvent evt in run.WatchStreamAsync(cancellationToken: token))
            {
                // 转人工:优先等 ChatAgent 指令,超时回退本地人工介入面板
                if (evt is RequestInfoEvent reqEvt && reqEvt.Request.TryGetDataAs<HumanReviewRequest>(out var req))
                {
                    var (action, note) = await RequestHumanDecisionWithFallbackAsync(
                        testProvider, req.Job.Step, req.Reason, token);

                    // ★ 保留原始失败原因:人工"跳过"时若只留一句"人工跳过",
                    //   报告里就看不到当初为什么失败,排查成本极高.
                    if (action == HumanReviewAction.Skip && !string.IsNullOrEmpty(req.Reason))
                        note = $"{note}｜原始失败：{req.Reason}";

                    var response = new HumanReviewResponse(req.Job, action, note);
                    await run.SendResponseAsync(reqEvt.Request.CreateResponse(response));
                }

                if (evt is WorkflowOutputEvent output && output.Data is StepOutcome outcome)
                    return outcome.Result;
            }

            // 观察流被取消结束(run 已由 ①② 取消)→ 上抛 OCE,
            // 交由 ExecuteTestCaseItem/ExecuteTestCase 的既有收尾链记录"已停止"并复位 UI
            token.ThrowIfCancellationRequested();

            return StepResult.Fail("步骤工作流未产生输出");
        }
        catch (OperationCanceledException)
        {
            LogService.Instance.AddLog("TestRunView",
                $"步骤 {step.StepNumber} 已按停止指令中止（工作流运行已取消）", "warning");
            throw;
        }
    }

    /// <summary>
    /// 人工决策(带本地兜底):先等待 ChatAgent 指令,超时后回退到本地人工介入面板.
    /// 单人日常开发场景没有 ChatAgent 时常驻,缺少兜底会让执行链永久挂起.
    /// </summary>
    private async Task<(HumanReviewAction Action, string? Note)> RequestHumanDecisionWithFallbackAsync(
        TestProvider testProvider, TestCaseStep step, string reason, CancellationToken token)
    {
        // ★ 2026-10-29:无人值守跑批 → 不等人工,直接判失败并继续下一条用例.
        //   Abort 的语义就是"本步失败"→ ExecuteTestCaseItem 收到 false 后收尾当前用例,
        //   外层继续下一条,正好是批量回归想要的行为(失败清单最后统一看).
        if (_unattendedBatch)
        {
            LogService.Instance.AddLog("TestRunView",
                $"[无人值守] 步骤 {step.StepNumber} 失败 → 直接判失败并继续下一条｜原因：{reason}", "warning");
            return (HumanReviewAction.Abort, $"无人值守：直接判失败｜原始失败：{reason}");
        }

        // ★★★ 2026-11-19：**不再回退"模态人工面板"**。
        //
        // 旧链路：ChatAgent 60s 没响应 → 弹 ManualView（半透明遮罩，只在功能测试页可见）
        // 等 300s → 倒计时归零自动"放弃" ⇒ 本步骤记为 **跳过**。
        // 后果有三个，都是实打实的：
        //   ① 用户在聊天面板时根本看不见那个遮罩 ⇒ 静默 5 分钟；
        //   ② 超时算"跳过" ⇒ 报告里出现一条没人认领的"跳过"（跳过不计通过，但也没判失败）；
        //   ③ 遮罩把要看/要操作的页面盖住了 —— 而它要求的正是"去页面上手动做"。
        //
        // 现在：**同一个门闩，三个入口**（功能测试页按钮 / 聊天 / Agent），
        // 超时由桥接统一判失败并留痕（RequestHumanDecisionAsync 内部处理）。
        var (action, note) = await _testBridge.RequestHumanDecisionAsync(step, reason, token);

        // 人工介入后重新同步框架状态,避免后续步骤 iframe 错位
        SyncFrameStateFromTools(testProvider);

        return action == HumanReviewAction.Retry && string.IsNullOrEmpty(note)
            ? (action, "人工处理：重试验证")
            : (action, note);
    }

    /// <summary>
    /// 本轮是否无人值守(★ 2026-10-29):一次执行多条用例时置 true.
    ///
    /// 判据很朴素 —— 没人盯着的时候,弹人工面板等于让整批任务空等.
    /// 因此无人值守下失败**直接判红并继续下一条**,原始失败原因照常写进日志/报告;
    /// 单条执行仍走人工面板(那是交互式调试,等人是合理的).
    /// </summary>
    private bool _unattendedBatch;

    /// <summary>
    /// 调用方(AI 工具)显式要求本轮无人值守(2026-11-18).
    /// <para>来源:导航参数 <c>Unattended=1</c>.只在**本轮**有效,跑完即清,
    /// 否则下一次用户手动点单条会莫名进"没人管"的模式.</para>
    /// </summary>
    private bool _forceUnattended;

    // ★ 2026-11-19：原来这里有个 `HumanReviewWaitMs`（"等 ChatAgent 60 秒，超时落到本地人工面板"）。
    //   现在没有"本地面板"这一跳了 —— 等待与超时统一在 TestBridgeProvider.HumanDecisionTimeout，
    //   判定结果由同一个门闩返回。留两个超时值只会让"到底谁说了算"再次分叉，故删除。

    /// <summary>用 PlaywrightTools 的真实 frame 状态回写 testProvider.IsInIframe</summary>
    private void SyncFrameStateFromTools(TestProvider testProvider)
    {
        if (_playwrightTools != null)
            testProvider.IsInIframe = _playwrightTools.IsInIframe;
    }

    /// <summary>
    /// 跨用例框架复位:上一个用例异常中断时可能残留 iframe 上下文,
    /// 不复位会导致下一个用例的菜单操作全部落在 iframe 里而失败.
    /// </summary>
    private async Task ResetFrameContextAsync(TestProvider testProvider, CancellationToken token)
    {
        try
        {
            // ★★ 2026-12-09：页面回收（治引擎 OOM，见 _casesSincePageRecycle 的说明）。
            //   必须在框架复位之前做：换页之后 iframe 上下文本来就没了。
            if (page is { IsClosed: false })
            {
                if (++_casesSincePageRecycle >= PageRecycleEvery)
                {
                    _casesSincePageRecycle = 0;
                    try
                    {
                        // ★ 必须回到**壳**，不能回 about:blank：下一条用例的第一步是
                        //   quick_navigate，它要在壳里找菜单/发 postMessage。回到空白页
                        //   等于把壳也清掉，导航必然 30 秒超时（实测过一轮，全红）。
                        //   已登录时访问登录页会被 SUT 重定向到 /index/appframe，正好是壳。
                        var recycleUrl = Core.Models.SiteProfile.Current.LoginUrl;
                        if (string.IsNullOrWhiteSpace(recycleUrl)) recycleUrl = testProvider.CurrentUrl;
                        if (!string.IsNullOrWhiteSpace(recycleUrl))
                            await page.GotoAsync(recycleUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded });

                        testProvider.IsInIframe = false;
                        LogService.Instance.AddLog("TestRunView",
                            $"页面已回收（每 {PageRecycleEvery} 条一次，重新进壳释放 SPA 堆内存）", "info");
                    }
                    catch (Exception ex)
                    {
                        LogService.Instance.AddLog("TestRunView", $"页面回收失败（不影响继续）: {ex.Message}", "warning");
                    }
                }
            }
            else if (page is { IsClosed: true })
            {
                // 引擎已经死了：说清楚，别让后面的用例背"断言失败"的锅
                LogService.Instance.AddLog("TestRunView",
                    "⚠ 浏览器页面已关闭（引擎崩溃或被人为关闭）——本用例起的所有步骤都会失败，"
                    + "请重启引擎后用断点续跑（--run-scope 上次失败）", "error");
            }

            if (_playwrightTools != null && _playwrightTools.IsInIframe)
            {
                LogService.Instance.AddLog("TestRunView",
                    "检测到残留 iframe 上下文，执行跨用例框架复位", "warning");

                await testProvider.ToolHandler.ExecuteToolAsync("switch_to_main_frame", "{}", token);
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"框架复位失败: {ex.Message}", "warning");
        }
        finally
        {
            testProvider.IsInIframe = false;
        }
    }

    /// <summary>重试/自愈轮次前刷新页面上下文(URL + 框架状态),避免拿着过期状态盲重试</summary>
    private void RefreshPageContext(TestProvider testProvider)
    {
        try
        {
            if (page != null)
                testProvider.CurrentUrl = page.Url;
        }
        catch { /* 页面可能正在导航,忽略 */ }

        SyncFrameStateFromTools(testProvider);
    }

    /// 原 ExecuteTestCaseItem 里健康检查→上下文同步→幂等预检→CoreExecuteWithRepairAsync 的整合体
    private async Task<StepResult> RunSingleStepCoreAsync(
        TestProvider testProvider, TestCaseStep step, TestCaseItem item, CancellationToken token)
    {
        // ★ 2026-10-16 架构再调整:登录收归框架负责——用例执行前 EnsureLoginAsync 统一登录,
        //   执行链每步先走"登录块跳过 + 状态机跳过 + 健康检查(失效则框架重登)".
        //   不再清 cookie 逼脚本重登(冷启动隔离会摧毁框架已建立的会话,导致
        //   "框架已登录,执行步骤又导航到登录页重新登录").
        //   失败统一由工作流图路由(ReviewGate → AiRepair / 人工端口).
        SyncFrameStateFromTools(testProvider);

        await SyncContextAsync(testProvider, step, token);

        return await CoreExecuteWithRepairAsync(testProvider, step, item, token);
    }

    #endregion

    #region ⑧ 后置验证 & 检查点

    private async Task PostVerifyAndCheckpointAsync(
        TestProvider testProvider, TestCaseStep step, CancellationToken token)
    {
        try
        {
            // 业务验证:检查 Toast 成功提示
            string toastText = await page.EvaluateAsync<string>("""
            (() => {
                const toast = document.querySelector(
                    '.el-message--success .el-message__content,' +
                    '.el-notification__content');
                return toast?.textContent?.trim() || '';
            })()
            """);

            if (!string.IsNullOrEmpty(toastText))
                LogService.Instance.AddLog("TestRunView",
                    $"Toast: {toastText}", "success");

            // 存档检查点
            var checkpoint = new Checkpoint
            {
                StepId = step.StepNumber.ToString(),
                PageUrl = page.Url,
                PageTitle = await page.TitleAsync(),
                IsInIframe = testProvider.IsInIframe,
                Variables = new Dictionary<string, string>(testProvider.Variables)
            };

            testProvider.LastCheckpoint = checkpoint;
        }
        catch { /* 后置验证失败不阻断执行 */ }
    }

    #endregion

    #region Trial 固化

    private void AdvanceTrialQueue(TestProvider testProvider, TestCaseStep step)
    {
        if (!testProvider.TrialStepQueue.Any()) return;

        // 每成功一步,检查队列中最老的 Trial 是否已积累 3 次
        // 简化实现:队列长度 ≥ 3 则固化第一个
        if (testProvider.TrialStepQueue.Count >= 3)
        {
            string trialKey = testProvider.TrialStepQueue.Dequeue().Split('|')[1];

            if (testProvider.RepairCache.TryGetValue(trialKey, out var entry))
            {
                entry.SuccessCount++;
                if (entry.SuccessCount >= 3 && !entry.IsConfirmed)
                {
                    entry.IsConfirmed = true;
                    LogService.Instance.AddLog("TestRunView",
                        $"修复路径已固化: [{trialKey}] → [{entry.RepairedToolName}]",
                        "success");

                    // TODO: 持久化到本地 JSON 文件
                    // _localStorageService.SaveRepairCache(testProvider.RepairCache);
                }
            }
        }
    }

    #endregion

    #region ⑨ 收尾

    private async Task FinalizeAsync(TestProvider testProvider, TestCaseItem item, CancellationToken token)
    {
        try
        {
            // 清理临时 iframe 上下文
            if (testProvider.IsInIframe)
            {
                await testProvider.ToolHandler.ExecuteToolAsync("switch_to_main_frame", "{}", token);
                testProvider.IsInIframe = false;
            }

            // 统计分析
            var aiSteps = item.TestCaseSteps.Count(s => string.IsNullOrEmpty(s.ToolName));
            var codeSteps = item.TestCaseSteps.Count(s => !string.IsNullOrEmpty(s.ToolName));
            var repaired = testProvider.RepairCache.Count(r => r.Value.IsConfirmed);

            LogService.Instance.AddLog("TestRunView",
                $"统计：录制 {codeSteps} 步 / AI {aiSteps} 步 / " +
                $"人工介入 {testProvider.ManualCount} 次 / 固化修复 {repaired} 条", "count");

            // ★ 跨轮固化持久化:本轮沉淀的修复路径存盘,下一轮直接复用(按站点隔离)
            try
            {
                var siteKey = Core.Reporting.RepairCacheStore.SiteKeyOf(Url);
                Core.Reporting.RepairCacheStore.Save(
                    _storageService.WorkspaceRoot ?? Path.GetTempPath(), siteKey, testProvider.RepairCache);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("TestRunView", $"固化路径持久化失败（忽略）: {ex.Message}", "warning");
            }
        }
        catch { }
    }

    #endregion

    /// <summary>
    /// 纯读取类工具:成功与否不该由返回值的措辞决定.
    /// 旧实现只认"✓ 前缀 / 成功标记",get_text,evaluate,list_frames 这类读工具
    /// 永远判失败 → 正常步骤被拖进 AI 自愈 + 人工介入(一次就要等 60s).
    /// </summary>
    private static bool IsReadOnlyTool(string? toolName) =>
        toolName is "get_text" or "evaluate" or "list_frames" or "detect_page_structure";

    /// <summary>读取类工具的失败判定:只看工具自己吐出的失败标记,不看正文里是否出现"失败"二字.</summary>
    private static bool LooksLikeFailure(string result) =>
        result.Contains("[失败]") || result.Contains("[执行失败]") ||
        result.Contains("[获取文本失败]") || result.Contains("[断言失败]");

    private bool IsFinishSignal(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;

        // 1. 明确失败时直接返回 false
        if (content.StartsWith("✗") || content.StartsWith("Error") ||
            content.StartsWith("错误") || (content.Contains("失败") && !content.Contains("FINISH")))
            return false;

        // 1.5 工具结果以 ✓ 开头即成功(与调用方 StartsWith("✓") 判定保持一致)
        if (content.StartsWith("✓")) return true;

        // 2. 策略一:括号内的结构化信号 [FINISH]/[SUCCESS]/[完成]
        //    逐个括号组判断,且同一组内出现"未完成/未成功"等否定语境时不计
        foreach (Match m in Regex.Matches(content, @"\[(.*?)\]"))
        {
            string group = m.Groups[1].Value;
            if (Regex.IsMatch(group, @"未.{0,2}(完成|成功|finish|success)", RegexOptions.IgnoreCase))
                continue;
            if (Regex.IsMatch(group, @"(finish|success|完成|成功)", RegexOptions.IgnoreCase))
                return true;
        }

        // 3. 策略二:裸词 FINISH/SUCCESS 只认可"结论位"——
        //    行首出现,或整行去掉符号后仅剩该词;
        //    同一行带"未收到/尚未/没有/等待"等否定语境的(如"未收到 FINISH")一律不算,
        //    否则 AI 复述失败过程会被误判为成功(假绿).
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (Regex.IsMatch(line, @"未收到|尚未|没有|还未|等待|除非|并未|未能", RegexOptions.IgnoreCase))
                continue;
            if (Regex.IsMatch(line, @"^(FINISH|SUCCESS)\b", RegexOptions.IgnoreCase))
                return true;
            if (Regex.IsMatch(line, @"^[\s\-*#>]*(FINISH|SUCCESS)[\s*。.!！]*$",
                    RegexOptions.IgnoreCase))
                return true;
        }

        // 4. 策略三:如果清理掉所有空白字符后,内容就是特定的中文词汇
        string cleanContent = content.Trim().ToLower();
        if (cleanContent == "完成" || cleanContent == "成功" || cleanContent == "已完成")
        {
            return true;
        }

        return false;
    }

    private string ExtractUrlFromAction(string action)
    {
        var m = Regex
            .Match(action, @"https?://[^\s;；，,]+");
        return m.Success ? m.Value.Trim(';', '；', '，', ',') : null!;
    }

    private async Task<string> ExtractDomAsync(IPage page)
    {
        return await page.EvaluateAsync<string>("""
        () => Array.from(document.querySelectorAll(
                'button, input, a, textarea, [role=button]'))
            .filter(el => {
                const s = window.getComputedStyle(el);
                return s.display !== 'none' && s.visibility !== 'hidden' && el.offsetWidth > 0;
            })
            .map(el => {
                const id   = el.id   ? ` [ID:#${el.id}]` : '';
                const name = el.getAttribute('name') ? ` [NAME:${el.getAttribute('name')}]` : '';
                const ph   = el.placeholder ? ` [PH:${el.placeholder}]` : '';
                const txt  = el.innerText ? ` 文本:"${el.innerText.trim().substring(0,25)}"` : '';
                return `<${el.tagName}${id}${name}${ph}${txt}>`;
            }).join('\n')
        """);
    }

    // ── 保存用例日志
    private void SaveTestCaseLog(TestCaseItem item, int startIndex)
    {
        try
        {
            // 1. 获取本次用例产生的日志片段
            // 使用 Skip 和 ToList 确保线程安全地拷贝当前日志
            var caseLogs = LogService.Instance.Logs.Skip(startIndex).ToList();
            if (!caseLogs.Any()) return;

            // 2. 获取存储路径
            var p = _appContext.CurrentProductModel;
            var v = _appContext.CurrentVersionModel;

            // 确保你的 FolderCategory 有 Logs 枚举,如果没有,先在枚举定义里加上
            var logDir = _storageService.GetFolder(p.ProductName, v.VersionNumber, FolderCategory.Logs);

            // 3. 生成文件名:用例ID + 时间戳
            string fileName = $"Log_{item.Name}_{DateTime.Now:yyMMdd_HHmm}.txt";
            string fullPath = Path.Combine(logDir, fileName);

            LogService.Instance.SaveLogsToFile(caseLogs, fullPath);

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("System", $"保存日志失败: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 跳过 = 没验成(人工跳过 / 状态机跳过 / 幂等预检跳过).
    /// ★ 独立状态:既不算通过也不算失败,报告里必须与"通过"区分开(否则就是假绿).
    /// </summary>
    private void MarkStepSkipped(TestCaseStep step, string result)
    {
        step.ActualResult = result;
        step.Status = TestStepStatus.Skipped;
        step.IsRunning = false;
        step.ErrorMessage = "";
        step.RepairSuggestion = "";
        step.FailureCode = TestFailureCode.ManualSkipped;
        step.FailureCategory = "人工跳过";
        step.IsRetryableFailure = true;
        LogService.Instance.AddLog("TestRunView", $"[步骤 {step.StepNumber} 跳过] {result}", "warning");
    }

    /// <summary>
    /// 从"预期结果"里提取用于比对的期望内容.
    /// 支持"包含 XXX"/"页面含 XXX"/"XXX" 等写法;提取不出来就返回空(走最弱判定).
    /// </summary>
    public static string ExtractExpectation(string? expected)
    {
        var e = (expected ?? "").Trim();
        if (e.Length == 0) return "";

        // 去掉常见的引导词
        foreach (var prefix in new[] { "页面包含", "页面含", "包含", "含有", "显示", "应为", "应该是", "期望" })
        {
            if (e.StartsWith(prefix, StringComparison.Ordinal))
            {
                e = e[prefix.Length..].Trim();
                break;
            }
        }

        // 去掉常见包裹符号与句尾标点
        e = e.Trim('"', '\'', '“', '”', '《', '》', '。', '.', '；', ';');
        return e;
    }

    /// <summary>
    /// 把失败文案归类成结构化失败码(报告可按此聚合统计).
    /// 只做保守归类:宁可归"工具/未知"也不要归错业务类型.
    /// </summary>
    /// <summary>
    /// 失败文本 → 结构化分类.★ 2026-11-18:判据搬到 <see cref="FailureTriage"/>,
    /// 这里只保留同名入口(执行期与报告期必须同一套判据,否则缺陷单会时多时少).
    /// </summary>
    public static TestFailureCode ClassifyFailure(string? message) => FailureTriage.Classify(message);

    /// <summary>
    /// 失败分类 → 疑似来源(决定"要不要真提缺陷单").
    /// ★ 这是从"自动化跑出红色"到"缺陷单可信"的关键一环:
    ///   断言失败很可能是**用例按旧文档写错**(实测 16 条文档/实机差异里 5 条直接让断言不成立),
    ///   环境/超时类重跑就好 —— 把它们一律提成"产品缺陷"会污染缺陷池.
    /// </summary>
    public static string SuspectSourceOf(TestFailureCode code) => FailureTriage.SuspectSource(code);

    /// <summary>该失败是否**值得提缺陷单**(环境/未验证/用例自身缺陷类不该提).</summary>
    public static bool WorthFilingBug(TestFailureCode code) => FailureTriage.WorthFiling(code);

    /// <summary>失败码 → 报告用的中文分类名.</summary>
    public static string FailureCategoryName(TestFailureCode code) => FailureTriage.CategoryName(code);

    private void MarkStepPassed(TestCaseStep step, string result)
    {
        step.ActualResult = result;
        step.Status = TestStepStatus.Finish;
        step.IsRunning = false;
        step.ErrorMessage = "";           // ← 新增:成功则清空上次错误
        step.RepairSuggestion = "";       // ← 新增
        LogService.Instance.AddLog("TestRunView", $"[步骤 {step.StepNumber} 完成] {result}", "success");
    }

    private void MarkStepBlocked(TestCaseStep step, string result, TestFailureCode? code = null)
    {
        step.ActualResult = result;
        step.Status = TestStepStatus.Blocked;
        step.ErrorMessage = result;                        // ← 新增
        step.RepairSuggestion = GenerateRepairHint(result); // ← 新增,复用已有方法
        step.IsRunning = false;

        // ★ 结构化失败原因(报告可聚合)
        var fc = code ?? ClassifyFailure(result);
        step.FailureCode = fc;
        step.FailureCategory = FailureCategoryName(fc);
        step.IsRetryableFailure = fc is TestFailureCode.Timeout or TestFailureCode.ToolError
                                      or TestFailureCode.EnvironmentError;

        LogService.Instance.AddLog("TestRunView", $"[步骤 {step.StepNumber} 阻塞] {result}", "error");
    }

    /// <summary>
    /// 导出标准报告:JUnit XML(CI 消费)+ HTML 摘要(人看,含失败分类聚合).
    /// ★ 跳过(Skipped)在两种报告里都单列,**绝不记成通过**.
    /// </summary>
    private void OnExportReport()
    {
        ExportReportCore(TestCaseItemQueue.ToList(), "手动导出");
    }

    /// <summary>
    /// 生成标准测试报告（JUnit XML + HTML 摘要），返回两个文件的落点（失败返回空）。
    ///
    /// <para><b>为什么抽成 Core</b>（2026-11-19）：跑完自动出报告和手动点按钮必须是**同一份实现**。
    /// 各写一份就会出现"自动出的报告没覆盖矩阵、手动的有"这种谁都不信的结果。</para>
    /// </summary>
    private (string? Junit, string? Html) ExportReportCore(IReadOnlyList<TestCaseItem> source, string reason)
    {
        try
        {
            var items = source.ToList();
            if (items.Count == 0)
            {
                LogService.Instance.AddLog("TestRunView", $"导出报告失败：测试队列为空（{reason}）", "warning");
                return (null, null);
            }

            // 一条都没跑过就不出报告：空报告比没有报告更浪费人时间
            int executed = items.Count(i => i.Status is TestCaseStatus.Passed or TestCaseStatus.Failed or TestCaseStatus.Skipped);
            if (executed == 0)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"跳过报告导出：本轮没有任何执行结果（{reason}）", "warning");
                return (null, null);
            }

            var p = _appContext.CurrentProductModel;
            var v = _appContext.CurrentVersionModel;

            string dir;
            if (!string.IsNullOrWhiteSpace(ReportExportDirectory))
            {
                dir = ReportExportDirectory;
            }
            else
            {
                try
                {
                    dir = _storageService.GetFolder(p?.ProductName ?? "未命名产品",
                                                   v?.VersionNumber ?? "未命名版本",
                                                   FolderCategory.TestReports);
                }
                catch
                {
                    // 无工作空间也要能导出(CI 场景常常没有工作空间)
                    dir = Path.Combine(Path.GetTempPath(), "TestStudio", "Reports");
                }
            }
            Directory.CreateDirectory(dir);

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var suiteName = $"{p?.ProductName} {v?.VersionNumber}".Trim();

            // ★ 需求 ↔ 用例覆盖矩阵:需求条目来自用例声明的"来源需求"
            //   (用例没标注时矩阵为空,报告的矩阵段会给出明确提示,而不是画一张空表)
            var coverage = BuildCoverage(items);

            var junit = TestReportExporter.ExportJUnit(items, Path.Combine(dir, $"junit_{stamp}.xml"), suiteName, Url,
                                                       coverage);
            var html = TestReportExporter.ExportHtml(items, Path.Combine(dir, $"report_{stamp}.html"), suiteName, Url,
                                                     p?.ProductName, v?.VersionNumber, coverage);

            LogService.Instance.AddLog("TestRunView", $"[报告] 已导出（{reason}）：{junit}", "success");
            LogService.Instance.AddLog("TestRunView", $"[报告] 已导出（{reason}）：{html}", "success");
            if (coverage.Rows.Count > 0)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[报告] 需求覆盖：{coverage.CoveredRequirements}/{coverage.TotalRequirements} 项"
                    + $"（{coverage.CoverageRate:P0}），未覆盖 {coverage.Uncovered.Count} 项", "info");
            }
            else
            {
                LogService.Instance.AddLog("TestRunView",
                    "[报告] 用例未标注「来源需求」，覆盖矩阵不可用（在用例 RawData 里补 来源需求 即可）", "warning");
            }

            return (junit, html);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"导出报告失败（{reason}）: {ex.Message}", "error");
            return (null, null);
        }
    }

    /// <summary>
    /// 构建"需求 ↔ 用例"覆盖矩阵(导出报告用).
    /// 需求条目来源:用例 RawData 里的"来源需求 / 需求条目 / 覆盖需求 / 需求".
    /// </summary>
    private static CoverageMatrix BuildCoverage(IEnumerable<TestCaseItem> items)
    {
        try
        {
            return CoverageMatrix.Build(Array.Empty<string>(), items);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"构建覆盖矩阵失败（按空处理）: {ex.Message}", "warning");
            return new CoverageMatrix();
        }
    }

    /// <summary>
    /// ★ A4:执行前核对用例绑定的取证基线 vs 当前生效基线.
    ///
    /// 为什么:基线回答了"这条断言的依据是哪一版实机".系统改版后仍用旧基线的用例去跑,
    /// 差异就分不清"产品退化"还是"断言过期"——两种结论对开发/测试的动作完全不同.
    /// 做法:把用例里 `取证基线版本` 与当前生效版本比对,不一致/缺失就提前告警(不阻断).
    /// </summary>
    private void WarnStaleEvidenceBaseline(IEnumerable<TestCaseItem> items)
    {
        try
        {
            var list = (items ?? Enumerable.Empty<TestCaseItem>()).ToList();
            if (list.Count == 0) return;

            var bound = list
                .Select(i => i.RawData.TryGetValue("取证基线版本", out var v) ? (v?.ToString() ?? "").Trim() : "")
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (bound.Count == 0) return;   // 用例没绑基线(历史用例),不刷噪声

            string dir = Path.Combine(_storageService.WorkspaceRoot ?? Path.GetTempPath(), "evidence");
            var current = EvidenceBaselineStore.LoadCurrent(dir);

            var c = EvidenceBaselineStore.Check(bound, current?.Version);

            if (c.CurrentMissing)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[取证基线] 本批用例绑定 {string.Join("/", c.BoundVersions)}，但当前工作区**没有生效基线**"
                    + "——差异定性只能靠人工，建议先重新取证。", "warning");
                return;
            }

            if (c.IsMixed)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[取证基线] 本批用例混用了 {c.BoundVersions.Count} 个基线版本"
                    + $"（{string.Join("、", c.BoundVersions)}），结论不可直接横向比较。", "warning");
            }

            if (c.HasStale)
            {
                int affected = list.Count(i => i.RawData.TryGetValue("取证基线版本", out var v)
                                               && c.StaleVersions.Contains((v?.ToString() ?? "").Trim(),
                                                                           StringComparer.OrdinalIgnoreCase));
                LogService.Instance.AddLog("TestRunView",
                    $"[取证基线] {affected} 条用例依据的是 {string.Join("/", c.StaleVersions)}，"
                    + $"当前生效基线是 {c.CurrentVersion} —— 这些用例的差异可能是断言过期而非产品退化，请优先复核。",
                    "warning");
            }
            else
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[取证基线] 用例与当前基线一致（{c.CurrentVersion}），差异可按产品缺陷定性。", "notice");
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"基线一致性检查失败（忽略）: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 本轮用例汇总.★ 含跳过(Skipped)**单列**,绝不计入通过.
    /// 旧实现只报"执行完成",跳过被算进通过 → 报告看着全绿,实际没验.
    /// </summary>
    /// <summary>
    /// 从当前队列算一份执行结果快照(供 AI 桥接用).
    /// <para>与 <see cref="LogRunSummary"/> 共用同一口径:**含被跳过步骤的用例算 Skipped,不计通过**
    /// (假绿的最后一环就在这里,两处口径不一致会让 AI 的结论跟 UI 打架).</para>
    /// </summary>
    private Core.Models.TestRunSummary BuildRunSummary(IEnumerable<TestCaseItem>? source = null)
    {
        var all = (source ?? TestCaseItemQueue).ToList();
        var failedItems = all.Where(i => i.Status == TestCaseStatus.Failed)
            .Select(i => i.DisplayName ?? i.Name ?? "(未命名用例)")
            .ToList();

        return new Core.Models.TestRunSummary(
            Running: false,
            Cancelled: _isCancelRequested,
            // ★ 2026-11-19：这里必须给真实的开始时间。
            //   过去写 default 是"等 TestBridgeProvider 按 BeginRun 补"，但报告/摘要拿到的
            //   是**这份**快照 —— default(DateTimeOffset) 算出来的耗时是一千多年。
            StartedAt: _runStartedAt == default ? DateTimeOffset.Now : _runStartedAt,
            EndedAt: DateTimeOffset.Now,
            Total: all.Count,
            Passed: all.Count(i => i.Status == TestCaseStatus.Passed),
            Failed: failedItems.Count,
            Skipped: all.Count(i => i.Status == TestCaseStatus.Skipped),
            SkipSteps: all.Sum(i => i.TestCaseSteps.Count(s => s.Status == TestStepStatus.Skipped)),
            FailedItems: failedItems,
            FailedDetails: BuildFailedDetails(all));
    }

    /// <summary>
    /// 失败明细（2026-11-19）：**光有"失败 N 条"没用**，人要的是"哪条、卡在第几步、期望什么、实际是什么"。
    /// <para>这些字段本来就在 <see cref="TestCaseStep"/> 上（Blocked 步 + ErrorMessage + FailureCode），
    /// 以前只写进日志面板，聊天面板里一个字都看不到 —— 用户只能在两个面板之间来回对。</para>
    /// </summary>
    private static List<Core.Models.FailedItemDetail> BuildFailedDetails(IEnumerable<TestCaseItem> items)
    {
        var list = new List<Core.Models.FailedItemDetail>();

        foreach (var item in items.Where(i => i.Status == TestCaseStatus.Failed))
        {
            var step = item.TestCaseSteps.FirstOrDefault(s => s.Status == TestStepStatus.Blocked)
                       ?? item.TestCaseSteps.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.ErrorMessage));

            string reason = !string.IsNullOrWhiteSpace(step?.ErrorMessage)
                ? step!.ErrorMessage
                : (item.ErrorMessage ?? "");
            if (reason.Length > 300) reason = reason[..300] + "…";

            list.Add(new Core.Models.FailedItemDetail(
                CaseName: item.DisplayName ?? item.Name ?? "(未命名用例)",
                StepNumber: step?.StepNumber ?? 0,
                StepAction: step?.EditableStepAction ?? "",
                Expected: step?.ExpectedResult ?? "",
                Actual: step?.ActualResult ?? (item.ActualResult ?? ""),
                FailureCode: step?.FailureCode.ToString() ?? "",
                Screenshot: item.ScreenshotPath ?? ""));
        }

        return list;
    }

    /// <summary>
    /// 一轮结束后的两件事：**自动出报告** + **把失败用例回填聊天面板**（2026-11-19）。
    ///
    /// <para><b>为什么放在统一收口而不是每个入口</b>：入口有三条（全跑/选跑/连续运行），
    /// 三条各写一次的结果就是"有时候有、有时候没有"——用户这次遇到的正是这个。</para>
    ///
    /// <para><b>为什么取消也要出</b>：中止的那一轮里已经跑完的用例是本轮唯一的产出，
    /// 恰恰是"跑了一半"最需要报告的时候。</para>
    /// </summary>
    private void FinishRunArtifacts(IReadOnlyList<TestCaseItem> items, string entryName)
    {
        if (items is null || items.Count == 0) return;

        // 只把"真的动过"的用例算进报告/摘要：按运行范围分片后，队列里还留着没轮到的那批，
        // 它们的状态是 NotRun —— 塞进报告只会让"共 N 条"虚高。
        var executedItems = items
            .Where(i => i.Status is TestCaseStatus.Passed or TestCaseStatus.Failed or TestCaseStatus.Skipped)
            .ToList();

        int executed = executedItems.Count;

        var summary = BuildRunSummary(executedItems.Count > 0 ? executedItems : items);
        (string? Junit, string? Html) report = (null, null);

        if (executed > 0)
        {
            report = ExportReportCore(executedItems, entryName);
        }

        PublishRunDigest(executedItems.Count > 0 ? executedItems : items, summary, report, entryName, executed);
    }

    /// <summary>
    /// 把本轮结果**写进聊天面板**（系统消息）+ 写进桥接快照（agent 用 GetExecutionStatus 也能读到）。
    /// <para>文案纪律：不出现"失败/错误"以外的模糊措辞；没有失败时只说汇总，不刷屏。</para>
    /// </summary>
    private void PublishRunDigest(
        IReadOnlyList<TestCaseItem> items,
        Core.Models.TestRunSummary summary,
        (string? Junit, string? Html) report,
        string entryName,
        int executed)
    {
        try
        {
            // 文案生成在 Core.Reporting.RunDigestText（可被单测断言）；
            // 这里只负责"送到哪儿"。
            string text = Core.Reporting.RunDigestText.Build(summary, entryName, report.Html, executed);
            if (string.IsNullOrWhiteSpace(text)) return;

            // ① 聊天面板（系统消息）：用户不用切面板就能知道结果
            _testBridge?.ReportStatus(text);

            // ② 桥接快照已由 IsRunning=false 那一处 CompleteRun 写过了（同一份 BuildRunSummary 口径），
            //   这里不再重复写：两处各写一份，迟早出现"工具看到的是旧数字"。
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"回填聊天失败（不影响结果）: {ex.Message}", "warning");
        }
    }

    private void LogRunSummary()
    {
        try
        {
            var all = TestCaseItemQueue.ToList();
            if (all.Count == 0) return;

            var summary = BuildRunSummary();

            LogService.Instance.AddLog("TestRunView",
                $"用例汇总：共 {summary.Total} 条 ｜ 通过 {summary.Passed} ｜ 失败 {summary.Failed}"
                + $" ｜ 含跳过 {summary.Skipped}（跳过 {summary.SkipSteps} 步，**不计通过**）",
                summary.Skipped > 0 ? "warning" : "success");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"生成用例汇总失败: {ex.Message}", "warning");
        }
    }

    /// <summary>
    /// 保存本轮运行快照(断点续跑/分片的依据):每条用例的 id,名称,模块,最终状态.
    /// </summary>
    private void SaveRunSnapshot()
    {
        try
        {
            var snap = new Core.Reporting.RunResumeStore.Snapshot
            {
                RunId = _currentRunId,
                FinishedAt = DateTime.Now,
                Target = Url ?? "",
            };
            foreach (var it in TestCaseItemQueue)
            {
                snap.Entries.Add(new Core.Reporting.RunResumeStore.Entry
                {
                    Id = it.Id,
                    Name = it.Name,
                    Module = ModuleOf(it),
                    // ★ A6:优先级/标签一并落盘,下一轮才能按它们分片
                    Priority = PriorityOf(it),
                    Tags = string.Join(",", TagsOf(it)),
                    Status = it.Status.ToString(),
                    FinishedAt = DateTime.Now,
                });
            }
            Core.Reporting.RunResumeStore.Save(
                _storageService.WorkspaceRoot ?? Path.GetTempPath(), snap);
            LogService.Instance.AddLog("TestRunView",
                $"已保存本轮运行快照（{snap.Entries.Count} 条），可用于下次断点续跑", "info");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"保存运行快照失败（忽略）: {ex.Message}", "warning");
        }
    }

    private void SaveAllToLocal()
    {
        try
        {
            if (SelectedTestCase == null) return;
            // ★ 修复:TestRunView 改的是 TestCaseSteps 集合,而文件里 RawData 是另一份数据.
            //   不同步就落盘 → 文件内两份数据互相覆盖,重新加载用例时步骤改动“丢失”
            //   (这正是"元数据和步骤不能同步"的体感来源).
            SelectedTestCase.SyncStepsToTestCaseList();
            SelectedTestCase.LastModifiedDate = DateTime.Now;
            _storageService.SaveTestCase(SelectedTestCase);
            LogService.Instance.AddLog("TestRunView", "保存成功", "success");
            // 通知用例表格视图刷新(它可能显示着同一用例的旧 RawData)
            _suppressSavedReload = true;
            try { _ea.GetEvent<TestCaseSavedEvent>().Publish(SelectedTestCase.Id); }
            finally { _suppressSavedReload = false; }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"保存失败: {ex.Message}", "error");
        }
    }

    /// 生成禅道 Bug 单
    private async Task TestCaseOnStepFailed(TestCaseItem testCaseItem, string error, string screenshotPath, string runId)
    {
        try
        {
            testCaseItem.Status = TestCaseStatus.Failed;

            if (string.IsNullOrWhiteSpace(testCaseItem.ScreenshotPath) && !string.IsNullOrWhiteSpace(screenshotPath))
                testCaseItem.ScreenshotPath = screenshotPath;

            var productName = _appContext.CurrentProductModel?.ProductName ?? "默认产品";
            var version = _appContext.CurrentProductModel?.ActiveVersionModel?.VersionNumber ?? "v1.0";
            var user = _appContext.CurrentUser?.Username ?? "AI_Agent";

            // ★ 2026-11-18(L2 第 4 项下):执行期建单与报告期补建**共用同一个构建器**
            //   (Core.DefectDraftService).两处各写一份必然漂移,用户看到的是"缺陷单时多时少".
            // ★ 2026-11-19：连续运行时用例项来自多个文件，缺陷单必须挂到**它自己的**文件上。
            //   过去一律挂 SelectedTestCase —— 5 个文件跑一遍，缺陷单全挂在第一个文件下。
            var owner = OwnerOf(testCaseItem);

            var shell = new TestCase
            {
                Id = runId,
                SourceTestCaseId = owner?.Id,
                TestPlanId = owner?.TestPlanId,
                TestCaseItemList = [testCaseItem],
            };

            var draft = DefectDraftService.Build(shell, testCaseItem, productName, version, user);

            if (draft is null)
            {
                // 环境/未验证/用例自身缺陷:只记日志,不污染缺陷池(判据与报告期同一处)
                LogService.Instance.AddLog("TestRunView",
                    $"[不建单] 失败分类={FailureCategoryName(ClassifyFailure(error))}，按环境/未验证处理：{error}",
                    "warning");
                return;
            }

            // 确定性 Id(批次 + 用例项)⇒ 同一失败重复触发只覆盖同一个文件,不会越建越多
            _storageService.SaveBug(draft);
            testCaseItem.BugId = draft.Id;

            var tc = _appContext.TestCaseItems?.FirstOrDefault(x => x.Id == testCaseItem.Id);
            if (tc?.RawData is not null) tc.RawData["关联Bug"] = draft.Id;

            LogService.Instance.AddLog("TestRunView", $"缺陷草稿已生成：{draft.Id}（待人工确认后转正式）", "success");
            _ea.GetEvent<RefreshExplorerEvent>().Publish();
        }
        catch (Exception ex)
        {
            // 建草稿失败绝不能影响执行结论
            LogService.Instance.AddLog("TestRunView", $"缺陷草稿生成失败（不影响执行）：{ex.Message}", "error");
        }

        await Task.CompletedTask;
    }

    private async Task<string> CaptureScreenshot(IPage page, string testCaseId)
    {
        try
        {
            var p = _appContext.CurrentProductModel;
            var v = _appContext.CurrentVersionModel;

            // ★ 取证不能因为"没有工作空间"就整个丢掉(旧实现直接抛异常 → 失败现场全丢).
            //   有工作空间存工作区目录,没有就落到临时目录,保证失败证据一定落地.
            string dir;
            try
            {
                dir = _storageService.GetFolder(p?.ProductName ?? "未命名产品",
                                               v?.VersionNumber ?? "未命名版本",
                                               FolderCategory.Screenshots);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("TestRunView",
                    $"[截图] 工作空间不可用（{ex.Message}），改存临时目录", "warning");
                dir = Path.Combine(Path.GetTempPath(), "TestStudio", "SutEvidence");
                Directory.CreateDirectory(dir);
            }

            string fileName = $"Screenshot_{testCaseId}_{DateTime.Now:yyMMdd_HHmmss}.jpg";
            string fullPath = Path.Combine(dir, fileName);

            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = fullPath,
                Type = ScreenshotType.Jpeg,
                Quality = 80
            });

            LogService.Instance.AddLog("TestRunView", $"[截图] 已保存至: {fileName}", "success");
            return fullPath;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("TestRunView", $"[截图] 失败: {ex.Message}", "error");
            return string.Empty;
        }
    }

    #endregion

    #region codegen
    private async void OnCodeGen()
    {
        // 1. 创建 Playwright 实例
        using var playwright = await Playwright.CreateAsync();

        // 2. 连接到已经打开调试端口的 WebView
        var browser = await playwright.Chromium.ConnectOverCDPAsync("http://127.0.0.1:9222");

        // 3. 获取现有的上下文和页面
        var context = browser.Contexts[0];

        page = context.Pages[0];

        //4. 导航到页面
        await page.GotoAsync(Url);

        // 5. 开启录制模式 (这一步会弹出 Playwright Inspector)
        await page.PauseAsync();

    }

    public async Task StartTraceRecordingAsync(string url, string tracePath)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = false });
        var context = await browser.NewContextAsync();

        // 开启 Trace:记录屏幕截图,DOM 快照和源码
        await context.Tracing.StartAsync(new()
        {
            Screenshots = true,
            Snapshots = true,
            Sources = true
        });

        var page = await context.NewPageAsync();
        await page.GotoAsync(url);

        // 弹出录制面板(Inspector)
        // 注意:在 Pause 模式下,用户的所有操作都会被 Tracing 记录
        await page.PauseAsync();

        // 当用户关闭浏览器窗口或点击 Resume 后继续
        await context.Tracing.StopAsync(new() { Path = tracePath });
        await browser.CloseAsync();
    }

    public void ParseTraceFile(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);

        // 1. 找到记录动作的文件 (通常是 trace.stacks 或按照特定格式命名的 json)
        var traceEntry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".stacks") || e.Name == "trace.trace");

        if (traceEntry != null)
        {
            using var reader = new StreamReader(traceEntry.Open());
            string content = reader.ReadToEnd();

            // 2. 解析 JSON.Playwright Trace 格式是多行 JSON (JSONL)
            var lines = content.Split('\n');
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                // 寻找 type 为 "action" 的项
                if (root.TryGetProperty("type", out var type) && type.GetString() == "action")
                {
                    var method = root.GetProperty("method").GetString(); // "click"
                    var selector = root.GetProperty("params").GetProperty("selector").GetString(); // "button#login"

                    // 3. 这里的 method 和 selector 就是你 ToolCallStep 需要的数据!
                    Console.WriteLine($"发现动作: {method} 目标: {selector}");

                    // 4. 寻找对应的快照引用
                    // Trace 记录了 callId,你可以根据 callId 找到对应的快照文件
                }
            }
        }
    }

    #endregion

    #region Navigate

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        // 1. 加载基础数据(确保 TestCases 集合已填充)
        LoadAllData();

        // 2. 解析参数
        // ★ 2026-11-18:AI 调用可以显式要求本轮无人值守(单条也判红继续).
        //   必须在 BeginInvoke 之前读到——执行的判定发生在 OnRunPick → OnRunAll 里.
        if (navigationContext.Parameters.TryGetValue<string>("Unattended", out var unattendedRaw))
        {
            var raw = (unattendedRaw ?? "").Trim();
            _forceUnattended = raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        if (navigationContext.Parameters.TryGetValue<string>("AutoRun", out var action))
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(async () =>
            {
                // 给 UI 一点加载时间
                await Task.Delay(1000);

                if (action == "Suite" || action == "All")
                {
                    // ★ 2026-11-19：连续运行全部用例集（一次登录跑完所有文件）
                    LogService.Instance.AddLog("TestRunView", "AI 自动触发：连续运行全部用例集", "notice");
                    OnRunSuite();
                    return;
                }

                if (action == "Pick")
                {
                    // 获取 AI 传过来的用例名称
                    if (navigationContext.Parameters.TryGetValue<string>("CaseName", out var name))
                    {
                        // ★ 2026-11-19：支持一次点名多个文件（逗号/顿号分隔）。
                        //   旧实现只 `FirstOrDefault`——模型说"跑这三份"，实际只跑第一份，
                        //   而且不报错，看上去像"全都跑了"。
                        var wanted = (name ?? "")
                            .Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(x => x.Trim())
                            .Where(x => x.Length > 0)
                            .ToList();

                        var matched = wanted.Count == 0
                            ? new List<TestCase>()
                            : TestCases.Where(c => wanted.Any(n =>
                                    c.Name.Contains(n, StringComparison.OrdinalIgnoreCase)
                                    || (c.Id ?? "").Equals(n, StringComparison.OrdinalIgnoreCase)))
                                .Distinct()
                                .ToList();

                        if (matched.Count > 1)
                        {
                            var suiteItems = BuildSuiteQueue(matched);
                            _cts = new CancellationTokenSource();

                            LogService.Instance.AddLog("TestRunView",
                                $"AI 自动触发执行: {matched.Count} 个用例集（{suiteItems.Count} 条）", "notice");

                            await RunQueueAsync(suiteItems, $"AI 选跑 {matched.Count} 个用例集");
                        }
                        else if (matched.Count == 1)
                        {
                            // 切换当前选中的用例集(这会触发 UpdateTestQueue)
                            SelectedTestCase = matched[0];

                            // 【重要】执行全选动作,否则 OnRunPick 找不到要跑的项
                            OnSelectAll();

                            LogService.Instance.AddLog("TestRunView", $"AI 自动触发执行: {matched[0].Name}", "notice");
                            OnRunPick();
                        }
                        else
                        {
                            LogService.Instance.AddLog("TestRunView",
                                $"无法找到匹配的用例: {name}（现有：{string.Join("、", TestCases.Select(c => c.Name))}）", "error");
                        }
                    }
                }
            }));
        }
    }
    public bool IsNavigationTarget(NavigationContext navigationContext) => true;
    public void OnNavigatedFrom(NavigationContext navigationContext)
    {

        foreach (var token in _subscriptions)
            token.Dispose();
        _subscriptions.Clear();

    }

    #endregion
}
