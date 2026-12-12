using System.Windows;
using System.Windows.Controls;

namespace Shared.Helpers;

public static class WebBrowserHelper
{
    public static string GetHtml(DependencyObject obj)
    {
        return (string)obj.GetValue(HtmlProperty);
    }

    public static void SetHtml(DependencyObject obj, string value)
    {
        obj.SetValue(HtmlProperty, value);
    }

    public static readonly DependencyProperty HtmlProperty =
        DependencyProperty.RegisterAttached(
            "Html",
            typeof(string),
            typeof(WebBrowserHelper),
            new PropertyMetadata(OnHtmlChanged));

    private static void OnHtmlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WebBrowser wb)
        {
            // 1. 获取新值并转为字符串
            string html = e.NewValue as string;

            // 2. 【核心修复】：判断字符串是否为空
            if (string.IsNullOrWhiteSpace(html))
            {
                // 导航到一个背景色与编辑器一致的空 HTML 字符串
                wb.NavigateToString("<html><body style='background:#1E1E2E;'></body></html>");
            }
            else
            {
                // 3. 只有内容有效时才进行渲染
                try
                {
                    wb.NavigateToString(html);
                }
                catch (Exception ex)
                {
                    // 偶尔 HTML 格式严重错误也会抛异常，这里做个兜底
                    System.Diagnostics.Debug.WriteLine($"WebBrowser 渲染错误: {ex.Message}");
                }
            }
        }
    }
}
