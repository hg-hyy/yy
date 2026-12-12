using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using A2A;
using Agent.Interfaces;
using Core.Interfaces;
using Core.Models;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.A2A;
using Microsoft.Extensions.AI;
using Core.Services;

namespace Agent.Services;

/// <summary>
/// A2A 客户端实现。通信链路完全走官方 Agent Framework：
/// <c>A2ACardResolver</c> 发现 AgentCard → <c>card.AsAIAgent()</c> 建立远端 Agent →
/// <c>RunAsync</c> / <c>RunStreamingAsync</c> 发消息。工具侧由于 AgentFactory 是同步构建，
/// 用 <see cref="AIFunctionFactory"/> 包一个「首次调用时再发现卡片」的延迟函数，
/// 避免启动时被远端不可达拖住，也避免每次重建 Agent 都重新发 HTTP。
///
/// ★ 2026-11-15 A 档（把已有客户端用完整）：
///   1. 回复不再只取 <c>response.Text</c> —— Artifact / DataPart / 任务状态走 <see cref="A2AProtocol"/> 展开；
///   2. 卡片声明 streaming 时自动走 SSE 流式聚合，并提供 <see cref="SendStreamingAsync"/> 增量 API；
///   3. 卡片缓存带 10 分钟 TTL（supportedInterfaces / securitySchemes 会变，不能永久缓存）；
///   4. 安全声明解析进发现结果与工具描述，401/403 给「去哪儿填 Headers」的明确提示。
///   纯逻辑全部在 A2AProtocol，本类只管编排和网络 —— 这样契约可以离线验证。
/// </summary>
public class A2AService : IA2AService
{
    private sealed record CardEntry(AgentCard Card, DateTimeOffset FetchedAt);

    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// gRPC 绑定注册（2026-12-01）。
    ///
    /// <para><b>为什么必须显式注册</b>：gRPC 客户端在官方 <c>A2A.Grpc</c> 卫星包里
    /// （核心 <c>A2A</c> 包不含 Grpc.*），<c>A2AClientFactory</c> 默认只认识 JSONRPC / HTTP+JSON。
    /// 不注册的话，卡片里声明了 GRPC 接口也解析不出客户端，只会退回默认绑定。</para>
    ///
    /// <para>静态构造里做一次即可（重复注册官方实现会抛，所以吞掉异常）。</para>
    /// </summary>
    static A2AService()
    {
        try { A2A.Grpc.A2AGrpcClientRegistration.Register(); }
        catch { /* 已注册过（多个宿主同进程）—— 注册是幂等语义，忽略 */ }
    }

    private readonly IStorageService _storage;

    // 卡片缓存：工具描述、管理界面的「上次发现」都从这里取。
    // key 用规范化后的基地址（同一端点不同写法不会重复请求）；带 TTL，过期即重新发现。
    private readonly ConcurrentDictionary<string, CardEntry> _cards = new(StringComparer.OrdinalIgnoreCase);

    public A2AService(IStorageService storage) => _storage = storage;

    public IReadOnlyList<A2AAgentConfig> GetEndpoints()
        => _storage.ConfigModel.A2AConfig.Agents.ToList();

