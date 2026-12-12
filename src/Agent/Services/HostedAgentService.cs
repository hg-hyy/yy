using Core.Interfaces;
using System.Collections.Concurrent;

namespace Agent.Services;

/// <summary>
/// <see cref="IHostedAgentService"/> 的实现：一个 key 一个 Agent 实例。
///
/// <para><b>并发语义</b>：<c>GetOrCreate</c> 用 <see cref="Lazy{T}"/> 保证"同一 key 只构造一次"，
/// 并发请求拿到的是同一个实例（不重复建链、不重复读配置）。不同 key 完全隔离。
/// </para>
///
/// <para><b>为什么实例不能共用</b>：<c>AgentService</c> 内部持有会话历史、流式状态、
/// 插话队列（Steer/Notify）。两个 UI 共用一个实例，A 的插话会打进 B 的回合 —— 这是
/// "多人同时用"翻车的根源，所以隔离粒度必须到 key。</para>
///
/// <para><b>上限与淘汰</b>（2026-11-22，30 人级共用）：实例原先**只增不减** ——
/// 只有显式 <c>Remove</c> 或进程重启才释放。30 人每天开几个新会话，实例数就线性涨，
/// 每个人带着 chatClient/工具表/MCP 客户端，最后 OOM。现在超上限时按 LRU 淘汰，
/// 并且**跳过正在干活的那一轮**（<see cref="SetActive"/> 标记）——
/// 只按"最后访问时间"淘汰会把跑了半小时的部署任务直接掐断。</para>
/// </summary>
public sealed class HostedAgentService : IHostedAgentService, IDisposable
{
    /// <summary>登记表容量上限。30 人级共用下 64 个会话实例够用（每人 2 个活跃会话）。</summary>
    public int MaxSessions { get; set; } = 64;

    /// <summary>空闲多久算"可以淘汰"（被 LRU 命中且超过此值优先淘汰）。</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>诊断出口；为空则写控制台（宿主的 HostLog 也写控制台）。</summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// 实例被**淘汰**（不是显式 Remove）时的回调（2026-11-22）。
    /// <para>Web 层用它清掉该会话的用量计数 —— 不清的话 <c>/v1/usage</c> 会一直列着
    /// 已经不存在的会话（数据不错，但会让人以为"这个会话还活着"）。</para>
    /// </summary>
    public Action<string>? OnEvicted { get; set; }

    /// <summary>一个登记项：实例 + 最后访问时间 + 是否正在执行一轮。</summary>
    private sealed class Entry(Lazy<IAgentService> agent)
    {
        public Lazy<IAgentService> Agent { get; } = agent;

        private long _lastTouchedTicks = DateTime.UtcNow.Ticks;
        private int _active;

        public DateTimeOffset LastTouched => new(Interlocked.Read(ref _lastTouchedTicks), TimeSpan.Zero);

        public bool Active => Volatile.Read(ref _active) == 1;

        public void Touch() => Interlocked.Exchange(ref _lastTouchedTicks, DateTime.UtcNow.Ticks);

        public void MarkActive(bool active) => Volatile.Write(ref _active, active ? 1 : 0);

        /// <summary>从空闲(0)原子抢到运行(1)；已是运行则返回 false（2026-11-29，P1-8）。</summary>
        public bool TryMarkActive()
            => Interlocked.CompareExchange(ref _active, 1, 0) == 0;
    }

    private readonly ConcurrentDictionary<string, Entry> _agents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 已摘出登记表、但"暂时不能释放"的实例（重建发生在流式输出中）。
    ///
    /// <para>★★★ 2026-11-29(P2-33)：旧实现只在**下一次** Replace/Remove/DisposeAll 时补释放 ——
    /// 如果那之后再没换过模型、也没删过会话，这个实例就永远挂着（连同它的 MCP 连接、
    /// HttpClient、临时目录）。而且 Flush 是无条件的：下一次 Replace 可能在上一轮还没跑完时
    /// 就把实例 Dispose 掉。现在每条记"谁、什么时候退休"：
    /// ① 该会话的 run 结束（<see cref="SetActive"/> 传 false）立刻释放；
    /// ② 或者退休超过 <see cref="PendingReleaseGrace"/> 后由后续操作顺带释放。</para>
    /// </summary>
    private readonly ConcurrentQueue<PendingRelease> _pendingRelease = new();

    private sealed record PendingRelease(string Key, IAgentService Agent, DateTimeOffset RetiredAt);

    /// <summary>推迟释放的最长等待（等 run 结束）。超时后只在下一次操作时回收，不主动定时。</summary>
    public TimeSpan PendingReleaseGrace { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>在途的异步释放（P2-19：停机要等它们，否则进程一停 Dispose 就被掐断）。</summary>
    private readonly ConcurrentQueue<Task> _releaseTasks = new();

    public IReadOnlyCollection<string> Keys => _agents.Keys.ToList();

    public int Count => _agents.Count;

    public IAgentService GetOrCreate(string key, Func<IAgentService> factory)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key 不能为空", nameof(key));

        var entry = _agents.GetOrAdd(key, _ => new Entry(new Lazy<IAgentService>(factory, LazyThreadSafetyMode.ExecutionAndPublication)));
        entry.Touch();

        // 超上限才动手：常态不付逐条遍历的代价；当前 key 一定不淘汰（刚拿到就要用）
        Trim(key);

        try
        {
            return entry.Agent.Value;
        }
        catch
        {
            // 构造失败就把占位删掉，否则这个 key 永远拿到一个坏 Lazy
            _agents.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            throw;
        }
    }

