using Core.Services;
using Core.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Agent.Services;

public enum BackgroundJobState
{
    /// <summary>已登记,等并发槽位.</summary>
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    /// <summary>进程重启时还停在 Running —— 结果未知,不能当成功也不能当失败.</summary>
    Interrupted,
}

/// <summary>一次后台作业的快照(可序列化,索引文件与 UI 共用).</summary>
public sealed class BackgroundJob
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "search";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("state")] public BackgroundJobState State { get; set; } = BackgroundJobState.Queued;
    [JsonPropertyName("startedAt")] public DateTime StartedAt { get; set; } = DateTime.Now;
    [JsonPropertyName("finishedAt")] public DateTime? FinishedAt { get; set; }
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("error")] public string? Error { get; set; }
    /// <summary>完整结果文件(摘要之外的内容在磁盘上,模型按需读).</summary>
    [JsonPropertyName("resultPath")] public string? ResultPath { get; set; }

    [JsonIgnore] public bool IsFinished => State is BackgroundJobState.Succeeded
        or BackgroundJobState.Failed or BackgroundJobState.Cancelled or BackgroundJobState.Interrupted;

    [JsonIgnore] public double ElapsedSeconds => ((FinishedAt ?? DateTime.Now) - StartedAt).TotalSeconds;

    public string ToMarkdown(int maxSummary = 800)
    {
        var sb = new StringBuilder();
        sb.Append($"- [{Id}] {Title} · {State} · {ElapsedSeconds:F0}s");
        if (!string.IsNullOrWhiteSpace(Error)) sb.Append($" · {Error}");
        if (!string.IsNullOrWhiteSpace(Summary))
        {
            var text = Summary.Trim();
            sb.Append('\n').Append(text.Length > maxSummary ? text[..maxSummary] + "…" : text);
        }
        if (!string.IsNullOrWhiteSpace(ResultPath)) sb.Append($"\n  完整结果：{ResultPath}");
        return sb.ToString();
    }
}

/// <summary>作业体返回的东西:给模型看的摘要 + 需要落盘的完整文本(可为空).</summary>
public sealed record BackgroundJobResult(string Summary, string? FullText = null);

