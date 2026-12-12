using Microsoft.Data.Sqlite;

namespace Agent.Web;

/// <summary>某用户某一天的账（Tokens 含在途预留）。</summary>
public sealed record QuotaCounter(string User, int Requests, long Tokens, long InFlight);

/// <summary>
/// 配额账的后端。进程内实现用于桌面/单测；SQLite 实现用于宿主（跨重启、跨实例共享一份额度）。
/// </summary>
public interface IQuotaStore : IDisposable
{
    /// <summary>原子预留一笔；超限时返回 null。返回租约 id 供幂等结算。</summary>
    string? TryBegin(string user, string day, long estimate, int limitRequests, long limitTokens);

    /// <summary>按真实 token 结算（预留 → actual），只能生效一次。</summary>
    void Settle(string leaseId, long actual);

    /// <summary>整轮没跑起来：撤销预留与这一次请求，只能生效一次。</summary>
    void Release(string leaseId);

    /// <summary>
    /// 续租（2026-11-29，P1-10）：把租约的最后活动时间刷成现在，避免长任务（&gt;30min 的跑用例/
    /// 长推理）被 <c>SweepStale</c> 当死租约回收，导致结束时无法补记真实 token、配额被绕过。
    /// 租约已不存在（已被回收/结算）时静默忽略。
    /// </summary>
    void Touch(string leaseId);

    /// <summary>读某天若干个用户的账；没记录的用户也返回一条 0。</summary>
    IReadOnlyList<QuotaCounter> Snapshot(string day, IEnumerable<string> users);
}

/// <summary>进程内账本（保持旧行为：重启清零）。</summary>
public sealed class InMemoryQuotaStore : IQuotaStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, Counter>> _days = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string User, string Day, long Reserved)> _leases = new(StringComparer.Ordinal);

    public string? TryBegin(string user, string day, long estimate, int limitRequests, long limitTokens)
    {
        lock (_gate)
        {
            var c = CounterOf(day, user);
            if (limitRequests > 0 && c.Requests + 1 > limitRequests) return null;
            if (limitTokens > 0 && c.Tokens + estimate > limitTokens) return null;

            c.Requests++;
            c.Tokens += estimate;
            c.InFlight += estimate;
            var id = Guid.NewGuid().ToString("N");
            _leases[id] = (user, day, estimate);
            return id;
        }
    }

    public void Settle(string leaseId, long actual)
    {
        lock (_gate)
        {
            if (!_leases.Remove(leaseId, out var lease)) return;
            var c = CounterOf(lease.Day, lease.User);
            c.InFlight = Math.Max(0, c.InFlight - lease.Reserved);
            c.Tokens = Math.Max(0, c.Tokens - lease.Reserved) + Math.Max(0, actual);
        }
    }

    public void Release(string leaseId)
    {
        lock (_gate)
        {
            if (!_leases.Remove(leaseId, out var lease)) return;
            var c = CounterOf(lease.Day, lease.User);
            c.Requests = Math.Max(0, c.Requests - 1);
            c.InFlight = Math.Max(0, c.InFlight - lease.Reserved);
            c.Tokens = Math.Max(0, c.Tokens - lease.Reserved);
        }
    }

    // 进程内账本没有陈旧回收（重启即清零），续租是 no-op。
    public void Touch(string leaseId) { }

    public IReadOnlyList<QuotaCounter> Snapshot(string day, IEnumerable<string> users)
    {
        lock (_gate)
        {
            var names = new HashSet<string>(users, StringComparer.OrdinalIgnoreCase);
            if (_days.TryGetValue(day, out var rows))
                foreach (var row in rows.Keys) names.Add(row);

            return names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(name =>
                {
                    Counter? c = null;
                    if (rows is not null && rows.TryGetValue(name, out var found)) c = found;
                    return new QuotaCounter(name, c?.Requests ?? 0, c?.Tokens ?? 0, c?.InFlight ?? 0);
                }).ToArray();
        }
    }

    public void Dispose() { }

    private Counter CounterOf(string day, string user)
    {
        if (!_days.TryGetValue(day, out var rows)) _days[day] = rows = new Dictionary<string, Counter>(StringComparer.OrdinalIgnoreCase);
        if (!rows.TryGetValue(user, out var c)) rows[user] = c = new Counter();
        return c;
    }

    private sealed class Counter
    {
        public int Requests;
        public long Tokens;
        public long InFlight;
    }
}

