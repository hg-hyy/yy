using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 本地命令的第一档:只读免审批(2026-11-18,审计阶段一第 3 条).
///
/// <para>要证明三件事:
/// ① <b>判据与远程同源</b>——只读/写类由 <c>RemoteCommandPolicy</c> 判,不另写一份;
/// ② <b>只读 ≠ 无害</b>——涉及凭据的一律问;脚本/沙箱内容看不见,不进只读档;
/// ③ <b>授权按会话,默认最保守</b>(once,且 off 能关死).</para>
/// </summary>
public class LocalCommandPolicyTests : IDisposable
{
    public void Dispose() => LocalCommandPolicy.ResetForTests();

    private static string Args(string command) => $"{{\"command\":{System.Text.Json.JsonSerializer.Serialize(command)}}}";

    // ── 分类 ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("git status")]
    [InlineData("ls -la")]
    [InlineData("df -h")]
    [InlineData("cat README.md")]
    public void ReadOnlyCommands_LandInFirstTier(string command)
        => LocalCommandPolicy.Classify("RunShellCommand", Args(command)).Tier
            .Should().Be(LocalCommandTier.ReadOnly, "这些都是读世界，不改状态");

    [Theory]
    [InlineData("pip install requests")]
    [InlineData("npm run build")]
    [InlineData("dotnet build src/Agent/Agent.csproj")]
    [InlineData("mkdir out")]
    public void MutatingCommands_NeedConfirmation(string command)
        => LocalCommandPolicy.Classify("RunShellCommand", Args(command)).Tier
            .Should().Be(LocalCommandTier.Ask, "会改状态就必须每次确认");

    [Theory]
    [InlineData("type C:\\Users\\dev\\.ssh\\id_rsa")]
    [InlineData("cat ~/.aws/credentials")]
    [InlineData("Get-Content .env")]
    public void CredentialReads_AlwaysAsk_EvenThoughReadOnly(string command)
    {
        var verdict = LocalCommandPolicy.Classify("RunShellCommand", Args(command));

        verdict.Tier.Should().Be(LocalCommandTier.Ask, "只读命令也能把私钥读进上下文");
        verdict.Reason.Should().Contain("凭据");
    }

    [Fact]
    public void DestructiveCommands_NeverReachReadOnlyTier()
    {
        // Prohibited 由 ToolAccessPolicy 更早拒掉;这里只保证它不会被当成"只读"而放行
        var verdict = LocalCommandPolicy.Classify("RunShellCommand", Args("rm -rf /"));

        verdict.Tier.Should().Be(LocalCommandTier.Ask);
        verdict.Reason.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("RunScript")]
    [InlineData("RunPythonSandbox")]
    public void ScriptTools_AreNeverReadOnly(string tool)
    {
        var verdict = LocalCommandPolicy.Classify(tool, "{\"scriptPath\":\"build.ps1\"}");

        verdict.Tier.Should().Be(LocalCommandTier.Ask, "脚本内容在审批前根本看不到，判只读是瞎猜");
        verdict.Reason.Should().Contain("不可见");
    }

    [Fact]
    public void InterpreterCalls_AreNotReadOnly_ButVersionProbeIs()
    {
        LocalCommandPolicy.Classify("RunShellCommand", Args("node scripts/build.js")).Tier
            .Should().Be(LocalCommandTier.Ask, "解释器能执行任意代码 —— 远程白名单把它当只读是近似，本地不能照抄");

        LocalCommandPolicy.Classify("RunShellCommand", Args("dotnet --info")).Tier
            .Should().Be(LocalCommandTier.ReadOnly, "只打印版本/帮助的调用不执行用户代码");
    }

    [Fact]
    public void UnknownToolOrEmptyCommand_Asks()
    {
        LocalCommandPolicy.Classify("ReadFile", Args("git status")).Tier.Should().Be(LocalCommandTier.Ask);
        LocalCommandPolicy.Classify("RunShellCommand", "").Tier.Should().Be(LocalCommandTier.Ask);
        LocalCommandPolicy.Classify(null, Args("git status")).Tier.Should().Be(LocalCommandTier.Ask);
    }

    [Fact]
    public void NonJsonArguments_AreJudgedAsRawText()
    {
        // 单测/程序化调用方可能直接传命令文本:按原文判,比"判不了就放行"安全
        LocalCommandPolicy.ExtractCommand("git status").Should().Be("git status");
        LocalCommandPolicy.Classify("RunShellCommand", "git status").Tier
            .Should().Be(LocalCommandTier.ReadOnly);
    }

    // ── 配置 ─────────────────────────────────────────────────────

    [Fact]
    public void DefaultIsOnce()
        => LocalExecOptions.Default.ReadOnly.Should().Be(LocalGrantMode.Once,
            "默认 off ⇒ 这个功能对用户不存在；默认 always ⇒ 静默放权");

    [Theory]
    [InlineData("readonly=off", LocalGrantMode.Off)]
    [InlineData("readonly=once", LocalGrantMode.Once)]
    [InlineData("readonly=always", LocalGrantMode.Always)]
    [InlineData("off", LocalGrantMode.Off)]
    [InlineData("always", LocalGrantMode.Always)]
    [InlineData("readonly=bogus", LocalGrantMode.Once)]
    [InlineData("# 注释\n\nreadonly=off", LocalGrantMode.Off)]
    public void ParseAcceptsDocumentedValues(string text, LocalGrantMode expected)
        => LocalExecOptions.Parse(text).ReadOnly.Should().Be(expected);

    // ── 会话授权 ─────────────────────────────────────────────────

    [Fact]
    public void GrantIsPerSession()
    {
        LocalCommandPolicy.HasSessionGrant("s1").Should().BeFalse();

        LocalCommandPolicy.GrantSession("s1");

        LocalCommandPolicy.HasSessionGrant("s1").Should().BeTrue();
        LocalCommandPolicy.HasSessionGrant("s2").Should().BeFalse("A 会话的批准不该放行 B 会话");
    }

    [Fact]
    public void MissingSessionId_NeverGrants()
    {
        // 会话 id 缺失时无从绑定 ⇒ 不授权。退到全局槽会让"某个会话批准过"变成
        // "整个进程都放行"，而那种泄漏不报错，只让审批静默失效（门禁里真踩到过）。
        LocalCommandPolicy.GrantSession(null);
        LocalCommandPolicy.GrantSession("");

        LocalCommandPolicy.HasSessionGrant(null).Should().BeFalse();
        LocalCommandPolicy.HasSessionGrant("").Should().BeFalse();
    }

    [Fact]
    public void GrantTableIsBounded()
    {
        for (int i = 0; i < LocalCommandPolicy.MaxGrantedSessions + 10; i++)
            LocalCommandPolicy.GrantSession("s" + i);

        // 允许被清空(保守方向),但不许抛,也不许无限增长
        LocalCommandPolicy.HasSessionGrant("s" + (LocalCommandPolicy.MaxGrantedSessions + 9)).Should().BeTrue();
    }
}
