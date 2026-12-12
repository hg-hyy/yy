using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Agent.Middlewares;

/// <summary>
/// 一次 run 结束时的用量快照（2026-11-14）。
///
/// <para><b>为什么要有</b>：多步任务里一条用户消息会触发 N 次模型请求，旧实现每次都往
/// UI 日志打一行 <c>[Streaming][Chat] Model: ...</c>，几十行刷屏、还看不出总账。
/// 现在逐次明细只落文件（<c>TokenUsage/yyyyMMdd.log</c>），UI 在 run 结束时
/// 按这个快照打唯一一条总量。</para>
/// </summary>
public sealed class TokenUsageSummary
{
    public long Input { get; init; }
    public long Output { get; init; }

    /// <summary>本次 run 的模型请求数（流式多帧累计 usage 已在 StreamWithUsageAsync 合并成一次提交）。</summary>
    public int Records { get; init; }

    /// <summary>出现过的模型，多个用 / 连接。</summary>
    public string Models { get; init; } = "unknown";

    /// <summary>出现过的来源标签（Chat / Memory / Compaction），多个用 + 连接。</summary>
    public string Tags { get; init; } = "Chat";

    // ── 2026-11-14：DeepSeek 硬盘缓存命中观测 ───────────────────────────────
    // ★★★ 缓存命中 token **已计入 Input**，绝不能相加；这里只是把「其中有多少是命中」
    // 标出来，用来判断「动态工具 / SOP 注入有没有把官方缓存前缀打没」。
    /// <summary>已上报缓存信息的请求里，命中缓存的输入 token 之和。</summary>
    public long CachedInput { get; init; }

    /// <summary>已上报缓存信息的请求里，未命中（按原价计费）的输入 token 之和 = 这些请求的 Input - CachedInput。</summary>
    public long CacheMissInput { get; init; }

    /// <summary>多少条模型请求上报了缓存字段；0 = 端点/SDK 完全没给，不能当成「命中 0」。</summary>
    public int CacheReportedRecords { get; init; }

    public bool CacheReported => CacheReportedRecords > 0;

    // ── 2026-11-16：按账单计价的估算（借鉴 TokenEconomizer）─────────────────
    //  ★★★ 主口径**不含缓存折扣**：端点自报的 cached_tokens 与官方账单对不上（实测 13,824 vs 0），
    //    所以金额一律按"入×入价 + 出×出价"算；折扣只作为「假设它真按缓存价计费」的参考值另列。

    /// <summary>估算费用（微元，1e-6 元）。**整数**：double 累加几十次请求会在末位漂移。</summary>
    public long CostMicros { get; init; }

    /// <summary>假设自报的缓存命中真按缓存价计费时的省额（微元）。**仅供参考，非账单口径**。</summary>
    public long CacheDiscountMicros { get; init; }

    /// <summary>多少条请求用了价格表里没有的模型（&gt;0 时金额带 <c>*</c>）。</summary>
    public int UnpricedRecords { get; init; }

    public long Total => Input + Output;
    public bool IsEmpty => Records == 0;

    /// <summary>唯一一条 UI 日志的文本。</summary>
    public string Format()
    {
        // 「模型请求 N 次」而不是「统计 N 次」：用户实测把后者误读成「重复统计了 N 次」。
        var text = $"模型 {Models} | 来源 {Tags} | 模型请求 {Records} 次 | " +
                   $"[Token] 入 {Input:N0} / 出 {Output:N0} / 合计 {Total:N0}";

        if (!IsEmpty)
        {
            text += $" | [费用] ≈{ModelPricing.FormatYuan(CostMicros)}"
                    + (UnpricedRecords > 0 ? "*" : "");
            if (UnpricedRecords > 0) text += $"（{UnpricedRecords} 次用了未定价模型，按默认价估）";
            if (CacheDiscountMicros > 0)
                text += $"（若缓存按缓存价计费，另可省 {ModelPricing.FormatYuan(CacheDiscountMicros)}，仅供参考）";
        }

        if (!CacheReported) return text + " | [缓存] 端点未上报";

        // ★★★ 2026-11-15 实测：端点自报 cached_tokens=13,824，而官方账单 4 次请求
        //   「缓存Token数」全是 0、费用按全价计 ⇒ 这个字段**不能**叫「命中」，
        //   更不能拿它推算命中率 / 省钱额。UI 只如实写「端点自报」，口径以账单为准。
        var coverage = CacheReportedRecords == Records
            ? ""
            : $"（{CacheReportedRecords}/{Records} 次上报）";
        return text + $" | [缓存] 端点自报 cached_tokens {CachedInput:N0}{coverage}" +
               "（非账单口径，勿用于费用估算）";
    }
}

