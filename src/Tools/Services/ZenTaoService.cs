using Core.Interfaces;
using Core.Models;
using Newtonsoft.Json;
using Core.Services;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Tools.Services;

// 辅助响应类
public class ZenDaoProductsResponse : BindableBase
{
    private int _total;
    public int Total
    {
        get => _total;
        set => SetProperty(ref _total, value);
    }

    private List<ZenDaoProduct> _products = new();
    public List<ZenDaoProduct> Products
    {
        get => _products;
        set => SetProperty(ref _products, value);
    }
}

public class ZenDaoStoriesResponse : BindableBase
{
    private int _page;
    [JsonProperty("page")]
    public int Page
    {
        get => _page;
        set => SetProperty(ref _page, value);
    }
    private int _total;
    [JsonProperty("total")]
    public int Total
    {
        get => _total;
        set => SetProperty(ref _total, value);
    }
    private int _limit;
    public int Limit
    {
        get => _limit;
        set => SetProperty(ref _limit, value);
    }

    private List<ZenDaoStory> _stories = new();
    [JsonProperty("stories")] // 必须匹配 JSON 键名
    public List<ZenDaoStory> Stories
    {
        get => _stories;
        set => SetProperty(ref _stories, value);
    }
}

public class ZenDaoBugsResponse : BindableBase
{
    private int _page;
    public int Page
    {
        get => _page;
        set => SetProperty(ref _page, value);
    }
    private int _total;
    public int Total
    {
        get => _total;
        set => SetProperty(ref _total, value);
    }
    private int _limit;
    public int Limit
    {
        get => _limit;
        set => SetProperty(ref _limit, value);
    }

    private List<ZenDaoBug> _bugs = new();
    public List<ZenDaoBug> Bugs
    {
        get => _bugs;
        set => SetProperty(ref _bugs, value);
    }
}

public class ZenDaoUsersResponse : BindableBase
{
    private int _page;
    public int Page
    {
        get => _page;
        set => SetProperty(ref _page, value);
    }
    private int _total;
    public int Total
    {
        get => _total;
        set => SetProperty(ref _total, value);
    }
    private int _limit;
    public int Limit
    {
        get => _limit;
        set => SetProperty(ref _limit, value);
    }

    private List<ZenDaoUser> _users = new();
    public List<ZenDaoUser> Users
    {
        get => _users;
        set => SetProperty(ref _users, value);
    }
}

public class ZenTaoService : IZenTaoService
{
    private readonly HttpClient _client;

    private string _token;

    private ZenDaoUser _currentUser;

    private string _baseUrl;

    // _token 对应的服务器地址；配置页“测试连接”后取产品要沿用这次会话，不能退回旧凭据
    private string _authBaseUrl;

    private readonly IStorageService _storageService;

    // 线程锁：防止高并发请求时，由于 Token 失效导致同时触发多次登录请求
    private readonly SemaphoreSlim _authLock = new(1, 1);

    public ZenTaoService(IStorageService storage)
    {
        _storageService = storage;

        _client = new HttpClient();
    }

    private const int PageSize = 100;
    private const int MaxPages = 100;

    public string CurrentToken => _token;

    public ZenDaoUser CurrentUser => _currentUser;

    private string GetBaseUrl()
        => NormalizeBaseUrl(_storageService.ConfigModel.ZenTaoConfig?.BaseUrl);

    /// <summary>
    /// 允许只填站点地址（http://host:81 或 http://host:81/zentao），自动补全 REST 前缀，
    /// 避免因少写 /api.php/v1 得到 404。
    /// </summary>
    public static string NormalizeBaseUrl(string raw)
    {
        var url = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (url.Length == 0) return url;
        if (!url.EndsWith("/api.php/v1", StringComparison.OrdinalIgnoreCase))
            url += "/api.php/v1";
        return url;
    }

    private static string BuildPagedUrl(string url, int page)
        => $"{url}{(url.Contains('?') ? "&" : "?")}page={page}&limit={PageSize}";

