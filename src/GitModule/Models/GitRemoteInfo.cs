using System;

namespace GitModule.Models;

/// <summary>远程仓库配置。URL 可能含内联凭据（user:token@host），展示与日志中都必须脱敏。</summary>
public sealed record GitRemoteInfo(string Name, string Url, string? PushUrl, string FetchRefspec)
{
    /// <summary>脱敏后的 URL：隐藏 userinfo 部分，仅保留协议/主机/路径。</summary>
    public string DisplayUrl
    {
        get
        {
            var raw = string.IsNullOrEmpty(PushUrl) ? Url : PushUrl;
            return GitRemoteInfo.Sanitize(raw);
        }
    }

    /// <summary>移除 URL 中的 user:password@ 部分，防止凭据进入界面或日志。</summary>
    public static string Sanitize(string? url)
    {
        if (string.IsNullOrEmpty(url)) return string.Empty;

        // 只处理 scheme://userinfo@host 形式；file:// 和本地路径原样返回。
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return url;

        var at = url.IndexOf('@');
        var slash = url.IndexOf('/', schemeEnd + 3);
        if (at < 0 || (slash >= 0 && at > slash)) return url;

        return url.Substring(0, schemeEnd + 3) + "***@" + url.Substring(at + 1);
    }
}
