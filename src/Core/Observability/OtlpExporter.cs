using System.Text.Json;

namespace Core.Observability;

/// <summary>
/// OTLP 配置(<c>logs/otlp.txt</c>,**默认关**).
///
/// <para>键值一行一个,<c>#</c> 起注释:</para>
/// <code>
/// enabled=on
/// endpoint=http://127.0.0.1:4318/v1/traces
/// service=teststudio-agent
/// header=x-api-key:xxx
/// env=production          # 部署环境（resource attribute deployment.environment）
/// sample=0.1              # 头部采样率 0~1，默认 1（全采）；0 等于关
/// </code>
///
/// <para><b>为什么默认关</b>:它是"出口",没有 collector 时开着的唯一效果是每轮多一次
/// 必然失败的 POST.失败是静默的,但"静默失败"比"没有这个功能"更容易被误解成"链路正常".</para>
///
/// <para><b>为什么要有采样</b>:全量 trace 在多人共用 collector 时是第一个被投诉的对象——
/// 后端写得再快也扛不住"每个用户每轮一条 trace 带十几个 span".采样必须**按 traceId 确定性**
/// 决定（见 <see cref="Sampled"/>），否则同一条 trace 里有的 span 发、有的不发，
/// 链路断成一截截比不采更难查.</para>
/// </summary>
public sealed record OtlpOptions(
    bool Enabled,
    string Endpoint,
    string Service,
    IReadOnlyList<(string Key, string Value)> Headers,
    double Sample = 1.0,
    string Environment = "production")
{
    public static OtlpOptions Default { get; } = new(false, "http://127.0.0.1:4318/v1/traces", "teststudio-agent", []);

    /// <summary>
    /// 按 traceId **确定性**判定是否采样。
    ///
    /// <para>用 traceId 的前 4 个 hex 位（16 bit）与阈值比较：同一条 trace 无论被问多少次
    /// 结论都一样（这是 W3C 采样器"consistent probability sampling"的简化版），
    /// 不会出现"父 span 采了、子 span 没采"的断链。</para>
    /// </summary>
    public bool Sampled(string? traceId)
    {
        if (!Enabled) return false;
        if (Sample >= 1.0) return true;
        if (Sample <= 0.0) return false;
        if (string.IsNullOrWhiteSpace(traceId) || traceId.Length < 4) return true;

        if (!int.TryParse(traceId.AsSpan(0, 4), System.Globalization.NumberStyles.HexNumber,
                null, out var bucket))
            return true;   // 解析不出来就采：宁可多带一条，也不要因为采不到而丢链路

        return bucket / 65536.0 < Sample;
    }

    private static readonly object Gate = new();
    private static OtlpOptions _cached = Default;
    private static DateTime _stamp = DateTime.MinValue;

    /// <summary>测试与门禁用:直接覆盖当前配置(不读文件).</summary>
    public static OtlpOptions? OverrideForTests { get; set; }

    public static OtlpOptions Current
    {
        get
        {
            if (OverrideForTests is not null) return OverrideForTests;

            try
            {
                var path = Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "otlp.txt");
                if (!File.Exists(path))
                {
                    lock (Gate) { _cached = Default; _stamp = DateTime.MinValue; }
                    return Default;
                }

                var mtime = File.GetLastWriteTimeUtc(path);
                lock (Gate)
                {
                    if (mtime == _stamp) return _cached;

                    _cached = Parse(File.ReadAllText(path));
                    _stamp = mtime;
                    return _cached;
                }
            }
            catch
            {
                return Default;
            }
        }
    }

    /// <summary>解析配置.非法值忽略该项(这个文件是排障时手改的,不能让手滑把功能弄崩).</summary>
    public static OtlpOptions Parse(string text)
    {
        var option = Default;
        var headers = new List<(string, string)>();
        bool enabled = false;
        string endpoint = Default.Endpoint;
        string service = Default.Service;
        string environment = Default.Environment;
        double sample = Default.Sample;

        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var idx = line.IndexOf('=');
            if (idx <= 0) continue;

            var key = line[..idx].Trim().ToLowerInvariant();
            var value = line[(idx + 1)..].Trim();

            switch (key)
            {
                case "enabled":
                    enabled = value.Equals("on", StringComparison.OrdinalIgnoreCase)
                           || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                           || value == "1";
                    break;

                case "endpoint":
                    if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
                        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    {
                        endpoint = value;
                    }
                    break;

                case "service":
                    if (value.Length > 0) service = value;
                    break;

                case "header":
                    // key:value(值里允许冒号,只切第一个)
                    var sep = value.IndexOf(':');
                    if (sep > 0) headers.Add((value[..sep].Trim(), value[(sep + 1)..].Trim()));
                    break;

                case "env":
                case "environment":
                    if (value.Length > 0) environment = value;
                    break;

                case "sample":
                case "sampling":
                    // 允许写 0.1 或 10%（手改文件的人两种都会写）
                    var sampleText = value.TrimEnd('%');
                    if (double.TryParse(sampleText, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var ratio))
                    {
                        if (value.EndsWith('%')) ratio /= 100.0;
                        sample = Math.Clamp(ratio, 0.0, 1.0);
                    }
                    break;
            }
        }

        return new OtlpOptions(enabled, endpoint, service, headers, sample, environment);
    }
}

