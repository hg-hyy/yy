using Core.Services;
using System.IO;
using System.Text.Json;
using System.Windows;
using Core.Interfaces;
using MindModule.ViewModels;

namespace MindModule.Services;

/// <summary>
/// ★ MindFlow 工作台（X6/WebView2 版）的宿主桥（单例）。
///
/// 与 <see cref="MindFlowAiBridge"/>（静态委托，只提供 LLM 通道）不是一回事：
/// 本桥登记「当前打开的 MindFlow 视图 VM」，让 <see cref="MindFlowApiServer"/> 能从
/// HTTP 线程读画布状态、把文档导入产品、驱动产品内 AI 生成：
///
///   用户 ↔ WorkBuddy 助手 / Web 看图壳「在产品里编辑」
///              │ POST http://127.0.0.1:5568/mindflow/import|generate
///              ▼
///        MindFlowApiServer（HTTP 层）
///              │ 本桥（封送 UI 线程 + 等待画布渲染回执）
///              ▼
///        MindFlowViewModel（落盘 / loadDoc 下发 / AI 生成）
///
/// ★ Prism 铁律（与 TestMindService 同因）：状态与请求都必须挂单例；视图 VM 用弱引用登记 ——
///   导航离开后旧 VM 可被 GC，新 VM 构造时重新 Attach 即接管。
///   与电气桥的另一差别：本桥不暴露事件（不反向强引用 VM，省掉「视图卸载必退订」那套生命周期），
///   请求一律经 UI 封送直调弱引用宿主的方法。
/// </summary>
public sealed record MindFlowImportResult(bool Ok, string Message, string Title, string? Path, int CellCount, bool Rendered);

public sealed record MindFlowGenerateResult(bool Ok, string Message);

public interface IMindFlowHostBridge
{
    // ================= 状态查询（/mindflow/status 用） =================

    /// <summary>MindFlow 工作台 VM 是否已登记（导航过一次即 true）。</summary>
    bool IsHostAttached { get; }

    /// <summary>画布（WebView2）是否就绪 —— 下发文档与 AI 落图的前置条件。</summary>
    bool IsCanvasReady { get; }

    /// <summary>画布当前文档标题（由前端 canvasStatus 消息回传）。</summary>
    string? CurrentTitle { get; }

    /// <summary>画布当前模式：mind / flow；未就绪时为空串。</summary>
    string CurrentMode { get; }

    /// <summary>画布节点数（前端统计的带 kind 节点）。</summary>
    int NodeCount { get; }

    string HostStatusText { get; }

    /// <summary>最近一次 AI 生成的结果摘要（发起后立即返回 accepted，进度轮询此处）。</summary>
    string? LastGenerateMessage { get; }

    /// <summary>工作目录里已有的 MindFlow 文档名（不含扩展名）。</summary>
    IReadOnlyList<string> StoredDocumentNames { get; }

    // ================= 宿主登记 =================

    /// <summary>VM 构造时调用：登记为当前工作台宿主（后登记者覆盖先登记者）。</summary>
    void Attach(MindFlowViewModel host);

    // ================= 请求（MindFlowApiServer 调用） =================

    /// <summary>
    /// 确保 MindFlow 工作台已打开：未登记则 RequestNavigate 并等待 VM 登记。
    /// requireCanvas=false 只等宿主登记（导入落盘不需要画布）；true 还等 WebView2 就绪。
    /// </summary>
    Task<bool> EnsureFlowViewAsync(bool requireCanvas = false, int timeoutMs = -1);

    /// <summary>把 .mindflow.json 原文写进工作目录并在画布打开，等前端渲染回执。</summary>
    Task<MindFlowImportResult> RequestImportAsync(string json, string title, int timeoutMs = 20000);

    /// <summary>驱动产品内 AI 生成（画布上弹窗版的免对话框形态）。立即返回 accepted，进度轮询 status。</summary>
    Task<MindFlowGenerateResult> RequestGenerateAsync(string prompt, string mode, int timeoutMs = 15000);
}

/// <summary>
/// <see cref="IMindFlowHostBridge"/> 默认实现。★ 宿主 VM 只持弱引用，导航离开后可被 GC。
/// </summary>
public sealed class MindFlowHostBridge : IMindFlowHostBridge
{
    /// <summary>等待宿主登记 / 画布就绪 / 渲染回执的默认超时（ms）。</summary>
    private const int DefaultTimeoutMs = 20000;

    private readonly ITestMindService _mind;
    private readonly IRegionManager _regionManager;
    private readonly ILogService _log;
    private readonly object _gate = new();
    private WeakReference<MindFlowViewModel>? _host;
    private string? _lastGenerateMessage;

    public MindFlowHostBridge(ITestMindService mind, IRegionManager regionManager, ILogService log)
    {
        _mind = mind;
        _regionManager = regionManager;
        _log = log;
    }