    /// <summary>按 page/limit 拉取全部数据，避免禅道默认分页导致列表不全。</summary>
    private async Task<List<T>> GetPagedAsync<T>(
        string url,
        Func<string, (List<T> Items, int Total)> parse,
        Func<T, string> keyOf,
        string scope)
    {
        var all = new List<T>();
        var seen = new HashSet<string>();

        for (var page = 1; page <= MaxPages; page++)
        {
            string json;
            try
            {
                var response = await _client.GetAsync(BuildPagedUrl(url, page));
                if (!response.IsSuccessStatusCode)
                {
                    LogService.Instance.AddLog("ZenTao", $"{scope}失败: {response.StatusCode}（第 {page} 页）", "error");
                    break;
                }
                json = await response.Content.ReadAsStringAsync();
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ZenTao", $"{scope}异常: {ex.Message}", "error");
                break;
            }

            (List<T> Items, int Total) pageData;
            try
            {
                pageData = parse(json);
            }
            catch (Exception ex)
            {
                LogService.Instance.AddLog("ZenTao", $"{scope}解析异常: {ex.Message}", "error");
                break;
            }

            var batch = pageData.Items ?? new List<T>();
            if (batch.Count == 0) break;

            var added = 0;
            foreach (var item in batch)
            {
                if (seen.Add(keyOf(item)))
                {
                    all.Add(item);
                    added++;
                }
            }

            if (added == 0) break;                              // 服务端忽略 page 参数时防止死循环
            if (pageData.Total > 0 && all.Count >= pageData.Total) break;
            if (batch.Count < PageSize) break;
        }

        if (all.Count == 0)
            LogService.Instance.AddLog("ZenTao", $"{scope}：未获取到数据", "warning");

        return all;
    }

    /// 【核心鉴权保障】在所有 CRUD 请求前调用此方法
    private async Task<bool> EnsureAuthenticatedAsync(string baseUrlOverride = null)
    {
        _baseUrl = string.IsNullOrWhiteSpace(baseUrlOverride) ? GetBaseUrl() : NormalizeBaseUrl(baseUrlOverride);
        var config = _storageService.ConfigModel.ZenTaoConfig;
        if (config == null) return false;

        // 使用异步锁确保线程安全
        await _authLock.WaitAsync();
        try
        {
            // 1. 如果本地有已存的 Token，优先验证其有效性
            if (!string.IsNullOrEmpty(config.Token))
            {
                SetTokenHeader(config.Token);
                if (await ValidateTokenAsync())
                {
                    _token = config.Token;
                    _authBaseUrl = _baseUrl;

                    // 旧配置里没有用户信息时补一次，后续新建需求/缺陷才有“指派给”
                    if (_currentUser != null &&
                        (config.ZenDaoUser == null ||
                         !string.Equals(config.ZenDaoUser.Account, _currentUser.Account, StringComparison.Ordinal)))
                    {
                        config.ZenDaoUser = _currentUser;
                        _storageService.SaveAppConfig("禅道");
                    }
                    return true; // Token 有效，直接返回继续执行业务
                }
            }

            // 2. 本地没有 Token，或者已存的 Token 校验失效：尝试使用保存在本地的密码进行“自动登录”
            if (string.IsNullOrEmpty(config.Account) || string.IsNullOrEmpty(config.Password))
            {
                LogService.Instance.AddLog("ZenTao", "未配置用户名或密码，无法自动登录", "warning");
                return false;
            }

            LogService.Instance.AddLog("ZenTao", "Token 无效或已过期，正在尝试重新自动登录...", "info");
            return await LoginInternalAsync(config.Account, config.Password);
        }
        finally
        {
            _authLock.Release();
        }
    }


    /// 轻量级请求测试，验证 Token 是否过期或无效；顺带取回当前用户信息
    private async Task<bool> ValidateTokenAsync()
    {
        var user = await FetchCurrentUserAsync(null);
        if (user == null) return false;

        _currentUser = user;
        return true;
    }

