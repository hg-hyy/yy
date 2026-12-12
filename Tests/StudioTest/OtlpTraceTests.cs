using System.Text.Json;
using Core.Observability;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// OTLP 出口(2026-11-18,审计阶段三第 8 条).
///
/// <para>要证明的是"这个出口不会把系统弄坏,也不会把用户数据带出去":
/// 默认关,关掉零开销,载荷形状正确(因果不断),属性里没有正文,导出失败不影响调用方.</para>
/// </summary>
public class OtlpTraceTests : IDisposable
{
    public OtlpTraceTests()
        => OtlpOptions.OverrideForTests = new OtlpOptions(true, "http://127.0.0.1:4318/v1/traces", "svc", []);

    public void Dispose()
    {
        OtlpOptions.OverrideForTests = null;
        OtlpExporter.ResetForTests();
        while (TurnTrace.Current is { } cur) cur.Dispose();
    }

    // ── 配置 ─────────────────────────────────────────────────────

    [Fact]
    public void DefaultIsDisabled()
        => OtlpOptions.Default.Enabled.Should().BeFalse("默认开着 ⇒ 没有 collector 时每轮一次必然失败的 POST");

    [Theory]
    [InlineData("enabled=on", true)]
    [InlineData("enabled=TRUE", true)]
    [InlineData("enabled=1", true)]
    [InlineData("enabled=off", false)]
    [InlineData("enabled=0", false)]
    [InlineData("# enabled=on", false)]
    public void ParseEnabled(string text, bool expected)
        => OtlpOptions.Parse(text).Enabled.Should().Be(expected);

    [Theory]
    [InlineData("endpoint=ftp://x/v1/traces", false)]
    [InlineData("endpoint=not-a-url", false)]
    [InlineData("endpoint=http://127.0.0.1:4318/v1/traces", true)]
    [InlineData("endpoint=https://collector.example/v1/traces", true)]
    public void ParseEndpoint(string line, bool accepted)
    {
        var options = OtlpOptions.Parse("enabled=on\n" + line);

        if (accepted) options.Endpoint.Should().Contain("://").And.EndWith("/v1/traces");
        else options.Endpoint.Should().Be(OtlpOptions.Default.Endpoint, "非法地址忽略该项，保留默认");
    }

    [Fact]
    public void ParseHeadersSplitsOnFirstColon()
    {
        var options = OtlpOptions.Parse("enabled=on\nheader=x-api-key:a:b");

        options.Headers.Should().ContainSingle();
        options.Headers[0].Key.Should().Be("x-api-key");
        options.Headers[0].Value.Should().Be("a:b");
    }

    // ── 生命周期 ─────────────────────────────────────────────────

    [Fact]
    public void Disabled_ReturnsNullScope()
    {
        OtlpOptions.OverrideForTests = OtlpOptions.Default;

        TurnTrace.Begin("s", null).Should().BeNull("未开启时不许分配 span");
        TurnTrace.Current.Should().BeNull();
    }

    [Fact]
    public void NestedBegin_ReusesOutermost()
    {
        using var outer = TurnTrace.Begin("s", null);
        using var inner = TurnTrace.Begin("s", null);

        TurnTrace.Current.Should().BeSameAs(outer, "一个用户请求只该有一条 trace");
        inner.Should().NotBeNull();

        inner!.Dispose();
        TurnTrace.Current.Should().BeSameAs(outer, "内层收尾不能把外层上下文清掉");
    }

    [Fact]
    public void DisposeClearsAmbientContext()
    {
        var trace = TurnTrace.Begin("s", null);
        trace!.Dispose();

        TurnTrace.Current.Should().BeNull("不清空 ⇒ 下一轮的 span 会记到上一轮");
    }

    // ── 载荷 ─────────────────────────────────────────────────────

    [Fact]
    public void PayloadHasOneTurnAndNestedToolSpans()
    {
        var trace = TurnTrace.Begin("sess-1", null)!;
        trace.SetTokens(1500, 240);
        trace.AddTool("SearchFiles", "hash-a", ok: true, errorCode: null, elapsedMs: 12);
        trace.AddTool("RemoteHostExec", "hash-b", ok: false, errorCode: "Timeout", elapsedMs: 30000, attempts: 3);
        trace.End("Completed", "None", 2);

        var turn = BuildTurn(trace);
        var payload = OtlpPayload.Build(trace.TraceId, turn, SampleSpans(trace), "sess-1", null);

        payload.Should().NotBeNull();

        using var doc = JsonDocument.Parse(payload!);
        var spans = doc.RootElement.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0]
            .GetProperty("spans").EnumerateArray().ToList();

