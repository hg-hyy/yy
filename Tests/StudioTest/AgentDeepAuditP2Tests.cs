using System.IO;
using System.Linq;
using Agent.Services;
using Core.Interfaces;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Moq;
using Shared.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// 深度审计 P2 的回归（2026-11-29）。
///
/// <para>这批问题的共同点：**静态看起来都对，只有在并发/崩溃/重启时才现形**。
/// 所以断言落在"可观察的事实"上，而不是实现细节：</para>
/// <list type="number">
/// <item>长 / 含非法字符的会话 id 不能共用同一个事件文件（P2-23）；</item>
/// <item>turn/end 必须按**自己的 runId** 收口，且同一 run 只写一条（P2-23 / P2-31）；</item>
/// <item>会话索引损坏时从 <c>.bak</c> 恢复，双坏则**拒绝覆盖**（P2-24）；</item>
/// <item>推迟释放的实例在该会话收尾时真的被释放（P2-33）。</item>
/// </list>
/// </summary>
[Collection("AppDataRoot")]
public class AgentDeepAuditP2Tests : IDisposable
{
    private readonly string _root;

    public AgentDeepAuditP2Tests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ts-p2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void 同前缀的长会话id不共用事件文件()
    {
        var prefix = "session-" + new string('x', 70);
        var a = prefix + "-A";
        var b = prefix + "-B";

        // 旧实现按 64 位截断 ⇒ 两条都变成同一个文件名，A 的工具事件会串进 B 的 run
        AgentSessionLog.PathOf(a, _root).Should().NotBe(AgentSessionLog.PathOf(b, _root));
    }

    [Fact]
    public void 非法字符的会话id也不共用事件文件()
    {
        AgentSessionLog.PathOf("会话/一", _root).Should().NotBe(AgentSessionLog.PathOf("会话_一", _root));

        // 稳定：同一个 id 每次都落到同一个文件（重启后还能读回来）
        AgentSessionLog.PathOf("会话/一", _root).Should().Be(AgentSessionLog.PathOf("会话/一", _root));
    }

    [Fact]
    public void 显式runId只关自己的run()
    {
        const string sid = "two-runs";
        var runA = AgentSessionLog.BeginRun(sid, _root);
        var runB = AgentSessionLog.BeginRun(sid, _root);

        // A 收尾（例如 Web 上一轮先结束），B 仍在跑
        AgentSessionLog.RecordEnd(sid, new AgentTurnRecord
        {
            At = DateTimeOffset.Now,
            StopReason = "Cancelled",
        }, _root, runId: runA);

        var ends = AgentSessionLog.ReadEvents(sid, _root)
            .Where(e => e.Kind == AgentLogKind.TurnEnd).ToList();

        ends.Should().ContainSingle("每个 run 只该有一条 turn/end");
        ends[0].RunId.Should().Be(runA, "收口的是显式指定的 run，而不是文件里最后一个开放的 run");
        ends.Select(e => e.RunId).Should().NotContain(runB, "B 没被 A 的收尾顺带关掉");

        // ★ 说明：LastOpenRunId / CloseInterruptedRun 的判据是"日志尾部是否收口"
        //   （尾部是 A 的 end ⇒ 认为没有未闭合 run）。同 key 并发 run 由
        //   TryBeginActive / 控制台单飞挡住，正常不会出现；这条测试钉的是
        //   **归属**不被写错——收尾绝不能把别人的 run 关掉。
    }

    [Fact]
    public void 同一个run重复收口只写一条()
    {
        const string sid = "dup-end";
        var run = AgentSessionLog.BeginRun(sid, _root);

        for (var i = 0; i < 3; i++)
        {
            AgentSessionLog.RecordEnd(sid, new AgentTurnRecord
            {
                At = DateTimeOffset.Now,
                StopReason = "Completed",
            }, _root, runId: run);
        }

        AgentSessionLog.ReadEvents(sid, _root)
            .Count(e => e.Kind == AgentLogKind.TurnEnd)
            .Should().Be(1, "重复的 end 会把一轮统计成三轮");
    }

    [Fact]
    public void 索引损坏时从备份恢复而不是当成空表()
    {
        var original = DataRoot.Override;
        var temp = Path.Combine(Path.GetTempPath(), "ts-p2-root-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            DataRoot.Override = temp;
            var store = new SessionStore(Mock.Of<ILogService>());

            store.UpsertSession(Header("s1", "第一个"));
            // 第二次保存会把"写入前的状态"留成 .bak（这里含 s1）
            store.UpsertSession(Header("s2", "第二个"));

            var indexPath = Path.Combine(temp, "Sessions", "sessions_index.json");
            File.WriteAllText(indexPath, "{ 半截 JSON");

            var loaded = store.GetAllSessions();
            loaded.Should().NotBeEmpty("读失败必须尝试 .bak，而不是静默返回空表");
            loaded.Select(s => s.SessionId).Should().Contain("s1");

            File.Exists(indexPath + ".bak").Should().BeTrue();
        }
        finally
        {
            DataRoot.Override = original;
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 索引与备份都坏时拒绝写入()
    {
        var original = DataRoot.Override;
        var temp = Path.Combine(Path.GetTempPath(), "ts-p2-root-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            DataRoot.Override = temp;
            var store = new SessionStore(Mock.Of<ILogService>());
            store.UpsertSession(Header("s1", "第一个"));

            var indexPath = Path.Combine(temp, "Sessions", "sessions_index.json");
            File.WriteAllText(indexPath, "{ 坏的");
            File.WriteAllText(indexPath + ".bak", "{ 也坏的");

            store.UpsertSession(Header("s2", "第二个"));

            // ★ 关键：不能"用一条新记录覆盖掉两份坏文件里仅存的数据"
            File.ReadAllText(indexPath).Should().Be("{ 坏的");
            Directory.GetFiles(Path.GetDirectoryName(indexPath)!, "*.corrupt-*")
                .Should().NotBeEmpty("坏文件必须留副本，否则下一条线索也没了");
        }
        finally
        {
            DataRoot.Override = original;
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    private static SessionHeader Header(string id, string name) => new()
    {
        SessionId = id,
        DisplayName = name,
        LastUpdateTime = DateTime.Now,
    };
}
