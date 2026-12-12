using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 漏洞台账（2026-11-19）：跨轮比对"新增 / 仍存在 / 已修复"。
///
/// <para>这里每个错法都不会报错，只会让数字变得"好看"或"难看"：
/// 去重键带了主机 → 5 台机器算 5 条；空报告参与比对 → 整批被标成已修复。
/// 两种都会让人做出错误决定，所以判据必须钉住。</para>
/// </summary>
public class VulnLedgerTests
{
    private static GvmNvtResult Vuln(string name, string host = "10.0.0.5",
        string port = "443/tcp", float score = 7.5f, string cve = "CVE-2026-0001") => new()
    {
        NvtName = name,
        Host = host,
        Port = port,
        SeverityScore = score,
        Severity = score >= 9 ? GvmSeverity.Critical : score >= 7 ? GvmSeverity.High : GvmSeverity.Medium,
        CveIds = cve,
    };

    [Fact]
    public void DedupKey_IgnoresHost_SoSameVulnOnFiveMachinesIsOneEntry()
    {
        string a = VulnLedger.DedupKey(Vuln("证书过期", host: "10.0.0.5"));
        string b = VulnLedger.DedupKey(Vuln("证书过期", host: "10.0.0.9"));

        a.Should().Be(b, "键不含主机：同一个漏洞在多台机器上算一条（并出「哪几台有」）");
    }

    [Fact]
    public void DedupKey_SeparatesByPortAndCve()
    {
        string p443 = VulnLedger.DedupKey(Vuln("证书过期", port: "443/tcp"));
        string p8443 = VulnLedger.DedupKey(Vuln("证书过期", port: "8443/tcp"));
        string other = VulnLedger.DedupKey(Vuln("证书过期", cve: "CVE-2026-9999"));

        p443.Should().NotBe(p8443, "同机两个端口命中同一缺陷算两条");
        p443.Should().NotBe(other, "CVE 不同就是不同漏洞");
    }

    [Fact]
    public void DedupKey_FallsBackToDescription_WhenNameMissing()
    {
        // NVT/nmap 有相当一部分条目只有描述没有标题；用等级兜底会把不同条目挤成一条
        var a = new GvmNvtResult { Description = "Weak certificate on port 443", Port = "443/tcp" };
        var b = new GvmNvtResult { Description = "Open resolver detected", Port = "53/udp" };

        VulnLedger.DedupKey(a).Should().NotBe(VulnLedger.DedupKey(b));
    }

    [Fact]
    public void Compare_FirstRun_EverythingIsNew()
    {
        var (added, still, fixedUp) = VulnLedger.Compare(
            [Vuln("A"), Vuln("B", port: "22/tcp")], [], DateTime.Now);

        added.Should().HaveCount(2);
        still.Should().BeEmpty();
        fixedUp.Should().BeEmpty();
    }

    [Fact]
    public void Compare_SecondRun_SplitsIntoStillOpenAndFixed()
    {
        var now = new DateTime(2026, 11, 19, 10, 0, 0);
        var first = VulnLedger.Compare([Vuln("A"), Vuln("B", port: "22/tcp")], [], now).New;
        var ledger = VulnLedger.Merge([], (first, [], []));

        // 第二轮只扫到 A（B 修好了）
        var (added, still, fixedUp) = VulnLedger.Compare([Vuln("A")], ledger, now.AddDays(7));

        added.Should().BeEmpty();
        still.Should().ContainSingle().Which.Name.Should().Be("A");
        fixedUp.Should().ContainSingle().Which.Name.Should().Be("B");
        fixedUp[0].FixedAt.Should().Be(now.AddDays(7), "「哪天修的」必须留得住");
    }

