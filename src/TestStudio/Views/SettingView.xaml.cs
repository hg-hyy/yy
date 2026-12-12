
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Prism.Events;
using Shared.Services;
using Core.Services;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tools.Services;

namespace TestStudio.Views;

public partial class SettingView : UserControl
{

    public enum WebViewMode { None, Monaco, Markdown, Pdf }
    private bool _webView2Initialized = false;
    private string _cachedText = "";
    private string _cachedLang = "plaintext";
    private WebViewMode _currentMode = WebViewMode.None;
    private IEventAggregator _ea;
    private IStorageService _storageService;
    private readonly List<SubscriptionToken> _subscriptions = new();
    private bool _shutDown;

    #region ctor
    public SettingView(IEventAggregator eventAggregator, IStorageService storageService)
    {
        InitializeComponent();

        _storageService = storageService;

        _ea = eventAggregator;

        this.LostFocus += (s, e) =>
        {

        };

        this.Loaded += MonacoWebView2_Loaded;

        // ★ 弹窗每次打开都是新的 View 实例：关窗时（Unloaded）必须退订，
        //   否则旧实例会一直响应全局事件，而它的 WebView2 已随窗口销毁。
        this.Unloaded += (s, e) => Shutdown();

        _subscriptions.Add(_ea.GetEvent<WebViewSizeEvent>().Subscribe(SetFontSize));

        // ★ 用同步 lambda 包一层 try/catch：原来是 async void，
        //   LoadMonacoEditor 里任何异常（WebView2 初始化失败等）都会直接打到 UI 线程并崩进程。
        _subscriptions.Add(_ea.GetEvent<SettingViewEvent>().Subscribe(content =>
            Dispatcher.InvokeAsync(async () =>
            {
                try { await LoadMonacoEditor(content); }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("SettingView", $"加载配置编辑器失败: {ex.Message}", "error");
                }
            })));

        _subscriptions.Add(_ea.GetEvent<ToggleMonacoLangueEvent>().Subscribe(lang =>
        {
            _cachedLang = lang;
            if (_currentMode == WebViewMode.Monaco)
                SendJsonToJs("SET_LANGUAGE", lang);
        }));

        _subscriptions.Add(_ea.GetEvent<ToggleMonacoPreviewEvent>().Subscribe(payload =>
        {
            var core = SettingWebView2?.CoreWebView2;
            if (core == null) return;

            var msg = new { type = "TOGGLE_PREVIEW", visible = payload.IsVisible, html = payload.Html };
            core.PostWebMessageAsJson(JsonConvert.SerializeObject(msg));
        }));