/// <summary>
/// OTLP/HTTP JSON 载荷构造(**纯函数**,便于门禁与单测逐个字段核对).
///
/// <para>为什么不引 OpenTelemetry SDK:这里只需要"把一轮的 span 发出去".
/// 引 SDK 会带来一整套 exporter / sampler / resource detector 的配置面,
/// 而这一层真正需要被验证的只有**载荷形状**——那部分本来就是手写更好核对.</para>
/// </summary>
public static class OtlpPayload
{
    /// <summary>构造 OTLP JSON.没有任何 span 时返回 null(不发送空 trace).</summary>
    public static string? Build(string traceId, TraceSpan turn, IReadOnlyList<TraceSpan> toolSpans,
        string? sessionId, string? model, OtlpOptions? options = null)
    {
        if (turn is null || string.IsNullOrWhiteSpace(traceId)) return null;

        var opt = options ?? OtlpOptions.Current;

        var spans = new List<object> { SpanJson(traceId, turn) };
        foreach (var span in toolSpans) spans.Add(SpanJson(traceId, span));

        var payload = new
        {
            resourceSpans = new[]
            {
                new
                {
                    resource = new
                    {
                        attributes = new[]
                        {
                            Attr("service.name", opt.Service),
                            Attr("service.version", "1.0"),
                            // ★ 同一服务的多个实例（产品 + 多个 AgentHost）混在一起时，
                            //   没有 instance.id 就无法区分"是哪个进程重启发疯"
                            Attr("service.instance.id", OtlpIds.InstanceId),
                            Attr("deployment.environment", opt.Environment),
                            // ★ 机器名只发摘要：排障时能判断"是不是同一台"，又不用外发主机名
                            Attr("host.name", OtlpIds.HostHash),
                            Attr("session.id", sessionId ?? ""),
                        }.Where(a => a is not null).ToArray(),
                    },
                    scopeSpans = new[]
                    {
                        new
                        {
                            scope = new { name = "teststudio.agent", version = "1.0" },
                            spans,
                        },
                    },
                },
            },
        };

        return JsonSerializer.Serialize(payload, JsonOpts);
    }

    private static object SpanJson(string traceId, TraceSpan span) => new
    {
        traceId,
        spanId = span.SpanId,
        parentSpanId = span.ParentSpanId ?? "",
        name = span.Name,
        kind = span.Kind,
        // OTLP JSON:64 位整数用字符串传(JS 的 number 装不下纳秒)
        startTimeUnixNano = span.StartUnixNs.ToString(),
        endTimeUnixNano = (span.EndUnixNs > 0 ? span.EndUnixNs : span.StartUnixNs).ToString(),
        // ★ 出口统一过滤（最后一道闸）：白名单之外的键在这里被丢掉。
        //   不能只靠构造侧——将来任何"直接 new 一个 TraceSpan 塞属性"的代码都绕不过这里。
        attributes = span.Attributes
                         .Where(kv => !string.IsNullOrWhiteSpace(kv.Value) && TraceAttributes.IsAllowed(kv.Key))
                         .Select(kv => Attr(kv.Key, kv.Value)).ToArray(),
        // 两个分支要**同型**：匿名类型不同就不能放进同一个条件表达式
        status = span.Ok
            ? new { code = 1, message = "" }                     // 1 = OK
            : new { code = 2, message = span.ErrorCode ?? "" },   // 2 = ERROR
    };

