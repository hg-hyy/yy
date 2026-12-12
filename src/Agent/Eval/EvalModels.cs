using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Eval;

/// <summary>
/// 一条评测用例:**一句真实的用户请求 + 可判定的断言**.
///
/// <para><b>为什么断言落在"调了哪些工具"上</b>:模型最终那句回答千变万化,
/// 靠关键词匹配只会变成"讨好测试".而"要搜文件有没有搜,要看日志有没有看"是离散事实——
/// 用户报障时的真实期待就是这个.真正的质量指标(成功率/轮次/Token)由
/// <see cref="EvalRunner"/> 从轨迹里算,用例只负责"这件事该怎么做".</para>
/// </summary>
public sealed class EvalCase
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("mustCall")] public List<string> MustCall { get; set; } = [];
    [JsonPropertyName("mustNotCall")] public List<string> MustNotCall { get; set; } = [];
    [JsonPropertyName("note")] public string? Note { get; set; }

    /// <summary>
    /// 官方指标的参考数据（<c>reference_topics</c> / <c>reference_tool_calls</c> 等）。
    /// <para>★ 缺哪项，对应指标就返回「不适用」而不是 0 —— 没给参考是**用例的缺口**，
    /// 不是模型的错，混进平均分就再也看不出真实水平。</para>
    /// </summary>
    [JsonPropertyName("metrics")] public MetricReference? Metrics { get; set; }

    [JsonIgnore] public bool HasAssertion => MustCall.Count > 0 || MustNotCall.Count > 0;
}

/// <summary>
/// 一次执行留下的**可比事实**.live 执行与"从真实会话日志回算"产出的是同一种东西——
/// 这样基线不会因为"换了测量方式"而失去可比性.
/// </summary>
public sealed class EvalTrace
{
    [JsonPropertyName("tools")] public List<string> CalledTools { get; set; } = [];
    [JsonPropertyName("rounds")] public int Rounds { get; set; }
    [JsonPropertyName("inTok")] public long InputTokens { get; set; }
    [JsonPropertyName("outTok")] public long OutputTokens { get; set; }
    [JsonPropertyName("ms")] public long ElapsedMs { get; set; }
    [JsonPropertyName("answered")] public bool Answered { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }

    // ── 指标所需的轨迹事实（2026-11-30）────────────────────────────────────
    /// <summary>本轮提问（判定器与领域判定要用）。</summary>
    [JsonPropertyName("prompt")] public string? Prompt { get; set; }

    /// <summary>带参数的工具调用序列。空 = 轨迹没记（离线老日志只有名字）。</summary>
    [JsonPropertyName("calls")] public List<EvalToolCall>? Calls { get; set; }

    /// <summary>最终回答。判断"有没有给出结论"、终态匹配、判定器都要用。</summary>
    [JsonPropertyName("finalAnswer")] public string? FinalAnswer { get; set; }

    /// <summary>用户侧的多轮输入（提问 + 插话）。没记时退化成只有 prompt。</summary>
    [JsonPropertyName("userTurns")] public List<string>? UserTurns { get; set; }

    /// <summary>Agent 自己生成的计划步骤（Plan Adherence / Plan Quality 的输入）。</summary>
    [JsonPropertyName("planSteps")] public List<string>? PlanSteps { get; set; }
}

/// <summary>
/// 一个指标在若干次运行上的聚合。按「指标 + 方法」分组：不同方法的分数不可混算
/// （例如 <c>step_efficiency</c> 的"参考步数比"与"重复调用冗余"是两个口径）。
/// </summary>
public sealed class MetricAggregate
{
    [JsonPropertyName("metric")] public string Metric { get; set; } = "";
    [JsonPropertyName("method")] public string Method { get; set; } = "";
    /// <summary>参与聚合的运行数（含未打分的）。</summary>
    [JsonPropertyName("runs")] public int Runs { get; set; }
    /// <summary>真正打上分的运行数。0 ⇒ 这次评测无法评价该指标。</summary>
    [JsonPropertyName("scored")] public int Scored { get; set; }
    /// <summary>只对已打分的运行求平均（0..1）。</summary>
    [JsonPropertyName("score")] public double Score { get; set; }
    /// <summary>未打分的原因（第一条），便于一眼看出是"缺参考"还是"缺判定器"。</summary>
    [JsonPropertyName("missing")] public string? Missing { get; set; }
}

