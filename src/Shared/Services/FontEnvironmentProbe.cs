using Core.Helpers;
using Core.Services;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace Shared.Services;

/// <summary>
/// 启动期「字体子系统」可用性自检。
///
/// ★★★ 2026-11-14 报障：<c>startupWindow.ShowDialog()</c> 抛
/// <c>UnauthorizedAccessException (0x80070005)</c>，栈底是
/// <c>DirectWriteForwarder → FontFamily.GetFirstMatchingFont</c>。
///
/// 这不是布局 / DPI / 我们的字体资源问题 —— 是**进程读不到字体集合**：
/// DirectWrite 在解析任何字体（包括默认的 Segoe UI）时被系统拒绝。
/// WPF 侧无法绕过（没有字体就没有文本），能做的是「说清楚 + 留证据」，
/// 而不是让用户看到一条 MS.Internal 的栈。
///
/// 常见成因（按出现频率）：
///   1. 用户配置文件 ACL 损坏（sysprep / 克隆 / 手工改过 Administrator 的 profile）
///      → <c>%LOCALAPPDATA%\Microsoft\Windows\Fonts</c> 属主是旧 SID，进程无写权限
///   2. Windows Font Cache 服务（FontCache）被禁用或损坏
///   3. 第三方字体管理软件 / 安全软件锁住 <c>C:\Windows\Fonts</c>
///   4. 精简版系统缺字体，或系统字体目录 ACL 被改
/// </summary>
public static class FontEnvironmentProbe
{
    /// <summary>自检结果：<see cref="Ok"/> 为 false 时 <see cref="Details"/> 是一份可直接贴给支持人员的证据。</summary>
    public sealed class Result
    {
        public bool Ok { get; init; }
        public string Summary { get; init; } = "";
        public IReadOnlyList<string> Details { get; init; } = Array.Empty<string>();
    }

