using Agent.Services;
using Agent.Tools;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 性能测试第 2 步：Web Vitals 采集 + 网络档 + 基线回归。
///
/// <para>这三块都是"跑起来才知道对不对"的东西，所以把**纯逻辑**拆出来测：
/// 采集用真实的性能条目 JSON（从 Chrome 抓的形状）喂 <see cref="PerfVitalsCollector.Parse"/>；
/// 档位只测名称解析（真限速要浏览器，没法在单测里验）；
/// 基线测"什么算回归"这条判据——它是唯一会天天报警的地方。</para>
/// </summary>
public class PerfVitalsTests
{
    // ── ① 采集结果解析 ───────────────────────────────────────────────

    [Fact]
    public void Parse_ReadsAllVitals_FromRealisticPayload()
    {
        const string json = """
        {
          "timeOrigin": 1763000000000.5,
          "now": 4200.25,
          "fcp": 812.4,
          "lcp": 1830.9,
          "lcpTag": "IMG",
          "cls": 0.0412,
          "tbt": 340,
          "dcl": 1500,
          "load": 2300,
          "slowest": [
            { "name": "vendor.8f2a.js", "ms": 1200 },
            { "name": "api/menu/list", "ms": 780 }
          ]
        }
        """;

        var v = PerfVitalsCollector.Parse(json);

        v.Should().NotBeNull();
        v!.FcpMs.Should().BeApproximately(812.4, 0.01);
        v.LcpMs.Should().BeApproximately(1830.9, 0.01);
        v.LcpElement.Should().Be("IMG");
        v.Cls.Should().BeApproximately(0.0412, 0.0001);
        v.TbtMs.Should().Be(340);
        v.DomContentLoadedMs.Should().Be(1500);
        v.LoadEventMs.Should().Be(2300);
        v.SlowestResources.Should().HaveCount(2);
        v.SlowestResources[0].Name.Should().Be("vendor.8f2a.js");
        v.SlowestResources[0].Ms.Should().Be(1200);
    }

    [Fact]
    public void Parse_MissingFields_BecomeZero_NotThrow()
    {
        // SPA 增量场景：没有新文档，就没有 FCP / DCL / load —— 缺字段是正常的
        var v = PerfVitalsCollector.Parse("""{ "lcp": 900, "cls": 0, "tbt": 0 }""");

        v.Should().NotBeNull();
        v!.LcpMs.Should().Be(900);
        v.FcpMs.Should().Be(0);
        v.DomContentLoadedMs.Should().Be(0);
        v.SlowestResources.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("不是 json")]
    [InlineData("{}")]
    public void Parse_EmptyOrGarbage_ReturnsNullOrEmptyObject(string? json)
    {
        var v = PerfVitalsCollector.Parse(json);

        if (json == "{}") v.Should().NotBeNull("空对象是合法 JSON，只是没有指标");
        else v.Should().BeNull();
    }

    [Fact]
    public void Vitals_GoodnessFlags_FollowWebVitalsThresholds()
    {
        var good = new WebVitals { LcpMs = 2000, Cls = 0.05, TbtMs = 150 };
        good.IsLcpGood.Should().BeTrue();
        good.IsClsGood.Should().BeTrue();
        good.IsTbtGood.Should().BeTrue();

        var bad = new WebVitals { LcpMs = 5000, Cls = 0.3, TbtMs = 900 };
        bad.IsLcpGood.Should().BeFalse();
        bad.IsClsGood.Should().BeFalse();
        bad.IsTbtGood.Should().BeFalse();

        // 没采到 LCP 不能算"好"，也不能算"差"——标记为 false，展示时写"—"
        new WebVitals().IsLcpGood.Should().BeFalse();
    }

    // ── ② 网络档 ───────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("不限速")]
    public void Resolve_OffMeansNoThrottle(string? name)
        => PerfNetworkThrottle.Resolve(name).Should().BeNull();

    [Theory]
    [InlineData("4g", 20)]
    [InlineData("4G", 20)]
    [InlineData(" 3g ", 150)]
    [InlineData("slow3g", 400)]
    public void Resolve_KnownProfiles_AreCaseAndSpaceInsensitive(string name, int latency)
    {
        var p = PerfNetworkThrottle.Resolve(name);

        p.Should().NotBeNull();
        p!.LatencyMs.Should().Be(latency);
    }

