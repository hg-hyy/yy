namespace Core.Models;

/// <summary>
/// ★★★ 2026-11-17:**分段 token 估算 + 按模型自校准**——替代"字符数 × 0.6"这一条拍脑袋比.
///
/// <para><b>为什么不再用 chars×0.6</b>:那一个常数把三件不同的事混成一件——
/// 中文(1 字 ≈ 0.6~1 tok),英文散文(4 字符 ≈ 1 tok),代码/JSON(标点各自成 token,
/// 4 字符可能 = 2~3 tok).同一条 12000 字符的预算,在中文对话里还剩 3k,
/// 在日志/代码里已经超了.压缩阈值上表现成"有时压得太早,有时压根不触发",
/// 而调参的人以为是自己没调对.</para>
///
/// <para><b>为什么不接真分词器</b>:本产品主用 GLM / DeepSeek / Qwen,它们的词表既不公开
/// 也不随包分发;装 cl100k 的词表只是换一个"别人的 tokenizer"来猜同样的东西,还会引入
/// 5MB 词表与一次 restore 依赖.<b>能自校准的估算器比装错词表更准</b>:每次模型响应都带回
/// 真实 <c>InputTokenCount</c>,把它与本地估算的比值按 EWMA 收敛到该模型的实际分词密度,
/// 4~5 次请求就能把系统偏差压到几个百分点以内(这正是本项目要的精度:判"该不该压缩",
/// 不是给账单做审计).</para>
///
/// <para><b>为什么留在内存不落盘</b>:落盘要定日志根目录,而 Core 不许依赖 Shared 的路径规则
/// (两份规则必然漂移).这个比值每次进程重启重学一遍的代价是"前几次请求偏保守",
/// 而偏保守只会让我们**更早**压缩——安全方向.</para>
///
/// <para><b>校准的边界</b>:样本 &lt; <see cref="MinSampleTokens"/> 不入账(小请求的
/// 固定开销占比太高,会把比值带偏);比值超出 <c>0.2~5</c> 视为异常样本丢弃
/// (端点把缓存 token 混进 input 之类的脏数据不能污染校准).</para>
/// </summary>
public static class TokenEstimator
{
    /// <summary>低于这个量不参与校准:短请求里固定开销(角色/格式标记)占比高.</summary>
    public const int MinSampleTokens = 256;

    /// <summary>校准比的下限:低于它说明估算高估了 2.5 倍以上,多半是脏样本而不是真的.</summary>
    public const double MinRatio = 0.4;

    /// <summary>校准比的上限:高于它说明估算漏算了一整块(例如多模态),先别让它无限放大.</summary>
    public const double MaxRatio = 1.6;

    /// <summary>EWMA 平滑系数:0.25 ⇒ 约 5 次样本收敛到新水平,又不被单次抖动带跑.</summary>
    private const double Alpha = 0.25;

    private sealed class Sample
    {
        public double Ratio = 1.0;
        public int Count;
    }

    private static readonly object Gate = new();

    private static readonly Dictionary<string, Sample> _samples = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 估算一段文本的 token 数.<paramref name="model"/> 非空时套用该模型的校准比.
    /// </summary>
    public static int Estimate(string? text, string? model = null)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var raw = SegmentTokens(text);
        var ratio = RatioFor(model);
        if (Math.Abs(ratio - 1.0) < 0.005) return raw;

