// ─────────────────────────────────────────────────────────────────────────────
// A2AProtocolTests —— A2A 客户端 A 档（2026-11-15）
//
// 原实现只取 response.Text：远端回 Artifact / DataPart 时，模型看到的是
// 「远端 Agent 未返回文本内容」。这里把纯逻辑层钉住，保证：
//   · 地址/绑定/工具名的边界行为不回归；
//   · 各类 AIContent（含 A2A 原始 Part / Artifact / AgentTask）都能落成文本；
//   · 卡片安全声明与 401/403/404 的排查提示可读；
//   · 工具挂载不需要先联网（卡片缓存为空时也能建出工具）。
// 真实 HTTP 链路（card 发现 → 消息 → 流式）由 verify-a2a 契约 harness 覆盖。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text.Json;
using A2A;
using Agent.Services;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace StudioTest;

public class A2AProtocolTests
{
    private sealed class RawContent : AIContent
    {
        public RawContent(object raw) => RawRepresentation = raw;
    }

    private static ChatMessage Msg(params AIContent[] contents)
        => new(ChatRole.Assistant, contents.ToList());

    // ── 地址与绑定 ──────────────────────────────────────────────

    [Fact]
    public void NormalizeBaseUri_KeepsTrailingSlash_AndPathPrefix()
    {
        var uri = A2AProtocol.NormalizeBaseUri("https://Example.com/a2a/v1");
        uri.AbsoluteUri.Should().Be("https://example.com/a2a/v1/");

        A2AProtocol.CardUrl(uri).AbsoluteUri
            .Should().Be("https://example.com/a2a/v1/.well-known/agent-card.json",
                "带路径前缀时不能把 well-known 挂到上一级");
    }

    [Fact]
    public void NormalizeBaseUri_RejectsNonHttpSchemes()
    {
        Action relative = () => A2AProtocol.NormalizeBaseUri("/local/path");
        Action ftp = () => A2AProtocol.NormalizeBaseUri("ftp://host/x");
        Action empty = () => A2AProtocol.NormalizeBaseUri("");

        relative.Should().Throw<ArgumentException>();
        ftp.Should().Throw<ArgumentException>();
        empty.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void CacheKey_IgnoresCaseAndTrailingSlash()
    {
        A2AProtocol.CacheKey("https://Host/a/")
            .Should().Be(A2AProtocol.CacheKey("https://host/a"));
    }

    [Fact]
    public void BuildClientOptions_AutoIsNull_AndBindingsAreHonored()
    {
        A2AProtocol.BuildClientOptions("auto").Should().BeNull();
        A2AProtocol.BuildClientOptions(null).Should().BeNull();
        A2AProtocol.BuildClientOptions("unknown").Should().BeNull();

        A2AProtocol.BuildClientOptions("HTTP-JSON")!.PreferredBindings
            .Should().Contain(ProtocolBindingNames.HttpJson);
        A2AProtocol.BuildClientOptions("json_rpc").Should().BeNull("下划线不是约定的写法");
        A2AProtocol.BuildClientOptions("json-rpc")!.PreferredBindings
            .Should().Contain(ProtocolBindingNames.JsonRpc);
    }

    // ── 工具命名 / 描述 ──────────────────────────────────────────

    [Fact]
    public void BuildToolName_SlugifiesAndDeduplicates()    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string first = A2AProtocol.BuildToolName("Report Writer", "host", 0, used);
        string second = A2AProtocol.BuildToolName("Report Writer", "host", 1, used);

        first.Should().Be("a2a_report_writer");
        second.Should().Be("a2a_report_writer_2");
    }

    [Fact]
    public void BuildToolName_FallsBackToHostAndCapsLength()
    {
        var used1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        A2AProtocol.BuildToolName("中文名", "example.com", 0, used1)
            .Should().StartWith("a2a_agent_1", "非 ASCII 名称必须退化成稳定占位，不能把中文塞进工具名");

        var used2 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string longName = A2AProtocol.BuildToolName(new string('A', 80), "host", 0, used2);
        longName.Length.Should().BeLessThanOrEqualTo(44);
    }

    [Fact]
    public void BuildToolDescription_CarriesSkillsSecurityAndStreaming()
    {
        string text = A2AProtocol.BuildToolDescription(
            "报表 Agent", "生成报表", ["盘点", "导出"], ["bearer（http）"], streaming: true);

        text.Should().Contain("报表 Agent");
        text.Should().Contain("盘点、导出");
        text.Should().Contain("鉴权（bearer");
        text.Should().Contain("流式返回");
        text.Should().Contain("query 传一段完整");
    }

    [Fact]
    public void BuildToolDescription_ClipsOverlongDescription()
    {
        string text = A2AProtocol.BuildToolDescription("A", new string('x', 900), null, null, false);
        text.Length.Should().BeLessThan(600);
        text.Should().Contain("…");
    }

    // ── 安全声明 / 错误提示 ──────────────────────────────────────

