using Core.Models;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ElectricalModule.Services;


internal static class JsonNodeExt
{
    /// <summary>把任意标量（字符串/数字/布尔）读成字符串，null 返回空串。</summary>
    public static string Str(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s ?? "",
        _ => n.ToJsonString().Trim('"')
    };
}

/// <summary>
/// 元件注册表：类型与端子的唯一权威来源。
/// 数据来自前端 SYMBOL_DEFS 的导出（内置 + 已同步的自定义元件），再用 C# 侧元件库补全名称/分类/属性。
/// </summary>
public sealed class ComponentRegistry
{
    public const string GenericCustomType = "GenericCustom";

    // 提示词里写过的旧名/常见简称 → 实际 type。只放“无歧义”的映射，按你的实际元件库调整。
    public static readonly IReadOnlyDictionary<string, string> TypeAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Contactor_Main"] = "KM_Contactor_Main",
            ["ThermalRelay"] = "FR_ThermalRelay",
            ["Fuse"] = "Fuse_1P",
            ["Relay_Coil"] = "KA_Relay_Coil",
            ["EStop"] = "Button_EStop",
            ["Motor_3P"] = "Motor",
        };

    // 有歧义的名字：不自动改写，只在报错里给出候选
    public static readonly IReadOnlyDictionary<string, string[]> AmbiguousTypes =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLC"] = new[] { "PLC_Input", "PLC_Output", "PLC_Power" },
            ["Contactor"] = new[] { "KM_Contactor_Main", "KM_Contactor_Coil", "KM_Contactor_Full" },
            ["Contact_NO"] = new[] { "KA_Contact_NO", "KM_Contact_NO", "FR_Contact_NO" },
            ["Contact_NC"] = new[] { "KA_Contact_NC", "KM_Contact_NC", "FR_Contact_NC" },
        };

    // 不是“原理图元件”的前缀（2D 机柜件、图框），不进入校验与提示词
    private static readonly string[] NonSchematicPrefixes = { "Physical_", "Panel_", "Sheet_" };

    // 存在于前端但不应让 AI 使用的类型
    public static readonly HashSet<string> AiHiddenTypes = new(StringComparer.Ordinal) { "TextNote" };

    private readonly Dictionary<string, ComponentSpec> _specs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ComponentSpec> _byLower = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<ComponentSpec> All => _specs.Values;

    public static bool IsSchematicType(string type) =>
        !NonSchematicPrefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal));

    /// <summary>
    /// 解析前端 window.exportComponentSpecs() 的返回值：
    /// [{ "type": "...", "ports": [{ "id": "L1", "group": "top", "role": "" }] }]
    /// </summary>
    public static List<ComponentSpec> ParseFrontendSpecs(string json)
    {
        var list = new List<ComponentSpec>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        if (JsonNode.Parse(json) is not JsonArray arr) return list;

        foreach (var item in arr)
        {
            if (item is not JsonObject o) continue;
            var spec = new ComponentSpec { Type = JsonNodeExt.Str(o["type"]).Trim() };
            if (spec.Type.Length == 0) continue;

            if (o["ports"] is JsonArray ports)
            {
                foreach (var p in ports.OfType<JsonObject>())
                {
                    var id = JsonNodeExt.Str(p["id"]).Trim();
                    if (id.Length == 0 || spec.Ports.Any(x => x.Id == id)) continue;
                    spec.Ports.Add(new PortSpec
                    {
                        Id = id,
                        Group = JsonNodeExt.Str(p["group"]).Trim(),
                        Role = JsonNodeExt.Str(p["role"]).Trim()
                    });
                }
            }
            list.Add(spec);
        }
        return list;
    }

    public static ComponentRegistry Build(IEnumerable<ComponentSpec> frontendSpecs, IEnumerable<ComponentTemplate> templates)
    {
        var reg = new ComponentRegistry();
        var tplList = templates.ToList();
        var tplById = tplList.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());

        foreach (var s in frontendSpecs)
        {
            if (string.IsNullOrWhiteSpace(s.Type) || !IsSchematicType(s.Type)) continue;

            if (tplById.TryGetValue(s.Type, out var t))
            {
                if (string.IsNullOrWhiteSpace(s.Name)) s.Name = t.Name;
                s.Category = t.Category;
                s.IsBuiltIn = t.IsBuiltIn;
                s.Attributes = new Dictionary<string, string>(t.Attributes);
                if (s.Ports.Count == 0 && t.Ports.Count > 0)
                    s.Ports = t.Ports.Select(p => new PortSpec { Id = p.Id, Group = p.Group }).ToList();
            }
            else if (string.IsNullOrWhiteSpace(s.Name))
            {
                s.Name = s.Type;
            }
            reg.Add(s);
        }

        // 兜底：C# 里有、但前端导出里没有的自定义元件（例如尚未同步）
        foreach (var t in tplList.Where(t => !t.IsBuiltIn && IsSchematicType(t.Id) && !reg._specs.ContainsKey(t.Id)))
        {
            reg.Add(new ComponentSpec
            {
                Type = t.Id,
                Name = t.Name,
                Category = t.Category,
                IsBuiltIn = false,
                Attributes = new Dictionary<string, string>(t.Attributes),
                Ports = t.Ports.Select(p => new PortSpec { Id = p.Id, Group = p.Group }).ToList()
            });
        }

        reg.Add(new ComponentSpec
        {
            Type = GenericCustomType,
            Name = "临时元件",
            Category = "临时",
            IsFreeform = true
        });
        return reg;
    }

    private void Add(ComponentSpec s)
    {
        _specs[s.Type] = s;
        _byLower[s.Type] = s;
    }

    public ResolveResult Resolve(string? type)
    {
        type = type?.Trim() ?? "";
        if (_specs.TryGetValue(type, out var exact))
            return new ResolveResult(ResolveKind.Exact, exact, Array.Empty<string>());

        if (TypeAliases.TryGetValue(type, out var target) && _specs.TryGetValue(target, out var aliased))
            return new ResolveResult(ResolveKind.Aliased, aliased, Array.Empty<string>());

        // 仅大小写不同
        if (_byLower.TryGetValue(type, out var ci))
            return new ResolveResult(ResolveKind.Aliased, ci, Array.Empty<string>());

        if (AmbiguousTypes.TryGetValue(type, out var cands))
        {
            var existing = cands.Where(_specs.ContainsKey).ToArray();
            if (existing.Length > 0)
                return new ResolveResult(ResolveKind.Ambiguous, null, existing);
        }
        return new ResolveResult(ResolveKind.Unknown, null, Suggest(type));
    }

    public string[] Suggest(string type, int max = 3)
    {
        if (type.Length == 0) return Array.Empty<string>();
        var lower = type.ToLowerInvariant();
        var threshold = Math.Max(3, type.Length / 3);
        return _specs.Keys
            .Where(k => !AiHiddenTypes.Contains(k))
            .Select(k => (Key: k, Dist: Distance(lower, k.ToLowerInvariant())))
            .Where(x => x.Dist <= threshold
                        || x.Key.Contains(type, StringComparison.OrdinalIgnoreCase)
                        || type.Contains(x.Key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Dist)
            .Take(max)
            .Select(x => x.Key)
            .ToArray();
    }

    /// <summary>端子在哪些其他类型上存在（仅当匹配很少时才有提示价值，如 DQ0 只在 PLC_Output 上）。</summary>
    public string[] FindTypesWithPort(string portId, string? excludeType)
    {
        var matches = _specs.Values
            .Where(s => s.Type != excludeType && s.HasPort(portId))
            .Select(s => s.Type)
            .ToArray();
        return matches.Length is >= 1 and <= 3 ? matches : Array.Empty<string>();
    }

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                                   d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}

