using Core.Enums;
using Core.Models;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Core.Interfaces;

public class BugCreateResult
{
    public bool Success { get; set; }
    public string TicketId { get; set; } = "";
    public string TicketUrl { get; set; } = "";
    public string Message { get; set; } = "";
}

public class BugTrackerProject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
}



/// <summary>
/// 缺陷追踪系统集成接口
/// 支持 Jira / GitLab Issues / GitHub Issues / Azure DevOps 等
/// </summary>
public interface IBugTrackerService
{
    /// <summary>当前配置的追踪系统类型</summary>
    BugTrackerType TrackerType { get; }

    /// <summary>是否已配置并可用</summary>
    bool IsConfigured { get; }

    /// <summary>创建缺陷工单</summary>
    Task<BugCreateResult> CreateTicketAsync(BugTicket ticket);

    /// <summary>批量创建缺陷工单</summary>
    Task<List<BugCreateResult>> CreateTicketsBatchAsync(IEnumerable<BugTicket> tickets);

    /// <summary>检查连接状态</summary>
    Task<bool> TestConnectionAsync();

    /// <summary>获取可用项目列表</summary>
    Task<List<BugTrackerProject>> GetProjectsAsync();
}

public class BugTrackerService : IBugTrackerService
{
    private readonly List<BugTicket> _tickets = new List<BugTicket>();
    private readonly List<BugTrackerProject> _projects;

    public BugTrackerService(BugTrackerType type = BugTrackerType.None)
    {
        TrackerType = type;
        IsConfigured = type != BugTrackerType.None;

        // 模拟一些项目
        _projects = new List<BugTrackerProject>
        {
            new BugTrackerProject { Key = "PROJ1", Name = "Project One" },
            new BugTrackerProject { Key = "PROJ2", Name = "Project Two" }
        };
    }

    public BugTrackerType TrackerType { get; private set; }

    public bool IsConfigured { get; private set; }

    public Task<BugCreateResult> CreateTicketAsync(BugTicket ticket)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Bug tracker is not configured.");

        if (ticket == null) throw new ArgumentNullException(nameof(ticket));

        // 模拟创建 Ticket
        ticket.Title = ticket.Title?.Trim();
        string ticketId = Guid.NewGuid().ToString("N");
        _tickets.Add(ticket);

        return Task.FromResult(new BugCreateResult
        {
            Success = true,
            TicketId = ticketId,
            Message = "Ticket created successfully."
        });
    }

    public Task<List<BugCreateResult>> CreateTicketsBatchAsync(IEnumerable<BugTicket> tickets)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Bug tracker is not configured.");

        if (tickets == null) throw new ArgumentNullException(nameof(tickets));

        var results = tickets.Select(ticket =>
        {
            string ticketId = Guid.NewGuid().ToString("N");
            _tickets.Add(ticket);
            return new BugCreateResult
            {
                Success = true,
                TicketId = ticketId,
                Message = "Ticket created successfully."
            };
        }).ToList();

        return Task.FromResult(results);
    }

    public Task<bool> TestConnectionAsync()
    {
        // 这里简单模拟总是返回 true
        return Task.FromResult(IsConfigured);
    }

    public Task<List<BugTrackerProject>> GetProjectsAsync()
    {
        return Task.FromResult(_projects.ToList());
    }
}

public class BugTrackerConfig
{
    public BugTrackerType Type { get; set; } = BugTrackerType.None;
    public string BaseUrl { get; set; } = "";
    public string ApiToken { get; set; } = "";
    public string Username { get; set; } = "";
    public string ProjectKey { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string IssueType { get; set; } = "Bug";
    public string Organization { get; set; } = "";
    public string Repository { get; set; } = "";
    public Dictionary<string, string> CustomFields { get; set; } = new();
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxRetries { get; set; } = 3;
}

public class VBugTrackerService : IBugTrackerService, IDisposable
{
    private readonly HttpClient _httpClient;
    private BugTrackerConfig _config;
    private IBugTrackerBackend? _backend;

    public VBugTrackerService() : this(new BugTrackerConfig()) { }