/// <summary>
/// 真·后台作业:脱离当前这一轮跑,跑完把结果投进收件箱并广播.
///
/// <para><b>与 <c>IBackgroundTaskService</c> 的区别(很容易搞混,一混就白做)</b>:
/// 那个是**界面登记表**——任务体仍在 UI 上下文里以 async 方式跑,目的是"有个角标能看能取消";
/// 它一旦随窗口/会话结束就没了.这里是**执行体也搬走**(<see cref="Task.Run(Func{Task})"/>),
/// 目的是让"本轮结束"与"任务结束"彻底解耦.两者不是替代关系:前者管可见性,后者管存活.</para>
///
/// <para><b>为什么 Task.Run 不传令牌</b>:传了的话,"派出后立刻取消"会让任务体一次都不跑
/// (令牌在调度前就已取消)⇒ 收尾逻辑不执行 ⇒ 快照永远停在"运行中".
/// 令牌只在任务体内部被检查,由它自己走完取消收尾.</para>
///
/// <para><b>为什么结果落文件而不是全塞进通知</b>:一次 rg 命中几千行,通知塞满会:
/// ① 把下一轮的上下文挤爆;② 让"通知"变成"结果"后,模型不再去核实.
/// 通知只带摘要与路径,模型要细节自己读——这条和副作用账本同一套纪律.</para>
/// </summary>
public sealed class BackgroundJobService
{
    /// <summary>并发上限.rg 是 IO 密集,但同时开 10 个会把磁盘抢死,主链的路由都变慢.</summary>
    public const int MaxConcurrent = 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ConcurrentDictionary<string, BackgroundJob> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancels = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots = new(MaxConcurrent, MaxConcurrent);
    private readonly Core.Services.SharedWorkspace? _workspace;
    private readonly string? _rootDir;
    /// <summary>收件箱目录.**与作业目录分开**:同名的两个 root 会让通知落到一个没人读的抽屉里.</summary>
    private readonly string? _noticesRoot;
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);
    private readonly object _loadGate = new();
    private readonly Action<string, string>? _log;

    /// <summary>作业进入终态(含取消/失败/中断)时触发.<b>在后台线程上触发</b>,订阅方自己切线程.</summary>
    public event Action<BackgroundJob>? Completed;

    public BackgroundJobService(
        Core.Services.SharedWorkspace? workspace = null,
        string? jobsRootDir = null,
        string? noticesRootDir = null,
        Action<string, string>? log = null)
    {
        _workspace = workspace;
        _rootDir = jobsRootDir;
        _noticesRoot = noticesRootDir;
        _log = log;
    }

    public BackgroundJob Start(
        string? sessionId, string kind, string title,
        Func<CancellationToken, Task<BackgroundJobResult>> work)
    {
        var job = new BackgroundJob
        {
            Id = NewId(),
            SessionId = sessionId,
            Kind = string.IsNullOrWhiteSpace(kind) ? "job" : kind.Trim(),
            Title = (title ?? "").Trim(),
            State = BackgroundJobState.Queued,
            StartedAt = DateTime.Now,
        };

        _jobs[job.Id] = job;
        var cts = new CancellationTokenSource();
        _cancels[job.Id] = cts;
        SaveIndex(sessionId);

        // 不传 cts.Token:见类注释(取消在任务体内部检查,收尾必须跑得到)
        _ = Task.Run(() => RunAsync(job, work, cts));
        return job;
    }

    private async Task RunAsync(
        BackgroundJob job, Func<CancellationToken, Task<BackgroundJobResult>> work, CancellationTokenSource cts)
    {
        var acquired = false;
        try
        {
            await _slots.WaitAsync(cts.Token).ConfigureAwait(false);
            acquired = true;

            if (cts.IsCancellationRequested)
            {
                Finish(job, BackgroundJobState.Cancelled, "已取消（尚未开始）");
                return;
            }

            job.State = BackgroundJobState.Running;
            job.StartedAt = DateTime.Now;
            SaveIndex(job.SessionId);

            var result = await work(cts.Token).ConfigureAwait(false);

            if (cts.IsCancellationRequested)
            {
                Finish(job, BackgroundJobState.Cancelled, "已取消（结果不完整）", result.FullText);
                return;
            }

            var path = WriteResult(job, result.FullText);
            Finish(job, BackgroundJobState.Succeeded, result.Summary, result.FullText, path);
        }
        catch (OperationCanceledException)
        {
            Finish(job, BackgroundJobState.Cancelled, "已取消");
        }
        catch (Exception ex)
        {
            Finish(job, BackgroundJobState.Failed, $"失败：{ex.Message}", null);
        }
        finally
        {
            if (acquired) _slots.Release();
            _cancels.TryRemove(job.Id, out _);
            cts.Dispose();
        }
    }

    private void Finish(BackgroundJob job, BackgroundJobState state, string summary, string? fullText = null, string? resultPath = null)
    {
        job.State = state;
        job.FinishedAt = DateTime.Now;
        job.Summary = summary ?? "";
        job.Error = state == BackgroundJobState.Failed ? summary : null;
        job.ResultPath ??= resultPath;

        SaveIndex(job.SessionId);

        // ① 黑板:给"之后任何一轮"的主动读取留一份(拉取式,不占常驻 token)
        //   ★ 分区传 null:黑板在本项目是**单块白板**(见 AgentFactory._sharedWorkspace 的注释),
        //     主 Agent 的 ReadWorkspace 恒读 __default__ 桶.这里按会话分区等于写进一个没人读的抽屉.
        try
        {
            if (_workspace is not null && state == BackgroundJobState.Succeeded)
                _workspace.Post(null, $"bgjob/{job.Id}", job.ToMarkdown(1500), $"job:{job.Kind}");
        }
        catch (Exception ex) { _log?.Invoke("BackgroundJob", $"写黑板失败（不影响通知）：{ex.Message}"); }

        // ② 收件箱:跨轮次的推送通道(本轮已结束时靠它把 agent 叫回来)
        try
        {
            Core.Services.AgentNoticeInbox.Post(
                job.SessionId, job.Kind, job.Title,
                BuildNoticeBody(job), wake: state == BackgroundJobState.Succeeded,
                rootDir: _noticesRoot,
                // 用 jobId 当通知 id:叫醒路径投过之后能精确 ack 掉,
                // 否则本轮开头补投会再讲一遍同一件事(用户看到重复汇报).
                id: job.Id);
        }
        catch (Exception ex) { _log?.Invoke("BackgroundJob", $"投递通知失败：{ex.Message}"); }

        _log?.Invoke("BackgroundJob",
            $"[{job.Id}] {job.Title} → {state}（{job.ElapsedSeconds:F0}s）");

        // ③ 广播:界面据此放音,弹气泡,叫醒 agent
        try { Completed?.Invoke(job); }
        catch (Exception ex) { _log?.Invoke("BackgroundJob", $"完成广播异常（已忽略）：{ex.Message}"); }
    }

    private static string BuildNoticeBody(BackgroundJob job)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"任务：{job.Title}");
        sb.AppendLine($"状态：{job.State} · 用时 {job.ElapsedSeconds:F0}s");
        if (!string.IsNullOrWhiteSpace(job.Summary)) sb.AppendLine(job.Summary.Trim());
        if (!string.IsNullOrWhiteSpace(job.ResultPath)) sb.Append($"完整结果：{job.ResultPath}");
        return sb.ToString().TrimEnd();
    }

    public BackgroundJob? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.Trim();

        if (_jobs.TryGetValue(key, out var job)) return job;

        // 索引还没加载(通常是新进程刚起来,还没人按会话查过)——把现有的都读进来再试一次.
        // 不这么做的话,"重启后查上次的任务"永远是 null,而那正是这一步存在的理由.
        EnsureLoadedAll();
        return _jobs.TryGetValue(key, out job) ? job : null;
    }

    public bool Cancel(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (!_cancels.TryGetValue(id.Trim(), out var cts)) return false;
        try { cts.Cancel(); return true; } catch { return false; }
    }

    /// <summary>最近作业(新的在前).跨会话查时按 sessionId 过滤;null = 全部.</summary>
    public IReadOnlyList<BackgroundJob> Recent(string? sessionId, int max = 10)
    {
        EnsureLoaded(sessionId);
        return _jobs.Values
            .Where(j => sessionId is null || string.Equals(j.SessionId, sessionId, StringComparison.Ordinal))
            .OrderByDescending(j => j.StartedAt)
            .Take(Math.Max(1, max))
            .ToList();
    }

    /// <summary>
    /// 是否有未完成的作业.<paramref name="sessionId"/> 为 <c>null</c> 表示**全部会话**
    /// ——与 <see cref="Recent"/> 的口径保持一致(旧实现把 null 当"只查 SessionId 为 null 的作业",
    /// 与 Recent 的 null=全部 相反,同一个参数两种含义是最容易埋雷的一类 API).
    /// </summary>
    public bool HasRunning(string? sessionId)
    {
        if (sessionId is null) EnsureLoadedAll(); else EnsureLoaded(sessionId);
        return _jobs.Values.Any(j => !j.IsFinished
            && (sessionId is null || string.Equals(j.SessionId, sessionId, StringComparison.Ordinal)));
    }

    private static string NewId() => "bg-" + Guid.NewGuid().ToString("N")[..8];

    // ── 持久化 ────────────────────────────────────────────────────────────────
    // 存活跨进程:用户关掉再开,仍能看到"上次有几个任务跑过,结果在哪".
    // Running → Interrupted 是必须的第三态:它既不是成功也不是失败,重跑前必须先核实.

    private string DirOf(string? sessionId)
    {
        var key = string.IsNullOrWhiteSpace(sessionId) ? "__default__" : sessionId!.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) key = key.Replace(c, '_');
        var root = _rootDir ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "bgjobs");
        return Path.Combine(root, key);
    }

    private string IndexPath(string? sessionId) => Path.Combine(DirOf(sessionId), "index.json");

    private string JobsRoot => _rootDir ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "bgjobs");

    private void EnsureLoaded(string? sessionId)
    {
        var dir = DirOf(sessionId);
        lock (_loadGate) EnsureLoadedByDir(dir);
    }

    /// <summary>跨会话加载:<see cref="Find"/> 只拿到 jobId,不知道该去哪个会话目录找.</summary>
    private void EnsureLoadedAll()
    {
        try
        {
            if (!Directory.Exists(JobsRoot)) return;
            foreach (var dir in Directory.GetDirectories(JobsRoot))
                lock (_loadGate) EnsureLoadedByDir(dir);
        }
        catch (Exception ex) { _log?.Invoke("BackgroundJob", $"扫作业目录失败（忽略历史）：{ex.Message}"); }
    }

    /// <summary>调用方必须已持有 <see cref="_loadGate"/>.</summary>
    private void EnsureLoadedByDir(string dir)
    {
        if (!_loaded.Add(dir)) return;

        try
        {
            var path = Path.Combine(dir, "index.json");
            if (!File.Exists(path)) return;

            var list = JsonSerializer.Deserialize<List<BackgroundJob>>(File.ReadAllText(path), JsonOptions) ?? [];
            foreach (var job in list)
            {
                if (job.State == BackgroundJobState.Running)
                {
                    job.State = BackgroundJobState.Interrupted;
                    job.Summary = "进程重启时该任务仍在运行：结果未知，重跑前先核实是否已有产物。";
                }
                _jobs.TryAdd(job.Id, job);
            }
        }
        catch (Exception ex)
        {
            // ★ 2026-11-17:读失败要把"已加载"标记撤掉.否则索引恰好被占用一次,
            //   这个会话的历史就**永久**不再尝试加载(后续 SaveIndex 还会拿空历史覆盖索引).
            _loaded.Remove(dir);
            _log?.Invoke("BackgroundJob", $"读作业索引失败（忽略历史）：{ex.Message}");
        }
    }

    private void SaveIndex(string? sessionId)
    {
        try
        {
            var dir = DirOf(sessionId);
            Directory.CreateDirectory(dir);

            List<BackgroundJob> list;
            // ★★★ 2026-11-17:两处必须一起待在锁里——
            //   ① 先 EnsureLoadedByDir:索引还没加载时 `_jobs` 里只有本次新建的作业,
            //      直接写盘会把**历史索引整份冲掉**(结果文件还在,但"重启后还能查到上次任务"
            //      这个功能立刻失效,而且没有任何报错).
            //   ② 同一会话的多个作业几乎同时进终态时会并发写盘;tmp 名字固定 ⇒ 一个写一半被另一个
            //      覆盖,File.Move 抛异常被 catch 吞掉 ⇒ 索引静默漏掉一次状态更新.
            lock (_loadGate)
            {
                EnsureLoadedByDir(dir);
                list = _jobs.Values
                    .Where(j => string.Equals(j.SessionId, sessionId, StringComparison.Ordinal))
                    .OrderByDescending(j => j.StartedAt)
                    .Take(50)                       // 索引只留最近 50 条,结果文件不受影响
                    .ToList();
            }

            var path = IndexPath(sessionId);
            var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);   // 原子替换:半份索引比没有索引更难查
        }
        catch (Exception ex) { _log?.Invoke("BackgroundJob", $"写作业索引失败（不影响任务）：{ex.Message}"); }
    }

    private string? WriteResult(BackgroundJob job, string? fullText)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return null;
        try
        {
            var dir = DirOf(job.SessionId);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{job.Id}.txt");
            File.WriteAllText(path, fullText, new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex)
        {
            _log?.Invoke("BackgroundJob", $"写结果文件失败（摘要仍在通知里）：{ex.Message}");
            return null;
        }
    }
}