public sealed class ValidationResult
{
    public List<ValidationIssue> Issues { get; } = new();

    /// <summary>已应用自动修正（别名→真实 type、端子大小写、数字→字符串）后的 JSON，可直接交给前端。</summary>
    public string NormalizedJson { get; set; } = "";

    public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);

    /// <summary>生成给 AI 的修正反馈（只含错误和警告）。</summary>
    public string ToFeedback(int maxItems = 25)
    {
        var lines = Issues
            .Where(i => i.Severity != IssueSeverity.Info)
            .OrderBy(i => i.Severity)
            .Select(i => $"- [{(i.Severity == IssueSeverity.Error ? "错误" : "警告")}] {i.Message}")
            .ToList();

        if (lines.Count > maxItems)
        {
            var extra = lines.Count - maxItems;
            lines = lines.Take(maxItems).ToList();
            lines.Add($"- …另有 {extra} 条未列出");
        }
        return string.Join("\n", lines);
    }
}

/// <summary>
/// 校验 AI 生成的原理图 JSON：type 是否存在、端子是否合法、id 是否重复、连线两端是否存在。
/// 同时做无损的自动修正，并容忍 // 注释、尾逗号、数字当字符串用等常见输出瑕疵。
/// </summary>
public sealed class DiagramValidator
{
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonDocumentOptions DocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly ComponentRegistry _registry;