    [Fact]
    public void ParseSecuritySchemes_HandlesObjectAndArrayShapes()
    {
        A2AProtocol.ParseSecuritySchemes(
                """{"bearer":{"httpAuthSecurityScheme":{"scheme":"bearer"}},"oauth":{"oauth2SecurityScheme":{}}}""")
            .Should().BeEquivalentTo(["bearer", "oauth"]);

        A2AProtocol.ParseSecuritySchemes("""[{"name":"apiKey","type":"apiKey"},"mtls"]""")
            .Should().BeEquivalentTo(["apiKey", "mtls"]);
    }

    [Fact]
    public void ParseSecuritySchemes_EmptyOrBrokenJsonIsEmpty()
    {
        A2AProtocol.ParseSecuritySchemes(null).Should().BeEmpty();
        A2AProtocol.ParseSecuritySchemes("{}").Should().BeEmpty();
        A2AProtocol.ParseSecuritySchemes("null").Should().BeEmpty();
        A2AProtocol.ParseSecuritySchemes("{not json").Should().BeEmpty();
    }

    [Fact]
    public void ErrorHints_AreActionable()
    {
        A2AProtocol.ParseStatus("HTTP 403: forbidden").Should().Be(System.Net.HttpStatusCode.Forbidden);
        A2AProtocol.ParseStatus("nothing useful").Should().BeNull();

        A2AProtocol.AuthHint(System.Net.HttpStatusCode.Unauthorized)
            .Should().Contain("A2A 配置").And.Contain("Headers");
        A2AProtocol.CardErrorHint(System.Net.HttpStatusCode.NotFound, "")
            .Should().Contain("agent-card.json");
        A2AProtocol.CardErrorHint(null, "failed to parse response")
            .Should().Contain("不是合法的 AgentCard JSON");
    }

    // ── 响应格式化：这是「不只取 Text」的核心 ─────────────────────

    [Fact]
    public void FormatResponse_KeepsPlainText()
    {
        string text = A2AProtocol.FormatResponse(
            [Msg(new TextContent("第一段"), new TextContent("第二段"))], "回退");
        text.Should().Be("第一段第二段");
    }

    [Fact]
    public void FormatResponse_KeepsDataAndUriParts()
    {
        string text = A2AProtocol.FormatResponse(
            [Msg(new DataContent(new byte[] { 65, 66, 67 }, "text/plain"),
                 new UriContent("https://example.com/r.pdf", "application/pdf"))],
            "回退");

        text.Should().Contain("[数据 text/plain").And.Contain("ABC", "文本类 data URI 要解成模型能直读的内容");
        text.Should().NotContain("QUJD", "不要把 base64 原文丢给模型自己解");
        text.Should().Contain("[链接 application/pdf]").And.Contain("r.pdf");
        text.Should().NotContain("回退", "有内容时不该用 fallback 顶替");
    }

    [Fact]
    public void TryDecodeTextDataUri_DecodesTextOnly()
    {
        A2AProtocol.TryDecodeTextDataUri("data:application/json;base64,eyJyb3dzIjozfQ==")
            .Should().Be("""{"rows":3}""");
        A2AProtocol.TryDecodeTextDataUri("data:text/plain;base64,QUJD").Should().Be("ABC");
        A2AProtocol.TryDecodeTextDataUri("data:image/png;base64,QUJD").Should().BeNull("二进制不解码");
        A2AProtocol.TryDecodeTextDataUri("https://example.com/a.json").Should().BeNull();
        A2AProtocol.TryDecodeTextDataUri("data:text/plain;base64,!!!not-base64").Should().BeNull();
    }

    [Fact]
    public void FormatResponse_ExpandsRawPartArtifactAndTask()
    {
        using var doc = JsonDocument.Parse("""{"rows":3}""");

        var artifact = new Artifact { Name = "报表" };
        artifact.Parts.Add(Part.FromText("附表内容"));
        artifact.Parts.Add(Part.FromData(doc.RootElement.Clone()));

        var task = new AgentTask
        {
            Id = "task-42",
            Status = new A2A.TaskStatus { State = TaskState.Completed }
        };

        string text = A2AProtocol.FormatResponse(
            [Msg(new RawContent(Part.FromText("来自 Part 的正文")),
                 new RawContent(artifact),
                 new RawContent(task))],
            "回退");

        text.Should().Contain("来自 Part 的正文");
        text.Should().Contain("[产物 报表]").And.Contain("附表内容").And.Contain("结构化数据");
        text.Should().Contain("[任务 task-42 · Completed]");
    }

    [Fact]
    public void FormatResponse_FallsBackOnlyWhenNoContents()
    {
        A2AProtocol.FormatResponse(null, "  回退文本  ").Should().Be("回退文本");
        A2AProtocol.FormatResponse([Msg()], "").Should().BeEmpty();
    }

    [Fact]
    public void FormatUpdate_ReturnsOnlyIncrement()
    {
        A2AProtocol.FormatUpdate([new TextContent("增量")], "全文").Should().Be("增量");
        A2AProtocol.FormatUpdate(null, "回退增量").Should().Be("回退增量");
        A2AProtocol.FormatUpdate([], "回退增量").Should().Be("回退增量");
    }

