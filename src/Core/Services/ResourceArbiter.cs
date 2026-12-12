using System.Collections.Concurrent;

namespace Core.Services;

/// <summary>
/// 资源占用者（2026-11-21）：AsyncLocal 里的"我现在代表谁"。
///
/// <para>为什么需要它：Web 端一个进程服务多个人，工具与服务的调用栈里没有"用户"这个参数
/// （也不可能给 106 个工具都加一个 owner 形参）。用 <see cref="AsyncLocal{T}"/> 在请求入口
/// 立一个作用域，异步链路天然继承——工具、部署、执行队列都能读到"是谁在动这台机器"。</para>
///
/// <para>默认值 <c>desktop</c>：WPF 面板与后台调度都在这里跑，语义是"本机操作者"。</para>
/// </summary>
public static class ResourceOwner
{
    public const string Desktop = "desktop";

    private static readonly AsyncLocal<string?> CurrentOwner = new();

    public static string Current => CurrentOwner.Value ?? Desktop;

    /// <summary>在作用域内把所有者换成 <paramref name="owner"/>；Dispose 恢复原值。</summary>
    public static IDisposable Scope(string? owner)
    {
        var previous = CurrentOwner.Value;
        CurrentOwner.Value = string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentOwner.Value = previous;
        }
    }
}

/// <summary>资源当前被谁占着（用于报错与诊断）。</summary>
public sealed record ResourceHolder(
    string Resource,
    string Owner,
    DateTimeOffset AcquiredAt,
    DateTimeOffset ExpiresAt,
    int Depth,
    string? Note)
{
    /// <summary>已占用时长（秒）。</summary>
    public int HeldSeconds => (int)Math.Max(0, (DateTimeOffset.UtcNow - AcquiredAt).TotalSeconds);

    /// <summary>给用户/模型看的一句话。</summary>
    public string Describe() =>
        $"「{Resource}」被 {Owner} 占用（已 {HeldSeconds}s，最长 {Math.Max(0, (int)(ExpiresAt - AcquiredAt).TotalSeconds)}s）"
        + (string.IsNullOrWhiteSpace(Note) ? "" : $"：{Note}");
}

/// <summary>
/// 资源占用租约：<c>using</c> 结束即释放；<see cref="Renew"/> 续期。
/// </summary>
public sealed class ResourceLease : IDisposable
{
    private readonly ResourceArbiter _arbiter;
    private bool _disposed;

    internal ResourceLease(ResourceArbiter arbiter, string id, string resource, string owner, TimeSpan ttl)
    {
        _arbiter = arbiter;
        Id = id;
        Resource = resource;
        Owner = owner;
        ExpiresAt = DateTimeOffset.UtcNow + ttl;
    }

    /// <summary>租约 id：释放时校验，避免"别人替我释放"。</summary>
    public string Id { get; }

    public string Resource { get; }

    public string Owner { get; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>续期（长任务在循环里调用，避免 TTL 到点被别人抢走）。</summary>
    public void Renew(TimeSpan? ttl = null) => ExpiresAt = _arbiter.Renew(Id, ttl);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _arbiter.Release(Id);
    }
}

/// <summary>
/// 进程内资源仲裁（2026-11-21）。
///
/// <para><b>它解决什么</b>：Web 端多人同时用时，真正会互相踩的不是对话，而是
/// 「跑用例」「部署到同一台主机」「同一套浏览器引擎」这类**独占资源**。
/// 没有仲裁时现象是"两个人都以为自己在下命令，结果互相打断/结果归属错"。</para>
///
/// <para><b>它不解决什么</b>：不隔离配置与工具集（那是 AppContext 的活）。仲裁只负责
/// "同一时刻只让一个人动这块资源，并且让另一个人**立刻知道是谁在动、等了多久**"。</para>
///
/// <para><b>三条硬约束</b>：</para>
/// <list type="number">
/// <item>同一个 owner 可重入（深度计数），否则嵌套调用（部署里再调部署）会自己把自己锁死；</item>
/// <item>释放必须校验租约 id，杜绝"超时后旧租约把新持有者的锁解掉"；</item>
/// <item>TTL 是兜底：持有者异常退出（异常路径没走到 Dispose）时，到点自动失效。</item>
/// </list>
/// </summary>
public sealed class ResourceArbiter
{
    private sealed class Entry
    {
        public required string Id { get; init; }
        public required string Owner { get; init; }
        public required DateTimeOffset AcquiredAt { get; init; }
        public DateTimeOffset ExpiresAt { get; set; }
        public int Depth { get; set; }
        public string? Note { get; set; }
    }

    /// <summary>进程级默认实例（工具/服务/宿主都用它）。</summary>
    public static ResourceArbiter Default { get; } = new();

