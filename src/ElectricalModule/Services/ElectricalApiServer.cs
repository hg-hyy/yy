using Shared.Services;
using Core.Services;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ElectricalModule.Services;

/// <summary>
/// ★ 电气模块本地 API 服务器（单例，随 Electrical 模块初始化自动启动）。
///
/// 让「AI 助手 / 外部脚本 / Web 查看器」能直接对接 TestStudio 电气模块：
///
///   GET  /electrical/status        产品/画布/工程状态（含 VM StatusText，可轮询 AI 生成进度）
///   GET  /electrical/capabilities  端点清单 + 生成模式（助手探测用）
///   GET  /electrical/demo          内置演示工程（电机正反转 .elecproj 原文）
///   POST /electrical/import        {path} 或 {json,name} —— 把 .elecproj 导入产品工作区
///   POST /electrical/generate      {prompt,mode} —— 驱动产品内 AI 生成管线（免弹窗）
///   GET  / 及其静态资源             Web 原理图查看器（wwwroot/Electrical/viewer.html）
///
/// 只监听 127.0.0.1（回环，不暴露局域网）。默认端口 5567（与 TestModule mock 服务 5566 错开）。
/// </summary>
public sealed class ElectricalApiServer : IDisposable
{
    /// <summary>请求体上限（15 页 .elecproj 约 1MB，留足余量）。</summary>
    private const long MaxBodyBytes = 64 * 1024 * 1024;

    private const string DemoResourceName = "ElectricalModule.Resources.DemoProjectReversing.elecproj";

    private readonly IElectricalAiBridge _bridge;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private bool _started;

    public string Url { get; }

    /// <summary>前端静态根目录（与 ElectricalDesignView 的虚拟主机映射同源）。</summary>
    public static string WebRoot =>
        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot", "Electrical");

    public ElectricalApiServer(IElectricalAiBridge bridge, string url = "http://127.0.0.1:5567/")
    {
        _bridge = bridge;
        Url = url;
        _listener = new HttpListener { Prefixes = { url } };
    }

    public void Start()
    {
        if (_started) return;
        _listener.Start();
        _started = true;
        _ = Task.Run(() => ListenLoop(_cts.Token));
        LogService.Instance.AddLog("ElectricalApiServer",
            $"电气模块本地 API 已启动: {Url}（/electrical/* API + / Web 查看器）", "success");
    }

    public void Stop()
    {
        if (!_started) return;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _started = false;
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }

    // ================= 监听循环 =================

