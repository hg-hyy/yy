using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 待测站点配置的必填校验与连通性判读（2026-11-18）。
///
/// <para><b>为什么要测</b>：这组判据决定「能不能保存配置」和「能不能开始跑」，
/// 而它踩过的两个坑都不是崩溃、是**静默错误**：
/// 口令留空能保存成功（跑一轮 9 分钟才失败）、给 <c>192.168.18.136/login</c>
/// 自动补 scheme 会把「地址写错」变成一条 SSL 报错。判据是纯函数，正好钉住。</para>
/// </summary>
public class SiteConfigValidationTests
{
    // ── 必填校验 ────────────────────────────────────────────────────────

    [Fact]
    public void 三项齐备且地址合法时没有Error()
    {
        var issues = SiteConfigValidator.Validate(
            "https://192.168.18.136/login", "administrator", "ra@210619dp");

        Assert.DoesNotContain(issues, i => i.Level == SiteConfigIssueLevel.Error);
        Assert.True(SiteConfigValidator.IsRunnable(
            "https://192.168.18.136/login", "administrator", "ra@210619dp"));
    }

    [Fact]
    public void 空口令必须报Error_留空不等于跳过登录()
    {
        // 口令默认值已清空（凭据卫生 P0），所以"留空"是最常见的漏填。
        // 旧行为能保存成功，然后每条用例都在未登录页面上失败。
        var issues = SiteConfigValidator.Validate("https://a.example/login", "admin", "");

        var pwd = Assert.Single(issues, i => i.Field == "密码");
        Assert.Equal(SiteConfigIssueLevel.Error, pwd.Level);
        Assert.False(SiteConfigValidator.IsRunnable("https://a.example/login", "admin", ""));
    }

    [Fact]
    public void 缺用户名与缺地址一次性全部报出()
    {
        // "一次报一个"会让用户改四遍才配好，所以必须一次说全
        var issues = SiteConfigValidator.Validate("", "", "");
        var fields = issues.Where(i => i.Level == SiteConfigIssueLevel.Error).Select(i => i.Field).ToList();

        Assert.Contains("测试环境地址", fields);
        Assert.Contains("用户名", fields);
        Assert.Contains("密码", fields);
    }

