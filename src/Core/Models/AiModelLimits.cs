namespace Core.Models;

/// <summary>
/// ★ 2026-11-14:模型侧"预算"的唯一真源——单次输出上限 + 历史回放预算.
///
/// <para><b>为什么要有它</b>:这两组数字原来散在三个地方硬编码:
/// ① `AgentFactory` 两处 <c>MaxOutputTokens = 名字含 glm ? 32768 : 8192</c>;
/// ② `VectorChatHistoryProvider` 的 `FetchLimit = 60` 与 `HistoryCharBudget = 12000`;
/// ③ 压缩管线的 <c>TokensExceed(0x4000 / 0x8000)</c>.
/// 想"把输出调小验证截断""长文档会话放大上下文"都得改代码重编译 —— 用户侧没有开关.
/// 现在统一收口到这里:<see cref="AiModel"/> 上留空即为默认值,填了就按填的走.</para>
///
/// <para><b>取值范围</b>:所有 setter 都是"&lt;= 0 视同未填",避免 UI 里误输 0 或负数
/// 把请求打成 max_tokens=0(多数端点直接 400,且报错原文完全指不到这里).</para>
/// </summary>
public static class AiModelLimits
{
    /// <summary>非 GLM 模型的单次输出默认值(deepseek-v4-flash / qwen3-max 官方上限 8192,超了部分端点 400).</summary>
    public const int DefaultMaxOutputTokens = 8192;

    /// <summary>GLM 系默认值:推理模型的 reasoning_content 计入 completion_tokens,8192 会被思考挤占成半截 JS.</summary>
    public const int GlmMaxOutputTokens = 32768;

    /// <summary>回放历史默认条数(原 VectorChatHistoryProvider.FetchLimit).</summary>
    public const int DefaultHistoryMessageLimit = 60;

    /// <summary>
    /// 回放历史默认字符预算.
    ///
    /// <para><b>★★★ 单位是"字符",而且只覆盖历史这一份(审计 C4,2026-11-15)</b>:
    /// 一次真实请求的输入 = <c>instructions</c> + <c>tools schema</c> + <c>历史</c>;
    /// 本预算**只管第三项**,前两项由提示词体积与工具挂载数决定(见工具路由的
    /// <c>monotonic</c> 单调挂载),输出另由 <see cref="DefaultMaxOutputTokens"/> 约束.
    /// 想按 token 直觉调参时用 <see cref="EstimateTokens"/> 换算,别看字符数直接猜.</para>
    /// </summary>
    public const int DefaultHistoryCharBudget = 12000;

    /// <summary>
    /// 字符 → token 的**保守**估算比(0.6 token/字符).
    ///
    /// <para>取值理由:中文在主流分词器下约 0.6~1 token/字,英文/代码更低;
    /// 取 0.6 是<strong>偏向高估</strong>的一侧 —— 高估只会让我们更早开始裁剪(安全),
    /// 低估会让请求撞端点窗口(直接 400).精确值要接真分词器,见
    /// <c>CompactionMessageIndex.Create(messages, tokenizer)</c>;在那之前不要假装它是准的.</para>
    /// </summary>
    public const double TokensPerChar = 0.6;

    /// <summary>字符数 → 估算 token 数(向上取整;&lt;=0 视为 0).</summary>
    public static int EstimateTokens(int chars)
        => chars <= 0 ? 0 : (int)Math.Ceiling(chars * TokensPerChar);

    /// <summary>
    /// ★★★ 2026-12-04（P1-6）：回放历史的**默认 token 预算**。
    ///
    /// <para>取 8000 的理由：旧默认是 12000 <b>字符</b>，按 0.6 的保守比约等于 7200 token，
    /// 取整到 8000 略宽一点。换成 token 判定后：</para>
    /// <list type="bullet">
    /// <item>中文会话 ≈ 8000 字（比旧行为略严，因为旧实现允许 12000 字）；</item>
    /// <item>日志 / 代码 / JSON ≈ 32000 字符（比旧行为宽 2.7 倍，那部分本来就被过度保守地裁掉了）。</item>
    /// </list>
    ///
    /// <para>需要更长历史就配 <see cref="AiModel.HistoryTokenBudget"/>；这是"内容长度"，
    /// 与端点窗口无关（窗口还要减去 instructions 与 tools schema）。</para>
    /// </summary>
    public const int DefaultHistoryTokenBudget = 8000;

