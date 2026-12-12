using Core.Models;
using Agent.Tools;
using Microsoft.Playwright;

namespace Agent.Services;

/// <summary>
/// ★ 被测系统实机取证基线采集器(2026-10-29).
///
/// 背景:本次校订架构文档时实测发现,**照文档写断言会大面积失真**
///   (16 条文档/实机差异里 5 条直接导致断言不成立).根因是"文档写的是意图,页面给的是事实".
///   因此用例生成前必须先有一份**实机事实基线**.
///
/// 采集方式:全部走产品自己的工具(PlaywrightTools)——
///   逐菜单 quick_navigate → get_text(body) 取可见文案 → detect_page_structure 取结构要点.
/// 产物:baseline.json(可被生成链注入提示词,也可作为用例的留痕基线).
/// </summary>
public class SutEvidenceCollector
{
    private readonly PlaywrightTools _tools;

    public SutEvidenceCollector(PlaywrightTools tools)
    {
        _tools = tools;
    }

    /// <summary>
    /// 采集基线.
    /// </summary>
    /// <param name="menus">菜单列表(来自菜单扫描的结果).</param>
    /// <param name="targetUrl">被测系统地址.</param>
    /// <param name="token">取消令牌.</param>
    /// <param name="maxPages">最多采集多少个页面(防止菜单树太大).</param>
    /// <param name="onProgress">进度回调(页面路径).</param>
    public async Task<SutEvidenceBaseline> CollectAsync(
        IEnumerable<MenuItem> menus,
        string targetUrl,
        CancellationToken token = default,
        int maxPages = 40,
        Action<string>? onProgress = null)
    {
        var baseline = new SutEvidenceBaseline
        {
            TargetUrl = targetUrl,
            CollectedAt = DateTime.Now,
            Source = "TestStudio 实机取证（PlaywrightTools）",
        };

        int done = 0;
        var allMenus = (menus ?? Enumerable.Empty<MenuItem>()).ToList();
        foreach (var menu in allMenus)
        {
            if (token.IsCancellationRequested) break;
            if (done >= maxPages) break;

            // 只采集**页面型**菜单:
            //   rt=3 是目录;rt=1 有可能是"分组目录"(菜单解析时会给它补上第一个子页的地址,
            //   所以不能靠 URL 是否为空判断)→ 用"有没有子菜单"判断:存在以它为前缀的菜单即为目录.
            //   不跳过的话,目录会采到"上一个页面"的内容,基线就脏了.
            if (!string.IsNullOrWhiteSpace(menu.ResourceType) && menu.ResourceType == "3") continue;
            if (IsParentMenu(menu, allMenus)) continue;

            onProgress?.Invoke(menu.MenuNameAll);
            done++;

            var page = new EvidencePage
            {
                MenuPath = menu.MenuNameAll,
                Url = menu.IframeUrl ?? menu.ResourceUrl ?? "",
            };

            try
            {
                var nav = await _tools.ExecuteToolAsync(
                    "quick_navigate",
                    Newtonsoft.Json.JsonConvert.SerializeObject(new { menuName = menu.MenuNameAll }),
                    token);
                if (nav.Contains("失败"))
                {
                    page.Note = "导航失败：" + nav;
                    baseline.Pages.Add(page);
                    continue;
                }

                var text = await _tools.ExecuteToolAsync(
                    "get_text",
                    Newtonsoft.Json.JsonConvert.SerializeObject(new { selector = "body" }),
                    token);
                if (!text.Contains("[获取文本失败]"))
                    page.TextSnapshot = text.Length > 4000 ? text[..4000] : text;

                var structure = await _tools.ExecuteToolAsync(
                    "detect_page_structure",
                    "{}",
                    token);
                if (!structure.Contains("[失败]"))
                    page.StructureSnapshot = structure.Length > 3000 ? structure[..3000] : structure;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                page.Note = "采集异常：" + ex.Message;
            }

            baseline.Pages.Add(page);
        }

        return baseline;
    }