    public VBugTrackerService(BugTrackerConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds > 0 ? config.TimeoutSeconds : 30)
        };
        InitializeBackend();
    }

    public BugTrackerType TrackerType => _config.Type;
    public bool IsConfigured => _backend != null && _config.Type != BugTrackerType.None;

    public void Configure(BugTrackerConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _httpClient.Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds > 0 ? config.TimeoutSeconds : 30);
        InitializeBackend();
    }

    private void InitializeBackend()
    {
        _backend = _config.Type switch
        {
            BugTrackerType.Jira => new JiraBackend(_httpClient, _config),
            BugTrackerType.GitLab => new GitLabBackend(_httpClient, _config),
            BugTrackerType.GitHub => new GitHubBackend(_httpClient, _config),
            BugTrackerType.Custom => new CustomWebhookBackend(_httpClient, _config),
            _ => null
        };
    }

    public async Task<BugCreateResult> CreateTicketAsync(BugTicket ticket)
    {
        if (!IsConfigured)
            return new BugCreateResult { Success = false, Message = "Bug tracker is not configured." };

        if (ticket == null)
            throw new ArgumentNullException(nameof(ticket));

        ticket.Title = ticket.Title?.Trim() ?? "";

        for (int attempt = 1; attempt <= _config.MaxRetries; attempt++)
        {
            try
            {
                return await _backend!.CreateTicketAsync(ticket);
            }
            catch (HttpRequestException) when (attempt < _config.MaxRetries)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
            catch (Exception ex)
            {
                return new BugCreateResult
                {
                    Success = false,
                    Message = $"Failed after {attempt} attempt(s): {ex.Message}"
                };
            }
        }

        return new BugCreateResult { Success = false, Message = "Max retries exceeded." };
    }

    public async Task<List<BugCreateResult>> CreateTicketsBatchAsync(IEnumerable<BugTicket> tickets)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Bug tracker is not configured.");

        if (tickets == null)
            throw new ArgumentNullException(nameof(tickets));

        var results = new List<BugCreateResult>();

        // 支持批量 API 的后端可以覆盖此行为
        if (_backend is IBatchSupport batchBackend)
        {
            return await batchBackend.CreateTicketsBatchAsync(tickets);
        }

        // 默认逐个创建，带限流
        foreach (var ticket in tickets)
        {
            var result = await CreateTicketAsync(ticket);
            results.Add(result);
            await Task.Delay(200); // 限流，避免触发 API rate limit
        }

        return results;
    }

    public async Task<bool> TestConnectionAsync()
    {
        if (!IsConfigured) return false;

        try
        {
            return await _backend!.TestConnectionAsync();
        }
        catch
        {
            return false;
        }
    }

    public async Task<List<BugTrackerProject>> GetProjectsAsync()
    {
        if (!IsConfigured) return new List<BugTrackerProject>();

        try
        {
            return await _backend!.GetProjectsAsync();
        }
        catch
        {
            return new List<BugTrackerProject>();
        }
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
    }
}

#region Backend Interfaces

internal interface IBugTrackerBackend
{
    Task<BugCreateResult> CreateTicketAsync(BugTicket ticket);
    Task<bool> TestConnectionAsync();
    Task<List<BugTrackerProject>> GetProjectsAsync();
}

internal interface IBatchSupport
{
    Task<List<BugCreateResult>> CreateTicketsBatchAsync(IEnumerable<BugTicket> tickets);
}

#endregion

#region Jira Backend

internal class JiraBackend : IBugTrackerBackend
{
    private readonly HttpClient _http;
    private readonly BugTrackerConfig _config;

    public JiraBackend(HttpClient http, BugTrackerConfig config)
    {
        _http = http;
        _config = config;
        ConfigureAuth();
    }

