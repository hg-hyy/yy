namespace Agent.Web;

/// <summary>某用户当天的配额账。Tokens 含在途预留，Remaining 为 null 表示不限。</summary>
public sealed record QuotaSnapshot(
    string User,
    int Requests,
    long Tokens,
    long InFlightTokens,
    int LimitRequests,
    long LimitTokens,
    long? RemainingTokens,
    DateOnly Date);

/// <summary>
/// 一次 /v1/chat 的配额租约：预留下限成本，收尾时按真实 token 结算。
/// <para>不结算就 Dispose ＝ 整轮没真正发生（建会话失败 / 请求被取消），预留要还回去。</para>
/// </summary>
public sealed class QuotaLease : IDisposable
{
    private IQuotaStore? _store;
    private readonly string _leaseId;
    private int _done;

    internal QuotaLease(IQuotaStore store, string leaseId, string user, long reserved)
    {
        _store = store;
        _leaseId = leaseId;
        User = user;
        Reserved = reserved;
    }

    public string User { get; }
    public long Reserved { get; }

    /// <summary>租约 id：结算幂等键（诊断/跨进程结算用）。</summary>
    public string Id => _leaseId;

    /// <summary>按本轮真实 token 改账（可多次调，只有第一次成功生效）。</summary>
    /// <returns>
    /// false ＝ 本次结算失败（已记入 <see cref="PendingSettlements"/>，Dispose 会按"未发生"退还预留）。
    /// </returns>
    /// <remarks>
    /// ★★★ 2026-11-29（P2-26）：**先结算、成功才置 done**。
    ///
    /// <para>旧实现是"先 <c>_done=1</c>、清 <c>_store</c>，再 Settle"——Settle 抛错（磁盘满 /
    /// 库被锁 / 事务失败）时，租约已经不可重试，而预留的那 14k token 永远挂在账上：
    /// 用户当天的额度凭空少一轮，而且没有任何方式补回来（<c>SweepStale</c> 只回收"死"租约，
    /// 这条已经不在表里了）。</para>
    ///
    /// <para><b>不抛异常</b>：调用方在 run 的 <c>finally</c> 里。抛出去会跳过
    /// <c>hosted.SetActive(key,false)</c> 与 <c>channel.TryComplete()</c> ——
    /// 会话永久 active（同 key 再也发不出请求）、SSE 永不结束，比账目不准严重得多。</para>
    /// </remarks>
    public bool Complete(long inputTokens, long outputTokens)
    {
        if (Volatile.Read(ref _done) != 0) return true;

        var store = Volatile.Read(ref _store);
        if (store is null) return true;

        try
        {
            store.Settle(_leaseId, Math.Max(0, inputTokens) + Math.Max(0, outputTokens));
            Interlocked.Exchange(ref _done, 1);
            Interlocked.Exchange(ref _store, null);
            return true;
        }
        catch (Exception ex)
        {
            // 保留 _done=0 与 _store：Dispose 时按"未发生"退还预留（少记一笔，不挂账）
            Interlocked.Increment(ref _pendingSettlements);
            _lastSettlementError = ex.Message;
            return false;
        }
    }

    /// <summary>进程内累计"结算失败"次数（诊断用；<c>/v1/diagnostics</c> 暴露）。</summary>
    private static int _pendingSettlements;
    private static string? _lastSettlementError;

    public static int PendingSettlements => Volatile.Read(ref _pendingSettlements);
    public static string? LastSettlementError => _lastSettlementError;

    /// <summary>测试用：复位诊断计数。</summary>
    public static void ResetDiagnosticsForTests()
    {
        Interlocked.Exchange(ref _pendingSettlements, 0);
        _lastSettlementError = null;
    }

    /// <summary>
    /// 续租（2026-11-29，P1-10）：长任务运行期间定期调用，避免 30min 被当死租约回收。
    /// 已结算/释放后（_store 为 null）是 no-op。
    /// </summary>
    public void Touch() => Volatile.Read(ref _store)?.Touch(_leaseId);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        var store = Interlocked.Exchange(ref _store, null);

