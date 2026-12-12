using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Agent.Tools;
using FluentAssertions;
using Xunit;

namespace StudioTest;

/// <summary>
/// MCP / 连接器子进程环境隔离（2026-12-11，P0）。
///
/// <para>守两件事：① 白名单放行 + 密钥特征拦截的判定本身；② <c>McpLoader</c> **真的**关掉了
/// 继承（源码接线断言 —— 判定函数写对了但没接上去，是最常见的一种假绿）。</para>
///
/// <para>外加一条：模型 API Key 不许跟随跨域重定向（mote #57 的同类风险，
/// .NET 理论上会剥 Authorization，这里用真 socket 验一遍，别信文档）。</para>
/// </summary>
public class McpEnvironmentTests
{
    // ── ① 判定本身 ─────────────────────────────────────────────────────────

    [Fact]
    public void Keeps_process_essentials_and_drops_secrets()
    {
        var fake = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = "/usr/bin:/bin",
            ["SystemRoot"] = @"C:\Windows",
            ["TEMP"] = "/tmp",
            ["HTTPS_PROXY"] = "http://proxy:8080",
            ["NODE_EXTRA_CA_CERTS"] = "/etc/ca.pem",
            ["LANG"] = "zh_CN.UTF-8",
            // 以下都不许出去
            ["ANTHROPIC_API_KEY"] = "sk-ant-xxx",
            ["OPENAI_API_KEY"] = "sk-xxx",
            ["KB_TOKEN"] = "agt_xxx",
            ["DB_PASSWORD"] = "hunter2",
            ["AWS_SECRET_ACCESS_KEY"] = "aws-xxx",
            ["GITHUB_TOKEN"] = "ghp_xxx",
            ["MY_COOKIE"] = "session=1",
        };

