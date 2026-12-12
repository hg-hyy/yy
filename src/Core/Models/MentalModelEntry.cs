using System.Text.Json.Serialization;

namespace Core.Models;

/// <summary>
/// 一条「常驻问题的答案」（2026-12-05，调研报告 ⑤ 来源 ①）。
///
/// <para><b>与工作记忆的区别</b>：工作记忆是「这次会话里确认了什么」，目的是会话内延续；
/// 常驻答案是「这个项目里一直成立的事实」，目的是**新会话开箱就知道**。
/// 后者不随对话变化，所以读的时候不该花任何检索成本。</para>
///
/// <para><b>只搬运不重写</b>：这一版直接从工作记忆条目提纯（<c>Proof >= 3</c> 且跨过会话），
/// 不做 LLM 综合 —— 综合要设计提示词、要防编造，成本远高于"先看搬运出来的东西够不够用"。</para>
/// </summary>
public sealed class MentalModelEntry
{
    /// <summary>结论本身。</summary>
    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    /// <summary>跨会话累计的确认次数。</summary>
    [JsonPropertyName("proof")]
    public int Proof { get; set; }

    /// <summary>在几个**不同会话**里被确认过。这是「复用」的直接证据 —— 一个会话里刷 10 次不算。</summary>
    [JsonPropertyName("sessions")]
    public int Sessions { get; set; }

    /// <summary>证据来源（文件 / 工具 / 会话）。</summary>
    [JsonPropertyName("evidence")]
    public List<string> Evidence { get; set; } = new();

    /// <summary>最后一次被确认的时间。</summary>
    [JsonPropertyName("updated")]
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>mental-models.json 的容器。</summary>
public sealed class MentalModelDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    /// <summary>生成时间（用于判断"该不该重算"）。</summary>
    [JsonPropertyName("built")]
    public DateTime BuiltAt { get; set; } = DateTime.Now;

    [JsonPropertyName("entries")]
    public List<MentalModelEntry> Entries { get; set; } = new();
}


/// <summary>
/// 反复出现的提问（2026-12-05，调研报告 ⑤ 来源 ②）。
///
/// <para><b>为什么不直接进常驻答案</b>：现有记忆里存的是「问：X → 答：Y」的**问答摘要**，
/// 而答案里混着大量「❌ 服务异常 400」「你好！有什么可以帮你」这类内容。
/// 把这种答案自动升级成每轮注入的常驻事实，比"没有"更糟 —— 所以这里只产出**候选清单供人审**。</para>
/// </summary>
public sealed class MentalModelCandidate
{
    /// <summary>归一化后的问题。</summary>
    public string Question { get; set; } = "";

    /// <summary>出现在几个不同会话里。</summary>
    public int Sessions { get; set; }

    /// <summary>累计出现次数。</summary>
    public int Times { get; set; }

    /// <summary>最短的非空答案（长答案往往是模型啰嗦，短的多是实话）。</summary>
    public string BestAnswer { get; set; } = "";
}
