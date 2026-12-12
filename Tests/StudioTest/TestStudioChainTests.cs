// ─────────────────────────────────────────────────────────────────────────────
// TestStudioChainTests —— 2026-10-29 全链路强化第二批的回归
//   覆盖：取证基线版本化、站点配置持久化、需求↔用例覆盖矩阵、
//         跨轮固化持久化、断点续跑/分片快照。
// ─────────────────────────────────────────────────────────────────────────────

using Core.Enums;
using Core.Models;
using Core.Reporting;
using FluentAssertions;
using System.IO;
using Xunit;

namespace StudioTest;

public class TestStudioChainTests
{
    private static string TempDir()
        => Path.Combine(Path.GetTempPath(), "ts-chain-" + Guid.NewGuid().ToString("N"));

    // ── 取证基线：版本化 ──────────────────────────────────────────────────
    [Fact]
    public void 基线应按版本递增保存并保留历史()
    {
        var dir = TempDir();
        try
        {
            var b1 = new SutEvidenceBaseline { TargetUrl = "https://a/login" };
            b1.Pages.Add(new EvidencePage { MenuPath = "A", TextSnapshot = "旧文案" });
            var (p1, v1) = EvidenceBaselineStore.SaveVersioned(dir, b1);

            var b2 = new SutEvidenceBaseline { TargetUrl = "https://a/login" };
            b2.Pages.Add(new EvidencePage { MenuPath = "A", TextSnapshot = "新文案" });
            var (p2, v2) = EvidenceBaselineStore.SaveVersioned(dir, b2);

            v1.Should().Be(1);
            v2.Should().Be(2);
            File.Exists(p1).Should().BeTrue();
            File.Exists(p2).Should().BeTrue();

            var versions = EvidenceBaselineStore.ListVersions(dir);
            versions.Should().HaveCount(2);
            versions[0].version.Should().Be(2);          // 新→旧

            var current = EvidenceBaselineStore.LoadCurrent(dir);
            current.Should().NotBeNull();
            current!.Version.Should().Be(2);
            current.Pages[0].TextSnapshot.Should().Be("新文案");

            // 内容不同 → 指纹不同（用来判断基线是否过期）
            b1.Hash.Should().NotBe(b2.Hash);
            EvidenceBaselineStore.LoadVersion(dir, 1)!.Pages[0].TextSnapshot.Should().Be("旧文案");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 未采集基线时应给出强约束提示()
    {
        var block = new SutEvidenceBaseline().ToPromptBlock();
        block.Should().Contain("尚未采集");
        block.Should().Contain("结构性");
    }

    // ── 站点配置：持久化 ─────────────────────────────────────────────────
    [Fact]
    public void 站点配置应能存取并保留默认行为()
    {
        var dir = TempDir();
        try
        {
            var p = new SiteProfile
            {
                Name = "数采网关",
                UserSelector = "input[name='u']",
                JumpMode = MenuJumpMode.Click,
                Carrier = PageCarrierMode.Top,
                MenuWaitSeconds = 45,
                MenuCacheKeyPattern = "_MENU_LIST$",
            };

            SiteProfileStore.Save(dir, p);
            var loaded = SiteProfileStore.Load(dir);

            loaded.Name.Should().Be("数采网关");
            loaded.UserSelector.Should().Be("input[name='u']");
            loaded.JumpMode.Should().Be(MenuJumpMode.Click);
            loaded.Carrier.Should().Be(PageCarrierMode.Top);
            loaded.MenuWaitSeconds.Should().Be(45);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 没有站点配置文件时应返回安全默认值()
    {
        var p = SiteProfileStore.Load(Path.Combine(Path.GetTempPath(), "not-exist-" + Guid.NewGuid().ToString("N")));
        p.JumpMode.Should().Be(MenuJumpMode.Auto);
        p.EnforceSameSite.Should().BeTrue();
    }

    // ── 需求 ↔ 用例 覆盖矩阵 ─────────────────────────────────────────────
    private static TestCaseItem MakeCase(string id, string name, TestCaseStatus status,
                                          string requirement, string bugId = "")
    {
        var c = new TestCaseItem { Id = id, Name = name, Status = status };
        c.RawData["来源需求"] = requirement;
        c.RawData["功能模块"] = "采集配置";
        if (!string.IsNullOrEmpty(bugId)) c.RawData["关联Bug"] = bugId;
        return c;
    }

    [Fact]
    public void 覆盖矩阵应统计每个需求的用例数与通过失败跳过()
    {
        var cases = new List<TestCaseItem>
        {
            MakeCase("C1", "正常流程", TestCaseStatus.Passed, "点位查询"),
            MakeCase("C2", "异常流程", TestCaseStatus.Failed, "点位查询", "BUG-001"),
            MakeCase("C3", "冒烟", TestCaseStatus.Skipped, "历史查询"),
        };

        var m = CoverageMatrix.Build(new[] { "点位查询", "历史查询" }, cases);

        m.TotalRequirements.Should().Be(2);
        m.CoveredRequirements.Should().Be(2);
        m.Rows.Should().HaveCount(2);

        var row = m.Rows.First(r => r.Requirement == "点位查询");
        row.CaseCount.Should().Be(2);
        row.PassedCount.Should().Be(1);
        row.FailedCount.Should().Be(1);
        row.BugIds.Should().Contain("BUG-001");

        m.WithFailures.Should().HaveCount(1);
    }

    [Fact]
    public void 无用例覆盖的需求应出现在未覆盖清单里()
    {
        var m = CoverageMatrix.Build(new[] { "Windows兼容端", "点位查询" },
            new[] { MakeCase("C1", "a", TestCaseStatus.Passed, "点位查询") });

        m.TotalRequirements.Should().Be(2);
        m.CoveredRequirements.Should().Be(1);
        m.CoverageRate.Should().BeApproximately(0.5, 0.001);
        m.Uncovered.Should().HaveCount(1);
        m.Uncovered[0].Requirement.Should().Be("Windows兼容端");

        var block = m.ToPromptBlock();
        block.Should().Contain("Windows兼容端");
        // 钉的是"未覆盖需求必须在报告里点名"这个行为，不钉旧文案。
        // 曾经写死 "遗留问题"，而提示块改成「未覆盖/未验证的需求条目…必须在「3. 测试评价」里点名」
        // 之后这条就红了 —— 文案随提示词迭代，行为没变。
        block.Should().Contain("未覆盖");
        block.Should().Contain("点名");
        block.Should().Contain("50%");
    }

    [Fact]
    public void 覆盖矩阵提示块应包含每条需求的明细()
    {
        var m = CoverageMatrix.Build(new[] { "点位查询" },
            new[] { MakeCase("C1", "a", TestCaseStatus.Passed, "点位查询") });
        var block = m.ToPromptBlock();
        block.Should().Contain("点位查询");
        block.Should().Contain("| 需求条目 | 用例数 | 通过 | 失败 | 跳过 | 关联缺陷 |");
    }

    // ── 跨轮固化持久化 ───────────────────────────────────────────────────
    [Fact]
    public void 固化路径应按站点隔离持久化并可跨轮复用()
    {
        var dir = TempDir();
        try
        {
            var siteA = RepairCacheStore.SiteKeyOf("https://192.168.18.149/login");
            var siteB = RepairCacheStore.SiteKeyOf("https://192.168.3.246/login");
            siteA.Should().NotBe(siteB);

            var cache = new Dictionary<string, RepairCacheEntry>
            {
                ["click_by_text"] = new RepairCacheEntry
                {
                    OriginalToolName = "click_by_text",
                    RepairedToolName = "js_click",
                    RepairedToolArgs = "{\"selector\":\"#btn\"}",
                    IsConfirmed = true,
                }
            };
            RepairCacheStore.Save(dir, siteA, cache);

            // 同站点可读回
            var loadedA = RepairCacheStore.Load(dir, siteA);
            loadedA.Should().ContainKey("click_by_text");
            loadedA["click_by_text"].RepairedToolName.Should().Be("js_click");

            // 另一个站点读不到（不串系统）
            RepairCacheStore.Load(dir, siteB).Should().BeEmpty();

            // 合并进本轮缓存
            var target = new Dictionary<string, RepairCacheEntry>();
            RepairCacheStore.MergeInto(target, loadedA).Should().Be(1);
            target.Should().ContainKey("click_by_text");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 占位符式的固化路径不应被当成有效修复()
    {
        var dir = TempDir();
        try
        {
            var cache = new Dictionary<string, RepairCacheEntry>
            {
                ["x"] = new RepairCacheEntry { RepairedToolName = "[ai-repaired]", RepairedToolArgs = "{}" },
                ["y"] = new RepairCacheEntry { RepairedToolName = "real_tool", RepairedToolArgs = "{\"a\":1}" },
            };
            RepairCacheStore.Save(dir, "site", cache);
            var loaded = RepairCacheStore.Load(dir, "site");
            loaded.Should().NotContainKey("x");
            loaded.Should().ContainKey("y");
        }
        finally { Directory.Delete(dir, true); }
    }

    // ── 断点续跑 / 分片 快照 ──────────────────────────────────────────────
    [Fact]
    public void 运行快照应能给出失败集合与模块集合()
    {
        var dir = TempDir();
        try
        {
            var snap = new RunResumeStore.Snapshot { Target = "https://sut/login" };
            snap.Entries.Add(new RunResumeStore.Entry { Id = "C1", Module = "采集配置", Status = "Passed" });
            snap.Entries.Add(new RunResumeStore.Entry { Id = "C2", Module = "采集配置", Status = "Failed" });
            snap.Entries.Add(new RunResumeStore.Entry { Id = "C3", Module = "报警管理", Status = "Skipped" });

            RunResumeStore.Save(dir, snap);
            var loaded = RunResumeStore.Load(dir);

            loaded.Should().NotBeNull();
            loaded!.FailedIds.Should().BeEquivalentTo(new[] { "C2", "C3" });
            loaded.Modules.Should().BeEquivalentTo(new[] { "采集配置", "报警管理" });
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 没有运行快照时应返回空()
    {
        RunResumeStore.Load(Path.Combine(Path.GetTempPath(), "no-run-" + Guid.NewGuid().ToString("N")))
            .Should().BeNull();
    }
}
