using System.Text.Json;
using A2A;
using Microsoft.Data.Sqlite;

namespace Agent.Services;

/// <summary>
/// A2A 任务的 SQLite 持久化（2026-12-01，实现官方 <see cref="ITaskStore"/>）。
///
/// <para><b>为什么必须落盘</b>：官方默认的 <see cref="InMemoryTaskStore"/> 在进程内，
/// 宿主一重启，所有 taskId 就都查不到了 —— 客户端拿着 taskId 来 <c>tasks/get</c> 只会得到
/// "not found"，长时间任务（跑一轮用例可能十几分钟）尤其难受。</para>
///
/// <para><b>为什么存 JSON 而不是拆列</b>：<see cref="AgentTask"/> 是 SDK 的模型（含 artifacts、
/// status.message、metadata 等嵌套结构），拆成关系表既要跟着 SDK 演进，又会丢字段。
/// 这里只把 <c>task_id / context_id / state / updated_at</c> 提出来做索引与过滤，
/// 整份对象放 <c>payload</c>，读写都是同一套序列化选项（对称，不会因为改名而失配）。</para>
///
/// <para><b>为什么不设 WAL</b>：数据根迁移是按"一级文件"复制的，WAL 会留下
/// <c>-wal</c>/<c>-shm</c> 两个伴生文件，迁移时容易漏（漏了就是丢最后几个事务）。
/// A2A 任务写入频率很低（一次任务几条记录），默认 journal 完全够用。</para>
/// </summary>
internal sealed class SqliteA2ATaskStore : ITaskStore
{
    /// <summary>保留的任务条数上限。超了按 updated_at 淘汰最旧的（运行中的任务不会长期滞留）。</summary>
    private const int MaxTasks = 2000;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>跨进程租约时长：拿不到续租就认为持有者已死，别人可以接管。</summary>
    public static readonly TimeSpan LockTtl = TimeSpan.FromMinutes(3);

    private readonly string _dbPath;
    private readonly Action<string>? _log;

    /// <summary>事件写入计数：每 16 次才做一次裁剪（见 <see cref="AppendEventAsync"/>）。</summary>
    private int _eventWrites;

    /// <summary>
    /// 本实例标识（进程 id + 启动时间戳）。用途有两个：
    /// ① 清理"不是本实例留下的"运行中任务（否则同数据根跑两个宿主会互删对方的活任务）；
    /// ② 跨进程锁的持有者校验（只允许释放/续租自己的锁）。
    /// </summary>
    public string InstanceId { get; } = $"{Environment.ProcessId}-{DateTime.UtcNow.Ticks}";

    public SqliteA2ATaskStore(string dbPath, Action<string>? log = null)
    {
        _dbPath = dbPath;
        _log = log;
        EnsureSchema();
    }

