using FluentAssertions;
using System;
using System.IO;
using Tools.Services;

namespace StudioTest.DeployModuleTests;

/// <summary>
/// 远程升级安全相关的基础测试：路径归一化 / shell 转义 / 缓存命名 / SSH 主机密钥固定。
/// </summary>
public class DeploySecurityTests
{
    #region RemotePathHelper

    [Fact]
    public void Normalize_ShouldAcceptPastedPathWithQuotesAndBackslashes()
    {
        RemotePathHelper.Normalize("  \"05产品\\自主产品\\基础产品\\物联网开发平台\"  ")
            .Should().Be("/05产品/自主产品/基础产品/物联网开发平台");
    }

    [Fact]
    public void Normalize_ShouldCollapseDuplicateSeparators()
    {
        RemotePathHelper.Normalize("///home//install///").Should().Be("/home/install");
    }

    [Fact]
    public void Normalize_ShouldKeepRoot()
    {
        RemotePathHelper.Normalize("/").Should().Be("/");
        RemotePathHelper.Normalize("///").Should().Be("/");
    }

    [Fact]
    public void Normalize_ShouldRejectParentTraversal()
    {
        Action action = () => RemotePathHelper.Normalize("/home/../../etc");

        action.Should().Throw<ArgumentException>().WithMessage("*..*");
    }

    [Fact]
    public void Normalize_ShouldRejectNewLines()
    {
        Action action = () => RemotePathHelper.Normalize("/home/install\nrm -rf /");

        action.Should().Throw<ArgumentException>().WithMessage("*换行*");
    }

    [Fact]
    public void GetParent_ShouldReturnParentOrRoot()
    {
        RemotePathHelper.GetParent("/a/b/c").Should().Be("/a/b");
        RemotePathHelper.GetParent("/a").Should().Be("/");
        RemotePathHelper.GetParent("/").Should().Be("/");
    }

    [Fact]
    public void ShellQuote_ShouldEscapeSingleQuotes()
    {
        RemotePathHelper.ShellQuote("/tmp/a'b").Should().Be("'/tmp/a'\\''b'");
    }

    [Fact]
    public void ShellQuoteToken_ShouldNotNormalizeScriptName()
    {
        // 回归：脚本名如果被当成绝对路径处理，会变成 '/install.sh'，远端根本找不到
        RemotePathHelper.ShellQuoteToken("install.sh").Should().Be("'install.sh'");
    }

    [Theory]
    [InlineData("pkg.tar.xz", true)]
    [InlineData("pkg.TAR.GZ", true)]
    [InlineData("install.env", true)]
    [InlineData("richisland_up.sh", true)]
    [InlineData("readme.txt", false)]
    [InlineData(".hidden.tar.xz", false)]
    public void IsInstallerCandidate_ShouldMatchUpgradeArtifacts(string fileName, bool expected)
    {
        RemotePathHelper.IsInstallerCandidate(fileName).Should().Be(expected);
    }

    [Fact]
    public void GetCacheFileName_ShouldAvoidSameNameCollision()
    {
        string first = RemotePathHelper.GetCacheFileName("/platform/v1/pkg.tar.xz");
        string second = RemotePathHelper.GetCacheFileName("/platform/v2/pkg.tar.xz");

        first.Should().NotBe(second);
        first.Should().EndWith("_pkg.tar.xz");
        second.Should().EndWith("_pkg.tar.xz");
        first.Should().NotContain("/");
        second.Should().NotContain("/");
    }

    #endregion

    #region SshKnownHostsStore

