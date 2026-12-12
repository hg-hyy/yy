using Core.Models;
using System.Text.RegularExpressions;

namespace Tools.Services;

/// <summary>install.env 与本机类型的匹配结论。</summary>
public enum EnvHostMatch
{
    /// <summary>内容与主机类型一致。</summary>
    Match,

    /// <summary>内容明确表示不属于该主机类型（应拦下）。</summary>
    Mismatch,

    /// <summary>文件里没有 INSTALL_RADP 键（无法判断）。</summary>
    Unknown,
}

/// <summary>
/// 上下位机专属包的过滤规则（2026-11-20 从 HostDeployService 抽出并修缺陷）。
///
/// <para><b>业务约定</b>：上位机 = <see cref="HostType.Publish"/>（发布端）/ <see cref="HostType.Platform"/>，
/// 下位机 = <see cref="HostType.Collect"/>（采集端）。同一个安装包里混着两套文件，
/// 靠文件名与 install.env 的 <c>INSTALL_RADP</c> 决定哪些能传到哪类主机。</para>
///
/// <para><b>原实现的三个缺陷</b>：</para>
/// <list type="number">
/// <item><b>install.env 只看第 2 行</b>（<c>lines.ElementAtOrDefault(1)</c>）。文件带 BOM/注释/空行、
///   或行序变了，就判定失败 ⇒ 该文件被**静默丢弃**，而 install.sh 照常执行，安装脚本拿不到配置。</item>
/// <item><b>找不到键直接返回 false</b>，等同于"不属于本机"⇒ 宁可少传也不报错，排查时只看到"文件没上传"。</item>
/// <item><b>用 <c>Contains("richisland_up")</c> 判专属</b>：<c>richisland_upgrade-*.tar.gz</c> 会被误判成
///   发布端专属包，采集端拿不到。</item>
/// </list>
///
/// <para>现在：键按正则找（任意行、容忍空格/引号/export 前缀）；找不到键返回 <see cref="EnvHostMatch.Unknown"/>
/// 并**照样上传**（让安装脚本自己报错，比静默缺文件好排查）；文件名按"词边界"匹配。</para>
/// </summary>
public static class HostPackageFilter
{
    private static readonly Regex RadpFlagPattern = new(
        @"^\s*(?:export\s+)?INSTALL_RADP\s*=\s*(?:""|')?\s*([ynYN])\b",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>env 文件最多扫这么多行（正常 install.env 只有十几行）。</summary>
    private const int MaxEnvScanLines = 64;

    /// <summary>
    /// 按主机类型过滤安装包。返回**允许上传**的本地路径列表；被拦下的原因写进 <paramref name="log"/>。
    /// </summary>
    public static List<string> Filter(HostTarget host, IEnumerable<string> files, Action<string>? log = null)
    {
        var result = new List<string>();
        if (files == null) return result;

        foreach (var filePath in files)
        {
            if (string.IsNullOrWhiteSpace(filePath)) continue;

            var fileName = Path.GetFileName(filePath);
            if (string.IsNullOrWhiteSpace(fileName)) continue;

            var lower = fileName.ToLowerInvariant();

            // 1) install.sh：全放行（它是入口脚本，各类型都要）
            if (lower == "install.sh")
            {
                result.Add(filePath);
                continue;
            }

            // 2) install.env：按内容判断（三态）
            if (lower == "install.env")
            {
                var match = MatchInstallEnv(filePath, host.Type, log);
                if (match == EnvHostMatch.Mismatch)
                {
                    log?.Invoke($"[过滤] 跳过 install.env：内容与主机类型 {host.Type} 不匹配");
                    continue;
                }
                if (match == EnvHostMatch.Unknown)
                    log?.Invoke("[过滤] install.env 未找到 INSTALL_RADP，按未知处理并保留（请确认安装脚本能接受）");

                result.Add(filePath);
                continue;
            }

            // 3) 其他文件：按文件名归属
            var (allowed, reason) = ClassifyByName(lower, host.Type);
            if (!allowed)
            {
                log?.Invoke($"[过滤] 跳过文件: {fileName} | 原因: {reason}");
                continue;
            }

            // 没命中任何规则的文件：放行，但明确记一笔 —— 否则"专属包没被拦住"永远发现不了
            if (reason == UnknownReason)
                log?.Invoke($"[提示] {fileName} 未命中任何上下位机规则，按通用文件放行（若是专属包请补命名规则）");

            result.Add(filePath);
        }

        return result;
    }

    public const string UnknownReason = "__unknown__";

    /// <summary>
    /// 只按文件名判归属（不读内容），供"先过滤再下载"用，避免把整仓包都拉下来。
    /// </summary>
    public static (bool Allowed, string Reason) ClassifyByName(string fileName, HostType type)
    {
        var name = (fileName ?? "").ToLowerInvariant();

        if (name == "install.sh" || name == "install.env")
            return (true, "入口脚本/配置");

        // 基础组件：平台 + 发布端
        if (name.Contains("radp") || name.Contains("influxdb") || name.Contains("gauss"))
            return (type is HostType.Platform or HostType.Publish,
                    "基础组件只装在平台/发布端");

        // IOTP：全类型
        if (name.Contains("iotp"))
            return (true, "IOTP 组件全类型可用");

        // 发布端专属（上位机）
        if (HasToken(name, "richisland_up") || name.Contains("custom_config.ini"))
            return (type == HostType.Publish, "发布端（上位机）专用");

        // 采集端专属（下位机）；历史配置里还有 richisland_dn 的写法
        if (HasToken(name, "richisland_down") || HasToken(name, "richisland_dn"))
            return (type == HostType.Collect, "采集端（下位机）专用");

        // 采集组件：发布端 + 采集端（平台端不装）
        if (name.Contains("dacq"))
            return (type is HostType.Publish or HostType.Collect, "采集组件不装平台端");

        return (true, UnknownReason);
    }

    /// <summary>
    /// 词边界匹配：<c>richisland_up.tar.gz</c> 命中，<c>richisland_upgrade-1.2.tar.gz</c> 不命中。
    /// </summary>
    private static bool HasToken(string name, string token)
    {
        var from = 0;
        while (true)
        {
            var idx = name.IndexOf(token, from, StringComparison.Ordinal);
            if (idx < 0) return false;

            var end = idx + token.Length;
            // 后面紧跟字母/数字视为另一个词（upgrade / update），不是我们要的 token
            if (end >= name.Length || !char.IsLetterOrDigit(name[end])) return true;

            from = idx + 1;
        }
    }

    /// <summary>读 install.env 的 INSTALL_RADP 标志（"y" / "n" / null=没有该键）。</summary>
    public static string? ReadInstallRadpFlag(string filePath)
    {
        try
        {
            var lines = File.ReadLines(filePath).Take(MaxEnvScanLines);
            foreach (var line in lines)
            {
                var m = RadpFlagPattern.Match(line.TrimStart('\uFEFF'));   // 兼容带 BOM 的首行
                if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
            }
        }
        catch
        {
            // 读不到（编码/权限）按"未知"处理，不要因此把文件丢掉
        }

        return null;
    }

    /// <summary>按内容判断 install.env 是否属于该主机类型。</summary>
    public static EnvHostMatch MatchInstallEnv(string filePath, HostType type, Action<string>? log = null)
    {
        var flag = ReadInstallRadpFlag(filePath);
        if (flag == null) return EnvHostMatch.Unknown;

        // 采集端（下位机）要 RADP=n；发布端/平台（上位机）要 RADP=y
        return type == HostType.Collect
            ? (flag == "n" ? EnvHostMatch.Match : EnvHostMatch.Mismatch)
            : (flag == "y" ? EnvHostMatch.Match : EnvHostMatch.Mismatch);
    }
}
