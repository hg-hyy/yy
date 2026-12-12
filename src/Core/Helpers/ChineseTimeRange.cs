using System.Globalization;
using System.Text.RegularExpressions;

namespace Core.Helpers;

/// <summary>闭区间时间范围。</summary>
public readonly record struct TimeRange(DateTime From, DateTime To)
{
    public bool Contains(DateTime t) => t >= From && t <= To;
}

/// <summary>
/// 中文时间表达 → 时间范围（2026-12-04，调研报告 ⑥）。
///
/// <para><b>为什么需要它</b>：用户搜「上周的失败用例」「上个月的性能报告」时，
/// 时间词本身**不是检索内容** —— 直接丢给 FTS 会变成"上""周""的"这些单字 token，
/// 把真正想搜的词挤掉，还引入一堆假阳性。正确做法是：把时间词解析成范围，从查询里剥掉，
/// 再用范围过滤 <c>CheckInDate</c>。</para>
///
/// <para><b>为什么不用通用 NLP 库</b>：Hindsight 为中文时间写了 1845 行规则
/// （<c>engine/chinese_temporal_periods.py</c>），因为 dateparser 对中文会返回 None、
/// 把整个区间压成单日、或做子串误判。我们的场景窄得多，只覆盖**高频说法**，
/// 用不到 200 行就够 —— 但同样必须自己写，通用库在这个语言上不可靠。</para>
/// </summary>
public static class ChineseTimeRange
{
    // 长词优先匹配（"上个月"要先于"上个"、"上"）
    private static readonly (Regex Pattern, Func<Match, DateTime, TimeRange?> Build)[] Rules =
    [
        // 单日
        (new Regex(@"今天|今日|当天", RegexOptions.Compiled), (_, n) => Day(n)),
        (new Regex(@"昨天|昨日", RegexOptions.Compiled), (_, n) => Day(n.AddDays(-1))),
        (new Regex(@"前天", RegexOptions.Compiled), (_, n) => Day(n.AddDays(-2))),
        (new Regex(@"大前天", RegexOptions.Compiled), (_, n) => Day(n.AddDays(-3))),

        // 周
        (new Regex(@"本周|这周|这一周|这个星期", RegexOptions.Compiled), (_, n) => WeekOf(n)),
        (new Regex(@"上周|上个星期|上星期|上礼拜", RegexOptions.Compiled), (_, n) => WeekOf(n.AddDays(-7))),

        // 月
        (new Regex(@"本月|这个月|当月", RegexOptions.Compiled), (_, n) => MonthOf(n)),
        (new Regex(@"上个月|上月", RegexOptions.Compiled), (_, n) => MonthOf(n.AddMonths(-1))),

        // 年 / 半年 / 季度
        (new Regex(@"今年|本年", RegexOptions.Compiled), (_, n) => YearOf(n)),
        (new Regex(@"去年|上年", RegexOptions.Compiled), (_, n) => YearOf(n.AddYears(-1))),
        (new Regex(@"上半年", RegexOptions.Compiled), (_, n) => HalfYear(n, first: true)),
        (new Regex(@"下半年", RegexOptions.Compiled), (_, n) => HalfYear(n, first: false)),

        // 最近 N 天 / N 个月
        (new Regex(@"最近\s*(\d+)\s*天|近\s*(\d+)\s*天|过去\s*(\d+)\s*天", RegexOptions.Compiled),
            (m, n) => RecentDays(m, n)),
        (new Regex(@"最近\s*(\d+)\s*个?月|近\s*(\d+)\s*个?月", RegexOptions.Compiled),
            (m, n) => RecentMonths(m, n)),

        // 显式年月：2024年 / 2024年3月
        (new Regex(@"(20\d{2})\s*年\s*(\d{1,2})\s*月", RegexOptions.Compiled),
            (m, _) => Month(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))),

