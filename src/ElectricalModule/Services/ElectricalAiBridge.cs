using Core.Models;
using ElectricalModule.ViewModels;
using Prism.Navigation.Regions;
using Shared.Services;
using Core.Services;
using System.Windows;

namespace ElectricalModule.Services;

/// <summary>
/// ★ AI 助手 → TestStudio 电气模块的本地 API 桥（单例）。
///
/// 背景（HANDOFF-2026-10-18-skill-bridge）：产品内已有一条 AI 生成管线
/// （弹窗→LLM→校验→落图），skill「electrical-schematic-gen」也已固化
/// （坐标蓝图 + 铁律合规 + 三重验证 → .elecproj），但两者互不相识。
/// 本服务就是那个缺口上的接口：
///
///   用户 ↔ WorkBuddy 助手（skill 产出 .elecproj）
///              │ POST http://127.0.0.1:5567/electrical/import
///              ▼
///        ElectricalApiServer（HTTP 层，见 ElectricalApiServer.cs）
///              │ 本桥（封送 UI 线程 + 等待 VM 回传结果）
///              ▼
///        ElectricalDesignViewModel（导入 / AI 生成核心逻辑）
///
/// ★ Prism 铁律：订阅必须挂单例（挂导航实例 VM 会被 EventAggregator 弱引用剪枝），
///   所以 VM 在 ctor 里向本单例 Attach/订阅，视图 Unloaded 时 Detach 退订，
///   避免每次导航都泄一个 VM（强引用订阅 → 旧 VM 永不被 GC）。
/// </summary>
public sealed record ElectricalImportResult(bool Ok, string Message, string ProjectName, int PageCount);

public sealed record ElectricalGenerateResult(bool Ok, string Message);

/// <summary>导入请求载荷：Json = .elecproj 原文；Replace = 同名工程换血（API 语义）；Tcs 由 VM 完成后回传结果。</summary>
public sealed record ElectricalImportRequest(
    string Json, string Name, string? SourcePath, bool Replace, TaskCompletionSource<ElectricalImportResult> Tcs);

/// <summary>AI 生成请求载荷：Prompt = 自然语言需求；Mode = single / multisheet / system。</summary>
public sealed record ElectricalGenerateRequest(
    string Prompt, string Mode, TaskCompletionSource<ElectricalGenerateResult> Tcs);

public interface IElectricalAiBridge
{
    // ================= 状态查询（/electrical/status 用） =================

    /// <summary>电气设计工作台 VM 是否已登记（导航过电气视图即 true）。</summary>
    bool IsHostAttached { get; }

    /// <summary>画布（WebView2）是否就绪 —— AI 生成落图的前置条件。</summary>
    bool IsCanvasReady { get; }

    string? CurrentProjectName { get; }

    string HostStatusText { get; }

    int OpenTabCount { get; }

    IReadOnlyList<string> WorkspaceProjectNames { get; }

    /// <summary>最近一次 AI 生成的结果摘要（发起后立即返回 accepted，完成/失败在此回写）。</summary>
    string? LastGenerateMessage { get; }

    // ================= 宿主登记 =================

    /// <summary>VM 构造时调用：登记为当前设计工作台宿主（后登记者覆盖先登记者）。</summary>
    void Attach(ElectricalDesignViewModel host);

    /// <summary>VM 视图 Unloaded 时调用：退订并释放宿主登记。</summary>
    void Detach(ElectricalDesignViewModel host);

    // ================= 请求（ElectricalApiServer 调用） =================

    /// <summary>
    /// 确保电气设计工作台已打开：未登记则 RequestNavigate 到电气视图并等待 VM 登记。
    /// requireCanvas=false 时只等宿主登记（导入不需要画布）；true 时还等 WebView2 就绪（AI 生成需要）。
    /// </summary>
    Task<bool> EnsureDesignViewAsync(int timeoutMs = 20000, bool requireCanvas = false);

    /// <summary>把一份 .elecproj / 工程 JSON 导入产品工作区（等同「打开项目」的文件对话框路径）。</summary>
    Task<ElectricalImportResult> RequestImportAsync(string json, string name, string? sourcePath, int timeoutMs = 60000);

    /// <summary>驱动产品内 AI 生成管线（弹窗版的免对话框形态）。立即返回 accepted，进度轮询 status。</summary>
    Task<ElectricalGenerateResult> RequestGenerateAsync(string prompt, string mode, int timeoutMs = 15000);

