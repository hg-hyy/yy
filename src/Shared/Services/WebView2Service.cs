using Microsoft.Web.WebView2.Core;
using System.IO;
using Microsoft.Web.WebView2.Wpf;
using Shared.Services;
using Core.Services;

namespace Shared.Services;

public static class WebView2Service
{
    // ★ 2026-10-28：Environment 创建已收敛到 Shared.Services.WebView2EnvironmentProvider
    //   （单一真源，防止同一 UserDataFolder 被两个 Environment 打开而报错）。
    //   这里只做转发，保持既有 API 不变（EditorModule/MonacoView/SettingView 等仍在用）。

    /// 默认环境（主界面 / 电气画布 / 思维导图 / HTML 预览）
    public static Task<CoreWebView2Environment> GetDefaultEnvironmentAsync()
        => WebView2EnvironmentProvider.GetDefaultAsync();

    /// Playwright CDP（固定 9222）
    public static Task<CoreWebView2Environment> GetPlaywrightEnvironmentAsync()
        => WebView2EnvironmentProvider.GetPlaywrightAsync();

    /// Monaco / PDF / Markdown（不占调试端口）
    public static Task<CoreWebView2Environment> GetEditorEnvironmentAsync()
        => WebView2EnvironmentProvider.GetEditorAsync();

    /// 初始化编辑器控件（Monaco/PDF/Markdown）
    public static async Task InitializeControlAsync(WebView2 control)
    {
        if (control == null) return;

        // 已经用我们的环境初始化完毕，直接返回
        if (control.CoreWebView2 != null) return;
        try
        {
            // ✅ 编辑器用独立 Environment，不抢 9222
            var env = await GetEditorEnvironmentAsync();

            if (control.CoreWebView2 != null) return;

            await control.EnsureCoreWebView2Async(env);

            control.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 45, 45, 94);
            control.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            control.CoreWebView2.ServerCertificateErrorDetected += (s, e) =>
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
        }
        catch (Exception ex) when (ex.Message.Contains("already initialized"))
        {
            // 已被其他路径初始化（如 XAML Source），直接使用现有实例，仅补充设置
            LogService.Instance.AddLog("WebViewService", "WebView2 已初始化，跳过");
            try
            {
                if (control.CoreWebView2 != null)
                {
                    control.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
                    control.CoreWebView2.ServerCertificateErrorDetected += (s, e) =>
                        e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WebViewService", $"编辑器 WebView2 初始化异常: {ex.Message}");
        }
    }

    /// 初始化 Playwright 目标控件
    public static async Task InitializePlaywrightControlAsync(WebView2CompositionControl control)
    {
        if (control == null || control.CoreWebView2 != null) return;
        try
        {
            var env = await GetPlaywrightEnvironmentAsync();

            await control.EnsureCoreWebView2Async(env);

            control.DefaultBackgroundColor = System.Drawing.Color.White;
            control.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            control.CoreWebView2.ServerCertificateErrorDetected += (s, e) =>
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WebViewService", $"Playwright WebView2 初始化异常: {ex.Message}");
        }
    }

    // 控件销毁
    public static async Task DisposeControlAsync(WebView2CompositionControl control)
    {
        if (control == null) return;
        try
        {
            await control.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (control.CoreWebView2 != null)
                    {
                        var tcs = new TaskCompletionSource<bool>();
                        void OnNavCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e)
                        {
                            control.CoreWebView2.NavigationCompleted -= OnNavCompleted;
                            tcs.TrySetResult(true);
                        }
                        control.CoreWebView2.NavigationCompleted += OnNavCompleted;
                        control.CoreWebView2.Navigate("about:blank");
                        await Task.WhenAny(tcs.Task, Task.Delay(2000));
                    }
                }
                catch { }

                try { control.Dispose(); }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("WebViewService", $"WebView2 Dispose 异常: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WebViewService", $"WebView2 释放异常: {ex.Message}");
        }
    }

    public static async Task DisposeControlAsync(WebView2 control)
    {
        if (control == null) return;
        try
        {
            await control.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    if (control.CoreWebView2 != null)
                    {
                        var tcs = new TaskCompletionSource<bool>();
                        void OnNavCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e)
                        {
                            control.CoreWebView2.NavigationCompleted -= OnNavCompleted;
                            tcs.TrySetResult(true);
                        }
                        control.CoreWebView2.NavigationCompleted += OnNavCompleted;
                        control.CoreWebView2.Navigate("about:blank");
                        await Task.WhenAny(tcs.Task, Task.Delay(2000));
                    }
                }
                catch { }

                try { control.Dispose(); }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("WebViewService", $"WebView2 Dispose 异常: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("WebViewService", $"WebView2 释放异常: {ex.Message}");
        }
    }

    private static void CleanUserDataLockFiles(string folder)
    {
        try
        {
            var lockFile = Path.Combine(folder, "SingletonLock");
            if (File.Exists(lockFile)) File.Delete(lockFile);
            var cookieLock = Path.Combine(folder, "SingletonCookie");
            if (File.Exists(cookieLock)) File.Delete(cookieLock);
        }
        catch { }
    }

    /// <summary>
    /// ★ 2026-10-20：WebView2 右键菜单 fail-safe 注入——「有选中文本才加『询问 AI 助手』」。
    /// 根因（线上崩溃）：<see cref="CoreWebView2ContextMenuTarget.SelectionText"/> 在
    /// 「右键目标不是文本」（图片 / 页面空白处——HtmlView 现在直接显示截图，必现）
    /// 或事件时序异常时抛 COMException 0x8000000E(E_UNEXPECTED)，裸访问会把异常
    /// 抛回 WebView2 消息泵，用户一右键就崩（HtmlView / MonacoView / SettingView
    /// 三处同一模式，已全部收敛到此助手）。
    /// 整段 try/catch：读不到选中文本、建不了菜单项都安静跳过（notice 日志），
    /// 绝不让异常逃出事件处理器；默认右键菜单不受影响。
    /// </summary>
    public static void TryInsertAskAiMenuItem(
        CoreWebView2ContextMenuRequestedEventArgs e,
        CoreWebView2 coreWebView2,
        Action<string> askAi)
    {
        if (e == null || coreWebView2 == null || askAi == null) return;
        try
        {
            var selectedText = e.ContextMenuTarget?.SelectionText;
            if (string.IsNullOrWhiteSpace(selectedText)) return;

            var item = coreWebView2.Environment.CreateContextMenuItem(
                "询问 AI 助手", null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (s, args) => askAi(selectedText);
            e.MenuItems.Insert(0, item);
        }
        catch (Exception ex)
        {
            // 右键目标不是文本（图片等）/ WebView2 正在销毁等时序异常：无选中文本可问，安静跳过
            LogService.Instance.AddLog("WebViewService",
                $"右键菜单注入跳过（{ex.GetType().Name}: {ex.Message}）", "notice");
        }
    }
}