    private void ConfigureAuth()
    {
        // Jira Cloud: email + API token (Basic Auth)
        // Jira Server: Bearer token or Basic Auth
        if (!string.IsNullOrEmpty(_config.Username) && !string.IsNullOrEmpty(_config.ApiToken))
        {
            var credentials = Convert.ToBase64String(
                Encoding.ASCII.GetBytes($"{_config.Username}:{_config.ApiToken}"));
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", credentials);
        }
        else if (!string.IsNullOrEmpty(_config.ApiToken))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", _config.ApiToken);
        }
    }

    public async Task<BugCreateResult> CreateTicketAsync(BugTicket ticket)
    {
        var payload = new
        {
            fields = new Dictionary<string, object>
            {
                ["project"] = new { key = _config.ProjectKey },
                ["summary"] = ticket.Title,
                ["description"] = ConvertToJiraMarkup(ticket.Description),
                ["issuetype"] = new { name = _config.IssueType },
                ["priority"] = new { name = MapPriorityToJira(ticket.Severity) },
                ["labels"] = ticket.Labels
            }
        };

        var response = await _http.PostAsJsonAsync(
            $"{_config.BaseUrl.TrimEnd('/')}/rest/api/2/issue", payload);

        if (response.IsSuccessStatusCode)
        {
            var result = await response.Content.ReadFromJsonAsync<JiraCreateResponse>();
            return new BugCreateResult
            {
                Success = true,
                TicketId = result?.Key ?? "",
                TicketUrl = $"{_config.BaseUrl.TrimEnd('/')}/browse/{result?.Key}",
                Message = "Jira issue created successfully."
            };
        }

        var error = await response.Content.ReadAsStringAsync();
        return new BugCreateResult
        {
            Success = false,
            Message = $"Jira API error ({response.StatusCode}): {error}"
        };
    }

    public async Task<bool> TestConnectionAsync()
    {
        var response = await _http.GetAsync($"{_config.BaseUrl.TrimEnd('/')}/rest/api/2/myself");
        return response.IsSuccessStatusCode;
    }

    public async Task<List<BugTrackerProject>> GetProjectsAsync()
    {
        var response = await _http.GetAsync($"{_config.BaseUrl.TrimEnd('/')}/rest/api/2/project");
        if (!response.IsSuccessStatusCode) return new List<BugTrackerProject>();

        var projects = await response.Content.ReadFromJsonAsync<List<JiraProject>>();
        return projects?.Select(p => new BugTrackerProject
        {
            Id = p.Id,
            Key = p.Key,
            Name = p.Name
        }).ToList() ?? new List<BugTrackerProject>();
    }

    private static string MapPriorityToJira(BugPriority priority) => priority switch
    {
        BugPriority.Critical => "Highest",
        BugPriority.High => "High",
        BugPriority.Medium => "Medium",
        BugPriority.Low => "Low",
        _ => "Lowest"
    };

    private static string ConvertToJiraMarkup(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";

        // 基本的 Markdown -> Jira wiki markup 转换
        var text = markdown;
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^## (.+)$", "h2. $1", System.Text.RegularExpressions.RegexOptions.Multiline);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"^### (.+)$", "h3. $1", System.Text.RegularExpressions.RegexOptions.Multiline);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\*\*(.+?)\*\*", "*$1*");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"```(\w*)\n([\s\S]*?)```", "{code:$1}\n$2{code}");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"`(.+?)`", "{{$1}}");
        return text;
    }

    private class JiraCreateResponse
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("self")] public string Self { get; set; } = "";
    }

    private class JiraProject
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
    }
}

#endregion

#region GitLab Backend

internal class GitLabBackend : IBugTrackerBackend
{
    private readonly HttpClient _http;
    private readonly BugTrackerConfig _config;

    public GitLabBackend(HttpClient http, BugTrackerConfig config)
    {
        _http = http;
        _config = config;
        _http.DefaultRequestHeaders.Add("PRIVATE-TOKEN", _config.ApiToken);
    }

    public async Task<BugCreateResult> CreateTicketAsync(BugTicket ticket)
    {
        var projectId = Uri.EscapeDataString(_config.ProjectId);
        var url = $"{_config.BaseUrl.TrimEnd('/')}/api/v4/projects/{projectId}/issues";

        var payload = new Dictionary<string, object>
        {
            ["title"] = ticket.Title,
            ["description"] = ticket.Description,
            ["labels"] = string.Join(",", ticket.Labels),
            ["confidential"] = true // 安全漏洞默认设为机密
        };

        // GitLab 支持 weight 来表示优先级
        if (ticket.Severity >= BugPriority.High)
        {
            payload["weight"] = ticket.Severity == BugPriority.Critical ? 5 : 4;
        }

        var response = await _http.PostAsJsonAsync(url, payload);

        if (response.IsSuccessStatusCode)
        {
            var result = await response.Content.ReadFromJsonAsync<GitLabIssueResponse>();
            return new BugCreateResult
            {
                Success = true,
                TicketId = result?.Iid.ToString() ?? "",
                TicketUrl = result?.WebUrl ?? "",
                Message = "GitLab issue created successfully."
            };
        }

        var error = await response.Content.ReadAsStringAsync();
        return new BugCreateResult
        {
            Success = false,
            Message = $"GitLab API error ({response.StatusCode}): {error}"
        };
    }

