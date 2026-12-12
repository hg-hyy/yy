using System;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace Shared.Converters;

/// <summary>
/// 附件图片缩略图（2026-11-15 P0）。
///
/// 旧写法 <c>Source="{Binding FilePath}"</c> 让 WPF 按**原图全尺寸解码**，再靠
/// MaxWidth/MaxHeight 缩着显示：一张 4000×3000 的截图会先解出约 48MB 位图，
/// 而且发生在 UI 线程。这里按显示宽度的 2 倍（220px → 440px）解码，
/// <c>CacheOption.OnLoad</c> 立刻释放文件句柄，<c>Freeze()</c> 让位图可跨线程复用。
/// 转换失败一律返回 null —— 缩略图挂了不该连带把消息气泡搞崩。
///
/// ★ 放在 Shared.Converters 而不是 ChatModule.Converters：ChatPanel.xaml 与
///   verify-chat-image 的 XamlReader.Parse 探针都通过
///   <c>xmlns:conv="clr-namespace:Shared.Converters;assembly=Shared"</c> 解析它；
///   同项目无 assembly 的 clr-namespace 在运行时 XamlReader 里解析不到类型。
/// </summary>
public sealed class AttachmentThumbnailConverter : IValueConverter
{
    public const int DecodeWidth = 440;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            bitmap.DecodePixelWidth = DecodeWidth;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