    [Fact]
    public void Resolve_UnknownProfile_ReturnsNull_SoCallersCanReject()
    {
        PerfNetworkThrottle.Resolve("5g").Should().BeNull("不认识的档位不能猜成默认值");
        PerfNetworkThrottle.DescribeAll().Should().Contain("off").And.Contain("slow3g");
    }

    [Fact]
    public void Profile_ConvertsKbpsToBytesPerSecond()
    {
        var p = PerfNetworkThrottle.Resolve("3g")!;

        // CDP 的 throughput 单位是 bytes/s，填 kbps 会快 8 倍——这条钉住换算
        p.DownBytesPerSec.Should().BeApproximately(1638 * 1024 / 8d, 0.1);
        p.UpBytesPerSec.Should().BeApproximately(750 * 1024 / 8d, 0.1);
    }

    // ── ③ 基线：什么算回归 ───────────────────────────────────────────

    [Fact]
    public void IsRegression_NeedsBothRatioAndAbsoluteDelta()
    {
        // +10% 且 +50ms 以上才算
        PerfBaselineStore.IsRegression(1000, 1100, out _).Should().BeTrue();
        PerfBaselineStore.IsRegression(1000, 1040, out _).Should().BeFalse("比例到 10% 但只多了 40ms，是噪声");
        PerfBaselineStore.IsRegression(600, 660, out _).Should().BeTrue("60ms 绝对增量刚好过线");
        PerfBaselineStore.IsRegression(600, 650, out _).Should().BeFalse("+8% 不到比例");
        PerfBaselineStore.IsRegression(1000, 900, out _).Should().BeFalse("变快不是回归");
        PerfBaselineStore.IsRegression(0, 9999, out _).Should().BeFalse("没有基线值不能判");
    }

    [Fact]
    public void Compare_ReportsRegressions_AndIgnoresNewAndErroredPages()
    {
        var baseline = new PerfBaselineFile
        {
            Entries =
            {
                ["报表中心"] = new PerfBaselineEntry { LoadMs = 1000, LcpMs = 1500 },
                ["工单详情"] = new PerfBaselineEntry { LoadMs = 800, LcpMs = 900 },
                ["监控大盘"] = new PerfBaselineEntry { LoadMs = 2000, LcpMs = 1800 },
            }
        };

        var current = new List<PerformanceRecord>
        {
            Record("报表中心", 1400, lcp: 2100),        // 加载 +40% / LCP +40% ⇒ 两条
            Record("工单详情", 830, lcp: 910),          // 都在噪声内 ⇒ 无
            Record("监控大盘", 5000, lcp: 0),           // 出错页 ⇒ 跳过
            Record("新页面", 9000, lcp: 9000),          // 没有基线 ⇒ 跳过
        };
        current[2].Status = PerformanceStatus.Error;

        var regs = PerfBaselineStore.Compare(baseline, current);

        regs.Should().HaveCount(2, "同一页面的加载与 LCP 各算一条");
        regs.Should().OnlyContain(r => r.Name == "报表中心");
        regs.Select(r => r.Metric).Should().BeEquivalentTo(new[] { "加载", "LCP" });
        regs.Should().BeInDescendingOrder(r => r.DeltaPercent);
    }

    [Fact]
    public void Compare_WithoutLcpBaseline_DoesNotReportLcp()
    {
        var baseline = new PerfBaselineFile
        {
            Entries = { ["首页"] = new PerfBaselineEntry { LoadMs = 1000, LcpMs = 0 } }
        };

        var regs = PerfBaselineStore.Compare(baseline,
            new List<PerformanceRecord> { Record("首页", 1100, lcp: 8000) });

        // LCP 基线为 0 = 上次没采到，不能拿 8000 去比（否则每页第一次都比出"回归"）
        regs.Should().OnlyContain(r => r.Metric == "加载");
    }

    [Fact]
    public void Compare_NullBaseline_ReturnsEmpty()
        => PerfBaselineStore.Compare(null, new List<PerformanceRecord> { Record("首页", 5000, 0) })
            .Should().BeEmpty();

    // ── ④ 基线落盘：产品+版本+网络档各一份 ──────────────────────────

