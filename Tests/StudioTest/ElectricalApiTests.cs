// ─────────────────────────────────────────────────────────────────────────────
// ElectricalApiTests —— 「AI 助手 ↔ TestStudio 电气模块」本地 API 桥契约回归
//
// 背景（HANDOFF-2026-10-18-skill-bridge）：skill「electrical-schematic-gen」产出
// .elecproj 后缺一个进产品的接口。本轮实现：
//   · ElectricalAiBridge（单例：事件 + 弱引用宿主 + 导航兜底）
//   · ElectricalApiServer（HttpListener 127.0.0.1:5567：/electrical/* + Web 查看器静态服务）
//   · ElectricalDesignViewModel：ImportProjectJsonAsync（打开项目核心，API 共用）
//     + RunAiGenerate/Multisheet/SystemDiagram 三个生成核心（弹窗版与 API 版共用）
//
// 本测试用真实 VM（Moq 只 mock 构造依赖）+ 真实桥 + 真实 HTTP 服务器，
// 起在随机空闲端口上，从 HTTP 客户端全链路打进去。
// ─────────────────────────────────────────────────────────────────────────────

using System.Net;
using System.Text;
using System.Text.Json;
using Core.Interfaces;
using ElectricalModule.Services;
using ElectricalModule.ViewModels;
using FluentAssertions;
using Moq;
using Prism.Navigation.Regions;
using Xunit;

namespace StudioTest;

[Collection("ElectricalPersistence")]
public class ElectricalApiTests : IDisposable
{
    private readonly ElectricalAiBridge _bridge;
    private readonly ElectricalApiServer _server;
    private readonly string _baseUrl;
    private readonly HttpClient _http = new();
    private readonly List<ElectricalDesignViewModel> _vms = new();

    // 每个测试一个全新 VM（模拟一次导航到电气设计工作台）；桥是单例，Host 指向最新 VM
    private ElectricalDesignViewModel NewVm()
    {
        // 重置整个持久化目录（每项目独立文件夹模型：目录即工作区），保证 VM ctor 的播种逻辑确定
        var wsDir = ProjectWorkspaceService.WorkspaceDir;
        if (Directory.Exists(wsDir))
        {
            foreach (var f in Directory.GetFiles(wsDir)) File.Delete(f);
            foreach (var d in Directory.GetDirectories(wsDir)) Directory.Delete(d, recursive: true);
        }

        var vm = new ElectricalDesignViewModel(
            Mock.Of<IAgentFactory>(),
            Mock.Of<IDialogService>(),
            Mock.Of<IStorageService>(),
            Mock.Of<IStudioInterface>(),
            Mock.Of<IElectricalFileService>(),
            _bridge);
        _vms.Add(vm);
        return vm;
    }

    public ElectricalApiTests()
    {
        // 随机空闲端口，避免与真实产品或并行测试冲突
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        _baseUrl = $"http://127.0.0.1:{port}";
        // ensureTimeoutMs=800：测试环境无真区域导航，宿主已登记但画布永远不就绪 → 快速失败
        _bridge = new ElectricalAiBridge(
            Mock.Of<IRegionManager>(r => r.Regions == Mock.Of<IRegionCollection>()),
            ensureTimeoutMs: 800);
        _server = new ElectricalApiServer(_bridge, _baseUrl + "/");
        _server.Start();

        // Web 查看器静态资源：把仓库 src/TestStudio/wwwroot/Electrical 复制进测试输出目录
        EnsureWebRoot();
    }

    public void Dispose()
    {
        _server.Dispose();
        _http.Dispose();
        foreach (var vm in _vms) vm.DetachFromAiBridge();
    }

    // ---------- 工具 ----------

    // ★ D2：仓库根定位统一走 TestRepo（支持环境变量/多目录兜底）
    private static string RepoRoot() => TestRepo.Root();

