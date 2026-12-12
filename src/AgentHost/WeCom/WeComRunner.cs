using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using Microsoft.Extensions.DependencyInjection;
using WeComBot.Dedup;
using WeComBot.Gateway;
using WeComBot.Guard;
using WeComBot.Observability;
using WeComBot.Transport;

namespace AgentHost.WeCom;

/// <summary>
/// <c>--wecom</c> 模式：企微智能机器人长连接常驻宿主（2026-12-10）。
///
/// <para><b>它有多薄</b>：连接在 <see cref="AibotConnection"/>、编排在
/// <see cref="WeComGateway"/>、智能在 agent —— 这里只做三件事：读配置、装配、跑循环。
/// 换模型/换工作区完全不动这个文件。</para>
///
/// <para><b>为什么先跑前台、不做服务化</b>：服务化（SCM）会把 DataRoot 与权限换掉，
/// 出问题时日志还不好看。先把"能连、能收、能回"在前台跑通，再谈自启。</para>
/// </summary>
internal static class WeComRunner
{
    public static async Task<int> RunAsync(HostOptions options, CancellationToken shutdown)
    {
        var dataRoot = options.ResolvedDataRoot;
        var configPath = Path.Combine(dataRoot, "wecom.json");

        if (!File.Exists(configPath))
        {
            Console.WriteLine($"✘ 找不到配置：{configPath}");
            Console.WriteLine(WeComConfig.Template);
            return 2;
        }

        var config = WeComConfig.Load(configPath);
        if (config.Error is { } error)
        {
            Console.WriteLine($"✘ {error}");
            return 2;
        }

        Console.WriteLine($"[wecom] botId={WeComConfig.Mask(config.BotId)} endpoint={config.Endpoint} "
                        + $"tenant={config.Tenant} 白名单={(config.AllowedUsers.Count == 0 ? "不限" : config.AllowedUsers.Count + " 人")}");

        var prep = await HostPreparation.PrepareAsync(options, shutdown);
        if (prep.ExitCode is int exitCode) return exitCode;

        await using var prepared = prep.Host!;
        var services = prepared.Composition!.Services;

        var storage = services.GetRequiredService<IStorageService>();
        var factory = services.GetRequiredService<IAgentFactory>();
        var hosted = services.GetRequiredService<IHostedAgentService>();
        var tool = storage.ToolModel;

        // 幂等与配额落盘在数据根下（与 chat_history.db 分开：这两个可以随时删，
        // 删了只丢"7 天窗口"与"今天用量"，不影响会话）
        var dir = Path.Combine(dataRoot, "wecom");
        Directory.CreateDirectory(dir);

        var seen = new SeenStore(Path.Combine(dir, "seen.json"));

        // 观测：JSONL 追加 + 今日汇总。重启后 LoadToday 恢复，面板不至于一片空白。
        var metrics = new WeComMetrics(Path.Combine(dir, "turns.jsonl"));
        metrics.LoadToday();
        var today = metrics.Today();
        if (today.Turns > 0)
            Console.WriteLine($"[wecom] 今日已有 {today.Turns} 条问答，平均 {today.AvgSeconds:0.0}s，失败 {today.Failures} 条");
        var quota = new QuotaGuard(Path.Combine(dir, "quota.json"))
        {
            GroupDailyLimit = config.GroupDailyLimit,
            DirectDailyLimit = config.DirectDailyLimit,
        };

        // 日志出口：控制台给前台看，HostLog 落文件给事后查。
        // ★ 不能用 LogService.AddLog —— 它在 headless 下只写内存集合（WPF 绑定用），
        //   前台什么都看不到（实测：连不上时一片安静）。
        void Log(string message)
        {
            Console.WriteLine($"[wecom] {message}");
            HostLog.Write($"[wecom] {message}");
        }

        using var loop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;                       // 常驻服务：Ctrl+C 优雅退出，别直接掐
            HostLog.Write("[wecom] 收到 Ctrl+C，正在断开…");
            loop.Cancel();
        };

        // ★ 循环依赖：连接需要"收到帧怎么办"，网关需要"怎么发帧"，
        //   审批器需要"发卡片"、agent 又需要审批器。用可变赋值依次接上（都在本方法内）。
        WeComGateway? gateway = null;
        WeComApprovalBroker? approval = null;

        var connection = new AibotConnection(
            new AibotConnectionOptions
            {
                Endpoint = new Uri(config.Endpoint),
                BotId = config.BotId,
                Secret = config.Secret,
            },
            () => new ClientWebSocketTransport(),
            frame =>
            {
                // fire-and-forget：Gateway 自己吞异常、按会话串行，不会把连接带崩。
                // 不 await 是必须的 —— 这里在接收循环里，阻塞会停掉心跳与后续消息。
                _ = gateway!.HandleAsync(frame, loop.Token);
            },
            log: Log);

        approval = new WeComApprovalBroker(connection, Log);

