using System.Text.Json;
using Agent.Middlewares;
using Agent.Providers;
using Agent.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 2026-11-15 运行时审计「第三批」修复的回归看门人。
/// 覆盖 C3（会话导出剥离压缩索引）——这是**落盘格式**改动，
/// 不钉住的话下次有人换成自定义序列化会静默把索引写回去，会话头继续平方级膨胀。
/// </summary>
public class AgentRuntimeAuditBatch3Tests
{
    // ────────────────────────────────────────────────────────────────
    // C3：压缩索引是派生状态，不许进会话导出
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void Trim_RemovesMessageGroupsAndDropsEmptiedStateBagEntry()
    {
        const string json = """
        {
          "type": "chat-client",
          "stateBag": {
            "PipelineCompactionStrategy": {
              "messagegroups": [ { "messages": [ { "text": "hello" } ] } ]
            },
            "OtherProvider": { "keep": 1 }
          }
        }
        """;

        var result = SessionStateTrimmer.Trim(json);

        result.Changed.Should().BeTrue();
        result.StrippedGroups.Should().Be(1);
        result.RemovedKeys.Should().ContainSingle().Which.Should().Be("PipelineCompactionStrategy");

        using var doc = JsonDocument.Parse(result.Json);
        var bag = doc.RootElement.GetProperty("stateBag");

        bag.TryGetProperty("PipelineCompactionStrategy", out _)
            .Should().BeFalse("索引被摘空后整条 StateBag 条目都要删掉，Provider 才会从历史重建");
        bag.TryGetProperty("OtherProvider", out var other)
            .Should().BeTrue("别的 Provider 状态不能被误伤");
        other.GetProperty("keep").GetInt32().Should().Be(1);

        result.Json.Should().NotContain("messagegroups");
        doc.RootElement.GetProperty("type").GetString().Should().Be("chat-client",
            "裁剪只动 stateBag 里的派生状态，其余字段原样保留");
    }

    [Fact]
    public void Trim_KeepsSiblingFieldsWhenEntryIsNotEmptied()
    {
        // 将来框架给压缩 state 加字段时，只能摘 messagegroups，不能整条删
        const string json = """
        {
          "stateBag": {
            "PipelineCompactionStrategy": {
              "messagegroups": [ { "messages": [] } ],
              "version": 3
            }
          }
        }
        """;

        var result = SessionStateTrimmer.Trim(json);

        result.Changed.Should().BeTrue();
        result.StrippedGroups.Should().Be(1);
        result.RemovedKeys.Should().BeEmpty("条目还有别的字段，不构成「纯派生状态」");

        using var doc = JsonDocument.Parse(result.Json);
        var entry = doc.RootElement.GetProperty("stateBag").GetProperty("PipelineCompactionStrategy");
        entry.GetProperty("version").GetInt32().Should().Be(3);
        entry.TryGetProperty("messagegroups", out _).Should().BeFalse();
    }

    [Fact]
    public void Trim_StripsNestedGroupsRegardlessOfCurrencyDepth()
    {
        // 递归剥离：不依赖 stateBag 的嵌套层级，将来 state 再包一层也不用改实现
        const string json = """
        {
          "stateBag": {
            "PipelineCompactionStrategy": {
              "outer": { "inner": { "messagegroups": [ 1, 2, 3 ] } }
            }
          }
        }
        """;

        var result = SessionStateTrimmer.Trim(json);

        result.StrippedGroups.Should().Be(1);
        result.Json.Should().NotContain("messagegroups");
        result.Json.Should().Contain("inner", "只摘属性，不删承载它的容器");
    }

    [Fact]
    public void Trim_IsNoOpWithoutCompactionState()
    {
        const string json = """{"stateBag":{"OtherProvider":{"a":1}},"type":"chat-client"}""";

        var result = SessionStateTrimmer.Trim(json);

        result.Changed.Should().BeFalse();
        result.Json.Should().Be(json, "没命中时不要重写文本（避免无意义地改编码/空白）");
    }

    [Fact]
    public void Trim_DoesNotTouchMessageBodiesThatMentionMessageGroups()
    {
        // 只认「属性名」，不认「值」。历史正文里出现这个词是很可能的（本仓库的注释就很多）
        const string json = """
        {
          "stateBag": {},
          "history": [ { "role": "user", "text": "为什么 messagegroups 这么大" } ]
        }
        """;

        var result = SessionStateTrimmer.Trim(json);

        result.Changed.Should().BeFalse();
        result.Json.Should().Contain("为什么 messagegroups 这么大");
    }

    [Fact]
    public void Trim_ReturnsOriginalWhenJsonIsBroken()
    {
        // 裁剪失败绝不能让会话丢失：宁可文件大，也要原样返回
        const string broken = "{ this is not json";

        var result = SessionStateTrimmer.Trim(broken);

        result.Changed.Should().BeFalse();
        result.Json.Should().Be(broken);
    }

