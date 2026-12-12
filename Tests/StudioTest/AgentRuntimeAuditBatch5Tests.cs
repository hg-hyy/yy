// ─────────────────────────────────────────────────────────────────────────────
// AgentRuntimeAuditBatch5Tests —— 第五批（T5 / T6 / T7 / T8）的看门人。
//
// T6 / T7 是纯函数，直接单测；T5 / T8 埋在 AgentFactory 的装配流程里，
// 用静态断言钉住「判据必须是大小写不敏感」「装配期必须查重名」这两个形状。
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Text;
using Agent.Middlewares;
using Agent.Services;
using Core.Models;
using FluentAssertions;
using Xunit;

namespace StudioTest;

public class AgentRuntimeAuditBatch5Tests
{
    private static string FactorySource()
        => File.ReadAllText(
                Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"),
                Encoding.UTF8)
            .Replace("\r\n", "\n");

    // ── T5：白名单大小写 ────────────────────────────────────────────────

    [Fact]
    public void T5_WhitelistComparisonIsCaseInsensitive()
    {
        var src = FactorySource();

        src.Should().Contain("new HashSet<string>(effectiveFilter, StringComparer.OrdinalIgnoreCase)",
            "UI 白名单必须按大小写不敏感建集合");
        src.Should().NotContain("effectiveFilter.Contains(t.Name)",
            "List<string>.Contains 是 Ordinal 敏感 —— T5 的原样复现");
    }

    // ── T6：子 Agent 缓存键要含正文 ─────────────────────────────────────

    private static AgentDescriptor Desc(string instructions, string key = "dev-expert")
        => new() { Key = key, Instructions = instructions };

    [Fact]
    public void T6_CacheKeyChangesWhenBodyChanges()
    {
        var a = SubAgentHost.CacheKey(Desc("你是电气专家，先读图纸。"));
        var b = SubAgentHost.CacheKey(Desc("你是电气专家，先读图纸。另外必须输出接线表。"));

        b.Should().NotBe(a, "改正文（职责/纪律/交付格式）必须重建实例，否则「改了没反应」");
    }

    [Fact]
    public void T6_CacheKeyStableForSameDefinition()
    {
        var a = SubAgentHost.CacheKey(Desc("同样的正文"));
        var b = SubAgentHost.CacheKey(Desc("同样的正文"));

        b.Should().Be(a, "定义没变就不能每次重建（否则缓存等于不存在）");
    }

    [Fact]
    public void T6_CacheKeyIgnoresLineEndingChurn()
    {
        var lf = SubAgentHost.CacheKey(Desc("第一行\n第二行"));
        var crlf = SubAgentHost.CacheKey(Desc("第一行\r\n第二行"));

        crlf.Should().Be(lf, "换行符是编辑器的事，不该让缓存全部失效");
    }

    [Fact]
    public void T6_CacheKeyStillSeparatesDifferentAgents()
    {
        var a = SubAgentHost.CacheKey(Desc("同正文", "agent-a"));
        var b = SubAgentHost.CacheKey(Desc("同正文", "agent-b"));

        b.Should().NotBe(a);
    }

    // ── T7：缓存失效判据反转成只读白名单 ─────────────────────────────────

    [Theory]
    [InlineData("CreateFile")]      // 明确登记过的写盘工具
    [InlineData("NewlyAddedWriter")]// ★ 新工具**没登记** —— 本条就是为它
    [InlineData("GetExecutionStatus")] // 读活状态：不在白名单 ⇒ 也清（安全侧）
    [InlineData("")]
    public void T7_AnythingNotExplicitlyReadOnlyInvalidates(string tool)
    {
        ReadOnlyCallCache.MayInvalidateCache(tool).Should()
            .BeTrue("不在只读白名单里的一律视为可能改变世界（fail-closed）");
    }

    [Theory]
    [InlineData("ReadFile")]
    [InlineData("SosGetProjectTree")]
    [InlineData("WebSearch")]
    public void T7_ReadOnlyWhitelistDoesNotInvalidate(string tool)
    {
        ReadOnlyCallCache.MayInvalidateCache(tool).Should().BeFalse();
    }

    [Theory]
    [InlineData("TodoWrite")]
    [InlineData("AppendWorkingMemory")]
    public void T7_HarmlessToolsDoNotWipeTheCache(string tool)
    {
        // 回归：写待办把读缓存全废 = 短路等于没做
        ReadOnlyCallCache.MayInvalidateCache(tool).Should().BeFalse();
    }

    [Fact]
    public void T7_MiddlewareUsesTheSafePolicy()
    {
        var src = File.ReadAllText(
                Path.Combine(TestRepo.Root(), "src", "Agent", "Middlewares", "AgentMiddlewares.cs"),
                Encoding.UTF8)
            .Replace("\r\n", "\n");

        src.Should().Contain("ReadOnlyCallCache.MayInvalidateCache(functionName)",
            "清缓存必须走安全侧判据");
        // ★ 2026-11-29：重试判据后来加了"写工具也可重试"的开关（RetryOptions.MutatingRetry），
        //   变量名从 safeToRetry 变成 mutating + mayRetry 组合。断言改为钉**判据来源**：
        //   仍然必须走 IsMutating（合并到 MayInvalidateCache 会把读活状态工具的重试也禁掉）。
        src.Should().Contain("ReadOnlyCallCache.IsMutating(functionName)",
            "重试判据仍用 IsMutating —— 两条策略不能合并（合并会把读活状态工具的重试也禁掉）");
        src.Should().Contain("!mutating || retryOptions.MutatingRetry",
            "有副作用的工具默认不自动重试，只在显式开启 MutatingRetry 时才允许");
    }

    // ── T8：装配期同名工具断言 ──────────────────────────────────────────

    [Fact]
    public void T8_FactoryDetectsDuplicateToolNames()
    {
        var src = FactorySource();

        src.Should().Contain("GroupBy(t => t.Name, StringComparer.Ordinal)",
            "同名判定要与框架一致（Ordinal）");
        src.Should().Contain("[工具重名]", "发现重名必须留一条点名日志，否则报错现场离根因太远");
        src.Should().Contain("tools = tools.Where(t => seen.Add(t.Name)).ToList();",
            "保留首次出现者，别让框架在首次对话时抛 InvalidOperationException");
    }
}
