using Core.Models;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>
/// ★ 2026-11-14 GitHub 榜单工具：star 总量排行 / 新晋热门。
///
/// <para><b>为什么做成专用工具而不是让模型自己搜</b>：同一个问题（"GitHub star 前 3"）用
/// <c>WebSearch</c> 时，模型会打开 topgit.dev 这类**日热度榜**照抄，得出错误排名——搜索能返回
/// "看起来对"的内容，但它不是事实。专用工具把口径固定死（GitHub 官方 Search API + 明确排序），
/// 模型没有"自由选源"的空间。</para>
///
/// <para><b>★ 关于"趋势"的诚实说明</b>：GitHub 官方 Trending 页（<c>github.com/trending</c>）
/// 既无公开 API，其排序算法也未公开；本机实测该页 **30 秒超时不可达**，而 <c>api.github.com</c> 正常。
/// 因此这里不伪造 trending，而是给出**口径明确的近似**：
/// 「创建于最近 N 天、star 不低于 X 的仓库，按 star 降序」= 新建项目里的高星，不是日活跃趋势。
/// 输出里必须写明这一点，否则又是一次"看起来像、实际不是"。</para>
///
/// <para><b>速率</b>：GitHub 未认证 Search API 限 10 次/分钟、60 次/小时。工具会识别 403 +
/// <c>X-RateLimit-Remaining: 0</c> 并回 <c>RateLimited</c>，要求等一分钟，而不是绕过。</para>
/// </summary>
public static class GitHubTools
{
    /// <summary>API 根（可换企业版 / 代理：<c>https://ghe.example.com/api/v3</c>）。</summary>
    public static string ApiBase { get; set; } = "https://api.github.com";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private const int MaxLimit = 30;

    // ── 工具 1：star 总量排行 ──────────────────────────────────────────────────

    [Description(
        "GitHub 仓库 star 总量排行（一手数据：GitHub 官方 Search API，按 stargazers_count 降序，不含 fork）。\n" +
        "适用：回答「GitHub 上 star 最多的仓库/项目」「某语言的 Top 项目」。\n" +
        "不要用网页搜索或聚合榜单回答这类问题——那些多是日热度榜或旧快照。\n" +
        "注意：本工具结果是确定口径，回答时请注明「截至 <日期>」。未认证配额 10 次/分钟，不要连续重复调用。")]
    public static Task<string> GitHubTopRepos(
        [Description("返回条数 1-30，默认 10")] int limit = 10,
        [Description("star 门槛，默认 10000；调大更精简，调小会纳入更多中小项目")] int minStars = 10000,
        [Description("语言过滤，如 Python / TypeScript / C#；留空=全部")] string language = "")
        => SearchAsync(
            BuildSearchQuery(newHot: false, days: 0, minStars, language),
            Clamp(limit),
            "GitHub 仓库 star 总量排行",
            "口径：Search API 按 star 降序、不含 fork（star:>" + Math.Max(1, minStars) + "）");

    // ── 工具 2：新晋热门 ───────────────────────────────────────────────────────

    [Description(
        "GitHub「新晋热门」：最近 N 天**新建**、且 star 达到门槛的仓库，按 star 降序（一手数据：官方 Search API）。\n" +
        "★ 这不是 GitHub 官方 Trending 榜单（官方无公开 API、算法未公开）：它反映「新建项目里的高星」，\n" +
        "  不等于日活跃趋势。回答时必须把这个口径说清楚，不要把它当成 trending 冒充官方榜单。\n" +
        "适用：看「最近冒出来的项目」「某领域最近有什么新东西」。未认证配额 10 次/分钟。")]
    public static Task<string> GitHubNewHotRepos(
        [Description("回看天数 1-365，默认 30：只看最近 N 天创建的仓库")] int days = 30,
        [Description("返回条数 1-30，默认 10")] int limit = 10,
        [Description("语言过滤，如 Python / Rust；留空=全部")] string language = "",
        [Description("star 门槛，默认 100")] int minStars = 100)
        => SearchAsync(
            BuildSearchQuery(newHot: true, days, minStars, language),
            Clamp(limit),
            "GitHub 新晋热门（非官方 Trending）",
            "口径：创建于最近 " + Math.Clamp(days, 1, 365) + " 天、star≥" + Math.Max(1, minStars)
            + "，按 star 降序；**不是**官方 Trending（官方算法未公开），只代表新建项目里的高星");