    [Fact]
    public void Compare_FixedThenReappears_CountsAsNew_NotSilentlyReopened()
    {
        var now = new DateTime(2026, 11, 19, 10, 0, 0);
        var round1 = VulnLedger.Compare([Vuln("A")], [], now).New;
        var l1 = VulnLedger.Merge([], (round1, [], []));

        var round2 = VulnLedger.Compare([], l1, now.AddDays(1));   // 修好了
        var l2 = VulnLedger.Merge(l1, round2);
        l2.Single().Status.Should().Be(VulnLedgerStatus.Fixed);

        var round3 = VulnLedger.Compare([Vuln("A")], l2, now.AddDays(2));  // 又出现
        round3.New.Should().ContainSingle("复发按新增算，不能悄悄改回「未修复」——那会让「修了又坏」看不出来");
    }

    [Fact]
    public void Merge_KeepsFixedHistory_DoesNotDelete()
    {
        var now = DateTime.Now;
        var first = VulnLedger.Compare([Vuln("A"), Vuln("B", port: "22/tcp")], [], now).New;
        var l1 = VulnLedger.Merge([], (first, [], []));

        var r2 = VulnLedger.Compare([Vuln("A")], l1, now.AddDays(1));
        var l2 = VulnLedger.Merge(l1, r2);

        l2.Should().HaveCount(2, "已修复的条目要留着，「哪天修的」才查得到");
        l2.Should().Contain(e => e.Status == VulnLedgerStatus.Fixed);
    }

    [Fact]
    public void Merge_AccumulatesHosts_SoReportCanSayWhichMachinesHadIt()
    {
        var now = DateTime.Now;
        var r1 = VulnLedger.Compare([Vuln("A", host: "10.0.0.5")], [], now).New;
        var l1 = VulnLedger.Merge([], (r1, [], []));

        var r2 = VulnLedger.Compare([Vuln("A", host: "10.0.0.9")], l1, now.AddDays(1));

        var entry = r2.StillOpen.Single();
        entry.Hosts.Should().Contain("10.0.0.5").And.Contain("10.0.0.9",
            "同一个漏洞出现在两台机器上，要并出「哪几台有」");
    }

    // ── Store：范围隔离 + 空报告保护 ─────────────────────────────────

    [Fact]
    public void Store_DoesNotCompareAcrossScopes_OtherwiseOtherHostsLookFixed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ledger-" + Guid.NewGuid().ToString("N")[..8]);
        VulnLedgerStore.RootOverride = dir;
        try
        {
            var store = new VulnLedgerStore();
            var now = DateTime.Now;

            // 目标 A 扫出 2 条
            store.Update("target-A", [Vuln("A"), Vuln("B", port: "22/tcp")], true, now);

            // 目标 B 只扫出 1 条 —— 不能把 A 的 B 漏洞标成已修复
            store.Update("target-B", [Vuln("C", port: "8080/tcp")], true, now.AddDays(1));

            var a = store.Load("target-A");
            a.Should().HaveCount(2);
            a.Should().OnlyContain(e => e.Status == VulnLedgerStatus.Open,
                "扫的是另一台机器，跟这个目标的修复情况无关");
        }
        finally
        {
            VulnLedgerStore.RootOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Store_EmptyReport_DoesNotMarkEverythingFixed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ledger2-" + Guid.NewGuid().ToString("N")[..8]);
        VulnLedgerStore.RootOverride = dir;
        try
        {
            var store = new VulnLedgerStore();
            var now = DateTime.Now;

            store.Update("t1", [Vuln("A"), Vuln("B", port: "22/tcp")], true, now);

            // 扫描失败/报告未完成：没有扫到任何主机
            var diff = store.Update("t1", [], hasScanScope: false, now.AddDays(1));

            diff.Fixed.Should().BeEmpty("没扫到东西不等于漏洞修好了");
            store.Load("t1").Should().OnlyContain(e => e.Status == VulnLedgerStatus.Open);
        }
        finally
        {
            VulnLedgerStore.RootOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Store_PersistsAcrossInstances()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ledger3-" + Guid.NewGuid().ToString("N")[..8]);
        VulnLedgerStore.RootOverride = dir;
        try
        {
            new VulnLedgerStore().Update("t9", [Vuln("A")], true, DateTime.Now);

            new VulnLedgerStore().Load("t9").Should().ContainSingle("必须真的落盘，不是只在内存");
        }
        finally
        {
            VulnLedgerStore.RootOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
