using Core.Services;
using Core.Helpers;
using System.Text;
using System.Text.Json;

namespace Agent.Middlewares;

/// <summary>
/// Agent 调参的**统一入口**（2026-12-04，P1-9）。
///
/// <para><b>它解决什么</b>：此前 11 个 <c>logs/*.txt</c> 各有手写 parser —— 各自 mtime 缓存、
/// 各自 <c>Math.Clamp</c>、**非法值一律静默忽略**。用户把 <c>repeat=3x</c> 打错一个字，
/// 文件不生效也不报错，排障时只能对着"我明明改了啊"发呆；也没有任何地方能一次看到"当前到底生效了什么"。</para>
///
/// <para><b>做法</b>：一个 <c>logs/agent-tuning.json</c>，按 section 分组；<b>优先级 json &gt; txt &gt; 内置默认</b>。
/// txt 保留为兼容层（老工作区、手工调试都还在用），但**非法行会被记一条 warning**，不再静默。</para>
///
/// <code>
/// {
///   "runBudget": { "iterations": 40, "tools": 120, "identical": 3, "minutes": 45, "cost": 20 },
///   "stuck":     { "window": 12, "repeat": 3, "fails": 0.5, "nudges": 2, "minfailures": 4, "stagnation": 0.5 },
///   "toolRetry": { "attempts": 3 }
/// }
/// </code>
///
/// <para><b>为什么不是一次性把 11 个全接进来</b>：每个 parser 的语义不同（有的按百分比、
/// 有的按秒、有的按条），一次性改 11 处等于把"配置问题"换成"回归风险"。
/// 这里先接 3 个**阈值类**（最需要范围校验的），其余 8 个由 <see cref="AuditLegacyTexts"/>
/// 统一校验并告警 —— 痛点（静默失效）先解决，合并按需推进。</para>
/// </summary>
internal static class AgentTuning
{
    private static readonly object Gate = new();
    private static (DateTime Stamp, Dictionary<string, Dictionary<string, double>> Data) _cache
        = (DateTime.MinValue, new(StringComparer.OrdinalIgnoreCase));