        spans.Should().HaveCount(3);
        spans[0].GetProperty("name").GetString().Should().Be("turn");

        var turnId = spans[0].GetProperty("spanId").GetString();
        spans.Skip(1).Should().OnlyContain(s => s.GetProperty("parentSpanId").GetString() == turnId,
            "工具 span 必须挂在 turn 下面，否则因果断了");

        spans[1].GetProperty("kind").GetInt32().Should().Be(3, "工具调用是 CLIENT span");
        spans[2].GetProperty("status").GetProperty("code").GetInt32().Should().Be(2, "失败的 span 状态码是 ERROR");

        long.Parse(spans[0].GetProperty("startTimeUnixNano").GetString()!)
            .Should().BeGreaterThan(1_000_000_000_000_000_000L, "纳秒时间戳");

        trace.Dispose();
    }

    [Fact]
    public void AttributesCarryUsage_ButNeverContent()
    {
        var trace = TurnTrace.Begin("sess-1", null)!;
        trace.SetTokens(1500, 240);
        trace.AddTool("RunShellCommand", "hash-only", ok: true, errorCode: null, elapsedMs: 5);
        trace.End("Completed", "None", 1);

        var payload = OtlpPayload.Build(trace.TraceId, BuildTurn(trace), SampleSpans(trace), "sess-1", null)!;
        var spans = JsonDocument.Parse(payload).RootElement
            .GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans").EnumerateArray().ToList();

        spans[0].GetProperty("attributes").EnumerateArray()
            .Should().Contain(a => a.GetProperty("key").GetString() == "gen_ai.usage.input_tokens");

        payload.Should().Contain("tool.args_hash");
        payload.Should().NotContain("rm -rf", "参数原文不许上行");
        payload.Should().NotContain("password");

        trace.Dispose();
    }

    [Fact]
    public void EmptyPayloadIsNotBuilt()
        => OtlpPayload.Build("", null!, [], null, null).Should().BeNull();

    // ── 发送 ─────────────────────────────────────────────────────

    [Fact]
    public async Task DisabledExport_IsANoOpWithReason()
    {
        OtlpOptions.OverrideForTests = OtlpOptions.Default;

        (await OtlpExporter.SendAsync("{}")).Should().BeFalse();
        OtlpExporter.LastResult.Should().Contain("未开启");
    }

    [Fact]
    public async Task FailureIsLoggedOncePerProcess()
    {
        int logs = 0;
        OtlpExporter.SendOverride = (_, _, _) => Task.FromResult(false);

        await OtlpExporter.SendAsync("{}", log: (_, _) => logs++);
        await OtlpExporter.SendAsync("{}", log: (_, _) => logs++);

        logs.Should().Be(1, "collector 没起是常态，每轮刷一条只会变成噪音");
    }

    [Fact]
    public async Task ExporterNeverThrows()
    {
        OtlpExporter.SendOverride = (_, _, _) => throw new InvalidOperationException("boom");

        var act = async () => await OtlpExporter.SendAsync("{}");

        await act.Should().NotThrowAsync();
        OtlpExporter.LastResult.Should().Contain("boom");
    }

    [Fact]
    public async Task SuccessRecordsEndpoint()
    {
        OtlpExporter.SendOverride = (_, _, _) => Task.FromResult(true);

        (await OtlpExporter.SendAsync("{}")).Should().BeTrue();
        OtlpExporter.LastResult.Should().Contain("已发送");
    }

    // ── 2026-11-29 补强：采样 / traceparent / resource / 标签治理 ────────

    [Theory]
    [InlineData("sample=0.5", 0.5)]
    [InlineData("sample=10%", 0.1)]
    [InlineData("sample=0", 0)]
    [InlineData("sample=1", 1)]
    [InlineData("sample=abc", 1)]        // 非法值忽略，保留默认
    [InlineData("sample=5", 1)]          // 越界夹到 1
    public void ParseSampling(string line, double expected)
        => OtlpOptions.Parse("enabled=on\n" + line).Sample.Should().BeApproximately(expected, 0.0001);

    [Fact]
    public void ParseEnvironment()
        => OtlpOptions.Parse("enabled=on\nenv=staging").Environment.Should().Be("staging");

    [Fact]
    public void Sampled_IsDeterministicForSameTrace()
    {
        var opt = new OtlpOptions(true, "http://x/v1/traces", "svc", [], Sample: 0.3);
        var id = OtlpIds.NewTraceId();

        var first = opt.Sampled(id);
        for (var i = 0; i < 20; i++)
            opt.Sampled(id).Should().Be(first, "同一条 trace 的采样决定必须一致，否则父子 span 会断链");
    }

    [Fact]
    public void Sampled_ZeroMeansNone_OneMeansAll()
    {
        var none = new OtlpOptions(true, "http://x/v1/traces", "svc", [], Sample: 0);
        var all = new OtlpOptions(true, "http://x/v1/traces", "svc", [], Sample: 1);

        for (var i = 0; i < 50; i++)
        {
            var id = OtlpIds.NewTraceId();
            none.Sampled(id).Should().BeFalse();
            all.Sampled(id).Should().BeTrue();
        }
    }

    [Fact]
    public void Traceparent_HasW3cShape_AndRoundTrips()
    {
        var traceId = OtlpIds.NewTraceId();
        var spanId = OtlpIds.NewSpanId();

        var header = OtlpIds.NewTraceparent(traceId, spanId);

        header.Should().StartWith("00-");
        header.Split('-').Should().HaveCount(4);
        header.Split('-')[1].Should().HaveLength(32);
        header.Split('-')[2].Should().HaveLength(16);
        header.Should().EndWith("-01");

        OtlpIds.TryParseTraceparent(header, out var t, out var s, out var sampled).Should().BeTrue();
        t.Should().Be(traceId);
        s.Should().Be(spanId);
        sampled.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00-tooshort-abc-01")]
    [InlineData("01-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")]      // 版本不是 00
    [InlineData("00-zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz-b7ad6b7169203331-01")]      // 非 hex
    [InlineData("00-00000000000000000000000000000000-b7ad6b7169203331-01")]      // 全零 traceId
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-0000000000000000-01")]      // 全零 spanId
    public void Traceparent_MalformedHeadersAreRejected(string? header)
        => OtlpIds.TryParseTraceparent(header, out _, out _, out _).Should().BeFalse(
            "松散解析会让畸形头把整条 trace 的 id 变成垃圾值，按 id 聚合时全落一个桶");

    [Fact]
    public void Resource_CarriesEnvironmentInstanceAndMaskedHost()
    {
        OtlpOptions.OverrideForTests = new OtlpOptions(true, "http://x/v1/traces", "svc", [], 1.0, "staging");
        try
        {
            using var trace = TurnTrace.Begin("sess-r", "m")!;
            trace.End("Completed", "None", 0);

            var payload = OtlpPayload.Build(trace.TraceId, BuildTurn(trace), SampleSpans(trace),
                "sess-r", "m", OtlpOptions.Current)!;

            var attrs = JsonDocument.Parse(payload).RootElement
                .GetProperty("resourceSpans")[0].GetProperty("resource").GetProperty("attributes")
                .EnumerateArray()
                .Select(a => a.GetProperty("key").GetString())
                .ToList();

            attrs.Should().Contain("deployment.environment");
            attrs.Should().Contain("service.instance.id", "多实例混在一个 collector 时必须能区分是哪个进程");
            attrs.Should().Contain("host.name");
            payload.Should().Contain("staging");

            // host.name 是摘要而不是机器名原文
            payload.Should().Contain(OtlpIds.HostHash);
        }
        finally
        {
            OtlpOptions.OverrideForTests = new OtlpOptions(true, "http://127.0.0.1:4318/v1/traces", "svc", []);
        }
    }

    [Fact]
    public void AttributesOutsideWhitelist_AreDroppedAtExport()
    {
        TraceAttributes.ResetForTests();

        // 模拟"有人绕过 TurnTrace 直接构造 span 塞正文"
        var span = new TraceSpan
        {
            Name = "turn",
            Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["session.id"] = "s1",
                ["gen_ai.prompt"] = "用户的完整提问原文",
                ["tool.args"] = "rm -rf /tmp/x",
            },
        };

        var payload = OtlpPayload.Build("0af7651916cd43dd8448eb211c80319c", span, [], "s1", null)!;

        payload.Should().Contain("session.id");
        payload.Should().NotContain("用户的完整提问原文", "白名单之外的键必须在导出口被丢弃");
        payload.Should().NotContain("rm -rf", "工具参数原文同样不许上行");
        TraceAttributes.IsAllowed("gen_ai.prompt").Should().BeFalse();
    }

    // ── 辅助 ─────────────────────────────────────────────────────
    // TurnTrace 的 span 集合是私有的:测试通过反射拿"内部形态",只用于构造载荷断言,
    // 不参与生产路径(生产路径永远由 Dispose 内部构造).
    private static TraceSpan BuildTurn(TurnTrace trace)
    {
        var field = typeof(TurnTrace).GetField("_turn", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (TraceSpan)field.GetValue(trace)!;
    }

    private static List<TraceSpan> SampleSpans(TurnTrace trace)
    {
        var field = typeof(TurnTrace).GetField("_spans", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (List<TraceSpan>)field.GetValue(trace)!;
    }
}