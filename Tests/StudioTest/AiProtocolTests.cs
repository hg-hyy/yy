using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Agent.Providers.Protocols;
using Core.Enums;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace StudioTest;

/// <summary>
/// 原生协议适配层（2026-12-07）。
///
/// <para><b>为什么用假端点而不是真打 API</b>：这一层要证明的是"**请求发对了、响应解析对了**"，
/// 不是"模型答得好"。真打 API 需要 Key、有网络抖动、还测不到工具调用/流式分片这种
/// 只占少数的路径；假端点可以把每一帧都摆出来断言。</para>
/// </summary>
public class AiProtocolTests
{
    // ── 协议解析与端点归一化 ────────────────────────────────────────────────

    [Theory]
    [InlineData("gemini", AiProtocol.Gemini)]
    [InlineData("Google", AiProtocol.Gemini)]
    [InlineData("claude", AiProtocol.Anthropic)]
    [InlineData("ANTHROPIC", AiProtocol.Anthropic)]
    [InlineData("openai", AiProtocol.OpenAI)]
    [InlineData("2", AiProtocol.Anthropic)]
    [InlineData("3", AiProtocol.OpenAIResponses)]
    [InlineData("responses", AiProtocol.OpenAIResponses)]
    [InlineData("OpenAI-Responses", AiProtocol.OpenAIResponses)]
    [InlineData("1", AiProtocol.Gemini)]
    [InlineData("", AiProtocol.OpenAI)]
    [InlineData("乱写的", AiProtocol.OpenAI)]
    public void Parse_IsForgiving(string raw, AiProtocol expected)
        => AiProtocols.Parse(raw).Should().Be(expected);

