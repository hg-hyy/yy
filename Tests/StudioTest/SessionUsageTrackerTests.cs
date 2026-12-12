using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 按会话的 token 用量统计（2026-11-22）。
///
/// <para>多人共用一份模型 Key 时，"该不该加配额/加 Key"只能靠这个数判断。
/// 这里钉住三件容易写错的事：用量按会话分开累加、没上报 usage 也算跑过一轮、
/// 会话删掉后计数一起消失（否则这张表会跟实例数一样只增不减）。</para>
///
/// <para>静态类，测试之间会互相影响 ⇒ 每个用例用独立的 key 名前缀，并在结束时清掉。</para>
/// </summary>
public class SessionUsageTrackerTests
{
    [Fact]
    public void 按会话分开累加()
    {
        SessionUsageTracker.Record("ut-a", 100, 20);
        SessionUsageTracker.Record("ut-a", 50, 10);
        SessionUsageTracker.Record("ut-b", 7, 3);

        var snapshot = SessionUsageTracker.Snapshot();
        var a = snapshot.Sessions.Single(x => x.Key == "ut-a");
        var b = snapshot.Sessions.Single(x => x.Key == "ut-b");

        a.Requests.Should().Be(2);
        a.InputTokens.Should().Be(150);
        a.OutputTokens.Should().Be(30);
        a.TotalTokens.Should().Be(180);

        b.Requests.Should().Be(1);
        b.TotalTokens.Should().Be(10);

        SessionUsageTracker.Forget("ut-a");
        SessionUsageTracker.Forget("ut-b");
    }

    [Fact]
    public void 没有usage上报也计一次请求()
    {
        // 端点不给 usage、或请求被取消时 token 是 0 —— 但"跑过一轮"这件事仍要能看见，
        // 否则用量表会显示"这个人从没用过"，而实际是他一直在失败
        SessionUsageTracker.Record("ut-zero", 0, 0);

        var row = SessionUsageTracker.Snapshot().Sessions.Single(x => x.Key == "ut-zero");

        row.Requests.Should().Be(1);
        row.TotalTokens.Should().Be(0);

        SessionUsageTracker.Forget("ut-zero");
    }

    [Fact]
    public void 删除会话后计数一起清掉()
    {
        SessionUsageTracker.Record("ut-gone", 10, 5);
        SessionUsageTracker.Forget("ut-gone");

        SessionUsageTracker.Snapshot().Sessions.Should().NotContain(x => x.Key == "ut-gone");
    }

    [Fact]
    public void 空key被忽略()
    {
        var before = SessionUsageTracker.Snapshot().Total.Requests;

        SessionUsageTracker.Record("", 100, 100);
        SessionUsageTracker.Record("   ", 100, 100);

        SessionUsageTracker.Snapshot().Total.Requests.Should().Be(before);
    }

    [Fact]
    public void 快照按总token降序()
    {
        SessionUsageTracker.Record("ut-small", 1, 1);
        SessionUsageTracker.Record("ut-large", 500, 500);

        var rows = SessionUsageTracker.Snapshot().Sessions;
        var small = rows.ToList().FindIndex(x => x.Key == "ut-small");
        var large = rows.ToList().FindIndex(x => x.Key == "ut-large");

        large.Should().BeLessThan(small, "谁花得多要排在最前面");

        SessionUsageTracker.Forget("ut-small");
        SessionUsageTracker.Forget("ut-large");
    }
}