/// <summary>
/// 一次请求内的 token 计量（2026-11-05）。
///
/// <para><b>为什么需要</b>：用量原来只写进日志文本（<c>UsageMiddleware</c>），程序里拿不到数字，
/// 于是"这次委派花了多少 token""RAG 值不值"全靠翻日志数。这里用 <see cref="AsyncLocal{T}"/>
/// 把计量器挂到当前异步上下文：中间件累加、调用方（<c>AgentService.SendAsync</c> /
/// <c>SendStreamingAsync</c>）在结束时取走，天然按请求隔离，不会把并发请求的用量算到一起。</para>
/// </summary>
internal static class TokenMeter
{
    private sealed class Box
    {
        // 同一个 AsyncLocal box 可能被并行分支共享（并行工具调用），累加必须加锁
        public readonly object Sync = new();
        public long Input;
        public long Output;
        public int Records;
        public long CachedInput;
        public long ReportedInput;      // 只有上报了缓存字段的请求，其 Input 才参与「未命中」推算
        public int CacheReportedRecords;

        // 2026-11-16：计价（微元）。同样是累加量，跨并行分支要跟其它字段一起加锁。
        public long CostMicros;
        public long CacheDiscountMicros;
        public int UnpricedRecords;
        public readonly HashSet<string> Models = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Tags = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly AsyncLocal<Box?> Current = new();

    /// <summary>
    /// 一行"用量播报"，作为一条 user 消息发给模型（2026-12-04，调研报告 ④）。
    ///
    /// <para><b>为什么值得发</b>：模型不知道自己在花多少钱，于是"再搜一次"和"直接答"
    /// 对它是等价的。把累计用量摆在它眼前，它才会做成本权衡 —— 这是 FreeHand 证明过的、
    /// 最便宜的自我约束手段（它每轮都发一行 status）。</para>
    ///
    /// <para><b>为什么用 <c>ChatRole.User</c></b>：与 <see cref="StuckDetector"/> 的 nudge 一致 ——
    /// Anthropic 不接受 messages 里的 system 角色，GLM 只认第一条 system，用 user + 明确前缀
    /// 是唯一在四家端点上都不会 400 的写法。</para>
    ///
    /// <para><b>为什么不改 system prompt</b>：那会让每轮的技术前缀都变、prompt cache 全失效
    /// （<c>PromptCacheMeter</c> 就是量这个的）。追加在消息末尾只多一条，前缀照样命中。</para>
    /// </summary>
    public static string StatusLine()
    {
        var box = Current.Value;
        if (box is null) return "";

        lock (box.Sync)
        {
            if (box.Records == 0) return "";   // 首轮还没有用量，不必播报

            string cached = box.CachedInput > 0 ? $"，缓存 {FormatK(box.CachedInput)}" : "";
            return $"[harness] 第 {box.Records} 次调用 | 累计输入 {FormatK(box.Input)} tok{cached}"
                 + $" | 输出 {FormatK(box.Output)} tok | 费用 ≈{ModelPricing.FormatYuan(box.CostMicros)}。"
                 + "回答前先判断：已有信息够不够？不够再查，够就直接答。";
        }
    }

    private static string FormatK(long n) => n >= 1000 ? $"{n / 1000.0:F1}k" : n.ToString();

    /// <summary>
    /// ★★★ 2026-12-04（P1-11）：当前作用域内**已累计的费用**（微元）。
    ///
    /// <para><b>为什么要暴露它</b>：此前只有事后展示（<c>[费用] ≈¥0.0123</c>），没有硬闸 ——
    /// 一次跑全量回归 + 多子 Agent 委派可能到几十元，用户只能在日志里事后发现。
    /// 成本闸必须在**花出去之前**能读到当前累计值，否则拦不住下一次请求。</para>
    ///
    /// <para>没有计量盒（程序化调用未 Begin）时返回 0 —— 调用方据此视为"未启用"，
    /// 不会因为读不到就误判超支。</para>
    /// </summary>
    public static long CurrentCostMicros
    {
        get
        {
            var box = Current.Value;
            if (box is null) return 0;
            lock (box.Sync) return box.CostMicros;
        }
    }

