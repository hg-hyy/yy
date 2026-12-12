using Agent.Services;
using Agent.Tools;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 第 3 步：Lighthouse 可选导出。
///
/// <para>真跑一次 Lighthouse 要连 Chrome + 30 秒，所以这里只验**解析与取舍**：
/// 分数怎么换算、机会项怎么筛（只留 <c>type=opportunity</c> 且能省 &gt;50ms）、
/// 运行报错怎么降级。这三条错了，报告里的评分会"看着像真的"。</para>
/// </summary>
public class LighthouseTests
{
    private const string Sample = """
    {
      "requestedUrl": "http://10.1.1.5:8080/",
      "finalUrl": "http://10.1.1.5:8080/#/dashboard",
      "categories": { "performance": { "id": "performance", "score": 0.87 } },
      "audits": {
        "first-contentful-paint": { "numericValue": 1100.4 },
        "largest-contentful-paint": { "numericValue": 2600.9 },
        "total-blocking-time": { "numericValue": 180 },
        "cumulative-layout-shift": { "numericValue": 0.042 },
        "speed-index": { "numericValue": 3100 },
        "unused-javascript": {
          "title": "减少未使用的 JavaScript",
          "details": { "type": "opportunity", "overallSavingsMs": 1200 }
        },
        "render-blocking-resources": {
          "title": "消除阻塞渲染的资源",
          "details": { "type": "opportunity", "overallSavingsMs": 640 }
        },
        "uses-text-compression": {
          "title": "启用文本压缩",
          "details": { "type": "opportunity", "overallSavingsMs": 30 }
        },
        "font-display": {
          "title": "确保文本在网页字体加载期间保持可见",
          "details": { "type": "table", "overallSavingsMs": 900 }
        },
        "unused-css-rules": {
          "title": "减少未使用的 CSS",
          "details": { "type": "opportunity", "overallSavingsMs": 300 }
        }
      }
    }
    """;

    [Fact]
    public void Parse_ReadsScoreAndMetrics()
    {
        var lh = LighthouseExporter.Parse(Sample);

        lh.Ok.Should().BeTrue();
        lh.Score.Should().BeApproximately(0.87, 0.001);
        lh.Score100.Should().Be(87, "对外展示的是 0~100 的整数分");
        lh.Url.Should().Contain("#/dashboard", "优先用 finalUrl（重定向后的真实地址）");
        lh.FcpMs.Should().BeApproximately(1100.4, 0.1);
        lh.LcpMs.Should().BeApproximately(2600.9, 0.1);
        lh.TbtMs.Should().Be(180);
        lh.Cls.Should().BeApproximately(0.042, 0.0001);
        lh.SpeedIndexMs.Should().Be(3100);
    }

    [Fact]
    public void Parse_KeepsOnlyRealOpportunities_SortedAndCapped()
    {
        var lh = LighthouseExporter.Parse(Sample);

        // uses-text-compression 只省 30ms ⇒ 丢；font-display 是 table 类型 ⇒ 丢
        lh.Opportunities.Should().HaveCount(3);
        lh.Opportunities.Select(o => o.SavingsMs).Should().BeInDescendingOrder();
        lh.Opportunities[0].Title.Should().Be("减少未使用的 JavaScript");
        lh.Opportunities[0].SavingsMs.Should().Be(1200);
    }

    [Fact]
    public void Parse_RuntimeError_BecomesFailureWithReason()
    {
        const string json = """
        {
          "runtimeError": { "code": "ERRORED_DOCUMENT_REQUEST", "message": "DNS_FAILURE" },
          "categories": { "performance": { "score": 0 } }
        }
        """;

        var lh = LighthouseExporter.Parse(json);

        lh.Ok.Should().BeFalse("runtimeError 时分数没有意义，不能被当成「0 分」展示");
        lh.Error.Should().Contain("DNS_FAILURE");
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("不是 json")]
    public void Parse_Garbage_ReturnsFailure_NotThrow(string? json)
    {
        var lh = LighthouseExporter.Parse(json);

        lh.Ok.Should().BeFalse();
        lh.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Parse_NullScore_IsZero_NotCrash()
    {
        const string json = """
        { "categories": { "performance": { "score": null } }, "audits": {} }
        """;

        var lh = LighthouseExporter.Parse(json);

        lh.Ok.Should().BeTrue();
        lh.Score100.Should().Be(0);
    }

    [Fact]
    public void Summary_PrintsLighthouseBlock_AndFailureIsHonest()
    {
        var ok = new PerfRunSummary
        {
            Completed = true,
            ThresholdMs = 3000,
            Total = 1,
            Passed = 1,
            NetworkProfile = "off",
            Lighthouse = LighthouseExporter.Parse(Sample),
        };

        var text = BuiltinTools.FormatPerfSummary(ok);
        text.Should().Contain("Lighthouse 性能分 87/100");
        text.Should().Contain("可优化：减少未使用的 JavaScript");

        var bad = new PerfRunSummary
        {
            Completed = true,
            ThresholdMs = 3000,
            Total = 1,
            Passed = 1,
            Lighthouse = LighthouseSummary.Fail("本机没有可用的 Lighthouse"),
        };

        var text2 = BuiltinTools.FormatPerfSummary(bad);
        text2.Should().Contain("未产出评分").And.Contain("本机没有可用的 Lighthouse");

        // 干净页面：评分很好但没有可优化项，必须明说，空着会被当成"没检测"
        var clean = new PerfRunSummary
        {
            Completed = true, ThresholdMs = 3000, Total = 1, Passed = 1,
            Lighthouse = LighthouseExporter.Parse(Sample),
        };
        clean.Lighthouse!.Opportunities.Clear();
        BuiltinTools.FormatPerfSummary(clean).Should().Contain("没有可省 >50ms 的优化项");
    }

    /// <summary>
    /// 用**真实跑出来的** lighthouse 13.6.0 报告（裁剪后）验证解析口径。
    ///
    /// <para>这条存在的理由很具体：上面那些样本是照着我以为的结构写的，
    /// 而真实报告里 `details` 有 9 项是 null、24 项是 table、只有 6 项是 opportunity，
    /// 一个判断写错就会在真机上集体失效而单测全绿。</para>
    ///
    /// <para>同时钉住一个容易误导的现象：**干净页面上所有 opportunity 的可省毫秒都是 0**
    /// ⇒ 机会项会是空列表。这时不能说"没有发现"，要明确告诉用户"没有值得改的"。</para>
    /// </summary>
    [Fact]
    public void Parse_RealLighthouseReport_WorksAndYieldsNoNoisyOpportunities()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "lighthouse-13.6-sample.json");
        File.Exists(path).Should().BeTrue("夹具应随测试项目复制到输出目录");

