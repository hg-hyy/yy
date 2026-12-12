using Agent.Services;

namespace Agent.Web;

/// <summary>
/// 一条**跨进程**会话租约（2026-12-01）。
///
/// <para><b>为什么需要</b>：`hosted.TryBeginActive` 只能挡同进程内的并发 —— 它维护的是本进程的
/// 活跃会话表。而"服务 + 控制台同时开"或"两个宿主都对外提供 Web UI"时，同一个 session key
/// 会被两个进程同时驱动：两条对话线交错写进同一个 <c>SessionId</c>，历史互相污染，**且不报错**。</para>
///
/// <para><b>为什么是租约而不是锁</b>：持有者崩溃后必须能自动放开，否则那个会话永久不可用。
/// 租约带 TTL（3 分钟）+ 心跳（60 秒续一次），最坏情况只是多等一个 TTL。</para>
///
/// <para><b>fail-open</b>：租约存储本身出错时**放行**（返回一个不阻止的句柄）。
/// 跨进程互斥是加固、不是安全边界，它挂了不该让所有对话请求失败。</para>
/// </summary>
internal sealed class CrossProcessLease : IAsyncDisposable
{
    private readonly SqliteA2ATaskStore _store;
    private readonly string _resource;
    private readonly Action<string>? _log;
    private Timer? _heartbeat;
    private int _disposed;

    private CrossProcessLease(SqliteA2ATaskStore store, string resource, Action<string>? log)
    {
        _store = store;
        _resource = resource;
        _log = log;

        // 心跳：TTL 是 3 分钟，60 秒续一次。流式请求可能跑十几分钟，不能只靠首次抢到的租约。
        _heartbeat = new Timer(_ => _ = RenewAsync(), null,
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// 续租。
    ///
    /// <para>★ 2026-12-05：旧实现是 <c>_ = _store.RenewLockAsync(_resource)</c> ——
    /// 丢弃 Task 后，外层 <c>try/catch</c> **抓不到异步异常**（它只能抓同步抛出的），
    /// 返回的 <c>false</c>（锁已被另一实例接管）也被忽略。于是租约静默失效、
    /// 两个实例同时写同一个会话，日志里一个字都没有。这里两者都处理。</para>
    /// </summary>
    private async Task RenewAsync()
    {
        try
        {
            if (!await _store.RenewLockAsync(_resource).ConfigureAwait(false))
                SafeLog($"[租约] {_resource} 续租失败：已被另一实例接管（本实例的写保护已失效）");
        }
        catch (Exception ex)
        {
            SafeLog($"[租约] {_resource} 续租异常（TTL 仍会兜底）：{ex.Message}");
        }
    }

    private void SafeLog(string message)
    {
        try { _log?.Invoke(message); } catch { /* 日志失败不能影响租约 */ }
    }

    /// <summary>资源名（<c>chat:{key}</c> / A2A 的 contextId），用于日志与排障。</summary>
    public string Resource => _resource;

    /// <summary>抢租约。返回 null ＝ 已被别的实例占着（调用方应回 409）。</summary>
    public static async Task<CrossProcessLease?> TryAcquireAsync(
        SqliteA2ATaskStore store, string resource, CancellationToken ct = default, Action<string>? log = null)
    {
        if (!await store.TryAcquireLockAsync(resource, ct).ConfigureAwait(false)) return null;
        return new CrossProcessLease(store, resource, log);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var heartbeat = _heartbeat;
        _heartbeat = null;
        heartbeat?.Dispose();

        await _store.ReleaseLockAsync(_resource).ConfigureAwait(false);
    }
}
