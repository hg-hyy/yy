using Agent.Services;
using Agent.Web;
using Core.Models;
using Core.Services;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>模型 Key 分片与用户隔离（2026-11-26）。</summary>
public class ModelCredentialTests
{
    private static AiModel Config() => new()
    {
        ApiKey = "shared-key", Endpoint = "https://shared.example/v1", Model = "shared-model",
    };

    [Fact]
    public void 没设作用域时沿用共享配置()
    {
        ScopedModelCredential.Current.Should().BeNull();
        var (key, endpoint, model) = AgentFactory.ApplyCredential(Config(), ScopedModelCredential.Current);
        key.Should().Be("shared-key");
        endpoint.Should().Be("https://shared.example/v1");
        model.Should().Be("shared-model");
    }

    [Fact]
    public void 个人凭据逐字段覆盖()
    {
        var (key, endpoint, model) = AgentFactory.ApplyCredential(Config(),
            new ModelCredential(ApiKey: "alice-key", Model: "cheap-model"));
        key.Should().Be("alice-key");
        model.Should().Be("cheap-model");
        endpoint.Should().Be("https://shared.example/v1");   // 没给就沿用

        var onlyEndpoint = AgentFactory.ApplyCredential(Config(),
            new ModelCredential(Endpoint: "https://alice.example/v1"));
        onlyEndpoint.ApiKey.Should().Be("shared-key");
        onlyEndpoint.Endpoint.Should().Be("https://alice.example/v1");
    }

    [Fact]
    public async Task 作用域随await流动并且可嵌套恢复()
    {
        using (ScopedModelCredential.Use(new ModelCredential(ApiKey: "outer")))
        {
            await Task.Yield();
            ScopedModelCredential.Current!.ApiKey.Should().Be("outer");
            using (ScopedModelCredential.Use(new ModelCredential(ApiKey: "inner")))
                ScopedModelCredential.Current!.ApiKey.Should().Be("inner");
            ScopedModelCredential.Current!.ApiKey.Should().Be("outer");
        }
        ScopedModelCredential.Current.Should().BeNull();
    }

    [Fact]
    public void 身份文件读出个人凭据并且不回显()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-identity-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "identity.json");
        try
        {
            File.WriteAllText(path, """
            {
              "users": [
                { "name": "alice", "token": "t1", "apiKey": "alice-secret",
                  "endpoint": "https://alice.example/v1", "model": "alice-model" },
                { "name": "bob", "token": "t2" }
              ]
            }
            """);

            var identity = HostIdentity.Load(path);
            identity.CredentialUsers.Should().Be(1);
            identity.CredentialFor("alice")!.ApiKey.Should().Be("alice-secret");
            identity.CredentialFor("bob").Should().BeNull();
            identity.CredentialFor("ALICE")!.Model.Should().Be("alice-model");   // 用户名大小写不敏感
            identity.CredentialFor("alice")!.ToString().Should().NotContain("alice-secret");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 非法端点在加载时就报错()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ts-identity-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "identity.json");
        try
        {
            File.WriteAllText(path, """{"users":[{"name":"alice","token":"t1","endpoint":"not-a-url"}]}""");
            var act = () => HostIdentity.Load(path);
            act.Should().Throw<InvalidOperationException>().WithMessage("*endpoint*");
        }
        finally { Directory.Delete(dir, true); }
    }
}