    // ── 工具挂载（不联网） ───────────────────────────────────────

    [Fact]
    public void GetTools_BuildsOfflineAndFiltersDisabledEndpoints()
    {
        var storage = new Mock<IStorageService>();
        storage.SetupGet(s => s.ConfigModel).Returns(new ConfigModel
        {
            A2AConfig = new A2AConfig
            {
                Agents =
                [
                    new A2AAgentConfig { Name = "Writer", Url = "https://a.example.com/", IsEnabled = true },
                    new A2AAgentConfig { Name = "Off", Url = "https://b.example.com/", IsEnabled = false },
                    new A2AAgentConfig { Name = "NoUrl", Url = "", IsEnabled = true }
                ]
            }
        });

        var tools = new A2AService(storage.Object).GetTools();

        // 每个启用端点 2 条（发消息 + 生命周期），未启用/无地址的不建
        tools.Should().HaveCount(2, "卡片缓存为空也必须能在启动时建出工具（不能等远端）");
        tools.Should().Contain(t => t.Name == "a2a_writer");
        tools.Should().Contain(t => t.Name.EndsWith("_task", StringComparison.Ordinal));
        tools.Single(t => t.Name == "a2a_writer")
             .Description.Should().Contain("query 传一段完整");
    }

    [Fact]
    public void GetTools_DeduplicatesNamesAcrossEndpoints()
    {
        var storage = new Mock<IStorageService>();
        storage.SetupGet(s => s.ConfigModel).Returns(new ConfigModel
        {
            A2AConfig = new A2AConfig
            {
                Agents =
                [
                    new A2AAgentConfig { Name = "Same", Url = "https://a.example.com/" },
                    new A2AAgentConfig { Name = "Same", Url = "https://b.example.com/" }
                ]
            }
        });

        var tools = new A2AService(storage.Object).GetTools();

        // 每个端点 2 条：发消息 + 任务生命周期（2026-12-01）
        tools.Should().HaveCount(4);
        tools.Select(t => t.Name).Should().OnlyHaveUniqueItems();
        tools.Should().Contain(t => t.Name == "a2a_same");
        tools.Should().Contain(t => t.Name == "a2a_same_2");
        tools.Count(t => t.Name.Contains("_task", StringComparison.Ordinal))
             .Should().Be(2, "两个端点各有一条任务生命周期工具");
    }

    // ── 任务生命周期（2026-12-01）────────────────────────────────

    [Theory]
    [InlineData(TaskState.Working, "TASK_STATE_WORKING")]
    [InlineData(TaskState.Submitted, "TASK_STATE_SUBMITTED")]
    [InlineData(TaskState.Completed, "TASK_STATE_COMPLETED")]
    [InlineData(TaskState.Canceled, "TASK_STATE_CANCELED")]
    [InlineData(TaskState.InputRequired, "TASK_STATE_INPUT_REQUIRED")]
    [InlineData(TaskState.Unspecified, "TASK_STATE_UNSPECIFIED")]
    public void StateName_MatchesProtocolSpelling(TaskState state, string expected)
        => A2AProtocol.StateName(state).Should().Be(expected);

    [Fact]
    public void FormatTask_ShowsTerminalFlagAndStatus()
    {
        var snapshot = new Agent.Interfaces.A2ATaskSnapshot(
            TaskId: "task-1",
            ContextId: "ctx-1",
            State: "TASK_STATE_COMPLETED",
            IsTerminal: true,
            StatusMessage: "全部用例通过",
            Text: "报告正文",
            HistoryCount: 3);

        string text = A2AProtocol.FormatTask(snapshot);

        text.Should().Contain("task-1").And.Contain("TASK_STATE_COMPLETED").And.Contain("终态");
        text.Should().Contain("全部用例通过");
        text.Should().Contain("报告正文");
        text.Should().Contain("3 条");
    }

    [Fact]
    public void BuildSendRequest_UsesFreshMessageIdEachTime()
    {
        var a = A2AProtocol.BuildSendRequest("你好");
        var b = A2AProtocol.BuildSendRequest("你好");

        a.Message.MessageId.Should().NotBeNullOrEmpty();
        a.Message.MessageId.Should().NotBe(b.Message.MessageId, "复用 messageId 会被远端当重放");
        a.Message.Role.Should().Be(Role.User);
        A2AProtocol.TextOfMessage(a.Message).Should().Be("你好");
    }

    [Fact]
    public void TextOfMessage_JoinsPartsInsteadOfTypeName()
    {
        var message = new Message
        {
            MessageId = "m1",
            Role = Role.Agent,
            Parts = [new Part { Text = "第一段" }, new Part { Text = "第二段" }],
        };

        // 旧实现走 ToString()，得到的是类型名而不是内容
        A2AProtocol.TextOfMessage(message).Should().Be("第一段第二段");
    }
}
