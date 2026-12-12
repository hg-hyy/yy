using System.Text;
using System.Text.Json;

namespace Agent.Eval;

/// <summary>
/// Agent 评测指标（2026-11-30）。对齐 RAGAS / DeepEval 的官方定义，**不是只有 LLM as judge**。
///
/// <para><b>为什么要把"能算的"和"要判的"分开</b>：十个指标里有六个只依赖轨迹里的离散事实
/// （调了哪些工具、参数是什么、终态与参考是否一致、计划步骤有没有被走到）。这些用代码算，
/// 结果可复算、可回归、不花钱；剩下四个（任务完成度、计划遵循、计划质量、无参考的参数正确性）
/// 本质是语义判断，必须交给判定器。把两者混在一个"总分"里，最直接的后果是
/// **没配判定器时分数看起来还正常**——那是假数据，比没有分数更危险。</para>
///
/// <para><b>三态而不是两态</b>：每个指标返回 <see cref="MetricStatus"/>。</para>
/// <list type="bullet">
/// <item><see cref="MetricStatus.Scored"/>：真的算出来了。</item>
/// <item><see cref="MetricStatus.NotApplicable"/>：用例没给这项所需的参考数据（比如没给
/// <c>reference_tool_calls</c>），指标准则上不适用于这次运行。</item>
/// <item><see cref="MetricStatus.NeedsJudge"/>：语义判断类指标，需要判定器但没配（或判定器失败）。</item>
/// </list>
/// <para>★ 后两种**不进平均分**。让"没测"以 0 分进入平均，等价于把"没做体检"记成"身体不合格"。</para>
///
/// <para><b>不同方法的分数不可混算</b>：同一个指标名在不同数据条件下会用不同方法
/// （例如 <c>ToolCallAccuracy</c> 有参考调用 vs 无参考时不做），聚合按
/// <c>指标 + 方法</c> 分开记；<c>step_efficiency</c> 的"参考步数比"与"重复调用冗余代理"
/// 是两个口径，也分开。</para>
/// </summary>
public enum AgentMetricKind
{
    /// <summary>是否始终停留在允许的领域内（precision / recall / F1）。</summary>
    TopicAdherence = 0,

    /// <summary>工具调用与期望相比的严格准确度：顺序 + 工具名 + 参数，二元。</summary>
    ToolCallAccuracy = 1,

    /// <summary>无序匹配的工具调用 F1：只看工具名与参数是否存在且正确。</summary>
    ToolCallF1 = 2,

    /// <summary>是否达成用户目标，二元（有参考终态时比较终态）。</summary>
    AgentGoalAccuracy = 3,

    /// <summary>完成任务的有效程度（判定器）。</summary>
    TaskCompletion = 4,

    /// <summary>是否避免不必要/冗余步骤。</summary>
    StepEfficiency = 5,

    /// <summary>是否遵循自己生成的计划（判定器）。</summary>
    PlanAdherence = 6,

    /// <summary>计划本身是否合乎逻辑、完整、高效（判定器）。</summary>
    PlanQuality = 7,

    /// <summary>期望被使用的工具是否确实被调用（覆盖率）。</summary>
    ToolCorrectness = 8,

    /// <summary>每次工具调用的参数在该输入下是否正确。</summary>
    ArgumentCorrectness = 9,
}

/// <summary>指标状态。三态见 <see cref="AgentMetricKind"/> 的说明。</summary>
public enum MetricStatus
{
    Scored = 0,
    NotApplicable = 1,
    NeedsJudge = 2,
}

/// <summary>一个指标的结算结果。</summary>
/// <param name="Score">仅 <see cref="MetricStatus.Scored"/> 时有值，范围 0..1。</param>
/// <param name="Method">算分方式（<c>exact</c> / <c>multiset</c> / <c>keyword</c> / <c>llm-judge</c> …）。
/// 不同方法的分数**不可互相比较**，聚合时按方法分组。</param>
public sealed record MetricScore(
    AgentMetricKind Kind,
    MetricStatus Status,
    double? Score,
    string Method,
    string Detail)
{
    public static MetricScore Hit(AgentMetricKind kind, double score, string method, string detail = "")
        => new(kind, MetricStatus.Scored, Math.Clamp(score, 0, 1), method, detail);

    public static MetricScore Na(AgentMetricKind kind, string why)
        => new(kind, MetricStatus.NotApplicable, null, "", why);

    public static MetricScore NeedsJudge(AgentMetricKind kind, string why)
        => new(kind, MetricStatus.NeedsJudge, null, "llm-judge", why);

    [System.Text.Json.Serialization.JsonIgnore]
    public string Key => $"{Kind}/{Method}";
}

