using Core.Helpers;
using System.Text.Json;

namespace Agent.Eval;

/// <summary>
/// 评测执行器(2026-11-18,审计阶段二第 4 条).
///
/// <para><b>它解决的具体问题</b>:改 prompt,改压缩阈值,改路由表之后,判断依据只有
/// "感觉好点".回滚一次要翻半天日志,而且对比的是**印象**不是数.这里把一次评测固化成
/// 三件可复算的事:跑 N 次 → 每条用例算成功率/轮次/Token → 与基线比,回归就说不通过.</para>
///
/// <para><b>为什么执行体是注入的</b>:评测真正需要的是"同一条用例跑三次",而不是"必须连真模型".
/// 执行体可以是 live agent,剧本化假模型,也可以是**从真实会话日志回算**(
/// <see cref="SessionMetrics"/>)——三者产出同一种 <see cref="EvalTrace"/>,
/// 所以基线不会因为换了测量方式而失去可比性.门禁里用的是后两种(离线,确定性).</para>
///
/// <para><b>为什么 repeats 默认 3</b>:模型有随机性,一次通过可能是运气.三次里过两次
/// 与过一次,过三次的区别是真实信号;再多就是烧钱(20 条 × 10 次已经是一次完整账单).</para>
/// </summary>
public sealed class EvalRunner
{
    public const int DefaultRepeats = 3;

    /// <summary>执行一次.<paramref name="runIndex"/> 从 0 开始(执行体可用于抖动/预热).</summary>
    private readonly Func<EvalCase, int, CancellationToken, Task<EvalTrace>> _execute;

    public EvalRunner(Func<EvalCase, int, CancellationToken, Task<EvalTrace>> execute)
        => _execute = execute ?? throw new ArgumentNullException(nameof(execute));

    /// <summary>跑完全部用例并汇总.</summary>
    /// <param name="judge">
    /// 语义指标判定器（2026-11-30）。为 null 时，需要语义判断的四项（任务完成度 / 计划遵循 /
    /// 计划质量 / 无参考参数正确性）返回「需判定器」而不是 0 分。确定性六项不受影响。
    /// </param>
    public async Task<EvalReport> RunAsync(
        IReadOnlyList<EvalCase> cases,
        string fingerprint,
        int repeats = DefaultRepeats,
        CancellationToken cancellationToken = default,
        Action<string>? log = null,
        IAgentMetricJudge? judge = null,
        // ★ 2026-12-04（P2-19a）：环境明细落进报告。可选参数放最后，既有调用点零改动。
        EvalEnv? env = null)
    {
        repeats = Math.Max(1, repeats);

        var report = new EvalReport
        {
            At = DateTime.Now,
            Fingerprint = fingerprint ?? "",
            Env = env?.ToString() ?? "",
        };

        foreach (var c in cases)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var caseReport = new EvalCaseReport { Id = c.Id, Runs = repeats };
            double sumRounds = 0, sumIn = 0, sumOut = 0, sumMs = 0;
            var metricRuns = new List<IReadOnlyList<MetricScore>>();

            for (int i = 0; i < repeats; i++)
            {
                EvalTrace trace;
                try
                {
                    trace = await _execute(c, i, cancellationToken).ConfigureAwait(false)
                            ?? new EvalTrace { Error = "执行体返回 null" };
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // ★ 执行失败是**一条失败记录**,不是让整轮评测崩掉.
                    //   "19 条跑不了" 与 "19 条没通过" 在报告里必须能分开看.
                    trace = new EvalTrace { Error = $"执行异常：{ex.Message}" };
                }

                var problem = Check(c, trace);
                if (problem is null) caseReport.Passed++;
                else caseReport.Failures.Add(problem);

                // 指标与"通过/不通过"分开记：通过与否是二元的交付判据，
                // 指标是程度（0.6 分的工具准确率不该被压成"失败"）。
                metricRuns.Add(await AgentMetricSuite.EvaluateAsync(c, trace, judge, cancellationToken)
                    .ConfigureAwait(false));

                sumRounds += trace.Rounds;
                sumIn += trace.InputTokens;
                sumOut += trace.OutputTokens;
                sumMs += trace.ElapsedMs;
            }

            caseReport.SuccessRate = repeats == 0 ? 0 : (double)caseReport.Passed / repeats;
            caseReport.AvgRounds = sumRounds / repeats;
            caseReport.AvgInputTokens = sumIn / repeats;
            caseReport.AvgOutputTokens = sumOut / repeats;
            caseReport.AvgElapsedMs = sumMs / repeats;

            // 用例没声明参考数据、也没配判定器 ⇒ 十项全是「不适用」，不必在报告里占十行
            var aggregates = AgentMetricSuite.Aggregate(metricRuns);
            caseReport.Metrics = c.Metrics is not null || judge is not null ? aggregates : [];

            report.Cases.Add(caseReport);
            log?.Invoke($"[eval] {c.Id} {caseReport.Passed}/{repeats}" +
                        (caseReport.Failures.Count == 0 ? "" : " ← " + caseReport.Failures[0]));

            report.Runs += repeats;
            report.Passed += caseReport.Passed;
        }

