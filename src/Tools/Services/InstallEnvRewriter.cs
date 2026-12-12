using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;

namespace Tools.Services;

/// <summary>
/// install.env 改写（2026-11-20）。
///
/// <para><b>背景</b>：安装包里的 install.env 带着出包环境的服务端地址（例如
/// <c>SERVER_NAME=192.168.18.149</c>）。换到本机部署时如果照原样上传，装完的服务仍然指向
/// 出包那台机器 —— 现场表现为"装成功了但平台连不上/数据写到别人机器"。</para>
///
/// <para><b>口径</b>：只在**上传前的临时副本**上改写，不动仓库/本地源文件；
/// 保留原换行风格（CRLF/LF）与引号形式；键不存在时追加，不会静默忽略。</para>
/// </summary>
public static class InstallEnvRewriter
{
    public const string ServerNameKey = "SERVER_NAME";

    /// <summary>匹配 <c>SERVER_NAME=xxx</c>（容忍 export 前缀、空格、引号、行尾注释）。</summary>
    private static readonly Regex ServerNameLine = new(
        @"^(?<indent>\s*)(?<key>(?:export\s+)?SERVER_NAME\s*=\s*)(?<quote>[""']?)(?<value>[^""'\r\n#]*)(?<tailquote>[""']?)(?<rest>.*)$",
        RegexOptions.Compiled);

    /// <summary>
    /// 判断文件里是否真的有 SERVER_NAME 键（用于"要不要改写"的预判与日志）。
    /// </summary>
    public static bool ContainsServerName(string envPath)
    {
        try
        {
            foreach (var line in File.ReadLines(envPath).Take(256))
                if (ServerNameLine.IsMatch(line)) return true;
        }
        catch { /* 读不到就当没有 */ }

        return false;
    }

    /// <summary>
    /// 在 <paramref name="targetDir"/> 生成改写后的副本，返回副本路径；失败返回 null。
    /// <paramref name="oldValue"/> 回传原值（便于日志写"从 A 改成 B"）。
    /// </summary>
    public static string? CreateRewrittenCopy(string envPath, string newValue, string targetDir, out string? oldValue)
    {
        oldValue = null;
        if (string.IsNullOrWhiteSpace(envPath) || !File.Exists(envPath)) return null;
        if (string.IsNullOrWhiteSpace(newValue)) return null;

        try
        {
            var raw = File.ReadAllText(envPath, Encoding.UTF8);
            var newline = raw.Contains("\r\n") ? "\r\n" : "\n";
            var hadTrailingNewline = raw.EndsWith("\n", StringComparison.Ordinal);

            var lines = raw.Replace("\r\n", "\n").Split('\n').ToList();
            if (hadTrailingNewline && lines.Count > 0 && lines[^1].Length == 0)
                lines.RemoveAt(lines.Count - 1);

            var replaced = false;
            for (var i = 0; i < lines.Count; i++)
            {
                var m = ServerNameLine.Match(lines[i]);
                if (!m.Success) continue;

                oldValue = m.Groups["value"].Value.Trim();

                // 保留缩进 / export 前缀 / 引号风格 / 行尾注释
                var quote = m.Groups["quote"].Value.Length > 0 ? m.Groups["quote"].Value : m.Groups["tailquote"].Value;
                var rest = m.Groups["rest"].Value;
                lines[i] = $"{m.Groups["indent"].Value}{m.Groups["key"].Value}{quote}{newValue}{quote}{rest}";
                replaced = true;
                break;
            }

            if (!replaced)
            {
                // 没有该键：追加一行（安装脚本按默认值走才是真正的问题）
                lines.Add($"{ServerNameKey}={newValue}");
                oldValue = null;
            }

            Directory.CreateDirectory(targetDir);
            var target = Path.Combine(targetDir, Path.GetFileName(envPath));
            var text = string.Join(newline, lines) + newline;
            File.WriteAllText(target, text, new UTF8Encoding(false));
            return target;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 取本机 IPv4（优先内网地址；跳过回环、APIPA、虚拟网卡常见段由调用方按需再筛）。
    /// 找不到返回 null（调用方应回退到"不改写"并告警，而不是写一个空值）。
    /// </summary>
    public static string? DetectLocalIPv4()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.Address)
                .Where(ip => !IPAddress.IsLoopback(ip) && !ip.ToString().StartsWith("169.254."))
                .ToList();

            // 私网优先：192.168 > 10 > 172.16-31；同段内取地址小的（更稳定）
            var preferred = candidates
                .OrderByDescending(ip => Rank(ip))
                .ThenBy(ip => ip.ToString(), StringComparer.Ordinal)
                .FirstOrDefault();

            return preferred?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static int Rank(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b[0] == 192 && b[1] == 168) return 3;
        if (b[0] == 10) return 2;
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return 2;
        return 1;
    }
}
