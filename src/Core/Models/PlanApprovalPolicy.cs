using System;
using System.Collections.Generic;
using System.IO;

namespace Core.Models;

/// <summary>
/// 方案审核的执行方式(2026-11-18,无人值守第 1 项).
///
/// <para>为什么需要它:方案生成是唯一保留人工审核端口的任务,而那个端口是**模态窗口 +
/// 无超时**的等待(<c>GenerateService.HandleApproval</c> 里的 TaskCompletionSource).
/// 人不在场时它不会报错,不会超时,不会退出——整条链就停在那里,看起来像"还在思考".</para>
///
/// <para>三种模式的区别不是"快慢",而是**谁承担结论的责任**:
/// Ask = 等人;超时按当前稿放行并在方案头标注"未人工审核"(默认,适合夜间回归);
/// Auto = 不弹窗直接放行并标注(明确无人值守);Block = 超时即判失败(必须人工签字的场景).</para>
/// </summary>
public enum PlanApprovalMode
{
    /// <summary>弹窗等人;超过 <see cref="PlanApprovalPolicy.TimeoutSeconds"/> 未回应 ⇒ 按当前稿放行并标注.</summary>
    Ask,

    /// <summary>不弹窗,直接放行并标注.用于已经确定无人值守的批量任务.</summary>
    Auto,

    /// <summary>弹窗等人;超时 ⇒ 不放行(生成判失败).用于"方案必须有人签字"的场景.</summary>
    Block,
}

/// <summary>这次放行是谁做的决定.写进 <see cref="HumanDecision.ApprovalSource"/> 与方案头.</summary>
public enum ApprovalSource
{
    /// <summary>真人点了"通过".</summary>
    Human,

    /// <summary>等超时了,按当前稿放行(无人值守).</summary>
    Timeout,

    /// <summary>配置成 Auto,压根没问人.</summary>
    Auto,

    /// <summary>等超时了且配置成 Block,不放行.</summary>
    Blocked,
}

/// <summary>
/// 方案审核策略:读配置,算超时,给出放行决定,生成"未人工审核"标记.
///
/// <para><b>配置</b>:<c>{程序目录}/TestStudio/logs/plan-approval.txt</c>
/// (<c>mode=ask|auto|block</c>,<c>timeoutSec=300</c>),也可用环境变量
/// <c>TESTSTUDIO_PLAN_APPROVAL_MODE</c> / <c>TESTSTUDIO_PLAN_APPROVAL_TIMEOUT</c> 覆盖
/// (CI 与门禁用环境变量,产品用文件).</para>
///
/// <para><b>为什么默认是 ask 而不是 auto</b>:默认自动放行等于把"人工审核"这个产品承诺
/// 悄悄去掉;默认 ask 只是"等人等到超时",人不在场时才降级,而且降级会留标记.</para>
/// </summary>
public static class PlanApprovalPolicy
{
    /// <summary>默认模式:等人,超时降级(不是直接放行).</summary>
    public const PlanApprovalMode DefaultMode = PlanApprovalMode.Ask;

    /// <summary>默认超时:5 分钟.短于这个值,正常审阅会被误判成"无人".</summary>
    public const int DefaultTimeoutSeconds = 300;

    public const int MinTimeoutSeconds = 1;
    public const int MaxTimeoutSeconds = 86_400;

    /// <summary>方案头里那句标记的固定片段.<b>判据靠它</b>(幂等,报告/门禁都认这一句).</summary>
    public const string UnreviewedMarker = "审核状态：**未人工审核**";

    private static readonly object Gate = new();

    private static PlanApprovalMode? _testMode;
    private static int? _testTimeout;
    private static string? _cachedRawMode;
    private static int _cachedTimeout;
    private static DateTime _cachedStamp = DateTime.MinValue;

