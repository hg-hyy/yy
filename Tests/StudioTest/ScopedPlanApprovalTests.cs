using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 会话级方案审核通道（2026-11-22）。
///
/// <para>它决定"网页上生成的方案会不会被真人看过"。若不设作用域（桌面），必须保持
/// <c>Current == null</c>，让生成链走原来的 WPF 弹窗 —— 作用域泄漏会让桌面突然
/// 不再弹框、静默按超时放行，而且日志上完全看不出来。</para>
/// </summary>
public class ScopedPlanApprovalTests
{
    private sealed class Probe(string name) : IPlanApprovalChannel
    {
        public string Name { get; } = name;

        public Task<HumanDecision?> AskAsync(PlanApprovalAsk ask, CancellationToken ct = default)
            => Task.FromResult<HumanDecision?>(new HumanDecision
            {
                Approved = true,
                ApprovalSource = PlanApprovalPolicy.SourceToString(ApprovalSource.Human),
                Feedback = Name,
            });
    }

    [Fact(DisplayName = "没有作用域时为 null（桌面照旧弹 WPF 框）")]
    public void NoScope_IsNull()
    {
        ScopedPlanApproval.Current.Should().BeNull();
    }

    [Fact(DisplayName = "作用域内可见，退出后恢复（嵌套也成立）")]
    public async Task Scope_RestoresAfterDispose()
    {
        var outer = new Probe("outer");
        var inner = new Probe("inner");

        using (ScopedPlanApproval.Use(outer))
        {
            ScopedPlanApproval.Current.Should().BeSameAs(outer);

            using (ScopedPlanApproval.Use(inner))
            {
                ScopedPlanApproval.Current.Should().BeSameAs(inner);
                var reply = await ScopedPlanApproval.Current!.AskAsync(new PlanApprovalAsk("方案审核", "正文", 30));
                reply!.Feedback.Should().Be("inner");
            }

            ScopedPlanApproval.Current.Should().BeSameAs(outer, "内层退出不能把外层一起清掉");
        }

        ScopedPlanApproval.Current.Should().BeNull();
    }

    [Fact(DisplayName = "通道按 AsyncLocal 流动：并发请求互不覆盖")]
    public async Task Scope_IsIsolatedAcrossAsyncFlows()
    {
        async Task<string?> Run(string name, int delayMs)
        {
            using (ScopedPlanApproval.Use(new Probe(name)))
            {
                await Task.Delay(delayMs);
                return ScopedPlanApproval.Current?.GetType() == typeof(Probe)
                    ? ((Probe)ScopedPlanApproval.Current!).Name
                    : null;
            }
        }

        var results = await Task.WhenAll(Run("a", 30), Run("b", 5), Run("c", 15));

        results.Should().Equal("a", "b", "c");
    }
}
