using System;
using System.Collections.Generic;
using System.Linq;

namespace Core.Services;

/// <summary>配置项的严重程度.</summary>
public enum SiteConfigIssueLevel
{
    /// <summary>不修就跑不了,必须拦住保存.</summary>
    Error = 0,

    /// <summary>能跑,但大概率出怪现象(慢、误判),提醒即可.</summary>
    Warning = 1,
}

/// <summary>一条校验结果.带字段名便于界面定位与提示文案统一.</summary>
public sealed record SiteConfigIssue(string Field, SiteConfigIssueLevel Level, string Message)
{
    public override string ToString() => $"[{Field}] {Message}";
}

/// <summary>
/// 待测站点配置的必填/格式校验(2026-11-18).
///
/// <para><b>为什么必须前置</b>:内置默认用例(DefaultCase)不含登录步骤 —— 登录由框架
/// <c>EnsureLoginAsync</c> 统一完成,而它需要 URL/账号/口令三样都齐.三样缺任何一样,
/// 旧行为是"登录被静默跳过"或"填个空值去点登录",然后每条用例的第一步
/// <c>quick_navigate</c> 都失败在"找不到菜单"上 —— 一轮 9 分钟跑完,报告写满
/// "导航失败",而根因(没配地址/没填口令)一个字都不提.实测踩过两次.</para>
///
/// <para><b>为什么放在 Core 且是纯函数</b>:保存前(弹窗)与执行前(TestRunViewModel)
/// 必须用同一套判据,否则会出现"弹窗说没问题、执行时又拦一次"或者反过来.
/// 纯函数还能被单测钉住,不会因为改了提示文案就把判据改坏.</para>
/// </summary>
public static class SiteConfigValidator
{
    /// <summary>口令默认值已清空(凭据卫生 P0),所以"空口令"是最常见的漏填,必须当 Error.</summary>
    public static IReadOnlyList<SiteConfigIssue> Validate(string? url, string? userName, string? password)
    {
        var issues = new List<SiteConfigIssue>();

        var u = (url ?? "").Trim();
        if (u.Length == 0)
        {
            issues.Add(new SiteConfigIssue("测试环境地址", SiteConfigIssueLevel.Error,
                "未填写.例:https://192.168.18.136/login"));
        }
        else if (!TryNormalizeUrl(u, out _, out var urlError))
        {
            issues.Add(new SiteConfigIssue("测试环境地址", SiteConfigIssueLevel.Error, urlError!));
        }

        if (string.IsNullOrWhiteSpace(userName))
        {
            issues.Add(new SiteConfigIssue("用户名", SiteConfigIssueLevel.Error,
                "未填写.登录由框架统一完成,缺用户名会整轮跳过登录."));
        }

        // ★ 口令为空单独说清楚:它不是"可选项".默认值已清空,用户很容易以为留空=用默认.
        if (string.IsNullOrWhiteSpace(password))
        {
            issues.Add(new SiteConfigIssue("密码", SiteConfigIssueLevel.Error,
                "未填写.留空不会\"跳过登录\",而是登录必然失败,随后每条用例都在未登录页面上失败."));
        }

        return issues;
    }

    /// <summary>
    /// 规范化并校验地址.只接受 http/https 的绝对地址 —— **不猜 scheme**:
    /// 给 "192.168.18.136/login" 自动补 https:// 看起来贴心,实际会在 http 站点上
    /// 报一个和"地址写错"完全无关的 SSL 错误.
    /// </summary>
    public static bool TryNormalizeUrl(string? url, out string normalized, out string? error)
    {
        normalized = (url ?? "").Trim().TrimEnd('/', ' ');
        error = null;

        if (normalized.Length == 0)
        {
            error = "未填写.";
            return false;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            error = "不是完整地址.需要 http:// 或 https:// 开头,例:https://192.168.18.136/login";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            error = $"不支持的协议 \"{uri.Scheme}\".只支持 http / https.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "缺少主机名或 IP.";
            return false;
        }

        // TrimEnd('/') 会把 "https://host/" 变成 "https://host" —— 这是想要的(登录地址不会是纯根),
        // 但把 "https://host/login" 的路径保住.下面回填一次,避免 Uri 归一化把端口丢掉.
        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    /// <summary>执行前的一行判据:三者齐备且地址合法.</summary>
    public static bool IsRunnable(string? url, string? userName, string? password)
        => Validate(url, userName, password).All(i => i.Level != SiteConfigIssueLevel.Error);

    /// <summary>
    /// 把校验结果拼成一段可直接展示的文本(缺失项一次说全,不要一次报一个).
    /// </summary>
    public static string Describe(IReadOnlyList<SiteConfigIssue> issues)
    {
        if (issues.Count == 0) return "配置完整.";

        var errors = issues.Where(i => i.Level == SiteConfigIssueLevel.Error).ToList();
        var warns = issues.Where(i => i.Level == SiteConfigIssueLevel.Warning).ToList();

        var lines = new List<string>();
        if (errors.Count > 0)
        {
            lines.Add("以下项目必须填写或修正:");
            lines.AddRange(errors.Select(e => "· " + e.Field + "：" + e.Message));
        }
        if (warns.Count > 0)
        {
            lines.Add("提醒:");
            lines.AddRange(warns.Select(w => "· " + w.Field + "：" + w.Message));
        }
        return string.Join(Environment.NewLine, lines);
    }
}
