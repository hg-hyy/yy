namespace ProtocolKit;

/// <summary>参数控件类型 —— 界面按它渲染输入框，不用为每个协议各写一套表单。</summary>
public enum ProtocolParamKind
{
    Text,
    Int,
    Number,
    Bool,
    Enum,
    Multiline,
    Secret,
}

/// <summary>一条参数的自描述：标题、控件类型、默认值、可选值、提示。</summary>
public sealed class ProtocolParam
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public ProtocolParamKind Kind { get; init; } = ProtocolParamKind.Text;
    public string Default { get; init; } = "";
    public bool Required { get; init; }
    public string[] Options { get; init; } = Array.Empty<string>();
    public string Placeholder { get; init; } = "";
    public string Hint { get; init; } = "";
}

/// <summary>协议的一种操作（读点位 / 写点位 / 建链 / 断链 / 起仿真…），各自带自己的参数。</summary>
public sealed class ProtocolOperation
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string Hint { get; init; } = "";

    /// <summary>该操作是否需要先有链路（connect/disconnect/仿真类不需要主站链路）。</summary>
    public bool NeedsConnection { get; init; } = true;

    public ProtocolParam[] Params { get; init; } = Array.Empty<ProtocolParam>();
}

/// <summary>
/// 协议自描述。流程图的节点表单、用例步骤、电气 PLC 面板的连接区都只读这个对象 ——
/// 新增协议时不改任何界面代码，写一个 provider 返回它即可。
/// </summary>
public sealed class ProtocolDescriptor
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public string Icon { get; init; } = "🔌";
    public string Color { get; init; } = "#0EA5E9";
    public string Category { get; init; } = "接口";
    public string Summary { get; init; } = "";

    /// <summary>别名：AI 生成的用例里可能写 "Modbus"、"modbustcp"、"Modbus TCP"，都归一到 Key。</summary>
    public string[] Aliases { get; init; } = Array.Empty<string>();

    /// <summary>建立链路所需参数（IP/端口/从站地址/型号…），面板与流程节点共用。</summary>
    public ProtocolParam[] ConnectionParams { get; init; } = Array.Empty<ProtocolParam>();

    public ProtocolOperation[] Operations { get; init; } = Array.Empty<ProtocolOperation>();

    /// <summary>地址写法说明（面板底部"地址写法/协议说明"直接用它，不必再手写文案）。</summary>
    public string AddressHint { get; init; } = "";

    /// <summary>连接名缺省值：调用方留空时用它，界面不必自己拼一个协议专属的默认名。</summary>
    public string DefaultConnectionName { get; init; } = "conn1";

    /// <summary>
    /// 点位地址方言（声明顺序＝匹配优先级）。电气面板这类"只有一个地址框"的宿主用它读写点位；
    /// 新协议只要在这里声明方言，宿主代码一行不改。
    /// </summary>
    public ProtocolPointDialect[] PointDialects { get; init; } = Array.Empty<ProtocolPointDialect>();

    /// <summary>
    /// 顺排地址模板（<c>{0}</c>＝序号）：批量建映射时（如电气面板"从画布导入元件"）用它生成占位地址，
    /// 宿主不必知道"西门子是 DB1.DBX0.0、Modbus 是 COIL0"。未声明 ⇒ 该协议不支持自动排地址。
    /// </summary>
    public string AddressTemplate { get; init; } = "";

    /// <summary>按序号生成一个示例点位地址；协议没声明模板时返回空串。</summary>
    public string SuggestAddress(int index)
        => AddressTemplate.Length == 0 ? "" : AddressTemplate.Replace("{0}", index.ToString());

    /// <summary>地址归一（provider 提供）：显示、去重、冲突检查都走它，宿主不写协议专属正则。</summary>
    public Func<string, string>? AddressNormalizer { get; init; }

    /// <summary>把现场写法统一成协议的标准写法（无归一器时退化成去空格 + 大写）。</summary>
    public string NormalizeAddress(string? address)
    {
        var raw = (address ?? "").Trim();
        if (raw.Length == 0) return "";
        return AddressNormalizer?.Invoke(raw) ?? raw.ToUpperInvariant();
    }

    /// <summary>
    /// 把一个点位地址解成（读操作、写操作、传给操作的地址）。解不出来返回 null ——
    /// 调用方据此提示"地址写法与当前协议不符"，而不是硬试一次拿到底层通讯异常。
    /// </summary>
    public ProtocolPointTarget? ResolvePoint(string? address)
    {
        var raw = (address ?? "").Trim();
        if (raw.Length == 0 || PointDialects.Length == 0) return null;
        var compact = NormalizeAddress(raw).Replace(" ", "");
        if (compact.Length == 0) return null;
        foreach (var dia in PointDialects)
        {
            var m = dia.Compiled.Match(compact);
            if (!m.Success) continue;
            var addr = dia.AddressGroup > 0 && dia.AddressGroup < m.Groups.Count
                ? m.Groups[dia.AddressGroup].Value
                : compact;
            if (addr.Length == 0) continue;
            return new ProtocolPointTarget { Dialect = dia, Address = addr, Raw = compact };
        }
        return null;
    }

    public ProtocolOperation? FindOperation(string? key)
        => Operations.FirstOrDefault(o => ProtocolKeyMatching.Matches(o.Key, key));

    public IEnumerable<ProtocolParam> AllParams()
        => ConnectionParams.Concat(Operations.SelectMany(o => o.Params))
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First());
}

