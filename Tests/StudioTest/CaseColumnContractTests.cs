using Core.Models;
using FluentAssertions;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 用例模板「可选」后的契约锁（2026-11-04）。
///
/// 背景：模板不再必须——不选模板时用 <c>DefaultCaseColumnNames</c> 内置列名。
/// 但那批列名不是随便起的：<see cref="TestCaseItem.FromRawData"/> 按「用例编号 / 用例名称」取值，
/// Excel 导出按同一批列名输出，用例编辑页按 RawData 的 key 动态建列。
/// 列名一旦写错，生成的用例 Id/Name 全空、编辑页少列、执行结果对不上——而且不会报错。
/// </summary>
public class CaseColumnContractTests
{
    private static string Source() =>
        File.ReadAllText(Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "GenerateService.cs"));

    [Fact]
    public void BuiltinColumns_CoverTheKeysCodeDependsOn()
    {
        var src = Source();
        var block = Regex.Match(src, @"DefaultCaseColumnNames\s*=\s*\[(.*?)\];", RegexOptions.Singleline);
        block.Success.Should().BeTrue("内置列名是「不选模板」时的唯一契约，不能被删");

        var cols = Regex.Matches(block.Groups[1].Value, "\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value).ToList();

        // FromRawData 直接按这两个 key 取值，缺了就是空 Id / "未命名"
        cols.Should().Contain("用例编号");
        cols.Should().Contain("用例名称");
        // 编辑页与导出用到的业务列
        cols.Should().Contain("功能模块");
        cols.Should().Contain("步骤描述");
        cols.Should().Contain("预期输出");
    }

    [Fact]
    public void FromRawData_StillResolvesIdAndName()
    {
        var item = TestCaseItem.FromRawData(new Dictionary<string, object>
        {
            ["用例编号"] = "TC-001",
            ["用例名称"] = "登录",
        });

        item.Id.Should().Be("TC-001");
        item.Name.Should().Be("登录");
    }

    [Fact]
    public void ThreeCaseEntryPoints_ShareOneResolver()
    {
        var count = Regex.Matches(Source(), @"ResolveCaseColumnNames\(testCaseTemplate\)").Count;
        count.Should().Be(3,
            "全量 / 冒烟 / 录制三个入口都要走同一份列名解析；漏一个就会出现「列名空 → 全空用例」");
    }

    [Fact]
    public void TemplateIsOptional_NoHardNullGuardLeft()
    {
        Source().Should().NotContain("snapshot.TestCaseTemplate == null",
            "模板已改为可选，工具层不应再有「请先选择测试用例模板」的硬拦截");
    }
}
