using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Agent.Middlewares;
using Core.Services;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace StudioTest;

/// <summary>
/// 字节级 calltrace（2026-12-09，P0；对齐 FreeHand 的 request/context 字节级重建）。
///
/// <para>钉住四件事，防回退：
/// ① 快照**可复原**：落盘字节的 SHA256 就等于文件名里的 hash（内容寻址自证）；
/// ② **确定性**：同一份请求两次捕获必须同 hash、同字节（否则「这两次一样吗」无从判断）；
/// ③ **脱敏不绕过**：启用 <c>PiiRedactor</c> 时正文里不能出现原始手机号/IP；
/// ④ **不挡请求**：未启用 / 无会话 / 超上限都只退化成「没证据」，绝不抛。</para>
/// </summary>
public class CallTraceTests
{
    private static string TempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-calltrace-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ChatOptions Options(string instructions = "系统提示", int tools = 2)
        => new()
        {
            ModelId = "test-model",
            Instructions = instructions,
            Temperature = 0.3f,
            MaxOutputTokens = 4096,
            Tools = tools == 0
                ? null
                : Enumerable.Range(0, tools)
                    .Select(i => (AITool)AIFunctionFactory.Create(
                        (Func<string, string>)(text => text), $"tool{i}", $"工具{i}"))
                    .ToList(),
        };

    private static List<ChatMessage> Messages(params string[] texts)
        => texts.Select(t => new ChatMessage(ChatRole.User, t)).ToList();

    // ── ① 内容寻址：hash 就是内容 ─────────────────────────────────────────