/// <summary>
/// SQLite 账本。两个宿主只要指向同一个数据根，就共享同一份日额度 —— 多实例不会再各发一份。
///
/// <para><b>为什么一次请求一条租约</b>：预留与结算之间可能跨进程重启。租约行让结算幂等，
/// 也能把"进程被杀、永远没结算"的预留按超时回收（否则额度会被永久占住）。</para>
///
/// <para><b>并发</b>：每笔预留用 <c>BEGIN IMMEDIATE</c> 拿写锁，检查额度与记账在同一事务里。
/// 库切 WAL，连接设 busy_timeout，避免两个人同时跑时后到的报 database is locked。</para>
/// </summary>
public sealed class SqliteQuotaStore : IQuotaStore
{
    /// <summary>租约超过这个时长还没结算，就当作进程被杀，回收预留。</summary>
    public static readonly TimeSpan StaleLeaseTimeout = TimeSpan.FromMinutes(30);

    private readonly string _dbPath;
    private readonly Func<DateTimeOffset> _now;

    public SqliteQuotaStore(string dbPath, Func<DateTimeOffset>? now = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath)) throw new ArgumentException("配额库路径不能为空。", nameof(dbPath));
        _dbPath = Path.GetFullPath(dbPath);
        _now = now ?? (() => DateTimeOffset.Now);

        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var conn = Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL;";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS quota_daily (
                    user TEXT NOT NULL COLLATE NOCASE,
                    day TEXT NOT NULL,
                    requests INTEGER NOT NULL DEFAULT 0,
                    tokens INTEGER NOT NULL DEFAULT 0,
                    in_flight INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (user, day)
                );
                CREATE TABLE IF NOT EXISTS quota_leases (
                    id TEXT PRIMARY KEY,
                    user TEXT NOT NULL,
                    day TEXT NOT NULL,
                    reserved INTEGER NOT NULL,
                    created TEXT NOT NULL,
                    settled INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS idx_quota_leases_stale ON quota_leases(settled, created);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public string? TryBegin(string user, string day, long estimate, int limitRequests, long limitTokens)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        SweepStale(conn, tx);

        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT requests, tokens FROM quota_daily WHERE user=$u AND day=$d";
            read.Parameters.AddWithValue("$u", user);
            read.Parameters.AddWithValue("$d", day);
            using var r = read.ExecuteReader();
            if (r.Read())
            {
                var requests = r.GetInt32(0);
                var tokens = r.GetInt64(1);
                if (limitRequests > 0 && requests + 1 > limitRequests) return null;
                if (limitTokens > 0 && tokens + estimate > limitTokens) return null;
            }
        }

        var id = Guid.NewGuid().ToString("N");
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO quota_leases(id, user, day, reserved, created, settled)
                VALUES ($id, $u, $d, $n, $t, 0);
                INSERT INTO quota_daily(user, day, requests, tokens, in_flight)
                VALUES ($u, $d, 1, $n, $n)
                ON CONFLICT(user, day) DO UPDATE SET
                    requests = requests + 1,
                    tokens = tokens + excluded.tokens,
                    in_flight = in_flight + excluded.in_flight;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$u", user);
            cmd.Parameters.AddWithValue("$d", day);
            cmd.Parameters.AddWithValue("$n", Math.Max(0, estimate));
            cmd.Parameters.AddWithValue("$t", _now().ToString("O"));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return id;
    }

    public void Settle(string leaseId, long actual) => Finish(leaseId, Math.Max(0, actual), release: false);

    public void Release(string leaseId) => Finish(leaseId, 0, release: true);

    public IReadOnlyList<QuotaCounter> Snapshot(string day, IEnumerable<string> users)
    {
        var names = new HashSet<string>(users, StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT user, requests, tokens, in_flight FROM quota_daily WHERE day=$d";
            cmd.Parameters.AddWithValue("$d", day);
            using var r = cmd.ExecuteReader();
            while (r.Read()) names.Add(r.GetString(0));
        }

        return names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Select(name =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT requests, tokens, in_flight FROM quota_daily WHERE user=$u AND day=$d";
            cmd.Parameters.AddWithValue("$u", name);
            cmd.Parameters.AddWithValue("$d", day);
            using var r = cmd.ExecuteReader();
            return r.Read()
                ? new QuotaCounter(name, r.GetInt32(0), r.GetInt64(1), r.GetInt64(2))
                : new QuotaCounter(name, 0, 0, 0);
        }).ToArray();
    }

    public void Dispose() { }

    private void Finish(string leaseId, long actual, bool release)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        string user = "", day = "";
        long reserved = 0;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT user, day, reserved FROM quota_leases WHERE id=$id AND settled=0";
            read.Parameters.AddWithValue("$id", leaseId);
            using var r = read.ExecuteReader();
            if (!r.Read()) return;   // 已结算/不存在：幂等收口
            user = r.GetString(0); day = r.GetString(1); reserved = r.GetInt64(2);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = release
                ? """
                  UPDATE quota_daily SET requests=MAX(0, requests-1),
                      tokens=MAX(0, tokens-$n), in_flight=MAX(0, in_flight-$n)
                  WHERE user=$u AND day=$d;
                  """
                : """
                  UPDATE quota_daily SET tokens=MAX(0, tokens-$n)+$a,
                      in_flight=MAX(0, in_flight-$n)
                  WHERE user=$u AND day=$d;
                  """;
            cmd.Parameters.AddWithValue("$n", reserved);
            cmd.Parameters.AddWithValue("$a", actual);
            cmd.Parameters.AddWithValue("$u", user);
            cmd.Parameters.AddWithValue("$d", day);
            cmd.ExecuteNonQuery();

            cmd.CommandText = "UPDATE quota_leases SET settled=1 WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", leaseId);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>续租：把 created（充作"最后活动时间"）刷成现在（2026-11-29，P1-10）。</summary>
    public void Touch(string leaseId)
    {
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            SweepStale(conn, tx);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE quota_leases SET created=$t WHERE id=$id AND settled=0";
            cmd.Parameters.AddWithValue("$t", _now().ToString("O"));
            cmd.Parameters.AddWithValue("$id", leaseId);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
        catch { /* 续租失败不影响任务本身；最坏是长任务被当陈旧回收（回到旧行为） */ }
    }

    private void SweepStale(SqliteConnection conn, SqliteTransaction tx)
    {
        // 进程被杀时预留会永远挂着；超过 30 分钟就还回去（正常一轮远短于此）。
        var cutoff = _now() - StaleLeaseTimeout;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id, user, day, reserved FROM quota_leases
            WHERE settled=0 AND created < $t;
            """;
        cmd.Parameters.AddWithValue("$t", cutoff.ToString("O"));

        var stale = new List<(string Id, string User, string Day, long Reserved)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) stale.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));

        foreach (var item in stale)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE quota_daily SET requests=MAX(0, requests-1),
                    tokens=MAX(0, tokens-$n), in_flight=MAX(0, in_flight-$n)
                WHERE user=$u AND day=$d;
                UPDATE quota_leases SET settled=1 WHERE id=$id;
                """;
            upd.Parameters.AddWithValue("$n", item.Reserved);
            upd.Parameters.AddWithValue("$u", item.User);
            upd.Parameters.AddWithValue("$d", item.Day);
            upd.Parameters.AddWithValue("$id", item.Id);
            upd.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False;Default Timeout=5");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return conn;
    }
}