        // 季度：2024年Q3 / 第3季度 / 三季度
        (new Regex(@"(20\d{2})\s*年\s*[Qq]\s*([1-4])", RegexOptions.Compiled),
            (m, _) => Quarter(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value))),
        (new Regex(@"第\s*([1-4])\s*季度", RegexOptions.Compiled),
            (m, n) => Quarter(n.Year, int.Parse(m.Groups[1].Value))),
        (new Regex(@"([一二三四])\s*季度", RegexOptions.Compiled),
            (m, n) => Quarter(n.Year, CnDigit(m.Groups[1].Value))),

        // 「2024年」放在季度之后：否则它会先吃掉 "2024年Q3" 里的年份，把季度查询变成全年
        (new Regex(@"(20\d{2})\s*年", RegexOptions.Compiled),
            (m, _) => YearOf(new DateTime(int.Parse(m.Groups[1].Value), 1, 1))),
    ];

    /// <summary>
    /// 解析查询里的时间表达。
    ///
    /// <para>返回 <c>Range</c>（无时间词时为 null）与 <c>Text</c>（剥掉时间词后的检索串）。</para>
    /// <para>只取**第一个**命中的时间词 —— 多个时间词叠加的语义（"去年3月到今年5月"）
    /// 远超"按时间过滤"能表达的范围，硬猜会给出错误结果，不如不认。</para>
    /// </summary>
    public static (TimeRange? Range, string Text) Parse(string? query, DateTime? now = null)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return (null, "");

        var today = now ?? DateTime.Now;

        // 循环剥离：一条查询里可能有两个时间词（「去年3月到今年5月」）。
        // range 只取**第一个**（区间语义不在能力范围内，硬猜会给出错误结果），
        // 但后续的时间词也要从检索串里剥掉 —— 留着就是一堆单字噪音。
        string rest = q;
        TimeRange? first = null;

        for (int guard = 0; guard < 4; guard++)
        {
            bool hit = false;

            foreach (var (pattern, build) in Rules)
            {
                var m = pattern.Match(rest);
                if (!m.Success) continue;

                var range = build(m, today);
                if (range is null) continue;

                first ??= range;

                rest = (rest[..m.Index] + " " + rest[(m.Index + m.Length)..]).Trim();
                rest = Regex.Replace(rest, @"\s{2,}", " ");

                // 剥掉时间词后常留下悬空的助词（「上周**的**登录超时」→「的登录超时」）。
                // 这些单字进 FTS 只会污染 token，顺手去掉。
                rest = rest.TrimStart('的', '里', '内', '中', '，', ',', '、', ':', '：', ' ', '\t').Trim();

                hit = true;
                break;   // 从头再扫一遍：长词优先，剥完可能露出新的短词
            }

            if (!hit) break;
        }

        if (first is not null) return (first, rest);

        return (null, q);
    }

    // ── 构造器 ──────────────────────────────────────────────────

    private static TimeRange Day(DateTime d)
    {
        var from = d.Date;
        return new TimeRange(from, from.AddDays(1).AddTicks(-1));
    }

    private static TimeRange WeekOf(DateTime d)
    {
        // 周一为一周之始（中文习惯）
        int offset = ((int)d.DayOfWeek + 6) % 7;
        var monday = d.Date.AddDays(-offset);
        return new TimeRange(monday, monday.AddDays(7).AddTicks(-1));
    }

    private static TimeRange MonthOf(DateTime d) => Month(d.Year, d.Month);

    private static TimeRange Month(int year, int month)
    {
        if (month is < 1 or > 12) return YearOf(new DateTime(year, 1, 1));
        var from = new DateTime(year, month, 1);
        return new TimeRange(from, from.AddMonths(1).AddTicks(-1));
    }

    private static TimeRange YearOf(DateTime d)
    {
        if (d.Year < 1900) return YearOf(DateTime.Now);
        var from = new DateTime(d.Year, 1, 1);
        return new TimeRange(from, from.AddYears(1).AddTicks(-1));
    }

    private static TimeRange HalfYear(DateTime d, bool first)
    {
        var from = new DateTime(d.Year, first ? 1 : 7, 1);
        return new TimeRange(from, from.AddMonths(6).AddTicks(-1));
    }

    private static TimeRange Quarter(int year, int quarter)
    {
        if (quarter is < 1 or > 4) return YearOf(new DateTime(year, 1, 1));
        var from = new DateTime(year, (quarter - 1) * 3 + 1, 1);
        return new TimeRange(from, from.AddMonths(3).AddTicks(-1));
    }

    private static TimeRange? RecentDays(Match m, DateTime now)
    {
        string raw = m.Groups[1].Success ? m.Groups[1].Value
                   : m.Groups[2].Success ? m.Groups[2].Value
                   : m.Groups[3].Value;
        if (!int.TryParse(raw, out int days) || days <= 0) return null;
        if (days > 3650) return null;
        return new TimeRange(now.Date.AddDays(-days + 1), now.Date.AddDays(1).AddTicks(-1));
    }

    private static TimeRange? RecentMonths(Match m, DateTime now)
    {
        string raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        if (!int.TryParse(raw, out int months) || months <= 0) return null;
        if (months > 120) return null;
        return new TimeRange(now.Date.AddMonths(-months), now.Date.AddDays(1).AddTicks(-1));
    }

    private static int CnDigit(string s) => s switch
    {
        "一" => 1, "二" => 2, "三" => 3, "四" => 4,
        _ => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 1,
    };
}
