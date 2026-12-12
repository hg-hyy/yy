using System.IO;
using Agent.Middlewares;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 工具定义账本（2026-11-29，借鉴清单 ⑨）。
///
/// <para>它不改变请求内容（端点无状态，每轮必须发全量 tools），只把两件事变成可观测的：
/// ① 同一会话里工具集有没有变（每次变化都让前缀缓存从该点起失效）；
/// ② 累计发了多少 schema 字符（若端点支持复用，这就是本可省下的量）。</para>
/// </summary>
public class ToolSchemaLedgerTests
{
    private static AgentMiddlewares.RequestShape Shape(string hash, params string[] names) => new(
        InstructionsChars: 0,
        InstructionsHash: "0000000000000000",
        ToolNames: names.ToList(),
        ToolSchemaHash: hash,
        ToolCount: names.Length,
        ToolChars: 1200,
        MessageCount: 1,
        MessageChars: 10,
        MessageHash: "0000000000000000");

    [Fact]
    public void FirstObservation_IsNotAChange()
    {
        var session = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var result = ToolSchemaLedger.Observe(session, Shape("aaaaaaaaaaaaaaaa", "ReadFile", "WriteFile"));

            result.First.Should().BeTrue();
            result.Changed.Should().BeFalse("第一次观察没有可比对象，不算变化");
            result.ReusableChars.Should().Be(1200, "这一轮的 schema 字符数就是'若可复用'能省下的量");
        }
        finally { ToolSchemaLedger.Forget(session); }
    }

    [Fact]
    public void SameShape_ReportsNoChange()
    {
        var session = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ToolSchemaLedger.Observe(session, Shape("aaaaaaaaaaaaaaaa", "ReadFile"));
            var second = ToolSchemaLedger.Observe(session, Shape("aaaaaaaaaaaaaaaa", "ReadFile"));

            second.First.Should().BeFalse();
            second.Changed.Should().BeFalse("hash 相同 = 这一段没变，前缀缓存还能命中");
            ToolSchemaLedger.ChangesOf(session).Should().Be(0);
        }
        finally { ToolSchemaLedger.Forget(session); }
    }

    [Fact]
    public void ChangedShape_ReportsAddedAndRemoved()
    {
        var session = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ToolSchemaLedger.Observe(session, Shape("aaaaaaaaaaaaaaaa", "ReadFile", "WriteFile"));
            var changed = ToolSchemaLedger.Observe(session, Shape("bbbbbbbbbbbbbbbb", "ReadFile", "Grep"));

            changed.Changed.Should().BeTrue();
            changed.Added.Should().BeEquivalentTo(["Grep"]);
            changed.Removed.Should().BeEquivalentTo(["WriteFile"]);
            ToolSchemaLedger.ChangesOf(session).Should().Be(1);
        }
        finally { ToolSchemaLedger.Forget(session); }
    }

    [Fact]
    public void DifferentSessions_AreIndependent()
    {
        var a = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        var b = "ledger-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ToolSchemaLedger.Observe(a, Shape("aaaaaaaaaaaaaaaa", "ReadFile"));
            // 另一个会话拿到完全不同的工具集，对 a 来说是"第一次"，不算变化
            var other = ToolSchemaLedger.Observe(b, Shape("cccccccccccccccc", "RunShellCommand"));

            other.First.Should().BeTrue();
            ToolSchemaLedger.ChangesOf(a).Should().Be(0);
            ToolSchemaLedger.ChangesOf(b).Should().Be(0);
        }
        finally
        {
            ToolSchemaLedger.Forget(a);
            ToolSchemaLedger.Forget(b);
        }
    }

    /// <summary>
    /// 守住"不做假增量"：请求路径上不许把 Tools 清空/置 null。
    /// <para>端点无状态，省掉 tools = 模型看不见工具（表现为"它不动手了"，不报错）。
    /// 这条断言防止后来者为了省 token 在中间件里偷偷做"增量发送"。</para>
    /// </summary>
    [Fact]
    public void RequestPath_NeverDropsTools()
    {
        var root = TestRepo.Root();
        foreach (var file in new[]
                 {
                     Path.Combine(root, "src", "Agent", "Middlewares", "AgentMiddlewares.cs"),
                     Path.Combine(root, "src", "Agent", "Middlewares", "AgentRequestLog.cs"),
                 })
        {
            var code = File.ReadAllText(file).Replace("\r\n", "\n");
            code.Should().NotContain("Tools = null", $"{Path.GetFileName(file)} 不许清空工具定义");
            code.Should().NotContain("Tools = []", $"{Path.GetFileName(file)} 不许清空工具定义");
        }
    }
}
