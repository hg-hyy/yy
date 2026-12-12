using System.Diagnostics;
using System.Text.Json;
using Core.Models;
using Core.Services;
using Microsoft.Playwright;

namespace Agent.Services;

/// <summary>
/// 可选导出：用 Lighthouse 对**当前 SUT 页面**打一次分（第 3 步）。
///
/// <para><b>为什么用 <c>--port=9222</c> 而不是让它自己开浏览器</b>：SUT 是登录后的 SPA，
/// Lighthouse 自己开的干净浏览器停在登录页，测出来的分数毫无意义。接已开的调试端口
/// 可以复用登录态，代价是必须在功能测试那套浏览器上跑。</para>
///
/// <para><b>为什么默认关闭</b>：一次 Lighthouse 30~60 秒（还要冷启动 Chrome 的渲染进程），
/// 42 页巡检里每页都跑 = 半小时。默认只在明确要求时跑一次，出"对外交付用的那张评分"。</para>
///
/// <para><b>失败一律降级成一句可执行的话</b>：没装 Lighthouse 时说清怎么装；
/// 超时被杀时说清"命令可能还在跑"。绝不因为导出失败而让性能测试本身变红。</para>
/// </summary>
public static class LighthouseExporter
{
    /// <summary>本机是否可用（探测结果缓存；换机器/换 node 后由 <see cref="ResetProbeCacheForTests"/> 清）。</summary>
    private static bool? _available;
    private static string? _unavailableReason;
    private static string? _command;
    private static readonly SemaphoreSlim ProbeGate = new(1, 1);

