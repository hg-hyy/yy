using Agent.Interfaces;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Core.Services;
using System.Diagnostics;
using System.Text;

namespace Agent.Services;

public class McpService : IMcpService, IAsyncDisposable
{
    private readonly IStorageService _storage;

    private readonly IEventAggregator _ea;

    // SDK 使用 McpClient 类
    private readonly Dictionary<string, McpClient> _clients = new();
    // 路由：工具名 -> 对应的 McpClient
    private readonly Dictionary<string, McpClient> _toolRouter = new();
    // 缓存每个服务的工具列表 (SDK 中的类型通常是 McpClientTool)
    private readonly Dictionary<string, List<McpClientTool>> _serverTools = new();

    private readonly List<McpClientTool> _allMcpTools = new();

    // 持久化状态文件路径
    private string McpStatePath => Path.Combine(_storage.AppDataRoot, "mcp_state.json");

    public bool IsInitialized { get; private set; }

    /// <summary>
    /// 单服务器启动超时（秒）。★ 2026-10-16 修复「启动期无限重建 Agent 刷屏」：
    /// npx 冷下载（@playwright/mcp@latest 等首次可拖数分钟）与不可达 SSE 服务器
    /// （TCP 挂起数十秒）会串行阻塞 InitializeAsync，工厂迟迟不就绪；期间每个服务器的
    /// 启动/失败都发布 AgentToolsChangedEvent，ChatPanel 在就绪前只打日志不重建，
    ///>用户看到的就是「正在重建 Agent...」无限刷屏。超时后跳过该服务器，初始化继续。
    /// </summary>
    public int StartupTimeoutSeconds { get; set; } = 90;

    /// <summary>
    /// InitializeAsync 的总预算（秒）：超时后不再尝试剩余服务器。
    /// 单服务器超时只 bound 单个，总预算才 bound 整体——工厂必须能按时就绪。
    /// </summary>
    public int InitBudgetSeconds { get; set; } = 180;

    /// <summary>
    /// ★ 2026-11-28：HTTP 类 MCP 的连接预算 15s + 握手 30s（合计 45s < 外层 90s）。
    /// ★ 不要强制 HttpTransportMode.Sse：很多 URL 带 /sse 的服务实际是 Streamable HTTP
    /// （POST 直接在响应体回 JSON-RPC），强制 Sse 会让 SDK 只在 SSE 流上等响应，最终报
    /// "Initialization timed out"。让 SDK AutoDetect 先试 Streamable HTTP、失败再回退 SSE。
    /// 30s 是实测折中：kb 服务 POST 秒回，而完全挂起的端点不再拖到 90s。
    /// </summary>
    private static readonly TimeSpan SseConnectionTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SseInitializationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SseRetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// SDK 2.4 默认协议是 2026-07-28（无 initialize 握手，只发 server/discover），
    /// 而多数现网 MCP 服务（含 kb-agent）仍讲 2025-06-18。默认钉住该版本可跳过探测，
    /// 直接走 initialize；需要新协议的服务可在 DI 里覆盖此属性。
    /// </summary>
    public string? HttpProtocolVersion { get; set; } = "2025-06-18";

    public McpService(IStorageService storage, IEventAggregator ea)
    {
        _storage = storage;
        _ea = ea;
    }

    public List<McpClientTool> GetMcpTools() => _allMcpTools;

    public List<McpClientTool> GetToolsForServer(string skillId) =>
    _serverTools.GetValueOrDefault(skillId) ?? new();

  
    // 持久化当前所有服务器的运行状态
    private void PersistState()
    {
        try
        {
            // 获取所有 MCP 技能，记录每个的运行状态
            var allMcpSkills = _storage.GetSkills()
                .Where(s => s.ImplementationType?.ToUpper() == "MCP")
                .ToList();

            var state = allMcpSkills.ToDictionary(
                s => s.Id,
                s => IsServerRunning(s.Id));

            string json = JsonConvert.SerializeObject(state, Formatting.Indented);
            File.WriteAllText(McpStatePath, json, Encoding.UTF8);

            LogService.Instance.AddLog("McpService",
                $"状态已持久化: {string.Join(", ", state.Select(kv => $"{kv.Key}={kv.Value}"))}",
                "debug");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("McpService", $"状态持久化失败: {ex.Message}", "warning");
        }
    }

    private Dictionary<string, bool> LoadPersistedState()
    {
        try
        {
            if (!File.Exists(McpStatePath)) return new();
            string json = File.ReadAllText(McpStatePath, Encoding.UTF8);
            return JsonConvert.DeserializeObject<Dictionary<string, bool>>(json)
                   ?? new();
        }
        catch
        {
            return new();
        }
    }

