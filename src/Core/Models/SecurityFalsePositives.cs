using System;
using System.Collections.Generic;
using System.Linq;

namespace Core.Models;

/// <summary>
/// **误报清单的判据**（2026-11-19，口径对齐 test_daily_report 的 `sec_false_positives`）。
///
/// <para><b>作用域：全局按名称</b>。一台机器上判定过的误报，同名漏洞在所有主机、所有报告里
/// 一起免计 —— 这是那份平台的口径，也是现场最省事的做法：误报几乎都是"NVT 误判"，
/// 与具体哪台机器无关（同一套中间件在 5 台上都会误报同样的东西）。</para>
///
/// <para><b>为什么只做纯函数</b>：这里每个判断错了都不会报错，只会让数字悄悄变多或变少 ——
/// 「修完误报数字不降」和「把真漏洞免掉」是同一个 bug 的两面。抽成纯函数才能用单测钉住。</para>
/// </summary>
public static class SecurityFalsePositives
{
    /// <summary>
    /// 名称归一化：只裁首尾空白，**不改变大小写、不做模糊匹配**。
    /// <para>模糊匹配（包含/正则）在这里是危险的：写成"弱口令"会把"弱口令策略未启用"
    /// 一起免掉，而后者是真漏洞。</para>
    /// </summary>
    public static string Normalize(string? name) => (name ?? "").Trim();

    /// <summary>
    /// 清单是否含有这条（名称精确、忽略大小写）。
    /// <para>空名称一律不命中 —— 空串当误报等于"所有漏洞都免报"。</para>
    /// </summary>
    public static bool Contains(IEnumerable<string>? entries, string? name)
    {
        string key = Normalize(name);
        if (key.Length == 0 || entries is null) return false;

        return entries.Any(e => string.Equals(Normalize(e), key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 把报告结果切成「计入风险的」与「误报」两堆。
    /// <para>误报**不从明细里删掉**：报告要能回答"这条为什么没算"，否则下一个人会重新查一遍
    /// 同一个漏洞。删掉与保留的成本不同 —— 保留只是多一行，删掉是一次重复劳动。</para>
    /// </summary>
    public static (List<GvmNvtResult> Kept, List<GvmNvtResult> Suppressed) Split(
        IEnumerable<GvmNvtResult>? results, IEnumerable<string>? entries)
    {
        var kept = new List<GvmNvtResult>();
        var suppressed = new List<GvmNvtResult>();

        foreach (var r in results ?? [])
        {
            // 扫描器自己标的误报也算（IsFalsePositive），与本地清单同一个出口
            if (r.IsFalsePositive || Contains(entries, r.NvtName))
                suppressed.Add(r);
            else
                kept.Add(r);
        }

        return (kept, suppressed);
    }

    /// <summary>
    /// 校验一条待加入的误报名称，返回 null 表示可以加入，否则返回拒绝原因。
    /// <para>两种必须挡掉：空白名（等于通配全部）与重复名（重复只是噪音，
    /// 但会让人以为"加了两条不同的"）。</para>
    /// </summary>
    public static string? ValidateForAdd(IEnumerable<string>? entries, string? name)
    {
        string key = Normalize(name);
        if (key.Length == 0) return "误报名称不能为空（只填空格同样不行）—— 空名称会把所有漏洞都免掉。";
        if (Contains(entries, key)) return $"「{key}」已经在误报清单里了（名称精确匹配，忽略大小写）。";
        return null;
    }
}
