namespace Core.Enums;

/// <summary>
/// 模型接口协议。决定"请求打到哪个路径、带什么鉴权头、body 长什么样"。
///
/// <para><b>为什么要有它</b>（2026-12-07）：此前全仓只有 OpenAI 兼容一种协议
/// （<c>OpenAIClient</c> + 自定义 Endpoint，固定打 <c>&lt;Endpoint&gt;/chat/completions</c>），
/// Gemini / Anthropic 只能寄希望于各自的"OpenAI 兼容层"——而 Anthropic 官方明说那层
/// 仅供测试（忽略 <c>response_format</c>、不支持 prompt cache、不回 thinking），
/// 落到产品上就是权限分类器退化、记忆抽取静默失效、成本统计恒 0。
/// 所以协议必须成为**一等配置**，按协议走原生接口。</para>
/// </summary>
public enum AiProtocol
{
    /// <summary>OpenAI Chat Completions 兼容（DeepSeek / Qwen / GLM / vLLM / one-api 等都属这类）。</summary>
    OpenAI = 0,

    /// <summary>Google Gemini 原生 <c>generateContent</c> / <c>streamGenerateContent</c>。</summary>
    Gemini = 1,

    /// <summary>Anthropic Claude 原生 <c>/v1/messages</c>（含 prompt cache、thinking 块）。</summary>
    Anthropic = 2,

    /// <summary>
    /// OpenAI **Responses**（<c>/v1/responses</c>）。与 <see cref="OpenAI"/> 的区别是**线上协议不同**：
    /// 输入叫 <c>input</c>、系统提示走 <c>instructions</c>、工具结果是独立的 <c>function_call_output</c> 项。
    /// 只有明确知道端点支持 Responses 时才选它（多数网关只实现了 <c>/chat/completions</c>）。
    /// </summary>
    OpenAIResponses = 3,
}

/// <summary><see cref="AiProtocol"/> 的解析、显示名与默认端点。</summary>
public static class AiProtocols
{
    /// <summary>
    /// 宽松解析：认枚举名，也认常见别名（claude / google / gemini / openai / gpt / "" 空值）。
    /// 认不出来一律退回 <see cref="AiProtocol.OpenAI"/>——配置里写错协议不应该让产品起不来，
    /// 表现成"退回兼容模式"比抛异常好查。
    /// </summary>
    public static AiProtocol Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return AiProtocol.OpenAI;

        var v = value.Trim();
        if (int.TryParse(v, out var n))
            return n is (int)AiProtocol.Gemini ? AiProtocol.Gemini
                 : n is (int)AiProtocol.Anthropic ? AiProtocol.Anthropic
                 : n is (int)AiProtocol.OpenAIResponses ? AiProtocol.OpenAIResponses
                 : AiProtocol.OpenAI;

        return v.ToLowerInvariant() switch
        {
            "anthropic" or "claude" => AiProtocol.Anthropic,
            "gemini" or "google" or "googleai" or "google-ai" => AiProtocol.Gemini,
            "responses" or "openairesponses" or "openai-responses" or "openai_responses"
                => AiProtocol.OpenAIResponses,
            _ => AiProtocol.OpenAI,
        };
    }

    /// <summary>界面与日志里的显示名。</summary>
    public static string DisplayName(this AiProtocol protocol) => protocol switch
    {
        AiProtocol.Gemini => "Gemini",
        AiProtocol.Anthropic => "Anthropic",
        AiProtocol.OpenAIResponses => "OpenAI Responses",
        _ => "OpenAI",
    };

    /// <summary>该协议的官方端点（新建配置时的默认值）。</summary>
    public static string DefaultEndpoint(this AiProtocol protocol) => protocol switch
    {
        AiProtocol.Gemini => "https://generativelanguage.googleapis.com/v1beta",
        AiProtocol.Anthropic => "https://api.anthropic.com",
        _ => "https://api.openai.com/v1",   // OpenAI 与 OpenAI Responses 同一个基址
    };

    /// <summary>该协议**是否提供 embedding 接口**。Anthropic 没有 ⇒ RAG 必须另配端点。</summary>
    public static bool SupportsEmbedding(this AiProtocol protocol) => protocol != AiProtocol.Anthropic;
}
