using System;
using System.IO;

namespace Core.Models;

/// <summary>
/// Agent 提问的执行方式(2026-11-18,无人值守 L2 第 2 项).
///
/// <para>与方案审核是同一个病根:Agent 的提问工具(InteractionTools)走的是
/// 模态窗口 + 同步等待,人不在场时它不返回,不报错,不留痕 —— 需求澄清恰好是链路最前面
/// 最容易停下来的一步,所以"无人值守"必须先把它变成**有界**的.</para>
///
/// <para>两档的语义差别是"要不要花时间问":Ask = 问,但最多等 timeoutSec;
/// Auto = 不问,直接告诉模型"自己拿主意并说明假设"(已经确定无人时,问一次就是白等两分钟).</para>
/// </summary>
public enum AskUserMode
{
    /// <summary>弹窗提问;超时未回答 ⇒ 按"未获回答"返回,让模型基于现有信息继续.</summary>
    Ask,

    /// <summary>不弹窗,直接返回"本次运行不提问",避免无人时白等.</summary>
    Auto,
}

/// <summary>这次"没有答案"是什么原因.决定给模型的措辞(措辞错了模型会重试).</summary>
public enum AskUserReplySource
{
    /// <summary>用户真的回答了(或明确取消).</summary>
    Human,

    /// <summary>等超时了,没人回答.</summary>
    Timeout,

    /// <summary>配置为 auto,压根没问.</summary>
    Auto,

    /// <summary>没有可用的提问通道(headless / 弹窗服务未初始化).</summary>
    NoChannel,
}

/// <summary>提问的返回值.<see cref="TimedOut"/> 让"用户没答"与"没人可答"不再同形.</summary>
public sealed record AskUserReply(string? Answer, bool TimedOut)
{
    public static AskUserReply TimedOutReply { get; } = new(null, true);
}

/// <summary>
/// 提问策略:读配置,算超时,给出"没答案"时的来源.
///
/// <para><b>配置</b>:<c>{程序目录}/TestStudio/logs/ask-user.txt</c>
/// (<c>mode=ask|auto</c>,<c>timeoutSec=120</c>);环境变量
/// <c>TESTSTUDIO_ASK_USER_MODE</c> / <c>TESTSTUDIO_ASK_USER_TIMEOUT</c> 优先.</para>
///
/// <para><b>默认 120s 而不是无限</b>:提问是"卡住整轮"的最短路径——需求澄清一句问出去,
/// 没人答,整晚就停在这句话上.120s 足够一个人看见并作答,又不至于让无人值守白等太久.</para>
/// </summary>
public static class AskUserPolicy
{
    public const AskUserMode DefaultMode = AskUserMode.Ask;

    /// <summary>默认超时:2 分钟.</summary>
    public const int DefaultTimeoutSeconds = 120;

    public const int MinTimeoutSeconds = 1;
    public const int MaxTimeoutSeconds = 86_400;

    private static readonly object Gate = new();

    /// <summary>
    /// 当前执行流是否处于"无人值守"作用域（定时任务这类后台发起的一次性运行）。
    ///
    /// <para><b>为什么需要它</b>：产品 UI 通常是在的，于是 <c>AskUserPolicy</c> 会判成"有人"，
    /// 真的弹窗 —— 结果是**半夜三点弹一个"请选择方案"的对话框**，没人点，等满 120 秒超时才继续。
    /// 这不报错、不挂死，但用户第二天只会看到"任务跑了，但什么都没干成"。</para>
    ///
    /// <para><b>为什么用 AsyncLocal 而不是 static 字段</b>：定时任务与用户对话会同时存在。
    /// 一个 static bool 会把"无人值守"漏给正在盯着屏幕的用户（他自己的提问突然不弹了），
    /// 或者反过来把用户的会话状态带进后台任务。AsyncLocal 只影响当前异步流，
    /// 进入/退出用 <see cref="EnterUnattended"/> 配对，跑完自动恢复。</para>
    /// </summary>
    private static readonly AsyncLocal<bool> UnattendedScope = new();

    /// <summary>当前是否处于无人值守作用域。</summary>
    public static bool IsUnattended => UnattendedScope.Value;

    /// <summary>
    /// 进入无人值守作用域（<c>using</c> 用法）。作用域内提问直接走 Auto，不弹窗。
    /// </summary>
    public static IDisposable EnterUnattended()
    {
        var previous = UnattendedScope.Value;
        UnattendedScope.Value = true;
        return new UnattendedRestore(previous);
    }

