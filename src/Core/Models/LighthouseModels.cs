namespace Core.Models;

/// <summary>
/// Lighthouse 评分摘要（第 3 步：可选导出）。
///
/// <para><b>为什么要它</b>：我们自采的 Web Vitals 回答"这页多快"，Lighthouse 回答
/// "别人（客户/甲方）按通用口径会给几分、以及最该改哪三处"。前者用于回归判定，
/// 后者用于对外交付——两者的用途不同，不能互相替代。</para>
///
/// <para><b>为什么只留 6 个指标 + 3 条机会项</b>：完整报告 500KB 起步，塞进上下文
/// 只会挤掉真正有用的东西；模型要的是"几分、卡在哪、最快能省多少"。</para>
/// </summary>
public class LighthouseSummary
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    /// <summary>被测地址（Lighthouse 会把重定向后的 finalUrl 填进来）。</summary>
    public string Url { get; set; } = "";

    /// <summary>性能得分 0~1（Lighthouse 原始口径）。</summary>
    public double Score { get; set; }

    /// <summary>0~100 的整数分，展示用。</summary>
    public int Score100 => (int)Math.Round(Score * 100);

    public double FcpMs { get; set; }
    public double LcpMs { get; set; }
    public double TbtMs { get; set; }
    public double Cls { get; set; }
    public double SpeedIndexMs { get; set; }

    /// <summary>最值得做的 3 件事（按可省毫秒降序）。</summary>
    public List<LighthouseOpportunity> Opportunities { get; set; } = new();

    /// <summary>原始 JSON 落盘位置（要细节时去这里看，不要塞进对话）。</summary>
    public string JsonPath { get; set; } = "";

    /// <summary>
    /// 补充说明（2026-11-19）：分数是从哪条路拿到的、有没有降级。
    /// <para>内置浏览器不产生绘制时会回退到独立无头浏览器 —— 分数能用，但口径变了，
    /// 报告里必须让读的人知道，否则"这次 92 分、上次 78 分"会被当成产品变快了。</para>
    /// </summary>
    public string? Note { get; set; }

    public DateTime At { get; set; } = DateTime.Now;

    public static LighthouseSummary Fail(string error) => new() { Ok = false, Error = error };
}

public class LighthouseOpportunity
{
    public string Title { get; set; } = "";

    /// <summary>预计可省毫秒（Lighthouse 的 overallSavingsMs；没有就是 0）。</summary>
    public double SavingsMs { get; set; }
}
