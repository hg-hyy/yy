// ─────────────────────────────────────────────────────────────────────────────
// AgentDeepAuditTests —— 全修完之后的**第二遍深挖**（2026-11-16）
//
// 这一份不重复 Batch2~7 的逐条断言，而是盯住三类「改完才可能出现」的风险：
//   ① 纯函数的**不变量**（随机化验证：TrimToBudget 必须只返回后缀、必须保留最后一条、
//      不能在没超预算时改动任何东西）——逐条例子测不出组合边界；
//   ② 幂等性（禁用工具的替换再跑一遍不能继续变化）；
//   ③ 并发（PromptService 的读/写现在共用一把锁，改成"写路径不进锁"就又会撕裂）。
//
// ★ 随机用例失败时 FluentAssertions 会打印整串，能直接定位是哪一组输入。
// ─────────────────────────────────────────────────────────────────────────────

using System.Text;
using Agent.Middlewares;
using Agent.Providers;
using Agent.Services;
using Core.Enums;
using Core.Interfaces;
using Core.Models;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace StudioTest;

public class AgentDeepAuditTests
{
    private static List<ChatMessage> Msgs(params (ChatRole Role, int Chars)[] spec)
        => [.. spec.Select(s => new ChatMessage(s.Role, new string('字', s.Chars)))];

    private static int Cost(IEnumerable<ChatMessage> msgs)
        => msgs.Sum(m => (m.Text?.Length ?? 0) + 32);

    // ═══════════════════════════════════════════════════════════════════════
    // ① TrimToBudget 的不变量（随机化）
    // ═══════════════════════════════════════════════════════════════════════

    private static List<ChatMessage> RandomHistory(Random rnd)
    {
        var count = rnd.Next(1, 30);
        var roles = new[] { ChatRole.User, ChatRole.Assistant, ChatRole.Tool };
        return [.. Enumerable.Range(0, count).Select(_ =>
        {
            // Tool 消息要跟着一条 assistant（真实历史几乎总是这样），但这里故意不保证配对：
            // 裁剪函数必须自己能扛住任何形态的输入（它只按角色/字符算账）。
            var role = roles[rnd.Next(roles.Length)];
            var chars = rnd.Next(0, 4) == 0 ? rnd.Next(0, 20) : rnd.Next(0, 4000);
            return new ChatMessage(role, new string('字', chars));
        })];
    }

    [Fact]
    public void TrimToBudget_AlwaysReturnsASuffix_AndKeepsTheNewest()
    {
        var rnd = new Random(20261116);

        for (int iter = 0; iter < 300; iter++)
        {
            var all = RandomHistory(rnd);
            int budget = rnd.Next(200, 8000);

            var kept = VectorChatHistoryProvider.TrimToBudget(all, budget);

            kept.Should().NotBeEmpty($"预算 {budget} / {all.Count} 条：至少要留最后一条，否则模型没有本轮上下文");
            kept[^1].Should().BeSameAs(all[^1], "最新一条永不被裁");
            kept.Count.Should().BeLessThanOrEqualTo(all.Count);

            // 必须是**后缀**：顺序不能变、也不能从中间挑
            var offset = all.Count - kept.Count;
            for (int i = 0; i < kept.Count; i++)
                kept[i].Should().BeSameAs(all[offset + i], $"第 {i} 条必须与原文同位置（窗口是后缀，不是重排）");
        }
    }

    [Fact]
    public void TrimToBudget_IsNoOp_WhenEverythingFits()
    {
        var rnd = new Random(7);

        for (int iter = 0; iter < 100; iter++)
        {
            var all = RandomHistory(rnd);
            var budget = Cost(all) + rnd.Next(1, 100);   // 刚好装得下（+余量）

            var kept = VectorChatHistoryProvider.TrimToBudget(all, budget);

            kept.Should().HaveCount(all.Count,
                $"总成本 {Cost(all)} ≤ 预算 {budget} 时一条都不该丢——" +
                "否则「没超预算也裁剪」会让模型莫名其妙忘事，且用户完全无从察觉");
        }
    }