/// <summary>
/// 一次协议调用。参数一律用字符串字典传：流程节点、用例步骤 JSON、面板表单三种来源
/// 都能无损地表达同一个调用，避免每加一个协议就往模型上塞一批强类型字段。
/// </summary>
public sealed record ProtocolCall
{
    public string Protocol { get; init; } = "";
    public string Operation { get; init; } = "";
    public string ConnectionName { get; init; } = "default";
    public Dictionary<string, string> Parameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public int TimeoutMs { get; init; } = 5000;

    public string Param(string key, string fallback = "")
        => Parameters.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

    public int ParamInt(string key, int fallback)
        => int.TryParse(Param(key), out var v) ? v : fallback;

    public bool ParamBool(string key, bool fallback)
    {
        var raw = Param(key);
        if (string.IsNullOrEmpty(raw)) return fallback;
        return raw.ToLowerInvariant() switch
        {
            "1" or "true" or "on" or "yes" => true,
            "0" or "false" or "off" or "no" => false,
            _ => fallback,
        };
    }

    /// <summary>把描述子的默认值补齐（用户没填的参数按 provider 声明走，避免"空值"变成协议错误）。</summary>
    public ProtocolCall WithDefaultsFrom(ProtocolDescriptor d, string? operationKey)
    {
        var filled = new Dictionary<string, string>(Parameters, StringComparer.OrdinalIgnoreCase);
        void Apply(IEnumerable<ProtocolParam> ps)
        {
            foreach (var p in ps)
                if (string.IsNullOrWhiteSpace(filled.GetValueOrDefault(p.Key)) && !string.IsNullOrEmpty(p.Default))
                    filled[p.Key] = p.Default;
        }
        Apply(d.ConnectionParams);
        Apply(d.FindOperation(operationKey)?.Params ?? Array.Empty<ProtocolParam>());
        return new ProtocolCall
        {
            Protocol = Protocol,
            Operation = Operation,
            ConnectionName = ConnectionName,
            Parameters = filled,
            TimeoutMs = TimeoutMs,
        };
    }
}

/// <summary>
/// 协议调用结果。<see cref="Text"/> 给人看（节点结果列、报告），
/// <see cref="Outputs"/> 给断言用：约定键 <c>value</c> 是主值、<c>response</c> 是原始文本，
/// 宿主（流程引擎 / 用例执行器）再据此写 <c>__last_response__</c> 与输出变量。
/// </summary>
public sealed class ProtocolResult
{
    public bool Success { get; init; } = true;
    public string Text { get; init; } = "";
    public Dictionary<string, string> Outputs { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static ProtocolResult Ok(string text, string? value = null, string? response = null)
    {
        var r = new ProtocolResult { Success = true, Text = text };
        if (value != null) r.Outputs["value"] = value;
        if (response != null) r.Outputs["response"] = response;
        return r;
    }

    public static ProtocolResult Fail(string error) => new() { Success = false, Text = error };
}

/// <summary>协议提供者：一个协议一个实现类，注册一次，四个界面自动可用。</summary>
public interface IProtocolProvider
{
    ProtocolDescriptor Descriptor { get; }

