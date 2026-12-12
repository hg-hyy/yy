// ─────────────────────────────────────────────────────────────────────────────
// AgentContextBudgetTests —— 上下文预算与「承诺=能力」的护栏（2026-10-31）
//
// 背景（用户实测反馈）："提示词优化存在问题，根本节省不了 token，指纹也没用"。
// 查完是四件事叠在一起，这里锁其中两条最容易复发、且能纯函数验证的：
//
//   ① 历史裁剪：旧实现写死"只取最近 10 条"→ 长会话必然忘掉前面的约束，
//      且没有任何提示。现在按**字符预算**裁剪（最新的优先保留）。
//   ② RequestTools 目录：旧实现只有「性能测试/文件写入」两类，而 SOP 教模型
//      "缺什么就调它" —— 模型照着做会拿到 No tools matched，白跑一轮。
//      目录现在必须是"真能覆盖常见能力"的一张表。
//
// ★ 纯内存，不碰磁盘/网络。
// ─────────────────────────────────────────────────────────────────────────────

using Agent.Providers;
using Agent.Tools;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

public class AgentContextBudgetTests
{
    private static List<ChatMessage> Msgs(params (ChatRole Role, string Text)[] items)
        => items.Select(i => new ChatMessage(i.Role, i.Text)).ToList();

    [Fact]
    public void TrimToBudget_ShouldKeepEverything_WhenUnderBudget()
    {
        var all = Msgs(
            (ChatRole.User, "第一句"),
            (ChatRole.Assistant, "第二句"),
            (ChatRole.User, "第三句"));

        var kept = VectorChatHistoryProvider.TrimToBudget(all, 10_000);

        kept.Should().HaveCount(3, "没超预算就一条都不该丢");
        kept[0].Text.Should().Be("第一句", "顺序必须保持原样（旧→新）");
    }

    [Fact]
    public void TrimToBudget_ShouldDropOldestFirst_WhenOverBudget()
    {
        // 每条 100 token + 4 常量开销 = 104 ⇒ 预算 300 只装得下最新两条（208），第三条放不下。
        //
        // ★★ 2026-11-15（K5）：夹具改成 4 条、且切点落在 User 上。
        //   原来 3 条（User/Assistant/User）时，按字符切点落在 msg1（Assistant），
        //   K5 的「窗口对齐到用户轮开头」会把上一条 User 拖回来（代价 136 < 对齐上限）
        //   ⇒ 结果是 3 条，看起来像"根本没裁"，其实是对齐生效、预算被小幅突破。
        //   本用例只负责"超预算先丢最旧的"这一件事；对齐的代价上限另有专测
        //   （AgentRuntimeAuditBatch7 / HistoryTrimPairing 里的 K5_ 用例）。
        string big = new('中', 100);   // 用中文填充：1 字 ≈ 1 token，预算数值即可按字理解
        var all = Msgs(
            (ChatRole.User, big + "-OLD"),
            (ChatRole.Assistant, big + "-MID-ASSISTANT"),
            (ChatRole.User, big + "-MID-USER"),
            (ChatRole.Assistant, big + "-NEW"));

        var kept = VectorChatHistoryProvider.TrimToBudget(all, 300);

        kept.Should().HaveCount(2, "按预算只能留最新两条");
        kept[^1].Text.Should().Contain("-NEW", "最新的一条永不被裁");
        kept[0].Text.Should().Contain("-MID-USER", "窗口必须从某一轮用户提问开始（K5）");
        kept.Should().NotContain(m => m.Text!.Contains("-OLD"), "超预算时先丢最旧的");
    }

    [Fact]
    public void TrimToBudget_ShouldAlwaysKeepAtLeastOneMessage()
    {
        // 单条消息就超预算（贴了巨型日志）—— 也不能返回空，否则本轮对话没有上下文
        var all = Msgs((ChatRole.User, new string('y', 50_000)));

        var kept = VectorChatHistoryProvider.TrimToBudget(all, 1_000);

        kept.Should().HaveCount(1, "至少保留最后一条，模型才知道本轮在说什么");
    }

    [Fact]
    public void TrimToBudget_ShouldBeNoOp_OnEmptyInput()
    {
        VectorChatHistoryProvider.TrimToBudget([], 1000).Should().BeEmpty();
        VectorChatHistoryProvider.TrimToBudget(null!, 1000).Should().BeEmpty();
    }

    [Fact]
    public void TrimToBudget_ShouldNotDependOnMessageCount()
    {
        // 同样 5 条，短消息全留；长消息被裁 —— 这是"按预算"而不是"按条数"的判据
        var shortOnes = Msgs(
            (ChatRole.User, "a"), (ChatRole.Assistant, "b"), (ChatRole.User, "c"),
            (ChatRole.Assistant, "d"), (ChatRole.User, "e"));

        VectorChatHistoryProvider.TrimToBudget(shortOnes, 2000)
            .Should().HaveCount(5, "短消息不该因为条数被砍");

        string big = new('中', 800);
        var longOnes = Msgs(
            (ChatRole.User, big), (ChatRole.Assistant, big), (ChatRole.User, big),
            (ChatRole.Assistant, big), (ChatRole.User, big));

        VectorChatHistoryProvider.TrimToBudget(longOnes, 2000)
            .Should().HaveCount(2, "同样 5 条，长消息按预算被裁到 2 条");
    }

    [Fact]
    public void DynamicToolCatalog_ShouldCoverCommonCapabilities_NotJustTwoCategories()
    {
        // 旧实现只有 2 类 ⇒ 模型请求"定时任务"必然落空。这里锁住"至少 8 类"，
        // 以及几个最常被请求的类别一定在其中。
        AgentFactoryTools.DynamicToolCatalog.Should().HaveCountGreaterThanOrEqualTo(8,
            "SOP 教模型按类别请求工具，类别太少等于承诺无法兑现");

        foreach (var must in new[] { "性能测试", "定时任务", "文件写入", "执行测试", "文件读取" })
            AgentFactoryTools.DynamicToolCatalog.Should().ContainKey(must);

        AgentFactoryTools.DynamicToolCatalog.Values.SelectMany(v => v)
            .Should().OnlyContain(n => !string.IsNullOrWhiteSpace(n), "目录里不能有空工具名");
    }

    [Fact]
    public void RequestTools_Description_ShouldListTheRealCategories()
    {
        // 描述是模型唯一能看到的"可请求能力"清单，必须与目录同源
        var tool = AgentFactoryTools.GetDynamicTools();

        tool.Name.Should().Be("RequestTools");
        tool.Description.Should().NotBeNullOrWhiteSpace("没有描述，模型不知道能请求什么");

        foreach (var category in AgentFactoryTools.DynamicToolCatalog.Keys)
            tool.Description.Should().Contain(category,
                "描述里漏了类别 = 模型永远不会请求它");
    }
}
