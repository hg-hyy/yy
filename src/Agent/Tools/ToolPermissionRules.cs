using Core.Services;
using Core.Helpers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>规则命中的效果。</summary>
public enum PermissionEffect
{
    /// <summary>没命中任何规则 ⇒ 弹窗（fail-closed，与改动前行为一致）。</summary>
    Ask,
    /// <summary>跳过弹窗直接放行（**不适用于不可逆档**）。</summary>
    Allow,
    /// <summary>直接拒绝，不弹窗。</summary>
    Deny,
}

/// <summary>一条权限规则。</summary>
public sealed class PermissionRule
{
    /// <summary>工具名，支持 <c>*</c> 通配（如 <c>run_*</c>）。大小写不敏感。</summary>
    [JsonPropertyName("action")] public string Action { get; set; } = "*";

    /// <summary>
    /// 资源串，支持 <c>*</c> 通配。资源从参数里按工具类型抽取（路径 / URL / 命令文本…），
    /// 抽取不到时退化为整份参数 JSON。
    /// </summary>
    [JsonPropertyName("resource")] public string Resource { get; set; } = "*";

    /// <summary><c>allow</c> / <c>ask</c> / <c>deny</c>。非法值按 <c>ask</c> 处理并告警。</summary>
    [JsonPropertyName("effect")] public string Effect { get; set; } = "ask";

    /// <summary>人话备注，只用于日志与审批弹窗（"为什么会有这条规则"）。</summary>
    [JsonPropertyName("note")] public string? Note { get; set; }
}

/// <summary>规则文件根。</summary>
public sealed class PermissionRuleSet
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("rules")] public List<PermissionRule> Rules { get; set; } = [];
}

/// <summary>判定结果。</summary>
/// <param name="Effect">最终效果。</param>
/// <param name="Resource">实际参与匹配的资源串（日志里要能看出"匹配的是什么"）。</param>
/// <param name="Matched">命中的规则；null = 没命中任何规则。</param>
/// <param name="IgnoredAllow">命中了 allow 但因档位太高被忽略（不可逆档）。</param>
public readonly record struct PermissionMatch(
    PermissionEffect Effect, string Resource, PermissionRule? Matched, bool IgnoredAllow)
{
    public string Describe()
    {
        if (Matched is null) return $"无规则命中（默认 ask），resource=\"{Clip(Resource)}\"";

        var note = string.IsNullOrWhiteSpace(Matched.Note) ? "" : $"（{Matched.Note}）";
        var ignored = IgnoredAllow ? "，但该调用属不可逆档，allow 被忽略" : "";
        return $"规则 {Matched.Action} / {Matched.Resource} → {Effect.ToString().ToLowerInvariant()}{note}{ignored}";
    }

    private static string Clip(string s) => s.Length <= 120 ? s : s[..120] + "…";
}

/// <summary>
/// 资源级授权规则表（2026-12-04，P1-10）。
///
/// <para><b>它补的是什么</b>：本仓的授权粒度一直是**工具级三档**
/// （<c>Regular</c> / <c>Explicit</c> / <c>Prohibited</c>）。这解释了"要不要问"，
/// 解释不了"问什么"—— 用户想说的是「<c>D:\build</c> 下面随便跑，<c>C:\Windows</c> 一律别碰」，
/// 而三档只能表达「run_shell 都要问」。结果就是弹窗疲劳：点到第十次已经不看内容了，
/// 三档退化成两档（这条在 <c>DecideByPolicyAsync</c> 的注释里已经写过一次）。</para>
///
/// <para><b>匹配语义（照搬 opencode 的规则引擎，因为它最容易映射到审批弹窗）</b>：</para>
/// <list type="bullet">
/// <item><b>last-match-wins</b>：按列表顺序，后面的覆盖前面的。这样"先宽后窄"可以写成
///   「全部 ask」+「build 目录 allow」，不用理解优先级权重。</item>
/// <item><b>无命中 = ask</b>（fail-closed）。规则表只用来**收窄或放宽已知场景**，
///   漏配的永远是"问一下"，不是"放行"。</item>
/// <item><b>通配只支持 <c>*</c></b>（匹配任意字符，含路径分隔符）。不做 <c>**</c> 两级语义：
///   这里的资源串是"命令 / 路径 / URL"的混合体，多一级通配只会让规则难读。</item>
/// </list>
///
/// <para><b>两条不能越过的边界</b>：</para>
/// <list type="number">
/// <item><b>红线（<c>Prohibited</c>）不看规则表</b>。它在调用方更早的位置就拒绝了 ——
///   规则表连"能不能讨论"的资格都没有。</item>
/// <item><b><c>allow</c> 对不可逆档（<c>Explicit</c>）无效</b>。与「不可逆不吃 Auto」同一条铁律：
///   规则是配置，不是授权；"删掉一个 SOS 版本"和"读个文件"不该因为一条通配就同等待遇。
///   <c>deny</c> 对任何档位都有效（收窄永远安全）。</item>
/// </list>
///
/// <para><b>失败行为</b>：文件不存在 = 空规则表（全部 ask，与改动前完全一致）；
/// 解析失败 = 空规则表 + 告警一条。**绝不因为规则文件坏了就放行**。</para>
/// </summary>
public static class ToolPermissionRules
{
    private const string FileName = "agent-permissions.json";

