using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Tools.Services;
using Xunit;

namespace StudioTest;

/// <summary>
/// GSA（gsad 9392 网关）的端到端链路（2026-11-19）。
///
/// <para><b>为什么必须有一条真起 HTTP 服务的测试</b>：这条链路的失败**都不抛异常** ——
/// envelope 没剥 → 轮询说"任务不存在"；token 没带 → gsad 回 401；multipart 少字段 → 命令被忽略。
/// 单测只能测纯函数，测不到"请求真的发出去了、响应真的读回来了"。</para>
///
/// <para>用纯 HTTP（不用 https）是因为 <c>ConnectAsync</c> 现在按 <c>useTls</c> 拼 base ——
/// 也让"gsad 前面挂 HTTP 反代"的现场能用。</para>
/// </summary>
[Collection("Gsa")]
public class GsaEndToEndTests
{
    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>起一个假 gsad：登录发 token + SID，其余命令按 cmd 名回对应 *_response。</summary>
    private static (HttpListener Listener, string Base) StartFakeGsad(int port, string responseBody)
    {
        var listener = new HttpListener();
        // gsad 的真实路径是 /gmp；HttpListener 要带结尾斜杠才能匹配子路径
        // 根前缀：真机登录走 /login，命令走 /gmp，桩要把两个都收进来
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { return; }

                _ = Task.Run(() =>
                {
                    try
                    {
                        string body = "";
                        using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                            body = reader.ReadToEnd();

                        // 登录：表单 POST，必须同时给 token 与 GSAD_SID —— 少一个真实 gsad 也不认
                        if (ctx.Request.HttpMethod == "POST" &&
                            body.Contains("cmd=login", StringComparison.OrdinalIgnoreCase))
                        {
                            ctx.Response.Headers.Add("Set-Cookie", "GSAD_SID=sid-abc; Path=/");
                            Write(ctx, "<envelope><version>22.4.3~git</version><token>tk-123</token></envelope>");
                            return;
                        }

                        // 命令：GET 带 cmd=xxx。
                        // ★★★ 必须校验：真实 gsad 27 缺 cmd 时回 `No valid command for gmp.`，
                        //   而一开始这个桩不校验，于是"所有命令都没带 cmd"这种致命 bug
                        //   在端到端测试里是绿的 —— 桩比真机宽松，等于没测。
                        string q = ctx.Request.Url?.Query ?? "";
                        if (!q.Contains("cmd=", StringComparison.OrdinalIgnoreCase))
                        {
                            Write(ctx, "<envelope><gsad_response status=\"400\"><message>No valid command for gmp.</message></gsad_response></envelope>");
                            return;
                        }

                        Write(ctx, responseBody);
                    }
                    catch { }
                    finally { try { ctx.Response.Close(); } catch { } }
                });
            }
        });

        return (listener, $"http://127.0.0.1:{port}/gmp");
    }

    private static void Write(HttpListenerContext ctx, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/xml; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public async Task LoginThenGetTasks_ReturnsParsedTask_NotTaskMissing()
    {
        int port = FreePort();

        // 关键：响应包在 <envelope> 里 —— 真实 gsad 的形状
        const string cmdResponse = """
            <envelope>
              <version>22.4.3~git</version>
              <get_tasks_response status="200" status_text="OK">
                <task id="t1">
                  <name>每周扫描</name>
                  <status>Running</status>
                  <progress>42</progress>
                  <target id="tg1"><name>内网</name></target>
                  <config id="c1"><name>Full and fast</name></config>
                  <scanner id="s1"><name>OpenVAS</name></scanner>
                  <last_report><report id="r1"/></last_report>
                </task>
              </get_tasks_response>
            </envelope>
            """;

        var (listener, _) = StartFakeGsad(port, cmdResponse);
        try
        {
            using var client = new GsaGmpClient();
            await client.ConnectAsync("127.0.0.1", port, useTls: false, tlsNoVerify: true,
                tlsCaFile: null, socketPath: null, CancellationToken.None);

            (await client.AuthenticateAsync("admin", "secret", CancellationToken.None))
                .Should().BeTrue("假 gsad 同时给了 token 与 GSAD_SID");

            client.ProtocolVersion.Should().Be("22.4.3", "版本只能从登录响应的 envelope 里取");

            var doc = await client.SendGmpAsync("""<get_tasks task_id="t1"/>""", CancellationToken.None);

            // 这一行就是"任务不存在"那个 bug 的判据：不剥 envelope 时它是 null
            doc.Root!.Name.LocalName.Should().Be("get_tasks_response");
            var task = doc.Root.Element("task");
            task.Should().NotBeNull();
            task!.Element("status")!.Value.Should().Be("Running");
            task.Element("progress")!.Value.Should().Be("42");
            task.Element("last_report")!.Element("report")!.Attribute("id")!.Value.Should().Be("r1");
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task GetReports_EnvelopeStripped_ResultsReachable()
    {
        int port = FreePort();

        const string cmdResponse = """
            <envelope>
              <get_reports_response status="200" status_text="OK">
                <report id="r1">
                  <report>
                    <task id="t1"><name>每周扫描</name></task>
                    <scan_start>2026-11-19T09:00:00Z</scan_start>
                    <scan_end>2026-11-19T09:12:00Z</scan_end>
                    <host>10.0.0.5</host>
                    <results>
                      <result id="v1"><name>证书过期</name><severity>7.4</severity>
                        <host>10.0.0.5</host><port>443/tcp</port>
                        <nvt oid="1.2.3"><name>证书过期</name></nvt></result>
                    </results>
                  </report>
                </report>
              </get_reports_response>
            </envelope>
            """;

        var (listener, _) = StartFakeGsad(port, cmdResponse);
        try
        {
            using var client = new GsaGmpClient();
            await client.ConnectAsync("127.0.0.1", port, useTls: false, tlsNoVerify: true,
                tlsCaFile: null, socketPath: null, CancellationToken.None);
            await client.AuthenticateAsync("admin", "secret", CancellationToken.None);

            var doc = await client.SendGmpAsync(
                """<get_reports report_id="r1" filter="levels=chmgl rows=-1 min_qod=0" details="1"/>""",
                CancellationToken.None);

            var report = GvmService.ParseReport(doc, "r1");

            report.Results.Should().ContainSingle("envelope 剥掉后 results 才可达");
            report.Results[0].NvtName.Should().Be("证书过期");
            report.IsCompleted.Should().BeTrue();
            report.ScannedHosts.Should().Contain("10.0.0.5");
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task LoginWithoutSidCookie_FailsInsteadOfPretending()
    {
        int port = FreePort();

        var listener = new HttpListener();
        // 根前缀：真机登录走 /login，命令走 /gmp，桩要把两个都收进来
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { return; }

                // 只回 token，**不给 GSAD_SID** —— 真实 gsad 缺 SID 时后续请求全 401，
                // 这里若判成功，错误会推迟到"扫描命令全部失败"，更难查。
                Write(ctx, "<envelope><version>22.4</version><token>tk-123</token></envelope>");
                ctx.Response.Close();
            }
        });

        try
        {
            using var client = new GsaGmpClient();
            await client.ConnectAsync("127.0.0.1", port, useTls: false, tlsNoVerify: true,
                tlsCaFile: null, socketPath: null, CancellationToken.None);

            (await client.AuthenticateAsync("admin", "secret", CancellationToken.None))
                .Should().BeFalse("没有 SID 就是没登录成功，不能假装登录了");
            client.IsAuthenticated.Should().BeFalse();
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void Envelope_TwoLevelWrapping_IsUnwrapped()
    {
        // 真实 gsad 27 的响应形状：envelope → <get_targets> → <get_targets_response> → <target/>
        // 只剥一层会停在 <get_targets> 上，调用方读 Root.Element("target") 又是 0 条。
        const string body = """
            <envelope>
              <client_address>10.0.0.1</client_address>
              <i18n>zh_CN</i18n>
              <token>t</token>
              <version>27.2.0</version>
              <get_targets>
                <get_targets_response status="200" status_text="OK">
                  <target id="tg1"><name>246</name><hosts>192.168.3.246</hosts></target>
                </get_targets_response>
              </get_targets>
            </envelope>
            """;

        var doc = GsaGmpClient.NormalizeResponse(body);

        doc.Root!.Name.LocalName.Should().Be("get_targets_response");
        doc.Root.Element("target").Should().NotBeNull();

        // 反例：<get_feeds> 的载荷在**父层**（response 是空壳），不能被剥掉
        const string feeds = """
            <envelope><get_feeds>
              <feed_owner_set>1</feed_owner_set>
              <get_feeds_response status="200"/>
              <feed><type>NVT</type><version>202611180945</version></feed>
            </get_feeds></envelope>
            """;

        var fd = GsaGmpClient.NormalizeResponse(feeds);
        fd.Root!.Name.LocalName.Should().Be("get_feeds", "空壳 response 不能把父层的载荷剥走");
        fd.Root.Element("feed").Should().NotBeNull();
    }

    [Fact]
    public async Task GetVersion_IsAnsweredLocally_NotSentToServer()
    {
        // gsad 24.16 不认 get_version（必 400）；连不上服务器也必须能答版本
        // —— 否则"连上了但版本查询失败"会被误判成连接问题。
        using var client = new GsaGmpClient();

        var doc = await client.SendGmpAsync("<get_version/>", CancellationToken.None);

        doc.Root!.Name.LocalName.Should().Be("get_version_response");
        doc.Root.Attribute("status")!.Value.Should().Be("200");
    }
}
