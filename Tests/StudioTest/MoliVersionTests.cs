using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// moli 版本契约（2026-12-02）。
///
/// <para><c>docs/sut-gap-report-2026-11-18.md</c> 的保真度结论（48/51 = 94.1%）是按
/// **moli 1.1.26** 测出来的。版本不同那组数字就不适用，而现象只是"用例莫名其妙失败"，
/// 没人会往引擎版本上想 —— 所以启动时探一次版本，低于基准就明说"结论不适用"。</para>
///
/// <para>这里钉的是解析与比较（纯函数）：容忍几种版本串写法、认不出不抛、比较按三段走。</para>
/// </summary>
public class MoliVersionTests
{
    [Theory]
    [InlineData("moli 1.1.26", 1, 1, 26)]
    [InlineData("moli.exe v1.1.26", 1, 1, 26)]
    [InlineData("1.1.26", 1, 1, 26)]
    [InlineData("moli version 1.2.0 (build abc)", 1, 2, 0)]
    [InlineData("1.1", 1, 1, 0)]                    // 两段 ⇒ patch=0
    public void Parse_AcceptsCommonShapes(string text, int major, int minor, int patch)
    {
        BrowserEngineManager.ParseVersion(text).Should().Be((major, minor, patch));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("moli serve --port 9222")]
    [InlineData("no version here")]
    public void Parse_UnknownInput_ReturnsNull(string? text)
    {
        BrowserEngineManager.ParseVersion(text).Should().BeNull("探不到版本是正常情况，不能抛");
    }

    [Fact]
    public void TestedBaseline_IsTheVersionTheGapReportUsed()
    {
        BrowserEngineManager.TestedMoliVersion.Should().Be("1.1.26",
            "docs/sut-gap-report-2026-11-18.md 的保真度结论就是按它测的；改基准必须重跑 55 条");
    }

    [Theory]
    [InlineData("1.1.25", true)]     // 低于基准一个 patch
    [InlineData("1.0.99", true)]     // 次版本低
    [InlineData("0.9.9", true)]      // 主版本低
    [InlineData("1.1.26", false)]    // 等于基准
    [InlineData("1.1.27", false)]    // 高于基准
    [InlineData("1.2.0", false)]
    [InlineData("2.0.0", false)]
    public void IsBelowTested_ComparesThreeSegments(string version, bool expected)
    {
        BrowserEngineManager.IsBelowTested(BrowserEngineManager.ParseVersion(version))
            .Should().Be(expected);
    }

    [Fact]
    public void IsBelowTested_UnknownVersion_IsNotTreatedAsOld()
    {
        BrowserEngineManager.IsBelowTested(null).Should().BeFalse(
            "探不到版本就提示「不适用」会把正常环境误报成有问题");
    }
}

/// <summary>
/// 外部工具路径解析（2026-12-02，数据根迁移后补的"路径铁律"）。
///
/// <para>2026-10-28 的铁律是"工具 exe 放 <c>TestStudio\Tools\</c>"，当时数据根就是
/// <c>&lt;程序目录&gt;\TestStudio</c>。2026-11-30 数据根默认迁到 <c>%USERPROFILE%\TestStudio</c>
/// 之后，同一个相对路径指向了两个不同目录，而旧解析只认其中两个基点、恰好漏掉铁律那层 ——
/// 表现是"配置写了 Tools/moli.exe 却报找不到，而文件明明在 &lt;exe&gt;\TestStudio\Tools\"。</para>
///
/// <para>这里钉住三个基点与默认候选的顺序（纯函数，不碰真实文件系统布局）。</para>
/// </summary>
public class MoliPathResolutionTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "ts-toolbase-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _data = Path.Combine(Path.GetTempPath(), "ts-tooldata-" + Guid.NewGuid().ToString("N")[..8]);

    public MoliPathResolutionTests()
    {
        Directory.CreateDirectory(_base);
        Directory.CreateDirectory(_data);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _base, _data })
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void RelativeBases_IncludeTheIronRuleLayer()
    {
        var bases = BrowserEngineManager.RelativeMoliBases(_base, _data);

        bases.Should().Equal([_base, Path.Combine(_base, "TestStudio"), _data],
            "铁律落点 <程序目录>/TestStudio 必须在里面 —— 漏掉它正是这次「路径丢失」的原因");
    }

    [Fact]
    public void DefaultCandidates_PreferIronRuleThenUserDataRoot()
    {
        var candidates = BrowserEngineManager.DefaultMoliCandidates(_base, _data);

        candidates[0].Should().Be(Path.Combine(_base, "TestStudio", "Tools", "moli.exe"),
            "没写 moliPath 时「放进 Tools 就能用」才算铁律");
        candidates[1].Should().Be(Path.Combine(_data, "Tools", "moli.exe"));
    }

    [Fact]
    public void ResolveConfigured_RelativePath_MatchesSecondBase()
    {
        // 只在 <程序目录>/TestStudio/Tools 放文件（模拟发行资产）
        var tools = Path.Combine(_base, "TestStudio", "Tools");
        Directory.CreateDirectory(tools);
        var exe = Path.Combine(tools, "moli.exe");
        File.WriteAllText(exe, "stub");

        BrowserEngineManager.ResolveConfiguredPath("Tools/moli.exe",
                BrowserEngineManager.RelativeMoliBases(_base, _data))
            .Should().Be(exe, "写 Tools/moli.exe 必须能找到铁律落点下的文件");
    }

    [Fact]
    public void ResolveConfigured_RelativePath_MatchesDataRoot()
    {
        var tools = Path.Combine(_data, "Tools");
        Directory.CreateDirectory(tools);
        var exe = Path.Combine(tools, "moli.exe");
        File.WriteAllText(exe, "stub");

        BrowserEngineManager.ResolveConfiguredPath("Tools/moli.exe",
                BrowserEngineManager.RelativeMoliBases(_base, _data))
            .Should().Be(exe, "用户把工具放在数据根时也要认");
    }

    [Fact]
    public void ResolveConfigured_AbsoluteMissing_ReturnsNull_WithoutFallback()
    {
        BrowserEngineManager.ResolveConfiguredPath(Path.Combine(_base, "nope", "moli.exe"),
                BrowserEngineManager.RelativeMoliBases(_base, _data))
            .Should().BeNull("用户明确指了路径却不存在，不能静默换一个（那才是坑）");
    }

    [Fact]
    public void ResolveConfigured_Empty_ReturnsNull()
    {
        BrowserEngineManager.ResolveConfiguredPath("  ", BrowserEngineManager.RelativeMoliBases(_base, _data))
            .Should().BeNull();
    }
}
