using Core.Services;
using Core.Interfaces;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;

namespace MindModule.Services;

/// <summary>
/// ★ MindFlow 模块本地 API 服务器（单例，随 Mind 模块初始化自动启动）。
///
/// 让「AI 助手 / 外部脚本 / Web 看图壳」直接对接 TestStudio 的 MindFlow 工作台：
///
///   GET  /mindflow/status        产品/画布状态（标题、模式、节点数；轮询 AI 生成进度）
///   GET  /mindflow/capabilities  端点清单 + 生成模式（助手探测用）
///   POST /mindflow/import        {path} 或 {json,title} —— 落盘到 MindMaps 目录并在画布打开
///   POST /mindflow/generate      {prompt,mode} —— 驱动产品内 AI 生成（mind / flow）
///   GET  / 及其静态资源           MindFlow 只读看图壳（viewer.html → index.html?view=1）
///
/// 只监听 127.0.0.1（回环，不暴露局域网）。端口 5568（电气 5567、TestModule mock 5566 之后）。
/// 静态根与 MindFlowView 的虚拟主机映射同源（wwwroot/MindFlow），所以浏览器里看到的画布
/// 与产品内是同一份前端，连线条 / 字体 / 布局零漂移。
/// </summary>
public sealed class MindFlowApiServer : IDisposable
{
    /// <summary>请求体上限（含内嵌 SVG / 富文本的大脑图约 2MB，留足余量）。</summary>
    private const long MaxBodyBytes = 64 * 1024 * 1024;

    private const string JsonCt = "application/json; charset=utf-8";

    private readonly IMindFlowHostBridge _bridge;
    private readonly ILogService _log;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private bool _started;

    public string Url { get; }

    /// <summary>前端静态根目录（与 MindFlowView 的虚拟主机映射同源）。</summary>
    public static string WebRoot =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot", "MindFlow");

    public MindFlowApiServer(IMindFlowHostBridge bridge, ILogService log,
        string url = "http://127.0.0.1:5568/")
    {
        _bridge = bridge;
        _log = log;
        Url = url;
        _listener = new HttpListener { Prefixes = { url } };
    }

    public void Start()
    {
        if (_started) return;
        _listener.Start();
        _started = true;
        _ = Task.Run(() => ListenLoop(_cts.Token));
        _log.AddLog("MindFlowApiServer",
            $"MindFlow 本地 API 已启动: {Url}（/mindflow/* API + / 看图壳）", "success");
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
        string contentType = JsonCt;
        try
        {
            var path = request.Url?.AbsolutePath ?? "/";
            var method = request.HttpMethod.ToUpperInvariant();
            var route = path.TrimEnd('/').ToLowerInvariant();
            (status, buffer, contentType) = route switch
            {
                "" or "/" or "/viewer" or "/viewer.html" => ServeStatic("viewer.html"),
                "/index.html" or "/app" => ServeStatic("index.html"),
                "/mindflow/status" when method == "GET" => Json(200, BuildStatus()),
                "/mindflow/capabilities" when method == "GET" => Json(200, BuildCapabilities()),
                "/mindflow/import" when method == "POST" => await HandleImportAsync(request).ConfigureAwait(false),
                "/mindflow/generate" when method == "POST" => await HandleGenerateAsync(request).ConfigureAwait(false),
                _ when IsStaticAsset(route) => ServeStatic(route),
                _ => Json(404, new { ok = false, error = $"未知端点: {method} {path}" })
            };
        }
        catch (Exception ex)
        {
            status = 500;
            buffer = JsonBytes(new { ok = false, error = ex.Message });
            try { _log.AddLog("MindFlowApiServer", $"请求处理异常: {ex}", "error"); } catch { }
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
        module = "MindFlow",
        api = Url,
        hostAttached = _bridge.IsHostAttached,
        canvasReady = _bridge.IsCanvasReady,
        currentTitle = _bridge.CurrentTitle,
        mode = _bridge.CurrentMode,
        nodes = _bridge.NodeCount,
        statusText = _bridge.HostStatusText,
        lastGenerate = _bridge.LastGenerateMessage,
        storedDocuments = _bridge.StoredDocumentNames
    };

    private static object BuildCapabilities() => new
    {
        ok = true,
        endpoints = new object[]
        {
            new { method = "GET",  path = "/mindflow/status",       desc = "产品/画布状态（轮询 AI 生成进度）" },
            new { method = "GET",  path = "/mindflow/capabilities", desc = "端点清单" },
            new { method = "POST", path = "/mindflow/import",       desc = "导入 .mindflow.json：body {path} 或 {json,title}" },
            new { method = "POST", path = "/mindflow/generate",     desc = "驱动产品内 AI 生成：body {prompt,mode}" },
            new { method = "GET",  path = "/",                      desc = "只读看图壳（手动导入 / 拖放 .mindflow.json）" },
            new { method = "GET",  path = "/?url=<链接>",           desc = "看图壳直接加载远端 .mindflow.json（仅 http）" }
        },
        generateModes = new[] { "mind", "flow" },
        importShape = "文档须为 {cells:[...], mfDoc:{...}}；同 mfDoc.id 重复导入即换血",
        skillHint = "skill「mindflow-diagram」离线产出 .mindflow.json，再经 /mindflow/import 导入本产品编辑"
    };

    private async Task<(int, byte[], string)> HandleImportAsync(HttpListenerRequest request)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        if (body.Error is not null) return (400, JsonBytes(new { ok = false, error = body.Error }), JsonCt);

        string? json = null;
        string title = $"AI导入图表_{DateTime.Now:HHmmss}";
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
            // title 与 name 同义：看图壳用 title（文档标题），脚本习惯 name（文件名）
            string? named = null;
            if (root.TryGetProperty("title", out var te) && te.ValueKind == JsonValueKind.String)
                named = te.GetString();
            if (string.IsNullOrWhiteSpace(named) &&
                root.TryGetProperty("name", out var ne) && ne.ValueKind == JsonValueKind.String)
                named = ne.GetString();
            if (!string.IsNullOrWhiteSpace(named)) title = named!;
        }

