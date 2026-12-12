using System.Security.Cryptography;

namespace Core.Observability;

/// <summary>一个 span 的采集形态(内部用,导出时才转成 OTLP JSON).</summary>
public sealed class TraceSpan
{
    public string SpanId { get; } = OtlpIds.NewSpanId();
    public string? ParentSpanId { get; init; }
    public string Name { get; init; } = "";
    /// <summary>OTLP SpanKind:1=INTERNAL,3=CLIENT.</summary>
    public int Kind { get; init; } = 1;
    public long StartUnixNs { get; init; } = OtlpIds.NowUnixNs();
    public long EndUnixNs { get; set; }
    public bool Ok { get; set; } = true;
    public string? ErrorCode { get; set; }
    public Dictionary<string, string> Attributes { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// **一轮 = 一个 trace**(2026-11-18,审计阶段三第 8 条).
///
/// <para><b>为什么是"出口"而不是"传感器"</b>:本地已经有 `ToolCallLogs` / `TokenUsage` /
/// `ContextBudget` / `sessions/*.jsonl`,缺的不是"有没有记录",而是"把一轮里的因果串起来"——
/// 哪次模型请求,哪几个工具调用,花了多少 token,最后是不是被预算拦下.
/// 这恰好是 trace/span 的形状,所以只做出口,不重做采集.</para>
///
/// <para><b>默认关,且关掉时零开销</b>:<see cref="Begin"/> 在未开启时直接返回 null,
/// 调用方 `trace?.Xxx(...)` 一路短路;不会分配 span,不会拼 JSON,不会碰网络.</para>
///
/// <para><b>为什么用 AsyncLocal</b>:子 Agent 与并行扇出可能在同一个进程里同时跑多轮.
/// 用静态字段会让两个轮次的 span 混到一条 trace 里——那种数据比没有更难查.</para>
///
/// <para><b>属性里不许有正文</b>:工具参数只记 <c>argsHash</c>,命令原文/文件内容一律不上行.
/// 出口面向的是外部系统,脱敏必须发生在**构造 span 时**,而不是"指望下游能看懂".</para>
/// </summary>
public sealed class TurnTrace : IDisposable
{
    private static readonly AsyncLocal<TurnTrace?> Ambient = new();

    /// <summary>当前异步上下文里的那一轮(未开启 / 不在轮次内 ⇒ null).</summary>
    public static TurnTrace? Current => Ambient.Value;

    private readonly List<TraceSpan> _spans = [];
    private readonly TraceSpan _turn;
    private readonly string _turnId;
    private readonly string? _sessionId;
    private readonly string? _model;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    private long _inputTokens;
    private long _outputTokens;
    private int _toolCalls;
    private bool _ended;
    private string _status = "unknown";

    private TurnTrace(string? sessionId, string? model, string traceId)
    {
        _sessionId = sessionId;
        _model = model;
        _turnId = traceId;

        _turn = new TraceSpan
        {
            Name = "turn",
            Kind = 1,
            Attributes = Compact(new()
            {
                ["session.id"] = sessionId ?? "",
                ["gen_ai.request.model"] = model ?? "",
            }),
        };
    }

    /// <summary>
    /// 开始一轮.未开启 OTLP 时返回 null(调用方全部走 <c>?.</c> 短路).
    ///
    /// <para><b>采样只在最外层做</b>：嵌套（子 Agent / 二次收口）时外层已经决定过采不采，
    /// 内层再独立掷一次骰子就会出现"父 span 采了、子 span 没采"的断链——
    /// 那种图比完全不采更难查。</para>
    /// </summary>
    public static TurnTrace? Begin(string? sessionId, string? model)
    {
        var opt = OtlpOptions.Current;
        if (!opt.Enabled) return null;

        var traceId = OtlpIds.NewTraceId();
        if (Ambient.Value is null && !opt.Sampled(traceId)) return null;

        var trace = new TurnTrace(sessionId, model, traceId);

        // 嵌套启动(子 Agent / 二次收口)保留最外层:一个用户请求只对应一条 trace
        Ambient.Value ??= trace;
        return trace;
    }

    public string TraceId => _turnId;

    /// <summary>本轮 span 的 W3C traceparent（供导出请求头 / 下游串联）。</summary>
    public string Traceparent => OtlpIds.NewTraceparent(_turnId, _turn.SpanId);

    /// <summary>本轮累计 token(由 <c>TokenMeter</c> 收口时回填).</summary>
    public void SetTokens(long input, long output)
    {
        _inputTokens = Math.Max(0, input);
        _outputTokens = Math.Max(0, output);
    }

    /// <summary>
    /// 记一次工具调用.<b>只记结构化字段</b>:工具名,参数指纹,成败,错误码,耗时,尝试次数.
    /// 参数原文与结果正文一律不上行(出口是外部系统).
    /// </summary>
    public void AddTool(string? tool, string? argsHash, bool ok, string? errorCode, long elapsedMs, int attempts = 1)
    {
        if (string.IsNullOrWhiteSpace(tool)) return;

        _toolCalls++;

        _spans.Add(new TraceSpan
        {
            Name = "tool " + tool,
            Kind = 3,   // CLIENT:这是一次对外部世界的调用
            ParentSpanId = _turn.SpanId,
            StartUnixNs = OtlpIds.NowUnixNs() - (long)Math.Max(0, elapsedMs) * 1_000_000,
            EndUnixNs = OtlpIds.NowUnixNs(),
            Ok = ok,
            ErrorCode = ok ? null : errorCode,
            Attributes = Compact(new()
            {
                ["tool.name"] = tool,
                ["tool.args_hash"] = argsHash ?? "",
                ["tool.attempts"] = attempts.ToString(),
                ["tool.duration_ms"] = elapsedMs.ToString(),
            }),
        });
    }

    /// <summary>收尾(幂等).真正的导出在 <see cref="Dispose"/> 里做,且**绝不阻塞调用方**.</summary>
    public void End(string? status, string? stopReason = null, int toolCalls = 0)
    {
        if (_ended) return;
        _ended = true;
        _status = string.IsNullOrWhiteSpace(status) ? "unknown" : status!;

        if (toolCalls > 0) _toolCalls = toolCalls;

        _turn.EndUnixNs = OtlpIds.NowUnixNs();
        _turn.Ok = string.Equals(_status, "Completed", StringComparison.OrdinalIgnoreCase);
        _turn.ErrorCode = _turn.Ok ? null : stopReason;

        _turn.Attributes["turn.status"] = _status;
        if (!string.IsNullOrWhiteSpace(stopReason)) _turn.Attributes["turn.stop_reason"] = stopReason!;
        _turn.Attributes["turn.tool_calls"] = _toolCalls.ToString();
        _turn.Attributes["gen_ai.usage.input_tokens"] = _inputTokens.ToString();
        _turn.Attributes["gen_ai.usage.output_tokens"] = _outputTokens.ToString();
        _turn.Attributes["turn.duration_ms"] = ((long)(DateTimeOffset.UtcNow - _startedAt).TotalMilliseconds).ToString();

        // 有值才写：没有丢弃事件时不要给后端多一个恒为 0 的维度
        var dropped = TraceAttributes.DroppedCount;
        if (dropped > 0) _turn.Attributes["turn.dropped_attrs"] = dropped.ToString();
    }

    public void Dispose()
    {
        try
        {
            End(_status);   // 没人调过 End 就按"未知结局"收尾,不伪造成功

            if (ReferenceEquals(Ambient.Value, this)) Ambient.Value = null;

            var payload = OtlpPayload.Build(_turnId, _turn, _spans, _sessionId, _model);
            if (payload is null) return;

            // ★ 导出是旁路:不 await,不抛,失败只记一次日志(见 OtlpExporter)
            //   带上 traceparent：collector / 代理侧还能看到 W3C 头，不依赖只解析 payload
            _ = OtlpExporter.SendAsync(payload, traceparent: Traceparent);
        }
        catch
        {
            // 出口坏了不能影响这一轮的任何结果
        }
    }


    private static Dictionary<string, string> Compact(Dictionary<string, string> attrs)
    {
        // 空值不上报:OTLP 里一个空字符串属性没有任何信息量,只会让后端多一个维度
        foreach (var key in attrs.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList())
            attrs.Remove(key);

        // ★ 高基数标签治理：只放行白名单键。这条路是"最后一道闸"——
        //   即使将来有人在某处直接往 Attributes 里塞 prompt/参数原文，也会在这里被丢掉。
        return TraceAttributes.Filter(attrs);
    }

}

/// <summary>
/// span 属性白名单（2026-11-29，MAF 方案 §5.6"高基数标签治理"）。
///
/// <para><b>为什么是白名单而不是黑名单</b>：黑名单要穷举"哪些键危险"，而键是代码里
/// 随手起的名字——<c>gen_ai.prompt</c>、<c>tool.args</c>、<c>user.input</c> 都能绕过。
/// 白名单只放已知的结构化字段，新加字段必须显式登记，顺手加一句"把用户输入也发上去"
/// 会立刻变成门禁红灯。</para>
///
/// <para><b>为什么不用前缀匹配</b>：<c>gen_ai.</c> 前缀看起来很安全，但
/// <c>gen_ai.prompt</c> 恰好就是这个前缀下最该被禁的字段。</para>
/// </summary>
public static class TraceAttributes
{
    /// <summary>允许上行的属性键（全部是结构化/摘要值，不含正文）。</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "session.id",
        "gen_ai.request.model",
        "gen_ai.usage.input_tokens",
        "gen_ai.usage.output_tokens",
        "tool.name",
        "tool.args_hash",
        "tool.attempts",
        "tool.duration_ms",
        "tool.result_chars",
        "turn.status",
        "turn.stop_reason",
        "turn.tool_calls",
        "turn.duration_ms",
        "turn.dropped_attrs",
    };

    private static long _dropped;

    /// <summary>进程内累计被丢弃的属性个数（诊断用；不记键名，键名也可能被拼进敏感串）。</summary>
    public static long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>测试用：复位计数。</summary>
    public static void ResetForTests() => Interlocked.Exchange(ref _dropped, 0);

    /// <summary>剔除白名单之外的键，返回同一个字典（就地修改，避免多一次分配）。</summary>
    public static Dictionary<string, string> Filter(Dictionary<string, string> attrs)
    {
        List<string>? drop = null;
        foreach (var key in attrs.Keys)
        {
            if (Allowed.Contains(key)) continue;
            (drop ??= []).Add(key);
        }

        if (drop is null) return attrs;

        foreach (var key in drop)
        {
            attrs.Remove(key);
            Interlocked.Increment(ref _dropped);
        }
        return attrs;
    }

    /// <summary>某个键是否允许上行（门禁/单测直接查）。</summary>
    public static bool IsAllowed(string key) => Allowed.Contains(key);
}

/// <summary>ID 生成:trace 16 字节,span 8 字节,十六进制小写(OTLP 要求).</summary>
public static class OtlpIds
{
    public static string NewTraceId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string NewSpanId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    /// <summary>Unix 纳秒(OTLP 的时间戳单位;JSON 里以字符串传,避免 JS 精度问题).</summary>
    public static long NowUnixNs() => (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) * 1_000_000;

