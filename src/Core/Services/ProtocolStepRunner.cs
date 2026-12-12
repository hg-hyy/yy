using Core.Services;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using ProtocolKit;

namespace Core.Services;

/// <summary>
/// 一次执行（Web 自动化用例 / 业务场景 / 接口用例）共用一个协议会话作用域加一个变量池，
/// 把"protocol_call 这一步"翻译成 ProtocolKit 调用。
/// 协议、操作、参数名一律来自 provider 描述子——加新协议不用动这里，也不用动调用方。
/// </summary>
public sealed class ProtocolStepRunner
{
    private static readonly Regex VarRef = new(@"\$\{\s*([^}]+?)\s*\}", RegexOptions.Compiled);

    /// <summary>控制键的写法别名：录制/AI 与手写场景各顺各的。</summary>
    private static readonly string[] ProtocolKeys = { "protocol", "protocolkey", "name", "协议" };
    private static readonly string[] OperationKeys = { "operation", "op", "action", "操作" };
    private static readonly string[] ConnectionKeys = { "connection", "connectionname", "conn", "连接名" };
    private static readonly string[] TimeoutKeys = { "timeoutms", "timeout", "超时" };
    private static readonly string[] OutputKeys = { "output", "outputvariable", "saveto", "变量", "输出变量" };

    private readonly string _label;
    private ProtocolSessionScope? _scope;

    public ProtocolStepRunner(string label) => _label = label ?? "";

    /// <summary>跨步骤取值：${上一步的输出变量}。键名与协议无关，换协议不用改后续步骤。</summary>
    public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> SessionKeys => (IReadOnlyCollection<string>)Scope.Keys;

    private IProtocolSessionScope Scope => _scope ??= new ProtocolSessionScope(_label);

    /// <summary>整条链路一次释放：用例跑完还留着陈旧 PLC 连接，会咬到下一个用例。</summary>
    public void CloseSessions()
    {
        _scope?.Dispose();
        _scope = null;
    }

    /// <summary>
    /// 执行一步协议调用。返回给人看的文案；失败也以文案返回（内容含"失败"，用例执行器据此判红）。
    /// 保留键 protocol / operation / connection / timeoutMs / output 之外的参数全部按协议描述子透传。
    /// </summary>
    /// <summary>只要给人看的文案（场景步骤、流程节点、自愈工具都用它）。</summary>
    public async Task<string> RunAsync(
        IReadOnlyDictionary<string, string?> rawArgs, CancellationToken ct = default)
        => (await RunDetailedAsync(rawArgs, ct)).Text;

    /// <summary>
    /// 同一步协议调用，额外带回成功标志与协议层原始结果 ——
    /// 接口测试要据此置状态码、取主值做断言，不该反过来解析中文文案。
    /// </summary>
    public async Task<(bool Ok, string Text, ProtocolResult? Result)> RunDetailedAsync(
        IReadOnlyDictionary<string, string?> rawArgs, CancellationToken ct = default)
    {
        var args = Flatten(rawArgs);

        // 参数段写成坏 JSON 时不能静默丢掉：地址、点数全走默认 ⇒ 读数看着对，其实读的是另一个点
        if (args.TryGetValue("params", out var leftover)
            && (leftover ?? "").TrimStart().StartsWith("{"))
            return (false, "协议步骤失败：参数段不是合法 JSON（键名要加引号，或改用 k=v 写法），当前 [" + leftover + "]", null);

        string protocol = Pick(args, ProtocolKeys);
        string operation = Pick(args, OperationKeys);

        if (string.IsNullOrWhiteSpace(protocol))
            return (false, "协议步骤失败：缺少 protocol（可用 " + KeysHint() + "）", null);

        if (ProtocolRegistry.Find(protocol) == null)
            return (false, $"协议步骤失败：未知协议 [{protocol}]（可用 {KeysHint()}）", null);

        if (string.IsNullOrWhiteSpace(operation))
            return (false, $"协议步骤失败：{protocol} 缺少 operation（可用 {OperationsHint(protocol)}）", null);

        var call = new ProtocolCall
        {
            Protocol = protocol,
            Operation = operation,
            ConnectionName = Pick(args, ConnectionKeys),
            TimeoutMs = ParseTimeout(Pick(args, TimeoutKeys)),
        };

        foreach (var (key, value) in args)
        {
            if (IsReserved(key)) continue;
            call.Parameters[key] = ExpandVars(value ?? "");
        }

        if (!string.IsNullOrWhiteSpace(call.Param("value")))
            call.Parameters["value"] = ExpandVars(call.Param("value"));

        var result = await ProtocolRegistry.ExecuteAsync(call, Scope, ct);
        Publish(result, Pick(args, OutputKeys));

        return result.Success
            ? (true, result.Text, result)
            : (false, $"协议步骤失败：{result.Text}", result);
    }