    public async Task<bool> TestConnectionAsync()
    {
        var response = await _http.GetAsync($"{_config.BaseUrl.TrimEnd('/')}/api/v4/user");
        return response.IsSuccessStatusCode;
    }

    public async Task<List<BugTrackerProject>> GetProjectsAsync()
    {
        var response = await _http.GetAsync(
            $"{_config.BaseUrl.TrimEnd('/')}/api/v4/projects?membership=true&per_page=100");
        if (!response.IsSuccessStatusCode) return new List<BugTrackerProject>();

        var projects = await response.Content.ReadFromJsonAsync<List<GitLabProject>>();
        return projects?.Select(p => new BugTrackerProject
        {
            Id = p.Id.ToString(),
            Key = p.PathWithNamespace,
            Name = p.NameWithNamespace
        }).ToList() ?? new List<BugTrackerProject>();
    }

    private class GitLabIssueResponse
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("iid")] public int Iid { get; set; }
        [JsonPropertyName("web_url")] public string WebUrl { get; set; } = "";
    }

    private class GitLabProject
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("name_with_namespace")] public string NameWithNamespace { get; set; } = "";
        [JsonPropertyName("path_with_namespace")] public string PathWithNamespace { get; set; } = "";
    }
}

#endregion

#region GitHub Backend

internal class GitHubBackend : IBugTrackerBackend
{
    private readonly HttpClient _http;
    private readonly BugTrackerConfig _config;

    public GitHubBackend(HttpClient http, BugTrackerConfig config)
    {
        _http = http;
        _config = config;
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _config.ApiToken);
        _http.DefaultRequestHeaders.Add("User-Agent", "TestStudio-BugTracker");
        _http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public async Task<BugCreateResult> CreateTicketAsync(BugTicket ticket)
    {
        var owner = _config.Organization;
        var repo = _config.Repository;
        var url = $"https://api.github.com/repos/{owner}/{repo}/issues";

        var payload = new
        {
            title = ticket.Title,
            body = ticket.Description,
            labels = ticket.Labels
        };

        var response = await _http.PostAsJsonAsync(url, payload);

        if (response.IsSuccessStatusCode)
        {
            var result = await response.Content.ReadFromJsonAsync<GitHubIssueResponse>();
            return new BugCreateResult
            {
                Success = true,
                TicketId = result?.Number.ToString() ?? "",
                TicketUrl = result?.HtmlUrl ?? "",
                Message = "GitHub issue created successfully."
            };
        }

        var error = await response.Content.ReadAsStringAsync();
        return new BugCreateResult
        {
            Success = false,
            Message = $"GitHub API error ({response.StatusCode}): {error}"
        };
    }

    public async Task<bool> TestConnectionAsync()
    {
        var response = await _http.GetAsync("https://api.github.com/user");
        return response.IsSuccessStatusCode;
    }

    public async Task<List<BugTrackerProject>> GetProjectsAsync()
    {
        var url = string.IsNullOrEmpty(_config.Organization)
            ? "https://api.github.com/user/repos?per_page=100&sort=updated"
            : $"https://api.github.com/orgs/{_config.Organization}/repos?per_page=100&sort=updated";

        var response = await _http.GetAsync(url);
        if (!response.IsSuccessStatusCode) return new List<BugTrackerProject>();

        var repos = await response.Content.ReadFromJsonAsync<List<GitHubRepo>>();
        return repos?.Select(r => new BugTrackerProject
        {
            Id = r.Id.ToString(),
            Key = r.FullName,
            Name = r.Name
        }).ToList() ?? new List<BugTrackerProject>();
    }