    /// <summary>属性一律按字符串发:避免"数字被后端当维度"还是"被当指标"两边不一致.</summary>
    private static object? Attr(string key, string? value)
        => string.IsNullOrWhiteSpace(value) ? null : new { key, value = new { stringValue = value } };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        // 不缩进:这是网络载荷,不是给人读的文件
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>
/// OTLP/HTTP 发送器:**永不抛,永不阻塞**.
///
/// <para>失败只记一次日志(同一个进程内第一次),因为"collector 没起"是常态,
/// 每轮都写一条只会把日志刷成噪音;而完全不记又会让"我明明开了 OTLP 却没有数据"无从排查.</para>
/// </summary>
public static class OtlpExporter
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static int _loggedFailure;

    /// <summary>测试注入:<c>(endpoint, payload, headers) => 是否成功</c>.为 null 时走真实 HTTP.</summary>
    public static Func<string, string, IReadOnlyList<(string Key, string Value)>, Task<bool>>? SendOverride { get; set; }

    /// <summary>最近一次发送结果("成功了几条/为什么失败",排障与门禁用).</summary>
    public static string LastResult { get; private set; } = "尚未发送";

    /// <summary>
    /// 发送一份 OTLP 载荷。
    /// <paramref name="traceparent"/> 非空时作为 W3C 头一并发出——collector 或中间代理
    /// 可以直接按它做关联，不必先解析 payload。
    /// </summary>
    public static async Task<bool> SendAsync(string payload, OtlpOptions? options = null,
        Action<string, string>? log = null, string? traceparent = null)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;

        var opt = options ?? OtlpOptions.Current;
        if (!opt.Enabled)
        {
            LastResult = "未开启（logs/otlp.txt）";
            return false;
        }

        // 用户配置的头 + 本次的 traceparent（同名时以 traceparent 为准：它是协议头）
        var headers = opt.Headers;
        if (!string.IsNullOrWhiteSpace(traceparent))
        {
            headers = opt.Headers
                .Where(h => !h.Key.Equals("traceparent", StringComparison.OrdinalIgnoreCase))
                .Append(("traceparent", traceparent!))
                .ToList();
        }

        try
        {
            bool ok = SendOverride is not null
                ? await SendOverride(opt.Endpoint, payload, headers).ConfigureAwait(false)
                : await PostAsync(opt, payload, headers).ConfigureAwait(false);

            LastResult = ok ? $"已发送到 {opt.Endpoint}" : $"发送失败：{opt.Endpoint}";
            if (!ok) LogOnce(log, $"OTLP 导出失败（{opt.Endpoint}）：collector 未启动或地址不对；后续同类失败不再重复记。");
            return ok;
        }
        catch (Exception ex)
        {
            LastResult = "发送异常：" + ex.Message;
            LogOnce(log, $"OTLP 导出异常（已忽略）：{ex.Message}");
            return false;
        }
    }

    private static async Task<bool> PostAsync(OtlpOptions opt, string payload,
        IReadOnlyList<(string Key, string Value)> headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, opt.Endpoint)
        {
            Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json"),
        };

        foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);

        using var response = await Client.SendAsync(request).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    private static void LogOnce(Action<string, string>? log, string message)
    {
        if (Interlocked.Exchange(ref _loggedFailure, 1) == 1) return;
        try { log?.Invoke("OTLP", message); } catch { }
    }

    /// <summary>测试用:复位"只记一次"的闸门与最近结果.</summary>
    public static void ResetForTests()
    {
        Interlocked.Exchange(ref _loggedFailure, 0);
        LastResult = "尚未发送";
        SendOverride = null;
    }
}