    /// <summary>同一步骤里连续调用（批量校验用），共用会话与变量池。</summary>
    public async Task<Dictionary<string, string>> RunBatchAsync(
        IEnumerable<(string Key, IReadOnlyDictionary<string, string?> Args)> items,
        CancellationToken ct = default)
    {
        var outp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, args) in items)
            outp[key] = await RunAsync(args, ct);
        return outp;
    }

    /// <summary>整行步骤写法（中文引号也认）：协议键.操作键 + 可选参数段。</summary>
    private static readonly Regex StepCall = new(
        @"协议\s*[""\u201C]([^""\u201D\r\n]+)[""\u201D](?:\s*(?:参数|params)\s*(.+))?",
        RegexOptions.Compiled);

    private static readonly Regex KeyValue = new(
        @"([\w.\-]+)\s*=\s*(?:""([^""]*)""|'([^']*)'|(\S+))", RegexOptions.Compiled);

    /// <summary>
    /// 业务场景 / 用例里的一行协议步骤直接进来，语法层只认协议键与操作键，不认任何具体协议：
    /// <c>调用协议 "modbus_tcp.read_holding_registers" 参数 {address:42, count:1, output:hr42}</c>，
    /// 参数段也支持 <c>address=42 count=1</c> 这种键值对写法。
    /// </summary>
    public async Task<string> RunStepAsync(string stepText, CancellationToken ct = default)
    {
        var m = StepCall.Match(stepText ?? "");
        if (!m.Success)
            return "协议步骤失败：没看懂这行写法，应形如 协议 \"modbus_tcp.read_coils\" 参数 {address:0, count:9}";

        var args = ParseParams(m.Groups[2].Value);
        if (!TrySplitTarget(m.Groups[1].Value, out string protocol, out string operation, out string error))
            return $"协议步骤失败：{error}";
        args["protocol"] = protocol;
        args["operation"] = operation;

        return await RunAsync(args, ct);
    }

    /// <summary>"modbus_tcp.read_coils" 或 "modbus_tcp read_coils" ⇒ 协议键 + 操作键。</summary>
    private static bool TrySplitTarget(
        string target, out string protocol, out string operation, out string error)
    {
        protocol = operation = error = "";
        string text = (target ?? "").Trim();
        int dot = text.IndexOf('.');
        if (dot > 0 && dot < text.Length - 1)
        {
            protocol = text[..dot].Trim();
            operation = text[(dot + 1)..].Trim();
            return true;
        }
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            protocol = parts[0];
            operation = parts[1];
            return true;
        }
        error = $"协议与操作应写成 \"协议键.操作键\"，当前 [{text}]";
        return false;
    }

    /// <summary>参数段两种写法都收：<c>{json}</c> 原样交给 RunAsync 摊平；其余按 key=value（值可加引号）。</summary>
    public static Dictionary<string, string?> ParseParams(string raw)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        raw = (raw ?? "").Trim();
        if (raw.Length == 0) return map;
        if (raw.StartsWith("{"))
        {
            map["params"] = raw;
            return map;
        }
        foreach (Match m in KeyValue.Matches(raw))
            map[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value
                : m.Groups[3].Success ? m.Groups[3].Value
                : m.Groups[4].Value;
        return map;
    }

    private void Publish(ProtocolResult result, string outputVar)
    {
        string response = result.Outputs.GetValueOrDefault("response") ?? result.Text;
        string value = result.Outputs.GetValueOrDefault("value") ?? response;
        Vars["__last_response__"] = response;
        Vars["__last_protocol_value__"] = value;
        if (result.Outputs.TryGetValue("decoded", out var decoded))
            Vars["__last_protocol_decoded__"] = decoded;
        if (result.Outputs.TryGetValue("values", out var rawValues))
            Vars["__last_protocol_values__"] = rawValues;
        if (result.Success && !string.IsNullOrWhiteSpace(outputVar))
            Vars[outputVar.Trim()] = value;
    }

    private string ExpandVars(string raw)
        => raw.Length == 0 || !raw.Contains("${")
            ? raw
            : VarRef.Replace(raw, m =>
                m.Groups[1].Value.Trim() is var name && Vars.TryGetValue(name, out var v) ? v : m.Value);

    /// <summary>把嵌套的 JSON 对象参数摊平（{"params":{"address":"42"}} 与平铺写法都收）。</summary>
    private static Dictionary<string, string?> Flatten(IReadOnlyDictionary<string, string?> raw)
    {
        var flat = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in raw)
        {
            string text = (value ?? "").Trim();
            if (text.StartsWith("{") && text.EndsWith("}") && TryObject(text, out var obj) && obj != null)
            {
                foreach (var child in obj.Properties())
                    flat.TryAdd(child.Name, child.Value.Type == JTokenType.Object
                        ? child.Value.ToString(Newtonsoft.Json.Formatting.None)
                        : child.Value.ToString());
                continue;
            }
            flat[key] = value;
        }
        return flat;
    }

    private static bool TryObject(string text, out JObject? obj)
    {
        try { obj = JObject.Parse(text); return true; }
        catch { obj = null; return false; }
    }

    private static string Pick(Dictionary<string, string?> args, string[] names)
    {
        foreach (var n in names)
            if (args.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    private static bool IsReserved(string key) =>
        ProtocolKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
        || OperationKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
        || ConnectionKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
        || TimeoutKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
        || OutputKeys.Contains(key, StringComparer.OrdinalIgnoreCase)
        || key.Equals("params", StringComparison.OrdinalIgnoreCase);

    private static int ParseTimeout(string raw) =>
        int.TryParse(raw, out var ms) && ms is > 0 and <= 120000 ? ms : 5000;

    private static string KeysHint() =>
        string.Join(" / ", ProtocolRegistry.Providers.Select(p => p.Descriptor.Key));

    private static string OperationsHint(string protocol)
    {
        var d = ProtocolRegistry.Find(protocol)?.Descriptor;
        return d == null
            ? "（协议未注册）"
            : string.Join(" / ", d.Operations.Select(o => o.Key));
    }
}
