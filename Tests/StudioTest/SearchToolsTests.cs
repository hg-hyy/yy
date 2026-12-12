using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Agent.Services;
using Agent.Tools;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// rg 搜索工具:解析,回退路径,后台派出.
/// <para>真实的 rg 是否安装因机器而异,所以**两条路径都测**:装了就用手上的 rg,
/// 没装就走回退.回退那条用 <c>ForceFallbackForTests</c> 强制走一遍——否则"本机没装 rg"
/// 这条分支永远没人跑过,等用户在干净机器上第一次用才发现打不通.</para>
/// </summary>
public class SearchToolsTests : IDisposable
{
    private readonly string _root;
    private readonly string _jobsDir;
    private readonly string _noticesDir;

    public SearchToolsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-search-" + Guid.NewGuid().ToString("N"));
        _jobsDir = Path.Combine(_root, "jobs");
        _noticesDir = Path.Combine(_root, "notices");

        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Directory.CreateDirectory(_jobsDir);

        File.WriteAllText(Path.Combine(_root, "data", "a.cs"), "class A { void X() { } } // NEEDLE\n");
        File.WriteAllText(Path.Combine(_root, "data", "b.md"), "# doc\nNEEDLE 在这里\n");
        File.WriteAllText(Path.Combine(_root, "data", "c.txt"), "无关内容\n");
    }

    public void Dispose()
    {
        SearchTools.ForceFallbackForTests = false;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SearchTools NewTools()
        => new(new BackgroundJobService(null, _jobsDir, _noticesDir), () => "s1");

    // ── 解析 ────────────────────────────────────────────────────────────────

    /// <summary>rg --json 的一行 → 路径:行号:正文.这里的字段名写错,整个搜索就永远是 0 命中.</summary>
    [Fact]
    public void TryParseRgMatch_ParsesMatchLine()
    {
        const string line =
            "{\"type\":\"match\",\"data\":{\"path\":{\"text\":\"src/a.cs\"},\"lines\":{\"text\":\"var x = 1;\\n\"}," +
            "\"line_number\":42,\"submatches\":[]}}";

        SearchTools.TryParseRgMatch(line, out var hit).Should().BeTrue();
        hit.Should().Be("src/a.cs:42: var x = 1;");
    }

    [Fact]
    public void TryParseRgMatch_IgnoresNonMatchTypes()
    {
        SearchTools.TryParseRgMatch("{\"type\":\"begin\",\"data\":{}}", out _).Should().BeFalse();
        SearchTools.TryParseRgMatch("{\"type\":\"end\",\"data\":{}}", out _).Should().BeFalse();
        SearchTools.TryParseRgMatch("", out _).Should().BeFalse();
        SearchTools.TryParseRgMatch("not json", out _).Should().BeFalse();
    }

    /// <summary>半行/坏行不能让整个搜索崩掉:一条坏 JSON 只应被跳过.</summary>
    [Fact]
    public void TryParseRgMatch_MalformedJson_ReturnsFalse_NotThrow()
    {
        SearchTools.TryParseRgMatch("{\"type\":\"match\",\"data\":", out _).Should().BeFalse();
    }

    // ── 回退路径(本机没装 rg 时走这条) ──────────────────────────────────────

    [Fact]
    public async Task Fallback_FindsContent_WithPathAndLine()
    {
        SearchTools.ForceFallbackForTests = true;

        var text = await NewTools().SearchFiles("NEEDLE", _root, "", searchContent: true, maxHits: 20);

        text.Should().Contain("a.cs");
        text.Should().Contain("b.md");
        text.Should().Contain("命中");
        text.Should().Contain("回退");
    }

    [Fact]
    public async Task Fallback_FileNameOnlyMode_MatchesNameNotContent()
    {
        SearchTools.ForceFallbackForTests = true;

        var text = await NewTools().SearchFiles("a", _root, "", searchContent: false, maxHits: 20);

        text.Should().Contain("a.cs");
        text.Should().NotContain("c.txt");
    }

    [Fact]
    public async Task Fallback_NoHit_SaysNoHit_NotAnError()
    {
        SearchTools.ForceFallbackForTests = true;

        var text = await NewTools().SearchFiles("绝对不存在的字符串xyz", _root);

        text.Should().Contain("没有命中");
    }

    [Fact]
    public async Task MissingDirectory_ReturnsReadableError()
    {
        var text = await NewTools().SearchFiles("x", Path.Combine(_root, "nope"));

        text.Should().Contain("目录不存在");
    }

    /// <summary>
    /// ★★★ 2026-11-17:用户给的 glob 是**过滤条件**,不是"再并上一批".
    /// 旧实现把 `*.md` 和 `*pattern*` 一起交给 rg,而 rg 的多个 --glob 是并集——
    /// 于是"只要 md 里名字含 a 的"变成了"所有 md + 所有名字含 a 的文件",
    /// 过滤条件形同虚设,用户看到的是几千个不该出现的文件.
    /// </summary>
    [Fact]
    public async Task FileNameMode_UserGlobFiltersInsteadOfWidening()
    {
        var text = await NewTools().SearchFiles("a", _root, "*.md", searchContent: false, maxHits: 20);

        text.Should().NotContain("a.cs",
            "a.cs 名字含 a，但用户要的是 *.md：glob 一旦被当成并集，它就会混进结果");
    }

    [Fact]
    public async Task FileNameMode_UserGlobStillKeepsRealMatches()
    {
        var text = await NewTools().SearchFiles("b", _root, "*.md", searchContent: false, maxHits: 20);

        text.Should().Contain("b.md", "过滤是收紧范围，不是把正确的命中一起滤掉");
    }

    /// <summary>
    /// 取消令牌由宿主注入,**不能出现在给模型看的 schema 里**:
    /// 一旦出现,模型会以为必需传它,或者去编一个字符串塞进去.
    /// </summary>
    [Fact]
    public void Functions_DoNotExposeCancellationTokenInSchema()
    {
        var search = NewTools().AsFunctions().Single(f => f.Name == SearchTools.ToolName);

        System.Text.Json.JsonElement properties;
        var hasProperties = search.JsonSchema.TryGetProperty("properties", out properties);

        if (hasProperties)
        {
            properties.TryGetProperty("cancellationToken", out _)
                .Should().BeFalse("取消令牌不是模型该填的参数");
            properties.TryGetProperty("cancellation_token", out _)
                .Should().BeFalse();
        }
    }

    [Fact]
    public async Task EmptyPattern_IsRejected()
    {
        (await NewTools().SearchFiles("   ")).Should().Contain("不能为空");
    }

    // ── 2026-11-17 定版:搜索**同步返回**(不用勾选,不用后台)────────────────

    /// <summary>
    /// 用户决定:rg 是常驻内置工具,不用勾选,也不用后台.
    /// 这条钉住"不再派后台任务"——否则一次搜索会变成"立刻返回任务号 + 事后叫醒",
    /// 用户看到的是"它说在跑,然后什么都没有".
    /// </summary>
    [Fact]
    public async Task Search_IsSynchronous_AndCreatesNoBackgroundJob()
    {
        SearchTools.ForceFallbackForTests = true;

        var jobs = new BackgroundJobService(null, _jobsDir, _noticesDir);
        var tools = new SearchTools(jobs, () => "s1");

        var text = await tools.SearchFiles("NEEDLE", _root);

        text.Should().NotContain("已派出后台搜索");
        text.Should().Contain("NEEDLE", "同步路径要当场把命中带回来");
        jobs.Recent("s1", 10).Should().BeEmpty("搜索不再创建后台任务");
        AgentNoticeInbox.ReadPending("s1", _noticesDir).Should().BeEmpty("不再有「完成通知」这条链");
    }

    [Fact]
    public void SearchFiles_HasNoBackgroundParameter()
    {
        typeof(SearchTools).GetMethod(nameof(SearchTools.SearchFiles))!
            .GetParameters().Select(p => p.Name)
            .Should().NotContain("background", "留着一个 background 形参，模型迟早会去用它");
    }

    [Fact]
    public async Task CheckBackgroundJob_UnknownId_SaysSo()
    {
        var tools = NewTools();
        (await Task.FromResult(tools.CheckBackgroundJob("bg-none"))).Should().Contain("找不到");
    }

    [Fact]
    public async Task CheckBackgroundJob_NoJobs_ListsNothingInsteadOfThrowing()
    {
        var tools = NewTools();
        (await Task.FromResult(tools.CheckBackgroundJob())).Should().Contain("还没有后台任务");
    }

    // ── 环境解析 ──────────────────────────────────────────────────────────────

    /// <summary>显式配置优先:用户可以用 TESTSTUDIO_RG 指定一份,不必依赖 PATH.</summary>
    [Fact]
    public void ResolveRg_HonoursExplicitEnvVar()
    {
        var fake = Path.Combine(_root, OperatingSystem.IsWindows() ? "rg.exe" : "rg");
        File.WriteAllText(fake, "");

        var old = Environment.GetEnvironmentVariable("TESTSTUDIO_RG");
        try
        {
            Environment.SetEnvironmentVariable("TESTSTUDIO_RG", fake);
            SearchTools.ResolveRg().Should().Be(fake);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TESTSTUDIO_RG", old);
        }
    }

    /// <summary>找不到 rg 必须返回 null(由调用方回退),而不是抛异常或返回一个假路径.</summary>
    [Fact]
    public void ResolveRg_ReturnsNullOrExistingPath()
    {
        var rg = SearchTools.ResolveRg();
        if (rg is not null) File.Exists(rg).Should().BeTrue("返回的路径必须真的存在，否则每次搜索都会静默失败");
    }

    /// <summary>
    /// 真 rg 的端到端(装了才跑):参数拼错 / JSON 字段名写错,在这条测试里会立刻现形,
    /// 而纯回退测试永远发现不了——这就是加它的理由.
    /// </summary>
    [Fact]
    public async Task RealRg_FindsContent_WhenInstalled()
    {
        if (SearchTools.ResolveRg() is null) return;   // 干净机器:回退路径已单独覆盖

        SearchTools.ForceFallbackForTests = false;

        var text = await NewTools().SearchFiles("NEEDLE", _root, "", searchContent: true, maxHits: 20);

        text.Should().Contain("NEEDLE");
        text.Should().Contain("a.cs");
        text.Should().NotContain("回退", "装了 rg 却走回退，说明解析链断了");
    }
}
