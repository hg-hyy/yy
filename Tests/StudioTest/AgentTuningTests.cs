using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 统一配置入口的解析与校验（2026-12-04，P1-9）。
///
/// <para><b>为什么这些用例重要</b>：这个类存在的唯一理由是"改错了要看得见"。
/// 如果非法键/超范围值被静默接受，它就退化成了第 12 个手写 parser —— 比不做更糟，
/// 因为用户会以为"现在有校验了"。</para>
/// </summary>
public class AgentTuningTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"agent-tuning-{Guid.NewGuid():N}.json");

    public AgentTuningTests()
    {
        AgentTuning.FilePathOverride = _path;
        AgentTuning.ResetCacheForTests();
    }

    public void Dispose()
    {
        AgentTuning.FilePathOverride = null;
        AgentTuning.ResetCacheForTests();
        try { File.Delete(_path); } catch { /* 清理失败不影响断言 */ }
    }

    private void Write(string json)
    {
        File.WriteAllText(_path, json);
        AgentTuning.ResetCacheForTests();
    }

    [Fact]
    public void ReadsKnownNumbers()
    {
        Write("""{"runBudget":{"iterations":55,"cost":12.5},"stuck":{"window":20}}""");

        AgentTuning.TryGetNumber("runBudget", "iterations", out var iterations).Should().BeTrue();
        iterations.Should().Be(55);

        AgentTuning.TryGetNumber("runBudget", "cost", out var cost).Should().BeTrue();
        cost.Should().Be(12.5, "cost 是元，允许小数");

        AgentTuning.TryGetNumber("stuck", "window", out var window).Should().BeTrue();
        window.Should().Be(20);
    }

    [Fact]
    public void UnknownKeyIsRejected()
    {
        // 最常见的"改了没生效"：键名拼错（iteration vs iterations）
        Write("""{"runBudget":{"iteration":55}}""");

        AgentTuning.TryGetNumber("runBudget", "iteration", out _).Should().BeFalse();
        AgentTuning.TryGetNumber("runBudget", "iterations", out _).Should().BeFalse("拼错的键不该被当成有效值");
    }

    [Fact]
    public void OutOfRangeIsDropped()
    {
        Write("""{"runBudget":{"iterations":99999,"tools":0}}""");

        AgentTuning.TryGetNumber("runBudget", "iterations", out _).Should().BeFalse("超上限要丢弃，不能悄悄按默认跑");
        AgentTuning.TryGetNumber("runBudget", "tools", out _).Should().BeFalse("0 次工具是病态值");
    }

    [Fact]
    public void BrokenJsonFallsBackToEmpty()
    {
        Write("{ this is not json");

        AgentTuning.TryGetNumber("runBudget", "iterations", out _).Should().BeFalse();
    }

    [Fact]
    public void UnknownSectionIsIgnored_ButDoesNotBreakOthers()
    {
        Write("""{"nonsense":{"x":1},"runBudget":{"iterations":30}}""");

        AgentTuning.TryGetNumber("nonsense", "x", out _).Should().BeFalse();
        AgentTuning.TryGetNumber("runBudget", "iterations", out var v).Should().BeTrue("一个未知 section 不该让整份配置失效");
        v.Should().Be(30);
    }

    [Fact]
    public void MissingFileMeansNoConfig()
    {
        // 没有文件是常态（新装/老工作区），必须静默走默认而不是报错
        AgentTuning.TryGetNumber("runBudget", "iterations", out _).Should().BeFalse();
    }

    [Fact]
    public void NonNumericValueIsDropped()
    {
        Write("""{"runBudget":{"iterations":"40"}}""");

        AgentTuning.TryGetNumber("runBudget", "iterations", out _).Should().BeFalse("字符串 \"40\" 不是数字，不能自动转");
    }
}