    Task<ProtocolResult> ExecuteAsync(
        ProtocolCall call, IProtocolSessionScope scope, CancellationToken ct = default);

    /// <summary>
    /// 多点批量读（轮询场景）。默认逐条执行；能合并报文的协议自己覆盖 ——
    /// 现场 PLC 扛不住"每点每周期一条报文"，所以合并是协议层的事，不该让调用方各写一遍。
    /// </summary>
    async Task<Dictionary<string, ProtocolResult>> ExecuteBatchAsync(
        IEnumerable<(string Key, ProtocolCall Call)> items,
        IProtocolSessionScope scope,
        CancellationToken ct = default)
        => await ProtocolBatch.RunSequential(this, items, scope, ct);
}

/// <summary>
/// 会话作用域：同一条链路（连接名）在一次流程运行 / 一个用例 / 一个 PLC 面板里复用，
/// 作用域结束就整体释放。宿主各自持有一个，互不串味。
/// </summary>
public interface IProtocolSessionScope : IDisposable
{
    string Label { get; }

    /// <summary>取会话；不存在或 <paramref name="isAlive"/> 判死就重建（建链是异步的，所以整体异步）。</summary>
    Task<T> GetOrCreateAsync<T>(
        string key, Func<Task<T>> factory, Func<T, bool>? isAlive = null) where T : class;

    /// <summary>
    /// 登记一个已经建好的会话（connect / 起仿真这类"显式建链"用）：
    /// 建链失败的文案要由 provider 决定，套不进 GetOrCreateAsync 的"工厂 + 抛异常"形状。
    /// </summary>
    void Register(string key, object session);

    bool TryGet<T>(string key, out T? session) where T : class;
    void Close(string key);
    IReadOnlyList<string> Keys { get; }
}

/// <summary>批量执行的退化路径：混合了写/建链/多连接名的批次逐条走单条入口。</summary>
public static class ProtocolBatch
{
    public static async Task<Dictionary<string, ProtocolResult>> RunSequential(
        IProtocolProvider provider,
        IEnumerable<(string Key, ProtocolCall Call)> items,
        IProtocolSessionScope scope,
        CancellationToken ct = default)
    {
        var dict = new Dictionary<string, ProtocolResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, call) in items)
        {
            ct.ThrowIfCancellationRequested();
            dict[key] = await provider.ExecuteAsync(call, scope, ct);
        }
        return dict;
    }
}

/// <summary>把协议 key 与连接名拼成会话字典的键，避免不同协议用同名连接互相顶掉。</summary>
public static class ProtocolSessionKey
{
    public static string For(string protocolKey, string connectionName)
        => $"{protocolKey}/{(string.IsNullOrWhiteSpace(connectionName) ? "default" : connectionName.Trim())}";
}

/// <summary>
/// 地址/取值的宽松匹配：只关心"是不是同一个东西"，忽略大小写、空格、下划线、连字符与中文后缀。
/// AI 与人工写的 <c>modbus</c> / <c>Modbus TCP</c> / <c>modbus_tcp</c> 都归到同一个 provider 或同一个操作。
/// </summary>
public static class ProtocolKeyMatching
{
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    public static bool Matches(string canonical, string? candidate)
    {
        var a = Normalize(canonical);
        var b = Normalize(candidate);
        return a.Length > 0 && b.Length > 0 && a == b;
    }
}

public static class DescriptorExtensions
{
    public static bool MatchesKey(this ProtocolDescriptor d, string? raw)
    {
        if (ProtocolKeyMatching.Matches(d.Key, raw)) return true;
        if (ProtocolKeyMatching.Matches(d.DisplayName, raw)) return true;
        return d.Aliases.Any(a => ProtocolKeyMatching.Matches(a, raw));
    }
}
