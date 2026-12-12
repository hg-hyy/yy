using System;
using System.Security;
using GitModule.Models;

namespace GitModule.Infrastructure;

/// <summary>
/// 远程操作的凭据提供者。凭据只在内存中传递：
/// 不写日志、不落盘、不进配置文件。实现方（对话框）负责交互与取消。
/// 返回 null 表示用户取消或未提供凭据——上层据此中止操作，而不是无限重试。
/// </summary>
public interface IGitCredentialProvider
{
    GitCredential? GetCredential(string url, string? usernameFromUrl);
}

/// <summary>用户名 + 密码/令牌（SecureString）。ToString 不输出密码。</summary>
public sealed record GitCredential(string Username, SecureString Password);

/// <summary>
/// 不弹任何交互的凭据提供者：用于未配置 UI 的场景（测试、无界面调用）。
/// 永远返回 null，远程操作会以明确的"未提供凭据"失败，而不是挂住。
/// </summary>
public sealed class NullGitCredentialProvider : IGitCredentialProvider
{
    public GitCredential? GetCredential(string url, string? usernameFromUrl) => null;
}

/// <summary>用回调提供凭据（测试与编程式场景）。</summary>
public sealed class DelegateGitCredentialProvider : IGitCredentialProvider
{
    private readonly Func<string, string?, GitCredential?> _provider;

    public DelegateGitCredentialProvider(Func<string, string?, GitCredential?> provider) => _provider = provider;

    public GitCredential? GetCredential(string url, string? usernameFromUrl) => _provider(url, usernameFromUrl);
}
