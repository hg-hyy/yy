using Core.Services;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Diagnostics;

/// <summary>诊断包选项（默认值面向"用户点一下就能发给支持人员"）。</summary>
public sealed record DiagnosticsOptions
{
    /// <summary>每个日志文件最多取尾部多少行（日志是排障主体，但不是全量）。</summary>
    public int MaxLogLinesPerFile { get; init; } = 2_000;

    /// <summary>包内日志总字节上限：超过就停止追加，宁可少带也不能生成几百 MB 的包。</summary>
    public long MaxTotalLogBytes { get; init; } = 8L * 1024 * 1024;

    /// <summary>最多带多少个日志文件（按最后写入时间倒序挑最近的）。</summary>
    public int MaxLogFiles { get; init; } = 40;
}

/// <summary>打包结果：成功与否、包路径、带入了什么、**明确排除了什么**。</summary>
public sealed record DiagnosticsResult(
    bool Ok,
    string? ZipPath,
    string Message,
    IReadOnlyList<string> Included,
    IReadOnlyList<string> Excluded);

/// <summary>
/// 统一"诊断包"出口（2026-11-29，借鉴 scribe 的 DiagnosticsBundle）。
///
/// <para><b>为什么需要</b>：现在排障要么让用户把整个数据根压缩发过来（里面有 <c>chat_history.db</c>
/// ——那是**用户的全部聊天正文**，还有 <c>identity.json</c> 这类凭据），要么只截图日志窗口。
/// 前者是隐私事故，后者信息不足。中间那条线是"只带排障必需、且已脱敏"的包。</para>
///
/// <para><b>★★★ 三条硬规则</b>：</para>
/// <para>1. <b>数据库与正文一律不进包</b>：<c>*.db</c>（chat_history / quota / rag）、
/// <c>*.messages.jsonl</c>（消息正文）只**计数**不复制内容。清单里逐项写明原因——
/// 否则下一个人又会"顺手加一个 db 进去"。</para>
/// <para>2. <b>脱敏必须无条件生效</b>：不能复用 <c>PiiRedactor</c>（它在 Agent 程序集，
/// 且默认关、还带"为还原而保留映射"的语义）。诊断包一旦漏打码就是永久泄露，所以这里
/// 自带一套<b>始终启用</b>的规则，且不做任何可还原的映射。</para>
/// <para>3. <b>凭据优先于一切</b>：键名命中 apiKey/secret/token/password 的值、Bearer 头、
/// <c>sk-</c> 形态、长 hex 串，全部替换成固定标记。<b>不保留长度、不保留前后缀</b>——
/// 那点信息对排障没用，对撞库有用。</para>
///
/// <para><b>有意保留的</b>：IP、URL、主机名、内网域名<b>不打码</b>。排障第一个问题永远是
/// "连的是哪个地址、通不通"，把这些打成 <c>[URL]</c> 等于把诊断包变成废纸。这一点在
/// 清单里明写，让发出包的人知道里面有什么。</para>
/// </summary>
public static class DiagnosticsBundle
{
    /// <summary>包内时间戳格式（文件名里用，避免冒号在 Windows 上非法）。</summary>
    private const string StampFormat = "yyyyMMdd-HHmmss";

    /// <summary>
    /// 生成诊断包。<paramref name="outputPath"/> 为空时写到数据根下
    /// <c>diagnostics/teststudio-diag-&lt;时间戳&gt;.zip</c>。
    /// </summary>
    public static DiagnosticsResult Create(string? outputPath = null, DiagnosticsOptions? options = null)
    {
        var opt = options ?? new DiagnosticsOptions();
        var included = new List<string>();
        var excluded = new List<string>();

        try
        {
            var root = Core.Services.DataRoot.Resolve();
            var zipPath = string.IsNullOrWhiteSpace(outputPath)
                ? Path.Combine(root, "diagnostics", $"teststudio-diag-{DateTime.Now.ToString(StampFormat)}.zip")
                : Path.GetFullPath(outputPath);

            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);

            // 写到临时文件再换名：中途失败不会留下一个"看起来正常"的半截 zip
            var temp = zipPath + ".tmp";
            if (File.Exists(temp)) File.Delete(temp);

            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                WriteText(zip, "env.json", BuildEnvironment(root));
                WriteText(zip, "config.scrubbed.json", BuildConfigSummary(root, included, excluded));
                WriteText(zip, "sessions.summary.json", BuildSessionSummary(root, included, excluded));
                WriteLogs(zip, root, opt, included, excluded);

                // ★ 清单必须**最后**写：上面每一步都会往 included/excluded 里追加，
                //   先写的那份会缺条目（"清单与内容不一致"比没有清单更误导）。
                //   也不要用"先写再删了重写"——ZipArchiveMode.Create 下不允许访问已有条目。
                WriteText(zip, "manifest.json", BuildManifest(root, opt, included, excluded));
            }