    /// GET /user 返回 {"profile":{account,realname,...}}；失败时返回 null
    private async Task<ZenDaoUser> FetchCurrentUserAsync(string fallbackAccount)
    {
        try
        {
            var response = await _client.GetAsync($"{_baseUrl}/user");
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync();
            var root = Newtonsoft.Json.Linq.JObject.Parse(json);
            var profile = root["profile"] as Newtonsoft.Json.Linq.JObject ?? root;

            var account = profile.Value<string>("account");
            if (string.IsNullOrWhiteSpace(account)) account = fallbackAccount;
            if (string.IsNullOrWhiteSpace(account)) return null;

            return new ZenDaoUser
            {
                Id = profile.Value<int?>("id") ?? 0,
                Account = account,
                Realname = profile.Value<string>("realname") ?? account,
                Avatar = profile.Value<string>("avatar") ?? string.Empty
            };
        }
        catch
        {
            return null; // 用户信息拿不到不影响登录本身
        }
    }


    /// 手动登录接口（供配置页面“测试连接”时使用）
    /// baseUrl 用于测试尚未保存的服务器地址；不传则使用已保存配置
    public async Task<bool> LoginAsync(string account, string password, string baseUrl = null)
    {
        await _authLock.WaitAsync();
        try
        {
            _baseUrl = string.IsNullOrWhiteSpace(baseUrl) ? GetBaseUrl() : NormalizeBaseUrl(baseUrl);
            // 测试连接可能随后被“取消”，Token 只放内存，保存配置时才落盘
            return await LoginInternalAsync(account, password, persistToken: false);
        }
        finally
        {
            _authLock.Release();
        }
    }


    public string LastLoginError { get; private set; }

    // 密码错误次数过多时禅道会锁账号；期间不再自动重试，避免把剩余尝试次数打光
    private DateTime _loginBlockedUntil;