        _subscriptions.Add(_ea.GetEvent<MonacoTransferTextEvent>().Subscribe(text =>
        {
            _cachedText = text;
            if (_currentMode == WebViewMode.Monaco)
                SendJsonToJs("SET_CONTENT", text);
        }));
    }


    // 强制在鼠标点击时获取焦点
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        SettingWebView2.Focus();
    }


    private async void MonacoWebView2_Loaded(object sender, RoutedEventArgs e)
    {
        if (_shutDown || _webView2Initialized)
        {
            return;
        }

        try
        {
            _webView2Initialized = true;

            await WebView2Service.InitializeControlAsync(SettingWebView2);

            if (SettingWebView2.CoreWebView2 == null)
            {
                var env = await WebView2Service.GetEditorEnvironmentAsync();
                await SettingWebView2.EnsureCoreWebView2Async(env);
            }


            SettingWebView2.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            SettingWebView2.CoreWebView2.ContextMenuRequested += CoreWebView2_ContextMenuRequested;
            SettingWebView2.CoreWebView2.Settings.AreDevToolsEnabled = true;

            if (_currentMode == WebViewMode.None || _currentMode == WebViewMode.Monaco)
            {
                await NavigateToMonaco();
            }

            await Task.Delay(200);
            SettingWebView2.Focus();
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("SettingView", $"WebView2 初始化失败: {ex.Message}", "error");
        }
        finally { _webView2Initialized = false; }
    }


    private async Task NavigateToMonaco()
    {
        string folderPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
        SettingWebView2.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "monaco-app", folderPath, CoreWebView2HostResourceAccessKind.Allow);

        _currentMode = WebViewMode.Monaco;
        SettingWebView2.CoreWebView2.Navigate("http://monaco-app/index.html");
    }

    #endregion

    #region Monaco

    private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        using var doc = JsonDocument.Parse(args.WebMessageAsJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp)) return;
        string type = typeProp.GetString();

        if (type == "READY")
        {
            // ✅ 只有当前是 Monaco 模式才处理 READY，避免 PDF/Markdown 页面的误触发
            if (_currentMode != WebViewMode.Monaco) return;

            if (!string.IsNullOrEmpty(_cachedLang))
                SendJsonToJs("SET_LANGUAGE", _cachedLang);
            if (!string.IsNullOrEmpty(_cachedText))
                SendJsonToJs("SET_CONTENT", _cachedText);
        }
        else if (type == "ASK_AI")
        {
            string selectedText = root.GetProperty("value").GetString();
            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
            _ea.GetEvent<AskAiEvent>().Publish($"对以下内容提供建议或解释：\n\n{selectedText}");
        }
        else if (type == "RUN")
        {
            string code = root.GetProperty("value").GetString();
            _ea.GetEvent<RunTerminalCommandEvent>().Publish(code);
        }
        else if (type == "RUN_FILE")
        {
            _ea.GetEvent<RunFileCommandEvent>().Publish();
        }
        else if (type == "CHANGED")
        {
            string content = root.GetProperty("value").GetString();
            _ea.GetEvent<MonacoTextChangedEvent>().Publish(content);
        }
        else if (type == "BLUR")
        {
            string content = root.GetProperty("value").GetString();

            SaveCurrentContent(content);
        }
    }

    private void SaveCurrentContent(string json)
    {
        try
        {
            var updatedConfig = JsonConvert.DeserializeObject<ConfigModel>(json);

            if (updatedConfig != null)
            {
                _storageService.UpdateConfigFromJson(json);
                _storageService.SaveAppConfig();

            }
        }
        catch (Exception ex)
        {
            // 如果 JSON 格式非法，不自动保存，避免覆盖原有的正确配置
            LogService.Instance.AddLog("SettingView", $"保存失败：JSON 格式不正确{ex.Message}", "warning");
        }
    }

    private void SendJsonToJs(string type, string value, bool visible = false, string html = "")
    {
        // ★ CoreWebView2 在控件未初始化 / 窗口已关闭时为 null（线上 NRE 就出在这里）。
        //   此时把内容缓存起来，等 READY 事件再重放，不能直接调 PostWebMessageAsJson。
        var core = SettingWebView2?.CoreWebView2;
        if (core == null)
        {
            if (type == "SET_CONTENT") _cachedText = value;
            else if (type == "SET_LANGUAGE") _cachedLang = value;
            return;
        }

        var msg = new { type, value, visible, html };
        core.PostWebMessageAsJson(JsonConvert.SerializeObject(msg));
    }

    private async Task EnsureMode(WebViewMode targetMode)
    {
        // 模式相同但 WebView2 已被销毁（窗口关闭后复用了实例）时不能直接返回
        if (_currentMode == targetMode && SettingWebView2.CoreWebView2 != null) return;

        if (SettingWebView2.CoreWebView2 == null)
        {
            var env = await WebView2Service.GetEditorEnvironmentAsync();
            await SettingWebView2.EnsureCoreWebView2Async(env);
        }

        if (_currentMode == WebViewMode.Monaco)
        {
            var tcs = new TaskCompletionSource<bool>();
            void Handler(object s, CoreWebView2NavigationCompletedEventArgs ev)
            {
                SettingWebView2.CoreWebView2.NavigationCompleted -= Handler;
                tcs.TrySetResult(true);
            }
            SettingWebView2.CoreWebView2.NavigationCompleted += Handler;

            await tcs.Task;
        }

        _currentMode = targetMode;
    }

    private async Task LoadMonacoEditor(string initialText)
    {
        if (_shutDown) return;

        // 先缓存：即使 WebView2 还没就绪（或初始化抛异常），READY 事件仍能重放这份内容
        _cachedText = initialText;

        await EnsureMode(WebViewMode.Monaco);

        if (SettingWebView2.CoreWebView2 == null) return;

        if (!(SettingWebView2.Source?.ToString() ?? "").Contains("monaco-app"))
            await NavigateToMonaco();
        else
            SendJsonToJs("SET_CONTENT", initialText);
    }

    public async void SetFontSize(int size)
    {
        var core = SettingWebView2?.CoreWebView2;
        if (core == null) return;

        await core.ExecuteScriptAsync(
            $"window.editor.updateOptions({{ fontSize: {size} }});");
    }

    public async void ToggleTheme(bool isDark)
    {
        var core = SettingWebView2?.CoreWebView2;
        if (core == null) return;

        string theme = isDark ? "myVsCodeDark" : "vs";
        await core.ExecuteScriptAsync(
            $"monaco.editor.setTheme('{theme}');");
    }

    private void CoreWebView2_ContextMenuRequested(object? sender,
        CoreWebView2ContextMenuRequestedEventArgs e)
    {
        // ★ 2026-10-20：统一走 WebView2Service.TryInsertAskAiMenuItem ——
        //   SelectionText 裸访问在右键目标非文本/时序异常时抛 COMException
        //   0x8000000E(E_UNEXPECTED)（HtmlView 显示截图时必现，已崩过）；
        //   共享助手 fail-safe，异常不再逃出事件处理器。
        WebView2Service.TryInsertAskAiMenuItem(
            e, SettingWebView2.CoreWebView2, AskAiAboutSelection);
    }

    private void AskAiAboutSelection(string selectedText)
    {
        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
        _ea.GetEvent<AskAiEvent>().Publish($"解释这些内容，并给出建议：\n\n{selectedText}");
    }

    #endregion


    #region 导航

    public void OnNavigatedTo(NavigationContext navigationContext){

        //if (navigationContext.Parameters.TryGetValue<string>("lang", out var lang))
        //{

        //    _=LoadMonacoEditor(lang);
        //}
    }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext) { }

    public void Dispose()
    {
        Shutdown();
    }

    /// <summary>
    /// 退订全局事件并释放 WebView2。弹窗关闭（Unloaded）时调用，
    /// 避免旧视图继续响应 SettingViewEvent 等事件时访问已销毁的 CoreWebView2。
    /// </summary>
    private void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;

        foreach (var token in _subscriptions) token.Dispose();
        _subscriptions.Clear();

        _currentMode = WebViewMode.None;
        _webView2Initialized = false;

        if (SettingWebView2 == null) return;

        // 关窗瞬间 WebView2 可能还有最后一条 BLUR（编辑器失焦保存）在投递中：
        // 这里不退订 WebMessageReceived，等一拍再释放控件，避免吃掉用户刚改的内容。
        var control = SettingWebView2;
        _ = Task.Delay(500).ContinueWith(
            _ => _ = WebView2Service.DisposeControlAsync(control),
            TaskScheduler.Default);
    }

    #endregion
}





