using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Helpers;

namespace Core.Services;

/// <summary>任务整体状态.<see cref="Interrupted"/> 是必须存在的第三态.</summary>
public enum TaskRunStatus
{
    /// <summary>已登记,还没开始.</summary>
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,

    /// <summary>
    /// 进程重启时还停在 <see cref="Running"/>.
    /// <para>它既不是成功也不是失败:结果未知.重跑前必须先核实有没有留下产物——
    /// 这正是"靠日志推"永远给不出的那个状态.</para>
    /// </summary>
    Interrupted,
}

/// <summary>一步的状态.</summary>
public enum TaskStepStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Skipped,
}

/// <summary>一步.</summary>
public sealed class TaskStep
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("status")] public TaskStepStatus Status { get; set; } = TaskStepStatus.Pending;
    /// <summary>尝试次数(1 = 第一次).重试计在这里,不写在正文里.</summary>
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
    [JsonPropertyName("startedAt")] public DateTime? StartedAt { get; set; }
    [JsonPropertyName("endedAt")] public DateTime? EndedAt { get; set; }
    /// <summary>失败码(<c>ToolErrorCode</c> 的字符串形态),便于按类统计.</summary>
    [JsonPropertyName("errorCode")] public string? ErrorCode { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    /// <summary>产物路径/标识.这是"重跑前先核实"最需要的东西.</summary>
    [JsonPropertyName("artifacts")] public List<string> Artifacts { get; set; } = [];

    /// <summary>
    /// 这一步的**进度备注**（覆盖式，不是流水）。
    ///
    /// <para>★ 2026-12-02（用例执行接账）：长流程跑到一半崩了，账要能回答"断在第几条"。
    /// 用 <see cref="Artifacts"/> 装进度不行——它按内容去重且有 20 条上限，
    /// 而最需要的那条（最新进度）恰好会在超限后被静默丢掉。</para>
    ///
    /// <para>与 <see cref="Error"/> 的区别：Error 是"为什么失败"，Note 是"现在到哪了"；
    /// 崩溃恢复时 Error 可能为空，但 Note 还留着最后一句进度。</para>
    /// </summary>
    [JsonPropertyName("note")] public string? Note { get; set; }
}

/// <summary>
/// 一次**长任务**的持久状态(2026-11-18,审计 P1-2).
///
/// <para><b>与 Todo 的分工</b>(两者别混,混了就都不可信):Todo 是**给人看的清单**
/// (今天要做什么,随手改);这里是**一次执行的账**(哪一步,第几次,失败码,产物在哪).
/// 长任务进度过去只能靠读会话日志推,而日志回答不了两个问题:
/// ① 现在卡在第几步;② 这一步已经试过几次,上次留下了什么.</para>
///
/// <para><b>为什么必须有第三态</b>:进程在"某步正在跑"时退出,那一步既没成功也没失败.
/// 把它记成失败 ⇒ 模型会重跑并重复副作用;记成成功 ⇒ 谎报完成.所以只能是
/// <see cref="TaskRunStatus.Interrupted"/>,指令是"先核实产物".</para>
///
/// <para><b>为什么一个任务一个文件 + 原子替换</b>:与项目里所有"坏数据返回空"的教训同源——
/// 半截 JSON 的表现是"任务凭空消失".单文件还让"读一个任务的完整状态"是一次 IO.</para>
///
/// <para><b>★ 2026-12-02 跨源版本号</b>(审计 P1-2 的后半条):原子只保证"读不到半截 JSON",
/// 不保证"不覆盖别人刚写进去的东西".同一份账会被**两个进程**写(桌面端 + Web 宿主共用一个
/// 数据根),也会被同进程的子 Agent / 后台作业写.所以每次写回都带版本比对
/// (<see cref="VersionedFile"/>):<c>revision</c> 不等就是"我读的那份过期了",
/// 这时**一个字都不写**,重读再决定.见 <see cref="Mutate"/> 的重试与
/// <see cref="Save"/> 的返回值.</para>
///
/// <para>两处配套的不变量:① 任何一条账都记着"最后是谁在推进它"(<see cref="TaskRecord.Owner"/>)——
/// 否则"启动恢复"会把**别人正在跑**的任务判成中断;② <c>observedAt</c> 记下"这一版是基于
/// 什么时候读到的那份快照写的",用于排障(写出去了但时间对不上 = 有人在中间改过).</para>
/// </summary>
public static class TaskStateStore
{
    public const int SchemaVersion = 1;

