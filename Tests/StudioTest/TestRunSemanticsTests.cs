// ─────────────────────────────────────────────────────────────────────────────
// TestRunSemanticsTests —— 2026-10-29「全面强化 TestStudio」的语义层回归
//
// 背景（来自《TestStudio 自动化测试：可用性与鲁棒性实测分析》）：
//   实测假绿率最高 75.6%（步骤记"完成"实为失败），报告无法进 CI，断言表达力弱，
//   失败原因只有自由文本。本测试守住本轮强化的**语义契约**：
//   ① 失败原因结构化分类；② 无工具名的断言必须真校验预期内容；
//   ③ 数值比较语义；④ 数据驱动占位符与实例展开；
//   ⑤ 标准报告导出（JUnit/HTML）：跳过必须是 skipped，绝不能是 failure；
//   ⑥ 实机取证基线的提示词契约；⑦ 站点适配配置的默认值。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Tools;
using Core.Enums;
using Core.Models;
using Core.Reporting;
using FluentAssertions;
using System.IO;
using System.Xml.Linq;
using TestModule.ViewModels;
using Xunit;

namespace StudioTest;

public class TestRunSemanticsTests
{
    // ── ① 失败原因结构化分类 ────────────────────────────────────────────────
    [Theory]
    [InlineData("断言失败（缓冲重试3次后仍未通过）: [IFrame] [断言失败]: 期望包含 'Windows'", TestFailureCode.AssertionFailed)]
    [InlineData("录制步骤失败: [快速导航失败]: 目标不可达", TestFailureCode.NavigationFailed)]
    [InlineData("录制步骤失败: [SwitchToIframe] [失败]: 未找到 [iframe] 对应的 iframe", TestFailureCode.ElementNotFound)]
    [InlineData("工具执行异常: Timeout 30000ms exceeded", TestFailureCode.Timeout)]
    [InlineData("熔断: 人工介入已达上限(3)", TestFailureCode.CircuitBroken)]
    [InlineData("[人工跳过] 无人值守运行：自动跳过该步骤", TestFailureCode.ManualSkipped)]
    [InlineData("失败: 未指定工作空间，无法定位版本目录", TestFailureCode.EnvironmentError)]
    public void 失败文案应归类为结构化失败码(string message, TestFailureCode expected)
    {
        TestRunViewModel.ClassifyFailure(message).Should().Be(expected);
    }

    [Fact]
    public void 失败分类名应有中文可读名()
    {
        TestRunViewModel.FailureCategoryName(TestFailureCode.AssertionFailed).Should().Be("断言失败");
        TestRunViewModel.FailureCategoryName(TestFailureCode.CircuitBroken).Should().Be("熔断");
        TestRunViewModel.FailureCategoryName(TestFailureCode.None).Should().BeEmpty();
    }

    // ── ② 无工具名的断言必须真校验预期内容 ──────────────────────────────────
    [Theory]
    [InlineData("页面包含 设备总数", "设备总数")]
    [InlineData("包含 最近1小时", "最近1小时")]
    [InlineData("显示 正常", "正常")]
    [InlineData("\"采集状态\"", "采集状态")]
    [InlineData("设备总数。", "设备总数")]
    public void 应能从预期结果里提取待比对内容(string expected, string want)
    {
        TestRunViewModel.ExtractExpectation(expected).Should().Be(want);
    }

    [Fact]
    public void 预期结果为空时应返回空串而不是整句()
    {
        TestRunViewModel.ExtractExpectation("").Should().BeEmpty();
        TestRunViewModel.ExtractExpectation(null).Should().BeEmpty();
    }

    // ── ③ 数值比较 ──────────────────────────────────────────────────────────
    [Theory]
    [InlineData(95.5, ">90", true)]
    [InlineData(90.0, ">90", false)]
    [InlineData(90.0, ">=90", true)]
    [InlineData(89.9, "<90", true)]
    [InlineData(5.0, "==5", true)]
    [InlineData(5.0, "!=5", false)]
    [InlineData(5.0, "5", true)]
    public void 数值比较应按比较式判定(double actual, string expected, bool want)
    {
        PlaywrightTools.TryCompareNumber(actual, expected, out var result).Should().BeTrue();
        result.Should().Be(want);
    }