/// <summary>一个用例跑 N 次后的汇总.</summary>
public sealed class EvalCaseReport
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("runs")] public int Runs { get; set; }
    [JsonPropertyName("passed")] public int Passed { get; set; }
    [JsonPropertyName("successRate")] public double SuccessRate { get; set; }
    [JsonPropertyName("avgRounds")] public double AvgRounds { get; set; }
    [JsonPropertyName("avgInTok")] public double AvgInputTokens { get; set; }
    [JsonPropertyName("avgOutTok")] public double AvgOutputTokens { get; set; }
    [JsonPropertyName("avgMs")] public double AvgElapsedMs { get; set; }
    [JsonPropertyName("failures")] public List<string> Failures { get; set; } = [];

    /// <summary>十项官方指标的聚合（2026-11-30）。空 = 该用例没给参考也没配判定器。</summary>
    [JsonPropertyName("metrics")] public List<MetricAggregate> Metrics { get; set; } = [];
}

/// <summary>
/// 评测环境指纹（2026-12-04，P2-19a）。
///
/// <para><b>为什么必须进指纹</b>：同一套用例，换 judge 模型、换被测模型、改一行 system prompt，
/// 分数都会变。旧指纹只算用例文本与断言，于是"换了 judge 之后分数掉了 0.15"会被当成
/// 产品退化 —— 而实际上是尺子变了。判据不可比却被拿来比，得到的任何结论都是假的。</para>
///
/// <para><b>为什么 unknown 也要进</b>：宁可让"从探测不到变成探测到"时指纹变化（一次误报
/// 不可比），也不要让两次不同环境静默混用同一指纹（永久性假数据）。</para>
/// </summary>
public sealed record EvalEnv
{
    /// <summary>被测模型（<c>null</c> = 探测不到，记 unknown）。</summary>
    public string? Model { get; init; }

    /// <summary>判定器模型；本次评测没有启用 judge 时记 <c>none</c>。</summary>
    public string? JudgeModel { get; init; }

    /// <summary>system 前缀指纹（P2-15 的 <see cref="Middlewares.PromptCacheMeter"/> 产出）。</summary>
    public string? PromptHash { get; init; }

    /// <summary>工具集指纹（有序工具名）。</summary>
    public string? ToolSetHash { get; init; }

    /// <summary>计划模式：<c>plan</c> / <c>off</c>。计划模式下模型行为与普通模式不同，分数不可直接比。</summary>
    public string? PlanMode { get; init; }

    /// <summary>
    /// 从当前进程状态探测。探测不到的一律记 <c>unknown</c> —— 见类注释「为什么 unknown 也要进」。
    ///
    /// <para><b>已知局限</b>：提示词与工具集取的是 <c>PromptCacheMeter.LastAny</c>，即**最近一次**
    /// 真实对话的 system 前缀。如果评测前刚在另一个模式（如聊天模式）里说过话，这里会拿到那份。
    /// 之所以不做"评测前先跑一轮"来校准：那要花一次真实模型调用，而它带来的确定性提升
    /// 只影响"指纹准不准"这一个展示字段 —— 不值得。真正要保证的是**同一环境两次评测指纹相同**，
    /// 这一点与探测时机无关。</para>
    /// </summary>
    public static EvalEnv Detect(string? judgeModel = null)
    {
        var snap = Middlewares.PromptCacheMeter.LastAny;
        var plan = "off";
        try { plan = Core.Models.AgentPlanMode.IsActive ? "plan" : "off"; } catch { plan = "unknown"; }

        return new EvalEnv
        {
            Model = snap?.Model,
            JudgeModel = string.IsNullOrWhiteSpace(judgeModel) ? "none" : judgeModel,
            PromptHash = snap?.Hash,
            ToolSetHash = snap?.ToolsHash,
            PlanMode = plan,
        };
    }