            File.Move(temp, zipPath, overwrite: true);

            var bytes = new FileInfo(zipPath).Length;
            return new DiagnosticsResult(true, zipPath,
                $"已生成诊断包（{bytes / 1024.0:F0} KB，{included.Count} 项；{excluded.Count} 类内容已排除）",
                included, excluded);
        }
        catch (Exception ex)
        {
            return new DiagnosticsResult(false, null, "生成诊断包失败：" + ex.Message, included, excluded);
        }
    }

    // ── 各部分构造 ────────────────────────────────────────────────────────

    private static string BuildManifest(string root, DiagnosticsOptions opt,
        List<string> included, List<string> excluded)
    {
        var manifest = new
        {
            generated_at = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            generator = "TestStudio DiagnosticsBundle",
            version = typeof(DiagnosticsBundle).Assembly.GetName().Version?.ToString() ?? "unknown",
            data_root_label = "<data-root>",
            data_root_hash8 = ShortHash(root),
            options = new
            {
                max_log_lines_per_file = opt.MaxLogLinesPerFile,
                max_total_log_bytes = opt.MaxTotalLogBytes,
                max_log_files = opt.MaxLogFiles,
            },
            // 发出包的人有权知道"里面到底有什么、没有什么"
            redaction = new
            {
                applied = "always",
                rules = new[]
                {
                    "键名命中 apiKey/secret/token/password/credential/privateKey 的值 → ***",
                    "Authorization: Bearer/Basic 令牌 → ***",
                    "sk- 形态的密钥 → ***",
                    "32 位以上连续 hex（可能是密钥/摘要） → [hex]",
                    "手机号 / 身份证 / 邮箱 / 银行卡(Luhn 校验) → [PII]",
                },
                intentionally_kept = new[]
                {
                    "IP 地址、URL、主机名、内网域名 —— 排障首要信息，打码会让包失去价值",
                },
            },
            included = included.ToArray(),
            excluded = excluded.ToArray(),
        };

        return JsonSerializer.Serialize(manifest, PrettyJson);
    }

    private static string BuildEnvironment(string root)
    {
        var env = new
        {
            os = RuntimeInformation.OSDescription,
            os_arch = RuntimeInformation.OSArchitecture.ToString(),
            process_arch = RuntimeInformation.ProcessArchitecture.ToString(),
            framework = RuntimeInformation.FrameworkDescription,
            clr = Environment.Version.ToString(),
            cpu_cores = Environment.ProcessorCount,
            process_64bit = Environment.Is64BitProcess,
            timezone = TimeZoneInfo.Local.Id,
            utc_offset_hours = TimeZoneInfo.Local.BaseUtcOffset.TotalHours,
            machine_name_hash8 = ShortHash(Environment.MachineName),
            user_name_hash8 = ShortHash(Environment.UserName),
            working_set_mb = Environment.WorkingSet / (1024 * 1024),
            data_root_exists = Directory.Exists(root),
        };

        return JsonSerializer.Serialize(env, PrettyJson);
    }

    /// <summary>
    /// 配置摘要：**不解析结构**，直接对原文做键值级打码后输出。
    ///
    /// <para>为什么不按字段白名单挑：配置模型会持续加字段，白名单一定会漏（新加的
    /// <c>XxxApiKey</c> 忘了进白名单就是明文外泄）。反过来做——"除了已知安全键，
    /// 敏感键名一律打码"——漏的概率是"新字段用了没人认识的名字"，比漏白名单低得多。</para>
    /// </summary>
    private static string BuildConfigSummary(string root, List<string> included, List<string> excluded)
    {
        var path = Path.Combine(root, "Config.json");
        if (!File.Exists(path))
        {
            excluded.Add("Config.json：不存在（首次运行或用了 --config 指定别处）");
            return "{\"note\":\"Config.json 不存在\"}";
        }

        try
        {
            var text = File.ReadAllText(path);
            if (text.Length > 512 * 1024)
            {
                // 超大配置多半是模板/词表塞进去了，截断后打码仍可用
                text = text[..(512 * 1024)];
                included.Add("Config.json：超过 512KB，仅取前 512KB");
            }
            else
            {
                included.Add("Config.json：已逐键打码");
            }

            return DiagnosticScrub.Scrub(text);
        }
        catch (Exception ex)
        {
            excluded.Add($"Config.json：读取失败（{ex.Message}）");
            return "{\"note\":\"读取失败\"}";
        }
    }

    /// <summary>
    /// 会话摘要：只统计，不复制。
    ///
    /// <para><c>&lt;sid&gt;.messages.jsonl</c> 是**用户与模型的完整对话正文**，
    /// <c>chat_history.db</c> 是同一份内容的库形态——两者进包就是隐私事故。
    /// 但"有几个会话、每个多少轮、多少条工具调用"对排障有用，所以计数带走。</para>
    /// </summary>
    private static string BuildSessionSummary(string root, List<string> included, List<string> excluded)
    {
        // ★ 用 AgentSessionLog 的真源定位，不要自己拼 "sessions"：
        //   实际位置是 `<数据根>/logs/sessions`（与崩溃日志同域），
        //   早先按 `<数据根>/sessions` 拼会导致**诊断包里永远没有会话统计**（静默为空）。
        var sessionsDir = Core.Services.AgentSessionLog.DirectoryOf();
        var summary = new List<object>();
        long totalEventBytes = 0, totalMessageBytes = 0;
        int messageFiles = 0;

        if (Directory.Exists(sessionsDir))
        {
            foreach (var eventFile in Directory.EnumerateFiles(sessionsDir, "*.jsonl"))
            {
                var name = Path.GetFileName(eventFile);
                // 消息正文文件单独统计，绝不读内容
                if (name.EndsWith(".messages.jsonl", StringComparison.OrdinalIgnoreCase))
                {
                    messageFiles++;
                    totalMessageBytes += SafeLength(eventFile);
                    continue;
                }

                try
                {
                    var info = new FileInfo(eventFile);
                    totalEventBytes += info.Length;

                    // 事件日志只记形状：行数、起止时间
                    var lines = 0;
                    var first = (string?)null;
                    var last = (string?)null;
                    foreach (var line in File.ReadLines(eventFile))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        lines++;
                        if (lines == 1) first = line;
                        last = line;
                    }

                    summary.Add(new
                    {
                        session = DiagnosticScrub.Scrub(name),
                        event_lines = lines,
                        bytes = info.Length,
                        last_write = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        // 时间范围靠记录里的 at 字段粗估，不解析正文
                        first_at = DiagnosticScrub.ExtractAt(first),
                        last_at = DiagnosticScrub.ExtractAt(last),
                    });
                }
                catch (Exception ex)
                {
                    summary.Add(new { session = DiagnosticScrub.Scrub(name), error = ex.Message });
                }
            }
        }

        included.Add($"sessions/：{summary.Count} 个会话的事件条数统计（未含正文）");
        excluded.Add($"sessions/*.messages.jsonl：{messageFiles} 个文件 / {totalMessageBytes / 1024} KB —— 对话正文，仅计数");
        excluded.Add("*.db（chat_history/quota/rag）：数据库内容，一律不进包");

        var payload = new
        {
            session_count = summary.Count,
            event_bytes_total = totalEventBytes,
            message_files = messageFiles,
            message_bytes_total = totalMessageBytes,
            sessions = summary,
        };

        return JsonSerializer.Serialize(payload, PrettyJson);
    }

    private static void WriteLogs(ZipArchive zip, string root, DiagnosticsOptions opt,
        List<string> included, List<string> excluded)
    {
        var logsDir = Path.Combine(root, "logs");
        if (!Directory.Exists(logsDir))
        {
            excluded.Add("logs/：目录不存在");
            return;
        }

        // 只取顶层日志与配置小文件；archive 子目录按时间新→旧补足
        var candidates = new List<FileInfo>();
        foreach (var pattern in new[] { "*.log", "*.txt", "*.json" })
        {
            try { candidates.AddRange(new DirectoryInfo(logsDir).EnumerateFiles(pattern)); }
            catch { /* 权限/占用：跳过这一类 */ }
        }

        var ordered = candidates
            .Where(f => !f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(opt.MaxLogFiles)
            .ToList();

        long totalBytes = 0;
        var skipped = 0;

        foreach (var file in ordered)
        {
            if (totalBytes >= opt.MaxTotalLogBytes)
            {
                skipped++;
                continue;
            }

            try
            {
                // 尾部 N 行：日志的价值在"刚发生了什么"，开头几十万行是历史噪音
                var tail = new Queue<string>(opt.MaxLogLinesPerFile);
                var total = 0;
                foreach (var line in File.ReadLines(file.FullName))
                {
                    total++;
                    if (tail.Count == opt.MaxLogLinesPerFile) tail.Dequeue();
                    tail.Enqueue(line);
                }

                var sb = new StringBuilder();
                foreach (var line in tail) sb.AppendLine(DiagnosticScrub.Scrub(line));

                var content = sb.ToString();
                totalBytes += Encoding.UTF8.GetByteCount(content);

                var entryName = "logs/" + DiagnosticScrub.Scrub(file.Name);
                WriteText(zip, entryName, content);
                included.Add($"logs/{file.Name}：{tail.Count}/{total} 行（已脱敏）");
            }
            catch (Exception ex)
            {
                excluded.Add($"logs/{file.Name}：读取失败（{ex.Message}）");
            }
        }

        if (skipped > 0)
            excluded.Add($"logs/：{skipped} 个文件因超出总字节上限（{opt.MaxTotalLogBytes / 1024 / 1024} MB）未包含");

        excluded.Add("logs/archive/**：历史归档按需单独索取（避免包体积失控）");
    }

    // ── zip 小工具 ────────────────────────────────────────────────────────

    private static void WriteText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    /// <summary>
    /// 重写同名条目。<b>只在 <see cref="ZipArchiveMode.Update"/> 下可用</b>——
    /// <see cref="ZipArchiveMode.Create"/> 里 <c>GetEntry</c> 会抛
    /// "Cannot access entries in Create mode"（2026-11-29 踩过）。
    /// 打包流程已改为"清单最后写"，这里保留给将来需要更新的场景。
    /// </summary>
    internal static void ReplaceText(ZipArchive zip, string entryName, string content)
    {
        if (zip.Mode != ZipArchiveMode.Update) return;

        var existing = zip.GetEntry(entryName);
        existing?.Delete();
        WriteText(zip, entryName, content);
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    /// <summary>路径/主机名/用户名只留 8 位摘要：排障时能判断"是不是同一台"，又不用暴露原值。</summary>
    internal static string ShortHash(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>
/// 诊断包专用脱敏（<b>始终启用，无可还原映射</b>）。
///
/// <para>与 <c>Agent.Middlewares.PiiRedactor</c> 的关系：**两套，不合并**。</para>
/// <para>- <c>PiiRedactor</c> 服务"发给云端模型的内容"，默认关、带映射（生成类任务要把
/// 真实 IP 还原回方案里）。</para>
/// <para>- 这里服务"离开本机的诊断包"，永远开、永不还原。合并会让其中一个语义被另一个污染：
/// 要么诊断包忘了打码（开关被关掉），要么聊天内容被过度替换（映射丢了）。</para>
///
/// <para><b>已知取舍</b>：不脱 IP/URL/域名——排障必需。规则本身的说明会写进包内 manifest。</para>
/// </summary>
public static class DiagnosticScrub
{
    private sealed record Rule(string Name, Regex Pattern, Func<string, bool>? Validate = null, string Replacement = "***");

    /// <summary>凭据类规则：命中即整段替成固定标记（不保留长度/前后缀）。</summary>
    private static readonly Rule[] SecretRules =
    [
        // JSON 形态："apiKey": "sk-xxx" / "secret": "..."（键名大小写与分隔符都放宽）
        new("cred", new Regex(
            @"""(?<k>[A-Za-z0-9_\-]*(?:api[_-]?key|apikey|secret|token|password|passwd|pwd|credential|private[_-]?key)[A-Za-z0-9_\-]*)""
\s*:\s*""[^""]*""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace),
            Replacement: "\"$1\": \"***\""),

        // 键值形态：password=xxx / api_key: xxx（配置文件、命令行、日志里都常见）
        new("cred", new Regex(
            @"(?<k>(?i:api[_-]?key|apikey|secret|token|password|passwd|pwd|credential))\s*[:=]\s*(?<v>[^\s""',;&]{4,})",
            RegexOptions.Compiled),
            Replacement: "$k=***"),

        // HTTP 头
        new("auth", new Regex(@"(?i)(authorization\s*:\s*(?:bearer|basic)\s+)\S+", RegexOptions.Compiled),
            Replacement: "$1***"),

        // sk- 形态（OpenAI 系）；x-api-key 的值也常长这样
        new("key", new Regex(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_\-]{16,}", RegexOptions.Compiled)),

        // 长 hex：可能是密钥或摘要，只留标记
        new("hex", new Regex(@"(?<![0-9a-fA-F])[0-9a-fA-F]{32,}(?![0-9a-fA-F])", RegexOptions.Compiled),
            Replacement: "[hex]"),
    ];

    /// <summary>PII 规则：结构与 PiiRedactor 同源，但独立实现（不复用、不受其开关影响）。</summary>
    private static readonly Rule[] PiiRules =
    [
        new("PII", new Regex(@"(?<!\d)1[3-9]\d{9}(?!\d)", RegexOptions.Compiled), Replacement: "[PII]"),
        new("PII", new Regex(@"(?<![0-9A-Za-z])\d{6}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx](?![0-9A-Za-z])", RegexOptions.Compiled), Replacement: "[PII]"),
        new("PII", new Regex(@"[\w.+-]+@[\w-]+(?:\.[\w-]+)+", RegexOptions.Compiled), Replacement: "[PII]"),
        new("PII", new Regex(@"(?<!\d)\d{16,19}(?!\d)", RegexOptions.Compiled), IsLuhn, "[PII]"),
    ];

    /// <summary>对一段文本脱敏。**无条件生效**，没有开关。</summary>
    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";

        var result = text;
        foreach (var rule in SecretRules) result = Apply(result, rule);
        foreach (var rule in PiiRules) result = Apply(result, rule);
        return result;
    }

    private static string Apply(string text, Rule rule)
    {
        try
        {
            return rule.Pattern.Replace(text, m =>
                rule.Validate is not null && !rule.Validate(m.Value) ? m.Value : Expand(rule, m));
        }
        catch
        {
            // 单条规则的正则坏了不能把整份日志打成空白
            return text;
        }
    }

    /// <summary>展开替换串里的 <c>$1</c> / <c>$k</c>（Regex 的替换语法，但我们要自己控制大小写）。</summary>
    private static string Expand(Rule rule, Match m)
    {
        var replacement = rule.Replacement;
        if (!replacement.Contains('$')) return replacement;

        replacement = replacement.Replace("$1", m.Groups.Count > 1 ? m.Groups[1].Value : "");
        foreach (var name in m.Groups.Keys)
        {
            if (name.All(char.IsDigit)) continue;
            replacement = replacement.Replace("$" + name, m.Groups[name].Value);
        }
        return replacement;
    }

    /// <summary>从事件行里粗取 <c>"at":"..."</c>，取不到返回 null（不为一个时间戳去反序列化）。</summary>
    public static string? ExtractAt(string? jsonLine)
    {
        if (string.IsNullOrWhiteSpace(jsonLine)) return null;
        const string marker = "\"at\":\"";
        var idx = jsonLine.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;

        var start = idx + marker.Length;
        var end = jsonLine.IndexOf('"', start);
        return end > start ? jsonLine[start..end] : null;
    }

    private static bool IsLuhn(string digits)
    {
        if (digits.Length < 12) return false;
        var sum = 0;
        var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            if (!char.IsDigit(digits[i])) return false;
            var n = digits[i] - '0';
            if (alt) { n *= 2; if (n > 9) n -= 9; }
            sum += n;
            alt = !alt;
        }
        return sum % 10 == 0;
    }
}