    // ================= 事件（VM 订阅；桥负责 UI 线程封送） =================

    event EventHandler<ElectricalImportRequest>? ImportRequested;

    event EventHandler<ElectricalGenerateRequest>? GenerateRequested;
}

/// <summary>
/// <see cref="IElectricalAiBridge"/> 默认实现。
/// ★ 宿主 VM 只持弱引用：导航离开后旧 VM 可被 GC；新 VM 重新 Attach 即接管。
/// </summary>
public sealed class ElectricalAiBridge : IElectricalAiBridge
{
    /// <summary>等待宿主登记/画布就绪的默认超时（ms）。离线验证工程可传小值加速。</summary>
    private readonly int _ensureTimeoutMs;

    private readonly IRegionManager _regionManager;
    private readonly object _gate = new();
    private WeakReference<ElectricalDesignViewModel>? _host;
    private string? _lastGenerateMessage;

    public event EventHandler<ElectricalImportRequest>? ImportRequested;
    public event EventHandler<ElectricalGenerateRequest>? GenerateRequested;

    public ElectricalAiBridge(IRegionManager regionManager, int ensureTimeoutMs = 20000)
    {
        _regionManager = regionManager;
        _ensureTimeoutMs = ensureTimeoutMs;
    }

    #region 状态

    // ★ 弱引用判空无线程归属，可任意线程读；其余属性都经 OnUi 封送 ——
    //   VM 的 CoreWebView2 是 DispatcherObject，HTTP 线程直摸会抛
    //   "调用线程无法访问此对象，因为另一个线程拥有该对象"（2026-10-18 live 实测）。
    public bool IsHostAttached => Host is not null;

    public bool IsCanvasReady => OnUi(() => Host?.IsCanvasReady == true);

    public string? CurrentProjectName => OnUi(() => Host?.ActiveProject?.ProjectName);

    public string HostStatusText => OnUi(() => Host?.StatusText ?? "电气设计工作台未打开");

    public int OpenTabCount => OnUi(() => Host?.OpenTabs.Count ?? 0);

    public IReadOnlyList<string> WorkspaceProjectNames => OnUi(() =>
        (IReadOnlyList<string>)(Host is { } h ? h.WorkspaceProjects.Select(p => p.ProjectName).ToList() : Array.Empty<string>()));

    public string? LastGenerateMessage => _lastGenerateMessage;

    private ElectricalDesignViewModel? Host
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

    public void Attach(ElectricalDesignViewModel host)
    {
        lock (_gate) { _host = new WeakReference<ElectricalDesignViewModel>(host); }
    }

    public void Detach(ElectricalDesignViewModel host)
    {
        lock (_gate)
        {
            if (_host is not null && _host.TryGetTarget(out var cur) && ReferenceEquals(cur, host))
                _host = null;
        }
        LogService.Instance.AddLog("ElectricalAiBridge", "电气设计工作台宿主已注销（视图卸载）", "info");
    }

    #endregion

    #region 请求

    public async Task<bool> EnsureDesignViewAsync(int timeoutMs = -1, bool requireCanvas = false)
    {
        var waitMs = timeoutMs < 0 ? _ensureTimeoutMs : timeoutMs;
        if (IsHostAttached && (!requireCanvas || IsCanvasReady)) return true;

        // 未打开过电气视图 → 先导航（Prism 会在导航完成时创建新 VM，其 ctor 会 Attach）
        // ★ 必须封送 UI 线程：RequestNavigate 最终会往区域的 Views 集合（UI 绑定）里加视图，
        //   HTTP 线程直发会抛跨线程异常（2026-10-18 live 实测：被 try/catch 吞掉只记日志，
        //   表象就是"导航没反应、导入一直报工作台未就绪"）。ElectricalFileService 同款先 OnUi。
        LogService.Instance.AddLog("ElectricalAiBridge",
            $"电气设计工作台未就绪，正在导航打开（requireCanvas={requireCanvas}）…", "notice");
        RaiseOnUi(() => _regionManager.RequestNavigate("ContentRegion", IElectricalFileService.DesignViewName));

        var deadline = Environment.TickCount64 + Math.Max(0, waitMs);
        while (Environment.TickCount64 < deadline)
        {
            if (IsHostAttached && (!requireCanvas || IsCanvasReady)) return true;
            await Task.Delay(150).ConfigureAwait(false);
        }
        return IsHostAttached && (!requireCanvas || IsCanvasReady);
    }