    /// <summary>
    /// 本进程的实例标识（<c>service.instance.id</c>）。进程启动时算一次：
    /// 用途是区分"产品进程 / 多个 AgentHost 实例 / 某次重启"，不承担身份认证。
    /// </summary>
    public static string InstanceId { get; } = Guid.NewGuid().ToString("N")[..16];

    /// <summary>
    /// 主机名摘要（<c>host.name</c>）。**不外发原始机器名**：
    /// 机器名常带公司/使用者信息，而排障只需要"是不是同一台"。
    /// </summary>
    public static string HostHash { get; } = Hash8(Environment.MachineName);

    /// <summary>取 SHA-256 前 8 位 hex（与诊断包的 ShortHash 同口径，但不跨程序集依赖）。</summary>
    public static string Hash8(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    /// <summary>
    /// 生成 W3C <c>traceparent</c>：<c>00-&lt;32hex trace&gt;-&lt;16hex span&gt;-&lt;flags&gt;</c>。
    /// flags 的 bit0 = sampled，与我们的采样决策保持一致。
    /// </summary>
    public static string NewTraceparent(string traceId, string spanId, bool sampled = true)
        => $"00-{traceId}-{spanId}-{(sampled ? "01" : "00")}";

    /// <summary>
    /// 解析 W3C <c>traceparent</c>。**严格校验**：版本必须是 <c>00</c>、
    /// traceId 32 位全 hex 且非全零、spanId 16 位全 hex 且非全零。
    ///
    /// <para>为什么校验得这么死：入站头是外部输入。宽松解析会让一个畸形头把整条 trace
    /// 的 id 变成垃圾值——后端按 id 聚合时全落到一个桶里，比没有 trace 更坏。</para>
    /// </summary>
    public static bool TryParseTraceparent(string? header, out string traceId, out string spanId, out bool sampled)
    {
        traceId = "";
        spanId = "";
        sampled = true;

        if (string.IsNullOrWhiteSpace(header)) return false;

        var parts = header.Trim().Split('-');
        if (parts.Length < 4) return false;
        if (parts[0] != "00") return false;                  // 只认当前版本
        if (parts[1].Length != 32 || !IsHex(parts[1])) return false;
        if (parts[2].Length != 16 || !IsHex(parts[2])) return false;
        if (parts[1].All(c => c == '0') || parts[2].All(c => c == '0')) return false;

        traceId = parts[1].ToLowerInvariant();
        spanId = parts[2].ToLowerInvariant();

        sampled = parts[3].Length >= 2
                  && byte.TryParse(parts[3][..2], System.Globalization.NumberStyles.HexNumber, null, out var flags)
                  && (flags & 0x01) == 0x01;
        return true;
    }

    private static bool IsHex(string value)
        => value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));
}