    [Fact]
    public void DefaultStorePathShouldLiveUnderDataRoot()
    {
        // ★ 2026-12-04：产品已迁到统一数据根（DataRoot.Resolve()，默认
        //   %USERPROFILE%\TestStudio，可被 --data-root / TESTSTUDIO_DATA_ROOT / portable.txt 改）。
        //   旧断言写死 BaseDirectory\TestStudio 是数据根迁移前的口径，已不适用。
        string expectedRoot = Core.Services.DataRoot.Resolve();

        SshKnownHostsStore.DataDirectory.Should().Be(expectedRoot);
        SshKnownHostsStore.DefaultFilePath.Should().Be(Path.Combine(expectedRoot, "ssh-known-hosts.json"));

        // 旧版位置只在迁移 / 运行目录不可写时兜底
        SshKnownHostsStore.LegacyFilePath.Should().EndWith(Path.Combine("TestStudio", "ssh-known-hosts.json"));
        SshKnownHostsStore.LegacyFilePath.Should().NotBe(SshKnownHostsStore.DefaultFilePath);
    }

    [Fact]
    public void Verify_FirstSeenShouldRecordFingerprint()
    {
        using var store = TempStore.Create();

        var result = SshKnownHostsStore.Verify("root@host:22", "AbCdEf1234567890+/", storePath: store.Path);

        result.Decision.Should().Be(SshHostKeyDecision.FirstSeen);
        SshKnownHostsStore.GetRecorded("root@host:22", store.Path).Should().NotBeNull();
    }

    [Fact]
    public void Verify_SameFingerprintShouldMatch()
    {
        using var store = TempStore.Create();

        SshKnownHostsStore.Verify("root@host:22", "AbCdEf1234567890+/", storePath: store.Path)
            .Decision.Should().Be(SshHostKeyDecision.FirstSeen);

        SshKnownHostsStore.Verify("root@host:22", "AbCdEf1234567890+/", storePath: store.Path)
            .Decision.Should().Be(SshHostKeyDecision.Matched);
    }

    [Fact]
    public void Verify_ChangedFingerprintShouldBeRejected()
    {
        using var store = TempStore.Create();

        SshKnownHostsStore.Verify("root@host:22", "AbCdEf1234567890+/", storePath: store.Path)
            .Decision.Should().Be(SshHostKeyDecision.FirstSeen);

        var result = SshKnownHostsStore.Verify("root@host:22", "DifferentKey123456+/", storePath: store.Path);

        result.Decision.Should().Be(SshHostKeyDecision.Mismatch);
        result.KnownFingerprint.Should().NotBeNull();
    }

    [Fact]
    public void Verify_PinnedFingerprintShouldBeAuthoritative()
    {
        using var store = TempStore.Create();

        // 显式配置指纹：首次连接直接 Matched，且不应写入 TOFU 库
        var match = SshKnownHostsStore.Verify(
            "root@host:22",
            "AbCdEf1234567890+/",
            pinnedFingerprint: "SHA256:AbCdEf1234567890+/==",
            storePath: store.Path);

        match.Decision.Should().Be(SshHostKeyDecision.Matched);
        SshKnownHostsStore.GetRecorded("root@host:22", store.Path).Should().BeNull();

        var mismatch = SshKnownHostsStore.Verify(
            "root@host:22",
            "DifferentKey123456+/",
            pinnedFingerprint: "SHA256:AbCdEf1234567890+/",
            storePath: store.Path);

        mismatch.Decision.Should().Be(SshHostKeyDecision.Mismatch);
    }

    [Fact]
    public void Verify_PinnedMd5FingerprintShouldMatch()
    {
        using var store = TempStore.Create();

        string md5 = "AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99";

        var result = SshKnownHostsStore.Verify(
            "root@host:22",
            "SomeShaValue+/==",
            pinnedFingerprint: "MD5:" + md5.ToLowerInvariant(),
            storePath: store.Path,
            actualMd5: md5);

        result.Decision.Should().Be(SshHostKeyDecision.Matched);
    }

    private sealed class TempStore : IDisposable
    {
        public string Path { get; }

        private TempStore(string path) => Path = path;

        public static TempStore Create()
        {
            string dir = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "TestStudioTests", Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(dir);
            return new TempStore(System.IO.Path.Combine(dir, "known-hosts.json"));
        }

        public void Dispose()
        {
            try
            {
                string? dir = System.IO.Path.GetDirectoryName(Path);
                if (dir != null && Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // 临时目录清理失败不影响测试结论
            }
        }
    }

    #endregion
}
