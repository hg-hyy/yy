namespace Shared.Services.Canvas;

/// <summary>
/// 画布宿主抽象（VM ↔ 浏览器画布 的接缝契约）。
///
/// ★ 为什么要有这一层：
///   改造前电气模块的 ViewModel 直接持有 WPF 的 <c>WebView2</c> 控件，散落 134 处
///   <c>_webView.CoreWebView2.ExecuteScriptAsync(...)</c>、131 处
///   <c>_webView?.CoreWebView2 == null</c> 就绪判断、以及 <c>PrintToPdfAsync</c> /
///   <c>Environment.CreatePrintSettings</c> 等 WebView2 专属 API。结果是
///   「ViewModel 认识 WebView2」，换宿主 / 加第二个画布 / 做无 WPF 的集成测试都要改上万行 VM。
///   MindFlow 工作台是同一模式的第二份拷贝（<c>MindFlowViewModel.SetWebView</c>）。
///
///   本接口把接缝收敛成 9 个成员，两处 VM 都只依赖它：
///     · 就绪判断：<see cref="IsReady"/>
///     · 脚本执行：<see cref="ExecuteScriptAsync"/> / <see cref="TryExecuteScriptAsync"/>
///     · 焦点与打印：<see cref="Focus"/> / <see cref="PrintToPdfAsync"/>
///     · 上行消息：<see cref="MessageReceived"/>（原始 JSON 字符串）
///     · 导航完成：<see cref="NavigationCompleted"/>
///
///   ★ 放在 Shared 而不是各模块：契约必须**只有一份**，否则第二个模块抄一遍就又长出两条接缝。
///   将来若要接浏览器宿主（纯 Web 端），只需再实现一个 ICanvasHost，不必改 ViewModel。
/// </summary>
public interface ICanvasHost
{
    /// <summary>
    /// 画布是否可就绪执行脚本。
    /// ★ 实现必须保证：**读取本属性不触发跨线程异常**（不得访问 DispatcherObject）。
    ///   AI 桥 / 本地 HTTP API 会从后台线程轮询此值，历史上就是这里踩过跨线程崩溃。
    /// </summary>
    bool IsReady { get; }

    /// <summary>是否已完成首次引导（导航只允许发生一次，视图重激活不得重载页面）。</summary>
    bool IsBooted { get; }

    /// <summary>
    /// 引导宿主并加载画布页面。幂等：重复调用不会重复导航、不会重复订阅事件。
    /// </summary>
    /// <returns>是否引导成功（底层环境创建失败返回 false，而不是抛异常）。</returns>
    Task<bool> InitializeAsync();

    /// <summary>
    /// 在画布中执行脚本。
    /// ★ 返回值语义与 WebView2 的 <c>ExecuteScriptAsync</c> 一致 —— 返回的是
    ///   「脚本结果值的 JSON 字面量」（字符串结果带引号转义），调用方按需再剥一层。
    /// ★ 未就绪时**不抛异常**，记一条日志并返回 <c>"null"</c>：调用方绝大多数是
    ///   fire-and-forget 的界面同步，抛异常会把 UI 线程的 async void 打成未捕获异常。
    /// </summary>
    Task<string> ExecuteScriptAsync(string script);

    /// <summary>
    /// 同 <see cref="ExecuteScriptAsync"/>，但未就绪时返回 <c>null</c>（便于区分
    /// "没执行"与"执行结果就是 null"）。
    /// </summary>
    Task<string?> TryExecuteScriptAsync(string script);

    /// <summary>把键盘焦点交给画布（宿主快捷键与画布快捷键切换时使用）。</summary>
    void Focus();

    /// <summary>把当前画布打印为 PDF。</summary>
    /// <returns>是否成功。</returns>
    Task<bool> PrintToPdfAsync(string filePath, CanvasPrintOptions options);

    /// <summary>
    /// 画布上行消息（<c>postToHost({type:...})</c> 的原始 JSON 字符串）。
    /// ★ 事件在 UI 线程同步触发；处理方不要在回调里同步打开窗口（消息泵重入会崩）。
    /// </summary>
    event EventHandler<string>? MessageReceived;

    /// <summary>页面导航完成；参数 = 是否成功。</summary>
    event EventHandler<bool>? NavigationCompleted;
}

/// <summary>PDF 打印参数 —— 把 WebView2 的 CoreWebView2PrintSettings 归一化成宿主无关的选项。</summary>
public sealed class CanvasPrintOptions
{
    /// <summary>横向。★ 横向时 PageWidth 必须大于 PageHeight，否则 WebView2 会按纵向裁剪。</summary>
    public bool Landscape { get; init; } = true;

    public double PageWidthInches { get; init; } = 11.69;   // A4 横向 297mm
    public double PageHeightInches { get; init; } = 8.27;   // A4 横向 210mm

    public double MarginTop { get; init; }
    public double MarginBottom { get; init; }
    public double MarginLeft { get; init; }
    public double MarginRight { get; init; }

    /// <summary>打印背景色（电气画布是深色底，关掉会得到白底黑线，与屏上不一致）。</summary>
    public bool PrintBackgrounds { get; init; } = true;

    /// <summary>页眉页脚（网页标题 / URL），工程图纸不需要。</summary>
    public bool PrintHeaderAndFooter { get; init; }
}
