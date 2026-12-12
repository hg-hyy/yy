using Agent.Middlewares;
using Agent.Providers;
using Agent.Tools;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-15 运行时审计「第一批」修复的回归看门人。
/// 每条对应 <c>docs/agent-runtime-audit-2026-11-15.md</c> 里的一个编号，
/// 修的是**行为**而不是文案 —— 所以断言都落在结构上（源类型 / content 类型 / 映射值），
/// 不依赖任何提示文本，后续改文案不会误红。
/// </summary>
public class AgentRuntimeAuditRegressionTests
{
    // ────────────────────────────────────────────────────────────────
    // H1：RAG 注入的文档段落不得被当成「用户说过的话」落库并永久回放
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void StorageFilter_DropsContextProviderMessages()
    {
        var userSaid = new ChatMessage(ChatRole.User, "帮我看看这个方案");
        var rag = new ChatMessage(ChatRole.User, "【检索片段】电气安全规范 第 4.2 条……")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "TextSearchProvider");
        var replay = new ChatMessage(ChatRole.User, "（历史回放）")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "VectorChatHistoryProvider");

        var kept = VectorChatHistoryProvider.DefaultStorageFilter(new[] { userSaid, rag, replay }).ToList();

        kept.Should().ContainSingle("只有用户自己说的话该进历史");
        kept[0].Text.Should().Be("帮我看看这个方案");

        // 反证：三者来源确实不同，否则上面的断言等于什么都没测
        rag.GetAgentRequestMessageSourceType().Should().Be(AgentRequestMessageSourceType.AIContextProvider);
        userSaid.GetAgentRequestMessageSourceType().Should().Be(AgentRequestMessageSourceType.External);
    }

    // ────────────────────────────────────────────────────────────────
    // T1（P0）：工具协议是**结构**，不是文本 —— 压平 ⇒ 模型不干活
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void GlmSanitize_KeepsFunctionCallStructure()
    {
        var assistant = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new TextContent("我先读一下文件"),
            new FunctionCallContent("call_1", "read_file",
                new Dictionary<string, object?> { ["path"] = "a.txt", ["category"] = "Logs" }),
        });

        var result = GlmCompatibilityMiddleware.Sanitize(new[] { assistant });
        var mine = result.Single(m => m.Role == ChatRole.Assistant);

        var call = mine.Contents.OfType<FunctionCallContent>().SingleOrDefault();
        call.Should().NotBeNull("tool_calls 必须以结构形态留在消息里，压成字符串等于调用凭空消失");
        call!.CallId.Should().Be("call_1");
        call.Name.Should().Be("read_file");
    }

    [Fact]
    public void GlmSanitize_KeepsFunctionResultStructure()
    {
        var tool = new ChatMessage(ChatRole.Tool, new List<AIContent>
        {
            new FunctionResultContent("call_1", "文件内容……"),
        });

        var result = GlmCompatibilityMiddleware.Sanitize(new[] { tool });
        var mine = result.Single(m => m.Role == ChatRole.Tool);

        mine.Contents.OfType<FunctionResultContent>().SingleOrDefault()
            .Should().NotBeNull("工具结果必须带 CallId 回去，否则端点 400 / 模型无法归因");
    }

    [Fact]
    public void GlmSanitize_StillFlattensPlainMultiContent()
    {
        // ★ 旧行为必须保住：纯文本多 content 仍合并成一条字符串。
        //   GLM 端点对「数组型 content」报 1210，这条规避手段不能因为修 P0 而被顺手拆掉。
        var msg = new ChatMessage(ChatRole.User, new List<AIContent>
        {
            new TextContent("第一段"),
            new TextContent("第二段"),
        });

        var result = GlmCompatibilityMiddleware.Sanitize(new[] { msg });
        var mine = result.Single(m => m.Role == ChatRole.User);

        mine.Contents.Should().ContainSingle("无工具协议的纯文本消息仍应合并（1210 规避）");
        mine.Text.Should().Be("第一段第二段");
    }

    // ────────────────────────────────────────────────────────────────
    // K4：PII 占位符序号必须**批次内唯一**，否则还原时张冠李戴
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void PiiPlaceholders_DoNotCollideAcrossMessages()
    {
        var wasEnabled = PiiRedactor.Enabled;
        PiiRedactor.Enabled = true;
        try
        {
            var (msgs, map) = PiiRedactor.RedactMessagesWithMap(new[]
            {
                new ChatMessage(ChatRole.User, "主服务器 192.168.1.10 不通"),
                new ChatMessage(ChatRole.User, "备用服务器 10.0.0.5 也不通"),
            });

            // 前置事实：确实命中了两条不同原文（否则下面的还原断言是空过）
            map.Should().HaveCount(2, "两个不同 IP 必须各自拿到独立占位符");

            // 旧实现：两条消息都产出 [IP_1]，后写入者覆盖前者 ⇒ 第一条也被还原成 10.0.0.5
            PiiRedactor.Restore(msgs[0].Text, map).Should().Contain("192.168.1.10");
            PiiRedactor.Restore(msgs[1].Text, map).Should().Contain("10.0.0.5");
        }
        finally
        {
            PiiRedactor.Enabled = wasEnabled;
        }
    }

    // ────────────────────────────────────────────────────────────────
    // T3：剪枝 locator 必须真的能读 —— 顺带把路径穿越堵死
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void LogsLocator_ResolvesToRealFile_AndRejectsTraversal()
    {
        var name = $"audit-{Guid.NewGuid():N}.txt";
        var dir = System.IO.Path.Combine(Core.Helpers.AppLogFiles.LogsDirectory, "toolout");
        System.IO.Directory.CreateDirectory(dir);
        var full = System.IO.Path.Combine(dir, name);
        System.IO.File.WriteAllText(full, "hello");

        try
        {
            // ① 正路：locator "toolout/x.txt" 必须解析成真实存在的文件
            var resolved = BuiltinTools.TryResolveLogsPath("toolout", name);
            resolved.Should().NotBeNull("剪枝文案给的 locator 必须能读，否则模型只能原样重跑");
            System.IO.File.Exists(resolved!).Should().BeTrue();

            // ② 目录必须真实存在（否则不该冒充命中）
            BuiltinTools.TryResolveLogsPath("no-such-subdir", name).Should().BeNull();

            // ③ 路径穿越一律拒绝
            BuiltinTools.TryResolveLogsPath("..", name).Should().BeNull();
            BuiltinTools.TryResolveLogsPath("toolout", "../../../windows/win.ini").Should().BeNull();
        }
        finally
        {
            try { System.IO.File.Delete(full); } catch { /* 清理失败不影响断言 */ }
        }
    }
}
