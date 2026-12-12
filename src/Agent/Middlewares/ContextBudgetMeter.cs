using Core.Helpers;
using System;
using System.IO;

namespace Agent.Middlewares;

/// <summary>
/// ★ 2026-11-15：历史回放 / 压缩预算的 **A/B 观测**（只落文件，不进 UI 日志）。
///
/// <para>背景：<c>AiModelLimits.HistoryCharBudget</c>（默认 12000）与
/// <c>CompactionSummarizeTokens</c>（默认 16384）早就可在「AI 配置」里逐模型调整，
/// 但一直**没有观测数据**：调小之后到底省了多少输入字符、代价是丢了几轮历史，
/// 全靠猜。用户此前明确只选了工具名单 / 动态挂载两项优化，③④「收紧默认值」没批，
/// 所以这里<b>一个默认值都不改</b>，只把每次回放的真实数字记下来，让 A/B 有据可依。</para>
///
/// <para>刻意克制：① 只写 <c>logs/ContextBudget/yyyyMMdd.log</c>，UI 仍只有一条
/// `[Token 汇总]`，不恢复刷屏；② 全包异常，观测失败绝不影响对话；
/// ③ 纯函数 <see cref="Format"/> 便于单测钉住字段口径。</para>
/// </summary>
public static class ContextBudgetMeter
{
    public const string LogSubDirectory = "ContextBudget";

    /// <summary>格式化一条观测行（时间由调用方给，便于单测断言）。</summary>
    /// <remarks>
    /// ★ 2026-11-15（C4）：末尾追加 `estTok=` —— 字符预算只是**三份输入之一**，
    /// 想判断"离端点窗口还有多远"必须看估算 token。换算比见
    /// <see cref="Core.Models.AiModelLimits.TokensPerChar"/>（0.6，偏高估一侧）。
    /// </remarks>
    public static string Format(DateTime at, int messageLimit, int tokenBudget, int summarizeTokens,
        int fetched, int kept, int tokensBefore, int tokensAfter,
        string? model = null, bool? trimmed = null)
        => $"{at:HH:mm:ss} limit={messageLimit} tokBudget={tokenBudget} summarize={summarizeTokens} " +
           $"fetched={fetched} kept={kept} tok={tokensBefore}->{tokensAfter} " +
           $"dropped={Math.Max(0, fetched - kept)} tokSaved={Math.Max(0, tokensBefore - tokensAfter)}" +
           // ★ 2026-12-02：`trim=1` 才是"提前轮换之后仍然撞墙"（TrimToBudget 真裁了东西）。
           //   tokSaved 分不开"轮换省下的"与"硬裁省下的"，调轮换比例必须看这个字段。
           (trimmed is null ? "" : $" trim={(trimmed.Value ? 1 : 0)}") +
           // ★ 2026-12-02：按模型调比例的前提是日志里能分清是哪个模型
           (string.IsNullOrWhiteSpace(model) ? "" : $" model={model}");

    /// <summary>每次历史回放学一条。绝不抛。</summary>
    public static void Record(int messageLimit, int tokenBudget, int summarizeTokens,
        int fetched, int kept, int tokensBefore, int tokensAfter,
        string? model = null, bool? trimmed = null)
    {
        try
        {
            var line = Format(DateTime.Now, messageLimit, tokenBudget, summarizeTokens,
                fetched, kept, tokensBefore, tokensAfter, model, trimmed);
            AppLogFiles.AppendLine(
                Path.Combine(LogSubDirectory, $"{DateTime.Now:yyyyMMdd}.log"), line);
        }
        catch { /* 旁路观测失败绝不能挡住模型请求 */ }
    }

    /// <summary>
    /// ★ 2026-12-02（C2）：**主动提前轮换**发生了一次。与 <see cref="Format"/> 同一份日志、
    /// 不同前缀（<c>ROTATE</c>），便于直接 grep 出"轮换频率 / 每次省了多少"。
    ///
    /// <para>为什么单独一条而不是塞进回放行：轮换是**低频事件**（每涨 25% 一次），
    /// 回放行是**每次请求一条**；混在一起就又要按字段过滤才能算频率。</para>
    /// </summary>
    public static string FormatRotation(DateTime at, int triggerPercent, int targetPercent,
        int tokensBefore, int tokensAfter, int turnsDropped, string? noteId, string? model = null)
        => $"{at:HH:mm:ss} ROTATE trigger={triggerPercent}% target={targetPercent}% " +
           $"tok={tokensBefore}->{tokensAfter} turns={turnsDropped} note={noteId ?? "-"}" +
           (string.IsNullOrWhiteSpace(model) ? "" : $" model={model}");

    /// <summary>记一次提前轮换。绝不抛。</summary>
    public static void RecordRotation(int triggerPercent, int targetPercent,
        int tokensBefore, int tokensAfter, int turnsDropped, string? noteId, string? model = null)
    {
        try
        {
            AppLogFiles.AppendLine(
                Path.Combine(LogSubDirectory, $"{DateTime.Now:yyyyMMdd}.log"),
                FormatRotation(DateTime.Now, triggerPercent, targetPercent,
                    tokensBefore, tokensAfter, turnsDropped, noteId, model));
        }
        catch { /* 同上：观测失败不影响对话 */ }
    }
}
