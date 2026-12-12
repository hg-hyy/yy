using System;
using System.IO;
using System.Linq;
using System.Text;
using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 「一次 run 只打一条 token 总账」的看门人（2026-11-14）。
///
/// 背景：多步任务里一条用户消息会触发 N 次模型请求，旧实现每次都往 UI 日志打一行
/// "[Streaming][Chat] Model: ..."，几十行刷屏且看不出总消耗。现在逐次明细只落文件
/// （TokenUsage/yyyyMMdd.log），UI 在 run 结束时按 TokenMeter 的快照打唯一一条汇总。
///
/// 这里既测计量本身（累加 / 嵌套 / 异常 / 无 scope），也钉住两条静态契约：
/// ① Record 里不许再出现 AddLog；② 流式与非流式两个 run 边界都必须收口汇总。
/// </summary>
public class TokenUsageSummaryTests
{
    private const string MiddlewaresFile = "src/Agent/Middlewares/AgentMiddlewares.cs";
    private const string AgentServiceFile = "src/Agent/Services/AgentService.cs";

    /// <summary>逐行去 // 注释（记忆铁律：不能整段正则去块注释，会吞掉后续代码）。</summary>
    private static string CodeOnly(string relative)
    {
        var raw = File.ReadAllText(Path.Combine(TestRepo.Root(), relative), Encoding.UTF8);
        return string.Join("\n", raw.Replace("\r\n", "\n").Split('\n')
            .Select(line =>
            {
                var idx = line.IndexOf("//", StringComparison.Ordinal);
                return idx < 0 ? line : line[..idx];
            }));
    }