    /// <summary>
    /// 抓 Trending 官方页面的超时（秒）。
    /// 实测成功时 ~1.2s，网络抖动时会一直挂着；降到 6s 让降级来得更快
    /// （用户等一个榜单不该超过几秒，宁可给近似口径并说明）。
    /// </summary>
    private const int TrendingTimeoutSeconds = 6;

    private static readonly string[] TrendingSince = ["daily", "weekly", "monthly"];

    // ── 工具 2：官方 Trending（优先）+ Search 近似（降级）────────────────────

    [Description(
        "GitHub Trending（官方 Trending 页面，含「今日新增 star」）。抓取失败会自动降级为 Search 近似口径，并在结果里注明。\n" +
        "适用：「今天/本周 GitHub 上什么在火」「某语言最近的热门项目」。\n" +
        "口径说明：官方 Trending 的排序算法未公开，本工具只搬运页面内容；降级时口径 = 新建项目里的高星（≠ 官方趋势）。\n" +
        "回答时请注明数据时间与来源（官方页面 / 降级近似）。")]
    public static async Task<string> GitHubTrendingRepos(
        [Description("语言过滤，如 Python / TypeScript / C#；留空=全部")] string language = "",
        [Description("时间窗：daily / weekly / monthly，默认 daily")] string since = "daily",
        [Description("返回条数 1-25，默认 10")] int limit = 10)
    {
        limit = Math.Clamp(limit, 1, 25);
        since = NormalizeSince(since);

        var html = await TryFetchTrendingHtmlAsync(language, since);
        if (html is not null)
        {
            var repos = ParseTrendingHtml(html, limit);
            if (repos.Count > 0)
                return FormatTrending(repos, language, since);
        }

        // ── 降级：官方页面不可达或结构变化 ──
        // ★ 降级必须**明说**，并把口径讲清楚；否则用户会把近似结果当成官方趋势。
        // ★ 窗口要放大：daily 若真按「1 天内新建」查，只能捞到刚建的空仓库（实测命中个位数且质量很差）。
        //   用 7/30/90 天 + 更高 star 门槛做代理，才勉强有"最近在冒头"的含义。
        var fallbackDays = SinceToFallbackDays(since);
        return await SearchAsync(
            BuildSearchQuery(newHot: true, days: fallbackDays, minStars: 500, language: language),
            limit,
            "GitHub 新晋热门（已降级：官方 Trending 页面不可达）",
            "⚠ 降级说明：本次没能取到 github.com/trending（网络不可达或页面结构变化），"
            + "下面是 Search API 的近似口径——创建于最近 " + fallbackDays + " 天、star≥500 的仓库按 star 降序，"
            + "**不是**官方 Trending。若用户问的是「今天什么在火」，请说明这一点。",
            prefixLine: "⚠ 官方 Trending 页面本次不可用，已降级为近似口径（详见下方口径说明）。");
    }

    internal static string NormalizeSince(string? since)
    {
        var value = (since ?? "").Trim().ToLowerInvariant();
        return TrendingSince.Contains(value) ? value : "daily";
    }

    /// <summary>
    /// 降级时用的「回看天数」：daily/weekly/monthly → 7/30/90。
    /// 不沿用 1/7/30 —— 见调用处的注释（1 天窗口只能捞到刚建的空仓库）。
    /// </summary>
    internal static int SinceToFallbackDays(string? since) => NormalizeSince(since) switch
    {
        "weekly" => 30,
        "monthly" => 90,
        _ => 7,
    };