    public bool TryGet(string key, out IAgentService? agent)
    {
        agent = null;
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (!_agents.TryGetValue(key, out var entry) || !entry.Agent.IsValueCreated) return false;

        entry.Touch();
        agent = entry.Agent.Value;
        return true;
    }

    public IAgentService Replace(string key, Func<IAgentService> factory, bool releaseOld = true)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("key 不能为空", nameof(key));

        // 上一轮被推迟的实例，此时多半已经跑完，先补释放再换新的
        FlushPendingReleases();

        if (_agents.TryRemove(key, out var old) && old.Agent.IsValueCreated)
        {
            if (releaseOld) Release(old.Agent.Value);
            else _pendingRelease.Enqueue(new PendingRelease(key, old.Agent.Value, DateTimeOffset.UtcNow));
        }

        return GetOrCreate(key, factory);
    }

    public void SetActive(string key, bool active)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (_agents.TryGetValue(key, out var entry)) entry.MarkActive(active);

        // ★ 这一轮结束了 ⇒ 该 key 上被推迟释放的旧实例现在真的没人用了，立刻回收
        if (!active) FlushPendingReleases(force: true, key: key);
    }

    /// <summary>该 key 是否正在跑一轮（2026-11-29，P1-14）。未知 key 返回 false。</summary>
    public bool IsActive(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return _agents.TryGetValue(key, out var entry) && entry.Active;
    }

    /// <summary>原子抢占运行态（2026-11-29，P1-8）。未知 key 返回 false。</summary>
    public bool TryBeginActive(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return _agents.TryGetValue(key, out var entry) && entry.TryMarkActive();
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        FlushPendingReleases();
        return RemoveCore(key, out _);
    }

    public void DisposeAll()
    {
        foreach (var key in _agents.Keys.ToList())
            RemoveCore(key, out _);

        FlushPendingReleases(force: true);

        // ★ 2026-11-29(P2-19)：同步接口只能**有限等待**异步释放。
        //   旧实现只 fire-and-forget，SCM 停服务时进程被掐断 ⇒ 最后一批 Dispose 丢失
        //   （MCP 连接、HTTP 客户端、临时目录都可能没关）。
        var pending = DrainAllReleaseTasks();
        if (pending.Count == 0) return;

        if (!Task.WhenAll(pending).Wait(ReleaseTimeout))
            LastReleaseTimedOut = true;   // 不抛：停机路径抛异常会让 SCM 报"停止失败"并强杀
    }

    /// <summary>
    /// 等所有实例释放完成（宿主停机用）。超时不抛，记 <see cref="LastReleaseTimedOut"/>。
    ///
    /// <para>为什么要有异步版本：<c>AgentService</c> 只实现 <c>IAsyncDisposable</c>，
    /// 同步 <c>DisposeAll</c> 只能"启动 + 限时等"，而 <c>MCP</c>/<c>HttpClient</c> 的异步关闭
    /// 在慢磁盘/慢网上经常超过几秒。停机链路用这个，才能真的等到。</para>
    /// </summary>
    public async Task DisposeAllAsync()
    {
        foreach (var key in _agents.Keys.ToList())
            RemoveCore(key, out _);

        FlushPendingReleases(force: true);

        var pending = DrainAllReleaseTasks();
        if (pending.Count == 0) return;

        try
        {
            await Task.WhenAll(pending).WaitAsync(ReleaseTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            LastReleaseTimedOut = true;
        }
        catch
        {
            // 单个释放失败不影响其余：Task 内部已逐个 catch
        }
    }

    /// <summary>释放等待上限（同步接口与异步接口共用）。</summary>
    public static TimeSpan ReleaseTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>上一次 DisposeAll 是否超时（停机日志里报告未完成项）。</summary>
    public bool LastReleaseTimedOut { get; private set; }

    public void Dispose() => DisposeAll();

    /// <summary>摘掉并释放一个 key（不含 <see cref="FlushPendingReleases"/>，避免递归）。</summary>
    private bool RemoveCore(string key, out IAgentService? released)
    {
        released = null;
        if (!_agents.TryRemove(key, out var entry)) return false;

        if (entry.Agent.IsValueCreated)
        {
            released = entry.Agent.Value;
            Release(released);
        }

        return true;
    }

    /// <summary>
    /// 超出上限时淘汰：按最后访问时间升序，**跳过正在执行一轮的**与当前 key。
    /// 先淘汰空闲超过 <see cref="IdleTimeout"/> 的；仍超量则纯 LRU 兜底（不允许无限增长）。
    /// </summary>
    private void Trim(string? protectedKey)
    {
        if (_agents.Count <= MaxSessions) return;

        var now = DateTimeOffset.UtcNow;

        // ★★★ 2026-11-29(P1-7)：**正在构造的 Entry 不可淘汰**。旧实现只看 !Active，
        //   而 GetOrCreate 里 Trim 发生在 entry.Agent.Value（构造）之前——A 正在构造时若
        //   B 触发 Trim，会把 A 的占位摘掉；A 构造完成后仍被返回给调用方，但它已不在登记表，
        //   SetActive/DisposeAll 都找不到它，可能泄漏并绕过 active-run 保护（已复现）。
        //   条件加 IsValueCreated：只有**构造完成**的实例才能被淘汰。
        var candidates = _agents
            .Where(kv => !kv.Value.Active
                         && kv.Value.Agent.IsValueCreated
                         && !string.Equals(kv.Key, protectedKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Value.LastTouched)
            .ToList();

        var excess = _agents.Count - MaxSessions;

        foreach (var kv in candidates)
        {
            if (excess <= 0) break;
            if (!RemoveCore(kv.Key, out _)) continue;

            excess--;

            try { OnEvicted?.Invoke(kv.Key); } catch { /* 清理失败不影响淘汰 */ }

            var idle = now - kv.Value.LastTouched;
            LogLine(idle >= IdleTimeout
                ? $"[会话] 淘汰实例 {kv.Key}（空闲 {idle.TotalMinutes:F0} 分钟，上限 {MaxSessions}）"
                : $"[会话] 淘汰最久未用的实例 {kv.Key}（{idle.TotalMinutes:F0} 分钟前访问，已达上限 {MaxSessions}）");
        }
    }

    private void LogLine(string message)
    {
        try
        {
            if (Log != null) Log(message);
            else Console.WriteLine(message);
        }
        catch
        {
            // 日志失败不该影响淘汰结果
        }
    }

    /// <param name="force">true = 不等宽限期（run 已结束 / 停机）。</param>
    /// <param name="key">非空 = 只处理这个会话的（别的会话可能还在跑）。</param>
    private void FlushPendingReleases(bool force = false, string? key = null)
    {
        if (!_pendingRelease.IsEmpty)
        {
            var now = DateTimeOffset.UtcNow;
            var keep = new List<PendingRelease>();

            while (_pendingRelease.TryDequeue(out var item))
            {
                var mine = key is null || string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase);
                if (mine && (force || now - item.RetiredAt >= PendingReleaseGrace))
                {
                    LogLine($"[会话] 释放推迟的旧实例（{item.Key}）");
                    Release(item.Agent);
                }
                else
                {
                    keep.Add(item);
                }
            }

            foreach (var item in keep) _pendingRelease.Enqueue(item);
        }

        DrainCompletedReleaseTasks();
    }

    /// <summary>运行期顺手清掉已完成的释放任务（停机时由 <see cref="DrainAllReleaseTasks"/> 全取）。</summary>
    private void DrainCompletedReleaseTasks()
    {
        if (_releaseTasks.Count < 32) return;

        var keep = new List<Task>();
        while (_releaseTasks.TryDequeue(out var task))
        {
            if (!task.IsCompleted) keep.Add(task);
        }
        foreach (var task in keep) _releaseTasks.Enqueue(task);
    }

    /// <summary>取出全部未完成的释放任务（停机等待用）。</summary>
    private List<Task> DrainAllReleaseTasks()
    {
        var pending = new List<Task>();
        while (_releaseTasks.TryDequeue(out var task))
            pending.Add(task);
        return pending;
    }

    /// <summary>
    /// 释放一个已经脱离登记表的实例。
    /// <para><b>★ 必须判 <see cref="IAsyncDisposable"/></b>：<c>AgentService</c> 实现的是
    /// <c>IAsyncDisposable</c>，只写 <c>as IDisposable</c> 会静默漏掉所有实例 ——
    /// 表现就是"每次切模型都留下一个没人释放的 AgentService"。</para>
    /// <para>放到线程池执行且吞掉异常：释放失败不该让"换实例"整体失败，也不该阻塞 UI 线程
    /// （在 UI 线程上同步等 DisposeAsync 有死锁风险）。</para>
    /// <para>★ 2026-11-29(P2-19)：返回的 Task 会记进 <c>_releaseTasks</c>，
    /// 这样停机时能等它完成——不记账的 fire-and-forget 等于"进程一停就丢 Dispose"。</para>
    /// </summary>
    private void Release(IAgentService agent)
    {
        // 同步释放（IDisposable）：就地做完 —— 快，且调用方（会话删除、单测）能立刻观察到结果
        if (agent is not IAsyncDisposable asyncDisposable)
        {
            try { (agent as IDisposable)?.Dispose(); } catch { }
            return;
        }

        var task = Task.Run(async () =>
        {
            try
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // 已脱离登记表，释放失败只影响句柄回收，不影响功能
            }
        });

        _releaseTasks.Enqueue(task);
    }
}
