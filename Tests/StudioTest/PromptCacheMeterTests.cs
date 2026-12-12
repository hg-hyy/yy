using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// system 前缀缓存稳定性计量器（2026-12-04，P2-15）。
///
/// <para><b>为什么这些判据重要</b>：服务端 prompt cache 按逐字公共前缀命中，
/// 命中价通常只有未命中的 1/10。本仓 system 前缀由 20+ 个 Provider 拼成，
/// 任何一段插入时间戳、任何一次工具顺序打乱，都会让**整段前缀**从那一刻起全额计价，
/// 而界面上完全看不出来 —— 只表现为账单变贵。所以这里的断言都指向同一件事：
/// "公共前缀到底有多长"必须算得准。</para>
///
/// <para><b>为什么不测落盘</b>：日志是旁路（失败只丢诊断，不影响对话），
/// 而且它写到真实数据根的 logs 下 —— 在单测里断言文件内容会把测试绑到环境上。
/// 这里只钉纯函数与进程内状态，那才是判据本身。</para>
/// </summary>
public class PromptCacheMeterTests
{
    /// <summary>每个用例独立的会话键：进程内状态是按 key 隔离的，共用 key 会互相污染。</summary>
    private readonly string _key = "ut_pcm_" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>
    /// 关掉落盘。计量器写的是真实数据根的 <c>logs/PromptCache</c>，单测不该在那里留文件；
    /// 而且落盘与否跟判据无关（日志是旁路）。
    /// </summary>
    static PromptCacheMeterTests() => PromptCacheMeter.Persist = false;

    // ── 纯函数 ────────────────────────────────────────────────────────

    [Fact]
    public void CommonPrefix_ReturnsExactCharCount()
    {
        PromptCacheMeter.CommonPrefix("abcdef", "abcXYZ").Should().Be(3);
        PromptCacheMeter.CommonPrefix("abc", "abcdef").Should().Be(3, "短的那个全匹配");
        PromptCacheMeter.CommonPrefix("", "abc").Should().Be(0);
        PromptCacheMeter.CommonPrefix(null, "abc").Should().Be(0);
        PromptCacheMeter.CommonPrefix("同", "同").Should().Be(1);
    }

    [Fact]
    public void Hash8_IsStable_AndEmptyIsNotRandom()
    {
        PromptCacheMeter.Hash8("hello").Should().Be(PromptCacheMeter.Hash8("hello"));
        PromptCacheMeter.Hash8("hello").Should().NotBe(PromptCacheMeter.Hash8("hellp"));

        // 空串必须给**固定值**：null 与 "" 都落到同一个 hash，
        // 否则"配置缺失"会被误读成"每轮都变"
        PromptCacheMeter.Hash8(null).Should().Be(PromptCacheMeter.Hash8(""));
    }

    [Fact]
    public void ToolSetHash_IsOrderSensitive()
    {
        PromptCacheMeter.ToolSetHash(["a", "b"]).Should().NotBe(
            PromptCacheMeter.ToolSetHash(["b", "a"]),
            "工具顺序变了，前缀缓存就废了 —— 指纹必须反映出来");
    }

    [Fact]
    public void CommonPrefixCount_CountsLeadingMatchesOnly()
    {
        PromptCacheMeter.CommonPrefixCount(["a", "b", "c"], ["a", "b", "d"]).Should().Be(2);
        PromptCacheMeter.CommonPrefixCount(["a", "b"], ["a", "b", "c"]).Should().Be(2, "纯追加 ⇒ 前缀全保住");
        PromptCacheMeter.CommonPrefixCount(["b", "a"], ["a", "b"]).Should().Be(0);
        PromptCacheMeter.CommonPrefixCount([], ["a"]).Should().Be(0);
    }

    [Fact]
    public void BreakSnippet_FlattensNewlines_AndMarksTruncation()
    {
        var text = "前面一大段内容\n这里分叉\n后面还有";
        var at = text.IndexOf('这');

        var snippet = PromptCacheMeter.BreakSnippet(text, at, radius: 6);

        snippet.Should().Contain("⏎", "换行要压成可见符号，否则日志一行变三行");
        snippet.Should().Contain("这");
        snippet.Should().NotContain("\n");
    }

    [Fact]
    public void SafeName_ScrubsPathSeparators()
    {
        PromptCacheMeter.SafeName(@"C:\a\b\c").Should().NotContain("\\").And.NotContain(":");
        PromptCacheMeter.SafeName("").Should().Be("default");
        PromptCacheMeter.SafeName("///").Should().Be("default");
    }

    // ── 观测状态机 ────────────────────────────────────────────────────

    [Fact]
    public void FirstObservation_IsCold()
    {
        var t = PromptCacheMeter.Observe(_key, "m", "identity", "providers", ["a", "b"]);

        t.Cold.Should().BeTrue();
        t.Changed.Should().BeTrue("首轮定义了基线，必须落一行");
        t.InstLcp.Should().Be(0, "没有上一轮就没有公共前缀");
        t.ReuseRatio.Should().Be(1d, "首轮不该被算成'缓存全废'");
    }

