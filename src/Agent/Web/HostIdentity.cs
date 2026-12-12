using System.Text.Json;
using Core.Services;

namespace Agent.Web;

/// <summary>一个用户每天的硬上限；0 表示不限（默认行为不变）。</summary>
/// <param name="DailyRequests">每天最多多少次 /v1/chat。</param>
/// <param name="DailyTokens">每天最多多少 token（输入+输出）。</param>
public sealed record UserQuota(int DailyRequests, long DailyTokens)
{
    public static UserQuota Unlimited { get; } = new(0, 0);

    public UserQuota Normalized() => new(Math.Max(0, DailyRequests), Math.Max(0, DailyTokens));
}

/// <summary>
/// 身份文件里的一条用户记录。Token 与模型凭据只存在宿主侧，绝不能出现在任何接口返回值里。
/// </summary>
public sealed record IdentityUser(string Name, string Token, UserQuota? Quota = null,
    ModelCredential? Credential = null);

/// <summary>
/// Web 宿主的身份表（2026-11-26）。
///
/// <para><b>为什么要它</b>：以前只有一个共享 token，所有请求都算"同一个人"，
/// 于是既回答不了"谁在烧钱"，也没法按人限流。这里做最小闭环：
/// 每个同事一个 token，鉴权时换成用户名，后面的配额与监控都按这个名字记账。</para>
///
/// <para><b>它不是权限边界</b>：token 只用于区分记账主体；配置/凭据仍进程级共享，
/// 也别把宿主直接暴露到公网。</para>
///
/// <para><b>兼容</b>：不给身份文件就走老路 —— 单个 --token（或无 token 的本机调试），
/// 所有请求记为 <see cref="SharedUser"/>，配额默认不限。</para>
/// </summary>
public sealed class HostIdentity
{
    public const string SharedUser = "shared";

    private readonly Dictionary<string, string> _tokenToUser;   // token → 用户名（Ordinal，口令大小写敏感）
    private readonly Dictionary<string, UserQuota> _quotas;     // 用户名 → 配额（OrdinalIgnoreCase）
    private readonly Dictionary<string, ModelCredential> _credentials; // 用户名 → 个人模型凭据

    public UserQuota DefaultQuota { get; }

    /// <summary>是否配置了个人身份；false ＝ 老的单 token / 无 token 模式。</summary>
    public bool HasUsers => _tokenToUser.Count > 0;

    /// <summary>配了个人模型凭据的人数（只给计数，凭据本身不外泄）。</summary>
    public int CredentialUsers => _credentials.Count;

    public IReadOnlyList<string> UserNames => _quotas.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    public HostIdentity(IEnumerable<IdentityUser>? users = null, UserQuota? defaultQuota = null)
    {
        DefaultQuota = (defaultQuota ?? UserQuota.Unlimited).Normalized();
        _tokenToUser = new Dictionary<string, string>(StringComparer.Ordinal);
        _quotas = new Dictionary<string, UserQuota>(StringComparer.OrdinalIgnoreCase);
        _credentials = new Dictionary<string, ModelCredential>(StringComparer.OrdinalIgnoreCase);

        foreach (var u in users ?? [])
        {
            var name = u.Name?.Trim();
            var token = u.Token?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("身份文件里有用户缺少 name。");
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException($"用户 [{name}] 缺少 token。");
            if (_tokenToUser.ContainsKey(token))
                throw new InvalidOperationException($"身份文件里 token 重复（可能属于两个用户），请检查 [{name}]。");
            if (_quotas.ContainsKey(name))
                throw new InvalidOperationException($"身份文件里用户名重复：[{name}]。");

            _tokenToUser[token] = name;
            _quotas[name] = (u.Quota ?? DefaultQuota).Normalized();
            if (u.Credential is { HasAny: true }) _credentials[name] = u.Credential;
        }
    }

    /// <summary>无个人身份的老模式（保留共享用户这个记账名字）。</summary>
    public static HostIdentity Empty(UserQuota? defaultQuota = null) => new(null, defaultQuota);

    /// <summary>从 JSON 文件读身份表。文件不存在/格式错都直接抛，带明确路径，别静默退化成"没身份"。</summary>
    /// <example>
    /// {
    ///   "default": { "dailyRequests": 100, "dailyTokens": 200000 },
    ///   "users": [
    ///     { "name": "alice", "token": "个人口令", "dailyRequests": 50,
    ///       "apiKey": "各人自己的模型 Key", "model": "可选：只覆盖模型名" }
    ///   ]
    /// }
    /// </example>
    public static HostIdentity Load(string path, UserQuota? defaultQuota = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("身份文件路径不能为空。", nameof(path));

        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
            throw new FileNotFoundException($"身份文件不存在：{full}", full);

        var dto = JsonSerializer.Deserialize<IdentityFile>(File.ReadAllText(full), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidOperationException($"身份文件是空的：{full}");

        var fallback = dto.Default is null
            ? defaultQuota ?? UserQuota.Unlimited
            : new UserQuota(dto.Default.DailyRequests, dto.Default.DailyTokens);

        var users = (dto.Users ?? []).Select(u =>
        {
            var name = u.Name?.Trim() ?? "";
            var apiKey = u.ApiKey?.Trim();
            var endpoint = u.Endpoint?.Trim();
            var model = u.Model?.Trim();
            if (!string.IsNullOrWhiteSpace(endpoint)
                && !(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                     && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
                throw new InvalidOperationException($"用户 [{name}] 的 endpoint 不是合法的 http(s) 绝对地址：{endpoint}");

            return new IdentityUser(
                name,
                u.Token ?? "",
                u.DailyRequests is null && u.DailyTokens is null
                    ? null
                    : new UserQuota(u.DailyRequests ?? fallback.DailyRequests,
                                    u.DailyTokens ?? fallback.DailyTokens),
                string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(model)
                    ? null
                    : new ModelCredential(apiKey, endpoint, model));
        });

        return new HostIdentity(users, fallback);
    }

    /// <summary>token → 用户名。老模式下任何 token 都算共享用户（token 校验由中间件单独做）。</summary>
    public bool TryResolve(string? token, out string user)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            user = SharedUser;
            return !HasUsers;
        }

        if (!HasUsers)
        {
            user = SharedUser;
            return true;
        }

        if (_tokenToUser.TryGetValue(token.Trim(), out user!))
            return true;

        user = "";
        return false;
    }

    /// <summary>取某人的配额；未单独配置就用默认值。</summary>
    public UserQuota QuotaFor(string user)
        => _quotas.TryGetValue(user ?? "", out var q) ? q : DefaultQuota;

    /// <summary>取某人的模型凭据；没配返回 null（继续用共享配置）。</summary>
    public ModelCredential? CredentialFor(string user)
        => _credentials.TryGetValue(user ?? "", out var c) ? c : null;

    private sealed class IdentityFile
    {
        public QuotaDto? Default { get; set; }
        public List<IdentityUserDto>? Users { get; set; }
    }

    private sealed class QuotaDto
    {
        public int DailyRequests { get; set; }
        public long DailyTokens { get; set; }
    }

    private sealed class IdentityUserDto
    {
        public string? Name { get; set; }
        public string? Token { get; set; }
        public int? DailyRequests { get; set; }
        public long? DailyTokens { get; set; }
        public string? ApiKey { get; set; }
        public string? Endpoint { get; set; }
        public string? Model { get; set; }
    }
}
