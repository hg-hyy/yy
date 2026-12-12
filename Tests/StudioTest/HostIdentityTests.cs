using Agent.Web;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>个人身份表（2026-11-26）。重点是"没有身份时老行为不变"和"口令大小写敏感、名字不敏感"。</summary>
public class HostIdentityTests
{
    [Fact]
    public void 空身份表等价于共享用户()
    {
        var identity = HostIdentity.Empty();

        identity.HasUsers.Should().BeFalse();
        identity.TryResolve(null, out var user).Should().BeTrue();
        user.Should().Be(HostIdentity.SharedUser);
        identity.QuotaFor(user).Should().Be(UserQuota.Unlimited);
    }

    [Fact]
    public void 个人令牌严格匹配名字不区分大小写()
    {
        var identity = new HostIdentity(
        [
            new IdentityUser("Alice", "Tok-Alice"),
            new IdentityUser("bob", "Tok-Bob", new UserQuota(5, 1000)),
        ]);

        identity.HasUsers.Should().BeTrue();
        identity.TryResolve("Tok-Alice", out var alice).Should().BeTrue();
        alice.Should().Be("Alice");

        // 口令是秘密，大小写敏感；用户名只是记账名，不敏感
        identity.TryResolve("tok-alice", out _).Should().BeFalse();
        identity.TryResolve(null, out _).Should().BeFalse();
        identity.QuotaFor("BOB").Should().Be(new UserQuota(5, 1000));
        identity.UserNames.Should().Equal("Alice", "bob");
    }

    [Fact]
    public void 重复令牌或重复用户名直接拒绝()
    {
        var duplicateToken = () => new HostIdentity(
        [
            new IdentityUser("a", "same"),
            new IdentityUser("b", "same"),
        ]);
        duplicateToken.Should().Throw<InvalidOperationException>().WithMessage("*token 重复*");

        var duplicateName = () => new HostIdentity(
        [
            new IdentityUser("a", "one"),
            new IdentityUser("A", "two"),
        ]);
        duplicateName.Should().Throw<InvalidOperationException>().WithMessage("*用户名重复*");
    }

    [Fact]
    public void 从文件读默认配额与用户级覆盖()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
            {
              "default": { "dailyRequests": 100, "dailyTokens": 200000 },
              "users": [
                { "name": "alice", "token": "t1", "dailyRequests": 5 },
                { "name": "bob", "token": "t2" }
              ]
            }
            """);

            var identity = HostIdentity.Load(path, new UserQuota(1, 2));

            identity.QuotaFor("alice").Should().Be(new UserQuota(5, 200000));
            identity.QuotaFor("bob").Should().Be(new UserQuota(100, 200000));
            identity.TryResolve("t1", out var user).Should().BeTrue();
            user.Should().Be("alice");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void 身份文件不存在时明确报错而不是静默退化()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"ts-identity-{Guid.NewGuid():N}.json");
        var act = () => HostIdentity.Load(missing);
        act.Should().Throw<FileNotFoundException>().WithMessage("*身份文件不存在*");
    }
}