        try { store?.Release(_leaseId); }
        catch
        {
            // 释放失败只能吞：没有第二次机会（这条租约最终由 SweepStale 当死租约回收）。
            // 记一笔计数，至少让运维知道"有多轮预留是靠超时回收的"。
            Interlocked.Increment(ref _pendingSettlements);
        }
    }
}

/// <summary>
/// 按人每日配额（2026-11-26）。
///
/// <para><b>为什么预留而不是事后拒绝</b>：一句短问的固定成本就有约 14k 输入 token
/// （见 2026-11-22 实测），等模型跑完再看总量，已经烧掉了。所以先把这 14k 记上，
/// 超了就 429；收尾时再把差额换成真实值，账不会虚高。</para>
///
/// <para><b>账本可替换</b>：默认进程内（老行为）；宿主传 <see cref="SqliteQuotaStore"/>
/// 后跨重启不清零、多实例共用一份额度。预留/结算都落在同一个租约 id 上，重启后也不会双记。</para>
/// </summary>
public sealed class UserQuotaTracker
{
    /// <summary>实测的一轮固定输入成本（提示词+工具声明+技能清单），用作预留值。</summary>
    public const long DefaultEstimateTokens = 14_000;

    private readonly HostIdentity _identity;
    private readonly IQuotaStore _store;
    private readonly Func<DateOnly> _today;

    public UserQuotaTracker(HostIdentity? identity = null)
        : this(identity, () => DateOnly.FromDateTime(DateTime.Now)) { }

    /// <summary>可注入"今天"，让跨天归零能单测，不用等真实午夜。</summary>
    internal UserQuotaTracker(HostIdentity? identity, Func<DateOnly> today)
        : this(identity, new InMemoryQuotaStore(), today) { }

    /// <summary>用外部账本（SQLite）建 tracker；宿主部署传这个。</summary>
    public UserQuotaTracker(HostIdentity identity, IQuotaStore store, Func<DateOnly>? today = null)
    {
        _identity = identity ?? HostIdentity.Empty();
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
    }

    private string Today => _today().ToString("yyyy-MM-dd");

    /// <summary>尝试记一笔请求；配额不够返回 null，调用方回 429，不要硬跑。</summary>
    public QuotaLease? TryBegin(string user, long? estimateTokens = null)
    {
        var estimate = Math.Max(0, estimateTokens ?? DefaultEstimateTokens);
        var who = string.IsNullOrWhiteSpace(user) ? HostIdentity.SharedUser : user.Trim();
        var q = _identity.QuotaFor(who);
        var id = _store.TryBegin(who, Today, estimate, q.DailyRequests, q.DailyTokens);
        return id is null ? null : new QuotaLease(_store, id, who, estimate);
    }

    public QuotaSnapshot SnapshotFor(string user)
    {
        var who = string.IsNullOrWhiteSpace(user) ? HostIdentity.SharedUser : user.Trim();
        return ToSnapshot(who, _store.Snapshot(Today, [who]).FirstOrDefault());
    }

    public IReadOnlyList<QuotaSnapshot> Snapshot()
    {
        var names = new HashSet<string>(_identity.UserNames, StringComparer.OrdinalIgnoreCase);
        if (!_identity.HasUsers) names.Add(HostIdentity.SharedUser);
        return _store.Snapshot(Today, names).Select(c => ToSnapshot(c.User, c)).ToArray();
    }

    private QuotaSnapshot ToSnapshot(string user, QuotaCounter? c)
    {
        var quota = _identity.QuotaFor(user);
        var remaining = quota.DailyTokens <= 0
            ? (long?)null
            : Math.Max(0, quota.DailyTokens - (c?.Tokens ?? 0));
        return new QuotaSnapshot(user, c?.Requests ?? 0, c?.Tokens ?? 0, c?.InFlight ?? 0,
            quota.DailyRequests, quota.DailyTokens, remaining, _today());
    }
}
