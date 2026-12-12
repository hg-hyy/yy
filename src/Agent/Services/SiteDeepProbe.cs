using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Models;
using Core.Services;

namespace Agent.Services;

/// <summary>
/// 「深度检测」：在登录成功之后，再回答两个更贴近执行链的问题——
/// **菜单树能不能扫出来**、**扫出来的菜单能不能跳过去**。
///
/// <para><b>为什么连通性/登录都通过还不够</b>：55 条用例的第一步几乎都是
/// <c>quick_navigate(菜单名)</c>，而它依赖两样东西：菜单清单（来自
/// <c>GetMenuItemAsync</c> 扫 localStorage 的菜单缓存）与跳转（postMessage / 真实点击）。
/// 这两样都可能单独出问题而登录完全正常：
/// 菜单缓存键正则写错 ⇒ 扫出 0 项 ⇒ 每条用例"在导航地图中找不到菜单"；
/// 壳不认 postMessage 且 JumpMode 设成 PostMessage ⇒ 菜单有、但永远跳不到目标页。
/// 两种故障在报告里都长得像"用例写错了"，而实际是站点配置不对。</para>
///
/// <para><b>为什么是"可选"</b>：登录 3~5 秒，扫菜单要等前端把菜单写进缓存
/// （<c>SiteProfile.MenuWaitSeconds</c>，默认 60 秒），试跳一次还有 12 秒封顶。
/// 一次深度检测通常在 20~60 秒，不适合跟着"点一下就看"的快速检测每次跑。</para>
/// </summary>
public static class SiteDeepProbe
{
    /// <summary>菜单扫描的总时限。比 <c>MenuWaitSeconds</c> 略长，超时如实报"扫不出来"。</summary>
    public const int MenuScanTimeoutSeconds = 90;

