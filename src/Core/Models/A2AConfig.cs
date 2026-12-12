using Newtonsoft.Json;

namespace Core.Models;

/// <summary>
/// 一个远端 A2A Agent 的接入配置。
/// Url 填 Agent 的**基地址**（服务根），AgentCard 由客户端按 A2A 约定从
/// <c>/.well-known/agent-card.json</c> 发现。
/// </summary>
public class A2AAgentConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>界面上显示的名字，同时决定工具名（a2a_xxx）。</summary>
    public string Name { get; set; } = "";

    /// <summary>远端 Agent 基地址，例如 https://agent.example.com/ 。</summary>
    public string Url { get; set; } = "";

    /// <summary>给模型看的用途说明；留空时用 AgentCard 里的 description。</summary>
    public string Description { get; set; } = "";

    /// <summary>自定义请求头（鉴权等），值支持直接填明文 Token。</summary>
    public Dictionary<string, string> Headers { get; set; } = new();

    /// <summary>协议绑定偏好：auto / http-json / json-rpc。</summary>
    public string PreferredBinding { get; set; } = "auto";

    public bool IsEnabled { get; set; } = true;

    [JsonIgnore]
    public bool HasHeaders => Headers is { Count: > 0 };
}

public class A2AConfig
{
    public List<A2AAgentConfig> Agents { get; set; } = new();
}
