using Core.Interfaces;
using Core.Services;
using Shared.Services.Canvas;
using System.IO;
using System.Text.Json;
using System.Windows;
using MindModule.Models;
using MindModule.Services;

namespace MindModule.ViewModels;

/// <summary>
/// MindFlow 工作台（X6/WebView2 版）ViewModel：
/// · 宿主桥 —— 接收前端消息（保存/打开/AI 请求），下发文档与 AI 结果；
/// · 订阅 <see cref="ITestMindService.DocumentOpened"/>，把既有 AI 生成链路产出的脑图
///   （Markdown 大纲）转发给前端渲染 —— 复用全部旧入口（生成面板 / Agent 工具 / 工作台按钮）；
/// · MindFlow 自己的文档以 <c>&lt;id&gt;.mindflow.json</c> 存进 MindMaps 目录。
/// · 向 <see cref="IMindFlowHostBridge"/> 登记为宿主：本地 API（127.0.0.1:5568/mindflow/*）
///   据此读画布状态、导入文档、驱动 AI 生成。
/// </summary>
public class MindFlowViewModel : BindableBase
{
    private readonly ILogService _log;
    private readonly ITestMindService _testMind;
    private readonly IMindFlowHostBridge _hostBridge;

    // ★ 接缝（2026-11-13）：与电气画布共用同一份 Shared.Services.Canvas.ICanvasHost。
    //   本 VM 只认识契约，不认识 WebView2 控件 —— 换宿主 / 做无 WPF 测试都不必动这里。
    private ICanvasHost? _canvas;
    private bool _webReady;
    private (string Markdown, string Title)? _pendingMindMarkdown;
    private MindFlowFilePayload? _pendingMindFlow;

    // ══════════════ 画布快照（前端 canvasStatus 回传，本地 API /mindflow/status 读） ══════════════

    /// <summary>画布是否就绪 —— 下发文档与 AI 落图的前置条件。</summary>
    /// <remarks>
    /// ★ 只读宿主的普通字段（<see cref="ICanvasHost.IsReady"/>），不得触碰 DispatcherObject：
    ///   本地 API（/mindflow/status）从 HTTP 线程读本属性，碰 CoreWebView2 会抛跨线程异常。
    /// </remarks>
    public bool IsCanvasReady => _webReady && _canvas?.IsReady == true;

    public string? CanvasTitle { get; private set; }

    /// <summary>画布当前模式：mind / flow；未收到回传时为空串。</summary>
    public string CanvasMode { get; private set; } = "";

    public int CanvasNodeCount { get; private set; }

    /// <summary>已收到的 loadAck 次数：本地 API 据此判断「这一次导入真的渲染完了」。</summary>
    public int LoadAckCounter { get; private set; }

    // 下发回执 / 重发：loadDoc 消息可能在页面重载竞态中丢失（首次双击空白，
    // 第二次才正常）—— 前端渲染成功后回 loadAck，超时未回执则自动重发。
    private System.Windows.Threading.DispatcherTimer? _retryTimer;
    private MindFlowFilePayload? _retryPayload;
    private int _retryLeft;
    private bool _ackSeen;

    private string _statusText = "就绪";
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public MindFlowViewModel(
        ILogService log,
        ITestMindService testMind,
        IMindFlowHostBridge hostBridge)
    {
        _log = log;
        _testMind = testMind;
        _hostBridge = hostBridge;

        // 既有 AI 生成链路（生成面板 / Agent 工具）产出 MindDocument 后会触发此事件，
        // 在这里转成 Markdown 大纲交给 X6 前端渲染。
        _testMind.DocumentOpened += OnDocumentOpened;

        // 资源管理器双击 .mindflow.json / .md → MindModule 导航到本工作台后经此通道加载
        _testMind.MindFlowFileRequested += OnMindFlowFileRequested;

        // ★ 本地 API（http://127.0.0.1:5568/mindflow/*）的宿主登记：桥只持本 VM 的弱引用，
        //   所以不需要像电气桥那样在视图 Unloaded 时退订（桥也不暴露事件，无强引用回流）。
        _hostBridge.Attach(this);
    }

