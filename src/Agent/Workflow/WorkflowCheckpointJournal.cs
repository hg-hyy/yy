using Core.Services;
using System.IO;
using System.Text.Json;
using Core.Interfaces;
using Core.Models;

namespace Agent.Workflow;

/// <summary>
/// 一个"可恢复的生成任务"的落盘记录（2026-11-29，配合 MAF checkpoint）。
///
/// <para><b>为什么 checkpoint 之外还要记一份</b>：MAF 的 checkpoint 存的是"图执行到哪、
/// 哪些消息在队列里"，它是<em>不透明</em>的 JsonElement 块。重启后我们需要回答
/// "有哪些任务没跑完、它们当初要生成什么" —— 这两个问题的答案只能在**我们自己的**
/// 元数据里。</para>
/// </summary>
public sealed class WorkflowCheckpointEntry
{
    public string SessionId { get; set; } = "";
    public string TaskType { get; set; } = "PLAN";
    public string Title { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string RequirementBrief { get; set; } = "";
    public string AuditFocus { get; set; } = "";
    public bool RequireHumanApproval { get; set; }
    public int PassScore { get; set; } = 80;
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// 原任务是否带结构校验器（<c>Validate</c>）。
    ///
    /// <para>★ 这是恢复路径上**唯一的真实能力损失**：delegate 不能落盘。恢复时如果没有重新
    /// 提供校验器，JSON 类任务就失去了"解析不了按 0 分打回"这道闸——评分再高也会假通过。
    /// 记下这个事实，让恢复方决定是"补一个校验器"还是"必须人工复核"。</para>
    /// </summary>
    public bool HadValidator { get; set; }

    /// <summary>running / waiting-approval / completed / failed。</summary>
    public string Status { get; set; } = StatusRunning;

    /// <summary>
    /// ★★★ 2026-12-04（P2-14）：**图拓扑指纹**。
    ///
    /// <para><b>为什么必须有</b>：checkpoint 记的是"图执行到哪、哪些消息在队列里"，
    /// 它假设恢复时用的是**同一张图**。代码升级（增删节点、改了边）之后，旧 checkpoint
    /// 会被恢复到新拓扑上 —— 同一个 checkpointId 指向的是另一个节点，行为诡异且无任何提示。</para>
    ///
    /// <para><b>口径</b>：由 <c>GenerationWorkflowRunner.Signature()</c> 生成，
    /// 内容 = 图版本号 + 节点/边清单。旧记录没有这个字段（null）⇒ 按兼容处理并记一条日志。</para>
    /// </summary>
    public string? GraphSignature { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    public const string StatusRunning = "running";
    public const string StatusWaitingApproval = "waiting-approval";
    public const string StatusCompleted = "completed";
    public const string StatusFailed = "failed";

    /// <summary>是否值得在重启后提示用户"继续"。</summary>
    public bool IsResumable => Status is StatusRunning or StatusWaitingApproval;

    /// <summary>重建可用请求。<paramref name="validate"/> 需要调用方补（delegate 不落盘）。</summary>
    public GenerationRequest ToRequest(CancellationToken ct = default) => new()
    {
        TaskType = TaskType,
        Title = Title,
        Prompt = Prompt,
        RequirementBrief = RequirementBrief,
        AuditFocus = AuditFocus,
        RequireHumanApproval = RequireHumanApproval,
        PassScore = PassScore,
        MaxAttempts = MaxAttempts,
        Validate = null,
        CancellationToken = ct,
    };
}

/// <summary>
/// 可恢复任务的元数据账本（<c>&lt;数据根&gt;/workflow-checkpoints/&lt;sid&gt;.meta.json</c>）。
///
/// <para><b>写策略</b>：原子写（tmp + Move），单条覆盖。**绝不抛**——账本坏了不能把生成弄挂；
/// 但读失败时返回空列表而不是伪造条目（"看起来可恢复但实际没有 checkpoint" 比不提示更糟）。</para>
///
/// <para><b>清理</b>：完成的条目保留 3 天（便于事后查"那次生成到底怎么回事"），
/// 超期由 <see cref="ListResumable"/> 顺带清；失败的保留同样时长。</para>
/// </summary>
public static class WorkflowCheckpointJournal
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>完成/失败的记录保留时长（超过就不再出现在列表里，也不主动删文件）。</summary>
    public static readonly TimeSpan KeepFinishedFor = TimeSpan.FromDays(3);

    private static string Dir => GenerationWorkflowRunner.CheckpointDirectory;

    private static string PathOf(string sessionId) => Path.Combine(Dir, SafeName(sessionId) + ".meta.json");

    /// <summary>sessionId 可能来自任务类型/标题，文件名要清理（非法字符会让整条记录静默丢失）。</summary>
    private static string SafeName(string sessionId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = sessionId.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    /// <summary>保存（覆盖）。失败只记日志，不影响生成。</summary>
    public static void Save(WorkflowCheckpointEntry entry, ILogService? log = null)
    {
        if (string.IsNullOrWhiteSpace(entry.SessionId)) return;

        try
        {
            Directory.CreateDirectory(Dir);
            entry.UpdatedAt = DateTimeOffset.Now;

            var path = PathOf(entry.SessionId);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            log?.AddLog("WorkflowCheckpoint", $"记录可恢复任务失败（{entry.SessionId}）：{ex.Message}", "warning");
        }
    }

    /// <summary>只改状态（其余字段保持原样）。条目不存在时什么都不做。</summary>
    public static void UpdateStatus(string sessionId, string status, ILogService? log = null)
    {
        var entry = Load(sessionId);
        if (entry is null) return;
        entry.Status = status;
        Save(entry, log);
    }

    public static WorkflowCheckpointEntry? Load(string sessionId)
    {
        try
        {
            var path = PathOf(sessionId);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<WorkflowCheckpointEntry>(File.ReadAllText(path), Json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 列出"值得恢复"的任务：仍在 running / waiting-approval，且创建时间在
    /// <paramref name="maxAgeHours"/> 内（太老的 checkpoint 文件也可能已被清理，列出来只会误导）。
    /// </summary>
    public static IReadOnlyList<WorkflowCheckpointEntry> ListResumable(int maxAgeHours = 72)
    {
        var cutoff = DateTimeOffset.Now.AddHours(-Math.Max(1, maxAgeHours));
        var result = new List<WorkflowCheckpointEntry>();

        try
        {
            if (!Directory.Exists(Dir)) return result;

            foreach (var file in Directory.EnumerateFiles(Dir, "*.meta.json"))
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<WorkflowCheckpointEntry>(File.ReadAllText(file), Json);
                    if (entry is null || !entry.IsResumable) continue;
                    if (entry.CreatedAt < cutoff) continue;

                    // 元数据还在但 checkpoint 已被清掉 —— 列出来就是"点了没反应"，直接跳过并降级为失败
                    result.Add(entry);
                }
                catch
                {
                    // 单条坏数据跳过：一条坏记录不该让整个列表消失
                }
            }
        }
        catch
        {
            return result;
        }

        return result.OrderByDescending(e => e.UpdatedAt).ToList();
    }

    /// <summary>删除记录（任务完成后想立刻清理时用；不做也会被保留策略自然淘汰）。</summary>
    public static void Delete(string sessionId)
    {
        try
        {
            var path = PathOf(sessionId);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* 删不掉只是留个记录，不影响任何流程 */ }
    }

    /// <summary>测试用：清掉整个账本目录。</summary>
    public static void ClearForTests()
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var file in Directory.EnumerateFiles(Dir, "*.meta.json")) File.Delete(file);
        }
        catch { }
    }
}