    public static string OutputRoot =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "perf", "lighthouse");

    /// <summary>
    /// 解析实际要执行的命令：环境变量 → PATH 里的 lighthouse → npx 现拉。
    ///
    /// <para>为什么要分三档：很多人是**离线/代理受限**环境，`npx --yes` 会卡在下载上
    /// 十几分钟（实测）。有全局安装就直连，没有就让用户显式指定，别让一次导出变成等下载。</para>
    /// </summary>
    public static string ResolveCommand()
    {
        if (!string.IsNullOrWhiteSpace(_command)) return _command;

        string? env = Environment.GetEnvironmentVariable("TESTSTUDIO_LIGHTHOUSE");
        if (!string.IsNullOrWhiteSpace(env)) return _command = env.Trim();

        foreach (var name in new[] { "lighthouse.cmd", "lighthouse.exe", "lighthouse" })
        {
            if (FindOnPath(name) is { } full) return _command = $"\"{full}\"";
        }

        return _command = "npx --yes lighthouse";
    }

    /// <summary>在 PATH 里找可执行文件（Windows 的 .cmd 不会被 CreateProcess 自动补全）。</summary>
    private static string? FindOnPath(string fileName)
    {
        try
        {
            string[] dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

            foreach (var dir in dirs)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), fileName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        catch { }

        return null;
    }

    /// <summary>
    /// 探测是否可用。**超时给短一点（90s）**：卡在 npx 下载上等到 180s 只会让人以为程序死了。
    /// </summary>
    public static async Task<(bool Ok, string? Reason)> ProbeAsync(int timeoutSec = 90)
    {
        if (_available is { } known) return (known, _unavailableReason);

        await ProbeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_available is { } cached) return (cached, _unavailableReason);

            string cmd = ResolveCommand();
            var (code, stdout, stderr) = await RunProcessAsync($"{cmd} --version", timeoutSec).ConfigureAwait(false);

            if (code == 0 && stdout.Trim().Length > 0)
            {
                _available = true;
                return (true, null);
            }

            _available = false;
            _unavailableReason =
                "本机拿不到 Lighthouse（" + cmd + " --version 失败）。\n"
                + "离线或代理受限时 `npx --yes` 会一直卡在下载：请先 `npm i -g lighthouse`，"
                + "或用环境变量 TESTSTUDIO_LIGHTHOUSE 指向 lighthouse.cmd 的完整路径。\n"
                + "原始输出：" + Trim(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
            return (false, _unavailableReason);
        }
        finally
        {
            ProbeGate.Release();
        }
    }

    /// <summary>
    /// 对 <paramref name="url"/> 跑一次 Lighthouse（连接 <paramref name="cdpPort"/>），
    /// 返回摘要。**不抛异常**：失败返回 <see cref="LighthouseSummary.Fail"/>。
    /// </summary>
    public static async Task<LighthouseSummary> RunAsync(
        string url, int cdpPort = 9222, int timeoutSec = 240, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return LighthouseSummary.Fail("没有可测的地址（性能测试没有成功打开任何页面？）");

        var (ok, reason) = await ProbeAsync().ConfigureAwait(false);
        if (!ok) return LighthouseSummary.Fail(reason ?? "Lighthouse 不可用");

        string jsonPath;
        try
        {
            Directory.CreateDirectory(OutputRoot);
            jsonPath = Path.Combine(OutputRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}.json");
        }
        catch (Exception ex)
        {
            return LighthouseSummary.Fail($"创建输出目录失败：{ex.Message}");
        }

        // --only-categories=performance：其它类别（无障碍/SEO）对性能交付没意义，还慢一倍
        // --quiet：只要结果文件，stdout 全是进度条
        // --chrome-flags="--headless=new" 不传：我们连的是已开着有登录态的浏览器
        string args =
            $"\"{url}\" --port={cdpPort} --only-categories=performance " +
            $"--output=json --output-path=\"{jsonPath}\" --quiet";

        var (code, stdout, stderr) = await RunProcessAsync(
            ResolveCommand() + " " + args, timeoutSec, ct).ConfigureAwait(false);

        if (!File.Exists(jsonPath))
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return LighthouseSummary.Fail(
                code == -1
                    ? $"Lighthouse 超时（>{timeoutSec}s，已终止）。被测页面太大或端口 {cdpPort} 不可达。目标：{url}"
                    : $"Lighthouse 没有产出报告（exit={code}，端口 {cdpPort}）。{Trim(detail)}目标：{url}");
        }

        try
        {
            var json = await File.ReadAllTextAsync(jsonPath, ct).ConfigureAwait(false);
            var summary = Parse(json);
            summary.JsonPath = jsonPath;
            return summary;
        }
        catch (Exception ex)
        {
            return LighthouseSummary.Fail($"Lighthouse 报告解析失败：{ex.Message}（原文件 {jsonPath}）");
        }
    }

    /// <summary>
    /// 连内置浏览器(9222)打一次分;**遇到「页面没有绘制」(NO_FCP)时自动改用独立无头浏览器再打一次**(2026-11-19)。
    ///
    /// <para><b>为什么必须回退</b>:Lighthouse 接 <c>--port</c> 时会**新开一个标签页**。
    /// 内置浏览器是 WebView2,只渲染"当前可见的那一个",新标签页拿不到合成器 ⇒
    /// 永远没有 FCP ⇒ 报 <c>The page did not paint any content (NO_FCP)</c>。
    /// 于是这个功能在内置浏览器上不是"偶尔失败",而是**结构性不可能成功**。</para>
    ///
    /// <para><b>回退怎么保住登录态</b>:把当前上下文的 Cookie 注进独立浏览器
    /// (SUT 的登录态是 Cookie/Token,不是"浏览器进程"),再让 Lighthouse 连它的调试端口。
    /// 独立浏览器是 headless Edge/Chrome,有真实合成器 ⇒ 能画出 FCP。</para>
    ///
    /// <para><b>失败也要说清</b>:两条路都失败时,把"为什么"和"怎么办"写进错误,
    /// 不要只回一句 NO_FCP —— 那对用户不构成任何行动指引。</para>
    /// </summary>
    public static async Task<LighthouseSummary> RunWithFallbackAsync(
        string url, IReadOnlyList<Cookie>? cookies = null, int timeoutSec = 240, CancellationToken ct = default)
    {
        // ★ moli 是按需算布局的（只有截图/录屏/PDF 才 build），**结构上不会产生绘制**。
        //   明知它必出 NO_FCP 还去连 9222 跑一趟，白等 30~60 秒；直接走独立浏览器。
        bool skipAttach = BrowserEngineManager.Kind == BrowserEngineKind.Moli;

        var first = skipAttach
            ? LighthouseSummary.Fail("执行引擎为 moli：按需算布局、不产生绘制（NO_FCP），跳过内置浏览器这一路。")
            : await RunAsync(url, BrowserEngineManager.Port, timeoutSec, ct).ConfigureAwait(false);

        if (first.Ok) return first;

        if (!IsPaintFailure(first.Error)) return first;

        var fresh = await RunInFreshBrowserAsync(url, cookies, timeoutSec, ct).ConfigureAwait(false);
        if (fresh.Ok)
        {
            fresh.Note = "内置浏览器没有产生绘制（NO_FCP），本次评分来自独立无头浏览器"
                         + (cookies is { Count: > 0 } ? "（已带入当前登录 Cookie）" : "（未能带入 Cookie，若目标要求登录，分数可能来自登录页）");
            return fresh;
        }

        return LighthouseSummary.Fail(ExplainPaintFailure(url, first.Error, fresh.Error));
    }

    /// <summary>这条错误是不是"没有绘制"(NO_FCP)?回退判据只认它,别的失败(端口不通/没装)不该白跑一遍浏览器。</summary>
    public static bool IsPaintFailure(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        string e = error!;
        return e.Contains("NO_FCP", StringComparison.OrdinalIgnoreCase)
            || e.Contains("did not paint", StringComparison.OrdinalIgnoreCase)
            || e.Contains("no paint", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把 NO_FCP 翻成"三条出路"。原文只有一句 "keep the browser window in the foreground",
    /// 而真正的原因在内置浏览器这一侧(结构性),用户照着原文做也不会好。
    /// </summary>
    public static string ExplainPaintFailure(string url, string? firstError, string? freshError)
    {
        string engine = BrowserEngineManager.Kind == BrowserEngineKind.Moli ? "moli" : "内置浏览器(WebView2)";
        return
            $"Lighthouse 无法给这一页评分：浏览器没有产生任何绘制（NO_FCP）。\n"
            + $"- 目标地址：{url}\n"
            + $"- 当前执行引擎：{engine}\n"
            + $"- 首次尝试（接 9222 复用登录态）：{Trim(firstError)}\n"
            + $"- 回退尝试（独立无头浏览器）：{Trim(freshError)}\n"
            + "该怎么处理（按顺序试）：\n"
            + "1) 把 TestStudio 窗口保持在**前台且不最小化**，切到「性能测试」页后重跑——后台窗口会被 Chromium 暂停渲染；\n"
            + "2) 若执行引擎配的是 moli：它不做布局/绘制，评分请在 `TestStudio/logs/browser-engine.txt` 改成 `engine=webview2`；\n"
            + "3) 若目标地址是 iframe 子页：改成一个能被独立打开的完整页面地址（性能测试面板里可显式填 Lighthouse 目标）。\n"
            + "性能数据（P50/P95/最慢榜）不受影响，这条只是「对外交付用的那张分数」不能出。";
    }

    /// <summary>
    /// 用**独立无头浏览器**跑一次评分（回退路径）。端口固定 9334：
    /// 与执行链的 9222 分开，避免把正在跑巡检的 WebView2 当成本次被测浏览器。
    /// </summary>
    public static async Task<LighthouseSummary> RunInFreshBrowserAsync(
        string url, IReadOnlyList<Cookie>? cookies = null, int timeoutSec = 240, CancellationToken ct = default)
    {
        const int port = 9334;

        try
        {
            using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);

            // channel=msedge：本机有 Edge（Windows 自带）就不必再下载一份 Chromium；
            //   实测 Playwright 的 `--remote-debugging-port` 会真的开在 9334 上（已用 /json/version 验证）。
            // --proxy-server=direct://：本机系统代理(127.0.0.1:10808)会把 127.0.0.1 也劫走，
            //   实测不绕过的话页面加载直接变成 chrome-error://chromewebdata（截图里看着就是"没绘制"）。
            await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Channel = "msedge",
                Headless = true,
                Args =
                [
                    $"--remote-debugging-port={port}",
                    "--proxy-server=direct://",
                    "--proxy-bypass-list=*",
                    "--no-first-run",
                    "--no-default-browser-check",
                    "--disable-gpu",
                ],
            }).ConfigureAwait(false);

            var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                IgnoreHTTPSErrors = true,
            }).ConfigureAwait(false);

            string cookieNote = "";
            if (cookies is { Count: > 0 })
            {
                try
                {
                    await context.AddCookiesAsync(cookies).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    cookieNote = $"（Cookie 注入失败：{ex.Message}；若目标要求登录，分数可能来自登录页）";
                }
            }

            // 先开一个页面把浏览器"焐热"：直接连一个刚启动、还没建过上下文的浏览器，
            // Lighthouse 有时拿不到可用 target，报的仍是 NO_FCP，让人误以为是绘制问题。
            var page = await context.NewPageAsync().ConfigureAwait(false);
            try { await page.GotoAsync("about:blank").ConfigureAwait(false); } catch { }

            var summary = await RunAsync(url, port, timeoutSec, ct).ConfigureAwait(false);
            if (summary.Ok && cookieNote.Length > 0) summary.Note = cookieNote;
            return summary;
        }
        catch (Exception ex)
        {
            return LighthouseSummary.Fail($"独立无头浏览器评分失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 决定这次评分测哪一页。优先级：调用方显式指定 → 界面配置 → **本次最慢的非出错页** → 当前页。    ///
    /// <para>为什么默认不是"当前页"：跑完巡检时主窗口停在 SPA 壳上，测它等于全站共用一个分数，
    /// 而用户真正想看的是"最慢那页到底卡在哪"。自动取最慢页，评分才和 P95 说同一件事。</para>
    ///
    /// <para>为什么不取最快/平均：Lighthouse 一次 30~60 秒，只够测一页；预算应该花在问题上。</para>
    /// </summary>
    public static string PickTarget(
        IEnumerable<PerformanceRecord>? records,
        string? configUrl,
        string? fallbackUrl)
    {
        if (!string.IsNullOrWhiteSpace(configUrl)) return configUrl.Trim();

        var slowest = (records ?? Enumerable.Empty<PerformanceRecord>())
            .Where(r => r is not null
                        && r.Status != PerformanceStatus.Error
                        && !string.IsNullOrWhiteSpace(r.PageUrl))
            .OrderByDescending(r => r.LoadTimeMs)
            .FirstOrDefault();

        if (slowest is not null) return slowest.PageUrl.Trim();

        return (fallbackUrl ?? "").Trim();
    }

    /// <summary>参数里带的是外发脱敏的占位符（<c>[URL_1]</c> / <c>[IP_1]</c>）？点明而不是回「无效地址」。</summary>
    public static bool LooksLikeRedactedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        string t = url.Trim();
        return t.Contains("[URL_", StringComparison.OrdinalIgnoreCase)
            || t.Contains("[IP_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析 Lighthouse JSON（public 以便单测直接喂样本，不必真跑）。</summary>
    public static LighthouseSummary Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return LighthouseSummary.Fail("Lighthouse 报告为空");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // runtimeError 出现时分数没有意义（典型：页面 404 / 导航被拦截）
            if (root.TryGetProperty("runtimeError", out var runErr)
                && runErr.TryGetProperty("message", out var runMsg)
                && runMsg.GetString() is { Length: > 0 } msg)
            {
                return LighthouseSummary.Fail($"Lighthouse 运行报错：{msg}");
            }

            var summary = new LighthouseSummary
            {
                Ok = true,
                Url = Str(root, "finalUrl") is { Length: > 0 } final ? final : Str(root, "requestedUrl"),
            };

            if (root.TryGetProperty("categories", out var cats)
                && cats.TryGetProperty("performance", out var perf)
                && perf.TryGetProperty("score", out var score)
                && score.ValueKind == JsonValueKind.Number)
            {
                summary.Score = score.GetDouble();
            }

            if (root.TryGetProperty("audits", out var audits))
            {
                summary.FcpMs = AuditMs(audits, "first-contentful-paint");
                summary.LcpMs = AuditMs(audits, "largest-contentful-paint");
                summary.TbtMs = AuditMs(audits, "total-blocking-time");
                summary.SpeedIndexMs = AuditMs(audits, "speed-index");

                if (audits.TryGetProperty("cumulative-layout-shift", out var cls)
                    && cls.TryGetProperty("numericValue", out var clsVal)
                    && clsVal.ValueKind == JsonValueKind.Number)
                {
                    summary.Cls = clsVal.GetDouble();
                }

                summary.Opportunities = TopOpportunities(audits, 3);
            }

            return summary;
        }
        catch (Exception ex)
        {
            return LighthouseSummary.Fail($"Lighthouse 报告不是合法 JSON：{ex.Message}");
        }
    }

    /// <summary>
    /// 只取 `details.type == "opportunity"` 且能省 &gt;50ms 的审计项，按可省毫秒降序取前 N。
    /// <para>不筛类型的话，`details` 里全是 table 的审计项也会被当成"建议"排进来，
    /// 而它们的 overallSavingsMs 是 0 —— 报告会变成一堆"优化字体加载"之类的空话。</para>
    /// </summary>
    public static List<LighthouseOpportunity> TopOpportunities(JsonElement audits, int take)
    {
        var list = new List<LighthouseOpportunity>();

        foreach (var audit in audits.EnumerateObject())
        {
            if (audit.Value.ValueKind != JsonValueKind.Object) continue;
            if (!audit.Value.TryGetProperty("details", out var details)) continue;
            if (details.ValueKind != JsonValueKind.Object) continue;
            if (!details.TryGetProperty("type", out var type) || type.GetString() != "opportunity") continue;
            if (!details.TryGetProperty("overallSavingsMs", out var savings)
                || savings.ValueKind != JsonValueKind.Number) continue;

            double ms = savings.GetDouble();
            if (ms <= 50) continue;

            list.Add(new LighthouseOpportunity
            {
                Title = Str(audit.Value, "title") is { Length: > 0 } t ? t : audit.Name,
                SavingsMs = ms,
            });
        }

        return list.OrderByDescending(x => x.SavingsMs).Take(take).ToList();
    }

    private static double AuditMs(JsonElement audits, string id)
        => audits.TryGetProperty(id, out var a)
           && a.TryGetProperty("numericValue", out var v)
           && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : 0;

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static string Trim(string? s)
        => string.IsNullOrWhiteSpace(s) ? "(无输出)" : (s.Length > 400 ? s[..400] + "…" : s.Trim());

    /// <summary>
    /// 跑一条命令。Windows 下 npx 是 <c>npx.cmd</c>，CreateProcess 不认 .cmd
    /// ⇒ 必须经 <c>cmd.exe /c</c>（仓库既有做法，见 FlowService / SkillService）。
    /// </summary>
    private static async Task<(int Code, string Stdout, string Stderr)> RunProcessAsync(
        string commandLine, int timeoutSec, CancellationToken ct = default)
    {
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            if (OperatingSystem.IsWindows())
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = $"/d /s /c \"{commandLine}\"";
            }
            else
            {
                psi.FileName = "/bin/sh";
                psi.Arguments = $"-c \"{commandLine}\"";
            }

            proc = Process.Start(psi);
            if (proc is null) return (-2, "", "进程启动失败");

            // 先都开始读再等：顺序读会在管道满时死锁（build/npm 必现）
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 10, 1800)));

            try
            {
                await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // 观察掉读任务，避免未观察的异常
                _ = stdoutTask.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                _ = stderrTask.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                return (-1, "", "超时已终止");
            }

            return (proc.ExitCode, await stdoutTask.ConfigureAwait(false),
                    await stderrTask.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            return (-3, "", ex.Message);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    /// <summary>测试用：清掉可用性缓存（换机器/换 node 后不该用旧结论）。</summary>
    public static void ResetProbeCacheForTests()
    {
        _available = null;
        _unavailableReason = null;
        _command = null;
    }
}
