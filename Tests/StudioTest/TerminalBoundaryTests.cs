using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 终端远程执行的边界与标注（2026-11-17 收紧）。
///
/// <para>核心判据：**不在远端会话里就不许往终端塞命令**。
/// 之前 <c>_currentTerminalHostIp</c> 只写不读，ssh 一退出命令就落到本机 shell 里，
/// 而模型以为还在远端——`rm -rf` 打在自己机器上是这个洞最坏的后果。</para>
/// </summary>
public class TerminalBoundaryTests : IDisposable
{
    private readonly Func<string, int, Task<string>> _originalRunner;

    public TerminalBoundaryTests()
    {
        _originalRunner = BuiltinTools.TerminalRunner;
        BuiltinTools.TerminalRunner = (cmd, _) => Task.FromResult("fake-output");
    }

    public void Dispose()
    {
        BuiltinTools.TerminalRunner = _originalRunner;
        RemoteHostTools.ApprovalOverride = null;
    }

    [Fact]
    public async Task SendTerminalCommand_WithoutRemoteSession_Refuses_AndDoesNotExecute()
    {
        bool invoked = false;
        BuiltinTools.TerminalRunner = (cmd, _) => { invoked = true; return Task.FromResult("x"); };

        string result = await BuiltinTools.SendTerminalCommand("df -h");

        invoked.Should().BeFalse("不在远端会话时，命令一条都不该进终端（否则会落在本机）");
        result.Should().Contain("不在远端 SSH 会话");
        result.Should().Contain("ConnectHost", "拒绝必须指路，否则模型会反复重试");
        result.Should().Contain("RemoteHostExec", "一次性远程命令该走结构化通道");
    }

    [Fact]
    public async Task SendTerminalCommand_EmptyCommand_IsRejected()
    {
        (await BuiltinTools.SendTerminalCommand("   ")).Should().Contain("命令不能为空");
    }

    [Fact]
    public async Task RunInTerminal_MarksOutputAsLocal()
    {
        // RunInTerminal 是本地执行入口：返回必须标注 [本地]，别和 [远端 ip] 混
        string result = await BuiltinTools.RunInTerminal("git status");

        result.Should().StartWith("[本地]");
        result.Should().Contain("git status");
        result.Should().Contain("fake-output");
    }
}
