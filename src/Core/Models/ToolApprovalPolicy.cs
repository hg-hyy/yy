using System;
using System.IO;

namespace Core.Models;

/// <summary>
/// 工具审批的等待上限（2026-11-19）。
///
/// <para><b>为什么必须有</b>：审批弹窗是模态的，人走开就永久挂住 —— 而且审批通道有一把
/// 进程级闸门，被它占着之后**后续所有审批一起排队**，界面上只显示"agent 卡住了"，
/// 用户根本看不出是在等审批。</para>
///
/// <para><b>为什么必须是"弹窗自己关"</b>：调用侧是同步模态 <c>ShowDialog</c>，线程被钉在
/// 模态消息循环里；外层套 <c>Task.WhenAny</c> 永远跑不到（AskUser 那条踩过同款）。
/// 只有窗口知道怎么关自己，所以超时由弹窗的倒计时触发
/// <c>RequestClose</c>，<c>ShowDialog</c> 自然返回。</para>
///
/// <para><b>超时一律 fail-closed</b>：无人处理时放行 = "没人同意也能执行命令"。</para>
///
/// <para><b>配置</b>：<c>{程序目录}/TestStudio/logs/tool-approval.txt</c>
/// （<c>timeoutSec=120</c>）；环境变量 <c>TESTSTUDIO_TOOL_APPROVAL_TIMEOUT</c> 优先。
/// 写 <c>0</c> 或负数 = 不超时（回到旧行为，仅供调试，不建议长期使用）。</para>
/// </summary>
public static class ToolApprovalPolicy
{
    /// <summary>默认 120 秒：够一个人看见并读完命令，又不至于无人时白等太久（与 AskUser 同值）。</summary>
    public const int DefaultTimeoutSeconds = 120;

    public const int MaxTimeoutSeconds = 3_600;

    private static int? _testTimeout;
    private static int _cachedTimeout;
    private static DateTime _cachedStamp = DateTime.MinValue;

    public static string ConfigPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "tool-approval.txt");

    public static int TimeoutSeconds => Resolve();

    /// <summary>测试用：固定超时值（传 null 恢复读配置）。</summary>
    public static void SetTimeoutForTests(int? seconds)
    {
        _testTimeout = seconds;
        _cachedStamp = DateTime.MinValue;
    }

    private static int Resolve()
    {
        if (_testTimeout is int fixedValue) return Clamp(fixedValue);

        var env = Environment.GetEnvironmentVariable("TESTSTUDIO_TOOL_APPROVAL_TIMEOUT");
        if (!string.IsNullOrWhiteSpace(env) && int.TryParse(env, out var envValue))
            return Clamp(envValue);

        try
        {
            var info = new FileInfo(ConfigPath);
            if (!info.Exists) return DefaultTimeoutSeconds;

            if (info.LastWriteTimeUtc != _cachedStamp)
            {
                int timeout = DefaultTimeoutSeconds;

                foreach (var raw in File.ReadAllLines(ConfigPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;

                    var idx = line.IndexOf('=');
                    if (idx <= 0) continue;

                    var key = line[..idx].Trim().ToLowerInvariant();
                    var value = line[(idx + 1)..].Trim();
                    if (key is "timeoutsec" or "timeout" && int.TryParse(value, out var parsed))
                        timeout = parsed;
                }

                _cachedTimeout = Clamp(timeout);
                _cachedStamp = info.LastWriteTimeUtc;
            }

            return _cachedTimeout;
        }
        catch
        {
            // 配置坏了不能把审批卡死：退回默认（有界），而不是"不超时"
            return DefaultTimeoutSeconds;
        }
    }

    /// <summary>0/负数原样保留（= 不超时），其余夹到 [1, Max]。</summary>
    private static int Clamp(int seconds)
        => seconds <= 0 ? 0 : Math.Min(seconds, MaxTimeoutSeconds);
}