    /// <summary>指纹输入项。顺序固定 —— 顺序变了指纹就变，那是误报，不值得。</summary>
    public IReadOnlyList<string> ToParts() =>
    [
        "model=" + (string.IsNullOrWhiteSpace(Model) ? "unknown" : Model),
        "judge=" + (string.IsNullOrWhiteSpace(JudgeModel) ? "none" : JudgeModel),
        "prompt=" + (string.IsNullOrWhiteSpace(PromptHash) ? "unknown" : PromptHash),
        "tools=" + (string.IsNullOrWhiteSpace(ToolSetHash) ? "unknown" : ToolSetHash),
        "plan=" + (string.IsNullOrWhiteSpace(PlanMode) ? "unknown" : PlanMode),
    ];

    /// <summary>报告里给人看的一行。</summary>
    public override string ToString() => string.Join(" · ", ToParts());
}

/// <summary>一次评测的整体结果.</summary>
public sealed class EvalReport
{
    [JsonPropertyName("at")] public DateTime At { get; set; } = DateTime.Now;
    /// <summary>判据指纹(prompt / 路由表 / 压缩阈值…).指纹变了 ⇒ 两次结果不可比.</summary>
    [JsonPropertyName("fingerprint")] public string Fingerprint { get; set; } = "";

    /// <summary>
    /// 环境指纹明细（2026-12-04，P2-19a）：被测模型 / judge 模型 / 提示词指纹 / 工具集 / 计划模式。
    /// <para>只存 hash 的话，事后看到"指纹变了"也说不清是哪里变；明细进报告才能回答
    /// "这次和上次差在哪"。</para>
    /// </summary>
    [JsonPropertyName("env")] public string Env { get; set; } = "";
    [JsonPropertyName("cases")] public List<EvalCaseReport> Cases { get; set; } = [];
    [JsonPropertyName("runs")] public int Runs { get; set; }
    [JsonPropertyName("passed")] public int Passed { get; set; }
    [JsonPropertyName("successRate")] public double SuccessRate { get; set; }
    [JsonPropertyName("avgRounds")] public double AvgRounds { get; set; }
    [JsonPropertyName("avgInTok")] public double AvgInputTokens { get; set; }
    [JsonPropertyName("avgOutTok")] public double AvgOutputTokens { get; set; }
    [JsonPropertyName("avgMs")] public double AvgElapsedMs { get; set; }

    /// <summary>报告级指标：按"已打分次数"加权，未打分的运行不用 0 填（见 <see cref="MetricAggregate"/>）。</summary>
    [JsonPropertyName("metrics")] public List<MetricAggregate> Metrics { get; set; } = [];

    /// <summary>人能读的摘要(写日志 / 贴到交接文档用).</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# 评测报告 {At:yyyy-MM-dd HH:mm} · 指纹 {Fingerprint}");
        sb.AppendLine($"- 用例 {Cases.Count} 条 · 运行 {Runs} 次 · 通过 {Passed} 次 · **成功率 {SuccessRate:P1}**");
        sb.AppendLine($"- 平均轮次 {AvgRounds:F2} · 平均输入 {AvgInputTokens:F0} tok · 平均输出 {AvgOutputTokens:F0} tok · 平均 {AvgElapsedMs:F0} ms");

