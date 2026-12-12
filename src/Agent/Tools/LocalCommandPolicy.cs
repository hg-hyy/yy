using Core.Helpers;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Agent.Tools;

/// <summary>本地命令的档位(第三档 Prohibited 由 <see cref="ToolAccessPolicy"/> 判,且更早生效).</summary>
public enum LocalCommandTier
{
    /// <summary>只读:不改状态,不落盘.允许"本会话首次批准后不再询问".</summary>
    ReadOnly,

    /// <summary>要问:会改状态,或内容在审批前无法判定(脚本 / 沙箱).</summary>
    Ask,
}

/// <param name="Tier">档位.</param>
/// <param name="Reason">给审批弹窗与日志看的一句话(必须能让人判断"该不该点允许").</param>
public sealed record LocalCommandVerdict(LocalCommandTier Tier, string Reason);

/// <summary>只读命令的授权方式.</summary>
public enum LocalGrantMode
{
    /// <summary>每次都问(最保守).</summary>
    Off,

    /// <summary>本会话首次批准过一条只读命令后,后续只读不再问.</summary>
    Once,

    /// <summary>只读命令直接执行(不问).</summary>
    Always,
}

/// <summary><c>logs/local-exec.txt</c> 的解析结果.</summary>
public sealed record LocalExecOptions(LocalGrantMode ReadOnly)
{
    public static LocalExecOptions Default { get; } = new(LocalGrantMode.Once);

    private static readonly object Gate = new();
    private static LocalExecOptions _cached = Default;
    private static DateTime _stamp = DateTime.MinValue;

    public static LocalExecOptions Current
    {
        get
        {
            try
            {
                var path = Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, LocalCommandPolicy.OptionsFileName);
                if (!File.Exists(path))
                {
                    lock (Gate) { _cached = Default; _stamp = DateTime.MinValue; }
                    return Default;
                }

                var mtime = File.GetLastWriteTimeUtc(path);
                lock (Gate)
                {
                    if (mtime == _stamp) return _cached;

                    _cached = Parse(File.ReadAllText(path));
                    _stamp = mtime;
                    return _cached;
                }
            }
            catch
            {
                return Default;
            }
        }
    }

    /// <summary>一行 <c>key=value</c>,<c>#</c> 起注释;非法值忽略该项,不抛.</summary>
    public static LocalExecOptions Parse(string text)
    {
        var o = Default;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            // 允许直接写 off / once / always
            var idx = line.IndexOf('=');
            var key = idx > 0 ? line[..idx].Trim() : "readonly";
            var value = idx > 0 ? line[(idx + 1)..].Trim() : line;

            if (!key.Equals("readonly", StringComparison.OrdinalIgnoreCase)) continue;

            if (value.Equals("off", StringComparison.OrdinalIgnoreCase)) o = o with { ReadOnly = LocalGrantMode.Off };
            else if (value.Equals("once", StringComparison.OrdinalIgnoreCase)) o = o with { ReadOnly = LocalGrantMode.Once };
            else if (value.Equals("always", StringComparison.OrdinalIgnoreCase)) o = o with { ReadOnly = LocalGrantMode.Always };
        }
        return o;
    }
}