    #region 状态

    // ★ 弱引用判空无线程归属，可任意线程读；其余属性都经 OnUi 封送 ——
    //   VM 的 CoreWebView2 是 DispatcherObject，HTTP 线程直摸会抛跨线程异常（电气模块 live 实测）。
    public bool IsHostAttached => Host is not null;

    public bool IsCanvasReady => OnUi(() => Host?.IsCanvasReady == true);

    public string? CurrentTitle => OnUi(() => Host?.CanvasTitle);

    public string CurrentMode => OnUi(() => Host?.CanvasMode ?? "");

    public int NodeCount => OnUi(() => Host?.CanvasNodeCount ?? 0);

    public string HostStatusText => OnUi(() => Host?.StatusText ?? "MindFlow 工作台未打开");

    public string? LastGenerateMessage => _lastGenerateMessage;

    public IReadOnlyList<string> StoredDocumentNames => OnUi<IReadOnlyList<string>>(() =>
    {
        try
        {
            string folder = _mind.MindMapsFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.GetFiles(folder, "*.mindflow.json")
                .Select(p => (Path.GetFileNameWithoutExtension(p) ?? "").Replace(".mindflow", ""))
                .Where(n => n.Length > 0)
                .Take(60)
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    });

    private MindFlowViewModel? Host
    {
        get
        {
            lock (_gate)
            {
                if (_host is null) return null;
                _host.TryGetTarget(out var vm);
                return vm;
            }
        }
    }

    #endregion

    #region 宿主登记

    public void Attach(MindFlowViewModel host)
    {
        lock (_gate) { _host = new WeakReference<MindFlowViewModel>(host); }
    }

    #endregion

    #region 请求

    public async Task<bool> EnsureFlowViewAsync(bool requireCanvas = false, int timeoutMs = -1)
    {
        var waitMs = timeoutMs < 0 ? DefaultTimeoutMs : timeoutMs;
        if (Ready(requireCanvas)) return true;

        // ★ 必须封送 UI 线程：RequestNavigate 会往区域的 Views 集合（UI 绑定）里加视图，
        //   HTTP 线程直发会抛跨线程异常（电气模块同款教训）。
        _log.AddLog("MindFlowApi", $"MindFlow 工作台未就绪，正在导航打开（requireCanvas={requireCanvas}）…", "notice");
        RaiseOnUi(() => _regionManager.RequestNavigate(TestMindService.ContentRegion, TestMindService.FlowViewName));

        var deadline = Environment.TickCount64 + Math.Max(0, waitMs);
        while (Environment.TickCount64 < deadline)
        {
            if (Ready(requireCanvas)) return true;
            await Task.Delay(150).ConfigureAwait(false);
        }
        return Ready(requireCanvas);
    }

    public async Task<MindFlowImportResult> RequestImportAsync(string json, string title, int timeoutMs = DefaultTimeoutMs)
    {
        if (string.IsNullOrWhiteSpace(json))
            return FailedImport(title, "导入内容为空");

        int cellCount;
        string docTitle;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 与资源管理器双击通道同一条铁律：必须是含 mfDoc + cells 的 MindFlow 文档，
            // 否则画布会灌进垃圾（前端 MF_RESTORE 只认这个形状）。
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("mfDoc", out var mf) ||
                !root.TryGetProperty("cells", out var cells) ||
                cells.ValueKind != JsonValueKind.Array)
                return FailedImport(title, "不是 MindFlow 文档（须为含 mfDoc 与 cells 的 .mindflow.json）");
            cellCount = cells.GetArrayLength();
            docTitle = mf.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String &&
                       !string.IsNullOrWhiteSpace(t.GetString()) ? t.GetString()! : title;
        }
        catch (Exception ex)
        {
            return FailedImport(title, $"JSON 解析失败：{ex.Message}");
        }

        // 1) 先落盘：与产品内「保存」同一条 <id>.mindflow.json 通道，同 id 重复导入即换血
        var path = OnUi(() => _mind.SaveMindFlowJson(json, docTitle));
        if (string.IsNullOrWhiteSpace(path))
            return FailedImport(docTitle, "写入工作目录失败（MindMaps 目录不可用，需先在产品里选中产品 / 版本）");

        // 2) 再打开工作台并把文档下发画布（OpenMindFlowFile 校验后经 MindFlowFileRequested 交给 VM）
        if (!await EnsureFlowViewAsync().ConfigureAwait(false))
            return new MindFlowImportResult(true,
                $"已导入工作目录，但 MindFlow 工作台未就绪（文件：{path}）", docTitle, path, cellCount, Rendered: false);

