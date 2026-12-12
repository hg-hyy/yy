using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// 只读授权登记表（2026-11-17）：按主机批准一次，本进程内复用；有 TTL、可撤销、不落盘。
/// </summary>
public class RemoteHostGrantStoreTests
{
    private static readonly DateTime T0 = new(2026, 11, 17, 9, 0, 0);

    public RemoteHostGrantStoreTests() => RemoteHostGrantStore.Clear();

    [Fact]
    public void Key_IsNormalized_AndIncludesUserHostPort()
    {
        RemoteHostGrantStore.Key("ROOT", "10.1.1.5", 22)
            .Should().Be(RemoteHostGrantStore.Key("root", "10.1.1.5", 22));

        RemoteHostGrantStore.Key("root", "10.1.1.5", 22)
            .Should().NotBe(RemoteHostGrantStore.Key("root", "10.1.1.5", 2222), "换端口要重新批");
        RemoteHostGrantStore.Key("root", "10.1.1.5", 22)
            .Should().NotBe(RemoteHostGrantStore.Key("admin", "10.1.1.5", 22), "换用户要重新批");
    }

    [Fact]
    public void Grant_ThenIsGranted_IsTrue()
    {
        string key = RemoteHostGrantStore.Key("root", "10.1.1.5", 22);
        RemoteHostGrantStore.IsGranted(key).Should().BeFalse();

        RemoteHostGrantStore.Grant(key);

        RemoteHostGrantStore.IsGranted(key).Should().BeTrue();
    }

    [Fact]
    public void Grant_ExpiresAfterTtl()
    {
        var now = T0;
        RemoteHostGrantStore.Now = () => now;
        try
        {
            RemoteHostGrantStore.Ttl = TimeSpan.FromHours(1);
            string key = RemoteHostGrantStore.Key("root", "10.1.1.5", 22);
            RemoteHostGrantStore.Grant(key);

            now = T0.AddMinutes(59);
            RemoteHostGrantStore.IsGranted(key).Should().BeTrue();

            now = T0.AddHours(2);
            RemoteHostGrantStore.IsGranted(key).Should().BeFalse("授权不跨天悄悄生效");
        }
        finally
        {
            RemoteHostGrantStore.Now = () => DateTime.Now;
            RemoteHostGrantStore.Ttl = TimeSpan.FromHours(8);
        }
    }

    [Fact]
    public void Revoke_AndClear_Work()
    {
        string key = RemoteHostGrantStore.Key("root", "10.1.1.5", 22);
        RemoteHostGrantStore.Grant(key);
        RemoteHostGrantStore.Revoke(key);
        RemoteHostGrantStore.IsGranted(key).Should().BeFalse();

        RemoteHostGrantStore.Grant(key);
        RemoteHostGrantStore.Clear();
        RemoteHostGrantStore.Count.Should().Be(0);
    }

    [Fact]
    public void EmptyKey_IsNeverGranted()
    {
        RemoteHostGrantStore.Grant("");
        RemoteHostGrantStore.IsGranted("").Should().BeFalse();
    }
}