    private static readonly object Gate = new();
    private static PermissionRuleSet _cached = new();
    private static DateTime _stamp = DateTime.MinValue;
    private static string? _lastError;

    /// <summary>最近一次解析错误（供门禁/诊断查询）；null = 正常。</summary>
    public static string? LastError { get { lock (Gate) return _lastError; } }

    /// <summary>规则文件路径（诊断用）。</summary>
    public static string FilePath => Core.Helpers.AppLogFiles.PathOf(FileName);

    /// <summary>当前生效的规则（按 mtime 缓存）。</summary>
    public static IReadOnlyList<PermissionRule> Current
    {
        get
        {
            lock (Gate) { EnsureLoaded(); return _cached.Rules; }
        }
    }

    /// <summary>强制重读（测试与"改完立刻生效"用）。</summary>
    public static void Reload()
    {
        lock (Gate) { _stamp = DateTime.MinValue; _cached = new PermissionRuleSet(); _lastError = null; }
    }

    /// <summary>
    /// 判定一次调用。
    /// </summary>
    /// <param name="toolName">工具名。</param>
    /// <param name="argumentsJson">调用参数（用于抽资源串）。</param>
    /// <param name="isIrreversible">该调用是否属不可逆档（<c>Explicit</c>）。true 时 allow 会被忽略。</param>
    public static PermissionMatch Evaluate(string? toolName, string? argumentsJson, bool isIrreversible = false)
    {
        var resource = ExtractResource(toolName, argumentsJson);

        List<PermissionRule> rules;
        lock (Gate) { EnsureLoaded(); rules = _cached.Rules; }

        PermissionRule? matched = null;
        var effect = PermissionEffect.Ask;

        foreach (var rule in rules)
        {
            if (!GlobMatch(rule.Action, toolName ?? "")) continue;
            if (!GlobMatch(rule.Resource, resource)) continue;

            // last-match-wins：不 break，后面的继续覆盖
            matched = rule;
            effect = ParseEffect(rule.Effect);
        }

        if (matched is null) return new PermissionMatch(PermissionEffect.Ask, resource, null, false);

        if (effect == PermissionEffect.Allow && isIrreversible)
            return new PermissionMatch(PermissionEffect.Ask, resource, matched, IgnoredAllow: true);

        return new PermissionMatch(effect, resource, matched, false);
    }

    /// <summary>
    /// 从参数里抽"资源串"（匹配与日志都用它）。
    ///
    /// <para><b>为什么按工具类型抽而不是取整份 JSON</b>：整份 JSON 里混着 <c>encoding</c>、
    /// <c>timeout</c> 这类与授权无关的字段，一条 <c>*</c> 规则会连它们一起匹配；
    /// 而且日志里贴一整份参数，用户看不出"到底匹配的是哪个路径"。</para>
    ///
    /// <para>抽不到就退化为整份 JSON —— 宁可让规则难写，也不要让"没抽到"变成"放行"。</para>
    /// </summary>
    public static string ExtractResource(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return "";

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Clip(argumentsJson);

            // 顺序即优先级：命令类先看 command，文件类先看 path —— 一个调用里同时有
            // path 与 content 时（write_file），要匹配的是 path，不是正文。
            foreach (var key in ResourceKeys)
            {
                if (!doc.RootElement.TryGetProperty(key, out var value)) continue;

                var text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Array => string.Join(' ', value.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString())),
                    JsonValueKind.Number => value.ToString(),
                    _ => null,
                };

