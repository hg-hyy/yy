using System.IO;
using System.Linq;
using System.Text.Json;
using Core.Observability;

// ─────────────────────────────────────────────────────────────────────────────
// 审计阶段三第 8 条的门禁:OTLP 出口(2026-11-18)
//
// 这一条的失效方式同样全是静默的:
// ① 默认开着 ⇒ 每轮一次必然失败的 POST(collector 往往没起),日志里看不出异常;
// ② span 里带上参数正文 ⇒ 命令,路径,内容一起被发到外部系统;
// ③ 一轮开两条 trace / 工具 span 没有 parentId ⇒ 数据有了但因果断了;
// ④ 导出抛异常 / 阻塞 ⇒ 观测把被测对象弄坏.
// 这里不发真网络:SendOverride 全程替代,只核对载荷与行为.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0, fail = 0;

void Check(string name, bool ok, string hint = "")
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else
    {
        fail++;
        Console.WriteLine($"FAIL {name}");
        if (!string.IsNullOrWhiteSpace(hint)) Console.WriteLine("     " + hint);
    }
}

string root = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(root, "TestStudio.slnx")) && root.Length > 3)
    root = Path.GetDirectoryName(root)!;

string Read(string rel) => File.ReadAllText(Path.Combine(root, rel));
var traceSrc = Read("src/Core/Observability/TurnTrace.cs");

Console.WriteLine("── ① 默认关，关掉时零开销 ──────────────────────────────────");

Check("O1 默认配置是关的", !OtlpOptions.Default.Enabled && !OtlpOptions.Parse("").Enabled);
Check("O2 未开启时 Begin 返回 null（调用方 `?.` 短路，不分配 span）",
    !OtlpOptions.Default.Enabled
    // 2026-11-29：为了采样要先取配置，判断形态变成 "var opt = Current; if (!opt.Enabled) return null;"
    //   断言指向实际写法，语义（未开启 ⇒ null）不变。
    && traceSrc.Contains("if (!opt.Enabled) return null;"));

Check("O3 配置解析：enabled=on / endpoint 必须是 http(s) / header 切第一冒号",
    OtlpOptions.Parse("enabled=on").Enabled
    && OtlpOptions.Parse("enabled=on\nendpoint=ftp://x/v1/traces").Endpoint == OtlpOptions.Default.Endpoint
    && OtlpOptions.Parse("enabled=on\nendpoint=http://127.0.0.1:4318/v1/traces").Endpoint.EndsWith("/v1/traces")
    && OtlpOptions.Parse("enabled=on\nheader=x-key:a:b").Headers.Single().Value == "a:b");

Console.WriteLine();
Console.WriteLine("── ② 开启后：一轮 = 一条 trace，工具调用是 span ────────────");

OtlpOptions.OverrideForTests = new OtlpOptions(true, "http://127.0.0.1:4318/v1/traces", "teststudio-agent", []);

string? captured = null;
OtlpExporter.ResetForTests();
OtlpExporter.SendOverride = (_, payload, _) => { captured = payload; return Task.FromResult(true); };

string traceId;
using (var trace = TurnTrace.Begin("sess-1", "glm-4.5"))
{
    Check("O4a 开启后当前上下文能拿到 trace", TurnTrace.Current is not null);
    traceId = trace!.TraceId;

    trace.SetTokens(1200, 300);
    trace.AddTool("SearchFiles", "abc12345", ok: true, errorCode: null, elapsedMs: 45);
    trace.AddTool("RemoteHostExec", "def67890", ok: false, errorCode: "Timeout", elapsedMs: 30000, attempts: 2);
    trace.End("Completed", "None", 2);
}

// Dispose 里的导出是 fire-and-forget,给它一点时间落到 SendOverride
for (int i = 0; i < 50 && captured is null; i++) await Task.Delay(20);

Check("O4 一轮结束导出一条 trace（traceId 32 位十六进制）",
    captured is not null && traceId.Length == 32 && captured!.Contains($"\"traceId\":\"{traceId}\""),
    captured is null ? "没有捕获到载荷" : traceId);

using var doc = JsonDocument.Parse(captured ?? "{}");
var rootEl = doc.RootElement;
var spanList = rootEl.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans").EnumerateArray().ToList();

Check("O5 span 数量 = 1 个 turn + 2 个工具",
    spanList.Count == 3 && spanList[0].GetProperty("name").GetString() == "turn");

