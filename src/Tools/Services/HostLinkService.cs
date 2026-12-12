using Core.Models;

namespace Tools.Services;

/// <summary>
/// 把「部署/SSH 档案」<see cref="HostTarget"/> 与「监控档案」<see cref="HostConfig"/> 接起来。
///
/// <para><b>为什么需要它</b>：这是两个独立集合、两套字段、两个入口（部署页「+ 添加主机」
/// 与 监控页「添加主机」）。同一台机器要配两遍，配了监控没配 SSH 时 agent 会说"没有主机"；
/// 而两者之间没有任何关联键——只有 <c>Ip</c> / <c>Host</c> 这两个裸字符串。</para>
///
/// <para><b>关联键怎么定</b>：以 <c>ip:port</c> 归一化后的稳定 Id 为准
/// （<see cref="StableId"/>）。用随机 Id 的问题是：删掉重加就换 id ⇒ 落盘的历史接不上。
/// 用 ip:port 推导 ⇒ 同一台机器永远同一个 id，历史连续。</para>
/// </summary>
public static class HostLinkService
{
    /// <summary>监控端口默认值（node_exporter）。</summary>
    public const int DefaultMonitorPort = 9100;

    /// <summary>
    /// 由 <c>ip:port</c> 推导稳定 Id（FNV-1a，跨进程稳定；<c>string.GetHashCode</c> 不能用于落盘）。
    /// 前缀 h 表"host"，方便和旧数据里随机生成的 8 位 id 区分。
    /// </summary>
    public static string StableId(string? ip, int port)
    {
        string key = $"{(ip ?? string.Empty).Trim().ToLowerInvariant()}:{(port > 0 ? port : DefaultMonitorPort)}";

        const uint offset = 2166136261;
        const uint prime = 16777619;
        uint hash = offset;
        foreach (char c in key)
        {
            hash ^= c;
            hash *= prime;
        }
        return "h" + hash.ToString("x8");
    }

    /// <summary>找同一台机器对应的监控条目：先按稳定 Id，再按 ip+port，最后按 ip。</summary>
    public static HostConfig? FindMonitorEntry(HostTarget target, IEnumerable<HostConfig> monitors)
    {
        if (target is null || monitors is null) return null;

        int port = target.MonitorPort > 0 ? target.MonitorPort : DefaultMonitorPort;
        string id = StableId(target.Ip, port);
        string ip = (target.Ip ?? string.Empty).Trim();

        var list = monitors.ToList();
        return list.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(m => SameHost(m, ip) && m.Port == port)
            ?? list.FirstOrDefault(m => SameHost(m, ip));
    }

    /// <summary>
    /// 由部署档案派生（或更新）监控条目。返回被创建/更新的对象，调用方负责放回集合。
    /// <para>已存在时只在必要字段上覆盖，不动采集间隔、模式、Prometheus 地址等用户设置。</para>
    /// </summary>
    public static HostConfig EnsureMonitorEntry(HostTarget target, IList<HostConfig> monitors)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(monitors);

        int port = target.MonitorPort > 0 ? target.MonitorPort : DefaultMonitorPort;
        var existing = FindMonitorEntry(target, monitors);

        if (existing is not null)
        {
            existing.Host = target.Ip?.Trim() ?? existing.Host;
            existing.Port = port;
            existing.IsEnabled = target.MonitorEnabled;
            if (!string.IsNullOrWhiteSpace(target.DeviceName)) existing.Name = target.DeviceName.Trim();
            return existing;
        }

        var created = new HostConfig
        {
            Id = StableId(target.Ip, port),
            Host = target.Ip?.Trim() ?? string.Empty,
            Port = port,
            Name = string.IsNullOrWhiteSpace(target.DeviceName) ? target.Ip?.Trim() : target.DeviceName.Trim(),
            OsType = MonitorOsText(target.Os),
            IsEnabled = target.MonitorEnabled,
        };

        monitors.Add(created);
        return created;
    }

    /// <summary>反向：由监控条目找部署/SSH 档案（按 IP，其次按设备名）。</summary>
    public static HostTarget? FindTarget(HostConfig monitor, IEnumerable<HostTarget> targets)
    {
        if (monitor is null || targets is null) return null;

        string host = (monitor.Host ?? string.Empty).Trim();
        var list = targets.ToList();

        return list.FirstOrDefault(t => string.Equals(t.Ip?.Trim(), host, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(t => string.Equals(t.DeviceName?.Trim(), (monitor.Name ?? string.Empty).Trim(),
                                                     StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>系统枚举 → 监控页用的文本（那边是自由字符串，默认 "Linux"）。</summary>
    public static string MonitorOsText(HostOs os) => os switch
    {
        HostOs.Win => "Windows",
        _ => "Linux",
    };

    private static bool SameHost(HostConfig monitor, string ip)
        => !string.IsNullOrWhiteSpace(ip)
           && string.Equals((monitor.Host ?? string.Empty).Trim(), ip, StringComparison.OrdinalIgnoreCase);
}
