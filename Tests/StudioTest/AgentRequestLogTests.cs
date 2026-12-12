using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Agent.Middlewares;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Shared.Services;
using Core.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// `turn/request` 事件（2026-11-16 P0）：一次模型请求的输入构成快照。
///
/// 钉住三件事，防回退：
///   ① 三个指纹（instr / toolSchema / msg）**分段独立**——只改一段就只有那一段的指纹变，
///      否则「哪一段涨了/在抖」这件事又只能靠猜；
///   ② 指纹对**顺序与边界**敏感——前缀缓存的判据是逐字节相同，哈希能撞就等于假绿；
///   ③ 加事件**不许动既有行的形态**，也不许破坏 turn/end 派生与崩溃闭合。
/// </summary>
public class AgentRequestLogTests
{
    private static string TempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-reqlog-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ChatOptions Options(string instructions = "系统提示", int tools = 1)
        => new()
        {
            Instructions = instructions,
            Tools = tools == 0
                ? null
                : Enumerable.Range(0, tools)
                    .Select(i => (AITool)AIFunctionFactory.Create(
                        (Func<string, string>)(text => text), $"t{i}", $"工具{i}"))
                    .ToList(),
        };

    private static List<ChatMessage> Messages(params string[] texts)
        => texts.Select(t => new ChatMessage(ChatRole.User, t)).ToList();

    // ── ① 分段独立 ────────────────────────────────────────────────────────────

    [Fact]
    public void Fingerprints_AreSegmentScoped_NotOneBigBlob()
    {
        var msgs = Messages("第一句", "第二句");

        var baseline = AgentMiddlewares.MeasureRequest(msgs, Options());
        var same = AgentMiddlewares.MeasureRequest(msgs, Options());

        baseline.InstructionsHash.Should().Be(same.InstructionsHash, "同样的输入必须给同样的指纹，否则日志无从比对");
        baseline.ToolSchemaHash.Should().Be(same.ToolSchemaHash);
        baseline.MessageHash.Should().Be(same.MessageHash);
        baseline.InstructionsHash.Length.Should().Be(16, "16 位 hex 才够短到能一眼比对");
        baseline.InstructionsHash.Should().NotBe("0000000000000000", "非空 instructions 不许退化成空指纹");

        // 只改系统提示 ⇒ 只有 instr 指纹变（工具与历史必须原样）
        var instrChanged = AgentMiddlewares.MeasureRequest(msgs, Options("系统提示！"));
        instrChanged.InstructionsHash.Should().NotBe(baseline.InstructionsHash);
        instrChanged.ToolSchemaHash.Should().Be(baseline.ToolSchemaHash);
        instrChanged.MessageHash.Should().Be(baseline.MessageHash);

        // 只追加一条消息 ⇒ 只有历史指纹变
        msgs.Add(new ChatMessage(ChatRole.User, "第三句"));
        var historyGrew = AgentMiddlewares.MeasureRequest(msgs, Options());
        historyGrew.MessageHash.Should().NotBe(baseline.MessageHash);
        historyGrew.MessageCount.Should().Be(3);
        historyGrew.InstructionsHash.Should().Be(baseline.InstructionsHash);
    }

    // ── ② 顺序 / 边界敏感 ─────────────────────────────────────────────────────

    [Fact]
    public void Fingerprints_AreSensitiveToOrderAndToTextBoundaries()
    {
        var msgs = Messages("x");

        // 工具顺序：装配顺序变了前缀就变了，指纹必须跟着变（顺序即成本）
        var forward = Options(tools: 2);
        var backward = new ChatOptions
        {
            Instructions = forward.Instructions,
            Tools = forward.Tools!.Reverse().ToList(),
        };
        AgentMiddlewares.MeasureRequest(msgs, forward).ToolSchemaHash
            .Should().NotBe(AgentMiddlewares.MeasureRequest(msgs, backward).ToolSchemaHash);
        AgentMiddlewares.MeasureRequest(msgs, forward).ToolNames.Should().Equal("t0", "t1");

        // 「ab」与「a」+「b」必须不同：少了消息分隔符这两者会撞哈希 ⇒ 记下的「没变」是假绿
        var joined = AgentMiddlewares.MeasureRequest(Messages("ab"), Options(tools: 0));
        var split = AgentMiddlewares.MeasureRequest(Messages("a", "b"), Options(tools: 0));
        joined.MessageHash.Should().NotBe(split.MessageHash);

        // 工具集为空与为 null 等价（装配处两种写法都出现过）
        AgentMiddlewares.MeasureRequest(msgs, new ChatOptions { Instructions = "x" }).ToolSchemaHash
            .Should().Be(AgentMiddlewares.MeasureRequest(msgs, new ChatOptions { Instructions = "x", Tools = null }).ToolSchemaHash);
    }

    [Fact]
    public void Describe_KeepsTheLegacyCostLine()
    {
        var line = AgentMiddlewares.MeasureRequest(Messages("1234567890"), Options("abc", tools: 0)).Describe();

        line.Should().StartWith("instr=3字(≈");
        line.Should().Contain("tools=0个/0字(≈");
        line.Should().Contain("msgs=1条/10字(≈", "老日志的对比脚本按这段文字取值，格式不能漂");
    }

    // ── ③ 写进会话日志，且不动既有形态 ────────────────────────────────────────