/// <summary>
/// 本地命令分类器(2026-11-18,审计阶段一第 3 条).
///
/// <para><b>先纠正一个认识</b>:审计报告说"本地命令只有审批 + 提示词红线,没有代码级三档",
/// 这条已经过时——<see cref="ToolAccessPolicy"/> 早就是代码级判定,而且
/// <c>AgentService.DecideByPolicy</c> 里 <c>Prohibited</c> **先于模式判定**(Auto 也绕不过).
/// 真正缺的是**第一档在本地没有实际差别**:远程"只读授权一次"之后不再弹窗,本地却每条命令都弹,
/// 于是用户在第十次点"允许"时已经不看内容了——三档退化成两档.</para>
///
/// <para><b>所以这里补的是第一档</b>:复用 <see cref="RemoteCommandPolicy"/> 的分词分类
/// (本地与远程**同一套判据**,不另写一份必然漂移的规则),再加上本地特有的
/// ① 只有 <c>RunShellCommand</c> / <c>RunInTerminal</c> 能进只读档
/// (<c>RunScript</c> / <c>RunPythonSandbox</c> 的内容在审批前根本看不到,判"只读"是瞎猜);
/// ② **涉及凭据的一律问**——只读不等于无害,<c>type %USERPROFILE%\.ssh\id_rsa</c> 就是只读.</para>
///
/// <para><b>为什么授权按会话而不是按命令</b>:与远程"按主机授权一次"同一个模型.用户批准的是
/// "这一轮可以读",不是一个随时会变的字符串;按命令签名授权等于每条都得重新点.</para>
/// </summary>
public static class LocalCommandPolicy
{
    public const string OptionsFileName = "local-exec.txt";

