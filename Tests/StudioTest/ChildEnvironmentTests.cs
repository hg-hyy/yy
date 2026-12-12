using Agent.Sandbox;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 子进程环境白名单（2026-11-18，审计阶段三第 7 条的一部分）。
///
/// <para>要证明的是"跑模型生成的代码时，环境里没有任何凭据"：
/// 白名单机制本身正确（该传的传、不该传的不传），并且**白名单自己**不含凭据类键
/// ——后者是最容易被后人手滑补一条的地方（"这个人要 AWS_PROFILE，加上吧"）。</para>
/// </summary>
public class ChildEnvironmentTests
{
    [Fact]
    public void WhitelistItselfNeverContainsSecretKeys()
        => ChildEnvironment.AllowedKeys.Should()
            .NotContain(k => ChildEnvironment.LooksLikeSecretKey(k),
                "白名单里出现凭据键 = 等价于把它传给子进程");

    [Fact]
    public void Build_PointsTempAndHomeIntoTheSandbox()
    {
        var dir = Path.Combine(Path.GetTempPath(), "env-probe");

        var env = ChildEnvironment.Build(dir);

        env["TEMP"].Should().Be(dir);
        env["TMP"].Should().Be(dir);
        env["HOME"].Should().Be(dir, "否则 ~/.aws、~/.netrc 这类默认凭据路径仍然可达");
        env["USERPROFILE"].Should().Be(dir);
    }

    [Fact]
    public void Build_KeepsRuntimeEssentials()
    {
        var env = ChildEnvironment.Build(Path.GetTempPath());

        env.ContainsKey("PATH").Should().BeTrue("没有 PATH 连 python 都起不来");
        env["PYTHONNOUSERSITE"].Should().Be("1", "不吃用户 site-packages");
        env["PYTHONIOENCODING"].Should().Be("utf-8");
    }

    [Fact]
    public void Build_DropsParentCredentials()
    {
        // 故意往父进程塞一个凭据，确认它不会出现在子环境里
        const string key = "TESTSTUDIO_UT_API_KEY";
        Environment.SetEnvironmentVariable(key, "sk-should-not-leak");
        try
        {
            var env = ChildEnvironment.Build(Path.GetTempPath());

            env.Should().NotContainKey(key, "白名单之外的一律不透传（凭据也在此列）");
            ChildEnvironment.LooksLikeSecretKey(key).Should().BeTrue("这条凭据的形态要能被识别出来");
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Theory]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("aws_access_key_id", true)]
    [InlineData("OPENAI_API_KEY", true)]
    [InlineData("DB_PASSWORD", true)]
    [InlineData("SSH_AUTH_SOCK", true)]
    [InlineData("PATH", false)]
    [InlineData("TEMP", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SecretKeyRecognition(string? key, bool expect)
        => ChildEnvironment.LooksLikeSecretKey(key).Should().Be(expect);
}