    /// <summary>
    /// 当前作用域的**实时**用量快照（2026-12-09，统一 meter 用）。
    ///
    /// <para>与 <see cref="CurrentCostMicros"/> 同理：没有计量盒（程序化调用未 Begin）
    /// 时返回 <see cref="TokenUsageSummary.IsEmpty"/> 为 true 的空快照，调用方据此
    /// 视作"未启用"，不能因为读不到就报 0 token 骗人。</para>
    ///
    /// <para>刻意复用 <see cref="BuildSummary"/>（baseline=null = 全量口径），
    /// 不另写一套累加 —— 两套口径迟早漂移，而 meter 的价值全在"和日志里那个数一样"。</para>
    /// </summary>
    public static TokenUsageSummary CurrentSnapshot()
    {
        var box = Current.Value;
        return box is null
            ? new TokenUsageSummary()
            : BuildSummary(box, null);
    }

    /// <summary>兼容旧调用：只要总量，不关心汇总明细。</summary>
    public static IDisposable Begin(Action<long, long> onEnd, bool reuseIfPresent = false)
        => Begin((input, output, _) => onEnd(input, output), reuseIfPresent);

    /// <summary>
    /// 开始一次计量；返回的 <see cref="IDisposable"/> 释放时（含异常退出）回调总量与快照。
    /// </summary>
    /// <param name="onEnd">结束回调（报的是**本次作用域自己**的用量）。</param>
    /// <param name="reuseIfPresent">
    /// ★★ K2（2026-11-15）：为 true 且**已有**计量盒时不再新建，本次用量累加进父那一份——
    /// 父 run 收尾时的汇总才含委派消耗。旧实现一律新建盒 ⇒ 子 Agent 的 <c>SendAsync</c>
    /// 一 <c>Begin</c>，父的 summary 就完全看不到子花了多少，而 <c>SubAgentTools</c>
    /// 又把子 Agent 的 <c>LastPromptTokens</c> 单独塞进任务快照，等于「知道这笔账、但没汇总」。
    /// <para>回调仍报「本次自己的增量」（用基线做差），所以子 Agent 的
    /// <c>LastPromptTokens</c> 不会被父的累计值污染。没有父盒时照常新建——
    /// 程序化调用方（GenerateService / SUT suite）行为不变。</para>
    /// </param>
    public static IDisposable Begin(Action<long, long, TokenUsageSummary> onEnd, bool reuseIfPresent = false)
    {
        var previous = Current.Value;

        // 有父盒子且被要求复用 ⇒ 不换 Current.Value，只记一份基线算增量。
        if (reuseIfPresent && previous != null)
            return new SharedScope(previous, onEnd);

        var box = new Box();
        Current.Value = box;
        return new Scope(previous, box, onEnd);
    }

    /// <summary>
    /// 中间件每收到一次 usage 就累加（流式每帧、非流式每次响应）。无 run 时是 no-op。
    /// <paramref name="cachedInput"/> 为 null 表示「端点没上报缓存字段」，非 null（含 0）表示上报了；
    /// 二者语义不同，不能都用 0，否则「没数据」会被误读成「一个 token 都没命中」。
    /// </summary>
    public static void Add(long inputTokens, long outputTokens, string? model = null, string? tag = null,
        long? cachedInput = null)
    {
        var box = Current.Value;
        if (box == null) return;

        lock (box.Sync)
        {
            box.Input += inputTokens;
            box.Output += outputTokens;
            box.Records++;

            // ★ 2026-11-16：计价与计量一起做——用量与模型名只有在这里同时拿得到。
            var price = ModelPricing.For(model);
            box.CostMicros += price.Micros(inputTokens, outputTokens);
            if (!price.IsKnown) box.UnpricedRecords++;

            if (cachedInput.HasValue)
            {
                var hit = Math.Max(0, cachedInput.Value);
                box.CachedInput += hit;
                box.ReportedInput += inputTokens;
                box.CacheReportedRecords++;
                box.CacheDiscountMicros += price.CacheDiscountMicros(inputTokens, hit);
            }
            if (!string.IsNullOrWhiteSpace(model)) box.Models.Add(model.Trim());
            if (!string.IsNullOrWhiteSpace(tag)) box.Tags.Add(tag.Trim());
        }
    }

    /// <summary>
    /// 某一时刻的计数器快照，用来算「本次作用域增量」。
    /// 模型 / 来源**集合必须复制**：直接引用会被后续 Add 改到，差分就永远是空集。
    /// </summary>
    private readonly record struct Baseline(
        long Input, long Output, int Records, long CachedInput, long ReportedInput, int CacheReportedRecords,
        long CostMicros, long CacheDiscountMicros, int UnpricedRecords,
        string[] Models, string[] Tags)
    {
        public static Baseline Capture(Box box)
        {
            lock (box.Sync)
            {
                return new Baseline(box.Input, box.Output, box.Records, box.CachedInput,
                    box.ReportedInput, box.CacheReportedRecords,
                    box.CostMicros, box.CacheDiscountMicros, box.UnpricedRecords,
                    [.. box.Models], [.. box.Tags]);
            }
        }
    }