        report.SuccessRate = report.Runs == 0 ? 0 : (double)report.Passed / report.Runs;
        report.AvgRounds = Avg(report.Cases.Select(x => x.AvgRounds));
        report.AvgInputTokens = Avg(report.Cases.Select(x => x.AvgInputTokens));
        report.AvgOutputTokens = Avg(report.Cases.Select(x => x.AvgOutputTokens));
        report.AvgElapsedMs = Avg(report.Cases.Select(x => x.AvgElapsedMs));
        report.Metrics = AgentMetricSuite.Merge(report.Cases.SelectMany(x => x.Metrics));
        return report;
    }

    /// <summary>
    /// 判定一次执行:null = 通过,否则是一句**可执行**的失败原因.
    ///
    /// <para>四条判据的顺序有意义:先看"有没有崩"(崩了后面都无意义),再看"有没有说话"
    /// (跑完工具一个字不说,用户看到的是"什么都没发生"),最后才对工具断言.</para>
    /// </summary>
    public static string? Check(EvalCase c, EvalTrace t)
    {
        if (!string.IsNullOrWhiteSpace(t.Error)) return t.Error;

        if (!t.Answered)
            return "没有给出最终回答（跑完工具却空着收尾，用户看到「什么都没发生」）";

        var called = new HashSet<string>(t.CalledTools ?? [], StringComparer.OrdinalIgnoreCase);

        var missing = (c.MustCall ?? []).Where(n => !called.Contains(n)).ToList();
        if (missing.Count > 0) return "该调的工具没有调：" + string.Join(", ", missing);

        var forbidden = (c.MustNotCall ?? []).Where(called.Contains).ToList();
        if (forbidden.Count > 0) return "不该调的工具被调了：" + string.Join(", ", forbidden);

        return null;
    }

    /// <summary>
    /// 判据指纹:用例集 + 关键配置的稳定摘要.
    /// <para>指纹不同 ⇒ 两次结果**不可比**.这一条比"多算一个指标"重要:把改了判据的前后两次
    /// 直接相比,得到的任何结论都是假的.</para>
    /// </summary>
    /// <param name="extra">调用方额外要纳入的配置项（如 judge 模型名、提示词版本）。</param>
    public static string Fingerprint(IEnumerable<EvalCase> cases, params string?[] extra)
    {
        var parts = new List<string>();
        foreach (var c in cases.OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            // ★★★ 2026-12-04（P2-19a）：**判据本身必须进指纹**。
            //   旧实现只算 Id/Prompt/MustCall/MustNotCall —— 改了 `metrics`（参考主题、
            //   期望工具调用、理想步数、参考终态）指纹却不变，于是"把 rubric 放宽之后分数涨了"
            //   会被读成产品变好。Category 也进：它决定分组统计口径。
            parts.Add(
                $"{c.Id}|{c.Category}|{c.Prompt}" +
                $"|{string.Join(',', c.MustCall ?? [])}" +
                $"|{string.Join(',', c.MustNotCall ?? [])}" +
                $"|{MetricsKey(c.Metrics)}");
        }

        foreach (var e in extra) parts.Add(e ?? "");

        ulong hash = 14695981039346656037UL;
        foreach (char ch in string.Join('\u001f', parts))
        {
            hash ^= ch;
            hash *= 1099511628211UL;
        }
        return hash.ToString("x16");
    }

    /// <summary>
    /// 带环境指纹的版本（2026-12-04，P2-19a）。
    ///
    /// <para>与 <c>Fingerprint(cases, params string?[])</c> 分开而不是给 <c>env</c> 默认值，
    /// 是为了避免"<c>Fingerprint(cases)</c> 到底匹配哪个重载"的歧义 —— 那种歧义编译器能过，
    /// 但读代码的人过不去。</para>
    /// </summary>
    public static string Fingerprint(IEnumerable<EvalCase> cases, EvalEnv env)
        => Fingerprint(cases, env.ToParts().ToArray());

    /// <summary>判据的稳定文本。空判据记空串（与"没有 metrics 字段"同义）。</summary>
    private static string MetricsKey(MetricReference? metrics)
        => metrics is null || metrics.IsEmpty ? "" : JsonSerializer.Serialize(metrics);

    private static double Avg(IEnumerable<double> values)
    {
        var list = values as IList<double> ?? values.ToList();
        return list.Count == 0 ? 0 : list.Average();
    }
}