    /// <summary>
    /// 深度检测。不抛异常（取消除外）；登录没通过就直接返回，不做无意义的菜单扫描。
    /// </summary>
    public static async Task<SiteProbeResult> ProbeAsync(
        int cdpPort, string url, string userName, string password,
        Action<string>? log = null, CancellationToken ct = default, TimeSpan? loginCooldown = null)
    {
        var steps = new List<SiteProbeStep>();

        // ① 先登录（沿用 SiteLoginProbe：含风控滑块识别与失败冷却）
        var login = await SiteLoginProbe.TryAsync(cdpPort, url, userName, password, log, ct, loginCooldown)
                                       .ConfigureAwait(false);
        steps.Add(login);

        // 没登录态就别扫菜单：扫出来的一定是 0 项，那会把"没登录"误报成"菜单缓存键错"
        if (login.Status is SiteProbeStatus.Fail or SiteProbeStatus.Skip)
        {
            steps.Add(new SiteProbeStep("菜单扫描", SiteProbeStatus.Skip, "未取得登录态，未扫描"));
            steps.Add(new SiteProbeStep("样例跳转", SiteProbeStatus.Skip, "未取得登录态，未试跳"));
            return new SiteProbeResult(steps);
        }

        Microsoft.Playwright.IPlaywright? pw = null;
        try
        {
            log?.Invoke("正在接入浏览器扫描菜单…");
            pw = await Microsoft.Playwright.Playwright.CreateAsync().ConfigureAwait(false);
            var browser = await pw.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{cdpPort}")
                                     .ConfigureAwait(false);

            var page = browser.Contexts.SelectMany(c => c.Pages)
                             .FirstOrDefault(p => !p.Url.StartsWith("extension://", StringComparison.Ordinal))
                        ?? await browser.Contexts[0].NewPageAsync().ConfigureAwait(false);

            var tools = new Agent.Tools.PlaywrightTools(new PerfTestService(new PerformanceTestConfig()));
            tools.SetPage(page);

            // ② 扫菜单：与执行链**同一个实现**（PlaywrightTools.GetMenuItemAsync）
            //    自己写一套"读 localStorage"的判据，等于测的不是产品实际用的那条路
            log?.Invoke($"正在扫描菜单（最多 {MenuScanTimeoutSeconds} 秒）…");
            var bridge = new Providers.TestBridgeProvider();

            using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            scanCts.CancelAfter(TimeSpan.FromSeconds(MenuScanTimeoutSeconds));

            string scanMessage;
            try
            {
                scanMessage = await tools.GetMenuItemAsync(bridge, scanCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                steps.Add(new SiteProbeStep("菜单扫描", SiteProbeStatus.Fail,
                    $"{MenuScanTimeoutSeconds} 秒内没扫出菜单。"
                    + "常见原因：菜单缓存键正则不匹配（默认 _LOCAL_MENU_LIST$）、"
                    + $"MenuWaitSeconds={SiteProfile.Current?.MenuWaitSeconds} 太短、或登录后没进主框架"));
                steps.Add(new SiteProbeStep("样例跳转", SiteProbeStatus.Skip, "菜单未扫出，未试跳"));
                return new SiteProbeResult(steps);
            }

            var menus = bridge.NavigationMenu ?? new List<MenuItem>();
            steps.Add(JudgeMenus(menus, scanMessage));

            if (menus.Count == 0)
            {
                steps.Add(new SiteProbeStep("样例跳转", SiteProbeStatus.Skip, "菜单为空，无样例可跳"));
                return new SiteProbeResult(steps);
            }

            // ③ 试跳一个样例菜单：菜单"在列表里"和"点得过去"是两件事
            var target = PickSampleMenu(menus);
            if (target is null)
            {
                steps.Add(new SiteProbeStep("样例跳转", SiteProbeStatus.Warn,
                    "菜单清单里没有带完整路径的叶子菜单，无法试跳"));
                return new SiteProbeResult(steps);
            }

            log?.Invoke($"正在试跳「{target.MenuNameAll}」…");
            steps.Add(await TryNavigateSampleAsync(tools, target, ct).ConfigureAwait(false));
            return new SiteProbeResult(steps);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            steps.Add(new SiteProbeStep("菜单扫描", SiteProbeStatus.Warn,
                $"深度检测没跑完（{FirstLine(ex)}）。这不代表站点不可用，只代表这次没验成"));
            return new SiteProbeResult(steps);
        }
        finally
        {
            // 与 SiteLoginProbe 一致：只断开连接，绝不 close 浏览器
            try { pw?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 判读菜单扫描结果。**0 项必须是 Fail** —— 它意味着整批用例的第一步都会失败，
    /// 而报告里只会写"在导航地图中找不到菜单"，看不出是配置问题。
    /// </summary>
    public static SiteProbeStep JudgeMenus(IReadOnlyList<MenuItem> menus, string? scanMessage)
    {
        if (menus.Count == 0)
        {
            return new SiteProbeStep("菜单扫描", SiteProbeStatus.Fail,
                "菜单 0 项 —— quick_navigate 会全部失败（报告只会写「在导航地图中找不到菜单」）。"
                + "检查「待测站点适配」里的菜单缓存键正则与菜单扫描等待秒数；"
                + "确认登录后进的是主框架，而不是某个业务页");
        }

        int pages = menus.Count(m => m.ResourceType == "2");
        int dirs = menus.Count(m => m.ResourceType == "3");

        var sample = string.Join(" / ", menus
            .Where(m => !string.IsNullOrWhiteSpace(m.MenuNameAll))
            .Select(m => m.MenuNameAll)
            .Take(3));

        return new SiteProbeStep("菜单扫描", SiteProbeStatus.Pass,
            $"菜单 {menus.Count} 项（页面 {pages} · 目录 {dirs}）"
            + (string.IsNullOrWhiteSpace(sample) ? "" : "，例：" + sample));
    }

    /// <summary>
    /// 挑一个"叶子页面"做试跳：优先 <c>ResourceType=="2"</c>（左侧菜单项）。
    /// 不挑目录（<c>"3"</c>）—— 目录点开只是展开，跳转判据会误报失败。
    /// </summary>
    public static MenuItem? PickSampleMenu(IReadOnlyList<MenuItem> menus)
    {
        return menus.FirstOrDefault(m => m.ResourceType == "2" && !string.IsNullOrWhiteSpace(m.MenuNameAll))
            ?? menus.FirstOrDefault(m => m.ResourceType == "2" && !string.IsNullOrWhiteSpace(m.MenuName))
            ?? menus.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.MenuNameAll));
    }

    /// <summary>
    /// 试跳一个菜单。判据只看 <c>QuickNavigate</c> 自己的返回前缀：
    /// 它以 <c>[快速导航成功]</c> 开头才算真的到位（该实现在"没到位"时不会谎报成功，
    /// 见 PlaywrightTools 里 2026-11-18 的修复）。
    /// </summary>
    public static async Task<SiteProbeStep> TryNavigateSampleAsync(
        Agent.Tools.PlaywrightTools tools, MenuItem target, CancellationToken ct)
    {
        try
        {
            var result = await tools.QuickNavigate(target.MenuNameAll, ct).ConfigureAwait(false);

            if (result.StartsWith("[快速导航成功]", StringComparison.Ordinal))
            {
                return new SiteProbeStep("样例跳转", SiteProbeStatus.Pass,
                    $"已跳到「{target.MenuNameAll}」");
            }

            // 跳不过去不是"站点不可用"，但对执行链是致命的：所有断言都会落在上一页
            return new SiteProbeStep("样例跳转", SiteProbeStatus.Warn,
                $"菜单扫得到，但跳「{target.MenuNameAll}」没到位 —— quick_navigate 很可能全部失败。"
                + $"返回：{FirstLine(result)}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SiteProbeStep("样例跳转", SiteProbeStatus.Warn,
                $"试跳「{target.MenuNameAll}」时异常（{FirstLine(ex)}）");
        }
    }

    private static string FirstLine(string? text)
    {
        var t = (text ?? "").Trim();
        var nl = t.IndexOfAny(new[] { '\r', '\n' });
        return nl > 0 ? t[..nl] : t;
    }

    private static string FirstLine(Exception ex)
    {
        var msg = ex.GetBaseException().Message ?? ex.GetType().Name;
        var nl = msg.IndexOfAny(new[] { '\r', '\n' });
        return nl > 0 ? msg[..nl] : msg;
    }
}
