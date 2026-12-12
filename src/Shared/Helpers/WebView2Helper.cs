using Microsoft.Web.WebView2.Wpf;
using System.Windows;

namespace Shared.Helpers;

public static class WebView2Helper
{
    public static readonly DependencyProperty HtmlProperty =
        DependencyProperty.RegisterAttached(
            "Html",
            typeof(string),
            typeof(WebView2Helper),
            new PropertyMetadata(null, OnHtmlChanged));

    public static string GetHtml(DependencyObject obj)
        => (string)obj.GetValue(HtmlProperty);

    public static void SetHtml(DependencyObject obj, string value)
        => obj.SetValue(HtmlProperty, value);

    private static async void OnHtmlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not WebView2 webView) return;

        string html = e.NewValue as string ?? "";

        try
        {
            // 确保 WebView2 已初始化
            // ★ 2026-10-28 路径铁律：必须传 Environment，否则 WebView2 在 bin 根建 <exe>.WebView2
            if (webView.CoreWebView2 == null)
                await webView.EnsureCoreWebView2Async(
                    await Shared.Services.WebView2EnvironmentProvider.GetDefaultAsync());

            webView.NavigateToString(html);
        }
        catch { }
    }
}