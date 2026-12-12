using System.Text;

namespace Agent.Eval;

/// <summary>
/// 把 <see cref="EvalReport"/> 压成**控制台里能一眼读完**的几行（2026-12-02）。
///
/// <para><b>为什么不直接用 <see cref="EvalReport.ToMarkdown"/></b>：那是给交接文档看的
/// （指标表 + 每条失败用例），贴进控制台会刷屏；而控制台里最需要的是三件事：
/// 成功率、哪几条没过、指标里哪几项**根本没打分**（不区分这个，用户会把
/// "没测"当成"0 分"）。</para>
///
/// <para>纯函数：不读文件、不写日志，单测能钉住每一行。</para>
/// </summary>
public static class EvalDigestText
{
    /// <summary>最多列几条未通过的用例（其余折叠成"还有 N 条"）。</summary>
    public const int MaxFailedCases = 5;

    /// <summary>每条未通过用例最多列几条失败原因。</summary>
    public const int MaxFailuresPerCase = 2;

    public static string Build(EvalReport? report, int maxFailedCases = MaxFailedCases)
    {
        if (report is null) return "评测没有产出报告。";

        var sb = new StringBuilder();
        sb.AppendLine($"评测完成：{report.Cases.Count} 条用例 × {Math.Max(1, report.Runs / Math.Max(1, report.Cases.Count))} 次"
                      + $" · 通过 {report.Passed}/{report.Runs} · 成功率 {report.SuccessRate:P1}");
        sb.AppendLine($"平均轮次 {report.AvgRounds:F2} · 输入 {report.AvgInputTokens:F0} tok / 输出 {report.AvgOutputTokens:F0} tok"
                      + $" · 平均 {report.AvgElapsedMs / 1000.0:F1}s");

        // ★ 2026-12-04（P2-19a）：把"按什么环境算的"显式说出来。
        //   没有这一行，用户看到分数变化时第一反应是"产品变差/变好"，
        //   而实际可能是换了 judge 模型或改了一行提示词。指纹前 8 位用于跨次比对。
        if (!string.IsNullOrWhiteSpace(report.Env))
        {
            var fp = report.Fingerprint.Length > 8 ? report.Fingerprint[..8] : report.Fingerprint;
            sb.AppendLine($"环境：{report.Env} · 指纹 {fp}");
        }

        // 指标：打上分的给分，没打分的**如实说原因**（别让"没测"看起来像 0 分）
        if (report.Metrics.Count > 0)
        {
            var parts = report.Metrics
                .OrderBy(m => m.Metric, StringComparer.Ordinal)
                .Select(m => m.Scored == 0
                    ? $"{m.Metric} 未评分"
                    : $"{m.Metric} {m.Score:F2}（{m.Method}）")
                .ToList();

            sb.AppendLine("指标：" + string.Join(" · ", parts));
        }

        var failed = report.Cases
            .Where(c => c.Passed < c.Runs)
            .OrderBy(c => c.SuccessRate)
            .ToList();

        if (failed.Count == 0)
        {
            sb.Append("未通过：无。");
            return sb.ToString();
        }

        sb.AppendLine($"未通过 {failed.Count} 条：");
        foreach (var c in failed.Take(Math.Max(1, maxFailedCases)))
        {
            var reason = c.Failures.FirstOrDefault();
            sb.AppendLine($"  · {c.Id} {c.Passed}/{c.Runs}" + (string.IsNullOrWhiteSpace(reason) ? "" : $" — {reason}"));

            foreach (var extra in c.Failures.Skip(1).Distinct().Take(MaxFailuresPerCase - 1))
                sb.AppendLine($"      {extra}");
        }

        if (failed.Count > maxFailedCases)
            sb.AppendLine($"  …还有 {failed.Count - maxFailedCases} 条未列出（看日志或报告文件）");

        return sb.ToString().TrimEnd();
    }
}
