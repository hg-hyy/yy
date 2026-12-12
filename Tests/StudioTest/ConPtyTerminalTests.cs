using FluentAssertions;
using System;
using System.Text;
using System.Threading.Tasks;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// ConPTY 终端的启动健壮性：面板折叠/隐藏时 xterm 可能算出 0 尺寸，
/// 直接把 0 或负宽度交给 ConPTY 会让子进程（PowerShell）启动时崩溃
/// （ArgumentOutOfRangeException: totalWidth '-17'），因此必须夹紧。
/// </summary>
public class ConPtyTerminalTests
{
    [Theory]
    [InlineData((short)0, (short)0, (short)20, (short)5)]
    [InlineData((short)-5, (short)-3, (short)20, (short)5)]
    [InlineData((short)1, (short)1, (short)20, (short)5)]
    [InlineData((short)120, (short)30, (short)120, (short)30)]
    [InlineData((short)9000, (short)9000, (short)500, (short)200)]
    public void Start_ClampsDegenerateSize(short cols, short rows, short expectedCols, short expectedRows)
    {
        using var terminal = new ConPtyTerminal();

        // 只验证尺寸被夹紧到合法区间（真正的回归点：0 宽会让子进程启动时崩溃）
        terminal.Start(cols: cols, rows: rows, shell: "cmd.exe /k echo conpty-ok",
            workDir: AppDomain.CurrentDomain.BaseDirectory);

        terminal.Size.Should().Be((expectedCols, expectedRows));
    }

    [Fact]
    public void Start_WithNormalSize_LaunchesChildProcess()
    {
        using var terminal = new ConPtyTerminal();

        terminal.Start(cols: 120, rows: 30, shell: "cmd.exe /k echo conpty-ok",
            workDir: AppDomain.CurrentDomain.BaseDirectory);

        // 进程能起来就说明 ConPTY 创建、环境块与 CreateProcess 都正常
        // （输出时序受机器负载影响，不在单元测试里断言）
        terminal.ProcessId.Should().BeGreaterThan(0);
        terminal.Size.Should().Be(((short)120, (short)30));
    }

    [Fact]
    public void Resize_OnNotStartedTerminal_DoesNotThrow()
    {
        using var terminal = new ConPtyTerminal();

        // 未启动时 Resize 必须是安全的空操作（面板在进程起来之前就会收到尺寸变化）
        terminal.Invoking(t => t.Resize(0, 0)).Should().NotThrow();
        terminal.Invoking(t => t.Resize(-10, -10)).Should().NotThrow();
        terminal.Invoking(t => t.Resize(120, 30)).Should().NotThrow();
    }
}