    private static string RecordBody(string code)
    {
        var start = code.IndexOf("private static void Record(", StringComparison.Ordinal);
        var end = code.IndexOf("internal static void ReportUsageSummary(", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        end.Should().BeGreaterThan(start);
        return code[start..end];
    }

    [Fact]
    public void MultiStepRun_ProducesOneSummary_WithCorrectTotals()
    {
        TokenUsageSummary? captured = null;
        var callbacks = 0;

        using (TokenMeter.Begin((input, output, summary) =>
        {
            callbacks++;
            captured = summary;
        }))
        {
            TokenMeter.Add(100, 20, "DeepSeek-V4-Flash", "Chat");
            TokenMeter.Add(300, 50, "DeepSeek-V4-Flash", "Chat");
            TokenMeter.Add(10, 5, "DeepSeek-V4-Flash", "Memory");
        }

        callbacks.Should().Be(1, "无论中间触发多少次模型请求，run 结束只汇总一次");
        captured.Should().NotBeNull();
        captured!.Input.Should().Be(410);
        captured.Output.Should().Be(75);
        captured.Total.Should().Be(485);
        captured.Records.Should().Be(3);
        captured.Models.Should().Be("DeepSeek-V4-Flash");
        captured.Tags.Should().Contain("Chat").And.Contain("Memory");
        captured.Format().Should().Contain("485").And.Contain("DeepSeek-V4-Flash");
    }

    [Fact]
    public void NestedScopes_AreIsolated_AndOuterResumes()
    {
        TokenUsageSummary? outer = null;
        TokenUsageSummary? inner = null;

        using (TokenMeter.Begin((_, _, s) => outer = s))
        {
            TokenMeter.Add(100, 10, "M1", "Chat");
            using (TokenMeter.Begin((_, _, s) => inner = s))
                TokenMeter.Add(7, 3, "M2", "Compaction");
            TokenMeter.Add(200, 20, "M1", "Chat");
        }

        inner!.Input.Should().Be(7);
        inner.Output.Should().Be(3);
        inner.Models.Should().Be("M2");

        outer!.Input.Should().Be(300, "内层 scope 的用量不能漏进外层，外层也不能被内层重置");
        outer.Output.Should().Be(30);
        outer.Records.Should().Be(2);
        outer.Tags.Should().Be("Chat");
    }

    [Fact]
    public void ExceptionInsideRun_StillReportsSummary()
    {
        TokenUsageSummary? captured = null;

        Action act = () =>
        {
            using (TokenMeter.Begin((_, _, s) => captured = s))
            {
                TokenMeter.Add(42, 8, "M", "Chat");
                throw new InvalidOperationException("boom");
            }
        };

        act.Should().Throw<InvalidOperationException>();
        captured.Should().NotBeNull("取消 / 异常退出也必须知道已经烧了多少 token");
        captured!.Total.Should().Be(50);
    }

    [Fact]
    public void AddWithoutScope_IsNoOp_AndNeverThrows()
    {
        Action act = () => TokenMeter.Add(1, 2, "M", "Memory");
        act.Should().NotThrow("后台记忆提取等无 run 上下文的调用不能炸");
    }

    [Fact]
    public void LegacyBeginOverload_StillReceivesTotals()
    {
        long input = 0, output = 0;
        using (TokenMeter.Begin((i, o) => { input = i; output = o; }))
            TokenMeter.Add(11, 22);

        input.Should().Be(11);
        output.Should().Be(22);
    }

    [Fact]
    public void EmptyRun_IsMarkedEmpty_AndSummaryFormatIsSafe()
    {
        TokenUsageSummary? captured = null;
        using (TokenMeter.Begin((_, _, s) => captured = s)) { }

        captured.Should().NotBeNull();
        captured!.IsEmpty.Should().BeTrue();
        captured.Total.Should().Be(0);
        captured.Format().Should().Contain("unknown");
    }

    // ── 静态契约：防「又把逐次 AddLog 加回来」─────────────────────────────

    [Fact]
    public void Record_WritesDetailOnlyToFile_NeverToUiLog()
    {
        var code = CodeOnly(MiddlewaresFile);
        var body = RecordBody(code);

        body.Should().NotContain("AddLog(", "逐次 usage 再写 UI 日志就会恢复刷屏");
        body.Should().Contain("TokenMeter.Add(", "明细仍要进结构化计量，否则总账为 0");
        body.Should().Contain("TokenUsage", "逐次明细必须落 TokenUsage/yyyyMMdd.log 以便追溯");
        body.Should().Contain("AppLogFiles.AppendLine(");
    }

    [Fact]
    public void UiUsageLog_HasExactlyOneEmitSite_AndItIsTheSummary()
    {
        var code = CodeOnly(MiddlewaresFile);

        (code.Split(new[] { "AddLog(\"UsageMiddleware\"" }, StringSplitOptions.None).Length - 1)
            .Should().Be(1, "UI 上只允许 ReportUsageSummary 一处写用量日志");
        code.Should().Contain("[Token 汇总]");
        code.Should().Contain("summary.IsEmpty", "没有模型请求时不要刷一条全 0 的汇总");
    }

    [Fact]
    public void BothRunBoundaries_CollectAndReportSummary()
    {
        var code = CodeOnly(AgentServiceFile);

        // ★★★ 2026-12-04（P0-2 循环合一）：run 外壳只剩一个（SendStreamingImplAsync），
        //   非流式 = 流式 + 收集器，不再有自己的 TokenMeter 边界。
        //   断言从"恰好 2 处"改成"恰好 1 处" —— 更严：多一处就说明又长出第二条外壳了。
        (code.Split(new[] { "TokenMeter.Begin((input, output, summary)" }, StringSplitOptions.None).Length - 1)
            .Should().Be(1, "只允许一个 run 边界；非流式走流式外壳，自带计量");
        (code.Split(new[] { "ReportUsageSummary(summary)" }, StringSplitOptions.None).Length - 1)
            .Should().Be(1, "汇总只打一条，两条路径各打一次就会出现双份用量");

        // 汇总 scope 必须在 Core 之外：Core 可能因插话残留被跑第二轮，那样会打两条
        var shellStart = code.IndexOf("public async Task SendStreamingAsync(", StringComparison.Ordinal);
        var coreStart = code.IndexOf("private async Task SendStreamingCoreAsync(", StringComparison.Ordinal);
        shellStart.Should().BeGreaterThan(-1);
        coreStart.Should().BeGreaterThan(shellStart);
        code[shellStart..coreStart].Should().Contain("TokenMeter.Begin(",
            "流式汇总必须在薄壳收口，才能覆盖竞态收口的「再跑一轮」");
    }

    // ── 2026-11-14 追加：多帧累计 usage（线上实证 31 帧 In 恒为 9197）────────

    [Fact]
    public void CumulativeUsageFrames_PickOnlyTheFinalOne()
    {
        UsageDetails? acc = null;
        for (int outTok = 1; outTok <= 50; outTok += 7)
        {
            acc = AgentMiddlewares.PickFinalUsage(acc,
                new UsageDetails { InputTokenCount = 9197, OutputTokenCount = outTok });
            if (outTok == 22)
                acc = AgentMiddlewares.PickFinalUsage(acc,
                    new UsageDetails { InputTokenCount = 0, OutputTokenCount = 0 });
        }

        acc.Should().NotBeNull();
        acc!.InputTokenCount.Should().Be(9197, "累计口径下 31 帧只能算一次 9197，不能乘 31");
        acc.OutputTokenCount.Should().Be(50);
    }

    [Fact]
    public void ZeroUsageFrame_DoesNotEraseValidOne_AndFallingBackKeepsLarger()
    {
        var valid = new UsageDetails { InputTokenCount = 9197, OutputTokenCount = 40 };
        AgentMiddlewares.PickFinalUsage(valid, new UsageDetails { InputTokenCount = 0, OutputTokenCount = 0 })
            .Should().BeSameAs(valid);

        AgentMiddlewares.PickFinalUsage(valid, new UsageDetails { InputTokenCount = 10, OutputTokenCount = 1 })
            .Should().BeSameAs(valid, "回落帧保守保留总量更大的那帧");
    }

    [Fact]
    public void DescribeRequestShape_ReportsInstructionToolAndMessageSizes()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "你好")
        };
        var options = new ChatOptions { Instructions = "identity" };

        var shape = AgentMiddlewares.DescribeRequestShape(messages, options);

        shape.Should().Contain("instr=8字").And.Contain("tools=0个/0字").And.Contain("msgs=2条/");
    }

    [Fact]
    public void StreamingPath_SubmitsExactlyOneRecord_InFinally_WithShape()
    {
        var code = CodeOnly(MiddlewaresFile);
        var start = code.IndexOf("private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsageAsync(", StringComparison.Ordinal);
        var end = code.IndexOf("internal static UsageDetails? PickFinalUsage(", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        end.Should().BeGreaterThan(start);

        var body = code[start..end];
        (body.Split(new[] { "Record(" }, StringSplitOptions.None).Length - 1)
            .Should().Be(1, "一个流式请求只能提交一条用量，否则累计帧会被重复累加");
        body.Should().Contain("PickFinalUsage(");
        body.Should().Contain("finally", "取消 / 提前 break 也要提交已产生的用量");
        // ★ 2026-11-29：构成诊断的调用从 DescribeRequestShape(...) 改成 measured?.Describe()
        //   （结果逐字一致，见 DescribeRequestShape 方法自身的实现）；按现在的形态断言，不删约束。
        body.Should().Contain("measured?.Describe()",
            "提交用量时必须带上请求构成诊断，否则事后说不清 13k 输入是谁贡献的");

        // 非流式入口同样带构成诊断
        var nsStart = code.IndexOf("UsageMiddlewareFor(string tag = \"Chat\")", StringComparison.Ordinal);
        // ★ 2026-11-29：窗口 500→1200——加了 ReadCacheUsage 后 Record 调用里的
        //   measured?.Describe() 距入口 743 字，旧窗口截在 Record( 处产生假红。
        code[nsStart..(nsStart + 1200)].Should().Contain("measured?.Describe()");
    }


    // ── 端到端：真跑一遍流式中间件，证明 31 帧累计 usage 只算一次 ──────────

    private sealed class CumulativeUsageClient : IChatClient
    {
        private readonly int _frames;
        public CumulativeUsageClient(int frames) => _frames = frames;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (int i = 1; i <= _frames; i++)
            {
                // 线上实证：In 恒为 9197，Out 逐帧递增（累计口径）
                var d = new UsageDetails { InputTokenCount = 9197, OutputTokenCount = i };
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(d)]);
                await Task.Yield();
            }
            // 端点还会在末尾补一帧全 0
            yield return new ChatResponseUpdate(ChatRole.Assistant,
                [new UsageContent(new UsageDetails { InputTokenCount = 0, OutputTokenCount = 0 })]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task OneStreamingRequest_With31CumulativeFrames_Counts9197ExactlyOnce()
    {
        TokenUsageSummary? summary = null;

        using (TokenMeter.Begin((_, _, s) => summary = s))
        {
            var middleware = AgentMiddlewares.UsageStreamingMiddlewareFor("Chat");
            var stream = middleware(
                new List<ChatMessage> { new(ChatRole.User, "hi") },
                new ChatOptions { Instructions = "probe" },
                new CumulativeUsageClient(31),
                CancellationToken.None);

            await foreach (var _ in stream) { }
        }

        summary.Should().NotBeNull();
        summary!.Input.Should().Be(9197, "31 帧累计 usage 不能变成 31×9197");
        summary.Output.Should().Be(31);
        summary.Records.Should().Be(1, "一次模型请求 = 一条用量记录");
    }

    // ── 2026-11-14：DeepSeek 硬盘缓存命中观测 ───────────────────────────────
    // 官方账单只给「输入 token 数」，其中命中缓存的部分按折扣价。要判断动态工具挂载
    // 有没有把缓存前缀打没，就必须把命中数从 UsageDetails / 底层原始 usage 里读出来。
    // ★ 命中 token 已计入 InputTokenCount：只标注，不相加。

    [Fact]
    public void ReadCacheUsage_PrefersNativeCachedInputTokenCount()
    {
        var usage = new UsageDetails { InputTokenCount = 7324, CachedInputTokenCount = 7067 };

        var cache = AgentMiddlewares.ReadCacheUsage(usage);

        cache.Reported.Should().BeTrue();
        cache.Hit.Should().Be(7067);
        cache.Source.Should().Contain("CachedInputTokenCount");
        cache.Describe(7324).Should().Contain("7,067").And.Contain("257").And.Contain("端点自报");
    }

    [Fact]
    public void ReadCacheUsage_ReadsDeepSeekRawKeyFromAdditionalCounts()
    {
        var usage = new UsageDetails
        {
            InputTokenCount = 7324,
            AdditionalCounts = new AdditionalPropertiesDictionary<long>
            {
                ["prompt_cache_hit_tokens"] = 7067,
                ["prompt_cache_miss_tokens"] = 257
            }
        };

        var cache = AgentMiddlewares.ReadCacheUsage(usage);

        cache.Reported.Should().BeTrue();
        cache.Hit.Should().Be(7067, "cache_miss 键必须排除，否则会把未命中当成命中");
    }

    [Fact]
    public void ReadCacheUsage_ReachesRawSdkObject_WhenUsageDetailsHasNoCacheFields()
    {
        var tokenUsage = new FakeTokenUsage();
        tokenUsage.SerializedAdditionalRawData["prompt_cache_hit_tokens"] = "7067";
        tokenUsage.SerializedAdditionalRawData["prompt_cache_miss_tokens"] = "257";
        var update = new FakeStreamingUpdate(tokenUsage);

        var cache = AgentMiddlewares.ReadCacheUsage(
            new UsageDetails { InputTokenCount = 7324 }, update);

        cache.Reported.Should().BeTrue("M.E.AI.OpenAI 不复制未知字段，DeepSeek 的命中数只留在底层对象里");
        cache.Hit.Should().Be(7067);
        cache.Source.Should().Contain("原始");
    }

    [Fact]
    public void ReadCacheUsage_NoData_IsUnreported_NotAZeroHit()
    {
        var cache = AgentMiddlewares.ReadCacheUsage(new UsageDetails { InputTokenCount = 7067 });

        cache.Reported.Should().BeFalse();
        cache.Describe(7067).Should().Contain("端点未上报");
        AgentMiddlewares.IsCacheHitKey("prompt_cache_miss_tokens").Should().BeFalse();
        AgentMiddlewares.IsCacheHitKey("prompt_cache_hit_tokens").Should().BeTrue();
    }

    [Fact]
    public void CacheHit_IsNeverAddedOnTopOfInput_AndSummaryWordingIsUnambiguous()
    {
        TokenUsageSummary? captured = null;
        using (TokenMeter.Begin((_, _, s) => captured = s))
        {
            TokenMeter.Add(7067, 305, "DeepSeek-V4-Flash", "Chat");         // 第 1 次：没上报
            TokenMeter.Add(7324, 161, "DeepSeek-V4-Flash", "Chat", 7067);   // 第 2 次：命中 7067
        }

        captured!.Input.Should().Be(14_391);
        captured.Output.Should().Be(466);
        captured.Total.Should().Be(14_857, "命中 token 已含在「入」内，绝不能相加");
        captured.CachedInput.Should().Be(7067);
        captured.CacheMissInput.Should().Be(257, "未命中只按上报了缓存的那次请求推算");
        captured.CacheReportedRecords.Should().Be(1);

        var text = captured.Format();
        text.Should().Contain("模型请求 2 次").And.NotContain("统计 2 次");
        // ★ 2026-11-15：官方账单缓存列为 0，端点自报 ≠ 计费命中 ⇒ 不许再把这行写成命中率结论
        text.Should().Contain("端点自报 cached_tokens 7,067")
            .And.Contain("1/2 次上报").And.Contain("非账单口径");
        text.Should().NotContain("命中 7,067").And.NotContain("未命中 257");
    }

    [Fact]
    public void NoCacheReport_ShowsExplicitUnreportedMarker()
    {
        TokenUsageSummary? captured = null;
        using (TokenMeter.Begin((_, _, s) => captured = s))
            TokenMeter.Add(7067, 305, "DeepSeek-V4-Flash", "Chat");

        captured!.CacheReported.Should().BeFalse();
        captured.Format().Should().Contain("端点未上报");
    }

    [Fact]
    public void CacheObservation_IsWiredIntoBothRequestPaths()
    {
        var code = CodeOnly(MiddlewaresFile);
        var record = RecordBody(code);

        record.Should().Contain("ReadCacheUsage(", "Record 必须解析缓存，不能只记 In/Out");
        record.Should().Contain("[缓存]");
        code.Should().Contain("CachedInputTokenCount");
        code.Should().Contain("AdditionalCounts");
        code.Should().Contain("SerializedAdditionalRawData");
        code.Should().Contain("response.RawRepresentation", "非流式也要把底层 usage 交给探针");

        var start = code.IndexOf("private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsageAsync(", StringComparison.Ordinal);
        var end = code.IndexOf("internal static UsageDetails? PickFinalUsage(", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        end.Should().BeGreaterThan(start);
        code[start..end].Should().Contain("ReadCacheUsage(", "流式要逐帧探原始 usage 对象");
    }

    private sealed class FakeTokenUsage
    {
        public System.Collections.IDictionary SerializedAdditionalRawData { get; } = new Dictionary<string, object?>();
    }

    private sealed class FakeStreamingUpdate
    {
        public FakeStreamingUpdate(object usage) => Usage = usage;
        public object Usage { get; }
    }

    private sealed class CacheUsageClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var raw = new FakeTokenUsage();
            raw.SerializedAdditionalRawData["prompt_cache_hit_tokens"] = "7067";
            for (int i = 1; i <= 3; i++)
            {
                var details = new UsageDetails { InputTokenCount = 7324, OutputTokenCount = i };
                var content = new UsageContent(details) { RawRepresentation = raw };
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task StreamingRun_WithRawCacheUsage_ReportsHitButKeepsInputUnchanged()
    {
        TokenUsageSummary? summary = null;

        using (TokenMeter.Begin((_, _, s) => summary = s))
        {
            var middleware = AgentMiddlewares.UsageStreamingMiddlewareFor("Chat");
            var stream = middleware(
                new List<ChatMessage> { new(ChatRole.User, "hi") },
                new ChatOptions { Instructions = "probe" },
                new CacheUsageClient(),
                CancellationToken.None);

            await foreach (var _ in stream) { }
        }

        summary.Should().NotBeNull();
        summary!.Input.Should().Be(7324, "缓存命中是「其中」，不是额外输入");
        summary.Output.Should().Be(3);
        summary.Records.Should().Be(1);
        summary.CachedInput.Should().Be(7067);
        summary.CacheMissInput.Should().Be(257);
        summary.Format().Should().Contain("端点自报 cached_tokens 7,067");
    }

    // ── 2026-11-15：官方账单 4 次请求缓存列全 0、按全价计费，而端点自报 13,824 ──────
    // 结论：端点字段只是「端点自报」，不能当省钱证据；且必须能和原始 usage 逐字段核对。

    [Fact]
    public void RawUsageDump_IsWiredIntoRecord_ForOfflineReconciliation()
    {
        var code = CodeOnly(MiddlewaresFile);
        var record = RecordBody(code);

        record.Should().Contain("DumpRawUsage(", "端点自报与账单不一致时，必须把底层 usage 原始 JSON 落盘");
        code.Should().Contain("raw-usage-");
        code.Should().Contain("ReferenceEquals(finalUsage, usage)", "缓存字段必须与最终 usage 同一帧");
        code.Should().NotContain("bestCache", "不许再取「第一帧」的缓存数值");
    }

    private sealed class MixedCacheUsageClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse([]));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // 早先帧自报 cached_tokens=90，最终帧（In/Out 更大）完全不上报
            yield return new ChatResponseUpdate(ChatRole.Assistant, [
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = 100, OutputTokenCount = 1, CachedInputTokenCount = 90
                })
            ]);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [
                new UsageContent(new UsageDetails { InputTokenCount = 200, OutputTokenCount = 2 })
            ]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task StreamingCache_OnlyComesFromFinalUsageFrame()
    {
        TokenUsageSummary? summary = null;

        using (TokenMeter.Begin((_, _, s) => summary = s))
        {
            var stream = AgentMiddlewares.UsageStreamingMiddlewareFor("Chat")(
                new List<ChatMessage> { new(ChatRole.User, "hi") },
                new ChatOptions { Instructions = "probe" },
                new MixedCacheUsageClient(),
                CancellationToken.None);

            await foreach (var _ in stream) { }
        }

        summary.Should().NotBeNull();
        summary!.Input.Should().Be(200);
        summary.Output.Should().Be(2);
        summary.CacheReportedRecords.Should().Be(0, "最终帧没上报就不能拿早先帧的 90 冒充命中");
        summary.Format().Should().Contain("端点未上报");
    }

}