    // ══════════════ 画布宿主绑定 ══════════════
    /// <summary>
    /// 挂载画布宿主（由视图这个组合根在引导前调用）。
    /// ★ 必须先于 <see cref="ICanvasHost.InitializeAsync"/>：导航完成时事件必须已经就绪，
    ///   否则会错过 webReady 时机（首次双击空白、第二次才正常的另一半根因）。
    /// </summary>
    public void SetCanvasHost(ICanvasHost canvas)
    {
        _canvas = canvas;
        _canvas.MessageReceived -= OnCanvasMessageReceived;
        _canvas.MessageReceived += OnCanvasMessageReceived;
    }

    // ══════════════ 旧脑图文档 → 前端 ══════════════
    private void OnDocumentOpened(object? sender, MindDocument doc)
    {
        if (doc?.Root == null) return;
        try
        {
            var markdown = MindMarkdownIO.SerializeOutline(doc);
            if (string.IsNullOrWhiteSpace(markdown)) return;

            var payload = (Markdown: markdown, Title: doc.Title);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;

            dispatcher.Invoke(() =>
            {
                if (_webReady && _canvas != null)
                    SendMindMarkdown(payload.Markdown, payload.Title);
                else
                    _pendingMindMarkdown = payload;   // 页面尚未加载完，先挂起
            });
        }
        catch (Exception ex)
        {
            _log.AddLog("MindFlow", $"转发脑图文档失败: {ex.Message}", "warning");
        }
    }

    private void SendMindMarkdown(string markdown, string title)
    {
        SendToJs("aiMindMapMarkdown", new { markdown, title });
    }

    /// <summary>
    /// 画布就绪时把「当前文档」补发一次。
    /// 覆盖两种时序缺口：① 视图在 DocumentOpened 之后才创建（事件已错过）；
    /// ② 本工作台是被 RequestNavigate 首次建出来的，此前没有任何订阅者。
    /// 只在下发通道空闲时调用，不会覆盖挂起中的 Markdown / MindFlow 文档。
    /// </summary>
    private void PushCurrentDocument()
    {
        var doc = _testMind.Current;
        if (doc?.Root == null) return;

        try
        {
            var markdown = MindMarkdownIO.SerializeOutline(doc);
            if (string.IsNullOrWhiteSpace(markdown)) return;

            _log.AddLog("MindFlow", $"画布就绪，补发当前脑图: {doc.Title}", "info");
            SendMindMarkdown(markdown, doc.Title);
        }
        catch (Exception ex)
        {
            _log.AddLog("MindFlow", $"补发当前脑图失败: {ex.Message}", "warning");
        }
    }