    #region new

    public IReadOnlyList<string> GetAllSkillIds() => _clients.Keys.ToList();

    public bool IsServerRunning(string skillId) =>
        _clients.TryGetValue(skillId, out var client); // SDK 的连接状态通常由 client 实例存在决定

    public async Task StartServerAsync(SkillModel skill, CancellationToken ct = default)
    {
        if (skill.McpServer == null) return;

        // 1. 如果已存在，先停止
        if (_clients.ContainsKey(skill.Id))
            await StopServerAsync(skill.Id);

        // ★ 2026-10-16：单服务器启动超时。linked CTS + CancelAfter 对 SDK 签名无依赖
        //   （CreateAsync 即使不接受 ct，ListToolsAsync 也接受；两者都受同一个令牌管控）。
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (StartupTimeoutSeconds > 0)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(StartupTimeoutSeconds));
        var effectiveCt = timeoutCts.Token;

        McpClient? client = null;
        IClientTransport? transport = null;
        bool isSse = skill.McpServer.Transport.Equals("sse", StringComparison.OrdinalIgnoreCase);
        List<McpClientTool> tools = new();

        // 本地函数：建连 + 拉工具；失败时 client/transport 留给外层 catch 统一清理
        async Task ConnectAndListAsync(IClientTransport t, McpClientOptions? options)
        {
            transport = t;
            client = await McpClient.CreateAsync(t, options, cancellationToken: effectiveCt);
            tools = (await client.ListToolsAsync(cancellationToken: effectiveCt)).ToList();
        }

