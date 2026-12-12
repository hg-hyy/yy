using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// A2A JSON-RPC 方法名兼容层（2026-12-01）。
///
/// <para>官方 <c>A2AServer</c> 只认 proto 风格方法名（<c>SendMessage</c>），而规范文本写的是
/// <c>message/send</c> —— 照规范手写的客户端会拿到 <c>-32601 Method not found</c>，
/// 且这个错误看起来像"服务没实现"。这一层在入口把规范名改写成 proto 名。</para>
///
/// <para>判据重点：**不该改写的一个字都不能动**（proto 名、未知方法、坏 JSON 都要原样放行），
/// 否则会把正常请求弄坏。</para>
/// </summary>
public class A2AMethodAliasTests
{
    [Theory]
    [InlineData("message/send", "SendMessage")]
    [InlineData("message/stream", "SendStreamingMessage")]
    [InlineData("tasks/get", "GetTask")]
    [InlineData("tasks/cancel", "CancelTask")]
    [InlineData("tasks/resubscribe", "SubscribeToTask")]
    [InlineData("tasks/pushNotificationConfig/set", "CreateTaskPushNotificationConfig")]
    [InlineData("tasks/pushNotificationConfig/delete", "DeleteTaskPushNotificationConfig")]
    public void CanonicalName_IsRewritten(string canonical, string expected)
    {
        // 用拼接而不是原始插值字符串：JSON 的 {} 与 {{ }} 会打架
        string body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + canonical + "\",\"params\":{}}";

        A2AMethodAliases.TryRewrite(body, out string rewritten).Should().BeTrue();

        rewritten.Should().Contain($"\"method\":\"{expected}\"");
        // 其余字段原样保留
        rewritten.Should().Contain("\"jsonrpc\":\"2.0\"").And.Contain("\"id\":1");
    }

    [Fact]
    public void ProtoName_IsLeftAlone()
    {
        string body = """{"jsonrpc":"2.0","id":1,"method":"SendMessage","params":{}}""";

        A2AMethodAliases.TryRewrite(body, out _).Should().BeFalse("已经是 SDK 认的名字，改了反而坏");
    }

    [Fact]
    public void UnknownMethod_IsLeftAlone()
    {
        A2AMethodAliases.TryRewrite("""{"jsonrpc":"2.0","id":1,"method":"tasks/whatever"}""", out _)
            .Should().BeFalse();
    }

    [Fact]
    public void InvalidJson_IsLeftAlone()
    {
        A2AMethodAliases.TryRewrite("{not json", out _).Should().BeFalse("坏 JSON 交给下游按 -32700 报错");
        A2AMethodAliases.TryRewrite("", out _).Should().BeFalse();
    }

    [Fact]
    public void BatchArray_RewritesEachItem()
    {
        string body = """
            [{"jsonrpc":"2.0","id":1,"method":"tasks/get","params":{"id":"t1"}},
             {"jsonrpc":"2.0","id":2,"method":"SendMessage","params":{}}]
            """;

        A2AMethodAliases.TryRewrite(body, out string rewritten).Should().BeTrue();

        rewritten.Should().Contain("\"GetTask\"");
        rewritten.Should().Contain("\"SendMessage\"", "proto 名那一项保持不变");
    }

    [Fact]
    public void ParamsAreUntouched()
    {
        string body = """{"jsonrpc":"2.0","id":7,"method":"message/send","params":{"message":{"parts":[{"text":"你好"}]}}}""";

        A2AMethodAliases.TryRewrite(body, out string rewritten).Should().BeTrue();

        rewritten.Should().Contain("你好").And.Contain("\"id\":7");
    }
}