    public IReadOnlyList<AIFunction> GetTools()
    {
        var endpoints = GetEndpoints()
            .Where(e => e.IsEnabled && !string.IsNullOrWhiteSpace(e.Url))
            .ToList();

        var result = new List<AIFunction>(endpoints.Count);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < endpoints.Count; i++)
        {
            var cfg = endpoints[i];
            var card = TryGetCachedCard(cfg.Url);
            var info = card is null ? null : A2AProtocol.ToCardInfo(card);

            string toolName = A2AProtocol.BuildToolName(
                !string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Name : card?.Name,
                TryGetHost(cfg.Url), i, usedNames);

            string toolDescription = A2AProtocol.BuildToolDescription(
                ResolveDisplayName(cfg, card),
                !string.IsNullOrWhiteSpace(cfg.Description) ? cfg.Description : card?.Description,
                info?.Skills,
                info?.SecuritySchemes,
                info?.Streaming ?? false);

            // 用局部委托固定 cfg，避免闭包捕获循环变量。
            Func<string, CancellationToken, Task<string>> invoke =
                (query, cancellationToken) => InvokeAsync(cfg, query, cancellationToken);

            result.Add(AIFunctionFactory.Create(invoke, new AIFunctionFactoryOptions
            {
                Name = toolName,
                Description = toolDescription
            }));

            // ★ 2026-12-01：每个端点再挂一条**任务生命周期**工具（get / cancel / resubscribe）。
            //   为什么不并进上面那条：主工具是"发消息拿答复"，语义与入参完全不同；
            //   合并会让模型在"继续上次那个任务"和"发新消息"之间混淆。
            //   代价是每个端点多一条小 schema（几十 token），换来"能追、能停"。
            // 生命周期工具的名字要用**同一个 basis** 再走一次 BuildToolName（它会自己加 a2a_ 前缀），
            // 直接拿已生成好的 toolName 再传进去会得到 a2a_a2a_xxx。
            string basis = !string.IsNullOrWhiteSpace(cfg.Name) ? cfg.Name : card?.Name ?? TryGetHost(cfg.Url) ?? "agent";
            string lifecycleName = A2AProtocol.BuildToolName(basis + " task", TryGetHost(cfg.Url), i, usedNames);
            Func<string, string?, CancellationToken, Task<string>> lifecycle =
                (action, taskId, cancellationToken) => LifecycleAsync(cfg, action, taskId, cancellationToken);

            result.Add(AIFunctionFactory.Create(lifecycle, new AIFunctionFactoryOptions
            {
                Name = lifecycleName,
                Description =
                    $"查询/取消/继续接收远端 Agent「{ResolveDisplayName(cfg, card)}」上**已有任务**的事件。"
                    + "action：get（查状态与产物）、cancel（请求远端停止）、resubscribe（断线后接着收增量）。"
                    + "taskId 省略时用该端点最近一次任务（发消息工具的返回里会带 taskId）。"
            }));
        }

