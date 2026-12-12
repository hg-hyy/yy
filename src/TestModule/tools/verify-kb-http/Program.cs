using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Agent.Tools;

int pass = 0, fail = 0;
void Check(bool ok, string name, string? detail = null)
{
    if (ok) { pass++; Console.WriteLine($"PASS {name}"); }
    else { fail++; Console.WriteLine($"FAIL {name}{(detail is null ? "" : " | " + detail)}"); }
}

// ── 可选真机自检：KB_HTTP_LIVE=1 + KB_HTTP_BASE + (KB_HTTP_DELEGATION 或 KB_HTTP_API_KEY) ──
if (Environment.GetEnvironmentVariable("KB_HTTP_LIVE") == "1")
{
    var liveCaps = await KbHttpTools.kb_http_capabilities();
    Check(!liveCaps.StartsWith("[tool-error]"), "T0a live capabilities", liveCaps[..Math.Min(300, liveCaps.Length)]);

    var liveSearch = await KbHttpTools.kb_http_search("数采网关从接入到上报的主流程", 3);
    Check(!liveSearch.StartsWith("[tool-error]"), "T0b live search", liveSearch[..Math.Min(300, liveSearch.Length)]);
    var citation = liveSearch.Split("citation_id=").Skip(1).FirstOrDefault()?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
    if (citation.Length > 0)
    {
        var liveRead = await KbHttpTools.kb_http_read(citation);
        Check(!liveRead.StartsWith("[tool-error]") && liveRead.Contains("原文"), "T0c live read", liveRead[..Math.Min(200, liveRead.Length)]);
        var liveVerify = await KbHttpTools.kb_http_verify([citation], text: "这是一次直连自检，不含结论数字。");
        Check(!liveVerify.StartsWith("[tool-error]"), "T0d live verify", liveVerify[..Math.Min(200, liveVerify.Length)]);
    }
    else
    {
        Check(false, "T0c live read", "search 未返回 citation_id（可能知识库无相关数据）");
    }
}

// ── 本地假服务端：验证 envelope / header / 409 / 429 / 脱敏 ──
var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
int port = ((IPEndPoint)probe.LocalEndpoint).Port;
probe.Stop();

const string Token = "dgt_TEST_PLACEHOLDER_TOKEN";
// gate-ok: fake-credential —— 本地假服务端（127.0.0.1 随机端口）用的占位值，不是真实凭据；
// 它必须非空才能验证「Authorization 头被正确带上」，所以不能改成空串。
const string ApiKey = "agt_TEST_PLACEHOLDER_KEY"; // gate-ok: fake-credential
var seen = new ConcurrentBag<(string Path, string Delegation, string Auth, string Query)>();

var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
var server = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext ctx;
        try { ctx = await listener.GetContextAsync(); }
        catch { break; }

        var req = ctx.Request;
        seen.Add((req.Url!.AbsolutePath,
            req.Headers["X-Delegation"] ?? "",
            req.Headers["Authorization"] ?? "",
            req.Url.Query));

        string body;
        int status = 200;
        string? retryAfter = null;
        var path = req.Url.AbsolutePath;
        if (path.Contains("/ratelimit", StringComparison.OrdinalIgnoreCase))
        {
            status = 429;
            retryAfter = "2";
            body = "{\"code\":\"AGENT_RATE_LIMIT\",\"message\":\"超过速率\",\"data\":{\"cost\":1.9}}";
        }
        else if (path.Contains("/badtoken", StringComparison.OrdinalIgnoreCase))
        {
            status = 401;
            body = $"{{\"code\":\"AGENT_UNAUTHORIZED\",\"message\":\"bad token {Token}\",\"data\":null}}";
        }
        else if (path.EndsWith("/capabilities", StringComparison.Ordinal))
        {
            body = "{\"code\":0,\"message\":\"ok\",\"data\":{\"product_ids\":[7],\"scopes\":[\"kb:read\"],\"acting_as\":{\"name\":\"tester\"}}}";
        }
        else if (path.EndsWith("/search", StringComparison.Ordinal))
        {
            body = "{\"code\":0,\"message\":\"ok\",\"data\":{\"items\":[{\"citation_id\":\"kb:d1:r1:c1:h1\",\"title\":\"网关\",\"heading\":\"上报\",\"summary\":\"摘要内容\"}]}}";
        }
        else if (path.EndsWith("/read", StringComparison.Ordinal))
        {
            status = 409;
            body = "{\"code\":\"CITATION_STALE\",\"message\":\"引用已过期\",\"data\":{\"current_citation_id\":\"kb:d1:r2:c1:h2\"}}";
        }
        else if (path.EndsWith("/verify", StringComparison.Ordinal))
        {
            body = "{\"code\":0,\"message\":\"ok\",\"data\":{\"summary\":\"核对完成\",\"numbers\":[{\"raw\":\"950Mbps\",\"found\":false}]}}";
        }
        else
        {
            status = 404;
            body = "{\"code\":\"NOT_FOUND\",\"message\":\"unknown\",\"data\":null}";
        }

        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        if (retryAfter is not null) ctx.Response.Headers.Add("Retry-After", retryAfter);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }
});