        return (int)Math.Ceiling(raw * ratio);
    }

    /// <summary>
    /// 纯分段计数(不做校准).**这是唯一的分词真源**,测试直接钉它.
    ///
    /// <para>分段规则按"BPE 会把这些切成几个 token"来定,一律**取偏高一侧**:
    /// 高估只会让我们更早压缩(安全),低估会把请求顶到端点窗口上(直接 400).</para>
    /// </summary>
    public static int SegmentTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var tokens = 0;
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            // 代理对(emoji / 生僻字):至少 2 token,别按 1 个 char 算
            if (char.IsHighSurrogate(c))
            {
                tokens += 2;
                i += 2;
                continue;
            }

            // CJK / 全角:1 token/字(真实分词器约 0.6~1,取上界)
            if (IsCjk(c))
            {
                tokens++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                var n = RunLength(text, ref i, char.IsWhiteSpace);
                tokens += Math.Max(1, (n + 3) / 4);
                continue;
            }

            // 数字:3 位一组(BPE 里 1234 → "123"+"4")
            if (char.IsDigit(c))
            {
                var n = RunLength(text, ref i, char.IsDigit);
                tokens += Math.Max(1, (n + 2) / 3);
                continue;
            }

            // 标识符/英文单词:4 字符 1 token,且至少 1("a" 也是 1 token)
            if (IsWordChar(c))
            {
                var n = RunLength(text, ref i, IsWordChar);
                tokens += Math.Max(1, (n + 3) / 4);
                continue;
            }

            // 标点,括号,运算符:BPE 里几乎各自独占一个 token
            tokens++;
            i++;
        }

        return tokens;
    }

    /// <summary>某个模型当前的校准比(未校准时 1.0).</summary>
    public static double RatioFor(string? model)
    {
        var key = Key(model);
        lock (Gate) return _samples.TryGetValue(key, out var s) ? s.Ratio : 1.0;
    }

    /// <summary>
    /// 用一次真实用量校准:<paramref name="actualInputTokens"/> 来自端点上报的
    /// <c>InputTokenCount</c>,<paramref name="estimated"/> 是发请求前本地估算的同一份输入.
    ///
    /// <para>只调比值,不改分段规则——这样"同一个比值"能同时服务压缩阈值与输出预算,
    /// 而不是两条路径各自长出一套魔法数.</para>
    /// </summary>
    public static void Observe(string? model, long estimated, long actualInputTokens)
    {
        if (estimated < MinSampleTokens || actualInputTokens < MinSampleTokens) return;

        var observed = actualInputTokens / (double)estimated;
        if (observed < 0.2 || observed > 5.0) return;   // 脏样本(缓存混入 / 多模态未计)不入账

        var key = Key(model);
        lock (Gate)
        {
            if (!_samples.TryGetValue(key, out var s))
            {
                s = new Sample();
                _samples[key] = s;
            }

            s.Count++;
            // 首个样本直接落地(别让 1.0 拖 5 轮才靠近真相),之后 EWMA
            s.Ratio = s.Count == 1
                ? Math.Clamp(observed, MinRatio, MaxRatio)
                : Math.Clamp(s.Ratio * (1 - Alpha) + observed * Alpha, MinRatio, MaxRatio);
        }
    }

    /// <summary>当前校准状态(日志 / 测试用).</summary>
    public static (double Ratio, int Samples) Snapshot(string? model)
    {
        var key = Key(model);
        lock (Gate) return _samples.TryGetValue(key, out var s) ? (s.Ratio, s.Count) : (1.0, 0);
    }

    /// <summary>清空校准(测试与"换端点"时用).</summary>
    public static void Reset()
    {
        lock (Gate) _samples.Clear();
    }

    private static string Key(string? model) => (model ?? "").Trim();

    private static int RunLength(string text, ref int i, Func<char, bool> predicate)
    {
        var start = i;
        while (i < text.Length && predicate(text[i])) i++;
        return i - start;
    }

    private static bool IsWordChar(char c)
        => c == '_' || (c < 128 && char.IsLetterOrDigit(c));

    /// <summary>CJK / 假名 / 全角符号:这些字符在 BPE 里基本一字一 token.</summary>
    private static bool IsCjk(char c)
        => (c >= 0x2E80 && c <= 0x9FFF)     // 部首扩展 … CJK 统一汉字
        || (c >= 0xF900 && c <= 0xFAFF)     // 兼容汉字
        || (c >= 0xFF00 && c <= 0xFFEF)     // 全角标点/字母
        || (c >= 0x3040 && c <= 0x30FF)     // 平假名/片假名
        || (c >= 0xAC00 && c <= 0xD7AF);    // 谚文
}
