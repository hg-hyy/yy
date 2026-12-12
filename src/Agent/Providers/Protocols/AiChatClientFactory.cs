using System;
using Core.Enums;
using Core.Models;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;
using LogService = Core.Services.LogService;

namespace Agent.Providers.Protocols;

/// <summary>
/// 按 <see cref="AiModel.Protocol"/> 造 <see cref="IChatClient"/>（2026-12-07）。
///
/// <para><b>为什么收敛到这一个出口</b>：协议决定的不只是"请求长什么样"，还有
/// 鉴权头（<c>Authorization: Bearer</c> / <c>x-api-key</c> / <c>x-goog-api-key</c>）、
/// 路径（<c>/chat/completions</c> / <c>/v1/messages</c> / <c>:generateContent</c>）
/// 与错误体格式。散在 9 个 Create*Agent 里各判一次，必然漂移。</para>
///
/// <para><b>刻意不做"按端点猜协议"</b>：<c>https://api.anthropic.com/v1</c> 既是原生
/// messages 的基址、也是它 OpenAI 兼容层的基址，同一个字符串两种含义。猜错的代价是
/// 请求发到不存在的路径，而用户看到的只是"模型不回话"。所以协议只认显式配置，
/// 端点看起来像原生接口但协议写着 OpenAI 时**只记一条 warning**，不擅自改行为。</para>
/// </summary>
public static class AiChatClientFactory
{
    /// <summary>
    /// **直连**用的 HttpClient（2026-12-08）：<c>UseProxy=false</c>，不走系统代理。
    ///
    /// <para>只在模型配置 <see cref="AiModel.BypassProxy"/>=true 时使用。
    /// 与 <see cref="WireFormat.SharedHttp"/> 并存是刻意的：绝大多数模型仍要经过代理，
    /// 换掉共享实例会让"给一个模型关代理"变成"全都不走代理"。</para>
    /// </summary>
    private static readonly HttpClient DirectHttp = new(
        new System.Net.Http.SocketsHttpHandler
        {
            UseProxy = false,
            // ★ 2026-12-11（安全）：与 WireFormat.SharedHttp 同口径——不跟随 3xx。
            //   跟随重定向会把 Authorization/x-api-key 一起带到新地址（实测同主机换端口不剥），
            //   详见 WireFormat.SharedHttp 的注释。
            AllowAutoRedirect = false,
            // 连接池寿命：与共享实例保持同一量级，避免 DNS 变更后长期复用旧连接
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
    {
        Timeout = TimeSpan.FromMinutes(5),
    };

    public static IChatClient Create(AiModel config, string apiKey, string endpoint, string model)
    {
        var protocol = config.Protocol;

        if (protocol == AiProtocol.OpenAI)
            WarnIfEndpointLooksNative(endpoint, model);

        // ★ 2026-12-08：逐模型关代理。三种原生客户端都接受可选 HttpClient，
        //   OpenAI SDK 走 Transport —— 四条路径都要覆盖，漏一条就是"配了没生效"。
        var http = config.BypassProxy ? DirectHttp : null;

        return protocol switch
        {
            AiProtocol.Anthropic => new AnthropicChatClient(endpoint, apiKey, model, http),
            AiProtocol.Gemini => new GeminiChatClient(endpoint, apiKey, model, http),
            AiProtocol.OpenAIResponses => new OpenAIResponsesChatClient(endpoint, apiKey, model, http),
            _ => CreateOpenAiCompatible(endpoint, apiKey, model, http),
        };
    }

    /// <summary>
    /// OpenAI 兼容路径保持原样（官方 SDK）：DeepSeek / Qwen / GLM / one-api 这类端点
    /// 对 SDK 的 <c>stream_options</c>、缓存字段上报等细节有依赖，换裸 HTTP 是倒退。
    /// </summary>
    private static IChatClient CreateOpenAiCompatible(
        string endpoint, string apiKey, string model, HttpClient? http)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint),

            // ★ 2026-10-19:2 分钟 → 5 分钟.旧值下长推理/长流式响应会被判超时:
            //   "The operation was cancelled because it exceeded the configured
            //   timeout of 0:02:00"(用户实测报错).该超时是**单次 HTTP 请求**
            //   的上限,深度思考模型输出几千 token 的推理+正文很容易越过 2 分钟.
            NetworkTimeout = TimeSpan.FromMinutes(5),
        };

        // ★ 2026-12-08：绕过代理时把 Transport 换掉（SDK 不暴露 HttpClient 直传）
        if (http is not null)
            options.Transport = new HttpClientPipelineTransport(http);

        var client = new OpenAIClient(new ApiKeyCredential(apiKey), options);

        return client.GetChatClient(model).AsIChatClient();
    }

    private static void WarnIfEndpointLooksNative(string endpoint, string model)
    {
        var ep = (endpoint ?? "").ToLowerInvariant();

        string? hint = ep.Contains("api.anthropic.com") ? "Anthropic"
                     : ep.Contains("generativelanguage.googleapis.com") && !ep.Contains("/openai") ? "Gemini"
                     : null;

        if (hint is null) return;

        LogService.Instance.AddLog("Agent",
            $"模型 [{model}] 的端点看起来是 {hint} 原生接口，但协议配置是 OpenAI。"
            + $"如果对话报 404/400，请到 AI 配置里把「协议」改成 {hint}；"
            + $"若你确实在用它的 OpenAI 兼容层，忽略本条。", "warning");
    }
}
