using Core.Models;
using Renci.SshNet;
using System.IO;

namespace Tools.Services;

/// <summary>
/// SSH 认证方式装配：**私钥优先（免密登录），密码兜底**。
///
/// <para>此前只有 <c>PasswordAuthenticationMethod</c>：目标是配好免密的主机时，agent 仍然
/// 拿着一串（默认还是硬编码的）密码去登录，既登不上也说不清为什么。现在按这个顺序来：</para>
/// <list type="number">
///   <item><see cref="HostTarget.PrivateKeyPath"/> 指定了私钥 ⇒ 用它（可写绝对路径或纯文件名）；</item>
///   <item>没指定 ⇒ 自动发现 <c>%USERPROFILE%\.ssh</c> 下的 id_ed25519 / id_ecdsa / id_rsa / id_dsa；</item>
///   <item>私钥加载失败或不存在 ⇒ 回退 <see cref="HostTarget.Password"/>；</item>
///   <item>都没有 ⇒ 抛出**可执行**的错误（把公钥加进远端 authorized_keys，或填私钥/密码）。</item>
/// </list>
///
/// <para>两种方式会一起交给 SSH.NET，由它按顺序尝试 —— 私钥成功就根本不会碰密码。</para>
/// </summary>
public static class SshAuthMethods
{
    /// <summary>自动发现顺序：ed25519 → ecdsa → rsa → dsa（新的、更安全的优先）。</summary>
    private static readonly string[] AutoKeyNames = ["id_ed25519", "id_ecdsa", "id_rsa", "id_dsa"];

    /// <summary>默认私钥目录：%USERPROFILE%\.ssh（没有 UserProfile 时退回 HOME，兼容 git-bash 环境）。</summary>
    public static string DefaultSshDirectory
    {
        get
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile)) profile = Environment.GetEnvironmentVariable("HOME") ?? ".";
            return Path.Combine(profile, ".ssh");
        }
    }

    public static AuthenticationMethod[] Build(HostTarget host, Action<string>? log = null)
        => Build(host, DefaultSshDirectory, log);

    /// <summary>装配认证方式（<paramref name="sshDir"/> 可注入，便于测试与自定义目录）。</summary>
    public static AuthenticationMethod[] Build(HostTarget host, string sshDir, Action<string>? log = null)
    {
        var methods = new List<AuthenticationMethod>();
        string? keyPath = ResolveKeyPath(host, sshDir, log);

        if (keyPath is not null)
        {
            try
            {
                var key = string.IsNullOrEmpty(host.PrivateKeyPassphrase)
                    ? new PrivateKeyFile(keyPath)
                    : new PrivateKeyFile(keyPath, host.PrivateKeyPassphrase);

                methods.Add(new PrivateKeyAuthenticationMethod(host.User, key));
                log?.Invoke($"SSH 认证：私钥 {Path.GetFileName(keyPath)}（免密）");
            }
            catch (Exception ex)
            {
                // 常见：私钥被 passphrase 保护但没填、或格式不认识（PuTTY .ppk 需先转 OpenSSH）
                log?.Invoke($"私钥加载失败 [{keyPath}]：{ex.Message}"
                          + "（带口令的私钥请在主机配置里填 PrivateKeyPassphrase；.ppk 请先转成 OpenSSH 格式）");
            }
        }

        if (!string.IsNullOrWhiteSpace(host.Password))
        {
            methods.Add(new PasswordAuthenticationMethod(host.User, host.Password));
            if (methods.Count == 1) log?.Invoke("SSH 认证：密码");
        }

        if (methods.Count == 0)
        {
            throw new InvalidOperationException(
                $"主机 [{host.Ip}] 没有可用的 SSH 凭据。\n"
                + $"① 免密：把公钥加到远端 ~/.ssh/authorized_keys（本机自动找 {Path.Combine(sshDir, "id_ed25519")} 等）；\n"
                + "② 或在主机配置里填写私钥路径（PrivateKeyPath）/ 密码。");
        }

        return methods.ToArray();
    }

    /// <summary>解析私钥路径；返回 null = 没有可用私钥。<paramref name="host"/> 里只写文件名时去 sshDir 找。</summary>
    public static string? ResolveKeyPath(HostTarget host, string sshDir, Action<string>? log = null)
    {
        if (!string.IsNullOrWhiteSpace(host.PrivateKeyPath))
        {
            string raw = Environment.ExpandEnvironmentVariables(host.PrivateKeyPath.Trim());
            bool bareName = !raw.Contains(Path.DirectorySeparatorChar)
                            && !raw.Contains('/') && !raw.Contains(':');

            string full = bareName ? Path.Combine(sshDir, raw) : raw;
            if (File.Exists(full)) return full;

            log?.Invoke($"指定的私钥不存在：{full}（改回自动发现）");
        }

        if (!Directory.Exists(sshDir)) return null;

        foreach (var name in AutoKeyNames)
        {
            string candidate = Path.Combine(sshDir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>人读的认证方式（给主机列表用）。只报"用什么方式"，不回任何凭据本身。</summary>
    public static string DescribeAuth(HostTarget host, string? sshDir = null)
    {
        string dir = sshDir ?? DefaultSshDirectory;
        string? key = ResolveKeyPath(host, dir);

        if (key is not null)
        {
            bool explicitKey = !string.IsNullOrWhiteSpace(host.PrivateKeyPath);
            return explicitKey
                ? $"私钥 {Path.GetFileName(key)}（指定）"
                : $"私钥 {Path.GetFileName(key)}（自动发现，免密）";
        }

        if (!string.IsNullOrWhiteSpace(host.Password)) return "密码";
        return "未配置（连不上）";
    }
}