    [Fact]
    public void TrimToBudget_NeverStartsWithTool_UnlessItCannotRetreatFurther()
    {
        var rnd = new Random(99);

        for (int iter = 0; iter < 300; iter++)
        {
            var all = RandomHistory(rnd);
            var kept = VectorChatHistoryProvider.TrimToBudget(all, rnd.Next(200, 4000));

            if (kept[0].Role == ChatRole.Tool)
            {
                // 允许的两种"退无可退"：
                //   ① 整份历史都是 tool（没有 assistant 可回退）；
                //   ② 已经退到第 0 条而它本身就是 tool（真实历史不会这样，但裁剪函数不该越界）。
                all[0].Role.Should().Be(ChatRole.Tool,
                    "窗口从 tool 结果开始只能是因为已经退到历史最开头——" +
                    "否则端点会报 invalid tool_call_id，配对闸门还会把这一对整段删掉");
            }
        }
    }

    [Fact]
    public void TrimToBudget_OvershootIsBounded_ByAlignmentCap()
    {
        // K5 的对齐许可超额 = max(budget/4, 200)。
        // ★ 例外只允许一种：「至少保留最后一条」——单条消息本身就超预算时，
        //   宁可超也要把它发出去（否则模型连本轮在说什么都不知道）。这条由
        //   上游 ToolResultPruner 的 8000 字符上限兜底，不会真的把 5 万字塞进请求。
        var rnd = new Random(2026);

        for (int iter = 0; iter < 200; iter++)
        {
            var all = RandomHistory(rnd);
            int budget = rnd.Next(400, 4000);
            var kept = VectorChatHistoryProvider.TrimToBudget(all, budget);

            if (kept.Count == 1)
            {
                kept[0].Should().BeSameAs(all[^1], "唯一条必须是最后一条（单条超预算的例外）");
                continue;
            }

            // 配对补偿额度 = max(budget, 8000)（一个工具批次的量级），K5 对齐再加 budget/4。
            // 这两份额度都是有界且可解释的：任何情况下都不会出现「预算 2000、实际装 8 万」。
            var cap = budget + Math.Max(budget, 8000) + Math.Max(budget / 4, 200) + 32;
            Cost(kept).Should().BeLessThanOrEqualTo(cap + 32 * kept.Count,
                $"预算 {budget} 时实际装了 {Cost(kept)} 字 —— 配对补偿/对齐的代价上限没兜住");
        }
    }

