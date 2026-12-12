using Core.Models;
using System.ComponentModel;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>
/// ★ 2026-11-14 联网搜索 / 读网页（借鉴 Agent-Reach 的 web 渠道）。
///
/// <para><b>为什么自己写而不接 Agent-Reach</b>：那个项目是 Python + uv + 专用浏览器的完整运行时，
/// 强项在登录墙平台（小红书/X/Reddit）；我们只要「搜索 + 读正文」，它的实现是两条纯 HTTP：
/// ① 搜索 = POST Exa 的免费托管 MCP（<c>https://mcp.exa.ai/mcp</c>，**无需 API Key**）；
/// ② 读正文 = Jina Reader（<c>https://r.jina.ai/{url}</c>，返回 Markdown）。
/// 照抄这两条即可，零外部依赖、不污染部署链。</para>
///
/// <para><b>★ 实测顺序与 Agent-Reach 相反（2026-11-14 冒烟结论）</b>：
/// 本机环境 <c>r.jina.ai</c> 被网络策略挡住（<c>CONNECT tunnel failed, 502</c>），
/// 而 <c>mcp.exa.ai</c> 正常返回。所以读正文改成「Exa 的 <c>web_fetch_exa</c> 优先、Jina 兜底」——
/// 两者同域（都和搜索走 <c>mcp.exa.ai</c>），可达性一致。照抄 Agent-Reach 的 jina-first 会在这里直接失败。</para>
///
/// <para><b>两个端点都可换</b>（<see cref="ExaMcpEndpoint"/>/<see cref="JinaReaderEndpoint"/>）：
/// 免费托管服务没有 SLA，额度策略随时会变；换自建代理或别的兼容服务时只改这两行。</para>
///
/// <para><b>失败要说得清</b>：反爬页、空壳页、限流都要显式报错——把 "Just a moment..."
/// 当成正文交给模型，比不读更糟（模型会当真）。错误文本统一走
/// <see cref="ToolError"/>，与中间件的分类口径一致。</para>
/// </summary>
public static class WebTools
{
    /// <summary>Exa 免费托管 MCP（JSON-RPC over HTTP）：搜索与读正文都走它，无需 API Key。</summary>
    public static string ExaMcpEndpoint { get; set; } = "https://mcp.exa.ai/mcp";