    /// <summary>
    /// 历史预算换算成 token（判定用的就是它）。
    ///
    /// <para>优先级：<see cref="AiModel.HistoryTokenBudget"/> 显式配置 &gt;
    /// <see cref="AiModel.HistoryCharBudget"/> 按 0.6 换算（保留老配置的保守意图）&gt;
    /// <see cref="DefaultHistoryTokenBudget"/>。</para>
    ///
    /// <para>★ 为什么 char 配置用 0.6 而不是 <see cref="TokenEstimator.EstimateFromCharCount"/>：
    /// 0.6 是旧实现一直用的比例，换算后行为与改动前最接近；0.25（英文比）会让老配置突然收紧 2.4 倍。</para>
    /// </summary>
    public static int HistoryTokenBudget(AiModel? model)
    {
        if (model?.HistoryTokenBudget is > 0) return model.HistoryTokenBudget.Value;
        if (model?.HistoryCharBudget is > 0) return EstimateTokens(model.HistoryCharBudget.Value);
        return DefaultHistoryTokenBudget;
    }

    // ── 压缩管线(PipelineCompactionStrategy)四道闸 ───────────────────────────
    // 原值全部硬编码在 AgentFactory.CreateChatAgent 里(7 / 0x4000 / 10 / 0x8000).
    // 四者是"由轻到重"递进的:折叠旧工具组 → LLM 摘要 → 只留最近 N 轮 → 硬截断.
    //
    // ★★★ 单位警告(审计 C6,2026-11-15):下面两个 `*Tokens` 名字里的"token"是**估算单位**
    //   —— 框架的 `CompactionMessageGroup.TokenCount` 在没传 tokenizer 时按
    //   **UTF-8 字节数 / 4** 算(`CompactionMessageIndex.Create(messages, tokenizer: null)`).
    //   我们没传 tokenizer,所以它**不是**真实分词器的 token:
    //     · 中文 1 字 = 3 字节 ≈ 0.75 估算 token,而真分词器约 0.6~1 token/字(偏接近);
    //     · 代码 / JSON / 日志的英文比例高,估算值会**明显低于**真实 token(偏差另一方向).
    //   结论:**不要按"窗口 128k 就设 100k"来调这两个值**.按经验倍率调,或先接真分词器.

    /// <summary>工具结果折叠:消息数超过该值就把旧工具调用组压成一句话(单位:条,无歧义).</summary>
    public const int DefaultCompactionToolResultMessages = 7;

    /// <summary>LLM 摘要触发阈值.★ 单位 = UTF-8 字节/4 的**估算 token**,不是真分词器(见上方单位警告).</summary>
    public const int DefaultCompactionSummarizeTokens = 16384;

    /// <summary>滑动窗口:只保留最近 N 轮用户对话.</summary>
    public const int DefaultCompactionSlidingTurns = 10;

    /// <summary>紧急截断阈值.★ 单位同 <see cref="DefaultCompactionSummarizeTokens"/>:估算 token.</summary>
    public const int DefaultCompactionTruncateTokens = 32768;

    /// <summary>单次输出上限:显式配置优先,否则按模型名分档.</summary>
    public static int MaxOutputTokens(AiModel? model)
    {
        if (model?.MaxOutputTokens is > 0) return model.MaxOutputTokens.Value;
        return MaxOutputTokensForName(model?.Model);
    }

    /// <summary>
    /// 只按模型名分档(子 Agent 可用 descriptor.Model 覆盖父的模型名,
    /// 此时配置里的显式值属于父模型,不能张冠李戴).
    /// </summary>
    public static int MaxOutputTokensForName(string? modelName)
        => IsGlm(modelName) ? GlmMaxOutputTokens : DefaultMaxOutputTokens;

    // ── ★★★ 2026-11-17:上下文窗口 + 输出预算联动 ─────────────────────────────
    //
    // 旧状态:输出上限只按模型名分档(GLM 32768 / 其它 8192),与"这次输入有多大"无关.
    // 于是一定会出现"输入 12 万 + 输出 3.2 万 > 窗口 12.8 万"的请求,端点直接 400,
    // 而 400 的原文只会说参数非法,指不到"本地输出上限没跟着输入变".
    // 现在:由 AiModel 显式配置 > 名字默认,且**每次请求**按估算输入把输出压到剩余窗口内.

    /// <summary>上下文窗口默认值:主流国产端点(GLM / DeepSeek / Qwen)都是 128k 一档.</summary>
    public const int DefaultContextWindowTokens = 128_000;

    /// <summary>输出预算向下取整时的地板值:低于它模型基本说不出完整步骤,不如让它早报错.</summary>
    public const int MinOutputTokens = 512;

