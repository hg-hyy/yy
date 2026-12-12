using Newtonsoft.Json;

namespace RunSutSuite;

/// <summary>
/// 用例文件格式（紧凑版）。每个文件是一个模块的用例集合。
/// 一条 step 直接映射到产品的 <see cref="Core.Models.TestCaseStep"/>：
///   action  → StepAction（人类可读描述，同时参与"是否导航/断言"的判定）
///   tool    → ToolName（snake_case 工具名，与 PlaywrightTools.ExecuteToolAsync 的分发表一致）
///   args    → ToolArgs（JSON 对象字符串）
/// </summary>
public sealed class SuiteCaseFile
{
    /// <summary>所属功能模块（对应 024系统架构.md 的章节）。</summary>
    [JsonProperty("module")]
    public string Module { get; set; } = "";

    /// <summary>用例列表。</summary>
    [JsonProperty("cases")]
    public List<SuiteCase> Cases { get; set; } = new();
}

public sealed class SuiteCase
{
    [JsonProperty("id")]
    public string Id { get; set; } = "";

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("priority")]
    public string Priority { get; set; } = "P1";

    /// <summary>需求覆盖点（用于把用例回挂到"024系统架构.md"的功能条目）。</summary>
    [JsonProperty("covers")]
    public string Covers { get; set; } = "";

    /// <summary>★ A6：用例标签（用于按标签分片，如 smoke / regression / 冒烟）。</summary>
    [JsonProperty("tags")]
    public List<string> Tags { get; set; } = new();

    /// <summary>
    /// ★ B4：数据驱动参数表。每组参数展开成一条用例实例，
    /// 步骤里用 <c>{{参数名}}</c> 引用（对 action / args / expected 同时生效）。
    /// 例：{"点位":"C.D.TAG1"} → "输入 {{点位}}" 展开成 "输入 C.D.TAG1"。
    /// </summary>
    [JsonProperty("parameterSets")]
    public List<Dictionary<string, string>> ParameterSets { get; set; } = new();

    [JsonProperty("steps")]
    public List<SuiteStep> Steps { get; set; } = new();
}

public sealed class SuiteStep
{
    [JsonProperty("action")]
    public string Action { get; set; } = "";

    [JsonProperty("tool")]
    public string Tool { get; set; } = "";

    [JsonProperty("args")]
    public Dictionary<string, object> Args { get; set; } = new();

    /// <summary>预期结果（写进用例的"预期输出"列，同时用于报告）。</summary>
    [JsonProperty("expected")]
    public string Expected { get; set; } = "";
}