    /// <summary>
    /// 通过 CDP 接入**产品自带的浏览器**(功能测试页开的那个 WebView2),
    /// 登录目标系统后采集基线.供生成面板的"采集实机取证基线"按钮调用.
    /// </summary>
    public static async Task<SutEvidenceBaseline> CollectOverCdpAsync(
        string cdpUrl, string targetUrl, string? userName, string? password,
        Action<string>? log = null, CancellationToken token = default)
    {
        using var pw = await Microsoft.Playwright.Playwright.CreateAsync();
        var browser = await pw.Chromium.ConnectOverCDPAsync(cdpUrl);

        var page = browser.Contexts.SelectMany(c => c.Pages)
                       .FirstOrDefault(p => !p.Url.StartsWith("extension://"))
                   // ★★ 2026-11-17:这里原来是 `.Result`(sync-over-async).本方法被 UI 上的
                   //   "采集实机取证基线"按钮直接 await,恢复点在 UI 上下文 ⇒ Playwright 的
                   //   完成回调也要回 UI 线程 ⇒ 经典死锁(界面卡死,30 秒后超时炸 AggregateException).
                   //   同一个文件里其它调用全是 await,只有这一处是 `.Result`,属漏改.
                   ?? await browser.Contexts[0].NewPageAsync();

        var profile = Core.Models.SiteProfile.Current;

        // 1) 跳到目标站点
        await page.GotoAsync(targetUrl, new Microsoft.Playwright.PageGotoOptions
        {
            WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded,
            Timeout = 30_000
        });
        log?.Invoke($"已打开 {targetUrl}");

        // 2) 需要就登录(登录选择器同样走站点配置)
        if (!string.IsNullOrEmpty(userName) && !string.IsNullOrEmpty(password))
        {
            try
            {
                var user = page.Locator(profile.UserSelector).First;
                if (await user.CountAsync() > 0 && await user.IsVisibleAsync())
                {
                    await user.FillAsync(userName);
                    await page.Locator(profile.PasswordSelector).First.FillAsync(password);
                    await page.Locator(profile.LoginButtonSelector).First.ClickAsync();
                    log?.Invoke("已提交登录");
                    await Task.Delay(3000, token);
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"登录跳过（{ex.Message}）");
            }
        }

        // 3) 采集
        var tools = new PlaywrightTools(new PerfTestService(new Core.Models.PerformanceTestConfig()));
        tools.SetPage(page);

        var bridge = new Agent.Providers.TestBridgeProvider();
        await tools.GetMenuItemAsync(bridge, token);
        var menus = bridge.NavigationMenu ?? new List<MenuItem>();
        log?.Invoke($"菜单 {menus.Count} 项，开始逐页取证…");

        var collector = new SutEvidenceCollector(tools);
        return await collector.CollectAsync(menus, targetUrl, token, 40,
            p => log?.Invoke($"  [取证] {p}"));
    }

    /// <summary>判断该菜单是否为"分组目录"(存在以它为前缀的子菜单).</summary>
    private static bool IsParentMenu(MenuItem menu, IReadOnlyList<MenuItem> allMenus)
    {
        string prefix = (menu.MenuNameAll ?? menu.MenuName ?? "").Trim() + "→";
        if (string.IsNullOrWhiteSpace(menu.MenuNameAll)) return false;

        foreach (var other in allMenus)
        {
            if (ReferenceEquals(other, menu)) continue;
            var path = other.MenuNameAll ?? "";
            if (path.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>保存基线到文件(JSON).</summary>
    public static string Save(SutEvidenceBaseline baseline, string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full,
            Newtonsoft.Json.JsonConvert.SerializeObject(baseline,
                Newtonsoft.Json.Formatting.Indented),
            new System.Text.UTF8Encoding(false));
        return full;
    }
}
