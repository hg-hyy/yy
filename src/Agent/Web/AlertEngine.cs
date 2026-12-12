using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Agent.Web;

/// <summary>一条告警规则。threshold 语义随 kind 变化；0 表示规则不生效。</summary>
public sealed record AlertRule(
    string Name,
    string Kind,
    double Threshold,
    string Severity = "warning",
    string? Event = null,
    int WindowMinutes = 10,
    int CooldownMinutes = 30);

/// <summary>已经触发过的一条告警（只给规则名和值，绝不带令牌/密钥）。</summary>
public sealed record AlertRecord(
    string Rule, string Severity, string Subject, string Message, DateTimeOffset At);

/// <summary>
/// 轻量告警引擎（2026-11-26）。
///
/// <para><b>为什么放在进程内</b>：已有 /metrics 只是"给采集器看的数"，没有规则就没人被告警。
/// 这里补最小闭环：规则文件 → 周期评估 → 去重冷却 → 日志 + 可选 webhook + /v1/alerts + /metrics 计数。</para>
///
/// <para><b>边界</b>：告警状态在内存里（重启后冷却重新开始）；webhook 失败只记日志，不影响对话；
/// 不配 --alerts 时完全不评估，老部署零行为变化。</para>
/// </summary>
public sealed class AlertEngine
{
    private readonly IReadOnlyList<AlertRule> _rules;
    private readonly string? _webhook;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _log;
    private readonly HttpClient? _http;
    private readonly object _gate = new();
    private readonly List<AlertRecord> _recent = new();
    private readonly List<(string Name, DateTimeOffset At)> _events = new();
    private readonly Dictionary<string, DateTimeOffset> _lastFired = new(StringComparer.Ordinal);
    private int _fired;

