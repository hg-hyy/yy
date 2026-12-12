using System;
using System.IO;

namespace Core.Models;

/// <summary>无人值守作用域(2026-11-18,L2 第 3 项).</summary>
public enum UnattendedScope
{
    /// <summary>从不进无人值守:失败弹人工面板(本地调试用).</summary>
    Off,

    /// <summary>单条也无人值守:失败直接判红并继续(AI 调用 / 回归跑批的默认).</summary>
    Single,

    /// <summary>只有一次跑多条时才无人值守(历史行为,保守默认).</summary>
    Batch,
}

/// <summary>
/// 执行侧的无人值守策略(2026-11-18).
///
/// <para><b>它解决的具体问题</b>:过去判据是 <c>items.Count &gt; 1</c> —— 单条执行一律进交互模式,
/// 失败会先等 ChatAgent 指令,再回退本地人工面板.于是"只回归一条用例"这种最常见的
/// 夜间任务,恰好是唯一会等人的那种:没人点,它就停在那里.</para>
///
/// <para><b>为什么保留交互模式</b>:本地调一条用例时,人就在屏幕前,看到失败立刻能改;
/// 强制"判红继续"反而失去了介入机会.所以默认是 <see cref="UnattendedScope.Batch"/>,
/// 需要单条无人值守时由调用方(AI 工具)显式声明,或把配置改成 <c>single</c>.</para>
///
/// <para><b>配置</b>:<c>{程序目录}/TestStudio/logs/test-exec.txt</c>(<c>unattended=off|single|batch</c>);
/// 环境变量 <c>TESTSTUDIO_EXEC_UNATTENDED</c> 优先(CI / 计划任务用).</para>
/// </summary>
public static class TestExecPolicy
{
    /// <summary>默认:只有跑批才无人值守(保守;单条仍可被人介入).</summary>
    public const UnattendedScope DefaultScope = UnattendedScope.Batch;

    private static readonly object Gate = new();

    private static UnattendedScope? _testScope;
    private static string? _cachedRaw;
    private static DateTime _cachedStamp = DateTime.MinValue;

    public static string ConfigPath =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "test-exec.txt");

    public static UnattendedScope Scope => Resolve();

    /// <summary>解析当前生效的作用域(测试覆盖 &gt; 环境变量 &gt; 文件 &gt; 默认).</summary>
    public static UnattendedScope Resolve()
    {
        lock (Gate)
        {
            if (_testScope is { } forced) return forced;

            var env = Environment.GetEnvironmentVariable("TESTSTUDIO_EXEC_UNATTENDED");
            if (!string.IsNullOrWhiteSpace(env)) return ParseScope(env);

            try
            {
                var info = new FileInfo(ConfigPath);
                if (!info.Exists) return DefaultScope;

                if (info.LastWriteTimeUtc != _cachedStamp || _cachedRaw is null)
                {
                    string? raw = null;

                    foreach (var line in File.ReadAllLines(ConfigPath))
                    {
                        var text = line.Trim();
                        if (text.Length == 0 || text.StartsWith("#") || text.StartsWith("//")) continue;

                        var idx = text.IndexOf('=');
                        if (idx <= 0) continue;

                        var key = text[..idx].Trim().ToLowerInvariant();
                        if (key is "unattended" or "mode") raw = text[(idx + 1)..].Trim();
                    }

                    _cachedRaw = raw;
                    _cachedStamp = info.LastWriteTimeUtc;
                }

                return _cachedRaw is null ? DefaultScope : ParseScope(_cachedRaw);
            }
            catch
            {
                return DefaultScope;
            }
        }
    }

    /// <summary>
    /// 本轮到底进不进无人值守.<b>判据只此一处</b>——两个入口(AI 选跑 / 全量)都必须走它,
    /// 否则又会出现"这条路径会等人,那条不会"的分叉.
    /// </summary>
    /// <param name="explicitRequest">调用方(AI 工具)是否显式要求无人值守.</param>
    /// <param name="caseCount">本轮要跑多少条用例.</param>
    /// <param name="stepByStep">
    /// 界面/Agent 是否开了步进模式（2026-11-19）。
    /// <para><b>为什么必须参与判定</b>：步进的语义是"每步执行前由人放行"，
    /// 而无人值守的语义是"失败直接判红继续" —— 两者同时生效时，人明明在屏幕前，
    /// 失败却被立刻判死，步进调试的意义全没了（实测日志：14 条判"跑批默认无人值守"，
    /// 用户开着步进却拿到"失败直接判红"）。</para>
    /// <para>但 **调用方显式要求无人值守时仍以无人值守为准**：那是"没人在场"的承诺
    /// （定时任务/AI 跑批），此时把步进门开着只会永久停在放行上。
    /// 这种冲突由 <c>TestBridgeProvider</c> 跳过步进门并留痕，不在这里"静默忽略"。</para>
    /// </param>
    public static (bool Unattended, string Reason) Decide(bool explicitRequest, int caseCount, bool stepByStep = false)
    {
        var scope = Resolve();

        // off 优先于一切:本地调试时"我就想看到失败停下",不该被 AI 的请求覆盖
        if (scope == UnattendedScope.Off)
            return (false, "配置 unattended=off：失败转人工面板（本地调试）");

        // ★ 2026-11-19：显式无人值守优先于步进 —— 调用方说的是"没人在场"，
        //   这时守着步进门就是死等（定时任务最常见的挂死形态）。
        if (explicitRequest)
            return (true, stepByStep
                ? "调用方显式要求无人值守：本次忽略步进放行（没人在场时守着步进门会永久停住）"
                : "调用方显式要求无人值守");

        // ★ 2026-11-19：步进模式 = 人就在旁边，失败必须给介入机会。
        if (stepByStep)
            return (false, "步进模式：每步由人放行，失败转人工（不做批量判红）");

        if (scope == UnattendedScope.Single)
            return (true, "配置 unattended=single：单条也判红继续");

        return caseCount > 1
            ? (true, $"本批 {caseCount} 条：跑批默认无人值守")
            : (false, "单条执行：交互模式（失败可人工介入）");
    }

    public static UnattendedScope ParseScope(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "off" or "none" or "manual" or "0" or "false" => UnattendedScope.Off,
        "single" or "always" or "on" or "1" or "true" or "unattended" => UnattendedScope.Single,
        _ => UnattendedScope.Batch,
    };

    public static void ConfigureForTests(UnattendedScope? scope)
    {
        lock (Gate) _testScope = scope;
    }

    public static void ResetForTests()
    {
        lock (Gate)
        {
            _testScope = null;
            _cachedRaw = null;
            _cachedStamp = DateTime.MinValue;
        }
    }
}
