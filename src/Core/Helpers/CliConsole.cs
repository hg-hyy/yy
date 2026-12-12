using System.Runtime.InteropServices;
using System.Text;

namespace Core.Helpers;

/// <summary>
/// 给 WinExe（WPF 产品主程序）用的控制台输出垫片（2026-12-07）。
///
/// <para><b>为什么需要</b>：<c>TestStudio.exe</c> 的子系统是 Windows GUI，从命令行启动时
/// 没有附加到父进程的控制台，<c>Console.WriteLine</c> 全部被丢弃。于是
/// <c>TestStudio.exe mcp add pixelwise -- npx -y pixelwise mcp</c> 会"看起来什么都没发生"——
/// 用户不知道是成功了还是失败了。这里按需 <c>AttachConsole(父进程)</c> 并重新打开 stdout。</para>
///
/// <para>失败不抛：没有父控制台（双击启动 / 从 IDE 启动）时原文照旧静默，不影响产品启动。</para>
/// </summary>
public static class CliConsole
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private static bool _attached;

    public static TextWriter Out => Console.Out;
    public static TextWriter Error => Console.Error;

    /// <summary>尝试附着到父进程控制台（仅 Windows、仅一次）。返回是否可用。</summary>
    public static bool TryAttachToParent()
    {
        if (_attached) return true;
        if (!OperatingSystem.IsWindows()) return false;

        try
        {
            if (!AttachConsole(AttachParentProcess)) return false;

            // AttachConsole 之后 .NET 缓存的 stdout/stderr 仍指向无效句柄，必须重开。
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            var stderr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            Console.SetOut(stdout);
            Console.SetError(stderr);
            _attached = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 兜底输出：没有控制台时（双击/IDE 启动）把结果写进 <c>&lt;数据根&gt;\logs\cli-mcp.log</c>，
    /// 至少事后可查。任何异常都吞掉。
    /// </summary>
    public static void WriteFallbackLog(string text)
    {
        if (_attached) return;
        try
        {
            var dir = Path.Combine(Services.DataRoot.Resolve(), "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "cli-mcp.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch { }
    }
}
