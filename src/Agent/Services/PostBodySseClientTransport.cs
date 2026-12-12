using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Agent.Services;

/// <summary>SSE 端点没给出 endpoint 事件（多半是纯 Streamable HTTP 服务），交给 SDK 内置传输处理。</summary>
public sealed class SseEndpointUnavailableException : Exception
{
    public SseEndpointUnavailableException(string message) : base(message) { }
}

/// <summary>
/// 兼容两种 HTTP MCP 形态的混合客户端传输：
///   ① 标准 SSE：GET /sse 收到 endpoint 事件后，POST 只回 accepted，业务响应从 SSE 流推送；
///   ② POST-body 变体（kb-agent 这类）：GET /sse 只发 endpoint + keepalive，业务响应直接放在 POST 的 HTTP body 里。
/// SDK 内置 HttpClientTransport 只支持 ① 或纯 Streamable HTTP，遇到 ② 会一直等 SSE 推送直到
/// "Initialization timed out"。这里两条路都接：POST body 有 jsonrpc 就用它，否则等 SSE 推送。
/// 不记录任何 Header/消息正文，避免 token 落日志。
/// </summary>
public sealed class PostBodySseClientTransport : IClientTransport
{
    private readonly Uri _endpoint;
    private readonly Dictionary<string, string> _headers;
    private readonly TimeSpan _connectTimeout;
    private static readonly HttpClient Http = new();

    public string Name => "hybrid-http-mcp";

    public PostBodySseClientTransport(Uri endpoint, Dictionary<string, string> headers,
        TimeSpan connectTimeout)
    {
        _endpoint = endpoint;
        _headers = headers ?? new();
        _connectTimeout = connectTimeout;
    }

    public async Task<ITransport> ConnectAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_connectTimeout);

        var req = new HttpRequestMessage(HttpMethod.Get, _endpoint);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        foreach (var kv in _headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

        HttpResponseMessage resp;
        try
        {
            resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new TimeoutException($"SSE 端点连接超时（{_connectTimeout.TotalSeconds}s）");
        }

        if (!resp.IsSuccessStatusCode ||
            resp.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) != true)
        {
            resp.Dispose();
            throw new SseEndpointUnavailableException("端点没有返回 text/event-stream，不是 SSE 服务");
        }

        var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        var reader = new StreamReader(stream);
        string? eventName = null;
        string? endpointUrl = null;

        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var data = line[5..].Trim();
                if (eventName == "endpoint" && Uri.TryCreate(data, UriKind.Absolute, out var uri))
                {
                    endpointUrl = data;
                    break;
                }
            }
            else if (line.Length == 0)
            {
                eventName = null;
            }
        }

        if (endpointUrl is null)
        {
            reader.Dispose();
            resp.Dispose();
            throw new SseEndpointUnavailableException("SSE 流未收到 endpoint 事件");
        }

        return new HybridSession(new Uri(endpointUrl), _headers, resp, reader, ct);
    }

    private sealed class HybridSession : ITransport
    {
        private readonly Uri _messages;
        private readonly Dictionary<string, string> _headers;
        private readonly HttpResponseMessage _sseResponse;
        private readonly StreamReader _sseReader;
        private readonly CancellationTokenSource _cts;
        private readonly Channel<JsonRpcMessage> _channel =
            Channel.CreateUnbounded<JsonRpcMessage>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
        private readonly ConcurrentDictionary<string, byte> _seenIds = new(StringComparer.Ordinal);

        public string? SessionId => null;
        public ChannelReader<JsonRpcMessage> MessageReader => _channel.Reader;

        public HybridSession(Uri messages, Dictionary<string, string> headers,
            HttpResponseMessage sseResponse, StreamReader sseReader, CancellationToken outerCt)
        {
            _messages = messages;
            _headers = headers;
            _sseResponse = sseResponse;
            _sseReader = sseReader;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            _ = Task.Run(PumpSseAsync);
        }

        /// <summary>标准 SSE 服务的响应从这里进来；keepalive 等非 JSON 行直接忽略。</summary>
        private async Task PumpSseAsync()
        {
            try
            {
                string? eventName = null;
                while (await _sseReader.ReadLineAsync(_cts.Token) is { } line)
                {
                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        eventName = line[6..].Trim();
                        continue;
                    }
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var data = line[5..].Trim();
                        if (data.StartsWith('{') && data.Contains("\"jsonrpc\"", StringComparison.Ordinal))
                            Publish(data);
                    }
                    else if (line.Length == 0) eventName = null;
                }
            }
            catch (OperationCanceledException) { }
            catch { /* SSE 断开：若服务端走 POST-body 通道，会话仍可用，不在此处完成 channel */ }
        }

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken ct)
        {
            var json = JsonSerializer.Serialize(message, McpJsonUtilities.DefaultOptions);
            using var req = new HttpRequestMessage(HttpMethod.Post, _messages)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            foreach (var kv in _headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            using var resp = await Http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"MCP POST 失败 ({(int)resp.StatusCode}): {text}");

            if (string.IsNullOrWhiteSpace(text) || !text.Contains("\"jsonrpc\"", StringComparison.Ordinal)) return;

            // kb-agent 等业务响应包了一层 {"code":0,"data":{jsonrpc...}}，剥壳后按 JSON-RPC 投递
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var payload = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                ? data.GetRawText()
                : text;
            Publish(payload);
        }

        private void Publish(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("id", out var idElement))
                {
                    var id = idElement.ToString();
                    if (!string.IsNullOrEmpty(id) && !_seenIds.TryAdd(id, 0)) return; // SSE/POST 双通道去重
                }
                var reply = JsonSerializer.Deserialize<JsonRpcMessage>(json, McpJsonUtilities.DefaultOptions);
                if (reply is not null) _channel.Writer.TryWrite(reply);
            }
            catch { /* 忽略非法 JSON 帧 */ }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _channel.Writer.TryComplete();
            _sseReader.Dispose();
            _sseResponse.Dispose();
            _cts.Dispose();
            await ValueTask.CompletedTask;
        }
    }
}