    private class GitHubIssueResponse
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("number")] public int Number { get; set; }
        [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
    }

    private class GitHubRepo
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("full_name")] public string FullName { get; set; } = "";
    }
}

#endregion

#region Custom Webhook Backend

internal class CustomWebhookBackend : IBugTrackerBackend
{
    private readonly HttpClient _http;
    private readonly BugTrackerConfig _config;

    public CustomWebhookBackend(HttpClient http, BugTrackerConfig config)
    {
        _http = http;
        _config = config;

        // 支持自定义 Header 认证
        if (!string.IsNullOrEmpty(_config.ApiToken))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", _config.ApiToken);
        }

        // 从 CustomFields 中读取额外的请求头
        if (_config.CustomFields.TryGetValue("HeaderName", out var headerName) &&
            _config.CustomFields.TryGetValue("HeaderValue", out var headerValue))
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation(headerName, headerValue);
        }
    }

    public async Task<BugCreateResult> CreateTicketAsync(BugTicket ticket)
    {
        var webhookUrl = _config.BaseUrl.TrimEnd('/');

        // 构建通用 payload，兼容大多数 webhook 接收端
        var payload = new CustomWebhookPayload
        {
            EventType = "bug_created",
            Timestamp = DateTime.UtcNow.ToString("o"),
            Ticket = new CustomWebhookTicket
            {
                Title = ticket.Title,
                Description = ticket.Description,
                Severity = ticket.Severity.ToString(),
                Labels = ticket.Labels,
                AffectedUrls = ticket.AffectedUrls,
                VulnerabilityName = ticket.VulnerabilityName,
                CweId = ticket.CweId,
                CveIds = ticket.CveIds,
                Recommendation = ticket.Recommendation,
                ScanId = ticket.ScanId,
                TargetAddress = ticket.TargetAddress,
                DetectedAt = ticket.DetectedAt.ToString("o"),
                VulnCount = ticket.VulnCount
            },
            Metadata = _config.CustomFields
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        });

        var content = new StringContent(json, Encoding.UTF8, "application/json");

        // 支持自定义 HTTP 方法（默认 POST）
        var method = HttpMethod.Post;
        if (_config.CustomFields.TryGetValue("HttpMethod", out var customMethod))
        {
            method = customMethod.ToUpperInvariant() switch
            {
                "PUT" => HttpMethod.Put,
                "PATCH" => HttpMethod.Patch,
                _ => HttpMethod.Post
            };
        }

        var request = new HttpRequestMessage(method, webhookUrl) { Content = content };
        var response = await _http.SendAsync(request);

        if (response.IsSuccessStatusCode)
        {
            // 尝试从响应中解析 ticket ID 和 URL
            var responseBody = await response.Content.ReadAsStringAsync();
            var parsed = TryParseResponse(responseBody);

            return new BugCreateResult
            {
                Success = true,
                TicketId = parsed.ticketId,
                TicketUrl = parsed.ticketUrl,
                Message = "Webhook delivered successfully."
            };
        }

        var error = await response.Content.ReadAsStringAsync();
        return new BugCreateResult
        {
            Success = false,
            Message = $"Webhook error ({response.StatusCode}): {TruncateError(error)}"
        };
    }

    public async Task<bool> TestConnectionAsync()
    {
        // 发送一个 ping 请求来验证 webhook 端点可达
        var pingUrl = _config.BaseUrl.TrimEnd('/');

        // 如果配置了专门的健康检查路径，使用它
        if (_config.CustomFields.TryGetValue("HealthCheckPath", out var healthPath))
        {
            pingUrl = $"{pingUrl}/{healthPath.TrimStart('/')}";
        }

        try
        {
            var payload = new { eventType = "ping", timestamp = DateTime.UtcNow.ToString("o") };
            var response = await _http.PostAsJsonAsync(pingUrl, payload);

            // 2xx 或 405 (Method Not Allowed) 都说明端点存在
            return response.IsSuccessStatusCode ||
                   response.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }

    public Task<List<BugTrackerProject>> GetProjectsAsync()
    {
        // 自定义 webhook 通常不支持项目列表查询
        // 如果配置了项目列表端点，尝试获取
        if (_config.CustomFields.TryGetValue("ProjectsEndpoint", out var projectsEndpoint))
        {
            return FetchProjectsFromEndpoint(projectsEndpoint);
        }

        // 返回配置中指定的单个项目
        var projects = new List<BugTrackerProject>();
        if (!string.IsNullOrEmpty(_config.ProjectKey))
        {
            projects.Add(new BugTrackerProject
            {
                Id = _config.ProjectId,
                Key = _config.ProjectKey,
                Name = _config.CustomFields.GetValueOrDefault("ProjectName", _config.ProjectKey)
            });
        }

        return Task.FromResult(projects);
    }

    private async Task<List<BugTrackerProject>> FetchProjectsFromEndpoint(string endpoint)
    {
        try
        {
            var url = endpoint.StartsWith("http")
                ? endpoint
                : $"{_config.BaseUrl.TrimEnd('/')}/{endpoint.TrimStart('/')}";

            var response = await _http.GetAsync(url);
            if (!response.IsSuccessStatusCode)
                return new List<BugTrackerProject>();

            var body = await response.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(body);

            var projects = new List<BugTrackerProject>();

            // 尝试解析常见的响应格式
            JsonElement root = doc.RootElement;

            // 如果根是数组
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    projects.Add(ParseProjectFromJson(item));
                }
            }
            // 如果根是对象且包含 data/items/projects 字段
            else if (root.ValueKind == JsonValueKind.Object)
            {
                JsonElement arrayElement = default;
                if (root.TryGetProperty("data", out arrayElement) ||
                    root.TryGetProperty("items", out arrayElement) ||
                    root.TryGetProperty("projects", out arrayElement))
                {
                    if (arrayElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arrayElement.EnumerateArray())
                        {
                            projects.Add(ParseProjectFromJson(item));
                        }
                    }
                }
            }

            return projects;
        }
        catch
        {
            return new List<BugTrackerProject>();
        }
    }

    private static BugTrackerProject ParseProjectFromJson(JsonElement element)
    {
        return new BugTrackerProject
        {
            Id = GetStringProperty(element, "id", "Id", "ID"),
            Key = GetStringProperty(element, "key", "Key", "code", "slug"),
            Name = GetStringProperty(element, "name", "Name", "title", "label")
        };
    }

    private static string GetStringProperty(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var prop))
            {
                return prop.ValueKind == JsonValueKind.Number
                    ? prop.GetRawText()
                    : prop.GetString() ?? "";
            }
        }
        return "";
    }

    private static (string ticketId, string ticketUrl) TryParseResponse(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
            return (Guid.NewGuid().ToString("N")[..8], "");

        try
        {
            var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;

            // 尝试常见的字段名
            string ticketId = GetStringProperty(root, "id", "ticketId", "ticket_id", "issueId", "issue_id", "key", "number");
            string ticketUrl = GetStringProperty(root, "url", "ticketUrl", "ticket_url", "html_url", "web_url", "link");

            if (string.IsNullOrEmpty(ticketId))
                ticketId = Guid.NewGuid().ToString("N")[..8];

            return (ticketId, ticketUrl);
        }
        catch (JsonException)
        {
            return (Guid.NewGuid().ToString("N")[..8], "");
        }
    }

    private static string TruncateError(string error, int maxLength = 500)
    {
        if (string.IsNullOrEmpty(error)) return "";
        return error.Length <= maxLength ? error : error[..maxLength] + "... (truncated)";
    }

    #region Payload Models

    private class CustomWebhookPayload
    {
        public string EventType { get; set; } = "";
        public string Timestamp { get; set; } = "";
        public CustomWebhookTicket Ticket { get; set; } = new();
        public Dictionary<string, string> Metadata { get; set; } = new();
    }

    private class CustomWebhookTicket
    {
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string Severity { get; set; } = "";
        public List<string> Labels { get; set; } = new();
        public List<string> AffectedUrls { get; set; } = new();
        public string VulnerabilityName { get; set; } = "";
        public string CweId { get; set; } = "";
        public List<string> CveIds { get; set; } = new();
        public string Recommendation { get; set; } = "";
        public string ScanId { get; set; } = "";
        public string TargetAddress { get; set; } = "";
        public string DetectedAt { get; set; } = "";
        public int VulnCount { get; set; }
    }

    #endregion
}

#endregion