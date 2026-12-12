using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Services;

/// <summary>单步探测结果.</summary>
public enum SiteProbeStatus
{
    Pass = 0,
    Warn = 1,
    Fail = 2,
    Skip = 3,
}

/// <summary>一步探测的结论.名字与细节都要能直接展示给用户.</summary>
public sealed record SiteProbeStep(string Name, SiteProbeStatus Status, string Detail);

/// <summary>整体探测结果.只要没有 Fail 就算通过(Warn 是可以跑的).</summary>
public sealed record SiteProbeResult(IReadOnlyList<SiteProbeStep> Steps)
{
    public bool Ok => Steps.All(s => s.Status != SiteProbeStatus.Fail);

    public bool HasWarning => Steps.Any(s => s.Status == SiteProbeStatus.Warn);

    /// <summary>一眼能看懂的结论行(按钮旁边显示这句).</summary>
    public string Headline
    {
        get
        {
            if (Steps.Count == 0) return "未检测.";
            if (!Ok)
            {
                var bad = Steps.First(s => s.Status == SiteProbeStatus.Fail);
                return $"✗ 不通：{bad.Name} — {bad.Detail}";
            }

            // ★ 全 Skip 必须说"未验证",不能说"连通":一步都没验成却报绿,
            //   正是最坏的一种——用户以为验过了.只有真的 Pass 过才算连通过.
            int passed = Steps.Count(s => s.Status == SiteProbeStatus.Pass);
            int skipped = Steps.Count(s => s.Status == SiteProbeStatus.Skip);
            if (passed == 0) return "– 未验证（步骤全部被跳过，没有一步真正验成）";

            if (HasWarning)
                return $"△ 可用，但有 {Steps.Count(s => s.Status == SiteProbeStatus.Warn)} 项提醒";

            return skipped > 0 ? "✓ 连通（部分项目已跳过）" : "✓ 连通";
        }
    }

    /// <summary>多行明细(展开给用户看),固定「✓ / △ / ✗ / –」四种符号.</summary>
    public string ToDisplayText()
    {
        static string Mark(SiteProbeStatus s) => s switch
        {
            SiteProbeStatus.Pass => "✓",
            SiteProbeStatus.Warn => "△",
            SiteProbeStatus.Fail => "✗",
            _ => "–",
        };

        return string.Join(Environment.NewLine,
            Steps.Select(s => $"{Mark(s.Status)} {s.Name}：{s.Detail}"));
    }
}

