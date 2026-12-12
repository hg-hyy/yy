// ─────────────────────────────────────────────────────────────────────────────
// SandboxPolicyTests —— 沙箱策略判据（2026-11-15）
//
// 背景（借鉴 deepseek-harness 的 dsh-sandbox-policy）：策略是一份**共享真源**——
// bash / pwsh / 文件 / 终端都按同一档位判定。当前 Tier-1 只做到"进程收容"，
// 文件判据用于调用前预检与日后 ACL 执行器的同一份输入，所以这里只钉纯函数。
//
// 重点在边界：前缀相等 ≠ 在目录内（C:\temp\SandboxEvil 不属于 C:\temp\Sandbox），
// 以及 .. 穿越必须被规范化后再判。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Sandbox;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class SandboxPolicyTests
{
    private static SandboxPolicy Workspace(params string[] roots)
        => new() { Mode = SandboxMode.WorkspaceWrite, WorkspaceRoots = roots };

    [Fact]
    public void Defaults_AreConservative()
    {
        var policy = new SandboxPolicy();

        policy.Mode.Should().Be(SandboxMode.WorkspaceWrite);
        policy.Enforce.Should().BeTrue("沙箱默认要真的挂执行器");
        policy.FailClosed.Should().BeTrue("挂不上必须拒绝执行，不能静默降级");
        policy.MaxJobMemoryBytes.Should().BeGreaterThan(0);
        policy.MaxActiveProcesses.Should().BeGreaterThan(0);
    }

    [Fact]
    public void WriteInsideWorkspace_IsAllowed()
    {
        var root = AgentSandboxTemp.RootPath;
        var policy = Workspace(root);

        policy.AllowsWrite(Path.Combine(root, "a.txt")).Should().BeTrue();
        policy.AllowsWrite(root).Should().BeTrue();
        policy.AllowsWrite(Path.Combine(root, "sub", "deep", "b.txt")).Should().BeTrue();
    }

    [Fact]
    public void SiblingWithSamePrefix_IsNotInside()
    {
        var root = Path.Combine(Path.GetTempPath(), "TestStudioSandbox");
        var evil = root + "Evil";   // 前缀相同但不在目录内

        Workspace(root).AllowsWrite(Path.Combine(evil, "payload.dll")).Should().BeFalse(
            "「前缀相等」不是「在目录内」，少了分隔符判断就会把同级目录当成子目录");
    }

    [Fact]
    public void DotDotTraversal_IsResolvedBeforeJudging()
    {
        var root = AgentSandboxTemp.RootPath;
        var escape = Path.Combine(root, "..", "..", "Windows", "System32", "evil.dll");

        Workspace(root).AllowsWrite(escape).Should().BeFalse(
            ".. 必须先规范化再判，否则穿越一步就能写到工作区外");
    }

    [Fact]
    public void ReadOnly_DeniesEveryWrite()
    {
        var root = AgentSandboxTemp.RootPath;
        var policy = Workspace(root) with { Mode = SandboxMode.ReadOnly };

        policy.AllowsWrite(Path.Combine(root, "a.txt")).Should().BeFalse("read-only 档下连工作区也不许写");
        policy.AllowsRead(Path.Combine(root, "a.txt")).Should().BeTrue("读不受限，否则工具没法工作");
    }

    [Fact]
    public void DangerFullAccess_AllowsAnything()
    {
        var policy = new SandboxPolicy { Mode = SandboxMode.DangerFullAccess };

        policy.AllowsWrite(@"C:\Windows\System32\drivers\etc\hosts").Should().BeTrue(
            "该档只在用户明确授权时使用，判据不应再制造意外拒绝");
    }

    [Fact]
    public void EmptyOrInvalidPath_IsDenied_NotThrown()
    {
        var policy = Workspace(AgentSandboxTemp.RootPath);

        policy.AllowsWrite(null).Should().BeFalse();
        policy.AllowsWrite("   ").Should().BeFalse();
        policy.AllowsWrite("Z:\\\0bad").Should().BeFalse("非法路径不能抛异常——策略判定必须永不打断工具调用");
    }

    [Fact]
    public void EffectiveRoots_AlwaysContainAgentTemp_AndAreDeduplicated()
    {
        var temp = AgentSandboxTemp.RootPath;
        var policy = Workspace(temp, temp, temp);

        var roots = policy.EffectiveRoots();

        roots.Should().Contain(temp, "Agent 临时目录是兜底可写根，否则 RunPythonSandbox 必然自相矛盾");
        roots.Count(r => string.Equals(r, temp.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)).Should().Be(1);
    }

    [Fact]
    public void Describe_MentionsModeAndEnforcement()
    {
        var text = new SandboxPolicy { Mode = SandboxMode.ReadOnly }.Describe();

        text.Should().Contain("read-only");
        text.Should().Contain("enforce=on");
        text.Should().Contain("failclosed=on");
    }

    // ── 沙箱临时目录清理（2026-11-29）──────────────────────────────────────

    [Fact]
    public void Sweep_DeletesStaleScopes_ButKeepsRecentOnes()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "ts-sweep-test-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var now = DateTime.UtcNow;
            var stale = MakeDir(root, "stale", now.AddHours(-AgentSandboxTemp.StaleScopeHours - 1));
            var fresh = MakeDir(root, "fresh", now.AddMinutes(-1));

            var toDelete = AgentSandboxTemp.SelectScopesToDelete(
                new[] { stale, fresh }.Select(d => new System.IO.DirectoryInfo(d)).ToList(), now);

            toDelete.Select(d => d.Name).Should().Contain("stale");
            toDelete.Select(d => d.Name).Should().NotContain("fresh",
                "刚建的目录里是模型随后要读的产物，删了等于给它一个指向空目录的路径");
        }
        finally
        {
            try { System.IO.Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Sweep_EnforcesCountCap_KeepsNewestN()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "ts-sweep-test-" + Guid.NewGuid().ToString("N")[..8]);
        System.IO.Directory.CreateDirectory(root);
        try
        {
            var now = DateTime.UtcNow;
            // 全都很新（没到时间阈值），但数量超过上限 ⇒ 仍要删最旧的，保留最近 N 个
            var dirs = Enumerable.Range(0, AgentSandboxTemp.MaxScopeDirs + 5)
                .Select(i => new System.IO.DirectoryInfo(
                    MakeDir(root, "d" + i.ToString("D2"), now.AddMinutes(-(100 - i)))))
                .ToList();

            var toDelete = AgentSandboxTemp.SelectScopesToDelete(dirs, now);
            var keep = dirs.Except(toDelete).ToList();

            keep.Count.Should().Be(AgentSandboxTemp.MaxScopeDirs);
            keep.Should().OnlyContain(d => string.CompareOrdinal(d.Name, "d05") >= 0,
                "数量超限时只删最旧的，保留最近 MaxScopeDirs 个（都还没到 24h）");
        }
        finally
        {
            try { System.IO.Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string MakeDir(string root, string name, DateTime creationUtc)
    {
        var path = System.IO.Path.Combine(root, name);
        System.IO.Directory.CreateDirectory(path);
        System.IO.Directory.SetCreationTimeUtc(path, creationUtc);
        return path;
    }
}