    /// <summary>配置文件位置(与其它运行配置同根).</summary>
    public static string ConfigPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "plan-approval.txt");

    public static PlanApprovalMode Mode => Resolve().Mode;

    public static int TimeoutSeconds => Resolve().TimeoutSeconds;

    /// <summary>解析当前生效的模式与超时(环境变量 &gt; 文件 &gt; 默认).</summary>
    public static (PlanApprovalMode Mode, int TimeoutSeconds) Resolve()
    {
        lock (Gate)
        {
            if (_testMode is not null || _testTimeout is not null)
                return (_testMode ?? DefaultMode, Clamp(_testTimeout ?? DefaultTimeoutSeconds));

            // ① 环境变量(CI / 门禁 / 计划任务里最方便,不用改文件)
            var envMode = Environment.GetEnvironmentVariable("TESTSTUDIO_PLAN_APPROVAL_MODE");
            var envTimeout = Environment.GetEnvironmentVariable("TESTSTUDIO_PLAN_APPROVAL_TIMEOUT");
            if (!string.IsNullOrWhiteSpace(envMode))
                return (ParseMode(envMode), Clamp(ParseInt(envTimeout, DefaultTimeoutSeconds)));

            // ② 配置文件:按修改时间缓存,改完不用重启(这是运维最需要的性质)
            try
            {
                var info = new FileInfo(ConfigPath);
                if (!info.Exists)
                    return (DefaultMode, DefaultTimeoutSeconds);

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
                        if (key is "mode" or "approval") mode = value;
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
                // 配置文件坏了不能把生成卡死:退回默认(等人 + 5 分钟)
                return (DefaultMode, DefaultTimeoutSeconds);
            }
        }
    }

    /// <summary>
    /// 等人,但**有上限**.这是整个第 1 项的核心:
    /// <para><paramref name="prompt"/> 为 null(无 UI 宿主 / 弹窗失败)时按"无人"处理 ——
    /// 此时绝不能返回"等下去",否则 headless 场景又会变回永久挂起.</para>
    /// </summary>
    /// <param name="prompt">打开弹窗并返回用户决定;参数是本次超时秒数.返回 null 表示没有通道.</param>
    public static async Task<(HumanDecision Decision, ApprovalSource Source)> WaitAsync(
        Func<int, CancellationToken, Task<HumanDecision?>>? prompt,
        CancellationToken ct = default)
    {
        var (mode, timeoutSec) = Resolve();

        if (mode == PlanApprovalMode.Auto)
            return (AutoDecision(), ApprovalSource.Auto);

        if (prompt is null)
            return TimedOut(mode, timeoutSec);

        Task<HumanDecision?> decisionTask;
        try
        {
            decisionTask = prompt(timeoutSec, ct) ?? Task.FromResult<HumanDecision?>(null);
        }
        catch (Exception ex)
        {
            // 弹窗起不来 = 没有人能回答,走同一个降级路径(并且把原因说清楚)
            return TimedOut(mode, timeoutSec, $"审核弹窗不可用（{ex.Message}）");
        }

        var delayTask = Task.Delay(TimeSpan.FromSeconds(timeoutSec), ct);

        // 放弃等待时也要观察异常,否则弹窗线程上的异常会变成未处理异常弹窗
        _ = decisionTask.ContinueWith(static t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        var finished = await Task.WhenAny(decisionTask, delayTask).ConfigureAwait(false);

        if (finished == decisionTask)
        {
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();

            var decision = await decisionTask.ConfigureAwait(false);
            if (decision is null) return TimedOut(mode, timeoutSec, "没有可用的审核通道");

            var source = ParseSource(decision.ApprovalSource);
            return (decision, source == ApprovalSource.Blocked && decision.Approved
                ? ApprovalSource.Human          // 自相矛盾的组合(blocked 却 approved)按人工处理,不制造假标记
                : source);
        }

        // 走到这里 = 超时.取消要如实抛出,不能伪装成"无人值守放行"
        ct.ThrowIfCancellationRequested();
        return TimedOut(mode, timeoutSec);
    }

    /// <summary>超时/无通道时的决定:Ask/Auto 放行并标注,Block 不放行.</summary>
    private static (HumanDecision, ApprovalSource) TimedOut(
        PlanApprovalMode mode, int timeoutSec, string? reason = null)
    {
        if (mode == PlanApprovalMode.Block)
        {
            return (new HumanDecision
            {
                Approved = false,
                ApprovalSource = SourceToString(ApprovalSource.Blocked),
                Feedback = $"审核超时（{timeoutSec}s，{reason ?? "无人应答"}）：本任务要求人工签字，未获批准。",
            }, ApprovalSource.Blocked);
        }

        // ★ 条件表达式不能直接塞进插值里的 `:` 位置（CS8361），先算好再拼
        var suffix = string.IsNullOrWhiteSpace(reason) ? "" : "，" + reason;

        return (new HumanDecision
        {
            Approved = true,
            ApprovalSource = SourceToString(ApprovalSource.Timeout),
            Feedback = $"无人值守：等待人工审核超时（{timeoutSec}s{suffix}），按当前稿放行",
        }, ApprovalSource.Timeout);
    }

    private static HumanDecision AutoDecision() => new()
    {
        Approved = true,
        ApprovalSource = SourceToString(ApprovalSource.Auto),
        Feedback = "无人值守：配置为 auto，未请求人工审核，直接放行",
    };

    /// <summary>
    /// 把标记写进文档头.**幂等**:已经有这句就不再插一份
    /// (工作流与保存两处都会调,重复插入会让每跑一次多一行).
    /// </summary>
    public static string PrependMarker(string? content, ApprovalSource source, DateTime at)
    {
        if (string.IsNullOrWhiteSpace(content)) return content ?? "";

        var body = content!;

        // 人工审核过就不该有标记;若上一轮遗留了标记,这里顺手去掉(避免"改完还挂着旧标记")
        if (source == ApprovalSource.Human) return StripMarker(body);

        if (body.Contains(UnreviewedMarker, StringComparison.Ordinal)) return body;

        return MarkerText(source, at) + Environment.NewLine + Environment.NewLine + body;
    }

    /// <summary>方案头那句标记(含来源与时间,报告/日志能直接引用).</summary>
    public static string MarkerText(ApprovalSource source, DateTime at)
    {
        var why = source switch
        {
            ApprovalSource.Auto => "无人值守：未请求人工审核，直接放行",
            ApprovalSource.Blocked => "审核超时且配置为必须人工签字，未放行",
            _ => "无人值守：等待人工审核超时，按当前稿放行",
        };

        return $"> ⚠ {UnreviewedMarker}（{why}；时间 {at:yyyy-MM-dd HH:mm:ss}）。"
             + "本方案未经人工确认，使用前请复核结论与范围，不要把它当作已评审的基线。";
    }

    /// <summary>去掉历史标记(人工审核通过时用).</summary>
    public static string StripMarker(string content)
    {
        if (string.IsNullOrEmpty(content) || !content.Contains(UnreviewedMarker, StringComparison.Ordinal))
            return content;

        var lines = new List<string>();
        foreach (var line in content.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Contains(UnreviewedMarker, StringComparison.Ordinal)) continue;
            lines.Add(line);
        }

        // 去掉标记后可能留下连续空行,压成一个(只压标记造成的,不动正文格式)
        return string.Join("\n", lines).TrimStart('\n');
    }

    public static string SourceToString(ApprovalSource source) => source switch
    {
        ApprovalSource.Timeout => "timeout",
        ApprovalSource.Auto => "auto",
        ApprovalSource.Blocked => "blocked",
        _ => "human",
    };

    /// <summary>字符串 → 来源.认不出来按 human 处理:不认识的值不该被当成"已审核",
    /// 但也不该把一次真实的人工通过降级成"未审核"(方向相反的两件事).</summary>
    public static ApprovalSource ParseSource(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "timeout" => ApprovalSource.Timeout,
        "auto" => ApprovalSource.Auto,
        "blocked" => ApprovalSource.Blocked,
        _ => ApprovalSource.Human,
    };

    public static PlanApprovalMode ParseMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "auto" or "on" or "unattended" or "y" or "yes" or "true" => PlanApprovalMode.Auto,
        "block" or "strict" or "must" => PlanApprovalMode.Block,
        _ => PlanApprovalMode.Ask,
    };

    /// <summary>超时秒数夹取:0/负数没有意义(等于"永远无人"),过大等于没有上限.</summary>
    public static int Clamp(int seconds)
        => seconds <= 0 ? DefaultTimeoutSeconds
         : seconds < MinTimeoutSeconds ? MinTimeoutSeconds
         : seconds > MaxTimeoutSeconds ? MaxTimeoutSeconds
         : seconds;

    private static int ParseInt(string? raw, int fallback)
        => int.TryParse((raw ?? "").Trim(), out var v) ? v : fallback;

    /// <summary>测试用:锁定时序与模式(优先级高于环境变量与文件).</summary>
    public static void ConfigureForTests(PlanApprovalMode? mode, int? timeoutSeconds = null)
    {
        lock (Gate)
        {
            _testMode = mode;
            _testTimeout = timeoutSeconds;
        }
    }

    /// <summary>测试用:清掉所有缓存与覆盖.</summary>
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