        gateway = new WeComGateway(
            new WeComGatewayOptions
            {
                Tenant = config.Tenant,
                AllowedUsers = config.AllowedUsers.ToHashSet(StringComparer.Ordinal),
                StreamIntervalMs = config.StreamIntervalMs,
            },
            seen,
            quota,
            key => new HostedChatAgent(hosted, factory, tool, key, approval),
            connection,
            log: Log,
            approval: approval,
            metrics: metrics);

        Console.WriteLine("[wecom] 正在连接（Ctrl+C 退出）…");

        try
        {
            await connection.RunAsync(loop.Token);
        }
        catch (OperationCanceledException) { /* 正常退出 */ }
        finally
        {
            await connection.DisposeAsync();
        }

        Console.WriteLine("[wecom] 已停止。");
        return 0;
    }

    /// <summary>
    /// 把 <see cref="IAgentService"/> 包成网关要的薄接口。
    ///
    /// <para><b>为什么 <c>autoApproveAllTools: false</c></b>：本模式没有 UI 可点审批，
    /// 不自动批准 ⇒ 需要审批的写操作会被 fail-closed 拒绝 —— 这正好是"群里默认只读"。
    /// P3 接上卡片审批后再按人/按群放开。</para>
    /// </summary>
    private sealed class HostedChatAgent(
        IHostedAgentService hosted,
        IAgentFactory factory,
        ToolModel tool,
        string key,
        Core.Interfaces.IToolApprovalBroker? approval) : IChatAgent
    {
        public Task SendStreamingAsync(string text, Action<string> onChunk, CancellationToken ct)
        {
            var agent = hosted.GetOrCreate(key, () => AgentProfile.CreateChat(
                factory: factory,
                tool: tool,
                enabledTools: tool.LastEnabledTools,
                sessionIdProvider: () => key,
                name: "wecom",
                instructions: null,
                stableHistoryDbKey: key,
                autoApproveAllTools: false,
                // ★ P3：写操作不再被静默拒绝 —— 会发卡片问人。没接这个 broker 时
                //   需要审批的工具是 fail-closed 拒绝，用户只看到"它说要做却没做"。
                approvalBroker: approval));

            return agent.SendStreamingAsync(text, onChunk, ct: ct);
        }
    }
}

/// <summary>
/// <c>{DataRoot}/wecom.json</c>（2026-12-10）。
///
/// <para><b>为什么单独一个文件而不是塞进 config.json</b>：Secret 是敏感项，
/// 单独一个文件才好加进 <c>.gitignore</c>、才好单独设权限；而且删掉它 = 关闭机器人，
/// 比去主配置里翻开关更不容易误操作。</para>
/// </summary>
internal sealed class WeComConfig
{
    [JsonPropertyName("botId")]
    public string BotId { get; set; } = "";

    [JsonPropertyName("secret")]
    public string Secret { get; set; } = "";

    /// <summary>私有部署企业要换成管理端给出的长连接地址。</summary>
    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = "wss://openws.work.weixin.qq.com";

    /// <summary>租户名：多企业/测试生产两套时区分会话 key。</summary>
    [JsonPropertyName("tenant")]
    public string Tenant { get; set; } = "default";

    /// <summary>允许使用的人（userid）。空 = 不限制（联调用），上线前必须填。</summary>
    [JsonPropertyName("allowedUsers")]
    public List<string> AllowedUsers { get; set; } = new();

    [JsonPropertyName("groupDailyLimit")]
    public int GroupDailyLimit { get; set; } = 200;

    [JsonPropertyName("directDailyLimit")]
    public int DirectDailyLimit { get; set; } = 500;

    [JsonPropertyName("streamIntervalMs")]
    public int StreamIntervalMs { get; set; } = 250;

    /// <summary>加载失败原因（非 null 表示配置不可用）。</summary>
    [JsonIgnore]
    public string? Error { get; private set; }

    public static WeComConfig Load(string path)
    {
        WeComConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<WeComConfig>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            return new WeComConfig { Error = $"wecom.json 解析失败：{ex.Message}" };
        }

        if (config is null) return new WeComConfig { Error = "wecom.json 是空的" };

        if (string.IsNullOrWhiteSpace(config.BotId) || string.IsNullOrWhiteSpace(config.Secret))
            config.Error = "wecom.json 缺 botId 或 secret（企微后台 → 智能机器人 → API 模式 → 长连接 里取）";

        if (!Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var uri)
            || (uri.Scheme != "wss" && uri.Scheme != "ws"))
            config.Error = $"endpoint 必须是 ws/wss 地址，当前：{config.Endpoint}";

        return config;
    }

    /// <summary>日志里只显示前后各 4 位，避免 Secret/BotID 整串落盘。</summary>
    public static string Mask(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "(空)";
        if (value.Length <= 8) return new string('*', value.Length);
        return $"{value[..4]}…{value[^4..]}";
    }

    public const string Template = """
        在数据根建一个 wecom.json，最小内容：
        {
          "botId": "你的 BotID",
          "secret": "你的长连接 Secret"
        }
        可选：endpoint / tenant / allowedUsers / groupDailyLimit / directDailyLimit / streamIntervalMs
        """;
}
