using Core.Enums;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Core.Models;

public class McpServerConfig
{
    public string Transport { get; set; } = "stdio"; // stdio / sse
    public string Command { get; set; } = "";      // stdio: 可执行文件路径
    public string[] Args { get; set; } = Array.Empty<string>();
    public string Url { get; set; } = "";      // sse: HTTP endpoint
    public Dictionary<string, string> Env { get; set; } = new();

    public Dictionary<string, string> Headers { get; set; } = new(); // 新增
}

public class SkillModel:BindableBase
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Content { get; set; } = "";
    public string FilePath { get; set; } = "";

    /// <summary>
    /// ★ 2026-11-20：知识型技能的**触发词**（逗号/空格分隔，frontmatter 的 <c>keywords:</c>）。
    /// 
    /// <para>为什么不能靠"描述模糊匹配"：中文描述没有空格，按分隔符切出来的是一整句，
    /// 于是旧实现退化成"整段包含"——几乎不命中；反过来英文描述取前 3 个词的写法
    /// 又会被 "the/for/document" 这类词带偏，随便问一句就注入一条无关知识。
    /// 显式关键字是唯一可解释、可测试的触发口径（与 SOP 段落的 keywords 同一套思路）。</para>
    /// </summary>
    public string Keywords { get; set; } = "";


    private DocOrigin _origin = DocOrigin.Generate;
    public DocOrigin Origin { get => _origin; set => SetProperty(ref _origin, value); }

    public string ImportOrCreatedDate { get; set; } = "";
    public DateTime LastModifiedDate { get; set; }
    public string CreateBy { get; set; } = "AI";

    public string ImplementationType { get; set; } = "";  // PYTHON / POWERSHELL / INTERNAL 等

    /// <summary>SKILL.md frontmatter 的 version（未标注则为空）。</summary>
    public string Version { get; set; } = "";

    private string _implementationScript;

    public string ImplementationScript
    {
        get => _implementationScript;
        set => SetProperty(ref _implementationScript, value);
    }
    public bool IsEnabled { get; set; } = true;
    public string Icon { get; set; } = "\uEB1D";
    public string IconColor { get; set; } = "#818CF8";

    // ✅ 改为 JObject，Newtonsoft 原生支持，不再是 object 黑盒
    [JsonProperty("ToolDefinition")]
    public JObject? ToolDefinition { get; set; }

    // MCP 配置（ImplementationType == "MCP" 时使用）
    public McpServerConfig? McpServer { get; set; }

    // ── 便捷属性：从 ToolDefinition 中提取工具名 ──────────────
    [JsonIgnore]
    public string ToolName =>
        ToolDefinition?["function"]?["name"]?.Value<string>() ?? "";

    [JsonIgnore]
    public string ToolDescription =>
        ToolDefinition?["function"]?["description"]?.Value<string>() ?? "";


    // ✅ 是否是纯知识型技能（Markdown），不需要 ToolDefinition
    [JsonIgnore]
    public bool IsKnowledgeSkill =>
        ImplementationType?.ToUpper() == "MARKDOWN" ||
        (ToolDefinition == null && !string.IsNullOrEmpty(Content));

    /// <summary>技能文件是否直接落在发行库里（= 内置技能，只读引用，卸载本地副本即回落到它）。</summary>
    [JsonIgnore]
    public bool IsBuiltin => Services.SkillPaths.IsInReleaseRoot(FilePath);
}