    private static void EnsureWebRoot()
    {
        var dst = ElectricalApiServer.WebRoot;
        if (Directory.Exists(dst) && File.Exists(Path.Combine(dst, "viewer.html"))) return;
        var src = Path.Combine(RepoRoot(), "src", "TestStudio", "wwwroot", "Electrical");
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

    private static string DemoProjectPath() =>
        Path.Combine(RepoRoot(), "src", "ElectricalModule", "Resources", "DemoProjectReversing.elecproj");

    private async Task<JsonDocument> GetJsonAsync(string path)
    {
        var res = await _http.GetAsync(_baseUrl + path);
        var text = await res.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text);
    }

    private async Task<(HttpStatusCode Status, JsonDocument Doc)> PostJsonAsync(string path, object body)
    {
        var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var res = await _http.PostAsync(_baseUrl + path, content);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, JsonDocument.Parse(text));
    }

    // ---------- 状态 / 能力 ----------

    [Fact]
    public async Task T01_Status_ReturnsHostState()
    {
        var vm = NewVm();
        vm.StatusText = "测试状态";

        var doc = await GetJsonAsync("/electrical/status");
        var root = doc.RootElement;
        root.GetProperty("ok").GetBoolean().Should().BeTrue();
        root.GetProperty("module").GetString().Should().Be("Electrical");
        root.GetProperty("hostAttached").GetBoolean().Should().BeTrue();
        // 控制台/测试环境无 WebView2 → canvasReady=false（AI 生成前置守卫的依据）
        root.GetProperty("canvasReady").GetBoolean().Should().BeFalse();
        root.GetProperty("statusText").GetString().Should().Be("测试状态");
    }

    [Fact]
    public async Task T02_Capabilities_ListsEndpoints()
    {
        var doc = await GetJsonAsync("/electrical/capabilities");
        var root = doc.RootElement;
        root.GetProperty("ok").GetBoolean().Should().BeTrue();
        var eps = root.GetProperty("endpoints");
        eps.GetArrayLength().Should().BeGreaterThanOrEqualTo(5);
        root.GetProperty("generateModes").EnumerateArray()
            .Select(e => e.GetString()).Should().BeEquivalentTo(new[] { "single", "multisheet", "system" });
    }

    // ---------- 导入：三种形态 + 查重 + 坏数据 ----------

    [Fact]
    public async Task T03_Import_ByPath_FullProject_15Pages()
    {
        var vm = NewVm();
        var path = DemoProjectPath();
        File.Exists(path).Should().BeTrue("演示工程蓝本应在仓库内");

        var (status, doc) = await PostJsonAsync("/electrical/import", new { path });
        status.Should().Be(HttpStatusCode.OK);
        var root = doc.RootElement;
        root.GetProperty("ok").GetBoolean().Should().BeTrue();
        root.GetProperty("pages").GetInt32().Should().Be(15);
        root.GetProperty("project").GetString().Should().Be("电机正反转演示（内置）");

        // VM 侧：工作区含该工程（内置演示播种可能已存在同名 → 走换血/激活，都应有 15 页）+ 激活 + 标题同步
        var inWs = vm.WorkspaceProjects.Where(p => p.ProjectName == "电机正反转演示（内置）").ToList();
        inWs.Should().ContainSingle();
        inWs[0].Pages.Should().HaveCount(15);
        vm.ActiveProject!.ProjectName.Should().Be("电机正反转演示（内置）");
        vm.CurrentProjectTitle.Should().Be("电机正反转演示（内置）");

        // ★ API 导入语义：工程单独落盘成「每项目独立文件夹」（用户要在文件夹里找得到文件），
        //   且 ProjectFilePath 从临时路径改指到工作区（2026-10-18 用户诉求）
        var wsDir = ProjectWorkspaceService.WorkspaceDir;
        var projDir = Path.Combine(wsDir, "电机正反转演示（内置）");
        var persisted = Path.Combine(projDir, "电机正反转演示（内置）.elecproj");
        Directory.Exists(projDir).Should().BeTrue($"API 导入应建项目文件夹: {projDir}");
        File.Exists(persisted).Should().BeTrue($"API 导入应落盘工程文件: {persisted}");
        vm.ActiveProject!.ProjectFilePath.Should().Be(persisted);

        // 同名 .json 状态文件（isClosed/isExpanded/lastOpened）
        var stateFile = Path.Combine(projDir, "电机正反转演示（内置）.json");
        File.Exists(stateFile).Should().BeTrue($"应生成同名状态 json: {stateFile}");
        using var stateDoc = JsonDocument.Parse(File.ReadAllText(stateFile));
        stateDoc.RootElement.GetProperty("isClosed").GetBoolean().Should().BeFalse();
        stateDoc.RootElement.GetProperty("isExpanded").GetBoolean().Should().BeTrue();
        stateDoc.RootElement.GetProperty("lastOpened").GetString().Should().NotBeNullOrEmpty();

        // 根下不应再有共享的 workspace.json
        File.Exists(Path.Combine(wsDir, "workspace.json")).Should().BeFalse();
    }

    [Fact]
    public async Task T04_Import_SamePath_Refreshes_InPlace()
    {
        var vm = NewVm();
        var path = DemoProjectPath();

        var (s1, _) = await PostJsonAsync("/electrical/import", new { path });
        var countAfterFirst = vm.WorkspaceProjects.Count(p => p.ProjectName == "电机正反转演示（内置）");
        // 二次导入前先把页数改成 0，验证「同名换血」确实换了内容（而不是只激活旧的）
        vm.ActiveProject!.Pages.Clear();

        var (s2, d2) = await PostJsonAsync("/electrical/import", new { path });
        s1.Should().Be(HttpStatusCode.OK);
        s2.Should().Be(HttpStatusCode.OK);
        d2.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        // 不得重复添加（仍只有一个同名工程），且内容被刷新回 15 页
        vm.WorkspaceProjects.Count(p => p.ProjectName == "电机正反转演示（内置）")
            .Should().Be(countAfterFirst);
        vm.ActiveProject!.Pages.Should().HaveCount(15);
    }

    [Fact]
    public async Task T05_Import_InlineJson_SinglePage_ModeB()
    {
        var vm = NewVm();
        var single = JsonSerializer.Serialize(new
        {
            metadata = new { title = "API 内联单图" },
            graphData = new { cells = Array.Empty<object>() }
        });

        var (status, doc) = await PostJsonAsync("/electrical/import", new { json = single, name = "API 内联单图" });
        status.Should().Be(HttpStatusCode.OK);
        doc.RootElement.GetProperty("pages").GetInt32().Should().Be(1);

        var added = vm.WorkspaceProjects.Where(p => p.ProjectName == "API 内联单图").ToList();
        added.Should().ContainSingle();
        added[0].Pages.Should().ContainSingle();
        vm.ActiveProject!.ProjectName.Should().Be("API 内联单图");
    }

    [Fact]
    public async Task T06_Import_WorkspaceArray_MultiProject()
    {
        var vm = NewVm();
        var workspace = JsonSerializer.Serialize(new[]
        {
            new { ProjectName = "工程甲", Pages = new[] { new { Title = "p1", JsonContent = "{\"cells\":[]}" } } },
            new { ProjectName = "工程乙", Pages = new[] { new { Title = "p1", JsonContent = "{\"cells\":[]}" } } },
        });

        var (status, doc) = await PostJsonAsync("/electrical/import", new { json = workspace });
        status.Should().Be(HttpStatusCode.OK);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();

        vm.WorkspaceProjects.Select(p => p.ProjectName)
            .Should().Contain(new[] { "工程甲", "工程乙" });
        vm.ActiveProject!.ProjectName.Should().Be("工程甲");
    }

    [Fact]
    public async Task T07_Import_GarbageJson_Returns400()
    {
        NewVm();
        var (status, doc) = await PostJsonAsync("/electrical/import",
            new { json = "<html>这不是电气工程</html>", name = "垃圾文件" });
        status.Should().Be(HttpStatusCode.BadRequest);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("error").GetString().Should().Contain("解析失败");
    }

    [Fact]
    public async Task T08_Import_MissingBody_Returns400()
    {
        NewVm();
        var (status, _) = await PostJsonAsync("/electrical/import", new { });
        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task T09_Import_NonexistentPath_Returns400()
    {
        NewVm();
        var (status, doc) = await PostJsonAsync("/electrical/import",
            new { path = Path.Combine(Path.GetTempPath(), "definitely-not-exist-12345.elecproj") });
        status.Should().Be(HttpStatusCode.BadRequest);
        doc.RootElement.GetProperty("error").GetString().Should().Contain("文件不存在");
    }

    // ---------- AI 生成（画布未就绪 → 明确失败，证明桥的守卫生效） ----------

    [Fact]
    public async Task T10_Generate_CanvasNotReady_Returns400()
    {
        NewVm();   // 测试环境无 WebView2 → canvasReady=false
        var (status, doc) = await PostJsonAsync("/electrical/generate",
            new { prompt = "三相电机正反转控制，带自锁互锁和指示", mode = "single" });
        status.Should().Be(HttpStatusCode.BadRequest);
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("error").GetString().Should().Contain("画布");
    }

    [Fact]
    public async Task T11_Generate_MissingPrompt_Returns400()
    {
        NewVm();
        var (status, _) = await PostJsonAsync("/electrical/generate", new { mode = "single" });
        status.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---------- 内置演示 + 静态查看器 + 安全 ----------

    [Fact]
    public async Task T12_Demo_ReturnsEmbeddedProject()
    {
        var res = await _http.GetAsync(_baseUrl + "/electrical/demo", cancellationToken: TestContext.Current.CancellationToken);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await res.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(text);
        doc.RootElement.GetProperty("Pages").GetArrayLength().Should().Be(15);
    }

    [Fact]
    public async Task T13_Root_ServesViewerHtml()
    {
        var res = await _http.GetAsync(_baseUrl + "/", cancellationToken: TestContext.Current.CancellationToken);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        var text = await res.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken);
        text.Should().Contain("viewer.js");
        text.Should().Contain("js/1.graph.js");   // 完整前端栈
    }

    [Fact]
    public async Task T14_StaticJs_Css_Served()
    {
        var js = await _http.GetAsync(_baseUrl + "/js/viewer.js", cancellationToken: TestContext.Current.CancellationToken);
        js.StatusCode.Should().Be(HttpStatusCode.OK);
        (await js.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken)).Should().Contain("loadDiagram");

        var css = await _http.GetAsync(_baseUrl + "/css/viewer.css", cancellationToken: TestContext.Current.CancellationToken);
        css.StatusCode.Should().Be(HttpStatusCode.OK);

        var x6 = await _http.GetAsync(_baseUrl + "/x6.min.js", cancellationToken: TestContext.Current.CancellationToken);
        x6.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task T15_PathTraversal_Blocked()
    {
        foreach (var p in new[]
        {
            "/js/../../ElectricalModule.csproj",
            "/js/%2e%2e/%2e%2e/TestStudio.slnx",
            "/../TestStudio.slnx",
            "/css/..%2f..%2fappsettings.json",
        })
        {
            var res = await _http.GetAsync(_baseUrl + p, cancellationToken: TestContext.Current.CancellationToken);
            // 403 = HttpListener 自己拦的；404 = 我们的白名单/存在性拦的 —— 都算拒
            new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden }
                .Should().Contain(res.StatusCode, $"路径穿越应被拒: {p}");
        }
    }

    [Fact]
    public async Task T16_UnknownEndpoint_Returns404()
    {
        var doc = await GetJsonAsync("/electrical/no-such-thing");
        doc.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    // ---------- CORS 预检 ----------

    [Fact]
    public async Task T17_Options_Returns204_WithCors()
    {
        var req = new HttpRequestMessage(HttpMethod.Options, _baseUrl + "/electrical/import");
        var res = await _http.SendAsync(req, cancellationToken: TestContext.Current.CancellationToken);
        res.StatusCode.Should().Be(HttpStatusCode.NoContent);
        res.Headers.Should().Contain(h => h.Key == "Access-Control-Allow-Origin");
    }
}

// ── 电气持久化测试集合：这些类都操作同一个 ElectricalProjects 目录
//   （AppContext.BaseDirectory 固定），必须串行，否则布局类的"重置目录"会把
//   API 类正在用的工作区清掉（2026-10-18 实测 10 项并行失败）。 ──
[CollectionDefinition("ElectricalPersistence", DisableParallelization = true)]
public class ElectricalPersistenceCollection { }
