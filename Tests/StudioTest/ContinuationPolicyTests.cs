// ─────────────────────────────────────────────────────────────────────────────
// ContinuationPolicyTests —— 输出撞上限后的自动续写（2026-11-15）
//
// 这条链路的风险不在"续不续"，而在**续得不对**：
//   · 只发一句"继续" → 模型重新开头/复述上一段，用户看到重复内容；
//   · 没有次数上限 → 连续全价请求；
//   · 有工具的那一轮也去续 → 让它把刚做过的动作再做一遍（比截断更糟）。
// 前两条这里钉住；第三条在 AgentService 的触发条件里（truncatedThisRound && toolCallCount == 0）。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class ContinuationPolicyTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-cont", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void DefaultLimit_IsOne()
    {
        // 默认只续一次：多一次就多一次全价请求，宁可由用户再点一次
        ContinuationPolicy.DefaultLimit.Should().Be(1);
        ContinuationPolicy.MaxLimit.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public void Prompt_TellsModelToResumeNotRestart()
    {
        var p = ContinuationPolicy.Prompt;

        p.Should().Contain("接着写", "不写清楚，模型会重新起头");
        p.Should().Contain("不要重复已经输出的任何内容");
        p.Should().Contain("不要重新开头");
        p.Should().Contain("（已完）", "要给它一个'其实写完了'的出口，否则会为凑长度硬编");
        p.Length.Should().BeLessThan(300, "这句话每续一次都要进上下文，不能长篇大论");
    }

    [Fact]
    public void Limit_ClampsAndCanBeDisabled()
    {
        ContinuationPolicy.SetLimitForTests(99);
        ContinuationPolicy.Limit.Should().Be(ContinuationPolicy.MaxLimit, "上限必须封死，否则等于无界重试");

        ContinuationPolicy.SetLimitForTests(0);
        ContinuationPolicy.Limit.Should().Be(0, "0 = 关闭，回到手点「继续生成」");

        ContinuationPolicy.SetLimitForTests(2);
        ContinuationPolicy.Limit.Should().Be(2);
    }

    [Fact]
    public void Reload_ReadsOffFromFile()
    {
        // 直接验证文件解析：写 off 之后 Reload 应当把上限降到 0
        var logsDir = Core.Helpers.AppLogFiles.LogsDirectory;
        var path = Path.Combine(logsDir, "continuation.txt");
        var existed = File.Exists(path);
        var backup = existed ? File.ReadAllText(path) : null;

        try
        {
            Directory.CreateDirectory(logsDir);
            File.WriteAllText(path, "off\n");
            ContinuationPolicy.Reload();
            ContinuationPolicy.Limit.Should().Be(0);

            File.WriteAllText(path, "auto=2\n");
            ContinuationPolicy.Reload();
            ContinuationPolicy.Limit.Should().Be(2);
        }
        finally
        {
            if (existed) File.WriteAllText(path, backup!);
            else if (File.Exists(path)) File.Delete(path);

            ContinuationPolicy.SetLimitForTests(ContinuationPolicy.DefaultLimit);
        }
    }
}
