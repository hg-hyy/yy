using Shared.Services;
using Core.Services;
using System.Windows;
using System.Windows.Controls;
using Tools.Services;

namespace TestStudio.Views;

public partial class Webview : UserControl, INavigationAware, IDisposable
{
    private bool _webView2Initialized = false;

    #region ctor
    public Webview()
    {
        InitializeComponent();

        this.Loaded += MainWebView2_Loaded;
    }

    private async void MainWebView2_Loaded(object sender, RoutedEventArgs e)
    {
        if (_webView2Initialized) return;

        try
        {
            // ✅ 用 Playwright 专用初始化，确保 9222 端口由它占用
            //   ★ 2026-10-28：InitializePlaywrightControlAsync 内部已 EnsureCoreWebView2Async(Playwright env)，
            //     这里绝不能再传别的 Environment —— WebView2 一旦被某个 env 初始化，
            //     换 env 会抛 "already initialized with a different CoreWebView2Environment"。
            await WebView2Service.InitializePlaywrightControlAsync(MainWebView2);
            if (MainWebView2.CoreWebView2 == null) return;

            _webView2Initialized = true;

            MainWebView2.CoreWebView2.Settings.AreDevToolsEnabled = true;

            MainWebView2.CoreWebView2.Navigate("about:blank");

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Webview", $"WebView2 初始化失败: {ex.Message}", "error");
        }
    }

    #endregion

    #region 导航

    public void OnNavigatedTo(NavigationContext navigationContext) { }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext) { }

    public async void Dispose()
    {
        if (MainWebView2 == null) return;
        try
        {
            MainWebView2.Dispose();
            await WebView2Service.DisposeControlAsync(MainWebView2);
            _webView2Initialized = false;

        }
        catch { }
    }

    #endregion
}