    /// <summary>留给"工具结果回传后下一轮输入又长了一截"的安全余量下限.</summary>
    public const int MinSafetyMargin = 512;

    /// <summary>
    /// 该模型的上下文窗口:显式配置优先,否则 128k.
    /// <para>刻意**不按模型名分档放大**(例如给 GLM 判 200k):判大了一旦实际只有 128k,
    /// 表现是"偶发 400 / 莫名其妙的截断",比"早一点压输出"难查得多.</para>
    /// </summary>
    public static int ContextWindowTokens(AiModel? model)
        => model?.ContextWindowTokens is > 0 ? model.ContextWindowTokens.Value : DefaultContextWindowTokens;

    /// <summary>
    /// 把单次输出上限压进剩余窗口.<paramref name="configured"/> 是用户/名字分档给的上限.
    ///
    /// <para><b>公式</b>:<c>可用 = 窗口 − 估算输入 − 余量</c>;余量取
    /// <c>max(512, 窗口/50)</c>(2%)——工具结果回传后输入还会再长一截,
    /// 贴着窗口边界算等于下一轮就撞墙.</para>
    ///
    /// <para><b>为什么地板是 512 而不是 0</b>:剩余不足时正确的动作是**去压缩历史**
    /// (压缩阈值那四道闸).这里返回一个能说话的下限并让 <paramref name="capped"/> 为 true,
    /// 调用方据此记一条 warning:真正需要调的是压缩阈值,而不是把输出压到 0.</para>
    /// </summary>
    /// <param name="capped">true = 输出被压过(调用方据此记日志,避免静默改参数).</param>
    public static int EffectiveMaxOutputTokens(
        int configured, int estimatedInputTokens, int contextWindow, out bool capped)
    {
        if (configured <= 0) configured = DefaultMaxOutputTokens;
        if (contextWindow <= 0)
        {
            capped = false;
            return configured;
        }

        var margin = Math.Max(MinSafetyMargin, contextWindow / 50);
        var available = contextWindow - Math.Max(0, estimatedInputTokens) - margin;

        if (available < MinOutputTokens)
        {
            capped = true;
            return MinOutputTokens;
        }

        if (available >= configured)
        {
            capped = false;
            return configured;
        }

        capped = true;
        return (int)available;
    }

    /// <summary>回放历史条数上限:显式配置优先,否则 60.</summary>
    public static int HistoryMessageLimit(AiModel? model)
        => model?.HistoryMessageLimit is > 0 ? model.HistoryMessageLimit.Value : DefaultHistoryMessageLimit;

    /// <summary>回放历史字符预算:显式配置优先,否则 12000.</summary>
    public static int HistoryCharBudget(AiModel? model)
        => model?.HistoryCharBudget is > 0 ? model.HistoryCharBudget.Value : DefaultHistoryCharBudget;

    // ── ★★★ 2026-12-02（C2）：主动提前轮换 ────────────────────────────────────
    //
    // 旧状态：轮换只在**撞上预算之后**发生（TrimToBudget 裁掉的那段才转存）。
    // 代价是"每加一轮就从头削一轮"：每次请求的 prompt 前缀都在变（缓存全失效），
    // 而且每次裁一点就存一条笔记 —— 一场长会话能存出几十条碎片笔记。
    //
    // 现在：用到 <see cref="DefaultHistoryRotationTriggerPercent"/> 就**一次性**把最旧的若干整轮
    // 转存出去，留出 <see cref="RotationHysteresisPercent"/> 的余量。效果：
    //   ① 前缀在这段余量内保持稳定（同一份历史 + 同一个桩 ⇒ 逐字相同，前缀缓存能命中）；
    //   ② 轮换次数从"每轮一次"降到"每涨 25% 一次"；
    //   ③ 裁点永远落在**整轮边界**，不必依赖 TrimToBudget 的配对补偿去救场。

    /// <summary>
    /// 提前轮换的默认触发比例（占历史字符预算的百分比）。
    ///
    /// <para><b>为什么是 75 而不是"感觉差不多"</b>：这是由**余量需求**反推出来的，不是拍的。
    /// 触发后要留出 <see cref="RotationHysteresisPercent"/>=25% 的余量，因为：
    /// ① 一轮工具密集的对话（十几次工具回执）在本项目实测能吃掉几千字符，
    ///    余量太小 ⇒ 下一轮又触发，等于没做提前轮换；
    /// ② 余量 = 预算的 1/4，正好等于 <c>TrimToBudget</c> 里"配对补偿最多往前挪
    ///    <c>max(budget/4, 200)</c>"那个额度 —— 两边同量级，才不会被"补偿"把刚腾出的空间吃掉。</para>
    ///
    /// <para>它是**可配的**（AI 配置里逐模型填），不是写死的经验值：真正的调参依据是
    /// <c>logs/ContextBudget/yyyyMMdd.log</c> 里 <c>ROTATE</c> 行的触发频率与
    /// <c>charsSaved</c>（见 <c>ContextBudgetMeter</c>）。</para>
    /// </summary>
    public const int DefaultHistoryRotationTriggerPercent = 75;

