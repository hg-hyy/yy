using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MEAI = Microsoft.Extensions.AI;

namespace Agent.Middlewares;

/// <summary>
/// 外发内容脱敏（2026-11-05 初版；2026-11-10 扩展）。
///
/// <para><b>解决什么</b>：测试人员会把真实手机号、身份证、邮箱、银行卡，以及<b>内网 IP、账号密码、
/// URL、内网域名、密钥</b>粘进对话或需求文档，这些内容随请求发到云端模型。</para>
///
/// <para><b>2026-11-10 扩展背景</b>：GLM 内容审核把网络信息/口令判为「敏感信息」直接拒答
/// （日志实证：「当前输入涉及敏感信息，让我们换个话题，看看有什么新的内容可以讨论。」，
/// 出现于 AgentMiddlewares.cs 的输出记录）。只脱手机号/邮箱不够，IP 和 admin/admin 这类才是触发点。</para>
///
/// <para><b>带序号占位 + 还原</b>：占位符形如 <c>[IP_1]</c>，同时记录「占位符 → 原文」映射；
/// 生成类任务的回答里占位符会被还原成真实 IP/账号（否则测试方案里的 IP 全是占位符，没法用）。
/// 流式路径（无映射）保持只脱敏不还原——聊天回答里出现占位符是可接受的隐私折中。</para>
///
/// <para><b>只脱敏高置信度格式</b>：不脱人名——"张伟"这类词被替换会让整段话失去意义。</para>
/// </summary>
public static class PiiRedactor
{
    /// <summary>是否启用（由 AgentFactory 按配置设置；默认关，避免未配置时静默改写内容）。</summary>
    public static bool Enabled { get; set; }

    /// <summary>累计脱敏次数（诊断用，只计数不记录内容）。</summary>
    public static long RedactedCount { get; private set; }

    /// <summary>规则：Name 用于占位符前缀与还原映射；Validate 为空表示命中即脱敏。</summary>
    private sealed record Rule(string Name, Regex Pattern, Func<string, bool>? Validate = null);

    private static readonly Rule[] Rules =
    [
        // 手机号：11 位，1 开头，第二位 3-9
        new("手机号", new Regex(@"(?<!\d)1[3-9]\d{9}(?!\d)", RegexOptions.Compiled)),

        // 身份证：18 位（末位可能是 X）
        new("身份证", new Regex(@"(?<![0-9A-Za-z])\d{6}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx](?![0-9A-Za-z])", RegexOptions.Compiled)),

        // 邮箱
        new("邮箱", new Regex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+", RegexOptions.Compiled)),

        // 银行卡：16-19 位连续数字 + Luhn 校验（避免把订单号/流水号当卡号）
        new("银行卡", new Regex(@"(?<!\d)\d{16,19}(?!\d)", RegexOptions.Compiled), IsLuhnValid),

        // ── 2026-11-10：GLM 审核实际拦截的那几类 ──────────────────────────
        // IPv4（可带端口），每段 0-255；版本号风格（999.1.1.1）会被校验拦下
        new("IP", new Regex(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?(?![\d.])", RegexOptions.Compiled), IsValidIPv4),

        // URL（含内网服务地址，如 http://192.168.3.40:5008/sse）
        new("URL", new Regex(@"https?://[^\s""'）)】\]]+", RegexOptions.Compiled)),

        // 账号/密码键值对：保留键名，值脱敏（密码：123456 → 密码：[账号口令_1]；还原只回填值）
        new("账号口令", new Regex(@"(?i)(账号|用户名|密码|口令|username|password|passwd|pwd)(\s*[:：=]\s*)(\S+)", RegexOptions.Compiled)),

        // 内网域名（*.local / *.internal / *.corp / *.lan / *.intra）
        new("内网域名", new Regex(@"(?i)\b(?:[a-z0-9][a-z0-9-]*\.)+(?:local|internal|corp|intra|lan)\b", RegexOptions.Compiled)),

        // 长 hex 串（MD5/SHA/ApiKey 常见形态，32 位以上）
        new("密钥", new Regex(@"(?<![0-9a-fA-F])[0-9a-fA-F]{32,}(?![0-9a-fA-F])", RegexOptions.Compiled)),
    ];

    /// <summary>IPv4 段校验（<c>999.1.1.1</c> 这种版本号风格不是 IP）。</summary>
    private static bool IsValidIPv4(string value)
    {
        var host = value.Split(':')[0];
        var parts = host.Split('.');
        if (parts.Length != 4) return false;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out var n) || n < 0 || n > 255) return false;
        }
        return true;
    }