    public async Task<ElectricalImportResult> RequestImportAsync(string json, string name, string? sourcePath, int timeoutMs = 60000)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ElectricalImportResult(false, "导入内容为空", name, 0);

        // 导入只需要宿主登记（不强制画布就绪）：没打开过电气视图也能把工程放进工作区
        if (!await EnsureDesignViewAsync(requireCanvas: false).ConfigureAwait(false))
            return new ElectricalImportResult(false,
                "电气设计工作台未就绪（请先在产品中打开一次电气模块再导入）", name, 0);

        var tcs = new TaskCompletionSource<ElectricalImportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // API 导入语义：同名工程换血（AI 重新生成 / Web 查看器再推送 → 用户要看到新内容）
        var payload = new ElectricalImportRequest(json, name, sourcePath, Replace: true, Tcs: tcs);

        if (!RaiseOnUi(() => ImportRequested?.Invoke(this, payload)))
            return new ElectricalImportResult(false, "电气设计工作台无订阅者（VM 未登记）", name, 0);

        return await AwaitWithTimeout(tcs.Task, timeoutMs,
            new ElectricalImportResult(false, $"导入超时（{timeoutMs}ms）", name, 0)).ConfigureAwait(false);
    }

    public async Task<ElectricalGenerateResult> RequestGenerateAsync(string prompt, string mode, int timeoutMs = 15000)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return new ElectricalGenerateResult(false, "生成需求为空");

        // AI 落图必须画布就绪
        if (!await EnsureDesignViewAsync(requireCanvas: true).ConfigureAwait(false))
            return new ElectricalGenerateResult(false, "电气设计画布未就绪（请先打开电气设计工作台）");

        var tcs = new TaskCompletionSource<ElectricalGenerateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var payload = new ElectricalGenerateRequest(prompt, mode, tcs);

        if (!RaiseOnUi(() => GenerateRequested?.Invoke(this, payload)))
            return new ElectricalGenerateResult(false, "电气设计工作台无订阅者（VM 未登记）");

        // 只等「受理」不等 LLM 跑完：VM 收到即置 StatusText，调用方轮询 /electrical/status 看进度
        var accepted = await AwaitWithTimeout(tcs.Task, timeoutMs,
            new ElectricalGenerateResult(true, "已受理，生成进行中（轮询 /electrical/status 查看进度）")).ConfigureAwait(false);

        _lastGenerateMessage = accepted.Message;
        return accepted;
    }

    #endregion

    #region 内部工具

    /// <summary>
    /// 把事件封送到 UI 线程触发。WPF 运行时用 Application Dispatcher；
    /// 无 Application（离线验证工程 / 单元测试）时退化为当前线程同步执行；
    /// 应用退出中（Dispatcher 已关停）同样兜底直跑 —— 请求不因关机竞态必然失败。
    /// </summary>
    private static bool RaiseOnUi(Action raise)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            raise();
            return true;
        }
        if (!dispatcher.Thread.IsAlive)
        {
            raise();   // 调度器线程已退出（应用关闭竞态）：兜底在当前线程直跑（VM 处理器内有 try/catch）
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
    /// ★ 宿主状态读取封送：VM 的 CoreWebView2（DispatcherObject）/ 绑定集合禁从
    ///   HTTP 线程直接读（live 实测抛"调用线程无法访问此对象"）。无 Application
    ///   （离线测试）/ 已在 UI 线程 / 调度器已关停（应用退出中）时直接执行；
    ///   封送异常退化为直读并记日志。
    /// </summary>
    private T OnUi<T>(Func<T> read)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) return read();
        if (!dispatcher.Thread.IsAlive) return read();   // 调度器线程已退出：兜底直读
        try { return dispatcher.Invoke(read); }
        catch (Exception ex)
        {
            SafeLog($"UI 封送读取失败（退化为直读）: {ex.Message}", "warning");
            return read();
        }
    }

    /// <summary>退出竞态里日志系统自身可能已拆（其 ExecuteOnUI 碰同一个死调度器）→ 静默兜底。</summary>
    private static void SafeLog(string message, string type)
    {
        try { LogService.Instance.AddLog("ElectricalAiBridge", message, type); }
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