                if (!string.IsNullOrWhiteSpace(text)) return Clip(text!);
            }
        }
        catch
        {
            // 参数不是合法 JSON（少见：框架序列化过来的通常是）—— 退化为原文
        }

        return Clip(argumentsJson);
    }

    private static readonly string[] ResourceKeys =
    [
        "command", "cmd", "script", "url", "path", "file", "filePath", "target",
        "pattern", "host", "remotePath", "directory", "dir",
    ];

    private static string Clip(string s) => s.Length <= 500 ? s : s[..500];

    // ── 通配匹配 ──────────────────────────────────────────────────────

    private static readonly ConcurrentDictionary<string, Regex> GlobCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 单级通配：<c>*</c> 匹配任意字符（含路径分隔符），其余按字面量。
    /// 空模式只匹配空串 —— "没写"不该等于"全部"。
    /// </summary>
    public static bool GlobMatch(string? pattern, string text)
    {
        if (string.IsNullOrEmpty(pattern)) return text.Length == 0;
        if (pattern == "*") return true;

        var regex = GlobCache.GetOrAdd(pattern, p =>
        {
            var sb = new System.Text.StringBuilder("^");
            foreach (var ch in p)
            {
                if (ch == '*') sb.Append(".*");
                else sb.Append(Regex.Escape(ch.ToString()));
            }
            sb.Append('$');
            return new Regex(sb.ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        });

        try { return regex.IsMatch(text); }
        catch { return false; }
    }

    private static PermissionEffect ParseEffect(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "allow" => PermissionEffect.Allow,
        "deny" => PermissionEffect.Deny,
        // 含非法值：一律 ask。规则写错时"多问一次"是可接受的，"多放一次"不是。
        _ => PermissionEffect.Ask,
    };

    // ── 加载 ──────────────────────────────────────────────────────────

    private static void EnsureLoaded()
    {
        var path = FilePath;
        if (!File.Exists(path))
        {
            if (_stamp != DateTime.MinValue)
            {
                _cached = new PermissionRuleSet();
                _stamp = DateTime.MinValue;
                _lastError = null;
            }
            return;
        }

        var mtime = File.GetLastWriteTimeUtc(path);
        if (mtime == _stamp) return;

        try
        {
            var text = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<PermissionRuleSet>(text, JsonOpts) ?? new PermissionRuleSet();

            var problems = new List<string>();
            foreach (var rule in parsed.Rules)
            {
                var effect = (rule.Effect ?? "").Trim().ToLowerInvariant();
                if (effect is not ("allow" or "ask" or "deny"))
                    problems.Add($"effect=\"{rule.Effect}\" 非法（按 ask 处理）");

                if (string.IsNullOrWhiteSpace(rule.Action))
                    problems.Add("action 为空（按 * 处理）");
            }

            _cached = parsed;
            _stamp = mtime;
            _lastError = problems.Count == 0 ? null : string.Join("; ", problems);

            if (_lastError is not null)
            {
                try
                {
                    Core.Services.LogService.Instance.AddLog("PermissionRules",
                        $"{FileName} 有 {problems.Count} 处问题：{_lastError}", "warn");
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            // 解析失败 = 空规则表（全部 ask）。**绝不因为文件坏了就放行**。
            _cached = new PermissionRuleSet();
            _stamp = mtime;
            _lastError = ex.Message;

            try
            {
                Core.Services.LogService.Instance.AddLog("PermissionRules",
                    $"{FileName} 解析失败，已按「无规则」运行（全部弹窗）：{ex.Message}", "warn");
            }
            catch { }
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