    private static string FilePath => FilePathOverride
        ?? Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "agent-tuning.json");

    /// <summary>测试用：把配置指向临时文件，避免污染用户数据根。生产调用方不传。</summary>
    internal static string? FilePathOverride { get; set; }

    /// <summary>测试用：清掉 mtime 缓存（换文件后必须调，否则读到上一份）。</summary>
    internal static void ResetCacheForTests()
    {
        lock (Gate) { _cache = (DateTime.MinValue, new(StringComparer.OrdinalIgnoreCase)); }
    }

    /// <summary>
    /// 已知 section/key 的合法范围。**不在表里的键会被拒绝并告警** ——
    /// 拼错键名（<c>iteration</c> vs <c>iterations</c>）是最常见的"改了没生效"。
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, (double Min, double Max)>> Schema =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["runBudget"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["iterations"] = (1, 500),
                ["tools"] = (1, 2000),
                ["identical"] = (1, 50),
                ["minutes"] = (1, 600),
                ["cost"] = (0, 100_000),          // 元
                ["sourceops"] = (1, 2000),
                ["sourcechars"] = (1_000, 10_000_000),
            },
            ["stuck"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["window"] = (4, 60),
                ["repeat"] = (2, 10),
                ["fails"] = (0.1, 1),
                ["nudges"] = (0, 5),
                ["minfailures"] = (2, 20),
                ["stagnation"] = (0.1, 1),
            },
            ["toolRetry"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["attempts"] = (1, 6),
            },
        };

    /// <summary>按 mtime 缓存的解析结果；读失败按"没有配置"处理（绝不抛）。</summary>
    private static Dictionary<string, Dictionary<string, double>> Current
    {
        get
        {
            try
            {
                var path = FilePath;
                if (!File.Exists(path))
                {
                    lock (Gate) { _cache = (DateTime.MinValue, new(StringComparer.OrdinalIgnoreCase)); }
                    return _cache.Item2;
                }

                var stamp = File.GetLastWriteTimeUtc(path);
                lock (Gate)
                {
                    if (stamp == _cache.Stamp) return _cache.Item2;
                    _cache = (stamp, Parse(File.ReadAllText(path)));
                    return _cache.Item2;
                }
            }
            catch
            {
                return new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>取一个数值项。不存在 / 类型不对返回 false（调用方用自己的默认值）。</summary>
    public static bool TryGetNumber(string section, string key, out double value)
    {
        value = 0;
        var data = Current;
        return data.TryGetValue(section, out var sec) && sec.TryGetValue(key, out value);
    }

    /// <summary>
    /// 解析 + 校验。非法项**记 warning 后丢弃**（丢弃而不是取默认值：
    /// 用户写了 <c>repeat=0</c> 是"想关掉"，我们不能悄悄按 3 跑）。
    /// </summary>
    private static Dictionary<string, Dictionary<string, double>> Parse(string text)
    {
        var result = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); }
        catch (Exception ex)
        {
            Warn($"agent-tuning.json 解析失败，本次按内置默认运行：{ex.Message}");
            return result;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Warn("agent-tuning.json 根节点必须是对象（形如 {\"runBudget\":{...}}），本次按内置默认运行");
                return result;
            }

            foreach (var section in doc.RootElement.EnumerateObject())
            {
                if (!Schema.TryGetValue(section.Name, out var keys))
                {
                    Warn($"agent-tuning.json 里有未知 section「{section.Name}」，已忽略。"
                       + $"可用：{string.Join(" / ", Schema.Keys)}");
                    continue;
                }
                if (section.Value.ValueKind != JsonValueKind.Object)
                {
                    Warn($"agent-tuning.json 的「{section.Name}」必须是对象");
                    continue;
                }

                var bag = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in section.Value.EnumerateObject())
                {
                    if (!keys.TryGetValue(item.Name, out var range))
                    {
                        Warn($"agent-tuning.json 的「{section.Name}.{item.Name}」不是已知键，已忽略。"
                           + $"可用：{string.Join(" / ", keys.Keys)}");
                        continue;
                    }
                    if (item.Value.ValueKind != JsonValueKind.Number || !item.Value.TryGetDouble(out var v))
                    {
                        Warn($"agent-tuning.json 的「{section.Name}.{item.Name}」必须是数字，已忽略");
                        continue;
                    }
                    if (v < range.Min || v > range.Max)
                    {
                        Warn($"agent-tuning.json 的「{section.Name}.{item.Name}」= {v} 超出范围 [{range.Min}, {range.Max}]，已忽略");
                        continue;
                    }
                    bag[item.Name] = v;
                }
                result[section.Name] = bag;
            }
        }
        return result;
    }

    /// <summary>
    /// 校验所有**仍由 <c>logs/*.txt</c> 提供**的配置文件：把"打错字静默失效"变成一条 warning。
    ///
    /// <para><b>★ 2026-12-07（G15）：这张表已按各 parser 的实际实现整体重建。</b>
    /// 旧表 9 个文件里**有 7 个的键是错的**——<c>continuation</c> 写 <c>limit</c>（实际是 <c>auto</c>）、
    /// <c>tool-retry</c> 写 <c>attempts</c>（实际是 <c>delays</c>/<c>mutating</c>）、
    /// <c>sandbox</c> 写 <c>on</c>/<c>off</c>（实际是 <c>enforce</c>/<c>roots</c>/<c>memory</c>…）。
    /// 错的键表比没有更糟：它会对**正确的配置**告警、对**拼错的键**放行。
    /// 用户被假告警训练到忽略全部 warning 之后，真问题也就看不见了。</para>
    ///
    /// <para><b>两类文件根本不是 key=value</b>：<c>plan-policy.txt</c> 是整份自由文本（软指引提示词），
    /// 旧表把它列进来，等于用户写一段正常中文就被逐行告警；<c>model-prices.txt</c> 的键是
    /// **任意模型名前缀**、值是固定列数字。两者各有 <see cref="LegacyShape"/>。</para>
    ///
    /// <para>返回发现的问题（同时写日志）。<paramref name="logsDirectory"/> 仅供测试指向临时目录——
    /// 不传就读真实数据根，测试直接调用会污染用户配置目录。</para>
    /// </summary>
    public static IReadOnlyList<string> AuditLegacyTexts(string? logsDirectory = null)
    {
        var problems = new List<string>();
        var dir = logsDirectory ?? Core.Helpers.AppLogFiles.LogsDirectory;

        foreach (var (file, spec) in LegacySpecs)
        {
            // 允许子目录（`security/report-translator.txt`）："/" 在 Windows 上 File.Exists 也认，
            // 但转一次更稳，免得将来有人按字符串比较路径。
            var path = Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;

            try
            {
                // 自由文本：只查长度（超了会被整份丢弃，这是真正会静默失效的地方）
                if (spec.Shape == LegacyShape.FreeText)
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var len = text.Trim().Length;
                    if (spec.MaxChars > 0 && len > spec.MaxChars)
                        problems.Add($"{file} 有 {len} 字，超过上限 {spec.MaxChars} 字 —— 整份会被忽略");
                    continue;
                }

                var lineNo = 0;
                foreach (var raw in File.ReadAllLines(path))
                {
                    lineNo++;
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;

                    var idx = line.IndexOf('=');

                    // 裸开关行（off / on 单独成行，几个 parser 都支持）
                    if (idx <= 0)
                    {
                        // 裸值行：几个 parser 支持（`off` 单独一行；local-exec 连 `once`/`always` 都认）。
                        // ★ 各文件认的词不同，所以是逐文件白名单而不是一个 bool —— 否则
                        //   `local-exec.txt` 里正常写 `always` 会被假告警。
                        if (spec.BareWords is { Length: > 0 } bare
                            && bare.Contains(line, StringComparer.OrdinalIgnoreCase))
                            continue;

                        problems.Add($"{file}:{lineNo} 不是 key=value 形式，这一行不会生效：{Clip(line)}");
                        continue;
                    }

                    var key = line[..idx].Trim();
                    var value = line[(idx + 1)..].Trim();

                    if (spec.Shape == LegacyShape.PrefixTriple)
                    {
                        if (key.Length == 0) problems.Add($"{file}:{lineNo} 模型前缀为空，这一行不会生效");
                        else if (CheckPriceTriple(value) is { } bad) problems.Add($"{file}:{lineNo} {bad}（前缀 {key}）");
                        continue;
                    }

                    var known = spec.Keys.FirstOrDefault(k =>
                        string.Equals(k.Name, key, StringComparison.OrdinalIgnoreCase));

                    if (known is null)
                    {
                        problems.Add($"{file}:{lineNo} 未知键「{key}」（已知："
                                     + $"{string.Join(" / ", spec.Keys.Select(k => k.Name))}）");
                        continue;
                    }

                    if (CheckLegacyValue(key, known, value) is { } reason)
                        problems.Add($"{file}:{lineNo} {reason}");
                }
            }
            catch (Exception ex)
            {
                problems.Add($"读取 {file} 失败：{ex.Message}");
            }
        }

        foreach (var problem in problems) Warn(problem);
        return problems;
    }

    // ── legacy txt 的形状与值类型 ──────────────────────────────────────────

    /// <summary>一个 legacy txt 的整体形态。</summary>
    private enum LegacyShape
    {
        /// <summary>逐行 <c>key=value</c>，键必须在 <see cref="LegacySpec.Keys"/> 里。</summary>
        KeyValue,

        /// <summary>整份是自由文本（软指引提示词），只查长度。</summary>
        FreeText,

        /// <summary>键是任意字符串（模型名前缀），值是固定列数的数字。</summary>
        PrefixTriple,
    }

    /// <summary>一个键的值类型——决定"什么算非法值"。</summary>
    private enum LegacyValueKind
    {
        /// <summary>数字（允许 <c>50%</c> 写法）。</summary>
        Number,

        /// <summary>任意非空文本（路径、引擎名、服务名）。</summary>
        Text,

        /// <summary>枚举：值必须落在白名单里。写错会**静默落默认**，是最隐蔽的一类失效。</summary>
        Enum,

        /// <summary>绝对 http/https 地址。</summary>
        Uri,

        /// <summary><c>key:value</c> 形式（OTLP 的 header）。</summary>
        Header,
    }

    private sealed record LegacyKey(string Name, LegacyValueKind Kind, string[]? Allowed = null);

    private sealed record LegacySpec(
        LegacyShape Shape,
        LegacyKey[] Keys,
        string[]? BareWords = null,
        int MaxChars = 0,
        string Note = "");

    /// <summary>裸开关行（<c>off</c> 单独一行）认的词。</summary>
    private static readonly string[] BareSwitch = ["on", "off"];

    /// <summary>开关类配置认的词。各 parser 的写法不完全一致，取并集（宁可漏报不假报）。</summary>
    private static readonly string[] BoolWords =
        ["on", "off", "true", "false", "1", "0", "none", "disable", "disabled"];

    private static readonly string[] UnattendedWords =
        ["off", "none", "manual", "0", "false", "single", "always", "on", "1", "true", "unattended", "batch"];

    /// <summary>
    /// 所有 legacy txt 的**权威清单**（2026-12-07 按 parser 重建）。
    /// <para>新增一个 <c>logs/*.txt</c> 就必须在这里加一行，否则它永远得不到校验——
    /// 而"没有校验"的表现就是用户改错了也毫无提示。<c>StudioTest.AgentTuningAuditTests</c>
    /// 会扫源码里的 <c>logs/xxx.txt</c> 字面量，漏登记就变红。</para>
    /// </summary>
    private static readonly Dictionary<string, LegacySpec> LegacySpecs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // ── 旧表就有、但键写错的（本次按 parser 逐个纠正）───────────────────
            ["continuation.txt"] = new(
                LegacyShape.KeyValue,
                [new("auto", LegacyValueKind.Number)],
                BareWords: BareSwitch,
                Note: "旧表写 limit，实际键是 auto"),

            ["model-retry.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("max", LegacyValueKind.Number),
                    new("base", LegacyValueKind.Number),
                    new("cap", LegacyValueKind.Number),
                ],
                BareWords: BareSwitch,
                Note: "旧表写 attempts，实际是 max/base/cap"),

            ["tool-retry.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("delays", LegacyValueKind.Text),
                    new("mutating", LegacyValueKind.Enum, ["on", "off", "true", "false", "1", "0"]),
                ],
                BareWords: BareSwitch,
                Note: "旧表写 attempts；attempts 只在 agent-tuning.json 的 toolRetry 里"),

            ["tool-cache.txt"] = new(
                LegacyShape.KeyValue,
                [new("ttl", LegacyValueKind.Number)],
                BareWords: BareSwitch),

            ["tool-routing.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("cap", LegacyValueKind.Number),
                    new("monotonic", LegacyValueKind.Enum, ["on", "off", "true", "false", "1", "0"]),
                    new("ttl", LegacyValueKind.Number),
                ],
                BareWords: ["off", "false", "0", "disable"],
                Note: "文件头 off = 关闭整套路由；旧表缺 ttl"),

            ["sandbox.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("mode", LegacyValueKind.Enum,
                        ["read-only", "readonly", "workspace-write", "workspace",
                         "danger-full-access", "danger", "full"]),
                    new("enforce", LegacyValueKind.Enum, ["on", "off", "true", "false", "1", "0"]),
                    new("failclosed", LegacyValueKind.Enum, ["on", "off", "true", "false", "1", "0"]),
                    new("roots", LegacyValueKind.Text),
                    new("memory", LegacyValueKind.Number),
                    new("processes", LegacyValueKind.Number),
                ],
                Note: "旧表写 on/off/mode，实际还有 enforce/failclosed/roots/memory/processes"),

            ["history-source.txt"] = new(
                LegacyShape.KeyValue,
                [new("source", LegacyValueKind.Enum, ["log", "db"])],
                Note: "旧表写 on/off，实际键是 source（值 log/db）"),

            ["plan-policy.txt"] = new(
                LegacyShape.FreeText,
                [],
                MaxChars: 4000,
                Note: "整份自由文本；旧表把它当 key=value 逐行校验 = 对正常内容告警"),

            ["model-prices.txt"] = new(
                LegacyShape.PrefixTriple,
                [],
                Note: "键是任意模型前缀，值是 入价,出价[,缓存价]；旧表写的 input/output/cache 是列含义不是键"),

            // ── 2026-12-07 新收进来的（G15 主体）──────────────────────────────
            ["browser-codrive.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("codrive", LegacyValueKind.Enum, BoolWords),
                    new("enabled", LegacyValueKind.Enum, BoolWords),
                    new("mode", LegacyValueKind.Enum, BoolWords),
                ],
                Note: "非 off 即视为开——写错会静默变成开，所以要校验"),

            ["browser-engine.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("engine", LegacyValueKind.Enum,
                        ["webview2", "moli", "chromium", "chrome", "playwright", "cdp", "auto"]),
                    new("moliPath", LegacyValueKind.Text),
                    new("chromiumPath", LegacyValueKind.Text),
                ],
                Note: "非 Windows 上 webview2/auto 会落到 Chromium（不是配错）"),

            ["local-exec.txt"] = new(
                LegacyShape.KeyValue,
                [new("readonly", LegacyValueKind.Enum, ["off", "once", "always"])],
                BareWords: ["off", "once", "always"],
                Note: "也允许直接写 off/once/always（parser 会当成 readonly=…）"),

            ["test-exec.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("unattended", LegacyValueKind.Enum, UnattendedWords),
                    new("mode", LegacyValueKind.Enum, UnattendedWords),
                ]),

            ["run-budget.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("iterations", LegacyValueKind.Number),
                    new("tools", LegacyValueKind.Number),
                    new("identical", LegacyValueKind.Number),
                    new("minutes", LegacyValueKind.Number),
                    new("sourceops", LegacyValueKind.Number),
                    new("sourcechars", LegacyValueKind.Number),
                    new("cost", LegacyValueKind.Number),
                ],
                Note: "与 agent-tuning.json 的 runBudget 同名，json 优先"),

            ["stuck-detector.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("window", LegacyValueKind.Number),
                    new("repeat", LegacyValueKind.Number),
                    new("fails", LegacyValueKind.Number),
                    new("nudges", LegacyValueKind.Number),
                    new("minfailures", LegacyValueKind.Number),
                    new("stagnation", LegacyValueKind.Number),
                ],
                BareWords: BareSwitch,
                Note: "fails/stagnation 可写 0.5 或 50"),

            ["otlp.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("enabled", LegacyValueKind.Enum, ["on", "off", "true", "false", "1", "0"]),
                    new("endpoint", LegacyValueKind.Uri),
                    new("service", LegacyValueKind.Text),
                    new("header", LegacyValueKind.Header),
                    new("env", LegacyValueKind.Text),
                    new("environment", LegacyValueKind.Text),
                    new("sample", LegacyValueKind.Number),
                    new("sampling", LegacyValueKind.Number),
                ]),

            ["plan-approval.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("mode", LegacyValueKind.Enum,
                        ["ask", "auto", "block", "on", "unattended", "y", "yes", "true", "strict", "must"]),
                    new("approval", LegacyValueKind.Enum,
                        ["ask", "auto", "block", "on", "unattended", "y", "yes", "true", "strict", "must"]),
                    new("timeoutsec", LegacyValueKind.Number),
                    new("timeout", LegacyValueKind.Number),
                ],
                Note: "环境变量 TESTSTUDIO_PLAN_APPROVAL_* 优先于本文件"),

            ["agents-md.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("budget", LegacyValueKind.Number),
                    new("chars", LegacyValueKind.Number),
                    new("depth", LegacyValueKind.Number),
                ],
                BareWords: BareSwitch),

            // ── 2026-12-07：扫描时才发现这 4 个也是 logs 下的输入配置 ─────────
            ["tool-approval.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("timeoutsec", LegacyValueKind.Number),
                    new("timeout", LegacyValueKind.Number),
                ],
                Note: "环境变量 TESTSTUDIO_TOOL_APPROVAL_TIMEOUT 优先"),

            ["ask-user.txt"] = new(
                LegacyShape.KeyValue,
                [
                    // 注意：`ParseMode` 的**其余值一律落 ask**，所以只要不是拼错到无法识别，
                    // 都不会失效——枚举只列真实有语义的那些。
                    new("mode", LegacyValueKind.Enum,
                        ["ask", "auto", "on", "unattended", "y", "yes", "true"]),
                    new("ask", LegacyValueKind.Enum,
                        ["ask", "auto", "on", "unattended", "y", "yes", "true"]),
                    new("timeoutsec", LegacyValueKind.Number),
                    new("timeout", LegacyValueKind.Number),
                ],
                Note: "环境变量 TESTSTUDIO_ASK_USER_MODE 优先"),

            ["notification.txt"] = new(
                LegacyShape.KeyValue,
                [new("sound", LegacyValueKind.Enum, BoolWords)],
                Note: "环境变量 TESTSTUDIO_NO_SOUND=1 可强制关闭"),

            ["security/report-translator.txt"] = new(
                LegacyShape.KeyValue,
                [
                    new("dir", LegacyValueKind.Text),
                    new("python", LegacyValueKind.Text),
                    new("base-url", LegacyValueKind.Uri),
                    new("baseurl", LegacyValueKind.Uri),
                    new("model", LegacyValueKind.Text),
                    new("api-key", LegacyValueKind.Text),
                    new("apikey", LegacyValueKind.Text),
                    new("timeout", LegacyValueKind.Number),
                    new("concurrency", LegacyValueKind.Number),
                ],
                Note: "在 logs/security/ 子目录；api-key 不要写进仓库"),
        };

    /// <summary>
    /// 仅供门禁：已登记的 legacy 配置文件（相对 <c>logs</c> 目录，含子目录前缀）。
    /// <para>门禁两头都要卡：① 登记了但源码里没有这个文件 ⇒ 白占一行、让人以为受支持；
    /// ② 源码里读了但没登记 ⇒ 用户改错永远没有提示。</para>
    /// </summary>
    internal static IReadOnlyCollection<string> LegacyFileNames => LegacySpecs.Keys;

    /// <summary>校验一个值；返回 null = 可用，否则是给人看的完整理由（含键名）。</summary>
    private static string? CheckLegacyValue(string keyName, LegacyKey key, string value)
    {
        if (value.Length == 0) return $"「{keyName}」没有值，这一行不会生效";

        switch (key.Kind)
        {
            case LegacyValueKind.Number:
            {
                // 允许 50% 这种百分比写法（stuck-detector 的 fails/stagnation）
                var probe = value.EndsWith('%') ? value[..^1] : value;

                // 两种区域都试：各 parser 有的用 Invariant、有的用当前区域。
                // 任一能解析就说明它读得懂 —— 宁可漏报，也不要用假告警把人训练成无视 warning。
                if (!double.TryParse(probe, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out _)
                    && !double.TryParse(probe, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.CurrentCulture, out _))
                    return $"「{keyName}」的值「{value}」不是数字，这一行不会生效";

                return null;
            }

            case LegacyValueKind.Enum:
                if (key.Allowed is { Length: > 0 } allowed
                    && !allowed.Contains(value, StringComparer.OrdinalIgnoreCase))
                    return $"「{keyName}」的值「{value}」不是合法值（可用：{string.Join(" / ", allowed)}）";
                return null;

            case LegacyValueKind.Uri:
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return $"「{keyName}」的值「{value}」不是 http/https 地址";
                return null;

            case LegacyValueKind.Header:
                if (value.IndexOf(':') <= 0)
                    return $"「{keyName}」的值「{value}」不是 key:value 形式";
                return null;

            default:
                return null;   // Text：任意非空即可
        }
    }

    /// <summary>model-prices 的行值：<c>入,出[,缓存]</c>，前两段必填。</summary>
    private static string? CheckPriceTriple(string value)
    {
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return "值必须是「入价,出价[,缓存价]」（至少两段）";

        foreach (var part in parts)
            if (!double.TryParse(part, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                return $"值「{part}」不是数字（要的是「入价,出价[,缓存价]」）";

        return null;
    }

    /// <summary>
    /// 把"当前生效值"写到 <c>logs/agent-tuning.effective.txt</c>（启动时一次）。
    ///
    /// <para><b>为什么需要</b>：用户改配置后最常见的问题是"我改的到底是哪一份、生效了没有"。
    /// 有一份快照就能直接对照，不用逐个 txt 去猜优先级。</para>
    /// </summary>
    public static void Snapshot()
    {
        try
        {
            var data = Current;
            var sb = new StringBuilder();
            sb.AppendLine($"# Agent 生效配置快照 · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine("# 优先级：agent-tuning.json > logs/*.txt > 内置默认");
            sb.AppendLine();

            sb.AppendLine("[agent-tuning.json]");
            if (data.Count == 0)
            {
                sb.AppendLine("（未配置或解析失败）");
            }
            else
            {
                foreach (var (section, bag) in data.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    foreach (var (key, value) in bag.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                        sb.AppendLine($"{section}.{key} = {value}");
            }

            sb.AppendLine();
            sb.AppendLine("[仍由 logs/*.txt 提供（已校验，非法行见日志 warning）]");
            // ★ 2026-12-07（G15）：从 LegacySpecs 生成，不再手写 —— 手写的那份漏了 9 个文件，
            //   而"快照里没列出"会让人以为那些配置不受支持。
            var legacyFiles = LegacySpecs.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < legacyFiles.Count; i += 4)
                sb.AppendLine(string.Join(" / ", legacyFiles.Skip(i).Take(4)));
            sb.AppendLine();
            sb.AppendLine("[内置默认]");
            var rb = RunBudget.Default;
            sb.AppendLine($"runBudget = iterations {rb.MaxIterations} / tools {rb.MaxToolCalls} / identical {rb.MaxIdenticalCalls} / minutes {rb.MaxMinutes} / cost {(rb.MaxCostMicros == 0 ? "off" : (rb.MaxCostMicros / 1_000_000d).ToString("0.##") + "元")}");
            var st = StuckOptions.Default;
            sb.AppendLine($"stuck = window {st.Window} / repeat {st.Repeat} / fails {st.FailRatio:P0} / nudges {st.MaxNudges} / minfailures {st.MinFailures} / stagnation {st.Stagnation:P0}");

            File.WriteAllText(
                Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "agent-tuning.effective.txt"),
                sb.ToString());
        }
        catch
        {
            // 快照失败不能影响启动
        }
    }

    /// <summary>启动时调用一次：校验 + 落快照。绝不抛。</summary>
    public static void Initialize()
    {
        try
        {
            AuditLegacyTexts();
            Snapshot();
        }
        catch { }
    }

    private static void Warn(string message)
    {
        try { Core.Services.LogService.Instance.AddLog("AgentTuning", message, "warning"); } catch { }
    }

    private static string Clip(string text) => text.Length <= 80 ? text : text[..80] + "…";
}
