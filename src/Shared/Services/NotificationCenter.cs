using Core.Helpers;
using Core.Services;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Shared.Services;

/// <summary>
/// 任务完成的「出声」与「弹气泡」。
///
/// <para><b>为什么用 MessageBeep 而不是塞一个 .wav</b>：① 不用随包带音频资源（也不用管采样率/解码）；
/// ② 它走 Windows 的**声音方案**——用户静音、改成别的提示音、开「专注助手」，全都跟着系统走。
/// 自己播 wav 等于绕过用户已经设过的偏好。</para>
///
/// <para><b>允许关</b>：`logs/notification.txt` 里写 <c>sound=0</c>，或环境变量
/// <c>TESTSTUDIO_NO_SOUND=1</c>。一个会自己响的应用，用户第一次被吵到就会去找开关；
/// 没有开关，他就去关系统音量，之后所有提示音一起失效。</para>
/// </summary>
public static class NotificationCenter
{
    private const uint MB_ICONASTERISK = 0x00000040;

    [DllImport("user32.dll", SetLastError = false)]
    private static extern bool MessageBeep(uint uType);

    private static bool? _enabled;

    /// <summary>是否允许出声（默认开）。</summary>
    public static bool SoundEnabled
    {
        get { _enabled ??= LoadEnabled(); return _enabled.Value; }
        set => _enabled = value;
    }

    /// <summary>任务完成：放一声提示音。<b>不抛异常</b>——通知失败绝不能反过来影响任务。</summary>
    public static void TaskCompleted(bool sound = true)
    {
        if (!sound || !SoundEnabled) return;
        Beep();
    }

    public static void Beep()
    {
        try
        {
            if (OperatingSystem.IsWindows()) MessageBeep(MB_ICONASTERISK);
        }
        catch { /* 没有音频设备 / 会话隔离 / 驱动异常：静默跳过 */ }
    }

    private static bool LoadEnabled()
    {
        try
        {
            if (string.Equals(Environment.GetEnvironmentVariable("TESTSTUDIO_NO_SOUND"), "1", StringComparison.Ordinal))
                return false;

            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "notification.txt");
            if (!File.Exists(path)) return true;

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.StartsWith('#')) continue;

                var idx = line.IndexOf('=');
                if (idx <= 0) continue;
                if (!line[..idx].Trim().Equals("sound", StringComparison.OrdinalIgnoreCase)) continue;

                var value = line[(idx + 1)..].Trim();
                return !(value is "0" || value.Equals("off", StringComparison.OrdinalIgnoreCase)
                                    || value.Equals("false", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch { /* 配置文件读不了就当默认开 */ }

        return true;
    }
}