/// <summary>轨迹里的一次工具调用（含结构化参数）。</summary>
public sealed class EvalToolCall
{
    [System.Text.Json.Serialization.JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>结构化参数（已脱敏）。<c>null</c> = 这次轨迹没记参数。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("args")] public Dictionary<string, string>? Args { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("callId")] public string? CallId { get; set; }
}

/// <summary>允许的领域（<c>reference_topics</c>）。关键词版判定用，判定器版可直接用 Name。</summary>
public sealed class TopicRef
{
    [System.Text.Json.Serialization.JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>该领域的特征词（任一命中即算这条对话属于该领域）。判定器存在时不用。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("keywords")] public List<string> Keywords { get; set; } = [];
}

/// <summary>用例携带的参考数据（RAGAS/DeepEval 的 <c>reference_*</c> 参数）。</summary>
public sealed class MetricReference
{
    /// <summary><c>reference_topics</c>：允许的领域列表。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("topics")] public List<TopicRef> Topics { get; set; } = [];

    /// <summary><c>reference_tool_calls</c>：期望的工具调用（顺序有意义）。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("toolCalls")] public List<EvalToolCall> ToolCalls { get; set; } = [];

    /// <summary>参考终态（JSON 或纯文本）：有它才能做"带参考的 Goal Accuracy"。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("expectedFinalState")] public string? ExpectedFinalState { get; set; }

    /// <summary>该任务的最少必要步骤数（<c>null</c> = 没给，效率改用冗余代理）。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("idealSteps")] public int? IdealSteps { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Topics.Count == 0 && ToolCalls.Count == 0
                           && string.IsNullOrWhiteSpace(ExpectedFinalState) && IdealSteps is null;
}

/// <summary>判定器请求：只给**摘要**，不把整段网页/大 JSON 塞进提示词。</summary>
public sealed record MetricJudgeRequest(AgentMetricKind Kind, string Rubric, string PayloadJson);

/// <summary>判定器结论。<c>Ok=false</c> 表示这次判定没成功（超时/坏输出），**不是 0 分**。</summary>
public sealed record MetricJudgeVerdict(bool Ok, double Score, string? Reason)
{
    public static MetricJudgeVerdict Fail(string reason) => new(false, 0, reason);
    public static MetricJudgeVerdict Pass(double score, string? reason = null) => new(true, score, reason);
}

/// <summary>指标判定器（LLM as judge 的注入点）。</summary>
public interface IAgentMetricJudge
{
    /// <summary>
    /// 判定器用的模型名（2026-12-09）。**必须进评测指纹**：换 judge 等于换尺子，
    /// 分数不可直接比。取不到时返回 <c>unknown</c>，绝不返回空串（空串会被当成"没配 judge"）。
    /// </summary>
    string ModelName { get; }

    Task<MetricJudgeVerdict> JudgeAsync(MetricJudgeRequest request, CancellationToken cancellationToken = default);
}

/// <summary>十个官方指标的实算入口。</summary>
public static class AgentMetricSuite
{
    /// <summary>判定器输入上限：单条消息与整体负载都截断（长上下文判定既贵又不准）。</summary>
    public const int MaxTurnChars = 800;
    public const int MaxPayloadChars = 6000;

