using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Core.Helpers;

/// <summary>
/// 单级通配匹配（2026-12-04）。
///
/// <para><b>为什么需要它</b>：SOS 的忽略名单原来只支持"精确名称"或"精确路径"。
/// 真实仓库里工作区目录叫 <c>02工作区</c> / <c>09工作区</c>（不同库编号不同），
/// 精确写法要逐个列，漏一个就白扫几千个目录。</para>
///
/// <para><b>语义</b>：<c>*</c> 匹配任意字符（含路径分隔符），其余按字面量；
/// 大小写不敏感；空模式只匹配空串（"没写"不等于"全部"）。</para>
///
/// <para>与 <c>Agent.Tools.ToolPermissionRules.GlobMatch</c> 同一套语义 ——
/// 两处都用来"用一句话描述一类路径"，规则必须一致，否则同一份配置在两处的含义会漂移。</para>
/// </summary>
public static class GlobMatch
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    /// <summary>pattern 是否匹配 text。</summary>
    public static bool IsMatch(string? pattern, string? text)
    {
        var t = text ?? "";
        if (string.IsNullOrEmpty(pattern)) return t.Length == 0;
        if (pattern == "*") return true;

        // 无通配符时走纯字符串比较：忽略名单对每个目录都会调用（3399 次/轮），
        // 让绝大多数条目（精确名称）避开正则
        if (!pattern.Contains('*'))
            return string.Equals(pattern, t, StringComparison.OrdinalIgnoreCase);

        var re = Cache.GetOrAdd(pattern, p =>
        {
            var sb = new StringBuilder("^");
            foreach (var ch in p)
            {
                if (ch == '*') sb.Append(".*");
                else sb.Append(Regex.Escape(ch.ToString()));
            }
            sb.Append('$');
            return new Regex(sb.ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        });

        try { return re.IsMatch(t); }
        catch { return false; }
    }
}
