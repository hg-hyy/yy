using System.Collections.Concurrent;

namespace Agent.Middlewares;

/// <summary>
/// 单次 run 的硬预算。默认值刻意宽松（一次对话正常用不到），只用来拦"停不下来"的病态循环。
/// 可用 <c>logs/run-budget.txt</c> 覆盖：<c>iterations=40</c> / <c>tools=120</c> /
/// <c>identical=3</c> / <c>minutes=45</c> / <c>cost=20</c>（元，0=关闭）。
/// </summary>
public sealed record RunBudget(
    int MaxIterations, int MaxToolCalls, int MaxIdenticalCalls, int MaxMinutes,
    // ★ 2026-11-29（借鉴 OpenDeepWiki 源码探索预算，ts开发方案 §5.4）：
    //   源探索（ListDirectory / SearchFiles / ReadFile）单独计数与累计字符。
    //   这几类最容易被"反复换关键词搜、逐个目录列"无限吃掉，而模型自己看不出边际收益已归零。
    //   与上面的四道全局上限并列，不另建平行系统。默认宽松（正常一次对话用不完）。
    int MaxSourceOps = 60, int MaxSourceChars = 240_000,
    // ★★★ 2026-12-04（P1-11）：**成本硬闸**（微元）。0 = 关闭（默认）。
    //   钱是用户自己的，默认替人设上限不合适；但一旦在 run-budget.txt 里写 `cost=20`，
    //   累计费用触顶就与其它四道一样"终结本轮"，而不是只在日志里事后展示。
    long MaxCostMicros = 0)
{
    public static readonly RunBudget Default = new(40, 120, 3, 45);

    private static RunBudget? _current;
    private static readonly object Gate = new();

    public static RunBudget Current
    {
        get { lock (Gate) return _current ??= LoadFromFile() ?? Default; }
    }

    public static void Reload()
    {
        lock (Gate) _current = LoadFromFile() ?? Default;
    }

    private static RunBudget? LoadFromFile()
    {
        try
        {
            var iterations = Default.MaxIterations;
            var tools = Default.MaxToolCalls;
            var identical = Default.MaxIdenticalCalls;
            var minutes = Default.MaxMinutes;
            var sourceOps = Default.MaxSourceOps;
            var sourceChars = Default.MaxSourceChars;
            var costMicros = Default.MaxCostMicros;

            // ★★★ 2026-12-04（P1-9）：**txt 兜底、json 覆盖**（新配置优先，老配置仍然认）。
            //   先解析 txt（兼容层），再让 agent-tuning.json 覆盖同名项 —— json 有 schema 校验，
            //   非法项会告警而不是像 txt 那样静默忽略。
            var fromJson = false;

            var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "run-budget.txt");
            if (File.Exists(path))
            {
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var idx = line.IndexOf('=');
                    if (idx <= 0) continue;

                    var keyName = line[..idx].Trim().ToLowerInvariant();
                    var rawValue = line[(idx + 1)..].Trim();

                    // ★ 2026-12-04（P1-11）：cost 的单位是**元**且允许小数（cost=0.5），
                    //   不能走下面的 int.TryParse。0 / 非法 / 负数一律视为"关闭"（保持旧行为）。
                    if (keyName == "cost")
                    {
                        if (double.TryParse(rawValue, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out var yuan)
                            && yuan > 0 && !double.IsNaN(yuan) && !double.IsInfinity(yuan))
                        {
                            costMicros = (long)Math.Round(yuan * 1_000_000d);
                        }
                        continue;
                    }

                    if (!int.TryParse(rawValue, out var n)) continue;

                    switch (keyName)
                    {
                        case "iterations": iterations = Math.Clamp(n, 1, 500); break;
                        case "tools": tools = Math.Clamp(n, 1, 2000); break;
                        case "identical": identical = Math.Clamp(n, 1, 50); break;
                        case "minutes": minutes = Math.Clamp(n, 1, 600); break;
                        case "sourceops": sourceOps = Math.Clamp(n, 1, 2000); break;
                        case "sourcechars": sourceChars = Math.Clamp(n, 1_000, 10_000_000); break;
                    }
                }
            }

            // ── json 覆盖 ──
            double jv;
            if (AgentTuning.TryGetNumber("runBudget", "iterations", out jv)) { iterations = Math.Clamp((int)jv, 1, 500); fromJson = true; }
            if (AgentTuning.TryGetNumber("runBudget", "tools", out jv)) { tools = Math.Clamp((int)jv, 1, 2000); fromJson = true; }
            if (AgentTuning.TryGetNumber("runBudget", "identical", out jv)) { identical = Math.Clamp((int)jv, 1, 50); fromJson = true; }
            if (AgentTuning.TryGetNumber("runBudget", "minutes", out jv)) { minutes = Math.Clamp((int)jv, 1, 600); fromJson = true; }
            if (AgentTuning.TryGetNumber("runBudget", "sourceops", out jv)) { sourceOps = Math.Clamp((int)jv, 1, 2000); fromJson = true; }
            if (AgentTuning.TryGetNumber("runBudget", "sourcechars", out jv)) { sourceChars = Math.Clamp((int)jv, 1_000, 10_000_000); fromJson = true; }
            if (AgentTuning.TryGetNumber("runBudget", "cost", out jv)) { costMicros = (long)Math.Round(jv * 1_000_000d); fromJson = true; }

            // 既没有 txt 也没有 json ⇒ 用 Default（返回 null，行为与改动前一致）
            if (!File.Exists(path) && !fromJson) return null;

            return new RunBudget(iterations, tools, identical, minutes, sourceOps, sourceChars, costMicros);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>预算快照（给日志与单测看，不参与判定）。</summary>
public sealed record RunBudgetSnapshot(
    int ToolCalls, int MaxIterationsSeen, int IdenticalBlocks, int LimitBlocks, TimeSpan Elapsed,
    int SourceOps = 0, long SourceChars = 0);

/// <summary>
/// ★★★ 2026-11-15（移植 pi 的 <c>finishTurn</c> 决策与 <c>ToolExecutionMode.terminate</c>）：
/// **代码级**的循环预算，替代"在提示词里写最多 N 步"。
///
/// <para><b>为什么要代码级</b>：提示词约束是"请求模型配合"。pi 的 <c>runLoop</c> 把收尾做成
/// 显式的 <c>{action:"end"}</c> 决策，而 MAF 里对应的是
/// <see cref="Microsoft.Extensions.AI.FunctionInvocationContext.Terminate"/>：置 true 后
/// 框架跑完本批工具就停止循环，不会再发下一次模型请求。这是"真的停"，不是"劝它停"。</para>
///
/// <para><b>四道判据</b>（对应 pi 的循环出口）：
/// ① 工具循环轮次超限（<c>Iteration</c>）——防"想不完"；
/// ② 本 run 工具调用总数超限——防"做不完"；
/// ③ 同一工具同一参数重复超限——防"同一件事反复做"，这类最烧 token 且模型自己看不出来；
/// ④ 墙钟超时——防挂死型循环（上游每次都很慢，轮次却没涨）。</para>
///
/// <para><b>为什么用 AsyncLocal</b>：与 <see cref="TruncatedToolCallGuard"/> 相反，这里的
/// 作用方向是"向下流"——run 开始时设定，工具执行深处读取，正好是 AsyncLocal 的语义。</para>
///
/// <para><b>★★★ 父子共享（2026-11-15，L5 修复）</b>：<c>AsyncLocal</c> 的**写入不回流**，
/// 所以旧注释「子 Agent 由父上下文派生时会共享同一份预算」与实现相反——
/// 子 Agent 的 <c>BeginSessionRun</c> 每次都 <c>Begin</c> 一份新的，主 40 轮 + 每子 40 轮 +
/// 每孙 40 轮，单次用户请求的真实上限被放大到 120 轮以上，45 分钟墙钟也只对各自那份计时。
/// 现在拆成两层：**计数器（调用数 / 同参重复 / 墙钟 / 拦截数）挂在共享盒上，父子同一份**；
/// **轮次上限用各自 Agent 自己的预算**（否则子 Agent 的 <c>maxTurns</c> 会被父的 40 覆盖，
/// L1 那个修复立刻失效）。委派方传 <c>reuseIfPresent: true</c>。</para>
/// </summary>
public static class RunBudgetGuard
{
    /// <summary>一次用户请求一份的计数器（父子共享）。</summary>
    private sealed class SharedCounters
    {
        public required DateTime StartedAt { get; init; }
        public int ToolCalls;
        public int IdenticalBlocks;
        public int LimitBlocks;

        // 源探索子预算（List/Grep/Read）：次数 + 累计结果字符（父子共享同一份）。
        public int SourceOps;
        public long SourceChars;
        /// <summary>已发过"探索预算耗尽"提示没有——只提示一次，避免每条结果都刷一遍。</summary>
        public int SourceHinted;

        /// <summary>
        /// ★★★ 2026-12-04：最后一次**终结性**预算拦截的类别
        /// （<c>iterations</c> / <c>minutes</c> / <c>tools</c> / <c>source</c>）。
        ///
        /// <para><b>为什么要记</b>：<see cref="TryBlock"/> 只把 <c>Terminate</c> 置真，
        /// 框架跑完本批就停 —— 回到 <c>AgentService</c> 时它看到的只是一次"正常结束"，
        /// 结局被写成 Completed/None。用户看到"答完了"，实际是被预算掐断；
        /// 评测也统计不到"预算触顶率"，于是阈值永远无法标定。</para>
        ///
        /// <para>不参与判定，只供收尾时翻译成 <c>AgentStopReason.BudgetExhausted</c>。</para>
        /// </summary>
        public string? LastTerminateKind;

        /// <summary>与 <see cref="LastTerminateKind"/> 配套的上限值（文案里要写清"到多少了"）。</summary>
        public int LastTerminateLimit;

        /// <summary>成本闸触顶时的上限（微元）。单独存：金额要带小数，塞不进 int 的"次数"口径。</summary>
        public long LastTerminateCostMicros;

        public readonly ConcurrentDictionary<string, int> IdenticalCounts = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// 源探索类工具（2026-11-29）：列目录 / 搜索 / 读文件。这三类最容易被"反复换关键词 / 逐目录列"
    /// 无限消耗，而边际收益很快归零。名字与工具注册处保持一致（ListDirectory / SearchFiles / ReadFile）。
    /// </summary>
    private static bool IsSourceExploration(string tool)
        => tool is "ListDirectory" or "SearchFiles" or "ReadFile";

    private sealed class RunState
    {
        /// <summary>本 Agent 自己的预算（子 Agent 的 <c>maxTurns</c> 覆盖落在这里）。</summary>
        public required RunBudget Budget { get; init; }

        /// <summary>父子共享的计数器。</summary>
        public required SharedCounters Shared { get; init; }

        /// <summary>本 Agent 自己的循环轮次水位（轮次是「本 Agent 的循环」，不跨 Agent 累加）。</summary>
        public int MaxIterationSeen;
    }

    private static readonly AsyncLocal<RunState?> Current = new();

    /// <summary>开一次 run（AgentService 在每次用户请求开始时调用）。</summary>
    /// <param name="sessionId">会话 id（仅用于日志/排障，不参与判定）。</param>
    /// <param name="maxIterations">
    /// 本次 run 的轮次上限覆盖值。子 Agent 传它自己定义里的 <c>maxTurns</c>——
    /// ★ 2026-11-15（P1，L1）：在这之前 <c>maxTurns</c> **只写在提示词里**，模型不配合就
    /// 无限循环，实际天花板是 FICC 的常量 40，子 Agent 定义的 3~12 步完全没生效。
    /// 传 null / <=0 表示用全局默认。
    /// </param>
    /// <param name="reuseIfPresent">
    /// ★★★ L5（2026-11-15）：为 true 且**已有** run 时，复用它的共享计数器
    /// （工具调用总数 / 同参重复 / 墙钟 / 拦截数），只把轮次上限换成自己的。
    /// 没有现成 run（程序化调用 / 父 run 已结束）时照常新建。
    /// </param>
    public static void Begin(string? sessionId = null, int? maxIterations = null, bool reuseIfPresent = false)
    {
        var budget = RunBudget.Current;
        if (maxIterations is > 0)
            budget = budget with { MaxIterations = maxIterations.Value };

        var parent = Current.Value;
        var shared = reuseIfPresent && parent != null
            ? parent.Shared
            : new SharedCounters { StartedAt = DateTime.UtcNow };

        Current.Value = new RunState
        {
            Budget = budget,
            Shared = shared,
        };
    }

    /// <summary>结束 run。不调也不会泄漏（下次 Begin 覆盖），但调了能让快照早一点释放。</summary>
    public static void End() => Current.Value = null;

    public static bool IsActive => Current.Value is not null;

    /// <summary>
    /// 本次 run 被预算**终结**过的类别（<c>iterations</c> / <c>minutes</c> / <c>tools</c> / <c>source</c>）；
    /// 没被终结返回 null。收尾时据此把结局翻成 <c>AgentStopReason.BudgetExhausted</c>。
    /// <para>同参重复（identical）不算：它只拦一次调用，不终止循环。</para>
    /// </summary>
    public static string? LastTerminateKind
        => Current.Value is { } s ? Volatile.Read(ref s.Shared.LastTerminateKind) : null;

    /// <summary>与 <see cref="LastTerminateKind"/> 配套的上限值；没被终结返回 0。</summary>
    public static int LastTerminateLimit
        => Current.Value is { } s ? Volatile.Read(ref s.Shared.LastTerminateLimit) : 0;

    /// <summary>成本闸触顶时的上限（微元）；不是 cost 类终结则为 0。</summary>
    public static long LastTerminateCostMicros
        => Current.Value is { } s ? Volatile.Read(ref s.Shared.LastTerminateCostMicros) : 0;

    public static RunBudgetSnapshot Snapshot()
    {
        var state = Current.Value;
        if (state is null) return new RunBudgetSnapshot(0, 0, 0, 0, TimeSpan.Zero);

        // 计数为「整次用户请求」口径（含委派），轮次水位为本 Agent 口径。
        return new RunBudgetSnapshot(
            Volatile.Read(ref state.Shared.ToolCalls),
            Volatile.Read(ref state.MaxIterationSeen),
            Volatile.Read(ref state.Shared.IdenticalBlocks),
            Volatile.Read(ref state.Shared.LimitBlocks),
            DateTime.UtcNow - state.Shared.StartedAt,
            Volatile.Read(ref state.Shared.SourceOps),
            Interlocked.Read(ref state.Shared.SourceChars));
    }

    /// <summary>
    /// 判定这一次调用是否放行。
    /// </summary>
    /// <param name="tool">工具名。</param>
    /// <param name="argsJson">已序列化参数（用于识别"同参重复"）。</param>
    /// <param name="iteration">框架给的循环轮次（<c>FunctionInvocationContext.Iteration</c>）。</param>
    /// <param name="blockText">被拦时回给模型的文本（模型可见措辞）。</param>
    /// <param name="terminate">被拦时是否应顺带结束整个循环（<c>context.Terminate = true</c>）。</param>
    /// <returns>true = 拦下，不执行。</returns>
    public static bool TryBlock(string tool, string? argsJson, int iteration, out string blockText, out bool terminate)
    {
        blockText = "";
        terminate = false;

        // 没开 run（程序化调用 / 子 Agent 未显式 Begin）时按需建一份：
        // 宁可多一层保护，也不要出现"这条路没有预算"的盲区。
        var state = Current.Value;
        if (state is null)
        {
            state = new RunState
            {
                Budget = RunBudget.Current,
                Shared = new SharedCounters { StartedAt = DateTime.UtcNow },
            };
            Current.Value = state;
        }

        var budget = state.Budget;
        var shared = state.Shared;

        // ① 循环轮次
        // ★ 2026-11-15（P2，L8）：判据从 `>` 改成 `>=`。旧写法是死条款——
        //   FICC 的循环上限是常量 40（MAXIMUM_ITERATIONS_PER_REQUEST），iteration 永远涨不到 41，
        //   而默认 MaxIterations 也是 40 ⇒ 这条判据永不触发（靠墙钟/调用数兜底，但轮次这条等于没写）。
        //   改成 `>=` 后「40 轮上限」名副其实：第 40 轮就收尾，而不是第 41 轮（永远到不了）。
        if (iteration > 0)
            InterlockedMax(ref state.MaxIterationSeen, iteration);
        if (iteration > 0 && iteration >= budget.MaxIterations)
        {
            Interlocked.Increment(ref shared.LimitBlocks);
            Interlocked.Exchange(ref shared.LastTerminateKind, "iterations");
            Interlocked.Exchange(ref shared.LastTerminateLimit, budget.MaxIterations);
            terminate = true;
            blockText = Wrap(
                $"本轮工具循环已达 {budget.MaxIterations} 轮上限（当前第 {iteration} 轮）",
                "请立即收尾：停止调用任何工具，用文字把已完成的部分、当前卡点和「下一步建议」汇报清楚；"
                + "不要用半成品冒充完成，也不要再申请新的子任务。");
            return true;
        }

        // ④ 墙钟（放在调用计数之前：挂死型循环往往轮次涨得很慢）
        var elapsed = DateTime.UtcNow - shared.StartedAt;
        if (elapsed > TimeSpan.FromMinutes(budget.MaxMinutes))
        {
            Interlocked.Increment(ref shared.LimitBlocks);
            Interlocked.Exchange(ref shared.LastTerminateKind, "minutes");
            Interlocked.Exchange(ref shared.LastTerminateLimit, budget.MaxMinutes);
            terminate = true;
            blockText = Wrap(
                $"本次任务已运行 {elapsed.TotalMinutes:F0} 分钟，超过 {budget.MaxMinutes} 分钟上限",
                "请立即收尾：写清已完成什么、卡在哪、还差什么；需要继续就请用户重新发起。");
            return true;
        }

        // ⑥ 成本硬闸（2026-12-04，P1-11）：累计费用触顶就收尾。
        //   放在墙钟之后、调用计数之前：与墙钟同类（"资源已耗尽"），不该再吃一次调用额度。
        //   MaxCostMicros=0 表示关闭（默认）；TokenMeter 没有计量盒时读 0，不会误判。
        if (budget.MaxCostMicros > 0 && TokenMeter.CurrentCostMicros >= budget.MaxCostMicros)
        {
            Interlocked.Increment(ref shared.LimitBlocks);
            Interlocked.Exchange(ref shared.LastTerminateKind, "cost");
            Interlocked.Exchange(ref shared.LastTerminateCostMicros, budget.MaxCostMicros);
            terminate = true;
            blockText = Wrap(
                $"本次任务累计费用已达 {ModelPricing.FormatYuan(budget.MaxCostMicros)} 上限",
                "请立即收尾：写清已完成什么、卡在哪、还差什么；需要继续就请用户重新发起，"
                + "或在 logs/run-budget.txt 里调整 cost 上限。");
            return true;
        }

        // ② 总调用数
        var calls = Interlocked.Increment(ref shared.ToolCalls);
        if (calls > budget.MaxToolCalls)
        {
            Interlocked.Increment(ref shared.LimitBlocks);
            Interlocked.Exchange(ref shared.LastTerminateKind, "tools");
            Interlocked.Exchange(ref shared.LastTerminateLimit, budget.MaxToolCalls);
            terminate = true;
            blockText = Wrap(
                $"本次任务的工具调用已达 {budget.MaxToolCalls} 次上限",
                "请立即收尾并用文字汇报：完成了什么、卡在哪、还差什么。不要再用工具凑结果。");
            return true;
        }

        // ⑤ 源探索子预算（2026-11-29）：List/Grep/Read 次数上限。超了 terminate——
        //   探索预算耗尽意味着"该基于已有证据产出了"，继续换关键词多半是空转。
        //   计数放在总调用数（②）之后：它已经吃掉一次 ToolCalls，这里只单独看源探索口径。
        if (IsSourceExploration(tool))
        {
            var ops = Interlocked.Increment(ref shared.SourceOps);
            var charsOver = Interlocked.Read(ref shared.SourceChars) > budget.MaxSourceChars;
            if (ops > budget.MaxSourceOps || charsOver)
            {
                Interlocked.Increment(ref shared.LimitBlocks);
                Interlocked.Exchange(ref shared.LastTerminateKind, "source");
                Interlocked.Exchange(ref shared.LastTerminateLimit, budget.MaxSourceOps);
                terminate = true;
                // ★ 2026-11-30：SourceHinted 之前只声明、从未赋值（构建警告 CS0414），
                //   "只提示一次"其实是空话 —— 每次超预算都重复同一段长文案。
                //   现在用 CompareExchange 保证只有第一个超预算的调用拿到完整提示。
                var firstHint = Interlocked.CompareExchange(ref shared.SourceHinted, 1, 0) == 0;
                blockText = firstHint
                    ? SourceBudgetBlockText(
                        ops > budget.MaxSourceOps ? budget.MaxSourceOps : ops - 1, shared)
                    : Wrap("源探索仍然超出预算",
                        "同前一次提示：不要再换关键词或换目录重搜，立刻基于已有证据作答或产出。");
                return true;
            }
        }

        // ③ 同参重复（不看工具名是否同名——同参已在 key 里）
        var key = $"{tool}\u001f{Normalize(argsJson)}";
        var seen = shared.IdenticalCounts.AddOrUpdate(key, 1, static (_, n) => n + 1);
        if (seen > budget.MaxIdenticalCalls)
        {
            Interlocked.Increment(ref shared.IdenticalBlocks);
            // 不 terminate：模型很可能只是需要换个参数，给它一次改主意的机会。
            blockText = Wrap(
                $"「{tool}」用完全相同的参数已被调用 {seen - 1} 次，本次调用未执行",
                "重复同样参数不会得到不同结果。换参数、换定位方式或换工具；"
                + "确实无路可走就把卡点如实告诉用户，不要继续空转。");
            return true;
        }

        return false;
    }

    /// <summary>
    /// 记一次源探索的**结果字符数**（2026-11-29）。在工具结果回写处调用。
    /// 累计超预算后，**下一次** TryBlock 会因"字符已超"直接拦本次源探索（次数没超也一样）——
    /// 这样模型能立刻拿到"探索预算耗尽、基于已有证据作答"的结构化提示，而不是先把结果读完。
    /// </summary>
    public static void RecordSourceResult(string tool, int chars)
    {
        if (!IsSourceExploration(tool) || chars <= 0) return;
        var state = Current.Value;
        if (state is null) return;
        Interlocked.Add(ref state.Shared.SourceChars, chars);
    }

    /// <summary>源探索累计字符是否已超预算（供 TryBlock 与日志判断）。</summary>
    public static bool SourceCharsExceeded()
    {
        var state = Current.Value;
        return state is not null && Interlocked.Read(ref state.Shared.SourceChars) > state.Budget.MaxSourceChars;
    }

    private static string SourceBudgetBlockText(int maxOps, SharedCounters shared)
        => Wrap(
            $"源探索（列目录/搜索/读文件）已达 {maxOps} 次上限"
            + $"（累计读取约 {Interlocked.Read(ref shared.SourceChars) / 1024} KB）",
            "探索预算已耗尽，不要再换关键词或换目录重搜。立刻**基于已经拿到的证据**作答或产出；"
            + "若关键信息确实缺失，就在结论里明确写出「缺什么、为什么现有证据不足以判断」，"
            + "让用户补充，而不是继续空转。");

    /// <summary>清空（测试用）。</summary>
    public static void Reset() => Current.Value = null;

    private static string Wrap(string head, string hint)
        => $"[run-budget] {head}。\n该调用未被执行。\nhint: {hint}";

    private static string Normalize(string? argsJson)
    {
        var value = (argsJson ?? "").Trim();
        // 抹掉全部空白：同一组参数序列化成 {"a":1} 与 { "a" : 1 } 不该被当成"不同参数"，
        // 否则模型只要换个缩进就能绕开重复判定。
        return string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current) return;
        }
        while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