/// <summary>
/// 待测站点连通性探测(2026-11-18).
///
/// <para><b>为什么不用 Invoke-WebRequest / 默认 HttpClient</b>:本机开着系统代理
/// (IE 代理 127.0.0.1:10808),默认按系统代理走 ⇒ 访问内网地址直接
/// "基础连接已经关闭: 发送时发生错误",**设备在线被误判成站点不可达**,
/// 用户看到"站点不通"却能用浏览器打开,排查方向完全错.
/// 这里一律 <c>UseProxy=false</c>,并且第一步就先判 TCP 端口 ——
/// 它既不受代理影响,也不受自签证书影响,是最干净的"在不在线"判据.</para>
///
/// <para><b>为什么允许自签证书</b>:内网被测系统几乎全是自签证书.不跳过校验的话
/// 一律失败,而失败原因长得像"地址写错".注意这里只做探测,不承载任何业务流量.</para>
///
/// <para><b>能做到与做不到</b>:本类只回答"站点在线 / 登录页能打开 / 页面像不像登录页".
/// **账号口令是否正确它验不了** —— 那需要真实提交表单,由
/// <see cref="SiteLoginProbe"/> 在浏览器可用时补上,不可用时如实标 Skip.</para>
/// </summary>
public static class SiteConnectivityProbe
{
    /// <summary>单步超时.三台内网设备实测 3~8s 能出结果,10s 留够慢设备.</summary>
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 探测站点.不抛异常 —— 网络/证书/格式问题一律变成一条 Fail 或 Warn 步骤.
    /// </summary>
    public static async Task<SiteProbeResult> ProbeAsync(string? url, CancellationToken ct = default)
    {
        var steps = new List<SiteProbeStep>();

        // ── 1. 地址格式 ──
        if (!SiteConfigValidator.TryNormalizeUrl(url, out var normalized, out var urlError))
        {
            steps.Add(new SiteProbeStep("地址格式", SiteProbeStatus.Fail, urlError ?? "地址不可用"));
            return new SiteProbeResult(steps);
        }
        steps.Add(new SiteProbeStep("地址格式", SiteProbeStatus.Pass, normalized));

        var uri = new Uri(normalized);
        int port = uri.Port > 0 ? uri.Port : (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80);

        // ── 2. TCP 端口(不受代理/证书影响,最干净的在线判据) ──
        var tcp = await TryTcpAsync(uri.Host, port, ct).ConfigureAwait(false);
        steps.Add(tcp);
        if (tcp.Status == SiteProbeStatus.Fail)
        {
            // 端口不通就没必要继续:后面 HTTP 一定也失败,多一条红只会让人以为有两处问题.
            steps.Add(new SiteProbeStep("HTTP 响应", SiteProbeStatus.Skip,
                "端口不通,未继续探测"));
            steps.Add(new SiteProbeStep("登录页特征", SiteProbeStatus.Skip,
                "页面取不回来,未检查"));
            return new SiteProbeResult(steps);
        }

        // ── 3. HTTP 响应 ──
        var (httpStep, html, finalUrl) = await TryHttpGetAsync(normalized, ct).ConfigureAwait(false);
        steps.Add(httpStep);

        // ── 4. 登录页特征 ──
        if (html is null)
        {
            steps.Add(new SiteProbeStep("登录页特征", SiteProbeStatus.Skip, "页面内容取不回来,未检查"));
        }
        else
        {
            steps.Add(InspectLoginMarkup(html));
        }

        // 最终落地地址与配置不一致时提醒(常见于 http→https、根路径→/login 的重定向)
        if (finalUrl is not null
            && !string.Equals(finalUrl.TrimEnd('/'), normalized.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            steps.Add(new SiteProbeStep("最终地址", SiteProbeStatus.Warn,
                $"配置的地址会跳转到 {finalUrl} —— 建议直接填最终地址,"
                + "否则登录后判定「是否已登录」的路径匹配会落在别的页面上"));
        }

        return new SiteProbeResult(steps);
    }

    private static async Task<SiteProbeStep> TryTcpAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            // ConnectAsync(host, port, ct) 返回 ValueTask,Task.WhenAny 只吃 Task
            var connect = client.ConnectAsync(host, port, ct).AsTask();
            var done = await Task.WhenAny(connect, Task.Delay(StepTimeout, ct)).ConfigureAwait(false);
            if (done != connect)
            {
                return new SiteProbeStep("TCP 端口", SiteProbeStatus.Fail,
                    $"{host}:{port} 连接超时（{StepTimeout.TotalSeconds:F0}s）——设备离线、地址写错或被防火墙拦");
            }

            await connect.ConfigureAwait(false);   // 把异常取出来,否则会被当成已完成
            return new SiteProbeStep("TCP 端口", SiteProbeStatus.Pass, $"{host}:{port} 可连接");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SiteProbeStep("TCP 端口", SiteProbeStatus.Fail,
                $"{host}:{port} 连不上（{FirstLine(ex)}）");
        }
    }

    private static async Task<(SiteProbeStep Step, string? Html, string? FinalUrl)> TryHttpGetAsync(
        string url, CancellationToken ct)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                // ★ 关键:不走系统代理,否则内网地址会因本机 127.0.0.1:10808 代理而一律失败
                UseProxy = false,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                ConnectTimeout = StepTimeout,
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            };
            using var http = new HttpClient(handler) { Timeout = StepTimeout };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(StepTimeout);

            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token)
                                      .ConfigureAwait(false);

            var code = (int)resp.StatusCode;
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString();
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "(未知)";

            string? html = null;
            if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                try { html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false); }
                catch { /* 内容读失败不影响状态码结论 */ }
            }

            var step = code switch
            {
                >= 200 and < 400 => new SiteProbeStep("HTTP 响应", SiteProbeStatus.Pass,
                                        $"HTTP {code}，{contentType}" + (html is null ? "" : $"，{html.Length} 字符")),

                // 401/403:站点活着但拦住了 —— 多半是地址填到了需要登录/授权的资源
                401 or 403 => new SiteProbeStep("HTTP 响应", SiteProbeStatus.Warn,
                                        $"HTTP {code}（站点在线但拒绝访问）——确认地址填的是登录页"),

                404 => new SiteProbeStep("HTTP 响应", SiteProbeStatus.Warn,
                                        "HTTP 404 ——站点在线,但该路径不存在;地址多半写错了路径部分"),

                >= 500 => new SiteProbeStep("HTTP 响应", SiteProbeStatus.Fail,
                                        $"HTTP {code} ——服务端报错,被测系统自身异常"),

                _ => new SiteProbeStep("HTTP 响应", SiteProbeStatus.Warn, $"HTTP {code}"),
            };

            return (step, html, finalUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (new SiteProbeStep("HTTP 响应", SiteProbeStatus.Fail,
                        $"请求超时（{StepTimeout.TotalSeconds:F0}s）——端口通但页面不返回,可能是服务卡死"), null, null);
        }
        catch (Exception ex)
        {
            return (new SiteProbeStep("HTTP 响应", SiteProbeStatus.Fail, FirstLine(ex)), null, null);
        }
    }

    /// <summary>
    /// 粗检"这页像不像登录页".**只做提醒,不做否决** —— SPA 的输入框由 JS 渲染,
    /// 静态 HTML 里很可能一个 input 都没有,拿它判失败会把正常站点判死.
    /// </summary>
    public static SiteProbeStep InspectLoginMarkup(string html)
    {
        bool hasPassword = html.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase)
                        || html.Contains("type=password", StringComparison.OrdinalIgnoreCase)
                        || html.Contains("el-input", StringComparison.OrdinalIgnoreCase);
        bool hasInput = html.Contains("<input", StringComparison.OrdinalIgnoreCase);
        bool hasLoginWord = html.Contains("login", StringComparison.OrdinalIgnoreCase);

        if (hasPassword)
        {
            return new SiteProbeStep("登录页特征", SiteProbeStatus.Pass,
                "页面含密码输入框特征,像登录页");
        }
        if (hasInput || hasLoginWord)
        {
            return new SiteProbeStep("登录页特征", SiteProbeStatus.Warn,
                "页面里没看到密码框(可能是前端框架动态渲染).只要地址是登录页就不用管;"
                + "若登录总失败,先确认地址不是首页/门户页");
        }
        return new SiteProbeStep("登录页特征", SiteProbeStatus.Warn,
            "静态 HTML 里没有表单特征(单页应用常见).真正能否登录以下面「登录验证」为准");
    }

    private static string FirstLine(Exception ex)
    {
        var msg = ex.GetBaseException().Message ?? ex.GetType().Name;
        var nl = msg.IndexOfAny(new[] { '\r', '\n' });
        return nl > 0 ? msg[..nl] : msg;
    }
}