    public static Result Probe()
    {
        var details = new List<string>();
        var problems = new List<string>();

        // ── ① 基本信息（出问题时这几行最能定位） ──
        try
        {
            details.Add($"账户: {Environment.UserDomainName}\\{Environment.UserName}");
            details.Add($"提升: {IsElevated()}");
            details.Add($"系统: {Environment.OSVersion.VersionString}（64位进程={Environment.Is64BitProcess}）");
            details.Add($"DPI 感知: {DpiAwareness()}");
        }
        catch (Exception ex) { details.Add($"基本信息采集失败: {ex.GetType().Name}"); }

        // ── ② 系统字体目录是否可读（DirectWrite 的核心依赖） ──
        try
        {
            var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            details.Add($"系统字体目录: {fontsDir}");

            int checkedCount = 0, unreadable = 0;
            foreach (var file in Directory.EnumerateFiles(fontsDir, "*.ttf").Take(30))
            {
                checkedCount++;
                try
                {
                    using var fs = File.OpenRead(file);
                    var head = new byte[4];
                    _ = fs.Read(head, 0, 4);   // 真读 4 字节，光看 Exists 不够
                }
                catch { unreadable++; }
            }

            details.Add($"抽查字体文件: {checkedCount} 个，不可读 {unreadable} 个");
            if (unreadable > 0) problems.Add($"{unreadable} 个系统字体文件无法读取");
        }
        catch (Exception ex)
        {
            details.Add($"枚举系统字体目录失败: {ex.GetType().Name}: {ex.Message}");
            problems.Add("系统字体目录无法枚举");
        }

        // ── ③ 用户字体目录可写性（FontCache 与用户安装字体都落在这里） ──
        try
        {
            var userFonts = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Fonts");

            var exists = Directory.Exists(userFonts);
            var writable = false;
            if (exists)
            {
                try
                {
                    var probeFile = Path.Combine(userFonts, ".teststudio-write-probe");
                    File.WriteAllText(probeFile, "x");
                    File.Delete(probeFile);
                    writable = true;
                }
                catch { }
            }

            details.Add($"用户字体目录: {userFonts}（存在={exists}，可写={writable}）");
            if (!writable) problems.Add("用户字体目录不可写（font cache 无法工作）");
        }
        catch (Exception ex)
        {
            details.Add($"检查用户字体目录失败: {ex.GetType().Name}: {ex.Message}");
        }

        // ── ④ 真正复现 WPF 的那一步：能不能拿到字形 ──
        Exception? fontError = null;
        try
        {
            var typeface = new Typeface(
                new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

            if (!typeface.TryGetGlyphTypeface(out var glyphTypeface) || glyphTypeface is null)
            {
                problems.Add("Typeface.TryGetGlyphTypeface 返回 false");
            }
            else
            {
                details.Add($"字形解析: OK（{glyphTypeface.FontUri}）");
            }
        }
        catch (Exception ex)
        {
            fontError = ex;
            problems.Add($"{ex.GetType().Name} 0x{ex.HResult:X8}");
            details.Add($"字形解析抛异常: {ex.GetType().Name}: {ex.Message}");
        }

        // ── ⑤ FontCache 服务（只读注册表，避免引入 ServiceController 依赖） ──
        try
        {
            details.Add($"FontCache 服务 Start={RegistryStartValue()}");
        }
        catch { }

        if (fontError is not null)
            details.Add($"原始异常: {fontError.GetType().FullName} (0x{fontError.HResult:X8}) {fontError.Message}");

        return new Result
        {
            Ok = fontError is null && problems.Count == 0,
            Summary = problems.Count == 0 ? "字体环境正常" : string.Join("；", problems),
            Details = details,
        };
    }

    /// <summary>把自检结果写进崩溃日志（与 <c>App.WriteCrashLog</c> 同一份文件，方便用户只发一个文件）。</summary>
    public static void WriteToLog(Result result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[字体自检] Ok={result.Ok} {result.Summary}");
        foreach (var line in result.Details) sb.AppendLine("  " + line);

        try
        {
            Core.Helpers.AppLogFiles.AppendLine("teststudio-crash.log",
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {sb.ToString().TrimEnd()}");
        }
        catch { }

        try
        {
            LogService.Instance.AddLog("App", $"[字体自检] {(result.Ok ? "正常" : result.Summary)}", result.Ok ? "info" : "error");
        }
        catch { }
    }

    /// <summary>给用户看的排查清单（MessageBox 用纯文本；MessageBox 走 User32，不依赖 DirectWrite）。</summary>
    public static string BuildUserMessage(Result result) =>
        "字体服务异常，窗口无法绘制文本，程序即将退出。" + Environment.NewLine + Environment.NewLine +
        "检测到：" + result.Summary + Environment.NewLine + Environment.NewLine +
        "请按顺序排查：" + Environment.NewLine +
        "1. 打开「服务」，确认 Windows Font Cache Service (FontCache) 已启动且为「自动」；" + Environment.NewLine +
        "2. 用管理员身份运行：sfc /scannow，然后重启电脑；" + Environment.NewLine +
        "3. 若本机是克隆/精简系统，检查 C:\\Windows\\Fonts 与" + Environment.NewLine +
        "   %LOCALAPPDATA%\\Microsoft\\Windows\\Fonts 是否可读可写（当前账户）；" + Environment.NewLine +
        "4. 临时关闭第三方字体管理/安全软件后重试。" + Environment.NewLine + Environment.NewLine +
        "详细证据已写入：" + CrashLogPath();

    private static string CrashLogPath()
    {
        try { return Core.Helpers.AppLogFiles.PathOf("teststudio-crash.log"); }
        catch { return "%TEMP%\\teststudio-crash.log"; }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string DpiAwareness()
    {
        try
        {
            // PerMonitorV2 = 2；System = 1；Unaware = 0
            return GetProcessDpiAwarenessSafe();
        }
        catch { return "未知"; }
    }

    private static string GetProcessDpiAwarenessSafe()
    {
        try
        {
            var handle = Process.GetCurrentProcess().Handle;
            var hr = GetProcessDpiAwareness(handle, out var value);
            return hr == 0 ? value switch
            {
                0 => "Unaware",
                1 => "System",
                2 => "PerMonitor",
                _ => value.ToString(),
            } : "未知";
        }
        catch { return "未知"; }
    }

    private static string RegistryStartValue()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\FontCache");
            var start = key?.GetValue("Start");
            return start switch
            {
                2 => "自动",
                3 => "手动",
                4 => "已禁用",
                _ => start?.ToString() ?? "未安装",
            };
        }
        catch { return "读取失败"; }
    }

    [System.Runtime.InteropServices.DllImport("shcore.dll")]
    private static extern int GetProcessDpiAwareness(IntPtr hprocess, out int value);
}