    [Theory]
    [InlineData("192.168.18.136/login")]     // 没有 scheme：不猜，直接说清楚
    [InlineData("ftp://192.168.18.136/login")] // 不支持的协议
    [InlineData("https://")]                  // 没有主机
    public void 非法地址都报Error(string url)
    {
        Assert.False(SiteConfigValidator.TryNormalizeUrl(url, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void 规范化去掉尾斜杠与空白_但保住路径()
    {
        // 用户常从地址栏连同尾部斜杠一起复制；尾斜杠会让"最终地址"比对与
        // 登录后的路径匹配出现假的"跳转了"提醒
        Assert.True(SiteConfigValidator.TryNormalizeUrl("  https://192.168.18.136/login/  ", out var u, out _));
        Assert.Equal("https://192.168.18.136/login", u);

        Assert.True(SiteConfigValidator.TryNormalizeUrl("https://192.168.18.136/", out var root, out _));
        Assert.Equal("https://192.168.18.136", root);
    }

    [Fact]
    public void Describe把缺失项拼成可读文本()
    {
        var issues = SiteConfigValidator.Validate("", "", "");
        var text = SiteConfigValidator.Describe(issues);

        Assert.Contains("必须填写或修正", text);
        Assert.Contains("测试环境地址", text);
        Assert.Contains("密码", text);

        Assert.Equal("配置完整.", SiteConfigValidator.Describe(
            SiteConfigValidator.Validate("https://a/login", "u", "p")));
    }

    // ── 连通性判读 ──────────────────────────────────────────────────────

    [Fact]
    public void 有Fail的整体判不通_只有Warn仍算可用()
    {
        var hasFail = new SiteProbeResult(new[]
        {
            new SiteProbeStep("TCP 端口", SiteProbeStatus.Pass, "可连接"),
            new SiteProbeStep("HTTP 响应", SiteProbeStatus.Fail, "HTTP 502"),
        });
        Assert.False(hasFail.Ok);
        Assert.Contains("✗", hasFail.Headline);

        var onlyWarn = new SiteProbeResult(new[]
        {
            new SiteProbeStep("TCP 端口", SiteProbeStatus.Pass, "可连接"),
            new SiteProbeStep("登录页特征", SiteProbeStatus.Warn, "没看到密码框"),
        });
        Assert.True(onlyWarn.Ok);
        Assert.True(onlyWarn.HasWarning);
        Assert.Contains("△", onlyWarn.Headline);
    }

    [Fact]
    public void 全Pass时报连通_全部Skip时不谎报连通()
    {
        var pass = new SiteProbeResult(new[] { new SiteProbeStep("TCP 端口", SiteProbeStatus.Pass, "ok") });
        Assert.Contains("✓ 连通", pass.Headline);

        var skip = new SiteProbeResult(new[] { new SiteProbeStep("登录验证", SiteProbeStatus.Skip, "浏览器未启动") });
        Assert.True(skip.Ok);                       // 没验成 ≠ 不通
        Assert.DoesNotContain("✓ 连通", skip.Headline);
        Assert.Contains("跳过", skip.Headline);
    }

    [Theory]
    [InlineData("<input type=\"password\" name=\"p\">", SiteProbeStatus.Pass)]
    [InlineData("<div class=\"el-input__inner\"></div>", SiteProbeStatus.Pass)]
    [InlineData("<input name=\"user\">", SiteProbeStatus.Warn)]
    [InlineData("<div id=\"app\"></div>", SiteProbeStatus.Warn)]   // SPA 空壳：只提醒，不否决
    public void 登录页特征粗检_只提醒不否决(string html, SiteProbeStatus expected)
    {
        // SPA 的输入框由 JS 渲染，静态 HTML 里一个 input 都没有是常态；
        // 拿它判失败会把正常站点判死，所以最多 Warn
        var step = SiteConnectivityProbe.InspectLoginMarkup(html);
        Assert.Equal(expected, step.Status);
    }

    /// <summary>
    /// 活体探测：只在显式给了 <c>SUT_LIVE_URL</c> 时跑，否则直接返回（保证离线门禁不依赖设备）。
    ///
    /// <para><b>为什么留着它</b>：这段代码最容易错的地方不是逻辑，是**环境**——
    /// 本机系统代理会让默认 HttpClient 把"设备在线"判成"站点不可达"。这类问题
    /// 纯单测永远发现不了，必须真打一次。换站点/换机器时设一下变量即可复验：</para>
    /// <code>set SUT_LIVE_URL=https://192.168.18.136/login &amp;&amp; Test.exe -class StudioTest.SiteConfigValidationTests</code>
    /// </summary>
    [Fact]
    public async Task 活体探测_真实站点()
    {
        var url = Environment.GetEnvironmentVariable("SUT_LIVE_URL");
        if (string.IsNullOrWhiteSpace(url)) return;

        var result = await SiteConnectivityProbe.ProbeAsync(url, TestContext.Current.CancellationToken);

        Assert.True(result.Ok, "探测不通：" + Environment.NewLine + result.ToDisplayText());
        Assert.Contains(result.Steps,
            s => s.Name == "TCP 端口" && s.Status == SiteProbeStatus.Pass);
        Assert.Contains(result.Steps,
            s => s.Name == "HTTP 响应" && s.Status == SiteProbeStatus.Pass);
    }

    /// <summary>
    /// 活体登录验证：需要 <c>SUT_LIVE_URL</c> + <c>SUT_LIVE_USER</c> + <c>SUT_LIVE_PASS</c>
    /// 且 CDP 9222 上有浏览器在跑。三者缺一就直接返回，离线门禁不受影响。
    ///
    /// <para><b>为什么要真跑一次</b>：这段代码的风险都不在逻辑里 ——
    /// 「Dispose 会不会把产品浏览器一起关掉」「语言没对齐时表单能不能找到」
    /// 「登录成功判据覆盖不覆盖这套系统」全都只有真机才暴露。</para>
    /// </summary>
    [Fact]
    public async Task 活体登录验证_真实站点()
    {
        var url = Environment.GetEnvironmentVariable("SUT_LIVE_URL");
        var user = Environment.GetEnvironmentVariable("SUT_LIVE_USER");
        var pass = Environment.GetEnvironmentVariable("SUT_LIVE_PASS");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            return;

        var prev = Core.Models.SiteProfile.Current;
        try
        {
            // 选择器一律与语言无关：同一套 SUT 在 moli 上渲染英文、真 Chromium 上渲染中文，
            // 按文案写选择器会在换引擎时 0 命中且不报错
            Core.Models.SiteProfile.Current = new Core.Models.SiteProfile
            {
                LoginUrl = url,
                UserSelector = "input.el-input__inner",
                PasswordSelector = "input[type='password']",
                LoginButtonSelector = "button.login-button",
                Language = "zh-CN",
            };

            // 端口可覆盖：验证时常用一个全新 profile 的浏览器（干净登录态），
            // 免得被测浏览器里残留的登录态把"真提交"这条路径绕过去
            var port = int.TryParse(Environment.GetEnvironmentVariable("SUT_LIVE_CDP_PORT"), out var p)
                ? p : 9222;

            var step = await Agent.Services.SiteLoginProbe.TryAsync(
                port, url, user, pass, null, TestContext.Current.CancellationToken,
                // 测试里关掉冷却：失败重跑是常态，而冷却本身会拦住重跑
                TimeSpan.Zero);

            // Skip 也算通过：浏览器没开时"没验成"不等于"验失败"，
            // 把 Skip 判红会逼着人去关掉这条测试，反而失去保护
            Assert.True(step.Status is SiteProbeStatus.Pass or SiteProbeStatus.Skip,
                $"登录验证既没通过也没跳过（{step.Status}）：{step.Detail}");
        }
        finally
        {
            Core.Models.SiteProfile.Current = prev;
        }
    }
}