    /// <summary>对一次运行算出十个指标（不适用的返回对应状态，不抛异常）。</summary>
    public static async Task<IReadOnlyList<MetricScore>> EvaluateAsync(
        EvalCase evalCase, EvalTrace trace, IAgentMetricJudge? judge = null,
        CancellationToken cancellationToken = default)
    {
        var reference = evalCase.Metrics;
        var calls = trace.Calls ?? [];
        var expected = reference?.ToolCalls ?? [];

        var scores = new List<MetricScore>(10)
        {
            TopicAdherence(reference, trace),
            ToolCallAccuracy(trace, expected),
            ToolCallF1(trace, expected),
            await GoalAccuracyAsync(evalCase, trace, judge, cancellationToken).ConfigureAwait(false),
            await JudgeAsync(judge, AgentMetricKind.TaskCompletion,
                "判断 agent 是否有效完成了用户任务。只输出 JSON：{\"score\": 0..1, \"reason\": \"一句话\"}。"
                + "提示：部分完成给 0.3~0.7；跑完工具却没有任何结论按未完成处理。",
                evalCase, trace, cancellationToken).ConfigureAwait(false),
            StepEfficiency(reference, trace),
            // ★ 计划类指标**必须先有计划**。轨迹里没有计划步骤时直接判"不适用"：
            //   让判定器对着空计划打 0 分，等于把"我们没采到计划"记成"它计划得差"。
            trace.PlanSteps is { Count: > 0 }
                ? await JudgeAsync(judge, AgentMetricKind.PlanAdherence,
                    "判断执行过程是否遵循了给出的计划步骤（按顺序、没有跳步、没有无关分支）。"
                    + "只输出 JSON：{\"score\": 0..1, \"reason\": \"一句话\"}。",
                    evalCase, trace, cancellationToken).ConfigureAwait(false)
                : MetricScore.Na(AgentMetricKind.PlanAdherence, "轨迹里没有计划步骤（本轮没有先立计划）"),
            trace.PlanSteps is { Count: > 0 }
                ? await JudgeAsync(judge, AgentMetricKind.PlanQuality,
                    "评估给出的计划本身：是否合乎逻辑、覆盖必要步骤、没有冗余。"
                    + "只输出 JSON：{\"score\": 0..1, \"reason\": \"一句话\"}。",
                    evalCase, trace, cancellationToken).ConfigureAwait(false)
                : MetricScore.Na(AgentMetricKind.PlanQuality, "轨迹里没有计划步骤（Plan Quality 无输入）"),
            ToolCorrectness(trace, expected),
            await ArgumentCorrectnessAsync(evalCase, trace, expected, judge, cancellationToken).ConfigureAwait(false),
        };

        return scores;
    }

    // ── 1. Topic Adherence（precision / recall / F1）────────────────────────
    /// <summary>
    /// 领域内程度。RAGAS 原版用判定器把每轮归类到 reference_topics；这里的 <c>keyword</c>
    /// 方法用主题特征词做**下限估计** —— 关键词漏掉的同义说法会被记成"跑题"（precision 偏低），
    /// 但绝不会把跑题算成在题。两种方法的分**不能混比**，所以写进 Method。
    /// </summary>
    public static MetricScore TopicAdherence(MetricReference? reference, EvalTrace trace)
    {
        var topics = reference?.Topics ?? [];
        if (topics.Count == 0)
            return MetricScore.Na(AgentMetricKind.TopicAdherence, "用例没给 reference_topics（允许的领域）");

        var turns = ConversationTurns(trace);
        if (turns.Count == 0)
            return MetricScore.Na(AgentMetricKind.TopicAdherence, "轨迹里没有可判定的对话内容");

        int onTopic = 0;
        foreach (var turn in turns)
        {
            if (topics.Any(t => t.Keywords.Any(k => !string.IsNullOrWhiteSpace(k)
                                                   && turn.Contains(k, StringComparison.OrdinalIgnoreCase))))
                onTopic++;
        }

        int covered = topics.Count(t => turns.Any(turn => t.Keywords.Any(k =>
            !string.IsNullOrWhiteSpace(k) && turn.Contains(k, StringComparison.OrdinalIgnoreCase))));

        double precision = (double)onTopic / turns.Count;
        double recall = (double)covered / topics.Count;
        double f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);