Environment.SetEnvironmentVariable("KB_HTTP_BASE", $"http://127.0.0.1:{port}/api/v1/agent/kb");
Environment.SetEnvironmentVariable("KB_HTTP_DELEGATION", Token);
Environment.SetEnvironmentVariable("KB_HTTP_API_KEY", ApiKey);
Environment.SetEnvironmentVariable("KB_HTTP_TIMEOUT", "90");

var caps = await KbHttpTools.kb_http_capabilities();
Check(caps.Contains("product_ids") && !caps.StartsWith("[tool-error]"), "T1 capabilities 解析 data", caps);
Check(seen.Any(x => x.Delegation == Token && x.Auth == "Bearer " + ApiKey), "T2 两种凭据都只走 header");
Check(seen.All(x => !x.Query.Contains("dgt_") && !x.Query.Contains("agt_")), "T3 URL query 不含凭据");

var search = await KbHttpTools.kb_http_search("数采网关", 3);
Check(search.Contains("kb:d1:r1:c1:h1") && search.Contains("kb_http_read"), "T4 search 给引用串并指向 read", search);

var read = await KbHttpTools.kb_http_read("kb:d1:r1:c1:h1");
Check(read.Contains("kb:d1:r2:c1:h2") && read.Contains("引用已过期"), "T5 409 给 current_citation_id", read);

var verify = await KbHttpTools.kb_http_verify(["kb:d1:r1:c1:h1"], "吞吐 950Mbps");
Check(verify.Contains("无出处") && verify.Contains("950Mbps"), "T6 verify found=false 明示", verify);

Environment.SetEnvironmentVariable("KB_HTTP_BASE", $"http://127.0.0.1:{port}/api/v1/agent/kb/ratelimit");
var rate = await KbHttpTools.kb_http_capabilities();
Check(rate.Contains("等待 2 秒"), "T7 429 读响应头 Retry-After", rate);

Environment.SetEnvironmentVariable("KB_HTTP_BASE", $"http://127.0.0.1:{port}/api/v1/agent/kb/badtoken");
var bad = await KbHttpTools.kb_http_capabilities();
Check(!bad.Contains(Token) && bad.Contains("***"), "T8 错误文案脱敏", bad);

Environment.SetEnvironmentVariable("KB_HTTP_DELEGATION", "");
Environment.SetEnvironmentVariable("KB_HTTP_API_KEY", "");
var noCred = await KbHttpTools.kb_http_capabilities();
Check(noCred.Contains("NO_CREDENTIAL"), "T9 无凭据给可操作提示", noCred);

Environment.SetEnvironmentVariable("KB_HTTP_BASE", $"http://127.0.0.1:{port}/api/v1/agent/kb");
var builtin = AgentFactoryTools.GetBuiltinTools().Select(t => t.Name).ToHashSet();
Check(new[] { "kb_http_capabilities", "kb_http_search", "kb_http_read", "kb_http_verify" }.All(builtin.Contains), "T10 四工具已注册");
var root = Directory.GetCurrentDirectory();
while (!Directory.Exists(Path.Combine(root, "src")) && Directory.GetParent(root) is { } parent) root = parent.FullName;
var modeSrc = File.ReadAllText(Path.Combine(root, "src/ChatModule/ViewModels/ChatModeCatalog.cs"));
var panelSrc = File.ReadAllText(Path.Combine(root, "src/ChatModule/ViewModels/ChatPanelViewModel.cs"));
Check(modeSrc.Contains("\"kb_http_search\"") && modeSrc.Contains("DefaultToolsVersion = 17"), "T11 默认集含 kb_http_search 且版本已升");
Check(panelSrc.Contains("ReflectTools(typeof(KbHttpTools)"), "T12 面板反射已登记");
Check(ToolRoutingCatalog.Groups.ContainsKey(IntentLexicon.RouteKnowledgeBase)
      && ToolRoutingCatalog.Groups[IntentLexicon.RouteKnowledgeBase].Contains("kb_http_verify"), "T13 路由组含 kb_http_verify");

listener.Stop();
Console.WriteLine($"\n结果：{pass} 通过 / {fail} 失败");
return fail == 0 ? 0 : 1;