    /// <summary>银行卡 Luhn 校验（订单号、流水号通常不满足，能有效避免误伤）。</summary>
    private static bool IsLuhnValid(string digits)
    {
        if (digits.Length < 12) return false;

        var sum = 0;
        var alt = false;

        for (var i = digits.Length - 1; i >= 0; i--)
        {
            if (!char.IsDigit(digits[i])) return false;

            var n = digits[i] - '0';
            if (alt)
            {
                n *= 2;
                if (n > 9) n -= 9;
            }

            sum += n;
            alt = !alt;
        }

        return sum % 10 == 0;
    }

    /// <summary>
    /// 批次内的占位符序号计数器。
    ///
    /// <para>★★★ 2026-11-15（P1）：旧实现把 <c>seq</c> 写在 <see cref="RedactCore"/> 的局部变量里，
    /// 每条消息调用一次就重置为 0；而 <c>map</c> 是**整批共享**的 ⇒ 第 1 条消息生成 <c>[IP_1]→192.168.1.10</c>，
    /// 第 2 条消息又生成 <c>[IP_1]→10.0.0.5</c>，后者把前者**覆盖掉**。
    /// 还原时所有 <c>[IP_1]</c> 都被填成 10.0.0.5 —— 生成类方案里的 IP 张冠李戴。</para>
    ///
    /// <para>提成引用类型（而不是 <c>ref int</c>）是因为 <see cref="Regex.Replace(string, MatchEvaluator)"/>
    /// 的 lambda 不能捕获 <c>ref</c> 参数（CS1628）。</para>
    /// </summary>
    private sealed class RedactCounter { public int Seq; }

    /// <summary>对一段文本脱敏（不记录映射，流式路径用）；没有命中就原样返回。</summary>
    public static string Redact(string? text)
    {
        if (!Enabled || string.IsNullOrEmpty(text)) return text ?? "";

        var (result, hits) = RedactCore(text, map: null, new RedactCounter());
        if (hits > 0) RedactedCount += hits;
        return result;
    }

    /// <summary>脱敏并返回「占位符 → 原文」映射，供非流式回答还原。</summary>
    public static (string Text, Dictionary<string, string> Map) RedactWithMap(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Enabled || string.IsNullOrEmpty(text)) return (text ?? "", map);