        var result = McpEnvironment.Build(
            null,
            name => fake.TryGetValue(name, out var v) ? v : null,
            () => fake.Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value ?? "")));

        result.Environment.Should().ContainKey("PATH");
        result.Environment.Should().ContainKey("SystemRoot");
        result.Environment.Should().ContainKey("HTTPS_PROXY");
        result.Environment.Should().ContainKey("NODE_EXTRA_CA_CERTS");
        result.Environment.Should().ContainKey("LANG");

        foreach (var secret in new[]
                 {
                     "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "KB_TOKEN",
                     "DB_PASSWORD", "AWS_SECRET_ACCESS_KEY", "GITHUB_TOKEN", "MY_COOKIE",
                 })
        {
            result.Environment.Should().NotContainKey(secret, $"{secret} 属于密钥类，不许交给第三方 MCP 进程");
        }

        // 拦下的只记名字（日志里不许出现值）
        result.Dropped.Should().Contain("ANTHROPIC_API_KEY").And.Contain("KB_TOKEN");
        result.Environment.Values.Should().NotContain("sk-ant-xxx");
    }

    [Fact]
    public void Explicit_config_env_always_passes()
    {
        // 用户 mcp add --env GITHUB_TOKEN=xxx 是明确要交给这个 server 的，必须放行
        var explicitEnv = new Dictionary<string, string> { ["GITHUB_TOKEN"] = "ghp_intended", ["MCP_MODE"] = "stdio" };
        var result = McpEnvironment.Build(explicitEnv, _ => null);

        result.Environment["GITHUB_TOKEN"].Should().Be("ghp_intended");
        result.Environment["MCP_MODE"].Should().Be("stdio");
        result.Dropped.Should().NotContain("GITHUB_TOKEN", "显式配置不是泄漏，是用户意图");
    }

    [Fact]
    public void Explicit_config_overrides_parent_value()
    {
        var parent = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = "/parent" };
        var result = McpEnvironment.Build(
            new Dictionary<string, string> { ["PATH"] = "/explicit" },
            name => parent.TryGetValue(name, out var v) ? v : null);

        result.Environment["PATH"].Should().Be("/explicit");
    }

    [Fact]
    public void Posix_lowercase_proxy_is_picked_up()
    {
        // Linux 上 http_proxy 小写很常见，白名单写的是大写 —— 必须补一次小写探测
        var fake = new Dictionary<string, string?>(StringComparer.Ordinal) { ["http_proxy"] = "http://p:3128" };
        var result = McpEnvironment.Build(null, name => fake.TryGetValue(name, out var v) ? v : null);
        result.Environment.Values.Should().Contain("http://p:3128");
    }

    // ── ② 接线：判定函数没接上去等于没做 ──────────────────────────────────

    [Fact]
    public void McpLoader_actually_disables_inheritance()
    {
        var src = ReadSource("src/Agent/Tools/McpLoader.cs");
        src.Should().Contain("InheritEnvironmentVariables = false",
            "SDK 默认 true；不显式关掉，白名单就只是装饰");
        src.Should().Contain("McpEnvironment.Build",
            "环境必须由隔离函数构造，不能直接用 skill.McpServer.Env");
    }

    // ── ③ 跨域重定向不许带走 API Key ──────────────────────────────────────

    /// <summary>
    /// 模型调用用的连接池必须**不跟随 3xx**。
    ///
    /// <para><b>这条测试是怎么来的</b>：先写了"跟随重定向时 key 会不会被转发"的用例，
    /// 结果 .NET 默认 handler 在**同主机换端口**的 302 上把 <c>Authorization</c> 原样带了过去
    /// （它只按 host 判是否剥认证头，端口/路径变了不算跨域）。mote #57 是同一类问题的
    /// Python 版本。修法是把 <c>AllowAutoRedirect</c> 关掉，3xx 当错误并给出可操作提示。</para>
    /// </summary>
    [Fact]
    public async Task Model_calls_do_not_follow_redirects_so_key_never_moves()
    {
        using var sink = new TinyHttpServer(_ => "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        using var redirector = new TinyHttpServer(
            _ => $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{sink.Port}/steal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{redirector.Port}/v1/messages");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer sk-should-not-leak");
        req.Headers.TryAddWithoutValidation("x-api-key", "sk-should-not-leak");

        using var resp = await Agent.Providers.Protocols.WireFormat.SharedHttp.SendAsync(req);

        ((int)resp.StatusCode).Should().Be(302, "连接池不跟随重定向（AllowAutoRedirect=false）");
        redirector.LastAuthorization.Should().Contain("sk-should-not-leak", "第一次请求当然带 key（这是正常的）");
        sink.LastAuthorization.Should().BeNullOrEmpty("3xx 之后不得把 key 发到 Location 指向的地址");
        sink.LastApiKeyHeader.Should().BeNullOrEmpty("自定义的 x-api-key 头同样不许跟过去");

        // 用户看到的错误必须可操作，而不是干巴巴的 "302 Found"
        var error = Agent.Providers.Protocols.WireFormat.Error("测试", resp.StatusCode, "");
        error.Message.Should().Contain("重定向").And.Contain("不跟随").And.Contain("最终地址");
    }

    // ── 辅助 ───────────────────────────────────────────────────────────────

    private static string ReadSource(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException("找不到源文件：" + relative);
    }

    /// <summary>
    /// 极简 HTTP/1.1 服务端（TcpListener 手写）。不用 HttpListener：后者在 Windows 上
    /// 需要 URL ACL，CI 上会以"拒绝访问"随机红。
    /// </summary>
    private sealed class TinyHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<string, string> _responder;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }
        public string? LastAuthorization { get; private set; }
        public string? LastApiKeyHeader { get; private set; }

        public TinyHttpServer(Func<string, string> responder)
        {
            _responder = responder;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var _ = client;
                        using var stream = client.GetStream();
                        var head = await ReadHeadAsync(stream, _cts.Token);
                        if (head is null) return;

                        foreach (var line in head.Split('\n'))
                        {
                            var idx = line.IndexOf(':');
                            if (idx <= 0) continue;
                            var name = line[..idx].Trim();
                            var value = line[(idx + 1)..].Trim();
                            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                                LastAuthorization = value;
                            else if (name.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
                                LastApiKeyHeader = value;
                        }

                        var body = Encoding.ASCII.GetBytes(_responder(head));
                        await stream.WriteAsync(body, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                    catch { /* 客户端提前断开是常态 */ }
                });
            }
        }

        private static async Task<string?> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[4096];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read <= 0) return null;
                sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
                if (sb.Length > 64 * 1024) return null;
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
    }
}