    /// <summary>
    /// 抓 <c>github.com/trending[/lang]?since=x</c>。失败一律返回 null（由调用方降级），
    /// 不抛异常 —— 这里的失败是预期内的一种结果，不是错误。
    /// </summary>
    private static async Task<string?> TryFetchTrendingHtmlAsync(string? language, string since)
    {
        var lang = (language ?? "").Trim().ToLowerInvariant().Replace(' ', '-');
        var path = lang.Length > 0 ? $"/trending/{Uri.EscapeDataString(lang)}" : "/trending";
        var url = $"https://github.com{path}?since={since}";

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(TrendingTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");

            using var response = await Http.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode) return null;

            var html = await ReadCappedAsync(response);
            // 完全没抓到条目视为失败（多半是页面结构变了），交给降级
            return html.Contains("Box-row", StringComparison.OrdinalIgnoreCase) ? html : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal sealed record TrendingRepo(
        string FullName,
        int Stars,
        int? StarsToday,
        string? Language,
        string? Description);

    /// <summary>
    /// 解析 Trending 页面的 <c>article.Box-row</c>。**刻意宽松**：
    /// GitHub 的 class 名改过多次，所以每块内部只依赖「结构 + 文本特征」
    /// （h2 里的 /owner/repo 链接、stargazers 链接、programmingLanguage、N stars today），
    /// 抓不全就返回已抓到的部分；一条都抓不到由调用方降级。
    /// </summary>
    internal static List<TrendingRepo> ParseTrendingHtml(string html, int limit)
    {
        var repos = new List<TrendingRepo>();
        if (string.IsNullOrWhiteSpace(html)) return repos;

        // 按 <article ...> 切块（Box-row 是 GitHub 多年未变的容器 class）
        var blocks = Regex.Split(html, @"<article\b[^>]*>", RegexOptions.IgnoreCase);
        foreach (var block in blocks.Skip(1))
        {
            if (repos.Count >= limit) break;

            // 仓库全名：h2 内第一个 /owner/repo 链接
            var h2 = Regex.Match(block, @"<h2\b[^>]*>(.*?)</h2>", RegexOptions.Singleline);
            var scope = h2.Success ? h2.Groups[1].Value : block;
            var link = Regex.Match(scope, @"href=""/([^""/?#]+)/([^""/?#]+)""");
            if (!link.Success) continue;

            var fullName = $"{link.Groups[1].Value}/{link.Groups[2].Value}";

            // 描述：col-9 段落（class 名会变，退化为"第一个非空的 p"）
            var descMatch = Regex.Match(block, @"<p\b[^>]*>(.*?)</p>", RegexOptions.Singleline);
            var description = descMatch.Success ? CleanText(descMatch.Groups[1].Value) : null;

            // 语言：itemprop="programmingLanguage"
            var langMatch = Regex.Match(block,
                @"itemprop=""programmingLanguage""[^>]*>(.*?)</span>", RegexOptions.Singleline);
            var language = langMatch.Success ? CleanText(langMatch.Groups[1].Value) : null;

            // 总 star：stargazers 链接内的数字。
            // ★ 必须先 CleanText 再取数：链接里先出现的是 SVG 的 height="16" / viewBox="0 0 16 16"，
            //   直接对整段取第一个数字会得到 16（实测：50.7k 星的仓库被解析成 ⭐16）。
            var starsMatch = Regex.Match(block,
                @"href=""/[^""]+/stargazers""[^>]*>(.*?)</a>", RegexOptions.Singleline);
            var stars = starsMatch.Success ? ParseCount(CleanText(starsMatch.Groups[1].Value)) : 0;

            // 今日新增：页面文本 "1,234 stars today"
            var todayMatch = Regex.Match(block, @"([\d,]+)\s+stars?\s+(?:today|this week|this month)",
                RegexOptions.IgnoreCase);
            int? starsToday = todayMatch.Success
                ? ParseCount(todayMatch.Groups[1].Value)
                : null;

            repos.Add(new TrendingRepo(
                fullName,
                stars,
                starsToday,
                string.IsNullOrWhiteSpace(language) ? null : language,
                string.IsNullOrWhiteSpace(description) ? null : description));
        }

        return repos;
    }

    private static string FormatTrending(List<TrendingRepo> repos, string? language, string since)
    {
        var langLabel = string.IsNullOrWhiteSpace(language) ? "全部语言" : language!.Trim();
        var sinceLabel = since switch { "weekly" => "本周", "monthly" => "本月", _ => "今日" };

        var sb = new StringBuilder();
        sb.AppendLine($"GitHub Trending（官方页面 · {sinceLabel} · {langLabel}，前 {repos.Count} 个）");
        sb.AppendLine($"抓取时间：{DateTime.Now:yyyy-MM-dd HH:mm}（本地时间）；来源：github.com/trending");
        sb.AppendLine();

        for (var i = 0; i < repos.Count; i++)
        {
            var repo = repos[i];
            var meta = new List<string> { $"⭐{repo.Stars:N0}" };
            if (repo.StarsToday is { } today) meta.Add($"{sinceLabel} +{today:N0}");
            if (!string.IsNullOrWhiteSpace(repo.Language)) meta.Add(repo.Language!);

            sb.AppendLine($"{i + 1}. {repo.FullName} — {string.Join(" · ", meta)}");
            sb.AppendLine($"   https://github.com/{repo.FullName}");
            if (!string.IsNullOrWhiteSpace(repo.Description))
            {
                var desc = repo.Description!.Replace("\r", " ").Replace("\n", " ");
                if (desc.Length > 160) desc = desc[..160] + "…";
                sb.AppendLine($"   描述：{desc}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("来源：GitHub Trending 官方页面（排序算法由 GitHub 决定，未公开）。"
                      + "回答时请注明「截至 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "」并说明来源是官方 Trending 页面。");
        return sb.ToString();
    }

    /// <summary>去掉标签、解 HTML 实体、压空白。</summary>
    internal static string CleanText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";

        var text = Regex.Replace(html, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    /// <summary>从 "1,234" / "&nbsp;1,234" 这类文本里取整数；取不到返回 0。</summary>
    internal static int ParseCount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var match = Regex.Match(text, @"[\d][\d,]*");
        return match.Success && int.TryParse(match.Value.Replace(",", ""), out var value) ? value : 0;
    }

    // ── 实现 ───────────────────────────────────────────────────────────────────

    private static int Clamp(int limit) => Math.Clamp(limit, 1, MaxLimit);

    /// <summary>
    /// 拼接 Search API 的 q 表达式（不含 URL 编码，编码在请求层做，便于单测）。
    /// <paramref name="now"/> 只影响「最近 N 天」的起点，注入是为了测试可重复。
    /// </summary>
    internal static string BuildSearchQuery(bool newHot, int days, int minStars, string? language, DateTime? now = null)
    {
        var parts = new List<string>();

        if (newHot)
        {
            var since = (now ?? DateTime.UtcNow).AddDays(-Math.Clamp(days, 1, 365));
            parts.Add($"created:>{since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        }

        parts.Add($"stars:>{Math.Max(1, minStars)}");

        var lang = (language ?? "").Trim();
        if (lang.Length > 0) parts.Add($"language:{lang}");

        return string.Join(" ", parts);
    }

    private static async Task<string> SearchAsync(string query, int limit, string title, string caveat,
        string? prefixLine = null)
    {
        var url = $"{ApiBase.TrimEnd('/')}/search/repositories"
                  + $"?q={Uri.EscapeDataString(query)}&sort=stars&order=desc&per_page={limit}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("User-Agent", "TestStudio-Agent/1.0");

        using var response = await Http.SendAsync(request);

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
                ? values.FirstOrDefault()
                : null;

            if ((status == 403 && remaining == "0") || status == 429)
            {
                return ToolError.Create(
                    ToolErrorCode.RateLimited,
                    "GitHub API 未认证配额用尽（Search：10 次/分钟、60 次/小时）。",
                    "等一分钟再试；不要在同一轮里反复调用，也不要改用网页搜索绕过配额。")
                    .ToAgentText("GitHubSearch");
            }

            if (status == 422)
            {
                return ToolError.Create(
                    ToolErrorCode.BadInput,
                    "GitHub 拒绝了查询语法（HTTP 422）。",
                    "检查语言名是否规范（如 C# / C++ / TypeScript），或去掉语言过滤后重试。")
                    .ToAgentText("GitHubSearch");
            }

            if (status == 404)
                return ToolError.Create(ToolErrorCode.NotFound, "查询路径不存在（HTTP 404）。").ToAgentText("GitHubSearch");

            // 5xx / 网络问题：抛给中间件按 Retryable 处理（重试一次）
            throw new HttpRequestException($"GitHub API 返回 HTTP {status}。");
        }

        var json = await ReadCappedAsync(response);
        var (total, repos) = ParseRepos(json, limit);

        if (repos.Count == 0)
        {
            return ToolError.Create(
                ToolErrorCode.NotFound,
                $"按当前口径没有命中仓库（{query}）。",
                "放宽条件再试一次：降低 star 门槛、去掉语言过滤，或把回看天数放大。")
                .ToAgentText("GitHubSearch");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{title}（前 {repos.Count} 个）");
        sb.AppendLine(caveat);
        if (!string.IsNullOrWhiteSpace(prefixLine)) sb.AppendLine(prefixLine);
        sb.AppendLine($"命中总数：{total:N0}；抓取时间：{DateTime.Now:yyyy-MM-dd HH:mm}（本地时间）");
        sb.AppendLine();

        for (var i = 0; i < repos.Count; i++)
        {
            var repo = repos[i];
            var meta = new List<string> { $"⭐{repo.Stars:N0}" };
            if (!string.IsNullOrWhiteSpace(repo.Language)) meta.Add(repo.Language!);
            if (!string.IsNullOrWhiteSpace(repo.CreatedAt)) meta.Add($"创建 {repo.CreatedAt}");

            sb.AppendLine($"{i + 1}. {repo.FullName} — {string.Join(" · ", meta)}");
            if (!string.IsNullOrWhiteSpace(repo.HtmlUrl)) sb.AppendLine($"   {repo.HtmlUrl}");
            if (!string.IsNullOrWhiteSpace(repo.Description))
            {
                var desc = repo.Description!.Replace("\r", " ").Replace("\n", " ");
                if (desc.Length > 160) desc = desc[..160] + "…";
                sb.AppendLine($"   描述：{desc}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("来源：GitHub 官方 Search API（一手数据）。回答时请注明「截至 "
                      + DateTime.Now.ToString("yyyy-MM-dd") + "」并保留口径说明。");
        return sb.ToString();
    }

    internal sealed record RepoSummary(
        string FullName,
        int Stars,
        string? Language,
        string? CreatedAt,
        string? Description,
        string? HtmlUrl);

    /// <summary>
    /// 解析 Search API 的 JSON。只取展示所需字段，**不做任何推断**：
    /// 缺什么就留空，不拿别的字段凑（凑出来的数字比没有更危险）。
    /// </summary>
    internal static (int Total, List<RepoSummary> Repos) ParseRepos(string json, int limit)
    {
        var repos = new List<RepoSummary>();
        if (string.IsNullOrWhiteSpace(json)) return (0, repos);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var total = root.TryGetProperty("total_count", out var totalElement)
                        && totalElement.TryGetInt32(out var count)
                ? count
                : 0;

            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return (total, repos);

            foreach (var item in items.EnumerateArray())
            {
                if (repos.Count >= limit) break;

                var fullName = GetString(item, "full_name");
                if (string.IsNullOrWhiteSpace(fullName)) continue;

                repos.Add(new RepoSummary(
                    fullName!,
                    item.TryGetProperty("stargazers_count", out var stars) && stars.TryGetInt32(out var starCount)
                        ? starCount
                        : 0,
                    GetString(item, "language"),
                    GetString(item, "created_at") is { Length: >= 10 } created ? created[..10] : null,
                    GetString(item, "description"),
                    GetString(item, "html_url")));
            }

            return (total, repos);
        }
        catch (JsonException)
        {
            return (0, repos);
        }
    }

    private static string? GetString(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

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
                throw new InvalidOperationException($"GitHub 响应超过 {MaxResponseBytes / 1024 / 1024}MB 上限。");
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
