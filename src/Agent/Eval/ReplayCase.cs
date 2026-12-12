using System.Text.Json.Serialization;

namespace Agent.Eval;

/// <summary>
/// 一条回放题：从派发台账里的**真实失败**生成，改完 prompt/工具后可重跑验证（2026-12-11，第 5 项）。
///
/// <para><b>为什么独立于 <see cref="EvalCase"/></b>：评测用例的判据是 mustCall/mustNotCall（
/// "这件事该走哪些工具"），而派发失败的判据是"这次任务能不能做成"。硬塞进 EvalCase
/// 会生成一堆没有断言、必然通过的假用例——<see cref="EvalCaseLoader.Validate"/> 明确说
/// 这种等于没测。两套判据，两类题，分开存。</para>
///
/// <para><b>判据是什么</b>：重跑题面，要求 Agent 给出回答且不报错（<see cref="EvalRunner.Check"/>
/// 的前两条）。这专门覆盖"卡住/停下来/空回复"类失败——三栏实测那次就是这种。
/// 越界写文件类失败由 WorkspaceProbe 覆盖，不靠回放。</para>
/// </summary>
public sealed class ReplayCase
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>来源任务号（台账 DelegationRecord.TaskId）；用于去重。</summary>
    [JsonPropertyName("taskId")] public string TaskId { get; set; } = "";

    /// <summary>题面：台账里的完整任务（已脱敏）。</summary>
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";

    /// <summary>失败原因分类（brief/env/capability/right_stop）。</summary>
    [JsonPropertyName("cause")] public string Cause { get; set; } = "";

    /// <summary>契约缺口分类（scope/undecided/fact/external/conflict）。</summary>
    [JsonPropertyName("gap")] public string? Gap { get; set; }

    /// <summary>当时派给哪个子 Agent（信息用，不参与判定）。</summary>
    [JsonPropertyName("child")] public string Child { get; set; } = "";

    /// <summary>来源说明（人读）。</summary>
    [JsonPropertyName("origin")] public string Origin { get; set; } = "";

    /// <summary>记录时间。</summary>
    [JsonPropertyName("at")] public DateTimeOffset At { get; set; }

    /// <summary>是否停跑（如题面含已失效的环境信息）。rstack 同名字段。</summary>
    [JsonPropertyName("paused")] public bool Paused { get; set; }
}

/// <summary>回放题一次重跑的结果。</summary>
public sealed class ReplayResult
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("passed")] public bool Passed { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("ms")] public long ElapsedMs { get; set; }
}