    [Fact]
    public void SaveThenLoad_RoundTrips_AndDoesNotCrossProfiles()
    {
        using var tmp = new TempDir();

        var result = new PerformanceTestResult();
        result.Records.Add(Record("首页", 1200, lcp: 1800));
        result.Records.Add(Record("报表", 800, lcp: 900));

        var file = PerfBaselineStore.FromResult(result, "产品A", "V2.0", "3g", 3000);

        PerfBaselineStore.Save(file, tmp.Path).Should().BeTrue();

        var loaded = PerfBaselineStore.Load("产品A", "V2.0", "3g", tmp.Path);
        loaded.Should().NotBeNull();
        loaded!.Entries.Should().HaveCount(2);
        loaded.Entries["首页"].LoadMs.Should().Be(1200);
        loaded.Entries["首页"].LcpMs.Should().Be(1800);
        loaded.NetworkProfile.Should().Be("3g");

        // 换网络档 / 换版本必须是另一份基线——跨档比时长毫无意义
        PerfBaselineStore.Load("产品A", "V2.0", "off", tmp.Path).Should().BeNull();
        PerfBaselineStore.Load("产品A", "V2.1", "3g", tmp.Path).Should().BeNull();
    }

    [Fact]
    public void FromResult_SkipsErroredPages()
    {
        var result = new PerformanceTestResult();
        result.Records.Add(Record("正常页", 1000, 1200));

        var bad = Record("出错页", 0, 0);
        bad.Status = PerformanceStatus.Error;
        result.Records.Add(bad);

        var file = PerfBaselineStore.FromResult(result, "p", "v", "off", 3000);

        file.Entries.Should().ContainKey("正常页");
        file.Entries.Should().NotContainKey("出错页", "出错页的时长没有意义，写进基线会让下次的「变快」成为假象");
    }

    [Fact]
    public void Load_CorruptedFile_ReturnsNull_SoItNeverBlocksARun()
    {
        using var tmp = new TempDir();
        var path = PerfBaselineStore.PathOf("产品A", "V2.0", "off", tmp.Path);
        Directory.CreateDirectory(tmp.Path);
        File.WriteAllText(path, "{ 半截 json");

        PerfBaselineStore.Load("产品A", "V2.0", "off", tmp.Path).Should().BeNull();
    }

    // ── ⑤ 摘要文本：模型真正读到的那几行 ────────────────────────────

    [Fact]
    public void FormatSummary_ShowsProfileRegressionsAndVitals()
    {
        var summary = new PerfRunSummary
        {
            Completed = true,
            ThresholdMs = 3000,
            NetworkProfile = "3g",
            Total = 3,
            Passed = 2,
            Slow = 1,
            P50Ms = 1200,
            P95Ms = 3400,
            MaxMs = 3400,
            Duration = TimeSpan.FromSeconds(90),
            Items =
            {
                new PerfItemSummary { Name = "报表中心", LoadMs = 3400, Status = "超阈值", LcpMs = 2900, Cls = 0.12, TbtMs = 480 },
                new PerfItemSummary { Name = "首页", LoadMs = 900, Status = "通过" },
            },
            Regressions =
            {
                new PerfRegression { Name = "报表中心", Metric = "加载", Previous = 2000, Current = 3400 },
            },
        };

        var text = BuiltinTools.FormatPerfSummary(summary);

        text.Should().Contain("网络档 3g");
        text.Should().Contain("P95 3400ms");
        text.Should().Contain("LCP 2900ms");
        text.Should().Contain("比上次基线变慢");
        text.Should().Contain("报表中心");
        text.Should().Contain("+70%");
    }

    [Fact]
    public void FormatSummary_SaysNoRegressionOnlyWhenProfileIsComparable()
    {
        var off = new PerfRunSummary { Completed = true, ThresholdMs = 3000, Total = 1, Passed = 1, NetworkProfile = "off" };
        BuiltinTools.FormatPerfSummary(off).Should().Contain("无回归");

        // 限速档下没回归 ≠ 和不限速比没变慢，不能给一句"无回归"让人误读
        var throttled = new PerfRunSummary { Completed = true, ThresholdMs = 3000, Total = 1, Passed = 1, NetworkProfile = "3g" };
        BuiltinTools.FormatPerfSummary(throttled).Should().NotContain("无回归").And.Contain("网络档 3g");
    }

    // ── 辅助 ────────────────────────────────────────────────────────

    private static PerformanceRecord Record(string name, long loadMs, double lcp)
        => new()
        {
            MenuName = name,
            LoadTimeMs = loadMs,
            Status = loadMs > 3000 ? PerformanceStatus.Slow : PerformanceStatus.Pass,
            Vitals = lcp > 0 ? new WebVitals { LcpMs = lcp } : null,
        };

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "ts_perf_" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