    /// <summary>Jina Reader 兜底端点（拼在原 URL 前面）。部分网络环境不可达，见类注释。</summary>
    public static string JinaReaderEndpoint { get; set; } = "https://r.jina.ai/";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(40),
    };

    private const int MaxResponseBytes = 5 * 1024 * 1024;
    private const int MaxTextChars = 8000;

    /// <summary>
    /// JSON 的截断上限比正文高得多（★ 2026-11-14 实测）：
    /// GitHub search API 单条 item ~1.5KB，8000 字符只装得下 1 条 ——
    /// 查「TOP3」时第 2、3 名的 stargazers_count 直接被截掉，模型只能看到第一名。
    /// JSON 没有排版冗余，24000 字符约 8k token，一次调用可以接受。
    /// </summary>
    private const int MaxJsonChars = 24000;

    private const int MinReadableChars = 80;

    /// <summary>批量读链接的条数上限。5 ≈ 一次"核对几个官方来源"的规模；再多该分轮做。</summary>
    private const int MaxBatchUrls = 5;

    /// <summary>
    /// 批量读链接的并发上限。3 是刻意的保守值：读正文要过 Exa/Jina 这类第三方渲染服务，
    /// 并发太高容易撞限流（撞了反而更慢），而且单条本来就有 40s 超时。
    /// </summary>
    private const int MaxBatchUrlConcurrency = 3;

    private static readonly Regex ExaHeader = new(@"^(Title|URL|Published|Author):\s*(.*)$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex AntibotMarker = new(
        @"just a moment|security verification|attention required|enable javascript|"
        + @"验证码|安全验证|请完成验证|access denied",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ── 工具 1：搜索 ───────────────────────────────────────────────────────────

    [Description(
        "联网搜索（无需用户提供 Key）。返回若干条「标题 / 链接 / 摘要」，供你找线索。\n" +
        "适用：需要最新信息、外部文档、报错原文、第三方资料时。\n" +
        "★ 纪律：摘要**可能过时或与原文不符**，不是事实。涉及排名/统计/版本/价格/政策这类会变的事实，\n" +
        "  必须对官方来源调用 ReadUrl 核对原文（结构化数据优先读官方 API），并注明来源与时间；\n" +
        "  二手榜单/聚合站只能当线索，不能作为唯一依据。\n" +
        "失败时返回 [tool-error] 文本：code=RateLimited 就等待后少搜几次，不要反复重试同一句。")]
    public static async Task<string> WebSearch(
        [Description("搜索关键词。用名词短语比整句自然语言效果好，例如「Playwright 元素不可见 报错」")] string query,
        [Description("返回条数 1-8，默认 5")] int limit = 5)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0)
            return ToolError.Create(ToolErrorCode.BadInput, "query 不能为空。").ToAgentText(nameof(WebSearch));

        limit = Math.Clamp(limit, 1, 8);

        // 5xx / 429 由 CallMcpAsync 抛出，交给中间件按 Retryable 决定是否重试一次
        var text = await CallMcpAsync("web_search_exa", new { query, objective = query, numResults = limit });

        if (string.IsNullOrWhiteSpace(text))
            return ToolError.Create(ToolErrorCode.UpstreamBroken,
                "搜索服务返回了无法识别的内容（不是预期的 JSON/SSE）。").ToAgentText(nameof(WebSearch));

        var items = ParseExaItems(text).Take(limit).ToList();
        if (items.Count == 0)
            return ToolError.Create(ToolErrorCode.UpstreamBroken,
                "搜索服务未返回可识别的结果条目。",
                "不要把它当成「没有结果」。换一句更宽的关键词再试一次；仍为空就把情况告诉用户。")
                .ToAgentText(nameof(WebSearch));

        var sb = new StringBuilder();
        sb.AppendLine($"搜索「{query}」共 {items.Count} 条：");
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            sb.AppendLine($"{i + 1}. {item.Title ?? "(无标题)"}");
            sb.AppendLine($"   URL: {item.Url ?? "(无链接)"}");
            if (!string.IsNullOrWhiteSpace(item.Published)) sb.AppendLine($"   时间: {item.Published}");
            if (!string.IsNullOrWhiteSpace(item.Text))
            {
                var snippet = item.Text.Length > 300 ? item.Text[..300] + "…" : item.Text;
                sb.AppendLine($"   摘要: {snippet.Replace("\r", " ").Replace("\n", " ")}");
            }
        }

        sb.AppendLine("（以上为搜索摘要，不是事实：摘要可能过时或与原文不符。）");
        sb.AppendLine("涉及排名/统计/版本/价格等时效事实时：对官方来源调用 ReadUrl 核对（结构化数据优先读官方 API），"
                      + "并在回答里注明来源与时间；二手榜单/聚合站不能作为唯一依据。");
        return sb.ToString();
    }

    // ── 工具 2：读正文 ─────────────────────────────────────────────────────────

    [Description(
        "把一个 http/https 链接读成正文。JSON / 纯文本 / XML 会**直连原样返回**（用于官方 API，如 api.github.com）；\n" +
        "HTML 页面走渲染服务转成干净 Markdown（标题 + 正文）。\n" +
        "★ 一次读多个链接：给 urls=[\"https://a\",\"https://b\"]（最多 5 个，内部并行、按给定顺序返回；单个失败不影响其它）。\n" +
        "适用：读文档、博客、GitHub issue/README、报错页面；查排名/统计等实时数据时优先直接读官方 API。\n" +
        "不支持：需要登录才能看的内容（会明确告知）、file:// 与内网地址。\n" +
        "返回长度：HTML 正文截断到 8000 字符、JSON 截断到 24000 字符；不够时缩小查询范围或指明要哪一段，不要整段重试。")]
    public static async Task<string> ReadUrl(
        [Description("完整链接，必须 http:// 或 https:// 开头。批量读时改用 urls")] string url = "",
        [Description("批量读：多个链接（JSON 数组，最多 5 个）。给了它就忽略 url；"
            + "结果按给定顺序返回，总输出超 24000 字符时后面的条目只列链接")] string[]? urls = null)
    {
        var targets = (urls ?? Array.Empty<string>())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxBatchUrls)
            .ToList();

        if (targets.Count == 0 && !string.IsNullOrWhiteSpace(url)) targets.Add(url.Trim());
        if (targets.Count == 0)
        {
            return ToolError.Create(ToolErrorCode.BadInput,
                "url 与 urls 至少给一个（完整 http/https 链接）。").ToAgentText(nameof(ReadUrl));
        }

        // 单条保持原有语义（失败抛异常，由框架转成工具错误）
        if (targets.Count == 1) return await ReadOneAsync(targets[0]);

        // ★★★ 2026-12-04：批量读在**工具内部**并行。
        //   读正文是这条链上最慢的动作（直连 → Exa → Jina 三级兜底，最坏 3 次网络往返），
        //   而多个链接彼此独立 —— 在这里并行省掉的是"模型往返 × N"，收益比批次并行大。
        //   隔离：单条失败只变成该条的内容（ReadOneSafeAsync），不让一个 404 打断整批。
        using var gate = new System.Threading.SemaphoreSlim(MaxBatchUrlConcurrency);
        var jobs = targets.Select(async target =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return (Label: target, Text: await ReadOneSafeAsync(target).ConfigureAwait(false));
            }
            finally
            {
                gate.Release();
            }
        });

        var items = await Task.WhenAll(jobs).ConfigureAwait(false);
        return BatchOutput.Combine(items);
    }

    /// <summary>批量里的一条：失败也要有内容，否则 BatchOutput 会出现"空标签"。</summary>
    private static async Task<string> ReadOneSafeAsync(string url)
    {
        try { return await ReadOneAsync(url); }
        catch (Exception ex) { return $"错误: 读取失败：{ex.Message}"; }
    }

    private static async Task<string> ReadOneAsync(string url)
    {
        if (!TryNormalizePublicUrl(url, out var target, out var reason))
            return ToolError.Create(ToolErrorCode.BadInput, reason).ToAgentText(nameof(ReadUrl));

        // ★ 2026-11-14：顺序 = 直连文本 → Exa 渲染 → Jina 渲染。
        //   直连优先是为了官方 API（api.github.com 等）：渲染服务会把 JSON 转成 Markdown，
        //   结构被打散、字段可能被摘掉，模型只能靠猜——正是「拿二手榜单当事实」的温床。
        var fetched = await TryDirectTextAsync(target);
        if (fetched is null || string.IsNullOrWhiteSpace(fetched.Value.Content))
            fetched = await TryExaReadAsync(target);
        if (fetched is null || string.IsNullOrWhiteSpace(fetched.Value.Content))
            fetched = await TryJinaReadAsync(target);

        if (fetched is null)
            throw new HttpRequestException("正文读取失败：直连、Exa 与 Jina 三个读取源都没有返回内容。");

        var (title, body) = fetched.Value;

        if (AntibotMarker.IsMatch(body.Length > 4096 ? body[..4096] : body))
            return ToolError.Create(ToolErrorCode.PlatformBlocked,
                "目标返回的是反爬/验证页（Cloudflare 挑战或验证码），不是正文。",
                "不要把这页当成内容。告诉用户这个站点需要人机验证，或改用站点的公开 API/镜像。")
                .ToAgentText(nameof(ReadUrl));

        var content = body.Trim();

        if (content.Length < MinReadableChars)
            return ToolError.Create(ToolErrorCode.NotFound,
                $"只读到 {content.Length} 个字符的正文（疑似空壳页或需要登录）。",
                "换一个更具体的链接（文章页而不是首页），或改用 WebSearch 找镜像；不要把空内容当结论。")
                .ToAgentText(nameof(ReadUrl));

        var truncated = content.Length > TextLimit(content);
        var limit = TextLimit(content);
        var text = truncated ? content[..limit] : content;

        var header = string.IsNullOrWhiteSpace(title) ? "" : $"# {title}\n\n";
        var isJson = LooksLikeJson(content);
        var footer = !truncated
            ? ""
            : isJson
                ? $"\n\n…（JSON 已截断：原长 {content.Length} 字符，只给前 {limit}。"
                  + "要拿全量请**缩小查询范围**（减少 per_page / 限定更精确的条件，例如 per_page=1），不要重复同一调用；"
                  + "也不要根据被截断的部分推断缺失条目。）"
                : $"\n\n…（正文共 {content.Length} 字符，此处只给前 {limit} 字符。需要更多请说明要哪一段。）";

        return $"{header}{text}{footer}\n\n来源: {target}";
    }

    /// <summary>JSON 与正文用不同的截断上限（JSON 单条更占字符，见 <see cref="MaxJsonChars"/>）。</summary>
    internal static int TextLimit(string content) => LooksLikeJson(content) ? MaxJsonChars : MaxTextChars;

    internal static bool LooksLikeJson(string? content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        var trimmed = content.TrimStart();
        return trimmed.StartsWith('{') || trimmed.StartsWith('[');
    }

    // ── 读取源 ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// 直连 GET：只在响应确实是文本（JSON / XML / 纯文本 / CSV / Markdown）时返回。
    /// HTML 一律返回 null —— 交给渲染服务，否则模型读到的是一堆标签、脚本和导航。
    /// </summary>
    private static async Task<(string? Title, string Content)?> TryDirectTextAsync(string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd(
                "application/json, text/plain;q=0.9, application/xml;q=0.8, */*;q=0.1");
            request.Headers.TryAddWithoutValidation("User-Agent", "TestStudio-Agent/1.0");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;

            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!IsTextualMediaType(media)) return null;

            // 提前按 Content-Length 挡掉超大响应（GitHub 搜索 per_page=100 也就 1~2MB）
            if (response.Content.Headers.ContentLength is > MaxResponseBytes) return null;

            return (null, await ReadCappedAsync(response));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>只认「模型能直接读」的媒体类型；text/html 必须交给渲染服务。</summary>
    internal static bool IsTextualMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return false;

        var media = mediaType.ToLowerInvariant();
        if (media.Contains("json")) return true;
        if (media.Contains("xml")) return true;

        return media is "text/plain" or "text/csv" or "text/markdown" or "text/x-markdown"
            or "application/yaml" or "application/x-yaml";
    }

    /// <summary>Exa 的 web_fetch_exa：与搜索同一个 MCP，可达性一致。失败返回 null（交给兜底）。</summary>
    private static async Task<(string? Title, string Content)?> TryExaReadAsync(string url)
    {
        try
        {
            var text = await CallMcpAsync("web_fetch_exa", new { urls = new[] { url }, maxCharacters = 20000 });
            if (string.IsNullOrWhiteSpace(text)) return null;

            // 两种返回形态都认：未来若改回 Title: 块，第一条分支仍然有效
            var items = ParseExaItems(text);
            if (items.Count > 0)
            {
                var first = items[0];
                return (first.Title, first.Text ?? "");
            }

            var (title, content) = ParseExaFetch(text);
            return content.Length >= MinReadableChars ? (title, content) : null;
        }
        catch (Exception)
        {
            // 读取源失败不该盖住兜底源的结论；最终都失败时由调用方抛 UpstreamBroken
            return null;
        }
    }

    /// <summary>Jina Reader 兜底。失败返回 null。</summary>
    private static async Task<(string? Title, string Content)?> TryJinaReadAsync(string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, JinaReaderEndpoint + url);
            request.Headers.TryAddWithoutValidation("Accept", "text/plain");
            request.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;

            var body = await ReadCappedAsync(response);
            var (title, content) = ParseJina(body);
            return (title, content);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ── 内部实现 ───────────────────────────────────────────────────────────────

    /// <summary>
    /// 调一次 Exa 托管 MCP 的 tools/call，返回正文文本。
    /// 非 2xx 一律抛出：429 / 5xx 会被中间件判为可重试，401/403 被判为 NeedLogin（看状态码文本）。
    /// </summary>
    private static async Task<string> CallMcpAsync(string tool, object arguments)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments },
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, ExaMcpEndpoint) { Content = content };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");

        using var response = await Http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"搜索服务返回 HTTP {(int)response.StatusCode}。");

        return ExtractMcpText(await ReadCappedAsync(response));
    }

    /// <summary>只放行公网 http(s)：挡掉 file://、localhost 与内网段（防止被诱导读本机/内网）。</summary>
    internal static bool TryNormalizePublicUrl(string? url, out string normalized, out string reason)
    {
        normalized = "";
        reason = "";

        if (string.IsNullOrWhiteSpace(url))
        {
            reason = "链接为空。";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            reason = "不是合法的绝对链接。";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            reason = $"只支持 http/https（收到 {uri.Scheme}）。";
            return false;
        }

        var host = uri.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "::1")
        {
            reason = "不允许读取本机地址。";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsPrivate(ip))
        {
            reason = "不允许读取内网地址。";
            return false;
        }

        normalized = uri.ToString();
        return true;

        static bool IsPrivate(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return bytes[0] == 10
                       || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                       || (bytes[0] == 192 && bytes[1] == 168)
                       || (bytes[0] == 169 && bytes[1] == 254);
            }
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal;
        }
    }

    /// <summary>读响应体，超过上限直接丢弃（防止一条链接把内存/上下文打爆）。</summary>
    private static async Task<string> ReadCappedAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxResponseBytes)
                throw new InvalidOperationException($"响应超过 {MaxResponseBytes / 1024 / 1024}MB 上限。");
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// 从 MCP 响应里取正文：优先 SSE（多行 <c>data:</c>），否则按整段 JSON 解析。
    /// Exa 的托管端点两种都可能返回（实测为 SSE）。
    /// </summary>
    internal static string ExtractMcpText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        var payload = raw;
        var dataLines = raw.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line[5..].Trim())
            .Where(line => line.Length > 0)
            .ToList();

        if (dataLines.Count > 0) payload = dataLines[^1];

        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException("搜索服务返回错误：" + error.ToString());

            if (!doc.RootElement.TryGetProperty("result", out var result)) return "";

            if (result.TryGetProperty("content", out var contents) && contents.ValueKind == JsonValueKind.Array)
            {
                var texts = contents.EnumerateArray()
                    .Where(c => c.TryGetProperty("type", out var t) && t.GetString() == "text")
                    .Select(c => c.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "")
                    .Where(s => s.Length > 0);
                return string.Join("\n", texts);
            }

            return "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    internal sealed record ExaItem(string? Title, string? Url, string? Published, string? Text);

    /// <summary>
    /// 把 Exa 的 <c>Title: / URL: / Published: / Author:</c> 段落切成条目。
    /// 认不出任何条目时返回空列表 —— 上层必须把它当「上游异常」而不是「0 条结果」
    /// （跟 Agent-Reach 的处理一致：别把不可解析当成搜不到）。
    /// </summary>
    internal static List<ExaItem> ParseExaItems(string text)
    {
        var items = new List<ExaItem>();
        if (string.IsNullOrWhiteSpace(text)) return items;

        var blocks = Regex.Split("\n" + text.Trim(), @"\n(?=Title: )");
        foreach (var block in blocks)
        {
            var trimmed = block.Trim();
            if (!trimmed.StartsWith("Title:", StringComparison.Ordinal)) continue;

            var lines = trimmed.Split('\n');
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            for (; index < lines.Length; index++)
            {
                var match = ExaHeader.Match(lines[index]);
                if (!match.Success) break;
                fields[match.Groups[1].Value] = match.Groups[2].Value.Trim();
            }

            var body = lines.Skip(index)
                .Where(line => line.Trim() is not ("Highlights:" or "Text:"))
                .ToList();

            string? Value(string key) =>
                fields.TryGetValue(key, out var v) && v is not ("" or "N/A") ? v : null;

            items.Add(new ExaItem(
                Value("Title"),
                Value("URL"),
                Value("Published"),
                string.Join("\n", body).Trim() is { Length: > 0 } rest ? rest : null));
        }

        return items;
    }

    /// <summary>
    /// Exa <c>web_fetch_exa</c> 的返回体：<c># 标题</c> + <c>URL: ...</c> + 正文
    /// （与搜索结果块的 <c>Title:</c> 格式不同，实测确认）。
    /// </summary>
    internal static (string? Title, string Content) ParseExaFetch(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, "");

        var lines = text.Replace("\r\n", "\n").Split('\n');
        string? title = null;
        var start = 0;

        if (lines.Length > 0 && lines[0].StartsWith("# ", StringComparison.Ordinal))
        {
            title = lines[0][2..].Trim();
            start = 1;
        }

        // 紧随其后的元信息行（URL: / Published: ...）不算正文
        while (start < lines.Length &&
               (lines[start].StartsWith("URL:", StringComparison.OrdinalIgnoreCase)
                || lines[start].StartsWith("Published:", StringComparison.OrdinalIgnoreCase)))
        {
            start++;
        }

        var content = string.Join("\n", lines.Skip(start)).TrimStart('\n');
        return (string.IsNullOrEmpty(title) ? null : title, content);
    }

    /// <summary>Jina Reader 返回体：头部是元信息，正文在 <c>Markdown Content:</c> 之后。</summary>
    internal static (string? Title, string Content) ParseJina(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, "");

        var titleMatch = Regex.Match(body, @"^Title:\s*(.*)$", RegexOptions.Multiline);
        var title = titleMatch.Success ? titleMatch.Groups[1].Value.Trim() : null;

        const string marker = "Markdown Content:";
        var at = body.IndexOf(marker, StringComparison.Ordinal);
        // 标记后面通常跟空行：去掉行首空行，避免调用方拿到 "\n\n# 标题" 这种开头
        var content = (at >= 0 ? body[(at + marker.Length)..] : body).TrimStart('\r', '\n');

        return (string.IsNullOrWhiteSpace(title) ? null : title, content);
    }
}
