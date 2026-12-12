using System.Xml.Linq;
using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 报告取数的三道闸（2026-11-20）。
///
/// <para><b>背景</b>：真机上一份 34 条的报告，产品只解析出 **10 条**，并且取的是
/// "第一份别人的报告" —— 于是 2 个危急 + 最高 CVSS 10.0 被显示成「1 个中危 / 风险中危」。
/// 三个原因叠在一起，每个都不报错：</para>
/// <list type="number">
/// <item>命令用了 `get_reports`（复数）→ gsad 忽略 `report_id`，回 100 份报告；</item>
/// <item>`details="1"` 才带明细；</item>
/// <item>`filter="rows=-1 min_qod=0"` 缺一不可（否则默认分页 10 条 / 低 QoD 被滤掉）。</item>
/// </list>
/// </summary>
public class GvmReportFetchTests
{
    private static string Repo(params string[] p) => Path.Combine([TestRepo.Root(), .. p]);

    private static string ServiceCode()
        => File.ReadAllText(Repo("src", "Tools", "Services", "GvmService.cs"));

    // ── 命令形态（静态契约，防被"优化"回去）──────────────────────────

    [Fact]
    public void GetReport_UsesSingularCommand_NotPlural()
    {
        var code = ServiceCode();

        int start = code.IndexOf("public async Task<XDocument> GetReportXmlAsync", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        int end = code.IndexOf("GetFeedVersionAsync", start, StringComparison.Ordinal);
        var body = end > start ? code[start..end] : code[start..];

        body.Should().Contain("<get_report", "必须用单数 get_report —— 复数会忽略 report_id 并回 100 份报告");
        body.Should().NotContain("<get_report report_id=\"{reportId}\" filter=\"rows=-1 min_qod=0\" details=\"1\"/>\n                <get_reports");
    }

    [Fact]
    public void GetReport_HasDetailsAndUnlimitedRowsAndMinQodZero()
    {
        var code = ServiceCode();
        int start = code.IndexOf("public async Task<XDocument> GetReportXmlAsync", StringComparison.Ordinal);
        int end = code.IndexOf("GetFeedVersionAsync", start, StringComparison.Ordinal);
        var body = start >= 0 && end > start ? code[start..end] : code;

        body.Should().Contain("details=\"1\"", "不带 details 只有元信息，没有漏洞明细");
        body.Should().Contain("rows=-1", "默认分页只回 10 条");
        body.Should().Contain("min_qod=0", "默认 QoD 门槛会滤掉低置信度结果（34 条只剩 31）");
    }

    // ── 解析：多份报告混入时按 id 挑 ──────────────────────────────────

    [Fact]
    public void ParseReport_PicksTheRequestedReport_WhenServerReturnsMany()
    {
        // 复刻真机现象：复数命令回了多份报告，只有一份是我们要的
        var doc = XDocument.Parse("""
            <get_reports_response status="200">
              <report id="other-1"><report><scan_end>2026-11-20T01:00:00Z</scan_end>
                <results><result id="x1"><name>别人的漏洞A</name><severity>3.0</severity></result></results>
              </report></report>
              <report id="mine"><report><scan_end>2026-11-20T02:00:00Z</scan_end>
                <results>
                  <result id="v1"><name>我的危急</name><severity>10.0</severity></result>
                  <result id="v2"><name>我的中危</name><severity>5.0</severity></result>
                </results>
              </report></report>
            </get_reports_response>
            """);

        var report = GvmService.ParseReport(doc, "mine");
        Console.WriteLine($"[T] parsed={report.Results.Count} names={string.Join(",", report.Results.Select(r => r.NvtName))}");

        report.Results.Should().HaveCount(2, "要按 report id 挑，不能取第一份（那是别人的报告）");
        report.Results.Should().Contain(r => r.NvtName == "我的危急");
        report.Results.Should().NotContain(r => r.NvtName == "别人的漏洞A");
        report.MaxScore.Should().Be(10.0f);
        report.RiskLevel.Should().Be("危急");
    }

    // ── 自证：服务端说 N 条，只解析到 M 条 ────────────────────────────

    [Fact]
    public void ExpectedCount_ComesFromResultCountFull()
    {
        var doc = XDocument.Parse("""
            <get_report_response status="200">
              <report id="r1"><report>
                <scan_end>2026-11-20T02:00:00Z</scan_end>
                <result_count><full>34</full><filtered>34</filtered></result_count>
                <results><result id="v1"><name>a</name><severity>5.0</severity></result></results>
              </report></report>
            </get_report_response>
            """);

        var report = GvmService.ParseReport(doc, "r1");

        report.ExpectedResultCount.Should().Be(34);
        report.Results.Should().HaveCount(1);
        report.ResultsMayBeIncomplete.Should().BeTrue("1 < 34 ⇒ 必须能自证不完整");
    }

    [Fact]
    public void ExpectedCount_LegacyTextResultCount_StillParsed()
    {
        // 老版本没有 <full> 子元素，数字直接在元素文本里
        var doc = XDocument.Parse("""
            <get_reports_response><report id="r1"><report>
              <result_count>12</result_count>
              <results/>
            </report></report></get_reports_response>
            """);

        GvmService.ParseReport(doc, "r1").ExpectedResultCount.Should().Be(12);
    }

    [Fact]
    public void CompleteReport_IsNotFlaggedIncomplete()
    {
        var doc = XDocument.Parse("""
            <get_report_response><report id="r1"><report>
              <scan_end>2026-11-20T02:00:00Z</scan_end>
              <result_count><full>2</full></result_count>
              <results>
                <result id="1"><name>a</name><severity>9.0</severity></result>
                <result id="2"><name>b</name><severity>5.0</severity></result>
              </results>
            </report></report></get_report_response>
            """);

        var r = GvmService.ParseReport(doc, "r1");
        r.ResultsMayBeIncomplete.Should().BeFalse();
        r.TotalCount.Should().Be(2);
    }

    // ── 计数与风险等级 ────────────────────────────────────────────────

    [Fact]
    public void CountsAndRisk_AreDerivedFromParsedResults()
    {
        var report = new GvmScanReport
        {
            ScanEnd = DateTime.Now,
            Results =
            [
                new() { NvtName = "c", SeverityScore = 10f, Severity = GvmSeverity.Critical },
                new() { NvtName = "h", SeverityScore = 8f,  Severity = GvmSeverity.High },
                new() { NvtName = "m", SeverityScore = 5f,  Severity = GvmSeverity.Medium },
                new() { NvtName = "l", SeverityScore = 2f,  Severity = GvmSeverity.Low },
                new() { NvtName = "g", SeverityScore = 0f,  Severity = GvmSeverity.Log },
            ],
        };

        (report.CriticalCount + report.HighCount + report.MediumCount + report.LowCount + report.LogCount)
            .Should().Be(report.TotalCount, "各级别之和必须等于总数，否则报告会自相矛盾");
        report.RiskLevel.Should().Be("危急");
        report.MaxScore.Should().Be(10f);
    }

    [Fact]
    public void SuppressedResults_AreExcludedFromCounts()
    {
        // 误报是被"搬运"到另一个列表，不参与计数 —— 否则修完误报数字不降
        var report = new GvmScanReport
        {
            ScanEnd = DateTime.Now,
            Results = [new() { NvtName = "真漏洞", SeverityScore = 9f, Severity = GvmSeverity.Critical }],
            SuppressedResults = [new() { NvtName = "误报", SeverityScore = 7f, Severity = GvmSeverity.High }],
        };

        report.TotalCount.Should().Be(1);
        report.HighCount.Should().Be(0);
        report.SuppressedCount.Should().Be(1);
    }

    // ── 报告正文（文案也是契约）─────────────────────────────────────

    private static GvmScanReport SampleReport(int n, bool withExpected = false)
    {
        var results = Enumerable.Range(1, n).Select(i => new GvmNvtResult
        {
            NvtName = $"漏洞{i}",
            Host = "10.0.0.5",
            Port = "443/tcp",
            SeverityScore = i % 10 + 0.5f,
            Severity = i % 10 >= 9 ? GvmSeverity.Critical : GvmSeverity.Medium,
        }).ToList();

        return new GvmScanReport
        {
            TaskName = "T",
            ScanStart = DateTime.Now.AddMinutes(-5),
            ScanEnd = DateTime.Now,
            ScannedHosts = ["10.0.0.5"],
            Results = results,
            ExpectedResultCount = withExpected ? n + 5 : 0,
        };
    }

    [Fact]
    public void DetailedReport_SaysItIsOnlyTopN()
    {
        var text = Tools.Services.SecurityScanTools.BuildDetailedReport(SampleReport(34), 20);

        text.Should().Contain("共 34 条", "总计 34 配 20 行表格，必须说清是前 20");
        text.Should().Contain("前 20 条");
    }

    [Fact]
    public void DetailedReport_WarnsWhenResultsLookIncomplete()
    {
        var text = Tools.Services.SecurityScanTools.BuildDetailedReport(SampleReport(34, withExpected: true), 20);

        text.Should().Contain("结果可能不完整",
            "服务端声明 39 条只解析到 34 条时必须告警，不能让人以为就这些");
        text.Should().Contain("至少");
    }

    [Fact]
    public void Summary_CountsMatchTotals()
    {
        var text = Tools.Services.SecurityScanTools.BuildScanSummary(SampleReport(10));
        text.Should().Contain("| 10 |", "总计列应等于结果条数");
    }
}
