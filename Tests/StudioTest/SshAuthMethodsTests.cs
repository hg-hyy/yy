using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// SSH 认证装配（2026-11-17 加私钥/免密登录）.
///
/// <para>改之前只有 <c>PasswordAuthenticationMethod</c>，配好免密的主机连不上；
/// 而 <see cref="HostTarget.Password"/> 还带个硬编码默认值，失败时看起来像"密码错了"，
/// 真正原因（根本没用私钥）无处可见。</para>
///
/// <para>这里钉三件事：显式私钥优先、只写文件名去 ~/.ssh 找、坏私钥要回退而不是整体崩。</para>
/// </summary>
public class SshAuthMethodsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ts_ssh_" + Guid.NewGuid().ToString("N")[..8]);

    public SshAuthMethodsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string TouchKey(string name, string content = "-----BEGIN OPENSSH PRIVATE KEY-----\nnot-a-real-key\n-----END OPENSSH PRIVATE KEY-----")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static HostTarget Host(string? keyPath = null, string password = "")
        => new() { Ip = "10.1.1.5", User = "root", Password = password, PrivateKeyPath = keyPath ?? "" };

    [Fact]
    public void ExplicitKeyPath_Wins()
    {
        string key = TouchKey("my_key");

        SshAuthMethods.ResolveKeyPath(Host(key), _dir).Should().Be(key);
        SshAuthMethods.DescribeAuth(Host(key), _dir).Should().Contain("（指定）");
    }

    [Fact]
    public void BareFileName_IsResolvedUnderSshDirectory()
    {
        TouchKey("id_rsa");

        var resolved = SshAuthMethods.ResolveKeyPath(Host("id_rsa"), _dir);

        resolved.Should().Be(Path.Combine(_dir, "id_rsa"), "只写文件名时要去 .ssh 目录找，不能当成相对 cwd");
    }

    [Fact]
    public void AutoDiscovery_PrefersEd25519()
    {
        TouchKey("id_rsa");
        TouchKey("id_ed25519");

        SshAuthMethods.ResolveKeyPath(Host(), _dir)
            .Should().Be(Path.Combine(_dir, "id_ed25519"), "新的、更安全的密钥优先");
    }

    [Fact]
    public void AutoDiscovery_SaysItIsPasswordless()
    {
        TouchKey("id_ed25519");

        SshAuthMethods.DescribeAuth(Host(), _dir).Should().Contain("自动发现，免密");
    }

    [Fact]
    public void MissingExplicitKey_FallsBackToAutoDiscovery()
    {
        TouchKey("id_rsa");

        SshAuthMethods.ResolveKeyPath(Host(@"C:\nowhere\id_ed25519"), _dir)
            .Should().Be(Path.Combine(_dir, "id_rsa"), "指定路径失效时不该直接判死，先用能找到的");
    }

    [Fact]
    public void NoKeyAndNoPassword_ThrowsActionableMessage()
    {
        var act = () => SshAuthMethods.Build(Host(), _dir);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*authorized_keys*", "错误必须给出可执行的下一步，而不是只说凭据无效");
    }

    [Fact]
    public void BrokenKey_FallsBackToPassword_InsteadOfCrashing()
    {
        TouchKey("id_ed25519");   // 内容不是合法私钥

        var methods = SshAuthMethods.Build(Host(password: "p@ss"), _dir);

        methods.Should().HaveCount(1, "私钥解析失败要回退密码，不能让整条连接链崩掉");
        methods[0].GetType().Name.Should().Be("PasswordAuthenticationMethod");
    }

    [Fact]
    public void EmptySshDirectory_IsNotAnError()
    {
        SshAuthMethods.ResolveKeyPath(Host(), Path.Combine(_dir, "nope")).Should().BeNull();
    }

    [Fact]
    public void DescribeAuth_NeverSaysWhatTheSecretIs()
    {
        TouchKey("id_ed25519");

        var text = SshAuthMethods.DescribeAuth(Host(password: "S3cret!"), _dir);

        text.Should().NotContain("S3cret!");
        text.Should().Contain("私钥", "有私钥时优先报私钥，用户才知道免密生效了");
    }
}
