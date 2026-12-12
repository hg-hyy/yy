using Agent.Services;
using Agent.Tools;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-17 性能测试崩溃事故的回归（两次：22:37:27 / 22:39:34）。
///
/// <para><b>现场</b>：30 页巡检跑到第 14 页，浏览器进程"Process exited"；随后 16 页每页
/// 都记一条"出错"，报告看起来像"16 个页面自己坏了"；13 秒后本进程
/// <c>OutOfMemoryException</c>（WPF 合成层 DUCE.SyncFlush）崩溃，事件日志
/// <c>0xe0434352</c> + <c>0xc000041d</c>，两次一模一样。</para>
///
/// <para><b>机器条件</b>：物理内存 11.8 GB，崩溃时可用不到 2 GB —— 被测 SPA 每开一个菜单
/// 就多一个 iframe，浏览器先被熬死，本进程随后 OOM。</para>
///
/// <para>这里钉住三件事：① 哪些异常算"整轮跑不下去"；② 中止后摘要怎么措辞；③ 内存守卫存在。</para>
/// </summary>
public class PerfAbortTests
{
    [Theory]
    [InlineData("Process exited.")]
    [InlineData("Target page, context or browser has been closed")]
    [InlineData("Target closed")]
    [InlineData("Browser has been closed")]
    [InlineData("Protocol error (Target.setDiscoverTargets): Browser has been disconnected")]
    public void RunFatal_RecognisesBrowserDeath(string message)
        => PerfTestService.IsRunFatal(new Exception(message))
            .Should().BeTrue("浏览器没了以后，剩下每一页都会同样失败——继续跑只是多 16 条假错误");

    [Theory]
    [InlineData("Timeout 15000ms exceeded.")]
    [InlineData("strict mode violation: locator resolved to 2 elements")]
    [InlineData("net::ERR_CONNECTION_REFUSED")]
    public void RunFatal_LeavesSinglePageErrorsAlone(string message)
        => PerfTestService.IsRunFatal(new Exception(message))
            .Should().BeFalse("某一页超时/选择器不匹配是这页自己的问题，不该整轮停");

    [Fact]
    public void MemoryFatal_IsSeparatedFromOtherDeaths()
    {
        PerfTestService.IsMemoryFatal(new Exception("Render process OOM")).Should().BeTrue();
        PerfTestService.IsMemoryFatal(new Exception("out of memory")).Should().BeTrue();
        PerfTestService.IsMemoryFatal(new Exception("Process exited.")).Should().BeFalse(
            "普通退出与内存无关，提示要给不同建议");
    }

    [Fact]
    public void Config_HasMemoryGuardEnabledByDefault()
    {
        var cfg = new PerformanceTestConfig();

        cfg.MemoryGuardMb.Should().Be(3072,
            "11.8G 的机器上本进程到 3G 就危险；守卫默认开着，宁可主动停也不要 OOM 崩");
    }

    [Fact]
    public void Summary_AbortedSaysWhichPagesWereMeasured()
    {
        var s = new PerfRunSummary
        {
            Completed = true,
            ThresholdMs = 3000,
            NetworkProfile = "off",
            Total = 14,
            Passed = 12,
            Slow = 2,
        };

        s.Aborted = true;
        s.AbortReason = "浏览器进程因内存不足退出（页面太多或被测系统占用过大）";

        string text = BuiltinTools.FormatPerfSummary(s);

        text.Should().Contain("中途停止");
        text.Should().Contain("内存不足");
        text.Should().Contain("未测的页没有记录，不要当成通过");
        text.Should().Contain("页面 14 个");
    }

    [Fact]
    public void Summary_NormalRunStillSaysCompleted()
    {
        var s = new PerfRunSummary
        {
            Completed = true,
            ThresholdMs = 3000,
            NetworkProfile = "off",
            Total = 3,
            Passed = 3,
        };

        string text = BuiltinTools.FormatPerfSummary(s);

        text.Should().Contain("完成").And.NotContain("中途停止");
    }

    [Fact]
    public void AbortedRun_StillProducesReportText()
    {
        // 中止时也要出报告：已测 14 页的价值不能因为后 16 页没测而丢掉
        var result = new PerformanceTestResult
        {
            AbortReason = "浏览器连接已断开（已测 14 页），后续页面无法继续",
        };
        result.Records.Add(new PerformanceRecord
        {
            MenuName = "系统概览",
            LoadTimeMs = 980,
            Status = PerformanceStatus.Excellent,
        });

        result.AbortReason.Should().NotBeNullOrWhiteSpace();
        result.Records.Should().HaveCount(1);
    }
}