    /// <summary>能进只读档的工具.刻意不含 RunScript / RunPythonSandbox:脚本内容审批前不可见.</summary>
    private static readonly HashSet<string> ShellTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "RunShellCommand", "RunInTerminal",
    };

    /// <summary>已授权的会话(值为占位,语义是"存在").</summary>
    private static readonly ConcurrentDictionary<string, byte> Grants = new(StringComparer.Ordinal);

    /// <summary>授权表上限:会话 id 会变,不清就变成内存泄漏.</summary>
    public const int MaxGrantedSessions = 64;

    /// <summary>
    /// 判定这次调用能不能进只读档.<paramref name="argsJson"/> 是工具参数原文.
    /// </summary>
    public static LocalCommandVerdict Classify(string? toolName, string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return new(LocalCommandTier.Ask, "工具名缺失，按需要人工确认处理。");

        if (!ShellTools.Contains(toolName.Trim()))
        {
            return new(LocalCommandTier.Ask,
                toolName.Trim() is "RunScript" or "RunPythonSandbox"
                    ? "脚本/沙箱内容在审批前不可见，无法判定只读。"
                    : "该工具不在只读白名单里。");
        }

        var command = ExtractCommand(argsJson);
        if (string.IsNullOrWhiteSpace(command))
            return new(LocalCommandTier.Ask, "命令为空或无法解析。");

        // ★ 只读 ≠ 无害:读私钥,读凭据也是只读.这一条永远问,不受授权状态影响.
        if (ToolAccessPolicy.MentionsSecrets(command))
            return new(LocalCommandTier.Ask, "命令涉及凭据/私钥：只读也要确认。");

        var (kind, reason) = RemoteCommandPolicy.Classify(command);
        if (kind == RemoteCommandClass.ReadOnly)
        {
            // ★ 解释器/运行时的白名单在远程那边是"读得懂"的近似(`node x.js` 被当成只读),
            //   远程有"按主机授权一次"兜着,本地自动放行则是**直接跳过审批**——
            //   所以本地这一档必须自己收紧:解释器只有打印版本/帮助时才算只读.
            if (IsInterpreter(command) && !IsVersionProbe(command))
                return new(LocalCommandTier.Ask, "解释器/运行时会执行任意代码，不能当只读命令放行。");

            return new(LocalCommandTier.ReadOnly,
                string.IsNullOrWhiteSpace(reason) ? "只读命令（不改状态、不落盘）。" : reason);
        }

        return kind switch
        {
            // 理论上到不了(Prohibited 在 ToolAccessPolicy 那一步就被拒了),但仍按"问"兜底:
            // 两个分类器口径万一不一致,安全侧是"多问一次",不是"静默放行".
            RemoteCommandClass.Prohibited => new(LocalCommandTier.Ask, reason),

            _ => new(LocalCommandTier.Ask,
                string.IsNullOrWhiteSpace(reason) ? "命令会改状态（写文件/安装/删除/改配置）。" : reason),
        };
    }

    /// <summary>能执行任意代码的程序:即便远程分类器把它们放进只读白名单,本地也不放行.</summary>
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "nodejs", "deno", "bun", "python", "python3", "py", "java", "javaw",
        "dotnet", "php", "ruby", "perl", "pwsh", "powershell", "cmd", "bash", "sh", "zsh",
        "npx", "npm", "pnpm", "yarn", "pip", "pip3", "cargo", "go",
    };

    /// <summary>命令分词用的分隔符(与 <see cref="RemoteCommandPolicy"/> 的段边界同口径).</summary>
    private static readonly char[] TokenSeparators = [' ', '\t', '\r', '\n', ';', '|', '&'];

    /// <summary>只打印版本/帮助的调用:这类不执行用户代码,可以算只读.</summary>
    private static readonly string[] VersionProbeTokens = ["--version", "-v", "-version", "--info", "--help", "-h", "-?"];

    private static bool IsInterpreter(string command) => Interpreters.Contains(FirstProgram(command));

    private static bool IsVersionProbe(string command)
    {
        var tokens = command.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Skip(1).Any(t => VersionProbeTokens.Contains(t, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>首段命令的程序名(去掉路径前缀与 .exe,跳过前缀的 <c>VAR=value</c> 赋值).</summary>
    private static string FirstProgram(string command)
    {
        foreach (var raw in command.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim('"', '\'', '(').TrimEnd(')');
            if (token.Length == 0) continue;
            if (token.Contains('=') && !token.StartsWith('-')) continue;   // FOO=bar cmd

            int slash = token.LastIndexOfAny(['/', '\\']);
            var program = slash >= 0 ? token[(slash + 1)..] : token;
            if (program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) program = program[..^4];
            return program;
        }
        return "";
    }

    /// <summary>该会话是否已经批准过只读命令.</summary>
    /// <remarks>
    /// **空会话一律返回 false**. 这是刻意的: 授权必须绑定到"哪一个会话",
    /// 会话 id 缺失时无从绑定 —— 退到全局槽会让"某个会话批准过"变成"整个进程都放行",
    /// 而那种泄漏不会报错, 只会让审批静默失效 (实测: 门禁里一次假的"批准"把后面六个场景全放行了).
    /// </remarks>
    public static bool HasSessionGrant(string? sessionId)
    {
        var key = KeyOf(sessionId);
        return key.Length > 0 && Grants.ContainsKey(key);
    }

    /// <summary>记一次只读授权(用户刚在弹窗上点了允许,且这条是只读命令).</summary>
    public static void GrantSession(string? sessionId)
    {
        var key = KeyOf(sessionId);
        if (key.Length == 0) return;   // 没有会话 id ⇒ 不授权(见 HasSessionGrant 的备注)

        if (Grants.Count >= MaxGrantedSessions)
        {
            // 满了就整体清空:授权是"少点几次弹窗"的优化,丢掉只会多问几次,方向是安全的
            Grants.Clear();
        }
        Grants.TryAdd(key, 0);
    }

    /// <summary>测试用:清掉授权与选项缓存.</summary>
    public static void ResetForTests() => Grants.Clear();

    private static string KeyOf(string? sessionId) => (sessionId ?? "").Trim();

    /// <summary>从参数 JSON 里取命令原文(<c>RunShellCommand</c> / <c>RunInTerminal</c> 都是 <c>command</c>).</summary>
    internal static string ExtractCommand(string? argsJson)
    {
        var text = (argsJson ?? "").Trim();
        if (text.Length == 0) return "";

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("command", out var v)
                && v.ValueKind == JsonValueKind.String)
            {
                return v.GetString() ?? "";
            }
            return "";
        }
        catch
        {
            // 参数不是 JSON(单测直接传命令文本):按原文判定,比"判不了 ⇒ 放行"安全
            return text;
        }
    }
}
