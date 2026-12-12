using System.Security.Cryptography;
using System.Text;

namespace Core.Models;

/// <summary>
/// **历史默认口令清理**(2026-11-18,凭据卫生 P0).
///
/// <para><b>它解决的具体问题</b>:旧版本把真实凭据写成了字段默认值(主机口令,部署口令,
/// 待测站点口令,企业微信 Secret/Token/AESKey,默认流程节点口令).后果有三层:
/// ① 新建对象时自动带出一个真实口令("添加主机"弹窗里已经填好了别人的密码);
/// ② 这些值在 git 历史里,改代码不等于泄露消除 —— 对应口令必须轮换;
/// ③ 已经落盘的 <c>Toolconfig.json</c> 里还留着它们,用户升级后照样在用.</para>
///
/// <para><b>为什么这里只存指纹不存值</b>:清理凭据的代码自己变成凭据泄露源是最糟的一种蠢.
/// 比对用 SHA-256 前 16 位十六进制即可——它的作用是"判断这个字段是不是当年那个默认值",
/// 不需要还原.</para>
///
/// <para><b>为什么按"值"而不是按"字段"清理</b>:用户很可能自己改过其中几项.
/// 只清"仍然是旧默认值"的那几项,用户真正填过的口令一律不动.</para>
/// </summary>
public static class LegacyCredentialDefaults
{
    /// <summary>旧版本硬编码默认值的 SHA-256 前 16 位(只用于识别,无法还原原值).</summary>
    private static readonly HashSet<string> KnownHashes = new(StringComparer.Ordinal)
    {
        "e134a4e2e7b6af54",   // 主机默认口令
        "8d969eef6ecad3c2",   // 部署默认口令 / 默认流程节点口令
        "ebe80d10dd6feab4",   // 部署数据库口令
        "19ee5576885c1fcb",   // 待测站点默认口令
        "705040ea9a07790c",   // 企业微信 Secret
        "0e1628f9614f2b7c",   // 企业微信 AccessToken
        "cff4079b6fe6fbed",   // 企业微信回调 Token
        "cca90cf26fdb603d",   // 企业微信回调 EncodingAESKey
    };

    /// <summary>这个值是否就是旧版本硬编码的默认值.</summary>
    public static bool IsLegacyDefault(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()))).ToLowerInvariant();
            return KnownHashes.Contains(hash[..16]);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>指纹是否在名单里（暴露它是为了让测试能在**不写明文**的前提下验证名单本身）。</summary>
    public static bool IsLegacyHash(string? hash16)
        => !string.IsNullOrWhiteSpace(hash16) && KnownHashes.Contains(hash16.Trim().ToLowerInvariant());

    /// <summary>名单条数（测试用来确认表没被清空）。</summary>
    public static int KnownCount => KnownHashes.Count;

    /// <summary>SHA-256 前 16 位十六进制（与名单同口径）。</summary>
    internal static string HashOf(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim()))).ToLowerInvariant()[..16];

    /// <summary>
    /// 把配置里"仍然是旧默认值"的凭据清空.返回被清掉的字段数(0 = 干净,不会触发落盘).
    /// </summary>
    public static int Scrub(ConfigModel? config, Func<string?, bool>? isLegacy = null)
    {
        if (config is null) return 0;

        var match = isLegacy ?? IsLegacyDefault;
        int cleared = 0;

        if (config.HostTargets is { Count: > 0 } hosts)
        {
            foreach (var host in hosts)
            {
                if (match(host.Password)) { host.Password = ""; cleared++; }
                if (match(host.PrivateKeyPassphrase)) { host.PrivateKeyPassphrase = ""; cleared++; }
            }
        }

        if (config.DeployConfig is { } deploy)
        {
            if (match(deploy.Password)) { deploy.Password = ""; cleared++; }
            if (match(deploy.DbPassword)) { deploy.DbPassword = ""; cleared++; }
        }

        if (config.UserConfig is { } user)
        {
            if (match(user.Password)) { user.Password = ""; cleared++; }
        }

        if (config.WeComConfig is { } wecom)
        {
            if (match(wecom.WeComSecret)) { wecom.WeComSecret = ""; cleared++; }
            if (match(wecom.WeComAccessToken)) { wecom.WeComAccessToken = ""; cleared++; }
            if (match(wecom.CallbackToken)) { wecom.CallbackToken = ""; cleared++; }
            if (match(wecom.CallbackEncodingAesKey)) { wecom.CallbackEncodingAesKey = ""; cleared++; }
        }

        return cleared;
    }
}