    /// <summary>
    /// 从盒子里取快照。<paramref name="baseline"/> 非 null 时只算「基线之后」的增量——
    /// 共享父盒子时，子作用域靠它拿到**自己**的用量而不是父的累计值。
    /// </summary>
    private static TokenUsageSummary BuildSummary(Box box, Baseline? baseline)
    {
        lock (box.Sync)
        {
            var input = box.Input - (baseline?.Input ?? 0);
            var output = box.Output - (baseline?.Output ?? 0);
            var cached = box.CachedInput - (baseline?.CachedInput ?? 0);
            var reported = box.ReportedInput - (baseline?.ReportedInput ?? 0);
            var cacheRecords = box.CacheReportedRecords - (baseline?.CacheReportedRecords ?? 0);
            var cost = box.CostMicros - (baseline?.CostMicros ?? 0);
            var discount = box.CacheDiscountMicros - (baseline?.CacheDiscountMicros ?? 0);
            var unpriced = box.UnpricedRecords - (baseline?.UnpricedRecords ?? 0);

            var modelList = (baseline is null
                    ? box.Models.AsEnumerable()
                    : box.Models.Except(baseline.Value.Models, StringComparer.OrdinalIgnoreCase))
                .ToList();

            var tagList = (baseline is null
                    ? box.Tags.AsEnumerable()
                    : box.Tags.Except(baseline.Value.Tags, StringComparer.OrdinalIgnoreCase))
                .ToList();

            // 差分里没有新模型是常态（子 Agent 与父用同一个模型）。这时退回全集而不是
            // 写 "unknown"——那行日志是给人看的，写 unknown 比写得宽一点更误导。
            if (modelList.Count == 0) modelList = [.. box.Models];
            if (tagList.Count == 0) tagList = [.. box.Tags];

            return new TokenUsageSummary
            {
                Input = input,
                Output = output,
                Records = box.Records - (baseline?.Records ?? 0),
                CachedInput = cached,
                CacheMissInput = Math.Max(0, reported - cached),
                CacheReportedRecords = cacheRecords,
                CostMicros = Math.Max(0, cost),
                CacheDiscountMicros = Math.Max(0, discount),
                UnpricedRecords = Math.Max(0, unpriced),
                Models = modelList.Count == 0
                    ? "unknown"
                    : string.Join("/", modelList.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
                Tags = tagList.Count == 0
                    ? "Chat"
                    : string.Join("+", tagList.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
            };
        }
    }

    private sealed class Scope : IDisposable
    {
        private readonly Box? _previous;
        private readonly Box _box;
        private readonly Action<long, long, TokenUsageSummary> _onEnd;
        private bool _disposed;

        public Scope(Box? previous, Box box, Action<long, long, TokenUsageSummary> onEnd)
        {
            _previous = previous;
            _box = box;
            _onEnd = onEnd;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Current.Value = _previous;

            // 先复制不可变快照再解锁调回调：回调会写日志，别在锁里调外部代码
            var snapshot = BuildSummary(_box, baseline: null);

            try { _onEnd(snapshot.Input, snapshot.Output, snapshot); }
            catch { /* 计量失败不能影响主流程 */ }
        }
    }

    /// <summary>
    /// ★★ K2：共享父计量盒的作用域。**不换 <c>Current.Value</c>、Dispose 也不复位**——
    /// 盒子是父的，孩子从头到尾没动过它（AsyncLocal 的写入本来就只影响本异步流，
    /// 父流程不受孩子 Dispose 影响）。回调报「孩子自己的增量」。
    /// </summary>
    private sealed class SharedScope : IDisposable
    {
        private readonly Box _box;
        private readonly Baseline _baseline;
        private readonly Action<long, long, TokenUsageSummary> _onEnd;
        private bool _disposed;

        public SharedScope(Box box, Action<long, long, TokenUsageSummary> onEnd)
        {
            _box = box;
            _onEnd = onEnd;
            _baseline = Baseline.Capture(box);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            var snapshot = BuildSummary(_box, _baseline);

            try { _onEnd(snapshot.Input, snapshot.Output, snapshot); }
            catch { /* 计量失败不能影响主流程 */ }
        }
    }
}