    // ══════════════ 资源管理器双击 MindFlow 文件 ══════════════
    private void OnMindFlowFileRequested(object? sender, MindFlowFilePayload payload)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.Invoke(() =>
        {
            if (_webReady && _canvas != null)
            {
                _log.AddLog("MindFlow", $"下发 MindFlow 文档到画布: {payload.Title} ({(payload.IsMarkdown ? "markdown" : "json")})", "info");
                SendMindFlowFile(payload);
            }
            else
            {
                _log.AddLog("MindFlow", $"WebView 未就绪，挂起 MindFlow 文档待 webReady: {payload.Title}", "info");
                _pendingMindFlow = payload;
            }
        });
    }

    private void SendMindFlowFile(MindFlowFilePayload payload)
    {
        if (payload.IsMarkdown)
            SendToJs("aiMindMapMarkdown", new { markdown = payload.Json, title = payload.Title });
        else
            SendToJs("loadDoc", new { json = payload.Json });
        StatusText = $"已打开 {payload.Title}";
        ArmLoadRetry(payload);
    }

    // ══════════════ 下发回执 / 超时重发 ══════════════
    private void ArmLoadRetry(MindFlowFilePayload payload)
    {
        _retryPayload = payload;
        _retryLeft = 2;
        _ackSeen = false;
        if (_retryTimer == null)
        {
            _retryTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1200)
            };
            _retryTimer.Tick += (_, _) =>
            {
                _retryTimer!.Stop();
                if (_ackSeen || _retryPayload == null || _retryLeft <= 0) return;
                _retryLeft--;
                _log.AddLog("MindFlow", $"未收到 loadAck，重发 MindFlow 文档（剩 {_retryLeft} 次）: {_retryPayload.Title}", "warning");
                var p = _retryPayload;
                SendMindFlowFile(p);
            };
        }
        _retryTimer.Stop();
        _retryTimer.Start();
    }

    // ══════════════ 前端消息 ══════════════
    private void OnCanvasMessageReceived(object? sender, string raw)
    {
        try
        {
            // 宿主已剥掉 WebView2 的那层包装（TryGetWebMessageAsString 收在 WebView2CanvasHost 里），
            // 这里拿到的就是前端 postToHost(JSON.stringify(...)) 的原始 JSON 字符串。
            if (string.IsNullOrWhiteSpace(raw)) return;
            var payload = JsonDocument.Parse(raw);
            if (payload.RootElement.ValueKind != JsonValueKind.Object)
                return;
            var type = payload.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "webReady":
                    _webReady = true;
                    if (_pendingMindMarkdown != null)
                    {
                        SendMindMarkdown(_pendingMindMarkdown.Value.Markdown, _pendingMindMarkdown.Value.Title);
                        _pendingMindMarkdown = null;
                    }
                    else if (_pendingMindFlow != null)
                    {
                        _log.AddLog("MindFlow", $"webReady，补发挂起的 MindFlow 文档: {_pendingMindFlow.Title}", "info");
                        SendMindFlowFile(_pendingMindFlow);
                        _pendingMindFlow = null;
                    }
                    else
                    {
                        // ★ 兜底：视图（本 VM）晚于 DocumentOpened 创建时事件已经错过，
                        //   这里从门面把「当前文档」补一次 —— 否则首次生成后画布只剩默认的「中心主题」。
                        PushCurrentDocument();
                    }
                    break;

                case "loadAck":
                    _ackSeen = true;
                    LoadAckCounter++;
                    _retryTimer?.Stop();
                    var ackTitle = payload.RootElement.TryGetProperty("title", out var lt) ? lt.GetString() : "";
                    _log.AddLog("MindFlow", $"画布确认已渲染: {ackTitle}", "info");
                    break;

                // 画布快照（前端每次刷新计数 / 标题时回传）→ /mindflow/status 的 nodes / mode
                case "canvasStatus":
                    var cs = payload.RootElement;
                    CanvasTitle = cs.TryGetProperty("title", out var ct) && ct.ValueKind == JsonValueKind.String
                        ? ct.GetString() : CanvasTitle;
                    CanvasMode = cs.TryGetProperty("mode", out var cm) && cm.ValueKind == JsonValueKind.String
                        ? cm.GetString() ?? "" : CanvasMode;
                    CanvasNodeCount = cs.TryGetProperty("nodes", out var cn) && cn.ValueKind == JsonValueKind.Number
                        ? cn.GetInt32() : CanvasNodeCount;
                    break;

                case "documentSaved":
                    HandleDocumentSaved(payload.RootElement);
                    break;

                case "exportFile":
                    HandleExportFile(payload.RootElement);
                    break;

                // 旧入口：大纲面板的「导出大纲」按钮（Markdown 文件）
                case "exportOutline":
                    HandleExportLegacyOutline(payload.RootElement);
                    break;

                case "requestOpen":
                    OpenFileFromDialog();
                    break;

                case "aiGenerate":
                    HandleAiGenerate(payload.RootElement);
                    break;

                case "notify":
                    StatusText = payload.RootElement.TryGetProperty("text", out var nt) ? nt.GetString() ?? "" : "";
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.AddLog("MindFlow", $"处理前端消息失败: {ex.Message}", "warning");
        }
    }

    // ══════════════ 保存 ══════════════
    private void HandleDocumentSaved(JsonElement payload)
    {
        var nonce = payload.TryGetProperty("nonce", out var nz) && nz.ValueKind == JsonValueKind.Number
            ? nz.GetInt64() : 0;
        try
        {
            var json = payload.TryGetProperty("json", out var j) ? j.GetString() : null;
            if (string.IsNullOrWhiteSpace(json))
            {
                SendToJs("savedError", new { message = "内容为空", nonce });
                return;
            }

            string? title = null;
            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.TryGetProperty("mfDoc", out var mf))
                    title = mf.TryGetProperty("title", out var ti) ? ti.GetString() : null;
            }

            // 落盘交给门面：与本地 API 导入通道共用一套 <id>.mindflow.json 写入逻辑
            var path = _testMind.SaveMindFlowJson(json, title ?? "");
            if (string.IsNullOrEmpty(path)) throw new IOException("MindMaps 目录不可用或写入失败");

            var shown = string.IsNullOrWhiteSpace(title) ? Path.GetFileName(path) : title;
            StatusText = $"已保存：{shown}";
            _log.AddLog("MindFlow", $"已保存 MindFlow 文档《{shown}》 → {path}", "info");
            // ★ 回执：前端据此给出可见反馈（旧实现只写盘不回话，点「保存」毫无反应）
            SendToJs("savedOk", new
            {
                title = shown,
                path,
                nonce,
                time = DateTime.Now.ToString("HH:mm:ss")
            });
        }
        catch (Exception ex)
        {
            StatusText = "保存失败：" + ex.Message;
            _log.AddLog("MindFlow", $"保存 MindFlow 文档失败: {ex.Message}", "warning");
            SendToJs("savedError", new { message = ex.Message, nonce });
        }
    }

    // ══════════════ 导出（JSON / Markdown / Visio） ══════════════
    private void HandleExportFile(JsonElement payload)
    {
        var format = payload.TryGetProperty("format", out var f) ? (f.GetString() ?? "json") : "json";
        var name = payload.TryGetProperty("name", out var nm) ? nm.GetString() : null;
        // .vsdx 是 OPC/ZIP 二进制，前端只能以 base64 递过来，落盘走字节
        if (string.Equals(format, "vsdx", StringComparison.OrdinalIgnoreCase))
        {
            var b64 = payload.TryGetProperty("base64", out var b) ? b.GetString() : null;
            if (string.IsNullOrEmpty(b64)) { SendToJs("exportError", new { message = "没有可导出的内容", format }); return; }
            byte[] bytes;
            try { bytes = Convert.FromBase64String(b64); }
            catch (Exception ex) { SendToJs("exportError", new { message = "Visio 数据解码失败：" + ex.Message, format }); return; }
            SaveWithDialog(format, name, path => File.WriteAllBytes(path, bytes));
            return;
        }
        var text = payload.TryGetProperty("text", out var t) ? t.GetString() : null;
        if (string.IsNullOrEmpty(text))
        {
            SendToJs("exportError", new { message = "没有可导出的内容", format });
            return;
        }
        SaveWithDialog(format, name, path => File.WriteAllText(path, text));
    }

    /// <summary>大纲面板「导出大纲」：固定导出 Markdown。</summary>
    private void HandleExportLegacyOutline(JsonElement payload)
    {
        var text = payload.TryGetProperty("text", out var t) ? t.GetString() : null;
        var title = payload.TryGetProperty("title", out var ti) ? ti.GetString() : "思维导图";
        if (string.IsNullOrEmpty(text)) { SendToJs("exportError", new { message = "大纲为空", format = "markdown" }); return; }
        SaveWithDialog("markdown", title + ".md", path => File.WriteAllText(path, text));
    }

    /// <summary>「另存为」＋落盘：文本（JSON / Markdown）与二进制（.vsdx）共用同一条错误处理链。</summary>
    private void SaveWithDialog(string format, string? suggestedName, Action<string> write)
    {
        var isVsdx = string.Equals(format, "vsdx", StringComparison.OrdinalIgnoreCase);
        var isMd = string.Equals(format, "markdown", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(format, "md", StringComparison.OrdinalIgnoreCase);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = isVsdx ? "导出 Visio" : isMd ? "导出 Markdown" : "导出 MindFlow JSON",
            Filter = isVsdx ? "Visio 绘图 (*.vsdx)|*.vsdx|所有文件 (*.*)|*.*"
                   : isMd ? "Markdown (*.md)|*.md|所有文件 (*.*)|*.*"
                          : "MindFlow 文档 (*.mindflow.json)|*.mindflow.json|JSON (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = isVsdx ? ".vsdx" : isMd ? ".md" : ".mindflow.json",
            AddExtension = true,
            FileName = string.IsNullOrWhiteSpace(suggestedName)
                ? (isVsdx ? "思维导图.vsdx" : isMd ? "思维导图.md" : "思维导图.mindflow.json")
                : suggestedName
        };
        try
        {
            if (dlg.ShowDialog() != true) { StatusText = "已取消导出"; return; }
            write(dlg.FileName);
            StatusText = $"已导出：{dlg.FileName}";
            _log.AddLog("MindFlow", $"已导出 {format} → {dlg.FileName}", "info");
            SendToJs("exportOk", new { format, path = dlg.FileName });
        }
        catch (Exception ex)
        {
            StatusText = "导出失败：" + ex.Message;
            _log.AddLog("MindFlow", $"导出 {format} 失败: {ex.Message}", "warning");
            SendToJs("exportError", new { message = ex.Message, format });
        }
    }

    // ══════════════ 打开 ══════════════
    private void OpenFileFromDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "打开思维导图 / 流程图",
            Filter = "MindFlow 文档 (*.mindflow.json;*.json)|*.mindflow.json;*.json|Markdown 大纲 (*.md)|*.md|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var text = File.ReadAllText(dlg.FileName);
            var title = System.IO.Path.GetFileName(dlg.FileName);
            // x.mindflow.json → x（去掉复合扩展名，别留下 ".mindflow"）
            if (title.EndsWith(".mindflow.json", StringComparison.OrdinalIgnoreCase))
                title = title[..^".mindflow.json".Length];
            else
                title = System.IO.Path.GetFileNameWithoutExtension(title);
            if (dlg.FileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                SendToJs("aiMindMapMarkdown", new { markdown = text, title });
            }
            else
            {
                SendToJs("loadDoc", new { json = text });
            }
            StatusText = $"已打开 {title}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开失败：{ex.Message}", "MindFlow", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ══════════════ AI 生成 ══════════════
    private async void HandleAiGenerate(JsonElement payload)
    {
        var mode = payload.TryGetProperty("mode", out var m) ? m.GetString() : "mind";
        var note = payload.TryGetProperty("note", out var n) ? n.GetString() : "";
        var outline = payload.TryGetProperty("outline", out var o) ? o.GetString() : "";
        await RunAiGenerateAsync(mode, note, outline);
    }

    /// <summary>
    /// 本地 API（POST /mindflow/generate）入口：立即回「已受理」，LLM 结果异步落画布。
    /// 调用方轮询 /mindflow/status 看 StatusText 与节点数。桥已确认画布与 AI 通道就绪。
    /// </summary>
    public void StartAiGenerateFromApi(string prompt, string mode,
        TaskCompletionSource<MindFlowGenerateResult> tcs)
    {
        tcs.TrySetResult(new MindFlowGenerateResult(true,
            $"已受理，正在生成{(mode == "flow" ? "流程图" : "思维导图")}（轮询 /mindflow/status 查看进度）"));
        _ = RunAiGenerateAsync(mode, prompt, "");
    }

    private async Task RunAiGenerateAsync(string? mode, string? note, string? outline)
    {
        try
        {
            if (mode == "flow")
            {
                if (!MindFlowAiBridge.IsFlowAvailable)
                {
                    SendToJs("aiResult", new { message = "流程图 AI 通道未就绪（Agent 未初始化）" });
                    return;
                }
                StatusText = "AI 正在生成流程图…";
                var context = BuildAiContext(note, outline,
                    "（未提供材料，请生成一个通用的「登录测试流程图」示例）");
                var reply = await MindFlowAiBridge.FlowchartRunner!(context);
                SendToJs("aiFlowchart", new { text = reply, title = "AI 流程图" });
                StatusText = "AI 流程图已生成";
            }
            else
            {
                // 思维导图优先走新通道：提示词 / 当前图大纲 → Markdown 大纲 → 直接渲染到本画布。
                // 通道没接上时回退到老链路（按资源管理器里选中的测试方案生成一份导图文档）。
                if (MindFlowAiBridge.IsMindAvailable)
                {
                    StatusText = "AI 正在生成思维导图…";
                    var ctx = BuildAiContext(note, outline,
                        "（未提供材料，请生成一个通用的「登录功能测试」思维导图示例）");
                    var md = await MindFlowAiBridge.MindMapRunner!(ctx);
                    SendToJs("aiMindMapMarkdown", new { markdown = md, title = "AI 思维导图" });
                    StatusText = "AI 思维导图已生成";
                }
                else if (MindMapAiBridge.IsAvailable)
                {
                    StatusText = "AI 正在生成思维导图…";
                    var message = await MindMapAiBridge.Runner!();
                    SendToJs("aiResult", new { message });
                    StatusText = message;
                }
                else
                {
                    SendToJs("aiResult", new { message = "思维导图 AI 通道未就绪（Agent 未初始化）" });
                }
            }
        }
        catch (Exception ex)
        {
            _log.AddLog("MindFlow", $"AI 生成失败: {ex}", "error");
            SendToJs("aiResult", new { message = "AI 生成失败：" + ex.Message });
            StatusText = "AI 生成失败";
        }
    }

    /// <summary>
    /// 把 AI 弹窗的输入拼成给模型看的上下文：当前图内容当作参考材料，提示词当作附加要求。
    /// 两者都为空时给一句兜底，避免让模型面对空输入。
    /// </summary>
    private string BuildAiContext(string? note, string? outline, string fallback)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(outline))
        {
            sb.AppendLine("【当前图内容 / 测试方案大纲】");
            sb.AppendLine(outline.Trim());
        }
        if (!string.IsNullOrWhiteSpace(note))
        {
            sb.AppendLine();
            sb.AppendLine("【用户的附加要求】");
            sb.AppendLine(note.Trim());
        }
        if (sb.Length == 0) sb.AppendLine(fallback);
        return sb.ToString();
    }

    // ══════════════ JS 下发 ══════════════
    private void SendToJs(string type, object payload)
    {
        var canvas = _canvas;
        if (canvas == null || !canvas.IsReady) return;
        try
        {
            var json = JsonSerializer.Serialize(payload);
            // dispatchHostMessage 的入参形如 { type: "...", ...payload }
            // 宿主未就绪时 ExecuteScriptAsync 自己会返回 "null" 而不抛异常，这里 fire-and-forget 即可。
            _ = canvas.ExecuteScriptAsync(
                $"window.dispatchHostMessage(Object.assign({{ type: {JsonSerializer.Serialize(type)} }}, {json}));");
        }
        catch (Exception ex)
        {
            _log.AddLog("MindFlow", $"下发消息 {type} 失败: {ex.Message}", "warning");
        }
    }
}