    private sealed class UnattendedRestore(bool previous) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;      // 幂等：重复 Dispose 不能把上一层的状态也清掉
            _done = true;
            UnattendedScope.Value = previous;
        }
    }

    private static AskUserMode? _testMode;
    private static int? _testTimeout;
    private static string? _cachedRawMode;
    private static int _cachedTimeout;
    private static DateTime _cachedStamp = DateTime.MinValue;

    public static string ConfigPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "ask-user.txt");

    public static AskUserMode Mode => Resolve().Mode;

    public static int TimeoutSeconds => Resolve().TimeoutSeconds;

    /// <summary>解析当前生效的模式与超时(环境变量 &gt; 文件 &gt; 默认).</summary>
    public static (AskUserMode Mode, int TimeoutSeconds) Resolve()
    {
        lock (Gate)
        {
            if (_testMode is not null || _testTimeout is not null)
                return (_testMode ?? DefaultMode, Clamp(_testTimeout ?? DefaultTimeoutSeconds));

            var envMode = Environment.GetEnvironmentVariable("TESTSTUDIO_ASK_USER_MODE");
            var envTimeout = Environment.GetEnvironmentVariable("TESTSTUDIO_ASK_USER_TIMEOUT");
            if (!string.IsNullOrWhiteSpace(envMode))
                return (ParseMode(envMode), Clamp(ParseInt(envTimeout, DefaultTimeoutSeconds)));

            try
            {
                var info = new FileInfo(ConfigPath);
                if (!info.Exists) return (DefaultMode, DefaultTimeoutSeconds);

                if (info.LastWriteTimeUtc != _cachedStamp || _cachedRawMode is null)
                {
                    string? mode = null;
                    int timeout = DefaultTimeoutSeconds;

                    foreach (var raw in File.ReadAllLines(ConfigPath))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;

                        var idx = line.IndexOf('=');
                        if (idx <= 0) continue;

                        var key = line[..idx].Trim().ToLowerInvariant();
                        var value = line[(idx + 1)..].Trim();
                        if (key is "mode" or "ask") mode = value;
                        else if (key is "timeoutsec" or "timeout") timeout = ParseInt(value, DefaultTimeoutSeconds);
                    }

                    _cachedRawMode = mode;
                    _cachedTimeout = Clamp(timeout);
                    _cachedStamp = info.LastWriteTimeUtc;
                }

                return (_cachedRawMode is null ? DefaultMode : ParseMode(_cachedRawMode), _cachedTimeout);
            }
            catch
            {
                // 配置文件坏了不能把对话卡死:退回默认(问,但 2 分钟封顶)
                return (DefaultMode, DefaultTimeoutSeconds);
            }
        }
    }

    /// <summary>
    /// 问一次,但**有上限**.
    /// <para><paramref name="prompt"/> 为 null(无 UI 宿主 / 弹窗服务未初始化)时立即返回 ——
    /// 此时绝不能"继续等",否则 headless 场景又变回永久挂起.</para>
    /// </summary>
    public static async Task<(AskUserReply? Reply, AskUserReplySource Source)> WaitAsync(
        Func<int, Task<AskUserReply?>>? prompt,
        CancellationToken ct = default)
    {
        var (mode, timeoutSec) = Resolve();

        if (mode == AskUserMode.Auto)
            return (null, AskUserReplySource.Auto);

        // ★ 无人值守作用域优先于"UI 在不在"：定时任务半夜弹窗，人不在，
        //   只会白等满超时；这里直接按 Auto 返回，让模型自己拿主意并说明假设。
        if (IsUnattended)
            return (null, AskUserReplySource.Auto);

        if (prompt is null)
            return (null, AskUserReplySource.NoChannel);

        Task<AskUserReply?> replyTask;
        try
        {
            replyTask = prompt(timeoutSec) ?? Task.FromResult<AskUserReply?>(null);
        }
        catch
        {
            return (null, AskUserReplySource.NoChannel);
        }

        var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSec), ct);

        // 放弃等待后,弹窗线程若抛异常也必须被观察到(否则是未处理异常弹窗)
        _ = replyTask.ContinueWith(static t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        var finished = await Task.WhenAny(replyTask, delayTask).ConfigureAwait(false);

        if (finished == replyTask)
        {
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();

            var reply = await replyTask.ConfigureAwait(false);
            if (reply is null) return (null, AskUserReplySource.NoChannel);
            if (reply.TimedOut) return (null, AskUserReplySource.Timeout);

            return (reply, AskUserReplySource.Human);
        }

        // 超时.取消要如实抛出,不能伪装成"无人值守所以继续"
        ct.ThrowIfCancellationRequested();
        return (null, AskUserReplySource.Timeout);
    }

    public static AskUserMode ParseMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "auto" or "on" or "unattended" or "y" or "yes" or "true" => AskUserMode.Auto,
        _ => AskUserMode.Ask,
    };

    /// <summary>超时秒数夹取:0/负数回默认(否则等于"立刻超时"),过大等于没有上限.</summary>
    public static int Clamp(int seconds)
        => seconds <= 0 ? DefaultTimeoutSeconds
         : seconds < MinTimeoutSeconds ? MinTimeoutSeconds
         : seconds > MaxTimeoutSeconds ? MaxTimeoutSeconds
         : seconds;

    private static int ParseInt(string? raw, int fallback)
        => int.TryParse((raw ?? "").Trim(), out var v) ? v : fallback;

    public static void ConfigureForTests(AskUserMode? mode, int? timeoutSeconds = null)
    {
        lock (Gate)
        {
            _testMode = mode;
            _testTimeout = timeoutSeconds;
        }
    }

    public static void ResetForTests()
    {
        lock (Gate)
        {
            _testMode = null;
            _testTimeout = null;
            _cachedRawMode = null;
            _cachedTimeout = 0;
            _cachedStamp = DateTime.MinValue;
        }
    }
}