    /// <summary>默认位置：数据根下的 <c>a2a_tasks.db</c>（与 chat_history.db / quota.db 同级）。</summary>
    public static string DefaultPath => Path.Combine(Core.Services.DataRoot.Resolve(), "a2a_tasks.db");

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection($"Data Source={_dbPath};Default Timeout=15");
        conn.Open();
        return conn;
    }

    private void EnsureSchema()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS a2a_tasks (
                    task_id    TEXT PRIMARY KEY,
                    context_id TEXT NOT NULL,
                    state      TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    payload    TEXT NOT NULL,
                    owner      TEXT NOT NULL DEFAULT ''
                );
                CREATE INDEX IF NOT EXISTS idx_a2a_tasks_context ON a2a_tasks(context_id, updated_at DESC);

                -- 事件流：chunk 级增量。官方 resubscribe 不回放历史（终态任务直接拒绝订阅），
                -- 所以这张表的用途是"崩溃后能看到中断前产出了什么" + 我们自己按需回放。
                CREATE TABLE IF NOT EXISTS a2a_events (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    task_id    TEXT NOT NULL,
                    kind       TEXT NOT NULL,
                    text       TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_a2a_events_task ON a2a_events(task_id, id);

                -- 跨进程单流保护：同一 contextId 只允许一个宿主跑。
                CREATE TABLE IF NOT EXISTS a2a_locks (
                    context_id TEXT PRIMARY KEY,
                    owner      TEXT NOT NULL,
                    expires_at TEXT NOT NULL,
                    task_id    TEXT NOT NULL DEFAULT ''
                );
                """;
            cmd.ExecuteNonQuery();

            // ★ 老库迁移：CREATE TABLE IF NOT EXISTS **不会给已存在的表加列**，
            //   所以加了 owner 之后，旧数据根的 a2a_tasks 仍然缺这一列，
            //   表现为启动收口报 "no such column: owner"（表存在、语句全绿，最容易漏）。
            using var hasOwner = conn.CreateCommand();
            hasOwner.CommandText = "SELECT COUNT(*) FROM pragma_table_info('a2a_tasks') WHERE name = 'owner'";
            if (Convert.ToInt64(hasOwner.ExecuteScalar() ?? 0L) == 0)
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = "ALTER TABLE a2a_tasks ADD COLUMN owner TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
                _log?.Invoke("[A2A] 任务表已补 owner 列（老库迁移）");
            }

            using var hasTaskId = conn.CreateCommand();
            hasTaskId.CommandText = "SELECT COUNT(*) FROM pragma_table_info('a2a_locks') WHERE name = 'task_id'";
            if (Convert.ToInt64(hasTaskId.ExecuteScalar() ?? 0L) == 0)
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = "ALTER TABLE a2a_locks ADD COLUMN task_id TEXT NOT NULL DEFAULT ''";
                alter.ExecuteNonQuery();
                _log?.Invoke("[A2A] 锁表已补 task_id 列（老库迁移）");
            }
        }
        catch (Exception ex)
        {
            // 落盘失败不该让宿主起不来：退化成"这次会话内可用"（下面每个方法都会再抛，由调用方按失败处理）
            _log?.Invoke($"[A2A] 任务库初始化失败（任务将无法持久化）：{ex.Message}");
        }
    }

    public async Task<AgentTask?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return null;

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM a2a_tasks WHERE task_id = $id";
        cmd.Parameters.AddWithValue("$id", taskId);

        string? payload = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (string.IsNullOrEmpty(payload)) return null;

        try
        {
            return JsonSerializer.Deserialize<AgentTask>(payload, JsonOpts);
        }
        catch (Exception ex)
        {
            // 旧版本写进去的形状读不出来了：当作不存在，别让一条坏记录把整个 tasks/get 打死
            _log?.Invoke($"[A2A] 任务 {taskId} 反序列化失败，按不存在处理：{ex.Message}");
            return null;
        }
    }

    public async Task SaveTaskAsync(string taskId, AgentTask task, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskId) || task is null) return;

        string state = task.Status?.State.ToString() ?? "TASK_STATE_UNSPECIFIED";
        string contextId = task.ContextId ?? "";
        string payload = JsonSerializer.Serialize(task, JsonOpts);
        string now = DateTime.UtcNow.ToString("O");

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO a2a_tasks(task_id, context_id, state, updated_at, payload, owner)
            VALUES($id, $ctx, $state, $now, $payload, $owner)
            ON CONFLICT(task_id) DO UPDATE SET
                context_id = excluded.context_id,
                state      = excluded.state,
                updated_at = excluded.updated_at,
                payload    = excluded.payload,
                owner      = excluded.owner
            """;
        cmd.Parameters.AddWithValue("$id", taskId);
        cmd.Parameters.AddWithValue("$ctx", contextId);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.Parameters.AddWithValue("$owner", InstanceId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await PruneAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM a2a_tasks WHERE task_id = $id";
        cmd.Parameters.AddWithValue("$id", taskId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken = default)
    {
        var response = new ListTasksResponse();

        int pageSize = request?.PageSize is int size && size > 0 ? Math.Min(size, 100) : 50;
        string? contextId = string.IsNullOrWhiteSpace(request?.ContextId) ? null : request!.ContextId;
        // ★ Status 是 TaskState?：null 也会匹配 `not Unspecified`，而 Nullable.ToString() 返回 **空串**，
        //   于是 SQL 变成 state = '' → 一条都查不到。必须先判有值再判不是 Unspecified。
        string? state = request?.Status is { } status && status != TaskState.Unspecified
            ? status.ToString()
            : null;

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT payload FROM a2a_tasks
            WHERE ($ctx IS NULL OR context_id = $ctx)
              AND ($state IS NULL OR state = $state)
            ORDER BY updated_at DESC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$ctx", (object?)contextId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$state", (object?)state ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", pageSize);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string payload = reader.GetString(0);
            try
            {
                var task = JsonSerializer.Deserialize<AgentTask>(payload, JsonOpts);
                if (task is not null) response.Tasks.Add(task);
            }
            catch
            {
                // 坏记录跳过：列表接口不该因为一条读不出来就整体失败
            }
        }

        _log?.Invoke($"[A2A] tasks/list：ctx={contextId ?? "(all)"} state={state ?? "(all)"} → {response.Tasks.Count} 条");
        return response;
    }

    // ── 运行中任务：重启后收口 ───────────────────────────────────

    /// <summary>
    /// 把**别的实例**留下的运行中任务标成 FAILED（宿主重启/崩溃中断）。
    ///
    /// <para><b>为什么必须做</b>：任务表落盘后，中断的任务会永远停在 <c>WORKING</c> ——
    /// 客户端拿着 taskId 查到的永远是"还在跑"，既不能重试也没法判失败。</para>
    ///
    /// <para><b>为什么按 owner 过滤</b>：同一数据根可能跑着第二个宿主（调试/双开），
    /// 不区分 owner 就会把**对方正在跑**的任务标死。</para>
    ///
    /// <para>已产出的 artifacts 保留 —— 中断不等于没有价值，客户端至少能看到中断前的内容。</para>
    /// </summary>
    public async Task<int> RecoverOrphanedAsync(CancellationToken ct = default)
    {
        var orphans = new List<(string TaskId, string Payload)>();

        await using (var conn = Open())
        await using (var select = conn.CreateCommand())
        {
            // ★ state 列存的是**枚举名**（TaskState.Working.ToString() = "Working"），
            //   不是 proto 的 "TASK_STATE_WORKING"。两种都认，兼容早期写入与手工造的数据。
            //
            // ★★★ 2026-12-05（P1）：不能只看 `owner <> me` 就判死。
            //   同一数据根跑两个宿主（服务 + 控制台 / 双开调试 / 两个 Web UI）是受支持的部署形态，
            //   后启动的实例会把**另一个实例正在跑**的任务当成"崩溃遗留"标成 FAILED，
            //   而对方仍在继续写 artifact —— 任务状态与产出直接矛盾。
            //   判活依据：该 contextId 的跨进程锁仍由**别人**持有且未过期 ⇒ 那个实例还活着，跳过。
            //   （锁在 handler 里抢、TTL 3 分钟、60 秒续租，见 TestStudioA2AHandler。）
            select.CommandText = """
                SELECT t.task_id, t.payload FROM a2a_tasks t
                WHERE t.state IN ('Working', 'Submitted', 'TASK_STATE_WORKING', 'TASK_STATE_SUBMITTED')
                  AND t.owner <> $me
                  AND NOT EXISTS (
                      SELECT 1 FROM a2a_locks l
                      WHERE l.context_id = t.context_id
                        AND l.expires_at >= $now
                        AND l.owner <> $me
                  )
                """;
            select.Parameters.AddWithValue("$me", InstanceId);
            select.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));

            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                orphans.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (orphans.Count == 0) return 0;

        foreach (var (taskId, originalPayload) in orphans)
        {
            string payload = originalPayload;
            AgentTask? task = null;
            try { task = JsonSerializer.Deserialize<AgentTask>(originalPayload, JsonOpts); }
            catch { /* 读不出来的按原样标失败 */ }

            if (task is not null)
            {
                task.Status ??= new A2A.TaskStatus();
                task.Status.State = TaskState.Failed;
                var message = new Message
                {
                    MessageId = "msg-" + Guid.NewGuid().ToString("N")[..12],
                    Role = Role.Agent,
                    Parts = [Part.FromText("宿主重启，任务被中断（已产出的内容保留在 artifacts 里）")],
                };
                task.Status.Message = message;
                payload = JsonSerializer.Serialize(task, JsonOpts);
            }

            await using var conn = Open();
            await using var update = conn.CreateCommand();
            update.CommandText = """
                UPDATE a2a_tasks
                SET state = 'TASK_STATE_FAILED', payload = $payload, updated_at = $now
                WHERE task_id = $id
                """;
            update.Parameters.AddWithValue("$id", taskId);
            update.Parameters.AddWithValue("$payload", payload);
            update.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        _log?.Invoke($"[A2A] 收口 {orphans.Count} 个被中断的任务（宿主重启）");
        return orphans.Count;
    }

    // ── 事件流：落盘与回放 ─────────────────────────────────────

    /// <summary>
    /// 追加一条事件（chunk 级）。单个任务保留最近 <paramref name="keepPerTask"/> 条。
    /// <para>写失败只记日志：事件是诊断用的旁路，不能因为它让任务失败。</para>
    /// </summary>
    public async Task AppendEventAsync(string taskId, string kind, string text, int keepPerTask = 2000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;

        try
        {
            await using var conn = Open();

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO a2a_events(task_id, kind, text, created_at) VALUES($id, $kind, $text, $now)";
                cmd.Parameters.AddWithValue("$id", taskId);
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$text", text ?? "");
                cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // ★ 裁剪**每 16 次才做一次**：原来每个 chunk 都跑一条带子查询排序的 DELETE，
            //   长回答（几百 chunk）等于几百次 O(n log n) 排序，直接拖慢流式输出。
            //   事件是诊断用的旁路，短暂超出上限无所谓。
            if (Interlocked.Increment(ref _eventWrites) % 16 != 0) return;

            await using var prune = conn.CreateCommand();
            prune.CommandText = """
                DELETE FROM a2a_events
                WHERE task_id = $id AND id NOT IN (
                    SELECT id FROM a2a_events WHERE task_id = $id ORDER BY id DESC LIMIT $keep
                )
                """;
            prune.Parameters.AddWithValue("$id", taskId);
            prune.Parameters.AddWithValue("$keep", keepPerTask);
            await prune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[A2A] 事件落盘失败（不影响任务）：{ex.Message}");
        }
    }

    /// <summary>
    /// 按写入顺序读回某任务的事件（崩溃后诊断 / 自建回放用）。
    /// <para><paramref name="sinceId"/> 支持增量拉取：只返回 id 更大的事件，客户端记住上次的 id 即可续拉。</para>
    /// </summary>
    public async Task<IReadOnlyList<A2ATaskEvent>> LoadEventsAsync(
        string taskId, long sinceId = 0, int limit = 500, CancellationToken ct = default)
    {
        var list = new List<A2ATaskEvent>();
        if (string.IsNullOrWhiteSpace(taskId)) return list;

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, text, created_at FROM a2a_events
            WHERE task_id = $id AND id > $since
            ORDER BY id
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$id", taskId);
        cmd.Parameters.AddWithValue("$since", sinceId);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new A2ATaskEvent(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return list;
    }

    // ── 跨进程单流保护 ─────────────────────────────────────────

    /// <summary>
    /// 抢同一 contextId 的跨进程租约。
    /// <para><b>为什么进程内 <c>TryBeginActive</c> 不够</b>：同一数据根跑两个宿主（调试/双开/服务+控制台）
    /// 时，两边各自维护自己的"活跃会话表"，同一个会话会被两边同时跑，产出两份互相覆盖的历史。</para>
    /// <para>租约带 TTL：持有者崩溃后不续租，<see cref="LockTtl"/> 一到别人就能接管，
    /// 不会留下永久死锁（这是不用文件锁/Mutex 的原因 —— 那些没有超时语义）。</para>
    /// </summary>
    public async Task<bool> TryAcquireLockAsync(string contextId, CancellationToken ct = default, TimeSpan? ttl = null)
    {
        if (string.IsNullOrWhiteSpace(contextId)) return true;

        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO a2a_locks(context_id, owner, expires_at)
                VALUES($ctx, $owner, $exp)
                ON CONFLICT(context_id) DO UPDATE SET
                    owner = excluded.owner,
                    expires_at = excluded.expires_at
                WHERE a2a_locks.expires_at < $now OR a2a_locks.owner = $owner
                """;
            cmd.Parameters.AddWithValue("$ctx", contextId);
            cmd.Parameters.AddWithValue("$owner", InstanceId);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$exp", DateTime.UtcNow.Add(ttl ?? LockTtl).ToString("O"));

            // 冲突且未过期 ⇒ WHERE 不成立 ⇒ 0 行；成功插入/接管 ⇒ 1 行
            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
        }
        catch (Exception ex)
        {
            // 锁表本身出错时**放行**（fail-open）：跨进程互斥是加固，不是安全边界，
            // 因为它挂了就让所有 A2A 请求失败，代价远大于收益。
            _log?.Invoke($"[A2A] 跨进程锁获取失败，按放行处理：{ex.Message}");
            return true;
        }
    }

    /// <summary>续租（只有持有者能续）。返回 false ＝ 锁已被别人接管。</summary>
    public async Task<bool> RenewLockAsync(string contextId, CancellationToken ct = default, TimeSpan? ttl = null)
    {
        if (string.IsNullOrWhiteSpace(contextId)) return true;

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE a2a_locks SET expires_at = $exp WHERE context_id = $ctx AND owner = $owner";
        cmd.Parameters.AddWithValue("$ctx", contextId);
        cmd.Parameters.AddWithValue("$owner", InstanceId);
        cmd.Parameters.AddWithValue("$exp", DateTime.UtcNow.Add(ttl ?? LockTtl).ToString("O"));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    /// <summary>
    /// 把锁与任务 id 绑上（抢到锁之后、任务建出来时调用）。
    /// <para>用途：清理时才能判断"锁对应的任务是不是已经结束了"。没有这条绑定，
    /// 进程在 finally 之前被杀就会留下一条要等 TTL 的锁，期间同 contextId 一直被拒。</para>
    /// </summary>
    public async Task BindLockTaskAsync(string contextId, string taskId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(contextId) || string.IsNullOrWhiteSpace(taskId)) return;

        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE a2a_locks SET task_id = $task WHERE context_id = $ctx AND owner = $owner";
            cmd.Parameters.AddWithValue("$ctx", contextId);
            cmd.Parameters.AddWithValue("$task", taskId);
            cmd.Parameters.AddWithValue("$owner", InstanceId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[A2A] 锁与任务绑定失败（TTL 会兜底）：{ex.Message}");
        }
    }

    /// <summary>
    /// 清理"已经没意义"的锁，返回清理条数。启动时跑一次。
    ///
    /// <para>两类：</para>
    /// <list type="number">
    /// <item><b>已过期</b>（<c>expires_at &lt; now</c>）：持有者崩了且没续租；</item>
    /// <item><b>任务已终态</b>：锁绑定了 taskId，而那个任务已经结束 —— 说明进程在 finally
    /// 释放之前就被杀了，锁留着只会挡住同 contextId 的下一次任务。</item>
    /// </list>
    ///
    /// <para>只删**别人**的锁：自己的锁由 finally 正常释放，启动瞬间就清掉会掩盖
    /// "上一轮没释放"这个问题。</para>
    /// </summary>
    public async Task<int> PurgeStaleLocksAsync(CancellationToken ct = default)
    {
        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM a2a_locks
                WHERE owner <> $me
                  AND (
                        expires_at < $now
                     OR (task_id <> '' AND task_id IN (
                            SELECT task_id FROM a2a_tasks
                            WHERE state IN ('Completed', 'Failed', 'Canceled', 'Rejected',
                                            'TASK_STATE_COMPLETED', 'TASK_STATE_FAILED',
                                            'TASK_STATE_CANCELED', 'TASK_STATE_REJECTED')
                        ))
                  )
                """;
            cmd.Parameters.AddWithValue("$me", InstanceId);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));

            int removed = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (removed > 0) _log?.Invoke($"[A2A] 清理 {removed} 条陈旧锁");
            return removed;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[A2A] 清理陈旧锁失败（TTL 仍会兜底）：{ex.Message}");
            return 0;
        }
    }

    /// <summary>释放（只有持有者能释放，别人的锁删不掉）。</summary>
    public async Task ReleaseLockAsync(string contextId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(contextId)) return;

        try
        {
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM a2a_locks WHERE context_id = $ctx AND owner = $owner";
            cmd.Parameters.AddWithValue("$ctx", contextId);
            cmd.Parameters.AddWithValue("$owner", InstanceId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[A2A] 释放跨进程锁失败（会由 TTL 兜底）：{ex.Message}");
        }
    }

    /// <summary>
    /// 超过上限时按更新时间淘汰最旧的。用同一条连接，避免另开事务。
    /// <para>先 COUNT 再决定删不删：每次都跑 DELETE 既浪费，也容易在参数绑定时
    /// 把 `NOT IN (空集)` 判成真而清空整表（SQLite 的 `x NOT IN ()` 恒为真）。</para>
    /// </summary>
    private static async Task PruneAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM a2a_tasks";
        long count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
        if (count <= MaxTasks) return;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM a2a_tasks
            WHERE task_id NOT IN (
                SELECT task_id FROM a2a_tasks ORDER BY updated_at DESC LIMIT $keep
            )
            """;
        cmd.Parameters.AddWithValue("$keep", MaxTasks);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>一条落盘的 A2A 任务事件。<c>Id</c> 单调递增，客户端可用它做增量拉取。</summary>
internal sealed record A2ATaskEvent(long Id, string Kind, string Text, string CreatedAt);
