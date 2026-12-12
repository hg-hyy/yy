using Microsoft.Web.WebView2.Core;
using Shared.Services;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Tools.Services;

namespace GitModule.Views;

/// <summary>
/// Monaco 双栏 Diff 宿主：只负责内容传输与 WebView2 生命周期，不决定比较基准、不管理标签页。
/// 标签页（GitDiffTabsView）在切换时调用 <see cref="ShowDiff"/> 推送对应文档的内容；
/// Monaco 算完差异后回传 +/− 行数（<see cref="StatsReady"/>）。
/// </summary>
public partial class GitDiffView : UserControl, IGitDiffView, IDisposable
{
    private bool _webViewInitialized;
    private bool _jsReady;
    private GitDiffContent? _pending;
    private bool _disposed;

    public GitDiffView()
    {
        InitializeComponent();
        Loaded += GitDiffView_Loaded;
    }

    /// <inheritdoc />
    public event EventHandler<GitDiffStatsEventArgs>? StatsReady;

    private async void GitDiffView_Loaded(object sender, RoutedEventArgs e) => await EnsureWebViewAsync().ConfigureAwait(true);

    private async System.Threading.Tasks.Task EnsureWebViewAsync()
    {
        if (_webViewInitialized || _disposed) return;

        try
        {
            await WebView2Service.InitializeControlAsync(DiffWebView2).ConfigureAwait(true);

            if (DiffWebView2.CoreWebView2 == null)
            {
                ShowWebViewFailure("WebView2 运行时不可用或初始化未完成。请安装 Edge WebView2 运行时后重试。");
                return;
            }

            _webViewInitialized = true;
            DiffWebView2.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            var folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
            DiffWebView2.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "monaco-app", folder, CoreWebView2HostResourceAccessKind.Allow);
            DiffWebView2.CoreWebView2.Navigate("http://monaco-app/index.html");
        }
        catch (Exception ex)
        {
            ShowWebViewFailure($"WebView2 初始化失败：{ex.Message}");
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;

            switch (typeProp.GetString())
            {
                case "READY":
                    _jsReady = true;
                    if (_pending is not null) Push(_pending);
                    break;

                case "GIT_DIFF_STATS":
                    var added = root.TryGetProperty("added", out var a) && a.TryGetInt32(out var av) ? av : 0;
                    var removed = root.TryGetProperty("removed", out var r) && r.TryGetInt32(out var rv) ? rv : 0;
                    Dispatcher.Invoke(() => StatsReady?.Invoke(this, new GitDiffStatsEventArgs(added, removed)));
                    break;
            }
        }
        catch (Exception)
        {
            // 非 JSON 或无关消息：忽略。
        }
    }

    // ───────────────────────── IGitDiffView ─────────────────────────

    public void ShowDiff(GitDiffContent? content)
    {
        if (_disposed) return;

        _pending = content;

        Dispatcher.Invoke(() =>
        {
            NoticeOverlay.Visibility = Visibility.Collapsed;
            // WebView2 是 HWND 子窗口，永远盖在 WPF 元素之上：有内容时才显示它。
            DiffWebView2.Visibility = Visibility.Visible;

            if (content is null)
            {
                if (_jsReady && DiffWebView2.CoreWebView2 is not null)
                    SendToJs("GIT_CLOSE_DIFF");
                return;
            }

            if (_jsReady && DiffWebView2.CoreWebView2 is not null)
                Push(content);
        });
    }

    public void ShowNotice(string title, string message)
    {
        if (_disposed) return;

        _pending = null;

        Dispatcher.Invoke(() =>
        {
            NoticeTitle.Text = title;
            NoticeText.Text = message;
            NoticeOverlay.Visibility = Visibility.Visible;
            // 隐藏 WebView2，否则 HWND 会遮住 WPF 通知层。
            DiffWebView2.Visibility = Visibility.Collapsed;

            if (_jsReady && DiffWebView2.CoreWebView2 is not null)
                SendToJs("GIT_CLOSE_DIFF");
        });
    }

    public void NavigateChange(int direction)
    {
        if (_disposed || !_jsReady) return;
        SendToJs(JsonConvert.SerializeObject(new { type = "GIT_DIFF_NAVIGATE", direction }));
    }

    // ───────────────────────── 内部 ─────────────────────────

    private void Push(GitDiffContent content)
    {
        var message = new
        {
            type = "GIT_SHOW_DIFF",
            original = content.LeftText,
            modified = content.RightText,
            language = content.Language,
            leftLabel = content.LeftLabel,
            rightLabel = content.RightLabel,
            inline = content.Inline
        };
        SendToJs(JsonConvert.SerializeObject(message));
    }

    private void SendToJs(string jsonMessage)
    {
        try
        {
            DiffWebView2.CoreWebView2?.PostWebMessageAsJson(jsonMessage);
        }
        catch (Exception)
        {
            // WebView2 正在销毁等时序异常：忽略，下一次 ShowDiff 会重试。
        }
    }

    private void ShowWebViewFailure(string reason)
    {
        WebViewFailureText.Text = reason;
        WebViewFailureOverlay.Visibility = Visibility.Visible;
        DiffWebView2.Visibility = Visibility.Collapsed;
    }

    private void OnRetryWebViewClick(object sender, RoutedEventArgs e)
    {
        WebViewFailureOverlay.Visibility = Visibility.Collapsed;
        _ = EnsureWebViewAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (DiffWebView2.CoreWebView2 is not null)
                DiffWebView2.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
        }
        catch (Exception)
        {
        }
    }
}
