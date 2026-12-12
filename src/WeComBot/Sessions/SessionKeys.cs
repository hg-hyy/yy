namespace WeComBot.Sessions;

/// <summary>
/// 会话 key：<c>(tenant, 会话) → agent key</c>。
///
/// <para><b>为什么不能用全局单例</b>：一个 agent 实例有会话历史、插话队列、审批状态。
/// 全群共用一个 = A 群的对话会出现在 B 群、A 的审批卡会卡住 B 的回答。所以必须按会话隔离。</para>
///
/// <para><b>为什么单聊用 userid 而不是 chatid</b>：官方文档写明 <c>chatid</c> "仅群聊类型时返回"。
/// 单聊时拿不到 chatid，用 <c>dm:{userid}</c> 才能保证"同一个人单聊 = 同一个会话"。</para>
///
/// <para><b>为什么带 tenant</b>：yy 可能同时接多个企业（或测试/生产两套机器人），
/// 不带租户前缀时两个企业的同 chatid 会撞到一起。</para>
/// </summary>
public static class SessionKeys
{
    public const string Prefix = "wecom:";

    /// <summary>
    /// 群聊：<c>wecom:{tenant}:group:{chatId}</c>；单聊：<c>wecom:{tenant}:dm:{userId}</c>。
    /// <para><paramref name="tenant"/> 允许为 null（单机器人部署时常见），回落成 <c>default</c>。</para>
    /// </summary>
    public static string For(string? tenant, Protocol.MsgCallback msg)
    {
        var t = Normalize(tenant);

        if (msg.IsGroup && !string.IsNullOrWhiteSpace(msg.ChatId))
            return $"{Prefix}{t}:group:{msg.ChatId}";

        return $"{Prefix}{t}:dm:{msg.UserId}";
    }

    /// <summary>是不是本网关生成的 key（用于防止把 IM 会话与桌面/Web 会话混用）。</summary>
    public static bool IsWeComKey(string? key)
        => key is not null && key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>租户名清洗：只留字母数字，避免 key 里出现分隔符导致解析歧义。</summary>
    private static string Normalize(string? tenant)
    {
        if (string.IsNullOrWhiteSpace(tenant)) return "default";

        var sb = new System.Text.StringBuilder(tenant.Length);
        foreach (var c in tenant)
        {
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (c is '-' or '_') sb.Append(c);
        }
        return sb.Length == 0 ? "default" : sb.ToString();
    }
}