    public DiagramValidator(ComponentRegistry registry) => _registry = registry;

    private sealed class NodeInfo
    {
        public ComponentSpec? Spec;
        public readonly HashSet<string> FreeformPorts = new(StringComparer.Ordinal);
        public int Connections;

        public bool CanCheckPorts => Spec != null && (Spec.IsFreeform ? FreeformPorts.Count > 0 : Spec.Ports.Count > 0);

        public IEnumerable<string> PortIds =>
            Spec == null ? Enumerable.Empty<string>()
            : Spec.IsFreeform ? (IEnumerable<string>)FreeformPorts
            : Spec.Ports.Select(p => p.Id);
    }

    // ───────────────────────── 入口 ─────────────────────────

    /// <summary>校验单张原理图：{ "nodes": [...], "edges": [...] }</summary>
    public ValidationResult Validate(string rawJson)
    {
        var result = new ValidationResult();
        if (TryParse(rawJson, result) is not JsonObject root)
        {
            if (!result.HasErrors) Add(result, IssueSeverity.Error, "ROOT", null, "根节点必须是 JSON 对象");
            return result;
        }

        ValidateGraph(root, null, null, result);
        result.NormalizedJson = root.ToJsonString();
        return result;
    }

    /// <summary>校验多页工程：{ "sheets": [{ "pageIndex":1, "sheetType":"...", "nodes":[], "edges":[] }] }</summary>
    public ValidationResult ValidateMultiSheet(string rawJson)
    {
        var result = new ValidationResult();
        if (TryParse(rawJson, result) is not JsonObject root)
        {
            if (!result.HasErrors) Add(result, IssueSeverity.Error, "ROOT", null, "根节点必须是 JSON 对象");
            return result;
        }

        if (root["sheets"] is not JsonArray sheets || sheets.Count == 0)
        {
            Add(result, IssueSeverity.Error, "SHEETS", null, "缺少 sheets 数组或为空");
            result.NormalizedJson = root.ToJsonString();
            return result;
        }

        var globalIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in sheets)
        {
            if (item is not JsonObject sheet) continue;

            var scope = $"第{JsonNodeExt.Str(sheet["pageIndex"])}页";
            var sheetType = JsonNodeExt.Str(sheet["sheetType"]);
            NormalizeStringRows(sheet["tableData"] as JsonArray);

            var hasContent = sheet["nodes"] is JsonArray { Count: > 0 } || sheet["edges"] is JsonArray { Count: > 0 };
            if (hasContent)
            {
                ValidateGraph(sheet, scope, globalIds, result);
            }
            else if (sheetType is not ("COVER" or "INDEX" or "TERM_DEF"))
            {
                Add(result, IssueSeverity.Warning, "SHEET_EMPTY", scope, "该页没有任何元件");
            }
        }

