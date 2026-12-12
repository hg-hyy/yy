using System.Xml.Linq;
using Core.Models;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 误报清单 + 报告解析的边界（2026-11-19）。
///
/// <para>这里每条断言对应一个**不报错的错**：误报免多了把真漏洞吞掉、免少了让数字虚高、
/// 报告没写完被读成"0 漏洞"。三者都不会抛异常，只能靠判据钉住。</para>
/// </summary>
public class SecurityFindingTests
{
    // ── 误报清单判据 ──────────────────────────────────────────────────

    [Fact]
    public void NameMatch_IsExact_TrimAndCaseInsensitive()
    {
        var entries = new[] { "  Weak Password  ", "SSL/TLS: Certificate Expired" };

        SecurityFalsePositives.Contains(entries, "weak password").Should().BeTrue("裁空白 + 忽略大小写");
        SecurityFalsePositives.Contains(entries, "  SSL/TLS: Certificate Expired ").Should().BeTrue();
    }

    [Fact]
    public void NameMatch_IsNotFuzzy_OtherwiseRealVulnsDisappear()
    {
        var entries = new[] { "Weak Password" };

        // 「包含」匹配会把"Weak Password Policy Not Enforced"一起免掉 —— 而它往往是真漏洞
        SecurityFalsePositives.Contains(entries, "Weak Password Policy Not Enforced").Should().BeFalse();
        SecurityFalsePositives.Contains(entries, "Weak").Should().BeFalse();
    }

    [Fact]
    public void EmptyName_NeverMatches_OtherwiseEverythingIsSuppressed()
    {
        var entries = new[] { "" , "  " };
        SecurityFalsePositives.Contains(entries, "任意漏洞").Should().BeFalse();
        SecurityFalsePositives.Contains(entries, "").Should().BeFalse();
    }

    [Fact]
    public void ValidateForAdd_RejectsEmptyAndDuplicate()
    {
        var entries = new[] { "SSL/TLS: Certificate Expired" };

        SecurityFalsePositives.ValidateForAdd(entries, "   ").Should().NotBeNull("空名等于通配所有漏洞");
        SecurityFalsePositives.ValidateForAdd(entries, "ssl/tls: certificate expired").Should().NotBeNull("重复只是噪音");
        SecurityFalsePositives.ValidateForAdd(entries, "新的一条").Should().BeNull();
    }

    [Fact]
    public void Split_KeepsSuppressedInASeparateList_NotDeleted()
    {
        var results = new List<GvmNvtResult>
        {
            new() { NvtName = "Real Vuln",  SeverityScore = 9.8f, Severity = GvmSeverity.Critical },
            new() { NvtName = "Known FP",   SeverityScore = 7.5f, Severity = GvmSeverity.High },
            new() { NvtName = "Marked FP",  SeverityScore = 5.0f, Severity = GvmSeverity.Medium,
                    IsFalsePositive = true },
        };

        var (kept, suppressed) = SecurityFalsePositives.Split(results, ["known fp"]);

        kept.Should().ContainSingle().Which.NvtName.Should().Be("Real Vuln");
        suppressed.Should().HaveCount(2, "本地清单命中的 + 扫描器自带标记的都要摘出去");

        // 报告要能回答"这条为什么没算" —— 所以是搬运，不是丢弃
        suppressed.Should().Contain(r => r.NvtName == "Known FP");
        suppressed.Should().Contain(r => r.NvtName == "Marked FP");
    }

    // ── Store 落盘 ────────────────────────────────────────────────────