    /// 内部登录实现逻辑
    private async Task<bool> LoginInternalAsync(string account, string password, bool persistToken = true)
    {
        LastLoginError = null;

        if (DateTime.Now < _loginBlockedUntil)
        {
            var mins = Math.Max(1, (int)Math.Ceiling((_loginBlockedUntil - DateTime.Now).TotalMinutes));
            LastLoginError = $"禅道暂时锁定登录（密码错误次数过多），请约 {mins} 分钟后再试。";
            return false;
        }

        var loginUrl = $"{_baseUrl}/tokens";
        var payload = new { account = account, password = password };
        var content = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json");

        try
        {
            var response = await _client.PostAsync(loginUrl, content);
            var json = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                dynamic result = JsonConvert.DeserializeObject(json);
                if (result != null && result.token != null)
                {
                    string newToken = result.token;
                    _token = newToken;
                    _authBaseUrl = _baseUrl;

                    // 1. 设置 HttpClient Header
                    SetTokenHeader(newToken);

                    // 2. 取当前用户，供“创建人/指派给/评审人”使用
                    _currentUser = await FetchCurrentUserAsync(account)
                        ?? new ZenDaoUser { Account = account, Realname = account };

                    // 3. 只有自动登录才落盘；配置页“测试连接”可能被取消，不能污染已保存的凭据
                    if (persistToken && _storageService.ConfigModel.ZenTaoConfig != null)
                    {
                        _storageService.ConfigModel.ZenTaoConfig.Token = newToken;
                        _storageService.ConfigModel.ZenTaoConfig.ZenDaoUser = _currentUser;
                        _storageService.SaveAppConfig("禅道"); // 写入物理本地 JSON 文件
                    }
                    return true;
                }
            }

            LastLoginError = ExtractError(json)
                ?? (response.StatusCode == HttpStatusCode.NotFound
                    ? $"接口不存在（404），请检查地址是否为 http://主机:端口/zentao/api.php/v1"
                    : $"登录失败（{response.StatusCode}）");

            if (LastLoginError.Contains("尝试次数太多") || LastLoginError.Contains("解锁"))
                _loginBlockedUntil = DateTime.Now.AddMinutes(ParseLockMinutes(LastLoginError) ?? 10);
            else if (LastLoginError.Contains("尝试机会"))
                _loginBlockedUntil = DateTime.Now.AddMinutes(1);

            LogService.Instance.AddLog("ZenTao", $"登录失败: {response.StatusCode}, 返回: {json}", "error");
        }
        catch (Exception ex)
        {
            LastLoginError = $"无法连接服务器（{ex.Message}）";
            LogService.Instance.AddLog("ZenTao", $"登录网络异常: {ex.Message}", "error");
        }
        return false;
    }

    private static string StripHtmlTags(string html)
        => Regex.Replace(html ?? string.Empty, "<[^>]+>", string.Empty).Trim();

    /// 服务端锁定提示形如“或%s分钟后重试”，按它给出的时长退避，避免写死后与服务器策略不一致
    private static int? ParseLockMinutes(string message)
    {
        var match = Regex.Match(message ?? string.Empty, @"(\d+)\s*分钟");
        return match.Success && int.TryParse(match.Groups[1].Value, out var minutes) ? minutes : null;
    }

    /// 从 {"error":"文本"} 或 {"error":{...}} 中取出可读错误
    private static string ExtractError(string json)
    {
        try
        {
            var obj = Newtonsoft.Json.Linq.JObject.Parse(json);
            var token = obj["error"];
            if (token == null) return null;
            if (token.Type == Newtonsoft.Json.Linq.JTokenType.String)
                return token.ToString();
            if (token is Newtonsoft.Json.Linq.JObject errorObj)
                return string.Join("；", errorObj.Properties()
                    .Select(p => p.Value?.ToString())
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        catch
        {
            // 非 JSON 响应（如 Apache 404 HTML）交给调用方兜底
        }
        return null;
    }

    private void SetTokenHeader(string token)
    {
        // 禅道 REST v1 认的是自定义头「Token: <token>」，Authorization: Token xxx 会返回 401
        _client.DefaultRequestHeaders.Authorization = null;
        _client.DefaultRequestHeaders.Remove("Token");
        if (!string.IsNullOrEmpty(token))
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Token", token);
    }


    /// 获取产品列表 Products
    /// baseUrl 用于测试尚未保存的服务器地址；不传则使用已保存配置
    public async Task<List<ZenDaoProduct>> GetProductsAsync(string baseUrl = null)
    {
        var targetUrl = string.IsNullOrWhiteSpace(baseUrl) ? GetBaseUrl() : NormalizeBaseUrl(baseUrl);

        // 配置页“测试连接”刚用新地址登录过：沿用这次会话，不能退回已保存的旧地址或旧凭据
        var canReuseTestSession = !string.IsNullOrEmpty(_token) &&
                                  !string.IsNullOrEmpty(_authBaseUrl) &&
                                  string.Equals(targetUrl, _authBaseUrl, StringComparison.OrdinalIgnoreCase);

        if (canReuseTestSession)
        {
            _baseUrl = targetUrl;
            SetTokenHeader(_token);
        }
        else if (!await EnsureAuthenticatedAsync(baseUrl))
        {
            LogService.Instance.AddLog("ZenTao", "鉴权失败，无法加载产品列表", "warning");
            return new List<ZenDaoProduct>();
        }

        return await GetPagedAsync(
            $"{_baseUrl}/products",
            json =>
            {
                var result = JsonConvert.DeserializeObject<ZenDaoProductsResponse>(json);
                return (result?.Products ?? new List<ZenDaoProduct>(), result?.Total ?? 0);
            },
            p => p.Id.ToString(),
            "加载产品列表");
    }

    /// 评审人取禅道产品上配置的 reviewer（逗号分隔的账号）；产品接口读不到时按未配置处理
    private async Task<string[]> ResolveReviewersAsync(int productId)
    {
        var product = await FetchProductAsync(productId);
        return (product?.Reviewer ?? string.Empty)
            .Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(account => account.Trim())
            .Where(account => account.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<ZenDaoProduct> FetchProductAsync(int productId)
    {
        try
        {
            var response = await _client.GetAsync($"{_baseUrl.TrimEnd('/')}/products/{productId}");
            if (!response.IsSuccessStatusCode)
            {
                LogService.Instance.AddLog("ZenTao", $"读取产品 #{productId} 配置失败: {response.StatusCode}", "warning");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync();
            return JsonConvert.DeserializeObject<ZenDaoProduct>(json);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ZenTao", $"读取产品 #{productId} 配置异常: {ex.Message}", "warning");
            return null;
        }
    }

    // 从禅道获取需求列表 Stories
    public async Task<List<ZenDaoStory>> GetStoriesAsync(int productId)
    {
        if (!await EnsureAuthenticatedAsync())
        {
            LogService.Instance.AddLog("ZenTao", "鉴权失败，无法加载需求列表", "warning");
            return new List<ZenDaoStory>();
        }

        var settings = new JsonSerializerSettings
        {
            // 处理时区（禅道返回的 Z 表示 UTC，转换后会变为本地时间）
            DateTimeZoneHandling = DateTimeZoneHandling.Local,
            // 忽略解析过程中的错误（可选，防止单个字段日期非法导致整个列表失败）
            Error = (sender, args) => { args.ErrorContext.Handled = true; }
        };

        return await GetPagedAsync(
            $"{_baseUrl}/products/{productId}/stories",
            json =>
            {
                var result = JsonConvert.DeserializeObject<ZenDaoStoriesResponse>(json, settings);
                return (result?.Stories ?? new List<ZenDaoStory>(), result?.Total ?? 0);
            },
            s => s.Id.ToString(),
            "加载需求列表");
    }


    // 从禅道获取需求 Story
    public async Task<ZenDaoStory> GetStoryAsync(int storyId)
    {
        if (!await EnsureAuthenticatedAsync())
        {
            LogService.Instance.AddLog("ZenTao", "鉴权失败，无法加载产品列表", "warning");
            return new ZenDaoStory();
        }

        try
        {
            var url = $"{_baseUrl}/stories/{storyId}";
            var response = await _client.GetAsync(url);
            var settings = new JsonSerializerSettings
            {
                // 处理时区（禅道返回的 Z 表示 UTC，转换后会变为本地时间）
                DateTimeZoneHandling = DateTimeZoneHandling.Local,
                // 忽略解析过程中的错误（可选，防止单个字段日期非法导致整个列表失败）
                Error = (sender, args) => { args.ErrorContext.Handled = true; }
            };

            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync();
                var result = JsonConvert.DeserializeObject<ZenDaoStory>(json, settings);
                return result;
            }
            return new ZenDaoStory();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ZenTao", $"获取需求详情异常: {ex.Message}", "error");
        }
        return new ZenDaoStory();
    }


    // 获取 Bug 列表
    public async Task<List<ZenDaoBug>> GetBugsAsync(int productId)
    {
        if (!await EnsureAuthenticatedAsync())
        {
            LogService.Instance.AddLog("ZenTao", "鉴权失败，无法加载Bug列表", "warning");
            return new List<ZenDaoBug>();
        }

        return await GetPagedAsync(
            $"{_baseUrl}/products/{productId}/bugs",
            json =>
            {
                var result = JsonConvert.DeserializeObject<ZenDaoBugsResponse>(json);
                return (result?.Bugs ?? new List<ZenDaoBug>(), result?.Total ?? 0);
            },
            b => b.Id.ToString(),
            "加载Bug列表");
    }

    // 获取用户列表
    public async Task<List<ZenDaoUser>> GetUsersAsync()
    {
        if (!await EnsureAuthenticatedAsync())
        {
            LogService.Instance.AddLog("ZenTao", "鉴权失败，无法加载用户列表", "warning");
            return new List<ZenDaoUser>();
        }

        return await GetPagedAsync(
            $"{_baseUrl}/users",
            json =>
            {
                var result = JsonConvert.DeserializeObject<ZenDaoUsersResponse>(json);
                return (result?.Users ?? new List<ZenDaoUser>(), result?.Total ?? 0);
            },
            // /users 只返回 account/realname，没有 id；按 account 去重，否则所有人都会因 id=0 被丢掉
            u => string.IsNullOrWhiteSpace(u.Account) ? (u.Realname ?? string.Empty) : u.Account,
            "加载用户列表");
    }

    // 导出 需求 到禅道
    public async Task<string> CreateStoryAsync(int productId, ZenDaoStory zenDaoStory)
    {
        if (zenDaoStory == null || string.IsNullOrWhiteSpace(zenDaoStory.Title))
            return "导入失败：需求标题为空，请先填写需求名称。";

        // 禅道 v1 把 spec 列为必填，空白描述会被服务端拒绝
        if (string.IsNullOrWhiteSpace(StripHtmlTags(zenDaoStory.Spec)))
            return "导入失败：需求描述不能为空（禅道要求 Spec 必填）。";

        // CRUD 前置校验
        if (!await EnsureAuthenticatedAsync())
        {
            return "导入失败：无法通过禅道身份校验。请检查配置页密码。";
        }

        var targetProduct = productId > 0 ? productId : zenDaoStory.Product;
        if (targetProduct <= 0)
            return "导入失败：未指定所属产品，请先在禅道配置中选择产品。";

        try
        {
            var reviewers = await ResolveReviewersAsync(targetProduct);
            // 有评审人时禅道会进入“评审中”；产品未配置评审人则按“激活”创建，不再默认用登录账号充当评审人
            var status = reviewers.Length > 0 ? "reviewing" : "active";
            LogService.Instance.AddLog("ZenTao", reviewers.Length > 0
                ? $"需求评审人（产品配置）: {string.Join(",", reviewers)}"
                : "产品未配置评审人，需求将以“激活”状态创建", "info");

            // 创建需求的路由是 /products/{productId}/stories，/stories 会报 "Need product id."
            var url = $"{_baseUrl.TrimEnd('/')}/products/{targetProduct}/stories?status={status}";

            var storyList = await GetStoriesAsync(targetProduct);

            // 检查列表中是否存在同名 Title，避免重复导入
            if (storyList != null && storyList.Any())
            {
                var existingStory = storyList.FirstOrDefault(x =>
                    x.Title != null &&
                    x.Title.Trim().Equals(zenDaoStory.Title.Trim(), StringComparison.OrdinalIgnoreCase));

                if (existingStory != null)
                {
                    LogService.Instance.AddLog("ZenTaoService", $"跳过创建：禅道中已存在同名 Story: [ID:{existingStory.Id}，Title:{zenDaoStory.Title}]", "warning");
                    return "story 已存在";
                }
            }

            // 禅道要求 title/spec/pri/category 必填；pri 为 0 时用默认优先级 3
            var requestBody = new
            {
                title = zenDaoStory.Title.Trim(),
                product = targetProduct,
                spec = zenDaoStory.Spec,
                verify = zenDaoStory.Verify,
                pri = zenDaoStory.Pri > 0 ? zenDaoStory.Pri : 3,
                category = zenDaoStory.Category,
                status,
                reviewer = reviewers.Length > 0 ? reviewers : null
            };

            // 配置序列化使用 camelCase (小写开头)
            var settings = new JsonSerializerSettings
            {
                ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),

                NullValueHandling = NullValueHandling.Ignore,
                // 创建已经成功，不能因为响应里某个未知字段解析失败就误报“导入异常”
                Error = (sender, args) => { args.ErrorContext.Handled = true; }
            };

            var payloadJson = JsonConvert.SerializeObject(requestBody, settings);

            var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

            // 发送请求
            var response = await _client.PostAsync(url, content);
            var responseJson = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var result = JsonConvert.DeserializeObject<ZenDaoStory>(responseJson, settings);
                LogService.Instance.AddLog("ZenTaoService", $"Story 创建成功，ID: {result?.Id}", "success");
                return "导入成功";
            }
            else
            {
                string errorDetail = ParseZenTaoError(responseJson);
                LogService.Instance.AddLog("ZenTao", $"创建需求失败: {errorDetail}", "error");
                return $"导入失败: {errorDetail}";
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ZenTaoService", $"网络异常: {ex.Message}", "error");
            return "导入异常";
        }
    }

    // 导出 Bug 到禅道
    public async Task<string> CreateBugAsync(int productId, TestBug bug)
    {
        if (bug == null || string.IsNullOrWhiteSpace(bug.Name))
            return "导入失败：Bug 标题为空，请先填写 Bug 名称。";

        if (productId <= 0)
            return "导入失败：未指定所属产品，请先在禅道配置中选择产品。";

        // CRUD 前置校验
        if (!await EnsureAuthenticatedAsync())
        {
            return "导入失败：无法通过禅道身份校验。请检查配置页密码。";
        }
        try
        {
            _baseUrl = GetBaseUrl();
            var url = $"{_baseUrl.TrimEnd('/')}/products/{productId}/bugs";


            var buglist = await GetBugsAsync(productId);

            // 2. 正确的判断逻辑：检查列表中是否存在同名 Title
            if (buglist != null && buglist.Any())
            {
                // 修正：x 是 ZenDaoBug 对象，比较其 Title 属性
                var existingBug = buglist.FirstOrDefault(x =>
                    x.Title != null &&
                    x.Title.Trim().Equals(bug.Name.Trim(), StringComparison.OrdinalIgnoreCase));

                if (existingBug != null)
                {
                    LogService.Instance.AddLog("ZenTaoService", $"跳过创建：禅道中已存在同名 Bug: [ID:{existingBug.Id}，Title:{bug.Name}]", "warning");
                    return "bug 已存在";
                }
            }

            // 构建符合禅道 API 要求的匿名对象
            var requestBody = new
            {
                title = bug.Name,
                severity = 3, // 对应禅道：1致命, 2严重, 3一般
                pri = bug.Priority == 0 ? 3 : bug.Priority, // 优先级不能为0
                steps = bug.StepsToReproduce,
                type = "codeerror",
                openedBuild = new[] { "trunk" },
                // 本地 Bug 已指派时一并带过去；为空则不下发，避免把禅道上的默认指派人清空
                assignedTo = string.IsNullOrWhiteSpace(bug.AssignedTo?.Account) ? null : bug.AssignedTo.Account.Trim()
            };

            // 配置序列化使用 camelCase (小写开头)
            var settings = new JsonSerializerSettings
            {
                ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),

                NullValueHandling = NullValueHandling.Ignore
            };

            var payloadJson = JsonConvert.SerializeObject(requestBody, settings);

            var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

            // 发送请求
            var response = await _client.PostAsync(url, content);
            var responseJson = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                var result = JsonConvert.DeserializeObject<ZenDaoBug>(responseJson);
                LogService.Instance.AddLog("ZenTaoService", $"Bug 已成功创建，ID: {result?.Id}", "success");
                return "导入成功";
            }
            else
            {
                // 禅道会返回具体字段错误，原样带出来便于定位
                string errorDetail = ParseZenTaoError(responseJson);
                LogService.Instance.AddLog("ZenTaoService", $"创建 Bug 失败: {response.StatusCode}, 原因: {errorDetail}", "error");
                return $"导入失败: {errorDetail}";
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("ZenTaoService", $"网络异常: {ex.Message}", "error");
            return "导入异常";
        }
    }

    private string ParseZenTaoError(string json)
    {
        try
        {
            // 禅道的错误结构通常是 {"error": {"字段名": "错误消息", "另一个字段": "..."}}
            var errorObj = JsonConvert.DeserializeObject<dynamic>(json);
            if (errorObj?.error != null)
            {
                var errors = new List<string>();
                // 遍历 error 对象下的所有属性
                foreach (var err in errorObj.error)
                {
                    // err.Value 是具体的错误文字，如“『评审人』不能为空。”
                    errors.Add(err.Value.ToString());
                }
                return string.Join(" | ", errors);
            }
        }
        catch { }
        return "未知错误：" + json;
    }

}
