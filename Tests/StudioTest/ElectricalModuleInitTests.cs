// ─────────────────────────────────────────────────────────────────────────────
// ElectricalModuleInitTests —— 模块初始化契约：真跑 Electrical.RegisterTypes +
// OnInitialized，断言本地 API 服务器随之启动、Web 查看器随之可访问。
//
// 为什么值得单测：产品里模块初始化挂在「启动页选完产品」之后（Prism 时序），
// 沙箱里没法点对话框；本测试把模块装配整段搬进 xUnit，堵住
// 「 Electrical.cs 注册/启动写错 → 用户机器上 5567 没反应」这类回归。
// ─────────────────────────────────────────────────────────────────────────────

using System.Net;
using System.Text;
using Core.Interfaces;
using ElectricalModule.Services;
using FluentAssertions;
using Moq;
using Prism.DryIoc;
using Prism.Events;
using Prism.Navigation.Regions;
using Xunit;

namespace StudioTest;

public class ElectricalModuleInitTests : IDisposable
{
    private ElectricalApiServer? _server;

    /// <summary>与 ElectricalApiTests 共用：把仓库 wwwroot/Electrical 复制进测试输出目录。</summary>
    private static void EnsureWebRoot()
    {
        var dst = ElectricalApiServer.WebRoot;
        if (Directory.Exists(dst) && File.Exists(Path.Combine(dst, "viewer.html"))) return;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? root = null;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TestStudio.slnx"))) { root = dir.FullName; break; }
            dir = dir.Parent;
        }
        root.Should().NotBeNull("测试必须跑在仓库内");
        var src = Path.Combine(root!, "src", "TestStudio", "wwwroot", "Electrical");
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (var sub in new[] { "js", "css" })
        {
            var sd = Path.Combine(src, sub);
            if (!Directory.Exists(sd)) continue;
            Directory.CreateDirectory(Path.Combine(dst, sub));
            foreach (var f in Directory.GetFiles(sd))
                File.Copy(f, Path.Combine(dst, sub, Path.GetFileName(f)), overwrite: true);
        }
    }

    [Fact]
    public async Task Module_Init_StartsApiServer_AndServesViewerAsync()
    {
        EnsureWebRoot();

        // 随机端口（避免与真实产品/并行测试抢 5567）
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var url = $"http://127.0.0.1:{port}/";

        // ── 真 Prism 装配（与生产同一个 Electrical 模块类） ─────────────────
        var containerExt = new DryIocContainerExtension();
        containerExt.RegisterInstance(Mock.Of<IRegionManager>());
        containerExt.RegisterInstance(Mock.Of<IEventAggregator>());

        var module = new global::ElectricalModule.Electrical();
        module.RegisterTypes(containerExt);

        // 后注册者胜出（DryIoc 规则）：用自定义端口 + 短就绪超时注入桥与服务器实例，
        // OnInitialized 里 Resolve<ElectricalApiServer>() 拿到的就是它们
        var bridge = new ElectricalAiBridge(Mock.Of<IRegionManager>(), ensureTimeoutMs: 600);
        _server = new ElectricalApiServer(bridge, url);
        containerExt.RegisterInstance(_server);

        // 触发模块初始化（内部 Resolve<ElectricalApiServer>().Start() + try/catch 容错）
        module.OnInitialized(containerExt);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        // ① API 真的在听
        var statusRes = await http.GetAsync(url + "electrical/status", cancellationToken: TestContext.Current.CancellationToken);
        statusRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var statusJson = System.Text.Json.JsonDocument.Parse(await statusRes.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken)).RootElement;
        statusJson.GetProperty("module").GetString().Should().Be("Electrical");
        statusJson.GetProperty("api").GetString().Should().Be(url);

        // ② Web 查看器静态服务（根路径 + 前端栈）
        var rootRes = await http.GetAsync(url, cancellationToken: TestContext.Current.CancellationToken);
        rootRes.StatusCode.Should().Be(HttpStatusCode.OK);
        rootRes.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        var html = await rootRes.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken);
        html.Should().Contain("viewer.js");
        html.Should().Contain("js/1.graph.js");

        var jsRes = await http.GetAsync(url + "js/viewer.js", cancellationToken: TestContext.Current.CancellationToken);
        jsRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // ③ 未挂宿主时 status 明确报「工作台未打开」（而不是崩）
        statusJson.GetProperty("hostAttached").GetBoolean().Should().BeFalse();
        statusJson.GetProperty("statusText").GetString().Should().Contain("未打开");

        // ④ 导入被拒时给出人话（宿主未就绪 → 不会静默成功）
        var importRes = await http.PostAsync(url + "electrical/import",
            new StringContent("{\"path\":\"nowhere.elecproj\"}", Encoding.UTF8, "application/json"), cancellationToken: TestContext.Current.CancellationToken);
        importRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    public void Dispose()
    {
        _server?.Dispose();
    }
}