    [Fact]
    public void 数值比较遇到非法期望应返回失败而不是抛异常()
    {
        PlaywrightTools.TryCompareNumber(1, "abc", out _).Should().BeFalse();
    }

    // ── ④ 数据驱动 ──────────────────────────────────────────────────────────
    [Fact]
    public void 占位符应被替换且大小写都支持()
    {
        var p = new Dictionary<string, string> { ["point"] = "C.D.TAG1" };
        TestCaseItem.ReplacePlaceholders("在检索框输入 {{point}}", p).Should().Be("在检索框输入 C.D.TAG1");
        TestCaseItem.ReplacePlaceholders("在检索框输入 {{POINT}}", p).Should().Be("在检索框输入 C.D.TAG1");
    }

    [Fact]
    public void 未提供的占位符应原样保留便于定位()
    {
        var p = new Dictionary<string, string> { ["a"] = "1" };
        TestCaseItem.ReplacePlaceholders("{{a}}-{{missing}}", p).Should().Be("1-{{missing}}");
    }

    [Fact]
    public void 参数组应展开成多条用例实例且占位符已替换()
    {
        var item = new TestCaseItem { Id = "TC-01", Name = "点位查询" };
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 1,
            StepAction = "输入 {{point}}",
            ToolArgs = "{\"text\":\"{{point}}\"}",
            ExpectedResult = "页面含 {{point}}",
        });
        item.ParameterSets.Add(new Dictionary<string, string> { ["point"] = "C.D.TAG1" });
        item.ParameterSets.Add(new Dictionary<string, string> { ["point"] = "C.D.TAG2" });

        var instances = item.ExpandParameters();

        instances.Should().HaveCount(2);
        instances[0].TestCaseSteps[0].StepAction.Should().Be("输入 C.D.TAG1");
        instances[0].TestCaseSteps[0].ToolArgs.Should().Contain("C.D.TAG1");
        instances[0].TestCaseSteps[0].ExpectedResult.Should().Be("页面含 C.D.TAG1");
        instances[1].TestCaseSteps[0].StepAction.Should().Be("输入 C.D.TAG2");
        instances[0].Id.Should().NotBe(instances[1].Id);
        instances[0].ParameterSets.Should().BeEmpty();
    }

    [Fact]
    public void 无参数组时展开结果应是自身一份()
    {
        var item = new TestCaseItem { Id = "TC-02", Name = "普通用例" };
        var instances = item.ExpandParameters();
        instances.Should().HaveCount(1);
        instances[0].Should().BeSameAs(item);
    }

    // ── ⑤ 标准报告导出 ──────────────────────────────────────────────────────
    private static List<TestCaseItem> BuildItemsForReport()
    {
        var pass = new TestCaseItem { Id = "OK-1", Name = "通过用例", Status = TestCaseStatus.Passed };
        pass.TestCaseSteps.Add(new TestCaseStep { StepNumber = 1, StepAction = "断言表格存在", Status = TestStepStatus.Finish });

        var fail = new TestCaseItem { Id = "NG-1", Name = "失败用例", Status = TestCaseStatus.Failed };
        fail.ErrorMessage = "断言失败：期望包含 'Windows'";
        fail.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 1,
            StepAction = "断言发布配置含 Windows 兼容端",
            Status = TestStepStatus.Blocked,
            FailureCode = TestFailureCode.AssertionFailed,
            FailureCategory = "断言失败",
            ErrorMessage = "断言失败：期望包含 'Windows'",
        });

        var skip = new TestCaseItem { Id = "SK-1", Name = "部分跳过用例", Status = TestCaseStatus.Skipped };
        skip.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 1,
            StepAction = "人工跳过",
            Status = TestStepStatus.Skipped,
            FailureCode = TestFailureCode.ManualSkipped,
            FailureCategory = "人工跳过",
        });

        return new List<TestCaseItem> { pass, fail, skip };
    }

    [Fact]
    public void JUnit导出应把跳过记为skipped而不是failure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "junit.xml");

        var full = TestReportExporter.ExportJUnit(BuildItemsForReport(), path, "套件", "https://sut/login");
        File.Exists(full).Should().BeTrue();

        var xml = XDocument.Load(full);
        var cases = xml.Descendants("testcase").ToList();
        cases.Should().HaveCount(3);

        cases[1].Element("failure").Should().NotBeNull();          // 失败 → failure
        cases[2].Element("skipped").Should().NotBeNull();          // 跳过 → skipped
        cases[2].Element("failure").Should().BeNull();             // ★ 跳过绝不能是 failure
        cases[0].Element("failure").Should().BeNull();
        cases[0].Element("skipped").Should().BeNull();

        var suite = xml.Descendants("testsuite").First();
        suite.Attribute("tests")!.Value.Should().Be("3");
        suite.Attribute("failures")!.Value.Should().Be("1");
        suite.Attribute("skipped")!.Value.Should().Be("1");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void HTML报告应含失败分类聚合并区分三态()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "report.html");

        var full = TestReportExporter.ExportHtml(BuildItemsForReport(), path, "套件", "https://sut/login", "产品", "1.0");
        var html = File.ReadAllText(full);

        html.Should().Contain("断言失败");        // 分类聚合出现
        html.Should().Contain("人工跳过");        // 跳过单列
        html.Should().Contain("https://sut/login");
        html.Should().Contain("产品");

        Directory.Delete(dir, true);
    }

    // ── ⑤.1 需求覆盖矩阵进报告（A7）────────────────────────────────────────
    private static List<TestCaseItem> BuildItemsWithRequirements()
    {
        var items = BuildItemsForReport();
        items[0].RawData["来源需求"] = "点位查询按名称检索";
        items[1].RawData["来源需求"] = "Windows 兼容端发布,防抖时间单位统一";
        return items;
    }

    [Fact]
    public void JUnit导出应带用例的来源需求与覆盖率属性()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "junit.xml");

        var items = BuildItemsWithRequirements();
        // 第 4 条需求无用例覆盖（应进 uncovered）
        var coverage = CoverageMatrix.Build(new[] { "Windows 兼容端发布", "审计日志闭环" }, items);

        var full = TestReportExporter.ExportJUnit(items, path, "套件", "https://sut/login", coverage);
        var xml = XDocument.Load(full);
        var cases = xml.Descendants("testcase").ToList();

        // ★ 反查入口：testcase 上能直接看到来源需求
        cases[0].Attribute("requirement")!.Value.Should().Be("点位查询按名称检索");
        cases[1].Attribute("requirement")!.Value.Should().Contain("Windows 兼容端发布");
        cases[1].Attribute("requirement")!.Value.Should().Contain("防抖时间单位统一");
        cases[2].Attribute("requirement").Should().BeNull();     // 未标注就不写，不臆造

        var props = xml.Descendants("testsuite").First().Element("properties")!;
        // 需求条目 = 用例声明的 3 条 + 需求清单里多出的「审计日志闭环」= 4；覆盖 3
        props.Elements("property").First(p => p.Attribute("name")!.Value == "coverage.requirements")
             .Attribute("value")!.Value.Should().Be("4");
        props.Elements("property").First(p => p.Attribute("name")!.Value == "coverage.covered")
             .Attribute("value")!.Value.Should().Be("3");
        props.Elements("property").First(p => p.Attribute("name")!.Value == "coverage.uncovered")
             .Attribute("value")!.Value.Should().Contain("审计日志闭环");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void HTML报告应画需求覆盖矩阵并可双向反查()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "report.html");

        var items = BuildItemsWithRequirements();
        var coverage = CoverageMatrix.Build(new[] { "Windows 兼容端发布", "审计日志闭环" }, items);

        var full = TestReportExporter.ExportHtml(items, path, "套件", "https://sut/login", "产品", "1.0", coverage);
        var html = File.ReadAllText(full);

        html.Should().Contain("需求 ↔ 用例覆盖矩阵");
        html.Should().Contain("id=\"coverage\"");
        html.Should().Contain("Windows 兼容端发布");
        html.Should().Contain("审计日志闭环");                 // 未覆盖需求必须露出来
        html.Should().Contain("未覆盖/未验证需求");
        html.Should().Contain("href=\"#req-");                  // 用例 → 需求（反查入口）
        html.Should().Contain("id=\"req-");                     // 需求行锚点
        html.Should().Contain("href=\"#case-");                 // 需求 → 用例（正向）
        html.Should().Contain("无用例覆盖");                     // 缺口单元格

        Directory.Delete(dir, true);
    }

    [Fact]
    public void 无用例标注来源需求时HTML矩阵应说明原因而不是画空表()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "report.html");

        var full = TestReportExporter.ExportHtml(BuildItemsForReport(), path, "套件", null, null, null,
                                                 new CoverageMatrix());
        var html = File.ReadAllText(full);

        html.Should().NotContain("需求 ↔ 用例覆盖矩阵");
        html.Should().Contain("未标注来源需求");

        Directory.Delete(dir, true);
    }

    // ── ②.0 取证基线与报告绑定（A4）─────────────────────────────────────────
    [Fact]
    public void 取证基线应聚合出去重版本与指纹()
    {
        var a = new TestCaseItem { Id = "a" };
        a.RawData["取证基线版本"] = "v2";
        a.RawData["取证基线指纹"] = "b1f6325ed79a0466";
        var b = new TestCaseItem { Id = "b" };
        b.RawData["取证基线版本"] = "v2";              // 同版本不重复计
        b.RawData["取证基线指纹"] = "b1f6325ed79a0466";
        var c = new TestCaseItem { Id = "c" };          // 未绑定

        var ev = TestReportExporter.EvidenceOf(new[] { a, b, c });

        ev.Versions.Should().Equal("v2");
        ev.Hashes.Should().HaveCount(1);
        ev.UnboundCases.Should().Be(1);
        ev.TotalCases.Should().Be(3);
        ev.IsMixed.Should().BeFalse();

        var summary = TestReportExporter.EvidenceSummary(ev);
        summary.Should().Contain("v2").And.Contain("b1f6325ed79a0466").And.Contain("未绑定");
    }

    [Fact]
    public void 混用多版基线的批次必须判为不可横向比较()
    {
        var a = new TestCaseItem { Id = "a" };
        a.RawData["取证基线版本"] = "v1";
        a.RawData["取证基线指纹"] = "hash1";
        var b = new TestCaseItem { Id = "b" };
        b.RawData["取证基线版本"] = "v3";
        b.RawData["取证基线指纹"] = "hash3";

        var ev = TestReportExporter.EvidenceOf(new[] { a, b });

        ev.IsMixed.Should().BeTrue("基线变过 ⇒ 结论不能直接比");
        ev.Versions.Should().BeEquivalentTo(new[] { "v1", "v3" });
        TestReportExporter.EvidenceSummary(ev).Should().Contain("2 个指纹");
    }

    [Fact]
    public void JUnit应带取证基线属性并在混版时标mixed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "report.junit.xml");

        var a = new TestCaseItem { Id = "a", Name = "用例A" };
        a.RawData["取证基线版本"] = "v1";
        a.RawData["取证基线指纹"] = "hash1";
        var b = new TestCaseItem { Id = "b", Name = "用例B" };
        b.RawData["取证基线版本"] = "v2";
        b.RawData["取证基线指纹"] = "hash2";

        var full = TestReportExporter.ExportJUnit(new[] { a, b }, path, "套件", "https://sut/login");
        var xml = XDocument.Load(full);

        var props = xml.Descendants("testsuite").First().Element("properties")!;
        string Prop(string n) => props.Elements("property").FirstOrDefault(p => p.Attribute("name")!.Value == n)
                                       ?.Attribute("value")!.Value ?? "";

        Prop("evidence.baseline").Should().Be("v1,v2");
        Prop("evidence.fingerprint").Should().Be("hash1,hash2");
        Prop("evidence.mixed").Should().Be("true");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void HTML报告应显示取证基线并在未绑定时给出警示()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));

        var bound = new TestCaseItem { Id = "a", Name = "用例A" };
        bound.RawData["取证基线版本"] = "v1";
        bound.RawData["取证基线指纹"] = "hash1";
        var p1 = Path.Combine(dir, "bound.html");
        var html1 = File.ReadAllText(TestReportExporter.ExportHtml(new[] { bound }, p1));
        html1.Should().Contain("取证基线");
        html1.Should().Contain("v1");
        html1.Should().NotContain("未绑定取证基线");

        var p2 = Path.Combine(dir, "unbound.html");
        var html2 = File.ReadAllText(TestReportExporter.ExportHtml(
            new[] { new TestCaseItem { Id = "z", Name = "无基线" } }, p2));
        html2.Should().Contain("未绑定取证基线");

        Directory.Delete(dir, true);
    }

    [Fact]
    public void 用例基线与当前基线一致时才允许把差异定性为产品缺陷()
    {
        var c = EvidenceBaselineStore.Check(new[] { "v2", "V2" }, 2);
        c.CurrentVersion.Should().Be("v2");
        c.BoundVersions.Should().HaveCount(1, "同一版本大小写不同不该算两版");
        c.IsConsistent.Should().BeTrue();
        c.HasStale.Should().BeFalse();
    }

    [Fact]
    public void 用例基线落后于当前基线时应判为断言可能过期()
    {
        var c = EvidenceBaselineStore.Check(new[] { "v1" }, 3);
        c.HasStale.Should().BeTrue();
        c.StaleVersions.Should().Equal("v1");
        c.IsConsistent.Should().BeFalse();
        c.IsMixed.Should().BeFalse();
    }

    [Fact]
    public void 当前无生效基线时不得把差异定性为产品缺陷()
    {
        var c = EvidenceBaselineStore.Check(new[] { "v1", "v2" }, null);
        c.CurrentMissing.Should().BeTrue();
        c.IsMixed.Should().BeTrue();
        c.HasStale.Should().BeFalse("没有当前版本就谈不上过期，只能报缺失");
        c.IsConsistent.Should().BeFalse();
    }

    // ── ②.1 缺预期内容 = 独立失败码，且不建缺陷单（A2）───────────────────────
    [Fact]
    public void 缺预期内容应归为用例缺陷而不是产品缺陷()
    {
        var code = TestRunViewModel.ClassifyFailure(
            "[缺预期内容]: 步骤3「验证点位查询结果」未声明预期输出，无法判定成败");

        code.Should().Be(TestFailureCode.MissingExpectation);
        TestRunViewModel.FailureCategoryName(code).Should().Be("缺预期内容");
        TestRunViewModel.WorthFilingBug(code).Should().BeFalse("这是用例自身缺陷，不该污染缺陷池");
        TestRunViewModel.SuspectSourceOf(code).Should().Contain("用例");
    }

    [Fact]
    public void 含跳过用例的实际结果必须写明哪几步没验()
    {
        var doc = new TestCase();
        var item = new TestCaseItem { Id = "SK-2", Name = "部分跳过", Status = TestCaseStatus.Skipped };
        item.TestCaseSteps.Add(new TestCaseStep { StepNumber = 1, StepAction = "导航", Status = TestStepStatus.Finish });
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 2,
            StepAction = "断言下位机数据",
            Status = TestStepStatus.Skipped,
            ActualResult = "页面无下位机维度数据",
        });
        doc.TestCaseItemList.Add(item);

        doc.SummaryResultsToItems();

        item.ActualResult.Should().Contain("未完全验证");
        item.ActualResult.Should().Contain("2");           // 明确指出被跳过的步骤号
        item.ActualResult.Should().NotContain("所有步骤执行通过");
        item.RawData["实际结果"].Should().Be(item.ActualResult);
    }

    // ── ②.2 仓库根定位可在仓库外输出目录工作（D2）────────────────────────────
    [Fact]
    public void 仓库根定位应能从源码路径兜底()
    {
        var root = TestRepo.Root();
        Directory.Exists(Path.Combine(root, "src")).Should().BeTrue();
        TestRepo.IsRoot(root).Should().BeTrue();
        TestRepo.IsRoot(Path.GetTempPath()).Should().BeFalse();
    }

    [Fact]
    public void 因失败被自动跳过的用例JUnit必须记failure而不是skipped()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-sut-report-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "junit.xml");

        // 实测形态：断言失败 → 无人值守自动跳过 → 用例被记为 Skipped（"含跳过"）
        var item = new TestCaseItem { Id = "PB-06", Name = "Windows 兼容端", Status = TestCaseStatus.Skipped };
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 2,
            StepAction = "断言发布配置内含 Windows 兼容端入口",
            Status = TestStepStatus.Skipped,
            ActualResult = "[人工跳过] 无人值守运行：自动跳过该步骤｜原始失败：[断言失败]: 期望包含 'Windows'",
        });

        var full = TestReportExporter.ExportJUnit(new[] { item }, path, "套件", null);
        var xml = XDocument.Load(full);

        xml.Descendants("testsuite").First().Attribute("failures")!.Value.Should().Be("1");
        xml.Descendants("testsuite").First().Attribute("skipped")!.Value.Should().Be("0");
        xml.Descendants("testcase").First().Element("failure").Should().NotBeNull("因失败跳过的用例绝不能算 skipped，否则 CI 一片绿");

        Directory.Delete(dir, true);
    }

    // ── ⑤.2 固化路径失效策略（A5）──────────────────────────────────────────
    private static Dictionary<string, RepairCacheEntry> CacheWithOne()
        => new()
        {
            ["click_by_text"] = new RepairCacheEntry
            {
                OriginalToolName = "click_by_text",
                OriginalToolArgs = "{\"text\":\"查询\"}",
                RepairedToolName = "SmartClick",
                RepairedToolArgs = "{\"text\":\"查询\"}",
                IsConfirmed = true,
            }
        };

    [Fact]
    public void 固化路径连续失败三次应自动作废()
    {
        var cache = CacheWithOne();

        RepairCacheStore.NoteFailure(cache, "click_by_text").Should().BeFalse("第 1 次失败只记数");
        RepairCacheStore.NoteFailure(cache, "click_by_text").Should().BeFalse("第 2 次失败只记数");
        RepairCacheStore.NoteFailure(cache, "click_by_text").Should().BeTrue("第 3 次失败必须作废并告警");

        cache.ContainsKey("click_by_text").Should().BeFalse();
    }

    [Fact]
    public void 固化路径偶发失败后再成功应清零计数()
    {
        var cache = CacheWithOne();

        RepairCacheStore.NoteFailure(cache, "click_by_text");
        RepairCacheStore.NoteFailure(cache, "click_by_text");
        RepairCacheStore.NoteSuccess(cache, "click_by_text");
        cache["click_by_text"].FailureCount.Should().Be(0);

        // 清零后再失败两次也不该被作废（要求"连续"失败）
        RepairCacheStore.NoteFailure(cache, "click_by_text").Should().BeFalse();
        RepairCacheStore.NoteFailure(cache, "click_by_text").Should().BeFalse();
        cache.ContainsKey("click_by_text").Should().BeTrue();
    }

    [Fact]
    public void 已作废的固化路径不应被重新加载()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-repair-cache-" + Guid.NewGuid().ToString("N"));
        var cache = CacheWithOne();
        cache["click_by_text"].FailureCount = RepairCacheStore.MaxConsecutiveFailures;

        RepairCacheStore.Save(dir, "https://sut:443", cache);
        var loaded = RepairCacheStore.Load(dir, "https://sut:443");

        loaded.Should().NotContainKey("click_by_text", "达到失败阈值的固化路径不能再被套用");

        Directory.Delete(dir, true);
    }

    // ── ⑤.3 分片维度扩展（A6）─────────────────────────────────────────────
    [Fact]
    public void 分片用的优先级与标签应能从用例读出()
    {
        var item = new TestCaseItem { Id = "X-1" };
        item.RawData["用例级别"] = "p0";
        item.RawData["标签"] = "smoke, navigation";

        TestRunViewModel.PriorityOf(item).Should().Be("P0", "优先级统一大写，避免 P0/p0 分片漏跑");
        TestRunViewModel.TagsOf(item).Should().BeEquivalentTo(new[] { "smoke", "navigation" });
    }

    [Fact]
    public void 运行快照应记录优先级与标签供下一轮分片()
    {
        var snap = new RunResumeStore.Snapshot();
        snap.Entries.Add(new RunResumeStore.Entry { Id = "a", Priority = "P0", Tags = "smoke,navigation" });
        snap.Entries.Add(new RunResumeStore.Entry { Id = "b", Priority = "P1", Tags = "regression" });

        snap.Priorities.Should().Equal("P0", "P1");
        snap.Tags.Should().BeEquivalentTo(new[] { "smoke", "navigation", "regression" });
    }

    // ── ⑥ 实机取证基线 ──────────────────────────────────────────────────────
    [Fact]
    public void 未取证时基线提示必须禁止臆造文案()
    {
        var block = new SutEvidenceBaseline().ToPromptBlock();
        block.Should().Contain("尚未采集");
        block.Should().Contain("禁止");
    }

    [Fact]
    public void 有取证时基线提示必须包含真实文案与冲突以基线为准的约束()
    {
        var b = new SutEvidenceBaseline { TargetUrl = "https://sut/login", Source = "实测" };
        b.Pages.Add(new EvidencePage
        {
            MenuPath = "数据查询→点位查询",
            Url = "/scwg/#/tagsSnapshot",
            TextSnapshot = "采集源 | 标签点 | 质量 | 原始时间 | 采集时间",
            StructureSnapshot = "表格 + 分页",
        });

        var block = b.ToPromptBlock();
        block.Should().Contain("标签点");
        block.Should().Contain("数据查询→点位查询");
        block.Should().Contain("以基线为准");
        block.Should().Contain("https://sut/login");
    }

    // ── ⑦ 站点适配配置 ──────────────────────────────────────────────────────
    [Fact]
    public void 站点配置默认值应为自动模式且防串站()
    {
        var p = new SiteProfile();
        p.JumpMode.Should().Be(MenuJumpMode.Auto);
        p.Carrier.Should().Be(PageCarrierMode.Auto);
        p.EnforceSameSite.Should().BeTrue();
        p.MenuCacheKeyPattern.Should().Contain("MENU_LIST");
        p.MenuWaitSeconds.Should().BeGreaterThan(0);
    }

    [Fact]
    public void 步骤状态枚举必须含Skipped以便与通过区分()
    {
        Enum.GetNames<TestStepStatus>().Should().Contain("Skipped");
        Enum.GetNames<TestCaseStatus>().Should().Contain("Skipped");
    }

    // ── ⑧ 数据驱动占位符（B4）──────────────────────────────────────────────
    //   实跑翻车点：占位符是中文（{{菜单}}），早期正则只允许 ASCII 字母数字 ⇒ 匹配不到、原样进工具参数。
    [Theory]
    [InlineData("切换页签：{{菜单}}", "菜单", "报警事件")]
    [InlineData("在检索框输入 {{点位}}", "点位", "C.D.TAG1")]
    [InlineData("断言 {{ 期望文案 }}", "期望文案", "报警")]
    [InlineData("{{MENU}} 与 {{menu}}", "Menu", "设备管理")]   // 大小写不敏感
    public void 占位符替换必须支持中文参数名(string text, string key, string value)
    {
        var ps = new Dictionary<string, string> { [key] = value };
        TestCaseItem.ReplacePlaceholders(text, ps).Should().NotContain("{{");
        TestCaseItem.ReplacePlaceholders(text, ps).Should().Contain(value);
    }

    [Fact]
    public void 未提供的占位符应原样保留以便定位()
    {
        var ps = new Dictionary<string, string> { ["菜单"] = "报警事件" };
        TestCaseItem.ReplacePlaceholders("{{菜单}}/{{未知}}", ps)
            .Should().Be("报警事件/{{未知}}");
    }

    [Fact]
    public void 参数表应展开成多条实例且步骤与工具参数都被替换()
    {
        var item = new TestCaseItem { Id = "NAV-01", Name = "菜单可达性" };
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 1,
            StepAction = "切换页签：{{菜单}}",
            ToolName = "quick_navigate",
            ToolArgs = "{\"menuName\":\"{{菜单}}\"}",
            ExpectedResult = "进入「{{菜单}}」页面",
        });
        item.RawData["步骤描述"] = "1. 切换页签：{{菜单}}";
        item.ParameterSets = new List<Dictionary<string, string>>
        {
            new() { ["菜单"] = "报警事件", ["期望文案"] = "报警" },
            new() { ["菜单"] = "报警历史", ["期望文案"] = "时间" },
        };

        var expanded = item.ExpandParameters();

        expanded.Should().HaveCount(2);
        expanded[0].Id.Should().Be("NAV-01#1");
        expanded[1].Id.Should().Be("NAV-01#2");
        expanded[0].Name.Should().Contain("[1/2]");

        expanded[0].TestCaseSteps[0].StepAction.Should().Be("切换页签：报警事件");
        expanded[0].TestCaseSteps[0].ToolArgs.Should().Be("{\"menuName\":\"报警事件\"}");
        expanded[0].TestCaseSteps[0].ExpectedResult.Should().Be("进入「报警事件」页面");
        expanded[0].RawData["步骤描述"].ToString().Should().Be("1. 切换页签：报警事件");
        expanded[0].RawData["参数组"].ToString().Should().Contain("菜单=报警事件");
        expanded[0].RawData.ContainsKey("未替换占位符").Should().BeFalse();

        expanded[1].TestCaseSteps[0].StepAction.Should().Be("切换页签：报警历史");
        // 展开后的实例不能再带 ParameterSets，否则会被二次展开
        expanded[1].ParameterSets.Should().BeEmpty();
        // 原用例不能被污染
        item.TestCaseSteps[0].StepAction.Should().Be("切换页签：{{菜单}}");
    }

    [Fact]
    public void 参数表缺键时应记录未替换占位符而不是静默放行()
    {
        var item = new TestCaseItem { Id = "DQ-X" };
        item.TestCaseSteps.Add(new TestCaseStep
        {
            StepNumber = 1,
            StepAction = "输入 {{点位}}",
            ExpectedResult = "含 {{期望文案}}",
        });
        item.ParameterSets = new List<Dictionary<string, string>>
        {
            new() { ["点位"] = "C.D.TAG1" },   // 少给 期望文案
        };

        var expanded = item.ExpandParameters();

        expanded.Should().HaveCount(1);
        expanded[0].TestCaseSteps[0].StepAction.Should().Be("输入 C.D.TAG1");
        expanded[0].RawData["未替换占位符"].ToString().Should().Contain("期望文案");
        TestCaseItem.LeftoverPlaceholders(expanded[0]).Should().Contain("期望文案");
    }
}