        result.NormalizedJson = root.ToJsonString();
        return result;
    }

    /// <summary>重试时发给 AI 的消息：原需求 + 修正后的上一版 JSON + 问题清单。</summary>
    public static string BuildRetryMessage(string userRequest, ValidationResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你上一次生成的 JSON 未通过程序校验，请逐条修正后重新输出完整 JSON（仍然只输出 JSON 对象，不要任何解释）。");
        sb.AppendLine();
        sb.AppendLine("【原始需求】");
        sb.AppendLine(userRequest);
        sb.AppendLine();
        sb.AppendLine("【校验问题】");
        sb.AppendLine(result.ToFeedback());
        if (!string.IsNullOrEmpty(result.NormalizedJson))
        {
            sb.AppendLine();
            sb.AppendLine("【上一次输出（已做自动修正）】");
            sb.AppendLine(result.NormalizedJson);
        }
        return sb.ToString();
    }

    // ───────────────────────── 核心校验 ─────────────────────────

    private void ValidateGraph(JsonObject graph, string? scope, Dictionary<string, string>? crossSheetIds, ValidationResult r)
    {
        if (graph["nodes"] is not JsonArray nodes || nodes.Count == 0)
        {
            Add(r, IssueSeverity.Error, "NO_NODES", scope, "缺少 nodes 数组或为空");
            return;
        }

        if (graph["edges"] is not JsonArray edges)
        {
            edges = new JsonArray();
            graph["edges"] = edges;
            Add(r, IssueSeverity.Warning, "NO_EDGES", scope, "缺少 edges 数组，已按空处理");
        }

        var infos = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);

        // 1) 节点
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is not JsonObject n)
            {
                Add(r, IssueSeverity.Error, "NODE_FORMAT", scope, $"nodes[{i}] 不是对象");
                continue;
            }

            var id = Norm(n, "id");
            if (id.Length == 0)
            {
                Add(r, IssueSeverity.Error, "NODE_ID_EMPTY", scope, $"nodes[{i}] 缺少 id");
                continue;
            }
            if (infos.ContainsKey(id))
            {
                Add(r, IssueSeverity.Error, "NODE_ID_DUP", scope, $"节点 id「{id}」重复，同一张图内必须唯一", id);
                continue;
            }
            if (crossSheetIds != null)
            {
                if (crossSheetIds.TryGetValue(id, out var firstScope) && firstScope != scope)
                    Add(r, IssueSeverity.Warning, "NODE_ID_CROSS", scope, $"节点 id「{id}」与{firstScope}重复，生成 2D 布局时会冲突，请改成全工程唯一", id);
                else
                    crossSheetIds[id] = scope!;
            }

            var type = Norm(n, "type");
            if (n["label"] is null) n["label"] = id; else Norm(n, "label");
            NormalizeStringMap(n["attributes"] as JsonObject);

            var res = _registry.Resolve(type);
            var info = new NodeInfo();
            infos[id] = info;

            switch (res.Kind)
            {
                case ResolveKind.Unknown:
                    Add(r, IssueSeverity.Error, "TYPE_UNKNOWN", scope,
                        $"节点「{id}」的 type「{type}」不存在于元件库" +
                        (res.Candidates.Length > 0 ? $"，可能是：{string.Join(" / ", res.Candidates)}" : "，请从元件表中选择") +
                        $"；确实没有合适元件时才使用 {ComponentRegistry.GenericCustomType}", id);
                    continue;

                case ResolveKind.Ambiguous:
                    Add(r, IssueSeverity.Error, "TYPE_AMBIGUOUS", scope,
                        $"节点「{id}」的 type「{type}」有歧义，请改用具体类型：{string.Join(" / ", res.Candidates)}", id);
                    continue;

                case ResolveKind.Aliased:
                    n["type"] = res.Spec!.Type;
                    Add(r, IssueSeverity.Info, "TYPE_ALIAS", scope, $"节点「{id}」type「{type}」已自动改为「{res.Spec.Type}」", id);
                    break;
            }

            info.Spec = res.Spec;

            if (res.Spec!.IsFreeform)
            {
                if (n["ports"] is JsonArray ports)
                {
                    foreach (var p in ports.OfType<JsonObject>())
                    {
                        var pid = Norm(p, "id");
                        if (pid.Length > 0) info.FreeformPorts.Add(pid);
                    }
                }
                if (info.FreeformPorts.Count == 0)
                    Add(r, IssueSeverity.Error, "FREEFORM_PORTS", scope,
                        $"临时元件「{id}」必须通过 ports 声明端子（如 {{\"id\":\"U\",\"side\":\"bottom\"}}）", id);
            }
        }

        // 2) 连线
        int missingWire = 0;
        for (int i = 0; i < edges.Count; i++)
        {
            if (edges[i] is not JsonObject e)
            {
                Add(r, IssueSeverity.Error, "EDGE_FORMAT", scope, $"edges[{i}] 不是对象");
                continue;
            }

            var src = Norm(e, "source");
            var tgt = Norm(e, "target");
            var sp = Norm(e, "sourcePort");
            var tp = Norm(e, "targetPort");
            if (Norm(e, "wireNumber").Length == 0) missingWire++;

            var tag = $"edges[{i}]（{src}:{sp} → {tgt}:{tp}）";
            CheckEnd(r, scope, infos, tag, "起点", src, sp, e, "sourcePort");
            CheckEnd(r, scope, infos, tag, "终点", tgt, tp, e, "targetPort");

            if (src.Length > 0 && src == tgt && sp == tp)
                Add(r, IssueSeverity.Error, "EDGE_SELF_LOOP", scope, $"{tag}：同一端子自己连自己", src);
        }

        // 3) 汇总类问题
        foreach (var (id, info) in infos)
        {
            if (info.Connections == 0 && info.Spec != null && !ComponentRegistry.AiHiddenTypes.Contains(info.Spec.Type))
                Add(r, IssueSeverity.Warning, "NODE_ISOLATED", scope, $"节点「{id}」没有任何连线（孤岛节点）", id);
        }
        if (missingWire > 0)
            Add(r, IssueSeverity.Warning, "WIRE_EMPTY", scope, $"{missingWire} 条连线缺少 wireNumber");
    }

    private void CheckEnd(ValidationResult r, string? scope, Dictionary<string, NodeInfo> infos,
        string tag, string role, string nodeId, string port, JsonObject edge, string portKey)
    {
        if (!infos.TryGetValue(nodeId, out var info))
        {
            Add(r, IssueSeverity.Error, "EDGE_NODE_MISSING", scope, $"{tag}：{role}节点「{nodeId}」不存在于 nodes", nodeId);
            return;
        }

        info.Connections++;
        if (info.Spec == null) return;                 // type 已报错，不再重复

        if (port.Length == 0)
        {
            // 无端子类型（系统图示意图符号 Sys_* / TextNote 等）允许省略端子号：
            // 连线按"连到元件体"渲染，落到元件外框，不存在悬空端子概念。
            if (!info.CanCheckPorts) return;
            Add(r, IssueSeverity.Error, "EDGE_PORT_EMPTY", scope, $"{tag}：{role}端子为空", nodeId);
            return;
        }

        if (!info.CanCheckPorts) return;               // 前端没有导出该类型的端子，无法校验，避免误报

        var ids = info.PortIds.ToList();
        if (ids.Contains(port)) return;

        var ci = ids.FirstOrDefault(p => string.Equals(p, port, StringComparison.OrdinalIgnoreCase));
        if (ci != null)
        {
            edge[portKey] = ci;
            Add(r, IssueSeverity.Info, "PORT_CASE", scope, $"{tag}：端子「{port}」已自动改为「{ci}」", nodeId);
            return;
        }

        var hint = _registry.FindTypesWithPort(port, info.Spec.Type);
        var shown = string.Join(", ", ids.Take(20)) + (ids.Count > 20 ? " …" : "");
        Add(r, IssueSeverity.Error, "PORT_INVALID", scope,
            $"{tag}：{role}节点「{nodeId}」（{info.Spec.Type}）没有端子「{port}」；合法端子：{shown}" +
            (hint.Length > 0 ? $"。端子「{port}」属于：{string.Join(" / ", hint)}，可能需要换用该类型的节点" : ""),
            nodeId);
    }

    // ───────────────────────── 工具 ─────────────────────────

    private static JsonNode? TryParse(string raw, ValidationResult r)
    {
        try
        {
            return JsonNode.Parse(raw, NodeOptions, DocOptions);
        }
        catch (JsonException ex)
        {
            r.Issues.Add(new ValidationIssue(IssueSeverity.Error, "JSON_PARSE", $"JSON 解析失败：{ex.Message}"));
            return null;
        }
    }

    /// <summary>读取字段并规范成去空白字符串（数字也会转成字符串并写回）。</summary>
    private static string Norm(JsonObject o, string key)
    {
        var node = o[key];
        if (node == null) return "";
        var s = JsonNodeExt.Str(node).Trim();
        if (node is not JsonValue v || !v.TryGetValue<string>(out var cur) || cur != s)
            o[key] = s;
        return s;
    }

    /// <summary>attributes 等 string→string 字典：把数字/布尔值统一转成字符串，避免 DTO 反序列化失败。</summary>
    private static void NormalizeStringMap(JsonObject? obj)
    {
        if (obj == null) return;
        foreach (var kv in obj.ToList())
        {
            if (kv.Value is JsonValue v && v.TryGetValue<string>(out _)) continue;
            obj[kv.Key] = JsonNodeExt.Str(kv.Value);
        }
    }

    private static void NormalizeStringRows(JsonArray? rows)
    {
        if (rows == null) return;
        foreach (var row in rows.OfType<JsonObject>()) NormalizeStringMap(row);
    }

    private static void Add(ValidationResult r, IssueSeverity sev, string code, string? scope, string msg, string? nodeId = null)
        => r.Issues.Add(new ValidationIssue(sev, code, scope == null ? msg : $"[{scope}] {msg}", nodeId));
}