    private readonly ConcurrentDictionary<string, Entry> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>资源名建议：<c>test-exec</c> / <c>deploy:&lt;安装路径&gt;</c> / <c>host:&lt;主机&gt;</c> / <c>browser</c>。</summary>
    public bool TryAcquire(string resource, out ResourceLease? lease, string? owner = null,
        TimeSpan? ttl = null, string? note = null)
    {
        lease = null;
        if (string.IsNullOrWhiteSpace(resource)) return false;

        owner = string.IsNullOrWhiteSpace(owner) ? ResourceOwner.Current : owner.Trim();
        var lifetime = ttl ?? TimeSpan.FromMinutes(30);

        while (true)
        {
            EvictExpired(resource);

            if (!_held.TryGetValue(resource, out var existing))
            {
                var entry = new Entry
                {
                    Id = Guid.NewGuid().ToString("N")[..10],
                    Owner = owner,
                    AcquiredAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow + lifetime,
                    Depth = 1,
                    Note = note,
                };
                if (_held.TryAdd(resource, entry))
                {
                    lease = new ResourceLease(this, entry.Id, resource, owner, lifetime);
                    return true;
                }
                continue;   // 有人抢先，重来一次
            }

            if (string.Equals(existing.Owner, owner, StringComparison.OrdinalIgnoreCase))
            {
                // 重入：同一 owner 加深一层，释放要等到对应次数归零
                existing.Depth++;
                existing.ExpiresAt = DateTimeOffset.UtcNow + lifetime;
                if (!string.IsNullOrWhiteSpace(note)) existing.Note = note;
                lease = new ResourceLease(this, existing.Id, resource, owner, lifetime);
                return true;
            }

            return false;   // 被别人占着
        }
    }

    /// <summary>拿不到就抛，异常里带"谁在占、多久了"。</summary>
    public ResourceLease Acquire(string resource, string? owner = null, TimeSpan? ttl = null, string? note = null)
    {
        if (TryAcquire(resource, out var lease, owner, ttl, note) && lease is not null)
        {
            return lease;
        }

        var holder = WhoHolds(resource);
        throw new InvalidOperationException(
            holder is null
                ? $"资源「{resource}」正被占用，请稍后重试。"
                : $"{holder.Describe()}。请等它结束，或让对方中断后再试。");
    }

    public ResourceHolder? WhoHolds(string resource)
    {
        if (string.IsNullOrWhiteSpace(resource)) return null;
        EvictExpired(resource);
        if (!_held.TryGetValue(resource, out var entry)) return null;

        return new ResourceHolder(resource, entry.Owner, entry.AcquiredAt, entry.ExpiresAt, entry.Depth, entry.Note);
    }

    /// <summary>当前全部占用快照（诊断/接口用）。</summary>
    public IReadOnlyList<ResourceHolder> Snapshot()
    {
        foreach (var resource in _held.Keys.ToList()) EvictExpired(resource);

        return _held
            .Select(kv => new ResourceHolder(kv.Key, kv.Value.Owner, kv.Value.AcquiredAt,
                kv.Value.ExpiresAt, kv.Value.Depth, kv.Value.Note))
            .OrderBy(holder => holder.Resource, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal DateTimeOffset Renew(string leaseId, TimeSpan? ttl)
    {
        foreach (var (resource, entry) in _held)
        {
            if (!string.Equals(entry.Id, leaseId, StringComparison.Ordinal)) continue;

            var next = DateTimeOffset.UtcNow + (ttl ?? TimeSpan.FromMinutes(30));
            entry.ExpiresAt = next;
            return next;
        }
        return DateTimeOffset.UtcNow;
    }

    internal void Release(string leaseId)
    {
        foreach (var (resource, entry) in _held)
        {
            if (!string.Equals(entry.Id, leaseId, StringComparison.Ordinal)) continue;

            // 重入场景：只有最外层释放才真的摘掉
            if (entry.Depth > 1)
            {
                entry.Depth--;
                return;
            }

            _held.TryRemove(new KeyValuePair<string, Entry>(resource, entry));
            return;
        }
    }

    /// <summary>强制清空（仅测试与"全部停止"这类兜底用）。</summary>
    public void ReleaseAll(string? owner = null)
    {
        foreach (var (resource, entry) in _held)
        {
            if (owner is not null && !string.Equals(entry.Owner, owner, StringComparison.OrdinalIgnoreCase))
                continue;
            _held.TryRemove(new KeyValuePair<string, Entry>(resource, entry));
        }
    }

    private void EvictExpired(string resource)
    {
        if (!_held.TryGetValue(resource, out var entry)) return;
        if (entry.ExpiresAt > DateTimeOffset.UtcNow) return;

        // 到点即失效：持有者多半是异常退出没走到释放（TTL 是兜底，不是正常路径）
        _held.TryRemove(new KeyValuePair<string, Entry>(resource, entry));
    }
}