        return result;
    }

    public async Task<A2ACardInfo> DiscoverAsync(A2AAgentConfig endpoint, CancellationToken ct = default)
    {
        var baseUri = A2AProtocol.NormalizeBaseUri(endpoint.Url);
        using var http = CreateHttpClient(endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DiscoveryTimeout);

        try
        {
            var card = await ResolveCardAsync(baseUri, http, timeout.Token);
            Remember(endpoint.Url, card);
            return A2AProtocol.ToCardInfo(card);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"{(int)DiscoveryTimeout.TotalSeconds} 秒内未获取到 AgentCard：{A2AProtocol.CardUrl(baseUri)}。"
                + "请确认远端服务已启动且暴露了 A2A well-known 端点。");
        }
        // A2ACardResolver 会把 HttpRequestException 包成 A2AException（官方实现行为），
        // 所以必须拆 inner 才能还原 404 / 状态码这类可排查的信息。
        catch (A2AException ex)
        {
            var status = (ex.InnerException as HttpRequestException)?.StatusCode
                         ?? A2AProtocol.ParseStatus(ex.Message);
            throw new InvalidOperationException(
                $"获取 AgentCard 失败（{A2AProtocol.CardUrl(baseUri)}）。{A2AProtocol.CardErrorHint(status, ex.Message)}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"获取 AgentCard 失败（{A2AProtocol.CardUrl(baseUri)}）。"
                + $"{A2AProtocol.CardErrorHint(ex.StatusCode, ex.Message)}", ex);
        }
    }

    public async Task<string> SendAsync(A2AAgentConfig endpoint, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("发给 A2A Agent 的消息不能为空。", nameof(message));

        var baseUri = A2AProtocol.NormalizeBaseUri(endpoint.Url);
        using var http = CreateHttpClient(endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);

        try
        {
            var card = await ResolveCardAsync(baseUri, http, timeout.Token);
            Remember(endpoint.Url, card);

            var agent = CreateAgent(endpoint, card, http);
            var session = await agent.CreateSessionAsync(timeout.Token);

            string text;
            if (card.Capabilities?.Streaming == true)
            {
                // 端点声明支持流式：逐段收集，Artifact / DataPart 也在增量里，不能只取最后的 Text。
                var sb = new StringBuilder();
                await foreach (var update in agent.RunStreamingAsync(message, session, cancellationToken: timeout.Token))
                    sb.Append(A2AProtocol.FormatUpdate(update.Contents, update.Text));
                text = sb.ToString();
            }
            else
            {
                var response = await agent.RunAsync(message, session, cancellationToken: timeout.Token);
                text = A2AProtocol.FormatResponse(response?.Messages, response?.Text);
            }

            return string.IsNullOrWhiteSpace(text)
                ? "（远端 Agent 未返回文本内容，可能只返回了 artifact 或任务引用。）"
                : text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"A2A 调用超时（{(int)CallTimeout.TotalMinutes} 分钟）：{A2AProtocol.CardUrl(baseUri)}");
        }
        // 远端 4xx/5xx 由 A2AHttpJsonClient 包成 A2AException（消息形如 "HTTP 404: ..."）。
        catch (A2AException ex)
        {
            var status = (ex.InnerException as HttpRequestException)?.StatusCode
                         ?? A2AProtocol.ParseStatus(ex.Message);
            throw new InvalidOperationException(
                $"A2A 调用失败（{baseUri}）：{ex.Message}{A2AProtocol.AuthHint(status)}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"A2A 调用失败（{baseUri}）：HTTP {(int?)ex.StatusCode} {ex.Message}{A2AProtocol.AuthHint(ex.StatusCode)}", ex);
        }
    }

    /// <summary>
    /// 流式增量 API：每次 yield 一段新增文本。卡片未声明 streaming 时由官方 SDK 回退到非流式，
    /// 调用方（UI 时间线 / 契约 harness）负责聚合，本方法不重复拼全文。
    /// </summary>
    public IAsyncEnumerable<string> SendStreamingAsync(
        A2AAgentConfig endpoint,
        string message,
        CancellationToken ct = default)
        => GuardTimeoutAsync(StreamCoreAsync(endpoint, message, ct), ct);

    /// <summary>
    /// 把「内部超时」翻译成 <see cref="TimeoutException"/>，与 <see cref="SendAsync"/> 同一口径。
    ///
    /// <para>★★★ 2026-11-30 审计修复：原来流式分支让 <c>CallTimeout</c> 触发的取消直接以
    /// <c>OperationCanceledException</c> 抛给上层 ⇒ 调用方无法区分「用户主动取消」与「远端
    /// 10 分钟没回」，日志和 UI 都会说成"已取消"，把超时事故伪装成正常操作。</para>
    /// </summary>
    private static async IAsyncEnumerable<string> GuardTimeoutAsync(
        IAsyncEnumerable<string> source, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var enumerator = source.GetAsyncEnumerator(ct);
        while (true)
        {
            string current;
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) break;
                current = enumerator.Current;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"A2A 流式调用超时（{(int)CallTimeout.TotalMinutes} 分钟）：远端一直没有结束响应。");
            }

            yield return current;
        }
    }

    private async IAsyncEnumerable<string> StreamCoreAsync(
        A2AAgentConfig endpoint,
        string message,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("发给 A2A Agent 的消息不能为空。", nameof(message));

        var baseUri = A2AProtocol.NormalizeBaseUri(endpoint.Url);
        using var http = CreateHttpClient(endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);

        var card = await ResolveCardAsync(baseUri, http, timeout.Token);
        Remember(endpoint.Url, card);

        var agent = CreateAgent(endpoint, card, http);
        var session = await agent.CreateSessionAsync(timeout.Token);

        await foreach (var update in agent
            .RunStreamingAsync(message, session, cancellationToken: timeout.Token)
            .WithCancellation(ct))
        {
            string chunk = A2AProtocol.FormatUpdate(update.Contents, update.Text);
            if (chunk.Length > 0) yield return chunk;
        }
    }

    public void InvalidateCache() => _cards.Clear();

    // ── 任务生命周期（2026-12-01）────────────────────────────────
    //
    // 走 A2AClientFactory.Create（与 AsAIAgent 内部同一条路），拿到 IA2AClient 的原始方法：
    // tasks/get、tasks/cancel、tasks/resubscribe、pushNotificationConfig 增删查。
    // 为什么不复用 SendAsync 的 AIAgent：AIAgent 只给"最终答复"，不给任务 id ——
    // 没有 id 就没法追、没法停，超时只能整轮重来。

    /// <summary>端点基地址 → 最近一次已知任务 id。</summary>
    private readonly ConcurrentDictionary<string, string> _lastTaskIds = new(StringComparer.OrdinalIgnoreCase);

    public string? LastTaskId(A2AAgentConfig endpoint)
        => endpoint?.Url is { } url && _lastTaskIds.TryGetValue(A2AProtocol.CacheKey(url), out var id) ? id : null;

    private void RememberTaskId(A2AAgentConfig cfg, string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        try { _lastTaskIds[A2AProtocol.CacheKey(cfg.Url)] = taskId!; } catch (ArgumentException) { }
    }

    public async Task<A2ASendResult> SendWithTaskAsync(A2AAgentConfig endpoint, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("发给 A2A Agent 的消息不能为空。", nameof(message));

        var result = await RunWithClientAsync(endpoint, "message/send", async (client, token) =>
        {
            var response = await client.SendMessageAsync(
                A2AProtocol.BuildSendRequest(message), token).ConfigureAwait(false);

            // 远端可能只回 Message（不建任务），也可能回 Task。
            if (response?.Task is { } task)
            {
                var snapshot = A2AProtocol.ToSnapshot(task);
                string text = snapshot.Text.Length > 0
                    ? snapshot.Text
                    : snapshot.StatusMessage;
                return new A2ASendResult(text,
                    string.IsNullOrEmpty(snapshot.TaskId) ? null : snapshot.TaskId,
                    string.IsNullOrEmpty(snapshot.ContextId) ? null : snapshot.ContextId);
            }

            string reply = A2AProtocol.TextOfMessage(response?.Message);
            return new A2ASendResult(reply, response?.Message?.TaskId, response?.Message?.ContextId);
        }, ct).ConfigureAwait(false);

        RememberTaskId(endpoint, result.TaskId);
        return result;
    }

    public async Task<A2ATaskSnapshot> GetTaskAsync(A2AAgentConfig endpoint, string taskId,
        int? historyLength = null, CancellationToken ct = default)
    {
        RequireTaskId(taskId, nameof(GetTaskAsync));

        var snapshot = await RunWithClientAsync(endpoint, "tasks/get", async (client, token) =>
        {
            var task = await client.GetTaskAsync(new GetTaskRequest
            {
                Id = taskId,
                HistoryLength = historyLength ?? 0,
            }, token).ConfigureAwait(false);
            return A2AProtocol.ToSnapshot(task);
        }, ct).ConfigureAwait(false);

        RememberTaskId(endpoint, snapshot.TaskId);
        return snapshot;
    }

    public async Task<A2ATaskSnapshot> CancelTaskAsync(A2AAgentConfig endpoint, string taskId, CancellationToken ct = default)
    {
        RequireTaskId(taskId, nameof(CancelTaskAsync));

        var snapshot = await RunWithClientAsync(endpoint, "tasks/cancel", async (client, token) =>
        {
            var task = await client.CancelTaskAsync(new CancelTaskRequest { Id = taskId }, token).ConfigureAwait(false);
            return A2AProtocol.ToSnapshot(task);
        }, ct).ConfigureAwait(false);

        RememberTaskId(endpoint, snapshot.TaskId);
        return snapshot;
    }

    /// <summary>
    /// 断线后接着收增量（<c>tasks/resubscribe</c>）。远端未实现时 SDK 会抛
    /// <c>A2AException</c>（JSON-RPC -32601），由 <see cref="GuardTimeoutAsync"/> 之外的那层
    /// 翻译成"远端不支持"的可读提示。
    /// </summary>
    public IAsyncEnumerable<string> ResubscribeAsync(A2AAgentConfig endpoint, string taskId, CancellationToken ct = default)
    {
        RequireTaskId(taskId, nameof(ResubscribeAsync));
        return GuardTimeoutAsync(ResubscribeCoreAsync(endpoint, taskId, ct), ct);
    }

    private async IAsyncEnumerable<string> ResubscribeCoreAsync(
        A2AAgentConfig endpoint, string taskId, [EnumeratorCancellation] CancellationToken ct)
    {
        var baseUri = A2AProtocol.NormalizeBaseUri(endpoint.Url);
        using var http = CreateHttpClient(endpoint);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);

        AgentCard card;
        try
        {
            card = await ResolveCardAsync(baseUri, http, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is A2AException or HttpRequestException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, baseUri, "tasks/resubscribe");
        }
        Remember(endpoint.Url, card);

        var client = A2AClientFactory.Create(card, http, A2AProtocol.BuildClientOptions(endpoint.PreferredBinding));
        try
        {
            IAsyncEnumerable<StreamResponse> stream;
            try
            {
                stream = client.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = taskId }, timeout.Token);
            }
            catch (Exception ex) when (ex is A2AException or HttpRequestException && !ct.IsCancellationRequested)
            {
                throw Translate(ex, baseUri, "tasks/resubscribe");
            }

            var enumerator = stream.GetAsyncEnumerator(ct);
            try
            {
                while (true)
                {
                    bool moved;
                    try
                    {
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is A2AException or HttpRequestException && !ct.IsCancellationRequested)
                    {
                        throw Translate(ex, baseUri, "tasks/resubscribe");
                    }
                    if (!moved) yield break;

                    string line = A2AProtocol.FormatStreamEvent(enumerator.Current);
                    if (line.Length > 0) yield return line;
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            (client as IDisposable)?.Dispose();
        }
    }

    public Task<A2APushConfig> CreatePushConfigAsync(A2AAgentConfig endpoint, string taskId, string url,
        string? token = null, CancellationToken ct = default)
    {
        RequireTaskId(taskId, nameof(CreatePushConfigAsync));
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var callback)
            || (callback.Scheme != Uri.UriSchemeHttp && callback.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"回调地址必须是 http/https 绝对地址，当前值：{url}", nameof(url));

        // ★★★ id 必须由**我们**生成，不能让服务端生成：官方服务端在 id 为空时会自己造一个并在响应里返回，
        //   但那个 id 之后 GetTaskPushNotificationConfig / Delete 都查不到（list 里却有）——
        //   实测 a2a-dotnet 1.0.0-preview4 的存储 key 与回显 id 不一致。传一个显式 id 就一切正常。
        string configId = "cfg-" + Guid.NewGuid().ToString("N")[..8];

        return RunWithClientAsync(endpoint, "pushNotificationConfig/set", async (client, t) =>
        {
            var config = await client.CreateTaskPushNotificationConfigAsync(
                new TaskPushNotificationConfig
                {
                    Id = configId,
                    TaskId = taskId,
                    Url = callback.AbsoluteUri,
                    Token = string.IsNullOrWhiteSpace(token) ? null : token,
                }, t).ConfigureAwait(false);

            return new A2APushConfig(
                string.IsNullOrWhiteSpace(config?.Id) ? configId : config!.Id,
                config?.TaskId ?? taskId,
                config?.Url ?? callback.AbsoluteUri,
                config?.Token);
        }, ct);
    }

    public Task<A2APushConfig?> GetPushConfigAsync(A2AAgentConfig endpoint, string taskId, string configId,
        CancellationToken ct = default)
    {
        RequireTaskId(taskId, nameof(GetPushConfigAsync));

        return RunWithClientAsync<A2APushConfig?>(endpoint, "pushNotificationConfig/get", async (client, t) =>
        {
            var config = await client.GetTaskPushNotificationConfigAsync(
                new GetTaskPushNotificationConfigRequest { TaskId = taskId, Id = configId }, t).ConfigureAwait(false);

            return config is null
                ? null
                : new A2APushConfig(config.Id, config.TaskId ?? taskId, config.Url ?? "", config.Token);
        }, ct);
    }

    public Task<bool> DeletePushConfigAsync(A2AAgentConfig endpoint, string taskId, string configId,
        CancellationToken ct = default)
    {
        RequireTaskId(taskId, nameof(DeletePushConfigAsync));

        return RunWithClientAsync(endpoint, "pushNotificationConfig/delete", async (client, t) =>
        {
            await client.DeleteTaskPushNotificationConfigAsync(
                new DeleteTaskPushNotificationConfigRequest { TaskId = taskId, Id = configId }, t).ConfigureAwait(false);
            return true;
        }, ct);
    }

    private static void RequireTaskId(string taskId, string method)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException($"{method} 需要远端任务 id（先发消息拿 TaskId，或传上次记住的 id）。", nameof(taskId));
    }

    /// <summary>
    /// 统一"发现卡片 + 建客户端 + 跑一步 + 把 SDK 异常翻译成人话"的骨架。
    /// 与 <see cref="SendAsync"/> 同一口径：超时 → TimeoutException，4xx/5xx → 带鉴权提示的 InvalidOperationException。
    /// </summary>
    private async Task<T> RunWithClientAsync<T>(A2AAgentConfig cfg, string method,
        Func<IA2AClient, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var baseUri = A2AProtocol.NormalizeBaseUri(cfg.Url);
        using var http = CreateHttpClient(cfg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);

        AgentCard card;
        try
        {
            card = await ResolveCardAsync(baseUri, http, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"{(int)DiscoveryTimeout.TotalSeconds} 秒内未获取到 AgentCard：{A2AProtocol.CardUrl(baseUri)}");
        }
        catch (Exception ex) when (ex is A2AException or HttpRequestException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, baseUri, method);
        }
        Remember(cfg.Url, card);

        var client = A2AClientFactory.Create(card, http, A2AProtocol.BuildClientOptions(cfg.PreferredBinding));
        try
        {
            return await action(client, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"A2A {method} 超时（{(int)CallTimeout.TotalMinutes} 分钟）：{baseUri}");
        }
        catch (Exception ex) when (ex is A2AException or HttpRequestException && !ct.IsCancellationRequested)
        {
            throw Translate(ex, baseUri, method);
        }
        finally
        {
            (client as IDisposable)?.Dispose();
        }
    }

    /// <summary>SDK 异常 → 可排查的 InvalidOperationException（带方法名与鉴权提示）。</summary>
    private static Exception Translate(Exception ex, Uri baseUri, string method)
    {
        var status = (ex.InnerException as HttpRequestException)?.StatusCode
                     ?? A2AProtocol.ParseStatus(ex.Message);

        string hint = A2AProtocol.AuthHint(status);
        if (hint.Length == 0 && ex.Message.Contains("-32601", StringComparison.OrdinalIgnoreCase))
            hint = " 远端没有实现这个方法（JSON-RPC -32601）。";

        return new InvalidOperationException($"A2A {method} 失败（{baseUri}）：{ex.Message}{hint}", ex);
    }

    // ── 内部编排 ────────────────────────────────────────────────

    private async Task<string> InvokeAsync(A2AAgentConfig cfg, string query, CancellationToken ct)
    {
        try
        {
            // 工具错误回文本而不是抛异常：让模型自己决定重试/换路，而不是整轮对话失败。
            // ★ 2026-12-01：改走 SendWithTaskAsync —— 让答复里带上远端 taskId，
            //   否则模型拿不到 id，后续"查一下/停掉那个任务"无从下手。
            var result = await SendWithTaskAsync(cfg, query, ct).ConfigureAwait(false);

            string text = string.IsNullOrWhiteSpace(result.Text)
                ? "（远端 Agent 未返回文本内容，可能只返回了任务引用。）"
                : result.Text;

            if (!string.IsNullOrEmpty(result.TaskId))
                text += $"\n\n[远端任务 id: {result.TaskId}]";

            return text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // message/send 不通（个别实现只做了 streaming）时退回原路径，别因为拿 id 而丢掉能力。
            try
            {
                string fallback = await SendAsync(cfg, query, ct).ConfigureAwait(false);
                LogService.Instance.AddLog("A2A",
                    $"「{cfg.Name}」不支持 message/send（{ex.Message}），已退回 Agent Framework 链路", "notice");
                return fallback;
            }
            catch
            {
                LogService.Instance.AddLog("A2A",
                    $"调用远端 Agent「{cfg.Name}」失败：{ex.Message}", "error");
                return $"A2A 调用失败（{cfg.Name}）：{ex.Message}";
            }
        }
    }

    /// <summary>任务生命周期工具的实现：get / cancel / resubscribe。</summary>
    private async Task<string> LifecycleAsync(A2AAgentConfig cfg, string action, string? taskId, CancellationToken ct)
    {
        try
        {
            string id = string.IsNullOrWhiteSpace(taskId) ? LastTaskId(cfg) ?? "" : taskId!.Trim();
            if (id.Length == 0)
                return $"「{cfg.Name}」还没有可用的任务 id：先用发消息工具问一次（返回里会带 taskId），或显式传 taskId。";

            switch ((action ?? "get").Trim().ToLowerInvariant())
            {
                case "get" or "status":
                    return A2AProtocol.FormatTask(await GetTaskAsync(cfg, id, historyLength: 5, ct).ConfigureAwait(false));

                case "cancel" or "stop" or "abort":
                    return "已请求远端取消（协作式：远端可能仍在收尾，看状态确认）。\n"
                           + A2AProtocol.FormatTask(await CancelTaskAsync(cfg, id, ct).ConfigureAwait(false));

                case "resubscribe" or "watch" or "follow":
                {
                    var sb = new StringBuilder();
                    int lines = 0;
                    await foreach (var line in ResubscribeAsync(cfg, id, ct).ConfigureAwait(false))
                    {
                        sb.AppendLine(line);
                        if (++lines >= 200) break;   // 别把整段长任务全灌进模型上下文
                    }
                    return sb.Length > 0 ? sb.ToString().TrimEnd() : "订阅结束：远端没有更多事件。";
                }

                default:
                    return $"未知 action「{action}」。可用：get（查状态与产物）、cancel（请求远端停止）、resubscribe（接着收增量）。";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("A2A", $"任务操作失败（{cfg.Name} · {action}）：{ex.Message}", "error");
            return $"A2A 任务操作失败（{cfg.Name} · {action}）：{ex.Message}";
        }
    }

    private static async Task<AgentCard> ResolveCardAsync(Uri baseUri, HttpClient http, CancellationToken ct)
    {
        var card = await new A2ACardResolver(baseUri, http).GetAgentCardAsync(ct);
        if (card is null)
            throw new InvalidOperationException($"AgentCard 内容为空：{A2AProtocol.CardUrl(baseUri)}");
        return card;
    }

    private static AIAgent CreateAgent(A2AAgentConfig cfg, AgentCard card, HttpClient http)
        => card.AsAIAgent(
            new A2AAgentOptions { Name = ResolveDisplayName(cfg, card) },
            http,
            A2AProtocol.BuildClientOptions(cfg.PreferredBinding));

    private void Remember(string? url, AgentCard card)
    {
        try { _cards[A2AProtocol.CacheKey(url)] = new CardEntry(card, DateTimeOffset.UtcNow); }
        catch (ArgumentException) { /* 非法地址在调用前就已被 NormalizeBaseUri 拦下 */ }
    }

    private AgentCard? TryGetCachedCard(string? url)
    {
        try
        {
            string key = A2AProtocol.CacheKey(url);
            if (_cards.TryGetValue(key, out var entry))
            {
                if (DateTimeOffset.UtcNow - entry.FetchedAt <= A2AProtocol.CardCacheTtl)
                    return entry.Card;
                _cards.TryRemove(key, out _);
            }
        }
        catch
        {
            // 配置里可能临时填了非法地址；工具构建不该因此崩掉。
        }
        return null;
    }

    private static string? TryGetHost(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;

    private static string ResolveDisplayName(A2AAgentConfig cfg, AgentCard? card)
    {
        if (!string.IsNullOrWhiteSpace(cfg.Name)) return cfg.Name.Trim();
        if (!string.IsNullOrWhiteSpace(card?.Name)) return card!.Name;
        return TryGetHost(cfg.Url) ?? "A2A Agent";
    }

    // ── HTTP ────────────────────────────────────────────────────

    private static HttpClient CreateHttpClient(A2AAgentConfig cfg)
    {
        var http = new HttpClient { Timeout = CallTimeout };
        foreach (var (key, value) in cfg.Headers)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) continue;
            http.DefaultRequestHeaders.TryAddWithoutValidation(key.Trim(), value);
        }
        return http;
    }
}
