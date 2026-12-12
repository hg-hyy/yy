// ─────────────────────────────────────────────────────────────────────────────
// AgentRuntimeAuditBatch6Tests —— 第六批（C2 / C4 / C6 / K5 / H2 / H3 / H4）的看门人。
//
// K5 / H4 / C4 有纯函数，直接测行为；
// C2 / C6 / H2 / H3 是「口径与契约」类改动，用静态断言钉住形状（这类问题一旦回退
// 完全没有任何报错，只会表现为"账单变贵 / 少 10 条历史 / 磁盘涨"）。
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Text;
using Agent.Providers;
using Core.Models;
using FluentAssertions;
using Shared.Services;
using Core.Services;
using Xunit;
using MEAI = Microsoft.Extensions.AI;

namespace StudioTest;

public class AgentRuntimeAuditBatch6Tests
{
    private static string RepoFile(params string[] parts)
        => File.ReadAllText(Path.Combine(TestRepo.Root(), Path.Combine(parts)), Encoding.UTF8)
            .Replace("\r\n", "\n");

    private static List<MEAI.ChatMessage> Msgs(params (MEAI.ChatRole Role, int Chars)[] spec)
        => [.. spec.Select(s => new MEAI.ChatMessage(s.Role, new string('中', s.Chars)))];

    // ── K5：削历史对齐到「用户轮」开头 ────────────────────────────────────

    [Fact]
    public void K5_CutAlignsToUserTurnStart()
    {
        // 0:user 1:assistant 2:user 3:assistant(tool_call) 4:tool
        // 预算只够后两条 ⇒ 按字符会停在 msg3（assistant），窗口从"没有用户提问"开始
        var messages = Msgs(
            (MEAI.ChatRole.User, 100),
            (MEAI.ChatRole.Assistant, 100),
            (MEAI.ChatRole.User, 100),
            (MEAI.ChatRole.Assistant, 100),
            (MEAI.ChatRole.Tool, 100));

        var kept = VectorChatHistoryProvider.TrimToBudget(messages, tokenBudget: 350);

        kept[0].Role.Should().Be(MEAI.ChatRole.User,
            "窗口必须从某一轮用户提问开始——否则模型看到一段没有问题的工具调用");
        kept.Should().HaveCount(3, "对齐后是 msg2..msg4");
    }

    [Fact]
    public void K5_AlignmentIsBounded()
    {
        // 用户那条消息巨大：对齐会把整轮几十万字符拖回来 ⇒ 必须放弃对齐，保留按字符的切点
        var messages = Msgs(
            (MEAI.ChatRole.User, 20000),
            (MEAI.ChatRole.Assistant, 100),
            (MEAI.ChatRole.Assistant, 100),
            (MEAI.ChatRole.Tool, 100));

        var kept = VectorChatHistoryProvider.TrimToBudget(messages, tokenBudget: 400);

        kept[0].Role.Should().NotBe(MEAI.ChatRole.User, "对齐代价超过上限时必须放弃");
        kept.Should().HaveCountLessThan(4, "不能把 20000 字符那条又拖回来");
    }

    [Fact]
    public void K5_AlreadyAlignedStaysUntouched()
    {
        // 预算刚好让切点落在 msg2（User）上 ⇒ 不该再多留也不该再少留
        var messages = Msgs(
            (MEAI.ChatRole.User, 100),
            (MEAI.ChatRole.Assistant, 100),
            (MEAI.ChatRole.User, 100),
            (MEAI.ChatRole.Assistant, 100));

        var kept = VectorChatHistoryProvider.TrimToBudget(messages, tokenBudget: 300);

        kept[0].Role.Should().Be(MEAI.ChatRole.User);
        kept.Should().HaveCount(2, "切点本来就在用户轮开头，对齐逻辑不该再往前挪");
    }

    // ── H4：删会话要清旁路产物 ───────────────────────────────────────────

    [Fact]
    public void H4_PurgeArtifactsRemovesSidecarFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "studio-purge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string sid = "session-abc";
            File.WriteAllText(AgentSessionLog.PathOf(sid, root), "{}");
            File.WriteAllText(AgentSessionLog.MessagesPathOf(sid, root), "{}");

            var removed = AgentSessionLog.PurgeArtifacts(sid, root);

            removed.Should().BeGreaterThanOrEqualTo(2);
            File.Exists(AgentSessionLog.PathOf(sid, root)).Should().BeFalse("事件日志要删");
            File.Exists(AgentSessionLog.MessagesPathOf(sid, root)).Should().BeFalse("消息正文要删");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void H4_PurgeArtifactsIsSafeWithBadInput()
    {
        // 不存在 / 空 / 带路径分隔符：一律不抛、不越界删
        AgentSessionLog.PurgeArtifacts(null).Should().Be(0);
        AgentSessionLog.PurgeArtifacts("").Should().Be(0);
        AgentSessionLog.PurgeArtifacts("../../etc/passwd").Should().Be(0,
            "sanitize 之后是普通文件名，绝不会真的删到上级目录");
    }