/// <summary>
/// 基线存取与**回归判定**.
///
/// <para><b>回归口径(刻意比性能宽松,但比"感觉"严)</b>:</para>
/// <list type="number">
/// <item><b>任一条用例的成功数下降 ⇒ 就是回归</b>.性能指标有噪声,通过/不通过没有——
/// 3 次里少过一次,说明这次改动确实动到了什么,不是抖动.</item>
/// <item>平均 Token 涨 ≥10% **且** ≥500 tok ⇒ 记为"成本回归"提醒(不判失败):
/// 多花一半钱换一点效果,是决策,不是缺陷.</item>
/// <item>平均轮次涨 ≥10% **且** ≥0.5 轮 ⇒ 同样只提醒:轮次是"绕路"的代理指标.</item>
/// </list>
///
/// <para><b>先比后写</b>:比较必须在写基线之前做.反过来(写完再比)就永远"没回归",
/// 这个坑性能基线里已经踩过一次.</para>
/// </summary>
public static class EvalBaselineStore
{
    /// <summary>测试与门禁用:换掉落盘根目录(默认 <c>logs/eval</c>).</summary>
    public static string? RootOverride { get; set; }

    public static string Root => RootOverride ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "eval");

    public static string PathFor(string fingerprint)
        => Path.Combine(Root, $"baseline_{Safe(fingerprint)}.json");

    public static EvalBaseline? Load(string fingerprint)
    {
        try
        {
            var path = PathFor(fingerprint);
            if (!File.Exists(path)) return null;

            var baseline = JsonSerializer.Deserialize<EvalBaseline>(File.ReadAllText(path));
            return baseline?.Report is null ? null : baseline;
        }
        catch
        {
            // 基线坏了 = 没有基线.读失败绝不能影响"能不能跑评测"
            return null;
        }
    }

    /// <summary>
    /// 列出现有的**所有**基线（2026-12-08，G14-A）。
    /// <para>基线是**按指纹分文件**的，所以可能同时存在多份：换了 judge 模型就换了一把尺子，
    /// 旧尺子的基线不该被新尺子的成绩覆盖（那会让"换了环境"看起来像"成绩变好"）。
    /// 控制台 <c>/eval status</c> 用它回答"现在到底在跟什么比"。</para>
    /// </summary>
    public static IReadOnlyList<EvalBaseline> ListAll()
    {
        var result = new List<EvalBaseline>();

        try
        {
            if (!Directory.Exists(Root)) return result;

            foreach (var file in Directory.GetFiles(Root, "baseline_*.json")
                         .OrderByDescending(f => f, StringComparer.Ordinal))
            {
                try
                {
                    var baseline = JsonSerializer.Deserialize<EvalBaseline>(File.ReadAllText(file));
                    if (baseline?.Report is not null) result.Add(baseline);
                }
                catch { /* 坏文件跳过：一份坏基线不该让整个列表空白 */ }
            }
        }
        catch { }

        return result;
    }

    /// <summary>原子写(tmp + 替换):半截 JSON 的表现是"下次启动基线消失".</summary>
    public static bool Save(EvalBaseline baseline)
    {
        try
        {
            Directory.CreateDirectory(Root);
            var path = PathFor(baseline.Report.Fingerprint);
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";

            File.WriteAllText(tmp, JsonSerializer.Serialize(baseline, Indented),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// **一次评测的完整动作**:比 → 决定要不要写 → 写.返回比较结论.
    ///
    /// <para><b>为什么回归时不覆盖基线</b>:覆盖的那一刻,"变差"就被记成了新的"正常",
    /// 下一次再比就永远没回归.基线只应该在"持平或更好"时刷新——变差时保留旧基线,
    /// 让问题一直显形,直到有人把它修回来或**明确**决定接受(明确接受=手工删基线文件).</para>
    /// </summary>
    public static EvalComparison Record(EvalReport current)
    {
        var baseline = Load(current.Fingerprint);
        var comparison = Compare(baseline, current);

        if (comparison.Comparable && comparison.Regressed)
        {
            comparison.Notes.Add("回归未通过：基线保持原样（不把变差记成新的正常）");
            return comparison;
        }

        Save(new EvalBaseline { Report = current });
        comparison.Notes.Add(comparison.Comparable ? "基线已刷新（本次不比上次差）" : "已写入新基线");
        return comparison;
    }

    public static EvalComparison Compare(EvalBaseline? baseline, EvalReport current)
    {
        var result = new EvalComparison();

        if (baseline is null)
        {
            result.Notes.Add("首次评测：只写基线，不判回归（没有可比对象）");
            return result;
        }

        if (!string.Equals(baseline.Report.Fingerprint, current.Fingerprint, StringComparison.Ordinal))
        {
            result.Notes.Add($"判据已变（基线 {baseline.Report.Fingerprint} → 本次 {current.Fingerprint}）：先把本次写成新基线");
            return result;
        }

        result.Comparable = true;

        var before = baseline.Report.Cases.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var now in current.Cases)
        {
            if (!before.TryGetValue(now.Id, out var old))
            {
                result.Notes.Add($"{now.Id} 是新用例，不参与回归判定");
                continue;
            }

            if (now.Passed < old.Passed)
                result.Reasons.Add($"{now.Id} 通过数 {old.Passed}/{old.Runs} → {now.Passed}/{now.Runs}");
        }

        // 用例被删掉不算回归,但要提醒:悄悄删掉"难过的用例"是最容易的自欺
        foreach (var gone in before.Keys.Where(id => current.Cases.All(c => !c.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
            result.Notes.Add($"{gone} 在本次用例集里消失了");

        if (Rise(baseline.Report.AvgInputTokens, current.AvgInputTokens, minDelta: 500))
            result.Notes.Add($"平均输入 {baseline.Report.AvgInputTokens:F0} → {current.AvgInputTokens:F0} tok（+{Pct(baseline.Report.AvgInputTokens, current.AvgInputTokens):P0}）");

        if (Rise(baseline.Report.AvgRounds, current.AvgRounds, minDelta: 0.5))
            result.Notes.Add($"平均轮次 {baseline.Report.AvgRounds:F2} → {current.AvgRounds:F2}");

        result.Regressed = result.Reasons.Count > 0;
        return result;
    }

    /// <summary>涨幅是否值得提醒:**既看比例也看绝对增量**(只看比例 ⇒ 60→66 tok 天天报警).</summary>
    public static bool Rise(double before, double after, double minDelta)
    {
        if (before <= 0) return false;
        return after - before >= minDelta && after >= before * 1.10;
    }

    private static double Pct(double before, double after) => before <= 0 ? 0 : (after - before) / before;

    private static string Safe(string s)
    {
        var chars = (s ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        var name = new string(chars);
        return name.Length == 0 ? "none" : name;
    }

    internal static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