Check("O6 工具 span 的 parentSpanId 指向 turn（因果不能断）",
    spanList.Skip(1).All(s => s.GetProperty("parentSpanId").GetString() == spanList[0].GetProperty("spanId").GetString())
    && spanList.Skip(1).All(s => s.GetProperty("spanId").GetString()!.Length == 16));

Check("O7 span 带 kind 与状态码（成功=1，失败=2）",
    spanList[0].GetProperty("kind").GetInt32() == 1
    && spanList[1].GetProperty("kind").GetInt32() == 3
    && spanList[1].GetProperty("status").GetProperty("code").GetInt32() == 1
    && spanList[2].GetProperty("status").GetProperty("code").GetInt32() == 2);

Check("O8 时间戳是纳秒字符串（JS 精度装不下 int64 纳秒）",
    long.TryParse(spanList[0].GetProperty("startTimeUnixNano").GetString(), out var ns) && ns > 1_000_000_000_000_000_000L);

Check("O9 成本/用量作为属性上报",
    AttrOf(spanList[0], "gen_ai.usage.input_tokens") == "1200"
    && AttrOf(spanList[0], "gen_ai.usage.output_tokens") == "300"
    && AttrOf(spanList[0], "turn.tool_calls") == "2");

Check("O10 资源属性带服务名", rootEl.GetProperty("resourceSpans")[0].GetProperty("resource")
    .GetProperty("attributes").EnumerateArray().Any(a => a.GetProperty("key").GetString() == "service.name"));

Console.WriteLine();
Console.WriteLine("── ③ 属性里不许有正文 ──────────────────────────────────────");

Check("O11 载荷里只有参数指纹，没有参数原文",
    captured is not null
    && captured!.Contains("tool.args_hash")
    && !captured.Contains("rm -rf")
    && !captured.Contains("D:/secret.txt"),
    "命令原文/文件内容上行 = 把用户数据发到外部系统");

Check("O12 源码层面只把指纹交给 span",
    traceSrc.Contains("tool.args_hash") && !traceSrc.Contains("argsJson"),
    "AddTool 收的是 argsHash 而不是参数原文");

Console.WriteLine();
Console.WriteLine("── ④ 导出坏了不能影响被测对象 ──────────────────────────────");

int logs = 0;
OtlpExporter.ResetForTests();
OtlpExporter.SendOverride = (_, _, _) => Task.FromResult(false);

await OtlpExporter.SendAsync("{}", log: (_, _) => logs++);
await OtlpExporter.SendAsync("{}", log: (_, _) => logs++);

Check("O13 连续失败只记一次日志（collector 没起是常态，别刷屏）", logs == 1, $"logs={logs}");

OtlpExporter.ResetForTests();
OtlpExporter.SendOverride = (_, _, _) => throw new InvalidOperationException("boom");
var threw = false;
bool okResult = true;
try { okResult = await OtlpExporter.SendAsync("{}"); } catch { threw = true; }

Check("O14 导出异常被吞掉并留下原因（不向调用方抛）",
    !threw && !okResult && OtlpExporter.LastResult.Contains("boom"),
    OtlpExporter.LastResult);

OtlpExporter.ResetForTests();

Console.WriteLine();
Console.WriteLine("── ⑤ 不许把两轮混成一条 ────────────────────────────────────");

using (var outer = TurnTrace.Begin("sess-2", null))
{
    using var inner = TurnTrace.Begin("sess-2", null);
    Check("O15 嵌套 Begin 复用最外层（一个用户请求一条 trace）",
        ReferenceEquals(TurnTrace.Current, outer) && !ReferenceEquals(inner, outer));
}

Check("O16 最外层 Dispose 后上下文清空",
    TurnTrace.Current is null, "不清空 ⇒ 下一轮会把 span 记到上一轮的 trace 上");

Console.WriteLine();
Console.WriteLine($"汇总: {pass} PASS / {fail} FAIL");
OtlpOptions.OverrideForTests = null;
return fail == 0 ? 0 : 1;

static string? AttrOf(JsonElement span, string key)
    => span.GetProperty("attributes").EnumerateArray()
        .Where(a => a.GetProperty("key").GetString() == key)
        .Select(a => a.GetProperty("value").GetProperty("stringValue").GetString())
        .FirstOrDefault();