/// <summary>
/// 从 ComponentRegistry 生成“元器件类型与端子表”，替换提示词模板里的 {{COMPONENT_TABLE}}。
/// 内置元件与自定义元件用同一份数据
/// </summary>
public static class ComponentTablePromptFormatter
{
    public const string Placeholder = "{{COMPONENT_TABLE}}";

    /// <summary>模板含占位符则替换；不含则把表追加到末尾（兜底，避免 AI 完全看不到元件表）。</summary>
    public static string Apply(string template, ComponentRegistry registry)
    {
        var table = Build(registry);
        if (template.Contains(Placeholder, StringComparison.Ordinal))
            return template.Replace(Placeholder, table, StringComparison.Ordinal);

        return template + "\n\n# 元器件类型与端子表（程序自动生成，唯一权威）\n\n" + table;
    }

    public static string Build(ComponentRegistry registry)
    {
        var sb = new StringBuilder();
        sb.AppendLine("`type` 必须逐字取自下表的 type 列；`sourcePort` / `targetPort` 必须取自该 type 的端子列，严禁自造或简化。");
        sb.AppendLine("端子括号内是电气含义；`top/bottom/left/right` 是端子在符号上的位置，可据此决定上下游连接方向。");
        sb.AppendLine();

        var visible = registry.All
            .Where(s => !s.IsFreeform
                        && s.Ports.Count > 0
                        && !ComponentRegistry.AiHiddenTypes.Contains(s.Type))
            .ToList();

        // 内置元件：按分类
        foreach (var g in visible.Where(s => s.IsBuiltIn)
                                 .GroupBy(s => string.IsNullOrWhiteSpace(s.Category) ? "其他" : s.Category)
                                 .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.AppendLine($"### {Esc(g.Key)}");
            sb.AppendLine("| type | 说明 | 端子 |");
            sb.AppendLine("| :--- | :--- | :--- |");
            foreach (var s in g.OrderBy(s => s.Type, StringComparer.Ordinal))
                sb.AppendLine($"| `{s.Type}` | {Esc(s.Name)} | {FormatPorts(s)} |");
            sb.AppendLine();
        }

        // 自定义元件：多一列规格
        var custom = visible.Where(s => !s.IsBuiltIn).OrderBy(s => s.Type, StringComparer.Ordinal).ToList();
        if (custom.Count > 0)
        {
            sb.AppendLine("### 项目自定义元件（CAD 导入或手动创建，以此处声明为准）");
            sb.AppendLine("| type | 说明 | 端子 | 规格/属性 |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");
            foreach (var s in custom)
            {
                var attrs = s.Attributes.Count > 0
                    ? string.Join("; ", s.Attributes.Select(kv => $"{Esc(kv.Key)}={Esc(kv.Value)}"))
                    : "-";
                sb.AppendLine($"| `{s.Type}` | {Esc(s.Name)} | {FormatPorts(s)} | {attrs} |");
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatPorts(ComponentSpec s)
    {
        string One(PortSpec p) => string.IsNullOrWhiteSpace(p.Role)
            ? $"`{p.Id}`"
            : $"`{p.Id}`({Esc(p.Role)})";

        // 保持前端声明的端子顺序；按位置分组展示
        var groups = s.Ports
            .GroupBy(p => p.Group)
            .Select(g => string.IsNullOrEmpty(g.Key)
                ? string.Join(", ", g.Select(One))
                : $"{g.Key}: {string.Join(", ", g.Select(One))}");

        return string.Join("；", groups);
    }

    /// <summary>转义表格分隔符与换行，并限制长度（名称/属性可能来自 CAD 外部数据，防止破坏表格或注入指令）。</summary>
    private static string Esc(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "-";
        var t = text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Replace("`", "'").Trim();
        return t.Length > 60 ? t[..60] + "…" : t;
    }
}

public static class ComponentTemplateValidator
{
    private static readonly Regex IdPattern = new(@"^[A-Za-z][A-Za-z0-9_]{1,63}$", RegexOptions.Compiled);
    private static readonly Regex HexId = new(@"^[0-9a-fA-F]{32}$", RegexOptions.Compiled);
    private static readonly Regex ScriptLike = new(@"<\s*script|\bon\w+\s*=|javascript:", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly string[] Sides = { "top", "bottom", "left", "right" };

    /// <summary>就地修正模板，返回修正说明。</summary>
    public static List<string> Normalize(ComponentTemplate t, ISet<string> existingIds)
    {
        var notes = new List<string>();

        t.Name = (t.Name ?? "").Trim();
        t.Id = (t.Id ?? "").Trim();
        t.IsBuiltIn = false;                                   // AI 创建的一律是自定义元件
        if (string.IsNullOrWhiteSpace(t.Category)) t.Category = "自定义";
        if (t.TextScale <= 0)
        {
            t.TextScale = 1.0;
            notes.Add("TextScale 无效，已重置为 1.0");
        }

        // type 要被提示词原样引用：用可读标识，不用 32 位 GUID；冲突/非法时重新生成
        if (t.Id.Length == 0 || HexId.IsMatch(t.Id) || !IdPattern.IsMatch(t.Id) || existingIds.Contains(t.Id))
        {
            var old = t.Id;
            t.Id = MakeSlugId(t, existingIds);
            notes.Add($"元件 type 由「{old}」改为可读标识「{t.Id}」");
        }

        foreach (var p in t.Ports)
        {
            p.Id = (p.Id ?? "").Trim();
            var side = (p.Group ?? "").Trim().ToLowerInvariant();
            if (!Sides.Contains(side))
            {
                side = NearestSide(p, t.Width, t.Height);
                notes.Add($"端子「{p.Id}」位置无效，已按坐标推断为 {side}");
            }
            p.Group = side;
        }
        return notes;
    }

    public static (List<string> Errors, List<string> Warnings) Validate(ComponentTemplate t)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (t.Name.Length == 0) errors.Add("元件名称为空");
        if (t.Width <= 0 || t.Height <= 0) errors.Add($"元件尺寸无效（{t.Width:0.#}×{t.Height:0.#}）");

        if (string.IsNullOrWhiteSpace(t.SvgMarkup))
            errors.Add("缺少 SVG 图形（SvgMarkup 为空）");
        else if (ScriptLike.IsMatch(t.SvgMarkup))
            errors.Add("SVG 中含有脚本或事件属性，已拒绝入库");   // 图形会注入 WebView，不能信任外部/AI 内容

        if (t.Ports.Count == 0) warnings.Add("元件没有任何端子，将无法连线");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in t.Ports)
        {
            if (p.Id.Length == 0) { errors.Add("存在编号为空的端子"); continue; }
            if (!seen.Add(p.Id)) errors.Add($"端子编号「{p.Id}」重复");

            if (t.Width > 0 && t.Height > 0 &&
                (p.X < -1 || p.X > t.Width + 1 || p.Y < -1 || p.Y > t.Height + 1))
                warnings.Add($"端子「{p.Id}」坐标({p.X:0.#},{p.Y:0.#})超出元件范围 {t.Width:0.#}×{t.Height:0.#}");
        }
        return (errors, warnings);
    }

    public static string? GetAttr(ComponentTemplate t, params string[] keys)
    {
        foreach (var k in keys)
            if (t.Attributes.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v;
        return null;
    }

    private static string MakeSlugId(ComponentTemplate t, ISet<string> existing)
    {
        static string Ascii(string? s) => new((s ?? "").Where(c => c < 128 && char.IsLetterOrDigit(c)).ToArray());

        var core = Ascii(GetAttr(t, "型号", "MODEL", "Model", "model"));
        if (core.Length == 0) core = Ascii(t.Name);

        var baseId = "Custom_" + (core.Length > 0 ? core : "Part");
        if (baseId.Length > 40) baseId = baseId[..40];

        var id = baseId;
        for (int i = 2; existing.Contains(id); i++) id = $"{baseId}_{i}";
        return id;
    }

    private static string NearestSide(PortDef p, double w, double h)
        => new (string Side, double Dist)[]
           {
               ("top", Math.Abs(p.Y)),
               ("bottom", Math.Abs(h - p.Y)),
               ("left", Math.Abs(p.X)),
               ("right", Math.Abs(w - p.X))
           }.OrderBy(x => x.Dist).First().Side;
}