        var (result, hits) = RedactCore(text, map, new RedactCounter());
        if (hits > 0) RedactedCount += hits;
        return (result, map);
    }

    private static (string Text, int Hits) RedactCore(string text, Dictionary<string, string>? map, RedactCounter counter)
    {
        var result = text;
        var hits = 0;

        foreach (var rule in Rules)
        {
            result = rule.Pattern.Replace(result, m =>
            {
                // 有校验器且不通过：保留原文（宁可不脱，也不要误伤订单号这类长编号）
                if (rule.Validate != null && !rule.Validate(m.Value)) return m.Value;

                // ★ 序号在**批次**内单调递增，不按消息重置（见 RedactCounter）
                counter.Seq++;
                var placeholder = $"[{rule.Name}_{counter.Seq}]";
                hits++;

                // 账号口令：保留「键：」前缀，只把值换成占位符；还原时只回填值
                if (rule.Name == "账号口令" && m.Groups.Count >= 4)
                {
                    map?[placeholder] = m.Groups[3].Value;
                    return $"{m.Groups[1].Value}{m.Groups[2].Value}{placeholder}";
                }

                map?[placeholder] = m.Value;
                return placeholder;
            });
        }

        return (result, hits);
    }

    /// <summary>
    /// 对消息列表脱敏（无映射，流式路径用）：只重建"文本确实变了"的消息，其余原样返回。
    /// 保留 Role / AuthorName / MessageId —— 只丢 AdditionalProperties（命中才发生，影响面小）。
    /// </summary>
    public static IEnumerable<MEAI.ChatMessage> RedactMessages(IEnumerable<MEAI.ChatMessage> messages)
    {
        if (!Enabled) return messages;
        return RedactMessagesCore(messages, map: null).Messages;
    }

    /// <summary>对消息列表脱敏并返回映射（非流式路径用，配合 <see cref="RestoreResponse"/>）。</summary>
    public static (List<MEAI.ChatMessage> Messages, Dictionary<string, string> Map) RedactMessagesWithMap(
        IEnumerable<MEAI.ChatMessage> messages)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Enabled) return (messages.ToList(), map);
        return RedactMessagesCore(messages, map);
    }

    private static (List<MEAI.ChatMessage> Messages, Dictionary<string, string> Map) RedactMessagesCore(
        IEnumerable<MEAI.ChatMessage> messages, Dictionary<string, string>? map)
    {
        var list = new List<MEAI.ChatMessage>();
        var sharedMap = map ?? new Dictionary<string, string>(StringComparer.Ordinal);

        // ★ 计数器建在**批次**作用域（不是每条消息）——否则占位符跨消息串号，见 RedactCounter 的说明。
        var counter = new RedactCounter();
        var totalHits = 0;

        foreach (var message in messages)
        {
            var changed = false;
            var contents = new List<MEAI.AIContent>(message.Contents.Count);

            foreach (var content in message.Contents)
            {
                if (content is MEAI.TextContent text)
                {
                    var (redactedText, hits) = RedactCore(text.Text, sharedMap, counter);
                    totalHits += hits;
                    if (redactedText != text.Text)
                    {
                        changed = true;
                        contents.Add(new MEAI.TextContent(redactedText));
                        continue;
                    }
                }

                contents.Add(content);
            }

            if (!changed)
            {
                list.Add(message);
                continue;
            }

            list.Add(new MEAI.ChatMessage(message.Role, contents)
            {
                AuthorName = message.AuthorName,
                MessageId = message.MessageId,
            });
        }

        if (map is null)
        {
            // 流式路径不还原，但占位符仍要计数。用累计命中数而不是 map.Count：
            // 旧实现用 map.Count，遇到「同一条规则命中两次」时靠字典计数会漏（key 相同即覆盖）。
            RedactedCount += totalHits;
        }

        return (list, sharedMap);
    }

    /// <summary>把文本里的占位符还原成原文（长占位符优先，避免 [IP_1] 吃掉 [IP_10] 的前缀）。</summary>
    public static string Restore(string? text, IReadOnlyDictionary<string, string>? map)
    {
        if (string.IsNullOrEmpty(text) || map is null || map.Count == 0) return text ?? "";

        var result = text;
        foreach (var pair in map.OrderByDescending(p => p.Key.Length))
        {
            result = result.Replace(pair.Key, pair.Value);
        }
        return result;
    }

    /// <summary>还原非流式回答里的占位符（生成类任务需要真实 IP/账号回填）。</summary>
    public static MEAI.ChatResponse RestoreResponse(
        MEAI.ChatResponse response, IReadOnlyDictionary<string, string>? map)
    {
        if (map is null || map.Count == 0) return response;

        foreach (var message in response.Messages)
        {
            foreach (var content in message.Contents)
            {
                if (content is MEAI.TextContent text && text.Text is { Length: > 0 } raw)
                {
                    var restored = Restore(raw, map);
                    if (restored != raw) text.Text = restored;
                }
            }
        }
        return response;
    }
}
