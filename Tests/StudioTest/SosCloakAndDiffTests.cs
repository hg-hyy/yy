using Core.Services;
using FluentAssertions;
using SoSModule.Services;
using System.IO;
using System.Linq;
using Xunit;

namespace StudioTest.SosTests;

/// <summary>
/// 行内（词级）diff：配对之后每一侧都要能说出"自己这一行里哪几个词是独有的"。
/// 这里不渲染，只钉算法 —— 界面上是否好看另说，但"改的到底是哪个数"必须对。
/// </summary>
public class LineDiffWordTests
{
    private static string EmphasisOf(DiffLine line)
        => string.Concat((line.Segments ?? new List<DiffSegment>()).Where(s => s.Emphasis).Select(s => s.Text));

    [Fact]
    public void 改数字时只强调变化的那一段()
    {
        var rows = LineDiff.Compute("版本 100 已发布", "版本 120 已发布");

        var removed = rows.Single(r => r.Kind == DiffKind.Removed);
        var added = rows.Single(r => r.Kind == DiffKind.Added);

        EmphasisOf(removed).Should().Be("100");
        EmphasisOf(added).Should().Be("120");
    }

    [Fact]
    public void 中文长句只强调改掉的字()
    {
        var rows = LineDiff.Compute(
            "今天天气很好，我们去公园散步吧",
            "今天天气很好，我们去公园跑步吧");

        EmphasisOf(rows.Single(r => r.Kind == DiffKind.Removed)).Should().Be("散");
        EmphasisOf(rows.Single(r => r.Kind == DiffKind.Added)).Should().Be("跑");
    }

    [Fact]
    public void 相同行没有分段_整行按原样画()
    {
        var rows = LineDiff.Compute("a\r\nb", "a\r\nb");

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.Kind == DiffKind.Same && r.Segments == null);
    }

    [Fact]
    public void 多删少加时只有配对上的那几行带分段()
    {
        var rows = LineDiff.Compute("old1\r\nold2\r\nold3", "new1");

        var removed = rows.Where(r => r.Kind == DiffKind.Removed).ToList();
        var added = rows.Where(r => r.Kind == DiffKind.Added).ToList();

        removed.Should().HaveCount(3);
        added.Should().HaveCount(1);

        // 第一对配对成功，剩下两行没有对手，就不该凭空造出"哪里改了"
        EmphasisOf(added[0]).Should().Be("new1");
        removed[1].Segments.Should().BeNull();
        removed[2].Segments.Should().BeNull();
    }
}

/// <summary>
/// 屏蔽项目（Cloak）的清单：本地文件、按路径子树生效、根项目拒绝。
/// 每个测试自己指一份临时文件，不碰用户真实的 %APPDATA%。
/// </summary>
[Collection("SosCloak")]
public class SosCloakStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(),
        $"sos-cloak-{Guid.NewGuid():N}.json");

    public SosCloakStoreTests() => SosCloakStore.UseStore(_path);

    public void Dispose()
    {
        SosCloakStore.UseStore(null);
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public void Toggle_切换并记住状态()
    {
        SosCloakStore.IsCloaked("$/02工作区/核心团队/x").Should().BeFalse();

        SosCloakStore.Toggle("$/02工作区/核心团队/x").Should().BeTrue();
        SosCloakStore.IsCloaked("$/02工作区/核心团队/x").Should().BeTrue();

        SosCloakStore.Toggle("$/02工作区/核心团队/x").Should().BeFalse();
        SosCloakStore.IsCloaked("$/02工作区/核心团队/x").Should().BeFalse();
    }

    [Fact]
    public void 子树判断_子项目跟着父项目一起被跳过()
    {
        SosCloakStore.Toggle("$/02工作区");

        SosCloakStore.IsCloakedOrUnder("$/02工作区").Should().BeTrue();
        SosCloakStore.IsCloakedOrUnder("$/02工作区/核心团队").Should().BeTrue();
        SosCloakStore.IsCloakedOrUnder("$/02工作区/核心团队/soswire-test").Should().BeTrue();

        // 前缀相同但不是子目录，不能被误伤
        SosCloakStore.IsCloakedOrUnder("$/02工作区备份").Should().BeFalse();
        SosCloakStore.IsCloakedOrUnder("$/03数采网关").Should().BeFalse();
    }

    [Fact]
    public void 根项目不允许屏蔽()
    {
        SosCloakStore.Toggle("$/").Should().BeFalse();
        SosCloakStore.All().Should().BeEmpty();
    }

    [Fact]
    public void 尾斜杠与反斜杠都按同一个路径处理()
    {
        SosCloakStore.Toggle("$/02工作区/核心团队/x/").Should().BeTrue();

        SosCloakStore.IsCloaked(@"$/02工作区/核心团队/x").Should().BeTrue();
        SosCloakStore.All().Should().ContainSingle()
            .Which.Should().Be("$/02工作区/核心团队/x");
    }

    [Fact]
    public void 重新加载后状态还在()
    {
        SosCloakStore.Toggle("$/04国产网关/01概念设计");

        SosCloakStore.UseStore(_path);   // 清内存、重新读文件

        SosCloakStore.IsCloaked("$/04国产网关/01概念设计").Should().BeTrue();
    }
}

[CollectionDefinition("SosCloak", DisableParallelization = true)]
public class SosCloakCollection
{
}