    public AlertEngine(IEnumerable<AlertRule>? rules = null, string? webhook = null,
        Func<DateTimeOffset>? now = null, Action<string>? log = null, HttpClient? http = null)
    {
        _rules = (rules ?? []).Where(r => !string.IsNullOrWhiteSpace(r.Name) && r.Threshold > 0).ToArray();
        _webhook = string.IsNullOrWhiteSpace(webhook) ? null : webhook.Trim();
        _now = now ?? (() => DateTimeOffset.Now);
        _log = log;
        // 生产订阅 webhook 时必须真发；单测想拦网络就注入带 fake handler 的 HttpClient。
        _http = http ?? (string.IsNullOrWhiteSpace(_webhook) ? null : new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
    }

    public bool Enabled => _rules.Count > 0;
    public int FiredTotal => Volatile.Read(ref _fired);

    public IReadOnlyList<AlertRule> Rules => _rules;

    public IReadOnlyList<AlertRecord> Recent
    {
        get { lock (_gate) return _recent.TakeLast(100).ToArray(); }
    }

    /// <summary>从 JSON 文件加载。文件不存在/格式错直接抛，避免"配了却静默不告警"。</summary>
    /// <example>
    /// {
    ///   "webhook": "https://.../webhook/send?key=...",
    ///   "rules": [
    ///     { "name": "token八成", "kind": "quotaTokensPct", "threshold": 80 },
    ///     { "name": "十分钟三次超额", "kind": "events", "event": "quota_rejected", "threshold": 3 }
    ///   ]
    /// }
    /// </example>
    public static AlertEngine Load(string path, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("告警规则文件路径不能为空。", nameof(path));
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException($"告警规则文件不存在：{full}", full);

        var dto = JsonSerializer.Deserialize<AlertFile>(File.ReadAllText(full), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidOperationException($"告警规则文件是空的：{full}");

        var rules = (dto.Rules ?? []).Select(r => new AlertRule(
            r.Name ?? "", r.Kind ?? "", r.Threshold,
            string.IsNullOrWhiteSpace(r.Severity) ? "warning" : r.Severity!,
            r.Event, Math.Max(1, r.WindowMinutes <= 0 ? 10 : r.WindowMinutes),
            Math.Max(0, r.CooldownMinutes < 0 ? 30 : r.CooldownMinutes)));
        return new AlertEngine(rules, dto.Webhook, log: log);
    }

    /// <summary>记一个事件（如配额被拒、对话失败）；只用事件名与用户，不记原文。</summary>
    public void RecordEvent(string name, string? subject = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_gate)
        {
            var now = _now();
            _events.Add((name, now));
            // 只留最近 24 小时；规则窗口最长也就这么多，避免无限增长
            _events.RemoveAll(e => now - e.At > TimeSpan.FromHours(24));
            if (_events.Count > 5000) _events.RemoveRange(0, _events.Count - 5000);
        }
    }

    /// <summary>按当前快照评估全部规则；返回本次新触发的告警。</summary>
    internal IReadOnlyList<AlertRecord> Evaluate(MetricsSnapshot metrics)
    {
        if (!Enabled) return Array.Empty<AlertRecord>();
        var fired = new List<AlertRecord>();
        foreach (var rule in _rules)
        {
            try
            {
                switch (rule.Kind.ToLowerInvariant())
                {
                    case "quotatokenspct":
                        foreach (var q in metrics.Quota.Where(q => q.LimitTokens > 0))
                            Check(rule, q.User, 100.0 * q.Tokens / q.LimitTokens,
                                $"{q.User} 今日 token 已用 {q.Tokens}/{q.LimitTokens}", fired);
                        break;
                    case "quotarequestspct":
                        foreach (var q in metrics.Quota.Where(q => q.LimitRequests > 0))
                            Check(rule, q.User, 100.0 * q.Requests / q.LimitRequests,
                                $"{q.User} 今日请求已用 {q.Requests}/{q.LimitRequests}", fired);
                        break;
                    case "events":
                        if (string.IsNullOrWhiteSpace(rule.Event)) break;
                        var count = EventCount(rule.Event!, TimeSpan.FromMinutes(rule.WindowMinutes));
                        Check(rule, rule.Event!, count,
                            $"事件 [{rule.Event}] 近 {rule.WindowMinutes} 分钟发生 {count} 次", fired);
                        break;
                    case "sessions":
                        Check(rule, "host", metrics.Sessions, $"当前会话实例 {metrics.Sessions}", fired);
                        break;
                    case "pendingapprovals":
                        Check(rule, "host", metrics.PendingApprovals,
                            $"等待人工答复的审批 {metrics.PendingApprovals}", fired);
                        break;
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[告警] 规则 [{rule.Name}] 评估失败：{ex.Message}");
            }
        }

        foreach (var alert in fired)
        {
            _log?.Invoke($"[{alert.Severity}告警/{alert.Rule}] {alert.Message}");
            if (_webhook is not null) SendWebhook(alert);
        }
        return fired;
    }

    private int EventCount(string name, TimeSpan window)
    {
        var cutoff = _now() - window;
        lock (_gate) return _events.Count(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.At >= cutoff);
    }

    private void Check(AlertRule rule, string subject, double value, string message, List<AlertRecord> fired)
    {
        if (value < rule.Threshold) return;
        var now = _now();
        var key = rule.Name + "\u0001" + subject;
        lock (_gate)
        {
            if (_lastFired.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(rule.CooldownMinutes)) return;
            _lastFired[key] = now;
            var alert = new AlertRecord(rule.Name, rule.Severity, subject, message, now);
            _recent.Add(alert);
            if (_recent.Count > 200) _recent.RemoveRange(0, _recent.Count - 200);
            _fired++;
            fired.Add(alert);
        }
    }

    private void SendWebhook(AlertRecord alert)
    {
        if (_http is null) return;   // 单测不注入 HttpClient 时不做网络 IO
        _ = Task.Run(async () =>
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    msgtype = "text",
                    text = new { content = $"[{alert.Severity}] {alert.Rule}：{alert.Message}" },
                }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync(_webhook, content).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    _log?.Invoke($"[告警] webhook 返回 {(int)response.StatusCode}，告警本身已记录");
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[告警] webhook 发送失败（不影响告警记录）：{ex.Message}");
            }
        });
    }

    private sealed class AlertFile
    {
        public string? Webhook { get; set; }
        public List<AlertRuleDto>? Rules { get; set; }
    }

    private sealed class AlertRuleDto
    {
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public double Threshold { get; set; }
        public string? Severity { get; set; }
        public string? Event { get; set; }
        public int WindowMinutes { get; set; }
        public int CooldownMinutes { get; set; }
    }
}
