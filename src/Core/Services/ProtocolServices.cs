using Core.Enums;
using Core.Models;
using MQTTnet;
using MQTTnet.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Core.Helpers;

namespace Core.Services;

public class ProtocolProvider
{
    private readonly Dictionary<string, IProtocolService> _services = new()
    {
        { "HTTP", new HttpService() },
        { "WebSocket", new WebSocketService() },
        { "MQTT", new MqttService() }
    };

    public IProtocolService GetService(string protocol)
    {
        return _services.TryGetValue(protocol, out var service)
            ? service
            : throw new NotSupportedException($"不支持协议: {protocol}");
    }
}

public interface IProtocolService : IAsyncDisposable
{
    // 是否已连接（对 HTTP 永远返回 true 或逻辑上的可用状态）
    bool IsConnected { get; }

    // 执行核心逻辑：HTTP 是发送请求，WS/MQTT 是发送消息
    Task ExecuteAsync(ApiRequestModel request, ApiResponseModel response, CancellationToken ct);

    // 主动断开连接
    Task DisconnectAsync();
}

public class HttpService : IProtocolService, IAsyncDisposable
{
    private static readonly HttpClient _client = new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true // 支持自签名证书
    })
    { Timeout = TimeSpan.FromSeconds(60) };



    public bool IsConnected => true; // HTTP 是无状态的

    public async Task ExecuteAsync(ApiRequestModel request, ApiResponseModel response, CancellationToken ct)
    {
        response.Status = ApiTestStatus.Running;
        response.AssertionResults.Clear();
        response.ResponseHeaders.Clear();
        response.StatusCode = 0;
        var sw = Stopwatch.StartNew();

        try
        {
            var urlBuilder = new UriBuilder(request.Url);
            // 提取参数处理逻辑到私有方法
            ApplyQueryParams(urlBuilder, request);

            using var req = new HttpRequestMessage(new HttpMethod(request.Method), urlBuilder.Uri);

            // 注入 Body（先建 Content，Content-* 头才有落点）
            if (request.Method is "POST" or "PUT" or "PATCH" && !string.IsNullOrEmpty(request.Body))
                req.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");

            // 注入 Headers；Content-Type 等属于内容的头写到 Content 上
            foreach (var h in request.Headers.Where(h => h.IsEnabled && !string.IsNullOrEmpty(h.Key)))
            {
                var key = h.Key.Trim();

                if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    if (req.Content != null && MediaTypeHeaderValue.TryParse(h.Value, out var mediaType))
                        req.Content.Headers.ContentType = mediaType;
                    continue;
                }

                if (!req.Headers.TryAddWithoutValidation(key, h.Value))
                    req.Content?.Headers.TryAddWithoutValidation(key, h.Value);
            }

            // 注入认证（显式 Authorization 头优先）
            ApplyAuth(req, request);

            var res = await _client.SendAsync(req, ct);
            response.StatusCode = (int)res.StatusCode;
            response.StatusDescription = string.IsNullOrWhiteSpace(res.ReasonPhrase)
                ? res.StatusCode.ToString()
                : res.ReasonPhrase;
            response.RawBody = await res.Content.ReadAsStringAsync(ct);
            response.PrettyBody = TryFormatJson(response.RawBody);
            response.Size = FormatSize(Encoding.UTF8.GetByteCount(response.RawBody ?? string.Empty));

            // 响应头处理
            foreach (var h in res.Headers.Concat(res.Content.Headers))
                response.ResponseHeaders[h.Key] = string.Join(", ", h.Value);

            RunAssertions(request, response);
            response.Status = response.AssertionResults.Count == 0
                || response.AssertionResults.All(r => r.Passed)
                ? ApiTestStatus.Success
                : ApiTestStatus.Failed;
        }
        catch (Exception ex)
        {
            response.RawBody = ex is OperationCanceledException ? "请求已取消" : $"请求失败: {ex.Message}";
            response.PrettyBody = response.RawBody;
            response.StatusDescription = "Error";
            response.Status = ApiTestStatus.Failed;
        }
        finally
        {
            response.ElapsedMilliseconds = sw.ElapsedMilliseconds;
        }
    }

    private static void ApplyAuth(HttpRequestMessage req, ApiRequestModel request)
    {
        if (req.Headers.Authorization != null) return;

        switch (request.AuthType)
        {
            case AuthType.Basic:
                var basic = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes($"{request.AuthUsername}:{request.AuthPassword}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                break;

            case AuthType.BearerToken when !string.IsNullOrEmpty(request.AuthToken):
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.AuthToken);
                break;
        }
    }

    private static string FormatSize(int bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / 1024.0 / 1024.0:0.#} MB";
    }

    private void ApplyQueryParams(UriBuilder builder, ApiRequestModel request)
    {
        var enabledParams = request.Params.Where(p => p.IsEnabled && !string.IsNullOrEmpty(p.Key)).ToList();
        if (!enabledParams.Any()) return;

        var paramQuery = string.Join("&", enabledParams.Select(p =>
            $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value ?? string.Empty)}"));

        // URL 中已带参数时不能直接覆盖
        var existing = builder.Query.TrimStart('?');
        builder.Query = string.IsNullOrEmpty(existing)
            ? paramQuery
            : $"{existing}&{paramQuery}";
    }

    private static string TryFormatJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;

        try
        {
            var token = JToken.Parse(raw);
            return token.ToString(Formatting.Indented);
        }
        catch { return raw; }
    }

    public static void RunAssertions(ApiRequestModel req, ApiResponseModel resp)
    {
        resp.AssertionResults.Clear();

        foreach (var a in req.Assertions)
        {
            if (string.IsNullOrWhiteSpace(a.Field)) continue;

            string actual = a.Field.Trim().ToLowerInvariant() switch
            {
                "status" or "statuscode" => resp.StatusCode.ToString(),
                "body" => resp.RawBody ?? string.Empty,
                _ => resp.ResponseHeaders
                    .FirstOrDefault(kv => string.Equals(kv.Key, a.Field.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Value ?? string.Empty
            };

            string expected = a.Expected ?? string.Empty;
            bool passed = a.Operator switch
            {
                "equals" => string.Equals(actual, expected, StringComparison.Ordinal),
                "notEquals" => !string.Equals(actual, expected, StringComparison.Ordinal),
                "contains" => actual.Contains(expected, StringComparison.Ordinal),
                "startsWith" => actual.StartsWith(expected, StringComparison.Ordinal),
                "notEmpty" => !string.IsNullOrEmpty(actual),
                _ => false
            };

            resp.AssertionResults.Add(new AssertionResultModel
            {
                Field = a.Field,
                Passed = passed,
                Expected = expected,
                Actual = actual.Length > 100 ? actual[..100] + "..." : actual
            });
        }
    }

    public Task DisconnectAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask; // 不要 Dispose HttpClient
}

public class WebSocketService : IProtocolService
{
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _receiveCts;

    public bool IsConnected => _ws?.State == WebSocketState.Open;

    public async Task ExecuteAsync(ApiRequestModel request, ApiResponseModel response, CancellationToken ct)
    {
        // 如果未连接，先建立连接
        if (!IsConnected)
        {
            await ConnectInternalAsync(request, response, ct);
            if (!IsConnected) return;
        }

        if (string.IsNullOrEmpty(request.Body)) return;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(request.Body);
            await _ws!.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);

            AddMessage(response, MessageDirection.Outbound, request.Body);
            response.Status = ApiTestStatus.Success;
        }
        catch (Exception ex)
        {
            AddMessage(response, MessageDirection.System, $"发送失败: {ex.Message}");
            response.Status = ApiTestStatus.Failed;
        }
    }

    public async Task ConnectInternalAsync(ApiRequestModel request, ApiResponseModel response, CancellationToken ct)
    {
        try
        {
            await DisconnectAsync();

            var uri = BuildUri(request.Url);
            _ws = new ClientWebSocket();

            if (request.IgnoreSslErrors)
                _ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;

            if (!string.IsNullOrEmpty(request.AuthToken))
            {
                _ws.Options.SetRequestHeader("Authorization", $"Bearer {request.AuthToken}");
            }
            else if (!string.IsNullOrEmpty(request.Username))
            {
                var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{request.Username}:{request.Password}"));
                _ws.Options.SetRequestHeader("Authorization", $"Basic {auth}");
            }

            await _ws.ConnectAsync(uri, ct);

            response.IsConnected = true;
            response.Status = ApiTestStatus.Running;
            AddMessage(response, MessageDirection.System, $"✓ 已连接到 {uri}");

            _receiveCts = new CancellationTokenSource();
            _ = ReceiveLoopAsync(response, _receiveCts.Token);
        }
        catch (Exception ex)
        {
            _ws?.Dispose();
            _ws = null;
            response.IsConnected = false;
            response.Status = ApiTestStatus.Failed;
            AddMessage(response, MessageDirection.System, $"✗ 连接失败: {ex.Message}");
        }
    }

    private static Uri BuildUri(string url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0) throw new UriFormatException("WebSocket 地址为空");
        if (!raw.Contains("://")) raw = "ws://" + raw;

        var uri = new Uri(raw);
        var builder = new UriBuilder(uri);

        builder.Scheme = uri.Scheme.ToLowerInvariant() switch
        {
            "https" => "wss",
            "http" => "ws",
            "wss" => "wss",
            _ => "ws"
        };

        return builder.Uri;
    }

    private async Task ReceiveLoopAsync(ApiResponseModel response, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var messageBuffer = new MemoryStream();

        try
        {
            while (IsConnected && !ct.IsCancellationRequested)
            {
                messageBuffer.SetLength(0);

                WebSocketReceiveResult result;
                do
                {
                    result = await _ws!.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                        }
                        catch { }
                        return;
                    }

                    // 分片消息需要拼接完整后再展示
                    messageBuffer.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var msg = Encoding.UTF8.GetString(messageBuffer.ToArray());
                AddMessage(response, MessageDirection.Inbound, msg);
            }
        }
        catch (OperationCanceledException)
        {
            // 主动断开，无需提示
        }
        catch (Exception ex)
        {
            AddMessage(response, MessageDirection.System, $"连接异常: {ex.Message}");
        }
        finally
        {
            DisposeSocket();
            response.IsConnected = false;
            response.Status = ApiTestStatus.Idle;
            AddMessage(response, MessageDirection.System, "连接已断开");
        }
    }

    private static void AddMessage(ApiResponseModel response, MessageDirection direction, string content)
    {
        var msg = new ApiMessageModel { Direction = direction, Content = content, Timestamp = DateTime.Now };
        UiThread.Run(() => response.MessageStream.Add(msg));
    }

    public async Task DisconnectAsync()
    {
        _receiveCts?.Cancel();

        var ws = _ws;
        _ws = null;

        if (ws != null)
        {
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
            }
            catch { }
            finally
            {
                ws.Dispose();
            }
        }

        _receiveCts?.Dispose();
        _receiveCts = null;
    }

    private void DisposeSocket()
    {
        var ws = _ws;
        _ws = null;
        try { ws?.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}
public class MqttService : IProtocolService, IAsyncDisposable
{
    private IMqttClient? _client;

    private readonly MqttClientFactory _factory = new();

    public bool IsConnected => _client?.IsConnected ?? false;

    public async Task ExecuteAsync(ApiRequestModel request,
        ApiResponseModel response, CancellationToken ct)
    {
        // 未连接则先连接，连接成功后再按 Topic 发布消息
        if (_client?.IsConnected != true)
        {
            await ConnectAsync(request, response, ct);
            if (_client?.IsConnected != true) return;
        }

        if (!string.IsNullOrWhiteSpace(request.Topic))
            await PublishAsync(request, response, ct);
    }

    public async Task ConnectAsync(ApiRequestModel request,
        ApiResponseModel response, CancellationToken ct)
    {
        try
        {
            DisposeClient();

            _client = _factory.CreateMqttClient();

            var (host, port, useTls) = ParseEndpoint(request.Url);

            var optionsBuilder = new MqttClientOptionsBuilder()
                .WithTcpServer(host, port)
                .WithClientId(string.IsNullOrWhiteSpace(request.ClientId)
                    ? $"TestClient_{Guid.NewGuid():N}".Substring(0, 20)
                    : request.ClientId)
                .WithKeepAlivePeriod(TimeSpan.FromSeconds(60))
                .WithCleanSession();

            if (useTls)
                optionsBuilder.WithTlsOptions(o =>
                    o.UseTls()
                        .WithAllowUntrustedCertificates()
                        .WithIgnoreCertificateChainErrors()
                        .WithIgnoreCertificateRevocationErrors());

            if (!string.IsNullOrEmpty(request.Username))
                optionsBuilder.WithCredentials(request.Username, request.Password);

            _client.ApplicationMessageReceivedAsync += e =>
            {
                string payload = e.ApplicationMessage.ConvertPayloadToString();
                string topic = e.ApplicationMessage.Topic;

                PostToUi(() => response.MessageStream.Add(new ApiMessageModel
                {
                    Direction = MessageDirection.Inbound,
                    Topic = topic,
                    Content = $"{topic}: {payload}",
                    Timestamp = DateTime.Now
                }));

                return Task.CompletedTask;
            };

            _client.DisconnectedAsync += e =>
            {
                PostToUi(() =>
                {
                    response.IsConnected = false;
                    response.Status = ApiTestStatus.Idle;
                    response.MessageStream.Add(new ApiMessageModel
                    {
                        Direction = MessageDirection.System,
                        Content = $"连接断开: {e.ReasonString ?? "未知原因"}",

                        Timestamp = DateTime.Now
                    });
                });
                return Task.CompletedTask;
            };

            await _client.ConnectAsync(optionsBuilder.Build(), ct);

            response.IsConnected = true;
            response.Status = ApiTestStatus.Running;
            response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.System,
                Content = $"✓ 已连接到 {host}:{port}{(useTls ? " (TLS)" : "")}",
                Timestamp = DateTime.Now
            });

            // 订阅主题
            var qos = ToQos(request.QoS);
            foreach (var topic in (request.SubscribeTopics ?? new()).Where(t => !string.IsNullOrWhiteSpace(t)))
            {
                await _client.SubscribeAsync(new MqttTopicFilterBuilder()
                    .WithTopic(topic)
                    .WithQualityOfServiceLevel(qos)
                    .Build(), ct);

                response.MessageStream.Add(new ApiMessageModel
                {
                    Direction = MessageDirection.System,
                    Content = $"↳ 已订阅: {topic} (QoS {(int)qos})",
                    Timestamp = DateTime.Now
                });
            }
        }
        catch (Exception ex)
        {
            DisposeClient();
            response.IsConnected = false;
            response.Status = ApiTestStatus.Failed;
            response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.System,
                Content = $"✗ 连接失败: {ex.Message}",
                Timestamp = DateTime.Now
            });
        }
    }

    public async Task SubscribeAsync(string topic, int qos)
    {
        if (_client?.IsConnected != true)
            throw new InvalidOperationException("MQTT 未连接");

        await _client.SubscribeAsync(new MqttTopicFilterBuilder()
            .WithTopic(topic)
            .WithQualityOfServiceLevel(ToQos(qos))
            .Build());
    }

    private static (string host, int port, bool useTls) ParseEndpoint(string url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0) throw new UriFormatException("MQTT 地址为空");
        if (!raw.Contains("://")) raw = "mqtt://" + raw;

        var uri = new Uri(raw);
        bool useTls = uri.Scheme.Equals("mqtts", StringComparison.OrdinalIgnoreCase)
                      || uri.Scheme.Equals("ssl", StringComparison.OrdinalIgnoreCase)
                      || uri.Scheme.Equals("tls", StringComparison.OrdinalIgnoreCase);

        int port = uri.IsDefaultPort || uri.Port <= 0
            ? (useTls ? 8883 : 1883)
            : uri.Port;

        return (uri.Host, port, useTls);
    }

    private static MqttQualityOfServiceLevel ToQos(int qos) =>
        (MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2);

    private static void PostToUi(Action action)
    {
        UiThread.Run(action);
    }

    private async Task PublishAsync(ApiRequestModel request,
        ApiResponseModel response, CancellationToken ct)
    {
        try
        {
            if (_client?.IsConnected != true)
                throw new InvalidOperationException("MQTT 未连接");

            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(request.Topic)
                .WithPayload(Encoding.UTF8.GetBytes(request.Body ?? string.Empty))
                .WithQualityOfServiceLevel(ToQos(request.QoS))
                .WithRetainFlag(request.Retain)
                .Build();

            await _client.PublishAsync(msg, ct);

            response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.Outbound,
                Topic = request.Topic,
                Content = $"{request.Topic}: {request.Body}",
                Timestamp = DateTime.Now
            });
        }
        catch (Exception ex)
        {
            response.MessageStream.Add(new ApiMessageModel
            {
                Direction = MessageDirection.System,
                Content = $"发布失败: {ex.Message}",
                Timestamp = DateTime.Now
            });
        }
    }

    private void DisposeClient()
    {
        var client = _client;
        _client = null;
        try { client?.Dispose(); } catch { }
    }

    public async Task DisconnectAsync()
    {
        var client = _client;
        _client = null;
        if (client == null) return;

        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync();
        }
        catch { }
        finally
        {
            client.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}