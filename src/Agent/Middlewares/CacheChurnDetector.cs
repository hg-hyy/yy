namespace Agent.Middlewares;

/// <summary>
/// ★★★ 2026-11-15（前缀缓存抖动告警）：把"每轮都按全价重算输入"这件事从**事后账单**
/// 变成**当场告警**。
///
/// <para><b>为什么需要</b>：前缀缓存是 token 账本里最大的一笔——命中时输入按折扣计费、
/// 且延迟更低。它唯一的天敌是<b>前缀变化</b>：工具清单每轮重排/增减、提示词里易变内容
/// 排在稳定内容之前、消息顺序抖动，任意一条都会让缓存整段作废。
/// 而这类问题在 UI 上完全不可见：对话照常、只是每轮都贵一截，只有月底账单能发现。</para>
///
/// <para><b>判据刻意保守</b>：只有端点<b>确实上报了</b>缓存字段（<c>cached_tokens</c> 之类）
/// 才参与判定——"没报"不等于"没命中"，很多中转端点根本不填这个字段。
/// 输入不足 <see cref="MinInputTokens"/> 的短请求也不参与（本来就没有缓存价值）。</para>
///
/// <para><b>告警节奏</b>：连续 <see cref="WarnAfterMisses"/> 轮未命中告一次，
/// 之后每 2 倍间隔再告一次——既不会漏，也不会把日志刷满。</para>
/// </summary>
public static class CacheChurnDetector
{
    /// <summary>低于这个输入量不判定：短请求可以不命中，属于正常现象。</summary>
    public const int MinInputTokens = 2_000;

    /// <summary>连续多少次未命中才告警。3 ≈ 排除"偶发一次前缀变化"。</summary>
    public const int WarnAfterMisses = 3;

    private static readonly object Gate = new();

    /// <summary>当前统计键（model|tag）：换模型或换用途就重新计数，避免互相污染。</summary>
    private static string _key = "";

    private static int _streak;
    private static int _hits;
    private static int _misses;
    private static int _warnings;

    /// <summary>记录一次请求的缓存表现。<paramref name="cacheReported"/> 为 false 时直接忽略。</summary>
    public static void Observe(string? model, string? tag, long inputTokens, long cacheHit, bool cacheReported)
    {
        if (!cacheReported) return;
        if (inputTokens < MinInputTokens) return;

        lock (Gate)
        {
            var key = $"{model}|{tag}";
            if (!string.Equals(key, _key, StringComparison.Ordinal))
            {
                _key = key;
                _streak = 0;
                _warnings = 0;
            }

            if (cacheHit > 0)
            {
                _hits++;
                _streak = 0;
                _warnings = 0;
                return;
            }

            _misses++;
            _streak++;

            if (_streak < WarnAfterMisses) return;
            // 首次在阈值处告警，之后每 WarnAfterMisses*2 次再告一次（3、9、15…）
            var shouldWarn = _warnings == 0 || _streak % (WarnAfterMisses * 2) == 0;
            if (!shouldWarn) return;
            _warnings++;

            var tools = ToolRoutingState.LastStaticSignature ?? "(未知，路由可能已关闭)";
            Core.Helpers.AppLogFiles.AppendLine(
                System.IO.Path.Combine("TokenUsage", $"{DateTime.Now:yyyyMMdd}.log"),
                $"{DateTime.Now:HH:mm:ss} [缓存未命中] {_streak} 轮连续 0 命中 | Model: {model} | Tag: {tag} "
                + $"| In: {inputTokens} | 工具集签名: {tools}");

            try
            {
                Core.Services.LogService.Instance.AddLog("CacheChurn",
                    $"前缀缓存连续 {_streak} 轮未命中（输入约 {inputTokens} tokens，{tag}）。"
                    + $"工具集签名 {tools}。常见根因：① 工具清单每轮变化；② 提示词里易变内容排在稳定内容之前；"
                    + "③ 端点未启用缓存。详见 logs/TokenUsage/ 同名日志。", "warning");
            }
            catch { /* 告警失败绝不能影响请求 */ }
        }
    }

    /// <summary>快照（测试与收尾汇报用）。</summary>
    public static (string Key, int Streak, int Hits, int Misses, int Warnings) Snapshot()
    {
        lock (Gate) return (_key, _streak, _hits, _misses, _warnings);
    }

    /// <summary>清空（测试与切换会话用）。</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _key = "";
            _streak = 0;
            _hits = 0;
            _misses = 0;
            _warnings = 0;
        }
    }
}