    [Fact]
    public void H4_DeleteSessionAlsoPurgesArtifacts()
    {
        var src = RepoFile("src", "Agent", "Providers", "VectorChatHistoryProvider.cs");

        src.Should().Contain("AgentSessionLog.PurgeArtifacts(uiSessionId)",
            "删会话必须连带清旁路文件，否则「会话删了磁盘还在涨」");
        src.Should().Contain("ClearMirror(sessionDbKey)",
            "库行清了但镜像留着 = 模型还能看见已删的对话");
    }

    // ── C4：字符预算要能换算成估算 token ─────────────────────────────────

    [Fact]
    public void C4_EstimateTokensIsConservative()
    {
        AiModelLimits.EstimateTokens(0).Should().Be(0);
        AiModelLimits.EstimateTokens(-5).Should().Be(0);

        // 0.6 token/字符，向上取整
        AiModelLimits.EstimateTokens(100).Should().Be(60);
        AiModelLimits.EstimateTokens(101).Should().Be(61, "向上取整，宁可高估");

        // ★ 2026-12-04（P1-6）：没有配置时直接用 **token** 默认值，不再从字符默认值反推
        //   （旧实现 = EstimateTokens(12000) = 7200；那是"字符预算的换算结果"，
        //    现在 token 是一等配置，默认值独立存在）。
        AiModelLimits.HistoryTokenBudget(null)
            .Should().Be(AiModelLimits.DefaultHistoryTokenBudget);
    }

    [Fact]
    public void C4_RequestShapeReportsEstimatedTokens()
    {
        var messages = Msgs((MEAI.ChatRole.User, 10));
        var options = new MEAI.ChatOptions { Instructions = "12345678" };

        var shape = Agent.Middlewares.AgentMiddlewares.DescribeRequestShape(messages, options);

        // 既有断言（instr=8字 / tools=0个/0字 / msgs=2条/）必须仍然成立 —— 追加而非改格式
        shape.Should().Contain("instr=8字").And.Contain("tools=0个/0字").And.Contain("msgs=1条/");
        shape.Should().Contain("tok)", "必须给出估算 token，否则字符预算没法对着窗口算");
    }

    // ── C6：压缩阈值单位必须写明 ────────────────────────────────────────

    [Fact]
    public void C6_CompactionThresholdUnitIsDocumented()
    {
        var src = RepoFile("src", "Core", "Models", "AiModelLimits.cs");

        src.Should().Contain("UTF-8 字节",
            "压缩阈值不是真分词器 token，必须在唯一真源里写明单位");
        src.Should().Contain("审计 C6");
        src.Should().Contain("不要按\"窗口 128k 就设 100k\"来调");
    }

    // ── C2：Agent 级 Provider 看不到历史，这条前提要写死在基类上 ──────────

    [Fact]
    public void C2_PreconditionIsWrittenOnTheBaseClass()
    {
        var src = RepoFile("src", "Agent", "Providers", "OnDemandContextProvider.cs");

        src.Should().Contain("审计 C2");
        src.Should().Contain("本轮输入", "必须写明 AIContext.Messages 只有本轮输入");
        src.Should().Contain("静默失明", "必须警告「想读最近几轮的子类会静默失明」");
    }

    [Fact]
    public void C2_PreconditionStillHoldsInFactory()
    {
        // 前提的根因是工厂里那个开关；哪天它变成 false，上面那段注释就变成误导
        RepoFile("src", "Agent", "Services", "AgentFactory.cs")
            .Should().Contain("RequirePerServiceCallChatHistoryPersistence = true");
    }

    // ── H2 / H3：历史读取口径 ───────────────────────────────────────────

    [Fact]
    public void H2_MirrorIsBoundedAndSelfHealing()
    {
        var src = RepoFile("src", "Agent", "Providers", "VectorChatHistoryProvider.cs");

        src.Should().Contain("MirrorResyncEvery",
            "必须定期回源，否则一旦漂移就永久读错历史");
        src.Should().Contain("if (_mirrorKey != dbKey) return;",
            "写库只追加到**本会话**镜像，别为不读历史的调用方维护副本");
        src.Should().Contain("AppendToMirror(state.SessionDbKey, allNewMessages)",
            "追加点必须在 Upsert 之后（写失败不能推进镜像）");
    }

    [Fact]
    public void H3_UiHistoryUsesSameLimitAsModel()
    {
        var src = RepoFile("src", "Agent", "Providers", "VectorChatHistoryProvider.cs");

        src.Should().Contain("int limit = 0)", "默认值不能写死 50（那是 H3 的原样复现）");
        src.Should().Contain("if (limit <= 0) limit = _messageLimit;",
            "UI 与模型必须同一个条数口径");
    }
}