    /// <summary>
    /// 触发后要腾出的余量（百分点）。<b>滞回</b>：没有它，每次请求都会在阈值附近反复轮换，
    /// 笔记数量与 prompt 前缀抖动都会翻倍。
    /// </summary>
    public const int RotationHysteresisPercent = 25;

    /// <summary>允许的最小触发比例：低于它等于"历史刚开始就轮换"，模型会看不到刚说过的话。</summary>
    public const int MinHistoryRotationTriggerPercent = 50;

    /// <summary>100 = 关闭提前轮换（退回"撞上预算才裁"的旧行为）。</summary>
    public const int HistoryRotationDisabled = 100;

    /// <summary>
    /// 提前轮换触发比例：显式配置优先，否则 75；夹在 [50, 100]。
    /// <para>100 表示**关闭**（旧行为）。&lt;=0 视同未填（与其它预算字段同口径）。</para>
    /// </summary>
    public static int HistoryRotationTriggerPercent(AiModel? model)
        => ClampRotationTriggerPercent(
            model?.HistoryRotationTriggerPercent is > 0
                ? model.HistoryRotationTriggerPercent.Value
                : DefaultHistoryRotationTriggerPercent);

    /// <summary>把一个"想填的比例"夹进合法区间（UI 输入 / 构造参数都要过它）。</summary>
    public static int ClampRotationTriggerPercent(int configured)
    {
        if (configured <= 0) configured = DefaultHistoryRotationTriggerPercent;
        if (configured >= HistoryRotationDisabled) return HistoryRotationDisabled;
        return Math.Clamp(configured, MinHistoryRotationTriggerPercent, HistoryRotationDisabled);
    }

    /// <summary>轮换后要降到多少（= 触发比例 − 滞回，地板 30%）。</summary>
    public static int HistoryRotationTargetPercent(int triggerPercent)
        => Math.Max(30, triggerPercent - RotationHysteresisPercent);

    public static int CompactionToolResultMessages(AiModel? model)
        => model?.CompactionToolResultMessages is > 0
            ? model.CompactionToolResultMessages.Value
            : DefaultCompactionToolResultMessages;

    public static int CompactionSummarizeTokens(AiModel? model)
        => model?.CompactionSummarizeTokens is > 0
            ? model.CompactionSummarizeTokens.Value
            : DefaultCompactionSummarizeTokens;

    public static int CompactionSlidingTurns(AiModel? model)
        => model?.CompactionSlidingTurns is > 0
            ? model.CompactionSlidingTurns.Value
            : DefaultCompactionSlidingTurns;

    /// <summary>
    /// 紧急截断阈值:显式配置优先,否则 32768.
    /// ★ 强制大于摘要阈值——截断若早于摘要触发,"先摘要再截断"的递进就变成"永远只截断",
    /// 用户会看到模型突然失忆(摘要那道闸根本没机会跑).这里就地抬到"摘要 × 2".
    /// </summary>
    public static int CompactionTruncateTokens(AiModel? model)
    {
        var configured = model?.CompactionTruncateTokens is > 0
            ? model.CompactionTruncateTokens.Value
            : DefaultCompactionTruncateTokens;
        var summarize = CompactionSummarizeTokens(model);
        return configured > summarize ? configured : summarize * 2;
    }

    /// <summary>
    /// 截断阈值是否被自动抬过(UI/日志用:告诉用户"你填的 8000 已被抬到 32768",
    /// 否则他会以为配置没生效).
    /// </summary>
    public static bool CompactionTruncateWasAdjusted(AiModel? model)
        => model?.CompactionTruncateTokens is > 0
           && model.CompactionTruncateTokens.Value <= CompactionSummarizeTokens(model);

    /// <summary>
    /// 是否 GLM 系(按模型名判断,与历史实现同口径).
    /// 端点判断另有一套(bigmodel.cn / z.ai),那个属于协议兼容,不是预算.
    /// </summary>
    public static bool IsGlm(string? modelName)
        => (modelName ?? "").Contains("glm", StringComparison.OrdinalIgnoreCase);
}