    /// <summary>一份账被并发写时的最大重试次数（重读 → 重改 → 再写）.</summary>
    public const int MaxMutateAttempts = 3;

    /// <summary>保留天数(任务账不是判决书,过期就没意义了).</summary>
    public const int RetentionDays = 30;

    /// <summary>单任务步骤上限:防止模型把"每一步"拆成两百条,把文件与上下文都撑爆.</summary>
    public const int MaxSteps = 50;

    /// <summary>每步产物上限.</summary>
    public const int MaxArtifactsPerStep = 20;

    private const int MaxTitleChars = 200;
    private const int MaxErrorChars = 400;
    private const int MaxArtifactChars = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object Gate = new();
    private static readonly Dictionary<string, object> FileLocks = new(StringComparer.Ordinal);
    private static int _cleaned;

    /// <summary>测试与门禁用：换掉落盘根目录（默认与其它运行日志同根）。</summary>
    public static string? RootOverride { get; set; }

    /// <summary>
    /// 测试与门禁用：替换"那个进程还活着吗"的真实探测。
    /// <para>不替换的话，"另一个活进程正在跑"这条分支只能靠真起一个进程来验，
    /// 那样用例要么慢要么不稳。产品代码**不看**这个钩子（默认为 null ⇒ 用 <see cref="ProcessIdentity.IsAlive"/>）。</para>
    /// </summary>
    public static Func<ProcessIdentity, bool>? ProcessAliveOverride { get; set; }

    /// <summary>
    /// 测试与门禁用：在"改完、还没写回"之间插一刀，模拟**另一个进程此刻写入了同一份账**。
    /// <para>版本冲突的重试路径没有这个钩子就只能靠"两个线程抢时序"来验，而那种用例的失败
    /// 一半是巧合。产品代码**不看**它（默认 null）。</para>
    /// </summary>
    public static Action<string>? BeforeMutateSaveForTests { get; set; }

    public static string Root =>
        RootOverride ?? Path.Combine(Core.Services.DataRoot.Resolve(), "logs", "tasks");

    public static string PathFor(string taskId) => Path.Combine(Root, Safe(taskId) + ".json");

    // ── 写 ───────────────────────────────────────────────────────────────

    /// <summary>新建任务.<paramref name="steps"/> 为空时建一个"整体一步"的任务.</summary>
    public static TaskRecord Create(
        string taskId, string title, string? sessionId = null, string kind = "task",
        IEnumerable<string>? steps = null, IEnumerable<string>? artifacts = null)
    {
        var now = DateTime.Now;
        var record = new TaskRecord
        {
            Version = SchemaVersion,
            Id = Require(taskId, nameof(taskId)),
            Title = Cap(title, MaxTitleChars),
            Kind = string.IsNullOrWhiteSpace(kind) ? "task" : Cap(kind, 40),
            SessionId = sessionId,
            Status = TaskRunStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            // ★ 基线是"它必须还不存在"（VersionStamp.None：没有版本、也没有读的时刻）。
            //   落盘时如果同号文件已经在，版本比对直接拦下——不许悄悄覆盖别人那份账。
            ObservedStamp = VersionStamp.None,
        };

        var titles = (steps ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Take(MaxSteps).ToList();
        if (titles.Count == 0) titles.Add(string.IsNullOrWhiteSpace(title) ? "执行" : title);

        for (int i = 0; i < titles.Count; i++)
            record.Steps.Add(new TaskStep { Id = "s" + (i + 1), Title = Cap(titles[i], MaxTitleChars) });

        if (artifacts is not null) AddArtifacts(record.Steps[0], artifacts);

        if (!Save(record))
            throw new InvalidOperationException(
                $"任务号 [{record.Id}] 建账失败：同号的任务已经存在，或落盘被占用。换一个号再建，不要覆盖别人的账。");

        return record;
    }

    public static TaskRecord? Load(string taskId)
    {
        try
        {
            var path = PathFor(taskId);
            if (!File.Exists(path)) return null;

            var text = AtomicFile.ReadAllTextOrNull(path);
            if (string.IsNullOrWhiteSpace(text)) return null;

            var record = JsonSerializer.Deserialize<TaskRecord>(text, JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.Id)) return null;

            // ★ 读到的这一刻就是"我看到的版本"：后面写回时拿它比对。
            record.ObservedStamp = new VersionStamp(record.Revision, DateTime.Now);
            return record;
        }
        catch
        {
            // 单份坏了就当没有这一份:任务账读失败绝不能影响主流程
            return null;
        }
    }