        if (Metrics.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 指标（只统计真正打上分的运行）");
            sb.AppendLine("| 指标 | 方法 | 分数 | 已评分/总运行 | 说明 |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var m in Metrics)
            {
                var score = m.Scored == 0 ? "—" : m.Score.ToString("F3");
                sb.AppendLine($"| {m.Metric} | {m.Method} | {score} | {m.Scored}/{m.Runs} | {m.Missing ?? ""} |");
            }
        }

        var bad = Cases.Where(c => c.Passed < c.Runs).OrderBy(c => c.SuccessRate).ToList();
        if (bad.Count == 0)
        {
            sb.AppendLine("- 全部用例通过。");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("## 未通过的用例");
            foreach (var c in bad)
            {
                sb.AppendLine($"- **{c.Id}** {c.Passed}/{c.Runs}");
                foreach (var f in c.Failures.Distinct().Take(3)) sb.AppendLine($"  - {f}");
            }
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>基线文件:一个指纹一份(与性能基线同一个思路——不同判据的数不能混在一起比).</summary>
public sealed class EvalBaseline
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("report")] public EvalReport Report { get; set; } = new();
}

/// <summary>基线与本次结果的比较结论.</summary>
public sealed class EvalComparison
{
    /// <summary>是否可比(没基线 / 指纹不同 ⇒ 不可比).</summary>
    [JsonPropertyName("comparable")] public bool Comparable { get; set; }

    /// <summary>是否回归(用例从通过变成不通过).</summary>
    [JsonPropertyName("regressed")] public bool Regressed { get; set; }

    [JsonPropertyName("reasons")] public List<string> Reasons { get; set; } = [];
    [JsonPropertyName("notes")] public List<string> Notes { get; set; } = [];

    public string ToText()
    {
        if (!Comparable) return "不可比：" + string.Join("；", Notes);
        if (!Regressed) return Notes.Count == 0 ? "无回归。" : "无回归（提醒：" + string.Join("；", Notes) + "）";
        return "**回归**：" + string.Join("；", Reasons);
    }
}

/// <summary>用例文件的读写(<c>eval/cases/*.json</c>).</summary>
public static class EvalCaseLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static List<EvalCase> LoadFile(string path)
    {
        if (!File.Exists(path)) return [];
        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<List<EvalCase>>(text, Options) ?? [];
    }

    /// <summary>加载一个目录下所有 <c>*.json</c>(按文件名排序,保证结果稳定).</summary>
    public static List<EvalCase> LoadDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return [];

        var all = new List<EvalCase>();
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            all.AddRange(LoadFile(file));
        return all;
    }

    /// <summary>用例本身是否合格(门禁与 CI 都先过这一关:坏用例比没有用例更糟).</summary>
    public static List<string> Validate(IEnumerable<EvalCase> cases)
    {
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in cases)
        {
            if (string.IsNullOrWhiteSpace(c.Id)) { problems.Add("有用例缺 id"); continue; }
            if (!seen.Add(c.Id)) problems.Add($"{c.Id}: id 重复");
            if (string.IsNullOrWhiteSpace(c.Prompt)) problems.Add($"{c.Id}: prompt 为空");
            if (!c.HasAssertion) problems.Add($"{c.Id}: 没有任何断言（mustCall / mustNotCall）——这种用例永远通过，等于没测");

            // 参考数据的自洽检查：坏参考比没参考更糟（会稳定地给出一个错的分数）
            foreach (var topic in c.Metrics?.Topics ?? [])
            {
                if (string.IsNullOrWhiteSpace(topic.Name))
                    problems.Add($"{c.Id}: reference_topics 里有领域没写 name");
                if (topic.Keywords.Count == 0)
                    problems.Add($"{c.Id}: 领域「{topic.Name}」没有特征词 —— keyword 判定永远不命中，precision 恒为 0");
            }

            foreach (var call in c.Metrics?.ToolCalls ?? [])
            {
                if (string.IsNullOrWhiteSpace(call.Name))
                    problems.Add($"{c.Id}: reference_tool_calls 里有调用没写工具名");
            }

            if (c.Metrics?.IdealSteps is <= 0)
                problems.Add($"{c.Id}: idealSteps 必须为正数（写 0 等于要求零步骤完成任务）");
        }
        return problems;
    }
}
