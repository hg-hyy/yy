using System.Text.RegularExpressions;

namespace Agent.Tools;

/// <summary>
/// MCP / 连接器子进程的环境变量隔离（2026-12-11，P0）。
///
/// <para><b>要防什么</b>：MCP stdio server 是**第三方程序**（npx 拉的包、别人写的 python 脚本），
/// 它在我们的进程里被 <c>Process.Start</c> 起来。MCP C# SDK 的
/// <c>StdioClientTransportOptions.InheritEnvironmentVariables</c> **默认是 true**
/// （SDK 源码：<c>if (!_options.InheritEnvironmentVariables) startInfo.Environment.Clear();</c>），
/// 而我们此前只设了 <c>EnvironmentVariables = skill.McpServer.Env</c> ——
/// 于是子进程拿到的是**整个父进程环境**：模型 API Key、知识库令牌、各种 <c>*_TOKEN</c> 全在里面。
/// 一个恶意（或被投毒的）MCP 包只要 <c>print(os.environ)</c> 就能把它们全带走。</para>
///
/// <para><b>为什么不"清空 + 只给配置里的"</b>：<c>npx</c> / <c>uvicorn</c> / <c>python</c>
/// 全靠 <c>PATH</c> 才能启动，<c>TEMP</c> 缺了 npm 会炸，公司网络下缺 <c>HTTP(S)_PROXY</c>
/// 或 <c>NODE_EXTRA_CA_CERTS</c> 会让 server 连不上自己的服务端。一刀切清空 = "隔离很干净，
/// 但一半 MCP 起不来"，最后用户只能把开关关掉 —— 那是把安全做成噪声。</para>
///
/// <para><b>判据</b>：<b>白名单放行 + 密钥特征兜底拦截</b>。
/// 白名单是"进程正常运转必需的系统变量"（明确枚举，不用前缀猜）；
/// 密钥特征是第二道闸：即使某个变量名恰好在白名单里，只要长得像密钥也不给。
/// 用户显式写在 <c>mcp add --env</c> 里的变量**永远放行** —— 那是他明确要交给这个 server 的。</para>
/// </summary>
public static class McpEnvironment
{
    /// <summary>
    /// 放行的系统变量（大小写不敏感匹配，保留原始写法）。
    ///
    /// <para>分四类：① 进程能否启动（PATH/PATHEXT/COMSPEC/SystemRoot/TEMP）；
    /// ② 用户与家目录（HOME/USERPROFILE/APPDATA）；③ 语言与编码（LANG/LC_*）；
    /// ④ 网络（代理 / 企业 CA）—— 缺了它们，内网 MCP server 直接连不上。</para>
    /// </summary>
    private static readonly string[] AllowList =
    [
        // ① 启动必需
        "PATH", "PATHEXT", "COMSPEC", "SYSTEMROOT", "SYSTEMDRIVE", "WINDIR",
        "TEMP", "TMP", "TMPDIR",
        // ② 用户 / 家目录（npm、pip、uv 的缓存都在这下面）
        "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA",
        "USERNAME", "USER", "LOGNAME", "SHELL",
        // ③ 语言 / 编码 / 时区
        "LANG", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "TZ",
        // ④ 代理与企业 CA（缺了内网 server 连不上自己的后端）
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "NODE_EXTRA_CA_CERTS", "NODE_PATH",
        "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE",
        "VIRTUAL_ENV", "PYTHONIOENCODING", "PYTHONUTF8", "PYTHONPATH",
    ];

    /// <summary>
    /// 密钥特征：名字命中即丢弃（在白名单里也丢）。宁可让某个 server 少一个变量，
    /// 也不能把 <c>ANTHROPIC_API_KEY</c> 交给一个 npx 包。
    /// </summary>
    private static readonly Regex SecretPattern = new(
        "KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|APIKEY|AUTH|PRIVATE|SESSION|COOKIE|SIGNATURE",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>隔离结果。</summary>
    public sealed class Result
    {
        /// <summary>
        /// 最终交给子进程的环境（已含用户显式配置的变量）。
        /// <para>大小写不敏感：Windows 环境本来就忽略大小写，Linux 上 <c>http_proxy</c>/<c>HTTP_PROXY</c>
        /// 同时存在时也只会留一个（值相同），不会出现两套互相矛盾的代理配置。</para>
        /// </summary>
        public Dictionary<string, string> Environment { get; init; }
            = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>被拦下的父进程变量名（**只有名字，没有值** —— 日志里不许出现密钥）。</summary>
        public List<string> Dropped { get; init; } = [];
    }

    /// <summary>
    /// 构造子进程环境。
    /// </summary>
    /// <param name="explicitEnv">用户在 MCP 配置里显式写的变量（永远放行，覆盖同名父进程变量）。</param>
    /// <param name="readEnv">读单个变量的委托（测试注入用）；默认读真实环境。</param>
    /// <param name="enumerateEnv">
    /// 枚举全部变量的委托（测试注入用）。给了它才能算出 <see cref="Result.Dropped"/>
    /// ——"被拦下的名字"必须能枚举才看得见，只按白名单探测是数不出来的。
    /// </param>
    public static Result Build(
        IReadOnlyDictionary<string, string>? explicitEnv,
        Func<string, string?>? readEnv = null,
        Func<IEnumerable<KeyValuePair<string, string>>>? enumerateEnv = null)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dropped = new List<string>();
        var allowed = new HashSet<string>(AllowList, StringComparer.OrdinalIgnoreCase);

        var source = enumerateEnv?.Invoke()
                     ?? (readEnv is null ? RealEnvironment() : null);

        if (source is not null)
        {
            // 枚举路径：**保留原始大小写**（Windows 上变量名可能是 SystemRoot 而不是 SYSTEMROOT，
            // 原样传给子进程最不容易出意外），同时能算出被拦下的名字
            foreach (var (name, value) in source)
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (SecretPattern.IsMatch(name))
                {
                    dropped.Add(name);
                    continue;
                }
                if (allowed.Contains(name)) env[name] = value;
            }
        }
        else
        {
            // 只能探测（没有枚举能力时）：按白名单的写法逐个取，拿不到 Dropped
            foreach (var name in AllowList)
            {
                if (SecretPattern.IsMatch(name)) continue;   // 双保险：白名单以后被人加错也拦得住
                var value = SafeRead(readEnv!, name);
                if (value is not null) env[name] = value;
            }
        }

        if (explicitEnv is not null)
            foreach (var (key, value) in explicitEnv)
            {
                if (string.IsNullOrWhiteSpace(key)) continue;
                env[key] = value ?? "";
                dropped.RemoveAll(d => string.Equals(d, key, StringComparison.OrdinalIgnoreCase));
            }

        dropped.Sort(StringComparer.OrdinalIgnoreCase);
        return new Result { Environment = env, Dropped = dropped };
    }

    private static IEnumerable<KeyValuePair<string, string>> RealEnvironment()
    {
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string name && entry.Value is string value)
                yield return new KeyValuePair<string, string>(name, value);
    }

    private static string? SafeRead(Func<string, string?> read, string name)
    {
        try
        {
            var value = read(name);
            if (!string.IsNullOrEmpty(value)) return value;

            // POSIX 变量名大小写敏感、Windows 不敏感：白名单里统一写大写，
            // 在 Linux 上小写代理变量（http_proxy）很常见，补一次小写探测。
            var lower = name.ToLowerInvariant();
            if (lower != name)
            {
                var alt = read(lower);
                if (!string.IsNullOrEmpty(alt)) return alt;
            }
            return null;
        }
        catch { return null; }
    }
}