    [Theory]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/v1", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/v1/messages", "https://api.anthropic.com/v1/messages")]
    [InlineData("", "https://api.anthropic.com/v1/messages")]
    public void Anthropic_UrlIsNormalized(string endpoint, string expected)
        => AnthropicChatClient.BuildMessagesUrl(endpoint).Should().Be(expected);

    [Theory]
    [InlineData("https://generativelanguage.googleapis.com", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/models", "https://generativelanguage.googleapis.com/v1beta")]
    [InlineData("https://generativelanguage.googleapis.com/v1", "https://generativelanguage.googleapis.com/v1")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/v1beta")]
    public void Gemini_BaseUrlIsNormalized(string endpoint, string expected)
        => GeminiChatClient.BuildBaseUrl(endpoint).Should().Be(expected);

    [Fact]
    public void Gemini_UrlCarriesModelAndVerb()
    {
        GeminiChatClient.BuildUrl("http://h:1/v1beta", "gemini-3-flash", stream: false)
            .Should().Be("http://h:1/v1beta/models/gemini-3-flash:generateContent");

        GeminiChatClient.BuildUrl("http://h:1/v1beta", "gemini-3-flash", stream: true)
            .Should().Be("http://h:1/v1beta/models/gemini-3-flash:streamGenerateContent?alt=sse");
    }

    // ── 工厂分发 ────────────────────────────────────────────────────────────

    [Fact]
    public void Factory_DispatchesByProtocol()
    {
        AiChatClientFactory.Create(new AiModel { Protocol = AiProtocol.Anthropic }, "k", "http://127.0.0.1:1", "m")
            .Should().BeOfType<AnthropicChatClient>();
        AiChatClientFactory.Create(new AiModel { Protocol = AiProtocol.Gemini }, "k", "http://127.0.0.1:1", "m")
            .Should().BeOfType<GeminiChatClient>();
        AiChatClientFactory.Create(new AiModel { Protocol = AiProtocol.OpenAIResponses }, "k", "http://127.0.0.1:1/v1", "m")
            .Should().BeOfType<OpenAIResponsesChatClient>();
        AiChatClientFactory.Create(new AiModel { Protocol = AiProtocol.OpenAI }, "k", "http://127.0.0.1:1/v1", "m")
            .Should().NotBeOfType<AnthropicChatClient>();
    }

    // ── Anthropic ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Anthropic_RequestShape_And_ResponseParsing()
    {
        using var server = new FakeServer();
        server.Respond("""
        {"id":"msg_1","type":"message","role":"assistant","model":"claude-x",
         "content":[{"type":"text","text":"你好"},
                    {"type":"tool_use","id":"toolu_1","name":"Read","input":{"path":"a.txt"}}],
         "stop_reason":"tool_use",
         "usage":{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":3}}
        """);

        using var client = new AnthropicChatClient(server.BaseUrl, "sk-ant", "claude-x", server.Http);
        var options = new ChatOptions
        {
            Instructions = "你是测试助手",
            MaxOutputTokens = 1234,
            Temperature = 1.7f,         // 会被夹到 1（Claude 上限）
            Tools = [AIFunctionFactory.Create((string path) => "ok", "Read", "读取文件")],
        };

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "帮我读 a.txt")], options);

        // ── 请求 ──
        var request = server.Requests.Single();
        request.Path.Should().Be("/v1/messages");
        request.Headers.Should().ContainKey("x-api-key").WhoseValue.Should().Be("sk-ant");
        request.Headers.Should().ContainKey("anthropic-version").WhoseValue.Should().Be("2023-06-01");

        var body = JObject.Parse(request.Body);
        body["model"]!.Value<string>().Should().Be("claude-x");
        body["max_tokens"]!.Value<int>().Should().Be(1234, "Anthropic 的 max_tokens 是必填项");
        body["system"]!.Value<string>().Should().Be("你是测试助手");
        body["temperature"]!.Value<double>().Should().Be(1.0, "Claude 的 temperature 上限是 1，超了会 400");
        body["messages"]![0]!["role"]!.Value<string>().Should().Be("user");
        body["tools"]![0]!["name"]!.Value<string>().Should().Be("Read");
        body["tools"]![0]!["input_schema"]!["type"]!.Value<string>().Should().Be("object");
        body["tool_choice"]!["type"]!.Value<string>().Should().Be("auto");

        // ── 响应 ──
        response.Text.Should().Be("你好");
        response.FinishReason.Should().Be(ChatFinishReason.ToolCalls);

        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        call.CallId.Should().Be("toolu_1");
        call.Name.Should().Be("Read");
        call.Arguments!["path"]!.ToString().Should().Be("a.txt");

        // 缓存命中要算进 Input（TokenMeter 的口径是"Input 已含缓存"），并单列命中量
        response.Usage!.InputTokenCount.Should().Be(13);
        response.Usage.OutputTokenCount.Should().Be(5);
        response.Usage.CachedInputTokenCount.Should().Be(3);
    }

    [Fact]
    public async Task Anthropic_ToolResultGoesIntoUserTurn()
    {
        using var server = new FakeServer();
        server.Respond("""{"id":"m","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""");

        using var client = new AnthropicChatClient(server.BaseUrl, "k", "claude-x", server.Http);

        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "读 a.txt"),
            new(ChatRole.Assistant, [new FunctionCallContent("toolu_1", "Read", new Dictionary<string, object?> { ["path"] = "a.txt" })]),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "文件内容")]),
        };

        await client.GetResponseAsync(history, new ChatOptions { MaxOutputTokens = 64 });

        var body = JObject.Parse(server.Requests.Single().Body);
        var messages = (JArray)body["messages"]!;

        messages.Should().HaveCount(3);
        messages[1]!["role"]!.Value<string>().Should().Be("assistant");
        messages[1]!["content"]![0]!["type"]!.Value<string>().Should().Be("tool_use");

        messages[2]!["role"]!.Value<string>().Should().Be("user", "tool_result 只能挂在 user 消息下");
        messages[2]!["content"]![0]!["type"]!.Value<string>().Should().Be("tool_result");
        messages[2]!["content"]![0]!["tool_use_id"]!.Value<string>().Should().Be("toolu_1");
    }

    [Fact]
    public async Task Anthropic_ConsecutiveSameRoleMessagesAreMerged()
    {
        using var server = new FakeServer();
        server.Respond("""{"id":"m","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""");

        using var client = new AnthropicChatClient(server.BaseUrl, "k", "claude-x", server.Http);

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User, "第一句"),
            new ChatMessage(ChatRole.User, "第二句"),
        ], new ChatOptions { MaxOutputTokens = 32 });

        var messages = (JArray)JObject.Parse(server.Requests.Single().Body)["messages"]!;
        messages.Should().HaveCount(1, "连续同角色必须合并，否则 Anthropic 400");
        messages[0]!["content"]!.Should().HaveCount(2);
    }

    [Fact]
    public async Task Anthropic_Streaming_AccumulatesTextAndToolArguments()
    {
        using var server = new FakeServer();
        server.RespondSse("""
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","model":"claude-x","usage":{"input_tokens":7}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hel"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"lo"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_9","name":"Read","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"pa"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"th\":\"a.txt\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":9}}

        event: message_stop
        data: {"type":"message_stop"}

        """);

        using var client = new AnthropicChatClient(server.BaseUrl, "k", "claude-x", server.Http);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 128 }))
        {
            updates.Add(update);
        }

        string.Concat(updates.Select(u => u.Text)).Should().Be("Hello");

        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        call.Name.Should().Be("Read");
        call.CallId.Should().Be("toolu_9");
        call.Arguments!["path"]!.ToString().Should().Be("a.txt", "逐片 JSON 必须累积完整再交给上层");

        var usage = updates.SelectMany(u => u.Contents).OfType<UsageContent>().Single();
        usage.Details.InputTokenCount.Should().Be(7);
        usage.Details.OutputTokenCount.Should().Be(9);

        updates[^1].FinishReason.Should().Be(ChatFinishReason.ToolCalls);
    }

    // ── Gemini ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Gemini_RequestShape_And_ResponseParsing()
    {
        using var server = new FakeServer();
        server.Respond("""
        {"candidates":[{"content":{"role":"model","parts":[
            {"text":"你好"},
            {"functionCall":{"name":"Read","args":{"path":"b.txt"}}}]},"finishReason":"STOP"}],
         "usageMetadata":{"promptTokenCount":11,"candidatesTokenCount":4,"cachedContentTokenCount":2},
         "modelVersion":"gemini-x"}
        """);

        using var client = new GeminiChatClient(server.BaseUrl + "/v1beta", "AIza-key", "gemini-x", server.Http);
        var options = new ChatOptions
        {
            Instructions = "你是测试助手",
            MaxOutputTokens = 777,
            Tools = [AIFunctionFactory.Create((string path) => "ok", "Read", "读取文件")],
        };

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        var request = server.Requests.Single();
        request.Path.Should().Be("/v1beta/models/gemini-x:generateContent");
        request.Headers.Should().ContainKey("x-goog-api-key").WhoseValue.Should().Be("AIza-key");

        var body = JObject.Parse(request.Body);
        body["systemInstruction"]!["parts"]![0]!["text"]!.Value<string>().Should().Be("你是测试助手");
        body["contents"]![0]!["role"]!.Value<string>().Should().Be("user");
        body["generationConfig"]!["maxOutputTokens"]!.Value<int>().Should().Be(777);
        body["tools"]![0]!["functionDeclarations"]![0]!["name"]!.Value<string>().Should().Be("Read");

        // ★ 这条是"能用"与"必 400"的分界线：Gemini 不认 $schema / additionalProperties
        var parameters = (JObject)body["tools"]![0]!["functionDeclarations"]![0]!["parameters"]!;
        parameters.Properties().Select(p => p.Name)
            .Should().NotContain(["$schema", "additionalProperties", "$defs"]);

        response.Text.Should().Be("你好");
        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        call.Name.Should().Be("Read");
        call.Arguments!["path"]!.ToString().Should().Be("b.txt");
        response.Usage!.InputTokenCount.Should().Be(11);
        response.Usage.OutputTokenCount.Should().Be(4);
        response.Usage.CachedInputTokenCount.Should().Be(2);
    }

    [Fact]
    public async Task Gemini_FunctionResponseCarriesFunctionName()
    {
        using var server = new FakeServer();
        server.Respond("""{"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1}}""");

        using var client = new GeminiChatClient(server.BaseUrl, "k", "gemini-x", server.Http);

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User, "读 b.txt"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_0_Read", "Read", new Dictionary<string, object?> { ["path"] = "b.txt" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_0_Read", "内容")]),
        ], new ChatOptions { MaxOutputTokens = 64 });

        var contents = (JArray)JObject.Parse(server.Requests.Single().Body)["contents"]!;
        contents[1]!["role"]!.Value<string>().Should().Be("model");
        contents[2]!["role"]!.Value<string>().Should().Be("user");

        var responsePart = contents[2]!["parts"]![0]!["functionResponse"]!;
        responsePart["name"]!.Value<string>().Should().Be("Read",
            "Gemini 只认函数名，不认 callId；名字丢了模型就不知道这是哪个调用的结果");
        responsePart["response"]!["result"]!.ToString().Should().Be("内容");
    }

    [Fact]
    public async Task Gemini_Streaming_EmitsDeltasAndUsage()
    {
        using var server = new FakeServer();
        server.RespondSse("""
        data: {"candidates":[{"content":{"parts":[{"text":"He"}]}}]}

        data: {"candidates":[{"content":{"parts":[{"text":"llo"}]}}]}

        data: {"candidates":[{"content":{"parts":[{"functionCall":{"name":"Read","args":{"path":"c.txt"}}}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":5,"candidatesTokenCount":3}}

        """);

        using var client = new GeminiChatClient(server.BaseUrl, "k", "gemini-x", server.Http);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 64 }))
        {
            updates.Add(update);
        }

        server.Requests.Single().Path.Should().Be("/v1beta/models/gemini-x:streamGenerateContent?alt=sse");

        string.Concat(updates.Select(u => u.Text)).Should().Be("Hello");
        updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single()
            .Arguments!["path"]!.ToString().Should().Be("c.txt");
        updates.SelectMany(u => u.Contents).OfType<UsageContent>().Single()
            .Details.InputTokenCount.Should().Be(5);
        updates[^1].FinishReason.Should().Be(ChatFinishReason.Stop);
    }

    // ── Schema 净化 ────────────────────────────────────────────────────────

    [Fact]
    public void GeminiSchema_DropsUnsupportedKeys_AndFlattensNullableType()
    {
        var schema = System.Text.Json.JsonDocument.Parse("""
        {
          "$schema":"https://json-schema.org/draft/2020-12/schema",
          "$defs":{"x":{"type":"string"}},
          "type":"object",
          "additionalProperties":false,
          "properties":{
            "path":{"type":["string","null"],"description":"路径","additionalProperties":false},
            "count":{"type":"integer","exclusiveMinimum":0}
          },
          "required":["path"]
        }
        """).RootElement;

        var sanitized = GeminiSchema.Sanitize(schema);

        sanitized["$schema"].Should().BeNull();
        sanitized["additionalProperties"].Should().BeNull();
        sanitized["$defs"].Should().BeNull();

        sanitized["properties"]!["path"]!["type"]!.Value<string>().Should().Be("string");
        sanitized["properties"]!["path"]!["nullable"]!.Value<bool>().Should().BeTrue();
        sanitized["properties"]!["path"]!["additionalProperties"].Should().BeNull();
        sanitized["properties"]!["count"]!["exclusiveMinimum"].Should().BeNull("Gemini 不认 exclusiveMinimum");
        sanitized["properties"]!["count"]!["type"]!.Value<string>().Should().Be("integer");
    }

    // ── 与框架的接缝：工具调用要能被 FunctionInvokingChatClient 驱动 ──────────

    [Fact]
    public async Task Anthropic_ToolCall_IsExecutedByFunctionInvokingClient()
    {
        using var server = new FakeServer();

        // 第一次：模型要求调工具；第二次：拿到结果后给最终答复
        server.Respond("""
        {"id":"m1","content":[{"type":"tool_use","id":"toolu_1","name":"Echo","input":{"text":"hi"}}],
         "stop_reason":"tool_use","usage":{"input_tokens":3,"output_tokens":2}}
        """);
        server.Respond("""
        {"id":"m2","content":[{"type":"text","text":"收到：hi"}],
         "stop_reason":"end_turn","usage":{"input_tokens":5,"output_tokens":4}}
        """);

        using var inner = new AnthropicChatClient(server.BaseUrl, "k", "claude-x", server.Http);
        using var client = new FunctionInvokingChatClient(inner);

        string? echoed = null;
        var tool = AIFunctionFactory.Create((string text) =>
        {
            echoed = text;
            return $"echo:{text}";
        }, "Echo", "回显");

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "echo hi")],
            new ChatOptions { MaxOutputTokens = 64, Tools = [tool] });

        echoed.Should().Be("hi", "工具必须真的被调用");
        response.Text.Should().Be("收到：hi");

        server.Requests.Should().HaveCount(2);
        var second = JObject.Parse(server.Requests[1].Body);
        var toolResult = second["messages"]!.Last!["content"]!.Last!;
        toolResult["type"]!.Value<string>().Should().Be("tool_result");
        toolResult["tool_use_id"]!.Value<string>().Should().Be("toolu_1");
        toolResult["content"]!.ToString().Should().Contain("echo:hi");
    }

    // ── OpenAI Responses ───────────────────────────────────────────────────

    [Theory]
    [InlineData("https://api.openai.com", "https://api.openai.com/v1/responses")]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/responses")]
    [InlineData("https://api.openai.com/v1/responses", "https://api.openai.com/v1/responses")]
    [InlineData("", "https://api.openai.com/v1/responses")]
    public void Responses_UrlIsNormalized(string endpoint, string expected)
        => OpenAIResponsesChatClient.BuildUrl(endpoint).Should().Be(expected);

    [Fact]
    public async Task Responses_RequestShape_And_ResponseParsing()
    {
        using var server = new FakeServer();
        server.Respond("""
        {"id":"resp_1","object":"response","status":"completed","model":"gpt-5",
         "output":[{"type":"message","id":"msg_1","role":"assistant","status":"completed",
                    "content":[{"type":"output_text","text":"你好","annotations":[]}]},
                   {"type":"function_call","id":"fc_1","call_id":"call_1","name":"Read","arguments":"{\"path\":\"a.txt\"}","status":"completed"}],
         "usage":{"input_tokens":10,"input_tokens_details":{"cached_tokens":4},"output_tokens":6,"total_tokens":16}}
        """);

        using var client = new OpenAIResponsesChatClient(server.BaseUrl + "/v1", "sk-x", "gpt-5", server.Http);
        var options = new ChatOptions
        {
            Instructions = "你是测试助手",
            MaxOutputTokens = 321,
            Tools = [AIFunctionFactory.Create((string path) => "ok", "Read", "读取文件")],
        };

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "读 a.txt")], options);

        // ── 请求：Responses 的字段名与 chat/completions 完全不同 ──
        var request = server.Requests.Single();
        request.Path.Should().Be("/v1/responses");
        request.Headers.Should().ContainKey("Authorization").WhoseValue.Should().Be("Bearer sk-x");

        var body = JObject.Parse(request.Body);
        body["model"]!.Value<string>().Should().Be("gpt-5");
        body["instructions"]!.Value<string>().Should().Be("你是测试助手");
        body["max_output_tokens"]!.Value<int>().Should().Be(321);
        body["store"]!.Value<bool>().Should().BeFalse("本地工具不把对话留在服务端");

        var input = (JArray)body["input"]!;
        input[0]!["type"]!.Value<string>().Should().Be("message");
        input[0]!["role"]!.Value<string>().Should().Be("user");
        input[0]!["content"]![0]!["type"]!.Value<string>().Should().Be("input_text");

        // 工具声明是**扁平**结构（没有 chat 那层 function: 包裹）
        body["tools"]![0]!["type"]!.Value<string>().Should().Be("function");
        body["tools"]![0]!["name"]!.Value<string>().Should().Be("Read");
        body["tools"]![0]!["function"].Should().BeNull();
        body["tool_choice"]!.Value<string>().Should().Be("auto");

        // ── 响应 ──
        response.Text.Should().Be("你好");
        response.FinishReason.Should().Be(ChatFinishReason.ToolCalls);

        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        call.CallId.Should().Be("call_1");
        call.Name.Should().Be("Read");
        call.Arguments!["path"]!.ToString().Should().Be("a.txt");

        response.Usage!.InputTokenCount.Should().Be(10);
        response.Usage.OutputTokenCount.Should().Be(6);
        response.Usage.CachedInputTokenCount.Should().Be(4);
    }

    [Fact]
    public async Task Responses_ToolResultsAreSeparateInputItems()
    {
        using var server = new FakeServer();
        server.Respond("""{"id":"r","status":"completed","model":"gpt-5","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok"}]}],"usage":{"input_tokens":1,"output_tokens":1}}""");

        using var client = new OpenAIResponsesChatClient(server.BaseUrl, "k", "gpt-5", server.Http);

        await client.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User, "读 a.txt"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["path"] = "a.txt" })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "文件内容")]),
        ], new ChatOptions { MaxOutputTokens = 64 });

        var input = (JArray)JObject.Parse(server.Requests.Single().Body)["input"]!;

        input.Select(i => (string?)i["type"]).Should().Equal(
            ["message", "function_call", "function_call_output"],
            "工具调用与结果都是独立输入项，不是消息内容");

        input[1]!["call_id"]!.Value<string>().Should().Be("call_1");
        input[1]!["arguments"]!.Value<string>().Should().Contain("a.txt");
        input[2]!["call_id"]!.Value<string>().Should().Be("call_1");
        input[2]!["output"]!.ToString().Should().Be("文件内容");
    }

    [Fact]
    public async Task Responses_Streaming_KeepsUsageAndToolCall()
    {
        using var server = new FakeServer();
        server.RespondSse("""
        event: response.created
        data: {"type":"response.created","sequence_number":0,"response":{"id":"resp_9","status":"in_progress","model":"gpt-5","output":[]}}

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"Hel"}

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","sequence_number":2,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"lo"}

        event: response.output_item.added
        data: {"type":"response.output_item.added","sequence_number":3,"output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"Read","arguments":"","status":"in_progress"}}

        event: response.function_call_arguments.delta
        data: {"type":"response.function_call_arguments.delta","sequence_number":4,"item_id":"fc_1","output_index":1,"delta":"{\"pa"}

        event: response.function_call_arguments.delta
        data: {"type":"response.function_call_arguments.delta","sequence_number":5,"item_id":"fc_1","output_index":1,"delta":"th\":\"a.txt\"}"}

        event: response.output_item.done
        data: {"type":"response.output_item.done","sequence_number":6,"output_index":1,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"Read","arguments":"{\"path\":\"a.txt\"}","status":"completed"}}

        event: response.completed
        data: {"type":"response.completed","sequence_number":7,"response":{"id":"resp_9","status":"completed","model":"gpt-5","output":[],"usage":{"input_tokens":4,"input_tokens_details":{"cached_tokens":2},"output_tokens":3,"total_tokens":7}}}

        """);

        using var client = new OpenAIResponsesChatClient(server.BaseUrl, "k", "gpt-5", server.Http);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "go")], new ChatOptions { MaxOutputTokens = 64 }))
        {
            updates.Add(update);
        }

        server.Requests.Single().Path.Should().Be("/v1/responses");
        string.Concat(updates.Select(u => u.Text)).Should().Be("Hello");

        var call = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        call.Name.Should().Be("Read");
        call.Arguments!["path"]!.ToString().Should().Be("a.txt");

        // ★ 官方适配器在 response.completed 上直接把帧丢了 ⇒ 流式 usage 恒空；
        //   自己实现必须把这一帧的用量与结束原因带出来。
        var usage = updates.SelectMany(u => u.Contents).OfType<UsageContent>().Single();
        usage.Details.InputTokenCount.Should().Be(4);
        usage.Details.OutputTokenCount.Should().Be(3);
        usage.Details.CachedInputTokenCount.Should().Be(2);

        updates[^1].FinishReason.Should().Be(ChatFinishReason.ToolCalls);
    }

    // ── 真实服务端会显式写 null：解析必须不抛 ───────────────────────────────

    [Fact]
    public async Task Responses_ToleratesExplicitNulls()
    {
        using var server = new FakeServer();
        // 打真接口才见得到的形态：可选字段是 null 而不是缺省
        server.Respond("""
        {"id":"r","status":"completed","model":"m","incomplete_details":null,
         "output":[{"type":"message","content":[{"type":"output_text","text":"ok"}]}],
         "usage":{"input_tokens":1,"output_tokens":1,"input_tokens_details":null,"output_tokens_details":null}}
        """);

        using var client = new OpenAIResponsesChatClient(server.BaseUrl, "k", "m", server.Http);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 32 });

        response.Text.Should().Be("ok");
        response.Usage!.CachedInputTokenCount.Should().Be(0);
        response.FinishReason.Should().Be(ChatFinishReason.Stop);
    }

    [Fact]
    public async Task Anthropic_ToleratesExplicitNulls()
    {
        using var server = new FakeServer();
        server.Respond("""{"id":"m","content":[{"type":"text","text":"ok"}],"stop_reason":null,"usage":null}""");

        using var client = new AnthropicChatClient(server.BaseUrl, "k", "claude-x", server.Http);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 32 });

        response.Text.Should().Be("ok");
        response.Usage!.InputTokenCount.Should().Be(0);
    }

    [Fact]
    public async Task Gemini_ToleratesExplicitNulls()
    {
        using var server = new FakeServer();
        server.Respond("""
        {"candidates":[{"content":{"parts":[{"text":"ok"}]},"finishReason":"STOP"}],
         "usageMetadata":null,"promptFeedback":null,"modelVersion":null}
        """);

        using var client = new GeminiChatClient(server.BaseUrl, "k", "gemini-x", server.Http);
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { MaxOutputTokens = 32 });

        response.Text.Should().Be("ok");
        response.Usage.Should().BeNull();
    }

    // ── 配置持久化 ─────────────────────────────────────────────────────────

    [Fact]
    public void Protocol_SurvivesConfigRoundTrip_AndOldConfigDefaultsToOpenAI()
    {
        var json = JsonConvert.SerializeObject(new AiModel { Protocol = AiProtocol.Anthropic });
        json.Should().Contain("\"Protocol\":\"Anthropic\"", "config.json 要能人读人改");

        var restored = JsonConvert.DeserializeObject<AiModel>(json)!;
        restored.Protocol.Should().Be(AiProtocol.Anthropic);

        // 老配置没有这个字段 ⇒ 必须退回 OpenAI（否则升级后全员换协议）
        var legacy = JsonConvert.DeserializeObject<AiModel>("""{"Model":"GLM-5","Endpoint":"https://x/v1"}""")!;
        legacy.Protocol.Should().Be(AiProtocol.OpenAI);
    }
}

