using Core.Models;
using Core.Services;
using Agent.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 深度检测的判读（2026-11-18）。
///
/// <para><b>为什么要测</b>：这里的两个判据都是"错了也不会报错"的那种 ——
/// 菜单 0 项若被当成 Pass，用户会以为配置没问题，然后 55 条用例全部失败在
/// "在导航地图中找不到菜单"；样例菜单若挑到目录项，试跳必然失败却会报成
/// "跳不过去"，把一个正常的站点判成有问题。</para>
/// </summary>
public class SiteDeepProbeTests
{
    private static MenuItem M(string name, string resourceType, string? all = null) => new()
    {
        MenuName = name,
        MenuNameAll = all ?? "设备管理→" + name,
        ResourceType = resourceType,
    };

    [Fact]
    public void 菜单为空必须判Fail_不能当通过()
    {
        // 0 项 ⇒ 每条用例第一步都失败；判 Pass 会把配置问题伪装成"配置没问题"
        var step = SiteDeepProbe.JudgeMenus(new List<MenuItem>(), "未能探测到系统菜单结构");

        Assert.Equal(SiteProbeStatus.Fail, step.Status);
        Assert.Contains("quick_navigate", step.Detail);
    }

    [Fact]
    public void 扫到菜单时报数量与样例()
    {
        var menus = new List<MenuItem>
        {
            M("系统概览", "2"),
            M("设备配置", "2"),
            M("报警记录", "2"),
            M("设备管理", "3"),
        };

        var step = SiteDeepProbe.JudgeMenus(menus, null);

        Assert.Equal(SiteProbeStatus.Pass, step.Status);
        Assert.Contains("4 项", step.Detail);
        Assert.Contains("页面 3", step.Detail);
        Assert.Contains("目录 1", step.Detail);
        Assert.Contains("系统概览", step.Detail);      // 样例里必须有可读的菜单名
    }

    [Fact]
    public void 只有目录也算扫到了_但如实报页面0()
    {
        var menus = new List<MenuItem> { M("设备管理", "3"), M("系统管理", "3") };
        var step = SiteDeepProbe.JudgeMenus(menus, null);

        Assert.Equal(SiteProbeStatus.Pass, step.Status);
        Assert.Contains("页面 0", step.Detail);
    }

    [Fact]
    public void 样例菜单优先挑叶子页面而不是目录()
    {
        // 目录点开只是展开，用目录做试跳会把正常站点判成"跳不过去"
        var menus = new List<MenuItem>
        {
            M("设备管理", "3"),
            M("系统概览", "2"),
            M("用户管理", "2"),
        };

        var picked = SiteDeepProbe.PickSampleMenu(menus);

        Assert.NotNull(picked);
        Assert.Equal("系统概览", picked!.MenuName);
    }

    [Fact]
    public void 没有叶子页面时回退到任意带路径的菜单()
    {
        var menus = new List<MenuItem> { M("设备管理", "3") };

        var picked = SiteDeepProbe.PickSampleMenu(menus);

        Assert.NotNull(picked);
        Assert.Equal("设备管理→设备管理", picked!.MenuNameAll);
    }

    [Fact]
    public void 全都缺完整路径时返回空_没样例可跳就不跳()
    {
        // 硬用 MenuName 拼一个不存在的路径去跳，只会得到一条假的"跳不过去"
        var menus = new List<MenuItem>
        {
            new() { MenuName = "x", MenuNameAll = "", ResourceType = "3" },
        };

        Assert.Null(SiteDeepProbe.PickSampleMenu(menus));
    }

    /// <summary>
    /// 活体深度检测：<c>SUT_LIVE_URL</c> + <c>SUT_LIVE_USER</c> + <c>SUT_LIVE_PASS</c>
    /// + CDP 上有浏览器（端口可用 <c>SUT_LIVE_CDP_PORT</c> 覆盖），缺一直接返回。
    ///
    /// <para><b>为什么必须真跑</b>：这一段的风险全在"产品能力的实际行为"上 ——
    /// 菜单扫描能不能在时限内扫出东西、样例菜单跳不跳得到、跳完页面停在哪，
    /// 纯单测一条都覆盖不到。</para>
    /// </summary>
    [Fact]
    public async Task 活体深度检测_真实站点()
    {
        var url = Environment.GetEnvironmentVariable("SUT_LIVE_URL");
        var user = Environment.GetEnvironmentVariable("SUT_LIVE_USER");
        var pass = Environment.GetEnvironmentVariable("SUT_LIVE_PASS");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
            return;

        var port = int.TryParse(Environment.GetEnvironmentVariable("SUT_LIVE_CDP_PORT"), out var p) ? p : 9222;

        var prev = Core.Models.SiteProfile.Current;
        try
        {
            Core.Models.SiteProfile.Current = new Core.Models.SiteProfile
            {
                LoginUrl = url,
                UserSelector = "input.el-input__inner",
                PasswordSelector = "input[type='password']",
                LoginButtonSelector = "button.login-button",
                Language = "zh-CN",
            };

            var result = await SiteDeepProbe.ProbeAsync(
                port, url, user, pass, null, TestContext.Current.CancellationToken,
                TimeSpan.Zero);   // 测试里关冷却，否则上一次失败会拦住这一次

            // 成功时也留一份逐步明细：将来断言变红时，这段能直接看出是哪一步退化的
            Console.WriteLine("深度检测结果：" + Environment.NewLine + result.ToDisplayText());

            // 浏览器没开时只会有 Skip：那不是失败，直接放行（不逼人去关掉这条测试）
            var login = result.Steps.First(s => s.Name == "登录验证");
            if (login.Status == SiteProbeStatus.Skip) return;

            var menu = result.Steps.First(s => s.Name == "菜单扫描");
            Assert.True(menu.Status == SiteProbeStatus.Pass,
                "菜单扫描未通过：" + Environment.NewLine + result.ToDisplayText());
            Assert.Contains("项", menu.Detail);          // 必须有真实数量，不能只说"成功"

            // 样例跳转才是 quick_navigate 的真实检验：菜单"在列表里"和"点得过去"是两件事。
            // Warn（扫得到但跳不过去）必须让这条测试红，否则整批用例第一步会全失败而没人发现。
            var nav = result.Steps.First(s => s.Name == "样例跳转");
            Assert.True(nav.Status == SiteProbeStatus.Pass,
                "样例跳转未通过：" + Environment.NewLine + result.ToDisplayText());
        }
        finally
        {
            Core.Models.SiteProfile.Current = prev;
        }
    }
}
