using Core.Interfaces;
using Core.Models;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>
/// 服务端知识库 HTTP 直连（search → read → verify 证据链）。
///
/// <para>与本地 <see cref="KnowledgeBaseTools"/>（Docs + rag-index.json）是两套东西：
/// 这里只读服务端已发布的语料，不落盘、不建索引，也不需要 MCP 客户端或 Python 脚本。</para>
///
/// <para><b>凭据纪律</b>：dgt_ 委托优先（可本人撤销、可审计），agt_ 密钥仅作兼容；
/// 两者只进 header，绝不拼进 URL（query 会进访问日志）。错误文案不回显令牌，
/// 并在返回前用 <see cref="SecretPattern"/> 兜底遮一遍。</para>
///
/// <para><b>成本纪律</b>：429 失败也计费，工具不做盲目重试；只把 Retry-After 报给模型。
/// 409 CITATION_STALE 必须把 current_citation_id 交出去，不能拿旧内容当依据。</para>
/// </summary>
public static class KbHttpTools
{
    private static IStorageService? _storage;

    /// <summary>在 AgentFactory 初始化早期调用，和 BuiltinTools.Init 同一时机。</summary>
    public static void Init(IStorageService storage) => _storage = storage;

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(120),
    };

    private const int MaxOutputChars = 12000;

    private static readonly Regex SecretPattern = new(@"(?:dgt|agt)_[A-Za-z0-9_-]+", RegexOptions.Compiled);

    private sealed class KbHttpException : Exception
    {
        public string Code { get; }
        public int Status { get; }
        public JsonElement Payload { get; }
        public int RetryAfter { get; }

        public KbHttpException(string code, string message, int status, JsonElement data, int retryAfter = 0)
            : base(message)
        {
            Code = code;
            Status = status;
            Payload = data;
            RetryAfter = retryAfter;
        }
    }

    private sealed record Settings(string BaseUrl, string Delegation, string ApiKey, int TimeoutSeconds);

    private static Settings ResolveSettings()
    {
        var cfg = _storage?.ConfigModel?.KbHttp ?? new KbHttpConfig();
        string Pick(string configured, string envName, string fallback)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
            var env = Environment.GetEnvironmentVariable(envName);
            return string.IsNullOrWhiteSpace(env) ? fallback : env.Trim();
        }

        var timeout = cfg.TimeoutSeconds > 0 && cfg.TimeoutSeconds <= 120 ? cfg.TimeoutSeconds : 90;
        return new Settings(
            Pick(cfg.BaseUrl, "KB_HTTP_BASE", "http://127.0.0.1:8010/api/v1/agent/kb"),
            Pick(cfg.DelegationToken, "KB_HTTP_DELEGATION", ""),
            Pick(cfg.ApiKeyToken, "KB_HTTP_API_KEY", ""),
            timeout);
    }

    private static async Task<JsonElement> CallAsync(string path, object? payload)
    {
        var s = ResolveSettings();
        if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
            throw new KbHttpException("INVALID_BASE_URL", $"KB 地址必须是 http/https 绝对地址：{s.BaseUrl}", 0, default);

        if (string.IsNullOrEmpty(s.Delegation) && string.IsNullOrEmpty(s.ApiKey))
            throw new KbHttpException("NO_CREDENTIAL",
                "尚未配置知识库凭据。请在 AI 管理 → MCP 配置 → HTTP 直连知识库 填 dgt_ 委托令牌（推荐）或 agt_ 密钥；"
                + "无界面宿主可设 KB_HTTP_DELEGATION / KB_HTTP_API_KEY 环境变量。", 0, default);

        var url = s.BaseUrl.TrimEnd('/') + path;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(s.TimeoutSeconds));
        using var req = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, url);
        // ★ 凭据只走 header。委托优先；两者都给时服务端会校验委托是否属于该密钥的客户端。
        if (!string.IsNullOrEmpty(s.Delegation))
            req.Headers.TryAddWithoutValidation("X-Delegation", s.Delegation);
        if (!string.IsNullOrEmpty(s.ApiKey))
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + s.ApiKey);

        string body = "";
        int status = 0;
        int retryAfter = 0;
        try
        {
            if (payload is not null)
            {
                req.Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8,
                    "application/json");
            }
            using var resp = await Http.SendAsync(req, cts.Token);
            status = (int)resp.StatusCode;
            if (resp.Headers.TryGetValues("Retry-After", out var values) &&
                int.TryParse(values.FirstOrDefault(), out var seconds))
                retryAfter = seconds;
            body = await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new KbHttpException("TIMEOUT", $"知识库请求超过 {s.TimeoutSeconds}s（地址：{baseUri.GetLeftPart(UriPartial.Authority)}）。", 0, default);
        }
        catch (Exception ex)
        {
            throw new KbHttpException("TRANSPORT", $"无法连接知识库服务：{ex.Message}（地址：{baseUri.GetLeftPart(UriPartial.Authority)}）", 0, default);
        }

        JsonElement envelope;
        try
        {
            using var doc = JsonDocument.Parse(body);
            envelope = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new KbHttpException("BAD_RESPONSE", $"服务端返回非 JSON（HTTP {status}）：{Truncate(body, 200)}", status, default, retryAfter);
        }

        var code = envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("code", out var c)
            ? c.ToString() : "";
        var message = envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("message", out var m)
            ? m.GetString() ?? "" : "";
        var data = envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("data", out var d)
            ? d : default;

        if (status >= 400 || (code != "0" && code != "ok" && code != ""))
            throw new KbHttpException(code, message, status, data, retryAfter);

        return data;
    }

    private static string Truncate(string text, int max)
        => text.Length <= max ? text : text[..max] + $"…（共 {text.Length} 字）";

    private static string Pretty(JsonElement el)
        => el.ValueKind == JsonValueKind.Undefined
            ? "（服务端未返回 data）"
            : Truncate(JsonSerializer.Serialize(el, new JsonSerializerOptions { WriteIndented = true }), MaxOutputChars);

    /// <summary>
    /// 把 /current-release 的 releases 格式化成给模型读的文本（2026-12-11）。
    /// <para>在测版本提示（unreleased_note）必须带出——它是"别把 261216 当最新"的关键护栏，
    /// 单独抽成纯函数便于测试，避免只测到网络层却漏掉文案。</para>
    /// </summary>
    internal static string FormatCurrentVersion(IReadOnlyList<JsonElement> releases)
    {
        if (releases.Count == 0)
            return "该产品线当前没有定版版本（只有过程/在测文档）。如实告诉用户没有已定版的正式版本，不要把在测版本当最新。";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("当前定版最新版本（服务器按已发布测试报告判定）：");
        foreach (var rel in releases)
        {
            sb.AppendLine($"- {S(rel, "product_name")}：{S(rel, "version")}（发布日期 {S(rel, "date")}）");
            sb.AppendLine($"  依据：《{S(rel, "evidence_title")}》");
            var cite = S(rel, "citation_id");
            if (cite.Length > 0) sb.AppendLine($"  引用：{cite}（可用 kb_http_read 取原文核对）");
            var unrel = S(rel, "unreleased_note");
            if (unrel.Length > 0) sb.AppendLine($"  注意：{unrel}");
        }
        sb.AppendLine("以此版本为准回答；在测版本不算当前对外版本。");
        return Truncate(sb.ToString(), MaxOutputChars);
    }

    private static string S(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static string FormatError(KbHttpException ex)
    {
        var extra = "";
        if (ex.Code == "AGENT_RATE_LIMIT" || ex.Code == "AGENT_BUSY" || ex.Status == 429)
        {
            extra = ex.RetryAfter > 0
                ? $"\n请等待 {ex.RetryAfter} 秒后重试（失败请求也计费，不要反复刷）。"
                : "\n请稍后重试（失败请求也计费，不要反复刷）。";
        }
        else if (ex.Code == "CITATION_STALE")
        {
            var next = S(ex.Payload, "current_citation_id");
            extra = string.IsNullOrEmpty(next)
                ? "\n引用已过期且无替代引用，请重新 search。"
                : $"\n引用已过期：请用 current_citation_id={next} 重新 kb_http_read，不要把旧内容当依据。";
        }
        else if (ex.Status is 401 or 403)
        {
            extra = "\n凭据或权限不足：到 AI 管理 → MCP 配置 → HTTP 直连知识库 更新委托令牌；不要盲目重试。";
        }
        else if (ex.Code == "NO_CREDENTIAL" || ex.Code == "INVALID_BASE_URL")
        {
            extra = "";
        }
        else if (ex.Payload.ValueKind != JsonValueKind.Undefined)
        {
            extra = "\n服务端 data：" + Pretty(ex.Payload);
        }

        return SecretPattern.Replace(
            $"[tool-error] code={ex.Code} http={ex.Status}：{ex.Message}{extra}", "***");
    }

    // ── 四个工具：方法名即工具名（面板反射按 method.Name 枚举，别用 name: 改写） ──

    [Description(
        "查看服务端知识库里“当前这个人能看到什么”：产品线、可用动作与限流参数。开始检索前先调一次。\n"
        + "纪律：① 每个结论都要指回 citation_id，没有引用的结论不要说；② 有结果不等于能回答，原文答不了就回“知识库没有”；\n"
        + "③ score 只是排序先后，不是相关度阈值；④ 引用过期按 current_citation_id 重取；⑤ 数字必须过 kb_http_verify；\n"
        + "⑥ kb_http_verify 只判断数字在哪出现，不判断结论对不对；\n"
        + "⑦ 问『最新版本/当前版本』先调 kb_http_current_version，别从 search 结果猜（在测版本会误导）。")]
    public static async Task<string> kb_http_capabilities()
    {
        try { return Pretty(await CallAsync("/capabilities", null)); }
        catch (KbHttpException ex) { return FormatError(ex); }
    }

    [Description(
        "检索服务端知识库，只返回 citation_id + 标题/章节/摘要，不给正文。"
        + "拿到 citation_id 后必须再调 kb_http_read 取原文，不能把摘要当事实。"
        + "q 用名词短语；top_k 默认 5（1-10）。无结果就如实说“知识库没有”，不要硬凑。")]
    public static async Task<string> kb_http_search(
        [Description("检索词（名词短语，1-200 字）")] string q,
        [Description("返回条数 1-10，默认 5")] int top_k = 5)
    {
        if (string.IsNullOrWhiteSpace(q))
            return "[tool-error] q 不能为空。";
        try
        {
            var data = await CallAsync("/search", new { q, top_k = Math.Clamp(top_k, 1, 10) });
            var items = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var arr)
                && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray().ToList() : new List<JsonElement>();
            if (items.Count == 0)
                return "知识库没有相关内容（或当前凭据看不到）。如实告诉用户查不到，不要拿弱相关段落硬凑。";

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"命中 {items.Count} 条（score 只表示排序，不是相关度阈值）：");
            foreach (var hit in items)
            {
                sb.AppendLine($"- citation_id={S(hit, "citation_id")} | {S(hit, "title")} | {S(hit, "heading")}");
                var summary = S(hit, "summary");
                if (string.IsNullOrEmpty(summary)) summary = S(hit, "snippet");
                if (summary.Length > 0) sb.AppendLine("  摘要：" + Truncate(summary, 300));
            }
            sb.AppendLine("下一步：用其中一条 citation_id 调 kb_http_read 取原文；不要把摘要当依据。");
            return Truncate(sb.ToString(), MaxOutputChars);
        }
        catch (KbHttpException ex) { return FormatError(ex); }
    }

    [Description(
        "按 citation_id 取服务端原文（完整章节，≤8000 字）。citation_id 必须原样来自 kb_http_search，不可改写或自己拼。"
        + "返回 warnings 时（如“已被取代”）必须遵守；409 CITATION_STALE 要按 current_citation_id 重取。")]
    public static async Task<string> kb_http_read(
        [Description("kb_http_search 返回的 citation_id，原样传入")] string citation_id)
    {
        if (string.IsNullOrWhiteSpace(citation_id))
            return "[tool-error] citation_id 不能为空。";
        try
        {
            var data = await CallAsync("/read", new { citation_id });
            var sb = new System.Text.StringBuilder();
            var content = S(data, "content");
            sb.AppendLine("原文：" + (content.Length > 0 ? content : Pretty(data)));
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("warnings", out var warns)
                && warns.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in warns.EnumerateArray())
                    if (w.ValueKind == JsonValueKind.String) sb.AppendLine("⚠ " + w.GetString());
            }
            return Truncate(sb.ToString(), MaxOutputChars + 2000);
        }
        catch (KbHttpException ex) { return FormatError(ex); }
    }

    [Description(
        "把回答里的数字逐个指回原文核对。citations 传 kb_http_search 的引用串（1-5 条），text 传拟好的回答，"
        + "或直接用 numbers 点名数字。只回答“数字在原文的哪句话出现”，found=false 的数字不能写进回答；"
        + "它不判断结论对不对，别当合格证。")]
    public static async Task<string> kb_http_verify(
        [Description("引用串数组（1-5 条，来自 kb_http_search）")] string[] citations,
        [Description("待核对的回答文本；与 numbers 至少给一个")] string text = "",
        [Description("可选：直接点名要查的数字，如 [\"950Mbps\",\"2ms\"]")] string[]? numbers = null)
    {
        if (citations is null || citations.Length == 0)
            return "[tool-error] citations 至少要 1 条。";
        if (string.IsNullOrWhiteSpace(text) && (numbers is null || numbers.Length == 0))
            return "[tool-error] text 与 numbers 至少给一个。";
        try
        {
            var data = await CallAsync("/verify", new { citations, text, numbers });
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("核对摘要：" + S(data, "summary"));
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("numbers", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var n in arr.EnumerateArray())
                {
                    var found = n.ValueKind == JsonValueKind.Object && n.TryGetProperty("found", out var f)
                        && f.ValueKind == JsonValueKind.True;
                    sb.AppendLine($"{(found ? "✓" : "✗ 无出处")} {S(n, "raw")}");
                }
            }
            sb.AppendLine("提示：只说明数字在原文哪里出现，不代表结论正确。");
            return Truncate(sb.ToString(), MaxOutputChars);
        }
        catch (KbHttpException ex) { return FormatError(ex); }
    }

    [Description(
        "查『物联网开发平台/某产品线的当前定版最新版本』——服务器按四文档齐全（测试方案+测试报告+定版评审+测试方案评审）判定，"
        + "不是文档里最新的版本号。用户问『最新版本/当前版本/现在发布到哪版』时，必须先调本工具拿权威结论，"
        + "不要只用 kb_http_search 的结果猜：showcase 纪要、测试方案常标着最新，但可能只是在测版本，未定版。\n"
        + "product_id 传产品线编号（物联网开发平台=2，数采网关=1）；传 0 表示查当前凭据授权的全部产品线。\n"
        + "返回的 note 里若含『尚在测试阶段、未定版』，要如实转告用户：有更新的在测版本，但不是当前对外版本。")]
    public static async Task<string> kb_http_current_version(int product_id = 0)
    {
        try
        {
            var path = product_id > 0
                ? $"/current-release?product_id={product_id}"
                : "/current-release";
            var data = await CallAsync(path, null);
            var releases = data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("releases", out var arr)
                && arr.ValueKind == JsonValueKind.Array
                ? arr.EnumerateArray().ToList() : new List<JsonElement>();
            return FormatCurrentVersion(releases);
        }
        catch (KbHttpException ex) { return FormatError(ex); }
    }
}
