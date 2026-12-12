using System;
using System.Globalization;
using System.Windows.Data;

namespace ChatModule.Helpers;

/// <summary>
/// 折叠态用的纯文本预览转换器（2026-11-16）。
///
/// <para>为什么要它：折叠的长回复不再构建 FlowDocument（滚动回看时那是最贵的一步），
/// 改用 TextBlock 显示"去掉标记的可读文本"。文本用 <see cref="MarkdownPlainText.ToReadable"/>
/// 生成——与流式期预览同源，两条路径不会有观感差异。</para>
///
/// <para>长度截断到约 900 字：折叠高度只有 260px，再多也被 <c>CollapsibleContent</c> 裁掉，
/// 白白增加一次字符串分配和 TextBlock 换行测量。</para>
/// </summary>
[ValueConversion(typeof(string), typeof(string))]
public class MarkdownPreviewConverter : IValueConverter
{
    /// <summary>预览字符上限。900 字约 23 行，足够填满 260px 的折叠区。</summary>
    public const int MaxChars = 900;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string markdown || markdown.Length == 0) return string.Empty;

        var text = MarkdownPlainText.ToReadable(markdown);
        return text.Length <= MaxChars ? text : string.Concat(text.AsSpan(0, MaxChars), "\n…");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException("折叠预览是单向派生，不回写模型。");
}
