using System;
using System.IO;

namespace Agent.Services;

/// <summary>
/// 「浏览器协同」开关（2026-11-19）。
///
/// <para><b>为什么需要一个开关</b>：这组工具会操作**用户正在看的那个浏览器窗口**。
/// 有人会觉得方便（说话就能点），也有人会觉得危险（模型别碰我的页面）。
/// 默认开（用户明确要"人机协同"），要关就在
/// <c>{程序目录}/TestStudio/logs/browser-codrive.txt</c> 里写 <c>codrive=off</c>。</para>
///
/// <para>与 <c>tool-routing.txt</c> / <c>test-exec.txt</c> 同一套约定：文件不存在＝默认行为，
/// 改文件后**下次重建 Agent** 生效（不热更，避免装配中途换工具集）。</para>
/// </summary>
public static class BrowserCoDrivePolicy
{
    public static string ConfigPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "browser-codrive.txt");

    /// <summary>可在测试里替换（读文件不适合跑单测）。</summary>
    public static bool? OverrideForTests { get; set; }

    public static bool IsEnabled
    {
        get
        {
            if (OverrideForTests is { } forced) return forced;

            try
            {
                if (!File.Exists(ConfigPath)) return true;   // 默认开

                foreach (var line in File.ReadAllLines(ConfigPath))
                {
                    var text = line.Trim();
                    if (text.Length == 0 || text.StartsWith("#", StringComparison.Ordinal)
                        || text.StartsWith("//", StringComparison.Ordinal)) continue;

                    int idx = text.IndexOf('=');
                    if (idx <= 0) continue;

                    string key = text[..idx].Trim().ToLowerInvariant();
                    if (key is not ("codrive" or "enabled" or "mode")) continue;

                    string value = text[(idx + 1)..].Trim().ToLowerInvariant();
                    return value is not ("off" or "false" or "0" or "none" or "disable" or "disabled");
                }
            }
            catch
            {
                // 读配置失败按默认（开）：这是"方便"功能，不该因为一个坏文件把协同全关掉
            }

            return true;
        }
    }
}