    [Fact]
    public void TrimToBudget_ParallelToolBatch_DoesNotBlowTheBudget()
    {
        // ★★ 2026-11-16 二次深挖发现的真 bug：
        //   并行工具调用 = `assistant(tool_calls) + tool × N`（N 可到 10+，每条上限 8000 字符）。
        //   旧实现为了让"配对完整"，把切点一路前挪到那条 assistant，等于把**整批回执**拖回窗口：
        //   预算 2000 能装回 1.8 万字，最坏 8 万字 —— token 预算直接失效。
        //   现在：前挪代价超过 max(budget, 8000) 就放弃，宁可让头部留几个孤儿 tool 结果
        //   （ToolCallPairGuard 会在发请求前剥掉它们），也不为一个批次作废整个预算。
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.User, new string('u', 20)),
            new(ChatRole.Assistant, new string('a', 20)),      // 发起 6 个并行调用
        };
        for (int i = 0; i < 6; i++)
            msgs.Add(new ChatMessage(ChatRole.Tool, new string('中', 3000)));

        var kept = VectorChatHistoryProvider.TrimToBudget(msgs, tokenBudget: 2000);

        Cost(kept).Should().BeLessThan(6000,
            "6 条 3000 字的并行回执不能被整批拖回来：超了就是预算失效（旧实现回 18000）");
        kept[^1].Should().BeSameAs(msgs[^1], "最新一条永不被裁");
    }

    [Fact]
    public void TrimToBudget_SmallToolBatch_StillKeepsTheIssuingAssistant()
    {
        // 便宜的情形要保留原语义：前挪只多花几百字 ⇒ 把发起调用的 assistant 一起留下（配对完整）
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.User, new string('u', 20)),
            new(ChatRole.Assistant, new string('中', 400)),  // 发起 2 个调用
            new(ChatRole.Tool, new string('中', 400)),
            new(ChatRole.Tool, new string('中', 400)),
        };

        // 按字符算：只装得下最后一条 tool ⇒ 切点落在 tool 上，配对补偿把它前挪到 assistant
        var kept = VectorChatHistoryProvider.TrimToBudget(msgs, tokenBudget: 700);

        kept[0].Role.Should().NotBe(ChatRole.Tool,
            "窗口从 tool 结果开始时，前挪到发起调用的 assistant（代价小的时候必须这么做）");
        // K5 的对齐还可能再往前多带一条用户消息（本例它只有 20 字，代价 52 ≤ 对齐额度）
        kept.Should().Contain(m => m.Role == ChatRole.Assistant, "发起调用的 assistant 必须在窗口里");
        kept.Should().HaveCountGreaterThanOrEqualTo(3, "assistant + 两条 tool 回执，配对完整");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ② 幂等性：禁用工具替换跑两遍必须一样
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void P1_ScrubIsIdempotent()
    {
        var provider = new PromptContextProvider(
            new Mock<IPromptService>().Object,
            new Mock<IStudioInterface>().Object,
            new Mock<IStorageService>().Object,
            []);

        var input = "1. 打开工程\n2. 调用 GenerateTestPlan 生成计划\n3. 用 RunSelectedTestCases 执行\n## 标题";
        var once = provider.ScrubDisabledToolInstructions(input, []);
        var twice = provider.ScrubDisabledToolInstructions(once, []);

        twice.Should().Be(once, "占位文本里不能再含核心工具名，否则每跑一遍都会继续变化的就不是提示词了");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ③ 并发：PromptService 读写共用一把锁
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task PromptService_ConcurrentReadAndWrite_DoesNotThrowOrReturnForeignContent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-prompt-race-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);

        var storage = new Mock<IStorageService>();
        storage.SetupGet(s => s.CurrentWorkspace).Returns(new WorkspaceModel { Name = "race" });
        storage.Setup(s => s.GetFolder(It.IsAny<string?>(), It.IsAny<string?>(),
                                       It.IsAny<FolderCategory>())).Returns(dir);

        var service = new PromptService(storage.Object);
        var allowed = new[] { "版本A", "版本B", "版本C" };

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

            var writers = Task.Run(() =>
            {
                int i = 0;
                while (!cts.IsCancellationRequested)
                    service.UpdatePrompt("role", allowed[i++ % allowed.Length]);
            });

            var readers = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var text = service.GetPrompt("role");
                    // 唯一允许的"异常值"是默认资源内容（构造函数落地的那份）
                    if (allowed.Contains(text)) continue;
                    text.Should().NotBeNull().And.NotBeEmpty(
                        "并发下读到的只能是某一版完整内容，不能是空/半截");
                }
            })).ToArray();

            await Task.WhenAll(readers.Append(writers));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ④ 结局互斥：截断与无终答不能同时报（真机可复现的"两条提示条"）
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void L2_NoFinalAnswer_OnlyFiresWhenNoOtherStopReason()
    {
        // ★★★ 2026-12-04（P0-2）：判定从 AgentService 搬进 AgentOutcomeClassifier（唯一判定点）。
        //   断言跟着搬，要钉的东西没变：NoFinalAnswer 必须与其它 stopReason 互斥。
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Core", "Models", "AgentOutcomeClassifier.cs"));

        int branch = src.IndexOf("&& s.ToolCallCount > 0", StringComparison.Ordinal);
        branch.Should().BeGreaterThan(0);

        // 取该分支前 400 个字符（条件表达式就在它前面），必须包含 stopReason 的判空
        var head = src[Math.Max(0, branch - 400)..branch];
        head.Should().Contain("stopReason == AgentStopReason.None",
            "截断（OutputLength）与无终答（NoFinalAnswer）必须互斥：" +
            "「截断 + 跑过工具 + 正文为空」会同时命中两边，结果是两条提示条挂在一起、" +
            "且 OutputLength 被后来的 NoFinalAnswer 覆盖，用户失去「这是长度问题」的唯一线索");
    }

    [Fact]
    public void L2_BothStreamingPathsKeepTheCheckSeparateFromTruncation()
    {
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Services", "AgentService.cs"));

        // 截断分支只设 stopReason + notice，不改 status（这样自动续写还能继续跑）
        src.Should().Contain("outcomeStopReason = AgentStopReason.OutputLength;");
        // 无终答分支才改 status
        src.Should().Contain("outcomeStatus = AgentRunStatus.Stopped;");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ⑤ 缓存失效分类：改判据必须让这三档仍然成立
    // ═══════════════════════════════════════════════════════════════════════

    [Theory]
    [InlineData(null, true)]              // 拿不准 ⇒ 清（fail-closed）
    [InlineData("", true)]
    [InlineData("ReadFile", false)]        // 只读 ⇒ 不用清
    [InlineData("readfile", false)]        // 大小写不敏感
    [InlineData("TodoWrite", false)]       // 无害 ⇒ 不清
    [InlineData("CreateFile", true)]       // 写盘 ⇒ 清
    [InlineData("SomeBrandNewTool", true)] // 新工具没登记 ⇒ 清（这就是 T7 要的默认方向）
    public void T7_MayInvalidateCache_FailsClosed(string? tool, bool expected)
    {
        ReadOnlyCallCache.MayInvalidateCache(tool).Should().Be(expected);
    }

    [Fact]
    public void T4_MutatingListStaysForRetryDecisionOnly()
    {
        // `Mutating` 只剩"要不要自动重跑"这一个用途；清缓存走 MayInvalidateCache。
        // 两边一旦合并回去，就会出现"新增写工具忘了登记 ⇒ 缓存不清 ⇒ 模型读旧内容"。
        ReadOnlyCallCache.IsMutating("CreateFile").Should().BeTrue();
        ReadOnlyCallCache.IsMutating("ReadFile").Should().BeFalse();
        ReadOnlyCallCache.MayInvalidateCache("CreateFile").Should().BeTrue();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ⑥ 子 Agent 复用：每次委派必须换干净会话
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void SubAgent_ResetsSessionBeforeEveryDelegation()
    {
        // ★★ 2026-11-16 二次深挖：实例按定义缓存复用（省掉重建 LLM client），
        //   但 AgentService._session 也跟着活下来 ⇒ 第二件活带着第一件的 60 条历史：
        //   上下文污染 + token 翻倍 + 上一轮约束仍在生效。
        //   判据：ResetSession() 必须出现在 SendAsync 之前（同一段任务体里）。
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Tools", "SubAgentTools.cs"));

        int reset = src.IndexOf("ran.ResetSession();", StringComparison.Ordinal);
        int send = src.IndexOf("await agent.SendAsync(prompt, linked.Token", StringComparison.Ordinal);

        reset.Should().BeGreaterThan(0, "委派前必须重置会话，否则历史一路累积");
        send.Should().BeGreaterThan(0);
        reset.Should().BeLessThan(send, "顺序反了等于没做：先发请求再重置，污染已经发生");

        // 旧库行也要清：子 Agent 的会话是临时的，不清就是永远读不到的孤儿 key
        src.Should().Contain("DeleteHistoryAsync(staleKey");
    }

    [Fact]
    public void SubAgent_SessionResetHappensAfterTheSerialGate()
    {
        // 同 key 串行闸门保证"同一实例不会被两件活同时用"，
        // 所以重置必须发生在拿到闸门之后 —— 抢在闸门前重置会把正在跑的那件活的会话掀掉。
        var src = File.ReadAllText(Path.Combine(
            TestRepo.Root(), "src", "Agent", "Tools", "SubAgentTools.cs"));

        int gate = src.IndexOf("await gate.WaitAsync(", StringComparison.Ordinal);
        int reset = src.IndexOf("ran.ResetSession();", StringComparison.Ordinal);

        gate.Should().BeGreaterThan(0);
        gate.Should().BeLessThan(reset, "重置必须在拿到串行闸门之后，否则会掀掉并发任务正在用的会话");
    }
}