        try
        {
            // ★ HTTP 类连接 15s 快速判死；握手 30s，两者合计仍小于外层 90s。
            var clientOptions = isSse
                ? new McpClientOptions
                {
                    InitializationTimeout = SseInitializationTimeout,
                    ProtocolVersion = HttpProtocolVersion
                }
                : null;

            // 2. 根据配置创建传输层
            if (isSse)
            {
                if (!Uri.TryCreate(skill.McpServer.Url, UriKind.Absolute, out var endpoint) ||
                    (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
                {
                    throw new ArgumentException(
                        $"SSE 地址必须是 http/https 绝对地址：'{skill.McpServer.Url}'");
                }

                var headers = skill.McpServer.Headers ?? new();

                // ★ 先用混合传输：兼容「POST body 回响应」(kb-agent) 与「SSE 推响应」两类服务。
                //   只有它不是 SSE 端点（纯 Streamable HTTP）时才回退到 SDK 内置传输。
                var hybrid = new PostBodySseClientTransport(endpoint, headers, SseConnectionTimeout);
                try
                {
                    await ConnectAndListAsync(hybrid, clientOptions);
                }
                catch (SseEndpointUnavailableException)
                {
                    await SafeDisposeAsync(client, hybrid);
                    client = null;
                    await ConnectAndListAsync(new HttpClientTransport(new HttpClientTransportOptions
                    {
                        Endpoint = endpoint,
                        AdditionalHeaders = headers,
                        ConnectionTimeout = SseConnectionTimeout,
                        MaxReconnectionAttempts = 1,
                        DefaultReconnectionInterval = SseRetryInterval
                    }), clientOptions);
                }
            }
            else // Stdio
            {
                await ConnectAndListAsync(new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = skill.Name,
                    Command = skill.McpServer.Command,
                    Arguments = skill.McpServer.Args?.ToArray() ?? Array.Empty<string>(),
                    EnvironmentVariables = skill.McpServer.Env
                }), clientOptions);
            }

            // 5. 注册到管理字典（此后 client 拥有 transport/子进程的生命周期）
            _clients[skill.Id] = client!;

            _serverTools[skill.Id] = tools;

            foreach (var tool in tools)
            {
                _toolRouter[tool.Name] = client!;
                _allMcpTools.Add(tool);
            }

            // ★ 2026-11-29：「服务器启动了」≠「Agent 拿得到工具」。AgentFactory 只在
            //   ToolModel.IsMcpEnabled=true 时把 GetMcpTools() 放进工具池；旧实现启动成功
            //   只 Publish 事件，ChatPanel 重建时总闸仍是关的 ⇒ 日志说加载 7 个工具，
            //   模型实际一个 MCP 工具都看不到。这里在发事件**之前**把总闸打开并落盘。
            if (!_storage.ToolModel.IsMcpEnabled)
            {
                _storage.ToolModel.IsMcpEnabled = true;
                _storage.SaveToolConfig();
                LogService.Instance.AddLog("McpService",
                    $"[{skill.Name}] 已自动打开 MCP 工具总闸（否则启动成功也不会挂给 Agent）", "notice");
            }

            PersistState();
            _ea.GetEvent<AgentToolsChangedEvent>().Publish();
            LogService.Instance.AddLog("McpService", $"[{skill.Name}] 启动成功，加载 {tools.Count} 个工具", "success");
        }
        catch (OperationCanceledException)
        {
            // 先清理子进程（取消/超时都可能已拉起进程），再区分来源
            await SafeDisposeAsync(client, transport);

            // 调用方取消：原样上抛，不包装
            if (ct.IsCancellationRequested) throw;

            // 超时：给出可操作的提示，包装为 TimeoutException 让上层区分处理
            var hint = isSse
                ? $"HTTP 端点无响应（连接 {SseConnectionTimeout.TotalSeconds}s / 握手 {SseInitializationTimeout.TotalSeconds}s），请检查地址、Headers 与网络可达性"
                : "npx 首次下载或服务器无响应时可稍后在 AI 管理面板手动重试";
            var msg = $"[{skill.Name}] 启动超时（{StartupTimeoutSeconds}s），已跳过（{hint}）";
            LogService.Instance.AddLog("McpService", msg, "warning");
            throw new TimeoutException(msg);
        }
        catch (TimeoutException ex)
        {
            // SDK 自己的握手超时（典型文案 "Initialization timed out"），单独包装成可操作提示
            await SafeDisposeAsync(client, transport);
            var msg = isSse
                ? $"[{skill.Name}] MCP 握手超时：端点已连通，但 {SseInitializationTimeout.TotalSeconds}s 内未完成 initialize（{ex.Message}）；请确认服务端协议实现与会话有效"
                : $"[{skill.Name}] MCP 握手超时：{ex.Message}";
            LogService.Instance.AddLog("McpService", msg, "warning");
            throw new TimeoutException(msg, ex);
        }
        catch (Exception ex)
        {
            // 失败路径：client 未注册进字典，必须显式释放，否则 stdio 子进程会成为孤儿
            await SafeDisposeAsync(client, transport);
            LogService.Instance.AddLog("McpService", $"[{skill.Name}] 启动失败: {ex.Message}", "error");
            throw;
        }
    }

    /// <summary>释放未注册成功的 client/transport，避免 stdio 子进程残留。忽略二次异常。</summary>
    private static async Task SafeDisposeAsync(McpClient? client, IClientTransport? transport)
    {
        try
        {
            if (client is not null) await client.DisposeAsync();
            else if (transport is IAsyncDisposable d) await d.DisposeAsync();
        }
        catch { /* 清理路径，忽略 */ }
    }


    public async Task StopServerAsync(string skillId)
    {
        if (!_clients.TryGetValue(skillId, out var client)) return;

        // 移除路由和定义
        if (_serverTools.TryGetValue(skillId, out var tools))
        {
            foreach (var tool in tools)
            {
                _toolRouter.Remove(tool.Name);
                _allMcpTools.RemoveAll(d => d.Name == tool.Name);
            }
            _serverTools.Remove(skillId);
        }

        _clients.Remove(skillId);

        // 释放资源 (SDK Client 释放通常会关闭 Transport 和进程)
        await client.DisposeAsync();

        PersistState();
        _ea.GetEvent<AgentToolsChangedEvent>().Publish();
        LogService.Instance.AddLog("McpService", $"服务器已停止 [{skillId}]", "info");
    }

    public async Task<string> ExecuteToolAsync(
        string toolName, string argsJson, CancellationToken ct = default)
    {
        if (!_toolRouter.TryGetValue(toolName, out var client))
            return $"错误: MCP 路由未找到工具 [{toolName}]";

        try
        {
            // 1. 将 Newtonsoft 的 JObject 或 JSON 字符串转为 SDK 要求的 Dictionary
            // 如果 argsJson 是 "{}" 或 null，传空字典
            var arguments = string.IsNullOrWhiteSpace(argsJson) || argsJson == "{}"
                ? new Dictionary<string, object?>()
                : JsonConvert.DeserializeObject<Dictionary<string, object?>>(argsJson);

            // 2. 使用具名参数调用 CallToolAsync
            // 指定 cancellationToken: ct 以跳过中间的 progress 和 options 参数
            var result = await client.CallToolAsync(
                toolName: toolName,
                arguments: arguments,
                cancellationToken: ct
            );

            // 3. 解析 SDK 返回的结果 (CallToolResult)
            // SDK 返回的是内容块列表，通常我们需要拼接 text 类型的块
            if (result.Content == null || !result.Content.Any())
                return "";

            var textParts = result.Content
                   .OfType<TextContentBlock>() // 自动过滤并转换为 TextContentBlock 类型
                   .Select(c => c.Text)
                   .Where(t => !string.IsNullOrEmpty(t));



            return string.Join("\n", textParts);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("McpService", $"工具执行异常: {ex.Message}", "error");
            return $"MCP 工具执行失败: {ex.Message}";
        }
    }


    public async Task InitializeAsync(CancellationToken ct = default)
    {
        IsInitialized = false;

        // 清理旧客户端
        foreach (var c in _clients.Values) await c.DisposeAsync();
        _clients.Clear();
        _toolRouter.Clear();
        _serverTools.Clear();
        _allMcpTools.Clear();

        var mcpSkills = _storage.GetSkills()
            .Where(s => s.IsEnabled && s.ImplementationType?.ToUpper() == "MCP" && s.McpServer != null)
            .ToList();

        var savedState = LoadPersistedState();

        // ★ 2026-10-16：总预算熔断。单服务器超时只 bound 单个；若多个服务器都慢
        //   （npx 冷下载 + 不可达 SSE 叠加曾耗时 8 分钟），串行累加仍会拖死工厂就绪。
        var sw = Stopwatch.StartNew();
        int ok = 0, fail = 0, skip = 0;

        foreach (var skill in mcpSkills)
        {
            bool shouldStart = savedState.Count == 0 ? true : savedState.GetValueOrDefault(skill.Id, false);
            if (!shouldStart) continue;

            if (InitBudgetSeconds > 0 && sw.Elapsed.TotalSeconds >= InitBudgetSeconds)
            {
                skip++;
                LogService.Instance.AddLog("McpService",
                    $"[{skill.Name}] 跳过：MCP 初始化总预算({InitBudgetSeconds}s)已用尽，可稍后手动启动", "warning");
                continue;
            }

            try { await StartServerAsync(skill, ct); ok++; }
            catch (OperationCanceledException) { throw; }
            catch { fail++; /* 错误/超时已在 StartServerAsync 记录 */ }
        }

        IsInitialized = true;
        LogService.Instance.AddLog("McpService",
            $"MCP 初始化完成：成功 {ok}，失败 {fail}，跳过 {skip}，耗时 {sw.Elapsed.TotalSeconds:F1}s", "notice");
        _ea.GetEvent<McpInitializedEvent>().Publish();
    }

    // 获取当前所有工具的简报
    public string GetToolsSummary()
    {
        if (!_toolRouter.Any()) return "未连接任何 MCP Server。";
        var sb = new StringBuilder();
        foreach (var kv in _toolRouter)
        {
            // 查找该工具所属的 Client 名称
            sb.AppendLine($"- **{kv.Key}**");
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        PersistState();
        foreach (var client in _clients.Values)
            await client.DisposeAsync();
    }

    #endregion


    private static string ResolveCommand(string command)
    {
        if (string.IsNullOrEmpty(command))
            return command;

        if (Path.IsPathRooted(command) && File.Exists(command))
            return command;

        if (OperatingSystem.IsWindows())
        {
            string? cmdPath = FindInPath(command + ".cmd");
            if (cmdPath != null)
                return cmdPath;

            string? exePath = FindInPath(command + ".exe");
            if (exePath != null)
                return exePath;

            string? rawPath = FindInPath(command);
            if (rawPath != null)
                return rawPath;

            var nodeCommonPaths = new[]
            {
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "nodejs"
                ),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    "nodejs"
                ),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "npm"
                ),
                @"C:\Program Files\nodejs",
                @"C:\nodejs",
            };

            foreach (var nodePath in nodeCommonPaths)
            {
                string c1 = Path.Combine(nodePath, command + ".cmd");
                if (File.Exists(c1))
                    return c1;

                string c2 = Path.Combine(nodePath, command + ".exe");
                if (File.Exists(c2))
                    return c2;
            }

            string? wherePath = FindWithWhere(command);
            if (wherePath != null)
            {
                LogService.Instance.AddLog(
                    "McpService",
                    $"通过 where 找到 [{command}]: {wherePath}",
                    "info"
                );
                return wherePath;
            }
        }

        return command;
    }


    private static string? FindInPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator))
        {
            try
            {
                string full = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(full))
                    return full;
            }
            catch { }
        }
        return null;
    }

    private static string? FindWithWhere(string command)
    {
        try
        {
            var si = new ProcessStartInfo
            {
                FileName = "where",
                Arguments = command,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(si);
            if (proc == null)
                return null;

            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit();

            string first = output.Split('\n')[0].Trim();
            return File.Exists(first) ? first : null;
        }
        catch
        {
            return null;
        }
    }


    public string ResolveCommandPublic(string command)
        => ResolveCommand(command);
}