/// <summary>本地假端点：记录请求、按脚本回包（含 SSE）。</summary>
internal sealed class FakeServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly Queue<(int Status, string ContentType, string Body)> _replies = new();
    private readonly object _gate = new();

    public string BaseUrl { get; }
    public HttpClient Http { get; }
    public List<CapturedRequest> Requests { get; } = new();

    public FakeServer()
    {
        var port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _loop = Task.Run(LoopAsync);
    }

    public void Respond(string body, string contentType = "application/json")
    {
        lock (_gate) _replies.Enqueue((200, contentType, body));
    }

    public void RespondSse(string body) => Respond(body, "text/event-stream");

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (HttpListenerException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (InvalidOperationException) { return; }

            try
            {
                string body;
                using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    body = await reader.ReadToEndAsync();

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in context.Request.Headers)
                    headers[key] = context.Request.Headers[key] ?? "";

                lock (_gate)
                {
                    Requests.Add(new CapturedRequest(
                        context.Request.Url!.AbsolutePath + context.Request.Url.Query,
                        headers, body));
                }

                (int Status, string ContentType, string Body) reply;
                lock (_gate)
                {
                    reply = _replies.Count > 0 ? _replies.Dequeue() : (200, "application/json", "{}");
                }

                var bytes = Encoding.UTF8.GetBytes(reply.Body);
                context.Response.StatusCode = reply.Status;
                context.Response.ContentType = reply.ContentType;
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
            catch
            {
                try { context.Response.Abort(); } catch { }
            }
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        Http.Dispose();
        _cts.Dispose();
    }

    internal sealed record CapturedRequest(string Path, Dictionary<string, string> Headers, string Body);
}