    [Fact]
    public void Store_AddRemoveAndPersist()
    {
        string dir = Path.Combine(Path.GetTempPath(), "fp-store-" + Guid.NewGuid().ToString("N")[..8]);
        FalsePositiveStore.RootOverride = dir;
        try
        {
            var store = new FalsePositiveStore();
            store.Add("SSL/TLS: Certificate Expired").Should().BeNull();
            store.Add("ssl/tls: certificate expired").Should().NotBeNullOrEmpty("重复要拒");

            store.All().Should().ContainSingle();

            // 新实例重新读盘 —— 验证真的落盘了，不是只在内存
            new FalsePositiveStore().All().Should().Contain("SSL/TLS: Certificate Expired");

            store.Remove("SSL/TLS: CERTIFICATE EXPIRED").Should().BeTrue();
            new FalsePositiveStore().All().Should().BeEmpty();
        }
        finally
        {
            FalsePositiveStore.RootOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Store_CorruptFile_ThrowsNothing_AndKeepsEvidence()
    {
        string dir = Path.Combine(Path.GetTempPath(), "fp-bad-" + Guid.NewGuid().ToString("N")[..8]);
        FalsePositiveStore.RootOverride = dir;
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "false-positives.json"), "{ 这不是 json");

            var store = new FalsePositiveStore();
            store.All().Should().BeEmpty("读坏不能把安全页搞崩");

            // 坏文件要留证据，否则下次写入就把它覆盖了，查不出为什么清单突然空了
            Directory.GetFiles(dir, "*.bad-*").Should().ContainSingle();
        }
        finally
        {
            FalsePositiveStore.RootOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ── GSA 响应剥壳（本次修的真 bug）────────────────────────────────

    [Fact]
    public void GsaEnvelope_IsStripped_OtherwisePollingSaysTaskMissing()
    {
        // gsad 把真正的 *_response 包在 <envelope> 里。不剥壳时 GvmService 的
        // doc.Root.Element("task") 恒为 null ⇒ 轮询抛"任务不存在"，报告解析成 0 条，
        // 两种都不报错 —— 一个像任务丢了，一个像机器很干净。
        const string body = """
            <envelope>
              <version>22.4</version>
              <get_tasks_response status="200" status_text="OK">
                <task id="t1"><name>扫描</name><status>Running</status><progress>42</progress></task>
              </get_tasks_response>
            </envelope>
            """;

        var doc = GsaGmpClient.NormalizeResponse(body);

        doc.Root!.Name.LocalName.Should().Be("get_tasks_response");
        doc.Root.Element("task").Should().NotBeNull();
        doc.Root.Element("task")!.Element("progress")!.Value.Should().Be("42");
    }

    [Fact]
    public void GsaEnvelope_LeavesPlainResponseUntouched()
    {
        const string body = """<get_tasks_response status="200"><task id="t1"/></get_tasks_response>""";

        var doc = GsaGmpClient.NormalizeResponse(body);
        doc.Root!.Name.LocalName.Should().Be("get_tasks_response");
    }

    [Fact]
    public void GsaEnvelope_GetReportsAlsoStripped()
    {
        const string body = """
            <envelope><get_reports_response status="200">
              <report id="r1"><report><scan_end>2026-11-19T10:00:00Z</scan_end>
                <results><result id="x1"><name>a</name></result></results></report></report>
            </get_reports_response></envelope>
            """;

        var doc = GsaGmpClient.NormalizeResponse(body);
        doc.Root!.Name.LocalName.Should().Be("get_reports_response");
        doc.Root.Element("report").Should().NotBeNull();
    }

    // ── 报告解析 ─────────────────────────────────────────────────────

    [Fact]
    public void ParseReport_TwoLayerShape()
    {
        var doc = XDocument.Parse("""
            <get_reports_response status="200">
              <report id="r1">
                <report>
                  <task id="t1"><name>任务A</name></task>
                  <scan_start>2026-11-19T09:00:00Z</scan_start>
                  <scan_end>2026-11-19T09:30:00Z</scan_end>
                  <host>10.0.0.5</host>
                  <results>
                    <result id="v1"><name>高危项</name><severity>9.1</severity>
                      <host>10.0.0.5</host><port>443/tcp</port>
                      <nvt oid="1.2.3"><name>高危项</name></nvt></result>
                  </results>
                </report>
              </report>
            </get_reports_response>
            """);

        var report = GvmService.ParseReport(doc, "r1");

        report.TaskName.Should().Be("任务A");
        report.IsCompleted.Should().BeTrue();
        report.Results.Should().ContainSingle();
        report.Results[0].Severity.Should().Be(GvmSeverity.Critical);
        report.ScannedHosts.Should().Contain("10.0.0.5");
    }

    [Fact]
    public void ParseReport_OneLayerShape_AlsoWorks()
    {
        // 新版 gvmd 有时不给内层 report。旧解析在这种情况下 inner 退化成外层，
        // 拿不到 results 就当 0 条 —— "报告很干净"，其实只是解析错了。
        var doc = XDocument.Parse("""
            <get_reports_response status="200">
              <report id="r2">
                <scan_start>2026-11-19T09:00:00Z</scan_start>
                <scan_end>2026-11-19T09:10:00Z</scan_end>
                <results><result id="v1"><name>某漏洞</name><severity>5.0</severity></result></results>
              </report>
            </get_reports_response>
            """);

        var report = GvmService.ParseReport(doc, "r2");

        report.Results.Should().ContainSingle();
        report.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void ParseReport_WithoutScanEnd_IsNotCompleted()
    {
        // 扫描还在跑时 get_reports 会给一份没有 scan_end、results 为空的报告。
        // 若按 0 条处理，等于宣布"这台机器很干净" —— 比报错危险得多。
        var doc = XDocument.Parse("""
            <get_reports_response status="200">
              <report id="r3"><report><task id="t1"><name>跑着的任务</name></task>
                <results/></report></report>
            </get_reports_response>
            """);

        var report = GvmService.ParseReport(doc, "r3");

        report.IsCompleted.Should().BeFalse("缺 scan_end 就是没写完");
        report.Results.Should().BeEmpty();
    }

    [Fact]
    public void ParseReport_ReadsFalsePositiveFlag()
    {
        var doc = XDocument.Parse("""
            <get_reports_response><report id="r4"><report>
              <scan_end>2026-11-19T10:00:00Z</scan_end>
              <results>
                <result id="a"><name>误报项</name><severity>0</severity><false_positive/></result>
              </results>
            </report></report></get_reports_response>
            """);

        GvmService.ParseReport(doc, "r4").Results[0].IsFalsePositive.Should().BeTrue();
    }

    // ── 翻译器配置 ───────────────────────────────────────────────────

    [Fact]
    public void TranslatorOptions_ProbeFindsNothing_ReturnsNullNotGuess()
    {
        // 探测失败必须返回 null（由调用方给出"怎么配"），不能猜一个不存在的路径假装能用
        string? old = Environment.GetEnvironmentVariable("OPENVAS_REPORT_CN_DIR");
        try
        {
            Environment.SetEnvironmentVariable("OPENVAS_REPORT_CN_DIR", null);
            var opt = new ReportTranslatorOptions { Dir = "" };
            opt.DescribeMissing().Should().NotBeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENVAS_REPORT_CN_DIR", old);
        }
    }
}