        var ackBefore = OnUi(() => Host?.LoadAckCounter ?? 0);
        if (!OnUi(() => _mind.OpenMindFlowFile(path!)))
            return new MindFlowImportResult(true,
                $"已导入工作目录，但画布下发失败（文件：{path}）", docTitle, path, cellCount, Rendered: false);

        // 3) 等前端 loadAck —— 让调用方（Web 看图壳 / 助手）拿到「已渲染」而不是「已受理」
        var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        bool rendered = false;
        while (Environment.TickCount64 < deadline)
        {
            if (OnUi(() => (Host?.LoadAckCounter ?? 0) != ackBefore)) { rendered = true; break; }
            await Task.Delay(150).ConfigureAwait(false);
        }

        var message = rendered
            ? $"已导入并在画布打开《{docTitle}》：{cellCount} 个图元 → {path}"
            : $"已导入《{docTitle}》并下发画布（渲染回执超时，可在产品中查看）→ {path}";
        _log.AddLog("MindFlowApi", message, rendered ? "success" : "warning");
        return new MindFlowImportResult(true, message, docTitle, path, cellCount, rendered);
    }

    public async Task<MindFlowGenerateResult> RequestGenerateAsync(string prompt, string mode, int timeoutMs = 15000)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return new MindFlowGenerateResult(false, "生成需求为空");

        // AI 落图必须画布就绪
        if (!await EnsureFlowViewAsync(requireCanvas: true).ConfigureAwait(false))
            return new MindFlowGenerateResult(false, "MindFlow 画布未就绪（请先在产品中打开一次思维导图工作台）");

        if (!MindFlowAiBridge.IsMindAvailable && !MindFlowAiBridge.IsFlowAvailable)
            return new MindFlowGenerateResult(false, "AI 通道未就绪（Agent 未初始化）");

        var host = Host;
        if (host is null)
            return new MindFlowGenerateResult(false, "MindFlow 工作台未登记（请先在产品中打开思维导图工作台）");

        var tcs = new TaskCompletionSource<MindFlowGenerateResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        // 只等「受理」不等 LLM 跑完：VM 收到即置 StatusText，调用方轮询 /mindflow/status 看进度
        if (!RaiseOnUi(() => host.StartAiGenerateFromApi(prompt, mode, tcs)))
            return new MindFlowGenerateResult(false, "UI 线程封送失败（工作台无法受理生成）");

        var accepted = await AwaitWithTimeout(tcs.Task, timeoutMs,
            new MindFlowGenerateResult(true, "已受理，生成进行中（轮询 /mindflow/status 查看进度）")).ConfigureAwait(false);

        _lastGenerateMessage = accepted.Message;
        return accepted;
    }

    #endregion

    #region 内部工具

    private bool Ready(bool requireCanvas) => IsHostAttached && (!requireCanvas || IsCanvasReady);

    private static MindFlowImportResult FailedImport(string title, string message) =>
        new(false, message, title, null, 0, Rendered: false);

    /// <summary>
    /// 把动作封送到 UI 线程执行。无 Application（离线台架 / 单元测试）/ 已在 UI 线程 /
    /// 调度器已关停（应用退出竞态）时在当前线程直跑 —— 请求不因关机竞态必然失败。
    /// </summary>
    private bool RaiseOnUi(Action raise)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            raise();
            return true;
        }
        if (!dispatcher.Thread.IsAlive)
        {
            raise();
            return true;
        }
        try
        {
            dispatcher.Invoke(raise);
            return true;
        }
        catch (Exception ex)
        {
            SafeLog($"UI 线程封送失败: {ex.Message}", "error");
            return false;
        }
    }

    /// <summary>
    /// ★ 宿主状态读取封送：VM 的 CoreWebView2（DispatcherObject）禁从 HTTP 线程直接读。
    ///   无 Application / 已在 UI 线程 / 调度器已关停时直接执行；封送异常退化为直读并记日志。
    /// </summary>
    private T OnUi<T>(Func<T> read)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) return read();
        if (!dispatcher.Thread.IsAlive) return read();
        try { return dispatcher.Invoke(read); }
        catch (Exception ex)
        {
            SafeLog($"UI 封送读取失败（退化为直读）: {ex.Message}", "warning");
            return read();
        }
    }

    /// <summary>退出竞态里日志系统自身可能已拆 → 静默兜底。</summary>
    private void SafeLog(string message, string type)
    {
        try { _log.AddLog("MindFlowApi", message, type); }
        catch { /* 退出中：日志不可用不影响主流程 */ }
    }

    private static async Task<T> AwaitWithTimeout<T>(Task<T> task, int timeoutMs, T timeoutValue)
    {
        if (await Task.WhenAny(task, Task.Delay(Math.Max(0, timeoutMs))).ConfigureAwait(false) == task)
            return await task.ConfigureAwait(false);
        return timeoutValue;
    }

    #endregion
}
