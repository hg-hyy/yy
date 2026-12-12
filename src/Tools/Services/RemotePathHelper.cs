using System.Text;
using System.Text.RegularExpressions;

namespace Tools.Services;

/// <summary>
/// 远程路径 / 远程命令的统一处理。
///
/// 为什么集中在这里：
/// 1. SFTP 路径和 SSH shell 命令是两套语义 —— 前者不能带反斜杠，后者必须做 POSIX 引号转义，
///    过去 HostDeployService 直接把配置项拼进 `cd {path}`，路径里带空格或 `;` 就会变成命令注入。
/// 2. 目录选择弹窗允许用户粘贴路径，粘贴内容可能带引号、反斜杠、`..`，必须在一处归一化，
///    否则“界面上显示 A、实际访问 B”。
/// </summary>
public static class RemotePathHelper
{
    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tar.xz", ".tar.gz", ".tgz", ".tar", ".zip", ".7z", ".rar",
        ".gz", ".xz", ".bz2", ".deb", ".rpm", ".bin", ".run", ".pkg", ".iso",
        ".sh", ".env", ".ini"
    };

    /// <summary>
    /// 版本号：至少两段数字（2.3 / 1.10.2），前后不能紧邻数字。
    /// 单段允许 8 位，兼容“主版本.次版本.六位日期”的版本目录（V2.38.261012）。
    /// </summary>
    private static readonly Regex VersionPattern =
        new(@"(?<![0-9])(\d{1,8}(?:\.\d{1,8}){1,4})(?![0-9])", RegexOptions.Compiled);

    /// <summary>带可选 v 前缀的版本号，用于从包名中剥离版本（V2.3.1 / v1.0）。</summary>
    private static readonly Regex VersionWithPrefixPattern =
        new(@"(?<![0-9])[vV]?\d{1,8}(?:\.\d{1,8}){1,4}(?![0-9])", RegexOptions.Compiled);

    /// <summary>
    /// 把用户输入 / 配置里的路径归一化成 POSIX 绝对路径。
    /// 允许粘贴带引号的路径、Windows 风格反斜杠；拒绝空路径、换行、NUL 和 `..`。
    /// </summary>
    public static string Normalize(string? path, string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("远程路径不能为空。", paramName);

        string value = path.Trim();

        // 粘贴时经常会把资源管理器 / 终端里的引号一起带进来
        if (value.Length >= 2)
        {
            bool doubleQuoted = value[0] == '"' && value[^1] == '"';
            bool singleQuoted = value[0] == '\'' && value[^1] == '\'';
            if (doubleQuoted || singleQuoted)
                value = value[1..^1].Trim();
        }

        if (value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            throw new ArgumentException("远程路径不能包含换行符或控制字符。", paramName);

        // SFTP 客户端用 '/' 分隔；Linux 里反斜杠是普通字符，粘贴进来的 Windows 路径多半是误操作
        value = value.Replace('\\', '/');

        if (!value.StartsWith('/'))
            value = "/" + value;

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
            throw new ArgumentException("远程路径不能包含 ..（不允许向上越级）。", paramName);

        value = "/" + string.Join('/', segments.Where(s => s != "."));
        return value.Length == 0 ? "/" : value;
    }

    /// <summary>上一级目录；根目录返回自身。</summary>
    public static string GetParent(string? path)
    {
        string normalized = Normalize(path);
        if (normalized == "/") return "/";

        int index = normalized.LastIndexOf('/');
        return index <= 0 ? "/" : normalized[..index];
    }

    /// <summary>
    /// POSIX shell 单引号转义。路径中的单引号会变成 `'\''`，其余字符原样保留，
    /// 因此中文、空格、括号都不会再被 shell 解释。
    /// </summary>
    public static string ShellQuote(string? path)
        => ShellQuoteToken(Normalize(path));

    /// <summary>对“不归一化”的单个 shell 参数做引号转义（用于脚本名、文件名等相对值）。</summary>
    public static string ShellQuoteToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("命令参数不能为空。", nameof(token));

        if (token.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            throw new ArgumentException("命令参数不能包含换行符或控制字符。", nameof(token));

        return "'" + token.Replace("'", "'\\''") + "'";
    }

    /// <summary>脚本名白名单：只允许字母、数字、下划线、连字符和点，避免把配置项当命令执行。</summary>
    public static bool IsSafeScriptName(string? scriptName)
    {
        if (string.IsNullOrWhiteSpace(scriptName)) return false;

        foreach (char c in scriptName)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.'))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 递归扫描时只把“可能是升级包/脚本”的文件带进列表。
    /// 根目录的直接文件仍然全部显示，保持原有行为。
    /// </summary>
    public static bool IsInstallerCandidate(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;

        string name = Path.GetFileName(fileName.Trim());
        if (name.Length == 0 || name.StartsWith('.')) return false;

        return InstallerExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 从“版本目录 + 包文件名”中提取版本号文本（如 V2.3.1 → "2.3.1"）。
    /// 目录和文件名里都可能带版本；发布日期（2024.10.31）会被忽略，避免误当成版本。
    /// 找不到时返回 null。
    /// </summary>
    public static string? ExtractVersionText(string? relativeDirectory, string? fileName)
    {
        string? best = null;

        foreach (string source in new[] { relativeDirectory ?? string.Empty, fileName ?? string.Empty })
        {
            foreach (Match match in VersionPattern.Matches(source))
            {
                string candidate = match.Groups[1].Value;
                if (IsLikelyDate(candidate)) continue;

                if (best is null || CompareVersionText(candidate, best) > 0)
                    best = candidate;
            }
        }

        return best;
    }

    /// <summary>
    /// 版本号比较：按“.”分段数值比较，缺位按 0（2.3 等于 2.3.0）。
    /// 任一方为空时视为更旧。返回 &gt;0 表示 left 更新。
    /// </summary>
    public static int CompareVersionText(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return 0;
        if (string.IsNullOrEmpty(left)) return -1;
        if (string.IsNullOrEmpty(right)) return 1;

        int[] a = ParseVersionParts(left);
        int[] b = ParseVersionParts(right);
        int length = Math.Max(a.Length, b.Length);

        for (int i = 0; i < length; i++)
        {
            int x = i < a.Length ? a[i] : 0;
            int y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }

        return 0;
    }

    /// <summary>
    /// 去掉版本号后的“包名”，用于把同一包的多个版本归为一组。
    /// 例：wlw_V2.3.1.tar.xz、wlw-1.0.tar.xz → wlw.tar.xz。
    /// 注意：不要在含有同名脚本（install.sh 等）的目录里按它去重，否则会误删脚本。
    /// </summary>
    public static string GetPackageBaseName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;

        string name = Path.GetFileName(fileName.Trim());
        string withoutVersion = VersionWithPrefixPattern.Replace(name, string.Empty);
        withoutVersion = Regex.Replace(withoutVersion, @"[_\-\s]+[._]", ".");
        withoutVersion = Regex.Replace(withoutVersion, @"[_\-\s]+$", string.Empty);
        withoutVersion = withoutVersion.Trim();

        return withoutVersion.Length == 0 ? name : withoutVersion;
    }

    /// <summary>
    /// 从候选目录名里选出“版本号最大”的一个；名称解析不出版本的候选被忽略。
    /// 版本相同时取修改时间最新的，再相同则取名称更短的（避免同版本多个打包目录时随机选）。
    /// 一个候选都没有有效版本时返回 null。
    /// </summary>
    public static string? SelectLatestVersionDirectoryName(
        IEnumerable<(string Name, DateTime Modified)> candidates)
    {
        string? bestName = null;
        string? bestVersion = null;
        DateTime bestModified = DateTime.MinValue;

        foreach (var (name, modified) in candidates)
        {
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.')) continue;

            string? version = ExtractVersionText(name, null);
            if (version is null) continue;

            if (bestName is null)
            {
                bestName = name;
                bestVersion = version;
                bestModified = modified;
                continue;
            }

            int compare = CompareVersionText(version, bestVersion);
            bool better = compare > 0 ||
                          (compare == 0 &&
                           (modified > bestModified ||
                            (modified == bestModified && name.Length < bestName.Length)));

            if (better)
            {
                bestName = name;
                bestVersion = version;
                bestModified = modified;
            }
        }

        return bestName;
    }

    private static bool IsLikelyDate(string version)
    {
        string first = version.Split('.')[0];
        return int.TryParse(first, out int major) && major is >= 1900 and <= 2100;
    }

    private static int[] ParseVersionParts(string version)
    {
        string[] parts = version.Split('.');
        int[] result = new int[parts.Length];

        for (int i = 0; i < parts.Length; i++)
            result[i] = int.TryParse(parts[i], out int value) ? value : 0;

        return result;
    }

    /// <summary>用于缓存文件名的短哈希，避免不同目录下的同名包互相覆盖。</summary>
    public static string GetStableFileKey(string remotePath)
    {
        string normalized = Normalize(remotePath);
        byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16];
    }

    /// <summary>
    /// 生成安全、稳定的本地缓存文件名：`短哈希_原文件名`。
    /// 递归扫描后不同版本目录里可能都有 `xxx.tar.xz`，只用原文件名会让它们互相覆盖。
    /// </summary>
    public static string GetCacheFileName(string remotePath)
    {
        string name = Path.GetFileName(Normalize(remotePath));
        if (string.IsNullOrWhiteSpace(name))
            name = "package";

        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');

        // 文件名本身也可能很长（Linux 允许 255 字节），截断后再拼哈希，避免超过 Windows 限制
        if (name.Length > 120)
            name = name[^120..];

        return $"{GetStableFileKey(remotePath)}_{name}";
    }
}