        // path 形态：读文件内容（json 未内联时）
        if (json is null && !string.IsNullOrWhiteSpace(sourcePath))
        {
            string full;
            try { full = Path.GetFullPath(sourcePath); }
            catch { return (400, JsonBytes(new { ok = false, error = $"路径不合法: {sourcePath}" }), JsonCt); }
            if (!File.Exists(full))
                return (400, JsonBytes(new { ok = false, error = $"文件不存在: {full}" }), JsonCt);
            json = await File.ReadAllTextAsync(full).ConfigureAwait(false);
            if (title.StartsWith("AI导入图表_", StringComparison.Ordinal))
                title = StripMindFlow(Path.GetFileName(full));
        }

        if (string.IsNullOrWhiteSpace(json))
            return (400, JsonBytes(new { ok = false, error = "缺少导入内容：body 须含 {path} 或 {json,title}" }), JsonCt);

        var result = await _bridge.RequestImportAsync(json, title).ConfigureAwait(false);
        return result.Ok
            ? (200, JsonBytes(new
            {
                ok = true,
                title = result.Title,
                cells = result.CellCount,
                path = result.Path,
                rendered = result.Rendered,
                message = result.Message
            }), JsonCt)
            : (400, JsonBytes(new { ok = false, error = result.Message }), JsonCt);
    }

    private async Task<(int, byte[], string)> HandleGenerateAsync(HttpListenerRequest request)
    {
        var body = await ReadBodyAsync(request).ConfigureAwait(false);
        if (body.Error is not null) return (400, JsonBytes(new { ok = false, error = body.Error }), JsonCt);

        string prompt = "";
        string mode = "mind";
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
            return (400, JsonBytes(new { ok = false, error = "缺少 prompt（自然语言需求）" }), JsonCt);

        // mode 归一：思维导图默认；flowchart/流程图 归 flow
        mode = mode.ToLowerInvariant() switch
        {
            "flow" or "flowchart" or "mermaid" => "flow",
            "mind" or "mindmap" or "markdown" => "mind",
            _ => "mind"
        };

        var result = await _bridge.RequestGenerateAsync(prompt, mode).ConfigureAwait(false);
        return result.Ok
            ? (200, JsonBytes(new { ok = true, accepted = true, mode, message = result.Message }), JsonCt)
            : (400, JsonBytes(new { ok = false, error = result.Message }), JsonCt);
    }

    // ================= 静态文件（看图壳） =================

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

    /// <summary>
    /// 白名单式静态资源：只放行 MindFlow 前端必需的文件，杜绝目录穿越。
    /// ★ route 取自 AbsolutePath，已剥掉 <c>?v=NN</c> 缓存版本号 —— 这里必须按纯路径判断。
    /// </summary>
    private static bool IsStaticAsset(string route)
    {
        var p = route.TrimStart('/');
        if (p.Contains("..")) return false;
        if (p is "index.html" or "viewer.html" or "x6.min.js" or "dagre.min.js" or "favicon.ico") return true;
        if (p.StartsWith("js/") || p.StartsWith("css/")) return true;
        return false;
    }

    private static (int, byte[], string) ServeStatic(string route)
    {
        var rel = route.TrimStart('/');
        if (string.IsNullOrEmpty(rel)) rel = "viewer.html";
        var full = Path.GetFullPath(Path.Combine(WebRoot, rel));
        var root = Path.GetFullPath(WebRoot);
        // 双重防穿越：解析后必须仍在 WebRoot 内
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            return (404, JsonBytes(new { ok = false, error = $"资源不存在: {rel}" }), JsonCt);

        var ext = Path.GetExtension(full);
        var ct = MimeMap.TryGetValue(ext, out var m) ? m : "application/octet-stream";
        return (200, File.ReadAllBytes(full), ct);
    }

    // ================= 基础设施 =================

    private static byte[] JsonBytes(object payload) =>
        JsonSerializer.SerializeToUtf8Bytes(payload);

    /// <summary>复合扩展名 <c>x.mindflow.json</c> → <c>x</c>（只剥 .json 会留下 "x.mindflow"，与产品内「打开」一致）。</summary>
    private static string StripMindFlow(string fileName)
    {
        if (fileName.EndsWith(".mindflow.json", StringComparison.OrdinalIgnoreCase))
            return fileName[..^".mindflow.json".Length];
        return System.IO.Path.GetFileNameWithoutExtension(fileName);
    }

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