    /// <summary>
    /// 最近的任务账（资源树列示 / 控制台用）：按 <c>updatedAt</c> 倒序，最多 <paramref name="limit"/> 条。
    ///
    /// <para>★ 2026-12-02：任务账此前只活在文件里（`TaskList` 工具能查，界面上看不到）——
    /// 用户问"刚才那个任务跑完没"只能去问模型。资源树要列它，就需要一个"读全部、按时间排"的入口。</para>
    ///
    /// <para>三条口径：① 单份坏了跳过（不能让一个坏文件把整个列表打空）；
    /// ② 目录不存在返回空（新装机器还没跑过任务）；③ **绝不抛**。</para>
    /// </summary>
    public static IReadOnlyList<TaskRecord> ListRecent(int limit = 50)
    {
        try
        {
            var dir = Root;
            if (!Directory.Exists(dir)) return [];

            var list = new List<TaskRecord>();
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
            {
                var record = Load(Path.GetFileNameWithoutExtension(file));
                if (record is not null) list.Add(record);
            }

            return list
                .OrderByDescending(r => r.UpdatedAt)
                .Take(Math.Max(1, limit))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 整份写回。**写之前先比版本**：我读到的 <c>revision</c> 与磁盘上的不一致，
    /// 一个字都不写并返回 false（调用方应该重读再决定，而不是再写一次）。
    /// <para>返回 false 的三种情况：版本冲突 / 文件已被删 / IO 失败。任务账是辅助证据，
    /// 调用方通常只需要记一条日志，不必区分。</para>
    /// </summary>
    /// </summary>
    public static bool Save(TaskRecord record) => TrySave(record) == WriteOutcome.Written;

    private static WriteOutcome TrySave(TaskRecord record)
    {
        if (record is null || string.IsNullOrWhiteSpace(record.Id)) return WriteOutcome.Failed;

        try
        {
            CleanupOnce();

            lock (LockFor(record.Id))
            {
                var expected = record.ObservedStamp;
                var now = DateTime.Now;

                record.UpdatedAt = now;
                // 落盘的 observedAt = "这一版是基于什么时候读到的那份写的"。排障用：
                // 时间远早于 updatedAt 说明这次写回中间隔了很久（长步骤），此时版本仍能核对就说明没人插过手。
                record.ObservedAt = expected.At == default ? now : expected.At;
                record.Owner = ProcessIdentity.Current;

                var outcome = VersionedFile.Write(PathFor(record.Id), record, expected, JsonOptions);

                // 写成功 ⇒ 我手上这份就是最新版（同一对象再 Save 一次不该被自己判成冲突）
                if (outcome == WriteOutcome.Written)
                    record.ObservedStamp = new VersionStamp(record.Revision, now);

                return outcome;
            }
        }
        catch
        {
            return WriteOutcome.Failed;
        }
    }

    /// <summary>整体状态.从 Pending 起步时自动补 <c>StartedAt</c> 语义(第一段置为 Running).</summary>
    public static bool SetStatus(string taskId, TaskRunStatus status, string? reason = null)
        => Mutate(taskId, record =>
        {
            record.Status = status;
            if (!string.IsNullOrWhiteSpace(reason)) record.Reason = Cap(reason!, MaxErrorChars);

            if (status is TaskRunStatus.Succeeded or TaskRunStatus.Failed or TaskRunStatus.Cancelled)
            {
                record.EndedAt ??= DateTime.Now;
            }
        });

    /// <summary>开始一步(会把整任务从 Pending 推到 Running).重复调用只累加 attempts.</summary>
    public static bool BeginStep(string taskId, string stepId)
        => Mutate(taskId, record =>
        {
            var step = FindStep(record, stepId);
            if (step is null) return;

            // ★ 重入保护:已经在跑的那一步再调一次,不该把 startedAt 与次数再算一遍
            if (step.Status == TaskStepStatus.Running) return;

            step.Status = TaskStepStatus.Running;
            step.StartedAt = DateTime.Now;
            step.Attempts++;
            step.EndedAt = null;
            step.Error = null;
            step.ErrorCode = null;

            if (record.Status is TaskRunStatus.Pending or TaskRunStatus.Interrupted)
            {
                record.Status = TaskRunStatus.Running;
                record.Reason = null;
            }
        });

    public static bool CompleteStep(string taskId, string stepId, IEnumerable<string>? artifacts = null)
        => Mutate(taskId, record =>
        {
            var step = FindStep(record, stepId);
            if (step is null) return;

            step.Status = TaskStepStatus.Succeeded;
            step.EndedAt = DateTime.Now;
            step.Error = null;
            step.ErrorCode = null;
            if (step.Attempts == 0) step.Attempts = 1;
            AddArtifacts(step, artifacts);
        });

    /// <summary>
    /// 一步失败.<paramref name="retryable"/> 为真时**退回 Pending**(等下一次 BeginStep),
    /// 而不是直接判死——长任务里"这一步重试一次就好"是常态.
    /// </summary>
    public static bool FailStep(string taskId, string stepId, string? errorCode = null, string? error = null, bool retryable = false)
        => Mutate(taskId, record =>
        {
            var step = FindStep(record, stepId);
            if (step is null) return;

            step.Status = retryable ? TaskStepStatus.Pending : TaskStepStatus.Failed;
            step.EndedAt = retryable ? null : DateTime.Now;
            step.ErrorCode = errorCode;
            step.Error = error is null ? null : Cap(error, MaxErrorChars);

            if (!retryable) record.Status = TaskRunStatus.Failed;
        });

    public static bool SkipStep(string taskId, string stepId, string? reason = null)
        => Mutate(taskId, record =>
        {
            var step = FindStep(record, stepId);
            if (step is null) return;

            step.Status = TaskStepStatus.Skipped;
            step.EndedAt = DateTime.Now;
            step.Error = reason is null ? null : Cap(reason, MaxErrorChars);
        });

    /// <summary>追加产物(重复路径不重复记).</summary>
    public static bool AddArtifact(string taskId, string stepId, string artifact)
        => Mutate(taskId, record => AddArtifacts(FindStep(record, stepId), [artifact]));

    /// <summary>
    /// 覆盖式写"这一步现在到哪了"（进度备注）。
    ///
    /// <para>★ 2026-12-02：用例执行一次可能几百条，用 <see cref="AddArtifact"/> 记进度会撞
    /// 20 条上限、且旧条目把新条目挤掉；进度要的是"最新一句"，所以是覆盖。</para>
    ///
    /// <para>节流由调用方负责（每条都写 = 每条一次 CAS 全量重写）；这里只保证
    /// 空 note 不写、超长截断（与 Error 同口径）。</para>
    /// </summary>
    public static bool SetStepNote(string taskId, string stepId, string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return false;

        return Mutate(taskId, record =>
        {
            var step = FindStep(record, stepId);
            if (step is null) return;

            step.Note = Cap(note!, MaxErrorChars);
        });
    }

    // ── 读 ───────────────────────────────────────────────────────────────

    /// <summary>列任务(新的在前).<paramref name="includeFinished"/> 为假时只列未完成的.</summary>
    public static List<TaskRecord> List(string? sessionId = null, bool includeFinished = true, int max = 20)
    {
        var list = new List<TaskRecord>();

        try
        {
            if (!Directory.Exists(Root)) return list;

            foreach (var file in Directory.GetFiles(Root, "*.json"))
            {
                if (Load(Path.GetFileNameWithoutExtension(file)) is not { } record) continue;
                if (sessionId is not null && !string.Equals(record.SessionId, sessionId, StringComparison.Ordinal)) continue;
                if (!includeFinished && record.Status is TaskRunStatus.Succeeded or TaskRunStatus.Failed or TaskRunStatus.Cancelled) continue;
                list.Add(record);
            }
        }
        catch
        {
            // 列不出来只是少一份视图,不影响任何执行
        }

        return list.OrderByDescending(r => r.UpdatedAt).Take(Math.Max(1, max)).ToList();
    }

    /// <summary>
    /// 启动时把上次没跑完的任务标成 <see cref="TaskRunStatus.Interrupted"/>.
    /// <para>返回被改动的任务数(>0 说明上次不是干净退出).重复调用安全(幂等).</para>
    /// <para><b>★ 2026-12-02：不再"看到 Running 就判中断"</b>。那个假设只在单进程时代成立：
    /// 桌面端正跑一个长任务，用户打开 Web 宿主（同一个数据根），新进程一启动就把这份账改成
    /// Interrupted 并整份写回——人家还在跑，模型下一次 <c>TaskList</c> 读到"结果未知，重跑前
    /// 先核实产物"，很自然就会把副作用重做一遍。现在按 <see cref="TaskRecord.Owner"/> 判活：
    /// 另一个**还活着**的进程名下的 Running 账一律不碰。</para>
    /// </summary>
    public static int RecoverInterrupted()
    {
        int changed = 0;

        foreach (var record in List(max: 200).Where(r => r.Status == TaskRunStatus.Running))
        {
            if (IsOwnedByLiveProcess(record)) continue;

            record.Status = TaskRunStatus.Interrupted;
            record.Reason = "进程重启时该任务仍在运行：结果未知，重跑前先核实产物。";

            // ★ 步骤也要归一：那一步当时正在跑，现在既不是 Running（没人跑）也不该是 Failed。
            //   退回 Pending 并留下 Interrupted 标记：既能重试（BeginStep 可用），
            //   又不会丢掉"上次崩在这一步"这个事实。attempts 不重置——第几次仍是第几次。
            foreach (var step in record.Steps.Where(s => s.Status == TaskStepStatus.Running))
            {
                step.Status = TaskStepStatus.Pending;
                step.EndedAt = null;
                step.ErrorCode = "Interrupted";
                step.Error = "进程重启时该步仍在运行：结果未知，先核实产物再重试。";
            }

            // 写回同样比版本：这里拿的是 List 时的快照，中间真有人写过就放弃这一条
            // （另一个恢复进程或活着的持有者会处理，不能把它的写入抹掉）。
            if (Save(record)) changed++;
        }

        return changed;
    }

    /// <summary>
    /// 这份账是不是**另一个还活着的进程**正在推进。
    ///
    /// <para>三个判断：① 没有 owner（2026-12-02 之前的账）⇒ 按旧行为恢复；② owner 就是本进程
    /// ⇒ 按旧行为恢复（产品里启动恢复只跑一次，那时本进程还没跑过任何任务，这条分支实际只
    /// 服务于"模拟重启"的测试与门禁）；③ owner 是别的 pid ⇒ 探活，并且要求它**启动时间早于**
    /// 这份账的最后写入时间——否则说明 pid 被复用了，真正的写者早没了。</para>
    /// </summary>
    private static bool IsOwnedByLiveProcess(TaskRecord record)
    {
        if (record.Owner is not { } owner) return false;
        if (owner.Pid == ProcessIdentity.Current.Pid) return false;

        var alive = ProcessAliveOverride?.Invoke(owner) ?? ProcessIdentity.IsAlive(owner);
        if (!alive) return false;

        return owner.StartedAt <= record.UpdatedAt;
    }

    /// <summary>给模型/界面看的一行摘要.</summary>
    public static string Describe(TaskRecord record)
    {
        var sb = new StringBuilder();
        int done = record.Steps.Count(s => s.Status == TaskStepStatus.Succeeded);
        sb.AppendLine($"[{record.Id}] {record.Title} · {record.Status} · {done}/{record.Steps.Count} 步完成");

        if (!string.IsNullOrWhiteSpace(record.Reason)) sb.AppendLine($"  说明：{record.Reason}");

        foreach (var step in record.Steps)
        {
            var mark = step.Status switch
            {
                TaskStepStatus.Succeeded => "✓",
                TaskStepStatus.Failed => "✗",
                TaskStepStatus.Running => "▶",
                TaskStepStatus.Skipped => "–",
                _ => "·",
            };
            sb.Append($"  {mark} {step.Id} {step.Title}");
            if (step.Attempts > 1) sb.Append($"（第 {step.Attempts} 次）");
            if (!string.IsNullOrWhiteSpace(step.ErrorCode)) sb.Append($" [{step.ErrorCode}]");
            sb.AppendLine();
            if (step.Artifacts.Count > 0) sb.AppendLine("     产物：" + string.Join("; ", step.Artifacts));
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>测试用:清掉清理标记.</summary>
    public static void ResetForTests() => Interlocked.Exchange(ref _cleaned, 0);

    // ── 内部 ─────────────────────────────────────────────────────────────

    private static bool Mutate(string taskId, Action<TaskRecord> change)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return false;

        for (var attempt = 0; attempt < MaxMutateAttempts; attempt++)
        {
            lock (LockFor(taskId))
            {
                var record = Load(taskId);
                if (record is null) return false;

                change(record);

                BeforeMutateSaveForTests?.Invoke(taskId);

                var outcome = TrySave(record);
                if (outcome == WriteOutcome.Written) return true;

                // ★ 版本冲突 ＝ 我读之后别人写过（另一个进程 / 子 Agent）.正确反应是
                //   **重读再改一遍**，而不是把磁盘上那份覆盖掉。这里的 change 全是字段赋值，
                //   在一份新读到的账上重放是安全的。
                if (outcome != WriteOutcome.Conflict) return false;
            }
        }

        return false;
    }

    private static TaskStep? FindStep(TaskRecord record, string stepId)
    {
        if (!string.IsNullOrWhiteSpace(stepId))
        {
            var exact = record.Steps.FirstOrDefault(s => string.Equals(s.Id, stepId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        // 没给 / 给错 ⇒ 落到"第一个没完成的":模型经常只记得"下一步"而不记得 id
        return record.Steps.FirstOrDefault(s => s.Status != TaskStepStatus.Succeeded && s.Status != TaskStepStatus.Skipped);
    }

    private static void AddArtifacts(TaskStep? step, IEnumerable<string>? artifacts)
    {
        if (step is null || artifacts is null) return;

        foreach (var artifact in artifacts)
        {
            if (string.IsNullOrWhiteSpace(artifact)) continue;
            var value = Cap(artifact.Trim(), MaxArtifactChars);
            if (step.Artifacts.Contains(value, StringComparer.OrdinalIgnoreCase)) continue;
            if (step.Artifacts.Count >= MaxArtifactsPerStep) break;
            step.Artifacts.Add(value);
        }
    }

    private static object LockFor(string taskId)
    {
        lock (Gate)
        {
            if (!FileLocks.TryGetValue(taskId, out var gate))
            {
                gate = new object();
                FileLocks[taskId] = gate;
            }
            return gate;
        }
    }

    private static void CleanupOnce()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) == 1) return;

        try
        {
            if (!Directory.Exists(Root)) return;

            var deadline = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.GetFiles(Root, "*.json"))
            {
                try { if (File.GetLastWriteTime(file) < deadline) File.Delete(file); } catch { }
            }

            // 版本比对用的互斥文件（<id>.json.lock，0 字节）。不一起扫掉会越攒越多：
            // 它们从内容上没有任何价值，只是"有人在写这份账"的当场证据。
            // 正被别的进程打开时删除会失败（Windows）——那就留着，下次再说。
            foreach (var file in Directory.GetFiles(Root, "*.lock"))
            {
                try { if (File.GetLastWriteTime(file) < deadline) File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static string Require(string value, string name)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException(name + " 不能为空", name) : value.Trim();

    private static string Cap(string? text, int max)
    {
        var value = (text ?? "").Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    private static string Safe(string id)
    {
        var chars = (id ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
        var name = new string(chars);
        return name.Length == 0 ? "unnamed" : name;
    }
}

/// <summary>一个任务的完整状态(落盘形态,字段顺序即 JSON 顺序).</summary>
public sealed class TaskRecord : IVersionedDocument
{
    [JsonPropertyName("version")] public int Version { get; set; } = TaskStateStore.SchemaVersion;

    /// <summary>
    /// 修订号：**每次成功写 +1**（2026-12-02）。与 <see cref="Version"/> 是两件事：
    /// 那个是"文件格式第几版"，这个是"这份账被写过几次"。写回之前拿它比对，
    /// 不一致就说明我读的那份已经过期 —— 见 <see cref="VersionedFile"/>。
    /// </summary>
    [JsonPropertyName("revision")] public long Revision { get; set; }

    /// <summary>这一版是基于"什么时候读到的那份快照"写的（排障用，不参与判定）。</summary>
    [JsonPropertyName("observedAt")] public DateTime? ObservedAt { get; set; }

    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "task";
    [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
    [JsonPropertyName("status")] public TaskRunStatus Status { get; set; } = TaskRunStatus.Pending;
    [JsonPropertyName("reason")] public string? Reason { get; set; }

    /// <summary>
    /// 最后推进这份账的是哪个进程（pid + 启动时间，2026-12-02）。
    /// <para>为什么必须有：<c>RecoverInterrupted</c> 原来"看到 Running 就判中断"，
    /// 而桌面端与 Web 宿主共用数据根 —— 后者一启动就会把前者**正在跑**的任务判成中断。
    /// 只记 pid 不够（pid 会复用），要连启动时间一起记。</para>
    /// </summary>
    [JsonPropertyName("owner")] public ProcessIdentity? Owner { get; set; }
    [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; } = DateTime.Now;
    [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; set; } = DateTime.Now;
    [JsonPropertyName("endedAt")] public DateTime? EndedAt { get; set; }
    [JsonPropertyName("steps")] public List<TaskStep> Steps { get; set; } = [];

    /// <summary>
    /// "我这份是从哪一版读来的、什么时候读的"。**不落盘**：
    /// 它是读的一侧的事实，写回去的时候才有用（写进去的是 <see cref="Revision"/> 与
    /// <see cref="ObservedAt"/> 这对"这一版基于什么写的"）。
    /// <para>由 <c>Load</c> / <c>Create</c> 设置；手搓一个 record 而不设它，就会以
    /// (0, now) 的身份去写 —— 磁盘上已有这份账时必然被判成冲突，这是刻意的。</para>
    /// </summary>
    [JsonIgnore] public VersionStamp ObservedStamp { get; set; }
}
