using System.Text.Json.Serialization;

namespace Core.Models;

/// <summary>
/// 工作记忆的一条（2026-12-04，调研报告 ①）。
///
/// <para><b>为什么要有结构</b>：原来的 <c>memory.md</c> 是自由文本，模型写什么就是什么 ——
/// 同一条结论写十遍就是十行，写在两处互相矛盾也没人管，而且**没有任何线索说明它凭什么成立**。
/// Hindsight 的 observation 之所以能"学习"，是因为它带三样东西：证据（哪几次观察支撑）、
/// 确认次数（被独立验证过几回）、变更史。</para>
///
/// <para><b>为什么不做"置信度"</b>：Hindsight 自己把带 <c>confidence_score</c> 的 opinion 类型
/// 删掉了 —— 让 LLM 打 0~1 的分既不可校准也不可比，最后没人看。可数的证据比自评的分数可信。</para>
/// </summary>
public sealed class WorkingMemoryEntry
{
    /// <summary>稳定 id（内容哈希派生，便于去重与引用）。</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>结论本身，一句话。</summary>
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    /// <summary>证据：哪几次会话/哪个工具的输出支撑它。</summary>
    [JsonPropertyName("evidence")]
    public List<string> Evidence { get; set; } = new();

    /// <summary>被独立确认过几次。同一条结论再次写入时 +1（同一分钟内的重复不计）。</summary>
    [JsonPropertyName("proof")]
    public int Proof { get; set; } = 1;

    /// <summary>首次记录时间。</summary>
    [JsonPropertyName("at")]
    public DateTime At { get; set; } = DateTime.Now;

    /// <summary>最后一次被确认的时间（"最新那条"是算出来的，不是猜出来的）。</summary>
    [JsonPropertyName("last")]
    public DateTime LastConfirmed { get; set; } = DateTime.Now;

    /// <summary>
    /// 这句话**什么时候被说出来的**（2026-12-11，冲突消解）。
    /// <para>★ 判新旧只看它，不看 <see cref="LastConfirmed"/>：后台任务乱序时，后处理的旧事实
    /// 会把 LastConfirmed 刷新成"最新"，于是模型拿到过期的结论还以为它是新的。</para>
    /// 老数据缺省回落到 <see cref="At"/>。</summary>
    [JsonPropertyName("mentioned")]
    public DateTime MentionedAt { get; set; }

    /// <summary>事情**本身**什么时候发生（可空；"昨天登录失败"的发生时间是昨天）。</summary>
    [JsonPropertyName("occurred")]
    public DateTime? OccurredAt { get; set; }

    /// <summary>
    /// 生命周期状态：active / superseded / ended / refuted（2026-12-11）。
    /// <para>注入与提纯只取 active —— 旧结论留在文件里供追溯，但不进模型上下文。</para>
    /// </summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "active";

    /// <summary>被本条取代的旧条目 id（新结论保留证据来源，旧条目的证据合并过来）。</summary>
    [JsonPropertyName("supersedes")]
    public List<string> Supersedes { get; set; } = new();

    /// <summary>归一化的 effective 时间：优先"说出时间"，回落首记时间。</summary>
    public DateTime EffectiveMentionedAt => MentionedAt == default ? At : MentionedAt;
}

/// <summary>memory.json 的容器（带版本号，便于以后迁移）。</summary>
public sealed class WorkingMemoryDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("entries")]
    public List<WorkingMemoryEntry> Entries { get; set; } = new();
}
