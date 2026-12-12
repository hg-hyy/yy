using System.Globalization;
using System.Text;
using Core.Services;

namespace Agent.Web;

/// <summary>渲染 /metrics 所需的全部快照，一次性取齐，避免渲染期间数据自己变。</summary>
internal sealed record MetricsSnapshot(
    int Sessions,
    int MaxSessions,
    double IdleTimeoutMinutes,
    bool IdentityEnabled,
    IReadOnlyList<QuotaSnapshot> Quota,
    UsageSnapshot Usage,
    IReadOnlyDictionary<string, string> SessionUsers,
    IReadOnlyList<ResourceHolder> Resources,
    int PendingApprovals,
    int AlertsFired = 0,
    IReadOnlyList<AlertRecord>? RecentAlerts = null);

/// <summary>
/// Prometheus 文本渲染（2026-11-26）。
///
/// <para>格式是纯文本约定，不引第三方包：一个 HELP + TYPE + 若干样本就够了。
/// label 值必须转义（用户名来自 JSON 文件，可能带引号/换行），否则整条 metrics 会被 Prometheus 判为坏行。</para>
/// </summary>
internal static class MetricsRenderer
{
    public static string Render(MetricsSnapshot s)
    {
        var sb = new StringBuilder();

        Gauge(sb, "teststudio_sessions", "当前 Agent 会话实例数", s.Sessions);
        Gauge(sb, "teststudio_sessions_limit", "会话实例上限", s.MaxSessions);
        Gauge(sb, "teststudio_session_idle_timeout_minutes", "空闲超时（分钟）", s.IdleTimeoutMinutes);
        Gauge(sb, "teststudio_identity_enabled", "是否启用个人身份表", s.IdentityEnabled ? 1 : 0);
        Gauge(sb, "teststudio_pending_approvals", "等待人工答复的审批数", s.PendingApprovals);
        Counter(sb, "teststudio_alerts_fired_total", "本进程已触发的告警数", s.AlertsFired);

        // ★★★ 2026-12-07（G7）：原文写"每轮必须发全量 tools" —— **错的**。
        //   两段式路由（ToolRoutingState）每轮只发"常驻核心 + 本轮意图组"，
        //   实测 176 个工具里只发 22~39 个。这里把**实际发出去了多少**摆出来，
        //   而不是让运维按全量估成本（那会高估 4~8 倍）。
        var schema = Agent.Middlewares.ToolSchemaLedger.Snapshot();
        Counter(sb, "teststudio_tool_schema_rounds_total", "已观察的模型请求数（工具定义形状）", schema.Rounds);
        Counter(sb, "teststudio_tool_schema_changes_total",
            "会话内工具集变化次数（每次让前缀缓存从变化点起失效）", schema.Changes);
        Counter(sb, "teststudio_tool_schema_reusable_chars_total",
            "工具定义字符数累计（端点若支持跨请求复用即可省下的量，估算）", schema.ReusableChars);
        if (schema.Rounds > 0)
            Counter(sb, "teststudio_tool_schema_chars_avg",
                "平均每轮实际发出的工具定义字符数（路由后，不是全量）",
                Math.Round((double)schema.ReusableChars / schema.Rounds, 1));

        // 资源占用：按 owner 聚合 + 逐条明细（资源名可能含主机 IP，运维排障时要看得见）
        var byOwner = s.Resources.GroupBy(r => r.Owner ?? "", StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (byOwner.Length > 0)
            Counter(sb, "teststudio_resource_holds", "当前持有的资源数（按占用者）",
                byOwner.Select(g => (Label("owner", g.Key), (double)g.Count())).ToArray());

        // 用量按人聚合：会话 key 只是内部标识，运维看的是人
        var usageByUser = new Dictionary<string, (long In, long Out, int Requests)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in s.Usage.Sessions)
        {
            var user = s.SessionUsers.TryGetValue(row.Key, out var u) && !string.IsNullOrWhiteSpace(u)
                ? u : HostIdentity.SharedUser;
            usageByUser.TryGetValue(user, out var acc);
            usageByUser[user] = (acc.In + row.InputTokens, acc.Out + row.OutputTokens, acc.Requests + row.Requests);
        }

        var names = new HashSet<string>(s.Quota.Select(q => q.User), StringComparer.OrdinalIgnoreCase);
        foreach (var n in usageByUser.Keys) names.Add(n);
        var users = names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        if (users.Length > 0)
        {
            Counter(sb, "teststudio_chat_requests_total", "进程启动以来每人的对话轮数",
                users.Select(u => (Label("user", u), (double)(usageByUser.TryGetValue(u, out var v) ? v.Requests : 0))).ToArray());

            Counter(sb, "teststudio_chat_input_tokens_total", "进程启动以来每人的输入 token",
                users.Select(u => (Label("user", u), (double)(usageByUser.TryGetValue(u, out var v) ? v.In : 0))).ToArray());

            Counter(sb, "teststudio_chat_output_tokens_total", "进程启动以来每人的输出 token",
                users.Select(u => (Label("user", u), (double)(usageByUser.TryGetValue(u, out var v) ? v.Out : 0))).ToArray());

            Gauge(sb, "teststudio_quota_requests_today", "今天已用请求数",
                users.Select(u => (Label("user", u), (double)(s.Quota.FirstOrDefault(q => Same(q.User, u))?.Requests ?? 0))).ToArray());

            // -1 = 不限。Prometheus 里负的 remaining 会误导，所以不限就明确给 -1 并在 HELP 里写清楚。
            Gauge(sb, "teststudio_quota_tokens_remaining", "今天剩余 token（-1 表示不限）",
                users.Select(u => (Label("user", u), (double)(s.Quota.FirstOrDefault(q => Same(q.User, u))?.RemainingTokens ?? -1))).ToArray());
        }

        return sb.ToString();
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Label(string key, string value)
        => $"{key}=\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")}\"";

    private static void Gauge(StringBuilder sb, string name, string help, double value)
        => Sample(sb, "gauge", name, help, [(Label: "", Value: value)], value);

    private static void Gauge(StringBuilder sb, string name, string help,
        IReadOnlyList<(string Label, double Value)> rows)
        => Sample(sb, "gauge", name, help, rows);

    private static void Counter(StringBuilder sb, string name, string help, double value)
        => Sample(sb, "counter", name, help, [(Label: "", Value: value)], value);

    private static void Counter(StringBuilder sb, string name, string help,
        IReadOnlyList<(string Label, double Value)> rows)
        => Sample(sb, "counter", name, help, rows);

    private static void Sample(StringBuilder sb, string type, string name, string help,
        IReadOnlyList<(string Label, double Value)> rows, double? single = null)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        if (single is not null)
        {
            sb.Append(name).Append(' ').Append(Num(single.Value)).Append('\n');
            return;
        }
        foreach (var row in rows)
        {
            sb.Append(name);
            if (!string.IsNullOrEmpty(row.Label)) sb.Append('{').Append(row.Label).Append('}');
            sb.Append(' ').Append(Num(row.Value)).Append('\n');
        }
    }

    private static string Num(double value)
        => value.ToString("0.##########", CultureInfo.InvariantCulture);
}