    [Fact]
    public void Trim_AcceptsJsonElementFromSerializeSession()
    {
        const string json = """
        {"stateBag":{"PipelineCompactionStrategy":{"messagegroups":[{"messages":[]}]}}}
        """;

        using var doc = JsonDocument.Parse(json);
        var result = SessionStateTrimmer.Trim(doc.RootElement);

        result.Changed.Should().BeTrue();
        result.Json.Should().NotContain("messagegroups");
    }

    [Fact]
    public void Trim_HandlesNullAndEmpty()
    {
        SessionStateTrimmer.Trim((string?)null).Json.Should().BeEmpty();
        SessionStateTrimmer.Trim("   ").Json.Should().Be("   ");
    }

    // ────────────────────────────────────────────────────────────────
    // L5：委派出去的 run 必须共用父的计数器
    // 旧实现 AsyncLocal 写入不回流 + 子 Agent 每次都 Begin ⇒ 主+子+孙各一份 40 轮
    // ────────────────────────────────────────────────────────────────

    private static string Args(string v) => $"{{\"v\":\"{v}\"}}";

    [Fact]
    public void RunBudget_DelegatedRunSharesParentCounters()
    {
        RunBudgetGuard.Reset();
        try
        {
            RunBudgetGuard.Begin("parent");
            RunBudgetGuard.TryBlock("read_file", Args("1"), 1, out _, out _);
            RunBudgetGuard.TryBlock("read_file", Args("2"), 2, out _, out _);

            RunBudgetGuard.Begin("child", maxIterations: 5, reuseIfPresent: true);
            RunBudgetGuard.TryBlock("grep", Args("3"), 1, out _, out _);

            RunBudgetGuard.Snapshot().ToolCalls
                .Should().Be(3, "父与子在同一条用户请求里，调用数必须合成一笔账");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void RunBudget_DelegatedRunKeepsItsOwnIterationCeiling()
    {
        RunBudgetGuard.Reset();
        try
        {
            RunBudgetGuard.Begin("parent");                      // 默认 40 轮
            RunBudgetGuard.Begin("child", maxIterations: 2, reuseIfPresent: true);

            RunBudgetGuard.TryBlock("A", Args("1"), 1, out _, out _).Should().BeFalse();

            var blocked = RunBudgetGuard.TryBlock("A", Args("2"), 2, out var text, out var terminate);

            blocked.Should().BeTrue("子 Agent 的 maxTurns=2 必须仍然生效（不能被父的 40 吃掉）");
            terminate.Should().BeTrue();
            text.Should().Contain("2 轮上限");
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void RunBudget_DelegatedRunCannotResetIdenticalCounter()
    {
        var limit = RunBudget.Current.MaxIdenticalCalls;
        RunBudgetGuard.Reset();
        try
        {
            RunBudgetGuard.Begin("parent");
            for (var i = 0; i < limit; i++)
                RunBudgetGuard.TryBlock("Click", Args("#x"), 1, out _, out _).Should().BeFalse();

            // 子 Agent 重新 Begin：计数不能被清零，否则「换个 Agent 再点一次」就绕过上限
            RunBudgetGuard.Begin("child", reuseIfPresent: true);

            RunBudgetGuard.TryBlock("Click", Args("#x"), 1, out _, out _)
                .Should().BeTrue("同参重复计数与父共享，重新 Begin 不能洗掉");
            RunBudgetGuard.Snapshot().IdenticalBlocks.Should().BeGreaterThan(0);
        }
        finally { RunBudgetGuard.Reset(); }
    }

    [Fact]
    public void RunBudget_DelegatedRunWithoutParentStartsFresh()
    {
        // 程序化调用方（父 run 已结束 / 根本没开）不能因为 reuse 而拿不到预算
        RunBudgetGuard.Reset();
        try
        {
            RunBudgetGuard.Begin("child", maxIterations: 3, reuseIfPresent: true);

            RunBudgetGuard.IsActive.Should().BeTrue();
            RunBudgetGuard.TryBlock("A", Args("1"), 1, out _, out _).Should().BeFalse();
            RunBudgetGuard.Snapshot().ToolCalls.Should().Be(1);
        }
        finally { RunBudgetGuard.Reset(); }
    }

    // ────────────────────────────────────────────────────────────────
    // K2：子 Agent 的 token 要进父的汇总，但子自己的回调只能报增量
    // ────────────────────────────────────────────────────────────────

    [Fact]
    public void TokenMeter_DelegatedScopeFeedsParentButReportsOwnDelta()
    {
        long parentInput = -1, childInput = -1;
        TokenUsageSummary? childSummary = null;

        using (TokenMeter.Begin((input, _, _) => parentInput = input))
        {
            TokenMeter.Add(100, 10, "deepseek-chat", "Chat");

            using (TokenMeter.Begin((input, _, summary) =>
                   {
                       childInput = input;
                       childSummary = summary;
                   }, reuseIfPresent: true))
            {
                TokenMeter.Add(40, 4, "deepseek-chat", "Chat");
            }

            TokenMeter.Add(60, 6, "deepseek-chat", "Chat");
        }

        childInput.Should().Be(40, "子 Agent 的 LastPromptTokens 只能是它自己那 40");
        childSummary!.Records.Should().Be(1);
        childSummary.Models.Should().Be("deepseek-chat", "模型集合差分是空时要退回全集，不能写 unknown");

        parentInput.Should().Be(200, "父的汇总必须含委派消耗：100 + 40 + 60");
    }

    [Fact]
    public void TokenMeter_NonReusedScopeStaysIsolated()
    {
        // 回归：默认（不复用）行为不能被 K2 改动带偏，程序化调用仍各计各的
        long inner = -1, outer = -1;

        using (TokenMeter.Begin((input, _, _) => outer = input))
        {
            TokenMeter.Add(10, 1, "m");
            using (TokenMeter.Begin((input, _, _) => inner = input))
            {
                TokenMeter.Add(5, 1, "m");
            }

            TokenMeter.Add(1, 0, "m");
        }

        inner.Should().Be(5);
        outer.Should().Be(11);
    }

    [Fact]
    public void TokenMeter_DelegatedScopeWithoutParentMeasuresItself()
    {
        long captured = -1;

        using (TokenMeter.Begin((input, _, _) => captured = input, reuseIfPresent: true))
        {
            TokenMeter.Add(7, 0, "m");
        }

        captured.Should().Be(7, "没有父盒子时照常新建一份，用量仍要算出来");
    }

    // ────────────────────────────────────────────────────────────────
    // C1：压缩搬到历史读取侧
    // ────────────────────────────────────────────────────────────────

    private static List<Microsoft.Extensions.AI.ChatMessage> Msgs(params string[] texts)
        => [.. texts.Select(t => new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, t))];

    [Fact]
    public async Task SafeCompact_NoHookReturnsInputUnchanged()
    {
        var input = Msgs("a", "b");

        var result = await VectorChatHistoryProvider.SafeCompactAsync(null, input, CancellationToken.None);

        result.Should().BeSameAs(input, "没配压缩时不该复制一份列表");
    }

    [Fact]
    public async Task SafeCompact_AppliesHookResult()
    {
        var input = Msgs("a", "b", "c");
        var compacted = Msgs("摘要");

        var result = await VectorChatHistoryProvider.SafeCompactAsync(
            (_, _) => Task.FromResult<IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>>(compacted),
            input, CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].Text.Should().Be("摘要");
    }

    [Fact]
    public async Task SafeCompact_HookSeesTheBudgetTrimmedList()
    {
        // C1 的顺序契约：先按字符预算裁，再语义压缩（与旧实现「Agent 先裁、chatClient 再压」一致）。
        // 这里直接验证 Provider 传给钩子的就是 TrimToBudget 的输出。
        var all = Msgs("旧1", "旧2", "新1");
        var trimmed = VectorChatHistoryProvider.TrimToBudget(all, tokenBudget: 90);

        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage>? seen = null;
        await VectorChatHistoryProvider.SafeCompactAsync(
            (messages, _) => { seen = messages; return Task.FromResult(messages); },
            trimmed, CancellationToken.None);

        seen.Should().NotBeNull();
        seen!.Count.Should().Be(trimmed.Count);
        seen[^1].Text.Should().Be("新1", "压缩看到的一定是裁剪之后的那一段（最新一条必须在）");
    }

    [Fact]
    public async Task SafeCompact_HookFailureDegradesToUncompactedHistory()
    {
        // C7 语义的继承：压缩失败绝不能让用户发不出消息
        var input = Msgs("a", "b");

        var result = await VectorChatHistoryProvider.SafeCompactAsync(
            (_, _) => throw new InvalidOperationException("摘要服务 502"),
            input, CancellationToken.None);

        result.Should().BeSameAs(input);
        result.Should().HaveCount(2, "降级 = 本轮不压缩、原样放行");
    }

    [Fact]
    public async Task SafeCompact_UserCancellationIsNotSwallowedAsFailure()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await VectorChatHistoryProvider.SafeCompactAsync(
            (_, ct) => throw new OperationCanceledException(ct),
            Msgs("a"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "用户点停止不能被伪装成「压缩失败」然后继续跑");
    }

    [Fact]
    public void Factory_MountsCompactionOnHistoryReadNotOnChatClient()
    {
        // 静态钉住 C1 的落点：压缩一旦被挪回 chatClient 层，
        // 「索引每轮全量重建 / 会话状态膨胀」两个病理都会一起回来。
        var raw = System.IO.File.ReadAllText(
                System.IO.Path.Combine(TestRepo.Root(), "src", "Agent", "Services", "AgentFactory.cs"),
                System.Text.Encoding.UTF8)
            .Replace("\r\n", "\n");

        raw.Should().Contain("compactor: historyCompactor",
            "压缩管线必须挂在历史 Provider 上");
        raw.Should().Contain("CompactionProvider.CompactAsync(compactionPipeline",
            "压缩要走框架的 ad-hoc 入口，而不是有状态的 Provider");
        raw.Should().NotContain(".UseAIContextProviders(new SafeCompactionProvider",
            "chatClient 层不再挂压缩 Provider");
        raw.Should().NotContain(".UseAIContextProviders(new CompactionProvider",
            "chatClient 层不再挂压缩 Provider");
    }
}
