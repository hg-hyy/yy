
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Interfaces;
using Core.Models;
using Core.Services;

namespace Tools.Services;




/// <summary>
/// AWVS REST API 客户端实现。
/// API 文档: https://www.acunetix.com/resources/documentation/
/// 所有接口通过 X-Auth 头传递 API Key 认证。
/// </summary>
public sealed class AwvsApiService : IAwvsApiService, IDisposable
{
    private HttpClient? _http;
    private bool _connected;

    public bool IsConnected => _connected;
    public event Action<AwvsScanTask>? OnScanProgressUpdated;

    // ═══════════════════════════════════════════════════════════════
    //  连接
    // ═══════════════════════════════════════════════════════════════

    public async Task<(bool ok, string error, string version)> ConnectAsync111(
        AwvsConfig cfg, CancellationToken ct)
    {
        try
        {
            Disconnect();

            var handler = new HttpClientHandler();
            if (cfg.SkipCertVerify)
                handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;

            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(cfg.ApiUrl.TrimEnd('/')),
                Timeout = TimeSpan.FromSeconds(cfg.TimeoutSeconds)
            };
            _http.DefaultRequestHeaders.Add("X-Auth", cfg.ApiKey);
            _http.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));

            var resp = await _http.GetAsync("/api/v1/info", ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await ReadResponseAsStringAsync(resp, ct);
                return (false, $"HTTP {(int)resp.StatusCode}: {body}", "");
            }

            var rawJson = await ReadResponseAsStringAsync(resp, ct);
            using var json = JsonDocument.Parse(rawJson);
            string version = "unknown";
            if (json.RootElement.TryGetProperty("major_version", out var major))
                version = $"{major.GetString()}.{json.RootElement.GetProperty("minor_version").GetString()}.{json.RootElement.GetProperty("patch_version").GetString()}";
            else if (json.RootElement.TryGetProperty("build_number", out var build))
                version = build.GetString() ?? "unknown";

            _connected = true;
            LogService.Instance.AddLog("AwvsService", $"AWVS 连接成功: {cfg.ApiUrl}", "success");
            return (true, "", version);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AwvsService", $"连接失败: {ex.Message}", "error");
            return (false, ex.Message, "");
        }
    }


    public async Task<(bool ok, string error, string version)> ConnectAsync222(
    AwvsConfig cfg, CancellationToken ct = default)
    {
        try
        {
            Disconnect();

            var handler = new HttpClientHandler();
            if (cfg.SkipCertVerify)
                handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;

            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(cfg.ApiUrl.TrimEnd('/')),
                Timeout = TimeSpan.FromSeconds(cfg.TimeoutSeconds)
            };
            _http.DefaultRequestHeaders.Add("X-Auth", cfg.ApiKey);
            // ★ 不设置 Accept 头，让 AWVS 自由返回它的 Content-Type
            // _http.DefaultRequestHeaders.Accept.Add(...) ← 删除这行

            var resp = await _http.GetAsync("/api/v1/info", ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await ReadResponseAsStringAsync(resp, ct);
                return (false, $"HTTP {(int)resp.StatusCode}: {body}", "");
            }

            // ★ 关键修复：改用 ReadAsStringAsync，绕过 Content-Type charset 校验
            var rawJson = await ReadResponseAsStringAsync(resp, ct);
            using var doc = JsonDocument.Parse(rawJson);
            var json = doc.RootElement;

            string version = "unknown";
            if (json.TryGetProperty("major_version", out var major))
                version = $"{major.GetString()}.{json.GetProperty("minor_version").GetString()}.{json.GetProperty("patch_version").GetString()}";
            else if (json.TryGetProperty("build_number", out var build))
                version = build.GetString() ?? "unknown";

            _connected = true;
            LogService.Instance.AddLog("AwvsService", $"AWVS 连接成功: {cfg.ApiUrl}", "success");
            return (true, "", version);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AwvsService", $"连接失败: {ex.Message}", "error");
            return (false, ex.Message, "");
        }
    }



    /// <summary>
    /// 账号口令登录换 token（2026-11-19）。
    ///
    /// <para><b>三个必须照做的细节</b>（实测，写错就是 403 或"登录失败"）：</para>
    /// <list type="number">
    /// <item>密码先 **sha256** 再提交，不是明文；</item>
    /// <item>必须带 `Origin` 与 `Referer`，否则服务端按跨站请求拒掉；</item>
    /// <item>登录走**站点根**的 `/graphql/`，不在 `/api/v1` 下 —— 用 `ApiUrl` 当根会 404。</item>
    /// </list>
    /// </summary>
    private async Task<(bool ok, string error)> LoginWithPasswordAsync(AwvsConfig cfg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.User) || string.IsNullOrEmpty(cfg.Password))
            return (false, "AWVS 既没有 API Key，也没有填账号口令 —— 二选一必须有一个（安全测试页 → AWVS 配置）。");

        if (_http is null) return (false, "AWVS 客户端未初始化。");

        // 站点根：ApiUrl 可能配成 https://host:3443 或 .../api/v1
        string root = cfg.ApiUrl.TrimEnd('/');
        if (root.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
            root = root[..^"/api/v1".Length];

        try
        {
            // ① 先访问登录页拿会话 cookie（失败不致命，继续走 graphql）
            try { using var _ = await _http.GetAsync(root + "/app/login", ct); } catch { }

            // ② graphql loginUser
            string sha = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(cfg.Password)))
                .ToLowerInvariant();

            var payload = new
            {
                operationName = "loginUser",
                variables = new { data = new { email = cfg.User.Trim(), password = sha, rememberMe = false } },
                query = "mutation loginUser($data: UserLoginInput) "
                      + "{ login(data: $data) { status token details __typename } }"
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, root + "/graphql/")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Origin", root);
            req.Headers.TryAddWithoutValidation("Referer", root + "/app/login");

            using var resp = await _http.SendAsync(req, ct);
            string body = await ReadResponseAsStringAsync(resp, ct);

            if (!resp.IsSuccessStatusCode)
                return (false, $"AWVS 登录失败 HTTP{(int)resp.StatusCode}：{body[..Math.Min(200, body.Length)]}");

            var m = System.Text.RegularExpressions.Regex.Match(body, "\"token\"\\s*:\\s*\"([^\"]+)\"");
            if (!m.Success)
                return (false, $"AWVS 登录未返回 token（账号 {cfg.User}）：{body[..Math.Min(200, body.Length)]}");

            _http.DefaultRequestHeaders.Remove("X-Auth");
            _http.DefaultRequestHeaders.Add("X-Auth", m.Groups[1].Value);

            LogService.Instance.AddLog("AwvsService", $"AWVS 账号口令登录成功: {cfg.User}", "success");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"AWVS 登录异常：{ex.Message}");
        }
    }

    public async Task<(bool ok, string error, string version)> ConnectAsync(
    AwvsConfig cfg, CancellationToken ct = default)
    {
        try
        {
            Disconnect();

            var handler = new HttpClientHandler();
            if (cfg.SkipCertVerify)
                handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;

            _http = new HttpClient(handler)
            {
                BaseAddress = new Uri(cfg.ApiUrl.TrimEnd('/')),
                Timeout = TimeSpan.FromSeconds(cfg.TimeoutSeconds)
            };
            // ★★★ 2026-11-19：**两种认证**。有 API Key 就用（长期有效，最省事）；
            //   只有账号口令时先换 token —— 很多 AWVS 部署压根不给 API Key。
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            {
                var (loginOk, loginErr) = await LoginWithPasswordAsync(cfg, ct);
                if (!loginOk) return (false, loginErr, "");
            }
            else
            {
                _http.DefaultRequestHeaders.Remove("X-Auth");
                _http.DefaultRequestHeaders.Add("X-Auth", cfg.ApiKey.Trim());
            }

            var resp = await _http.GetAsync("/api/v1/info", ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await ReadResponseAsStringAsync(resp, ct);
                return (false, $"HTTP {(int)resp.StatusCode}: {body}", "");
            }

            var rawJson = await ReadResponseAsStringAsync(resp, ct);
            using var doc = JsonDocument.Parse(rawJson);
            var json = doc.RootElement;

            string version = "unknown";

            // Use TryGetProperty for every individual segment to avoid "Key not present" errors
            if (json.TryGetProperty("major_version", out var major))
            {
                string m = major.GetString();
                string n = json.TryGetProperty("minor_version", out var minor) ? minor.GetString() : "0";
                string p = json.TryGetProperty("patch_version", out var patch) ? patch.GetString() : "0";
                version = $"{m}.{n}.{p}";
            }
            else if (json.TryGetProperty("build_number", out var build))
            {
                version = build.GetString() ?? "unknown";
            }
            else if (json.TryGetProperty("version", out var directVersion))
            {
                // Some AWVS versions just have a "version" key
                version = directVersion.GetString() ?? "unknown";
            }

            _connected = true;
            LogService.Instance.AddLog("AwvsService", $"AWVS 连接成功: {cfg.ApiUrl}", "success");
            return (true, "", version);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("AwvsService", $"连接失败: {ex.Message}", "error");
            return (false, ex.Message, "");
        }
    }

    public void Disconnect()
    {
        _http?.Dispose();
        _http = null;
        _connected = false;
    }

    // ═══════════════════════════════════════════════════════════════
    //  目标
    // ═══════════════════════════════════════════════════════════════
    public async Task<List<AwvsTarget>> GetTargetsAsync(int limit, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>($"/api/v1/targets?l={limit}", ct);
        var list = new List<AwvsTarget>();

        if (!json.TryGetProperty("targets", out var arr)) return list;

        foreach (var t in arr.EnumerateArray())
        {
            list.Add(new AwvsTarget
            {
                Id = t.GetProperty("target_id").GetString() ?? "",
                Address = t.GetProperty("address").GetString() ?? "",
                Description = t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                CriticalCount = GetCount(t, "critical"),
                HighCount = GetCount(t, "high"),
                MediumCount = GetCount(t, "medium"),
                LowCount = GetCount(t, "low"),
                InfoCount = GetCount(t, "info"),
                LastScanId = t.TryGetProperty("last_scan_id", out var lsi) ? lsi.GetString() ?? "" : "",
                LastScanDate = TryParseDate(t, "last_scan_date"),
            });
        }
        return list;
    }

    private static int GetCount(JsonElement target, string level)
    {
        if (!target.TryGetProperty("severity_counts", out var counts)) return 0;
        if (!counts.TryGetProperty(level, out var val)) return 0;
        return val.GetInt32();
    }

    public async Task<string> CreateTargetAsync(string address, string description, AwvsTargetAuth? auth, CancellationToken ct)
    {
        EnsureConnected();

        var body = new JsonObject
        {
            ["address"] = address,
            ["description"] = description,
            ["criticality"] = 10
        };

        if (auth != null)
        {
            body["login"] = new JsonObject
            {
                ["kind"] = auth.Kind,
                ["credentials"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["username"] = auth.Username,
                    ["password"] = auth.Password
                }
            };
        }

        var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var resp = await _http!.PostAsync("/api/v1/targets", content, ct);
        resp.EnsureSuccessStatusCode();

        var rawJson = await ReadResponseAsStringAsync(resp, ct);
        using var result = JsonDocument.Parse(rawJson);
        var targetId = result.RootElement.GetProperty("target_id").GetString() ?? "";

        if (string.IsNullOrEmpty(targetId))
            throw new Exception("创建目标失败：未返回 target_id");

        LogService.Instance.AddLog("AwvsService", $"目标已创建: {address} [{targetId}]", "success");
        return targetId;
    }

    public async Task ConfigureTargetAsync(string targetId, AwvsTargetConfiguration config, CancellationToken ct)
    {
        EnsureConnected();

        var configObj = new JsonObject();

        if (config.ScanSpeed.HasValue)
        {
            configObj["scan_speed"] = config.ScanSpeed.Value switch
            {
                AwvsScanSpeed.Sequential => "sequential",
                AwvsScanSpeed.Slow => "slow",
                AwvsScanSpeed.Moderate => "moderate",
                AwvsScanSpeed.Fast => "fast",
                _ => "moderate"
            };
        }

        if (!string.IsNullOrEmpty(config.Username))
        {
            configObj["login"] = new JsonObject
            {
                ["kind"] = config.LoginKind ?? "automatic",
                ["credentials"] = new JsonObject
                {
                    ["enabled"] = true,
                    ["username"] = config.Username,
                    ["password"] = config.Password ?? ""
                }
            };
        }

        var content = new StringContent(configObj.ToJsonString(), Encoding.UTF8, "application/json");
        var resp = await _http!.PatchAsync($"/api/v1/targets/{targetId}/configuration", content, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteTargetAsync(string targetId, CancellationToken ct)
    {
        EnsureConnected();
        var resp = await _http!.DeleteAsync($"/api/v1/targets/{targetId}", ct);
        resp.EnsureSuccessStatusCode();
    }

    // ═══════════════════════════════════════════════════════════════
    //  扫描
    // ═══════════════════════════════════════════════════════════════

    public async Task<List<AwvsScanTask>> GetScansAsync(int limit, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>($"/api/v1/scans?l={limit}", ct);
        var list = new List<AwvsScanTask>();

        if (!json.TryGetProperty("scans", out var arr)) return list;

        foreach (var s in arr.EnumerateArray())
        {
            list.Add(ParseScanFromElement(s));
        }

        return list.OrderByDescending(s => s.StartDate).ToList();
    }


    // 示例：CreateScanAsync
    public async Task<string> CreateScanAsync111(string targetId, string profileId, CancellationToken ct = default)
    {
        EnsureConnected();

        var payload = new
        {
            target_id = targetId,
            profile_id = profileId,
            incremental = false,
            schedule = new { disable = false, start_date = (string?)null, time_sensitive = false }
        };

        var resp = await PostJsonAsync("/api/v1/scans", payload, ct);

        if (!resp.IsSuccessStatusCode)
        {
            var err = await ReadResponseAsStringAsync(resp, ct);
            throw new Exception($"创建扫描失败 [{(int)resp.StatusCode}]: {err}");
        }

        if (resp.Headers.Location is { } loc)
        {
            var id = loc.ToString().Split('/').LastOrDefault();
            if (!string.IsNullOrEmpty(id)) return id;
        }

        // ★ 改用 ReadAsStringAsync
        var rawJson = await ReadResponseAsStringAsync(resp, ct);
        using var doc = JsonDocument.Parse(rawJson);
        return doc.RootElement.TryGetProperty("scan_id", out var sid) ? sid.GetString() ?? "" : "";
    }


    public async Task<string> CreateScanAsync(string targetId, string profileId, CancellationToken ct = default)
    {
        EnsureConnected();
        var body = new
        {
            target_id = targetId,
            profile_id = profileId,
            schedule = new { disable = false, start_date = (string?)null, time_sensitive = false }
        };
        var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var resp = await _http!.PostAsync("/api/v1/scans", content, ct);
        resp.EnsureSuccessStatusCode();

        // ★ scan_id 在 Location header 中，格式: /api/v1/scans/{scan_id}
        var location = resp.Headers.Location?.ToString() ?? "";
        var scanId = location.Split('/').LastOrDefault() ?? "";
        return scanId;
    }


    public async Task<AwvsScanTask> GetScanStatusAsync(string scanId, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>($"/api/v1/scans/{scanId}", ct);
        var task = ParseScanFromElement(json);
        OnScanProgressUpdated?.Invoke(task);
        return task;
    }

    public async Task PauseScanAsync(string scanId, CancellationToken ct)
    {
        EnsureConnected();
        var resp = await _http!.PostAsync($"/api/v1/scans/{scanId}/pause", null, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            LogService.Instance.AddLog("AwvsService", $"扫描 {scanId} 无法暂停（当前状态不允许）", "warning");
            return; // 已经是暂停/完成状态，忽略
        }
        resp.EnsureSuccessStatusCode();
    }

    public async Task ResumeScanAsync(string scanId, CancellationToken ct)
    {
        EnsureConnected();
        var resp = await _http!.PostAsync($"/api/v1/scans/{scanId}/resume", null, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            LogService.Instance.AddLog("AwvsService", $"扫描 {scanId} 无法恢复（当前状态不允许）", "warning");
            return;
        }
        resp.EnsureSuccessStatusCode();
    }

    public async Task AbortScanAsync(string scanId, CancellationToken ct)
    {
        EnsureConnected();
        var resp = await _http!.PostAsync($"/api/v1/scans/{scanId}/abort", null, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            LogService.Instance.AddLog("AwvsService", $"扫描 {scanId} 无法中止（当前状态不允许）", "warning");
            return;
        }
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteScanAsync(string scanId, CancellationToken ct)
    {
        EnsureConnected();
        var resp = await _http!.DeleteAsync($"/api/v1/scans/{scanId}", ct);
        resp.EnsureSuccessStatusCode();
    }

    // ═══════════════════════════════════════════════════════════════
    //  漏洞
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// 取本次扫描的漏洞明细。**两条取数路径**（2026-11-19 对齐实测结论）：
    ///
    /// <list type="number">
    /// <item>扫描维度 <c>/scans/{id}/vulnerabilities</c>（旧实现，部分版本可用）；</item>
    /// <item>目标维度 <c>/vulnerabilities?q=target_id:{id}</c> —— 实测在另一套部署上
    /// 前两条路径一律 404，只有这条能用；但它返回**该目标的历史累积**，
    /// 必须按 <c>last_seen</c> 截断到本次扫描开始时间，否则几个月前的旧结果会混进报告。</item>
    /// </list>
    ///
    /// <para>顺序是先旧后新：旧版 AWVS 上第 2 条可能不支持，新版上前两条可能 404 ——
    /// 两边都试，取到就用，取不到如实返回空（不让报告"凭空多出漏洞"）。</para>
    /// </summary>
    public async Task<List<AwvsVulnerability>> GetVulnerabilitiesAsync(
        string scanId, string? sessionId, CancellationToken ct)
    {
        EnsureConnected();

        try
        {
            var byScan = await GetVulnerabilitiesByScanAsync(scanId, sessionId, ct);
            if (byScan.Count > 0) return byScan;
        }
        catch (Exception ex) when (IsEndpointMissing(ex))
        {
            LogService.Instance.AddLog("AwvsService",
                $"扫描维度取漏洞不可用（{ex.Message}），改用目标维度 /vulnerabilities?q=target_id:", "warning");
        }

        return await GetVulnerabilitiesByTargetAsync(scanId, ct);
    }

    /// <summary>404 / 端点不存在一类错误：说明这个 AWVS 版本没有该路径，该换一条路。</summary>
    private static bool IsEndpointMissing(Exception ex)
        => ex is HttpRequestException
           || (ex.Message?.Contains("404", StringComparison.Ordinal) ?? false)
           || (ex.Message?.Contains("Not Found", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// 目标维度取数（`/vulnerabilities?q=target_id:`）并按 last_seen 截断到本次扫描。
    /// </summary>
    private async Task<List<AwvsVulnerability>> GetVulnerabilitiesByTargetAsync(
        string scanId, CancellationToken ct)
    {
        var task = await GetScanStatusAsync(scanId, ct);
        if (string.IsNullOrEmpty(task.TargetId)) return [];

        var vulns = new List<AwvsVulnerability>();
        int cursor = 0;
        const int pageSize = 100;

        while (true)
        {
            // q 里的冒号要编码；target_id 过滤器是这个接口唯一可用的筛法
            string query = Uri.EscapeDataString($"target_id:{task.TargetId}");
            var json = await GetAsync<JsonElement>(
                $"/api/v1/vulnerabilities?q={query}&c={cursor}&l={pageSize}", ct);

            if (!json.TryGetProperty("vulnerabilities", out var arr)) break;

            foreach (var v in arr.EnumerateArray())
            {
                var item = ParseVulnerabilityElement(v, scanId, task.TargetId);

                // ★ 历史累积必须截断：只保留本次扫描开始之后还观测到的
                if (!IsFromThisScan(item.LastSeen, task.StartDate)) continue;

                vulns.Add(item);
            }

            if (!json.TryGetProperty("pagination", out var pg)) break;
            var next = pg.TryGetProperty("next_cursor", out var nc) ? nc.GetInt32() : 0;
            if (next <= cursor || arr.GetArrayLength() < pageSize) break;
            cursor = next;
        }

        return vulns;
    }

    /// <summary>
    /// 这条漏洞是否属于本次扫描。
    /// <para>判据：没有时间戳就**保留**（宁可多报，不漏报——漏报会被当成"扫干净了"）；
    /// 有就要求 <c>last_seen >= 扫描开始 - 5 分钟</c>（容忍扫描机与被扫机的小幅时钟差）。</para>
    /// </summary>
    internal static bool IsFromThisScan(DateTime? lastSeen, DateTime? scanStart)
    {
        if (lastSeen is null || scanStart is null) return true;
        return lastSeen.Value >= scanStart.Value.AddMinutes(-5);
    }

    private static AwvsVulnerability ParseVulnerabilityElement(JsonElement v, string scanId, string targetId)
    {
        var item = new AwvsVulnerability
        {
            Id = v.TryGetProperty("vuln_id", out var vid) ? vid.GetString() ?? "" : "",
            ScanId = scanId,
            TargetId = v.TryGetProperty("target_id", out var tid) ? tid.GetString() ?? targetId : targetId,
            VulnName = v.TryGetProperty("vt_name", out var vt) ? vt.GetString() ?? "" : "",
            Severity = v.TryGetProperty("severity", out var sev) ? (AwvsSeverity)sev.GetInt32() : AwvsSeverity.Info,
            AffectedUrl = v.TryGetProperty("affects_url", out var au) ? au.GetString() ?? "" : "",
            Parameter = v.TryGetProperty("parameter", out var p) ? p.GetString() ?? "" : "",
            Status = v.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "",
            Confidence = v.TryGetProperty("confidence", out var conf) ? conf.GetInt32() : 0,
            CriticalityScore = v.TryGetProperty("criticality", out var crit) ? crit.GetInt32() : 0,
            IsFalsePositive = v.TryGetProperty("false_positive", out var fp) && fp.GetBoolean(),
        };

        if (v.TryGetProperty("last_seen", out var ls) && DateTime.TryParse(ls.GetString(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var when))
        {
            item.LastSeen = when.ToLocalTime();
        }

        return item;
    }

    /// <summary>扫描维度取数（旧路径，部分版本可用）。</summary>
    private async Task<List<AwvsVulnerability>> GetVulnerabilitiesByScanAsync(
        string scanId, string? sessionId, CancellationToken ct)
    {
        var vulns = new List<AwvsVulnerability>();
        int cursor = 0;
        const int pageSize = 100;

        while (true)
        {
            string url = string.IsNullOrEmpty(sessionId)
                ? $"/api/v1/scans/{scanId}/vulnerabilities?c={cursor}&l={pageSize}"
                : $"/api/v1/scans/{scanId}/results/{sessionId}/vulnerabilities?c={cursor}&l={pageSize}";

            var json = await GetAsync<JsonElement>(url, ct);

            if (!json.TryGetProperty("vulnerabilities", out var arr)) break;

            foreach (var v in arr.EnumerateArray())
            {
                vulns.Add(new AwvsVulnerability
                {
                    Id = v.GetProperty("vuln_id").GetString() ?? "",
                    ScanId = scanId,
                    TargetId = v.TryGetProperty("target_id", out var tid) ? tid.GetString() ?? "" : "",
                    VulnName = v.GetProperty("vt_name").GetString() ?? "",
                    Severity = (AwvsSeverity)v.GetProperty("severity").GetInt32(),
                    AffectedUrl = v.TryGetProperty("affects_url", out var au) ? au.GetString() ?? "" : "",
                    Parameter = v.TryGetProperty("parameter", out var p) ? p.GetString() ?? "" : "",
                    Status = v.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "",
                    Confidence = v.TryGetProperty("confidence", out var conf) ? conf.GetInt32() : 0,
                    CriticalityScore = v.TryGetProperty("criticality", out var crit) ? crit.GetInt32() : 0,
                    IsFalsePositive = v.TryGetProperty("false_positive", out var fp) && fp.GetBoolean(),
                    Tags = v.TryGetProperty("confidence", out var c2)
                        ? c2.GetInt32() switch { 100 => "certain", 80 => "firm", _ => "tentative" }
                        : "tentative"
                });
            }

            // 分页
            if (!json.TryGetProperty("pagination", out var pg)) break;
            var next = pg.TryGetProperty("next_cursor", out var nc) ? nc.GetInt32() : 0;
            if (next <= cursor || arr.GetArrayLength() < pageSize) break;
            cursor = next;
        }

        return vulns;
    }

    public async Task<AwvsVulnerability> GetVulnerabilityDetailAsync111(
        string scanId, string sessionId, string vulnId, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>(
            $"/api/v1/scans/{scanId}/results/{sessionId}/vulnerabilities/{vulnId}", ct);

        return new AwvsVulnerability
        {
            Id = vulnId,
            ScanId = scanId,
            VulnName = json.TryGetProperty("vt_name", out var n) ? n.GetString() ?? "" : "",
            Description = json.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "",
            Impact = json.TryGetProperty("impact", out var imp) ? imp.GetString() ?? "" : "",
            Recommendation = json.TryGetProperty("recommendation", out var rec) ? rec.GetString() ?? "" : "",
            Request = json.TryGetProperty("request", out var req) ? req.GetString() ?? "" : "",
            Response = json.TryGetProperty("response_info", out var resp) ? resp.GetString() ?? "" : "",
            CweId = json.TryGetProperty("cwe_list", out var cwe) && cwe.GetArrayLength() > 0
                ? cwe[0].GetString() ?? "" : "",
            CvssScore = json.TryGetProperty("cvss_score", out var cvss)
                ? cvss.GetDouble():0.0,
            CvssVector = json.TryGetProperty("cvss3", out var cv3) ? cv3.GetString() ?? "" : "",
            CveIds = json.TryGetProperty("cve_list", out var cves)
                ? cves.EnumerateArray().Select(c => c.GetString() ?? "").Where(c => c != "").ToList()
                : new(),
            References = json.TryGetProperty("references", out var refs)
                ? refs.EnumerateArray()
                    .Select(r => r.TryGetProperty("href", out var h) ? h.GetString() ?? "" : "")
                    .Where(r => r != "").ToList()
                : new()
        };
    }

    public async Task<AwvsVulnerability> GetVulnerabilityDetailAsync(
    string scanId, string sessionId, string vulnId, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>(
            $"/api/v1/scans/{scanId}/results/{sessionId}/vulnerabilities/{vulnId}", ct);

        return new AwvsVulnerability
        {
            Id = vulnId,
            ScanId = scanId,
            // 使用自定义的 SafeGetString 处理所有字符串字段
            VulnName = SafeGetString(json, "vt_name"),
            Description = SafeGetString(json, "description"),
            Impact = SafeGetString(json, "impact"),
            Recommendation = SafeGetString(json, "recommendation"),
            Request = SafeGetString(json, "request"),
            Response = SafeGetString(json, "response_info"),

            // CWE 特殊处理：数组内部也可能不是字符串
            CweId = json.TryGetProperty("cwe_list", out var cwe) && cwe.ValueKind == JsonValueKind.Array && cwe.GetArrayLength() > 0
                ? SafeElementToString(cwe[0]) : "",

            // CVSS 分数特殊处理：可能是 Number 也可能是 String
            CvssScore = GetCvssScore(json),

            CvssVector = SafeGetString(json, "cvss3"),

            // CVE 列表处理
            CveIds = json.TryGetProperty("cve_list", out var cves) && cves.ValueKind == JsonValueKind.Array
                ? cves.EnumerateArray().Select(c => SafeElementToString(c)).Where(c => c != "").ToList()
                : new(),

            // 引用列表处理
            References = json.TryGetProperty("references", out var refs) && refs.ValueKind == JsonValueKind.Array
                ? refs.EnumerateArray()
                    .Select(r => r.TryGetProperty("href", out var h) ? SafeElementToString(h) : "")
                    .Where(r => r != "").ToList()
                : new()
        };
    }

    // ── 工具方法：安全获取属性并转为字符串 ──
    private string SafeGetString(JsonElement parent, string propertyName)
    {
        if (parent.TryGetProperty(propertyName, out var element))
        {
            return SafeElementToString(element);
        }
        return "";
    }

    // ── 工具方法：将任意 JsonElement 安全转为字符串 ──
    private string SafeElementToString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? "",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(), // 保留数字原始文本
            JsonValueKind.Null => "",
            _ => element.GetRawText() // 对象或数组返回原始 JSON 文本
        };
    }

    // ── 工具方法：专门处理 CVSS 分数 ──
    private double GetCvssScore(JsonElement json)
    {
        if (json.TryGetProperty("cvss_score", out var cvss))
        {
            if (cvss.ValueKind == JsonValueKind.Number)
                return cvss.GetDouble();
        }
        return 0.0;
    }


    // ═══════════════════════════════════════════════════════════════
    //  报告
    // ═══════════════════════════════════════════════════════════════

    public async Task<List<AwvsReportTemplate>> GetReportTemplatesAsync(CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>("/api/v1/report_templates", ct);
        var list = new List<AwvsReportTemplate>();

        if (!json.TryGetProperty("templates", out var arr)) return list;

        foreach (var t in arr.EnumerateArray())
        {
            list.Add(new AwvsReportTemplate
            {
                Id = t.GetProperty("template_id").GetString() ?? "",
                Name = t.GetProperty("name").GetString() ?? "",
                Group = t.TryGetProperty("group", out var g) ? g.GetString() ?? "" : ""
            });
        }
        return list;
    }

    public async Task<string> CreateReportAsync(string scanId, string templateId, CancellationToken ct)
    {
        EnsureConnected();
        var payload = new
        {
            template_id = templateId,
            source = new { list_type = "scans", id_list = new[] { scanId } }
        };

        var resp = await _http!.PostAsJsonAsync("/api/v1/reports", payload, ct);
        resp.EnsureSuccessStatusCode();

        var rawJson = await ReadResponseAsStringAsync(resp, ct);
        using var result = JsonDocument.Parse(rawJson);
        return result.RootElement.GetProperty("report_id").GetString() ?? "";
    }

    public async Task<(bool ready, string downloadUrl)> CheckReportStatusAsync111(string reportId, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>($"/api/v1/reports/{reportId}", ct);
        var status = json.GetProperty("status").GetString();

        if (status == "completed")
        {
            string url = "";
            if (json.TryGetProperty("download", out var dl))
            {
                if (dl.ValueKind == JsonValueKind.Array && dl.GetArrayLength() > 0)
                    url = dl[0].GetString() ?? "";
                else if (dl.ValueKind == JsonValueKind.String)
                    url = dl.GetString() ?? "";
            }

            if (string.IsNullOrEmpty(url))
                url = $"/api/v1/reports/{reportId}/download";

            return (true, url);
        }

        if (status == "failed")
            throw new Exception("报告生成失败");

        return (false, "");
    }


    public async Task<(bool ready, List<string> downloadUrls)> CheckReportStatusAsync(string reportId, CancellationToken ct)
    {
        EnsureConnected();
        var json = await GetAsync<JsonElement>($"/api/v1/reports/{reportId}", ct);
        var status = json.GetProperty("status").GetString();

        if (status == "completed")
        {
            var urls = new List<string>();
            if (json.TryGetProperty("download", out var dl))
            {
                if (dl.ValueKind == JsonValueKind.Array)
                {
                    // 遍历数组，把 HTML 和 PDF 地址都存进去
                    foreach (var item in dl.EnumerateArray())
                    {
                        urls.Add(item.GetString() ?? "");
                    }
                }
                else if (dl.ValueKind == JsonValueKind.String)
                {
                    urls.Add(dl.GetString() ?? "");
                }
            }

            // 如果数组为空的兜底方案
            if (urls.Count == 0)
                urls.Add($"/api/v1/reports/{reportId}/download");

            return (true, urls);
        }

        if (status == "failed")
            throw new Exception("报告生成失败");

        return (false, new List<string>());
    }


    public async Task<byte[]> DownloadReportAsync(string downloadUrl, CancellationToken ct)
    {
        EnsureConnected();
        var resp = await _http!.GetAsync(downloadUrl, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }



    public async Task<List<AwvsVulnerability>> GetScanVulnerabilitiesAsync(
    string scanId, string sessionId, CancellationToken ct)
    {
        EnsureConnected();
        var vulns = new List<AwvsVulnerability>();
        int cursor = 0;
        const int pageSize = 100;

        while (true)
        {
            var url = $"/api/v1/scans/{scanId}/results/{sessionId}/vulnerabilities?c={cursor}&l={pageSize}";
            var json = await GetAsync<JsonElement>(url, ct);

            if (!json.TryGetProperty("vulnerabilities", out var arr)) break;

            foreach (var v in arr.EnumerateArray())
            {
                vulns.Add(new AwvsVulnerability
                {
                    Id = v.GetProperty("vuln_id").GetString() ?? "",
                    ScanId = scanId,
                    TargetId = v.TryGetProperty("target_id", out var tid) ? tid.GetString() ?? "" : "",
                    VulnName = v.GetProperty("vt_name").GetString() ?? "",
                    Severity = (AwvsSeverity)v.GetProperty("severity").GetInt32(),
                    AffectedUrl = v.TryGetProperty("affects_url", out var au) ? au.GetString() ?? "" : "",
                    Parameter = v.TryGetProperty("parameter", out var p) ? p.GetString() ?? "" : "",
                    Status = v.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "",
                    Confidence = v.TryGetProperty("confidence", out var conf) ? conf.GetInt32() : 0,
                    CriticalityScore = v.TryGetProperty("criticality", out var crit) ? crit.GetInt32() : 0,
                    IsFalsePositive = v.TryGetProperty("false_positive", out var fp) && fp.GetBoolean(),
                    Tags = v.TryGetProperty("confidence", out var c2)
                        ? c2.GetInt32() switch { 100 => "certain", 80 => "firm", _ => "tentative" }
                        : "tentative"
                });
            }

            // 分页
            if (!json.TryGetProperty("pagination", out var pg)) break;
            var next = pg.TryGetProperty("next_cursor", out var nc) ? nc.GetInt32() : 0;
            if (next <= cursor || arr.GetArrayLength() < pageSize) break;
            cursor = next;
        }

        return vulns;
    }



    public async Task<AwvsScanReport> GetScanReportAsync(string scanId, CancellationToken ct)
    {
        EnsureConnected();
        var task = await GetScanStatusAsync(scanId, ct);

        string sessionId = task.CurrentSessionId;
        if (string.IsNullOrEmpty(sessionId))
        {
            // 尝试从 results 接口获取最新 session
            var sessionsJson = await GetAsync<JsonElement>($"/api/v1/scans/{scanId}/results", ct);
            if (sessionsJson.TryGetProperty("scan_session_id", out var ssid))
                sessionId = ssid.GetString() ?? "";
        }

        var vulns = await GetVulnerabilitiesAsync(scanId, sessionId, ct);

        return new AwvsScanReport
        {
            ScanId = scanId,
            SessionId = sessionId,
            TargetAddress = task.TargetAddress,
            ProfileName = task.ProfileName,
            ScanStart = task.StartDate ?? DateTime.Now,
            ScanEnd = task.EndDate ?? DateTime.Now,
            Vulnerabilities = vulns
        };
    }

    // ═══════════════════════════════════════════════════════════════
    //  统计
    // ═══════════════════════════════════════════════════════════════

    public async Task<(int targets, int scans, int running)> GetDashboardCountsAsync(CancellationToken ct)
    {
        EnsureConnected();
        int targets = 0, scans = 0, running = 0;

        try
        {
            var tResp = await GetAsync<JsonElement>("/api/v1/targets?l=1", ct);
            if (tResp.TryGetProperty("pagination", out var tp) && tp.TryGetProperty("count", out var tc))
                targets = tc.GetInt32();
        }
        catch { }

        try
        {
            var sResp = await GetAsync<JsonElement>("/api/v1/scans?l=1", ct);
            if (sResp.TryGetProperty("pagination", out var sp) && sp.TryGetProperty("count", out var sc))
                scans = sc.GetInt32();
        }
        catch { }

        try
        {
            var rResp = await GetAsync<JsonElement>(
                "/api/v1/scans?q=status:processing;status:starting;status:queued&l=100", ct);
            if (rResp.TryGetProperty("scans", out var rs))
                running = rs.GetArrayLength();
        }
        catch { }

        return (targets, scans, running);
    }

    // ═══════════════════════════════════════════════════════════════
    //  扫描配置（内置 Profile 列表）
    // ═══════════════════════════════════════════════════════════════

    public List<AwvsScanProfile> GetScanProfiles() => new()
    {
        new() { Id = AwvsScanProfile.BuiltIn.FullScan, Name = "Full Scan", Description = "完整扫描（所有检测项，包括 SQL 注入、XSS、文件包含、命令注入等）" },
        new() { Id = AwvsScanProfile.BuiltIn.HighRiskVulns, Name = "High Risk Vulnerabilities", Description = "仅检测高危和危急级别漏洞（SQL 注入、RCE、认证绕过等）" },
        new() { Id = AwvsScanProfile.BuiltIn.XssVulns, Name = "Cross-site Scripting", Description = "专项 XSS 跨站脚本检测（反射型、存储型、DOM 型）" },
        new() { Id = AwvsScanProfile.BuiltIn.SqlInjection, Name = "SQL Injection", Description = "专项 SQL 注入检测（联合注入、盲注、时间盲注、报错注入）" },
        new() { Id = AwvsScanProfile.BuiltIn.WeakPasswords, Name = "Weak Passwords", Description = "弱口令与默认凭据检测（HTTP 认证、表单登录、常见服务）" },
        new() { Id = AwvsScanProfile.BuiltIn.CrawlOnly, Name = "Crawl Only", Description = "仅爬取站点结构，不执行漏洞检测（用于站点地图发现）" },
        new() { Id = AwvsScanProfile.BuiltIn.MalwareDetection, Name = "Malware Scan", Description = "恶意软件检测（Webshell、挂马、恶意重定向、隐藏链接）" },
        new() { Id = AwvsScanProfile.BuiltIn.NetworkScan, Name = "Network Scan", Description = "网络层扫描（开放端口、服务识别、SSL/TLS 配置检测）" },
    };

    // ═══════════════════════════════════════════════════════════════
    //  Private Helpers
    // ═══════════════════════════════════════════════════════════════


    private static DateTime? TryParseDate(JsonElement parent, string prop)
    {
        if (!parent.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Null) return null;
        return DateTime.TryParse(el.GetString(), out var dt) ? dt : null;
    }

    private static AwvsScanTask ParseScanFromElement111(JsonElement s)
    {
        var hasCs = s.TryGetProperty("current_session", out var cs)
                    && cs.ValueKind == JsonValueKind.Object;

        string statusStr = hasCs && cs.TryGetProperty("status", out var st)
            ? st.GetString() ?? "" : "";

        return new AwvsScanTask
        {
            ScanId = s.GetProperty("scan_id").GetString() ?? "",
            TargetId = s.GetProperty("target_id").GetString() ?? "",
            TargetAddress = s.TryGetProperty("target", out var tgt) && tgt.TryGetProperty("address", out var addr)
                ? addr.GetString() ?? "" : "",
            ProfileId = s.GetProperty("profile_id").GetString() ?? "",
            ProfileName = s.TryGetProperty("profile_name", out var pn) ? pn.GetString() ?? "" : "",
            CurrentSessionId = hasCs && cs.TryGetProperty("scan_session_id", out var ssid)
                ? ssid.GetString() ?? "" : "",
            Status = ParseScanStatus(statusStr),
            Progress = hasCs && cs.TryGetProperty("progress", out var pg) ? pg.GetInt32() : 0,
            CriticalCount = GetSessionCount(cs, hasCs, "critical"),
            HighCount = GetSessionCount(cs, hasCs, "high"),
            MediumCount = GetSessionCount(cs, hasCs, "medium"),
            LowCount = GetSessionCount(cs, hasCs, "low"),
            InfoCount = GetSessionCount(cs, hasCs, "info"),
            StartDate = hasCs ? TryParseDateFromElement(cs, "start_date") : null,
            EndDate = hasCs ? TryParseDateFromElement(cs, "end_date") : null,
        };
    }


    private static AwvsScanTask ParseScanFromElement(JsonElement s)
    {
        var hasCs = s.TryGetProperty("current_session", out var cs)
                    && cs.ValueKind == JsonValueKind.Object;

        // ★ 修复：优先从 current_session.status 取，没有则从顶层 schedule.disable 等推断
        string statusStr;
        if (hasCs && cs.TryGetProperty("status", out var st))
        {
            statusStr = st.GetString() ?? "";
        }
        else
        {
            // 没有 current_session 说明扫描刚创建还没开始，视为 scheduled
            statusStr = "scheduled";
        }

        return new AwvsScanTask
        {
            ScanId = s.GetProperty("scan_id").GetString() ?? "",
            TargetId = s.GetProperty("target_id").GetString() ?? "",
            TargetAddress = s.TryGetProperty("target", out var tgt) && tgt.TryGetProperty("address", out var addr)
                ? addr.GetString() ?? "" : "",
            ProfileId = s.GetProperty("profile_id").GetString() ?? "",
            ProfileName = s.TryGetProperty("profile_name", out var pn) ? pn.GetString() ?? "" : "",
            CurrentSessionId = hasCs && cs.TryGetProperty("scan_session_id", out var ssid)
                ? ssid.GetString() ?? "" : "",
            Status = ParseScanStatus(statusStr),
            Progress = hasCs && cs.TryGetProperty("progress", out var pg) ? pg.GetInt32() : 0,
            CriticalCount = GetSessionCount(cs, hasCs, "critical"),
            HighCount = GetSessionCount(cs, hasCs, "high"),
            MediumCount = GetSessionCount(cs, hasCs, "medium"),
            LowCount = GetSessionCount(cs, hasCs, "low"),
            InfoCount = GetSessionCount(cs, hasCs, "info"),
            StartDate = hasCs ? TryParseDateFromElement(cs, "start_date") : null,
            EndDate = hasCs ? TryParseDateFromElement(cs, "end_date") : null,
        };
    }


    private static AwvsScanStatus ParseScanStatus(string? status) => status?.ToLowerInvariant() switch
    {
        "scheduled" => AwvsScanStatus.Scheduled,
        "queued" => AwvsScanStatus.Queued,
        "starting" => AwvsScanStatus.Starting,
        "processing" => AwvsScanStatus.Processing,
        "completed" => AwvsScanStatus.Completed,
        "failed" => AwvsScanStatus.Failed,
        "aborted" => AwvsScanStatus.Aborted,
        "aborting" => AwvsScanStatus.Aborting,
        "paused" => AwvsScanStatus.Paused,
        "pausing" => AwvsScanStatus.Pausing,
        "resuming" => AwvsScanStatus.Resuming,
        "" or null => AwvsScanStatus.Scheduled,  // ★ 刚创建时无 session，视为排队中
        _ => AwvsScanStatus.Unknown
    };
    
    
    private static int GetSessionCount(JsonElement cs, bool hasCs, string level)
    {
        if (!hasCs) return 0;
        if (!cs.TryGetProperty("severity_counts", out var counts)) return 0;
        if (!counts.TryGetProperty(level, out var val)) return 0;
        return val.GetInt32();
    }

    private static DateTime? TryParseDateFromElement(JsonElement parent, string prop)
    {
        if (!parent.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Null) return null;
        return DateTime.TryParse(el.GetString(), out var dt) ? dt : null;
    }
    private void EnsureConnected()
    {
        if (_http == null || !_connected)
            throw new InvalidOperationException("未连接到 AWVS，请先调用 ConnectAsync。");
    }


    private async Task<T> GetAsync<T>(string url, CancellationToken ct)
    {
        var resp = await _http!.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();

        // 绕过 Content-Type charset 校验，直接读字节
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var rawJson = Encoding.UTF8.GetString(bytes);
        return JsonSerializer.Deserialize<T>(rawJson)!;
    }



    private async Task<HttpResponseMessage> PostJsonAsync(
        string url, object payload, CancellationToken ct = default)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");
        // ★ 显式覆盖 Content-Type，去掉 charset 参数（部分 AWVS 版本对此敏感）
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return await _http!.PostAsync(url, content, ct);
    }



    private async Task<string> ReadResponseAsStringAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return Encoding.UTF8.GetString(bytes);
    }

    public void Dispose()
    {
        _http?.Dispose();
        _http = null;
        _connected = false;
    }
}