    [Fact]
    public void IdenticalSecondTurn_IsStable_WithFullReuse()
    {
        PromptCacheMeter.Observe(_key, "m", "identity", "providers", ["a", "b"]);
        var t = PromptCacheMeter.Observe(_key, "m", "identity", "providers", ["a", "b"]);

        t.Changed.Should().BeFalse();
        t.Cold.Should().BeFalse();
        t.InstLcp.Should().Be(t.Chars);
        t.ReuseRatio.Should().Be(1d);
    }

    [Fact]
    public void TailChange_KeepsPrefix_AndReportsBreakPoint()
    {
        PromptCacheMeter.Observe(_key, "m", "HEAD-稳定段", "TAIL-旧", ["a"]);

        var t = PromptCacheMeter.Observe(_key, "m", "HEAD-稳定段", "TAIL-新", ["a"]);

        t.Changed.Should().BeTrue();
        t.InstLcp.Should().Be("HEAD-稳定段\n\nTAIL-".Length,
            "只有最后一个字符不同，公共前缀应当精确到它前面");
        t.ReuseRatio.Should().BeGreaterThan(0.5, "尾部改动不该被算成整段失效");
        t.BreakAt.Should().NotBeEmpty("要说清是从哪句话开始变的");
    }

    [Fact]
    public void HeadChange_KillsWholePrefix()
    {
        PromptCacheMeter.Observe(_key, "m", "AAA-身份段", "尾部", ["a"]);

        var t = PromptCacheMeter.Observe(_key, "m", "BBB-身份段", "尾部", ["a"]);

        t.InstLcp.Should().Be(0, "首字符就不同 ⇒ 整段前缀缓存作废");
        t.ReuseRatio.Should().Be(0d);
    }

    [Fact]
    public void ToolsAppendedOnly_KeepsToolsPrefix()
    {
        PromptCacheMeter.Observe(_key, "m", "id", "p", ["read_file", "list_directory"]);
        var t = PromptCacheMeter.Observe(_key, "m", "id", "p",
            ["read_file", "list_directory", "search_files"]);

        t.Changed.Should().BeTrue("工具集变了，指纹要变");
        t.ToolsLcp.Should().Be(2, "单调挂载＝纯追加，前两个工具的定义仍然有效");
    }

    [Fact]
    public void ToolsReordered_BreaksToolsPrefix()
    {
        PromptCacheMeter.Observe(_key, "m", "id", "p", ["a", "b", "c"]);
        var t = PromptCacheMeter.Observe(_key, "m", "id", "p", ["b", "a", "c"]);

        t.ToolsLcp.Should().Be(0, "顺序一乱，前面所有工具定义全部作废 —— 这正是要抓的病");
    }

    [Fact]
    public void ModelChange_DoesNotAffectHash_ButIsRecorded()
    {
        PromptCacheMeter.Observe(_key, "glm-4.6", "id", "p", ["a"]);
        var t = PromptCacheMeter.Observe(_key, "deepseek-v4", "id", "p", ["a"]);

        // 文本没变 ⇒ 内容指纹不变（换模型时服务端缓存本来就各算各的，
        // 不能因为换模型就把"前缀不稳定"的账算到提示词头上）
        t.Changed.Should().BeFalse();
        t.Model.Should().Be("deepseek-v4");
        PromptCacheMeter.Last(_key)!.Model.Should().Be("deepseek-v4");
    }

    [Fact]
    public void Last_ReflectsLatestObservation()
    {
        PromptCacheMeter.Observe(_key, "m", "id", "p", ["a", "b"]);
        PromptCacheMeter.Last(_key)!.ToolsCount.Should().Be(2);

        PromptCacheMeter.Observe(_key, "m", "id", "p", ["a"]);
        var snap = PromptCacheMeter.Last(_key)!;
        snap.ToolsCount.Should().Be(1);
        snap.SessionKey.Should().Be(_key);
    }

    [Fact]
    public void DifferentSessions_DoNotShareBaseline()
    {
        var other = _key + "_b";
        PromptCacheMeter.Observe(_key, "m", "AAA", "", ["a"]);
        var t = PromptCacheMeter.Observe(other, "m", "BBB", "", ["a"]);

        t.Cold.Should().BeTrue("另一个会话没有基线，不该拿 A 的文本比");
    }

    [Fact]
    public void Describe_ContainsLcpAndToolsLcp_WhenChanged()
    {
        PromptCacheMeter.Observe(_key, "glm", "HEAD", "TAIL-old", ["a", "b"]);
        var t = PromptCacheMeter.Observe(_key, "glm", "HEAD", "TAIL-new", ["a", "b", "c"]);

        var line = PromptCacheMeter.Describe(t);

        line.Should().StartWith("CHANGED");
        line.Should().Contain("lcp=");
        line.Should().Contain("toolsLcp=2/3");
        line.Should().Contain("model=glm");
    }
}
