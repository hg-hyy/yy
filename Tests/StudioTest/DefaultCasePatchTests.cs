using Core.Models;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 默认用例的参数组补齐（2026-11-18）。
///
/// <para><b>为什么单独测这个纯函数</b>：它要同时满足"修好旧数据"和"绝不覆盖用户改动"两个相反要求。
/// 写宽了会把用户有意去掉的数据驱动强行恢复，写窄了 NAV-01 这类用例永远跑不起来 ——
/// 两种都不会报错，只会让人以为用例本身有问题。</para>
/// </summary>
public class DefaultCasePatchTests
{
    /// <summary>造一个步骤里带占位符的用例项（模拟"解析器没读参数组"的旧数据）。</summary>
    private static TestCaseItem OldItem(string id, bool withPlaceholder = true) => new()
    {
        Id = id,
        Name = id,
        TestCaseSteps =
        {
            new TestCaseStep
            {
                StepNumber = 1,
                StepAction = withPlaceholder ? "切换页签：{{菜单}}" : "切换页签：报警事件",
                ToolName = "quick_navigate",
                ToolArgs = withPlaceholder ? "{\"menuName\":\"{{菜单}}\"}" : "{\"menuName\":\"报警事件\"}",
                ExpectedResult = "进入页面",
            },
        },
    };

    private static TestCaseItem ReleaseItem(string id) => new()
    {
        Id = id,
        Name = id,
        ParameterSets =
        {
            new Dictionary<string, string> { ["菜单"] = "报警事件" },
            new Dictionary<string, string> { ["菜单"] = "报警历史" },
        },
    };

    private static TestCase Wrap(params TestCaseItem[] items)
    {
        var tc = new TestCase { Id = "DEF-x", Name = "x" };
        foreach (var i in items) tc.TestCaseItemList.Add(i);
        return tc;
    }

    [Fact]
    public void 库里缺参数组且步骤仍有占位符时补齐()
    {
        var library = Wrap(OldItem("NAV-01"));
        var release = Wrap(ReleaseItem("NAV-01"));

        int filled = StorageService.PatchMissingParameterSets(library, release);

        Assert.Equal(1, filled);
        Assert.Equal(2, library.TestCaseItemList[0].ParameterSets.Count);

        // 补完之后展开必须没有残留，这才是修好的判据
        var expanded = library.TestCaseItemList[0].ExpandParameters();
        Assert.Equal(2, expanded.Count);
        foreach (var inst in expanded)
            Assert.Empty(TestCaseItem.LeftoverPlaceholders(inst));
    }

    [Fact]
    public void 库里已有参数组时绝不动()
    {
        var library = Wrap(OldItem("NAV-01"));
        library.TestCaseItemList[0].ParameterSets =
            new List<Dictionary<string, string>> { new() { ["菜单"] = "用户自己写的一组" } };

        int filled = StorageService.PatchMissingParameterSets(library, Wrap(ReleaseItem("NAV-01")));

        Assert.Equal(0, filled);
        Assert.Single(library.TestCaseItemList[0].ParameterSets);
        Assert.Equal("用户自己写的一组", library.TestCaseItemList[0].ParameterSets[0]["菜单"]);
    }

    [Fact]
    public void 用户连占位符都清掉时不强行恢复参数组()
    {
        // 步骤里已经没有 {{...}} ⇒ 说明用户有意去掉了数据驱动，恢复参数组等于推翻他的改动
        var library = Wrap(OldItem("NAV-01", withPlaceholder: false));
        var release = Wrap(ReleaseItem("NAV-01"));

        int filled = StorageService.PatchMissingParameterSets(library, release);

        Assert.Equal(0, filled);
        Assert.Empty(library.TestCaseItemList[0].ParameterSets);
    }

    [Fact]
    public void 发行版没有参数组时不补()
    {
        var library = Wrap(OldItem("OV-01"));
        var release = Wrap(new TestCaseItem { Id = "OV-01", Name = "OV-01" });

        Assert.Equal(0, StorageService.PatchMissingParameterSets(library, release));
    }

    [Fact]
    public void 用例项Id对不上时跳过_不误改别的项()
    {
        var library = Wrap(OldItem("NAV-02"));
        var release = Wrap(ReleaseItem("NAV-01"));

        Assert.Equal(0, StorageService.PatchMissingParameterSets(library, release));
        Assert.Empty(library.TestCaseItemList[0].ParameterSets);
    }
}