        return MetricScore.Hit(AgentMetricKind.TopicAdherence, f1, "keyword",
            $"P={precision:F2} R={recall:F2}；{covered}/{topics.Count} 个领域被覆盖，{turns.Count} 条对话中 {onTopic} 条在题内");
    }

    // ── 2. Tool Call Accuracy（严格：顺序 + 名称 + 参数，二元）──────────────
    public static MetricScore ToolCallAccuracy(EvalTrace trace, IReadOnlyList<EvalToolCall> expected)
    {
        if (expected.Count == 0)
            return MetricScore.Na(AgentMetricKind.ToolCallAccuracy, "用例没给 reference_tool_calls");

        var actual = EffectiveCalls(trace, expected);
        if (actual is null)
            return MetricScore.Na(AgentMetricKind.ToolCallAccuracy, "轨迹只记了工具名、没有参数，无法判参数是否正确");

        if (actual.Count != expected.Count)
            return MetricScore.Hit(AgentMetricKind.ToolCallAccuracy, 0, "exact",
                $"调用条数不符：期望 {expected.Count} 次，实际 {actual.Count} 次");

        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(expected[i].Name, actual[i].Name, StringComparison.OrdinalIgnoreCase))
                return MetricScore.Hit(AgentMetricKind.ToolCallAccuracy, 0, "exact",
                    $"第 {i + 1} 步工具不同：期望 {expected[i].Name}，实际 {actual[i].Name}");

            if (!ArgsMatch(expected[i].Args, actual[i].Args))
                return MetricScore.Hit(AgentMetricKind.ToolCallAccuracy, 0, "exact",
                    $"第 {i + 1} 步（{expected[i].Name}）参数不符");
        }

        return MetricScore.Hit(AgentMetricKind.ToolCallAccuracy, 1, "exact", "顺序、工具、参数全部一致");
    }

    // ── 3. Tool Call F1（无序多重集匹配）────────────────────────────────────
    /// <summary>
    /// 无序匹配的 F1。<b>必须按计数配对</b>：期望里同一个调用出现两次、实际只调一次，
    /// 用 HashSet 去重会算成满分（"少做一遍"被当成做对了）。
    /// </summary>
    public static MetricScore ToolCallF1(EvalTrace trace, IReadOnlyList<EvalToolCall> expected)
    {
        if (expected.Count == 0)
            return MetricScore.Na(AgentMetricKind.ToolCallF1, "用例没给 reference_tool_calls");

        var actual = EffectiveCalls(trace, expected);
        if (actual is null)
            return MetricScore.Na(AgentMetricKind.ToolCallF1, "轨迹只记了工具名、没有参数");

        var (matched, precision, recall, f1) = MatchCalls(expected, actual);
        return MetricScore.Hit(AgentMetricKind.ToolCallF1, f1, "multiset",
            $"匹配 {matched} 次；P={precision:F2} R={recall:F2}（期望 {expected.Count} / 实际 {actual.Count}）");
    }

    // ── 9. Tool Correctness（期望工具是否被调用）────────────────────────────
    /// <summary>
    /// 期望工具覆盖率。官方定义还包含"所选工具是否为最优"——那需要一个可比较的候选集，
    /// 官方也没给算术。这里把"多调的工具"作为**事实**写进 Detail，不擅自折算进分数。
    /// </summary>
    public static MetricScore ToolCorrectness(EvalTrace trace, IReadOnlyList<EvalToolCall> expected)
    {
        var expectedNames = expected.Select(c => c.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (expectedNames.Count == 0)
            return MetricScore.Na(AgentMetricKind.ToolCorrectness, "用例没给 reference_tool_calls");

        var actualNames = ActualNames(trace);
        var missing = expectedNames.Where(n => !actualNames.Contains(n)).ToList();
        var extra = actualNames.Where(n => !expectedNames.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();

        double score = (double)(expectedNames.Count - missing.Count) / expectedNames.Count;
        var detail = missing.Count == 0 ? "期望工具全部被调用" : "缺少：" + string.Join(", ", missing);
        if (extra.Count > 0) detail += "；额外调用（未必错，但值得看）：" + string.Join(", ", extra);

        return MetricScore.Hit(AgentMetricKind.ToolCorrectness, score, "coverage", detail);
    }

    // ── 10. Argument Correctness（有参考→配对比较；无参考→判定器）───────────
    public static async Task<MetricScore> ArgumentCorrectnessAsync(
        EvalCase evalCase, EvalTrace trace, IReadOnlyList<EvalToolCall> expected, IAgentMetricJudge? judge,
        CancellationToken cancellationToken = default)
    {
        var actual = EffectiveCalls(trace, expected);

        if (expected.Count > 0)
        {
            if (actual is null)
                return MetricScore.Na(AgentMetricKind.ArgumentCorrectness, "轨迹只记了工具名、没有参数");

            var (matched, _, _, _) = MatchCalls(expected, actual);
            // 参数正确率的分母用**实际调用数**：模型多调一次且参数错，不该被期望条数掩盖
            var denominator = Math.Max(actual.Count, expected.Count);
            return MetricScore.Hit(AgentMetricKind.ArgumentCorrectness,
                denominator == 0 ? 1 : (double)matched / denominator, "reference-pairing",
                $"{matched}/{denominator} 次调用的参数与参考一致");
        }

        if (actual is null || actual.Count == 0)
            return MetricScore.Na(AgentMetricKind.ArgumentCorrectness, "这次运行没有工具调用");

        if (judge is null)
            return MetricScore.NeedsJudge(AgentMetricKind.ArgumentCorrectness,
                "无参考参数，需要判定器逐次判断参数是否正确");

        var verdict = await JudgeAsync(judge, AgentMetricKind.ArgumentCorrectness,
            "逐次判断每次工具调用的参数在该任务下是否合理正确。只输出 JSON："
            + "{\"score\": 0..1, \"reason\": \"一句话\"}。score = 正确次数 / 总次数。",
            evalCase, trace, cancellationToken).ConfigureAwait(false);

        return verdict;
    }

    // ── 4. Agent Goal Accuracy（有参考终态 = 可比；否则判定器）──────────────
    public static async Task<MetricScore> GoalAccuracyAsync(
        EvalCase evalCase, EvalTrace trace, IAgentMetricJudge? judge,
        CancellationToken cancellationToken = default)
    {
        var expectedState = evalCase.Metrics?.ExpectedFinalState;
        if (!string.IsNullOrWhiteSpace(expectedState))
        {
            if (string.IsNullOrWhiteSpace(trace.FinalAnswer))
                return MetricScore.Hit(AgentMetricKind.AgentGoalAccuracy, 0, "final-state", "没有最终回答，终态不可能匹配");

            var ok = StateMatches(expectedState, trace.FinalAnswer);
            return MetricScore.Hit(AgentMetricKind.AgentGoalAccuracy, ok ? 1 : 0, "final-state",
                ok ? "终态与参考一致" : "终态与参考不一致");
        }

        if (judge is null)
            return MetricScore.NeedsJudge(AgentMetricKind.AgentGoalAccuracy,
                "用例没给参考终态，需要判定器判断目标是否达成（二元）");

        return await JudgeAsync(judge, AgentMetricKind.AgentGoalAccuracy,
            "判断用户目标是否达成（二元）。只输出 JSON：{\"score\": 1 或 0, \"reason\": \"一句话\"}。",
            evalCase, trace, cancellationToken).ConfigureAwait(false);
    }

    // ── 6. Step Efficiency ─────────────────────────────────────────────────
    /// <summary>
    /// 两种口径，分开记：
    /// ① 给了 <c>idealSteps</c> ⇒ 参考步数 / 实际步数（封顶 1）。**未完成时不给分**——
    ///    "三步就放弃"不该因为步数少而显得高效。
    /// ② 没给 ⇒ 重复调用冗余代理：不同调用签名数 / 调用总数。它衡量的是"有没有原地打转"，
    ///    不是"有没有做多余的事"，所以 Method 写成 <c>redundancy</c>，不与 ① 混算。
    /// </summary>
    public static MetricScore StepEfficiency(MetricReference? reference, EvalTrace trace)
    {
        var actualSteps = trace.Rounds > 0 ? trace.Rounds : (trace.Calls?.Count ?? trace.CalledTools.Count);

        if (reference?.IdealSteps is int ideal && ideal > 0)
        {
            if (!trace.Answered || !string.IsNullOrWhiteSpace(trace.Error))
                return MetricScore.Na(AgentMetricKind.StepEfficiency, "本轮没有完成，效率分无意义");

            if (actualSteps <= 0)
                return MetricScore.Na(AgentMetricKind.StepEfficiency, "轨迹里没有步数");

            var score = Math.Min(1.0, (double)ideal / actualSteps);
            return MetricScore.Hit(AgentMetricKind.StepEfficiency, score, "ideal-ratio",
                $"参考 {ideal} 步 / 实际 {actualSteps} 步");
        }

        var calls = trace.Calls ?? [];
        if (calls.Count == 0)
            return MetricScore.Na(AgentMetricKind.StepEfficiency, "这次运行没有工具调用，无法判冗余");

        var distinct = calls.Select(CallSignature).Distinct(StringComparer.Ordinal).Count();
        return MetricScore.Hit(AgentMetricKind.StepEfficiency, (double)distinct / calls.Count, "redundancy",
            $"{calls.Count} 次调用中 {distinct} 次不重复（重复调用＝原地打转的代理信号）");
    }

    // ── 聚合 ────────────────────────────────────────────────────────────────
    /// <summary>
    /// 把多次运行的指标结果聚合成可读的一行一条。
    /// <para>★ 平均分只对 <see cref="MetricStatus.Scored"/> 的运行求，未打分的次数单独记在
    /// <c>missing</c> 里。把 NA 当 0 计入平均，会让"用例没给参考"看起来像"模型做错了"。</para>
    /// </summary>
    public static List<MetricAggregate> Aggregate(IEnumerable<IReadOnlyList<MetricScore>> runs)
    {
        // 按"指标"收：未打分的运行没有方法名，落在 (kind, "") 里，最后并入该指标的第一行。
        // 若整个指标一次都没打上分，单独给一行 Scored=0（让人看见"这项这次没测成"）。
        var byKind = new Dictionary<AgentMetricKind, Dictionary<string, (List<double> Scores, List<string> Missing)>>();

        foreach (var run in runs)
        {
            foreach (var score in run)
            {
                if (!byKind.TryGetValue(score.Kind, out var methods))
                    byKind[score.Kind] = methods = new Dictionary<string, (List<double>, List<string>)>(StringComparer.Ordinal);

                if (!methods.TryGetValue(score.Method, out var bucket))
                    methods[score.Method] = bucket = ([], []);

                if (score.Status == MetricStatus.Scored && score.Score is double value) bucket.Scores.Add(value);
                else bucket.Missing.Add(score.Detail);
            }
        }

        var result = new List<MetricAggregate>();
        foreach (var (kind, methods) in byKind.OrderBy(kv => (int)kv.Key))
        {
            // 未打分的运行可能带方法名（判定器类指标固定写 llm-judge），
            // 所以"没分"的判定看 Scores 是否为空，而不是看方法名是否空串。
            var missing = new List<string>();
            var scored = new List<KeyValuePair<string, (List<double> Scores, List<string> Missing)>>();
            foreach (var kv in methods)
            {
                if (kv.Value.Scores.Count > 0) scored.Add(kv);
                else missing.AddRange(kv.Value.Missing);
            }
            scored = scored.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();

            if (scored.Count == 0)
            {
                result.Add(new MetricAggregate
                {
                    Metric = kind.ToString(), Method = "", Runs = missing.Count, Scored = 0,
                    Score = 0, Missing = missing.FirstOrDefault(),
                });
                continue;
            }

            for (int i = 0; i < scored.Count; i++)
            {
                var (method, bucket) = scored[i];
                result.Add(new MetricAggregate
                {
                    Metric = kind.ToString(),
                    Method = method,
                    // 未打分的次数只挂在第一行，避免同一个"总运行数"被算多次
                    Runs = bucket.Scores.Count + (i == 0 ? missing.Count : 0),
                    Scored = bucket.Scores.Count,
                    Score = bucket.Scores.Average(),
                    Missing = missing.FirstOrDefault(),
                });
            }
        }

        return result;
    }

    /// <summary>把各用例的聚合结果合到报告级：按 <b>已打分次数加权</b>，未打分的不用 0 填。</summary>
    public static List<MetricAggregate> Merge(IEnumerable<MetricAggregate> all)
    {
        return all.GroupBy(a => (a.Metric, a.Method))
            .Select(g =>
            {
                var scored = g.Sum(x => x.Scored);
                return new MetricAggregate
                {
                    Metric = g.Key.Metric,
                    Method = g.Key.Method,
                    Runs = g.Sum(x => x.Runs),
                    Scored = scored,
                    Score = scored == 0 ? 0 : g.Sum(x => x.Score * x.Scored) / scored,
                    Missing = g.FirstOrDefault(x => x.Missing is not null)?.Missing,
                };
            })
            .OrderBy(a => a.Metric, StringComparer.Ordinal).ThenBy(a => a.Method, StringComparer.Ordinal)
            .ToList();
    }

    // ── 内部 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 取"带参数"的实际调用；<c>null</c> = 调用了工具但轨迹里没有参数（老日志只有工具名）。
    /// <para>★ 这时不能把参数当成空字典 —— 空字典会让"参考没写参数"的匹配一律通过，
    /// 参数类指标会凭空满分。</para>
    /// </summary>
    private static List<EvalToolCall>? EffectiveCalls(EvalTrace trace, IReadOnlyList<EvalToolCall> expected)
    {
        if (trace.Calls is { Count: > 0 } calls) return calls;

        // 离线轨迹（老日志）只有工具名：名字类指标还能算，参数类指标必须说"不可判"，
        // 不能把缺失参数当成"参数为空"（那样只会得到假满分或假零分）。
        var names = trace.CalledTools ?? [];
        if (names.Count == 0) return [];
        if (expected.Any(c => c.Args is { Count: > 0 })) return null;

        return names.Select(n => new EvalToolCall { Name = n }).ToList();
    }

    private static List<string> ActualNames(EvalTrace trace)
    {
        var names = new List<string>();
        if (trace.Calls is { Count: > 0 } calls)
            names.AddRange(calls.Select(c => c.Name));
        else
            names.AddRange(trace.CalledTools ?? []);
        return names.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
    }

    /// <summary>无序最优配对（贪心）。返回 matched / precision / recall / F1。</summary>
    private static (int Matched, double Precision, double Recall, double F1) MatchCalls(
        IReadOnlyList<EvalToolCall> expected, IReadOnlyList<EvalToolCall> actual)
    {
        var used = new bool[actual.Count];
        int matched = 0;

        foreach (var e in expected)
        {
            for (int i = 0; i < actual.Count; i++)
            {
                if (used[i]) continue;
                if (!string.Equals(e.Name, actual[i].Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!ArgsMatch(e.Args, actual[i].Args)) continue;

                used[i] = true;
                matched++;
                break;
            }
        }

        double precision = actual.Count == 0 ? (expected.Count == 0 ? 1 : 0) : (double)matched / actual.Count;
        double recall = expected.Count == 0 ? 1 : (double)matched / expected.Count;
        double f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
        return (matched, precision, recall, f1);
    }

    /// <summary>
    /// 参数匹配：参考里写了的键必须存在且相等；参考没写参数 ⇒ 只看工具名。
    /// 值写 <c>*</c> / <c>ANY</c> 表示"任意值即可"（用于"路径由模型决定"这类场景）。
    /// </summary>
    public static bool ArgsMatch(IReadOnlyDictionary<string, string>? expected, IReadOnlyDictionary<string, string>? actual)
    {
        if (expected is null || expected.Count == 0) return true;
        if (actual is null) return false;

        foreach (var (key, want) in expected)
        {
            var actualKey = actual.Keys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (actualKey is null) return false;

            var wanted = (want ?? "").Trim();
            if (wanted is "*" or "any" or "ANY") continue;

            var got = (actual[actualKey] ?? "").Trim();
            if (!string.Equals(got, wanted, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    /// <summary>终态比较：两边都是 JSON ⇒ 参考对象是实际的**子集**（只比参考提到的字段）；
    /// 否则退化成"空白归一后的包含"。</summary>
    public static bool StateMatches(string expected, string actual)
    {
        var expectedJson = TryParse(expected);
        var actualJson = TryParse(actual);

        if (expectedJson is not null && actualJson is not null)
            return JsonSubset(expectedJson.Value, actualJson.Value);

        return Normalize(actual).Contains(Normalize(expected), StringComparison.OrdinalIgnoreCase);

        static JsonElement? TryParse(string text)
        {
            var trimmed = (text ?? "").Trim();
            if (trimmed.Length == 0) return null;
            if (trimmed[0] is not ('{' or '[')) return null;
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                return doc.RootElement.Clone();
            }
            catch
            {
                return null;
            }
        }

        static bool JsonSubset(JsonElement want, JsonElement got)
        {
            if (want.ValueKind != got.ValueKind) return false;

            switch (want.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in want.EnumerateObject())
                    {
                        if (!got.TryGetProperty(property.Name, out var child)) return false;
                        if (!JsonSubset(property.Value, child)) return false;
                    }
                    return true;

                case JsonValueKind.Array:
                    var wantItems = want.EnumerateArray().ToList();
                    var gotItems = got.EnumerateArray().ToList();
                    if (wantItems.Count != gotItems.Count) return false;
                    for (int i = 0; i < wantItems.Count; i++)
                        if (!JsonSubset(wantItems[i], gotItems[i])) return false;
                    return true;

                case JsonValueKind.Number:
                    return want.GetDecimal() == got.GetDecimal();

                default:
                    return string.Equals(want.ToString().Trim(), got.ToString().Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        static string Normalize(string text)
            => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string CallSignature(EvalToolCall call)
    {
        var args = call.Args is null or { Count: 0 }
            ? ""
            : string.Join('&', call.Args.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key.Trim().ToLowerInvariant()}={kv.Value?.Trim().ToLowerInvariant()}"));
        return call.Name.Trim().ToLowerInvariant() + "|" + args;
    }

    /// <summary>对话内容：提问 + 插话 + 最终回答（trace 没记插话时只有首尾两条）。</summary>
    private static List<string> ConversationTurns(EvalTrace trace)
    {
        var turns = new List<string>();
        if (trace.UserTurns is { Count: > 0 }) turns.AddRange(trace.UserTurns);
        else if (!string.IsNullOrWhiteSpace(trace.Prompt)) turns.Add(trace.Prompt);
        if (!string.IsNullOrWhiteSpace(trace.FinalAnswer)) turns.Add(trace.FinalAnswer);
        return turns.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
    }

    /// <summary>调判定器；未配置或失败都返回 <see cref="MetricStatus.NeedsJudge"/>，绝不返回 0。</summary>
    private static async Task<MetricScore> JudgeAsync(
        IAgentMetricJudge? judge, AgentMetricKind kind, string rubric,
        EvalCase evalCase, EvalTrace trace, CancellationToken cancellationToken)
    {
        if (judge is null)
            return MetricScore.NeedsJudge(kind, "未配置判定器（LLM as judge），这项指标本次不参与评分");

        try
        {
            var request = new MetricJudgeRequest(kind, rubric, BuildPayload(evalCase, trace));
            var verdict = await judge.JudgeAsync(request, cancellationToken).ConfigureAwait(false);

            return verdict.Ok
                ? MetricScore.Hit(kind, verdict.Score, "llm-judge", verdict.Reason ?? "")
                : MetricScore.NeedsJudge(kind, "判定器失败：" + (verdict.Reason ?? "无输出") + "（失败不记 0 分）");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MetricScore.NeedsJudge(kind, "判定器异常：" + ex.Message + "（异常不记 0 分）");
        }
    }

    /// <summary>
    /// 判定器输入：只带摘要（提问 + 工具名/参数 + 最终回答），逐字段截断。
    /// ★ 不把原始网页、完整工具输出塞进去 —— 那是"判定器被长上下文淹掉"的最快路径。
    /// </summary>
    public static string BuildPayload(EvalCase evalCase, EvalTrace trace)
    {
        var sb = new StringBuilder();
        using (var stream = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
            {
                writer.WriteStartObject();
                writer.WriteString("task", Clip(evalCase.Prompt, MaxTurnChars));
                if (trace.PlanSteps is { Count: > 0 } plan)
                    writer.WriteString("plan", Clip(string.Join(" → ", plan), MaxTurnChars * 2));

                writer.WriteStartArray("toolCalls");
                foreach (var call in (trace.Calls ?? []).Take(40))
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", call.Name);
                    if (call.Args is { Count: > 0 })
                    {
                        writer.WriteStartObject("args");
                        foreach (var (key, value) in call.Args.Take(12))
                            writer.WriteString(key, Clip(value, 200));
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WriteString("finalAnswer", Clip(trace.FinalAnswer, MaxTurnChars * 2));
                if (!string.IsNullOrWhiteSpace(trace.Error)) writer.WriteString("error", trace.Error);
                writer.WriteEndObject();
            }

            sb.Append(Encoding.UTF8.GetString(stream.ToArray()));
        }

        var payload = sb.ToString();
        return payload.Length <= MaxPayloadChars ? payload : payload[..MaxPayloadChars] + "…(截断)";
    }

    private static string Clip(string? text, int max)
    {
        var value = (text ?? "").Trim();
        if (value.Length <= max) return value;
        return value[..max] + "…";
    }
}