        var lh = LighthouseExporter.Parse(File.ReadAllText(path));

        lh.Ok.Should().BeTrue();
        lh.Score.Should().BeApproximately(0.96, 0.01);
        lh.LcpMs.Should().BeGreaterThan(0);
        lh.TbtMs.Should().BeApproximately(211.5, 1);
        lh.Url.Should().Contain("127.0.0.1");

        // 真实报告里 6 个 opportunity 项的 overallSavingsMs 全是 0（页面很干净）⇒ 一条都不该留下
        lh.Opportunities.Should().BeEmpty("可省 0ms 的项列出来只是噪音");
    }

    // ── 评分目标怎么定（2026-11-17：目标可指定）──────────────────────

    [Fact]
    public void PickTarget_ExplicitConfigWins()
    {
        var records = new List<PerformanceRecord>
        {
            new() { MenuName = "慢页", LoadTimeMs = 9000, PageUrl = "http://sut/#/slow" },
        };

        LighthouseExporter.PickTarget(records, "  http://sut/login  ", "http://sut/shell")
            .Should().Be("http://sut/login", "显式填了就必须测它，不能自作聪明换成最慢页");
    }

    [Fact]
    public void PickTarget_DefaultsToSlowestNonErrorPage()
    {
        var records = new List<PerformanceRecord>
        {
            new() { MenuName = "快页", LoadTimeMs = 400, PageUrl = "http://sut/#/a" },
            new() { MenuName = "慢页", LoadTimeMs = 5000, PageUrl = "http://sut/#/b" },
            new() { MenuName = "出错页", LoadTimeMs = 99000, PageUrl = "http://sut/#/err",
                    Status = PerformanceStatus.Error },
            new() { MenuName = "没地址", LoadTimeMs = 8000, PageUrl = "" },
        };

        LighthouseExporter.PickTarget(records, "", "http://sut/shell")
            .Should().Be("http://sut/#/b", "出错页的耗时没有意义，不能拿它当评分目标；没地址的也不行");
    }

    [Fact]
    public void PickTarget_FallsBack_WhenNothingRecorded()
    {
        LighthouseExporter.PickTarget(new List<PerformanceRecord>(), null, "http://sut/shell")
            .Should().Be("http://sut/shell");

        LighthouseExporter.PickTarget(null, null, null).Should().Be("");
    }

    [Fact]
    public void RedactedUrl_IsRecognised()
    {
        LighthouseExporter.LooksLikeRedactedUrl("[URL_1]").Should().BeTrue();
        LighthouseExporter.LooksLikeRedactedUrl("[IP_2]").Should().BeTrue();
        LighthouseExporter.LooksLikeRedactedUrl("http://10.1.1.5:8080/").Should().BeFalse();
        LighthouseExporter.LooksLikeRedactedUrl("").Should().BeFalse();
        LighthouseExporter.LooksLikeRedactedUrl(null).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_EmptyUrl_FailsFast_WithoutTouchingNode()
    {
        // 没有地址就别去拉起进程——空跑一次要 30 秒，而结论一定是"测不了"
        var task = LighthouseExporter.RunAsync("", timeoutSec: 5);
        var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2)));
        finished.Should().BeSameAs(task, "空地址必须立即返回");
        var result = await task;
        result.Ok.Should().BeFalse();
        result.Error.Should().Contain("没有可测的地址");
    }

    [Fact]
    public void ResolveCommand_PrefersEnvOverride()
    {
        string? keep = Environment.GetEnvironmentVariable("TESTSTUDIO_LIGHTHOUSE");
        try
        {
            Environment.SetEnvironmentVariable("TESTSTUDIO_LIGHTHOUSE", @"C:\tools\lighthouse.cmd");
            LighthouseExporter.ResetProbeCacheForTests();

            LighthouseExporter.ResolveCommand().Should().Be(@"C:\tools\lighthouse.cmd",
                "代理受限环境只能用显式指定的路径");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TESTSTUDIO_LIGHTHOUSE", keep);
            LighthouseExporter.ResetProbeCacheForTests();
        }
    }
}
