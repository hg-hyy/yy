using ProtocolKit.Providers;

namespace ProtocolKit;

/// <summary>
/// 协议注册表 —— 唯一需要为"新增协议"改动的地方：在静态构造里 Register 一个 provider。
/// 四个界面（流程图节点、用例步骤工具、电气 PLC 面板、API/场景步骤）都只向它要描述子，
/// 所以加协议不再出现"改枚举 + 改 XAML + 改提示词 + 改配置模型"的四处连锁修改。
/// </summary>
public static class ProtocolRegistry
{
    private static readonly List<IProtocolProvider> _providers = new();
    private static readonly object _gate = new();

    static ProtocolRegistry()
    {
        Register(new ModbusTcpProvider());
        Register(new SiemensS7Provider());
    }

    /// <summary>注册（同 key 覆盖，便于测试注入或后续插件协议替换内置实现）。</summary>
    public static void Register(IProtocolProvider provider)
    {
        if (provider == null) throw new ArgumentNullException(nameof(provider));
        lock (_gate)
        {
            _providers.RemoveAll(p => ProtocolKeyMatching.Matches(p.Descriptor.Key, provider.Descriptor.Key));
            _providers.Add(provider);
        }
    }

    public static IReadOnlyList<IProtocolProvider> Providers
    {
        get { lock (_gate) return _providers.ToList(); }
    }

    /// <summary>按 key / 显示名 / 别名宽松查找（"Modbus"、"modbus_tcp"、"Modbus TCP" 都能命中）。</summary>
    public static IProtocolProvider? Find(string? keyOrAlias)
    {
        if (string.IsNullOrWhiteSpace(keyOrAlias)) return null;
        lock (_gate)
        {
            return _providers.FirstOrDefault(p => p.Descriptor.MatchesKey(keyOrAlias));
        }
    }

    /// <summary>只要自描述（渲染表单、提示文案、地址解析）时的入口，省掉宿主里的 .Descriptor 层层转手。</summary>
    public static ProtocolDescriptor? FindDescriptor(string? keyOrAlias) => Find(keyOrAlias)?.Descriptor;

    /// <summary>
    /// 统一执行入口：把"协议不认识 / 操作不认识"这两种配置错误在这里拦成可读文案，
    /// 各宿主（流程引擎、用例步骤、面板）拿到的提示就完全一致。
    /// </summary>
    public static async Task<ProtocolResult> ExecuteAsync(
        ProtocolCall call, IProtocolSessionScope scope, CancellationToken ct = default)
    {
        if (call == null) return ProtocolResult.Fail("协议调用为空");

        var provider = Find(call.Protocol);
        if (provider == null)
        {
            var known = string.Join(" / ", Providers.Select(p => p.Descriptor.Key));
            return ProtocolResult.Fail($"未注册的协议 [{call.Protocol}]，可用：{known}");
        }

        var d = provider.Descriptor;
        var op = d.FindOperation(call.Operation);
        if (op == null)
        {
            var known = string.Join(" / ", d.Operations.Select(o => o.Key));
            return ProtocolResult.Fail(
                $"协议 [{d.Key}] 没有操作 [{call.Operation}]，可用：{known}");
        }

        var prepared = call with { Operation = op.Key, Protocol = d.Key };
        if (string.IsNullOrWhiteSpace(prepared.ConnectionName))
            prepared = prepared with { ConnectionName = d.DefaultConnectionName };
        prepared = prepared.WithDefaultsFrom(d, op.Key);
        try
        {
            return await provider.ExecuteAsync(prepared, scope, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // 协议内部没兜住的异常一律收成人话：流程节点、用例步骤、PLC 面板看到的失败文案必须同源，
            // 否则同一个配置错误在三个界面里是三种样子，测试结论就没法复现了。
            return ProtocolResult.Fail($"{d.DisplayName} {op.Label} 失败：{ex.Message}");
        }
    }

    /// <summary>批量执行（轮询/多点读）：由 provider 自己决定能否合并报文。</summary>
    public static async Task<Dictionary<string, ProtocolResult>> ExecuteBatchAsync(
        string protocolKey,
        IEnumerable<(string Key, ProtocolCall Call)> items,
        IProtocolSessionScope scope,
        CancellationToken ct = default)
    {
        var provider = Find(protocolKey);
        if (provider == null)
        {
            var dict = new Dictionary<string, ProtocolResult>(StringComparer.OrdinalIgnoreCase);
            var known = string.Join(" / ", Providers.Select(p => p.Descriptor.Key));
            foreach (var (key, _) in items)
                dict[key] = ProtocolResult.Fail($"未注册的协议 [{protocolKey}]，可用：{known}");
            return dict;
        }
        return await provider.ExecuteBatchAsync(items, scope, ct);
    }

    /// <summary>
    /// 给 AI 生成用的协议目录文本（由描述子自动生成 ⇒ 注册新协议后提示词自动带上，不用改文案）。
    /// </summary>
    public static string CatalogForPrompt()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var p in Providers)
        {
            var d = p.Descriptor;
            sb.Append($"- {d.Key}（{d.DisplayName}）：{d.Summary}");
            if (!string.IsNullOrEmpty(d.AddressHint)) sb.Append($" 地址写法：{d.AddressHint}");
            sb.AppendLine();
            if (d.ConnectionParams.Length > 0)
                sb.AppendLine($"    连接参数：{DescribeParams(d.ConnectionParams)}");
            foreach (var op in d.Operations)
            {
                sb.Append($"    {op.Key}：{op.Label}");
                if (op.Params.Length > 0) sb.Append($" ｜参数 {DescribeParams(op.Params)}");
                if (!string.IsNullOrEmpty(op.Hint)) sb.Append($"（{op.Hint}）");
                sb.AppendLine();
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string DescribeParams(IEnumerable<ProtocolParam> ps)
        => string.Join(", ", ps.Select(p =>
        {
            var tail = p.Options.Length > 0
                ? $"={p.Default}|可选 {string.Join("|", p.Options)}"
                : string.IsNullOrEmpty(p.Default) ? (p.Required ? "必填" : "") : $"={p.Default}";
            return $"{p.Key}({p.Label}{(tail.Length > 0 ? " " + tail : "")})";
        }));
}
