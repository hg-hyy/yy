using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Core.Models;

namespace Core.Reporting;

/// <summary>
/// 一轮执行结束后**回填聊天面板**的那段文字（2026-11-19）。
///
/// <para><b>为什么要单独拿出来</b>：这段话是用户"跑完之后唯一会看的结论"。
/// 以前它只存在于日志面板（<c>LogRunSummary</c> 一行汇总），聊天面板里一个字都没有 ——
/// 用户得自己切到日志面板逐条翻，还要把"第 2 步失败"跟用例名对起来。</para>
///
/// <para><b>为什么放在 Core 而不是 ViewModel</b>：它必须可断言。放在 VM 里就只能靠
/// 点界面来验证，而"失败明细忘了带"这种回退不会让任何编译/门禁变红。</para>
/// </summary>
public static class RunDigestText
{
    /// <summary>最多逐条列出的失败数（再多就只说"另有 N 条"，否则一条消息能顶满整屏）。</summary>
    public const int MaxListed = 8;

    public static string Build(
        TestRunSummary summary,
        string entryName,
        string? reportHtml,
        int executed,
        int maxListed = MaxListed)
    {
        if (summary is null) return "";

        var sb = new StringBuilder();

        // ★ StartedAt 为 default 时不写耗时：算出来是"一千多年"，
        //   比不写更糟（用户会当成程序算错了）。
        string duration = summary.StartedAt == default ? "" : $"｜耗时 {summary.Elapsed.TotalSeconds:F0}s";

        sb.AppendLine($"📋 {entryName}结束：共 {summary.Total} 条 ｜ 通过 {summary.Passed} ｜ 失败 {summary.Failed}"
                      + (summary.Skipped > 0 ? $" ｜ 含跳过 {summary.Skipped}（不计通过）" : "")
                      + duration);

        if (summary.Cancelled)
            sb.AppendLine("（本轮被中止：以下是已经跑完的那部分结果）");

        if (executed == 0)
        {
            // 一条都没跑：说清"为什么"，否则用户只会看到"共 0 条"。
            sb.AppendLine("本轮没有任何用例跑起来（常见原因：待测地址/账号/口令没配全，或登录失败）。详见日志面板。");
        }

        var details = summary.FailedDetails ?? Array.Empty<FailedItemDetail>();
        foreach (var d in details.Take(Math.Max(0, maxListed)))
        {
            sb.AppendLine($"✗ {d.CaseName}｜步骤 {d.StepNumber} {Clip(d.StepAction, 40)}"
                          + $"｜期望：{Clip(d.Expected, 40)}｜实际：{Clip(d.Actual, 60)}"
                          + (IsMeaningfulCode(d.FailureCode) ? $"｜{d.FailureCode}" : "")
                          + (string.IsNullOrWhiteSpace(d.Screenshot) ? "" : "｜截图已存"));
        }

        if (details.Count > maxListed)
            sb.AppendLine($"…另有 {details.Count - maxListed} 条失败，见报告与日志面板");

        if (!string.IsNullOrWhiteSpace(reportHtml))
            sb.AppendLine($"📄 报告已自动生成：{reportHtml}");
        else if (executed > 0)
            sb.AppendLine("📄 本轮报告未能生成（原因见日志面板）");

        return sb.ToString().TrimEnd();
    }

    /// <summary>失败码为 None/空时不要写进文案（"｜None" 只会让人以为是个真分类）。</summary>
    private static bool IsMeaningfulCode(string? code)
        => !string.IsNullOrWhiteSpace(code)
           && !code.Equals("None", StringComparison.OrdinalIgnoreCase);

    private static string Clip(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "—";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}