    [Fact]
    public void RecordRequest_IsReadableWithoutDisturbingTurnDerivation()
    {
        var root = TempRoot();
        try
        {
            const string sid = "req-test";
            var runId = AgentSessionLog.BeginRun(sid, root);

            AgentSessionLog.RecordRequest(sid, new AgentTurnRecord
            {
                RunId = runId,
                At = DateTimeOffset.Now,
                Seq = 1,
                Model = "deepseek-v4-flash",
                Streaming = true,
                InstrChars = 1234,
                InstrHash = "aaaaaaaaaaaaaaaa",
                ToolNames = ["a", "b"],
                ToolSchemaHash = "bbbbbbbbbbbbbbbb",
                MsgCount = 7,
                MsgChars = 9000,
                MsgHash = "cccccccccccccccc",
                InputTokens = 9500,
                OutputTokens = 120,
                CachedTokens = 8000,
                CacheReported = true,
            }, root);

            AgentSessionLog.RecordEnd(sid, new AgentTurnRecord
            {
                At = DateTimeOffset.Now,
                StopReason = "completed",
                TextHead = "hi",
            }, root);

            var requests = AgentSessionLog.ReadRequests(sid, runId, root);
            requests.Should().HaveCount(1, "一次请求一条记录，绝不拆成形状+用量两条");
            requests[0].Kind.Should().Be(AgentLogKind.Request);
            requests[0].InstrHash.Should().Be("aaaaaaaaaaaaaaaa");
            requests[0].ToolNames.Should().Equal("a", "b");
            requests[0].CachedTokens.Should().Be(8000);
            requests[0].CacheReported.Should().BeTrue();

            // 结局派生完全不受影响：request 不是 turn/end
            AgentSessionLog.ReadRecent(sid, 8, root).Should().HaveCount(1);
            AgentSessionLog.DeriveOutcome(sid, root)!.StopReason.Should().Be("completed");
            AgentSessionLog.LastOpenRunId(sid, root).Should().BeNull("这一轮已经收口");

            // 既有行的形态不变：turn/start 那一行不许凭空多出 request 专用字段
            var firstLine = File.ReadAllLines(AgentSessionLog.PathOf(sid, root), Encoding.UTF8)[0];
            firstLine.Should().Contain("\"turn/start\"");
            firstLine.Should().NotContain("instrHash", "非 request 记录一个 request 字段都不写");
            firstLine.Should().NotContain("\"seq\"");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void RecordRequest_DoesNotBlockCrashClosing()
    {
        var root = TempRoot();
        try
        {
            const string sid = "req-crash";
            var runId = AgentSessionLog.BeginRun(sid, root);
            AgentSessionLog.RecordRequest(sid, new AgentTurnRecord
            {
                RunId = runId,
                At = DateTimeOffset.Now,
                Seq = 1,
                MsgHash = "dddddddddddddddd",
            }, root);

            // 进程在模型请求之后被杀：日志停在 turn/start + turn/request
            var pending = AgentSessionLog.CloseInterruptedRun(sid, root);
            pending.Should().BeEmpty("没有工具调用 ⇒ 没有要对账的 callId");
            AgentSessionLog.DeriveOutcome(sid, root)!.StopReason.Should().Be("interrupted");
            AgentSessionLog.ReadRequests(sid, runId, root).Should().HaveCount(1, "闭合不许改写或删除既有事件");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void RecordRequest_WithEmptySession_IsNoOp()
    {
        var root = TempRoot();
        try
        {
            AgentSessionLog.RecordRequest(null, new AgentTurnRecord { Seq = 1 }, root);
            AgentSessionLog.RecordRequest("", new AgentTurnRecord { Seq = 1 }, root);
            Directory.GetFiles(root).Should().BeEmpty("程序化调用方没有会话 id 时什么都不该落盘");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ── ④ 环境作用域：子 Agent 不许污染父 run ─────────────────────────────────

    [Fact]
    public void AmbientScope_NumbersRequestsPerRun_AndIsolatesDelegatedRuns()
    {
        var root = TempRoot();
        try
        {
            var shape = AgentMiddlewares.MeasureRequest(Messages("hi"), Options());
            var cache = default(AgentMiddlewares.CacheUsage);   // Reported=false ⇒ cached 记 null

            using (AgentRequestLog.Begin("parent-session", "run-parent", root))
            {
                AgentRequestLog.Observe(shape, "m", true, null, cache);
                AgentRequestLog.Observe(shape, "m", true, null, cache);

                // 子 Agent 拿不到会话 id：必须换成空作用域，绝不能记进父的会话
                using (AgentRequestLog.Begin(null, "run-child", root))
                {
                    AgentRequestLog.Observe(shape, "m", true, null, cache);
                }

                AgentRequestLog.Observe(shape, "m", true, null, cache);   // 回到父作用域
            }

            var records = AgentSessionLog.ReadRequests("parent-session", "run-parent", root);
            records.Should().HaveCount(3, "父 run 三次请求；子 run 那条不许混进来");
            records.Select(r => r.Seq).Should().Equal([1, 2, 3],
                "seq 是「本轮第几次模型请求」，从 1 起逐次 +1");
            records[0].CacheReported.Should().BeFalse();
            records[0].CachedTokens.Should().BeNull("端点没上报 ≠ 上报 0");

            // 非 Chat 标签（压缩/记忆提取）不进 seq 序列
            using (AgentRequestLog.Begin("tag-session", "run-tag", root))
                AgentRequestLog.Observe(shape, "m", true, null, cache, tag: "Compaction");
            AgentSessionLog.ReadRequests("tag-session", null, root).Should().BeEmpty(
                "压缩/记忆提取走的是另一条前缀，混进来会让「第几次工具循环」失真");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