    [Fact]
    public void Snapshot_IsContentAddressed_AndIndexEventIsWritten()
    {
        var root = TempRoot();
        var msgs = Messages("第一句", "第二句");

        var entry = CallTraceStore.Capture("sid-a", "run-1", root, msgs, Options(), streaming: false);

        entry.Should().NotBeNull("有会话作用域 + 已启用，必须留下证据");
        var value = entry!.Value;
        value.Hash.Should().HaveLength(64, "全量 SHA256 才能当内容地址");
        value.Stored.Should().BeTrue();
        value.MessageCount.Should().Be(2);
        value.ToolCount.Should().Be(2);

        var snapshot = CallTraceStore.ReadSnapshot("sid-a", value.Hash, root);
        snapshot.Should().NotBeNull();

        // ★ 内容寻址自证：把读回来的字节再哈希一次，必须等于文件名里的 hash
        var recomputed = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot!))).ToLowerInvariant();
        recomputed.Should().Be(value.Hash, "hash 与正文不一致就说明 blob 被改写或路径串了");

        snapshot!.Should().Contain("系统提示").And.Contain("第一句").And.Contain("tool0");
        snapshot.Should().Contain("\"streaming\":false");
        File.Exists(CallTraceStore.BlobPathOf("sid-a", value.Hash, root)).Should().BeTrue();

        // 索引事件：只有 hash 与体积，没有正文
        var traces = AgentSessionLog.ReadTraces("sid-a", rootDir: root);
        traces.Should().HaveCount(1);
        traces[0].Kind.Should().Be(AgentLogKind.TraceRequest);
        traces[0].RunId.Should().Be("run-1");
        traces[0].TraceHash.Should().Be(value.Hash);
        traces[0].TraceBytes.Should().Be(value.Bytes);
        traces[0].TraceStored.Should().BeTrue();
        traces[0].ToolCount.Should().Be(2);
        traces[0].TraceTag.Should().Be("Chat");
    }

    // ── ② 确定性 + 去重 ───────────────────────────────────────────────────

    [Fact]
    public void SameRequest_YieldsSameHash_AndOneBlob()
    {
        var root = TempRoot();
        var options = Options();

        var first = CallTraceStore.Capture("sid-b", "run", root, Messages("同样的内容"), options, false);
        var second = CallTraceStore.Capture("sid-b", "run", root, Messages("同样的内容"), options, false);

        first!.Value.Hash.Should().Be(second!.Value.Hash, "同一份请求两次捕获必须同 hash，否则去重与比对都失效");
        first.Value.Bytes.Should().Be(second.Value.Bytes);

        var blobs = Directory.EnumerateFiles(CallTraceStore.SessionDirOf("sid-b", root), "*.json", SearchOption.AllDirectories);
        blobs.Should().ContainSingle("内容寻址：同 hash 只落一份，重试不会把磁盘写爆");
    }

    [Fact]
    public void AnyByteChange_YieldsDifferentHash()
    {
        var root = TempRoot();
        var options = Options();

        var baseline = CallTraceStore.Capture("sid-c", "run", root, Messages("A"), options, false)!.Value.Hash;
        var textChanged = CallTraceStore.Capture("sid-c", "run", root, Messages("A "), options, false)!.Value.Hash;
        var instrChanged = CallTraceStore.Capture("sid-c", "run", root, Messages("A"), Options("系统提示！"), false)!.Value.Hash;
        var toolsChanged = CallTraceStore.Capture("sid-c", "run", root, Messages("A"), Options(tools: 1), false)!.Value.Hash;
        var streamChanged = CallTraceStore.Capture("sid-c", "run", root, Messages("A"), options, true)!.Value.Hash;

        new[] { textChanged, instrChanged, toolsChanged, streamChanged }
            .Should().OnlyHaveUniqueItems("正文 / 指令 / 工具集 / 流式形态任一变化都必须换 hash");
        textChanged.Should().NotBe(baseline);
    }

    [Fact]
    public void ToolCallArguments_AreSnapshotted_NotJustCounted()
    {
        var root = TempRoot();
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("call-1", "ReadFile",
                    new Dictionary<string, object?> { ["path"] = "a.txt" }),
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("call-1", "文件内容"),
            ]),
        };

        var entry = CallTraceStore.Capture("sid-d", "run", root, msgs, Options(tools: 0), false)!.Value;
        var snapshot = CallTraceStore.ReadSnapshot("sid-d", entry.Hash, root)!;

        snapshot.Should().Contain("tool_call").And.Contain("ReadFile").And.Contain("a.txt");
        snapshot.Should().Contain("tool_result").And.Contain("文件内容");
    }

    [Fact]
    public void BinaryContent_IsHashed_NotInlined()
    {
        var root = TempRoot();
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.User, [new DataContent(new byte[] { 1, 2, 3, 4 }, "image/png")]),
        };

        var entry = CallTraceStore.Capture("sid-e", "run", root, msgs, Options(tools: 0), false)!.Value;
        var snapshot = CallTraceStore.ReadSnapshot("sid-e", entry.Hash, root)!;

        snapshot.Should().Contain("\"type\":\"data\"").And.Contain("image/png").And.Contain("\"bytes\":4");
        snapshot.Should().NotContain("\"text\":", "二进制不内联，避免快照被图片撑爆");
    }

    // ── ③ 脱敏不绕过 ──────────────────────────────────────────────────────

    [Fact]
    public void Redaction_IsReused_SoSnapshotHasNoRawPii()
    {
        var root = TempRoot();
        var wasEnabled = PiiRedactor.Enabled;
        try
        {
            PiiRedactor.Enabled = true;
            var msgs = Messages("客户手机 13800138000，内网 192.168.1.10");

            using (AgentRequestLog.Begin("sid-pii", "run-pii", root))
            {
                AgentMiddlewares.CaptureCallTrace(msgs, Options("系统提示：联系 13900139000"), streaming: false);
            }

            var trace = AgentSessionLog.ReadTraces("sid-pii", rootDir: root).Single();
            var snapshot = CallTraceStore.ReadSnapshot("sid-pii", trace.TraceHash, root)!;

            snapshot.Should().NotContain("13800138000", "快照落盘必须复用 PiiRedactor，否则等于绕过隐私开关");
            snapshot.Should().NotContain("192.168.1.10");
            snapshot.Should().NotContain("13900139000", "instructions 此前没有脱敏入口，快照是唯一落盘点，必须补上");
            snapshot.Should().Contain("[手机号_");

            trace.TraceRedacted.Should().BeTrue(
                "索引要如实标注：脱敏后的 hash 未必等于线缆字节");
        }
        finally { PiiRedactor.Enabled = wasEnabled; }
    }

    // ── ④ 不挡请求：各种"没证据"的情形都不许抛 ──────────────────────────────

    [Fact]
    public void DisabledOrSessionless_CaptureIsNull_AndWritesNothing()
    {
        var root = TempRoot();
        var wasEnabled = CallTraceStore.Enabled;
        try
        {
            CallTraceStore.Enabled = false;
            CallTraceStore.Capture("sid-off", "run", root, Messages("x"), Options(), false)
                .Should().BeNull("关掉开关就不该留证据");
            Directory.Exists(CallTraceStore.SessionDirOf("sid-off", root)).Should().BeFalse();

            CallTraceStore.Enabled = true;
            CallTraceStore.Capture(null, "run", root, Messages("x"), Options(), false)
                .Should().BeNull("没有会话 id 就没有可归属的目录");
            CallTraceStore.Capture("   ", "run", root, Messages("x"), Options(), false).Should().BeNull();
        }
        finally { CallTraceStore.Enabled = wasEnabled; }
    }

    [Fact]
    public void OversizedRequest_RecordsHashButDoesNotStoreBlob()
    {
        var root = TempRoot();
        using var _ = CallTraceStore.UseLimitsForTests(maxBlobBytes: 64, maxSessionBytes: 1024 * 1024);

        var entry = CallTraceStore.Capture("sid-big", "run", root, Messages(new string('x', 500)), Options(), false);

        entry.Should().NotBeNull("超上限也要留 hash，否则连「这两次是否相同」都判断不了");
        entry!.Value.Stored.Should().BeFalse();
        entry.Value.Bytes.Should().BeGreaterThan(64);
        CallTraceStore.ReadSnapshot("sid-big", entry.Value.Hash, root).Should().BeNull();

        var trace = AgentSessionLog.ReadTraces("sid-big", rootDir: root).Single();
        trace.TraceStored.Should().BeFalse();
        trace.TraceHash.Should().Be(entry.Value.Hash);
    }

    [Fact]
    public void SessionCap_EvictsOldestSnapshots()
    {
        var root = TempRoot();
        using var _ = CallTraceStore.UseLimitsForTests(maxBlobBytes: 64 * 1024, maxSessionBytes: 1200);

        var hashes = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            var entry = CallTraceStore.Capture(
                "sid-prune", "run", root, Messages("第 " + i + " 次请求：" + new string('y', 200)), Options(tools: 0), false);
            hashes.Add(entry!.Value.Hash);
        }

        var remaining = Directory
            .EnumerateFiles(CallTraceStore.SessionDirOf("sid-prune", root), "*.json", SearchOption.AllDirectories)
            .Count();

        remaining.Should().BeLessThan(8, "单会话超过上限必须淘汰，否则长时间会话会把磁盘写满");
        CallTraceStore.ReadSnapshot("sid-prune", hashes[^1], root).Should().NotBeNull("最新的一份永远要留着");
        CallTraceStore.ReadSnapshot("sid-prune", hashes[0], root).Should().BeNull("淘汰按写入时间，最旧的先走");
    }

    [Fact]
    public void BadHash_DoesNotEscapeTheSessionDirectory()
    {
        var root = TempRoot();
        CallTraceStore.ReadSnapshot("sid-f", "../../etc/passwd", root).Should().BeNull();
        CallTraceStore.ReadSnapshot("sid-f", new string('a', 64) + "/../x", root).Should().BeNull();
    }

    // ── ⑤ 删除会话要连快照一起删 ───────────────────────────────────────────

    [Fact]
    public void PurgeArtifacts_RemovesSnapshots()
    {
        var root = TempRoot();
        CallTraceStore.Capture("sid-g", "run", root, Messages("要删掉的会话"), Options(), false)
            .Should().NotBeNull();
        var dir = CallTraceStore.SessionDirOf("sid-g", root);
        Directory.Exists(dir).Should().BeTrue();

        AgentSessionLog.PurgeArtifacts("sid-g", root);

        Directory.Exists(dir).Should().BeFalse("会话删了快照还在，就是「删了会话磁盘还在涨」的重演");
    }

    // ── ⑥ 接进真实中间件链：turn/request 要带上 hash ─────────────────────────

    private sealed class StubClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "好的")));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task MiddlewareChain_StampsHashOnTurnRequest()
    {
        var root = TempRoot();
        var client = new StubClient()
            .AsBuilder()
            .Use(AgentMiddlewares.UsageMiddleware, AgentMiddlewares.UsageStreamingMiddleware)   // 外层：写 turn/request
            .Use(AgentMiddlewares.ChatClientMiddleware, AgentMiddlewares.ChatClientStreamingMiddleware) // 内层：拍快照
            .Build();

        using (AgentRequestLog.Begin("sid-chain", "run-chain", root))
        {
            await client.GetResponseAsync(Messages("链上请求"), Options());
        }

        var requests = AgentSessionLog.ReadRequests("sid-chain", "run-chain", root);
        requests.Should().HaveCount(1);
        requests[0].TraceHash.Should().NotBeNullOrWhiteSpace("turn/request 必须能直接跳到快照");
        requests[0].TraceStored.Should().BeTrue();

        var traces = AgentSessionLog.ReadTraces("sid-chain", "run-chain", root);
        traces.Should().HaveCount(1);
        traces[0].TraceHash.Should().Be(requests[0].TraceHash, "两条记录必须指向同一份快照");
        traces[0].Seq.Should().Be(1, "索引要能按轮内序号直接定位是第几次请求");
        CallTraceStore.ReadSnapshot("sid-chain", requests[0].TraceHash, root).Should().NotBeNull();
    }

    // 流式路径单独验一遍：它与非流式是两段代码，只测一边会让另一边静默掉线。
    private sealed class StreamingStub : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "流式回答");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task StreamingPath_AlsoCaptures_WithStreamingFlag()
    {
        var root = TempRoot();
        var client = new StreamingStub()
            .AsBuilder()
            .Use(AgentMiddlewares.UsageMiddleware, AgentMiddlewares.UsageStreamingMiddleware)
            .Use(AgentMiddlewares.ChatClientMiddleware, AgentMiddlewares.ChatClientStreamingMiddleware)
            .Build();

        using (AgentRequestLog.Begin("sid-stream", "run-stream", root))
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Messages("流式请求"), Options())) { }
        }

        var trace = AgentSessionLog.ReadTraces("sid-stream", "run-stream", root).Single();
        var snapshot = CallTraceStore.ReadSnapshot("sid-stream", trace.TraceHash, root)!;

        snapshot.Should().Contain("\"streaming\":true", "流式与非流式线协议不同，快照必须能分辨");
        snapshot.Should().Contain("流式请求");
    }
}