    private async Task ListenLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }   // Stop() 后 GetContextAsync 抛 ObjectDisposedException
            _ = Task.Run(() => HandleRequest(context), token);
        }
    }

    private async void HandleRequest(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.Add("Access-Control-Allow-Origin", "*");
        response.Headers.Add("Access-Control-Allow-Methods", "GET,POST,OPTIONS");
        response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");

        if (request.HttpMethod == "OPTIONS")
        {
            response.StatusCode = 204;
            response.Close();
            return;
        }

        int status;
        byte[] buffer;
        string contentType = "application/json; charset=utf-8";
        try
        {
            var path = request.Url?.AbsolutePath ?? "/";
            var method = request.HttpMethod.ToUpperInvariant();
            var route = path.TrimEnd('/').ToLowerInvariant();
            (status, buffer, contentType) = route switch
            {
                "" or "/" => ServeStatic("viewer.html"),
                "/viewer" => ServeStatic("viewer.html"),
                "/viewer.html" => ServeStatic("viewer.html"),
                "/electrical/status" when method == "GET" => Json(200, BuildStatus()),
                "/electrical/capabilities" when method == "GET" => Json(200, BuildCapabilities()),
                "/electrical/demo" when method == "GET" => await ServeDemoAsync().ConfigureAwait(false),
                "/electrical/import" when method == "POST" => await HandleImportAsync(request).ConfigureAwait(false),
                "/electrical/generate" when method == "POST" => await HandleGenerateAsync(request).ConfigureAwait(false),
                _ when IsStaticAsset(route) => ServeStatic(route),
                _ => Json(404, new { ok = false, error = $"未知端点: {method} {path}" })
            };
        }
        catch (Exception ex)
        {
            status = 500;
            buffer = JsonBytes(new { ok = false, error = ex.Message });
            LogService.Instance.AddLog("ElectricalApiServer", $"请求处理异常: {ex}", "error");
        }

        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = buffer.Length;
        try
        {
            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
        }
        catch { /* 客户端提前断开 */ }
        finally { response.Close(); }
    }

    // ================= API 端点 =================

    private object BuildStatus() => new
    {
        ok = true,
        product = "TestStudio",
        module = "Electrical",
        api = Url,
        hostAttached = _bridge.IsHostAttached,
        canvasReady = _bridge.IsCanvasReady,
        currentProject = _bridge.CurrentProjectName,
        openTabs = _bridge.OpenTabCount,
        statusText = _bridge.HostStatusText,
        lastGenerate = _bridge.LastGenerateMessage,
        workspaceProjects = _bridge.WorkspaceProjectNames
    };

    private static object BuildCapabilities() => new
    {
        ok = true,
        endpoints = new object[]
        {
            new { method = "GET",  path = "/electrical/status",       desc = "产品/画布/工程状态（轮询 AI 生成进度）" },
            new { method = "GET",  path = "/electrical/capabilities", desc = "端点清单" },
            new { method = "GET",  path = "/electrical/demo",         desc = "内置演示工程（电机正反转 .elecproj）" },
            new { method = "POST", path = "/electrical/import",       desc = "导入 .elecproj：body {path} 或 {json,name}" },
            new { method = "POST", path = "/electrical/generate",     desc = "驱动产品内 AI 生成：body {prompt,mode}" },
            new { method = "GET",  path = "/",                        desc = "Web 原理图查看器（手动导入 .elecproj）" }
        },
        generateModes = new[] { "single", "multisheet", "system" },
        skillHint = "WorkBuddy skill「electrical-schematic-gen」可离线产出 .elecproj，再经 /electrical/import 导入本产品"
    };

    private static async Task<(int, byte[], string)> ServeDemoAsync()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(DemoResourceName);
        if (stream == null)
            return (404, JsonBytes(new { ok = false, error = "内置演示资源缺失" }), "application/json; charset=utf-8");
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms).ConfigureAwait(false);
        return (200, ms.ToArray(), "application/json; charset=utf-8");
    }

    private async Task<(int, byte[], string)> HandleImportAsync(HttpListenerRequest request)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        if (body.Error is not null) return (400, JsonBytes(new { ok = false, error = body.Error }), JsonCt);

        string? json = null;
        string name = $"AI导入工程_{DateTime.Now:HHmmss}";
        string? sourcePath = null;

        if (!string.IsNullOrWhiteSpace(body.Text))
        {
            using var doc = JsonDocument.Parse(body.Text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (400, JsonBytes(new { ok = false, error = "请求体必须是 JSON 对象" }), JsonCt);

            if (root.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
                sourcePath = pathEl.GetString();
            if (root.TryGetProperty("json", out var jsonEl) && jsonEl.ValueKind == JsonValueKind.String)
                json = jsonEl.GetString();
            if (root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(nameEl.GetString()))
                name = nameEl.GetString()!;
        }

        // path 形态：读文件内容（json 未内联时）
        if (json is null && !string.IsNullOrWhiteSpace(sourcePath))
        {
            string full;
            try { full = System.IO.Path.GetFullPath(sourcePath); }
            catch { return (400, JsonBytes(new { ok = false, error = $"路径不合法: {sourcePath}" }), JsonCt); }
            if (!File.Exists(full))
                return (400, JsonBytes(new { ok = false, error = $"文件不存在: {full}" }), JsonCt);
            json = await File.ReadAllTextAsync(full).ConfigureAwait(false);
            if (name.StartsWith("AI导入工程_", StringComparison.Ordinal))
                name = System.IO.Path.GetFileNameWithoutExtension(full);
        }

        if (string.IsNullOrWhiteSpace(json))
            return (400, JsonBytes(new { ok = false, error = "缺少导入内容：body 须含 {path} 或 {json,name}" }), JsonCt);

        var result = await _bridge.RequestImportAsync(json, name, sourcePath).ConfigureAwait(false);
        return result.Ok
            ? (200, JsonBytes(new { ok = true, project = result.ProjectName, pages = result.PageCount, message = result.Message }), JsonCt)
            : (400, JsonBytes(new { ok = false, error = result.Message }), JsonCt);
    }

    private async Task<(int, byte[], string)> HandleGenerateAsync(HttpListenerRequest request)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        if (body.Error is not null) return (400, JsonBytes(new { ok = false, error = body.Error }), JsonCt);

        string prompt = "";
        string mode = "single";
        if (!string.IsNullOrWhiteSpace(body.Text))
        {
            using var doc = JsonDocument.Parse(body.Text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (400, JsonBytes(new { ok = false, error = "请求体必须是 JSON 对象" }), JsonCt);

            if (root.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String)
                prompt = p.GetString() ?? "";
            if (root.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(m.GetString()))
                mode = m.GetString()!;
        }

        if (string.IsNullOrWhiteSpace(prompt))
            return (400, JsonBytes(new { ok = false, error = "缺少 prompt（自然语言设计需求）" }), JsonCt);

        mode = mode.ToLowerInvariant() switch
        {
            "multisheet" or "multi" or "batch" => "multisheet",
            "system" or "cable" => "system",
            _ => "single"
        };

        var result = await _bridge.RequestGenerateAsync(prompt, mode).ConfigureAwait(false);
        return result.Ok
            ? (200, JsonBytes(new { ok = true, accepted = true, mode, message = result.Message }), JsonCt)
            : (400, JsonBytes(new { ok = false, error = result.Message }), JsonCt);
    }

    // ================= 静态文件（Web 查看器） =================

    private const string JsonCt = "application/json; charset=utf-8";

    private static readonly Dictionary<string, string> MimeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".png"] = "image/png",
        [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon",
    };

    /// <summary>白名单式静态资源：只放行查看器必需的前端文件，杜绝目录穿越。</summary>
    private static bool IsStaticAsset(string route)
    {
        var p = route.TrimStart('/');
        if (p.Contains("..")) return false;
        if (p is "x6.min.js" or "dagre.min.js" or "favicon.ico") return true;
        if (p.StartsWith("js/") || p.StartsWith("css/")) return true;
        return false;
    }

    private static (int, byte[], string) ServeStatic(string route)
    {
        var rel = route.TrimStart('/');
        if (string.IsNullOrEmpty(rel)) rel = "viewer.html";
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(WebRoot, rel));
        var root = System.IO.Path.GetFullPath(WebRoot);
        // 双重防穿越：解析后必须仍在 WebRoot 内
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            return (404, JsonBytes(new { ok = false, error = $"资源不存在: {rel}" }), JsonCt);

        var ext = System.IO.Path.GetExtension(full);
        var ct = MimeMap.TryGetValue(ext, out var m) ? m : "application/octet-stream";
        return (200, File.ReadAllBytes(full), ct);
    }

    // ================= 基础设施 =================

    private static byte[] JsonBytes(object payload) =>
        JsonSerializer.SerializeToUtf8Bytes(payload);

    private static (int, byte[], string) Json(int status, object payload) =>
        (status, JsonBytes(payload), JsonCt);

    private static async Task<(string? Text, string? Error)> ReadBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaxBodyBytes)
            return (null, $"请求体超过上限 {MaxBodyBytes / 1024 / 1024}MB");
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        long total = 0;
        int read;
        while ((read = await request.InputStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxBodyBytes) return (null, $"请求体超过上限 {MaxBodyBytes / 1024 / 1024}MB");
            ms.Write(buffer, 0, read);
        }
        var text = Encoding.UTF8.GetString(ms.ToArray()).Trim();
        return (string.IsNullOrEmpty(text) ? null : text, null);
    }
}
